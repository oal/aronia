using Aronia.Content;
using Aronia.Json;
using Npgsql;
using NpgsqlTypes;
using Aronia.Storage;

namespace Aronia.Postgres;

// Placements, routes, anchors, redirects, singletons and draft routes (docs/spec/05-storage.md, ADR 0016). Routes are
// read with full paths: an anchored row's stored rest is joined to its anchor's path.
internal sealed partial class PostgresContentStore
{
    private const string PlacementUntil = "(SELECT jsonb_agg(jsonb_build_array(p.locale, p.publish_until::text))::text FROM parts p WHERE p.entry_id = placements.entry_id AND p.publish_until IS NOT NULL)";
    private const string PlacementColumns = "entry_id, parent_id, sort_key, site_id, tree_path, " + PlacementUntil;

    private static PlacementRow MapPlacement(NpgsqlDataReader r) =>
        new(r.GetGuid(0), r.GetUuid(1), r.GetString(2), r.GetString(3))
        {
            TreePath = r.GetString(4),
            PublishUntilTimes = StoredPublishUntil.Parse(r.GetText(5)),
        };

    public ValueTask<PlacementRow?> GetPlacementAsync(Guid entryId, CancellationToken ct) =>
        SingleAsync($"SELECT {PlacementColumns} FROM placements WHERE entry_id = $1", MapPlacement, ct, Sql.Uuid(entryId));

    public async ValueTask<IReadOnlyList<PlacementRow>> GetPlacementsAsync(IReadOnlyCollection<Guid> entryIds, CancellationToken ct) =>
        entryIds.Count == 0 ? [] : await ListAsync($"SELECT {PlacementColumns} FROM placements WHERE entry_id = ANY($1)", MapPlacement, ct, Sql.UuidArray(entryIds)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<PlacementRow>> GetChildPlacementsAsync(string siteId, Guid? parentId, CancellationToken ct) =>
        await ListAsync(
            $"SELECT {PlacementColumns} FROM placements WHERE site_id = $1 AND parent_id IS NOT DISTINCT FROM $2 ORDER BY sort_key, entry_id",
            MapPlacement, ct, Sql.Text(siteId), Sql.Uuid(parentId)).ConfigureAwait(false);

    public async ValueTask UpsertPlacementAsync(PlacementRow placement, CancellationToken ct) =>
        await UpsertPlacementAsync(placement, await GetPlacementAsync(placement.EntryId, ct).ConfigureAwait(false), ct).ConfigureAwait(false);

    public async ValueTask UpsertPlacementAsync(PlacementRow placement, PlacementRow? old, CancellationToken ct)
    {
        // A page with a placement has no tree_parent in its find keys.
        TouchFindKeys(placement.EntryId);
        await WriteAsync(
            "INSERT INTO placements (entry_id, parent_id, sort_key, site_id, tree_path) VALUES ($1, $2, $3, $4, $5) " +
            "ON CONFLICT (entry_id) DO UPDATE SET parent_id = EXCLUDED.parent_id, sort_key = EXCLUDED.sort_key, site_id = EXCLUDED.site_id, tree_path = EXCLUDED.tree_path",
            ct, Sql.Uuid(placement.EntryId), Sql.Uuid(placement.ParentId), Sql.Text(placement.SortKey), Sql.Text(placement.SiteId), Sql.Text(placement.TreePath)).ConfigureAwait(false);
        // The page's published documents carry its placement in every locale (the tree's index on published_documents).
        await WriteAsync(
            "UPDATE published_documents SET parent_id = $2, sort_key = $3 WHERE entry_id = $1 AND site_id = $4 AND (parent_id, sort_key) IS DISTINCT FROM ($2, $3)",
            ct, Sql.Uuid(placement.EntryId), Sql.Uuid(placement.ParentId), Sql.Text(placement.SortKey), Sql.Text(placement.SiteId)).ConfigureAwait(false);
        if (old is not null && old.TreePath != placement.TreePath)
        {
            // The subtree moves with the page.
            await WriteAsync(MoveSubtreePlacementsSql, ct, Sql.Text(old.TreePath), Sql.Text(placement.TreePath)).ConfigureAwait(false);
        }
    }

    internal const string MoveSubtreePlacementsSql =
        "UPDATE placements SET tree_path = $2 || substr(tree_path, length($1) + 1) WHERE tree_path ~>=~ ($1 || '/') AND tree_path ~<~ ($1 || '0')";

    public async ValueTask DeletePlacementAsync(Guid entryId, CancellationToken ct)
    {
        TouchFindKeys(entryId);
        await WriteAsync("DELETE FROM placements WHERE entry_id = $1", ct, Sql.Uuid(entryId)).ConfigureAwait(false);
        await WriteAsync("UPDATE published_documents SET parent_id = NULL, sort_key = NULL WHERE entry_id = $1 AND sort_key IS NOT NULL", ct, Sql.Uuid(entryId)).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyList<Guid>> GetRoutedChildrenAsync(Guid entryId, string siteId, string locale, CancellationToken ct) =>
        await ListAsync(
            "SELECT p.entry_id FROM placements p JOIN routes r ON r.entry_id = p.entry_id AND r.kind = 'canonical' AND r.site_id = $2 AND r.locale = $3 " +
            "WHERE p.parent_id = $1 ORDER BY p.sort_key",
            r => r.GetGuid(0), ct, Sql.Uuid(entryId), Sql.Text(siteId), Sql.Text(locale)).ConfigureAwait(false);

    public async ValueTask<bool> HasEntriesAsync(CancellationToken ct)
    {
        await using var command = await CommandAsync(ct, "SELECT EXISTS (SELECT 1 FROM entries)");
        return (bool)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
    }

    public async ValueTask<ILookup<Guid, Guid>> GetRoutedChildrenAsync(IReadOnlyCollection<Guid> entryIds, string siteId, string locale, CancellationToken ct)
    {
        if (entryIds.Count == 0)
        {
            return Array.Empty<(Guid, Guid)>().ToLookup(x => x.Item1, x => x.Item2);
        }
        var rows = await ListAsync(
            "SELECT p.parent_id, p.entry_id FROM placements p JOIN routes r ON r.entry_id = p.entry_id AND r.kind = 'canonical' AND r.site_id = $2 AND r.locale = $3 " +
            "WHERE p.parent_id = ANY($1) ORDER BY p.parent_id, p.sort_key, p.entry_id",
            r => (Parent: r.GetGuid(0), Child: r.GetGuid(1)), ct, Sql.UuidArray(entryIds), Sql.Text(siteId), Sql.Text(locale)).ConfigureAwait(false);
        return rows.ToLookup(x => x.Parent, x => x.Child);
    }

    public async ValueTask<(long Entries, long LastEvent, long Events)> GetResetStateAsync(bool lockForReset, CancellationToken ct)
    {
        if (lockForReset)
        {
            // The locks the TRUNCATE takes anyway, taken before the state the confirm token binds to is read.
            await using var lockTables = await CommandAsync(ct, "LOCK TABLE entries, events IN ACCESS EXCLUSIVE MODE");
            await lockTables.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await using var command = await CommandAsync(ct, "SELECT (SELECT count(*) FROM entries), (SELECT coalesce(max(position), 0) FROM events), (SELECT count(*) FROM events)");
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        await reader.ReadAsync(ct).ConfigureAwait(false);
        return (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2));
    }

    public async ValueTask<long> ResetContentAsync(CancellationToken ct)
    {
        await using var count = await CommandAsync(ct, "SELECT count(*) FROM entries");
        var entries = (long)(await count.ExecuteScalarAsync(ct).ConfigureAwait(false) ?? 0L);
        await WriteAsync("""
            TRUNCATE draft_leases, presence, comment_replies, comments, reference_index, search_documents, draft_search_documents, draft_routes, draft_documents, overlay_documents, overlay_routes, version_overlays,
                changeset_reviews, changeset_authors, changes, published_documents, routes, placements, draft_places,
                drafts, versions, parts, entries, entry_find_keys, changesets, events, runs, run_plans, content_migrations, idempotency_keys, consumers, handler_failures
            """, ct).ConfigureAwait(false);
        _findKeysTouched.Clear();
        _findKeyTitlesTouched.Clear();
        _findKeyTypesTouched.Clear();
        _findKeySitesTouched.Clear();
        _findKeyTreeTypesTouched.Clear();
        return entries;
    }

    // entries.find (docs/spec/06-api.md#finding-entries): one statement per page. Sorted by last edit or title it walks
    // entry_find_keys, so a page of one type is an index range plus the page (in a changeset's view, plus
    // the changeset's own entries); newest or oldest first walks the entries. The layer's drafts are those with changeset_id IS NOT
    // DISTINCT FROM $5 (null: the shared drafts). An entry's statuses come from its parts: for a type with variants each
    // variant (live when it and the invariant part are published), otherwise the invariant part.

    private const string FindStatuses = """
        SELECT p.locale,
               inv.published_version_id IS NOT NULL AND (p.locale = '' OR p.published_version_id IS NOT NULL) AS live,
               EXISTS (SELECT 1 FROM drafts d WHERE d.entry_id = p.entry_id AND d.locale IN (p.locale, '') AND d.changeset_id IS NOT DISTINCT FROM $5
                       AND cardinality(d.changed_fields) > 0) AS changed,
               p.locale = '' OR p.published_version_id IS NOT NULL
                   OR EXISTS (SELECT 1 FROM drafts d WHERE d.entry_id = p.entry_id AND d.locale = p.locale AND d.changeset_id IS NOT DISTINCT FROM $5) AS present
        FROM parts p JOIN parts inv ON inv.entry_id = p.entry_id AND inv.locale = ''
        WHERE p.entry_id = e.id AND (p.locale <> '') = (e.type = ANY ($8))
        """;

    private const string FindLocaleMatch = "($7::text IS NULL OR st.locale = $7 OR (st.locale = '' AND (e.site_id IS NULL OR e.site_id = ANY ($9))))";

    private static string FindLastEdit(string entry) => $"""
        SELECT w.at, w.by FROM (
            SELECT d.updated_at AS at, d.updated_by AS by FROM drafts d WHERE d.entry_id = {entry}.id AND d.changeset_id IS NOT DISTINCT FROM $5
            UNION ALL
            SELECT v.created_at, v.actor FROM parts p JOIN versions v ON v.id = p.published_version_id WHERE p.entry_id = {entry}.id
        ) w ORDER BY w.at DESC LIMIT 1
        """;

    /// <summary>
    /// In a changeset's view (<c>$5</c>), whether the entry <paramref name="id"/> reads from its shared draft: the
    /// changeset holds no draft of it, records neither its deletion nor its unpublishing, and it was never published
    /// (FindEntriesHandler.LoadForSummary).
    /// </summary>
    private static string FindReadsShared(string id) => $"""
        $5::uuid IS NOT NULL AND NOT EXISTS (SELECT 1 FROM drafts x WHERE x.entry_id = {id} AND x.changeset_id = $5)
        AND NOT EXISTS (SELECT 1 FROM changes xc WHERE xc.entry_id = {id} AND xc.changeset_id = $5 AND xc.kind IN ('delete', 'unpublish'))
        AND EXISTS (SELECT 1 FROM parts pi WHERE pi.entry_id = {id} AND pi.locale = '' AND pi.first_published_at IS NULL)
        """;

    /// <summary>
    /// The locale an entry of the walk is summarised in when none is asked for: its default (<c>dl.locale</c>) when it has a
    /// variant there in the view, else the first it has (FindEntriesHandler.SummaryLocale, refresh_entry_find_keys).
    /// </summary>
    private static readonly string FindFirstLocale = $"""
        SELECT p.locale FROM parts p
        WHERE p.entry_id = e.id AND p.locale <> '' AND e.type = ANY ($8)
          AND (p.published_version_id IS NOT NULL
               OR EXISTS (SELECT 1 FROM drafts d WHERE d.entry_id = e.id AND d.locale = p.locale
                          AND (d.changeset_id IS NOT DISTINCT FROM $5 OR (d.changeset_id IS NULL AND {FindReadsShared("e.id")}))))
        ORDER BY p.locale = dl.locale DESC, p.locale COLLATE "C" LIMIT 1
        """;

    /// <summary>
    /// In a changeset's view, the title in <paramref name="locale"/> of an entry the changeset drafts but has no draft
    /// document of there: it drafts one part, and the other is neither published nor drafted (a variant of an entry never
    /// published, without its shared fields). As the row reads it (PartState.RawCurrent, EntryLoader.Title): the first of
    /// the type's title fields with a value, each from the variant, else the invariant part; the draft's value when the
    /// draft changed the field, else the published or last published version's.
    /// </summary>
    private static string FindUnprojectedTitle(string locale, string changeset = "$5", string types = "$24", string fields = "$25") => $"""
        SELECT tv.value FROM unnest({types}::text[], {fields}::text[]) WITH ORDINALITY AS tf(type, field, n)
        CROSS JOIN LATERAL (
            SELECT held.data ->> tf.field AS value, jsonb_typeof(held.data -> tf.field) AS kind FROM parts tp
            LEFT JOIN drafts td ON td.entry_id = tp.entry_id AND td.locale = tp.locale AND td.changeset_id = {changeset}
            CROSS JOIN LATERAL (
                SELECT CASE WHEN tf.field = ANY (td.changed_fields) THEN td.data
                            WHEN tp.published_version_id IS NOT NULL THEN (SELECT tv.data FROM versions tv WHERE tv.id = tp.published_version_id)
                            ELSE (SELECT tv.data FROM versions tv WHERE tv.entry_id = tp.entry_id AND tv.locale = tp.locale AND tv.kind = 'published'
                                  ORDER BY tv.number DESC LIMIT 1) END AS data
            ) held
            WHERE tp.entry_id = e.id AND tp.locale IN ({locale}, '') AND held.data ? tf.field
            ORDER BY tp.locale DESC LIMIT 1
        ) tv
        WHERE tf.type = e.type AND tv.kind = 'string' AND btrim(tv.value, E' \t\n\r') <> ''
          AND EXISTS (SELECT 1 FROM drafts td WHERE td.entry_id = e.id AND td.changeset_id = {changeset})
          AND NOT EXISTS (SELECT 1 FROM draft_documents dd WHERE dd.layer_id = {changeset} AND dd.entry_id = e.id AND ({locale} = '' OR dd.locale = {locale}))
        ORDER BY tf.n LIMIT 1
        """;

    /// <summary>Whether a part the changeset drafts of an entry is titled so (<c>$4</c>) without a draft document there: as draft documents are matched, in any of its locales.</summary>
    private static string FindUnprojectedMatch(EntryFindQuery query) => $"""
        EXISTS (SELECT 1 FROM drafts ud WHERE ud.entry_id = e.id AND ud.changeset_id = $5 AND ({FindUnprojectedTitle("ud.locale")}) ILIKE {(query.EveryPattern ? "ALL" : "ANY")} ($4))
        """;

    /// <summary>
    /// The document title key and the summary locale for an entry in the view. A document source is chosen by whether
    /// a non-tombstone document exists, never by whether its title is null: a draft document whose title is null keeps
    /// the draft as the source and sorts untitled. <c>has_doc</c> is true when a document supplies the title, even if
    /// its key is null; otherwise the key comes from <c>title_keys</c>. In a changeset's view an entry that reads from
    /// its shared draft takes that draft document. A type without variants uses its own default locale, not the
    /// requested locale.
    /// </summary>
    private static readonly string FindTitleKey = $"""
        SELECT CASE
            WHEN dd.found THEN nullif(dd.key, '!!')
            WHEN pd.found THEN nullif(pd.key, '!!')
            WHEN sd.found THEN nullif(sd.key, '!!')
        END COLLATE "C" AS key,
        coalesce(dd.found, false) OR coalesce(pd.found, false) OR coalesce(sd.found, false) AS has_doc,
        l.locale
        FROM (SELECT coalesce((SELECT s.d FROM unnest($18::text[], $19::text[]) AS s(id, d) WHERE s.id = e.site_id), $20) AS locale) dl
        CROSS JOIN LATERAL (SELECT coalesce(CASE WHEN e.type = ANY ($8) THEN $17 END, ({FindFirstLocale}), dl.locale) AS locale) l
        LEFT JOIN LATERAL (
            SELECT true AS found, d.sort_keys ->> 'sys.title' AS key
            FROM draft_documents d
            WHERE d.layer_id = coalesce($5, $21) AND d.entry_id = e.id AND d.locale = l.locale AND NOT d.tombstone
            ORDER BY d.site_id LIMIT 1
        ) dd ON true
        LEFT JOIN LATERAL (
            SELECT true AS found, d.sort_keys ->> 'sys.title' AS key
            FROM published_documents d
            WHERE d.entry_id = e.id AND d.locale = l.locale
            ORDER BY d.site_id LIMIT 1
        ) pd ON true
        LEFT JOIN LATERAL (
            SELECT true AS found, d.sort_keys ->> 'sys.title' AS key
            FROM draft_documents d
            WHERE {FindReadsShared("e.id")} AND d.layer_id = $21 AND d.entry_id = e.id AND d.locale = l.locale AND NOT d.tombstone
            ORDER BY d.site_id LIMIT 1
        ) sd ON true
        """;

    /// <summary>The key map made in C# from the unprojected titles read before a changeset's title sort.</summary>
    private static string TitleKeysCte => """
        title_keys AS MATERIALIZED (
            SELECT entry_id, locale, key FROM jsonb_to_recordset($26::jsonb) AS k(entry_id uuid, locale text, key text)
        ),
        """;

    /// <summary>
    /// The filters on what an entry holds (its id is <paramref name="id"/>): a title text, who last edited it, an asset's media type.
    /// A title text is looked for in the documents titles are read from (<see cref="FindTitleKey"/>). What is asked about a document names
    /// that document's entry, never <paramref name="id"/>: Postgres can then hash the documents once instead of looking them up for each entry.
    /// </summary>
    private static string FindContentFilters(EntryFindQuery query, string id, bool editedBy = true, string unprojected = "false")
    {
        var some = query.EveryPattern ? "ALL" : "ANY";
        return $"""
        AND ($4::text[] IS NULL{(query.Words is null ? "" : $" OR {id} IN (SELECT w.entry_id FROM worded w)")}
             OR EXISTS (SELECT 1 FROM draft_documents d
                        WHERE d.entry_id = {id} AND d.layer_id = coalesce($5, $21) AND NOT d.tombstone
                          AND coalesce(d.head -> 'sys' ->> 'title', '') ILIKE {some} ($4))
             OR EXISTS (SELECT 1 FROM published_documents d
                        WHERE d.entry_id = {id}
                          AND coalesce(d.head -> 'sys' ->> 'title', '') ILIKE {some} ($4)
                          AND NOT EXISTS (SELECT 1 FROM draft_documents x
                                          WHERE x.entry_id = d.entry_id AND x.layer_id = coalesce($5, $21) AND x.locale = d.locale AND NOT x.tombstone))
             OR EXISTS (SELECT 1 FROM draft_documents d
                        WHERE d.entry_id = {id} AND d.layer_id = $21 AND NOT d.tombstone AND {FindReadsShared("d.entry_id")}
                          AND coalesce(d.head -> 'sys' ->> 'title', '') ILIKE {some} ($4)
                          AND NOT EXISTS (SELECT 1 FROM draft_documents x
                                          WHERE x.entry_id = d.entry_id AND x.layer_id = $5 AND x.locale = d.locale AND NOT x.tombstone)
                          AND NOT EXISTS (SELECT 1 FROM published_documents x WHERE x.entry_id = d.entry_id AND x.locale = d.locale))
             OR {unprojected})
        AND ({(editedBy ? "" : "true OR ")}$10::text IS NULL
             OR EXISTS (SELECT 1 FROM drafts d WHERE d.entry_id = {id} AND d.changeset_id IS NOT DISTINCT FROM $5 AND d.updated_by ->> 'id' = $10)
             OR EXISTS (SELECT 1 FROM parts p JOIN versions v ON v.id = p.published_version_id
                        WHERE p.entry_id = {id} AND v.actor ->> 'id' = $10
                          AND NOT EXISTS (SELECT 1 FROM drafts d WHERE d.entry_id = p.entry_id AND d.locale = p.locale AND d.changeset_id IS NOT DISTINCT FROM $5)))
        AND ($12::text IS NULL
             OR EXISTS (SELECT 1 FROM parts p
                        LEFT JOIN versions v ON v.id = p.published_version_id
                        LEFT JOIN drafts d ON d.entry_id = p.entry_id AND d.locale = p.locale AND d.changeset_id IS NOT DISTINCT FROM $5
                        LEFT JOIN drafts sd ON sd.entry_id = p.entry_id AND sd.locale = p.locale AND sd.changeset_id IS NULL AND {FindReadsShared("p.entry_id")}
                        CROSS JOIN unnest($11::text[]) AS bf(key)
                        WHERE p.entry_id = {id}
                          AND lower((CASE WHEN sd.entry_id IS NOT NULL THEN sd.data
                                          WHEN d.entry_id IS NOT NULL AND (v.id IS NULL OR bf.key = ANY (d.changed_fields)) THEN d.data ELSE v.data END)
                                    -> bf.key ->> 'mediaType') LIKE $12))
        {(query.PublishUntilFailed is null ? "" : $"""
        AND {(query.PublishUntilFailed == true ? "" : "NOT ")}EXISTS (SELECT 1 FROM parts p
                    WHERE p.entry_id = {id} AND p.publish_until IS NOT NULL AND p.publish_until_failure IS NOT NULL)
        """)}
        """;
    }

    /// <summary>The earliest publish of a scheduled changeset that changes the entry <paramref name="entry"/>.</summary>
    private static string FindScheduledAt(string entry) => $"""
        SELECT min(c.publish_at) AS at FROM changesets c
        WHERE c.state = 'scheduled'
          AND (c.id IN (SELECT d.changeset_id FROM drafts d WHERE d.entry_id = {entry} AND d.changeset_id IS NOT NULL)
               OR c.id IN (SELECT ch.changeset_id FROM changes ch WHERE ch.entry_id = {entry}))
        """;

    /// <summary>The statuses entry_find_keys holds (scheduled is a changeset's, deleted the entry's lifecycle).</summary>
    private static bool IsKeyedStatus(string? status) => status is "draft" or "published" or "changed";

    public async ValueTask<IReadOnlyList<EntryFindRow>> FindEntriesAsync(EntryFindQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        // What this transaction wrote is in the keys before it reads them.
        await RefreshFindKeysAsync(ct).ConfigureAwait(false);
        var titleKeys = query.Sort == EntrySorts.Title && query.Changeset is not null ? await ReadTitleKeysAsync(query, ct).ConfigureAwait(false) : "[]";
        // Without JIT: a changeset's walk of its own entries is estimated far above what it costs, and compiling the
        // statement took about 20 ms a page. One batch, one round trip.
        await using var batch = await BatchAsync(ct).ConfigureAwait(false);
        batch.BatchCommands.Add(new NpgsqlBatchCommand("SET LOCAL jit = off"));
        var find = new NpgsqlBatchCommand(FindSql(query));
        find.Parameters.AddRange(FindParameters(query, titleKeys));
        batch.BatchCommands.Add(find);
        await using var reader = await batch.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (reader.FieldCount == 0 && await reader.NextResultAsync(ct).ConfigureAwait(false))
        {
        }
        var rows = new List<EntryFindRow>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(new EntryFindRow(reader.GetGuid(0), reader.GetTime(1), reader.GetTime(2), reader.GetActor(3), reader.GetText(4), reader.GetTimeOrNull(5)));
        }
        return rows;
    }

    /// <summary>
    /// The keys of the titles a changeset's view computes without a draft document (docs/spec/06-api.md#finding-entries),
    /// read in one statement and made in C#: the walk passes them to the statement that sorts the page.
    /// </summary>
    private async ValueTask<string> ReadTitleKeysAsync(EntryFindQuery query, CancellationToken ct)
    {
        var changeset = query.Changeset!.Value;
        var keys = new System.Text.Json.Nodes.JsonArray();
        // As a batch without JIT, like the page statement: its estimate over the changeset's members can reach jit_above_cost.
        await using var batch = await BatchAsync(ct).ConfigureAwait(false);
        batch.BatchCommands.Add(new NpgsqlBatchCommand("SET LOCAL jit = off"));
        var read = new NpgsqlBatchCommand($"""
            WITH members AS MATERIALIZED (
                SELECT d.entry_id FROM drafts d WHERE d.changeset_id = $1
                UNION SELECT ch.entry_id FROM changes ch WHERE ch.changeset_id = $1
                UNION SELECT dd.entry_id FROM draft_documents dd WHERE dd.layer_id = $1
                UNION SELECT e.id FROM entries e WHERE e.created_in = $1
            ),
            targets AS MATERIALIZED (
                SELECT e.id, e.type,
                       coalesce((SELECT s.default_locale FROM sites s WHERE s.id = e.site_id),
                                (SELECT s.default_locale FROM sites s WHERE s.ordinal IS NOT NULL ORDER BY s.ordinal LIMIT 1)) AS site_locale
                FROM members m JOIN entries e ON e.id = m.entry_id
            ),
            locales AS MATERIALIZED (
                SELECT DISTINCT locale FROM (
                    SELECT p.locale AS locale FROM parts p WHERE p.entry_id IN (SELECT id FROM targets) AND p.locale <> ''
                    UNION SELECT site_locale FROM targets WHERE site_locale IS NOT NULL
                    UNION SELECT $2::text WHERE $2::text IS NOT NULL
                    UNION SELECT dd.locale FROM draft_documents dd WHERE dd.layer_id = $1 AND dd.entry_id IN (SELECT id FROM targets) AND dd.locale <> ''
                    UNION SELECT pd.locale FROM published_documents pd WHERE pd.entry_id IN (SELECT id FROM targets) AND pd.locale <> ''
                ) x
            )
            SELECT x.entry_id, x.locale, x.title FROM (
                SELECT e.id AS entry_id, l.locale, ({FindUnprojectedTitle("l.locale", "$1", "$3", "$4")}) AS title
                FROM targets e CROSS JOIN locales l
                WHERE EXISTS (SELECT 1 FROM drafts td WHERE td.entry_id = e.id AND td.changeset_id = $1)
                  AND NOT EXISTS (SELECT 1 FROM draft_documents dd WHERE dd.layer_id = $1 AND dd.entry_id = e.id AND (l.locale = '' OR dd.locale = l.locale))
            ) x WHERE x.title IS NOT NULL
            """);
        read.Parameters.Add(Sql.Uuid(changeset));
        read.Parameters.Add(Sql.Text(query.TitleLocale));
        read.Parameters.Add(Sql.TextArray([.. query.TitleFields.Select(f => f.Type)]));
        read.Parameters.Add(Sql.TextArray([.. query.TitleFields.Select(f => f.Field)]));
        batch.BatchCommands.Add(read);
        await using var reader = await batch.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (reader.FieldCount == 0 && await reader.NextResultAsync(ct).ConfigureAwait(false))
        {
        }
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var (id, locale, title) = (reader.GetGuid(0), reader.GetString(1), reader.GetText(2));
            if (title is not null && DocumentSortKeys.TitleKey(title, locale) is { } key)
            {
                keys.Add((System.Text.Json.Nodes.JsonNode)new System.Text.Json.Nodes.JsonObject
                {
                    ["entry_id"] = id.ToString(),
                    ["locale"] = locale,
                    ["key"] = key,
                });
            }
        }
        return keys.ToJsonString();
    }

