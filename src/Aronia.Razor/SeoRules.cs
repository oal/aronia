using System.Text;
using Aronia.Content;

namespace Aronia.Razor;

/// <summary>An alternate-language link for the page head: <c>&lt;link rel="alternate" hreflang="…" href="…"&gt;</c>.</summary>
public sealed record AlternateLink(string HrefLang, string Href);

/// <summary>
/// The head's URLs, <c>sitemap.xml</c> and <c>robots.txt</c> (docs/spec/07-frontend.md#seo-and-i18n-helpers). Written twice,
/// on purpose: here and in <c>@aronia-cms/client</c>'s <c>seo.ts</c>, which both run <c>tests/fixtures/seo/cases.json</c>.
/// </summary>
internal static class SeoRules
{
    /// <summary>What the rules read of an entry: the locale of its content, its URL with the locale that is in, and its other locales' URLs.</summary>
    public readonly record struct PageUrls(string Locale, string? Url, string? UrlLocale, IReadOnlyDictionary<string, string> Alternates);

    /// <summary>One row of the routes listing.</summary>
    public readonly record struct Route(string Path, string Locale, string LastModified, IReadOnlyDictionary<string, string> Alternates);

    /// <summary>The page in every locale it has a path in, sorted, with <c>x-default</c> for the locale named. A page shown at another locale's URL from its fallback's content is left out: its own URL is among its alternates.</summary>
    public static IReadOnlyList<AlternateLink> Alternates(PageUrls page, SiteAddress address, string? xDefault)
    {
        if (page.Url is null)
        {
            return [];
        }
        var paths = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (locale, path) in page.Alternates)
        {
            paths[locale] = path;
        }
        if ((page.UrlLocale ?? page.Locale) == page.Locale)
        {
            paths[page.Locale] = page.Url;
        }
        var links = paths.Select(p => new AlternateLink(p.Key, SiteAddress.Absolute(p.Value, address.OriginOf(p.Key)))).ToList();
        if (xDefault is not null && paths.TryGetValue(xDefault, out var fallback))
        {
            links.Add(new AlternateLink("x-default", SiteAddress.Absolute(fallback, address.OriginOf(xDefault))));
        }
        return links;
    }

    /// <summary>The canonical URL of a resolved page: the route's own canonical path (a fallback locale's content), else the page's URL.</summary>
    public static string Canonical(PageUrls page, string path, string? canonical, string? canonicalLocale, SiteAddress address) =>
        canonical is not null ? SiteAddress.Absolute(canonical, address.OriginOf(CanonicalLocale(page, canonical, canonicalLocale)))
        : SiteAddress.Absolute(page.Url ?? path, address.OriginOf(CanonicalLocale(page, canonical, canonicalLocale)));

    /// <summary>The locale whose origin a page's own canonical URL is on.</summary>
    public static string CanonicalLocale(PageUrls page, string? canonical, string? canonicalLocale) =>
        canonical is not null ? canonicalLocale ?? page.Locale : page.Url is null ? page.Locale : page.UrlLocale ?? page.Locale;

    /// <summary>
    /// The canonical URL a page gives in place of its <paramref name="own"/>: a path on the same <paramref name="origin"/>, or a
    /// query alone, which goes after its own. Written as it is, without a fragment; an <c>http</c> or <c>https</c> URL stays
    /// one, and anything else is a path, so two slashes never name another host. Null or empty: the page's own.
    /// </summary>
    public static string? Given(string? given, string? own, string? origin)
    {
        // A browser drops tabs and line breaks in a URL, which could otherwise stand between two slashes.
        var value = string.Concat(Stega.Clean(given ?? "").Split('#')[0].Where(c => c is not ('\t' or '\r' or '\n')));
        return value.Length == 0 ? own
            : value.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ? value
            : value[0] == '?' ? own is null ? null : own + value
            : SiteAddress.Absolute("/" + value.TrimStart('/', '\\'), origin);
    }

    /// <summary>
    /// Where a link to something in <paramref name="locale"/> goes from a page in <paramref name="from"/>: its path, or on a
    /// site with a host per locale the path on the other locale's origin.
    /// </summary>
    public static string? LinkTo(string? url, string? locale, string? from, SiteAddress address)
    {
        if (url is null || locale is null || locale == from || !url.StartsWith('/') || address.OriginOf(locale) is not { } origin)
        {
            return url;
        }
        return from is not null && address.OriginOf(from) == origin ? url : SiteAddress.Absolute(url, origin);
    }

    /// <summary>A sitemap (sitemaps.org) with each page's other locales; <paramref name="locale"/> keeps one locale's, for a site with a host per locale.</summary>
    public static string Sitemap(IEnumerable<Route> routes, Func<string, string> originOf, string? locale = null)
    {
        var xml = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<urlset xmlns=\"http://www.sitemaps.org/schemas/sitemap/0.9\" xmlns:xhtml=\"http://www.w3.org/1999/xhtml\">\n");
        foreach (var route in routes.Where(r => locale is null || r.Locale == locale))
        {
            xml.Append("  <url>\n    <loc>").Append(Escape(SiteAddress.Absolute(route.Path, originOf(route.Locale)))).Append("</loc>\n    <lastmod>").Append(Escape(route.LastModified)).Append("</lastmod>\n");
            if (route.Alternates.Count > 0)
            {
                foreach (var (other, path) in route.Alternates.Where(a => a.Key != route.Locale).Append(KeyValuePair.Create(route.Locale, route.Path)).OrderBy(a => a.Key, StringComparer.Ordinal))
                {
                    xml.Append("    <xhtml:link rel=\"alternate\" hreflang=\"").Append(Escape(other)).Append("\" href=\"").Append(Escape(SiteAddress.Absolute(path, originOf(other)))).Append("\"/>\n");
                }
            }
            xml.Append("  </url>\n");
        }
        return xml.Append("</urlset>\n").ToString();
    }

    /// <summary>A <c>robots.txt</c>: nothing allowed on a site that isn't indexable, else everything, with the sitemap's URL.</summary>
    public static string Robots(bool indexable, string sitemap) =>
        indexable ? $"User-agent: *\nAllow: /\nSitemap: {sitemap}\n" : "User-agent: *\nDisallow: /\n";

    private static string Escape(string value) =>
        value.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal).Replace(">", "&gt;", StringComparison.Ordinal)
            .Replace("\"", "&quot;", StringComparison.Ordinal).Replace("'", "&apos;", StringComparison.Ordinal);
}
