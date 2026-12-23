using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Operations;
using Aronia.Problems;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Content;

/// <summary>
/// Which served site a URL belongs to, by its host: the site's origin or one of its aliases (the host's
/// <c>Aronia:Sites:{site}:Origin</c> and <c>:Aliases</c>, or a locale's with a host per locale;
/// docs/adr/0029-site-host-names-in-configuration.md).
/// </summary>
public interface IUrlSites
{
    /// <summary>The served site whose origin or aliases match the URL, whether by an alias, and the locale its host names (a host per locale); or null.</summary>
    SiteMatch? Match(Uri url);

    /// <summary>The served site whose origin or aliases match the URL, or null.</summary>
    SiteDefinition? Find(Uri url) => Match(url)?.Site;

    /// <summary>A site's address as this environment configures it (<c>sites.list</c>): no origin and no aliases when none are configured.</summary>
    SiteAddress AddressOf(string siteId) => new(null, [], false);

    /// <summary>Whether any site has an origin (a miss then names the host; otherwise the host has none configured).</summary>
    bool Configured => true;
}

/// <summary>
/// A served site a URL's host names, whether it named it by an alias (which redirects to the origin), and with a host per
/// locale the locale whose origin or alias the host is (null otherwise, and when no origin names the host).
/// </summary>
public sealed record SiteMatch(SiteDefinition Site, bool Alias, string? Locale = null);

/// <summary>
/// Where a site is public in this environment: its origin (<c>https://www.example.com</c>, or null), the other host names
/// it answers on (which redirect to the origin), and whether search engines may index it. With a host per locale
/// (<see cref="PerLocale"/>), each locale's own origin and aliases are in <see cref="Locales"/>, and <see cref="Origin"/>
/// is the default locale's.
/// </summary>
public sealed record SiteAddress(string? Origin, IReadOnlyList<string> Aliases, bool Indexable)
{
    /// <summary>Each locale's origin and aliases, for a site with a host per locale; empty otherwise.</summary>
    public IReadOnlyDictionary<string, LocaleAddress> Locales { get; init; } = new Dictionary<string, LocaleAddress>(StringComparer.Ordinal);

    /// <summary>Whether each locale has its own host (the site's URL strategy is a host per locale).</summary>
    public bool PerLocale { get; init; }

    /// <summary>A locale's origin: its own with a host per locale, else the site's; null when none is configured.</summary>
    public string? OriginOf(string locale) => PerLocale ? Locales.GetValueOrDefault(locale)?.Origin : Origin;

    /// <summary>
    /// Where the site is previewed, with <c>{token}</c> where a preview token goes (<c>Aronia:Sites:{site}:PreviewUrl</c>, else
    /// its origin with the standard route; with a host per locale the default locale's): an absolute URL, or the standard
    /// route alone for a site the host renders on the CMS's address (open it there). Null when the site has no preview.
    /// </summary>
    public string? Preview { get; init; }

    /// <summary>A locale's preview template: its own with a host per locale, else the site's.</summary>
    public string? PreviewOf(string locale) => PerLocale ? Locales.GetValueOrDefault(locale)?.Preview : Preview;

    /// <summary>Each of the site's locales that has a preview, with its template (<c>previews</c> on <c>sites.list</c>).</summary>
    public IReadOnlyDictionary<string, string> Previews(IEnumerable<string> locales) =>
        locales.Select(l => (Locale: l, Preview: PreviewOf(l))).Where(p => p.Preview is not null).ToDictionary(p => p.Locale, p => p.Preview!, StringComparer.Ordinal);

    /// <summary>A preview template with the token in it.</summary>
    public static string PreviewUrl(string template, string token)
    {
        ArgumentNullException.ThrowIfNull(template);
        return template.Replace("{token}", Uri.EscapeDataString(token), StringComparison.Ordinal);
    }

