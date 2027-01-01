using System.Collections.Concurrent;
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
/// The joins that find an entry's published document and its routes in one statement: <c>d</c>, the canonical route <c>r</c> (its anchor
/// <c>a</c>) and the fallback route <c>fr</c> (<c>fa</c>). A stack's rows come from views over several tables, which SQLite reads whole for
/// each statement when they are the right side of a join, so a stack is read in statements of its own.
/// </summary>
internal static class PublishedJoins
{
    /// <summary>The entry's document in the first locale of a chain that has one, the site's before a shared one. Its key is looked for first, so no other document's text is read.</summary>
    /// <param name="sites">What <c>pd.site_id</c> must be.</param>
    public static string Document(string entry, string chain, string sites) => $"""
        LEFT JOIN published_documents d ON d.entry_id = {entry} AND (d.locale, coalesce(d.site_id, '')) = (
            SELECT pd.locale, coalesce(pd.site_id, '') FROM json_each({chain}) c CROSS JOIN published_documents pd ON pd.entry_id = {entry} AND pd.locale = c.value
            WHERE {sites} ORDER BY c.key, pd.site_id IS NULL LIMIT 1)
        """;

    /// <summary>The document's own canonical route.</summary>
    public const string Canonical = """
        LEFT JOIN routes r ON r.kind = 'canonical' AND r.entry_id = d.entry_id AND r.site_id = d.site_id AND r.locale = d.locale
        LEFT JOIN routes a ON a.id = r.anchor_route_id
        """;

    /// <summary>The entry's fallback route in a locale, when its document is another locale's.</summary>
    public static string Fallback(string locale) => $"""
        LEFT JOIN routes fr ON fr.id = (
            SELECT x.id FROM routes x WHERE d.locale <> {locale} AND x.kind = 'fallback' AND x.entry_id = d.entry_id AND x.site_id = d.site_id AND x.locale = {locale} LIMIT 1)
        LEFT JOIN routes fa ON fa.id = fr.anchor_route_id
        """;

    public const string FallbackPath = "CASE WHEN fa.id IS NULL THEN fr.path WHEN fa.path = '/' THEN '/' || fr.path ELSE fa.path || '/' || fr.path END";
}

/// <summary>
/// The entries references point at, each with the document a read of them finds: its entry, its first document in the
/// locale chain and that document's routes. One statement, as on Postgres; for a preview stack a fixed number of them.
/// </summary>
internal static class Referenced
{
    public static IReadOnlyList<ReferencedRow> Read(SqliteDb db, ReadSource source, string? siteId, IReadOnlyList<string> locales, IReadOnlyCollection<Guid> ids,
        IReadOnlyCollection<Guid>? whole, ReadLocaleUrls? urls, DocumentFieldCut? fields = null) =>
        ids.Count == 0 ? [] : source is StackSource ? ReadStack(db, source, siteId, locales, ids, whole, urls, fields) : ReadPublished(db, siteId, locales, ids, whole, urls, fields);

    /// <summary>The statements of reads that cut no fields, by the parameters they name: a page makes several of these reads, and the text is long.</summary>
    private static readonly ConcurrentDictionary<(string? Some, string? Local), string> WithoutCut = new();

