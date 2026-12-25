using Npgsql;
using Aronia.Storage;

namespace Aronia.Postgres;

// What schema plans read and change in stored content (docs/spec/04-schema.md#applying-plans).
internal sealed partial class PostgresContentStore
{
    /// <summary>The entry's invariant part is published (it may still be live in no locale, when its type has variants).</summary>
    private const string InvariantPublished =
        "e.lifecycle = 'active' AND e.created_in IS NULL AND EXISTS (SELECT 1 FROM parts p WHERE p.entry_id = e.id AND p.locale = '' AND p.published_version_id IS NOT NULL)";

    /// <summary>
    /// Live in some locale (docs/spec/03-content-model.md): the invariant part is published and, for an entry with
    /// variants, at least one variant too. An entry with no variant parts at all is one of a type without variants.
    /// </summary>
    private const string LiveInSomeLocale =
        InvariantPublished + " AND (NOT EXISTS (SELECT 1 FROM parts p WHERE p.entry_id = e.id AND p.locale <> '') " +
        "OR EXISTS (SELECT 1 FROM parts p WHERE p.entry_id = e.id AND p.locale <> '' AND p.published_version_id IS NOT NULL))";

    private static string ScopeSql(EntryScope scope) => scope switch
    {
        EntryScope.Live => LiveInSomeLocale,
        EntryScope.Active => "e.lifecycle = 'active'",
        _ => "true",
    };

