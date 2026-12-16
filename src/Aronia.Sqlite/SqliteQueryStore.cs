using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Aronia.Query;
using Aronia.Storage;

namespace Aronia.Sqlite;

/// <summary>
/// Query API reads. Each runs in one snapshot on its own connection, so a writer neither waits for it nor is seen halfway
/// by it. Only published reads are written: a preview stack is refused.
/// </summary>
internal sealed partial class SqliteQueryStore(SqliteConnections connections) : IQueryStore
{
    private static NotSupportedException Unsupported([CallerMemberName] string method = "") => Sql.Unsupported(method);

    private async ValueTask<T> ReadAsync<T>(Func<SqliteDb, T> read, CancellationToken ct)
    {
        var db = await connections.RentAsync(ct).ConfigureAwait(false);
        var done = false;
        try
        {
            db.Run("BEGIN");
            T result;
            try
            {
                result = read(db);
            }
            finally
            {
                db.Run("COMMIT");
            }
            done = true;
            return result;
        }
        catch (Exception ex) when (ex is not SqliteException)
        {
            done = true;
            throw;
        }
        finally
        {
            connections.Return(db, broken: !done);
        }
    }

    private static DocumentHit MapHit(SqliteDataReader r) =>
        new(r.GetGuid(0), r.GetText(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5));

    private static SqliteParameter Seen(IReadOnlyCollection<string>? visibility) => visibility is null ? Sql.NullTextArray() : Sql.TextArray(visibility);

    public ValueTask<RouteMatch?> FindRouteAsync(string siteId, string locale, string path, DateTimeOffset now, CancellationToken ct) =>
        ReadAsync(db =>
        {
            var prefixes = Aronia.Content.RoutePaths.Prefixes(path);
            foreach (var kind in new[] { RouteRow.Canonical, RouteRow.Fallback })
            {
                var routes = db.List(SqliteContentStore.HoldersSql + " LIMIT 1", SqliteContentStore.MapRoute, Sql.Text(siteId), Sql.Text(locale), Sql.Text(path),
                    Sql.Text(kind), Sql.TextArray(prefixes));
                if (routes.Count > 0)
                {
                    return new RouteMatch(routes[0], null, null);
                }
            }
            return db.List(RedirectSql, r => new RouteMatch(SqliteContentStore.MapRoute(r), r.GetText(15), r.GetText(16)),
                Sql.Text(siteId), Sql.Text(locale), Sql.Text(path), Sql.Time(now), Sql.TextArray(prefixes)).FirstOrDefault();
        }, ct);

    /// <summary>The redirects at a path, then the longest prefix redirect above it, by the rules of the Postgres statement.</summary>
    private const string RedirectSql = """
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
                   AND substr(goes_to, 1, length(p.path) + 1) = CASE WHEN p.path = '/' THEN '/' ELSE p.path || '/' END
                   AND ($3 = goes_to OR substr($3, 1, length(goes_to) + 1) = goes_to || '/'))
        ORDER BY 5 DESC, 3 DESC, 12 NULLS LAST
        LIMIT 1
        """;

    public ValueTask<IReadOnlyList<RouteRow>> GetCanonicalRoutesAsync(ReadSource source, string siteId, IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        DocumentSql.EnsurePublished(source);
        return ids.Count == 0 ? ValueTask.FromResult<IReadOnlyList<RouteRow>>([]) : ReadAsync<IReadOnlyList<RouteRow>>(db => db.List(
            $"""
            SELECT r.*, d.visibility FROM ({RouteSql.Canonical} AND r.site_id = $1 AND r.entry_id IN (SELECT value FROM json_each($2))) r
            JOIN published_documents d ON d.entry_id = r.entry_id AND d.site_id = r.site_id AND d.locale = r.locale
            ORDER BY r.entry_id, r.locale
            """, r => RouteSql.Map(r) with { Visibility = r.GetString(10) }, Sql.Text(siteId), Sql.UuidArray(ids)), ct);
    }

    public ValueTask<IReadOnlyList<BreadcrumbRow>> GetBreadcrumbsAsync(ReadSource source, string siteId, IReadOnlyList<string> locales, Guid entryId, bool includeSelf,
        CancellationToken ct)
    {
        DocumentSql.EnsurePublished(source);
        return ReadAsync<IReadOnlyList<BreadcrumbRow>>(db =>
        {
            Guid? Parent(Guid id) => db.List("SELECT parent_id FROM placements WHERE entry_id = $1", r => r.GetUuid(0), Sql.Uuid(id)).FirstOrDefault();
            var trail = new List<BreadcrumbRow>();
            for (var id = includeSelf ? entryId : Parent(entryId); id is { } page && trail.Count < 64; id = Parent(page))
            {
                var rows = db.List(
                    """
                    SELECT d.type, d.doc -> 'sys' ->> 'title', d.visibility, d.locale FROM published_documents d JOIN json_each($3) chain ON chain.value = d.locale
                    WHERE d.entry_id = $1 AND d.site_id = $2 ORDER BY chain.key LIMIT 1
                    """, r => (Type: r.GetString(0), Title: r.GetText(1), Visibility: r.GetString(2), Locale: r.GetString(3)),
                    Sql.Uuid(page), Sql.Text(siteId), Sql.TextArray(locales));
                if (rows.Count > 0)
                {
                    var url = RouteSql.Find(db, page, siteId, locales[0], rows[0].Locale == locales[0] ? RouteRow.Canonical : RouteRow.Fallback);
                    trail.Add(new BreadcrumbRow(page, rows[0].Type, rows[0].Title, url?.Path) { Visibility = rows[0].Visibility });
                }
            }
            trail.Reverse();
            return trail;
        }, ct);
    }