    private static List<ReferencedRow> ReadPublished(SqliteDb db, string? siteId, IReadOnlyList<string> locales, IReadOnlyCollection<Guid> ids, IReadOnlyCollection<Guid>? whole,
        ReadLocaleUrls? urls, DocumentFieldCut? fields)
    {
        var wanted = whole?.ToHashSet();
        var parameters = new List<SqliteParameter> { Sql.UuidArray(ids), Sql.Text(siteId), Sql.TextArray(locales) };
        string Next(SqliteParameter p)
        {
            parameters.Add(p);
            return Sql.ParameterName(parameters.Count);
        }
        var some = wanted is null ? null : Next(Sql.UuidArray(wanted));
        var local = urls is null ? null : Next(Sql.Text(urls.Locale));
        var document = fields is null ? "d.doc" : DocumentCutSql.Expression("d", "d.type", fields, Next);
        if (some is not null)
        {
            document = $"CASE WHEN d.entry_id IN (SELECT value FROM json_each({some})) THEN {document} ELSE {Cut} END";
        }
        var asked = ids as IReadOnlyList<Guid> ?? [.. ids];
        // Put in the order asked for here: sorting in the statement would copy every document.
        var rows = new ReferencedRow?[ids.Count];
        var sql = fields is null ? WithoutCut.GetOrAdd((some, local), _ => Statement(document, local)) : Statement(document, local);
        foreach (var (key, row) in db.List(sql, r => (r.GetInt32(0), Map(r)), [.. parameters]))
        {
            rows[key] = row;
        }
        return [.. rows.OfType<ReferencedRow>()];

        static string Statement(string document, string? local) => $"""
            SELECT ids.key, e.id, e.type, e.site_id, d.locale, CASE WHEN d.locale IS NOT NULL THEN {document} END, d.site_id, d.visibility, {RouteSql.FullPath}, r.anchor_route_id,
                   {(local is null ? "NULL, NULL" : PublishedJoins.FallbackPath + ", fr.anchor_route_id")},
                   (SELECT json_group_array(json_array(p.locale, p.publish_until)) FROM parts p WHERE p.entry_id = e.id AND p.publish_until IS NOT NULL)
            FROM json_each($1) ids CROSS JOIN entries e ON e.id = ids.value
            {PublishedJoins.Document("e.id", "$3", "$2 IS NULL OR pd.site_id = $2 OR pd.site_id IS NULL")}
            {PublishedJoins.Canonical}
            {(local is null ? "" : PublishedJoins.Fallback(local))}
            """;

        ReferencedRow Map(SqliteDataReader r)
        {
            // The one asked for, as e.id is: reading that would make a string of it first.
            var id = asked[r.GetInt32(0)];
            var (type, entrySite, locale) = (r.GetString(2), r.GetText(3), r.GetText(4));
            var (all, times) = (wanted is null || wanted.Contains(id), StoredPublishUntil.Parse(r.GetText(12)));
            if (locale is null)
            {
                return new ReferencedRow(id, type, null, null) { EntrySiteId = entrySite, Whole = all, PublishUntilTimes = times };
            }
            var visibility = r.GetString(7);
            var inReadLocale = urls is not null && !r.IsDBNull(10) && Seen(urls.Visibilities, visibility);
            return new ReferencedRow(id, type, locale, r.GetString(5))
            {
                Url = inReadLocale ? r.GetString(10) : r.GetText(8), AnchorRouteId = r.GetUuid(inReadLocale ? 11 : 9), Visibility = visibility,
                SiteId = r.GetText(6), EntrySiteId = entrySite, UrlLocale = inReadLocale ? urls!.Locale : locale,
                UrlInReadLocale = inReadLocale, UrlVisibility = inReadLocale ? visibility : null, Whole = all, PublishUntilTimes = times,
            };
        }
    }