    public async ValueTask<IReadOnlyList<Guid>> GetEntryIdsAsync(string type, EntryScope scope, Guid? after, int limit, CancellationToken ct) =>
        await ListAsync(
            $"SELECT e.id FROM entries e WHERE e.type = $1 AND ($2::uuid IS NULL OR e.id > $2) AND {ScopeSql(scope)} ORDER BY e.id LIMIT $3",
            r => r.GetGuid(0), ct, Sql.Text(type), Sql.Uuid(after), Sql.Int(limit)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<Guid>> GetLivePagesAsync(string siteId, IReadOnlyCollection<string> types, Guid? after, int limit, CancellationToken ct) =>
        await ListAsync(
            $"SELECT e.id FROM entries e WHERE e.site_id = $1 AND e.type = ANY($2) AND ($3::uuid IS NULL OR e.id > $3) AND {LiveInSomeLocale} ORDER BY e.id LIMIT $4",
            r => r.GetGuid(0), ct, Sql.Text(siteId), Sql.TextArray(types), Sql.Uuid(after), Sql.Int(limit)).ConfigureAwait(false);

    public async ValueTask<long> CountEntriesAsync(string type, EntryScope scope, CancellationToken ct)
    {
        await using var command = await CommandAsync(ct, $"SELECT count(*) FROM entries e WHERE e.type = $1 AND {ScopeSql(scope)}", Sql.Text(type));
        return (long)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
    }

    public async ValueTask<bool> HasStoredValuesAsync(string type, string jsonPath, CancellationToken ct, Guid? entry = null)
    {
        await using var command = entry is { } id
            ? await CommandAsync(ct,
                """
                SELECT EXISTS (SELECT 1 FROM versions WHERE entry_id = $1 AND jsonb_path_exists(data, $2::jsonpath))
                    OR EXISTS (SELECT 1 FROM drafts WHERE entry_id = $1 AND jsonb_path_exists(data, $2::jsonpath))
                """,
                Sql.Uuid(id), Sql.Text(jsonPath))
            : await CommandAsync(ct,
            """
            SELECT EXISTS (SELECT 1 FROM versions v JOIN entries e ON e.id = v.entry_id WHERE e.type = $1 AND jsonb_path_exists(v.data, $2::jsonpath))
                OR EXISTS (SELECT 1 FROM drafts d JOIN entries e ON e.id = d.entry_id WHERE e.type = $1 AND jsonb_path_exists(d.data, $2::jsonpath))
            """,
            Sql.Text(type), Sql.Text(jsonPath));
        return (bool)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
    }

    public async ValueTask<bool> HasProjectedValuesAsync(string type, string jsonPath, CancellationToken ct)
    {
        await using var command = await CommandAsync(ct, 
            """
            SELECT EXISTS (SELECT 1 FROM published_documents d WHERE d.type = $1 AND jsonb_path_exists(d.doc, $2::jsonpath))
                OR EXISTS (SELECT 1 FROM draft_documents d WHERE d.type = $1 AND jsonb_path_exists(d.doc, $2::jsonpath))
            """,
            Sql.Text(type), Sql.Text(jsonPath));
        return (bool)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
    }

    public async ValueTask<IReadOnlyList<Guid>> GetEntriesWithLongTextAsync(string type, string key, int bytes, CancellationToken ct) =>
        await ListAsync(
            """
            SELECT DISTINCT entry_id FROM published_documents
            WHERE type = $1 AND jsonb_typeof(doc -> 'fields' -> $2) = 'string' AND octet_length(doc -> 'fields' ->> $2) > $3 ORDER BY entry_id
            """, r => r.GetGuid(0), ct, Sql.Text(type), Sql.Text(key), Sql.Int(bytes)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<Guid>> GetDuplicateValuesAsync(string type, string key, CancellationToken ct) =>
        await ListAsync(
            """
            WITH dup AS (
                SELECT site_id, locale, doc -> 'fields' -> $2 AS value FROM published_documents
                WHERE type = $1 AND jsonb_typeof(doc -> 'fields' -> $2) NOT IN ('null') AND doc -> 'fields' ->> $2 <> ''
                GROUP BY 1, 2, 3 HAVING count(DISTINCT entry_id) > 1
            )
            SELECT DISTINCT d.entry_id FROM published_documents d JOIN dup ON d.site_id IS NOT DISTINCT FROM dup.site_id AND d.locale = dup.locale
                AND d.doc -> 'fields' -> $2 = dup.value
            WHERE d.type = $1 ORDER BY d.entry_id
            """,
            r => r.GetGuid(0), ct, Sql.Text(type), Sql.Text(key)).ConfigureAwait(false);

    public async ValueTask<bool> HasStoredFieldAsync(string type, string key, CancellationToken ct)
    {
        await using var command = await CommandAsync(ct, 
            """
            SELECT EXISTS (SELECT 1 FROM versions v JOIN entries e ON e.id = v.entry_id WHERE e.type = $1 AND v.data ? $2)
                OR EXISTS (SELECT 1 FROM drafts d JOIN entries e ON e.id = d.entry_id WHERE e.type = $1 AND d.data ? $2)
            """,
            Sql.Text(type), Sql.Text(key));
        return (bool)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
    }

    public async ValueTask<IReadOnlyList<(Guid Entry, string? Locale, string? SchemaHash, string? ValuesJson)>> GetPublishedValuesAsync(
        string type, IReadOnlyCollection<string> keys, bool variants, Guid? after, int limit, CancellationToken ct) =>
        // The empty object is there to read a large version out of its TOAST table once, and not for each key.
        await ListAsync(
            """
            WITH page AS (
                SELECT e.id FROM entries e WHERE e.type = $1 AND e.lifecycle = 'active' AND ($3::uuid IS NULL OR e.id > $3) ORDER BY e.id LIMIT $4
            )
            SELECT page.id, p.locale, v.schema_hash,
                (SELECT jsonb_object_agg(k, d.data -> k) FROM (SELECT v.data || '{}'::jsonb AS data OFFSET 0) d, unnest($2::text[]) k WHERE d.data ? k)::text
            FROM page LEFT JOIN parts p ON p.entry_id = page.id AND ($5 OR p.locale = '') LEFT JOIN versions v ON v.id = p.published_version_id
            ORDER BY page.id, p.locale
            """,
            r => (r.GetGuid(0), r.GetText(1), r.GetText(2), r.GetText(3)), ct, Sql.Text(type), Sql.TextArray(keys), Sql.Uuid(after), Sql.Int(limit), Sql.Bool(variants)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<(Guid Entry, string Type, string? Site, string Locale)>> GetPublishedPartsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        if (ids.Count == 0)
        {
            return [];
        }
        // Without JIT: with statistics from before a large import the lookups are estimated far above what they cost, and compiling
        // the statement took longer than running it. One batch, one round trip.
        await using var batch = await BatchAsync(ct).ConfigureAwait(false);
        batch.BatchCommands.Add(new NpgsqlBatchCommand("SET LOCAL jit = off"));
        batch.BatchCommands.Add(new NpgsqlBatchCommand(PublishedPartsSql) { Parameters = { Sql.UuidArray(ids) } });
        await using var reader = await batch.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var parts = new List<(Guid, string, string?, string)>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            parts.Add((reader.GetGuid(0), reader.GetString(1), reader.GetText(2), reader.GetString(3)));
        }
        return parts;
    }

    /// <summary>Asked a page at a time, so each entry is looked up (OFFSET 0 keeps the lateral queries apart): a join reads both tables whole each time.</summary>
    private const string PublishedPartsSql =
        """
        SELECT i.id, e.type, e.site_id, p.locale FROM unnest($1) AS i(id)
        CROSS JOIN LATERAL (SELECT type, site_id, lifecycle, created_in FROM entries WHERE id = i.id OFFSET 0) e
        CROSS JOIN LATERAL (SELECT locale, published_version_id FROM parts WHERE entry_id = i.id OFFSET 0) p
        WHERE e.lifecycle = 'active' AND e.created_in IS NULL AND p.published_version_id IS NOT NULL
        """;

    public async ValueTask<IReadOnlyList<(Guid Entry, string? Site, string? ValuesJson, string? SchemaHash)>> GetSingletonCandidatesAsync(string type, IReadOnlyCollection<string> keys, CancellationToken ct) =>
        await ListAsync(
            """
            SELECT e.id, e.site_id,
                (SELECT jsonb_object_agg(k, coalesce(d.data, v.data, '{}'::jsonb) -> k)::text
                 FROM unnest($2::text[]) k WHERE coalesce(d.data, v.data, '{}'::jsonb) ? k),
                CASE WHEN d.entry_id IS NULL THEN v.schema_hash END
            FROM entries e
            JOIN parts p ON p.entry_id = e.id AND p.locale = ''
            LEFT JOIN versions v ON v.id = p.published_version_id
            LEFT JOIN drafts d ON d.entry_id = e.id AND d.locale = '' AND d.changeset_id IS NULL
            WHERE e.type = $1 AND e.lifecycle = 'active' AND e.created_in IS NULL
            ORDER BY e.id
            """,
            r => (r.GetGuid(0), r.GetText(1), r.GetText(2), r.GetText(3)), ct, Sql.Text(type), Sql.TextArray(keys)).ConfigureAwait(false);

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
            "SELECT e.id FROM entries e WHERE e.type = $1 AND e.lifecycle = 'active' AND (e.site_id IS NULL OR NOT e.site_id = ANY($2)) ORDER BY e.id",
            r => r.GetGuid(0), ct, Sql.Text(type), Sql.TextArray(sites)).ConfigureAwait(false);