    /// <summary>The statement that finds a page: the walk over the keys by last edit or title, else over entries.</summary>
    internal static string FindSql(EntryFindQuery query) =>
        query.Sort is EntrySorts.UpdatedAt or EntrySorts.Title ? FindByKeysSql(query) : FindByEntriesSql(query);

    internal static NpgsqlParameter[] FindParameters(EntryFindQuery query, string titleKeys = "[]")
    {
        var sites = query.DefaultLocales.Keys.ToList();
        var parameters = new List<NpgsqlParameter>
        {
            query.Types is null ? Sql.NullTextArray() : Sql.TextArray(query.Types), Sql.Text(query.SiteId), Sql.Text(query.Deleted ? "deleted" : "active"),
            query.TitlePatterns is null ? Sql.NullTextArray() : Sql.TextArray(query.TitlePatterns), Sql.Uuid(query.Changeset), Sql.Text(query.Status), Sql.Text(query.Locale), Sql.TextArray(query.VariantTypes),
            Sql.TextArray(query.SitesWithLocale), Sql.Text(query.EditedBy), Sql.TextArray(query.BlobFields), Sql.Text(query.MediaTypePattern),
            Sql.Time(query.After?.At), Sql.Text(query.After?.Title), Sql.Uuid(query.After?.Id), Sql.Int(query.Limit), Sql.Text(query.TitleLocale),
            Sql.TextArray(sites), Sql.TextArray(sites.Select(s => query.DefaultLocales[s])), Sql.Text(query.SharedDefaultLocale),
            Sql.Uuid(Guid.Empty) /* the shared layer's id (ChangesetRules.SharedLayer) */,
            Sql.Text(query.Types is { Count: 1 } one ? one.First() : null),
            query.ReadableSites is null ? Sql.NullTextArray() : Sql.TextArray(query.ReadableSites),
            Sql.TextArray([.. query.TitleFields.Select(f => f.Type)]), Sql.TextArray([.. query.TitleFields.Select(f => f.Field)]),
        };
        if (query.Sort == EntrySorts.Title)
        {
            parameters.Add(Sql.Jsonb(titleKeys));
        }
        if (query.Under is { } under)
        {
            parameters.Add(Sql.UuidArray(under.Pages));
            parameters.Add(Sql.Text(under.Site));
        }
        if (query.Words is { } words)
        {
            parameters.Add(Sql.Text(words.Text));
            parameters.AddRange(words.Locales.Select(l => Sql.Text(l)));
        }
        return [.. parameters];
    }

    /// <summary>
    /// The pages <see cref="EntryFindQuery.Under"/> asks for in the layer, each once: GetTreeChildrenAsync's ranges, with a changeset's
    /// creates and moves where they put them (a move over a create), as sites.tree reads both. Empty without a parent asked for.
    /// </summary>
    private static string UnderCte(EntryFindQuery query)
    {
        if (query.Under is null)
        {
            return "";
        }
        // After FindParameters' own (the title sort has one more).
        var first = query.Sort == EntrySorts.Title ? 27 : 26;
        var (pages, site) = ($"${first}::uuid[]", $"${first + 1}");
        var here = query.Changeset is not null;
        string Elsewhere(string id) => here ? $" AND {id} NOT IN (SELECT m.entry_id FROM placed m)" : "";
        string Children(string parent) => $"""
            SELECT p.entry_id FROM placements p WHERE p.site_id = {site} AND p.parent_id = {parent}{Elsewhere("p.entry_id")}
            UNION ALL
            SELECT k.entry_id FROM entry_find_keys k
            WHERE k.site_id = {site} AND k.tree_parent = {parent} AND k.lifecycle = 'active'{Elsewhere("k.entry_id")}
            {(here ? $"UNION ALL SELECT m.entry_id FROM placed m WHERE m.parent = {parent}::text" : "")}
            """;
        return (here
            ? """
              placed AS MATERIALIZED (
                  SELECT DISTINCT ON (ch.entry_id) ch.entry_id, ch.payload ->> 'parent' AS parent FROM changes ch
                  WHERE ch.changeset_id = $5 AND ch.kind IN ('create', 'move') ORDER BY ch.entry_id, ch.kind = 'move' DESC
              ),
              """
            : "") + $"""
            under AS MATERIALIZED (
                {(query.Under.Value.Deep ? $"""
                WITH RECURSIVE down(entry_id) AS (
                    SELECT unnest({pages})
                    UNION
                    SELECT child.entry_id FROM down CROSS JOIN LATERAL ({Children("down.entry_id")}) child
                )
                SELECT d.entry_id FROM down d
                """ : $"SELECT child.entry_id FROM unnest({pages}) AS up(entry_id) CROSS JOIN LATERAL ({Children("up.entry_id")}) child")}
            ),
            """;
    }

    /// <summary>
    /// The entries entries.search finds for <see cref="EntryFindQuery.Words"/> in the layer, all of them: the page's own filters and sort
    /// choose among them. Read once, by the text index, so that the walk asks a hashed list and not the index for each row.
    /// </summary>
    private static string WordedCte(EntryFindQuery query)
    {
        if (query.Words is not { } words)
        {
            return "";
        }
        // After FindParameters' own (the title sort has one more, a parent asked for two).
        var text = (query.Sort == EntrySorts.Title ? 27 : 26) + (query.Under is null ? 0 : 2);
        var only = (query.Types is null ? "" : " AND s.type = ANY ($1)") + (query.ReadableSites is null ? "" : " AND (s.site_id IS NULL OR s.site_id = ANY ($23))");
        var (layer, shared) = query.Changeset is null ? ("$21", null) : ("$5", "$21");
        var sides = words.Locales.SelectMany((_, i) => SearchSides(layer, shared).Select(side =>
        {
            var code = $"${text + 1 + i}";
            var matches = $"FROM {side.From} WHERE s.locale = {code} AND s.tsv @@ websearch_to_tsquery({SearchSql.Config(code)}, ${text}){only}";
            // Every match is read here, not the newest as in entries.search: taking the layer's drafts away as a set costs less than
            // looking one up for each match, and sorts them where work_mem is too small to hash them.
            return side.Drafted ? $"SELECT s.entry_id {matches} AND {side.Where}" : $"""
                SELECT x.entry_id FROM (
                    SELECT s.entry_id, s.locale, s.site_id {matches}
                    EXCEPT SELECT dd.entry_id, dd.locale, dd.site_id FROM draft_documents dd WHERE dd.layer_id = {layer}) x
                """;
        }));
        return $"worded AS MATERIALIZED ({string.Join("\nUNION ALL\n", sides)}),\n";
    }

    /// <summary>
    /// The walk over entries: newest or oldest first (entries_created), with sort keys computed per entry. Sorted by last
    /// edit or title it walks only a changeset's own entries (<see cref="FindByKeysSql"/>); tests compare that walk with
    /// this one over every entry.
    /// </summary>
    internal static string FindByEntriesSql(EntryFindQuery query)
    {
        var title = query.Sort == EntrySorts.Title;
        var direction = query.Descending ? "DESC" : "ASC";
        var nulls = title ? " NULLS LAST" : "";
        return $"""
            WITH {(title ? TitleKeysCte : "")}{UnderCte(query)}{WordedCte(query)}page AS (
                {FindWalk(query, query.Under is null ? "entries e" : "under u JOIN entries e ON e.id = u.entry_id", "e.id, e.created_at, e.created_by")}
            )
            SELECT page.id, page.created_at, coalesce(le.at, page.created_at), coalesce(le.by, page.created_by)::text,
                   {(title ? "page.sort_key" : "NULL::text")}, sc.at
            FROM page
            LEFT JOIN LATERAL ({FindLastEdit("page")}) le ON true
            LEFT JOIN LATERAL ({FindScheduledAt("page.id")}) sc ON true
            ORDER BY page.sort_key{(title ? " COLLATE \"C\"" : "")} {direction}{nulls}, page.id {direction}
            """;
    }

    /// <summary>
    /// One page of entries from <paramref name="from"/> (whose entries are <c>e</c>) in the sort's order, with the sort key
    /// as <c>sort_key</c>; its keys are computed per entry, in the layer's view.
    /// </summary>
    private static string FindWalk(EntryFindQuery query, string from, string columns)
    {
        var title = query.Sort == EntrySorts.Title;
        var (key, lateral) = query.Sort switch
        {
            EntrySorts.UpdatedAt => ("coalesce(le.at, e.created_at)", $"LEFT JOIN LATERAL ({FindLastEdit("e")}) le ON true"),
            EntrySorts.Title => ("((CASE WHEN tk.has_doc THEN tk.key ELSE tkey.key END) COLLATE \"C\")",
                $"LEFT JOIN LATERAL ({FindTitleKey}) tk ON true LEFT JOIN title_keys tkey ON tkey.entry_id = e.id AND tkey.locale = tk.locale"),
            _ => ("e.created_at", ""),
        };
        var direction = query.Descending ? "DESC" : "ASC";
        var compare = query.Descending ? "<" : ">";
        // Untitled entries (a null key) come last in either direction; a cursor's empty title is one of them.
        var nulls = title ? " NULLS LAST" : "";
        var position = !title ? $"($13::timestamptz IS NULL OR ({key}, e.id) {compare} ($13, $15))"
            : query.After is null ? "true"
            : query.After.Title is { Length: > 0 } ? $"({key} IS NULL OR ({key}, e.id) {compare} ($14, $15))"
            : $"({key} IS NULL AND e.id {compare} $15)";
        return $"""
            SELECT {columns}, {key} AS sort_key
            FROM {from} {lateral}
            WHERE ($1::text[] IS NULL OR e.type = ANY ($1)) AND ($2::text IS NULL OR e.site_id = $2) AND e.lifecycle = $3
              AND ($23::text[] IS NULL OR e.site_id IS NULL OR e.site_id = ANY ($23))
              AND (e.created_in IS NULL OR e.created_in = $5)
              {(query.Under is null ? "" : "AND e.id IN (SELECT u.entry_id FROM under u)")}
              AND ($7::text IS NULL OR coalesce($6 IN ('draft', 'published', 'changed'), false)
                   OR EXISTS (SELECT 1 FROM ({FindStatuses}) st WHERE st.present AND {FindLocaleMatch}))
              AND ($6::text IS NULL OR $6 = 'scheduled'
                   OR EXISTS (SELECT 1 FROM ({FindStatuses}) st WHERE st.present AND {FindLocaleMatch}
                              AND CASE $6 WHEN 'draft' THEN NOT st.live WHEN 'published' THEN st.live AND NOT st.changed ELSE st.live AND st.changed END))
              AND ($6::text IS DISTINCT FROM 'scheduled'
                   OR EXISTS (SELECT 1 FROM drafts d JOIN changesets c ON c.id = d.changeset_id
                              WHERE d.entry_id = e.id AND c.state = 'scheduled' AND ($7::text IS NULL OR d.locale IN ($7, '')))
                   OR EXISTS (SELECT 1 FROM changes ch JOIN changesets c ON c.id = ch.changeset_id
                              WHERE ch.entry_id = e.id AND c.state = 'scheduled' AND ($7::text IS NULL OR ch.locale IS NULL OR ch.locale = $7)))
              {FindContentFilters(query, "e.id", unprojected: FindUnprojectedMatch(query))}
              AND {position}
            ORDER BY {key} {direction}{nulls}, e.id {direction}
            LIMIT $16
            """;
    }

