using Aronia.Content;
using Aronia.Reading;

namespace Aronia.Razor;

/// <summary>What a request's host name says about it.</summary>
/// <param name="Locale">The locale its paths are in, on a site with a host per locale; null where the path says it.</param>
/// <param name="Redirect">Where an alias sends the request, if it came to one.</param>
/// <param name="Unknown">Whether the host name is none of the site's on a site where only they count: a 404.</param>
/// <param name="OffOrigin">Whether the host name isn't the site's and the page is shown all the same: never indexed, never cached.</param>
internal readonly record struct RequestTarget(string? Locale, string? Redirect = null, bool Unknown = false, bool OffOrigin = false);

/// <summary>
/// Which page a request's host name and path mean (docs/spec/07-frontend.md#which-site-and-locale): the rules of
/// <c>resolveOfRequest</c> and <c>redirectOfRequest</c> in <c>@aronia-cms/preview</c>, with the host's own table of origins.
/// </summary>
internal static class HostRules
{
    /// <summary>An IP address or <c>localhost</c>: a health check, or a developer.</summary>
    public static bool IsProbe(Uri url)
    {
        var host = url.IdnHost.TrimEnd('.');
        return url.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6 || host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase);
    }

    public static RequestTarget Target(SiteDefinition site, SiteAddress address, SiteMatch? match, Uri? url, string? previewLocale, bool preview)
    {
        var own = match is not null && match.Site.Id == site.Id ? match : null;
        if (site.PathsNameLocale)
        {
            // Any host name shows the page (its canonical URL names the origin); an alias goes to the origin.
            return !preview && own is { Alias: true } && address.Origin is { } origin && url is not null && !IsProbe(url)
                ? new RequestTarget(null, origin + RequestedPath.PathAndQuery(url)) : new RequestTarget(null);
        }
        if (previewLocale is not null && site.Locales.Contains(previewLocale))
        {
            // The admin's pane frames one origin whatever the locale, so the one it names wins over the host's.
            return new RequestTarget(previewLocale);
        }
        if (own is { Alias: false, Locale: { } locale })
        {
            return new RequestTarget(locale);
        }
        if (preview)
        {
            return new RequestTarget(site.DefaultLocale);
        }
        if (own is { Alias: true, Locale: { } aliased } && address.OriginOf(aliased) is { } to && url is not null)
        {
            return new RequestTarget(aliased, to + RequestedPath.PathAndQuery(url));
        }
        // Nobody's host name: where pages are indexed it would show one locale on every host a proxy made up.
        return address.Indexable && (url is null || !IsProbe(url))
            ? new RequestTarget(site.DefaultLocale, Unknown: true, OffOrigin: true) : new RequestTarget(site.DefaultLocale, OffOrigin: true);
    }

    /// <summary>
    /// Where a redirect goes: a path in another locale of a site with a host per locale, to that locale's origin; in a preview,
    /// which the pane frames on one origin, to the same origin with the locale named.
    /// </summary>
    public static string RedirectTo(ResolvedRedirect redirect, string? locale, bool preview, SiteAddress address)
    {
        if (redirect.Locale is null || redirect.Locale == locale || !redirect.Location.StartsWith('/'))
        {
            return redirect.Location;
        }
        if (!address.PerLocale)
        {
            // Every locale shares the origin, and the path names it.
            return redirect.Location;
        }
        return preview ? PreviewRules.WithParameter(redirect.Location, PreviewRules.LocaleParameter, redirect.Locale)
            : address.OriginOf(redirect.Locale) is { } origin ? SiteAddress.Absolute(redirect.Location, origin) : redirect.Location;
    }
}
