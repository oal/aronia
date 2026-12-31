using System.Globalization;
using Npgsql;
using NpgsqlTypes;
using Aronia.Query;
using Aronia.Storage;

namespace Aronia.Postgres;

internal sealed partial class PostgresContentStore
{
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

    public async ValueTask<IReadOnlyList<EventListRow>> ListEventsAsync(EventListFilter filter, long? before, int limit, CancellationToken ct)
    {
        var (sql, parameters) = ListEventsSql(filter, before, limit);
        return await ListAsync(sql,
            r => new EventListRow(r.GetInt64(0), r.GetGuid(1), r.GetString(2), r.GetString(3) == "audit" ? Aronia.Events.EventRetention.Audit : Aronia.Events.EventRetention.Draft,
                r.GetUuid(4), r.GetUuid(5), r.GetActor(6), r.GetObject(7), r.GetTime(8)), ct, parameters).ConfigureAwait(false);
    }

    /// <summary>events.list's statement and its parameters.</summary>
    internal static (string Sql, NpgsqlParameter[] Parameters) ListEventsSql(EventListFilter filter, long? before, int limit)
    {
        var parameters = new List<NpgsqlParameter>();
        string Param(NpgsqlParameter p)
        {
            parameters.Add(p);
            return Sql.ParameterName(parameters.Count);
        }
        var where = new List<string>();
        if (before is { } position)
        {
            where.Add($"ev.position < {Param(Sql.Long(position))}");
        }
        if (filter.Type is { } type)
        {
            where.Add($"ev.type = {Param(Sql.Text(type))}");
        }
        if (filter.TypePrefix is { } typePrefix)
        {
            where.Add($"ev.type LIKE {Param(Sql.Text(typePrefix + "%"))}");
        }
        if (filter.ActorId is { } actor)
        {
            where.Add($"ev.actor ->> 'id' = {Param(Sql.Text(actor))}");
        }
        if (filter.Client is { } client)
        {
            var p = Param(Sql.Text(client));
            where.Add($"substr(ev.actor ->> 'client', 1, 200) = substr({p}, 1, 200) AND ev.actor ->> 'client' = {p}");
        }
        if (filter.Entry is { } entry)
        {
            where.Add($"ev.entry_id = {Param(Sql.Uuid(entry))}");
        }
        string? changeset = filter.Changeset is { } cs ? Param(Sql.Uuid(cs)) : null;
        if (changeset is not null)
        {
            where.Add($"ev.changeset_id = {changeset}");
        }
        if (filter.Since is { } since)
        {
            where.Add($"ev.at >= {Param(Sql.Time(since))}");
        }
        var prefix = "";
        if (filter.Audience is { } audience)
        {
            var sites = Param(Sql.TextArray(audience.Sites));
            var kind = Param(Sql.Text(audience.Kind.ToString().ToLowerInvariant()));
            var id = Param(Sql.Text(audience.Id));
            prefix = $"WITH seen(id) AS MATERIALIZED (SELECT c.id FROM changesets c WHERE {SeenBy(sites, kind, id)}" +
                (changeset is null ? "" : $" AND c.id = {changeset}") + ") ";
            where.Add("(ev.changeset_id IS NULL OR ev.changeset_id IN (SELECT id FROM seen))");
            // An entry of no site is shared: every reader sees it.
            where.Add($"(ev.entry_id IS NULL OR EXISTS (SELECT 1 FROM entries e WHERE e.id = ev.entry_id AND coalesce(e.site_id, '') = ANY({sites})))");
        }
        var limitParameter = Param(Sql.Int(limit));
        var condition = where.Count == 0 ? "" : " WHERE " + string.Join(" AND ", where);
        return ($"""
            {prefix}SELECT ev.position, ev.id, ev.type, ev.retention, ev.entry_id, ev.changeset_id, ev.actor::text, ev.payload::text, ev.at FROM events ev{condition}
            ORDER BY ev.position DESC LIMIT {limitParameter}
            """, [.. parameters]);
    }