    /// <summary>
    /// The walk over entry_find_keys (by last edit or title): an index range of one type, lifecycle, view and row kind (the
    /// entry's own row, a locale's variants, or a status's rows), in the sort's order, read until the page is full. The
    /// shared drafts read the shared rows; a changeset's view reads the published rows of entries it doesn't touch and
    /// walks its own entries (members), whose keys are computed per entry, so its cost adds the changeset's entries.
    /// Filters it can't key (site, a title text, who edited, a media type) are checked on the rows it walks;
    /// <c>scheduled</c> starts from the scheduled changesets' entries instead.
    /// </summary>
    private static string FindByKeysSql(EntryFindQuery query)
    {
        var title = query.Sort == EntrySorts.Title;
        var direction = query.Descending ? "DESC" : "ASC";
        var compare = query.Descending ? "<" : ">";
        var changeset = query.Changeset is not null;
        // Whether the types asked for have variants (null: some do and some don't, or any type).
        bool? variants = query.Types is { Count: > 0 } types
            ? types.All(query.VariantTypes.Contains) ? true : types.All(t => !query.VariantTypes.Contains(t)) ? false : null
            : null;
        var keyed = IsKeyedStatus(query.Status);
        // A status in any locale of a type with variants: its variants' rows, one entry's adjacent in the entry's order.
        var anyLocale = keyed && query.Locale is null && variants != false;
        // Who last edited, by last edit: the editor's rows (entry_find_keys_editor), an entry once; a locale or status is
        // checked on the entry's other rows in the view.
        var byEditor = !title && query.EditedBy is not null && query.Status != "scheduled";
        var conditions = new List<string>
        {
            query.Types switch { null => "true", { Count: 1 } => "k.type = $22", _ => "k.type = ANY ($1)" },
            "k.lifecycle = $3",
            // NOT IN, a hashed filter on the range, not an anti join (which the planner may hash over the whole range).
            changeset ? "NOT k.shared AND k.entry_id NOT IN (SELECT m.entry_id FROM members m)" : "k.shared",
        };
        if (query.SiteId is not null)
        {
            conditions.Add("k.site_id = $2");
        }
        if (query.ReadableSites is not null)
        {
            // A site limit narrows reading (docs/spec/09-security.md#grant-limits-m21): entries of no site stay.
            conditions.Add("(k.site_id IS NULL OR k.site_id = ANY ($23))");
        }
        if (query.Under is not null && query.Status == "scheduled")
        {
            conditions.Add("k.entry_id IN (SELECT u.entry_id FROM under u)");
        }
        if (byEditor)
        {
            conditions.Add("k.editor = $10");
        }
        var rowConditions = new List<string>();
        // The entries' own rows. Written out, entry_find_keys_view_edited has them of every type in the order of their last edit. The
        // planner would take it for one type too, supposing its entries are edited as often as the others', and pass over every other
        // type's rows when they aren't: a subquery isn't known to be what that index is of, which leaves the type's own.
        var own = query.Types is { Count: 1 } ? "k.locale = (SELECT '')" : "k.locale = ''";
        // A type without variants is in a locale when its site has it.
        const string invariantInLocale = "(k.site_id IS NULL OR k.site_id = ANY ($9))";
        rowConditions.Add(query.Locale is not null
            ? variants switch
            {
                true => "k.locale = $7",
                false => $"k.locale = '' AND {invariantInLocale}",
                null => $"((k.locale = $7 AND k.type = ANY ($8)) OR (k.locale = '' AND NOT k.type = ANY ($8) AND {invariantInLocale}))",
            }
            : keyed
                ? variants switch { true => "k.locale <> ''", false => "k.locale = ''", null => "(k.locale <> '') = (k.type = ANY ($8))" }
                : own);
        if (keyed)
        {
            rowConditions.Add("k.status = $6");
        }
        if (byEditor)
        {
            // Every entry with keys has its invariant row in both views, so without a status or locale nothing more is
            // asked. Otherwise each of the editor's rows probes its entry's rows by key (OFFSET 0 keeps it a probe: as a
            // semi join the planner may hash every row of that status).
            if (rowConditions is not [var only] || only != own)
            {
                var other = string.Join(" AND ", rowConditions).Replace("k.", "k2.", StringComparison.Ordinal);
                conditions.Add($"EXISTS (SELECT 1 FROM entry_find_keys k2 WHERE k2.entry_id = k.entry_id AND k2.shared = k.shared AND {other} OFFSET 0)");
            }
        }
        else
        {
            conditions.AddRange(rowConditions);
        }
        // The editor's rows are who last wrote each part in the view: the same rule as the editedBy filter over entries,
        // which isn't checked again here (the changeset's own entries, walked apart, check it).
        var where = string.Join(" AND ", conditions) + "\n" + FindContentFilters(query, "k.entry_id", editedBy: !byEditor);

        // Scheduled: the entries scheduled changesets change (few), each looked up in the keys (OFFSET 0 keeps the lateral).
        // Under a page: the section's pages, looked up the same way, so a page costs the section and never the type.
        var source = query.Status == "scheduled"
            ? "sched CROSS JOIN LATERAL (SELECT k.* FROM entry_find_keys k WHERE k.entry_id = sched.entry_id OFFSET 0) k"
            : query.Under is not null ? "under CROSS JOIN LATERAL (SELECT k.* FROM entry_find_keys k WHERE k.entry_id = under.entry_id OFFSET 0) k"
            : "entry_find_keys k";
        var with = (query.Status == "scheduled"
            ? """
              sched AS MATERIALIZED (
                  SELECT d.entry_id FROM drafts d JOIN changesets c ON c.id = d.changeset_id
                  WHERE c.state = 'scheduled' AND ($7::text IS NULL OR d.locale IN ($7, ''))
                  UNION
                  SELECT ch.entry_id FROM changes ch JOIN changesets c ON c.id = ch.changeset_id
                  WHERE c.state = 'scheduled' AND ($7::text IS NULL OR ch.locale IS NULL OR ch.locale = $7)
              ),
              """
            : "") + (changeset
            ? """
              members AS MATERIALIZED (
                  SELECT d.entry_id FROM drafts d WHERE d.changeset_id = $5
                  UNION SELECT ch.entry_id FROM changes ch WHERE ch.changeset_id = $5
                  UNION SELECT dd.entry_id FROM draft_documents dd WHERE dd.layer_id = $5
                  UNION SELECT e.id FROM entries e WHERE e.created_in = $5
              ),
              """
            : "") + (title ? TitleKeysCte : "") + UnderCte(query) + WordedCte(query);

        string Part(string column, string position) => $"""
            (SELECT {(anyLocale || byEditor ? $"DISTINCT ON ({column}, k.entry_id) " : "")}k.entry_id AS id, {column} AS sort_key
             FROM {source}
             WHERE {where} AND {position}
             ORDER BY {column} {direction}, k.entry_id {direction}
             LIMIT $16)
            """;

        string page;
        if (!title)
        {
            page = Part("k.edited_at", query.After?.At is null ? "true" : $"(k.edited_at, k.entry_id) {compare} ($13, $15)");
        }
        else
        {
            // Titled entries in the sort's order, then the untitled ones by id: last in either direction. Each is a range.
            var column = anyLocale ? "k.default_title_key COLLATE \"C\"" : "k.title_key COLLATE \"C\"";
            var untitledCursor = query.After is { Title: null or "" };
            var untitled = Part(column, query.After is null || !untitledCursor ? $"{column} IS NULL" : $"{column} IS NULL AND k.entry_id {compare} $15");
            page = untitledCursor
                ? untitled
                : Part(column, query.After is null ? $"{column} IS NOT NULL" : $"{column} IS NOT NULL AND ({column}, k.entry_id) {compare} ($14, $15)")
                  + "\nUNION ALL\n" + untitled;
        }
        if (changeset)
        {
            // The changeset's own entries, in its view.
            page += $"\nUNION ALL\n({FindWalk(query, "members m JOIN entries e ON e.id = m.entry_id", "e.id")})";
        }
        return $"""
            WITH {with}
            page AS (
                {page}
            )
            SELECT page.id, e.created_at, coalesce(le.at, e.created_at), coalesce(le.by, e.created_by)::text,
                   {(title ? "page.sort_key" : "NULL::text")}, sc.at
            FROM page JOIN entries e ON e.id = page.id
            LEFT JOIN LATERAL ({FindLastEdit("e")}) le ON true
            LEFT JOIN LATERAL ({FindScheduledAt("page.id")}) sc ON true
            ORDER BY page.sort_key IS NULL, page.sort_key{(title ? " COLLATE \"C\"" : "")} {direction}, page.id {direction}
            LIMIT $16
            """;
    }

    public async ValueTask<TreeChildPage> GetTreeChildrenAsync(string siteId, Guid? parentId, TreeChildRow? after, IReadOnlyCollection<Guid> excluded, int limit,
        CancellationToken ct)
    {
        // Three index ranges, each cut at the limit: placed pages (placements_children; siblings never share a key) and
        // pages without a placement by draft key (entry_find_keys_tree), both after the position by key (a placed page
        // before an unplaced one with the same key), then id, unless the position is past them; then pages without a
        // placement or key, by id. Excluded ids are a hashed filter.
        var parent = parentId is null ? "p.parent_id IS NULL" : "p.parent_id = $2";
        var keyed = after is { Group: 1 or 2 } ? "" : $"""
            (SELECT 0 AS g, p.sort_key AS k, p.entry_id, 0 AS r FROM placements p
             WHERE p.site_id = $1 AND {parent} AND ($3::text IS NULL OR (p.sort_key >= $3 AND (p.sort_key > $3 OR ($8 = 0 AND p.entry_id > $4))))
               AND p.entry_id <> ALL ($6)
             ORDER BY p.sort_key LIMIT $7)
            UNION ALL
            (SELECT 3, k.tree_key, k.entry_id, 1 FROM entry_find_keys k
             WHERE k.site_id = $1 AND k.tree_parent = coalesce($2, '00000000-0000-0000-0000-000000000000'::uuid) AND k.lifecycle = 'active'
               AND k.tree_key IS NOT NULL AND ($3::text IS NULL OR (k.tree_key >= $3 AND (k.tree_key > $3 OR $8 = 0 OR k.entry_id > $4)))
               AND k.entry_id <> ALL ($6)
             ORDER BY k.tree_key, k.entry_id LIMIT $7)
            UNION ALL
            """;
        var keyless = """
            (SELECT 2, '', k.entry_id, 2 FROM entry_find_keys k
             WHERE k.site_id = $1 AND k.tree_parent = coalesce($2, '00000000-0000-0000-0000-000000000000'::uuid) AND k.lifecycle = 'active'
               AND k.tree_key IS NULL AND ($5::uuid IS NULL OR k.entry_id > $5) AND k.entry_id <> ALL ($6)
             ORDER BY k.entry_id LIMIT $7)
            """;
        var keyedAfter = after is { Group: 0 or 3 } ? after : null;
        var rows = await ListAsync(keyed + keyless, r => (Row: new TreeChildRow(r.GetInt32(0), r.GetString(1), r.GetGuid(2)), Range: r.GetInt32(3)), ct,
            Sql.Text(siteId), Sql.Uuid(parentId), Sql.Text(keyedAfter?.Key), Sql.Uuid(keyedAfter?.EntryId),
            Sql.Uuid(after is { Group: 2 } ? after.EntryId : null), Sql.UuidArray(excluded), Sql.Int(limit), Sql.Int(keyedAfter?.Group ?? 0)).ConfigureAwait(false);
        var complete = rows.GroupBy(r => r.Range).All(g => g.Count() < limit);
        return new TreeChildPage([.. rows.Select(r => r.Row)], complete);
    }

    public async ValueTask<int> CountTreeChildrenAsync(string siteId, Guid? parentId, IReadOnlyCollection<Guid> excluded, int limit, CancellationToken ct) =>
        (await ListAsync(TreeChildCountSql(parentId is null, excluded.Count > 0), r => r.GetInt32(0), ct,
            Sql.Text(siteId), Sql.Uuid(parentId), Sql.UuidArray(excluded), Sql.Int(limit)).ConfigureAwait(false))[0];

    /// <summary>
    /// GetTreeChildrenAsync's ranges counted, each to the limit, with nothing read beside the indexes while nothing is
    /// excluded. In the indexes' order: without it the planner reads the table from its start for a long section, which
    /// goes through every other page when the section's came last.
    /// </summary>
    internal static string TreeChildCountSql(bool top, bool excluding)
    {
        string Without(string id) => excluding ? $"AND {id} <> ALL ($3)" : "";
        return $"""
            SELECT ((SELECT count(*) FROM (SELECT 1 FROM placements p
                     WHERE p.site_id = $1 AND {(top ? "p.parent_id IS NULL" : "p.parent_id = $2")} {Without("p.entry_id")} ORDER BY p.sort_key LIMIT $4) placed)
                 + (SELECT count(*) FROM (SELECT 1 FROM entry_find_keys k
                     WHERE k.site_id = $1 AND k.tree_parent = coalesce($2, '00000000-0000-0000-0000-000000000000'::uuid) AND k.lifecycle = 'active' {Without("k.entry_id")} ORDER BY k.tree_key LIMIT $4) unplaced))::int
            """;
    }

