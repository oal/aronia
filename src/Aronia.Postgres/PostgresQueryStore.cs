using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Npgsql;
using Aronia.Problems;
using Aronia.Query;
using Aronia.Storage;

namespace Aronia.Postgres;

/// <summary>
/// Query API reads over the read model: route matching (full paths, the longest anchor prefix, fallback routes,
/// redirects and prefix redirects), published documents and the breadcrumb trail. Reads run outside the executor, in
/// autocommit.
/// </summary>
internal sealed class PostgresQueryStore(NpgsqlDataSource dataSource, NpgsqlDataSource writes, KeptPlans plans, TimeSpan? statementTimeout = null,
    TimeSpan? exactSearchTimeout = null) : IQueryStore
{
    private readonly TimeSpan _statementTimeout = statementTimeout ?? QueryOptions.DefaultStatementTimeout;
    private readonly TimeSpan _exactSearchTimeout = exactSearchTimeout ?? QueryOptions.DefaultExactSearchTimeout;

    /// <summary>Test seam: the time since a search began, instead of the real clock.</summary>
    internal Func<TimeSpan>? SearchElapsed { get; set; }

    /// <summary>Test seam: runs after a stack search's batch, before its next statement.</summary>
    internal Action? AfterStackBatch { get; set; }

    /// <summary>The problem a read that ran out of time answers.</summary>
    private static ProblemException QueryTimeoutProblem() =>
        Fail.Unavailable(UnavailableReason.QueryTimeout, "The query took longer than the Query API allows.",
            "Narrow it: a smaller limit, a more selective where, fewer expansions, or a less common search word.");

    /// <summary>A read cancelled by the Query API's <c>statement_timeout</c> (not by the caller) as the problem it is.</summary>
    private static ProblemException? Timeout(Exception ex, CancellationToken ct) =>
        ex is PostgresException { SqlState: PostgresErrorCodes.QueryCanceled } && !ct.IsCancellationRequested ? QueryTimeoutProblem() : null;

    private static RouteRow MapHolder(NpgsqlDataReader r) =>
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

    private static RouteMatch MapRedirect(NpgsqlDataReader r) => new(MapHolder(r), r.GetText(15), r.GetText(16));

    public async ValueTask<RouteMatch?> FindRouteAsync(string siteId, string locale, string path, DateTimeOffset now, CancellationToken ct, bool together = false)
    {
        var prefixes = Aronia.Content.RoutePaths.Prefixes(path);
        if (together)
        {
            // The retry after an exact miss asks for all three at once: one batch says whether the path is a page, a
            // fallback or a redirect.
            RouteMatch? allCanonical = null, allFallback = null, allRedirect = null;
            await TogetherAsync(
            [
                async store => allCanonical = await HolderAsync((PostgresQueryStore)store, RouteRow.Canonical).ConfigureAwait(false),
                async store => allFallback = await HolderAsync((PostgresQueryStore)store, RouteRow.Fallback).ConfigureAwait(false),
                async store => allRedirect = (await ((PostgresQueryStore)store).LookupAsync(ReadSource.Published, RedirectSql, MapRedirect, ct,
                    Sql.Text(siteId), Sql.Text(locale), Sql.Text(path), Sql.Time(now), Sql.TextArray(prefixes)).ConfigureAwait(false)).FirstOrDefault(),
            ], ct).ConfigureAwait(false);
            return allCanonical ?? allFallback ?? allRedirect;
        }
        // One connection for both steps, unless the first goes with other reads' statements.
        await using var connection = _together is { Sent: false } ? null : await dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        var here = connection is null ? this : new PostgresQueryStore(dataSource, writes, plans, _statementTimeout, _exactSearchTimeout) { _connection = connection };
        if (await HolderAsync(here, RouteRow.Canonical).ConfigureAwait(false) is { } canonical)
        {
            return canonical;
        }
        // Most paths end above. One that doesn't is often no page's at all, which takes both of these to say.
        RouteMatch? fallback = null, redirect = null;
        await here.TogetherAsync(
        [
            async store => fallback = await HolderAsync((PostgresQueryStore)store, RouteRow.Fallback).ConfigureAwait(false),
            async store => redirect = (await ((PostgresQueryStore)store).LookupAsync(ReadSource.Published, RedirectSql, MapRedirect, ct,
                Sql.Text(siteId), Sql.Text(locale), Sql.Text(path), Sql.Time(now), Sql.TextArray(prefixes)).ConfigureAwait(false)).FirstOrDefault(),
        ], ct).ConfigureAwait(false);
        return fallback ?? redirect;

        // Only canonical paths are unique: of the pages with one fallback path, the oldest (ids sort by time) is served.
        async ValueTask<RouteMatch?> HolderAsync(PostgresQueryStore store, string kind) =>
            (await store.LookupAsync(ReadSource.Published, PostgresContentStore.HoldersSql + " ORDER BY entry_id LIMIT 1", r => new RouteMatch(MapHolder(r), null, null), ct,
                Sql.Text(siteId), Sql.Text(locale), Sql.Text(path), Sql.Text(kind), Sql.TextArray(prefixes)).ConfigureAwait(false)).FirstOrDefault();
    }

    public ValueTask<IReadOnlyList<RouteMatch>> FindRedirectsAsync(string siteId, IReadOnlyList<string> locales, string path, DateTimeOffset now, CancellationToken ct) =>
        LookupAsync(ReadSource.Published, RedirectsSql, MapRedirect, ct,
            Sql.Text(siteId), Sql.TextArray([.. locales]), Sql.Text(path), Sql.Time(now), Sql.TextArray(Aronia.Content.RoutePaths.Prefixes(path)));

    public async ValueTask<IReadOnlyList<RouteMatch?>> FindRoutesAsync(string siteId, IReadOnlyList<(string Locale, string Path)> paths, DateTimeOffset now, CancellationToken ct)
    {
        var matches = new RouteMatch?[paths.Count];
        // The order FindRouteAsync asks in, each time for what is still without an answer.
        async ValueTask FindAsync(string sql, NpgsqlParameter fourth, Func<NpgsqlDataReader, RouteMatch> map)
        {
            var left = Enumerable.Range(0, paths.Count).Where(i => matches[i] is null).ToList();
            foreach (var (at, match) in await ForEachAsync(sql, "text", siteId, [.. left.Select(i => paths[i].Locale)], [.. left.Select(i => paths[i].Path)], fourth, map, ct).ConfigureAwait(false))
            {
                matches[left[at]] = match;
            }
        }
        foreach (var kind in new[] { RouteRow.Canonical, RouteRow.Fallback })
        {
            await FindAsync(PostgresContentStore.HoldersSql + " ORDER BY entry_id LIMIT 1", Sql.Text(kind), r => new RouteMatch(MapHolder(r), null, null)).ConfigureAwait(false);
        }
        await FindAsync(RedirectSql, Sql.Time(now), r => new RouteMatch(MapHolder(r), r.GetText(15), r.GetText(16))).ConfigureAwait(false);
        return matches;
    }

    public async ValueTask<IReadOnlyList<IReadOnlyList<RouteMatch>>> FindRedirectsAsync(string siteId, IReadOnlyList<(IReadOnlyList<string> Locales, string Path)> paths, DateTimeOffset now,
        CancellationToken ct)
    {
        var found = await ForEachAsync(RedirectsSql, "text[]", siteId, [.. paths.Select(p => Json(p.Locales))], [.. paths.Select(p => p.Path)], Sql.Time(now),
            r => new RouteMatch(MapHolder(r), r.GetText(15), r.GetText(16)), ct).ConfigureAwait(false);
        var byPath = found.ToLookup(f => f.At, f => f.Row);
        return [.. Enumerable.Range(0, paths.Count).Select(i => (IReadOnlyList<RouteMatch>)[.. byPath[i]])];
    }

    /// <summary>
    /// A statement about one path (its site <c>$1</c>, locale or locales <c>$2</c>, path <c>$3</c> and the path's prefixes <c>$5</c>; <c>$4</c> is
    /// the same for all) run for each of many, in their order: the same text, so the two can't come to differ.
    /// </summary>
    private async ValueTask<IReadOnlyList<(int At, T Row)>> ForEachAsync<T>(string sql, string locales, string siteId, string[] of, string[] paths, NpgsqlParameter fourth, Func<NpgsqlDataReader, T> map,
        CancellationToken ct)
    {
        if (paths.Length == 0)
        {
            return [];
        }
        static string List(string json) => $"ARRAY(SELECT jsonb_array_elements_text({json}::jsonb))";
        var each = sql.Replace("$2", "k.locale", StringComparison.Ordinal).Replace("$3", "k.path", StringComparison.Ordinal).Replace("$5", "k.prefixes", StringComparison.Ordinal);
        return await ListAsync(
            $"""
            WITH k AS MATERIALIZED (
                SELECT {(locales == "text[]" ? List("locale") : "locale")} AS locale, path, {List("prefixes")} AS prefixes, n FROM unnest($2::text[], $3::text[], $5::text[]) WITH ORDINALITY AS u(locale, path, prefixes, n)
            )
            SELECT m.*, k.n FROM k CROSS JOIN LATERAL ({each}) m ORDER BY k.n
            """,
            r => ((int)r.GetInt64(r.FieldCount - 1) - 1, map(r)), ct,
            Sql.Text(siteId), Sql.TextArray(of), Sql.TextArray(paths), fourth, Sql.TextArray(paths.Select(p => Json(Aronia.Content.RoutePaths.Prefixes(p))))).ConfigureAwait(false);
    }

    private static string Json(IEnumerable<string> texts) => new System.Text.Json.Nodes.JsonArray([.. texts.Select(t => (System.Text.Json.Nodes.JsonNode?)t)]).ToJsonString();

    /// <summary><see cref="RedirectSql"/> over several locales ($2), every candidate, the locales in the order given.</summary>
    internal const string RedirectsSql = """
        SELECT u.* FROM (
            SELECT r.site_id, r.locale, r.path, r.entry_id, r.kind, r.created_at, r.anchor_key, r.anchor_entry_id, NULL::text AS parent, r.status, r.location, r.source_entry_id,
                   r.expires_at, r.id, r.anchor_route_id, NULL::text AS rest, NULL::text AS target
            FROM routes r
            WHERE r.site_id = $1 AND r.locale = ANY($2) AND r.path = $3 AND r.kind = 'redirect' AND (r.expires_at IS NULL OR r.expires_at > $4)
            UNION ALL
            SELECT site_id, locale, path, entry_id, kind, created_at, anchor_key, anchor_entry_id, NULL::text, status, location, source_entry_id,
                   expires_at, id, anchor_route_id, rest, target
            FROM (
                SELECT r.site_id, r.locale, r.path, r.entry_id, r.kind, r.created_at, r.anchor_key, r.anchor_entry_id, r.status, r.location, r.source_entry_id,
                       r.expires_at, r.id, r.anchor_route_id, CASE WHEN r.path = '/' THEN substr($3, 2) ELSE substr($3, length(r.path) + 2) END AS rest,
                       a.path AS target, coalesce(a.path, r.location) AS goes_to
                FROM routes r LEFT JOIN routes a ON a.id = r.anchor_route_id
                WHERE r.site_id = $1 AND r.locale = ANY($2) AND r.kind = 'prefixRedirect' AND r.path = ANY($5) AND (r.expires_at IS NULL OR r.expires_at > $4)
            ) p
            WHERE NOT (goes_to IS NOT NULL
                       AND left(goes_to, CASE WHEN p.path = '/' THEN 1 ELSE length(p.path) + 1 END) = CASE WHEN p.path = '/' THEN '/' ELSE p.path || '/' END
                       AND ($3 = goes_to OR left($3, length(goes_to) + 1) = goes_to || '/'))
        ) u
        ORDER BY array_position($2, u.locale), u.kind DESC, u.path DESC, u.source_entry_id NULLS LAST
        """;

    /// <summary>
    /// Redirects at a path ($3): a manual one before one from route history, then the longest prefix redirect among the
    /// path's prefixes ($5), manual first. 'redirect' sorts before 'prefixRedirect' descending, so exact redirects come
    /// first. A prefix redirect whose target lies below its own path (a mount moved from /news to /news/archive) doesn't
    /// apply to paths already below the target: those missed a route there, and redirecting them would repeat the rest.
    /// </summary>
    internal const string RedirectSql = """
        SELECT r.site_id, r.locale, r.path, r.entry_id, r.kind, r.created_at, r.anchor_key, r.anchor_entry_id, NULL::text, r.status, r.location, r.source_entry_id,
               r.expires_at, r.id, r.anchor_route_id, NULL::text, NULL::text
        FROM routes r
        WHERE r.site_id = $1 AND r.locale = $2 AND r.path = $3 AND r.kind = 'redirect' AND (r.expires_at IS NULL OR r.expires_at > $4)
        UNION ALL
        SELECT site_id, locale, path, entry_id, kind, created_at, anchor_key, anchor_entry_id, NULL::text, status, location, source_entry_id,
               expires_at, id, anchor_route_id, rest, target
        FROM (
            SELECT r.site_id, r.locale, r.path, r.entry_id, r.kind, r.created_at, r.anchor_key, r.anchor_entry_id, r.status, r.location, r.source_entry_id,
                   r.expires_at, r.id, r.anchor_route_id, CASE WHEN r.path = '/' THEN substr($3, 2) ELSE substr($3, length(r.path) + 2) END AS rest,
                   a.path AS target, coalesce(a.path, r.location) AS goes_to
            FROM routes r LEFT JOIN routes a ON a.id = r.anchor_route_id
            WHERE r.site_id = $1 AND r.locale = $2 AND r.kind = 'prefixRedirect' AND r.path = ANY($5) AND (r.expires_at IS NULL OR r.expires_at > $4)
        ) p
        WHERE NOT (goes_to IS NOT NULL
                   AND left(goes_to, CASE WHEN p.path = '/' THEN 1 ELSE length(p.path) + 1 END) = CASE WHEN p.path = '/' THEN '/' ELSE p.path || '/' END
                   AND ($3 = goes_to OR left($3, length(goes_to) + 1) = goes_to || '/'))
        ORDER BY 5 DESC, 3 DESC, 12 NULLS LAST
        LIMIT 1
        """;

    public async ValueTask<IReadOnlyList<Guid>> FindStackOverlapAsync(StackSource stack, string siteId, IReadOnlyCollection<string> mountSettings, CancellationToken ct)
    {
        if (stack.Layers.Count < 2)
        {
            return [];
        }
        // Overlap: an entry that more than one layer changes, by its drafts and recorded changes rather than its documents
        // (a layer that drafts an entry's invariant part alone has no document of it while the variants are in another);
        // a page whose parent (as its highest layer has it) has a canonical draft route in another layer, or that another layer
        // derives a route for from a page it moves above the published place; or a mounted
        // page with a route of its own in one layer under a mount that another layer moves (each layer derives the routes of
        // pages it doesn't draft below its own mount, and the highest one's count). And the settings that say where a mount is,
        // first: the page they point to may be drafted elsewhere. At most one layer is the shared drafts,
        // which no index names, so what the changesets change is looked up there by entry. The routes are looked up by entry too: the
        // layer is compared outside any index, or statistics from before a large layer was written make each look-up read all of it.
        var shared = stack.Layers.Contains(StackSource.SharedLayer) ? "OR EXISTS (SELECT 1 FROM drafts d WHERE d.entry_id = o.entry_id AND d.changeset_id IS NULL)" : "";
        return await ListAsync(
            $"""
            WITH own AS (
                SELECT d.entry_id, d.changeset_id FROM drafts d WHERE d.changeset_id = ANY({QuerySql.Layers(stack)})
                UNION
                SELECT c.entry_id, c.changeset_id FROM changes c JOIN changesets s ON s.id = c.changeset_id
                WHERE c.changeset_id = ANY({QuerySql.Layers(stack)}) AND s.state NOT IN ('published', 'abandoned')
            )
            SELECT f.entry_id FROM (
            SELECT o.entry_id FROM (SELECT entry_id, count(*) AS layers FROM own GROUP BY entry_id) o JOIN entries e ON e.id = o.entry_id
            WHERE (e.site_id = $1 OR e.site_id IS NULL) AND (o.layers > 1 {shared})
            UNION
            SELECT t.entry_id FROM (
                SELECT dd.entry_id, dd.site_id, dd.type, layer.n, dd.head -> 'sys' ->> 'parent' AS parent,
                       row_number() OVER (PARTITION BY dd.site_id, dd.entry_id, dd.locale ORDER BY layer.n DESC) AS rank
                FROM draft_documents dd JOIN unnest({QuerySql.Layers(stack)}) WITH ORDINALITY AS layer(id, n) ON dd.layer_id = layer.id
                WHERE dd.site_id = $1
            ) t
            WHERE t.rank = 1 AND (t.type = ANY($2) OR EXISTS (
                SELECT 1 FROM draft_routes r
                WHERE r.entry_id = ANY(ARRAY[t.parent::uuid, t.entry_id]) AND r.site_id = t.site_id AND r.kind = 'canonical'
                  AND (r.entry_id = t.parent::uuid OR (r.derived_from IS NOT NULL AND r.anchor_key IS NULL))
                  AND array_position({QuerySql.Layers(stack)}, r.layer_id) <> t.n))
            UNION
            SELECT r.entry_id FROM draft_routes r JOIN unnest({QuerySql.Layers(stack)}) WITH ORDINALITY AS layer(id, n) ON r.layer_id = layer.id
            WHERE r.site_id = $1 AND r.kind = 'canonical' AND r.anchor_key LIKE 'mount:%' AND r.derived_from IS NULL AND EXISTS (
                SELECT 1 FROM draft_routes m JOIN unnest({QuerySql.Layers(stack)}) WITH ORDINALITY AS other(id, n) ON m.layer_id = other.id
                WHERE m.site_id = r.site_id AND m.locale = r.locale AND m.kind = 'mount' AND m.anchor_key = r.anchor_key AND other.n <> layer.n)
            ) f ORDER BY EXISTS (SELECT 1 FROM entries e WHERE e.id = f.entry_id AND e.type = ANY($2)) DESC, f.entry_id
            """, r => r.GetGuid(0), ct, Sql.Text(siteId), Sql.TextArray([.. mountSettings])).ConfigureAwait(false);
    }

    /// <summary>The parent the stack's highest document of an entry names, with whether there is one (<c>drafted</c>), else its placement's.</summary>
    private static string StackPlace(StackSource stack, string id) => $"""
        (SELECT v.parent, v.drafted FROM (
            (SELECT (dd.head -> 'sys' ->> 'parent')::uuid AS parent, true AS drafted
             FROM draft_documents dd JOIN unnest({QuerySql.Layers(stack)}) WITH ORDINALITY AS layer(id, n) ON dd.layer_id = layer.id
             WHERE dd.entry_id = {id} AND dd.site_id = $2 AND NOT dd.tombstone ORDER BY layer.n DESC LIMIT 1)
            UNION ALL
            SELECT p.parent_id, false FROM placements p WHERE p.entry_id = {id} AND p.site_id = $2) v
         ORDER BY v.drafted DESC LIMIT 1)
        """;

    private static StackPageRow MapStackPage(NpgsqlDataReader r) => new(r.GetGuid(0), r.GetUuid(1), r.GetBoolean(2));

    public async ValueTask<IReadOnlyList<StackPageRow>> GetStackAncestorsAsync(StackSource stack, string siteId, IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        ids.Count == 0 ? [] : await ListAsync(
            // UNION drops a page found before, which also ends a cycle of moves in the stack's layers.
            $"""
            WITH RECURSIVE up(id, parent, drafted) AS (
                SELECT i.id, place.parent, coalesce(place.drafted, false) FROM unnest($1::uuid[]) AS i(id) LEFT JOIN LATERAL {StackPlace(stack, "i.id")} place ON true
                UNION
                SELECT u.parent, place.parent, coalesce(place.drafted, false) FROM up u LEFT JOIN LATERAL {StackPlace(stack, "u.parent")} place ON true
                WHERE u.parent IS NOT NULL
            )
            SELECT id, parent, drafted FROM up
            """, MapStackPage, ct, Sql.UuidArray(ids), Sql.Text(siteId)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<StackPageRow>> GetStackChildrenAsync(StackSource stack, string siteId, IReadOnlyCollection<Guid> parents, CancellationToken ct) =>
        parents.Count == 0 ? [] : await ListAsync(
            $"""
            SELECT c.entry_id, place.parent, true FROM (
                SELECT DISTINCT dd.entry_id FROM draft_documents dd
                WHERE dd.head -> 'sys' ->> 'parent' = ANY($1::text[]) AND dd.layer_id = ANY({QuerySql.Layers(stack)}) AND dd.site_id = $2 AND NOT dd.tombstone
            ) c CROSS JOIN LATERAL {StackPlace(stack, "c.entry_id")} place
            WHERE place.parent = ANY($1)
            UNION ALL
            SELECT p.entry_id, p.parent_id, false FROM placements p
            WHERE p.site_id = $2 AND p.parent_id = ANY($1)
              AND NOT EXISTS (SELECT 1 FROM draft_documents x WHERE x.entry_id = p.entry_id AND x.layer_id = ANY({QuerySql.Layers(stack)}) AND x.site_id = $2 AND NOT x.tombstone)
            """, MapStackPage, ct, Sql.UuidArray(parents), Sql.Text(siteId)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<Guid>> FindDraftRouteHoldersAsync(StackSource stack, string siteId, string locale, string path, CancellationToken ct) =>
        await ListAsync(stack.Overlay?.Stored is { } stored
            ? $"SELECT o.entry_id FROM overlay_routes o WHERE o.layer_id = {QuerySql.Layer(stored)} AND o.site_id = $1 AND o.locale = $2 AND o.path = $3 ORDER BY 1"
            : $"""
            SELECT dr.entry_id FROM draft_routes dr JOIN unnest({QuerySql.Layers(stack)}) WITH ORDINALITY AS layer(id, n) ON dr.layer_id = layer.id
            WHERE dr.site_id = $1 AND dr.locale = $2 AND dr.path = $3 AND dr.kind = 'canonical'
            ORDER BY layer.n DESC, dr.entry_id
            """, r => r.GetGuid(0), ct, Sql.Text(siteId), Sql.Text(locale), Sql.Text(path)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<RouteRow>> GetCanonicalRoutesAsync(ReadSource source, string siteId, IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        if (ids.Count == 0)
        {
            return [];
        }
        return await LookupAsync(source,
            $"""
            SELECT r.*, d.visibility
            FROM {RouteSql.Effective(source)} r
            JOIN LATERAL (SELECT dv.visibility FROM {QuerySql.Relation(source)} dv
                          WHERE dv.entry_id = r.entry_id AND dv.site_id = r.site_id AND dv.locale = r.locale LIMIT 1) d ON true
            WHERE r.site_id = $1 AND r.entry_id = ANY($2)
            ORDER BY r.entry_id, r.locale
            """, r => RouteSql.Map(r) with { Visibility = r.GetString(10) }, ct, Sql.Text(siteId), Sql.UuidArray(ids)).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyList<RouteRow>> GetRoutesAsync(ReadSource source, string siteId, IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        if (ids.Count == 0)
        {
            return [];
        }
        return await LookupAsync(source,
            $"""
            SELECT r.site_id, r.locale, r.path, r.entry_id, r.kind, r.created_at, r.anchor_key, r.anchor_entry_id, r.anchor_path, r.id, r.anchor_route_id, d.visibility
            FROM (
                SELECT e.site_id, e.locale, e.path, e.entry_id, 'canonical' AS kind, e.created_at, e.anchor_key, e.anchor_entry_id, e.anchor_path, e.id, e.anchor_route_id
                FROM {RouteSql.Effective(source)} e
                WHERE e.site_id = $1 AND e.entry_id = ANY($2)
                UNION ALL
                SELECT fr.site_id, fr.locale,
                       CASE WHEN fa.id IS NULL THEN fr.path WHEN fa.path = '/' THEN '/' || fr.path ELSE fa.path || '/' || fr.path END,
                       fr.entry_id, 'fallback', fr.created_at, coalesce(fr.anchor_key, fa.anchor_key), coalesce(fr.anchor_entry_id, fa.anchor_entry_id),
                       fa.path, fr.id, fr.anchor_route_id
                FROM routes fr LEFT JOIN routes fa ON fa.id = fr.anchor_route_id
                WHERE fr.kind = 'fallback' AND fr.site_id = $1 AND fr.entry_id = ANY($2)
            ) r
            LEFT JOIN LATERAL (SELECT dv.visibility FROM {QuerySql.Relation(source)} dv
                               WHERE dv.entry_id = r.entry_id AND dv.site_id = r.site_id AND dv.locale = r.locale LIMIT 1) d ON true
            WHERE r.kind = 'fallback' OR d.visibility IS NOT NULL
            ORDER BY r.entry_id, r.locale, r.kind
            """,
            r => new RouteRow(r.GetString(0), r.GetString(1), r.GetString(2), r.GetGuid(3), r.GetString(4), r.GetTimeOrNull(5) ?? DateTimeOffset.MinValue)
            {
                AnchorKey = r.GetText(6),
                AnchorEntryId = r.GetUuid(7),
                AnchorPath = r.GetText(8),
                Id = r.GetUuid(9),
                AnchorRouteId = r.GetUuid(10),
                Visibility = r.GetText(11),
            }, ct, Sql.Text(siteId), Sql.UuidArray(ids)).ConfigureAwait(false);
    }

    /// <summary>
    /// An entry's tree parent as the source sees it: for a stack, the drafted parent of the highest layer with a document
    /// of the entry (any locale: a layer projects every locale of an entry it drafts), else the published placement's.
    /// </summary>
    private static string ParentOf(ReadSource source, string id) => source switch
    {
        StackSource => $"""
            (SELECT (array_agg(v.parent ORDER BY v.n))[1] FROM (
                (SELECT (sd.head -> 'sys' ->> 'parent')::uuid AS parent, 0 AS n FROM {QuerySql.Relation(source)} sd
                 WHERE sd.entry_id = {id} AND sd.site_id = $2 ORDER BY sd.priority DESC LIMIT 1)
                UNION ALL
                SELECT p.parent_id, 1 FROM placements p WHERE p.entry_id = {id}) v)
            """,
        _ => $"(SELECT p.parent_id FROM placements p WHERE p.entry_id = {id})",
    };

    public async ValueTask<IReadOnlyList<BreadcrumbRow>> GetBreadcrumbsAsync(ReadSource source, string siteId, IReadOnlyList<string> locales, Guid entryId, bool includeSelf,
        bool hostUrls, CancellationToken ct) =>
        await LookupAsync(source,
            $"""
            WITH RECURSIVE ancestors AS (
                SELECT CASE WHEN $4 THEN $1 ELSE {ParentOf(source, "$1")} END AS id, 0 AS depth, ARRAY[$1]::uuid[] AS seen
                UNION ALL
                SELECT {ParentOf(source, "a.id")}, a.depth + 1, a.seen || a.id FROM ancestors a
                WHERE a.id IS NOT NULL AND a.depth < 64 AND (a.depth = 0 OR NOT a.id = ANY(a.seen))
            )
            SELECT a.id, d.type, d.head -> 'sys' ->> 'title', coalesce(f.path, u.path), d.visibility,
                   CASE WHEN f.path IS NOT NULL THEN $3[1] ELSE d.locale END
            FROM ancestors a
            -- A cycle of moves in a stack's layers (each accepted on its own): every page once. The document is the first
            -- of the locales that has one (the reading locale's reading chain).
            JOIN LATERAL (SELECT dv.type, dv.head, dv.visibility, dv.locale FROM {QuerySql.Relation(source)} dv
                          JOIN unnest($3::text[]) WITH ORDINALITY AS chain(locale, n) ON chain.locale = dv.locale
                          WHERE dv.entry_id = a.id AND dv.site_id = $2 ORDER BY chain.n LIMIT 1) d ON true
            LEFT JOIN LATERAL (SELECT rv.path FROM {RouteSql.Effective(source)} rv
                               WHERE rv.entry_id = a.id AND rv.site_id = $2 AND rv.locale = d.locale LIMIT 1) u ON true
            -- On a site with a host per locale a document from a fallback locale has its fallback route in the reading
            -- locale; elsewhere it keeps its own canonical URL and locale.
            LEFT JOIN LATERAL ({RouteSql.Fallback("a.id", "$2", "$3[1]")} AND $5 AND d.locale <> $3[1] LIMIT 1) f ON true
            WHERE a.id IS NOT NULL AND (a.depth = 0 OR NOT a.id = ANY(a.seen))
            ORDER BY a.depth DESC
            """,
            r => new BreadcrumbRow(r.GetGuid(0), r.GetString(1), r.GetText(2), r.GetText(3)) { Visibility = r.GetString(4), UrlLocale = r.GetText(5) },
            ct, Sql.Uuid(entryId), Sql.Text(siteId), Sql.TextArray(locales), Sql.Bool(includeSelf), Sql.Bool(hostUrls)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<ReferencedRow>> GetReferencedAsync(ReadSource source, string siteId, IReadOnlyList<string> locales, IReadOnlyCollection<Guid> ids,
        IReadOnlyCollection<Guid>? whole, ReadLocaleUrls? urls, CancellationToken ct, DocumentFieldCut? fields = null)
    {
        if (ids.Count == 0)
        {
            return [];
        }
        var parameters = new List<NpgsqlParameter>
        {
            Sql.UuidArray(ids), Sql.Text(siteId), Sql.TextArray(locales), Sql.Text(urls?.Locale),
            urls?.Visibilities is { } seen ? Sql.TextArray(seen) : Sql.NullTextArray(), whole is null ? Sql.NullUuidArray() : Sql.UuidArray(whole),
        };
        var sql = Referenced.SqlFor(source, fields, p =>
        {
            parameters.Add(p);
            return Sql.ParameterName(parameters.Count);
        });
        return await (fields is null ? LookupAsync(source, sql, Referenced.Map, ct, [.. parameters]) : ListAsync(sql, Referenced.Map, ct, [.. parameters])).ConfigureAwait(false);
    }

    public async ValueTask<bool> ShowsAssetFileAsync(ReadSource source, string siteId, Guid assetId, string sha256, CancellationToken ct) =>
        (await LookupAsync(source,
            $"""
            SELECT 1 FROM {QuerySql.Relation(source)} d
            WHERE d.entry_id = $1 AND (d.site_id = $2 OR d.site_id IS NULL) AND d.head -> 'fields' -> 'blob' ->> 'sha256' = $3
            LIMIT 1
            """, r => r.GetInt32(0), ct, Sql.Uuid(assetId), Sql.Text(siteId), Sql.Text(sha256)).ConfigureAwait(false)).Count > 0;

    public async ValueTask<IReadOnlyList<LocaleUrlRow>> GetUrlsInLocaleAsync(ReadSource source, string siteId, IReadOnlyCollection<Guid> ids, ReadLocaleUrls urls,
        CancellationToken ct)
    {
        if (ids.Count == 0)
        {
            return [];
        }
        return await LookupAsync(source,
            $"""
            SELECT ids.id, l.path, l.anchor_route_id, l.visibility
            FROM unnest($1::uuid[]) AS ids(id)
            JOIN LATERAL ({RouteSql.InLocale(source, "ids.id", "$2::text", "$3::text", "$4::text[]", "$5::text[]")}) l ON true
            """,
            r => new LocaleUrlRow(r.GetGuid(0), r.GetString(1), r.GetUuid(2), r.GetString(3)), ct,
            Sql.UuidArray(ids), Sql.Text(siteId), Sql.Text(urls.Locale), Sql.TextArray(urls.Chain),
            urls.Visibilities is { } seen ? Sql.TextArray(seen) : Sql.NullTextArray()).ConfigureAwait(false);
    }

    private static DocumentHit MapHit(NpgsqlDataReader r, int offset = 0) =>
        new(r.GetGuid(offset), r.GetText(offset + 1), r.GetString(offset + 2), r.GetString(offset + 3), r.GetString(offset + 4), r.GetString(offset + 5));

    public async ValueTask<DocumentPage> QueryDocumentsAsync(DocumentQuery query, CancellationToken ct)
    {
        var (page, count, parameters) = QuerySql.Compile(query);
        // A merged page's ranges, and a filter with ancestor terms, are estimated far above what they read, so Postgres
        // would compile them for longer than they run. The setting is local to the batch's transaction, never left on the connection.
        return await PageAsync(page, count, parameters, query.Sort.Count, ct,
            withoutJit: query.RangeTypes is not null || QuerySql.FiltersByAncestor(query) || QuerySql.FiltersByText(query)).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyList<ValueCountRow>> CountValuesAsync(ValueCountQuery query, CancellationToken ct)
    {
        var (sql, parameters) = QuerySql.CompileCounts(query);
        try
        {
            await using var connection = await dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
            var rows = new List<ValueCountRow>();
            await using (var batch = new NpgsqlBatch(connection, transaction))
            {
                // The number of groups is a guess, and a high one would have the statement compiled for longer than it runs.
                batch.BatchCommands.Add(new NpgsqlBatchCommand("SET LOCAL jit = off"));
                var command = new NpgsqlBatchCommand(sql);
                command.Parameters.AddRange(parameters.ToArray());
                batch.BatchCommands.Add(command);
                await using var reader = await batch.ExecuteReaderAsync(ct).ConfigureAwait(false);
                await NextResultSetAsync(reader, ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    rows.Add(new ValueCountRow(reader.GetString(0), reader.GetInt64(1)));
                }
            }
            await transaction.CommitAsync(ct).ConfigureAwait(false);
            return rows;
        }
        catch (Exception ex) when (Timeout(ex, ct) is { } problem)
        {
            throw problem;
        }
    }

    private async ValueTask<DocumentPage> PageAsync(string page, string? count, IReadOnlyList<NpgsqlParameter> parameters, int sortValues, CancellationToken ct,
        bool withoutJit = false)
    {
        try
        {
            return await ReadPageAsync(page, count, parameters, sortValues, ct, withoutJit).ConfigureAwait(false);
        }
        catch (Exception ex) when (Timeout(ex, ct) is { } problem)
        {
            throw problem;
        }
    }

    private async ValueTask<DocumentPage> ReadPageAsync(string page, string? count, IReadOnlyList<NpgsqlParameter> parameters, int sortValues, CancellationToken ct,
        bool withoutJit)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        // One snapshot for the page and its count; a page alone is one statement, and needs no transaction (whose end is a round trip).
        await using var transaction = count is null ? null
            : await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct).ConfigureAwait(false);
        var items = new List<DocumentHit>();
        long? total = null;
        await using (var batch = new NpgsqlBatch(connection, transaction))
        {
            if (withoutJit)
            {
                // For the batch's own transaction: one implicit transaction when there is no count, which ends with the
                // batch, or the count's explicit one (SET LOCAL would warn outside one).
                batch.BatchCommands.Add(new NpgsqlBatchCommand("SELECT set_config('jit', 'off', true)"));
            }
            var command = new NpgsqlBatchCommand(page);
            command.Parameters.AddRange(parameters.Select(p => p.Clone()).ToArray());
            batch.BatchCommands.Add(command);
            if (count is not null)
            {
                // The count query uses the parameters up to the visibility filter; extra ones are ignored by numbering.
                var counted = new NpgsqlBatchCommand(count);
                counted.Parameters.AddRange(parameters.Take(CountParameters(count)).Select(p => p.Clone()).ToArray());
                batch.BatchCommands.Add(counted);
            }
            await using var reader = await batch.ExecuteReaderAsync(ct).ConfigureAwait(false);
            await NextResultSetAsync(reader, ct).ConfigureAwait(false);
            if (withoutJit)
            {
                await reader.NextResultAsync(ct).ConfigureAwait(false);
            }
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var entry = reader.GetGuid(0);
                var site = reader.GetText(1);
                var locale = reader.GetString(2);
                var type = reader.GetString(3);
                var visibility = reader.GetString(4);
                var document = reader.GetString(5);
                var values = sortValues == 0 ? Array.Empty<string?>() : new string?[sortValues];
                for (var i = 0; i < values.Length; i++)
                {
                    values[i] = reader.GetText(6 + i);
                }
                var next = 6 + values.Length;
                string? snippet = null;
                IReadOnlyList<string>? snippetTags = null;
                string? snippetDocumentJson = null;
                SnippetSource? snippetSource = null;
                if (reader.FieldCount > next)
                {
                    // A search with snippets has more (SearchSql.Compile): the snippet, what its text-search parser read as tags in the text it
                    // is excerpted from, the document that text is built from again where none is kept, and the kept text's outline and text.
                    snippet = reader.GetText(next);
                    snippetTags = reader.IsDBNull(next + 1) ? null : reader.GetFieldValue<string[]>(next + 1);
                    snippetDocumentJson = reader.GetText(next + 2);
                    snippetSource = reader.GetText(next + 3) is { } outline ? SnippetSource.Stored(reader.GetText(next + 4) ?? "", outline) : null;
                }
                items.Add(new DocumentHit(entry, site, locale, type, visibility, document)
                {
                    SortValues = values,
                    Snippet = snippet,
                    SnippetTags = snippetTags,
                    SnippetDocumentJson = snippetDocumentJson,
                    SnippetSource = snippetSource,
                });
            }
            if (count is not null && await reader.NextResultAsync(ct).ConfigureAwait(false) && await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                total = reader.GetInt64(0);
            }
        }
        if (transaction is not null)
        {
            await transaction.CommitAsync(ct).ConfigureAwait(false);
        }
        return new DocumentPage(items, total);
    }

    private static readonly Regex ParameterPattern = new(@"\$(\d+)", RegexOptions.Compiled);

    /// <summary>How many parameters a statement uses: the highest $n in it (parameters are numbered in order of use).</summary>
    private static int CountParameters(string sql)
    {
        var max = 0;
        foreach (var match in ParameterPattern.EnumerateMatches(sql))
        {
            var number = int.Parse(sql.AsSpan(match.Index + 1, match.Length - 1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture);
            if (number > max)
            {
                max = number;
            }
        }
        return max;
    }

    public async ValueTask<IReadOnlyList<Guid>> GetEntriesBelowAnchorsAsync(string siteId, IReadOnlyCollection<Guid> anchorIds, Guid? after, int limit, CancellationToken ct)
    {
        if (anchorIds.Count == 0 || limit <= 0)
        {
            return [];
        }
        return await ListAsync(
            "SELECT DISTINCT r.entry_id FROM routes r WHERE r.anchor_route_id = ANY($1) AND r.kind = 'canonical' AND r.site_id = $2 AND ($3::uuid IS NULL OR r.entry_id > $3) " +
            "ORDER BY r.entry_id LIMIT $4",
            r => r.GetGuid(0), ct, Sql.UuidArray(anchorIds), Sql.Text(siteId), Sql.Uuid(after), Sql.Int(limit)).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyDictionary<Guid, FeedState>> GetFeedStatesAsync(ReadSource source, string siteId, IReadOnlyCollection<Guid> ids, IReadOnlyList<string> locales,
        CancellationToken ct)
    {
        if (ids.Count == 0)
        {
            return new Dictionary<Guid, FeedState>();
        }
        var rows = await LookupAsync(source,
            $"""
            SELECT e.id, e.type, e.site_id, d.locale, d.visibility,
                   EXISTS (SELECT 1 FROM parts p WHERE p.entry_id = e.id) AS has_parts,
                   ARRAY(SELECT p.locale FROM parts p WHERE p.entry_id = e.id AND p.first_published_at IS NOT NULL) AS published,
                   e.effective_visibility
            FROM entries e
            LEFT JOIN {QuerySql.Relation(source)} d ON d.entry_id = e.id AND d.locale = ANY($2) AND (d.site_id = $3 OR d.site_id IS NULL)
            WHERE e.id = ANY($1)
            """,
            r => (Id: r.GetGuid(0), Type: r.GetString(1), Site: r.GetText(2), Locale: r.GetText(3), Visibility: r.GetText(4),
                HasParts: r.GetBoolean(5), Published: r.GetFieldValue<string[]>(6), Last: r.GetString(7)), ct,
            Sql.UuidArray(ids), Sql.TextArray(locales), Sql.Text(siteId)).ConfigureAwait(false);
        return rows.GroupBy(r => r.Id).ToDictionary(g => g.Key, g => new FeedState(g.Key, g.First().Type, g.First().Site,
            g.Where(r => r.Locale is not null).GroupBy(r => r.Locale!, StringComparer.Ordinal).ToDictionary(l => l.Key, l => l.First().Visibility ?? "public", StringComparer.Ordinal),
            g.First().HasParts ? g.First().Published.ToHashSet(StringComparer.Ordinal) : null, g.First().Last));
    }

    public async ValueTask<IReadOnlyList<DocumentHit>> GetDocumentsInLocalesAsync(ReadSource source, string siteId, IReadOnlyCollection<Guid> ids, IReadOnlyList<string> locales,
        CancellationToken ct, DocumentFieldCut? fields = null)
    {
        if (ids.Count == 0 || locales.Count == 0)
        {
            return [];
        }
        var parameters = new List<NpgsqlParameter> { Sql.UuidArray(ids), Sql.TextArray(locales), Sql.Text(siteId) };
        var document = DocumentCutSql.Text("d", "d.type", fields, p =>
        {
            parameters.Add(p);
            return Sql.ParameterName(parameters.Count);
        });
        // Planned each time: without the values, Postgres expects a site's share of the rows and can read a small site by its documents instead of by key.
        return await ListAsync(
            $"SELECT d.entry_id, d.site_id, d.locale, d.type, d.visibility, {document} FROM {QuerySql.Relation(source)} d " +
            "WHERE d.entry_id = ANY($1) AND d.locale = ANY($2) AND (d.site_id = $3 OR d.site_id IS NULL)",
            r => MapHit(r), ct, [.. parameters]).ConfigureAwait(false);
    }

    /// <summary>
    /// What each layer of a stack does to the places of the site's tree pages (<see cref="StackLayerPage"/>, one row per
    /// page and layer): its documents in any locale (whether one isn't a tombstone, and the parent it names) and its
    /// recorded changes (an invariant unpublish or a delete, the move, the create). <c>$1</c> the site, <c>$2</c> the tree
    /// page types.
    /// </summary>
    private static string StackLayerPages(StackSource stack) => $"""
        WITH layer AS (SELECT l.id, l.n FROM unnest({QuerySql.Layers(stack)}) WITH ORDINALITY AS l(id, n)),
        ch AS (
            SELECT c.entry_id, l.n,
                   bool_or(c.kind IN ('unpublish', 'delete') AND c.locale IS NULL) AS removed,
                   bool_or(c.kind = 'move') AS moved,
                   (array_agg(c.payload ->> 'parent') FILTER (WHERE c.kind = 'move'))[1] AS move_parent,
                   (array_agg(c.payload ->> 'sortKey') FILTER (WHERE c.kind = 'move'))[1] AS move_key,
                   bool_or(c.kind = 'create' AND coalesce(c.payload ->> 'sortKey', c.payload ->> 'order') IS NOT NULL) AS created,
                   (array_agg(c.payload ->> 'parent') FILTER (WHERE c.kind = 'create'))[1] AS create_parent,
                   (array_agg(c.payload ->> 'sortKey') FILTER (WHERE c.kind = 'create'))[1] AS create_key,
                   (array_agg(c.payload ->> 'order') FILTER (WHERE c.kind = 'create'))[1] AS create_order
            FROM changes c JOIN layer l ON c.changeset_id = l.id JOIN entries e ON e.id = c.entry_id
            WHERE e.site_id = $1 AND e.type = ANY($2) AND c.kind IN ('move', 'create', 'unpublish', 'delete')
            GROUP BY c.entry_id, l.n
        ),
        dd AS (
            SELECT x.entry_id, l.n, bool_or(NOT x.tombstone) AS has_doc,
                   (array_agg(x.head -> 'sys' ->> 'parent' ORDER BY x.locale COLLATE "C") FILTER (WHERE NOT x.tombstone))[1] AS parent
            FROM draft_documents x JOIN layer l ON x.layer_id = l.id
            WHERE x.site_id = $1 AND x.type = ANY($2)
            GROUP BY x.entry_id, l.n
        )
        SELECT coalesce(ch.entry_id, dd.entry_id), coalesce(ch.n, dd.n)::int, coalesce(dd.has_doc, false), dd.parent::uuid, coalesce(ch.removed, false),
               coalesce(ch.moved, false), ch.move_parent::uuid, ch.move_key, coalesce(ch.created, false), ch.create_parent::uuid, ch.create_key, ch.create_order,
               dk.key
        FROM ch FULL JOIN dd ON dd.entry_id = ch.entry_id AND dd.n = ch.n
        -- The draft key of a page the layer has a document of: its drafted place's (as the entry loader reads it).
        LEFT JOIN LATERAL (SELECT dp.sort_key AS key FROM draft_places dp WHERE dp.entry_id = dd.entry_id) dk ON dd.entry_id IS NOT NULL
        """;

    public async ValueTask<TreePage> GetTreePageAsync(TreeQuery query, CancellationToken ct)
    {
        try
        {
            return await ReadTreePageAsync(query, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (Timeout(ex, ct) is { } problem)
        {
            throw problem;
        }
    }

    /// <summary>A stack's tree rows for a site and locale (what its layers make of the tree) and the ids they override.</summary>
    private sealed record StackTree(List<(Guid Id, Guid? Parent, string SortKey, string Visibility)> Rows, List<Guid> Overridden);

    /// <summary>
    /// A stack's tree rows at the sort keys publishing its layers in order would give them (<see cref="StackPlacements"/>:
    /// the touched pages' published placements and the sibling probes it asks, in one round trip), loaded into the
    /// request's temporary tables for the walk (<see cref="TreeSql.LoadStackAsync"/>).
    /// </summary>
    private static async ValueTask<StackTree> StackTreeAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string siteId,
        List<(Guid Id, Guid? Parent, string Visibility)> rows, List<Guid> overridden, List<StackLayerPage> layerPages, CancellationToken ct)
    {
        var touched = layerPages.Select(p => p.Entry).Distinct().ToList();
        var probes = StackPlacements.Probes(siteId, layerPages).ToList();
        var published = new Dictionary<Guid, (Guid? Parent, string Key)>();
        var answers = new Aronia.Content.SiblingKeyProbes { RecordMisses = true };
        if (touched.Count > 0)
        {
            await using var batch = new NpgsqlBatch(connection, transaction);
            var placements = new NpgsqlBatchCommand("SELECT entry_id, parent_id, sort_key FROM placements WHERE site_id = $1 AND entry_id = ANY($2)");
            placements.Parameters.AddRange((NpgsqlParameter[])[Sql.Text(siteId), Sql.UuidArray(touched)]);
            batch.BatchCommands.Add(placements);
            var sibling = new NpgsqlBatchCommand(probes.Count > 0 ? SiblingSql.Probes : "SELECT NULL::bigint, NULL::text[] WHERE false");
            sibling.Parameters.AddRange(probes.Count > 0 ? SiblingSql.Parameters(probes, touched) : []);
            batch.BatchCommands.Add(sibling);
            await using var reader = await batch.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                published[reader.GetGuid(0)] = (reader.GetUuid(1), reader.GetString(2));
            }
            await reader.NextResultAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                SiblingSql.Read(answers, probes, reader.GetInt64(0), reader.GetFieldValue<string[]>(1));
            }
        }
        // A page a layer takes down and a later one puts back goes to the place publishing the layers below leaves: where
        // one of them moved it, else the place it had, published or given by a layer below (rare: a second round trip).
        var left = StackPlacements.LeftProbes(siteId, published, layerPages).Except(probes).ToList();
        if (left.Count > 0)
        {
            await using var command = new NpgsqlCommand(SiblingSql.Probes, connection, transaction);
            command.Parameters.AddRange(SiblingSql.Parameters(left, touched));
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                SiblingSql.Read(answers, left, reader.GetInt64(0), reader.GetFieldValue<string[]>(1));
            }
        }
        var placed = StackPlacements.Place(siteId, published, layerPages, answers);
        // A page a lower layer placed, a layer above took down and a later one puts back goes to the key it was given,
        // known only now: its look-ups are read and the layers placed again (rarer still; each round adds what it asked).
        for (var round = 0; answers.Misses.Count > 0 && round < 8; round++)
        {
            var missed = answers.Misses.ToList();
            answers.Misses.Clear();
            await using (var command = new NpgsqlCommand(SiblingSql.Probes, connection, transaction))
            {
                command.Parameters.AddRange(SiblingSql.Parameters(missed, touched));
                await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    SiblingSql.Read(answers, missed, reader.GetInt64(0), reader.GetFieldValue<string[]>(1));
                }
            }
            placed = StackPlacements.Place(siteId, published, layerPages, answers);
        }
        // A row whose layers leave it placed elsewhere (which publishing wouldn't) goes after its siblings.
        var own = new StackTree([.. rows.Select(r => (r.Id, r.Parent,
            placed.TryGetValue(r.Id, out var place) && place.Parent == r.Parent ? place.Key : "~" + r.Id, r.Visibility))], overridden);
        await TreeSql.LoadStackAsync(connection, transaction, own.Rows, own.Overridden, ct).ConfigureAwait(false);
        return own;
    }

    private async ValueTask<TreePage> ReadTreePageAsync(TreeQuery query, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        // One snapshot for the stack's rows, the walk, the documents and the version.
        await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct).ConfigureAwait(false);
        var stack = query.Source as StackSource;
        StackTree? own = null;
        var rows = new List<(Guid Id, Guid? Parent, string Visibility)>();
        var overriddenIds = new List<Guid>();
        var layerPages = new List<StackLayerPage>();
        // JIT for this statement cost about 220 ms whenever its estimate crossed the threshold (the spike).
        const string withoutJit = "SET LOCAL jit = off";
        if (stack is not null)
        {
            await using var batch = new NpgsqlBatch(connection, transaction);
            batch.BatchCommands.Add(new NpgsqlBatchCommand(withoutJit));
            if (stack?.Overlay?.Stored is { } stored)
            {
                // A version overlay (ADR 0037): its pages at the places stored with them (their published keys, or a taken-down
                // page's drafted place), under the parent their document names; every page it has a row of is overridden.
                var storedRows = new NpgsqlBatchCommand(
                    $"""
                    SELECT o.entry_id, (o.head -> 'sys' ->> 'parent')::uuid, o.visibility, o.sort_key FROM overlay_documents o
                    WHERE o.layer_id = {QuerySql.Layer(stored)} AND o.site_id = $1 AND o.locale = $2 AND NOT o.tombstone AND o.type = ANY($3)
                    """);
                storedRows.Parameters.AddRange((NpgsqlParameter[])[Sql.Text(query.SiteId), Sql.Text(query.Locale), Sql.TextArray(query.TreeTypes)]);
                batch.BatchCommands.Add(storedRows);
                var overridden = new NpgsqlBatchCommand(
                    $"SELECT DISTINCT o.entry_id FROM overlay_documents o WHERE o.layer_id = {QuerySql.Layer(stored)} AND o.site_id = $1 AND o.locale = $2 ORDER BY 1");
                overridden.Parameters.AddRange((NpgsqlParameter[])[Sql.Text(query.SiteId), Sql.Text(query.Locale)]);
                batch.BatchCommands.Add(overridden);
            }
            else if (stack is not null)
            {
                // The stack's own tree rows, once per page: the highest layer's document per page in the locale (merged
                // where layers overlap), under its drafted parent; their sort keys are placed below.
                var stackRows = new NpgsqlBatchCommand(
                    $"""
                    SELECT d.entry_id, (d.head -> 'sys' ->> 'parent')::uuid, d.visibility
                    FROM {QuerySql.Relation(stack)} d
                    WHERE d.site_id = $1 AND d.locale = $2 AND d.priority > 0 AND d.type = ANY($3)
                    """);
                stackRows.Parameters.AddRange((NpgsqlParameter[])[Sql.Text(query.SiteId), Sql.Text(query.Locale), Sql.TextArray(query.TreeTypes)]);
                batch.BatchCommands.Add(stackRows);
                // Every page a layer has a row of in the locale (a document or a tombstone): the published index leaves them out.
                var overridden = new NpgsqlBatchCommand(
                    $"SELECT DISTINCT x.entry_id FROM draft_documents x WHERE x.layer_id = ANY({QuerySql.Layers(stack)}) AND x.site_id = $1 AND x.locale = $2 ORDER BY 1");
                overridden.Parameters.AddRange((NpgsqlParameter[])[Sql.Text(query.SiteId), Sql.Text(query.Locale)]);
                batch.BatchCommands.Add(overridden);
                var layers = new NpgsqlBatchCommand(StackLayerPages(stack));
                layers.Parameters.AddRange((NpgsqlParameter[])[Sql.Text(query.SiteId), Sql.TextArray(query.TreeTypes)]);
                batch.BatchCommands.Add(layers);
            }
            await using var reader = await batch.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (stack?.Overlay?.Stored is not null)
            {
                await NextResultSetAsync(reader, ct).ConfigureAwait(false);
                var keyed = new List<(Guid Id, Guid? Parent, string SortKey, string Visibility)>();
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    var id = reader.GetGuid(0);
                    keyed.Add((id, reader.GetUuid(1), reader.GetText(3) ?? "~" + id, reader.GetString(2)));
                }
                await reader.NextResultAsync(ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    overriddenIds.Add(reader.GetGuid(0));
                }
                own = new StackTree(keyed, overriddenIds);
            }
            else if (stack is not null)
            {
                await NextResultSetAsync(reader, ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    rows.Add((reader.GetGuid(0), reader.GetUuid(1), reader.GetString(2)));
                }
                await reader.NextResultAsync(ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    overriddenIds.Add(reader.GetGuid(0));
                }
                await reader.NextResultAsync(ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    layerPages.Add(new StackLayerPage(reader.GetGuid(0), reader.GetInt32(1))
                    {
                        HasDocument = reader.GetBoolean(2), DocumentParent = reader.GetUuid(3), Removed = reader.GetBoolean(4),
                        Moved = reader.GetBoolean(5), MoveParent = reader.GetUuid(6), MoveKey = reader.GetText(7),
                        Created = reader.GetBoolean(8), CreateParent = reader.GetUuid(9), CreateKey = reader.GetText(10), CreateOrder = reader.GetText(11),
                        DocumentKey = reader.GetText(12),
                    });
                }
            }
        }
        if (own is not null)
        {
            await TreeSql.LoadStackAsync(connection, transaction, own.Rows, own.Overridden, ct).ConfigureAwait(false);
        }
        else if (stack is not null)
        {
            own = await StackTreeAsync(connection, transaction, query.SiteId, rows, overriddenIds, layerPages, ct).ConfigureAwait(false);
        }

        var items = new List<(int It, long N, TreeItemRow Row)>();
        TreePosition? next = null;
        await using (var batch = new NpgsqlBatch(connection, transaction))
        {
            var walk = new NpgsqlBatchCommand(own is null ? TreeSql.Published : TreeSql.Stack);
            if (own is null)
            {
                batch.BatchCommands.Add(new NpgsqlBatchCommand(withoutJit));
            }
            batch.BatchCommands.Add(walk);
            var after = query.After;
            walk.Parameters.AddRange((NpgsqlParameter[])[
                Sql.Text(query.SiteId), Sql.Text(query.Locale), query.Visibility is null ? Sql.NullTextArray() : Sql.TextArray(query.Visibility), Sql.Uuid(query.Root),
                Sql.Int(query.Depth), Sql.Int(query.Limit), Sql.Int(query.Budget),
                after is null ? Sql.NullTextArray() : Sql.TextArray(after.Keys), after is null ? Sql.NullUuidArray() : Sql.UuidArray(after.Ids),
                Sql.Bool(after?.Inclusive ?? false), Sql.Text(after?.ScanKey), Sql.Uuid(after?.ScanId)]);
            if (own is null && plans.Enabled)
            {
                // Prepared: planning it costs about 1.5 ms, more than most pages take to run. (A stack's walk reads its own
                // temporary tables, made for the request, so it is planned each time anyway.)
                await batch.PrepareAsync(ct).ConfigureAwait(false);
            }
            await using var reader = await batch.ExecuteReaderAsync(ct).ConfigureAwait(false);
            await NextResultSetAsync(reader, ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                if (reader.GetString(0) == "item")
                {
                    items.Add((reader.GetInt32(1), reader.GetInt64(2),
                        new TreeItemRow(reader.GetGuid(3), reader.GetUuid(4), reader.GetInt32(5), reader.GetBoolean(6), null)));
                }
                else
                {
                    next = new TreePosition(reader.GetFieldValue<string[]>(7), reader.GetFieldValue<Guid[]>(8), reader.GetBoolean(9), reader.GetText(10), reader.GetUuid(11));
                }
            }
        }

        var ordered = items.OrderBy(i => i.It).ThenBy(i => i.N).Select(i => i.Row).ToList();
        var documents = new Dictionary<Guid, DocumentHit>();
        long version = 0;
        await using (var batch = new NpgsqlBatch(connection, transaction))
        {
            var docParameters = new List<NpgsqlParameter> { Sql.Text(query.SiteId), Sql.Text(query.Locale), Sql.UuidArray(ordered.Select(i => i.EntryId)) };
            var docText = DocumentCutSql.Text("d", "d.type", query.Fields, p =>
            {
                docParameters.Add(p);
                return Sql.ParameterName(docParameters.Count);
            });
            var docs = new NpgsqlBatchCommand(
                $"SELECT d.entry_id, d.site_id, d.locale, d.type, d.visibility, {docText} " +
                $"FROM {(own is null ? "published_documents" : QuerySql.Relation(stack!))} d WHERE d.site_id = $1 AND d.locale = $2 AND d.entry_id = ANY($3)");
            docs.Parameters.AddRange(docParameters.ToArray());
            batch.BatchCommands.Add(docs);
            var tree = new NpgsqlBatchCommand("SELECT version FROM tree_versions WHERE site_id = $1 AND locale = $2");
            tree.Parameters.AddRange((NpgsqlParameter[])[Sql.Text(query.SiteId), Sql.Text(query.Locale)]);
            batch.BatchCommands.Add(tree);
            await using var reader = await batch.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                documents[reader.GetGuid(0)] = MapHit(reader);
            }
            await reader.NextResultAsync(ct).ConfigureAwait(false);
            if (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                version = reader.GetInt64(0);
            }
        }
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        var text = version.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (own is not null)
        {
            // A stack's tree is the published one under its own rows: they are part of its version.
            var hash = new System.Text.StringBuilder();
            foreach (var row in own.Rows.OrderBy(r => r.Id))
            {
                hash.Append(row.Id).Append(' ').Append(row.Parent).Append(' ').Append(row.SortKey).Append(' ').Append(row.Visibility).Append('\n');
            }
            hash.Append(string.Join(",", own.Overridden));
            text += "." + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(hash.ToString()))[..8]);
        }
        return new TreePage([.. ordered.Select(i => i with { Document = documents.GetValueOrDefault(i.EntryId) })], next, text);
    }

    /// <summary>Moves a batch's reader past the results of statements that return no rows (a <c>SET</c>).</summary>
    private static async ValueTask NextResultSetAsync(NpgsqlDataReader reader, CancellationToken ct)
    {
        while (reader.FieldCount == 0 && await reader.NextResultAsync(ct).ConfigureAwait(false))
        {
        }
    }

    public async ValueTask<DocumentHit?> GetSingletonAsync(ReadSource source, string siteId, string type, string key, IReadOnlyList<string> chain, CancellationToken ct,
        DocumentFieldCut? fields = null)
    {
        var parameters = new List<NpgsqlParameter> { Sql.Text(siteId), Sql.Text(type), Sql.Text(key), Sql.TextArray(chain) };
        var document = DocumentCutSql.Text("d", "d.type", fields, p =>
        {
            parameters.Add(p);
            return Sql.ParameterName(parameters.Count);
        });
        var sql = $"""
            SELECT d.entry_id, d.site_id, d.locale, d.type, d.visibility, {document}
            FROM entries e
            JOIN LATERAL (SELECT dv.* FROM {QuerySql.Relation(source)} dv WHERE dv.entry_id = e.id AND dv.site_id = $1) d ON true
            JOIN unnest($4::text[]) WITH ORDINALITY AS chain(locale, n) ON chain.locale = d.locale
            WHERE e.type = $2 AND e.site_id = $1 AND e.singleton_key = $3 AND (e.lifecycle = 'active' OR d.priority > 0)
            ORDER BY chain.n
            LIMIT 1
            """;
        var rows = await (fields is null ? LookupAsync(source, sql, r => MapHit(r), ct, [.. parameters]) : ListAsync(sql, r => MapHit(r), ct, [.. parameters])).ConfigureAwait(false);
        return rows.Count == 0 ? null : rows[0];
    }

    public async ValueTask<IReadOnlyList<SitemapRow>> ListRoutesAsync(ReadSource source, string siteId, string? locale, (string Locale, Guid EntryId)? after, int limit,
        IReadOnlyCollection<string>? visibility, CancellationToken ct)
    {
        // One index range (routes_canonical_entry: site, locale, entry), the statement written for the case: a locale or
        // every locale. Anchored full paths and documents are read per route returned (LATERAL … LIMIT 1).
        var range = locale is null
            ? "(r.locale, r.entry_id) > (coalesce($2::text, ''), coalesce($4::uuid, '00000000-0000-0000-0000-000000000000'))"
            : "r.locale = $2 AND r.entry_id > coalesce($4::uuid, '00000000-0000-0000-0000-000000000000')";
        var published = $"""
            SELECT r.locale, CASE WHEN a.path IS NULL THEN r.path WHEN a.path = '/' THEN '/' || r.path ELSE a.path || '/' || r.path END AS path,
                   r.entry_id, d.type, d.published_at AS last_modified
            FROM routes r
            JOIN LATERAL (SELECT d.type, d.published_at FROM published_documents d WHERE d.site_id = r.site_id AND d.entry_id = r.entry_id AND d.locale = r.locale
                          AND ($3::text[] IS NULL OR d.visibility = ANY($3) OR visibility_admits(d.visibility, $3)) LIMIT 1) d ON true
            LEFT JOIN LATERAL (SELECT a.path FROM routes a WHERE a.id = r.anchor_route_id) a ON true
            WHERE r.kind = 'canonical' AND r.site_id = $1 AND {range}
            """;
        string sql;
        if (source is StackSource stack)
        {
            // Two streams in (locale, entry) order, each limited on its own, merged: the published routes no layer touches
            // (and the overlay doesn't cover), and the stack's own routes (its layers' and the overlay's), whose number
            // follows the stack, not the site.
            var untouched = $"""
                AND NOT EXISTS (SELECT 1 FROM draft_routes x WHERE x.layer_id = ANY({QuerySql.Layers(stack)}) AND x.site_id = r.site_id AND x.locale = r.locale
                                AND x.entry_id = r.entry_id AND x.kind = 'canonical')
                AND NOT EXISTS (SELECT 1 FROM draft_documents x WHERE x.layer_id = ANY({QuerySql.Layers(stack)}) AND x.site_id = r.site_id AND x.locale = r.locale
                                AND x.entry_id = r.entry_id)
                """ + (stack.Overlay is { HasRoutes: true } overlay
                    ? $"\nAND NOT EXISTS (SELECT 1 FROM {QuerySql.OverlayRoutes(overlay)} WHERE o.site_id = r.site_id AND o.locale = r.locale AND o.entry_id = r.entry_id)"
                    : "");
            sql = $"""
                SELECT s.locale, s.path, s.entry_id, s.type, s.last_modified FROM (
                    ({published}
                    {untouched}
                    ORDER BY r.locale, r.entry_id LIMIT $5)
                    UNION ALL
                    (SELECT r.locale, r.path, r.entry_id, d.type,
                            CASE WHEN d.priority = 0 THEN d.published_at ELSE coalesce((d.head -> 'sys' ->> 'updatedAt')::timestamptz, d.published_at) END
                     FROM {RouteSql.StackOwn(stack)} r
                     JOIN LATERAL (SELECT d.type, d.published_at, d.priority, d.head FROM {QuerySql.Relation(stack)} d
                                   WHERE d.site_id = r.site_id AND d.entry_id = r.entry_id AND d.locale = r.locale AND ($3::text[] IS NULL OR d.visibility = ANY($3) OR visibility_admits(d.visibility, $3)) LIMIT 1) d ON true
                     WHERE r.site_id = $1 AND {range}
                     ORDER BY r.locale, r.entry_id LIMIT $5)
                ) s
                ORDER BY s.locale, s.entry_id
                LIMIT $5
                """;
        }
        else
        {
            sql = $"""
                {published}
                ORDER BY r.locale, r.entry_id
                LIMIT $5
                """;
        }
        return await ListAsync(sql,
            r => new SitemapRow(r.GetString(0), r.GetString(1), r.GetGuid(2), r.GetString(3), r.GetTime(4)),
            ct, Sql.Text(siteId), Sql.Text(locale ?? after?.Locale), visibility is null ? Sql.NullTextArray() : Sql.TextArray(visibility), Sql.Uuid(after?.EntryId),
            Sql.Int(limit)).ConfigureAwait(false);
    }

    public async ValueTask<DocumentPage> SearchAsync(SearchQuery query, CancellationToken ct)
    {
        try
        {
            return await SearchPageAsync(query, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (Timeout(ex, ct) is { } problem)
        {
            throw problem;
        }
    }

    private async ValueTask<DocumentPage> SearchPageAsync(SearchQuery query, CancellationToken ct)
    {
        // Without JIT when there are snippets, a filter, a preview stack or vector ranking: the planner takes each hit's
        // walk of its document for a thousand rows, and overestimates what a filter, a stack's walk or a vector search's
        // exact branch reads, so the statement was compiled, for 20 ms to a second more, and nothing in it runs long
        // enough to gain.
        string? prelude = query.Snippet || query.Where is not null || query.Source is StackSource || query.Mode != SearchMode.Fts || query.Count ? "SET LOCAL jit = off" : null;
        if (query.Mode != SearchMode.Fts)
        {
            prelude = prelude is null ? SearchSql.VectorPrelude : prelude + "; " + SearchSql.VectorPrelude;
        }
        await using var connection = await dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        // The whole search has one deadline: SET LOCAL statement_timeout is only valid in a transaction, and with it the
        // setting ends with the transaction, never on the pooled connection.
        await using var transaction = query.Source is StackSource || prelude is not null || query.Count || _statementTimeout > TimeSpan.Zero
            ? await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct).ConfigureAwait(false)
            : null;
        var run = new SearchRun(connection, transaction, new SearchBudget(_statementTimeout, System.Diagnostics.Stopwatch.GetTimestamp(), SearchElapsed), prelude);
        if (query.Source is StackSource stack && query.Mode != SearchMode.Semantic)
        {
            await StackMatchDraftsAsync(run, query, stack, ct).ConfigureAwait(false);
        }
        async Task<(List<DocumentHit> Items, List<bool> Fallback, bool? Short, bool? Crowded, long? Total)> ReadHitsAsync(NpgsqlBatch batch, bool withMetadata)
        {
            var items = new List<DocumentHit>();
            var fallback = new List<bool>();
            bool? scanShort = null;
            bool? crowded = null;
            long? total = null;
            await using var reader = await batch.ExecuteReaderAsync(ct).ConfigureAwait(false);
            await NextResultSetAsync(reader, ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                if (withMetadata && reader.IsDBNull(0))
                {
                    // A vector statement's final metadata row: null entry id, crowded, short and total last.
                    total = reader.IsDBNull(reader.FieldCount - 1) ? null : reader.GetInt64(reader.FieldCount - 1);
                    scanShort = reader.GetBoolean(reader.FieldCount - 2);
                    crowded = reader.GetBoolean(reader.FieldCount - 3);
                    continue;
                }
                var hit = MapHit(reader) with { SortValues = [reader.GetText(6)] };
                if (query.Snippet)
                {
                    hit = hit with
                    {
                        Snippet = reader.GetText(7),
                        SnippetTags = reader.IsDBNull(8) ? null : reader.GetFieldValue<string[]>(8),
                        SnippetDocumentJson = reader.GetText(9),
                        SnippetSource = reader.GetText(10) is { } outline ? SnippetSource.Stored(reader.GetText(11) ?? "", outline) : null,
                    };
                    fallback.Add(reader.GetBoolean(12));
                }
                else
                {
                    fallback.Add(false);
                }
                items.Add(hit);
            }
            return (items, fallback, scanShort, crowded, total);
        }

        var vector = query.Mode != SearchMode.Fts;
        var (sql, parameters) = SearchSql.Compile(query, vector ? SearchSql.VectorRanking.Approximate : null);
        List<DocumentHit> items;
        List<bool> fallback;
        bool scanShort;
        bool crowded;
        long? total = null;
        bool moreThan = false;
        await using (var batch = run.Begin(sql, parameters))
        {
            bool? shortFlag;
            bool? crowdedFlag;
            (items, fallback, shortFlag, crowdedFlag, total) = await ReadHitsAsync(batch, withMetadata: vector).ConfigureAwait(false);
            scanShort = vector
                ? shortFlag ?? throw new InvalidOperationException("The approximate vector search did not report whether its scan came back short.")
                : false;
            crowded = vector
                ? crowdedFlag ?? throw new InvalidOperationException("The approximate vector search did not report whether its chunks grouped into too few documents.")
                : false;
        }
        if (!vector && query.Count && !PageAnswersCount(query, items))
        {
            var (countSql, countParameters) = SearchSql.CompileCount(query);
            var counted = await run.ScalarLongAsync(countSql, countParameters, ct).ConfigureAwait(false);
            moreThan = counted > SearchQuery.MaxRanked;
            total = Math.Min(counted, SearchQuery.MaxRanked);
        }
        else if (!vector && query.Count)
        {
            total = query.Offset + items.Count;
        }
        // When the HNSW scan came back short, or its chunks grouped into fewer documents than wanted while more matching
        // chunks exist, rank every matching document by its nearest matching chunk in a second statement of its own,
        // with a deadline of its own: at most ExactSearchTimeout or what is left of the search's whole deadline. If it
        // runs out, keep what the index scan found, roll back to the savepoint (a timed-out statement aborts the
        // transaction) and say the answer is approximate; hybrid still has its full-text list fused in. A successful
        // statement is rolled back to the savepoint too, so its statement_timeout does not stay in force for the
        // snippet statement.
        var approximate = false;
        if (vector && (scanShort || crowded))
        {
            if (run.TryExactTimeout(_exactSearchTimeout, out var exactTimeout))
            {
                var (exactSql, exactParameters) = SearchSql.Compile(query, SearchSql.VectorRanking.Exact);
                try
                {
                    await using (var batch = run.BeginExact(exactSql, exactParameters, exactTimeout))
                    {
                        var (exactItems, exactFallback, _, _, exactTotal) = await ReadHitsAsync(batch, withMetadata: true).ConfigureAwait(false);
                        items = exactItems;
                        fallback = exactFallback;
                        if (exactTotal is { } counted)
                        {
                            total = counted;
                        }
                    }
                    await run.RollbackToSavepointAsync(ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (Timeout(ex, ct) is not null)
                {
                    await run.RollbackToSavepointAsync(ct).ConfigureAwait(false);
                    approximate = true;
                }
            }
            else
            {
                approximate = true;
            }
        }
        // Snippets of hits without a kept text are made from the document in process, then headlined in one statement with the
        // same tsquery as the search (a stack's drafted documents, or a publish before the indexer has reached it).
        if (query.Snippet)
        {
            var bodies = new List<string>();
            var indices = new List<int>();
            for (var i = 0; i < items.Count && i < query.Limit; i++)
            {
                if (!fallback[i])
                {
                    continue;
                }
                var source = SearchSections.SourceOf(items[i].SnippetDocumentJson ?? items[i].DocumentJson, query.Fields, items[i].Type);
                items[i] = items[i] with { SnippetSource = source };
                bodies.Add(source.Text);
                indices.Add(i);
            }
            if (bodies.Count > 0)
            {
                var (headline, headlineParameters) = SearchSql.Headline(query, bodies);
                await using var batch = run.Begin(headline, headlineParameters);
                await using var reader = await batch.ExecuteReaderAsync(ct).ConfigureAwait(false);
                await NextResultSetAsync(reader, ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    var at = indices[checked((int)reader.GetInt64(0) - 1)];
                    items[at] = items[at] with
                    {
                        Snippet = reader.GetText(1),
                        SnippetTags = reader.IsDBNull(2) ? null : reader.GetFieldValue<string[]>(2),
                    };
                }
            }
        }
        if (transaction is not null)
        {
            await transaction.CommitAsync(ct).ConfigureAwait(false);
        }
        return new DocumentPage(items, total) { Approximate = approximate, MoreThanTotal = moreThan };
    }

    /// <summary>
    /// Whether a full-text page alone gives the exact total, so a counted search skips its count statement: no cursor, no
    /// hit past the page, a match or no offset, and fewer than the ranked cap before the page's end.
    /// </summary>
    private static bool PageAnswersCount(SearchQuery query, List<DocumentHit> items) =>
        query.After is null
        && items.Count <= query.Limit
        && (items.Count > 0 || query.Offset == 0)
        && query.Offset + items.Count < SearchQuery.MaxRanked;

    /// <summary>The whole search's one deadline, checked before every statement; null when the timeout is off.</summary>
    private readonly record struct SearchBudget(TimeSpan Timeout, long Started, Func<TimeSpan>? Elapsed)
    {
        public bool Enabled => Timeout > TimeSpan.Zero;

        public int? NextStatementMilliseconds()
        {
            if (!Enabled)
            {
                return null;
            }
            var used = Elapsed?.Invoke() ?? System.Diagnostics.Stopwatch.GetElapsedTime(Started);
            var left = Timeout - used;
            if (left <= TimeSpan.Zero)
            {
                throw QueryTimeoutProblem();
            }
            var ms = left.TotalMilliseconds;
            return ms >= int.MaxValue ? int.MaxValue : Math.Max(1, (int)Math.Ceiling(ms));
        }

        public bool TryExactMilliseconds(TimeSpan limit, out int milliseconds)
        {
            milliseconds = 0;
            if (limit <= TimeSpan.Zero)
            {
                return false;
            }
            var available = limit;
            if (Enabled)
            {
                var used = Elapsed?.Invoke() ?? System.Diagnostics.Stopwatch.GetElapsedTime(Started);
                var left = Timeout - used;
                if (left <= TimeSpan.Zero)
                {
                    return false;
                }
                if (left < available)
                {
                    available = left;
                }
            }
            var ms = Math.Ceiling(available.TotalMilliseconds);
            milliseconds = ms >= int.MaxValue ? int.MaxValue : Math.Max(1, (int)ms);
            return true;
        }
    }

    /// <summary>
    /// Runs a search's statements in its transaction. The prelude is sent right after the transaction begins with the
    /// first statement, and each statement (with its parameters) is sent in one round trip preceded by
    /// <c>SET LOCAL statement_timeout</c> for the time the whole search has left.
    /// </summary>
    private sealed class SearchRun(NpgsqlConnection connection, NpgsqlTransaction? transaction, SearchBudget budget, string? prelude)
    {
        private bool _preludeSent;

        public NpgsqlBatch Begin(string sql, IReadOnlyList<NpgsqlParameter>? parameters = null)
        {
            var timeout = budget.NextStatementMilliseconds();
            var batch = new NpgsqlBatch(connection, transaction);
            if (!_preludeSent)
            {
                foreach (var setting in prelude?.Split(';', StringSplitOptions.TrimEntries) ?? [])
                {
                    if (setting.Length > 0)
                    {
                        batch.BatchCommands.Add(new NpgsqlBatchCommand(setting));
                    }
                }
                _preludeSent = true;
            }
            if (timeout is { } ms)
            {
                batch.BatchCommands.Add(new NpgsqlBatchCommand(
                    "SET LOCAL statement_timeout = " + ms.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            }
            var command = new NpgsqlBatchCommand(sql);
            if (parameters is not null)
            {
                command.Parameters.AddRange(parameters.Select(p => p.Clone()).ToArray());
            }
            batch.BatchCommands.Add(command);
            return batch;
        }

        public async ValueTask ExecuteAsync(string sql, IReadOnlyList<NpgsqlParameter>? parameters, CancellationToken ct)
        {
            await using var batch = Begin(sql, parameters);
            await batch.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        private const string ExactSavepoint = "aronia_search_exact";

        public bool TryExactTimeout(TimeSpan limit, out int milliseconds) => budget.TryExactMilliseconds(limit, out milliseconds);

        /// <summary>
        /// The exact ranking's statement: a savepoint first, then its own statement_timeout, all in one round trip. A
        /// timeout leaves the transaction aborted at the savepoint, which <see cref="RollbackToSavepointAsync"/> restores.
        /// </summary>
        public NpgsqlBatch BeginExact(string sql, IReadOnlyList<NpgsqlParameter> parameters, int timeoutMs)
        {
            var batch = new NpgsqlBatch(connection, transaction);
            batch.BatchCommands.Add(new NpgsqlBatchCommand("SAVEPOINT " + ExactSavepoint));
            batch.BatchCommands.Add(new NpgsqlBatchCommand("SET LOCAL statement_timeout = " + timeoutMs.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            var command = new NpgsqlBatchCommand(sql);
            command.Parameters.AddRange(parameters.Select(p => p.Clone()).ToArray());
            batch.BatchCommands.Add(command);
            return batch;
        }

        public async ValueTask RollbackToSavepointAsync(CancellationToken ct)
        {
            await using var batch = new NpgsqlBatch(connection, transaction);
            batch.BatchCommands.Add(new NpgsqlBatchCommand("ROLLBACK TO SAVEPOINT " + ExactSavepoint));
            await batch.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        public async ValueTask<long> ScalarLongAsync(string sql, IReadOnlyList<NpgsqlParameter> parameters, CancellationToken ct)
        {
            await using var batch = Begin(sql, parameters);
            await using var reader = await batch.ExecuteReaderAsync(ct).ConfigureAwait(false);
            await NextResultSetAsync(reader, ct).ConfigureAwait(false);
            return await reader.ReadAsync(ct).ConfigureAwait(false) ? reader.GetInt64(0) : 0;
        }
    }

    /// <summary>A stack draft's key, read in order from the admitted drafts once per search.</summary>
    private readonly record struct StackDraftKey(string? SiteId, Guid EntryId, string Locale);

    /// <summary>How many stack drafts are read and matched in one batch.</summary>
    private const int StackBatch = 200;

    /// <summary>
    /// Reads the stack's admitted draft keys in order once, then reads their documents in bounded batches, newest first,
    /// matches each batch in Postgres and keeps only its matches with the vectors built once for them. The search caps its
    /// matches at <see cref="SearchSql.MaxCandidates"/>, newest first: the walk stops once the draft matches plus the
    /// published matches at or above the batch's oldest entry id reach the cap (unread drafts are older, so they cannot
    /// enter the newest candidates), or when the admitted drafts run out. Only documents the reader's visibility admits
    /// and the query's type and <c>where</c> admit are read; each is cut to its searchable roots
    /// (<see cref="SearchRules.RootKeys"/>) like the published indexer reads a published document.
    /// </summary>
    private async Task StackMatchDraftsAsync(SearchRun run, SearchQuery query, StackSource stack, CancellationToken ct)
    {
        await run.ExecuteAsync(
            "CREATE TEMP TABLE search_stack_matches (site_id text, entry_id uuid NOT NULL, locale text NOT NULL, v tsvector NOT NULL, w tsvector) ON COMMIT DROP",
            null, ct).ConfigureAwait(false);
        var keys = await StackAdmittedDraftKeysAsync(run, query, stack, ct).ConfigureAwait(false);
        var matches = 0;
        // A counted full-text search needs one match past the cap to tell exactly 1 000 from more than 1 000.
        var cap = query.Count && query.Mode == SearchMode.Fts ? SearchQuery.MaxRanked + 1 : SearchQuery.MaxRanked;
        for (var at = 0; at < keys.Count && matches < cap; at += StackBatch)
        {
            var batch = keys.GetRange(at, Math.Min(StackBatch, keys.Count - at));
            var textsJson = await StackDraftTextsBatchAsync(run, query, stack, batch, ct).ConfigureAwait(false);
            var (matchSql, matchParameters) = SearchSql.StackMatchBatch(query, textsJson);
            await using (var match = run.Begin(matchSql, matchParameters))
            {
                await using var reader = await match.ExecuteReaderAsync(ct).ConfigureAwait(false);
                await NextResultSetAsync(reader, ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    matches++;
                }
            }
            if (matches >= cap || at + batch.Count >= keys.Count)
            {
                break;
            }
            // Unread drafts have entry ids below the batch's last (smallest). Once as many matches (draft plus published)
            // as the cap are at or above it, no unread draft can enter the newest matches.
            var boundary = batch[^1].EntryId;
            var (countSql, countParameters) = SearchSql.StackPublishedMatchCount(query, stack, boundary, cap - matches);
            var countPublished = await run.ScalarLongAsync(countSql, countParameters, ct).ConfigureAwait(false);
            if (matches + countPublished >= cap)
            {
                break;
            }
            AfterStackBatch?.Invoke();
        }
    }

    /// <summary>The stack's admitted draft keys, newest first, read once (ids only).</summary>
    private static async Task<List<StackDraftKey>> StackAdmittedDraftKeysAsync(SearchRun run, SearchQuery query, StackSource stack, CancellationToken ct)
    {
        var parameters = new List<NpgsqlParameter>();
        string Param(NpgsqlParameter p)
        {
            parameters.Add(p);
            return Sql.ParameterName(parameters.Count);
        }
        var site = Param(Sql.Text(query.SiteId));
        var locale = Param(Sql.Text(query.Locale));
        var types = query.Types is { Count: > 0 } wanted ? $" AND d.type = ANY({Param(Sql.TextArray(wanted))})" : "";
        var visibility = query.Visibility is { } seen ? SearchSql.VisibilityFilter("d.visibility", Param(Sql.TextArray(seen))) : "";
        var where = query.Where is null ? null : " AND " + QuerySql.CompileWhere(query.Where, query.Source, query.SiteId, parameters);
        var sql = $"""
            SELECT d.site_id, d.entry_id, d.locale
            FROM {QuerySql.Relation(stack)} d
            WHERE d.priority > 0 AND (d.site_id = {site} OR d.site_id IS NULL) AND d.locale = {locale}{types}{visibility}{where}
            ORDER BY d.entry_id DESC
            """;
        await using var batch = run.Begin(sql, parameters);
        await using var reader = await batch.ExecuteReaderAsync(ct).ConfigureAwait(false);
        await NextResultSetAsync(reader, ct).ConfigureAwait(false);
        var keys = new List<StackDraftKey>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            keys.Add(new StackDraftKey(reader.GetText(0), reader.GetGuid(1), reader.GetString(2)));
        }
        return keys;
    }

    /// <summary>
    /// One bounded batch of the stack's own admitted documents, by the keys read once: each is cut to its searchable
    /// roots (<see cref="SearchRules.IndexRootKeys"/>) and its texts sent to Postgres by weight.
    /// </summary>
    private static async Task<string> StackDraftTextsBatchAsync(SearchRun run, SearchQuery query, StackSource stack, IReadOnlyList<StackDraftKey> batch,
        CancellationToken ct)
    {
        var parameters = new List<NpgsqlParameter>();
        string Param(NpgsqlParameter p)
        {
            parameters.Add(p);
            return Sql.ParameterName(parameters.Count);
        }
        var sites = Param(Sql.NullableTextArray(batch.Select(k => k.SiteId)));
        var entries = Param(Sql.UuidArray(batch.Select(k => k.EntryId)));
        var locales = Param(Sql.TextArray(batch.Select(k => k.Locale)));
        var cut = new DocumentFieldCut(query.Fields.EntryTypes.ToDictionary(f => f.Key, f => (IReadOnlyList<string>?)query.Fields.IndexRootKeys(f.Key), StringComparer.Ordinal));
        var document = DocumentCutSql.Text("x", "x.type", cut, p => Param(p));
        // Without an overlay the stack's own documents are its layers' rows: reading them by the batch's keys uses the
        // entry index, where going through the stack's whole relation repeats its walk for every batch.
        var sql = stack.Overlay is { HasDocuments: true }
            ? $"""
                SELECT x.site_id, x.entry_id, x.locale, x.type, x.visibility, x.head -> 'sys' ->> 'title', {document}
                FROM (
                    SELECT d.* FROM {QuerySql.Relation(stack)} d
                    JOIN unnest({sites}::text[], {entries}::uuid[], {locales}::text[]) AS k(site_id, entry_id, locale)
                      ON d.entry_id = k.entry_id AND d.locale = k.locale AND d.site_id IS NOT DISTINCT FROM k.site_id
                    WHERE d.priority > 0
                ) x
                """
            : $"""
                SELECT x.site_id, x.entry_id, x.locale, x.type, x.visibility, x.head -> 'sys' ->> 'title', {document}
                FROM (
                    SELECT DISTINCT ON (dd.site_id, dd.entry_id, dd.locale, dd.type)
                           dd.site_id, dd.entry_id, dd.locale, dd.type, dd.visibility, dd.doc, dd.head, dd.tombstone, layer.n AS priority
                    FROM draft_documents dd
                    JOIN unnest({QuerySql.Layers(stack)}) WITH ORDINALITY AS layer(id, n) ON dd.layer_id = layer.id
                    JOIN unnest({sites}::text[], {entries}::uuid[], {locales}::text[]) AS k(site_id, entry_id, locale)
                      ON dd.site_id IS NOT DISTINCT FROM k.site_id AND dd.entry_id = k.entry_id AND dd.locale = k.locale
                    WHERE dd.entry_id = ANY({entries}::uuid[])
                    ORDER BY dd.site_id, dd.entry_id, dd.locale, dd.type, layer.n DESC
                ) x
                WHERE NOT x.tombstone
                """;
        // Read every row before asking for titles: the connection is busy while the reader is open.
        var read = new List<(string? Site, Guid Entry, string Locale, string Type, string Visibility, string? Title, byte[] Document)>();
        await using (var command = run.Begin(sql, parameters))
        await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            await NextResultSetAsync(reader, ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                read.Add((reader.GetText(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetText(5), reader.GetFieldValue<byte[]>(6)));
            }
        }
        var parsedRows = new List<(string? Site, Guid Entry, string Locale, string Type, string Visibility, SearchWeightedText Weighted, IReadOnlyList<SearchReference> References)>();
        var targets = new HashSet<Guid>();
        foreach (var row in read)
        {
            SearchWeightedText? weighted = null;
            IReadOnlyList<SearchReference> references = [];
            try
            {
                using var parsedDocument = JsonDocument.Parse(row.Document, SearchSections.Stored);
                if (parsedDocument.RootElement.ValueKind == JsonValueKind.Object)
                {
                    (weighted, references) = SearchTexts.CollectWeightedWithReferences(parsedDocument.RootElement, query.Fields, row.Type);
                    foreach (var reference in references)
                    {
                        targets.Add(reference.Target);
                    }
                }
            }
            catch (JsonException)
            {
                // Too deep for the reader: still found by its title (from the head), as the indexer does.
            }
            parsedRows.Add((row.Site, row.Entry, row.Locale, row.Type, row.Visibility, weighted ?? SearchTexts.Title(row.Title), references));
        }
        var titles = await ReadPublishedTitlesAsync(run, targets, ct).ConfigureAwait(false);
        var rows = new JsonArray();
        foreach (var row in parsedRows)
        {
            var resolved = ReferencedTitles.Resolve(row.Entry, row.References, row.Site, row.Locale, row.Visibility, query.Fields, titles);
            var weighted = SearchTexts.WithReferencedTitles(row.Weighted, resolved);
            rows.Add((JsonNode)new JsonObject
            {
                ["site_id"] = row.Site, ["entry_id"] = row.Entry.ToString(), ["locale"] = row.Locale,
                ["a"] = weighted.WeightedText("A"), ["b"] = weighted.WeightedText("B"), ["c"] = weighted.WeightedText("C"), ["d"] = weighted.WeightedText("D"),
            });
        }
        return rows.ToJsonString();
    }

    /// <summary>How many entries are indexed in one transaction: their texts are held at once, and publishing one of them waits for it.</summary>
    private const int IndexBatch = 100;

    /// <summary>How many times an entry whose etag changed between reading and writing its text is read again (its own event follows after).</summary>
    internal const int IndexReadAttempts = 4;

    /// <summary>Test seam: runs after a published/draft read and before its upsert, to change the stored document's etag between the two statements.</summary>
    internal Func<Task>? AfterPublishedRead { get; set; }

    /// <inheritdoc cref="AfterPublishedRead"/>
    internal Func<Task>? AfterDraftRead { get; set; }

    public async ValueTask IndexSearchDocumentsAsync(IReadOnlyCollection<Guid>? ids, SearchRules fields, DateTimeOffset now, CancellationToken ct)
    {
        await using var connection = await writes.OpenConnectionAsync(ct).ConfigureAwait(false);
        if (ids is null)
        {
            var all = new List<Guid>();
            await using var entries = new NpgsqlCommand(
                """
                SELECT entry_id FROM published_documents UNION SELECT entry_id FROM draft_documents
                UNION SELECT entry_id FROM search_documents UNION SELECT entry_id FROM draft_search_documents ORDER BY entry_id
                """, connection);
            await using var reader = await entries.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                all.Add(reader.GetGuid(0));
            }
            ids = all;
        }
        var cut = new DocumentFieldCut(fields.EntryTypes.ToDictionary(f => f.Key, f => (IReadOnlyList<string>?)fields.IndexRootKeys(f.Key), StringComparer.Ordinal));
        foreach (var batch in ids.Distinct().Chunk(IndexBatch))
        {
            await IndexSearchDocumentsAsync(connection, batch, fields, cut, now, ct).ConfigureAwait(false);
        }
    }

    private readonly record struct PublishedTextRow(Guid Entry, string? Site, string Locale, string Etag, string SnippetEtag, SnippetSource Source,
        string A, string B, string C, string D, string ReferencedTitles);

    private readonly record struct DraftTextRow(Guid Layer, string? Site, Guid Entry, string Locale, string Etag, string A, string B, string C, string D,
        string ReferencedTitles);

    private static PublishedTextRow UnreadablePublished(Guid entry, string? site, string locale, string etag, string? title) =>
        new(entry, site, locale, etag, "", new SnippetSource("", []), title ?? "", "", "", "", "");

    /// <summary>The published side, titles and visibility of a set of entries, as referenced titles read them (one statement).</summary>
    private static async Task<Dictionary<Guid, IReadOnlyList<PublishedTitleRow>>> ReadPublishedTitlesAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        if (ids.Count == 0)
        {
            return new Dictionary<Guid, IReadOnlyList<PublishedTitleRow>>();
        }
        var rows = new List<PublishedTitleRow>();
        await using var read = new NpgsqlCommand(
            "SELECT entry_id, site_id, locale, type, visibility, head -> 'sys' ->> 'title' FROM published_documents WHERE entry_id = ANY($1)", connection, transaction);
        read.Parameters.Add(Sql.UuidArray(ids));
        await using var reader = await read.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(new PublishedTitleRow(reader.GetGuid(0), reader.GetText(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetText(5)));
        }
        return ReferencedTitles.ByEntry(rows);
    }

    /// <summary>The same read, inside a search's transaction so its shared deadline holds.</summary>
    private static async Task<Dictionary<Guid, IReadOnlyList<PublishedTitleRow>>> ReadPublishedTitlesAsync(SearchRun run, IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        if (ids.Count == 0)
        {
            return new Dictionary<Guid, IReadOnlyList<PublishedTitleRow>>();
        }
        var rows = new List<PublishedTitleRow>();
        await using var batch = run.Begin(
            "SELECT entry_id, site_id, locale, type, visibility, head -> 'sys' ->> 'title' FROM published_documents WHERE entry_id = ANY($1)", [Sql.UuidArray(ids)]);
        await using var reader = await batch.ExecuteReaderAsync(ct).ConfigureAwait(false);
        await NextResultSetAsync(reader, ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(new PublishedTitleRow(reader.GetGuid(0), reader.GetText(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetText(5)));
        }
        return ReferencedTitles.ByEntry(rows);
    }

    private static async Task<List<PublishedTextRow>> ReadPublishedTextsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid[] ids,
        SearchRules fields, DocumentFieldCut cut, CancellationToken ct)
    {
        var rows = new List<PublishedTextRow>();
        var pending = new List<(Guid Entry, string? Site, string Locale, string Visibility, string Etag, string? Title, SearchDocumentText Text)>();
        var targets = new HashSet<Guid>();
        await using (var read = new NpgsqlCommand { Connection = connection, Transaction = transaction })
        {
            read.Parameters.Add(Sql.UuidArray(ids));
            var document = DocumentCutSql.Text("d", "d.type", cut, p =>
            {
                read.Parameters.Add(p);
                return Sql.ParameterName(read.Parameters.Count);
            });
            read.CommandText = $"SELECT d.entry_id, d.site_id, d.locale, d.etag, d.type, d.head -> 'sys' ->> 'title', d.visibility, {document} FROM published_documents d WHERE d.entry_id = ANY($1)";
            await using var reader = await read.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var (entry, site, locale, etag, type, title, visibility) =
                    (reader.GetGuid(0), reader.GetText(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetText(5), reader.GetString(6));
                SearchDocumentText? text = null;
                try
                {
                    using var parsed = JsonDocument.Parse(reader.GetFieldValue<byte[]>(7), SearchSections.Stored);
                    if (parsed.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        text = SearchTexts.Collect(parsed.RootElement, fields, type);
                        foreach (var reference in text.References)
                        {
                            targets.Add(reference.Target);
                        }
                    }
                }
                catch (JsonException)
                {
                    // Deeper than Aronia writes one, so not written by it: index its title from head rather than keeping every other entry from being indexed.
                }
                if (text is null)
                {
                    rows.Add(UnreadablePublished(entry, site, locale, etag, title));
                }
                else
                {
                    pending.Add((entry, site, locale, visibility, etag, title, text));
                }
            }
        }
        if (pending.Count == 0)
        {
            return rows;
        }
        var titles = await ReadPublishedTitlesAsync(connection, transaction, targets, ct).ConfigureAwait(false);
        foreach (var row in pending)
        {
            var resolved = ReferencedTitles.Resolve(row.Entry, row.Text.References, row.Site, row.Locale, row.Visibility, fields, titles);
            var text = row.Text.WithReferencedTitles(resolved);
            rows.Add(new PublishedTextRow(row.Entry, row.Site, row.Locale, row.Etag, row.Etag, text.Source,
                text.WeightedText("A"), text.WeightedText("B"), text.WeightedText("C"), text.WeightedText("D"), ReferencedTitles.Hash(resolved)));
        }
        return rows;
    }

    private static async Task UpsertPublishedTextsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, IReadOnlyList<Guid> ids,
        IReadOnlyList<PublishedTextRow> texts, DateTimeOffset now, string stamp, CancellationToken ct)
    {
        if (texts.Count == 0)
        {
            return;
        }
        await using var upsert = new NpgsqlCommand(
            $"""
            INSERT INTO search_documents (site_id, entry_id, locale, type, visibility, tsv, words, title, title_words, indexed_at, snippet_text, snippet_outline, snippet_tags, snippet_words, snippet_etag, snippet_fields, referenced_titles)
            SELECT d.site_id, d.entry_id, d.locale, d.type, d.visibility,
                   {SearchSql.WeightedVector("t", SearchSql.Config("d.locale"))}, {SearchSql.WeightedVector("t", "'simple'::regconfig")}, {SearchSql.TitleVector("d")}, {SearchSql.TitleWordsVector("d")}, $1,
                   coalesce(t.text, ''), coalesce(t.outline, '{SnippetSource.NoOutline}'), {SearchSql.Tags("t.text", SearchSql.Config("d.locale"))},
                   to_tsvector('simple', coalesce(t.text, '')), coalesce(t.snippet_etag, ''), $3, t.referenced_titles
            FROM published_documents d
            JOIN unnest($4::uuid[], $5::text[], $6::text[], $7::text[], $8::text[], $9::text[], $10::text[], $11::text[], $12::text[], $13::text[], $14::text[], $15::text[])
              AS t(entry_id, site_id, locale, read_etag, snippet_etag, text, outline, a, b, c, d, referenced_titles)
              ON t.entry_id = d.entry_id AND t.locale = d.locale AND t.site_id IS NOT DISTINCT FROM d.site_id AND t.read_etag = d.etag
            WHERE d.entry_id = ANY($2)
            ON CONFLICT ON CONSTRAINT search_documents_key DO UPDATE SET type = EXCLUDED.type, visibility = EXCLUDED.visibility, tsv = EXCLUDED.tsv, words = EXCLUDED.words,
                title = EXCLUDED.title, title_words = EXCLUDED.title_words, indexed_at = EXCLUDED.indexed_at, snippet_text = EXCLUDED.snippet_text, snippet_outline = EXCLUDED.snippet_outline, snippet_tags = EXCLUDED.snippet_tags,
                snippet_words = EXCLUDED.snippet_words, snippet_etag = EXCLUDED.snippet_etag, snippet_fields = EXCLUDED.snippet_fields, referenced_titles = EXCLUDED.referenced_titles
            """, connection, transaction);
        upsert.Parameters.Add(Sql.Time(now));
        upsert.Parameters.Add(Sql.UuidArray(ids));
        upsert.Parameters.Add(Sql.Text(stamp));
        upsert.Parameters.Add(Sql.UuidArray(texts.Select(t => t.Entry)));
        upsert.Parameters.Add(Sql.NullableTextArray(texts.Select(t => t.Site)));
        upsert.Parameters.Add(Sql.TextArray(texts.Select(t => t.Locale)));
        upsert.Parameters.Add(Sql.TextArray(texts.Select(t => t.Etag)));
        upsert.Parameters.Add(Sql.TextArray(texts.Select(t => t.SnippetEtag)));
        upsert.Parameters.Add(Sql.TextArray(texts.Select(t => t.Source.Text)));
        upsert.Parameters.Add(Sql.TextArray(texts.Select(t => t.Source.OutlineJson())));
        upsert.Parameters.Add(Sql.TextArray(texts.Select(t => t.A)));
        upsert.Parameters.Add(Sql.TextArray(texts.Select(t => t.B)));
        upsert.Parameters.Add(Sql.TextArray(texts.Select(t => t.C)));
        upsert.Parameters.Add(Sql.TextArray(texts.Select(t => t.D)));
        upsert.Parameters.Add(Sql.TextArray(texts.Select(t => t.ReferencedTitles)));
        await upsert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task<List<Guid>> ChangedPublishedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, IReadOnlyCollection<Guid> ids,
        IReadOnlyList<PublishedTextRow> rows, CancellationToken ct)
    {
        if (ids.Count == 0)
        {
            return [];
        }
        var expected = new Dictionary<(Guid Entry, string? Site, string Locale), string>();
        foreach (var row in rows)
        {
            expected[(row.Entry, row.Site, row.Locale)] = row.Etag;
        }
        var changed = new HashSet<Guid>();
        await using var read = new NpgsqlCommand("SELECT entry_id, site_id, locale, etag FROM published_documents WHERE entry_id = ANY($1)", connection, transaction);
        read.Parameters.Add(Sql.UuidArray(ids));
        await using var reader = await read.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var (entry, site, locale, etag) = (reader.GetGuid(0), reader.GetText(1), reader.GetString(2), reader.GetString(3));
            if (!expected.TryGetValue((entry, site, locale), out var readEtag) || readEtag != etag)
            {
                changed.Add(entry);
            }
        }
        return [.. changed];
    }

    /// <summary>
    /// For documents that kept changing between reading and writing after the bounded retries: keep an existing row's tsv
    /// and words and clear only its snippet columns; an entry without a row gets a title-only row from the current head
    /// (its own event indexes the whole document).
    /// </summary>
    private static async Task SettlePublishedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, IReadOnlyList<Guid> ids, DateTimeOffset now, CancellationToken ct)
    {
        await using (var clear = new NpgsqlCommand(
            """
            UPDATE search_documents s SET snippet_text = '', snippet_outline = '[]', snippet_tags = NULL, snippet_words = NULL, snippet_etag = '', snippet_fields = NULL, referenced_titles = NULL
            WHERE s.entry_id = ANY($1)
            """, connection, transaction))
        {
            clear.Parameters.Add(Sql.UuidArray(ids));
            await clear.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await using var title = new NpgsqlCommand(
            $"""
            INSERT INTO search_documents (site_id, entry_id, locale, type, visibility, tsv, words, title, title_words, indexed_at, snippet_text, snippet_outline, snippet_tags, snippet_words, snippet_etag, snippet_fields, referenced_titles)
            SELECT d.site_id, d.entry_id, d.locale, d.type, d.visibility,
                   setweight(to_tsvector({SearchSql.Config("d.locale")}, coalesce(d.head -> 'sys' ->> 'title', '')), 'A'),
                   setweight(to_tsvector('simple', coalesce(d.head -> 'sys' ->> 'title', '')), 'A'),
                   {SearchSql.TitleVector("d")}, {SearchSql.TitleWordsVector("d")}, $1, '', '{SnippetSource.NoOutline}', NULL, NULL, '', NULL, NULL
            FROM published_documents d WHERE d.entry_id = ANY($2)
            ON CONFLICT ON CONSTRAINT search_documents_key DO NOTHING
            """, connection, transaction);
        title.Parameters.Add(Sql.Time(now));
        title.Parameters.Add(Sql.UuidArray(ids));
        await title.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task<List<DraftTextRow>> ReadDraftTextsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid[] ids, SearchRules fields,
        DocumentFieldCut cut, CancellationToken ct)
    {
        var rows = new List<DraftTextRow>();
        var pending = new List<(Guid Layer, string? Site, Guid Entry, string Locale, string Visibility, string Etag, string? Title, SearchWeightedText Text, IReadOnlyList<SearchReference> References)>();
        var targets = new HashSet<Guid>();
        await using (var read = new NpgsqlCommand { Connection = connection, Transaction = transaction })
        {
            read.Parameters.Add(Sql.UuidArray(ids));
            var document = DocumentCutSql.Text("d", "d.type", cut, p =>
            {
                read.Parameters.Add(p);
                return Sql.ParameterName(read.Parameters.Count);
            });
            read.CommandText = $"SELECT d.layer_id, d.site_id, d.entry_id, d.locale, d.etag, d.type, d.head -> 'sys' ->> 'title', d.visibility, {document} " +
                "FROM draft_documents d WHERE NOT d.tombstone AND d.entry_id = ANY($1)";
            await using var reader = await read.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var (layer, site, entry, locale, etag, type, title, visibility) = (reader.GetGuid(0), reader.GetText(1), reader.GetGuid(2), reader.GetString(3),
                    reader.GetString(4), reader.GetString(5), reader.GetText(6), reader.GetString(7));
                SearchWeightedText? text = null;
                IReadOnlyList<SearchReference> references = [];
                try
                {
                    using var parsed = JsonDocument.Parse(reader.GetFieldValue<byte[]>(8), SearchSections.Stored);
                    if (parsed.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        (text, references) = SearchTexts.CollectWeightedWithReferences(parsed.RootElement, fields, type);
                        foreach (var reference in references)
                        {
                            targets.Add(reference.Target);
                        }
                    }
                }
                catch (JsonException)
                {
                }
                if (text is null)
                {
                    rows.Add(new DraftTextRow(layer, site, entry, locale, etag, title ?? "", "", "", "", ""));
                }
                else
                {
                    pending.Add((layer, site, entry, locale, visibility, etag, title, text, references));
                }
            }
        }
        if (pending.Count == 0)
        {
            return rows;
        }
        var titles = await ReadPublishedTitlesAsync(connection, transaction, targets, ct).ConfigureAwait(false);
        foreach (var row in pending)
        {
            var resolved = ReferencedTitles.Resolve(row.Entry, row.References, row.Site, row.Locale, row.Visibility, fields, titles);
            var text = SearchTexts.WithReferencedTitles(row.Text, resolved);
            rows.Add(new DraftTextRow(row.Layer, row.Site, row.Entry, row.Locale, row.Etag,
                text.WeightedText("A"), text.WeightedText("B"), text.WeightedText("C"), text.WeightedText("D"), ReferencedTitles.Hash(resolved)));
        }
        return rows;
    }

    private static async Task UpsertDraftTextsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, IReadOnlyList<Guid> ids,
        IReadOnlyList<DraftTextRow> texts, DateTimeOffset now, CancellationToken ct)
    {
        if (texts.Count == 0)
        {
            return;
        }
        await using var drafts = new NpgsqlCommand(
            $"""
            INSERT INTO draft_search_documents (layer_id, site_id, entry_id, locale, type, tsv, title, title_words, indexed_at, referenced_titles)
            SELECT d.layer_id, d.site_id, d.entry_id, d.locale, d.type, {SearchSql.WeightedVector("t", SearchSql.Config("d.locale"))}, {SearchSql.TitleVector("d")}, {SearchSql.TitleWordsVector("d")}, $1, t.referenced_titles
            FROM draft_documents d
            JOIN unnest($3::uuid[], $4::uuid[], $5::text[], $6::text[], $7::text[], $8::text[], $9::text[], $10::text[], $11::text[], $12::text[])
              AS t(layer_id, entry_id, site_id, locale, read_etag, a, b, c, d, referenced_titles)
              ON t.layer_id = d.layer_id AND t.entry_id = d.entry_id AND t.locale = d.locale
                 AND t.site_id IS NOT DISTINCT FROM d.site_id AND t.read_etag = d.etag
            WHERE NOT d.tombstone AND d.entry_id = ANY($2)
            ON CONFLICT ON CONSTRAINT draft_search_documents_key DO UPDATE SET type = EXCLUDED.type, tsv = EXCLUDED.tsv, title = EXCLUDED.title, title_words = EXCLUDED.title_words,
                indexed_at = EXCLUDED.indexed_at, referenced_titles = EXCLUDED.referenced_titles
            """, connection, transaction);
        drafts.Parameters.Add(Sql.Time(now));
        drafts.Parameters.Add(Sql.UuidArray(ids));
        drafts.Parameters.Add(Sql.UuidArray(texts.Select(t => t.Layer)));
        drafts.Parameters.Add(Sql.UuidArray(texts.Select(t => t.Entry)));
        drafts.Parameters.Add(Sql.NullableTextArray(texts.Select(t => t.Site)));
        drafts.Parameters.Add(Sql.TextArray(texts.Select(t => t.Locale)));
        drafts.Parameters.Add(Sql.TextArray(texts.Select(t => t.Etag)));
        drafts.Parameters.Add(Sql.TextArray(texts.Select(t => t.A)));
        drafts.Parameters.Add(Sql.TextArray(texts.Select(t => t.B)));
        drafts.Parameters.Add(Sql.TextArray(texts.Select(t => t.C)));
        drafts.Parameters.Add(Sql.TextArray(texts.Select(t => t.D)));
        drafts.Parameters.Add(Sql.TextArray(texts.Select(t => t.ReferencedTitles)));
        await drafts.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task<List<Guid>> ChangedDraftsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, IReadOnlyCollection<Guid> ids,
        IReadOnlyList<DraftTextRow> rows, CancellationToken ct)
    {
        if (ids.Count == 0)
        {
            return [];
        }
        var expected = new Dictionary<(Guid Layer, Guid Entry, string? Site, string Locale), string>();
        foreach (var row in rows)
        {
            expected[(row.Layer, row.Entry, row.Site, row.Locale)] = row.Etag;
        }
        var changed = new HashSet<Guid>();
        await using var read = new NpgsqlCommand(
            "SELECT layer_id, site_id, entry_id, locale, etag FROM draft_documents WHERE NOT tombstone AND entry_id = ANY($1)", connection, transaction);
        read.Parameters.Add(Sql.UuidArray(ids));
        await using var reader = await read.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var (layer, site, entry, locale, etag) = (reader.GetGuid(0), reader.GetText(1), reader.GetGuid(2), reader.GetString(3), reader.GetString(4));
            if (!expected.TryGetValue((layer, entry, site, locale), out var readEtag) || readEtag != etag)
            {
                changed.Add(entry);
            }
        }
        return [.. changed];
    }

    /// <summary>For draft documents that kept changing after the bounded retries: keep an existing row; a draft without one gets a title-only row from the current head (its event follows).</summary>
    private static async Task SettleDraftsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, IReadOnlyList<Guid> ids, DateTimeOffset now, CancellationToken ct)
    {
        await using var title = new NpgsqlCommand(
            $"""
            INSERT INTO draft_search_documents (layer_id, site_id, entry_id, locale, type, tsv, title, title_words, indexed_at, referenced_titles)
            SELECT d.layer_id, d.site_id, d.entry_id, d.locale, d.type,
                   setweight(to_tsvector({SearchSql.Config("d.locale")}, coalesce(d.head -> 'sys' ->> 'title', '')), 'A'),
                   {SearchSql.TitleVector("d")}, {SearchSql.TitleWordsVector("d")}, $1, NULL
            FROM draft_documents d WHERE NOT d.tombstone AND d.entry_id = ANY($2)
            ON CONFLICT ON CONSTRAINT draft_search_documents_key DO NOTHING
            """, connection, transaction);
        title.Parameters.Add(Sql.Time(now));
        title.Parameters.Add(Sql.UuidArray(ids));
        await title.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async Task IndexSearchDocumentsAsync(NpgsqlConnection connection, Guid[] ids, SearchRules fields, DocumentFieldCut cut, DateTimeOffset now, CancellationToken ct)
    {
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        // Read texts in C# (SearchTexts) and send them per weight. A text is written only beside the document at the etag it
        // was read at; an entry whose document changes meanwhile is read again a bounded number of times.
        var stamp = SearchSections.Stamp(fields);
        var pending = ids.ToList();
        for (var attempt = 0; attempt < IndexReadAttempts && pending.Count > 0; attempt++)
        {
            var idsNow = pending.ToArray();
            var rows = await ReadPublishedTextsAsync(connection, transaction, idsNow, fields, cut, ct).ConfigureAwait(false);
            if (AfterPublishedRead is { } publishedRead)
            {
                await publishedRead().ConfigureAwait(false);
            }
            await UpsertPublishedTextsAsync(connection, transaction, idsNow, rows, now, stamp, ct).ConfigureAwait(false);
            pending = await ChangedPublishedAsync(connection, transaction, idsNow, rows, ct).ConfigureAwait(false);
        }
        if (pending.Count > 0)
        {
            await SettlePublishedAsync(connection, transaction, pending, now, ct).ConfigureAwait(false);
        }
        await using (var delete = new NpgsqlCommand(
            """
            DELETE FROM search_documents s WHERE s.entry_id = ANY($1)
            AND NOT EXISTS (SELECT 1 FROM published_documents d WHERE d.site_id IS NOT DISTINCT FROM s.site_id AND d.entry_id = s.entry_id AND d.locale = s.locale)
            """, connection, transaction))
        {
            delete.Parameters.Add(Sql.UuidArray(ids));
            await delete.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        // The draft documents of the same entries, in every layer (entries.search).
        var pendingDrafts = ids.ToList();
        for (var attempt = 0; attempt < IndexReadAttempts && pendingDrafts.Count > 0; attempt++)
        {
            var idsNow = pendingDrafts.ToArray();
            var rows = await ReadDraftTextsAsync(connection, transaction, idsNow, fields, cut, ct).ConfigureAwait(false);
            if (AfterDraftRead is { } draftRead)
            {
                await draftRead().ConfigureAwait(false);
            }
            await UpsertDraftTextsAsync(connection, transaction, idsNow, rows, now, ct).ConfigureAwait(false);
            pendingDrafts = await ChangedDraftsAsync(connection, transaction, idsNow, rows, ct).ConfigureAwait(false);
        }
        if (pendingDrafts.Count > 0)
        {
            await SettleDraftsAsync(connection, transaction, pendingDrafts, now, ct).ConfigureAwait(false);
        }
        await using (var stale = new NpgsqlCommand(
            """
            DELETE FROM draft_search_documents s WHERE s.entry_id = ANY($1)
            AND NOT EXISTS (SELECT 1 FROM draft_documents d WHERE d.layer_id = s.layer_id AND d.site_id IS NOT DISTINCT FROM s.site_id AND d.entry_id = s.entry_id
                            AND d.locale = s.locale AND NOT d.tombstone)
            """, connection, transaction))
        {
            stale.Parameters.Add(Sql.UuidArray(ids));
            await stale.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyList<Guid>> FindDraftChildrenAsync(IReadOnlyCollection<Guid> parents, CancellationToken ct)
    {
        if (parents.Count == 0)
        {
            return [];
        }
        var rows = new List<Guid>();
        await using var connection = await dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            """
            SELECT entry_id FROM draft_places WHERE parent_id = ANY($1)
            UNION
            SELECT entry_id FROM draft_documents WHERE head -> 'sys' ->> 'parent' = ANY($2) AND NOT tombstone
            ORDER BY entry_id
            """, connection);
        command.Parameters.Add(Sql.UuidArray(parents));
        command.Parameters.Add(Sql.TextArray(parents.Select(id => id.ToString())));
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(reader.GetGuid(0));
        }
        return rows;
    }

    public async ValueTask<IReadOnlyList<Guid>> FindDraftReferrersAsync(IReadOnlyCollection<Guid> targets, CancellationToken ct)
    {
        if (targets.Count == 0)
        {
            return [];
        }
        var rows = new List<Guid>();
        await using var connection = await dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            """
            SELECT DISTINCT from_entry_id FROM reference_index
            WHERE to_entry_id = ANY($1) AND from_entry_id <> to_entry_id AND (draft OR (latest AND NOT published))
            ORDER BY from_entry_id
            """, connection);
        command.Parameters.Add(Sql.UuidArray(targets));
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(reader.GetGuid(0));
        }
        return rows;
    }

    public async ValueTask<IReadOnlyList<Guid>> FindOutdatedReferencedTitlesAsync(IReadOnlyCollection<Guid> ids, SearchRules fields, CancellationToken ct)
    {
        if (ids.Count == 0 || !fields.HasAnyReferences)
        {
            return [];
        }
        var cut = new DocumentFieldCut(fields.EntryTypes.ToDictionary(f => f.Key, f => (IReadOnlyList<string>?)fields.ReferenceRootKeys(f.Key), StringComparer.Ordinal));
        await using var connection = await dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        var outdated = new HashSet<Guid>();
        foreach (var chunk in ids.Distinct().Chunk(IndexBatch))
        {
            outdated.UnionWith(await OutdatedReferencedTitlesAsync(connection, chunk, fields, cut, ct).ConfigureAwait(false));
        }
        return [.. outdated.Order()];
    }

    private static async Task<List<Guid>> OutdatedReferencedTitlesAsync(NpgsqlConnection connection, IReadOnlyList<Guid> ids, SearchRules fields, DocumentFieldCut cut, CancellationToken ct)
    {
        var read = new List<(Guid Entry, string? Site, string Locale, string Type, string Visibility, string? Stored, byte[] Document)>();
        var parameters = new List<NpgsqlParameter>();
        string Param(NpgsqlParameter parameter)
        {
            parameters.Add(parameter);
            return Sql.ParameterName(parameters.Count);
        }
        var first = Param(Sql.UuidArray(ids));
        var publishedDocument = DocumentCutSql.Text("d", "d.type", cut, p => Param(p));
        var publishedSql = $"""
            SELECT d.entry_id, d.site_id, d.locale, d.type, d.visibility, s.referenced_titles, {publishedDocument}::text
            FROM published_documents d
            LEFT JOIN search_documents s ON s.entry_id = d.entry_id AND s.locale = d.locale AND s.site_id IS NOT DISTINCT FROM d.site_id
            WHERE d.entry_id = ANY({first})
            """;
        await using (var command = new NpgsqlCommand(publishedSql, connection))
        {
            foreach (var parameter in parameters)
            {
                command.Parameters.Add(parameter);
            }
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                read.Add((reader.GetGuid(0), reader.GetText(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetText(5),
                    System.Text.Encoding.UTF8.GetBytes(reader.GetString(6))));
            }
        }
        parameters.Clear();
        var draftFirst = Param(Sql.UuidArray(ids));
        var draftDocument = DocumentCutSql.Text("d", "d.type", cut, p => Param(p));
        var draftSql = $"""
            SELECT d.entry_id, d.site_id, d.locale, d.type, d.visibility, s.referenced_titles, {draftDocument}::text
            FROM draft_documents d
            LEFT JOIN draft_search_documents s ON s.layer_id = d.layer_id AND s.site_id IS NOT DISTINCT FROM d.site_id
                AND s.entry_id = d.entry_id AND s.locale = d.locale
            WHERE NOT d.tombstone AND d.entry_id = ANY({draftFirst})
            """;
        await using (var command = new NpgsqlCommand(draftSql, connection))
        {
            foreach (var parameter in parameters)
            {
                command.Parameters.Add(parameter);
            }
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                read.Add((reader.GetGuid(0), reader.GetText(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetText(5),
                    System.Text.Encoding.UTF8.GetBytes(reader.GetString(6))));
            }
        }
        var parsed = new List<(Guid Entry, string? Site, string Locale, string Visibility, string? Stored, IReadOnlyList<SearchReference> References)>();
        var targets = new HashSet<Guid>();
        foreach (var row in read)
        {
            IReadOnlyList<SearchReference> references = [];
            try
            {
                using var document = JsonDocument.Parse(row.Document, SearchSections.Stored);
                if (document.RootElement.ValueKind == JsonValueKind.Object)
                {
                    references = SearchTexts.CollectReferences(document.RootElement, fields, row.Type);
                    foreach (var reference in references)
                    {
                        targets.Add(reference.Target);
                    }
                }
            }
            catch (JsonException)
            {
                // Too deep to parse: the index writes the empty hash.
            }
            parsed.Add((row.Entry, row.Site, row.Locale, row.Visibility, row.Stored, references));
        }
        var titles = await ReadPublishedTitlesAsync(connection, null, targets, ct).ConfigureAwait(false);
        var outdated = new HashSet<Guid>();
        foreach (var row in parsed)
        {
            var resolved = ReferencedTitles.Resolve(row.Entry, row.References, row.Site, row.Locale, row.Visibility, fields, titles);
            var hash = ReferencedTitles.Hash(resolved);
            if (row.Stored is null || row.Stored != hash)
            {
                outdated.Add(row.Entry);
            }
        }
        return [.. outdated.Order()];
    }

    public async ValueTask<IReadOnlyList<Guid>> FindOutdatedSnippetTextsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        var outdated = new List<Guid>();
        await using var connection = await writes.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            """
            SELECT DISTINCT d.entry_id FROM published_documents d
            LEFT JOIN search_documents s ON s.entry_id = d.entry_id AND s.locale = d.locale AND s.site_id IS NOT DISTINCT FROM d.site_id
            WHERE d.entry_id = ANY($1) AND s.snippet_etag IS DISTINCT FROM d.etag
            """, connection);
        command.Parameters.Add(Sql.UuidArray(ids));
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            outdated.Add(reader.GetGuid(0));
        }
        return outdated;
    }

    public async ValueTask PruneDraftSearchDocumentsAsync(IReadOnlyCollection<Guid> layers, CancellationToken ct)
    {
        if (layers.Count == 0)
        {
            return;
        }
        await using var connection = await writes.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            """
            DELETE FROM draft_search_documents s WHERE s.layer_id = ANY($1)
            AND NOT EXISTS (SELECT 1 FROM draft_documents d WHERE d.layer_id = s.layer_id AND d.site_id IS NOT DISTINCT FROM s.site_id AND d.entry_id = s.entry_id
                            AND d.locale = s.locale AND NOT d.tombstone)
            """, connection);
        command.Parameters.Add(Sql.UuidArray(layers));
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async ValueTask<bool> RebuildSearchIfConfigurationChangedAsync(SearchRules fields, DateTimeOffset now, CancellationToken ct)
    {
        const string fingerprint = "SELECT convert_to(coalesce(string_agg(code || '=' || fts_config::text, ',' ORDER BY code), '') || '|' || $1, 'UTF8') FROM locales";
        var stamp = SearchSections.Stamp(fields);
        await using (var connection = await writes.OpenConnectionAsync(ct).ConfigureAwait(false))
        await using (var command = new NpgsqlCommand(
            // Or a search document has no words, no title or no words of its title: written by a host from before they were kept
            // (a rolling deploy), which may also have rebuilt and recorded the configurations without them.
            $"""
            SELECT ({fingerprint}) IS NOT DISTINCT FROM (SELECT value FROM system_keys WHERE name = 'search.fts')
                AND NOT EXISTS (SELECT 1 FROM search_documents WHERE words IS NULL)
                AND NOT EXISTS (SELECT 1 FROM search_documents WHERE title IS NULL)
                AND NOT EXISTS (SELECT 1 FROM draft_search_documents WHERE title IS NULL)
                AND NOT EXISTS (SELECT 1 FROM search_documents WHERE title_words IS NULL)
                AND NOT EXISTS (SELECT 1 FROM draft_search_documents WHERE title_words IS NULL)
            """, connection))
        {
            command.Parameters.Add(Sql.Text(stamp));
            if ((bool)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!)
            {
                return false;
            }
        }
        await IndexSearchDocumentsAsync(null, fields, now, ct).ConfigureAwait(false);
        await using (var connection = await writes.OpenConnectionAsync(ct).ConfigureAwait(false))
        await using (var command = new NpgsqlCommand(
            $"INSERT INTO system_keys (name, value) VALUES ('search.fts', ({fingerprint})) ON CONFLICT (name) DO UPDATE SET value = EXCLUDED.value", connection))
        {
            command.Parameters.Add(Sql.Text(stamp));
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        return true;
    }

    public async ValueTask<byte[]?> FindSystemKeyAsync(string name, CancellationToken ct)
    {
        // An operation can ask while it holds its own connection: from the reads' pool, which nothing holds while it waits for that one.
        await using var connection = await dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = new NpgsqlCommand("SELECT value FROM system_keys WHERE name = $1", connection);
        command.Parameters.Add(Sql.Text(name));
        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) as byte[];
    }

    public async ValueTask<byte[]> GetSystemKeyAsync(string name, CancellationToken ct)
    {
        // Only a key that isn't there is made: reading one takes no right to write.
        if (await FindSystemKeyAsync(name, ct).ConfigureAwait(false) is { } found)
        {
            return found;
        }
        await using var connection = await writes.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            """
            WITH made AS (INSERT INTO system_keys (name, value) VALUES ($1, $2) ON CONFLICT (name) DO NOTHING RETURNING value)
            SELECT value FROM made UNION ALL SELECT value FROM system_keys WHERE name = $1 LIMIT 1
            """, connection);
        command.Parameters.Add(Sql.Text(name));
        command.Parameters.Add(new NpgsqlParameter { Value = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32), NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Bytea });
        // A concurrent caller's insert of the same name makes ours do nothing, and the SELECT's snapshot (taken before that
        // insert committed) doesn't see its row: the statement returns nothing. Run again; the row is committed by then.
        for (var attempt = 0; ; attempt++)
        {
            if (await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is byte[] key)
            {
                return key;
            }
            if (attempt == 2)
            {
                throw new InvalidOperationException($"The system key '{name}' was neither made nor found.");
            }
        }
    }

    /// <summary>
    /// <see cref="ListAsync"/> for a statement that finds rows by the keys it is given, and whose text is always the same: over what is published, the server
    /// keeps its plan (<see cref="KeptPlans"/>, which says what may not be read this way).
    /// </summary>
    private async ValueTask<IReadOnlyList<T>> LookupAsync<T>(ReadSource source, string sql, Func<NpgsqlDataReader, T> map, CancellationToken ct, params NpgsqlParameter[] parameters)
    {
        if (source is not PublishedSource)
        {
            return await ListAsync(sql, map, ct, parameters).ConfigureAwait(false);
        }
        try
        {
            if (_together is { Sent: false } together)
            {
                return await together.AddAsync(sql, map, parameters, lookup: true).ConfigureAwait(false);
            }
            if (_connection is { } given)
            {
                return await plans.ReadAsync(given, sql, map, ct, parameters).ConfigureAwait(false);
            }
            await using var connection = await dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
            return await plans.ReadAsync(connection, sql, map, ct, parameters).ConfigureAwait(false);
        }
        catch (Exception ex) when (Timeout(ex, ct) is { } problem)
        {
            throw problem;
        }
    }

    private async ValueTask<IReadOnlyList<T>> ListAsync<T>(string sql, Func<NpgsqlDataReader, T> map, CancellationToken ct, params NpgsqlParameter[] parameters)
    {
        try
        {
            return await ReadListAsync(sql, map, ct, parameters).ConfigureAwait(false);
        }
        catch (Exception ex) when (Timeout(ex, ct) is { } problem)
        {
            throw problem;
        }
    }

    private async ValueTask<IReadOnlyList<T>> ReadListAsync<T>(string sql, Func<NpgsqlDataReader, T> map, CancellationToken ct, params NpgsqlParameter[] parameters)
    {
        if (_together is { Sent: false } together)
        {
            return await together.AddAsync(sql, map, parameters, lookup: false).ConfigureAwait(false);
        }
        await using var own = _connection is null ? await dataSource.OpenConnectionAsync(ct).ConfigureAwait(false) : null;
        await using var command = new NpgsqlCommand(sql, own ?? _connection);
        command.Parameters.AddRange(parameters);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var result = new List<T>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            result.Add(map(reader));
        }
        return result;
    }

    /// <summary>Set on the store that <see cref="TogetherAsync"/> gives its reads: their statements wait here for the others'.</summary>
    private ReadsTogether? _together;

    /// <summary>The connection lists and lookups run on, one after another; null: each takes one of its own.</summary>
    private NpgsqlConnection? _connection;

    /// <summary>
    /// A stack's reads on a session's connection, in its transaction. Nothing is prepared there: the settings a kept plan is made with
    /// would last as long as the transaction.
    /// </summary>
    public IStackReads On(NpgsqlConnection session) => new PostgresQueryStore(dataSource, writes, KeptPlans.None, _statementTimeout, _exactSearchTimeout) { _connection = session };

    public async ValueTask TogetherAsync(IReadOnlyList<Func<IQueryStore, Task>> reads, CancellationToken ct)
    {
        if (reads.Count == 1)
        {
            await reads[0](this).ConfigureAwait(false);
            return;
        }
        var together = new ReadsTogether();
        var store = new PostgresQueryStore(dataSource, writes, plans, _statementTimeout, _exactSearchTimeout) { _together = together };
        // Each runs until its first statement, which the batch then answers or fails; what a read asks after that, it asks by itself.
        var running = reads.Select(StartAsync).ToList();
        // (Where this store has a connection, the reads must end with the batch: another statement would wait for a second one.)
        await together.SendAsync(dataSource, _connection, plans, ct).ConfigureAwait(false);
        await Task.WhenAll(running).ConfigureAwait(false);

        // A read that throws at once is a failed task too, so the others are still awaited.
        async Task StartAsync(Func<IQueryStore, Task> read) => await read(store).ConfigureAwait(false);
    }
}