    public async ValueTask<IReadOnlyList<string>> GetVariantLocalesAddedAfterRevisionAsync(Guid entryId, long revision, CancellationToken ct) =>
        await ListAsync(
            """
            SELECT DISTINCT e.payload ->> 'locale' FROM events e
            WHERE e.entry_id = $1 AND e.type = 'entry.variantCreated'
              AND e.position > COALESCE((
                SELECT min(w.position) FROM events w
                WHERE w.entry_id = $1 AND w.type IN ('entry.draftSaved', 'changeset.entryAdded')
                  AND (w.payload ->> 'revision')::bigint = $2), 9223372036854775807)
            """, r => r.GetString(0), ct, Sql.Uuid(entryId), Sql.Long(revision)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<EntryEventRow>> ListEntryEventsAsync(Guid entryId, long? before, int limit, bool all, string actorId, CancellationToken ct,
        ChangesetAudience? audience = null)
    {
        var parameters = new List<NpgsqlParameter>
        {
            Sql.Uuid(entryId), new NpgsqlParameter { Value = before is { } b ? b : DBNull.Value, NpgsqlDbType = NpgsqlDbType.Bigint },
            Sql.Int(limit), Sql.Bool(all), Sql.Text(actorId),
        };
        var prefix = "";
        var seen = "";
        if (audience is not null)
        {
            parameters.Add(Sql.TextArray(audience.Sites));
            parameters.Add(Sql.Text(audience.Kind.ToString().ToLowerInvariant()));
            parameters.Add(Sql.Text(audience.Id));
            var p = parameters.Count;
            prefix = $"WITH candidate_changesets(id) AS MATERIALIZED (SELECT DISTINCT changeset_id FROM events WHERE entry_id = $1 AND changeset_id IS NOT NULL), " +
                $"seen(id) AS MATERIALIZED (SELECT c.id FROM changesets c WHERE c.id IN (SELECT id FROM candidate_changesets) AND {SeenBy($"${p - 2}", $"${p - 1}", $"${p}")}) ";
            seen = " AND (ev.changeset_id IS NULL OR ev.changeset_id IN (SELECT id FROM seen))";
        }
        return await ListAsync(
            $"""
            {prefix}SELECT ev.position, ev.id, ev.type, ev.changeset_id, ev.actor::text, ev.payload::text, ev.at FROM events ev
            WHERE ev.entry_id = $1 AND ($2::bigint IS NULL OR ev.position < $2)
              AND ($4 OR ev.type LIKE 'entry.%' OR ev.type LIKE 'changeset.%' OR ev.type LIKE 'draft.%' OR ev.actor ->> 'id' = $5){seen}
            ORDER BY ev.position DESC LIMIT $3
            """,
            r => new EntryEventRow(r.GetInt64(0), r.GetGuid(1), r.GetString(2), r.GetUuid(3), r.GetActor(4), r.GetObject(5), r.GetTime(6)), ct,
            [.. parameters]).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyList<EntrySearchRow>> SearchEntriesAsync(EntrySearchQuery query, CancellationToken ct)
    {
        var (sql, parameters) = SearchStatement(query);
        var rows = new List<EntrySearchRow>();
        var fallback = new List<(string Locale, string Body)>();
        var fallbackAt = new List<int>();
        // Without JIT: the planner estimates the per-locale branches far above what they cost, and compiling the statement
        // added about 20 ms to a search. One batch, one round trip; fallback snippets then one more.
        await using (var batch = await BatchAsync(ct).ConfigureAwait(false))
        {
            batch.BatchCommands.Add(new NpgsqlBatchCommand("SET LOCAL jit = off"));
            var search = new NpgsqlBatchCommand(sql);
            search.Parameters.AddRange(parameters);
            batch.BatchCommands.Add(search);
            await using var reader = await batch.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (reader.FieldCount == 0 && await reader.NextResultAsync(ct).ConfigureAwait(false))
            {
            }
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var (entry, site, locale, drafted, rank, inTitle) = (reader.GetGuid(0), reader.GetText(1), reader.GetString(2), reader.GetBoolean(3), reader.GetString(4), reader.GetBoolean(9));
                var snippet = reader.GetText(5) ?? "";
                if (reader.GetBoolean(6))
                {
                    var source = SearchSections.SourceOf(reader.GetText(8) ?? "", query.Fields, reader.GetString(7));
                    fallback.Add((locale, source.Text));
                    fallbackAt.Add(rows.Count);
                }
                rows.Add(new EntrySearchRow(entry, site, locale, drafted, inTitle, rank, snippet));
            }
        }
        if (fallback.Count > 0)
        {
            var (headline, headlineParameters) = SearchSql.EntriesHeadline(query.Text, fallback);
            await using var command = await CommandAsync(ct, headline, [.. headlineParameters]).ConfigureAwait(false);
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var at = fallbackAt[checked((int)reader.GetInt64(0) - 1)];
                rows[at] = rows[at] with { Snippet = reader.GetText(1) ?? "" };
            }
        }
        return rows;
    }

