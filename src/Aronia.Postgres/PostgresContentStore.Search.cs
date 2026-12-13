using System.Globalization;
using Npgsql;
using NpgsqlTypes;
using Aronia.Query;
using Aronia.Storage;

namespace Aronia.Postgres;

internal sealed partial class PostgresContentStore
{
    public async ValueTask<string?> GetRoutePathAsync(Guid entryId, string siteId, string locale, Guid? layer, CancellationToken ct) =>
        await SingleAsync(
            """
            SELECT path FROM (
                SELECT r.path, CASE WHEN r.layer_id = coalesce($4, $5) THEN 0 ELSE 1 END AS rank FROM draft_routes r
                WHERE r.entry_id = $1 AND r.site_id = $2 AND r.locale = $3 AND r.kind = 'canonical' AND r.layer_id IN ($5, coalesce($4, $5))
                UNION ALL
                SELECT r.path, 2 FROM routes r WHERE r.entry_id = $1 AND r.site_id = $2 AND r.locale = $3 AND r.kind = 'canonical'
            ) p ORDER BY rank LIMIT 1
            """,
            r => r.GetString(0), ct, Sql.Uuid(entryId), Sql.Text(siteId), Sql.Text(locale), Sql.Uuid(layer), Sql.Uuid(SharedLayer)).ConfigureAwait(false);

    public async ValueTask<bool> IsRouteTakenAsync(string siteId, string locale, string path, Guid? layer, CancellationToken ct)
    {
        await using var command = await CommandAsync(ct,
            """
            SELECT EXISTS (SELECT 1 FROM routes WHERE site_id = $1 AND locale = $2 AND path = $3 AND kind = 'canonical')
                OR EXISTS (SELECT 1 FROM draft_routes WHERE layer_id IN ($5, coalesce($4, $5)) AND site_id = $1 AND locale = $2 AND path = $3 AND kind = 'canonical')
            """,
            Sql.Text(siteId), Sql.Text(locale), Sql.Text(path), Sql.Uuid(layer), Sql.Uuid(SharedLayer));
        return (bool)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
    }

    public async ValueTask<IReadOnlyList<EntryEventRow>> ListEntryEventsAsync(Guid entryId, long? before, int limit, bool all, string actorId, CancellationToken ct) =>
        await ListAsync(
            """
            SELECT position, id, type, changeset_id, actor::text, payload::text, at FROM events
            WHERE entry_id = $1 AND ($2::bigint IS NULL OR position < $2)
              AND ($4 OR type LIKE 'entry.%' OR type LIKE 'changeset.%' OR type LIKE 'draft.%' OR actor ->> 'id' = $5)
            ORDER BY position DESC LIMIT $3
            """,
            r => new EntryEventRow(r.GetInt64(0), r.GetGuid(1), r.GetString(2), r.GetUuid(3), r.GetActor(4), r.GetObject(5), r.GetTime(6)), ct,
            Sql.Uuid(entryId), new NpgsqlParameter { Value = before is { } b ? b : DBNull.Value, NpgsqlDbType = NpgsqlDbType.Bigint }, Sql.Int(limit), Sql.Bool(all), Sql.Text(actorId)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<EntrySearchRow>> SearchEntriesAsync(EntrySearchQuery query, CancellationToken ct)
    {
        var (sql, parameters) = SearchStatement(query);
        // Without JIT: the planner estimates the per-locale branches far above what they cost, and compiling the statement
        // added about 20 ms to a search (docs/perf/v2.md). One batch, one round trip.
        await using var batch = await BatchAsync(ct).ConfigureAwait(false);
        batch.BatchCommands.Add(new NpgsqlBatchCommand("SET LOCAL jit = off"));
        var search = new NpgsqlBatchCommand(sql);
        search.Parameters.AddRange(parameters);
        batch.BatchCommands.Add(search);
        await using var reader = await batch.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (reader.FieldCount == 0 && await reader.NextResultAsync(ct).ConfigureAwait(false))
        {
        }
        var rows = new List<EntrySearchRow>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(new EntrySearchRow(reader.GetGuid(0), reader.GetText(1), reader.GetString(2), reader.GetBoolean(3), reader.GetString(4), reader.GetString(5)));
        }
        return rows;
    }