    /// <summary>Whether a stored visibility value (<c>a|b&amp;c</c>) names the group <c>$1</c>.</summary>
    private static string NamesGroup(string column) => $"string_to_array(replace({column}, '&', '|'), '|') @> ARRAY[$1::text]";

    public async ValueTask<(IReadOnlyList<Guid> Entries, int Count)> GetEntriesNamingGroupAsync(string group, int limit, bool takenDown, CancellationToken ct)
    {
        var ids = await ListAsync(
            $"""
            SELECT e.id FROM entries e
            WHERE e.lifecycle = 'active' AND ({NamesGroup("e.visibility")} OR ({NamesGroup("e.effective_visibility")}{(takenDown ? "" : " AND EXISTS (SELECT 1 FROM published_documents d WHERE d.entry_id = e.id)")})
               OR EXISTS (SELECT 1 FROM changes c WHERE c.entry_id = e.id AND c.kind = 'visibility' AND {NamesGroup("c.payload ->> 'visibility'")}))
            ORDER BY e.id
            """,
            r => r.GetGuid(0), ct, Sql.Text(group)).ConfigureAwait(false);
        return ([.. ids.Take(limit)], ids.Count);
    }

    public async ValueTask<IReadOnlyList<string>> GetVisibilityValuesNamingAsync(string group, CancellationToken ct)
    {
        var vector = await HasVectorChunksAsync(ct).ConfigureAwait(false);
        return await ListAsync(
            $"""
            SELECT v FROM (
                SELECT visibility AS v FROM entries UNION SELECT effective_visibility FROM entries
                UNION SELECT visibility FROM versions WHERE visibility IS NOT NULL
                UNION SELECT visibility FROM published_documents UNION SELECT visibility FROM draft_documents UNION SELECT visibility FROM search_documents
                UNION SELECT payload ->> 'visibility' FROM changes WHERE kind = 'visibility'
                {(vector ? "UNION SELECT visibility FROM vector_chunks" : "")}
            ) x WHERE v IS NOT NULL AND {NamesGroup("v")} ORDER BY v
            """,
            r => r.GetString(0), ct, Sql.Text(group)).ConfigureAwait(false);
    }