    public async ValueTask<IReadOnlyList<PlacementRow>> GetDraftChildrenAsync(string siteId, Guid? parentId, CancellationToken ct) =>
        await ListAsync(
            $"""
            SELECT dp.entry_id, dp.parent_id, dp.sort_key FROM draft_places dp JOIN entries e ON e.id = dp.entry_id
            WHERE {(parentId is null ? "dp.parent_id IS NULL" : "dp.parent_id = $2")} AND dp.sort_key IS NOT NULL
              AND e.site_id = $1 AND e.lifecycle = 'active' AND e.created_in IS NULL
            ORDER BY dp.sort_key, dp.entry_id
            """,
            r => new PlacementRow(r.GetGuid(0), r.GetUuid(1), r.GetString(2), siteId), ct, Sql.Text(siteId), Sql.Uuid(parentId)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyDictionary<Guid, int>> CountDraftChildrenAsync(IReadOnlyList<Guid> parentIds, CancellationToken ct)
    {
        if (parentIds.Count == 0)
        {
            return new Dictionary<Guid, int>();
        }
        var rows = await ListAsync(
            """
            SELECT dp.parent_id, count(*)::int FROM draft_places dp JOIN entries e ON e.id = dp.entry_id
            WHERE dp.parent_id = ANY($1) AND e.lifecycle = 'active' AND e.created_in IS NULL
            GROUP BY dp.parent_id
            """,
            r => (Parent: r.GetGuid(0), Count: r.GetInt32(1)), ct, Sql.UuidArray(parentIds)).ConfigureAwait(false);
        return rows.ToDictionary(r => r.Parent, r => r.Count);
    }

    public async ValueTask<string?> GetLastChildKeyAsync(string siteId, Guid? parentId, CancellationToken ct)
    {
        var parent = parentId is null ? "IS NULL" : "= $2";
        var rows = await ListAsync(
            $"""
            SELECT greatest(
                (SELECT p.sort_key FROM placements p WHERE p.site_id = $1 AND p.parent_id {parent} ORDER BY p.sort_key DESC LIMIT 1),
                (SELECT dp.sort_key FROM draft_places dp JOIN entries e ON e.id = dp.entry_id
                 WHERE dp.parent_id {parent} AND dp.sort_key IS NOT NULL AND e.site_id = $1 AND e.lifecycle = 'active' AND e.created_in IS NULL
                 ORDER BY dp.sort_key DESC LIMIT 1))
            """,
            r => r.GetText(0), ct, Sql.Text(siteId), Sql.Uuid(parentId)).ConfigureAwait(false);
        return rows[0];
    }

    public async ValueTask<string?> GetLastChangedChildKeyAsync(Guid changesetId, Guid? parentId, Guid excluding, CancellationToken ct)
    {
        var rows = await ListAsync(
            $"""
            SELECT c.payload ->> 'sortKey' FROM changes c
            WHERE c.changeset_id = $1 AND c.kind IN ('create', 'move') AND c.payload ->> 'parent' {(parentId is null ? "IS NULL" : "= $2")}
              AND (c.payload ->> 'sortKey') COLLATE "C" > '' AND c.entry_id <> $3
            ORDER BY (c.payload ->> 'sortKey') COLLATE "C" DESC LIMIT 1
            """,
            r => r.GetString(0), ct, Sql.Uuid(changesetId), Sql.Text(parentId?.ToString()), Sql.Uuid(excluding)).ConfigureAwait(false);
        return rows.FirstOrDefault();
    }

    public async ValueTask<IReadOnlySet<Guid>> GetTreeParentsAsync(string siteId, IReadOnlyCollection<Guid> ids, IReadOnlyCollection<Guid> excluded, CancellationToken ct)
    {
        if (ids.Count == 0)
        {
            return new HashSet<Guid>();
        }
        // The placements probe is a scalar subquery in placements_children's order, not an EXISTS: in an EXISTS the planner,
        // which expects a parent's children to be many, picks a sequential scan that stops at the first child (and drops an
        // ORDER BY ... LIMIT 1), and a leaf has none, so each probe read the whole table (about 0.35 ms a page item at
        // 10 000 pages). Ordered, a sequential scan would have to read everything, so the index wins.
        var rows = await ListAsync(
            """
            SELECT x.id FROM unnest($2::uuid[]) AS x(id)
            WHERE (SELECT true FROM placements p WHERE p.site_id = $1 AND p.parent_id = x.id AND p.entry_id <> ALL ($3) ORDER BY p.sort_key LIMIT 1)
               OR EXISTS (SELECT 1 FROM entry_find_keys k WHERE k.site_id = $1 AND k.tree_parent = x.id AND k.lifecycle = 'active' AND k.entry_id <> ALL ($3))
            """,
            r => r.GetGuid(0), ct, Sql.Text(siteId), Sql.UuidArray(ids), Sql.UuidArray(excluded)).ConfigureAwait(false);
        return rows.ToHashSet();
    }

    public async ValueTask<IReadOnlyList<RouteRow>> GetCanonicalRoutesAsync(IReadOnlyCollection<Guid> entryIds, CancellationToken ct) =>
        entryIds.Count == 0 ? [] :
        await ListAsync($"{RouteSelect} WHERE r.entry_id = ANY ($1) AND r.kind = 'canonical' ORDER BY r.entry_id, r.site_id, r.locale", MapRoute, ct, Sql.UuidArray(entryIds))
            .ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<Guid>> GetSubtreeAsync(Guid entryId, CancellationToken ct) =>
        await ListAsync(SubtreeSql, r => r.GetGuid(0), ct, Sql.Uuid(entryId)).ConfigureAwait(false);

    public async ValueTask<ILookup<Guid, Guid>> GetSubtreesAsync(IReadOnlyList<Guid> entryIds, CancellationToken ct)
    {
        if (entryIds.Count == 0)
        {
            return Array.Empty<(Guid, Guid)>().ToLookup(x => x.Item1, x => x.Item2);
        }
        var rows = await ListAsync(
            "SELECT t.entry_id, p.entry_id FROM unnest($1::uuid[]) AS r(id) JOIN placements t ON t.entry_id = r.id " +
            "CROSS JOIN LATERAL (SELECT p.entry_id FROM placements p WHERE p.tree_path ~>=~ (t.tree_path || '/') AND p.tree_path ~<~ (t.tree_path || '0') OFFSET 0) p " +
            "ORDER BY t.entry_id, p.entry_id",
            r => (Root: r.GetGuid(0), Entry: r.GetGuid(1)), ct, Sql.UuidArray(entryIds)).ConfigureAwait(false);
        return rows.ToLookup(x => x.Root, x => x.Entry);
    }

    internal const string SubtreeSql =
        """
        SELECT p.entry_id FROM placements t
        CROSS JOIN LATERAL (
            SELECT p.entry_id FROM placements p
            WHERE p.tree_path ~>=~ (t.tree_path || '/') AND p.tree_path ~<~ (t.tree_path || '0')
            OFFSET 0
        ) p
        WHERE t.entry_id = $1
        ORDER BY p.entry_id
        """;

    public async ValueTask<IReadOnlyList<VisibilityTreeRow>> GetVisibilityTreeAsync(IReadOnlyCollection<Guid> roots, CancellationToken ct)
    {
        if (roots.Count == 0)
        {
            return [];
        }
        // A page's materialised path is longer than its parent's, so path length orders parents first.
        var rows = await ListAsync(
            VisibilityTreeSql,
            r => (Row: new VisibilityTreeRow(r.GetGuid(0), r.GetUuid(1), r.GetString(2), r.GetString(3), r.GetString(4)), Depth: r.GetInt32(5)), ct, Sql.UuidArray(roots))
            .ConfigureAwait(false);
        return [.. rows.OrderBy(x => x.Depth).ThenBy(x => x.Row.EntryId).Select(x => x.Row)];
    }

    internal const string VisibilityTreeSql =
        """
        SELECT DISTINCT p.entry_id, p.parent_id, e.type, e.visibility, e.effective_visibility, length(p.tree_path)
        FROM placements t
        CROSS JOIN LATERAL (
            SELECT p.entry_id, p.parent_id, p.tree_path FROM placements p
            WHERE p.tree_path ~>=~ (t.tree_path || '/') AND p.tree_path ~<~ (t.tree_path || '0')
            OFFSET 0
        ) p
        CROSS JOIN LATERAL (
            SELECT e.type, e.visibility, e.effective_visibility FROM entries e WHERE e.id = p.entry_id OFFSET 0
        ) e
        WHERE t.entry_id = ANY ($1)
        """;

    public async ValueTask<int> GetTreeDepthAsync(Guid entryId, Guid? changesetId, CancellationToken ct) =>
        (await ListAsync(
            """
            WITH RECURSIVE up(id) AS (
                SELECT $1::uuid
                UNION
                SELECT CASE
                    WHEN EXISTS (SELECT 1 FROM changes c WHERE c.changeset_id = $2 AND c.entry_id = up.id AND c.kind = 'move')
                        THEN (SELECT (c.payload ->> 'parent')::uuid FROM changes c WHERE c.changeset_id = $2 AND c.entry_id = up.id AND c.kind = 'move')
                    WHEN EXISTS (SELECT 1 FROM changes c WHERE c.changeset_id = $2 AND c.entry_id = up.id AND c.kind = 'create')
                        THEN (SELECT (c.payload ->> 'parent')::uuid FROM changes c WHERE c.changeset_id = $2 AND c.entry_id = up.id AND c.kind = 'create')
                    WHEN EXISTS (SELECT 1 FROM placements p WHERE p.entry_id = up.id) THEN (SELECT p.parent_id FROM placements p WHERE p.entry_id = up.id)
                    ELSE (SELECT d.parent_id FROM draft_places d WHERE d.entry_id = up.id)
                END
                FROM up WHERE up.id IS NOT NULL)
            SELECT count(id) - 1 FROM up
            """,
            r => (int)r.GetInt64(0), ct, Sql.Uuid(entryId), Sql.Uuid(changesetId)).ConfigureAwait(false))[0];

    public async ValueTask<bool> IsTreeDeeperAsync(string siteId, Guid entryId, Guid? changesetId, int levels, CancellationToken ct) =>
        (await ListAsync(
            """
            WITH RECURSIVE changed AS MATERIALIZED (
                SELECT DISTINCT ON (c.entry_id) c.entry_id, (c.payload ->> 'parent')::uuid AS parent_id FROM changes c
                WHERE c.changeset_id = $2 AND c.kind IN ('move', 'create') ORDER BY c.entry_id, c.kind DESC),
            down(id, depth) AS (
                SELECT $1::uuid, 0
                UNION
                SELECT child.id, down.depth + 1 FROM down CROSS JOIN LATERAL (
                    SELECT p.entry_id AS id FROM placements p WHERE p.site_id = $3 AND p.parent_id = down.id AND NOT EXISTS (SELECT 1 FROM changed c WHERE c.entry_id = p.entry_id)
                    UNION ALL
                    SELECT d.entry_id FROM draft_places d WHERE d.parent_id = down.id AND NOT EXISTS (SELECT 1 FROM changed c WHERE c.entry_id = d.entry_id)
                    UNION ALL
                    SELECT c.entry_id FROM changed c WHERE c.parent_id = down.id) child
                WHERE down.depth <= $4)
            SELECT EXISTS (SELECT 1 FROM down WHERE depth > $4)
            """,
            r => r.GetBoolean(0), ct, Sql.Uuid(entryId), Sql.Uuid(changesetId), Sql.Text(siteId), Sql.Int(levels)).ConfigureAwait(false))[0];

    public ValueTask<DraftPlaceRow?> GetDraftPlaceAsync(Guid entryId, CancellationToken ct) =>
        SingleAsync("SELECT entry_id, parent_id, sort_key FROM draft_places WHERE entry_id = $1", r => new DraftPlaceRow(r.GetGuid(0), r.GetUuid(1), r.GetText(2)), ct,
            Sql.Uuid(entryId));

    public async ValueTask SetDraftPlaceAsync(Guid entryId, Guid? parentId, string? sortKey, CancellationToken ct)
    {
        TouchFindKeys(entryId);
        await WriteAsync(
            "INSERT INTO draft_places (entry_id, parent_id, sort_key) VALUES ($1, $2, $3) " +
            "ON CONFLICT (entry_id) DO UPDATE SET parent_id = EXCLUDED.parent_id, sort_key = coalesce(EXCLUDED.sort_key, draft_places.sort_key)",
            ct, Sql.Uuid(entryId), Sql.Uuid(parentId), Sql.Text(sortKey)).ConfigureAwait(false);
    }

    public async ValueTask DeleteDraftPlaceAsync(Guid entryId, CancellationToken ct)
    {
        TouchFindKeys(entryId);
        await WriteAsync("DELETE FROM draft_places WHERE entry_id = $1", ct, Sql.Uuid(entryId)).ConfigureAwait(false);
    }

    public async ValueTask DeleteHistoryRedirectsAsync(string siteId, string locale, string path, CancellationToken ct) =>
        await WriteAsync("DELETE FROM routes WHERE site_id = $1 AND locale = $2 AND path = $3 AND kind = 'redirect' AND source_entry_id IS NULL",
            ct, Sql.Text(siteId), Sql.Text(locale), Sql.Text(path)).ConfigureAwait(false);

    // Routes, with full paths

    private const string RouteSelect = """
        SELECT r.site_id, r.locale,
               CASE WHEN a.id IS NULL THEN r.path WHEN a.path = '/' THEN '/' || r.path ELSE a.path || '/' || r.path END,
               r.entry_id, r.kind, r.created_at, coalesce(r.anchor_key, a.anchor_key), coalesce(r.anchor_entry_id, a.anchor_entry_id), a.path,
               r.status, r.location, r.source_entry_id, r.expires_at, r.id, r.anchor_route_id
        FROM routes r LEFT JOIN routes a ON a.id = r.anchor_route_id
        """;

    private static RouteRow MapRoute(NpgsqlDataReader r) =>
        new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetGuid(3), r.GetString(4), r.GetTime(5))
        {
            AnchorKey = r.GetText(6),
            AnchorEntryId = r.GetUuid(7),
            AnchorPath = r.GetText(8),
            Status = r.IsDBNull(9) ? null : r.GetInt32(9),
            Location = r.GetText(10),
            SourceEntryId = r.GetUuid(11),
            ExpiresAt = r.GetTimeOrNull(12),
            Id = r.GetUuid(13),
            AnchorRouteId = r.GetUuid(14),
        };