    private static List<ReferencedRow> ReadStack(SqliteDb db, ReadSource source, string? siteId, IReadOnlyList<string> locales, IReadOnlyCollection<Guid> ids,
        IReadOnlyCollection<Guid>? whole, ReadLocaleUrls? urls, DocumentFieldCut? fields)
    {
        var wanted = whole?.ToHashSet();
        var idList = ids as IReadOnlyList<Guid> ?? [.. ids];
        var parameters = new List<SqliteParameter> { Sql.UuidArray(ids), Sql.Text(siteId), Sql.TextArray(locales) };
        if (wanted is not null)
        {
            parameters.Add(Sql.UuidArray(wanted));
        }
        string Next(SqliteParameter p)
        {
            parameters.Add(p);
            return Sql.ParameterName(parameters.Count);
        }
        var wholeExpression = fields is null ? "d.doc" : DocumentCutSql.Expression("d", "d.type", fields, Next);
        var documentExpression = wanted is null ? wholeExpression
            : $"CASE WHEN d.entry_id IN (SELECT value FROM json_each($4)) THEN {wholeExpression} ELSE {Cut} END";
        // The entries, their first document in the locale chain, and the routes of those documents: one statement each.
        var entries = new Dictionary<Guid, (string Type, string? Site, IReadOnlyList<(string Locale, DateTimeOffset Until)> Times)>();
        foreach (var e in db.List(
            """
            SELECT e.id, e.type, e.site_id,
                   (SELECT json_group_array(json_array(p.locale, p.publish_until)) FROM parts p WHERE p.entry_id = e.id AND p.publish_until IS NOT NULL)
            FROM entries e WHERE e.id IN (SELECT value FROM json_each($1))
            """,
            r => (Id: r.GetGuid(0), Type: r.GetString(1), Site: r.GetText(2), Times: StoredPublishUntil.Parse(r.GetText(3))),
            Sql.UuidArray(ids)))
        {
            entries[e.Id] = (e.Type, e.Site, e.Times);
        }
        var documents = new Dictionary<Guid, (string Locale, string Json, string? Site, string Visibility)>();
        foreach (var d in db.List(
            $"""
            SELECT entry_id, locale, doc, site_id, visibility FROM (
                SELECT d.entry_id, d.locale, d.site_id, d.visibility, {documentExpression} AS doc,
                       row_number() OVER (PARTITION BY d.entry_id ORDER BY chain.key, d.site_id IS NULL) AS rn
                FROM {PreviewStack.Documents(source)} d JOIN json_each($3) chain ON chain.value = d.locale
                WHERE d.entry_id IN (SELECT value FROM json_each($1)) AND ($2 IS NULL OR d.site_id = $2 OR d.site_id IS NULL)
            ) WHERE rn = 1
            """,
            r => (Id: r.GetGuid(0), Locale: r.GetString(1), Json: r.GetString(2), Site: r.GetText(3), Visibility: r.GetString(4)),
            [.. parameters]))
        {
            documents[d.Id] = (d.Locale, d.Json, d.Site, d.Visibility);
        }
        var canonical = new Dictionary<(Guid Entry, string Site, string Locale), (string Path, Guid? Anchor)>();
        var withSite = documents.Where(p => p.Value.Site is not null).Select(p => p.Key).ToList();
        if (withSite.Count > 0)
        {
            SqliteParameter[] routeParameters =
            [
                Sql.UuidArray(withSite),
                Sql.TextArray(documents.Values.Select(d => d.Site!).Distinct()),
                Sql.TextArray(documents.Values.Select(d => d.Locale).Distinct()),
            ];
            foreach (var row in db.List(
                """
                SELECT r.entry_id, r.site_id, r.locale, r.path, r.anchor_route_id
                FROM stack_routes r
                WHERE r.entry_id IN (SELECT value FROM json_each($1)) AND +r.site_id IN (SELECT value FROM json_each($2)) AND r.locale IN (SELECT value FROM json_each($3))
                """,
                r => (Entry: r.GetGuid(0), Site: r.GetString(1), Locale: r.GetString(2), Path: r.GetString(3), Anchor: r.GetUuid(4)), routeParameters))
            {
                canonical[(row.Entry, row.Site, row.Locale)] = (row.Path, row.Anchor);
            }
        }
        var fallbacks = new Dictionary<(Guid Entry, string Site), (string Path, Guid? Anchor)>();
        if (urls is not null)
        {
            var needing = documents.Where(d => d.Value.Site is not null && d.Value.Locale != urls.Locale && Seen(urls.Visibilities, d.Value.Visibility))
                .Select(d => (d.Key, Site: d.Value.Site!)).ToList();
            if (needing.Count > 0)
            {
                foreach (var row in db.List(
                    $"""
                    SELECT r.entry_id, r.site_id, {RouteSql.FullPath}, r.anchor_route_id
                    FROM routes r LEFT JOIN routes a ON a.id = r.anchor_route_id
                    WHERE r.kind = 'fallback' AND r.entry_id IN (SELECT value FROM json_each($1)) AND r.site_id IN (SELECT value FROM json_each($2))
                      AND r.locale = $3
                    """,
                    r => (Entry: r.GetGuid(0), Site: r.GetString(1), Path: r.GetString(2), Anchor: r.GetUuid(3)),
                    Sql.UuidArray(needing.Select(n => n.Key)), Sql.TextArray(needing.Select(n => n.Site).Distinct()), Sql.Text(urls.Locale)))
                {
                    fallbacks.TryAdd((row.Entry, row.Site), (row.Path, row.Anchor));
                }
            }
        }
        var result = new List<ReferencedRow>(ids.Count);
        foreach (var id in idList)
        {
            if (!entries.TryGetValue(id, out var entry))
            {
                continue;
            }
            var all = wanted is null || wanted.Contains(id);
            if (!documents.TryGetValue(id, out var document))
            {
                result.Add(new ReferencedRow(id, entry.Type, null, null) { EntrySiteId = entry.Site, Whole = all, PublishUntilTimes = entry.Times });
                continue;
            }
            (string Path, Guid? Anchor)? own = document.Site is { } ownSite && canonical.TryGetValue((id, ownSite, document.Locale), out var route)
                ? route : null;
            var url = own?.Path;
            var anchor = own?.Anchor;
            var urlLocale = document.Locale;
            var inReadLocale = false;
            string? urlVisibility = null;
            if (urls is not null && document.Site is not null && document.Locale != urls.Locale
                && Seen(urls.Visibilities, document.Visibility)
                && fallbacks.TryGetValue((id, document.Site), out var local))
            {
                url = local.Path;
                anchor = local.Anchor;
                urlLocale = urls.Locale;
                inReadLocale = true;
                urlVisibility = document.Visibility;
            }
            result.Add(new ReferencedRow(id, entry.Type, document.Locale, document.Json)
            {
                Url = url, AnchorRouteId = anchor, Visibility = document.Visibility,
                SiteId = document.Site, EntrySiteId = entry.Site, UrlLocale = urlLocale,
                UrlInReadLocale = inReadLocale, UrlVisibility = urlVisibility, Whole = all,
                PublishUntilTimes = entry.Times,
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

    /// <summary>
    /// The entries' URLs on a locale's host, in the order asked for: an entry's canonical route there when the first document of
    /// the locale's chain is the locale's own, else its fallback route; nothing when the reader doesn't see the document that URL serves.
    /// </summary>
    public static IReadOnlyList<LocaleUrlRow> InLocale(SqliteDb db, ReadSource source, IReadOnlyCollection<Guid> ids, string site, ReadLocaleUrls urls) =>
        source is StackSource ? [.. ids.Select(id => InStack(db, source, id, site, urls)).OfType<LocaleUrlRow>()]
            : [.. db.List(
                $"""
                SELECT ids.value, CASE WHEN d.locale = $4 THEN {RouteSql.FullPath} ELSE {PublishedJoins.FallbackPath} END,
                       CASE WHEN d.locale = $4 THEN r.anchor_route_id ELSE fr.anchor_route_id END, d.visibility
                FROM json_each($1) ids
                {PublishedJoins.Document("ids.value", "$3", "pd.site_id = $2")}
                {PublishedJoins.Canonical}
                {PublishedJoins.Fallback("$4")}
                WHERE d.locale IS NOT NULL ORDER BY ids.key
                """,
                r => (Entry: r.GetGuid(0), Path: r.GetText(1), Anchor: r.GetUuid(2), Visibility: r.GetString(3)),
                Sql.UuidArray(ids), Sql.Text(site), Sql.TextArray(urls.Chain), Sql.Text(urls.Locale))
                .Where(u => u.Path is not null && Seen(urls.Visibilities, u.Visibility)).Select(u => new LocaleUrlRow(u.Entry, u.Path!, u.Anchor, u.Visibility))];

    private static LocaleUrlRow? InStack(SqliteDb db, ReadSource source, Guid id, string site, ReadLocaleUrls urls)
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