/// <summary>The first statements of reads made together (<see cref="PostgresQueryStore.TogetherAsync"/>): one batch on one connection.</summary>
internal sealed class ReadsTogether
{
    private readonly List<Statement> _statements = [];

    /// <summary>Whether the batch is on its way: what is asked from then on isn't in it.</summary>
    public bool Sent { get; private set; }

    /// <param name="lookup">Whether its plan may be kept (<see cref="KeptPlans"/>).</param>
    public Task<IReadOnlyList<T>> AddAsync<T>(string sql, Func<NpgsqlDataReader, T> map, NpgsqlParameter[] parameters, bool lookup)
    {
        var statement = new Statement<T>(sql, map, parameters, lookup);
        _statements.Add(statement);
        return statement.Answer;
    }

    /// <summary>
    /// Sends the statements, on <paramref name="given"/> or a connection of their own, and answers each read, or fails them all: it throws
    /// nothing itself. Its own connection is given back before any read goes on.
    /// </summary>
    public async Task SendAsync(NpgsqlDataSource dataSource, NpgsqlConnection? given, KeptPlans plans, CancellationToken ct)
    {
        Sent = true;
        if (_statements.Count == 0)
        {
            return;
        }
        try
        {
            await using var own = given is null ? await dataSource.OpenConnectionAsync(ct).ConfigureAwait(false) : null;
            var connection = (own ?? given)!;
            var now = Environment.TickCount64;
            var kept = _statements.Where(s => s.Lookup && plans.Keeps(s.Sql, now)).ToList();
            try
            {
                await RunAsync(connection, kept, plans.ChoosesMode, ct).ConfigureAwait(false);
            }
            catch (PostgresException ex) when (kept.Count > 0 && ex.SqlState == PostgresErrorCodes.FeatureNotSupported)
            {
                // "cached plan must not change result type", as in KeptPlans.ReadAsync. The batch was one transaction: all of it again, planned now.
                foreach (var statement in _statements)
                {
                    statement.StartOver();
                }
                await RunAsync(connection, [], false, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            foreach (var statement in _statements)
            {
                statement.Fail(ex);
            }
            return;
        }
        foreach (var statement in _statements)
        {
            statement.Complete();
        }
    }

    /// <summary>
    /// The kept lookups go last, as the settings they are planned with hold for the rest of the batch. They are prepared in a batch of
    /// their own (nothing is sent on a connection that has them), since preparing the whole one would leave the others' text on the connection too.
    /// </summary>
    private async Task RunAsync(NpgsqlConnection connection, List<Statement> kept, bool choosesMode, CancellationToken ct)
    {
        List<Statement> planned = [.. _statements.Except(kept)];
        await using var preparing = new NpgsqlBatch(connection);
        await using var batch = new NpgsqlBatch(connection);
        foreach (var statement in planned)
        {
            batch.BatchCommands.Add(statement.Command());
        }
        if (kept.Count > 0)
        {
            List<NpgsqlBatchCommand> commands = [.. choosesMode ? [new NpgsqlBatchCommand(KeptPlans.Generic)] : Array.Empty<NpgsqlBatchCommand>(), .. kept.Select(s => s.Command())];
            commands.ForEach(preparing.BatchCommands.Add);
            await preparing.PrepareAsync(ct).ConfigureAwait(false);
            commands.ForEach(batch.BatchCommands.Add);
        }
        await using var reader = await batch.ExecuteReaderAsync(ct).ConfigureAwait(false);
        foreach (var statement in planned)
        {
            await ReadAsync(statement).ConfigureAwait(false);
        }
        if (kept.Count > 0 && choosesMode)
        {
            await reader.NextResultAsync(ct).ConfigureAwait(false);
        }
        foreach (var statement in kept)
        {
            await ReadAsync(statement).ConfigureAwait(false);
        }

        async Task ReadAsync(Statement statement)
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                statement.Read(reader);
            }
            await reader.NextResultAsync(ct).ConfigureAwait(false);
        }
    }

