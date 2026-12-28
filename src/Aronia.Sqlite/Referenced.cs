using System.Globalization;
using Microsoft.Data.Sqlite;
using Aronia.Query;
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
        new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetGuid(3), RouteRow.Canonical, r.GetTimeOrNull(4) ?? DateTimeOffset.MinValue)
        {
            AnchorKey = r.GetText(5), AnchorEntryId = r.GetUuid(6), AnchorPath = r.GetText(7), Id = r.GetUuid(8), AnchorRouteId = r.GetUuid(9),
        };

    /// <summary>
    /// <see cref="Of"/> in a stack. The site is written <c>+r.site_id</c>, so SQLite finds a layer's routes by the entry and not by
    /// the site, which would read every route of the layer for each entry.
    /// </summary>
    internal const string InStackSql = "SELECT * FROM stack_routes r WHERE r.entry_id = $1 AND +r.site_id = $2 AND ($3 IS NULL OR r.locale = $3) ORDER BY r.locale";

    /// <summary>
    /// The columns of <see cref="Canonical"/>: the canonical routes of an entry (<c>$1</c>) in a site (<c>$2</c>) as a source
    /// sees them, in one locale (<c>$3</c>) or all.
    /// </summary>
    public static List<RouteRow> Of(SqliteDb db, ReadSource source, Guid entry, string site, string? locale)
    {
        SqliteParameter[] parameters = [Sql.Uuid(entry), Sql.Text(site), Sql.Text(locale)];
        return source is StackSource
            ? db.List(InStackSql, Map, parameters)
            : db.List($"{Canonical} AND r.entry_id = $1 AND r.site_id = $2 AND ($3 IS NULL OR r.locale = $3) ORDER BY r.locale", Map, parameters);
    }

    /// <summary>
    /// The path an entry's document in <paramref name="from"/> is served at in a locale, and the anchor row it hangs off: its
    /// canonical route when the document is the locale's own, else its fallback route. A stack has no fallback routes of its
    /// own: resolve serves the published ones in every source.
    /// </summary>
    public static (string Path, Guid? Anchor)? Serving(SqliteDb db, ReadSource source, Guid entry, string site, string locale, string from)
    {
        if (from == locale)
        {
            return Of(db, source, entry, site, locale) is [var own, ..] ? (own.Path, own.AnchorRouteId) : null;
        }
        var rows = db.List(
            $"SELECT {FullPath}, r.anchor_route_id FROM routes r LEFT JOIN routes a ON a.id = r.anchor_route_id WHERE r.entry_id = $1 AND r.site_id = $2 AND r.locale = $3 AND r.kind = 'fallback' LIMIT 1",
            r => (r.GetString(0), r.GetUuid(1)), Sql.Uuid(entry), Sql.Text(site), Sql.Text(locale));
        return rows.Count == 0 ? null : rows[0];
    }
}

/// <summary>
/// The entries references point at, each with the document a read of them finds. One look-up per entry and step: a
/// statement costs microseconds in the process, so the joins Postgres does in one round trip are loops here.
/// </summary>
internal static class Referenced
{
    public static IReadOnlyList<ReferencedRow> Read(SqliteDb db, ReadSource source, string? siteId, IReadOnlyList<string> locales, IReadOnlyCollection<Guid> ids,
        IReadOnlyCollection<Guid>? whole, ReadLocaleUrls? urls, DocumentFieldCut? fields = null)
    {
        var wanted = whole?.ToHashSet();
        var result = new List<ReferencedRow>(ids.Count);
        foreach (var id in ids)
        {
            var entries = db.List(
                "SELECT type, site_id, (SELECT json_group_array(json_array(p.locale, p.publish_until)) FROM parts p WHERE p.entry_id = entries.id AND p.publish_until IS NOT NULL) FROM entries WHERE id = $1",
                r => (Type: r.GetString(0), Site: r.GetText(1), Times: StoredPublishUntil.Parse(r.GetText(2))), Sql.Uuid(id));
            if (entries.Count == 0)
            {
                continue;
            }
            var all = wanted is null || wanted.Contains(id);
            var document = Document(db, source, id, siteId, locales, all, fields);
            if (document is not { } d)
            {
                result.Add(new ReferencedRow(id, entries[0].Type, null, null) { EntrySiteId = entries[0].Site, Whole = all, PublishUntilTimes = entries[0].Times });
                continue;
            }
            var own = d.Site is null ? null : RouteSql.Serving(db, source, id, d.Site, d.Locale, d.Locale);
            var url = own?.Path;
            var anchor = own?.Anchor;
            var urlLocale = d.Locale;
            var inReadLocale = false;
            string? urlVisibility = null;
            if (urls is not null && d.Site is not null && d.Locale != urls.Locale && Seen(urls.Visibilities, d.Visibility)
                && RouteSql.Serving(db, source, id, d.Site, urls.Locale, d.Locale) is { } local)
            {
                url = local.Path;
                anchor = local.Anchor;
                urlLocale = urls.Locale;
                inReadLocale = true;
                urlVisibility = d.Visibility;
            }
            result.Add(new ReferencedRow(id, entries[0].Type, d.Locale, d.Json)
            {
                Url = url, AnchorRouteId = anchor, Visibility = d.Visibility,
                SiteId = d.Site, EntrySiteId = entries[0].Site, UrlLocale = urlLocale,
                UrlInReadLocale = inReadLocale, UrlVisibility = urlVisibility, Whole = all,
                PublishUntilTimes = entries[0].Times,
            });
        }
        return result;
    }

