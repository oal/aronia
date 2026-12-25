using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Aronia.Storage;

namespace Aronia.Sqlite;

// What schema plans read and change in stored content (docs/spec/04-schema.md#applying-plans).
internal sealed partial class SqliteContentStore
{
    /// <summary>
    /// Entries of a scope. Live: the invariant part is published, and for an entry with variants at least one of them; an
    /// entry with no variant parts is one of a type without variants.
    /// </summary>
    private static string ScopeSql(EntryScope scope) => scope switch
    {
        EntryScope.Live => """
            e.lifecycle = 'active' AND e.created_in IS NULL AND EXISTS (SELECT 1 FROM parts p WHERE p.entry_id = e.id AND p.locale = '' AND p.published_version_id IS NOT NULL)
            AND (NOT EXISTS (SELECT 1 FROM parts p WHERE p.entry_id = e.id AND p.locale <> '')
                 OR EXISTS (SELECT 1 FROM parts p WHERE p.entry_id = e.id AND p.locale <> '' AND p.published_version_id IS NOT NULL))
            """,
        EntryScope.Active => "e.lifecycle = 'active'",
        _ => "true",
    };

    public async ValueTask<IReadOnlyList<Guid>> GetEntryIdsAsync(string type, EntryScope scope, Guid? after, int limit, CancellationToken ct) =>
        await ListAsync($"SELECT e.id FROM entries e WHERE e.type = $1 AND e.id > coalesce($2, '') AND {ScopeSql(scope)} ORDER BY e.id LIMIT $3",
            r => r.GetGuid(0), ct, Sql.Text(type), Sql.Uuid(after), Sql.Int(limit)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<Guid>> GetLivePagesAsync(string siteId, IReadOnlyCollection<string> types, Guid? after, int limit, CancellationToken ct) =>
        await ListAsync(
            $"SELECT e.id FROM entries e WHERE e.site_id = $1 AND e.type IN (SELECT value FROM json_each($2)) AND e.id > coalesce($3, '') AND {ScopeSql(EntryScope.Live)} ORDER BY e.id LIMIT $4",
            r => r.GetGuid(0), ct, Sql.Text(siteId), Sql.TextArray(types), Sql.Uuid(after), Sql.Int(limit)).ConfigureAwait(false);

    public async ValueTask<long> CountEntriesAsync(string type, EntryScope scope, CancellationToken ct) =>
        (await ListAsync($"SELECT count(*) FROM entries e WHERE e.type = $1 AND {ScopeSql(scope)}", r => r.GetInt64(0), ct, Sql.Text(type)).ConfigureAwait(false))[0];

    public async ValueTask<bool> HasStoredFieldAsync(string type, string key, CancellationToken ct) =>
        (await ListAsync(
            """
            SELECT EXISTS (SELECT 1 FROM entries e CROSS JOIN versions v ON v.entry_id = e.id WHERE e.type = $1 AND v.data -> $2 IS NOT NULL)
                OR EXISTS (SELECT 1 FROM entries e CROSS JOIN drafts d ON d.entry_id = e.id WHERE e.type = $1 AND d.data -> $2 IS NOT NULL)
            """, r => r.GetBoolean(0), ct, Sql.Text(type), Sql.Text(key)).ConfigureAwait(false))[0];

    public ValueTask<bool> HasStoredValuesAsync(string type, string jsonPath, CancellationToken ct, Guid? entry = null) =>
        entry is { } id ? ExistsAsync(
            """
            EXISTS (SELECT 1 FROM versions WHERE entry_id = $1 AND stored_path_exists(data, $2))
                OR EXISTS (SELECT 1 FROM drafts WHERE entry_id = $1 AND stored_path_exists(data, $2))
            """, ct, Sql.Uuid(id), Sql.Text(jsonPath)) :
        ExistsAsync(
            """
            EXISTS (SELECT 1 FROM entries e CROSS JOIN versions v ON v.entry_id = e.id WHERE e.type = $1 AND stored_path_exists(v.data, $2))
                OR EXISTS (SELECT 1 FROM entries e CROSS JOIN drafts d ON d.entry_id = e.id WHERE e.type = $1 AND stored_path_exists(d.data, $2))
            """, ct, Sql.Text(type), Sql.Text(jsonPath));

    public ValueTask<bool> HasProjectedValuesAsync(string type, string jsonPath, CancellationToken ct) =>
        ExistsAsync(
            """
            EXISTS (SELECT 1 FROM published_documents d WHERE d.type = $1 AND stored_path_exists(d.doc, $2))
                OR EXISTS (SELECT 1 FROM draft_documents d WHERE d.type = $1 AND stored_path_exists(d.doc, $2))
            """, ct, Sql.Text(type), Sql.Text(jsonPath));

    public async ValueTask<IReadOnlyList<Guid>> GetEntriesWithLongTextAsync(string type, string key, int bytes, CancellationToken ct) =>
        await ListAsync(
            $"""
            SELECT DISTINCT entry_id FROM published_documents
            WHERE type = $1 AND typeof({DocumentSql.Scalar(key, "doc")}) = 'text' AND octet_length({DocumentSql.Scalar(key, "doc")}) > $2 ORDER BY entry_id
            """, r => r.GetGuid(0), ct, Sql.Text(type), Sql.Int(bytes)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<Guid>> GetDuplicateValuesAsync(string type, string key, CancellationToken ct) =>
        // Compared as SQLite's own values, as FindLiveDuplicatesAsync and the field's index have them.
        await ListAsync(
            $"""
            WITH held AS MATERIALIZED (
                SELECT entry_id, site_id, locale, {DocumentSql.Scalar(key, "doc")} AS value FROM published_documents WHERE type = $1
            ), dup AS (
                SELECT site_id, locale, value FROM held WHERE value <> '' GROUP BY site_id, locale, value HAVING count(DISTINCT entry_id) > 1
            )
            SELECT DISTINCT h.entry_id FROM held h JOIN dup ON h.site_id IS dup.site_id AND h.locale = dup.locale AND h.value = dup.value ORDER BY h.entry_id
            """,
            r => r.GetGuid(0), ct, Sql.Text(type)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<(Guid Entry, string? Locale, string? SchemaHash, string? ValuesJson)>> GetPublishedValuesAsync(
        string type, IReadOnlyCollection<string> keys, bool variants, Guid? after, int limit, CancellationToken ct) =>
        await ListAsync(
            """
            WITH page AS MATERIALIZED (
                SELECT e.id FROM entries e WHERE e.type = $1 AND e.lifecycle = 'active' AND e.id > coalesce($3, '') ORDER BY e.id LIMIT $4
            )
            SELECT page.id, p.locale, v.schema_hash,
                (SELECT json_group_object(k.value, json(v.data -> k.value)) FROM json_each($2) k WHERE v.data -> k.value IS NOT NULL)
            FROM page LEFT JOIN parts p ON p.entry_id = page.id AND ($5 OR p.locale = '') LEFT JOIN versions v ON v.id = p.published_version_id
            ORDER BY page.id, p.locale
            """,
            r => (r.GetGuid(0), r.GetText(1), r.GetText(2), r.GetText(3)), ct, Sql.Text(type), Sql.TextArray(keys), Sql.Uuid(after), Sql.Int(limit), Sql.Bool(variants)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<(Guid Entry, string Type, string? Site, string Locale)>> GetPublishedPartsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        ids.Count == 0 ? [] : await ListAsync(
            """
            SELECT e.id, e.type, e.site_id, p.locale FROM entries e JOIN parts p ON p.entry_id = e.id
            WHERE e.id IN (SELECT value FROM json_each($1)) AND e.lifecycle = 'active' AND e.created_in IS NULL AND p.published_version_id IS NOT NULL
            """,
            r => (r.GetGuid(0), r.GetString(1), r.GetText(2), r.GetString(3)), ct, Sql.UuidArray(ids)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<(Guid Entry, string? Site, string? ValuesJson, string? SchemaHash)>> GetSingletonCandidatesAsync(string type, IReadOnlyCollection<string> keys, CancellationToken ct) =>
        await ListAsync(
            """
            SELECT e.id, e.site_id,
                (SELECT json_group_object(k.value, json(coalesce(d.data, v.data, '{}') -> k.value))
                 FROM json_each($2) k WHERE coalesce(d.data, v.data, '{}') -> k.value IS NOT NULL),
                CASE WHEN d.entry_id IS NULL THEN v.schema_hash END
            FROM entries e
            JOIN parts p ON p.entry_id = e.id AND p.locale = ''
            LEFT JOIN versions v ON v.id = p.published_version_id
            LEFT JOIN drafts d ON d.entry_id = e.id AND d.locale = '' AND d.changeset_id IS NULL
            WHERE e.type = $1 AND e.lifecycle = 'active' AND e.created_in IS NULL
            ORDER BY e.id
            """,
            r => (r.GetGuid(0), r.GetText(1), r.GetText(2), r.GetText(3)), ct, Sql.Text(type), Sql.TextArray(keys)).ConfigureAwait(false);

    public async ValueTask SetSingletonKeyAsync(Guid id, string? key, CancellationToken ct) =>
        await WriteAsync("UPDATE entries SET singleton_key = $2 WHERE id = $1", ct, Sql.Uuid(id), Sql.Text(key)).ConfigureAwait(false);

    public async ValueTask SetSingletonKeysAsync(IReadOnlyList<Guid> entries, IReadOnlyList<string?> keys, CancellationToken ct)
    {
        foreach (var (entry, key) in entries.Zip(keys))
        {
            await SetSingletonKeyAsync(entry, key, ct).ConfigureAwait(false);
        }
    }

    public async ValueTask<IReadOnlyList<(Guid Entry, string Type, Guid? Parent, string? ParentType)>> GetPlacementsAroundAsync(string type, CancellationToken ct) =>
        await ListAsync(
            """
            SELECT p.entry_id, e.type, p.parent_id, pe.type
            FROM placements p JOIN entries e ON e.id = p.entry_id LEFT JOIN entries pe ON pe.id = p.parent_id
            WHERE e.type = $1 OR pe.type = $1
            ORDER BY p.entry_id
            """,
            r => (r.GetGuid(0), r.GetString(1), r.GetUuid(2), r.GetText(3)), ct, Sql.Text(type)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<Guid>> GetEntriesOutsideSitesAsync(string type, IReadOnlyCollection<string> sites, CancellationToken ct) =>
        await ListAsync(
            "SELECT e.id FROM entries e WHERE e.type = $1 AND e.lifecycle = 'active' AND (e.site_id IS NULL OR e.site_id NOT IN (SELECT value FROM json_each($2))) ORDER BY e.id",
            r => r.GetGuid(0), ct, Sql.Text(type), Sql.TextArray(sites)).ConfigureAwait(false);

    /// <summary>Whether a stored visibility value (<c>a|b&amp;c</c>) names the group <c>$1</c>.</summary>
    private static string NamesGroup(string column) => $"instr('|' || replace({column}, '&', '|') || '|', '|' || $1 || '|') > 0";

    public async ValueTask<(IReadOnlyList<Guid> Entries, int Count)> GetEntriesNamingGroupAsync(string group, int limit, bool takenDown, CancellationToken ct)
    {
        var ids = await ListAsync(
            $"""
            SELECT e.id FROM entries e
            WHERE e.lifecycle = 'active' AND ({NamesGroup("e.visibility")} OR ({NamesGroup("e.effective_visibility")}{(takenDown ? "" : " AND EXISTS (SELECT 1 FROM published_documents d WHERE d.entry_id = e.id)")})
               OR EXISTS (SELECT 1 FROM changes c WHERE c.entry_id = e.id AND c.kind = 'visibility' AND {NamesGroup("(c.payload ->> 'visibility')")}))
            ORDER BY e.id
            """,
            r => r.GetGuid(0), ct, Sql.Text(group)).ConfigureAwait(false);
        return ([.. ids.Take(limit)], ids.Count);
    }

    public async ValueTask<IReadOnlyList<string>> GetVisibilityValuesNamingAsync(string group, CancellationToken ct) =>
        await ListAsync(
            $"""
            SELECT v FROM (
                SELECT visibility AS v FROM entries UNION SELECT effective_visibility FROM entries
                UNION SELECT visibility FROM versions WHERE visibility IS NOT NULL
                UNION SELECT visibility FROM published_documents UNION SELECT visibility FROM draft_documents UNION SELECT visibility FROM search_documents
                UNION SELECT payload ->> 'visibility' FROM changes WHERE kind = 'visibility'
            ) x WHERE v IS NOT NULL AND {NamesGroup("v")} ORDER BY v
            """,
            r => r.GetString(0), ct, Sql.Text(group)).ConfigureAwait(false);

    public async ValueTask ReplaceVisibilityValueAsync(string from, string to, CancellationToken ct)
    {
        foreach (var sql in (string[])
        [
            "UPDATE entries SET visibility = $2 WHERE visibility = $1",
            "UPDATE entries SET effective_visibility = $2 WHERE effective_visibility = $1",
            "UPDATE versions SET visibility = $2 WHERE visibility = $1",
            "UPDATE published_documents SET visibility = $2 WHERE visibility = $1",
            "UPDATE draft_documents SET visibility = $2 WHERE visibility = $1",
            "UPDATE search_documents SET visibility = $2 WHERE visibility = $1",
            "UPDATE changes SET payload = json_set(payload, '$.visibility', $2) WHERE kind = 'visibility' AND payload ->> 'visibility' = $1",
        ])
        {
            await WriteAsync(sql, ct, Sql.Text(from), Sql.Text(to)).ConfigureAwait(false);
        }
    }

    public async ValueTask DropSearchDocumentsAsync(IReadOnlyCollection<string> types, CancellationToken ct)
    {
        // Indexed again from the documents by the search indexer after schema.applied.
        foreach (var table in (string[])["search_documents", "draft_search_documents"])
        {
            await WriteAsync($"DELETE FROM {table} WHERE type IN (SELECT value FROM json_each($1))", ct, Sql.TextArray(types)).ConfigureAwait(false);
        }
    }

    public async ValueTask RenameTokenGroupAsync(string from, string to, CancellationToken ct) =>
        await WriteAsync(
            """
            UPDATE api_tokens SET details = json_set(details, '$.groups', json((
                SELECT json_group_array(g ORDER BY g) FROM (SELECT DISTINCT CASE WHEN value = $1 THEN $2 ELSE value END AS g FROM json_each(details, '$.groups')))))
            WHERE json_type(details, '$.groups') = 'array' AND $1 IN (SELECT value FROM json_each(details, '$.groups'))
            """,
            ct, Sql.Text(from), Sql.Text(to)).ConfigureAwait(false);

    public async ValueTask RenameEventGroupAsync(string from, string to, CancellationToken ct) =>
        // A group's key is letters and digits, so quoted it is a whole name. json_replace adds nothing an event doesn't say.
        await WriteAsync(
            """
            UPDATE events SET payload = json_replace(payload,
                '$.visibility', json(replace(payload -> '$.visibility', '"' || $1 || '"', '"' || $2 || '"')),
                '$.effective', json(replace(payload -> '$.effective', '"' || $1 || '"', '"' || $2 || '"')),
                '$.previous', json(replace(payload -> '$.previous', '"' || $1 || '"', '"' || $2 || '"')))
            WHERE type = 'entry.visibilityChanged'
              AND instr(coalesce(payload -> '$.visibility', '') || coalesce(payload -> '$.effective', '') || coalesce(payload -> '$.previous', ''), '"' || $1 || '"') > 0
            """,
            ct, Sql.Text(from), Sql.Text(to)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<(VisibilityTreeRow Row, string? Site)>> GetVisibilityRowsAsync(string type, CancellationToken ct) =>
        await ListAsync(
            "SELECT e.id, p.parent_id, e.type, e.visibility, e.effective_visibility, e.site_id, " +
            "EXISTS (SELECT 1 FROM parts x WHERE x.entry_id = e.id AND x.first_published_at IS NOT NULL), " +
            "EXISTS (SELECT 1 FROM published_documents d WHERE d.entry_id = e.id) " +
            "FROM entries e LEFT JOIN placements p ON p.entry_id = e.id WHERE e.type = $1 ORDER BY e.id",
            r => (new VisibilityTreeRow(r.GetGuid(0), r.GetUuid(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetBoolean(6), r.GetBoolean(7)), r.GetText(5)), ct, Sql.Text(type)).ConfigureAwait(false);

    /// <summary>
    /// The stored type, own visibility and placement parent of these entries and every placed ancestor, one lookup per row,
    /// carrying the type and visibility along so no table is scanned for the rows of the chain.
    /// </summary>
    internal const string VisibilitySourcesSql =
        """
        WITH RECURSIVE chain (id, type, visibility, parent_id) AS (
            SELECT e.id, e.type, e.visibility, p.parent_id FROM entries e LEFT JOIN placements p ON p.entry_id = e.id WHERE e.id IN (SELECT value FROM json_each($1))
            UNION
            SELECT e.id, e.type, e.visibility, p.parent_id FROM chain c JOIN entries e ON e.id = c.parent_id LEFT JOIN placements p ON p.entry_id = e.id
        )
        SELECT id, type, visibility, parent_id FROM chain
        """;

    public async ValueTask<IReadOnlyList<(Guid Entry, string Type, string Visibility, Guid? ParentId)>> GetVisibilitySourcesAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        ids.Count == 0 ? [] : await ListAsync(
            VisibilitySourcesSql,
            r => (r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetUuid(3)), ct, Sql.UuidArray(ids)).ConfigureAwait(false);

    public async ValueTask RenameTypeKeyAsync(string from, string to, CancellationToken ct)
    {
        // Read by type at commit, when the entries have the new one.
        TouchFindKeyTreeTypes([from, to]);
        await WriteAsync("UPDATE entries SET type = $2 WHERE type = $1", ct, Sql.Text(from), Sql.Text(to)).ConfigureAwait(false);
        foreach (var table in (string[])["published_documents", "draft_documents"])
        {
            await WriteAsync($"UPDATE {table} SET type = $2, doc = json_set(doc, '$.type', $2), etag = etag(json_set(doc, '$.type', $2)) WHERE type = $1",
                ct, Sql.Text(from), Sql.Text(to)).ConfigureAwait(false);
        }
        // A search of some types filters on its search documents' own, before the indexer has seen the plan.
        foreach (var table in (string[])["search_documents", "draft_search_documents"])
        {
            await WriteAsync($"UPDATE {table} SET type = $2 WHERE type = $1", ct, Sql.Text(from), Sql.Text(to)).ConfigureAwait(false);
        }
        // Anchor keys name the type of a reference prefix (ref:{type}.{field}) and the settings type of a mount.
        foreach (var table in (string[])["routes", "draft_routes"])
        {
            foreach (var prefix in (string[])["ref:", "mount:"])
            {
                await WriteAsync($"UPDATE {table} SET anchor_key = $2 || substr(anchor_key, length($1) + 1) WHERE substr(anchor_key, 1, length($1)) = $1",
                    ct, Sql.Text(prefix + from + "."), Sql.Text(prefix + to + ".")).ConfigureAwait(false);
            }
        }
    }

    public async ValueTask<IReadOnlyList<Guid>> PruneFieldAsync(string type, string key, CancellationToken ct)
    {
        TouchFindKeyTreeTypes([type]);
        var pruned = await ListAsync(
            """
            UPDATE drafts SET data = json_remove(data, $3), changed_fields = (SELECT json_group_array(f.value ORDER BY f.key) FROM json_each(changed_fields) f WHERE f.value <> $2),
                   bases = json_remove(bases, $3), field_revisions = json_remove(field_revisions, $3)
            WHERE entry_id IN (SELECT id FROM entries WHERE type = $1) AND (data -> $2 IS NOT NULL OR $2 IN (SELECT value FROM json_each(changed_fields)))
            RETURNING entry_id
            """,
            r => r.GetGuid(0), ct, Sql.Text(type), Sql.Text(key), Sql.Text($"$.\"{key}\"")).ConfigureAwait(false);
        // Not LIKE, which ignores case here.
        await WriteAsync(
            """
            DELETE FROM reference_index WHERE from_entry_id IN (SELECT id FROM entries WHERE type = $1)
            AND (field_path = $2 OR substr(field_path, 1, length($2) + 1) IN ($2 || '.', $2 || '['))
            """,
            ct, Sql.Text(type), Sql.Text(key)).ConfigureAwait(false);
        return pruned;
    }

    public async ValueTask<IReadOnlyList<Guid>> PruneTypeAsync(string type, CancellationToken ct)
    {
        TouchFindKeyTreeTypes([type]);
        foreach (var sql in (string[])
        [
            "DELETE FROM published_documents WHERE type = $1",
            "DELETE FROM draft_documents WHERE type = $1",
            "DELETE FROM draft_routes WHERE entry_id IN (SELECT id FROM entries WHERE type = $1)",
        ])
        {
            await WriteAsync(sql, ct, Sql.Text(type)).ConfigureAwait(false);
        }
        return await ListAsync("DELETE FROM drafts WHERE entry_id IN (SELECT id FROM entries WHERE type = $1) RETURNING entry_id", r => r.GetGuid(0), ct, Sql.Text(type)).ConfigureAwait(false);
    }
}