    public ValueTask<IReadOnlyList<ReferencedRow>> GetReferencedAsync(ReadSource source, string siteId, IReadOnlyList<string> locales, IReadOnlyCollection<Guid> ids,
        ReadLocaleUrls? urls, CancellationToken ct)
    {
        DocumentSql.EnsurePublished(source);
        return ids.Count == 0 ? ValueTask.FromResult<IReadOnlyList<ReferencedRow>>([]) : ReadAsync(db => Referenced.Read(db, siteId, locales, ids, urls), ct);
    }

    public ValueTask<DocumentPage> QueryDocumentsAsync(DocumentQuery query, CancellationToken ct)
    {
        var (page, count, parameters) = QuerySql.Compile(query);
        return ReadAsync(db =>
        {
            var items = db.List(page, r =>
            {
                var values = new string?[query.Sort.Count];
                for (var i = 0; i < values.Length; i++)
                {
                    values[i] = r.GetText(6 + i);
                }
                return MapHit(r) with { SortValues = values };
            }, parameters);
            return new DocumentPage(items, count is null ? null : db.List(count, r => r.GetInt64(0), parameters)[0]);
        }, ct);
    }

    public ValueTask<TreePage> GetTreePageAsync(TreeQuery query, CancellationToken ct)
    {
        DocumentSql.EnsurePublished(query.Source);
        return ReadAsync(db => new TreeWalk(db, query).Read(), ct);
    }

    public ValueTask<IReadOnlyList<SitemapRow>> ListRoutesAsync(ReadSource source, string siteId, string? locale, (string Locale, Guid EntryId)? after, int limit,
        IReadOnlyCollection<string>? visibility, CancellationToken ct)
    {
        DocumentSql.EnsurePublished(source);
        var range = locale is null ? "(r.locale, r.entry_id) > (coalesce($2, ''), coalesce($4, ''))" : "r.locale = $2 AND r.entry_id > coalesce($4, '')";
        return ReadAsync<IReadOnlyList<SitemapRow>>(db => db.List(
            $"""
            SELECT r.locale, {RouteSql.FullPath}, r.entry_id, d.type, d.published_at
            FROM routes r LEFT JOIN routes a ON a.id = r.anchor_route_id
            JOIN published_documents d ON d.site_id = r.site_id AND d.entry_id = r.entry_id AND d.locale = r.locale
            WHERE r.kind = 'canonical' AND r.site_id = $1 AND {range} AND ($3 IS NULL OR visibility_admits(d.visibility, $3))
            ORDER BY r.locale, r.entry_id LIMIT $5
            """, r => new SitemapRow(r.GetString(0), r.GetString(1), r.GetGuid(2), r.GetString(3), r.GetTime(4)),
            Sql.Text(siteId), Sql.Text(locale ?? after?.Locale), Seen(visibility), Sql.Uuid(after?.EntryId), Sql.Int(limit)), ct);
    }

    // The spike's schema has no search documents: the indexer's loop has nothing to do, and a search says it isn't written.
    public ValueTask IndexSearchDocumentsAsync(IReadOnlyCollection<Guid>? ids, IReadOnlyDictionary<string, IReadOnlyList<SearchField>> fields, DateTimeOffset now, CancellationToken ct) =>
        ValueTask.CompletedTask;

    public ValueTask PruneDraftSearchDocumentsAsync(IReadOnlyCollection<Guid> layers, CancellationToken ct) => ValueTask.CompletedTask;

    public ValueTask<bool> RebuildSearchIfConfigurationChangedAsync(IReadOnlyDictionary<string, IReadOnlyList<SearchField>> fields, DateTimeOffset now, CancellationToken ct) =>
        ValueTask.FromResult(false);

    public ValueTask<byte[]?> FindSystemKeyAsync(string name, CancellationToken ct) =>
        ReadAsync(db => db.List("SELECT value FROM system_keys WHERE name = $1", r => r.GetBytes(0), Sql.Text(name)).FirstOrDefault(), ct);

    public async ValueTask<byte[]> GetSystemKeyAsync(string name, CancellationToken ct)
    {
        if (await FindSystemKeyAsync(name, ct).ConfigureAwait(false) is { } found)
        {
            return found;
        }
        await connections.Writer.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var db = await connections.RentAsync(ct).ConfigureAwait(false);
            try
            {
                db.Execute("INSERT INTO system_keys (name, value) VALUES ($1, $2) ON CONFLICT (name) DO NOTHING", Sql.Text(name), Sql.Bytes(RandomNumberGenerator.GetBytes(32)));
            }
            finally
            {
                connections.Return(db);
            }
        }
        finally
        {
            connections.Writer.Release();
        }
        return (await FindSystemKeyAsync(name, ct).ConfigureAwait(false))!;
    }
}