    /// <summary>Whether a reader that unlocks <paramref name="seen"/> (null: every one) is admitted by <paramref name="visibility"/>.</summary>
    private static bool Seen(IReadOnlyCollection<string>? seen, string visibility) =>
        seen is null || seen.Contains(visibility)
        || (visibility.IndexOfAny(['|', '&']) >= 0 && Aronia.Content.VisibilityRule.Parse(visibility).Admits(seen.ToHashSet(StringComparer.Ordinal)));

    /// <summary>What a stub shows of a document (<see cref="ReferencedRow.Whole"/>), read in the database: the rest never becomes a string.</summary>
    private const string Cut = """
        json_object('sys', json_object('title', d.head -> '$.sys.title', 'url', d.head -> '$.sys.url'), 'fields', d.head -> '$.fields')
        """;

    /// <summary>An entry's document in the first of the locales that has one, in the site or shared: whole (or cut by <paramref name="fields"/>), or cut to what a stub shows.</summary>
    private static (string Locale, string Json, string? Site, string Visibility)? Document(SqliteDb db, ReadSource source, Guid id, string? siteId, IReadOnlyList<string> locales, bool whole,
        DocumentFieldCut? fields)
    {
        var parameters = new List<SqliteParameter> { Sql.Uuid(id), Sql.Text(siteId), Sql.TextArray(locales) };
        string Next(SqliteParameter p)
        {
            parameters.Add(p);
            return "$" + parameters.Count.ToString(CultureInfo.InvariantCulture);
        }
        var expression = whole ? (fields is null ? "d.doc" : DocumentCutSql.Expression("d", "d.type", fields, Next)) : Cut;
        var rows = db.List(
            $"""
            SELECT d.locale, {expression}, d.site_id, d.visibility FROM {PreviewStack.Documents(source)} d JOIN json_each($3) chain ON chain.value = d.locale
            WHERE d.entry_id = $1 AND ($2 IS NULL OR d.site_id = $2 OR d.site_id IS NULL)
            ORDER BY chain.key, d.site_id NULLS LAST LIMIT 1
            """,
            r => (r.GetString(0), r.GetString(1), r.GetText(2), r.GetString(3)), parameters.ToArray());
        return rows.Count == 0 ? null : rows[0];
    }

    /// <summary>
    /// An entry's URL on a locale's host: its canonical route there when the first document of the locale's chain is the
    /// locale's own, else its fallback route; nothing when the reader doesn't see the document that URL serves.
    /// </summary>
    public static LocaleUrlRow? InLocale(SqliteDb db, ReadSource source, Guid id, string site, ReadLocaleUrls urls)
    {
        var rows = db.List(
            $"""
            SELECT d.locale, d.visibility, $4 IS NULL OR visibility_admits(d.visibility, $4)
            FROM {PreviewStack.Documents(source)} d JOIN json_each($3) chain ON chain.value = d.locale
            WHERE d.entry_id = $1 AND d.site_id = $2 ORDER BY chain.key LIMIT 1
            """,
            r => (Locale: r.GetString(0), Visibility: r.GetString(1), Seen: r.GetBoolean(2)), Sql.Uuid(id), Sql.Text(site), Sql.TextArray(urls.Chain),
            urls.Visibilities is { } seen ? Sql.TextArray(seen) : Sql.NullTextArray());
        if (rows.Count == 0 || !rows[0].Seen)
        {
            return null;
        }
        return RouteSql.Serving(db, source, id, site, urls.Locale, rows[0].Locale) is { } route ? new LocaleUrlRow(id, route.Path, route.Anchor, rows[0].Visibility) : null;
    }
}
