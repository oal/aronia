using Microsoft.Data.Sqlite;
using Aronia.Storage;

namespace Aronia.Sqlite;

/// <summary>Canonical and fallback routes with full paths (an anchored route's anchor path joined to its rest).</summary>
internal static class RouteSql
{
    public const string FullPath = "CASE WHEN a.id IS NULL THEN r.path WHEN a.path = '/' THEN '/' || r.path ELSE a.path || '/' || r.path END";

    public const string Canonical = $"""
        SELECT r.site_id, r.locale, {FullPath} AS path,
               r.entry_id, r.created_at, coalesce(r.anchor_key, a.anchor_key) AS anchor_key, coalesce(r.anchor_entry_id, a.anchor_entry_id) AS anchor_entry_id,
               a.path AS anchor_path, r.id, r.anchor_route_id
        FROM routes r LEFT JOIN routes a ON a.id = r.anchor_route_id
        WHERE r.kind = 'canonical'
        """;

    public static RouteRow Map(SqliteDataReader r) =>
        new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetGuid(3), RouteRow.Canonical, r.GetTime(4))
        {
            AnchorKey = r.GetText(5), AnchorEntryId = r.GetUuid(6), AnchorPath = r.GetText(7), Id = r.GetUuid(8), AnchorRouteId = r.GetUuid(9),
        };

    /// <summary>An entry's path of one kind in a site and locale, and the anchor row it hangs off.</summary>
    public static (string Path, Guid? Anchor)? Find(SqliteDb db, Guid entry, string site, string locale, string kind)
    {
        var rows = db.List(
            $"SELECT {FullPath}, r.anchor_route_id FROM routes r LEFT JOIN routes a ON a.id = r.anchor_route_id WHERE r.entry_id = $1 AND r.site_id = $2 AND r.locale = $3 AND r.kind = $4 LIMIT 1",
            r => (r.GetString(0), r.GetUuid(1)), Sql.Uuid(entry), Sql.Text(site), Sql.Text(locale), Sql.Text(kind));
        return rows.Count == 0 ? null : rows[0];
    }
}

/// <summary>
/// The entries references point at, each with the document a read of them finds. One look-up per entry and step: a
/// statement costs microseconds in the process, so the joins Postgres does in one round trip are loops here.
/// </summary>
internal static class Referenced
{
    public static IReadOnlyList<ReferencedRow> Read(SqliteDb db, string? siteId, IReadOnlyList<string> locales, IReadOnlyCollection<Guid> ids, ReadLocaleUrls? urls)
    {
        var result = new List<ReferencedRow>(ids.Count);
        foreach (var id in ids)
        {
            var entries = db.List("SELECT type, site_id FROM entries WHERE id = $1", r => (Type: r.GetString(0), Site: r.GetText(1)), Sql.Uuid(id));
            if (entries.Count == 0)
            {
                continue;
            }
            var document = Document(db, id, siteId, locales);
            if (document is not { } d)
            {
                result.Add(new ReferencedRow(id, entries[0].Type, null, null) { EntrySiteId = entries[0].Site });
                continue;
            }
            var own = d.Site is null ? null : RouteSql.Find(db, id, d.Site, d.Locale, RouteRow.Canonical);
            var local = urls is null || d.Site is null || d.Locale == urls.Locale ? null : InLocale(db, id, d.Site, urls);
            result.Add(new ReferencedRow(id, entries[0].Type, d.Locale, d.Json)
            {
                Url = local?.Path ?? own?.Path, AnchorRouteId = local is null ? own?.Anchor : local.AnchorRouteId, Visibility = d.Visibility,
                SiteId = d.Site, EntrySiteId = entries[0].Site, UrlLocale = local is null ? d.Locale : urls!.Locale,
                UrlInReadLocale = local is not null, UrlVisibility = local?.Visibility,
            });
        }
        return result;
    }

    /// <summary>An entry's document in the first of the locales that has one, in the site or shared.</summary>
    private static (string Locale, string Json, string? Site, string Visibility)? Document(SqliteDb db, Guid id, string? siteId, IReadOnlyList<string> locales)
    {
        var rows = db.List(
            """
            SELECT d.locale, d.doc, d.site_id, d.visibility FROM published_documents d JOIN json_each($3) chain ON chain.value = d.locale
            WHERE d.entry_id = $1 AND ($2 IS NULL OR d.site_id = $2 OR d.site_id IS NULL)
            ORDER BY chain.key, d.site_id NULLS LAST LIMIT 1
            """,
            r => (r.GetString(0), r.GetString(1), r.GetText(2), r.GetString(3)), Sql.Uuid(id), Sql.Text(siteId), Sql.TextArray(locales));
        return rows.Count == 0 ? null : rows[0];
    }

    /// <summary>
    /// An entry's URL on a locale's host: its canonical route there when the first document of the locale's chain is the
    /// locale's own, else its fallback route; nothing when the reader doesn't see the document that URL serves.
    /// </summary>
    private static LocaleUrlRow? InLocale(SqliteDb db, Guid id, string site, ReadLocaleUrls urls)
    {
        var rows = db.List(
            """
            SELECT d.locale, d.visibility, $4 IS NULL OR visibility_admits(d.visibility, $4)
            FROM published_documents d JOIN json_each($3) chain ON chain.value = d.locale
            WHERE d.entry_id = $1 AND d.site_id = $2 ORDER BY chain.key LIMIT 1
            """,
            r => (Locale: r.GetString(0), Visibility: r.GetString(1), Seen: r.GetBoolean(2)), Sql.Uuid(id), Sql.Text(site), Sql.TextArray(urls.Chain),
            urls.Visibilities is { } seen ? Sql.TextArray(seen) : Sql.NullTextArray());
        if (rows.Count == 0 || !rows[0].Seen)
        {
            return null;
        }
        var kind = rows[0].Locale == urls.Locale ? RouteRow.Canonical : RouteRow.Fallback;
        return RouteSql.Find(db, id, site, urls.Locale, kind) is { } route ? new LocaleUrlRow(id, route.Path, route.Anchor, rows[0].Visibility) : null;
    }
}