    /// <summary>
    /// Whether the vector search package's chunks are in this database (<c>Aronia.Search.Vector</c> makes its tables at
    /// startup): a group rename rewrites their visibility with the rest, so a semantic search finds them at once.
    /// </summary>
    private async ValueTask<bool> HasVectorChunksAsync(CancellationToken ct) =>
        (await ListAsync("SELECT to_regclass('vector_chunks') IS NOT NULL", r => r.GetBoolean(0), ct).ConfigureAwait(false))[0];

    public async ValueTask ReplaceVisibilityValueAsync(string from, string to, CancellationToken ct)
    {
        if (await HasVectorChunksAsync(ct).ConfigureAwait(false))
        {
            await WriteAsync("UPDATE vector_chunks SET visibility = $2 WHERE visibility = $1", ct, Sql.Text(from), Sql.Text(to)).ConfigureAwait(false);
        }
        foreach (var sql in new[]
        {
            "UPDATE entries SET visibility = $2 WHERE visibility = $1",
            "UPDATE entries SET effective_visibility = $2 WHERE effective_visibility = $1",
            "UPDATE versions SET visibility = $2 WHERE visibility = $1",
            "UPDATE published_documents SET visibility = $2 WHERE visibility = $1",
            "UPDATE draft_documents SET visibility = $2 WHERE visibility = $1",
            "UPDATE search_documents SET visibility = $2 WHERE visibility = $1",
            "UPDATE changes SET payload = jsonb_set(payload, '{visibility}', to_jsonb($2::text)) WHERE kind = 'visibility' AND payload ->> 'visibility' = $1",
        })
        {
            await WriteAsync(sql, ct, Sql.Text(from), Sql.Text(to)).ConfigureAwait(false);
        }
    }

    public async ValueTask DropSearchDocumentsAsync(IReadOnlyCollection<string> types, CancellationToken ct)
    {
        // Indexed again from the documents by the search indexer (and the vector indexer) after schema.applied.
        await WriteAsync("DELETE FROM search_documents WHERE type = ANY($1)", ct, Sql.TextArray(types)).ConfigureAwait(false);
        await WriteAsync("DELETE FROM draft_search_documents WHERE type = ANY($1)", ct, Sql.TextArray(types)).ConfigureAwait(false);
        if (await HasVectorChunksAsync(ct).ConfigureAwait(false))
        {
            await WriteAsync("DELETE FROM vector_chunks WHERE type = ANY($1)", ct, Sql.TextArray(types)).ConfigureAwait(false);
        }
    }