    /// <summary>Each of the site's locales that has an origin, with it (<c>origins</c> on <c>GET /sites</c>).</summary>
    public IReadOnlyDictionary<string, string> Origins(IEnumerable<string> locales) =>
        locales.Select(l => (Locale: l, Origin: OriginOf(l))).Where(p => p.Origin is not null).ToDictionary(p => p.Locale, p => p.Origin!, StringComparer.Ordinal);

    /// <summary>A path on an origin; a URL, or a path without an origin, as it is.</summary>
    public static string Absolute(string path, string? origin)
    {
        ArgumentNullException.ThrowIfNull(path);
        return origin is null || HasScheme(path) ? path : origin.TrimEnd('/') + (path.StartsWith('/') ? path : "/" + path);
    }

    private static bool HasScheme(string url)
    {
        var colon = url.IndexOf(':', StringComparison.Ordinal);
        return colon > 0 && char.IsAsciiLetter(url[0]) && url.AsSpan(0, colon).IndexOfAnyExcept(s_schemeCharacters) < 0;
    }

    private static readonly System.Buffers.SearchValues<char> s_schemeCharacters =
        System.Buffers.SearchValues.Create("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789+.-");
}

/// <summary>A locale's origin (null when none is configured) and aliases, for a site with a host per locale, and where it is previewed.</summary>
public sealed record LocaleAddress(string? Origin, IReadOnlyList<string> Aliases)
{
    /// <summary>The locale's preview template, as <see cref="SiteAddress.Preview"/>.</summary>
    public string? Preview { get; init; }
}

/// <summary>
/// Paths and URLs where operation input names an entry (docs/spec/06-api.md): <c>/docs/routes</c>,
/// <c>docs:/en/routes</c> or <c>https://example.com/docs/routes</c> become the id of the page published there, before
/// the input is bound, so every surface (HTTP, MCP, the CLI) takes them. A bare path is looked up in each served site the actor reads
/// (it must match in exactly one); a site's path in that site; a URL in the site whose origin or aliases name its host. On
/// a site with a host per locale a path names no locale: a URL's host gives it (its locale's origin or alias), so does
/// <c>site:locale:/path</c>, and a bare or site path is looked up in every locale (it must name one page). Only
/// published routes count.
/// </summary>
public static class EntryAliases
{
    /// <summary>Whether a reference is written as a path or URL rather than an id.</summary>
    public static bool IsAlias(string text) =>
        text.StartsWith('/') || text.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || text.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
        || SitePath(text) is not null;

