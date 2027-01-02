using System.Globalization;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Aronia.Json;
using Aronia.Problems;
using Aronia.Query;
using Aronia.Storage;

namespace Aronia.Sqlite;

/// <summary>
/// Query API reads. Each runs in one snapshot on its own connection, so a writer neither waits for it nor is seen halfway
/// by it. A preview stack is read through temporary tables and views of the connection (<see cref="PreviewStack"/>).
/// </summary>
/// <param name="begin">Begins a session, inside the one the caller is in.</param>
/// <param name="timeLimit">How long a read may take (<see cref="QueryOptions.StatementTimeout"/>); null for no limit.</param>
internal sealed partial class SqliteQueryStore(SqliteConnections connections, Func<CancellationToken, ValueTask<IStorageSession>> begin, TimeSpan? timeLimit) : IQueryStore
{
    private ValueTask<T> ReadAsync<T>(ReadSource source, Func<SqliteDb, T> read, CancellationToken ct) => source is not StackSource stack ? ReadAsync(read, ct)
        : ReadAsync(db =>
        {
            PreviewStack.Open(db, stack);
            var result = read(db);
            // A read that fails closes the connection, and the tables with it.
            if (!PreviewStack.Keeps(stack))
            {
                PreviewStack.Close(db);
            }
            return result;
        }, ct);

    private ValueTask<T> ReadAsync<T>(Func<SqliteDb, T> read, CancellationToken ct) => ReadAsync(read, timeLimit, ct);

    /// <summary>A read for a worker, which may take as long as it needs.</summary>
    private ValueTask<T> ReadUnlimitedAsync<T>(Func<SqliteDb, T> read, CancellationToken ct) => ReadAsync(read, null, ct);

    private async ValueTask<T> ReadAsync<T>(Func<SqliteDb, T> read, TimeSpan? limit, CancellationToken ct)
    {
        var db = await connections.RentAsync(ct).ConfigureAwait(false);
        var done = false;
        try
        {
            db.Execute("BEGIN");
            T result;
            try
            {
                using (db.Limit(limit, ct))
                {
                    result = read(db);
                }
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode == SQLitePCL.raw.SQLITE_INTERRUPT)
            {
                throw Fail.Unavailable(UnavailableReason.QueryTimeout, "The query took longer than the Query API allows.",
                    "Narrow it: a smaller limit, a more selective where, fewer expansions, or a less common search word.");
            }
            db.Execute("COMMIT");
            done = true;
            return result;
        }
        finally
        {
            // Closing the connection ends the transaction of a read that failed or was stopped, and a stack's tables with it.
            connections.Return(db, broken: !done);
        }
    }