    public async ValueTask RenameTokenGroupAsync(string from, string to, CancellationToken ct) =>
        await WriteAsync(
            """
            UPDATE api_tokens SET details = jsonb_set(details, '{groups}',
                (SELECT coalesce(jsonb_agg(DISTINCT CASE WHEN g = $1 THEN $2 ELSE g END), '[]'::jsonb) FROM jsonb_array_elements_text(details -> 'groups') AS g))
            WHERE jsonb_typeof(details -> 'groups') = 'array' AND details -> 'groups' ? $1
            """,
            ct, Sql.Text(from), Sql.Text(to)).ConfigureAwait(false);

    public async ValueTask RenameEventGroupAsync(string from, string to, CancellationToken ct) =>
        // A group's key is letters and digits, so quoted it is a whole name.
        await WriteAsync(
            """
            UPDATE events SET payload = payload || (
                SELECT jsonb_object_agg(key, replace(value::text, '"' || $1 || '"', '"' || $2 || '"')::jsonb) FROM jsonb_each(payload)
                WHERE key IN ('visibility', 'effective', 'previous'))
            WHERE type = 'entry.visibilityChanged'
              AND strpos(concat(payload -> 'visibility', payload -> 'effective', payload -> 'previous'), '"' || $1 || '"') > 0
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
    /// The stored type, own visibility and placement parent of these entries and every placed ancestor, one lookup per row.
    /// Each row is looked up on its own (OFFSET 0 keeps the lateral queries apart): without it the planner estimates the
    /// recursion far above its rows and joins by scanning both tables at every level.
    /// </summary>
    internal const string VisibilitySourcesSql =
        """
        WITH RECURSIVE chain (id, type, visibility, parent_id) AS (
            SELECT e.id, e.type, e.visibility, p.parent_id FROM unnest($1) AS i(id)
            CROSS JOIN LATERAL (SELECT id, type, visibility FROM entries WHERE id = i.id OFFSET 0) e
            LEFT JOIN LATERAL (SELECT parent_id FROM placements WHERE entry_id = i.id OFFSET 0) p ON true
            UNION
            SELECT e.id, e.type, e.visibility, p.parent_id FROM chain c
            CROSS JOIN LATERAL (SELECT id, type, visibility FROM entries WHERE id = c.parent_id OFFSET 0) e
            LEFT JOIN LATERAL (SELECT parent_id FROM placements WHERE entry_id = c.parent_id OFFSET 0) p ON true
        )
        SELECT id, type, visibility, parent_id FROM chain
        """;

    public async ValueTask<IReadOnlyList<(Guid Entry, string Type, string Visibility, Guid? ParentId)>> GetVisibilitySourcesAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        if (ids.Count == 0)
        {
            return [];
        }
        // Without JIT: the planner guesses far more rows for the recursion than it has, whatever the statistics, and
        // compiling the statement takes longer than running it. One batch, one round trip.
        await using var batch = await BatchAsync(ct).ConfigureAwait(false);
        batch.BatchCommands.Add(new NpgsqlBatchCommand("SET LOCAL jit = off"));
        batch.BatchCommands.Add(new NpgsqlBatchCommand(VisibilitySourcesSql) { Parameters = { Sql.UuidArray(ids) } });
        await using var reader = await batch.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<(Guid, string, string, Guid?)>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add((reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetUuid(3)));
        }
        return rows;
    }

    public async ValueTask RenameTypeKeyAsync(string from, string to, CancellationToken ct)
    {
        TouchFindKeyType(from);
        TouchFindKeyType(to);
        await WriteAsync("UPDATE entries SET type = $2 WHERE type = $1", ct, Sql.Text(from), Sql.Text(to)).ConfigureAwait(false);
        foreach (var table in new[] { "published_documents", "draft_documents" })
        {
            await WriteAsync(
                $$"""
                UPDATE {{table}} SET type = $2, doc = jsonb_set(doc, '{type}', to_jsonb($2::text)),
                       etag = {{EtagOf("jsonb_set(doc, '{type}', to_jsonb($2::text))")}}
                WHERE type = $1
                """,
                ct, Sql.Text(from), Sql.Text(to)).ConfigureAwait(false);
        }
        // A search of some types filters on its search documents' own (and chunks'), before the indexer has seen the plan. An indexer that writes
        // the same rows now can end in a deadlock with this: Postgres stops one of the two, and either runs again.
        foreach (var table in new[] { "search_documents", "draft_search_documents" })
        {
            await WriteAsync($"UPDATE {table} SET type = $2 WHERE type = $1", ct, Sql.Text(from), Sql.Text(to)).ConfigureAwait(false);
        }
        if (await HasVectorChunksAsync(ct).ConfigureAwait(false))
        {
            await WriteAsync("UPDATE vector_chunks SET type = $2 WHERE type = $1", ct, Sql.Text(from), Sql.Text(to)).ConfigureAwait(false);
        }
        // Anchor keys name the type of a reference prefix (ref:{type}.{field}) and the settings type of a mount.
        foreach (var table in new[] { "routes", "draft_routes" })
        {
            foreach (var prefix in new[] { "ref:", "mount:" })
            {
                await WriteAsync(
                    $"UPDATE {table} SET anchor_key = $3 || $2 || substr(anchor_key, length($3 || $1) + 1) WHERE anchor_key LIKE $3 || $1 || '.%'",
                    ct, Sql.Text(from), Sql.Text(to), Sql.Text(prefix)).ConfigureAwait(false);
            }
        }
    }

    public async ValueTask<IReadOnlyList<Guid>> PruneFieldAsync(string type, string key, CancellationToken ct)
    {
        TouchFindKeyType(type);
        var pruned = await ListAsync(
            """
            UPDATE drafts d SET data = d.data - $2, changed_fields = array_remove(d.changed_fields, $2), bases = d.bases - $2,
                   field_revisions = CASE WHEN d.field_revisions IS NULL THEN NULL ELSE d.field_revisions - $2 END
            FROM entries e WHERE e.id = d.entry_id AND e.type = $1 AND (d.data ? $2 OR $2 = ANY(d.changed_fields))
            RETURNING d.entry_id
            """,
            r => r.GetGuid(0), ct, Sql.Text(type), Sql.Text(key)).ConfigureAwait(false);
        await WriteAsync(
            """
            DELETE FROM reference_index x USING entries e
            WHERE e.id = x.from_entry_id AND e.type = $1 AND (x.field_path = $2 OR x.field_path LIKE $2 || '.%' OR x.field_path LIKE $2 || '[%')
            """,
            ct, Sql.Text(type), Sql.Text(key)).ConfigureAwait(false);
        return pruned;
    }

    public async ValueTask<IReadOnlyList<Guid>> PruneTypeAsync(string type, CancellationToken ct)
    {
        TouchFindKeyType(type);
        foreach (var sql in new[]
        {
            "DELETE FROM published_documents WHERE type = $1",
            "DELETE FROM draft_documents WHERE type = $1",
            "DELETE FROM draft_routes x USING entries e WHERE e.id = x.entry_id AND e.type = $1",
        })
        {
            await WriteAsync(sql, ct, Sql.Text(type)).ConfigureAwait(false);
        }
        return await ListAsync("DELETE FROM drafts x USING entries e WHERE e.id = x.entry_id AND e.type = $1 RETURNING x.entry_id", r => r.GetGuid(0), ct, Sql.Text(type))
            .ConfigureAwait(false);
    }

    public async ValueTask SetSingletonKeysAsync(IReadOnlyList<Guid> entries, IReadOnlyList<string?> keys, CancellationToken ct) =>
        await WriteAsync(
            "UPDATE entries e SET singleton_key = k.key FROM unnest($1::uuid[], $2::text[]) AS k(id, key) WHERE e.id = k.id",
            ct, Sql.UuidArray(entries), new NpgsqlParameter { Value = keys.Select(k => (object?)k ?? DBNull.Value).ToArray(), NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Text }).ConfigureAwait(false);
}