    /// <summary>
    /// The search documents (<c>s</c>) a layer reads: its drafted documents through their draft search documents, the rest through the
    /// published ones, and in a changeset's view (<paramref name="shared"/> is then the shared layer) the shared drafts it reads.
    /// </summary>
    private static IEnumerable<(bool Drafted, string From, string Where)> SearchSides(string layer, string? shared)
    {
        const string Drafts = """
            draft_search_documents s JOIN draft_documents dd ON dd.layer_id = s.layer_id AND dd.entry_id = s.entry_id AND dd.locale = s.locale
                AND dd.site_id IS NOT DISTINCT FROM s.site_id AND NOT dd.tombstone
            """;
        yield return (false, "search_documents s", $"""
            NOT EXISTS (SELECT 1 FROM draft_documents dd WHERE dd.layer_id = {layer} AND dd.entry_id = s.entry_id AND dd.locale = s.locale
                        AND dd.site_id IS NOT DISTINCT FROM s.site_id)
            """);
        yield return (true, Drafts, $"s.layer_id = {layer}");
        if (shared is not null)
        {
            yield return (true, Drafts, $"""
                s.layer_id = {shared}
                AND NOT EXISTS (SELECT 1 FROM drafts x WHERE x.entry_id = s.entry_id AND x.changeset_id = {layer})
                AND NOT EXISTS (SELECT 1 FROM changes xc WHERE xc.entry_id = s.entry_id AND xc.changeset_id = {layer} AND xc.kind IN ('delete', 'unpublish'))
                AND EXISTS (SELECT 1 FROM parts pi WHERE pi.entry_id = s.entry_id AND pi.locale = '' AND pi.first_published_at IS NULL)
                """);
        }
    }