    /// <summary>
    /// <c>main:/en/news</c>: a site id, a colon and a path; or <c>main:nb:/nyheter</c>, with the locale between them (for a
    /// site with a host per locale, where the path doesn't say its locale).
    /// </summary>
    private static (string Site, string? Locale, string Path)? SitePath(string text)
    {
        var colon = text.IndexOf(":/", StringComparison.Ordinal);
        if (colon <= 0 || !char.IsAsciiLetter(text[0]) || text.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        var head = text[..colon].Split(':');
        static bool Name(string part) => part.Length > 0 && part.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
        return head.Length switch
        {
            1 when Name(head[0]) => (head[0], null, text[(colon + 1)..]),
            2 when Name(head[0]) && Name(head[1]) => (head[0], head[1], text[(colon + 1)..]),
            _ => null,
        };
    }

    public static async ValueTask ResolveAsync(IStorage storage, SchemaRegistry registry, Actor actor, IUrlSites? hosts, JsonElement schema, JsonObject input, CancellationToken ct)
    {
        var aliases = InputBinding.EntryRefs(schema, input).Where(r => IsAlias(r.Text)).ToList();
        if (aliases.Count == 0)
        {
            return;
        }
        // A site the actor doesn't read isn't there (docs/spec/09-security.md#grant-limits-m21).
        var sites = registry.ServedSites.Where(s => actor.ReadsSite(s.Id)).ToList();
        await using var session = await storage.BeginReadAsync(ct).ConfigureAwait(false);
        foreach (var (text, replace) in aliases)
        {
            replace((await ResolveAsync(session.Content, sites, registry.ServedSites.Count == 1, hosts, text, ct).ConfigureAwait(false)).ToString());
        }
    }

    private static async ValueTask<Guid> ResolveAsync(IContentStore content, IReadOnlyList<SiteDefinition> readable, bool only, IUrlSites? hosts, string text, CancellationToken ct)
    {
        var sites = readable;
        string? locale = null;
        var path = text;
        if (SitePath(text) is var (siteId, siteLocale, sitePath))
        {
            var site = readable.FirstOrDefault(s => s.Id == siteId) ?? throw Fail.Usage(UsageReason.BadRef, $"This host serves no site '{siteId}', so '{text}' names no entry.",
                $"The sites are: {string.Join(", ", readable.Select(s => s.Id))}.");
            if (siteLocale is not null && !site.Locales.Contains(siteLocale))
            {
                throw Fail.Usage(UsageReason.BadRef, $"'{siteLocale}' isn't a locale of '{siteId}', so '{text}' names no entry.", $"Its locales are: {string.Join(", ", site.Locales)}.");
            }
            sites = [site];
            locale = siteLocale;
            path = sitePath;
        }
        else if (!text.StartsWith('/'))
        {
            if (!RequestUrl.TryParse(text, out var url))
            {
                throw Fail.Usage(UsageReason.BadRef, $"'{text}' isn't a URL.", "Name the entry by its id, its path (/docs/routes) or its full URL.");
            }
            // A host that serves one site takes any host name for it.
            var named = hosts?.Match(url) ?? (only && sites.Count == 1 ? new SiteMatch(sites[0], false) : null);
            var match = named is not null && readable.Any(s => s.Id == named.Site.Id) ? named
                : throw Fail.Usage(UsageReason.BadRef, $"No site of this host answers on '{url.Authority}', so '{text}' names no entry.",
                    "Use the entry's id or path, or configure the site's origin (Aronia:Sites:{site}:Origin) or aliases.");
            if (!match.Site.PathsNameLocale && match.Locale is null)
            {
                throw Fail.Usage(UsageReason.BadRef, $"'{match.Site.Id}' serves each locale on its own host, and no locale's origin here is '{url.Authority}', so '{text}' names no entry.",
                    $"Use the entry's id, {match.Site.Id}:{{locale}}:/path, or set the locale's origin (Aronia:Sites:{match.Site.Id}:Locales:{{locale}}:Origin).");
            }
            sites = [match.Site];
            locale = match.Locale;
            path = Uri.UnescapeDataString(url.AbsolutePath);
        }
        var normalized = RoutePaths.Normalize(path) ?? path;
        var found = new List<(string Site, string Locale, Guid Entry)>();
        foreach (var site in sites)
        {
            // A path names its locale by its prefix; with a host per locale, each locale's is looked at unless one was named.
            foreach (var candidate in locale is not null ? [locale] : site.LocalesOfPath(normalized))
            {
                var holder = (await content.FindRouteHoldersAsync(site.Id, candidate, normalized, ct).ConfigureAwait(false)).FirstOrDefault();
                if (holder is not null && !found.Any(f => f.Site == site.Id && f.Entry == holder.EntryId))
                {
                    found.Add((site.Id, candidate, holder.EntryId));
                }
            }
        }
        return found.Count switch
        {
            1 => found[0].Entry,
            0 => throw Fail.NotFound(NotFoundReason.Route, $"No page is published at '{text}'.", "Use the entry's id, or the path of a published page."),
            _ => throw Fail.Usage(UsageReason.BadRef, $"'{text}' is a page in several {(found.Select(f => f.Site).Distinct().Count() > 1 ? "sites" : "locales")} ({string.Join(", ", found.Select(f => $"{f.Site} {f.Locale}"))}).",
                "Use the page's full URL, site:locale:/path, or its id."),
        };
    }
}