    private abstract class Statement(string sql, NpgsqlParameter[] parameters, bool lookup)
    {
        private NpgsqlParameter[] _parameters = parameters;

        public string Sql => sql;

        public bool Lookup => lookup;

        public NpgsqlBatchCommand Command()
        {
            var command = new NpgsqlBatchCommand(sql);
            command.Parameters.AddRange(_parameters);
            return command;
        }

        public abstract void Read(NpgsqlDataReader reader);

        /// <summary>Forgets what was read, for another run. (A parameter belongs to one command.)</summary>
        public virtual void StartOver() => _parameters = [.. _parameters.Select(p => p.Clone())];

        public abstract void Complete();

        public abstract void Fail(Exception exception);
    }

    private sealed class Statement<T>(string sql, Func<NpgsqlDataReader, T> map, NpgsqlParameter[] parameters, bool lookup) : Statement(sql, parameters, lookup)
    {
        private readonly List<T> _rows = [];
        private readonly TaskCompletionSource<IReadOnlyList<T>> _answer = new();

        public Task<IReadOnlyList<T>> Answer => _answer.Task;

        public override void Read(NpgsqlDataReader reader) => _rows.Add(map(reader));

        public override void StartOver()
        {
            base.StartOver();
            _rows.Clear();
        }

        public override void Complete() => _answer.SetResult(_rows);

        public override void Fail(Exception exception) => _answer.SetException(exception);
    }
}