    public static DocumentHit MapHit(SqliteDataReader r) =>
        r.IsDBNull(5)
            ? new(r.GetGuid(0), r.GetText(1), r.GetString(2), r.GetString(3), r.GetString(4))
            : new(r.GetGuid(0), r.GetText(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetUtf8(5));

    private static SqliteParameter Seen(IReadOnlyCollection<string>? visibility) => visibility is null ? Sql.NullTextArray() : Sql.TextArray(visibility);

    public ValueTask<RouteMatch?> FindRouteAsync(string siteId, string locale, string path, DateTimeOffset now, CancellationToken ct, bool together = false) =>
        ReadAsync(db => FindRoute(db, siteId, locale, path, now), ct);

    public ValueTask<IReadOnlyList<RouteMatch?>> FindRoutesAsync(string siteId, IReadOnlyList<(string Locale, string Path)> paths, DateTimeOffset now, CancellationToken ct) =>
        ReadAsync<IReadOnlyList<RouteMatch?>>(db => [.. paths.Select(p => FindRoute(db, siteId, p.Locale, p.Path, now))], ct);

    private static RouteMatch? FindRoute(SqliteDb db, string siteId, string locale, string path, DateTimeOffset now)
    {
        var prefixes = Aronia.Content.RoutePaths.Prefixes(path);
        foreach (var kind in new[] { RouteRow.Canonical, RouteRow.Fallback })
        {
            var routes = db.List(SqliteContentStore.HoldersSql + " ORDER BY entry_id LIMIT 1", SqliteContentStore.MapRoute, Sql.Text(siteId), Sql.Text(locale), Sql.Text(path),
                Sql.Text(kind), Sql.TextArray(prefixes));
            if (routes.Count > 0)
            {
                return new RouteMatch(routes[0], null, null);
            }
        }
        return db.List(RedirectSql, r => new RouteMatch(SqliteContentStore.MapRoute(r), r.GetText(15), r.GetText(16)),
            Sql.Text(siteId), Sql.Text(locale), Sql.Text(path), Sql.Time(now), Sql.TextArray(prefixes)).FirstOrDefault();
    }

    public ValueTask<IReadOnlyList<RouteMatch>> FindRedirectsAsync(string siteId, IReadOnlyList<string> locales, string path, DateTimeOffset now, CancellationToken ct) =>
        ReadAsync<IReadOnlyList<RouteMatch>>(db => FindRedirects(db, siteId, locales, path, now), ct);

    public ValueTask<IReadOnlyList<IReadOnlyList<RouteMatch>>> FindRedirectsAsync(string siteId, IReadOnlyList<(IReadOnlyList<string> Locales, string Path)> paths, DateTimeOffset now,
        CancellationToken ct) =>
        ReadAsync<IReadOnlyList<IReadOnlyList<RouteMatch>>>(db => [.. paths.Select(p => FindRedirects(db, siteId, p.Locales, p.Path, now))], ct);

    private static List<RouteMatch> FindRedirects(SqliteDb db, string siteId, IReadOnlyList<string> locales, string path, DateTimeOffset now) =>
        db.List(RedirectsSql, r => new RouteMatch(SqliteContentStore.MapRoute(r), r.GetText(15), r.GetText(16)),
            Sql.Text(siteId), Sql.TextArray([.. locales]), Sql.Text(path), Sql.Time(now), Sql.TextArray(Aronia.Content.RoutePaths.Prefixes(path)));

    /// <summary><see cref="RedirectSql"/> over several locales ($2), every candidate, the locales in the order given.</summary>
    internal const string RedirectsSql = """
        SELECT u.* FROM (
            SELECT r.site_id, r.locale, r.path, r.entry_id, r.kind, r.created_at, r.anchor_key, r.anchor_entry_id, NULL AS parent, r.status, r.location, r.source_entry_id,
                   r.expires_at, r.id, r.anchor_route_id, NULL AS rest, NULL AS target
            FROM routes r
            WHERE r.site_id = $1 AND r.locale IN (SELECT value FROM json_each($2)) AND r.path = $3 AND r.kind = 'redirect' AND (r.expires_at IS NULL OR r.expires_at > $4)
            UNION ALL
            SELECT site_id, locale, path, entry_id, kind, created_at, anchor_key, anchor_entry_id, NULL, status, location, source_entry_id,
                   expires_at, id, anchor_route_id, rest, target
            FROM (
                SELECT r.*, CASE WHEN r.path = '/' THEN substr($3, 2) ELSE substr($3, length(r.path) + 2) END AS rest,
                       a.path AS target, coalesce(a.path, r.location) AS goes_to
                FROM routes r LEFT JOIN routes a ON a.id = r.anchor_route_id
                WHERE r.site_id = $1 AND r.locale IN (SELECT value FROM json_each($2)) AND r.kind = 'prefixRedirect' AND r.path IN (SELECT value FROM json_each($5)) AND (r.expires_at IS NULL OR r.expires_at > $4)
            ) p
            WHERE NOT (goes_to IS NOT NULL
                       AND substr(goes_to, 1, CASE WHEN p.path = '/' THEN 1 ELSE length(p.path) + 1 END) = CASE WHEN p.path = '/' THEN '/' ELSE p.path || '/' END
                       AND ($3 = goes_to OR substr($3, 1, length(goes_to) + 1) = goes_to || '/'))
        ) u
        ORDER BY (SELECT CAST(j.key AS integer) FROM json_each($2) j WHERE j.value = u.locale), u.kind DESC, u.path DESC, u.source_entry_id NULLS LAST
        """;

    /// <summary>The redirects at a path, then the longest prefix redirect above it, by the rules of the Postgres statement.</summary>
    internal const string RedirectSql = """
        SELECT r.site_id, r.locale, r.path, r.entry_id, r.kind, r.created_at, r.anchor_key, r.anchor_entry_id, NULL, r.status, r.location, r.source_entry_id,
               r.expires_at, r.id, r.anchor_route_id, NULL, NULL
        FROM routes r
        WHERE r.site_id = $1 AND r.locale = $2 AND r.path = $3 AND r.kind = 'redirect' AND (r.expires_at IS NULL OR r.expires_at > $4)
        UNION ALL
        SELECT site_id, locale, path, entry_id, kind, created_at, anchor_key, anchor_entry_id, NULL, status, location, source_entry_id,
               expires_at, id, anchor_route_id, rest, target
        FROM (
            SELECT r.*, CASE WHEN r.path = '/' THEN substr($3, 2) ELSE substr($3, length(r.path) + 2) END AS rest,
                   a.path AS target, coalesce(a.path, r.location) AS goes_to
            FROM routes r LEFT JOIN routes a ON a.id = r.anchor_route_id
            WHERE r.site_id = $1 AND r.locale = $2 AND r.kind = 'prefixRedirect' AND r.path IN (SELECT value FROM json_each($5)) AND (r.expires_at IS NULL OR r.expires_at > $4)
        ) p
        WHERE NOT (goes_to IS NOT NULL
                   AND substr(goes_to, 1, CASE WHEN p.path = '/' THEN 1 ELSE length(p.path) + 1 END) = CASE WHEN p.path = '/' THEN '/' ELSE p.path || '/' END
                   AND ($3 = goes_to OR substr($3, 1, length(goes_to) + 1) = goes_to || '/'))
        ORDER BY 5 DESC, 3 DESC, 12 NULLS LAST
        LIMIT 1
        """;

    public ValueTask<IReadOnlyList<Guid>> FindStackOverlapAsync(StackSource stack, string siteId, IReadOnlyCollection<string> mountSettings, CancellationToken ct) =>
        stack.Layers.Count < 2 ? ValueTask.FromResult<IReadOnlyList<Guid>>([])
            : ReadAsync<IReadOnlyList<Guid>>(stack, db => db.List(StackOverlapSql(stack.Layers.Contains(StackSource.SharedLayer)), r => r.GetGuid(0), Sql.Text(siteId), Sql.TextArray(mountSettings)), ct);

    /// <summary>
    /// Entries that more than one layer changes, by their drafts and recorded changes (a layer that drafts an entry's
    /// invariant part alone has no document of it while the variants are in another); pages whose parent (as their highest
    /// layer has it) has a canonical route in another; pages another layer derives a route for, from a page it moves above the
    /// published place; mounted pages with a route in one layer under a mount that another moves; and, first, drafted settings
    /// that say where a mount is. What the changesets change is looked up in the shared drafts by entry. The <c>+</c> before a document's site
    /// keeps it a filter: as a key, SQLite would index every layer's documents for each read.
    /// </summary>
    internal static string StackOverlapSql(bool shared) =>
        $"""
        SELECT f.entry_id FROM (
        SELECT o.entry_id FROM (
            SELECT entry_id, count(*) AS layers FROM (
                SELECT d.entry_id, l.n FROM temp.stack_layers l CROSS JOIN drafts d ON d.changeset_id = l.id
                UNION
                SELECT c.entry_id, l.n FROM temp.stack_layers l CROSS JOIN changesets s ON s.id = l.id CROSS JOIN changes c ON c.changeset_id = s.id
                WHERE s.state NOT IN ('published', 'abandoned')
            ) GROUP BY entry_id
        ) o CROSS JOIN entries e ON e.id = o.entry_id
        WHERE (e.site_id = $1 OR e.site_id IS NULL)
            AND (o.layers > 1 {(shared ? "OR EXISTS (SELECT 1 FROM drafts d WHERE d.entry_id = o.entry_id AND d.changeset_id IS NULL)" : "")})
        UNION
        SELECT t.entry_id FROM (
            SELECT dd.entry_id, dd.site_id, dd.type, l.n, dd.head -> 'sys' ->> 'parent' AS parent,
                   row_number() OVER (PARTITION BY dd.site_id, dd.entry_id, dd.locale ORDER BY l.n DESC) AS rank
            FROM temp.stack_layers l CROSS JOIN draft_documents dd ON dd.layer_id = l.id
            WHERE +dd.site_id = $1
        ) t
        WHERE t.rank = 1 AND (t.type IN (SELECT value FROM json_each($2)) OR EXISTS (
            SELECT 1 FROM draft_routes r JOIN temp.stack_layers other ON other.id = r.layer_id
            WHERE r.entry_id = t.parent AND r.site_id = t.site_id AND r.kind = 'canonical' AND other.n <> t.n)
          OR EXISTS (
            SELECT 1 FROM draft_routes r JOIN temp.stack_layers other ON other.id = r.layer_id
            WHERE r.entry_id = t.entry_id AND r.site_id = t.site_id AND r.kind = 'canonical' AND r.derived_from IS NOT NULL AND r.anchor_key IS NULL AND other.n <> t.n))
        UNION
        SELECT r.entry_id FROM temp.stack_layers l CROSS JOIN draft_routes r ON r.layer_id = l.id
        WHERE r.site_id = $1 AND r.kind = 'canonical' AND r.anchor_key LIKE 'mount:%' AND r.derived_from IS NULL AND EXISTS (
            SELECT 1 FROM temp.stack_layers other CROSS JOIN draft_routes m ON m.layer_id = other.id
            WHERE m.site_id = r.site_id AND m.locale = r.locale AND m.kind = 'mount' AND m.anchor_key = r.anchor_key AND other.n <> l.n)
        ) f ORDER BY EXISTS (SELECT 1 FROM entries e WHERE e.id = f.entry_id AND e.type IN (SELECT value FROM json_each($2))) DESC, f.entry_id
        """;

    public ValueTask<IReadOnlyList<Guid>> FindDraftRouteHoldersAsync(StackSource stack, string siteId, string locale, string path, CancellationToken ct) =>
        ReadAsync<IReadOnlyList<Guid>>(stack, db => stack.Overlay?.Stored is not null
            ? db.List("SELECT o.entry_id FROM temp.stack_overlay_routes o WHERE o.site_id = $1 AND o.locale = $2 AND o.path = $3 ORDER BY 1",
                r => r.GetGuid(0), Sql.Text(siteId), Sql.Text(locale), Sql.Text(path))
            : db.List(
            """
            SELECT r.entry_id FROM temp.stack_layers l CROSS JOIN draft_routes r ON r.layer_id = l.id
            WHERE r.site_id = $1 AND r.locale = $2 AND r.path = $3 AND r.kind = 'canonical' ORDER BY l.n DESC, r.entry_id
            """, r => r.GetGuid(0), Sql.Text(siteId), Sql.Text(locale), Sql.Text(path)), ct);

    /// <summary>The parent the stack's highest document of an entry (<c>$1</c>) in a site (<c>$2</c>) names, if a layer has one.</summary>
    internal const string StackParentSql = """
        SELECT dd.head -> 'sys' ->> 'parent' FROM draft_documents dd JOIN temp.stack_layers l ON l.id = dd.layer_id
        WHERE dd.entry_id = $1 AND dd.site_id = $2 AND NOT dd.tombstone ORDER BY l.n DESC LIMIT 1
        """;

    /// <summary>The pages the stack's layers draft under a page (<c>$1</c>) of a site (<c>$2</c>), whichever layer does.</summary>
    internal const string StackDraftedChildrenSql = """
        SELECT DISTINCT dd.entry_id FROM draft_documents dd
        WHERE dd.head -> 'sys' ->> 'parent' = $1 AND +dd.site_id = $2 AND NOT dd.tombstone AND EXISTS (SELECT 1 FROM temp.stack_layers l WHERE l.id = dd.layer_id)
        """;

    private static StackPageRow StackPlace(SqliteDb db, string siteId, Guid id)
    {
        var drafted = db.List(StackParentSql, r => r.GetUuid(0), Sql.Uuid(id), Sql.Text(siteId));
        return drafted.Count > 0 ? new(id, drafted[0], true)
            : new(id, db.List("SELECT parent_id FROM placements WHERE entry_id = $1 AND site_id = $2", r => r.GetUuid(0), Sql.Uuid(id), Sql.Text(siteId)).FirstOrDefault(), false);
    }

    /// <summary><see cref="StackPlace"/> for a group of pages, in one statement.</summary>
    private static Dictionary<Guid, StackPageRow> StackPlaces(SqliteDb db, string siteId, IReadOnlyCollection<Guid> ids)
    {
        var rows = db.List(
            """
            SELECT e.value,
                   EXISTS (SELECT 1 FROM draft_documents dd JOIN temp.stack_layers l ON l.id = dd.layer_id
                           WHERE dd.entry_id = e.value AND dd.site_id = $2 AND NOT dd.tombstone),
                   (SELECT dd.head -> 'sys' ->> 'parent' FROM draft_documents dd JOIN temp.stack_layers l ON l.id = dd.layer_id
                    WHERE dd.entry_id = e.value AND dd.site_id = $2 AND NOT dd.tombstone ORDER BY l.n DESC LIMIT 1),
                   (SELECT p.parent_id FROM placements p WHERE p.entry_id = e.value AND p.site_id = $2)
            FROM json_each($1) e
            """, r => (Id: r.GetGuid(0), Drafted: r.GetBoolean(1), DraftedParent: r.GetUuid(2), PlacementParent: r.GetUuid(3)),
            Sql.UuidArray(ids), Sql.Text(siteId));
        return rows.ToDictionary(r => r.Id, r => new StackPageRow(r.Id, r.Drafted ? r.DraftedParent : r.PlacementParent, r.Drafted));
    }

    public ValueTask<IReadOnlyList<StackPageRow>> GetStackAncestorsAsync(StackSource stack, string siteId, IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        ids.Count == 0 ? ValueTask.FromResult<IReadOnlyList<StackPageRow>>([]) : ReadAsync<IReadOnlyList<StackPageRow>>(stack, db =>
        {
            // A page found before isn't followed again, which also ends a cycle of moves in the stack's layers.
            var found = new Dictionary<Guid, StackPageRow>();
            foreach (var start in ids)
            {
                for (Guid? id = start; id is { } page && !found.ContainsKey(page); id = found[page].ParentId)
                {
                    found[page] = StackPlace(db, siteId, page);
                }
            }
            return [.. found.Values];
        }, ct);

    public ValueTask<IReadOnlyList<StackPageRow>> GetStackChildrenAsync(StackSource stack, string siteId, IReadOnlyCollection<Guid> parents, CancellationToken ct) =>
        parents.Count == 0 ? ValueTask.FromResult<IReadOnlyList<StackPageRow>>([]) : ReadAsync<IReadOnlyList<StackPageRow>>(stack, db =>
        {
            var ordered = parents.Distinct().ToList();
            var parentIds = Sql.UuidArray(ordered);
            var drafted = db.List(
                """
                SELECT j.key, dd.entry_id
                FROM json_each($1) j
                CROSS JOIN draft_documents dd ON dd.head -> 'sys' ->> 'parent' = j.value
                WHERE +dd.site_id = $2 AND NOT dd.tombstone AND EXISTS (SELECT 1 FROM temp.stack_layers l WHERE l.id = dd.layer_id)
                GROUP BY j.key, j.value, dd.entry_id
                ORDER BY j.key, min(dd.rowid)
                """, r => (Parent: (int)r.GetInt64(0), Entry: r.GetGuid(1)), parentIds, Sql.Text(siteId));
            var placed = db.List(
                """
                SELECT j.key, p.entry_id
                FROM json_each($1) j
                CROSS JOIN placements p ON p.site_id = $2 AND p.parent_id = j.value
                ORDER BY j.key, p.sort_key, p.entry_id
                """, r => (Parent: (int)r.GetInt64(0), Entry: r.GetGuid(1)), parentIds, Sql.Text(siteId));
            var candidates = drafted.Select(c => c.Entry).Concat(placed.Select(c => c.Entry)).Distinct().ToList();
            var places = candidates.Count == 0 ? new Dictionary<Guid, StackPageRow>() : StackPlaces(db, siteId, candidates);
            var buckets = new List<StackPageRow>[ordered.Count];
            for (var i = 0; i < buckets.Length; i++)
            {
                buckets[i] = [];
            }
            foreach (var (parent, entry) in drafted)
            {
                var row = places[entry];
                if (row.Drafted && row.ParentId == ordered[parent])
                {
                    buckets[parent].Add(row);
                }
            }
            foreach (var (parent, entry) in placed)
            {
                var row = places[entry];
                if (!row.Drafted)
                {
                    buckets[parent].Add(row);
                }
            }
            return [.. buckets.SelectMany(bucket => bucket)];
        }, ct);

    private static RouteRow MapRouteWithVisibility(SqliteDataReader r) => RouteSql.Map(r) with { Visibility = r.GetString(10) };

    /// <summary>The canonical routes of a group of entries in a site, with the visibility of each route's document.</summary>
    private static List<RouteRow> CanonicalRoutes(SqliteDb db, ReadSource source, string siteId, IReadOnlyCollection<Guid> ids) =>
        source is StackSource
            ? db.List(
                $"""
                SELECT r.site_id, r.locale, r.path, r.entry_id, r.created_at, r.anchor_key, r.anchor_entry_id, r.anchor_path, r.id, r.anchor_route_id, d.visibility
                FROM stack_routes r
                JOIN {PreviewStack.Documents(source)} d ON d.entry_id = r.entry_id AND d.site_id = r.site_id AND d.locale = r.locale
                WHERE r.entry_id IN (SELECT value FROM json_each($1)) AND +r.site_id = $2
                ORDER BY r.entry_id, r.locale
                """, MapRouteWithVisibility, Sql.UuidArray(ids.Distinct()), Sql.Text(siteId))
            : db.List(
                $"""
                SELECT r.site_id, r.locale, {RouteSql.FullPath}, r.entry_id, r.created_at, coalesce(r.anchor_key, a.anchor_key), coalesce(r.anchor_entry_id, a.anchor_entry_id),
                       a.path, r.id, r.anchor_route_id, d.visibility
                FROM routes r LEFT JOIN routes a ON a.id = r.anchor_route_id
                JOIN {PreviewStack.Documents(source)} d ON d.entry_id = r.entry_id AND d.site_id = r.site_id AND d.locale = r.locale
                WHERE r.kind = 'canonical' AND r.entry_id IN (SELECT value FROM json_each($1)) AND r.site_id = $2
                ORDER BY r.entry_id, r.locale
                """, MapRouteWithVisibility, Sql.UuidArray(ids.Distinct()), Sql.Text(siteId));

    public ValueTask<IReadOnlyList<RouteRow>> GetCanonicalRoutesAsync(ReadSource source, string siteId, IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        ids.Count == 0 ? ValueTask.FromResult<IReadOnlyList<RouteRow>>([]) : ReadAsync<IReadOnlyList<RouteRow>>(source, db => CanonicalRoutes(db, source, siteId, ids), ct);

    public ValueTask<IReadOnlyList<RouteRow>> GetRoutesAsync(ReadSource source, string siteId, IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        ids.Count == 0 ? ValueTask.FromResult<IReadOnlyList<RouteRow>>([]) : ReadAsync<IReadOnlyList<RouteRow>>(source, db =>
        {
            var canonical = CanonicalRoutes(db, source, siteId, ids);
            var fallback = db.List(
                $"""
                SELECT fr.site_id, fr.locale, CASE WHEN fa.id IS NULL THEN fr.path WHEN fa.path = '/' THEN '/' || fr.path ELSE fa.path || '/' || fr.path END, fr.entry_id, fr.created_at,
                       coalesce(fr.anchor_key, fa.anchor_key), coalesce(fr.anchor_entry_id, fa.anchor_entry_id), fa.path, fr.id, fr.anchor_route_id
                FROM routes fr LEFT JOIN routes fa ON fa.id = fr.anchor_route_id
                WHERE fr.kind = 'fallback' AND fr.site_id = $1 AND fr.entry_id IN (SELECT value FROM json_each($2))
                ORDER BY fr.entry_id, fr.locale
                """,
                r => new RouteRow(r.GetString(0), r.GetString(1), r.GetString(2), r.GetGuid(3), RouteRow.Fallback, r.GetTimeOrNull(4) ?? DateTimeOffset.MinValue)
                {
                    AnchorKey = r.GetText(5), AnchorEntryId = r.GetUuid(6), AnchorPath = r.GetText(7), Id = r.GetUuid(8), AnchorRouteId = r.GetUuid(9),
                }, Sql.Text(siteId), Sql.UuidArray(ids));
            return [.. canonical, .. fallback];
        }, ct);

    public ValueTask<IReadOnlyList<BreadcrumbRow>> GetBreadcrumbsAsync(ReadSource source, string siteId, IReadOnlyList<string> locales, Guid entryId, bool includeSelf,
        bool hostUrls, CancellationToken ct) =>
        ReadAsync(source, db => source is StackSource ? StackBreadcrumbs(db, source, siteId, locales, entryId, includeSelf, hostUrls)
            : PublishedBreadcrumbs(db, siteId, locales, entryId, includeSelf, hostUrls), ct);

    /// <summary>How far up a trail goes.</summary>
    private const int MaxAncestors = 64;

    private static IReadOnlyList<BreadcrumbRow> PublishedBreadcrumbs(SqliteDb db, string siteId, IReadOnlyList<string> locales, Guid entryId, bool includeSelf, bool hostUrls) =>
        db.List(
            $"""
            WITH RECURSIVE up(id, depth) AS (
                SELECT {(includeSelf ? "$1, 0" : "p.parent_id, 0 FROM placements p WHERE p.entry_id = $1")}
                UNION ALL
                SELECT p.parent_id, up.depth + 1 FROM up CROSS JOIN placements p ON p.entry_id = up.id WHERE up.depth < {MaxAncestors}
            )
            SELECT up.id, d.type, d.head -> 'sys' ->> 'title', d.visibility, d.locale, {RouteSql.FullPath}, {(hostUrls ? PublishedJoins.FallbackPath : "NULL")}
            FROM up
            {PublishedJoins.Document("up.id", "$3", "pd.site_id = $2")}
            {PublishedJoins.Canonical}
            {(hostUrls ? PublishedJoins.Fallback("$4") : "")}
            WHERE d.locale IS NOT NULL ORDER BY up.depth DESC
            """,
            r =>
            {
                var (own, fallback) = (r.GetText(5), r.GetText(6));
                return new BreadcrumbRow(r.GetGuid(0), r.GetString(1), r.GetText(2), fallback ?? own)
                {
                    Visibility = r.GetString(3), UrlLocale = fallback is not null ? locales[0] : own is null ? null : r.GetString(4),
                };
            }, [Sql.Uuid(entryId), Sql.Text(siteId), Sql.TextArray(locales), .. hostUrls ? (SqliteParameter[])[Sql.Text(locales[0])] : []]);

    private static List<BreadcrumbRow> StackBreadcrumbs(SqliteDb db, ReadSource source, string siteId, IReadOnlyList<string> locales, Guid entryId, bool includeSelf, bool hostUrls)
    {
        Guid? Parent(Guid id) => PreviewStack.DocumentParent(db, siteId, id) is (true, var drafted) ? drafted
            : db.List("SELECT parent_id FROM placements WHERE entry_id = $1", r => r.GetUuid(0), Sql.Uuid(id)).FirstOrDefault();
        var trail = new List<BreadcrumbRow>();
        // A stack's layers can make a cycle of moves, each accepted on its own: every page once.
        var seen = new HashSet<Guid> { entryId };
        var depth = 0;
        for (var id = includeSelf ? entryId : Parent(entryId); id is { } page && depth <= MaxAncestors && (depth == 0 || !seen.Contains(page)); id = Parent(page), depth++)
        {
            seen.Add(page);
            var rows = db.List(
                $"""
                SELECT d.type, d.head -> 'sys' ->> 'title', d.visibility, d.locale FROM {PreviewStack.Documents(source)} d JOIN json_each($3) chain ON chain.value = d.locale
                WHERE d.entry_id = $1 AND d.site_id = $2 ORDER BY chain.key LIMIT 1
                """, r => (Type: r.GetString(0), Title: r.GetText(1), Visibility: r.GetString(2), Locale: r.GetString(3)),
                Sql.Uuid(page), Sql.Text(siteId), Sql.TextArray(locales));
            if (rows.Count > 0)
            {
                var docLocale = rows[0].Locale;
                var own = RouteSql.Of(db, source, page, siteId, docLocale).FirstOrDefault();
                var url = own?.Path;
                var urlLocale = own is null ? null : docLocale;
                if (hostUrls && docLocale != locales[0] && RouteSql.Serving(db, source, page, siteId, locales[0], docLocale) is { } fallback)
                {
                    url = fallback.Path;
                    urlLocale = locales[0];
                }
                trail.Add(new BreadcrumbRow(page, rows[0].Type, rows[0].Title, url) { Visibility = rows[0].Visibility, UrlLocale = urlLocale });
            }
        }
        trail.Reverse();
        return trail;
    }

    public ValueTask<IReadOnlyList<ReferencedRow>> GetReferencedAsync(ReadSource source, string siteId, IReadOnlyList<string> locales, IReadOnlyCollection<Guid> ids,
        IReadOnlyCollection<Guid>? whole, ReadLocaleUrls? urls, CancellationToken ct, DocumentFieldCut? fields = null) =>
        ids.Count == 0 ? ValueTask.FromResult<IReadOnlyList<ReferencedRow>>([]) : ReadAsync(source, db => Referenced.Read(db, source, siteId, locales, ids, whole, urls, fields), ct);

    public ValueTask<bool> ShowsAssetFileAsync(ReadSource source, string siteId, Guid assetId, string sha256, CancellationToken ct) =>
        ReadAsync(source, db => db.List(
            $"""
            SELECT 1 FROM {PreviewStack.Documents(source)} d
            WHERE d.entry_id = $1 AND (d.site_id = $2 OR d.site_id IS NULL) AND d.head ->> '$.fields.blob.sha256' = $3
            LIMIT 1
            """, r => r.GetInt32(0), Sql.Uuid(assetId), Sql.Text(siteId), Sql.Text(sha256)).Count > 0, ct);

    public ValueTask<IReadOnlyList<LocaleUrlRow>> GetUrlsInLocaleAsync(ReadSource source, string siteId, IReadOnlyCollection<Guid> ids, ReadLocaleUrls urls, CancellationToken ct) =>
        ids.Count == 0 ? ValueTask.FromResult<IReadOnlyList<LocaleUrlRow>>([])
            : ReadAsync(source, db => Referenced.InLocale(db, source, ids, siteId, urls), ct);

    public ValueTask<IReadOnlyList<DocumentHit>> GetDocumentsInLocalesAsync(ReadSource source, string siteId, IReadOnlyCollection<Guid> ids, IReadOnlyList<string> locales,
        CancellationToken ct, DocumentFieldCut? fields = null) =>
        ids.Count == 0 || locales.Count == 0 ? ValueTask.FromResult<IReadOnlyList<DocumentHit>>([])
            : ReadAsync<IReadOnlyList<DocumentHit>>(source, db =>
            {
                var parameters = new List<SqliteParameter> { Sql.UuidArray(ids.Distinct()), Sql.TextArray(locales), Sql.Text(siteId) };
                string Next(SqliteParameter p)
                {
                    parameters.Add(p);
                    return Sql.ParameterName(parameters.Count);
                }
                var document = DocumentCutSql.Expression("d", "d.type", fields, Next);
                return db.List(
                    $"""
                    SELECT d.entry_id, d.site_id, d.locale, d.type, d.visibility, {document}
                    FROM {PreviewStack.Documents(source)} d
                    WHERE d.entry_id IN (SELECT value FROM json_each($1)) AND d.locale IN (SELECT value FROM json_each($2)) AND (d.site_id = $3 OR d.site_id IS NULL)
                    ORDER BY (SELECT CAST(j.key AS INTEGER) FROM json_each($1) j WHERE j.value = d.entry_id)
                    """, MapHit, parameters.ToArray());
            }, ct);

    public ValueTask<IReadOnlyList<Guid>> GetEntriesBelowAnchorsAsync(string siteId, IReadOnlyCollection<Guid> anchorIds, Guid? after, int limit, CancellationToken ct) =>
        anchorIds.Count == 0 || limit <= 0 ? ValueTask.FromResult<IReadOnlyList<Guid>>([]) : ReadAsync<IReadOnlyList<Guid>>(db => db.List(
            """
            SELECT DISTINCT entry_id FROM routes WHERE anchor_route_id IN (SELECT value FROM json_each($1)) AND kind = 'canonical' AND site_id = $2 AND entry_id > coalesce($3, '')
            ORDER BY entry_id LIMIT $4
            """, r => r.GetGuid(0), Sql.UuidArray(anchorIds), Sql.Text(siteId), Sql.Uuid(after), Sql.Int(limit)), ct);

    public ValueTask<IReadOnlyDictionary<Guid, FeedState>> GetFeedStatesAsync(ReadSource source, string siteId, IReadOnlyCollection<Guid> ids, IReadOnlyList<string> locales,
        CancellationToken ct) =>
        ReadAsync<IReadOnlyDictionary<Guid, FeedState>>(source, db =>
        {
            var rows = db.List(
                $"""
                SELECT e.id, e.type, e.site_id, e.effective_visibility,
                       EXISTS (SELECT 1 FROM parts p WHERE p.entry_id = e.id),
                       (SELECT json_group_array(p.locale) FROM parts p WHERE p.entry_id = e.id AND p.first_published_at IS NOT NULL),
                       d.locale, d.visibility
                FROM entries e
                LEFT JOIN {PreviewStack.Documents(source)} d ON d.entry_id = e.id AND d.locale IN (SELECT value FROM json_each($2)) AND (d.site_id = $3 OR d.site_id IS NULL)
                WHERE e.id IN (SELECT value FROM json_each($1))
                ORDER BY (SELECT CAST(j.key AS INTEGER) FROM json_each($1) j WHERE j.value = e.id)
                """, r => (Id: r.GetGuid(0), Type: r.GetString(1), Site: r.GetText(2), Last: r.GetString(3), HasParts: r.GetBoolean(4),
                    Published: r.GetString(5), Locale: r.GetText(6), Visibility: r.GetText(7)),
                Sql.UuidArray(ids.Distinct()), Sql.TextArray(locales), Sql.Text(siteId));
            return rows.GroupBy(r => r.Id).ToDictionary(g => g.Key, g =>
            {
                var first = g.First();
                return new FeedState(g.Key, first.Type, first.Site,
                    g.Where(r => r.Locale is not null).GroupBy(r => r.Locale!, StringComparer.Ordinal)
                        .ToDictionary(l => l.Key, l => l.First().Visibility ?? "public", StringComparer.Ordinal),
                    first.HasParts ? StoredJson.Parse(first.Published)!.AsArray().Select(v => (string)v!).ToHashSet(StringComparer.Ordinal) : null,
                    first.Last);
            });
        }, ct);

    public ValueTask<DocumentHit?> GetSingletonAsync(ReadSource source, string siteId, string type, string key, IReadOnlyList<string> chain, CancellationToken ct,
        DocumentFieldCut? fields = null) =>
        ReadAsync(source, db =>
        {
            var parameters = new List<SqliteParameter> { Sql.Text(siteId), Sql.Text(type), Sql.Text(key), Sql.TextArray(chain) };
            string Next(SqliteParameter p)
            {
                parameters.Add(p);
                return Sql.ParameterName(parameters.Count);
            }
            var document = DocumentCutSql.Expression("d", "d.type", fields, Next);
            return db.List(
                $"""
                SELECT d.entry_id, d.site_id, d.locale, d.type, d.visibility, {document}
                FROM {PreviewStack.Documents(source)} d JOIN json_each($4) chain ON chain.value = d.locale
                WHERE d.entry_id = (SELECT id FROM entries WHERE type = $2 AND site_id = $1 AND singleton_key = $3) AND d.site_id = $1
                  AND ({(source is StackSource ? "d.priority > 0 OR " : "")}EXISTS (SELECT 1 FROM entries e WHERE e.id = d.entry_id AND e.lifecycle = 'active'))
                ORDER BY chain.key LIMIT 1
                """, MapHit, parameters.ToArray()).FirstOrDefault();
        }, ct);

    public ValueTask<IReadOnlyList<ValueCountRow>> CountValuesAsync(ValueCountQuery query, CancellationToken ct) =>
        ReadAsync<IReadOnlyList<ValueCountRow>>(query.Documents.Source, db =>
        {
            var (sql, parameters) = QuerySql.CompileCounts(db, query);
            return db.List(sql, r => new ValueCountRow(r.GetString(0), r.GetInt64(1)), parameters);
        }, ct);

    public ValueTask<DocumentPage> QueryDocumentsAsync(DocumentQuery query, CancellationToken ct) =>
        ReadAsync(query.Source, db =>
        {
            DocumentHit Map(SqliteDataReader r)
            {
                var values = new string?[query.Sort.Count];
                for (var i = 0; i < values.Length; i++)
                {
                    values[i] = r.GetText(6 + i);
                }
                return MapHit(r) with { SortValues = values };
            }
            // The two shapes of a page (DocumentQuery.RangeTypes): merged from index ranges, or one statement over all matches.
            if (query.RangeTypes is { } types && QuerySql.Merges(query))
            {
                var merged = QuerySql.ReadRanges(db, query, types, Map);
                if (!query.Count)
                {
                    return new DocumentPage(merged, null);
                }
                var (counted, values) = QuerySql.CompileCount(db, query);
                return new DocumentPage(merged, db.List(counted, r => r.GetInt64(0), values)[0]);
            }
            var (page, count, parameters) = QuerySql.Compile(db, query);
            return new DocumentPage(db.List(page, Map, parameters), count is null ? null : db.List(count, r => r.GetInt64(0), parameters)[0]);
        }, ct);

    public ValueTask<TreePage> GetTreePageAsync(TreeQuery query, CancellationToken ct) => ReadAsync(query.Source, db => new TreeWalk(db, query).Read(), ct);

    public ValueTask<IReadOnlyList<SitemapRow>> ListRoutesAsync(ReadSource source, string siteId, string? locale, (string Locale, Guid EntryId)? after, int limit,
        IReadOnlyCollection<string>? visibility, CancellationToken ct)
    {
        var range = locale is null ? "(r.locale, r.entry_id) > (coalesce($2, ''), coalesce($4, ''))" : "r.locale = $2 AND r.entry_id > coalesce($4, '')";
        return ReadAsync<IReadOnlyList<SitemapRow>>(source, db =>
        {
            SqliteParameter[] Parameters() => [Sql.Text(siteId), Sql.Text(locale ?? after?.Locale), Seen(visibility), Sql.Uuid(after?.EntryId), Sql.Int(limit)];
            var routes = db.List(
                $"""
                SELECT r.locale, {RouteSql.FullPath}, r.entry_id, d.type, d.published_at
                FROM routes r LEFT JOIN routes a ON a.id = r.anchor_route_id
                JOIN published_documents d ON d.site_id = r.site_id AND d.entry_id = r.entry_id AND d.locale = r.locale
                WHERE r.kind = 'canonical' AND r.site_id = $1 AND {range} AND ($3 IS NULL OR visibility_admits(d.visibility, $3))
                {(source is StackSource ? "AND " + PreviewStack.UntouchedRoute : "")}
                ORDER BY r.locale, r.entry_id LIMIT $5
                """, r => new SitemapRow(r.GetString(0), r.GetString(1), r.GetGuid(2), r.GetString(3), r.GetTime(4)), Parameters());
            if (source is not StackSource)
            {
                return routes;
            }
            // The stack's own routes follow the stack's size, not the site's; each looks up its document.
            var own = 0;
            foreach (var route in db.List($"SELECT r.locale, r.path, r.entry_id FROM stack_own_routes r WHERE r.site_id = $1 AND {range} ORDER BY r.locale, r.entry_id",
                r => (Locale: r.GetString(0), Path: r.GetString(1), Entry: r.GetGuid(2)), Parameters()[..4]))
            {
                var found = db.List(
                    """
                    SELECT d.type, CASE WHEN d.priority = 0 THEN d.published_at ELSE coalesce(time_text(d.head -> 'sys' ->> 'updatedAt'), d.published_at) END
                    FROM stack_documents d WHERE d.entry_id = $1 AND d.site_id = $2 AND d.locale = $3 AND ($4 IS NULL OR visibility_admits(d.visibility, $4))
                    """, r => new SitemapRow(route.Locale, route.Path, route.Entry, r.GetString(0), r.GetTime(1)),
                    Sql.Uuid(route.Entry), Sql.Text(siteId), Sql.Text(route.Locale), Seen(visibility));
                routes.AddRange(found);
                if ((own += found.Count) >= limit)
                {
                    break;
                }
            }
            return [.. routes.OrderBy(r => r.Locale, StringComparer.Ordinal).ThenBy(r => Sql.Id(r.EntryId), StringComparer.Ordinal).Take(limit)];
        }, ct);
    }

    /// <summary>One statement or more as the process's writer, in a transaction of its own.</summary>
    private async ValueTask WriteAsync(Action<SqliteDb> write, CancellationToken ct) => await connections.WriteAsync(db =>
    {
        write(db);
        return 0;
    }, ct).ConfigureAwait(false);

    public ValueTask<DocumentPage> SearchAsync(SearchQuery query, CancellationToken ct) => query.Mode != SearchMode.Fts
        ? throw new NotSupportedException("Vector search needs Postgres.")
        : ReadAsync(query.Source, db => SearchSql.Page(db, query), ct);

    /// <summary>How many entries are indexed before another writer gets its turn: indexing a whole site stops nobody for long.</summary>
    private const int IndexBatch = 50;

    public async ValueTask IndexSearchDocumentsAsync(IReadOnlyCollection<Guid>? ids, SearchRules fields, DateTimeOffset now, CancellationToken ct)
    {
        ids ??= await ReadUnlimitedAsync(db => db.List(
            """
            SELECT entry_id FROM published_documents UNION SELECT entry_id FROM draft_documents
            UNION SELECT entry_id FROM search_documents UNION SELECT entry_id FROM draft_search_documents
            """, r => r.GetGuid(0)), ct).ConfigureAwait(false);
        foreach (var batch in ids.Distinct().Chunk(IndexBatch))
        {
            await WriteAsync(db => SearchSql.Index(db, batch, fields, now), ct).ConfigureAwait(false);
        }
    }

    public ValueTask<IReadOnlyList<Guid>> FindDraftChildrenAsync(IReadOnlyCollection<Guid> parents, CancellationToken ct) =>
        parents.Count == 0 ? ValueTask.FromResult<IReadOnlyList<Guid>>([]) : ReadUnlimitedAsync<IReadOnlyList<Guid>>(db => db.List(
            """
            SELECT entry_id FROM draft_places WHERE parent_id IN (SELECT value FROM json_each($1))
            UNION
            SELECT entry_id FROM draft_documents WHERE head -> 'sys' ->> 'parent' IN (SELECT value FROM json_each($1)) AND NOT tombstone
            ORDER BY entry_id
            """, r => r.GetGuid(0), Sql.UuidArray(parents)), ct);

    public ValueTask<IReadOnlyList<Guid>> FindDraftReferrersAsync(IReadOnlyCollection<Guid> targets, CancellationToken ct) =>
        targets.Count == 0 ? ValueTask.FromResult<IReadOnlyList<Guid>>([]) : ReadUnlimitedAsync<IReadOnlyList<Guid>>(db => db.List(
            """
            SELECT DISTINCT from_entry_id FROM reference_index
            WHERE to_entry_id IN (SELECT value FROM json_each($1)) AND from_entry_id <> to_entry_id AND (draft OR (latest AND NOT published))
            ORDER BY from_entry_id
            """, r => r.GetGuid(0), Sql.UuidArray(targets)), ct);

    public ValueTask<IReadOnlyList<Guid>> FindOutdatedReferencedTitlesAsync(IReadOnlyCollection<Guid> ids, SearchRules fields, CancellationToken ct) =>
        ids.Count == 0 || !fields.HasAnyReferences ? ValueTask.FromResult<IReadOnlyList<Guid>>([])
            : ReadUnlimitedAsync<IReadOnlyList<Guid>>(db => SearchSql.OutdatedReferencedTitles(db, ids, fields), ct);

    public ValueTask<IReadOnlyList<Guid>> FindOutdatedSnippetTextsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        ReadUnlimitedAsync<IReadOnlyList<Guid>>(db => db.List(
            """
            SELECT DISTINCT d.entry_id FROM json_each($1) i
            CROSS JOIN published_documents d ON d.entry_id = i.value
            LEFT JOIN search_documents s ON s.entry_id = d.entry_id AND s.locale = d.locale AND coalesce(s.site_id, '') = coalesce(d.site_id, '')
            WHERE s.snippet_etag IS NOT d.etag
            """, r => r.GetGuid(0), Sql.UuidArray(ids)), ct);

    public ValueTask PruneDraftSearchDocumentsAsync(IReadOnlyCollection<Guid> layers, CancellationToken ct) =>
        layers.Count == 0 ? ValueTask.CompletedTask : WriteAsync(db => db.Execute(SearchSql.StaleDrafts("layer_id"), Sql.UuidArray(layers)), ct);

    public async ValueTask<bool> RebuildSearchIfConfigurationChangedAsync(SearchRules fields, DateTimeOffset now, CancellationToken ct)
    {
        var (configurations, built, wordless, titleless) = await ReadUnlimitedAsync(db => (
            SearchText.Version + ":" + SearchSections.Stamp(fields) + ":" + string.Join(',', db.List("SELECT code || '=' || fts_config FROM locales ORDER BY code", r => r.GetString(0))),
            db.List("SELECT value FROM system_keys WHERE name = 'search.fts'", r => r.GetBytes(0)).FirstOrDefault(),
            // A language with stems has its words as written beside them; a search document without those can't be searched as someone types.
            db.List("SELECT DISTINCT l.fts_config FROM locales l WHERE EXISTS (SELECT 1 FROM search_documents s WHERE s.words IS NULL AND s.locale = l.code)",
                r => r.GetString(0)).Exists(WordForms.Has),
            // Written by a host from before titles were kept.
            db.List("SELECT EXISTS (SELECT 1 FROM search_documents WHERE title IS NULL) OR EXISTS (SELECT 1 FROM draft_search_documents WHERE title IS NULL)", r => r.GetBoolean(0))[0]), ct).ConfigureAwait(false);
        var current = System.Text.Encoding.UTF8.GetBytes(configurations);
        if (!wordless && !titleless && built is not null && built.AsSpan().SequenceEqual(current))
        {
            return false;
        }
        await IndexSearchDocumentsAsync(null, fields, now, ct).ConfigureAwait(false);
        await WriteAsync(db => db.Execute("INSERT INTO system_keys (name, value) VALUES ('search.fts', $1) ON CONFLICT (name) DO UPDATE SET value = excluded.value", Sql.Bytes(current)), ct)
            .ConfigureAwait(false);
        return true;
    }

    public ValueTask<byte[]?> FindSystemKeyAsync(string name, CancellationToken ct) =>
        ReadAsync(db => db.List("SELECT value FROM system_keys WHERE name = $1", r => r.GetBytes(0), Sql.Text(name)).FirstOrDefault(), ct);

    public async ValueTask<byte[]> GetSystemKeyAsync(string name, CancellationToken ct)
    {
        if (await FindSystemKeyAsync(name, ct).ConfigureAwait(false) is { } found)
        {
            return found;
        }
        // In a session, which joins the caller's: an event handler that has written would wait for itself. A key made there goes with a handler that fails; what was
        // signed with it meanwhile isn't verified after a restart.
        await using var session = (SqliteSession)await begin(ct).ConfigureAwait(false);
        await session.BecomeWriterAsync(ct).ConfigureAwait(false);
        var key = session.Write(db =>
        {
            db.Execute("INSERT INTO system_keys (name, value) VALUES ($1, $2) ON CONFLICT (name) DO NOTHING", Sql.Text(name), Sql.Bytes(RandomNumberGenerator.GetBytes(32)));
            return db.List("SELECT value FROM system_keys WHERE name = $1", r => r.GetBytes(0), Sql.Text(name))[0];
        });
        await session.CommitAsync(ct).ConfigureAwait(false);
        return key;
    }
}