    /// <summary>entries.search's statement and its parameters.</summary>
    private static (string Sql, NpgsqlParameter[] Parameters) SearchStatement(EntrySearchQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        var parameters = new List<NpgsqlParameter>();
        string Param(NpgsqlParameter p)
        {
            parameters.Add(p);
            return Sql.ParameterName(parameters.Count);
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
        // Each locale names its text-search configuration once (a constant for the planner: the GIN indexes apply). In each, the
        // layer's drafted documents through their draft search documents, the rest through the published ones. Each side is its
        // newest MaxCandidates matches (ids are UUIDv7: creation order) and its newest MaxCandidates titles that match. The
        // titles are only looked up when the matches were cut and not all of them were titles: otherwise they are among them.
        var sides = new List<string>();
        void Side(string code, string config, bool drafted, string from, string where)
        {
            var tsquery = $"websearch_to_tsquery({config}, {text})";
            string Newest(string matches) => $"""
                SELECT x.entry_id, x.site_id, x.locale, {(drafted ? "true" : "false")} AS drafted, ts_rank_cd(x.tsv, {tsquery}) AS rank, coalesce(x.title @@ {tsquery}, false) AS in_title
                FROM (SELECT s.entry_id, s.site_id, s.locale, s.tsv, s.title FROM {from}
                      WHERE s.locale = {code} AND {matches}{site}{types} AND {where}
                      ORDER BY s.entry_id DESC LIMIT {candidates}) x
                """;
            var name = $"side{sides.Count}";
            // A title can match and its text not: "rain -hood" with a hood in the text. The planner isn't to look that up by the
            // text's index, so it is asked as a condition no index has.
            var also = query.Text.Contains('-', StringComparison.Ordinal) ? $" AND (s.tsv @@ {tsquery}) IS TRUE" : "";
            sides.Add($"{name} AS MATERIALIZED ({Newest($"s.tsv @@ {tsquery}")})");
            sides.Add($"{name}_titles AS MATERIALIZED ({Newest($"s.title @@ {tsquery}{also} AND (SELECT count(*) = {candidates} AND NOT bool_and(m.in_title) FROM {name} m)")})");
            // A query with no word left in this locale (only stop words, such as "about" in English) is looked up as
            // written in the title alone, in the simple configuration. 'T' and empty ask for nothing at all.
            var written = $"websearch_to_tsquery('simple'::regconfig, {text})";
            sides.Add($"""
                {name}_written AS MATERIALIZED (
                    SELECT x.entry_id, x.site_id, x.locale, {(drafted ? "true" : "false")} AS drafted, ts_rank_cd(x.title_words, {written}, 2) AS rank, true AS in_title
                    FROM (SELECT s.entry_id, s.site_id, s.locale, s.title_words FROM {from}
                          WHERE s.locale = {code} AND s.title_words @@ {written}{site}{types} AND {where}
                            AND numnode({tsquery}) = 0
                            AND querytree({written}) NOT IN ('', 'T')
                          ORDER BY s.entry_id DESC LIMIT {candidates}) x)
                """);
        }
        foreach (var locale in query.Locales)
        {
            var code = Param(Sql.Text(locale));
            foreach (var (drafted, from, where) in SearchSides(layer, changeset ? shared : null))
            {
                Side(code, SearchSql.Config(code), drafted, from, where);
            }
        }
        var hits = string.Join(" UNION ALL ", sides.Select(s => "SELECT * FROM " + s[..s.IndexOf(' ', StringComparison.Ordinal)]));
        var keyset = "true";
        if (query.After is { } after)
        {
            var rank = Param(new NpgsqlParameter { Value = after.Rank, NpgsqlDbType = NpgsqlDbType.Text }) + "::real";
            var id = Param(Sql.Uuid(after.Id));
            var last = Param(Sql.Bool(after.InTitle));
            keyset = $"(b.in_title < {last} OR (b.in_title = {last} AND (b.rank < {rank} OR (b.rank = {rank} AND b.entry_id > {id}))))";
        }
        var limit = Param(Sql.Int(query.Limit + 1));
        // The row past the page only says there is another: it needs no snippet.
        var shown = Param(Sql.Int(query.Limit));
        var stamp = Param(Sql.Text(SearchSections.Stamp(query.Fields)));
        var options = Param(Sql.Text(SearchSql.EntrySnippetOptions));
        var sourceCut = new DocumentFieldCut(query.Fields.EntryTypes.ToDictionary(p => p.Key, p => (IReadOnlyList<string>?)query.Fields.RootKeys(p.Key), StringComparer.Ordinal));
        var sourceDocument = DocumentCutSql.Text("d", "d.type", sourceCut, p => Param(p), nullForUnlisted: true);
        // The best document of each live entry, ranked; snippets only for the page's rows, from the document matched (a published
        // one's text is kept with its search document, a drafted one's is built from it in C# and headlined after).
        var sql = $"""
            WITH {string.Join(",\n", sides)},
            hits AS ({hits}),
            best AS (
                SELECT DISTINCT ON (h.entry_id) h.* FROM hits h
                JOIN entries e ON e.id = h.entry_id AND e.lifecycle = 'active' AND (e.created_in IS NULL OR e.created_in = {layer})
                ORDER BY h.entry_id, h.in_title DESC, h.rank DESC, h.drafted DESC, h.locale
            ),
            page AS (SELECT *, row_number() OVER (ORDER BY b.in_title DESC, b.rank DESC, b.entry_id) AS n FROM best b WHERE {keyset} ORDER BY b.in_title DESC, b.rank DESC, b.entry_id LIMIT {limit})
            SELECT p.entry_id, p.site_id, p.locale, p.drafted, p.rank::text,
                   CASE WHEN p.n > {shown} THEN '' WHEN k.text IS NULL THEN NULL ELSE ts_headline(coalesce((SELECT l.fts_config FROM locales l WHERE l.code = p.locale), 'simple'::regconfig),
                       k.text, websearch_to_tsquery(coalesce((SELECT l.fts_config FROM locales l WHERE l.code = p.locale), 'simple'::regconfig), {text}), {options}) END,
                   (p.n <= {shown} AND k.text IS NULL), d.type,
                   CASE WHEN p.n <= {shown} AND k.text IS NULL THEN {sourceDocument} ELSE NULL END,
                   p.in_title
            FROM page p
            CROSS JOIN LATERAL (
                SELECT dd.doc, dd.head, dd.type FROM draft_documents dd
                WHERE p.drafted AND dd.layer_id = {layer} AND dd.entry_id = p.entry_id AND dd.locale = p.locale AND dd.site_id IS NOT DISTINCT FROM p.site_id
                UNION ALL
                SELECT dd.doc, dd.head, dd.type FROM draft_documents dd
                WHERE p.drafted AND {(changeset ? "true" : "false")} AND dd.layer_id = {shared} AND dd.entry_id = p.entry_id AND dd.locale = p.locale
                  AND dd.site_id IS NOT DISTINCT FROM p.site_id AND NOT dd.tombstone
                UNION ALL
                SELECT pd.doc, pd.head, pd.type FROM published_documents pd
                WHERE NOT p.drafted AND pd.entry_id = p.entry_id AND pd.locale = p.locale AND pd.site_id IS NOT DISTINCT FROM p.site_id
                LIMIT 1
            ) d
            LEFT JOIN LATERAL {SearchSql.Kept("p", stamp)} k ON NOT p.drafted AND p.n <= {shown}
            ORDER BY p.in_title DESC, p.rank DESC, p.entry_id
            """;
        return (sql, [.. parameters]);
    }
}