    public async ValueTask<IReadOnlyList<RouteRow>> GetCanonicalRoutesAsync(Guid entryId, CancellationToken ct) =>
        await ListAsync($"{RouteSelect} WHERE r.entry_id = $1 AND r.kind = 'canonical' ORDER BY r.site_id, r.locale", MapRoute, ct, Sql.Uuid(entryId)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<RouteRow>> GetEntryRoutesAsync(Guid entryId, CancellationToken ct) =>
        await ListAsync($"{RouteSelect} WHERE r.entry_id = $1 AND r.kind IN ('canonical', 'fallback') ORDER BY r.site_id, r.locale, r.kind",
            MapRoute, ct, Sql.Uuid(entryId)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<RouteRow>> GetHistoryRedirectsAsync(string siteId, HistoryRedirectPosition? after, int limit, DateTimeOffset now, CancellationToken ct)
    {
        // Each kind has an index of its own (site, locale, path): a range of each, cut at the limit.
        var position = after is null ? "" : "AND (r.locale, r.path, r.id) > ($4, $5, $6)";
        string Of(string kind, string index) => $"""
            SELECT * FROM (
                SELECT r.* FROM routes r
                WHERE r.site_id = $1 AND r.kind = '{kind}' AND r.source_entry_id IS NULL AND (r.expires_at IS NULL OR r.expires_at > $2) {position}
                ORDER BY r.locale, r.path, r.id LIMIT $3) {index}
            """;
        NpgsqlParameter[] parameters = [Sql.Text(siteId), Sql.Time(now), Sql.Int(limit),
            .. after is null ? (NpgsqlParameter[])[] : [Sql.Text(after.Locale), Sql.Text(after.Path), Sql.Uuid(after.Id)]];
        return await ListAsync(
            $"""
            SELECT r.site_id, r.locale, r.path, r.entry_id, r.kind, r.created_at, r.anchor_key, r.anchor_entry_id, a.path, r.status, r.location, r.source_entry_id,
                   r.expires_at, r.id, r.anchor_route_id
            FROM ({Of(RouteRow.Redirect, "routes_redirect")} UNION ALL {Of(RouteRow.PrefixRedirect, "routes_prefix_redirect")}) r
            LEFT JOIN routes a ON a.id = r.anchor_route_id
            ORDER BY r.locale, r.path, r.id LIMIT $3
            """, MapRoute, ct, parameters).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyList<RouteRow>> GetRouteHistoryAsync(Guid entryId, CancellationToken ct) =>
        await ListAsync($"{RouteSelect} WHERE r.entry_id = $1 AND r.kind = 'redirect' ORDER BY r.created_at DESC, r.id DESC",
            MapRoute, ct, Sql.Uuid(entryId)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<PublicationEventRow>> GetPublicationEventsAsync(IReadOnlyCollection<Guid> entryIds, CancellationToken ct) =>
        entryIds.Count == 0 ? [] : await ListAsync(
            """
            SELECT entry_id, position, type, changeset_id, payload::text, at FROM events
            WHERE entry_id = ANY($1) AND type IN ('entry.published', 'entry.unpublished', 'entry.deleted', 'entry.restored')
            ORDER BY entry_id, position
            """,
            r => new PublicationEventRow(r.GetGuid(0), r.GetInt64(1), r.GetString(2), r.GetUuid(3), r.GetObject(4), r.GetTime(5)), ct, Sql.UuidArray(entryIds)).ConfigureAwait(false);

    public async ValueTask SaveVersionOverlayAsync(VersionOverlayRow overlay, IReadOnlyList<StoredOverlayDocument> documents, IReadOnlyList<Aronia.Query.OverlayRoute> routes,
        CancellationToken ct)
    {
        // The row first: a second build of the same overlay waits on it until the first commits, then replaces its rows.
        await ExecuteAsync(
            """
            INSERT INTO version_overlays (layer_id, changeset_id, side, site_id, schema_hash, built_at, last_used_at) VALUES ($1, $2, $3, $4, $5, $6, $7)
            ON CONFLICT (layer_id) DO UPDATE SET built_at = EXCLUDED.built_at, last_used_at = EXCLUDED.last_used_at
            """, ct, Sql.Uuid(overlay.LayerId), Sql.Uuid(overlay.ChangesetId), Sql.Text(overlay.Side), Sql.Text(overlay.SiteId), Sql.Text(overlay.SchemaHash),
            Sql.Time(overlay.BuiltAt), Sql.Time(overlay.LastUsedAt)).ConfigureAwait(false);
        await ExecuteAsync("DELETE FROM overlay_documents WHERE layer_id = $1", ct, Sql.Uuid(overlay.LayerId)).ConfigureAwait(false);
        await ExecuteAsync("DELETE FROM overlay_routes WHERE layer_id = $1", ct, Sql.Uuid(overlay.LayerId)).ConfigureAwait(false);
        if (documents.Count > 0)
        {
            await ExecuteAsync(
                """
                INSERT INTO overlay_documents (layer_id, site_id, entry_id, locale, tombstone, type, visibility, doc, published_at, sort_key, sort_keys)
                SELECT $1, d.site_id, d.entry_id, d.locale, d.tombstone, d.type, d.visibility, d.doc::jsonb, d.published_at::timestamptz, d.sort_key, d.sort_keys::jsonb
                FROM unnest($2::text[], $3::uuid[], $4::text[], $5::boolean[], $6::text[], $7::text[], $8::text[], $9::text[], $10::text[], $11::text[])
                     AS d(site_id, entry_id, locale, tombstone, type, visibility, doc, published_at, sort_key, sort_keys)
                """, ct, Sql.Uuid(overlay.LayerId),
                Sql.NullableTextArray(documents.Select(d => d.Document.SiteId)), Sql.UuidArray(documents.Select(d => d.Document.EntryId)),
                Sql.TextArray(documents.Select(d => d.Document.Locale)), Sql.BoolArray(documents.Select(d => d.Document.Tombstone)),
                Sql.TextArray(documents.Select(d => d.Document.Type)), Sql.TextArray(documents.Select(d => d.Document.Visibility)),
                Sql.TextArray(documents.Select(d => d.Document.DocumentJson)),
                Sql.NullableTextArray(documents.Select(d => d.Document.PublishedAt?.ToUniversalTime().ToString("O", System.Globalization.CultureInfo.InvariantCulture))),
                Sql.NullableTextArray(documents.Select(d => d.SortKey)), Sql.NullableTextArray(documents.Select(d => d.Document.SortKeysJson))).ConfigureAwait(false);
        }
        if (routes.Count > 0)
        {
            await ExecuteAsync(
                """
                INSERT INTO overlay_routes (layer_id, site_id, locale, entry_id, path, anchor_key, anchor_entry_id, anchor_path)
                SELECT $1, r.* FROM unnest($2::text[], $3::text[], $4::uuid[], $5::text[], $6::text[], $7::uuid[], $8::text[])
                     AS r(site_id, locale, entry_id, path, anchor_key, anchor_entry_id, anchor_path)
                """, ct, Sql.Uuid(overlay.LayerId),
                Sql.TextArray(routes.Select(r => r.SiteId)), Sql.TextArray(routes.Select(r => r.Locale)), Sql.UuidArray(routes.Select(r => r.EntryId)),
                Sql.NullableTextArray(routes.Select(r => r.Path)), Sql.NullableTextArray(routes.Select(r => r.AnchorKey)),
                Sql.NullableUuidArray(routes.Select(r => r.AnchorEntryId)), Sql.NullableTextArray(routes.Select(r => r.AnchorPath))).ConfigureAwait(false);
        }
    }

    public ValueTask<VersionOverlayRow?> GetVersionOverlayAsync(Guid layerId, CancellationToken ct) =>
        SingleAsync("SELECT layer_id, changeset_id, side, site_id, schema_hash, built_at, last_used_at FROM version_overlays WHERE layer_id = $1",
            r => new VersionOverlayRow(r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetTime(5), r.GetTime(6)), ct, Sql.Uuid(layerId));

    /// <summary>What the prune removes: unused for the retention, or built for another model with no live token naming it.</summary>
    private const string PrunableOverlay = """
        (v.last_used_at < $2
           OR (v.schema_hash <> $1 AND NOT EXISTS (
               SELECT 1 FROM api_tokens t WHERE t.kind = 'preview' AND t.revoked_at IS NULL AND (t.expires_at IS NULL OR t.expires_at > $3)
               AND t.details -> 'versions' ->> 'overlay' = v.layer_id::text)))
        """;

    public async ValueTask<int> PruneVersionOverlaysAsync(string appliedHash, DateTimeOffset usedBefore, DateTimeOffset now, CancellationToken ct)
    {
        // Two statements, not one DELETE. preview.createToken upserts the overlay's row and inserts the token naming it in one
        // transaction; a DELETE waiting on that row re-checks it when the build commits, but its NOT EXISTS still reads the
        // statement's snapshot, from before the token (EvalPlanQual re-runs no subquery), and would remove an overlay a live
        // token reads. So the rows are locked first, skipping any a build holds now, and removed by a statement whose snapshot
        // comes after those locks: it sees every token committed with a build of a row it holds, and a build that comes later
        // waits for the row, then builds it again.
        var locked = await ListAsync($"SELECT v.layer_id FROM version_overlays v WHERE {PrunableOverlay} FOR UPDATE OF v SKIP LOCKED",
            r => r.GetGuid(0), ct, Sql.Text(appliedHash), Sql.Time(usedBefore), Sql.Time(now)).ConfigureAwait(false);
        if (locked.Count == 0)
        {
            return 0;
        }
        return await ExecuteAsync($"DELETE FROM version_overlays v WHERE v.layer_id = ANY($4) AND {PrunableOverlay}",
            ct, Sql.Text(appliedHash), Sql.Time(usedBefore), Sql.Time(now), Sql.UuidArray(locked)).ConfigureAwait(false);
    }

    public ValueTask<RouteRow?> GetCanonicalRouteAsync(string siteId, string locale, Guid entryId, CancellationToken ct) =>
        SingleAsync($"{RouteSelect} WHERE r.site_id = $1 AND r.locale = $2 AND r.entry_id = $3 AND r.kind = 'canonical'",
            MapRoute, ct, Sql.Text(siteId), Sql.Text(locale), Sql.Uuid(entryId));

    public ValueTask<RouteRow?> GetCanonicalRouteWithUntilAsync(string siteId, string locale, Guid entryId, CancellationToken ct) =>
        SingleAsync($"""
            SELECT r.site_id, r.locale,
                   CASE WHEN a.id IS NULL THEN r.path WHEN a.path = '/' THEN '/' || r.path ELSE a.path || '/' || r.path END,
                   r.entry_id, r.kind, r.created_at, coalesce(r.anchor_key, a.anchor_key), coalesce(r.anchor_entry_id, a.anchor_entry_id), a.path,
                   r.status, r.location, r.source_entry_id, r.expires_at, r.id, r.anchor_route_id,
                   (SELECT jsonb_agg(jsonb_build_array(p.locale, p.publish_until::text))::text FROM parts p
                    WHERE p.entry_id = r.entry_id AND p.publish_until IS NOT NULL)
            FROM routes r LEFT JOIN routes a ON a.id = r.anchor_route_id
            WHERE r.site_id = $1 AND r.locale = $2 AND r.entry_id = $3 AND r.kind = 'canonical'
            """,
            r => MapRoute(r) with { PublishUntilTimes = StoredPublishUntil.Parse(r.GetText(15)) },
            ct, Sql.Text(siteId), Sql.Text(locale), Sql.Uuid(entryId));

    /// <summary>
    /// The routes of a kind ($4) at a full path ($3): a full-path row, or one below an anchor whose path is one of the
    /// path's prefixes ($5, enumerated in code so the anchor lookup uses an index).
    /// </summary>
    internal const string HoldersSql = """
        SELECT r.site_id, r.locale, r.path, r.entry_id, r.kind, r.created_at, r.anchor_key, r.anchor_entry_id, NULL::text, r.status, r.location, r.source_entry_id, r.expires_at,
               r.id, r.anchor_route_id
        FROM routes r
        WHERE r.site_id = $1 AND r.locale = $2 AND r.kind = $4 AND r.anchor_route_id IS NULL AND r.path = $3
        UNION ALL
        SELECT r.site_id, r.locale, $3, r.entry_id, r.kind, r.created_at, r.anchor_key, r.anchor_entry_id, a.path, r.status, r.location, r.source_entry_id, r.expires_at,
               r.id, r.anchor_route_id
        FROM routes a
        JOIN routes r ON r.anchor_route_id = a.id AND r.kind = $4
                     AND r.path = CASE WHEN a.path = '/' THEN substr($3, 2) ELSE substr($3, length(a.path) + 2) END
        WHERE a.site_id = $1 AND a.locale = $2 AND a.kind IN ('mount', 'anchor') AND a.path = ANY($5)
        """;

    public async ValueTask<IReadOnlyList<RouteRow>> FindRouteHoldersAsync(string siteId, string locale, string path, CancellationToken ct) =>
        await ListAsync(HoldersSql, MapRoute, ct, Sql.Text(siteId), Sql.Text(locale), Sql.Text(path), Sql.Text(RouteRow.Canonical),
            Sql.TextArray(Aronia.Content.RoutePaths.Prefixes(path))).ConfigureAwait(false);

    public async ValueTask DeleteEntryRouteAsync(string siteId, string locale, Guid entryId, string kind, CancellationToken ct) =>
        await WriteAsync("DELETE FROM routes WHERE site_id = $1 AND locale = $2 AND entry_id = $3 AND kind = $4",
            ct, Sql.Text(siteId), Sql.Text(locale), Sql.Uuid(entryId), Sql.Text(kind)).ConfigureAwait(false);

    /// <summary>
    /// The route's anchor id is worked out by the statement that inserts it, so that writing it reads nothing: a publish holds
    /// its writes back, and a read would send them (<see cref="PendingWrites"/>).
    /// </summary>
    public async ValueTask InsertEntryRouteAsync(RouteRow route, CancellationToken ct)
    {
        if (route is { AnchorKey: { } key, AnchorEntryId: { } anchorEntry, AnchorPath: { } anchorPath })
        {
            // A reference prefix's anchor row is created with the first route below it.
            await WriteAsync(
                "INSERT INTO routes (site_id, locale, path, entry_id, kind, anchor_key, anchor_entry_id, created_at) SELECT $1, $2, $3, $4, $5, $6, $4, $7 " +
                $"WHERE NOT EXISTS ({AnchorIdSql("$1", "$2", "$6", "$4")})",
                ct, Sql.Text(route.SiteId), Sql.Text(route.Locale), Sql.Text(anchorPath), Sql.Uuid(anchorEntry), Sql.Text(RouteRow.Anchor), Sql.Text(key),
                Sql.Time(route.CreatedAt)).ConfigureAwait(false);
        }
        if (route.Kind is RouteRow.Canonical or RouteRow.Fallback)
        {
            // A redirect from route history at this path is superseded by the page now there.
            await WriteAsync("DELETE FROM routes WHERE site_id = $1 AND locale = $2 AND path = $3 AND kind = 'redirect' AND source_entry_id IS NULL",
                ct, Sql.Text(route.SiteId), Sql.Text(route.Locale), Sql.Text(route.Path)).ConfigureAwait(false);
        }
        if (route.AnchorKey is null)
        {
            await WriteAsync(
                "INSERT INTO routes (site_id, locale, path, entry_id, kind, status, created_at) VALUES ($1, $2, $3, $4, $5, $6, $7)",
                ct, Sql.Text(route.SiteId), Sql.Text(route.Locale), Sql.Text(route.Path), Sql.Uuid(route.EntryId), Sql.Text(route.Kind),
                Sql.Int(route.Status), Sql.Time(route.CreatedAt)).ConfigureAwait(false);
            return;
        }
        // Mounts are written before the routes below them. One that is missing anyway leaves the path null, which the column refuses.
        await WriteAsync(
            "INSERT INTO routes (site_id, locale, path, entry_id, kind, anchor_route_id, anchor_key, anchor_entry_id, status, created_at) " +
            "SELECT $1, $2, CASE WHEN a.id IS NOT NULL THEN $3 END, $4, $5, a.id, $6, $7, $8, $9 " +
            $"FROM (SELECT ({AnchorIdSql("$1", "$2", "$6", "$7")}) AS id) a",
            ct, Sql.Text(route.SiteId), Sql.Text(route.Locale), Sql.Text(route.StoredPath), Sql.Uuid(route.EntryId), Sql.Text(route.Kind),
            Sql.Text(route.AnchorKey), Sql.Uuid(route.AnchorEntryId), Sql.Int(route.Status), Sql.Time(route.CreatedAt)).ConfigureAwait(false);
    }

    public async ValueTask InsertRedirectAsync(RouteRow redirect, CancellationToken ct)
    {
        var anchorId = redirect.AnchorKey is { } key ? await AnchorIdAsync(redirect.SiteId, redirect.Locale, key, redirect.AnchorEntryId, ct).ConfigureAwait(false) : null;
        await WriteAsync(
            "INSERT INTO routes (site_id, locale, path, entry_id, kind, anchor_route_id, anchor_key, anchor_entry_id, status, location, source_entry_id, expires_at, created_at) " +
            "VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13)",
            ct, Sql.Text(redirect.SiteId), Sql.Text(redirect.Locale), Sql.Text(redirect.Path), Sql.Uuid(redirect.EntryId), Sql.Text(redirect.Kind), Sql.Uuid(anchorId),
            Sql.Text(redirect.AnchorKey), Sql.Uuid(redirect.AnchorEntryId), Sql.Int(redirect.Status), Sql.Text(redirect.Location), Sql.Uuid(redirect.SourceEntryId),
            Sql.Time(redirect.ExpiresAt), Sql.Time(redirect.CreatedAt)).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyList<AnchorPrefixRedirect>> GetPrefixRedirectsAsync(IReadOnlyCollection<Guid> anchorIds, CancellationToken ct) =>
        anchorIds.Count == 0 ? [] :
        await ListAsync(
            """
            SELECT r.anchor_route_id, r.path, r.created_at, r.expires_at FROM routes r
            WHERE r.kind = 'prefixRedirect' AND r.anchor_route_id = ANY ($1)
            """,
            r => new AnchorPrefixRedirect(r.GetGuid(0), r.GetString(1), r.GetTime(2), r.GetTimeOrNull(3)), ct, Sql.UuidArray(anchorIds)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<RouteRow>> GetPathsBehindPrefixRedirectsAsync(string siteId, string locale, IReadOnlyCollection<string> paths, IReadOnlyCollection<Guid> exceptAnchors,
        DateTimeOffset now, CancellationToken ct) =>
        await ListAsync(
            """
            SELECT x.path, c.path, c.entry_id, x.created_at, x.expires_at, c.kind
            FROM routes x JOIN routes c ON c.anchor_route_id = x.anchor_route_id AND c.kind IN ('canonical', 'fallback') AND c.created_at < x.created_at
            WHERE x.site_id = $1 AND x.locale = $2 AND x.path = ANY ($3) AND x.kind = 'prefixRedirect' AND x.source_entry_id IS NULL
              AND NOT (x.anchor_route_id = ANY ($4)) AND (x.expires_at IS NULL OR x.expires_at > $5)
            ORDER BY x.path, (c.kind = 'canonical') DESC, c.entry_id
            """,
            r => new RouteRow(siteId, locale, RouteRow.Join(r.GetString(0), r.GetString(1)), r.GetGuid(2), RouteRow.Redirect, r.GetTime(3))
            {
                AnchorPath = r.GetString(0), LeftKind = r.GetString(5), Status = 301, ExpiresAt = r.GetTimeOrNull(4),
            },
            ct, Sql.Text(siteId), Sql.Text(locale), Sql.TextArray(paths), Sql.UuidArray(exceptAnchors), Sql.Time(now)).ConfigureAwait(false);

    public async ValueTask DeletePrefixRedirectsAsync(Guid anchorId, IReadOnlyCollection<string> paths, CancellationToken ct) =>
        await WriteAsync("DELETE FROM routes WHERE anchor_route_id = $1 AND kind = 'prefixRedirect' AND path = ANY ($2)", ct, Sql.Uuid(anchorId), Sql.TextArray(paths)).ConfigureAwait(false);

    /// <summary>Clears the history redirects this publish replaces, or that a live fallback now supersedes.</summary>
    internal const string DeleteHistoryRedirectsForWriteSql =
        """
        DELETE FROM routes x
        USING (
            SELECT h.id
            FROM unnest($1::text[], $2::text[], $3::text[], $4::bool[], $5::jsonb[]) AS k(site_id, locale, path, replaces, prefixes)
            CROSS JOIN LATERAL (
                SELECT r.id FROM routes r
                WHERE r.site_id = k.site_id AND r.locale = k.locale AND r.path = k.path
                  AND r.kind = 'redirect' AND r.source_entry_id IS NULL
                OFFSET 0
            ) h
            WHERE k.replaces
               OR EXISTS (SELECT 1 FROM routes r WHERE r.site_id = k.site_id AND r.locale = k.locale AND r.path = k.path
                                             AND r.anchor_route_id IS NULL AND r.kind IN ('canonical', 'fallback') OFFSET 0)
               OR EXISTS (SELECT 1 FROM routes a
                          JOIN routes r ON r.anchor_route_id = a.id AND r.kind IN ('canonical', 'fallback')
                            AND r.path = CASE WHEN a.path = '/' THEN substr(k.path, 2) ELSE substr(k.path, length(a.path) + 2) END
                          WHERE a.site_id = k.site_id AND a.locale = k.locale AND a.kind IN ('mount', 'anchor')
                            AND a.path = ANY (ARRAY(SELECT jsonb_array_elements_text(k.prefixes)))
                          OFFSET 0)
        ) s
        WHERE x.id = s.id
        """;

    /// <summary>Writes the path's chosen history redirect where no canonical or fallback route is live there now.</summary>
    internal const string InsertHistoryRedirectsSql =
        """
        INSERT INTO routes (site_id, locale, path, entry_id, kind, status, expires_at, created_at)
        SELECT k.site_id, k.locale, k.path, k.entry_id, 'redirect', 301, k.expires_at, k.created_at
        FROM unnest($1::text[], $2::text[], $3::text[], $4::uuid[], $5::text[], $6::timestamptz[], $7::timestamptz[], $8::bool[], $9::text[], $10::jsonb[])
             AS k(site_id, locale, path, entry_id, left_kind, created_at, expires_at, replaces, anchor_path, prefixes)
        WHERE NOT EXISTS (SELECT 1 FROM routes r WHERE r.site_id = k.site_id AND r.locale = k.locale AND r.path = k.path
                                                     AND r.anchor_route_id IS NULL AND r.kind IN ('canonical', 'fallback') OFFSET 0)
          AND NOT EXISTS (SELECT 1 FROM routes a
                          JOIN routes r ON r.anchor_route_id = a.id AND r.kind IN ('canonical', 'fallback')
                            AND r.path = CASE WHEN a.path = '/' THEN substr(k.path, 2) ELSE substr(k.path, length(a.path) + 2) END
                          WHERE a.site_id = k.site_id AND a.locale = k.locale AND a.kind IN ('mount', 'anchor')
                            AND a.path = ANY (ARRAY(SELECT jsonb_array_elements_text(k.prefixes)))
                          OFFSET 0)
          AND ((
              (k.replaces OR NOT EXISTS (SELECT 1 FROM routes x WHERE x.site_id = k.site_id AND x.locale = k.locale AND x.path = k.path
                                                       AND x.kind = 'redirect' AND x.source_entry_id IS NULL OFFSET 0))
              AND NOT EXISTS (SELECT 1 FROM routes p
                              WHERE p.site_id = k.site_id AND p.locale = k.locale AND p.kind = 'prefixRedirect'
                                AND p.path = ANY (ARRAY(SELECT jsonb_array_elements_text(k.prefixes)))
                                AND CASE WHEN p.source_entry_id IS NOT NULL THEN NOT (k.replaces) AND length(p.path) >= length(k.anchor_path)
                                    ELSE p.created_at >= k.created_at AND EXISTS (
                                        SELECT 1 FROM routes c WHERE c.anchor_route_id = p.anchor_route_id AND c.kind IN ('canonical', 'fallback')
                                          AND (c.kind = 'canonical' OR (k.left_kind = 'fallback' AND c.entry_id <= k.entry_id)) AND c.created_at < p.created_at
                                          AND c.path = CASE WHEN p.path = '/' THEN substr(k.path, 2) ELSE substr(k.path, length(p.path) + 2) END OFFSET 0) END
                              OFFSET 0)))
        """;

    public async ValueTask WriteHistoryRedirectsAsync(IReadOnlyList<RouteHistoryRow> redirects, CancellationToken ct)
    {
        if (redirects.Count == 0)
        {
            return;
        }
        await WriteAsync(DeleteHistoryRedirectsForWriteSql, ct,
            Sql.TextArray(redirects.Select(r => r.SiteId)), Sql.TextArray(redirects.Select(r => r.Locale)), Sql.TextArray(redirects.Select(r => r.Path)),
            Sql.BoolArray(redirects.Select(r => r.Replaces)), PrefixesOf(redirects.Select(r => r.Path))).ConfigureAwait(false);
        await WriteAsync(InsertHistoryRedirectsSql, ct,
            Sql.TextArray(redirects.Select(r => r.SiteId)), Sql.TextArray(redirects.Select(r => r.Locale)), Sql.TextArray(redirects.Select(r => r.Path)),
            Sql.UuidArray(redirects.Select(r => r.EntryId)), Sql.TextArray(redirects.Select(r => r.LeftKind)),
            Sql.TimeArray(redirects.Select(r => (DateTimeOffset?)r.CreatedAt)), Sql.TimeArray(redirects.Select(r => r.ExpiresAt)),
            Sql.BoolArray(redirects.Select(r => r.Replaces)), Sql.TextArray(redirects.Select(r => r.AnchorPath ?? "")), PrefixesOf(redirects.Select(r => r.Path))).ConfigureAwait(false);
    }

    public ValueTask<IReadOnlyList<IReadOnlyList<MovedRoute>>> MoveDescendantRoutesAsync(IReadOnlyList<SubtreeMove> moves, CancellationToken ct) =>
        ListEachAsync(
            MoveDescendantRoutesSql,
            [.. moves.Select(m => new[]
            {
                Sql.Text(m.SiteId), Sql.Text(m.Locale), Sql.Uuid(m.EntryId), Sql.Text(Prefix(m.OldPath)), Sql.Text(Prefix(m.NewPath)), Sql.UuidArray([.. m.Excluding]),
            })],
            r => new MovedRoute(r.GetGuid(0), r.GetString(1), r.GetString(2)), ct);

    // The root page's path is the locale prefix ('/' without one), which its children's paths extend.
    private static string Prefix(string path) => path == "/" ? "" : path;

    internal static readonly string MoveDescendantRoutesSql =
        $$"""
        WITH below AS MATERIALIZED (
            SELECT p.entry_id, p.tree_path FROM placements t
            CROSS JOIN LATERAL (
                SELECT p.entry_id, p.tree_path FROM placements p
                WHERE p.tree_path ~>=~ (t.tree_path || '/') AND p.tree_path ~<~ (t.tree_path || '0')
                OFFSET 0
            ) p
            WHERE t.entry_id = $3
        ), excluded AS MATERIALIZED (
            -- A tree path names every page down to the entry itself, so this costs what the subtree is, not that
            -- times how many are excluded.
            SELECT DISTINCT b.entry_id FROM below b CROSS JOIN LATERAL unnest(string_to_array(b.tree_path, '/')) AS above(id)
            JOIN unnest($6::uuid[]) AS ex(id) ON ex.id::text = above.id
        ), descendants AS MATERIALIZED (
            SELECT b.entry_id FROM below b WHERE NOT EXISTS (SELECT 1 FROM excluded e WHERE e.entry_id = b.entry_id)
        ), old AS MATERIALIZED (
            SELECT r.id, r.path, r.kind FROM descendants d
            CROSS JOIN LATERAL (
                SELECT r.id, r.path, r.kind, r.site_id, r.locale, r.anchor_route_id FROM routes r
                WHERE r.entry_id = d.entry_id
                OFFSET 0
            ) r
            WHERE r.site_id = $1 AND r.locale = $2 AND r.kind IN ('canonical', 'fallback') AND r.anchor_route_id IS NULL
              AND left(r.path, length($4) + 1) = $4 || '/'
        ), moved AS (
            UPDATE routes r SET path = $5 || substr(r.path, length($4) + 1)
            FROM old WHERE r.id = old.id
            RETURNING r.entry_id, r.path, r.kind, old.path AS old_path
        ), rewritten AS MATERIALIZED (
            SELECT d.site_id, d.entry_id, d.locale, jsonb_set(d.doc, '{sys,url}', to_jsonb(m.path)) AS doc, d.etag
            FROM (SELECT entry_id, path FROM moved WHERE kind = 'canonical') m
            CROSS JOIN LATERAL (
                SELECT d.site_id, d.entry_id, d.locale, d.doc, d.etag FROM published_documents d
                WHERE d.site_id = $1 AND d.locale = $2 AND d.entry_id = m.entry_id
                OFFSET 0
            ) d
        ), docs AS (
            UPDATE published_documents d SET doc = w.doc, etag = {{EtagOf("w.doc")}}
            FROM rewritten w
            WHERE d.site_id = w.site_id AND d.entry_id = w.entry_id AND d.locale = w.locale
            RETURNING d.site_id, d.entry_id, d.locale, d.etag, w.etag AS before
        ), texts AS (
            -- The texts snippets are excerpted from are still these documents': only a URL changed. One the indexer is
            -- writing now is left (its snippets are built from the document until it is indexed again), so this waits for nothing.
            SELECT s.site_id, s.entry_id, s.locale, docs.etag FROM docs
            CROSS JOIN LATERAL (
                SELECT s.site_id, s.entry_id, s.locale FROM search_documents s
                WHERE s.site_id = docs.site_id AND s.entry_id = docs.entry_id AND s.locale = docs.locale
                  AND s.snippet_etag = docs.before
                OFFSET 0
                FOR UPDATE OF s SKIP LOCKED
            ) s
        ), kept AS (
            UPDATE search_documents s SET snippet_etag = t.etag FROM texts t
            WHERE s.site_id = t.site_id AND s.entry_id = t.entry_id AND s.locale = t.locale
            RETURNING 1
        )
        SELECT entry_id, old_path, kind FROM moved
        """;

    /// <summary>
    /// Deletes the route-history redirects at the paths of these entries' routes. The path of each moved route is looked
    /// up among the redirects by index: a join over statistics from before a large publish compared every redirect with
    /// every moved page.
    /// </summary>
    internal const string DeleteSupersededRedirectsSql =
        """
        DELETE FROM routes x
        USING (
            SELECT r.id
            FROM routes c
            CROSS JOIN LATERAL (
                SELECT r.id FROM routes r
                WHERE r.site_id = c.site_id AND r.locale = c.locale AND r.path = c.path
                  AND r.kind = 'redirect' AND r.source_entry_id IS NULL
                OFFSET 0
            ) r
            WHERE c.site_id = $2 AND c.locale = $3 AND c.kind IN ('canonical', 'fallback') AND c.anchor_route_id IS NULL
              AND c.entry_id = ANY($1)
        ) s
        WHERE x.id = s.id
        """;

    public async ValueTask DeleteSupersededRedirectsAsync(string siteId, string locale, IReadOnlyCollection<Guid> entryIds, CancellationToken ct) =>
        await WriteAsync(DeleteSupersededRedirectsSql, ct, Sql.UuidArray([.. entryIds]), Sql.Text(siteId), Sql.Text(locale)).ConfigureAwait(false);

    public async ValueTask DeleteSupersededRedirectsBelowAsync(RouteRow anchor, CancellationToken ct)
    {
        // From the redirects below the path (usually none), each looked up among the anchor's routes: there can be many of
        // those. OFFSET 0 keeps that one look-up by index per redirect.
        var prefix = anchor.Path == "/" ? "" : anchor.Path;
        await WriteAsync(
            """
            DELETE FROM routes x
            WHERE x.site_id = $1 AND x.locale = $2 AND x.path ~>=~ $3 AND x.path ~<~ $4 AND x.kind = 'redirect' AND x.source_entry_id IS NULL
              AND EXISTS (SELECT 1 FROM routes c WHERE c.anchor_route_id = $5 AND c.kind IN ('canonical', 'fallback') AND c.path = substr(x.path, $6) OFFSET 0)
            """,
            ct, Sql.Text(anchor.SiteId), Sql.Text(anchor.Locale), Sql.Text(prefix + "/"), Sql.Text(prefix + "0"), Sql.Uuid(anchor.Id), Sql.Int(prefix.Length + 2)).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyList<RouteRow>> GetDescendantRoutesAsync(Guid entryId, string siteId, string locale, CancellationToken ct) =>
        await ListAsync(DescendantRoutesSql, MapRoute, ct, Sql.Uuid(entryId), Sql.Text(siteId), Sql.Text(locale)).ConfigureAwait(false);

    internal static readonly string DescendantRoutesSql =
        $"""
        SELECT route.site_id, route.locale, route.path, route.entry_id, route.kind, route.created_at,
               route.anchor_key, route.anchor_entry_id, route.anchor_path, route.status, route.location,
               route.source_entry_id, route.expires_at, route.id, route.anchor_route_id
        FROM (
            SELECT p.entry_id FROM placements t
            CROSS JOIN LATERAL (
                SELECT p.entry_id FROM placements p
                WHERE p.tree_path ~>=~ (t.tree_path || '/') AND p.tree_path ~<~ (t.tree_path || '0')
                OFFSET 0
            ) p
            WHERE t.entry_id = $1
        ) d
        CROSS JOIN LATERAL (
            {RouteSelect}
            WHERE r.entry_id = d.entry_id
            OFFSET 0
        ) route(site_id, locale, path, entry_id, kind, created_at, anchor_key, anchor_entry_id, anchor_path,
                status, location, source_entry_id, expires_at, id, anchor_route_id)
        WHERE route.site_id = $2 AND route.locale = $3 AND route.kind = 'canonical' AND route.anchor_route_id IS NULL
        ORDER BY route.path
        """;

    // Anchors

    private static string AnchorIdSql(string site, string locale, string key, string anchorEntry) =>
        $"SELECT id FROM routes WHERE site_id = {site} AND locale = {locale} AND anchor_key = {key} AND kind IN ('mount', 'anchor') AND anchor_entry_id IS NOT DISTINCT FROM {anchorEntry}";

    private async ValueTask<Guid?> AnchorIdAsync(string siteId, string locale, string key, Guid? anchorEntry, CancellationToken ct)
    {
        await using var command = await CommandAsync(ct, AnchorIdSql("$1", "$2", "$3", "$4"), Sql.Text(siteId), Sql.Text(locale), Sql.Text(key), Sql.Uuid(anchorEntry));
        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) as Guid?;
    }

    private async ValueTask<Guid> InsertAnchorRowAsync(string kind, string siteId, string locale, string path, Guid entryId, string key, Guid? anchorEntry, DateTimeOffset now,
        CancellationToken ct)
    {
        await using var command = await CommandAsync(ct, 
            "INSERT INTO routes (site_id, locale, path, entry_id, kind, anchor_key, anchor_entry_id, created_at) VALUES ($1, $2, $3, $4, $5, $6, $7, $8) RETURNING id",
            Sql.Text(siteId), Sql.Text(locale), Sql.Text(path), Sql.Uuid(entryId), Sql.Text(kind), Sql.Text(key), Sql.Uuid(anchorEntry), Sql.Time(now));
        return (Guid)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
    }

    public async ValueTask<IReadOnlyList<RouteRow>> GetAnchorsAsync(string siteId, CancellationToken ct) =>
        await ListAsync($"{RouteSelect} WHERE r.site_id = $1 AND r.kind IN ('mount', 'anchor') ORDER BY r.anchor_key, r.locale", MapRoute, ct, Sql.Text(siteId)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<RouteRow>> GetAnchorsOfEntryAsync(Guid entryId, CancellationToken ct) =>
        await ListAsync($"{RouteSelect} WHERE r.kind = 'anchor' AND r.anchor_entry_id = $1 ORDER BY r.site_id, r.locale, r.anchor_key", MapRoute, ct, Sql.Uuid(entryId)).ConfigureAwait(false);

    public async ValueTask<string?> SetAnchorAsync(RouteRow anchor, IReadOnlyCollection<Guid> along, DateTimeOffset redirectExpiry, CancellationToken ct)
    {
        var rows = await ListAsync(
            "SELECT id, path, entry_id FROM routes WHERE site_id = $1 AND locale = $2 AND kind = $3 AND anchor_key = $4 AND anchor_entry_id IS NOT DISTINCT FROM $5",
            r => (Id: r.GetGuid(0), Path: r.GetString(1), Entry: r.GetGuid(2)), ct,
            Sql.Text(anchor.SiteId), Sql.Text(anchor.Locale), Sql.Text(anchor.Kind), Sql.Text(anchor.AnchorKey), Sql.Uuid(anchor.AnchorEntryId)).ConfigureAwait(false);
        (Guid Id, string Path, Guid Entry)? existing = rows.Count > 0 ? rows[0] : null;
        Guid id;
        if (existing is not { } row)
        {
            id = await InsertAnchorRowAsync(anchor.Kind, anchor.SiteId, anchor.Locale, anchor.Path, anchor.EntryId, anchor.AnchorKey!, anchor.AnchorEntryId, anchor.CreatedAt, ct).ConfigureAwait(false);
        }
        else
        {
            id = row.Id;
            if (row.Path == anchor.Path && row.Entry == anchor.EntryId)
            {
                return row.Path;
            }
            await WriteAsync("UPDATE routes SET path = $2, entry_id = $3 WHERE id = $1", ct, Sql.Uuid(id), Sql.Text(anchor.Path), Sql.Uuid(anchor.EntryId)).ConfigureAwait(false);
            if (row.Path != anchor.Path)
            {
                // One prefix redirect for everything below the old path.
                await DeleteLeftBehindAsync(row.Path).ConfigureAwait(false);
                await WriteAsync(
                    "INSERT INTO routes (site_id, locale, path, entry_id, kind, anchor_route_id, anchor_key, anchor_entry_id, status, expires_at, created_at) " +
                    "VALUES ($1, $2, $3, $4, 'prefixRedirect', $5, $6, $7, 301, $8, $9)",
                    ct, Sql.Text(anchor.SiteId), Sql.Text(anchor.Locale), Sql.Text(row.Path), Sql.Uuid(anchor.EntryId), Sql.Uuid(id), Sql.Text(anchor.AnchorKey),
                    Sql.Uuid(anchor.AnchorEntryId), Sql.Time(redirectExpiry), Sql.Time(anchor.CreatedAt)).ConfigureAwait(false);
            }
        }
        if (existing?.Path != anchor.Path)
        {
            // A prefix redirect from the anchor's new path would send its own routes away. One where it already was is of a prefix
            // that left the path since: the URLs below that one still need it when the mount only gets another page.
            await DeleteLeftBehindAsync(anchor.Path).ConfigureAwait(false);
        }
        return existing?.Path;

        async ValueTask DeleteLeftBehindAsync(string path) => await WriteAsync(
            """
            DELETE FROM routes WHERE site_id = $1 AND locale = $2 AND path = $3 AND kind = 'prefixRedirect' AND source_entry_id IS NULL
              AND (anchor_route_id IS NULL OR NOT (anchor_route_id = ANY ($4)))
            """,
            ct, Sql.Text(anchor.SiteId), Sql.Text(anchor.Locale), Sql.Text(path), Sql.UuidArray(along)).ConfigureAwait(false);
    }

    public async ValueTask<bool> DeleteAnchorIfUnusedAsync(string siteId, string locale, string kind, string key, Guid? anchorEntry, CancellationToken ct)
    {
        var id = await AnchorIdAsync(siteId, locale, key, anchorEntry, ct).ConfigureAwait(false);
        if (id is null)
        {
            return true;
        }
        await using (var command = await CommandAsync(ct, "SELECT EXISTS (SELECT 1 FROM routes WHERE anchor_route_id = $1 AND kind IN ('canonical', 'fallback'))", Sql.Uuid(id)))
        {
            if ((bool)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!)
            {
                return false;
            }
        }
        // The anchor's prefix redirects (its earlier paths) keep working for their retention period: they become prefix
        // redirects to the anchor's last path, where each route that was below it left a redirect of its own. One
        // from a path that another anchor left along with it isn't needed: that one's says the same, and goes on following it.
        await WriteAsync(
            """
            DELETE FROM routes x WHERE x.anchor_route_id = $1 AND x.kind = 'prefixRedirect'
              AND EXISTS (SELECT 1 FROM routes o WHERE o.site_id = x.site_id AND o.locale = x.locale AND o.path = x.path AND o.kind = 'prefixRedirect'
                                                   AND o.source_entry_id IS NULL AND o.id <> x.id)
            """, ct, Sql.Uuid(id)).ConfigureAwait(false);
        await WriteAsync(
            """
            UPDATE routes x SET anchor_route_id = NULL, location = a.path
            FROM routes a WHERE a.id = $1 AND x.anchor_route_id = a.id AND x.kind = 'prefixRedirect'
            """, ct, Sql.Uuid(id)).ConfigureAwait(false);
        await WriteAsync("DELETE FROM routes WHERE anchor_route_id = $1", ct, Sql.Uuid(id)).ConfigureAwait(false);
        await WriteAsync("DELETE FROM routes WHERE id = $1 AND kind = $2", ct, Sql.Uuid(id), Sql.Text(kind)).ConfigureAwait(false);
        return true;
    }

    public async ValueTask<IReadOnlyList<Guid>> GetAnchoredEntriesAsync(string siteId, string locale, string key, Guid? anchorEntry, int limit, CancellationToken ct) =>
        await ListAsync(
            """
            SELECT r.entry_id FROM routes a JOIN routes r ON r.anchor_route_id = a.id AND r.kind = 'canonical'
            WHERE a.site_id = $1 AND a.locale = $2 AND a.anchor_key = $3 AND a.kind IN ('mount', 'anchor') AND a.anchor_entry_id IS NOT DISTINCT FROM $4
            ORDER BY r.entry_id LIMIT $5
            """,
            r => r.GetGuid(0), ct, Sql.Text(siteId), Sql.Text(locale), Sql.Text(key), Sql.Uuid(anchorEntry), Sql.Int(limit)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<(Guid TreeEntry, Guid AnchoredEntry, string Path)>> FindAnchorCollisionsAsync(string siteId, string locale, string key, Guid? anchorEntry,
        string newPath, string below, int limit, CancellationToken ct) =>
        await ListAsync(AnchorCollisionsSql,
            r => (r.GetGuid(0), r.GetGuid(1), r.GetString(2)), ct, Sql.Text(siteId), Sql.Text(locale), Sql.Text(key), Sql.Uuid(anchorEntry), Sql.Text(newPath), Sql.Int(limit), Sql.Text(below)).ConfigureAwait(false);

    /// <summary>
    /// Looks the path of each route below the anchor up, whatever the statistics say: with ones from before the site had its pages, every
    /// index looks like it leads to one row, also one that only narrows to the site, and the join read the site's routes again for each
    /// page. No partial index is chosen for an <c>IS TRUE</c>, which leaves <c>routes_path_prefix</c>.
    /// </summary>
    internal const string AnchorCollisionsSql =
        """
        SELECT t.entry_id, r.entry_id, t.path
        FROM routes a
        JOIN routes r ON r.anchor_route_id = a.id AND r.kind = 'canonical'
        CROSS JOIN LATERAL (
            SELECT t.entry_id, t.path FROM routes t
            WHERE t.site_id = $1 AND t.locale = $2 AND t.path = CASE WHEN $5 = '/' THEN '/' ELSE $5 || '/' END || substr(r.path, length($7) + 1)
              AND (t.kind = 'canonical' AND t.anchor_route_id IS NULL) IS TRUE
            LIMIT 1
        ) t
        WHERE a.site_id = $1 AND a.locale = $2 AND a.anchor_key = $3 AND a.kind IN ('mount', 'anchor') AND a.anchor_entry_id IS NOT DISTINCT FROM $4
          AND substr(r.path, 1, length($7)) = $7
        ORDER BY t.path LIMIT $6
        """;

    public async ValueTask<IReadOnlyList<RouteRow>> FindAnchorsNearAsync(IReadOnlyCollection<(string SiteId, string Locale, string Path)> places, CancellationToken ct) =>
        places.Count == 0 ? [] : await ListAsync(
            // "0" is the character after "/": a range of routes_path_prefix per place.
            $"""
            {RouteSelect} WHERE r.id IN (
                SELECT near.id FROM unnest($1::text[], $2::text[], $3::text[], $4::jsonb[]) AS k(site_id, locale, path, above)
                CROSS JOIN LATERAL (
                    SELECT a.id FROM routes a WHERE a.site_id = k.site_id AND a.locale = k.locale AND a.kind IN ('mount', 'anchor')
                      AND a.path = ANY (ARRAY(SELECT jsonb_array_elements_text(k.above)))
                    UNION ALL
                    SELECT a.id FROM routes a WHERE a.site_id = k.site_id AND a.locale = k.locale AND a.kind IN ('mount', 'anchor')
                      AND a.path ~>=~ (rtrim(k.path, '/') || '/') AND a.path ~<~ (rtrim(k.path, '/') || '0')
                ) near)
            """,
            MapRoute, ct, Sql.TextArray(places.Select(p => p.SiteId)), Sql.TextArray(places.Select(p => p.Locale)), Sql.TextArray(places.Select(p => p.Path)),
            PrefixesOf(places.Select(p => RouteRow.Join(p.Path, "-")))).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<(int Pair, Guid UpperEntry, Guid LowerEntry, string Path)>> FindSharedPathsAsync(IReadOnlyList<AnchorPair> pairs, int limit, CancellationToken ct)
    {
        var found = new List<(int Pair, Guid UpperEntry, Guid LowerEntry, string Path)>();
        foreach (var group in pairs.Select((pair, n) => (Pair: pair, N: n)).GroupBy(p => p.Pair.Below.Length > 0))
        {
            var some = group.ToList();
            found.AddRange(await ListAsync(SharedPathsSql(nested: group.Key), r => (some[(int)r.GetInt64(0) - 1].N, r.GetGuid(1), r.GetGuid(2), r.GetString(3)), ct,
                Sql.TextArray(some.Select(p => p.Pair.SiteId)), Sql.TextArray(some.Select(p => p.Pair.Locale)), Sql.UuidArray(some.Select(p => p.Pair.Upper)),
                Sql.UuidArray(some.Select(p => p.Pair.Lower)), Sql.TextArray(some.Select(p => p.Pair.Below)), Sql.Int(limit)).ConfigureAwait(false));
        }
        return [.. found.OrderBy(f => f.Pair).Take(limit)];
    }

    /// <summary>
    /// Goes through the routes of the pair's anchor that has fewer and looks each up below the other. Which one that is comes from asking both
    /// whether they have more than 64, 512, … until one hasn't, so a page below a mount with many isn't paid for by all of them.
    /// The planner knows neither (an anchor's routes are what an average one has), so the lookups are written as such. Below a longer
    /// way only the upper anchor's routes that begin with it count: a range of <c>routes_path_prefix</c>.
    /// </summary>
    private static string SharedPathsSql(bool nested)
    {
        const string lowers = "l.anchor_route_id = p.lower_id AND l.kind = 'canonical'";
        // IS NOT DISTINCT FROM uses no index: the planner would read all the anchor's routes to combine them with the range.
        var uppers = nested
            ? "u.anchor_route_id IS NOT DISTINCT FROM p.upper_id AND u.kind = 'canonical' AND u.site_id = p.site_id AND u.locale = p.locale AND u.path ~>=~ p.below AND u.path ~<~ (rtrim(p.below, '/') || '0')"
            : "u.anchor_route_id = p.upper_id AND u.kind = 'canonical'";
        var order = nested ? "u.path USING ~<~" : "u.path";
        string More(string size) =>
            $"EXISTS (SELECT 1 FROM routes l WHERE {lowers} ORDER BY l.path OFFSET {size} LIMIT 1), EXISTS (SELECT 1 FROM routes u WHERE {uppers} ORDER BY {order} OFFSET {size} LIMIT 1)";
        return $"""
            SELECT p.n, c.upper_entry, c.lower_entry, c.path
            FROM unnest($1::text[], $2::text[], $3::uuid[], $4::uuid[], $5::text[]) WITH ORDINALITY AS p(site_id, locale, upper_id, lower_id, below, n)
            CROSS JOIN LATERAL (
                WITH RECURSIVE more (size, lowers, uppers) AS (
                    SELECT 64, {More("64")}
                    UNION ALL
                    SELECT m.size * 8, {More("m.size * 8")} FROM more m WHERE m.lowers AND m.uppers
                )
                SELECT NOT lowers AS from_lower FROM more WHERE NOT (lowers AND uppers)
            ) s
            CROSS JOIN LATERAL (
                (SELECT o.entry_id AS upper_entry, l.entry_id AS lower_entry, l.path FROM routes l
                 CROSS JOIN LATERAL (SELECT u.entry_id FROM routes u WHERE u.anchor_route_id = p.upper_id AND u.path = p.below || l.path AND u.kind = 'canonical' LIMIT 1) o
                 WHERE s.from_lower AND {lowers} ORDER BY l.path LIMIT $6)
                UNION ALL
                (SELECT u.entry_id, o.entry_id, o.path FROM routes u
                 CROSS JOIN LATERAL (SELECT l.entry_id, l.path FROM routes l WHERE l.anchor_route_id = p.lower_id AND l.path = substr(u.path, length(p.below) + 1) AND l.kind = 'canonical' LIMIT 1) o
                 WHERE NOT s.from_lower AND {uppers} ORDER BY {order} LIMIT $6)
            ) c
            ORDER BY p.n, c.path LIMIT $6
            """;
    }

    public async ValueTask<bool> HasAnchoredRoutesAsync(string siteId, string locale, string key, Guid anchorEntry, IReadOnlyCollection<Guid> except, CancellationToken ct)
    {
        await using var command = await CommandAsync(ct,
            """
            SELECT EXISTS (SELECT 1 FROM routes a JOIN routes r ON r.anchor_route_id = a.id AND r.kind IN ('canonical', 'fallback')
                           WHERE a.site_id = $1 AND a.locale = $2 AND a.anchor_key = $3 AND a.kind = 'anchor' AND a.anchor_entry_id = $4 AND r.entry_id <> ALL ($5))
            """, Sql.Text(siteId), Sql.Text(locale), Sql.Text(key), Sql.Uuid(anchorEntry), Sql.UuidArray(except));
        return (bool)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
    }

    public async ValueTask<IReadOnlyList<RouteRow>> FindAnchorsAtAsync(string siteId, string locale, string key, string path, CancellationToken ct) =>
        await ListAsync($"{RouteSelect} WHERE r.site_id = $1 AND r.locale = $2 AND r.kind IN ('mount', 'anchor') AND r.anchor_key = $3 AND r.path = $4",
            MapRoute, ct, Sql.Text(siteId), Sql.Text(locale), Sql.Text(key), Sql.Text(path)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<(Guid Entry, string Remainder)>> FindAnchoredAtAsync(Guid anchorRouteId, IReadOnlyCollection<string> rests, CancellationToken ct) =>
        await ListAsync(
            "SELECT entry_id, path FROM routes WHERE anchor_route_id = $1 AND kind = 'canonical' AND path = ANY($2) ORDER BY path",
            r => (r.GetGuid(0), r.GetString(1)), ct, Sql.Uuid(anchorRouteId), Sql.TextArray(rests)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<(Guid Entry, string Remainder)>> FindAnchoredUnderAsync(Guid anchorRouteId, IReadOnlyCollection<string>? segments, CancellationToken ct) =>
        await ListAsync(
            $"SELECT entry_id, path FROM routes WHERE anchor_route_id = $1 AND kind = 'canonical'{(segments is null ? "" : " AND lower(split_part(path, '/', 1)) = ANY($2)")} ORDER BY path LIMIT 1000",
            r => (r.GetGuid(0), r.GetString(1)), ct, segments is null ? [Sql.Uuid(anchorRouteId)] : [Sql.Uuid(anchorRouteId), Sql.TextArray(segments)]).ConfigureAwait(false);

    public async ValueTask<Guid?> FindLongAnchoredAsync(Guid anchorRouteId, int bytes, IReadOnlyCollection<Guid> except, CancellationToken ct) =>
        await ListAsync(
            "SELECT entry_id FROM routes WHERE anchor_route_id = $1 AND kind = 'canonical' AND octet_length(path) > $2 AND entry_id <> ALL($3) LIMIT 1",
            r => r.GetGuid(0), ct, Sql.Uuid(anchorRouteId), Sql.Int(bytes), Sql.UuidArray(except)).ConfigureAwait(false) is [var entry] ? entry : null;

    public async ValueTask<IReadOnlyList<(Guid Entry, string Path)>> FindPagesUnderAsync(string siteId, string locale, IReadOnlyCollection<string> segments, int limit, CancellationToken ct) =>
        await ListAsync(
            // "0" is the character after "/": a range of routes_path_prefix per segment. Paths below an anchor are the rest of
            // one: the anchor's path has the segment, or is the root, and then the rest begins with it.
            """
            SELECT entry_id, full_path FROM (
              SELECT r.entry_id, r.path AS full_path FROM unnest($3) s JOIN routes r
                ON r.site_id = $1 AND r.locale = $2 AND r.kind IN ('canonical', 'fallback') AND r.anchor_route_id IS NULL
                  AND (r.path = ('/' || s) OR (r.path ~>=~ ('/' || s || '/') AND r.path ~<~ ('/' || s || '0')))
              UNION ALL
              SELECT r.entry_id, CASE WHEN a.path = '/' THEN '/' ELSE a.path || '/' END || r.path FROM unnest($3) s
                JOIN routes a ON a.site_id = $1 AND a.locale = $2 AND a.kind IN ('mount', 'anchor')
                  AND (a.path IN ('/', '/' || s) OR (a.path ~>=~ ('/' || s || '/') AND a.path ~<~ ('/' || s || '0')))
                JOIN routes r ON r.anchor_route_id = a.id AND r.kind IN ('canonical', 'fallback')
                  AND (a.path <> '/' OR r.path = s OR (r.path ~>=~ (s || '/') AND r.path ~<~ (s || '0')))) found
            ORDER BY full_path LIMIT $4
            """,
            r => (r.GetGuid(0), r.GetString(1)), ct, Sql.Text(siteId), Sql.Text(locale), Sql.TextArray(segments), Sql.Int(limit)).ConfigureAwait(false);

    // No join with entries: a deleted entry has no published documents (Publishing.ProjectAsync removes them, and the
    // property suite checks it). The site filter is in the index published_documents_listing, and applies before LIMIT.
    public async ValueTask<IReadOnlyList<(Guid Entry, string Site, string From)>> FindRedirectsWithQueryOrFragmentAsync(string type, IReadOnlyCollection<string> sites, int limit,
        CancellationToken ct) =>
        sites.Count == 0 ? [] : await ListAsync(
            """
            SELECT d.entry_id, d.site_id, min(d.doc -> 'fields' ->> 'from')
            FROM published_documents d
            WHERE d.type = $1 AND d.site_id = ANY($2)
              AND (strpos(d.doc -> 'fields' ->> 'from', '?') > 0 OR strpos(d.doc -> 'fields' ->> 'from', '#') > 0)
            GROUP BY d.entry_id, d.site_id
            ORDER BY d.site_id, d.entry_id LIMIT $3
            """,
            r => (r.GetGuid(0), r.GetString(1), r.GetText(2) ?? ""), ct, Sql.Text(type), Sql.TextArray(sites), Sql.Int(limit)).ConfigureAwait(false);

    public ValueTask<IReadOnlyList<IReadOnlyList<MovedDescendant>>> GetMovedDescendantsAsync(IReadOnlyList<SubtreeMove> moves, CancellationToken ct) =>
        ListEachAsync(
            MovedDescendantsSql,
            [.. moves.Select(m => new[] { Sql.Uuid(m.EntryId), Sql.Text(m.SiteId), Sql.Text(m.Locale), Sql.Text(Prefix(m.OldPath)), Sql.Text(Prefix(m.NewPath)) })],
            r => new MovedDescendant(r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetUuid(3)), ct);

    internal const string MovedDescendantsSql =
        """
        WITH descendants AS MATERIALIZED (
            SELECT p.entry_id, p.tree_path FROM placements t
            CROSS JOIN LATERAL (
                SELECT p.entry_id, p.tree_path FROM placements p
                WHERE p.tree_path ~>=~ (t.tree_path || '/') AND p.tree_path ~<~ (t.tree_path || '0')
                OFFSET 0
            ) p
            WHERE t.entry_id = $1
        ), moved AS MATERIALIZED (
            SELECT r.entry_id, d.tree_path, $5 || substr(r.path, length($4) + 1) AS new_path
            FROM descendants d
            CROSS JOIN LATERAL (
                SELECT r.entry_id, r.path, r.site_id, r.locale, r.kind, r.anchor_route_id FROM routes r
                WHERE r.entry_id = d.entry_id
                OFFSET 0
            ) r
            WHERE r.site_id = $2 AND r.locale = $3 AND r.kind = 'canonical' AND r.anchor_route_id IS NULL
              AND left(r.path, length($4) + 1) = $4 || '/'
        )
        SELECT m.entry_id, m.tree_path, m.new_path, h.entry_id
        FROM moved m
        LEFT JOIN LATERAL (
            SELECT t.entry_id FROM routes t
            WHERE t.site_id = $2 AND t.locale = $3 AND t.kind = 'canonical' AND t.anchor_route_id IS NULL AND t.path = m.new_path
              AND NOT EXISTS (SELECT 1 FROM descendants x WHERE x.entry_id = t.entry_id)
            LIMIT 1
        ) h ON true
        ORDER BY m.new_path
        """;

    // Manual redirects

    public async ValueTask ReplaceSourceRoutesAsync(Guid sourceEntryId, IReadOnlyList<RouteRow> rows, CancellationToken ct)
    {
        await WriteAsync("DELETE FROM routes WHERE source_entry_id = $1", ct, Sql.Uuid(sourceEntryId)).ConfigureAwait(false);
        foreach (var row in rows)
        {
            await InsertRedirectAsync(row with { SourceEntryId = sourceEntryId }, ct).ConfigureAwait(false);
        }
    }

    public async ValueTask<IReadOnlyList<RouteRow>> GetManualRedirectsAsync(string siteId, CancellationToken ct) =>
        await ListAsync($"{RouteSelect} WHERE r.site_id = $1 AND r.source_entry_id IS NOT NULL ORDER BY r.locale, r.path", MapRoute, ct, Sql.Text(siteId)).ConfigureAwait(false);

    // Singletons

    public async ValueTask<Guid?> FindSingletonAsync(string type, string? siteId, string key, CancellationToken ct)
    {
        await using var command = await CommandAsync(ct, "SELECT id FROM entries WHERE type = $1 AND site_id IS NOT DISTINCT FROM $2 AND singleton_key = $3",
            Sql.Text(type), Sql.Text(siteId), Sql.Text(key));
        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) as Guid?;
    }

    // Draft routes

    private async ValueTask InsertDraftRoutesAsync(IReadOnlyList<DraftRouteRow> routes, CancellationToken ct)
    {
        foreach (var r in routes)
        {
            await WriteAsync(
                "INSERT INTO draft_routes (layer_id, site_id, locale, path, entry_id, kind, created_at, anchor_key, anchor_entry_id, derived_from) " +
                "VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10)",
                ct, Sql.Uuid(r.LayerId), Sql.Text(r.SiteId), Sql.Text(r.Locale), Sql.Text(r.Path), Sql.Uuid(r.EntryId), Sql.Text(r.Kind), Sql.Time(r.CreatedAt),
                Sql.Text(r.AnchorKey), Sql.Uuid(r.AnchorEntryId), Sql.Uuid(r.DerivedFrom)).ConfigureAwait(false);
        }
    }

    private static DraftRouteRow MapDraftRoute(NpgsqlDataReader r) =>
        new(r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetGuid(4), r.GetString(5), r.GetTime(6))
        {
            AnchorKey = r.GetText(7),
            AnchorEntryId = r.GetUuid(8),
            DerivedFrom = r.GetUuid(9),
        };

    private const string DraftRouteColumns = "layer_id, site_id, locale, path, entry_id, kind, created_at, anchor_key, anchor_entry_id, derived_from";

    // Drafting a move writes a route for every page below it, so the statistics of draft_routes are often from when it held next to nothing.
    // Every index then looks like it leads to one row, also one that only narrows to the layer, and reading the layer again for each
    // page is quadratic. So what asks for some entries' routes finds them by entry (OFFSET 0 keeps the other conditions out of the
    // choice of an index) and doesn't join a list of keys: whatever the planner believes, the table is read once at most.

    /// <summary>The draft routes of some entries (<paramref name="entries"/>: a parameter with their ids), in every layer, to select from.</summary>
    private static string DraftRoutesOf(string entries) => $"(SELECT {DraftRouteColumns} FROM draft_routes WHERE entry_id = ANY({entries}) OFFSET 0) r";

    /// <summary>
    /// Deletes the draft routes of some entries for which <paramref name="condition"/> holds. No index is chosen for an <c>IS TRUE</c>, so
    /// the rows are found by entry here too. Not by ctid: a row another transaction updates meanwhile (a type's rename) gets a new one,
    /// and would be left beside the route that is written next.
    /// </summary>
    private static string DeleteDraftRoutesOf(string entries, string condition) =>
        $"DELETE FROM draft_routes WHERE entry_id = ANY({entries}) AND ({condition}) IS TRUE";

    internal static readonly string EntryDraftRoutesSql =
        $"SELECT {DraftRouteColumns} FROM {DraftRoutesOf("$1")} WHERE kind = 'canonical' AND ($2::uuid IS NULL OR layer_id = $2) ORDER BY layer_id, entry_id, site_id, locale";

    /// <summary>An entry's own draft route wins over one a drafted ancestor derived for it.</summary>
    internal static readonly string DraftRouteSql =
        $"SELECT path FROM {DraftRoutesOf("ARRAY[$4::uuid]")} WHERE layer_id = $1 AND site_id = $2 AND locale = $3 AND kind = 'canonical' ORDER BY derived_from IS NOT NULL LIMIT 1";

    /// <summary>Per site, locale and entry: the first layer's, and in it the entry's own draft route before one a drafted ancestor derived for it.</summary>
    internal static readonly string CanonicalDraftRoutesSql =
        $"SELECT DISTINCT ON (site_id, locale, entry_id) {DraftRouteColumns} FROM {DraftRoutesOf("$2")} WHERE layer_id = ANY($1) AND kind = 'canonical' " +
        "ORDER BY site_id, locale, entry_id, array_position($1, layer_id), derived_from IS NOT NULL";

    /// <summary>
    /// <see cref="IContentStore.GetPageAddressesAsync"/>: what <see cref="RouteSql.Effective"/> reads of a stack of one layer, for some entries and beside
    /// their published paths. Grouped, not joined: each table is read by entry, once, whatever the statistics say (see <see cref="DraftRoutesOf"/>).
    /// Its sources: 0 the published path, 1 a document in the layer, 2 the draft route there.
    /// </summary>
    internal static readonly string PageAddressesSql = $"""
        SELECT entry_id, site_id, locale, max(path) FILTER (WHERE source = 0),
               CASE max(source) WHEN 2 THEN nullif(max(path) FILTER (WHERE source = 2), '') WHEN 0 THEN max(path) END
        FROM (
            SELECT r.entry_id, r.site_id, r.locale, CASE WHEN a.id IS NULL THEN r.path WHEN a.path = '/' THEN '/' || r.path ELSE a.path || '/' || r.path END AS path, 0 AS source
            FROM routes r LEFT JOIN routes a ON a.id = r.anchor_route_id WHERE r.entry_id = ANY($2) AND r.kind = 'canonical'
            UNION ALL
            SELECT * FROM (SELECT DISTINCT ON (site_id, locale, entry_id) entry_id, site_id, locale, path, 2 FROM {DraftRoutesOf("$2")}
                           WHERE layer_id = $1 AND kind = 'canonical' ORDER BY site_id, locale, entry_id, derived_from IS NOT NULL) d
            UNION ALL
            SELECT x.entry_id, x.site_id, x.locale, NULL, 1 FROM draft_documents x WHERE x.entry_id = ANY($2) AND x.layer_id = $1 AND x.site_id IS NOT NULL
        ) p
        GROUP BY entry_id, site_id, locale
        ORDER BY entry_id, site_id, locale
        """;

    internal static readonly string DeleteDerivedDraftRoutesSql = DeleteDraftRoutesOf("$4", "layer_id = $1 AND site_id = $2 AND locale = $3 AND derived_from IS NOT NULL");

    /// <summary>An entry's draft routes in a layer but a mount at it, while the drafts they were projected from are the newest.</summary>
    internal static readonly string DeleteProjectedDraftRoutesSql = DeleteDraftRoutesOf("ARRAY[$2::uuid]",
        "layer_id = $1 AND kind <> 'mount' AND $3 = coalesce((SELECT max(revision) FROM drafts WHERE entry_id = $2 AND changeset_id IS NOT DISTINCT FROM $4), 0)");

    public async ValueTask<IReadOnlyList<PageAddressRow>> GetPageAddressesAsync(Guid layerId, IReadOnlyCollection<Guid> entryIds, CancellationToken ct) =>
        entryIds.Count == 0 ? [] : await ListAsync(PageAddressesSql,
            r => new PageAddressRow(r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetText(3), r.GetText(4)), ct, Sql.Uuid(layerId), Sql.UuidArray(entryIds)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<DraftRouteRow>> GetEntryDraftRoutesAsync(Guid? layerId, IReadOnlyCollection<Guid> entryIds, CancellationToken ct) =>
        entryIds.Count == 0 ? [] : await ListAsync(
            EntryDraftRoutesSql,
            MapDraftRoute, ct, Sql.UuidArray(entryIds), Sql.Uuid(layerId)).ConfigureAwait(false);

    internal static readonly string DraftRouteLockRowsSql =
        $"SELECT {DraftRouteColumns} FROM draft_routes WHERE layer_id = ANY($1) AND entry_id = ANY($2) AND kind = 'canonical' " +
        "UNION ALL " +
        $"SELECT {DraftRouteColumns} FROM draft_routes WHERE layer_id = ANY($1) AND derived_from = ANY($2) " +
        "UNION ALL " +
        $"SELECT {DraftRouteColumns} FROM draft_routes WHERE layer_id = ANY($1) AND site_id = ANY($3) AND kind = 'mount'";

    public async ValueTask<IReadOnlyList<DraftRouteRow>> GetDraftRouteLockRowsAsync(IReadOnlyCollection<Guid> layerIds, IReadOnlyCollection<Guid> entryIds,
        IReadOnlyCollection<string> siteIds, CancellationToken ct) =>
        layerIds.Count == 0 || entryIds.Count == 0
            ? []
            : await ListAsync(DraftRouteLockRowsSql, MapDraftRoute, ct, Sql.UuidArray(layerIds), Sql.UuidArray(entryIds), Sql.TextArray(siteIds)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<DraftRouteRow>> GetDerivedDraftRoutesAsync(IReadOnlyCollection<Guid> layerIds, IReadOnlyCollection<Guid> derivedFrom, CancellationToken ct) =>
        await ListAsync(
            $"SELECT {DraftRouteColumns} FROM draft_routes WHERE layer_id = ANY($1) AND derived_from = ANY($2) ORDER BY layer_id, entry_id, site_id, locale",
            MapDraftRoute, ct, Sql.UuidArray(layerIds), Sql.UuidArray(derivedFrom)).ConfigureAwait(false);

    public async ValueTask SaveDerivedDraftRoutesAsync(IReadOnlyCollection<DraftRouteRow> removed, IReadOnlyCollection<DraftRouteRow> written, CancellationToken ct)
    {
        foreach (var group in removed.Concat(written).GroupBy(r => (r.LayerId, r.SiteId, r.Locale), r => r.EntryId))
        {
            await WriteAsync(DeleteDerivedDraftRoutesSql, ct, Sql.Uuid(group.Key.LayerId), Sql.Text(group.Key.SiteId), Sql.Text(group.Key.Locale), Sql.UuidArray(group.Distinct()))
                .ConfigureAwait(false);
        }
        if (written.Count > 0)
        {
            var routes = written.ToList();
            await WriteAsync(
                """
                INSERT INTO draft_routes (layer_id, site_id, locale, path, entry_id, kind, created_at, anchor_key, anchor_entry_id, derived_from)
                SELECT layer_id, site_id, locale, path, entry_id, 'canonical', $9, anchor_key, anchor_entry_id, derived_from
                FROM unnest($1::uuid[], $2::text[], $3::text[], $4::text[], $5::uuid[], $6::text[], $7::uuid[], $8::uuid[]) AS r(layer_id, site_id, locale, path, entry_id, anchor_key, anchor_entry_id, derived_from)
                """,
                ct, Sql.UuidArray(routes.Select(r => r.LayerId)), Sql.TextArray(routes.Select(r => r.SiteId)), Sql.TextArray(routes.Select(r => r.Locale)), Sql.TextArray(routes.Select(r => r.Path)),
                Sql.UuidArray(routes.Select(r => r.EntryId)), Sql.NullableTextArray(routes.Select(r => r.AnchorKey)), Sql.NullableUuidArray(routes.Select(r => r.AnchorEntryId)),
                Sql.NullableUuidArray(routes.Select(r => r.DerivedFrom)), Sql.Time(routes[0].CreatedAt)).ConfigureAwait(false);
        }
    }

    private readonly HashSet<Guid> _heldDraftRoutes = [];
    private readonly HashSet<Guid> _heldDraftRoutesSharedByLayer = [];
    private bool _heldAllDraftRoutes;
    private bool _holdsDraftRoutesShared;

    internal static long DraftRoutesLockKey(string lockPrefix) => Migrator.LockKey(lockPrefix + "draftRoutes");

    internal static long DraftRouteLayerLockKey(string lockPrefix, Guid layerId) => Migrator.LockKey(lockPrefix + $"draftRoutes:{layerId}");

    public async ValueTask LockDraftRoutesSharedAsync(CancellationToken ct)
    {
        if (_heldAllDraftRoutes || _holdsDraftRoutesShared)
        {
            return;
        }
        _holdsDraftRoutesShared = true;
        await AdvisoryLockAsync("draftRoutes", exclusive: false, beforeWrites: false, DraftRoutesBusy, ct).ConfigureAwait(false);
    }

    public async ValueTask<bool> LockDraftRoutesLayersAsync(IReadOnlyCollection<Guid> exclusiveLayers, IReadOnlyCollection<Guid> sharedLayers, CancellationToken ct)
    {
        if (_heldAllDraftRoutes)
        {
            return false;
        }
        var requiresExclusive = exclusiveLayers.ToHashSet();
        var wanted = new List<Guid>();
        foreach (var id in exclusiveLayers.Concat(sharedLayers).Distinct().Order())
        {
            if (_heldDraftRoutes.Contains(id))
            {
                continue;
            }
            if (_heldDraftRoutesSharedByLayer.Contains(id) && !requiresExclusive.Contains(id))
            {
                continue;
            }
            wanted.Add(id);
        }
        if (wanted.Count == 0)
        {
            return false;
        }
        var globalHeld = _holdsDraftRoutesShared;
        var keys = wanted.Select(id => DraftRouteLayerLockKey(_lockPrefix, id)).ToArray();
        var exclusive = wanted.Select(requiresExclusive.Contains).ToArray();
        var total = _heldDraftRoutes.Count + _heldDraftRoutesSharedByLayer.Count + wanted.Count;
        // One round trip: decide whether the layer locks would take more than a quarter of the server's lock table, take
        // the global lock exclusively instead if so (before any layer lock), and take the wanted locks in layer id order.
        var sql = $"""
            WITH bounded AS MATERIALIZED (SELECT p.v, {AdvisoryLocks.Set(Writes.LockWaitMs)} AS set FROM {AdvisoryLocks.Previous}),
                 decision AS MATERIALIZED (SELECT (NOT ($5::boolean) AND $4::bigint > ({EntriesOneByOne})) AS covers, b.v FROM bounded b),
                 locked_global AS MATERIALIZED (
                     SELECT CASE
                         WHEN $5::boolean THEN 1::bigint
                         WHEN d.covers THEN (SELECT count(*) FROM (SELECT pg_advisory_xact_lock($1)) x)
                         ELSE (SELECT count(*) FROM (SELECT pg_advisory_xact_lock_shared($1)) x)
                     END AS n
                     FROM decision d
                 )
            SELECT d.covers,
                   CASE WHEN $5::boolean OR NOT d.covers THEN
                     (SELECT coalesce(sum(CASE WHEN e THEN (SELECT count(*) FROM (SELECT pg_advisory_xact_lock(k)) x)
                                               ELSE (SELECT count(*) FROM (SELECT pg_advisory_xact_lock_shared(k)) x) END), 0)
                      FROM (SELECT k, e FROM unnest($2::bigint[], $3::boolean[]) WITH ORDINALITY AS t(k, e, n) ORDER BY n) a)
                   ELSE 0 END,
                   set_config('lock_timeout', d.v, true)
            FROM decision d, locked_global g
            """;
        bool covers;
        await FlushAsync(ct).ConfigureAwait(false);
        try
        {
            await using var command = await CommandAsync(ct, sql,
                Sql.Long(DraftRoutesLockKey(_lockPrefix)),
                new NpgsqlParameter { Value = keys, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bigint },
                new NpgsqlParameter { Value = exclusive, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Boolean },
                Sql.Long(total),
                new NpgsqlParameter { Value = globalHeld, NpgsqlDbType = NpgsqlDbType.Boolean });
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            await reader.ReadAsync(ct).ConfigureAwait(false);
            covers = reader.GetBoolean(0);
        }
        catch (NpgsqlException ex) when (GaveUpWaiting(ex))
        {
            throw DraftRoutesBusy();
        }
        if (covers)
        {
            _heldAllDraftRoutes = true;
            return true;
        }
        if (!globalHeld)
        {
            _holdsDraftRoutesShared = true;
        }
        foreach (var id in wanted)
        {
            if (requiresExclusive.Contains(id))
            {
                _heldDraftRoutesSharedByLayer.Remove(id);
                _heldDraftRoutes.Add(id);
            }
            else
            {
                _heldDraftRoutesSharedByLayer.Add(id);
            }
        }
        return true;
    }

    private static Problems.ProblemException DraftRoutesBusy() => Problems.Fail.WriteBusy("the draft routes (a publish, a discard or a move)");

    public async ValueTask<bool> LockDraftRoutesAsync(Guid? layerId, CancellationToken ct)
    {
        if (_heldAllDraftRoutes || (layerId is { } held && _heldDraftRoutes.Contains(held)))
        {
            return false;
        }
        if (layerId is not { } layer)
        {
            _heldAllDraftRoutes = true;
            await AdvisoryLockAsync("draftRoutes", exclusive: true, beforeWrites: false, DraftRoutesBusy, ct).ConfigureAwait(false);
            return true;
        }
        return await LockDraftRoutesLayersAsync([layer], [], ct).ConfigureAwait(false);
    }

    public async ValueTask<string?> GetDraftRouteAsync(Guid layerId, string siteId, string locale, Guid entryId, CancellationToken ct)
    {
        await using var command = await CommandAsync(ct, DraftRouteSql,
            Sql.Uuid(layerId), Sql.Text(siteId), Sql.Text(locale), Sql.Uuid(entryId));
        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
    }

    public async ValueTask<IReadOnlyList<DraftRouteRow>> GetCanonicalDraftRoutesAsync(IReadOnlyList<Guid> layerIds, IReadOnlyCollection<Guid> entryIds, CancellationToken ct) =>
        entryIds.Count == 0 || layerIds.Count == 0 ? [] : await ListAsync(
            CanonicalDraftRoutesSql, MapDraftRoute, ct, Sql.UuidArray(layerIds), Sql.UuidArray(entryIds)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<RouteRow>> GetRoutesBelowReferenceAsync(Guid anchorEntryId, CancellationToken ct) =>
        await ListAsync(
            """
            SELECT r.site_id, r.locale, CASE WHEN a.path = '/' THEN '/' || r.path ELSE a.path || '/' || r.path END, r.entry_id, r.kind, r.created_at,
                   a.anchor_key, a.anchor_entry_id, a.path, r.status, r.location, r.source_entry_id, r.expires_at, r.id, r.anchor_route_id
            FROM routes a JOIN routes r ON r.anchor_route_id = a.id AND r.kind = 'canonical'
            WHERE a.kind = 'anchor' AND a.anchor_entry_id = $1
            ORDER BY r.site_id, r.locale, r.entry_id
            """, MapRoute, ct, Sql.Uuid(anchorEntryId)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<RouteRow>> GetRoutesBelowMountAsync(string siteId, string key, CancellationToken ct) =>
        await ListAsync(
            """
            SELECT r.site_id, r.locale, CASE WHEN a.path = '/' THEN '/' || r.path ELSE a.path || '/' || r.path END, r.entry_id, r.kind, r.created_at,
                   a.anchor_key, a.anchor_entry_id, a.path, r.status, r.location, r.source_entry_id, r.expires_at, r.id, r.anchor_route_id
            FROM routes a JOIN routes r ON r.anchor_route_id = a.id AND r.kind = 'canonical'
            WHERE a.kind = 'mount' AND a.site_id = $1 AND a.anchor_key = $2
            ORDER BY r.locale, r.entry_id
            """, MapRoute, ct, Sql.Text(siteId), Sql.Text(key)).ConfigureAwait(false);

    public async ValueTask<System.Text.Json.Nodes.JsonNode?> GetLayerFieldAsync(Guid layerId, Guid entryId, string siteId, string locale, string field, CancellationToken ct)
    {
        await using var command = await CommandAsync(ct, 
            "SELECT (doc -> 'fields' -> $5)::text FROM draft_documents WHERE layer_id = $1 AND entry_id = $2 AND (site_id = $3 OR site_id IS NULL) AND locale = $4 AND NOT tombstone " +
            "ORDER BY site_id NULLS LAST LIMIT 1",
            Sql.Uuid(layerId), Sql.Uuid(entryId), Sql.Text(siteId), Sql.Text(locale), Sql.Text(field));
        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is string json ? StoredJson.Parse(json) : null;
    }

    public async ValueTask<bool> HasLayerDocumentAsync(Guid layerId, Guid entryId, CancellationToken ct)
    {
        await using var command = await CommandAsync(ct, "SELECT EXISTS (SELECT 1 FROM draft_documents WHERE layer_id = $1 AND entry_id = $2)", Sql.Uuid(layerId), Sql.Uuid(entryId));
        return (bool)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
    }

    public async ValueTask<DraftRouteRow?> GetLayerMountAsync(Guid layerId, string siteId, string locale, string key, CancellationToken ct) =>
        (await ListAsync(
            $"SELECT {DraftRouteColumns} FROM draft_routes WHERE layer_id = $1 AND site_id = $2 AND locale = $3 AND kind = 'mount' AND anchor_key = $4 LIMIT 1",
            MapDraftRoute, ct, Sql.Uuid(layerId), Sql.Text(siteId), Sql.Text(locale), Sql.Text(key)).ConfigureAwait(false)).FirstOrDefault();

    public async ValueTask<IReadOnlyList<DraftRouteRow>> GetLayerMountsAsync(IReadOnlyCollection<string> keys, CancellationToken ct) =>
        keys.Count == 0 ? [] : await ListAsync(
            $"SELECT {DraftRouteColumns} FROM draft_routes WHERE kind = 'mount' AND anchor_key = ANY($1) ORDER BY layer_id, site_id, locale, anchor_key",
            MapDraftRoute, ct, Sql.TextArray(keys)).ConfigureAwait(false);

    public async ValueTask SetLayerMountAsync(Guid layerId, string siteId, string locale, string key, Guid? pageId, string? path, DateTimeOffset now, CancellationToken ct)
    {
        await WriteAsync("DELETE FROM draft_routes WHERE layer_id = $1 AND site_id = $2 AND locale = $3 AND kind = 'mount' AND anchor_key = $4",
            ct, Sql.Uuid(layerId), Sql.Text(siteId), Sql.Text(locale), Sql.Text(key)).ConfigureAwait(false);
        if (pageId is { } page && path is not null)
        {
            await InsertDraftRoutesAsync([new DraftRouteRow(layerId, siteId, locale, path, page, RouteRow.Mount, now) { AnchorKey = key }], ct).ConfigureAwait(false);
        }
    }

    public async ValueTask DeleteLayerMountsExceptAsync(IReadOnlyCollection<string> keys, CancellationToken ct) =>
        await WriteAsync("DELETE FROM draft_routes WHERE kind = 'mount' AND NOT (anchor_key = ANY($1))", ct, Sql.TextArray(keys)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<(Guid Layer, string Site)>> GetMountLayersAsync(IReadOnlyCollection<Guid> pageIds, CancellationToken ct) =>
        await ListAsync("SELECT DISTINCT layer_id, site_id FROM draft_routes WHERE entry_id = ANY($1) AND kind = 'mount' ORDER BY layer_id, site_id",
            r => (r.GetGuid(0), r.GetString(1)), ct, Sql.UuidArray(pageIds)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<(Guid Entry, Guid Layer, string Site)>> GetLayersDraftingAsync(IReadOnlyCollection<Guid> entryIds, CancellationToken ct) =>
        await ListAsync("SELECT DISTINCT entry_id, layer_id, site_id FROM draft_documents WHERE entry_id = ANY($1) AND site_id IS NOT NULL",
            r => (r.GetGuid(0), r.GetGuid(1), r.GetString(2)), ct, Sql.UuidArray(entryIds)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<(Guid Layer, string Site)>> GetDraftedLayersAsync(IReadOnlyCollection<string> types, CancellationToken ct) =>
        await ListAsync("SELECT DISTINCT layer_id, site_id FROM draft_documents WHERE type = ANY($1) AND site_id IS NOT NULL ORDER BY layer_id, site_id",
            r => (r.GetGuid(0), r.GetString(1)), ct, Sql.TextArray(types)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<(Guid Entry, Guid Layer)>> GetDraftingLayersAsync(IReadOnlyCollection<Guid> entryIds, CancellationToken ct) =>
        entryIds.Count == 0 ? [] : await ListAsync("SELECT DISTINCT entry_id, layer_id FROM draft_documents WHERE entry_id = ANY($1) ORDER BY entry_id, layer_id",
            r => (r.GetGuid(0), r.GetGuid(1)), ct, Sql.UuidArray(entryIds)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<(Guid Layer, Guid Entry, Guid Parent)>> GetDraftedChildrenAsync(IReadOnlyCollection<Guid> layerIds, IReadOnlyCollection<Guid> parentIds, CancellationToken ct) =>
        await ListAsync("SELECT DISTINCT layer_id, entry_id, (head -> 'sys' ->> 'parent')::uuid FROM draft_documents " +
            "WHERE layer_id = ANY($1) AND head -> 'sys' ->> 'parent' = ANY($2::text[]) AND NOT tombstone ORDER BY layer_id, entry_id",
            r => (r.GetGuid(0), r.GetGuid(1), r.GetGuid(2)), ct, Sql.UuidArray(layerIds), Sql.UuidArray(parentIds)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<Guid>> GetDraftedChildrenAsync(IReadOnlyCollection<Guid> parentIds, CancellationToken ct) =>
        parentIds.Count == 0
            ? []
            : await ListAsync(DraftedChildrenSql, r => r.GetGuid(0), ct, Sql.UuidArray(parentIds)).ConfigureAwait(false);

    /// <summary>The pages drafted under some parents in any layer, through <c>draft_documents_parent</c>.</summary>
    internal const string DraftedChildrenSql = "SELECT DISTINCT entry_id FROM draft_documents WHERE head -> 'sys' ->> 'parent' = ANY($1::text[]) ORDER BY entry_id";

    public async ValueTask<IReadOnlyList<Guid>> GetEntriesDraftedInAsync(IReadOnlyCollection<Guid> layerIds, IReadOnlyCollection<string> types, CancellationToken ct) =>
        await ListAsync("SELECT DISTINCT entry_id FROM draft_documents WHERE layer_id = ANY($1) AND type = ANY($2) AND NOT tombstone ORDER BY entry_id",
            r => r.GetGuid(0), ct, Sql.UuidArray(layerIds), Sql.TextArray(types)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<Guid>> GetDraftedEntriesAsync(Guid? layerId, IReadOnlyCollection<string> types, CancellationToken ct) =>
        await ListAsync("SELECT DISTINCT entry_id FROM draft_documents WHERE ($1::uuid IS NULL OR layer_id = $1) AND type = ANY($2) AND NOT tombstone ORDER BY entry_id",
            r => r.GetGuid(0), ct, Sql.Uuid(layerId), Sql.TextArray(types)).ConfigureAwait(false);
}