    /// <summary>entries.search's statement and its parameters.</summary>
    private static (string Sql, NpgsqlParameter[] Parameters) SearchStatement(EntrySearchQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        var parameters = new List<NpgsqlParameter>();
        string Param(NpgsqlParameter p)
        {
            parameters.Add(p);
            return "$" + parameters.Count.ToString(CultureInfo.InvariantCulture);
        }
        var text = Param(Sql.Text(query.Text));
        var layer = Param(Sql.Uuid(query.Layer));
        var candidates = Param(Sql.Int(SearchSql.MaxCandidates));
        // In a changeset's view, an entry the changeset holds no draft of and never published reads from its shared draft
        // (FindEntriesHandler.ReadsShared): a third side per locale, its shared draft search documents, cut the same way.
        var changeset = query.Layer != SharedLayer;
        var shared = changeset ? Param(Sql.Uuid(SharedLayer)) : layer;
        var site = query.SiteId is null ? "" : $" AND (s.site_id = {Param(Sql.Text(query.SiteId))} OR s.site_id IS NULL)";
        // A site limit narrows reading (docs/spec/09-security.md#grant-limits-m21): entries of no site stay.
        site += query.ReadableSites is null ? "" : $" AND (s.site_id IS NULL OR s.site_id = ANY ({Param(Sql.TextArray(query.ReadableSites))}))";
        var types = query.Types is { Count: > 0 } list ? $" AND s.type = ANY ({Param(Sql.TextArray(list))})" : "";
        // One branch per locale, each naming its text-search configuration once (a constant for the planner: the GIN
        // indexes apply). In each, the layer's drafted documents through their draft search documents, the rest
        // through the published ones, each side its newest MaxCandidates matches (ids are UUIDv7: creation order).
        var branches = query.Locales.Select(locale =>
        {
            var code = Param(Sql.Text(locale));
            var tsquery = $"websearch_to_tsquery(coalesce((SELECT l.fts_config FROM locales l WHERE l.code = {code}), 'simple'::regconfig), {text})";
            return $"""
                SELECT x.entry_id, x.site_id, x.locale, x.drafted, ts_rank_cd(x.tsv, {tsquery}) AS rank FROM (
                    (SELECT s.entry_id, s.site_id, s.locale, false AS drafted, s.tsv FROM search_documents s
                     WHERE s.locale = {code} AND s.tsv @@ {tsquery}{site}{types}
                       AND NOT EXISTS (SELECT 1 FROM draft_documents dd WHERE dd.layer_id = {layer} AND dd.entry_id = s.entry_id AND dd.locale = s.locale
                                       AND dd.site_id IS NOT DISTINCT FROM s.site_id)
                     ORDER BY s.entry_id DESC LIMIT {candidates})
                    UNION ALL
                    (SELECT s.entry_id, s.site_id, s.locale, true, s.tsv FROM draft_search_documents s
                     JOIN draft_documents dd ON dd.layer_id = s.layer_id AND dd.entry_id = s.entry_id AND dd.locale = s.locale
                                            AND dd.site_id IS NOT DISTINCT FROM s.site_id AND NOT dd.tombstone
                     WHERE s.layer_id = {layer} AND s.locale = {code} AND s.tsv @@ {tsquery}{site}{types}
                     ORDER BY s.entry_id DESC LIMIT {candidates}){(changeset ? $"""

                    UNION ALL
                    (SELECT s.entry_id, s.site_id, s.locale, true, s.tsv FROM draft_search_documents s
                     JOIN draft_documents dd ON dd.layer_id = s.layer_id AND dd.entry_id = s.entry_id AND dd.locale = s.locale
                                            AND dd.site_id IS NOT DISTINCT FROM s.site_id AND NOT dd.tombstone
                     WHERE s.layer_id = {shared} AND s.locale = {code} AND s.tsv @@ {tsquery}{site}{types}
                       AND NOT EXISTS (SELECT 1 FROM drafts x WHERE x.entry_id = s.entry_id AND x.changeset_id = {layer})
                       AND NOT EXISTS (SELECT 1 FROM changes xc WHERE xc.entry_id = s.entry_id AND xc.changeset_id = {layer} AND xc.kind IN ('delete', 'unpublish'))
                       AND EXISTS (SELECT 1 FROM parts pi WHERE pi.entry_id = s.entry_id AND pi.locale = '' AND pi.first_published_at IS NULL)
                     ORDER BY s.entry_id DESC LIMIT {candidates})
                    """ : "")}
                ) x
                """;
        }).ToList();
        var keyset = "true";
        if (query.After is { } after)
        {
            var rank = Param(new NpgsqlParameter { Value = after.Rank, NpgsqlDbType = NpgsqlDbType.Text }) + "::real";
            var id = Param(Sql.Uuid(after.Id));
            keyset = $"(b.rank < {rank} OR (b.rank = {rank} AND b.entry_id > {id}))";
        }
        var limit = Param(Sql.Int(query.Limit + 1));
        var options = Param(Sql.Text($"StartSel={SearchSnippets.Start}, StopSel={SearchSnippets.Stop}, MaxWords=24, MinWords=10, MaxFragments=2, FragmentDelimiter=\" … \""));
        var marks = Param(Sql.Text(new string([SearchSnippets.Start, SearchSnippets.Stop])));
        // The best document of each live entry, ranked; snippets only for the page's rows, from the document matched.
        var sql = $"""
            WITH hits AS ({string.Join("\nUNION ALL\n", branches)}),
            best AS (
                SELECT DISTINCT ON (h.entry_id) h.* FROM hits h
                JOIN entries e ON e.id = h.entry_id AND e.lifecycle = 'active' AND (e.created_in IS NULL OR e.created_in = {layer})
                ORDER BY h.entry_id, h.rank DESC, h.drafted DESC, h.locale
            ),
            page AS (SELECT * FROM best b WHERE {keyset} ORDER BY b.rank DESC, b.entry_id LIMIT {limit})
            SELECT p.entry_id, p.site_id, p.locale, p.drafted, p.rank::text,
                   ts_headline(coalesce((SELECT l.fts_config FROM locales l WHERE l.code = p.locale), 'simple'::regconfig),
                       translate(left({SearchSql.SnippetText(query.Fields)}, {SearchSql.SnippetSourceLength}), {marks}, ''),
                       websearch_to_tsquery(coalesce((SELECT l.fts_config FROM locales l WHERE l.code = p.locale), 'simple'::regconfig), {text}), {options})
            FROM page p
            CROSS JOIN LATERAL (
                SELECT dd.doc, dd.type FROM draft_documents dd
                WHERE p.drafted AND dd.layer_id = {layer} AND dd.entry_id = p.entry_id AND dd.locale = p.locale AND dd.site_id IS NOT DISTINCT FROM p.site_id
                UNION ALL
                SELECT dd.doc, dd.type FROM draft_documents dd
                WHERE p.drafted AND {(changeset ? "true" : "false")} AND dd.layer_id = {shared} AND dd.entry_id = p.entry_id AND dd.locale = p.locale
                  AND dd.site_id IS NOT DISTINCT FROM p.site_id AND NOT dd.tombstone
                UNION ALL
                SELECT pd.doc, pd.type FROM published_documents pd
                WHERE NOT p.drafted AND pd.entry_id = p.entry_id AND pd.locale = p.locale AND pd.site_id IS NOT DISTINCT FROM p.site_id
                LIMIT 1
            ) d
            ORDER BY p.rank DESC, p.entry_id
            """;
        return (sql, [.. parameters]);
    }
}
