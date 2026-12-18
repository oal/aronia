using Microsoft.Extensions.Options;
using Aronia.Content;
using Aronia.Schema;

namespace Aronia.AspNetCore;

/// <summary>
/// A served site's options under <c>Aronia:Sites:{site}</c>: where it is public in this environment. Host names are per
/// environment, so they live in configuration, never in the database or the site's code
/// (docs/adr/0029-site-host-names-in-configuration.md).
/// </summary>
public sealed class AroniaSiteOptions
{
    /// <summary>
    /// The site's origin: a scheme, a host and an optional port, no path (<c>https://www.example.com</c>,
    /// <c>http://localhost:3000</c>). Front ends build absolute URLs from it (<c>GET /sites</c>), and
    /// <c>GET /resolve?url=</c> picks the site by its host. A site with a host per locale has none: each locale has its
    /// own (<see cref="Locales"/>). An empty value is none, as for <c>PreviewUrl</c> (a deploy's template can leave it empty).
    /// </summary>
    public string? Origin { get; set => field = string.IsNullOrWhiteSpace(value) ? null : value; }

    /// <summary>
    /// Other host names the site answers on (<c>example.com</c>, <c>www.example.org:8443</c>): a URL on one resolves to a
    /// redirect to the same path on the origin. A name without a port matches the host on any port; one with a port, only
    /// that port (the scheme's default when the URL has none). Aliases need an origin.
    /// </summary>
    public List<string> Aliases { get; set; } = [];

    /// <summary>
    /// Whether search engines may index the site (front ends write <c>robots.txt</c> and <c>noindex</c> from it). Unset: true
    /// in a production environment, false in every other.
    /// </summary>
    public bool? Indexable { get; set; }

    /// <summary>
    /// Where the admin, MCP, the CLI and the assistant open a preview of the site: an origin (<c>https://preview.example.com</c>),
    /// to which the standard route <c>/__aronia/preview?path=/#token={token}</c> is added, or a URL with <c>{token}</c> where the
    /// preview token goes. Unset: the site's origin with the standard route; without an origin, the site has no preview. With a
    /// host per locale, the default of every locale's (<see cref="AroniaSiteLocaleOptions.PreviewUrl"/>). Empty or blank is unset.
    /// </summary>
    public string? PreviewUrl { get; set => field = string.IsNullOrWhiteSpace(value) ? null : value; }

    /// <summary>
    /// Per locale, for a site with a host per locale (<c>UrlStrategy.HostPerLocale</c>) only: each locale's origin and
    /// aliases (<c>Aronia:Sites:{site}:Locales:{locale}:Origin</c>, <c>:Aliases</c>), in place of the site's.
    /// </summary>
    public Dictionary<string, AroniaSiteLocaleOptions> Locales { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>
/// A locale's options under <c>Aronia:Sites:{site}:Locales:{locale}</c>, for a site with a host per locale: the host the
/// locale is public on and other host names that redirect there.
/// </summary>
public sealed class AroniaSiteLocaleOptions
{
    /// <summary>The locale's origin (<c>https://www.example.no</c>): a scheme, a host and an optional port, no path. Empty is none.</summary>
    public string? Origin { get; set => field = string.IsNullOrWhiteSpace(value) ? null : value; }

    /// <summary>Other host names the locale answers on, each redirecting to the same path on the locale's origin.</summary>
    public List<string> Aliases { get; set; } = [];

    /// <summary>
    /// Where the locale is previewed, in place of the site's <see cref="AroniaSiteOptions.PreviewUrl"/>: an origin (the standard
    /// route is added) or a URL with <c>{token}</c>. Unset (empty or blank): the site's, else the locale's origin with the standard route.
    /// </summary>
    public string? PreviewUrl { get; set => field = string.IsNullOrWhiteSpace(value) ? null : value; }
}

/// <summary>
/// Where each served site is public in this environment (<c>Aronia:Sites:{site}:Origin</c>, <c>:Aliases</c>,
/// <c>:Indexable</c>, <c>:PreviewUrl</c>, and for a host per locale <c>:Locales:{locale}:Origin</c>, <c>:Aliases</c> and <c>:PreviewUrl</c>;
/// docs/spec/03-content-model.md#sites), and which site (and, with a host per locale, which locale) a URL belongs to by
/// its host. When no site has an origin and the host serves one site, every host is that site's (and names no locale).
/// </summary>
public sealed class SiteOrigins : IUrlSites
{
    private readonly List<(string Host, int? Port, SiteDefinition Site, bool Alias, string? Locale)> _entries = [];
    private readonly IReadOnlyList<SiteDefinition> _served;
    private readonly Dictionary<string, SiteAddress> _addresses = new(StringComparer.Ordinal);
    private readonly bool _indexableByDefault;

    public SiteOrigins(IOptions<AroniaHostOptions> options, SchemaRegistry registry) : this(options, registry, null, null)
    {
    }

    /// <param name="rendered">The site this host renders itself (<c>AddRazorSite</c>), which previews on the CMS's address when it has no origin.</param>
    /// <param name="cms">The CMS's origin, for that preview.</param>
    internal SiteOrigins(IOptions<AroniaHostOptions> options, SchemaRegistry registry, RenderedSite? rendered, ICmsOrigin? cms)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(registry);
        _served = registry.ServedSites;
        _indexableByDefault = options.Value.EnvironmentKind == EnvironmentKind.Production;
        // The keys a site's URL strategy doesn't take first: they say more than the checks of the values under them.
        foreach (var (siteId, site) in options.Value.Sites)
        {
            var served = registry.FindServedSite(siteId)
                ?? throw new InvalidOperationException($"Aronia:Sites names '{siteId}', which this host doesn't serve. The served sites are: {string.Join(", ", _served.Select(s => s.Id))}.");
            if (StrategyProblems(served, site, options.Value.EnvironmentKind) is { Count: > 0 } wrong)
            {
                throw new InvalidOperationException(string.Join(" ", wrong));
            }
        }
        if (Problems(options.Value.Sites) is { Count: > 0 } problems)
        {
            throw new InvalidOperationException(string.Join(" ", problems));
        }
        // A site this host renders and that has no origin answers on the CMS's address: its preview is there too (the CMS's
        // configured origin, else wherever the CMS is opened, which a relative route leaves to whoever opens it).
        var renders = rendered is not null && !options.Value.SiteOnly;
        var cmsOrigin = Uri.TryCreate(cms?.Configured, UriKind.Absolute, out var cmsUrl) && cmsUrl.Scheme is "http" or "https" ? $"{cmsUrl.Scheme}://{cmsUrl.Authority}" : null;
        string? PreviewOf(SiteDefinition site, string? configured, string? origin) =>
            configured is { Length: > 0 } ? PreviewTemplate(configured)
            : origin is not null ? origin + PreviewRoute
            : renders && rendered!.Renders(site.Id) ? cmsOrigin + PreviewRoute
            : null;
        foreach (var served in _served)
        {
            var site = options.Value.Sites.GetValueOrDefault(served.Id) ?? new AroniaSiteOptions();
            var indexable = site.Indexable ?? _indexableByDefault;
            if (served.UrlStrategy == UrlStrategy.HostPerLocale)
            {
                var locales = new Dictionary<string, LocaleAddress>(StringComparer.Ordinal);
                foreach (var locale in served.Locales)
                {
                    var configured = site.Locales.GetValueOrDefault(locale);
                    var address = Add(served, locale, configured?.Origin, configured?.Aliases ?? []);
                    locales[locale] = address with { Preview = PreviewOf(served, configured?.PreviewUrl is { Length: > 0 } own ? own : site.PreviewUrl, address.Origin) };
                }
                _addresses[served.Id] = new SiteAddress(locales[served.DefaultLocale].Origin, [], indexable)
                {
                    Locales = locales, PerLocale = true, Preview = locales[served.DefaultLocale].Preview,
                };
            }
            else
            {
                var address = Add(served, null, site.Origin, site.Aliases);
                _addresses[served.Id] = new SiteAddress(address.Origin, address.Aliases, indexable) { Preview = PreviewOf(served, site.PreviewUrl, address.Origin) };
            }
        }
    }

    /// <summary>The standard preview route a front end serves (<c>@aronia-cms/preview</c>, <c>Aronia.Razor</c>), with <c>{token}</c> where the token goes.</summary>
    internal const string PreviewRoute = RenderedSite.Path + "/preview?path=/#token={token}";

    /// <summary>
    /// A configured preview address as a template with <c>{token}</c>: an origin gets the standard route; a URL with
    /// <c>{token}</c> stays as it is. Null when it is neither (an absolute http(s) URL without user info).
    /// </summary>
    internal static string? PreviewTemplate(string text)
    {
        var trimmed = text?.Trim() ?? "";
        if (ParseOrigin(trimmed) is { } origin)
        {
            return origin.Origin + PreviewRoute;
        }
        return trimmed.Contains("{token}", StringComparison.Ordinal) && Uri.TryCreate(trimmed.Replace("{token}", "t", StringComparison.Ordinal), UriKind.Absolute, out var uri)
            && uri.Scheme is "http" or "https" && uri.HostNameType != UriHostNameType.Unknown && uri.UserInfo.Length == 0
            ? trimmed
            : null;
    }

    /// <summary>Adds an origin and its aliases (a site's, or with a host per locale a locale's) to the hosts URLs are matched on.</summary>
    private LocaleAddress Add(SiteDefinition site, string? locale, string? originText, IReadOnlyList<string> aliasNames)
    {
        string? origin = null;
        if (originText is { } text && ParseOrigin(text) is { } parsed)
        {
            origin = parsed.Origin;
            _entries.Add((parsed.Host, parsed.Port, site, false, locale));
        }
        var aliases = new List<string>();
        foreach (var name in aliasNames)
        {
            var (host, port) = Parse(name)!.Value;
            if (!_entries.Any(e => e.Host == host && e.Port == port))
            {
                _entries.Add((host, port, site, true, locale));
                aliases.Add(name.Trim());
            }
        }
        return new LocaleAddress(origin, aliases);
    }

    /// <summary>A site's origin, aliases and whether it may be indexed, as this environment configures them.</summary>
    public SiteAddress AddressOf(string siteId) => _addresses.TryGetValue(siteId, out var address) ? address : new SiteAddress(null, [], _indexableByDefault);

    /// <summary>Whether any site has an origin.</summary>
    public bool Configured => _entries.Count > 0;

    /// <summary>The served site whose origin or aliases match the URL's host (and port), or null.</summary>
    public SiteDefinition? Find(Uri url) => Match(url)?.Site;

    /// <summary>
    /// The served site whose origin or aliases match the URL's host (and port), whether by an alias, and with a host per
    /// locale the locale whose host it is; or null.
    /// </summary>
    public SiteMatch? Match(Uri url)
    {
        ArgumentNullException.ThrowIfNull(url);
        if (!Configured)
        {
            return _served.Count == 1 ? new SiteMatch(_served[0], false) : null;
        }
        var host = Normalize(url.IdnHost);
        var port = url.Port;
        // A name with a port wins over the same name without one.
        var entry = _entries.FirstOrDefault(e => e.Host == host && e.Port == port);
        if (entry.Site is null)
        {
            entry = _entries.FirstOrDefault(e => e.Host == host && e.Port is null);
        }
        return entry.Site is null ? null : new SiteMatch(entry.Site, entry.Alias, entry.Locale);
    }

    /// <summary>
    /// The configuration problems that need the site's URL strategy: with a host per locale, a site-level origin or aliases
    /// (each locale has its own), a locale the site doesn't have, and outside development and test a locale without an
    /// origin; with any other strategy, per-locale settings.
    /// </summary>
    internal static List<string> StrategyProblems(SiteDefinition site, AroniaSiteOptions options, EnvironmentKind environment)
    {
        var problems = new List<string>();
        var prefix = $"Aronia:Sites:{site.Id}";
        if (site.UrlStrategy != UrlStrategy.HostPerLocale)
        {
            if (options.Locales.Count > 0)
            {
                problems.Add($"{prefix}:Locales is set, but '{site.Id}' doesn't serve each locale on its own host (its URL strategy is {System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(site.UrlStrategy.ToString())}): set {prefix}:Origin and :Aliases instead.");
            }
            return problems;
        }
        if (options.Origin is not null || options.Aliases.Count > 0)
        {
            problems.Add($"{prefix}:Origin and :Aliases aren't used: '{site.Id}' serves each locale on its own host. Set {prefix}:Locales:{{locale}}:Origin (and :Aliases) for each of {string.Join(", ", site.Locales)}.");
        }
        foreach (var locale in options.Locales.Keys.Where(l => !site.Locales.Contains(l)))
        {
            problems.Add($"{prefix}:Locales names '{locale}', which isn't a locale of '{site.Id}' ({string.Join(", ", site.Locales)}).");
        }
        if (environment is not (EnvironmentKind.Development or EnvironmentKind.Test))
        {
            var missing = site.Locales.Where(l => options.Locales.GetValueOrDefault(l)?.Origin is null).ToList();
            if (missing.Count > 0)
            {
                problems.Add($"'{site.Id}' serves each locale on its own host, and {string.Join(", ", missing)} {(missing.Count == 1 ? "has" : "have")} none here: set {prefix}:Locales:{missing[0]}:Origin (such as https://www.example.com) for every locale outside development and test.");
            }
        }
        return problems;
    }

    /// <summary>
    /// The configuration problems of <c>Aronia:Sites</c> that need no schema: an origin or alias that isn't one, a path in an
    /// origin, aliases without an origin, an alias that is the origin, and a host given twice (to two sites, or to two
    /// locales of a site with a host per locale).
    /// </summary>
    internal static List<string> Problems(IReadOnlyDictionary<string, AroniaSiteOptions> sites)
    {
        var problems = new List<string>();
        // A name without a port matches its host on any port, and an origin without one is on its scheme's default port,
        // so a port-less name and the same host with the default port named overlap: Match prefers the name with the port,
        // which would take the other's URLs (an alias example.com:443 beside the origin https://example.com sends every
        // request for the origin to the alias's owner). Other ports are distinct names (Match prefers the exact port).
        var taken = new List<(string Host, int? Port, int[] Defaults, string Owner)>();
        void Take(string owner, string name, string host, int? port, int[] defaults)
        {
            foreach (var other in taken)
            {
                if (other.Host != host || !(other.Port == port || (other.Port is null && port is { } p && other.Defaults.Contains(p))
                    || (port is null && other.Port is { } q && defaults.Contains(q))))
                {
                    continue;
                }
                if (other.Owner != owner)
                {
                    problems.Add($"Aronia:Sites gives the host '{name}' to both '{other.Owner}' and '{owner}'.");
                }
                return;
            }
            taken.Add((host, port, defaults, owner));
        }
        void Check(string owner, string key, string? originText, IReadOnlyList<string> aliasNames, string? preview)
        {
            if (preview is { Length: > 0 } && PreviewTemplate(preview) is null)
            {
                problems.Add($"{key}:PreviewUrl is '{preview}', which is neither an origin (such as https://preview.example.com, to which the standard route {PreviewRoute} is added) " +
                    "nor an http(s) URL with {token} where the preview token goes (such as https://preview.example.com/preview#token={token}).");
            }
            (string Origin, string Host, int? Port)? origin = null;
            if (originText is { } text)
            {
                origin = ParseOrigin(text);
                if (origin is null)
                {
                    problems.Add(Uri.TryCreate(text.Trim(), UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && uri.AbsolutePath != "/"
                        ? $"{key}:Origin is '{text}', which has a path ('{uri.AbsolutePath}'). An origin is a scheme, a host and an optional port: a site lives at the root of its origin."
                        : $"{key}:Origin is '{text}', which isn't an origin: give the scheme and the host (and a port if it isn't the scheme's), such as https://www.example.com or http://localhost:3000.");
                }
                else
                {
                    Take(owner, text.Trim(), origin.Value.Host, origin.Value.Port, [new Uri(origin.Value.Origin).Port]);
                }
            }
            if (aliasNames.Count > 0 && originText is null)
            {
                problems.Add($"{key}:Aliases is set, but {key}:Origin isn't: an alias redirects to the origin. Set the origin.");
            }
            foreach (var name in aliasNames)
            {
                if (Parse(name) is not { } alias)
                {
                    problems.Add($"{key}:Aliases has '{name}', which isn't a host name (with an optional port), such as example.com or www.example.org:8443.");
                    continue;
                }
                if (origin is { } o && MatchesOrigin(o, alias))
                {
                    problems.Add($"{key}:Aliases has '{name}', which is the origin's host ({o.Origin}): a URL on it would redirect to itself. Remove it from the aliases.");
                    continue;
                }
                Take(owner, name.Trim(), alias.Host, alias.Port, [80, 443]);
            }
        }
        foreach (var (site, options) in sites)
        {
            Check(site, $"Aronia:Sites:{site}", options.Origin, options.Aliases, options.PreviewUrl);
            foreach (var (locale, localeOptions) in options.Locales)
            {
                Check($"{site}:{locale}", $"Aronia:Sites:{site}:Locales:{locale}", localeOptions.Origin, localeOptions.Aliases, localeOptions.PreviewUrl);
            }
        }
        return problems;
    }

    /// <summary>
    /// Whether an alias names the origin itself: the same host, with the port the origin is on (its own, or its scheme's
    /// default when it names none), or without a port beside an origin on its scheme's default port (both match the
    /// origin's URLs). <see cref="Match"/> prefers a name with a port, so such an alias would win over the origin and
    /// redirect a URL to itself. A port-less alias beside an origin on another port (<c>example.com</c> beside
    /// <c>https://example.com:8443</c>) is fine: the origin's URLs name its port, which wins.
    /// </summary>
    private static bool MatchesOrigin((string Origin, string Host, int? Port) origin, (string Host, int? Port) alias) =>
        origin.Host == alias.Host && (alias.Port is null ? origin.Port is null : alias.Port == (origin.Port ?? new Uri(origin.Origin).Port));

    /// <summary>The keys a site's section takes (<c>Aronia:Sites:{site}:…</c>).</summary>
    internal static readonly string[] SiteKeys = ["Origin", "Aliases", "Indexable", "PreviewUrl", "Locales"];

    /// <summary>The keys a locale's section takes (<c>Aronia:Sites:{site}:Locales:{locale}:…</c>).</summary>
    internal static readonly string[] LocaleKeys = ["Origin", "Aliases", "PreviewUrl"];

    /// <summary>
    /// The problems of <c>Aronia:Sites</c> that only the raw configuration shows: a key no site takes (a typo such as
    /// <c>Orgin</c> would otherwise be ignored), and the old <c>Hosts</c>, renamed to <c>Origin</c> and <c>Aliases</c>.
    /// </summary>
    internal static List<string> ConfigurationProblems(Microsoft.Extensions.Configuration.IConfiguration sites)
    {
        var problems = new List<string>();
        foreach (var site in sites.GetChildren())
        {
            foreach (var key in site.GetChildren())
            {
                if (string.Equals(key.Key, "Hosts", StringComparison.OrdinalIgnoreCase))
                {
                    problems.Add($"Aronia:Sites:{site.Key}:Hosts was renamed: set Aronia:Sites:{site.Key}:Origin (where the site is public, such as https://www.example.com) and Aronia:Sites:{site.Key}:Aliases (other host names, which redirect to the origin).");
                }
                else if (!SiteKeys.Contains(key.Key, StringComparer.OrdinalIgnoreCase))
                {
                    problems.Add($"Aronia:Sites:{site.Key}:{key.Key} isn't a setting of a site. A site takes {string.Join(", ", SiteKeys)}.");
                }
                else if (string.Equals(key.Key, "Locales", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var locale in key.GetChildren())
                    {
                        foreach (var setting in locale.GetChildren().Where(k => !LocaleKeys.Contains(k.Key, StringComparer.OrdinalIgnoreCase)))
                        {
                            problems.Add($"Aronia:Sites:{site.Key}:Locales:{locale.Key}:{setting.Key} isn't a setting of a locale. A locale takes {string.Join(", ", LocaleKeys)}.");
                        }
                    }
                }
            }
        }
        return problems;
    }

    /// <summary>
    /// A configured origin as written for front ends (<c>scheme://host[:port]</c>, the host in lower case, no trailing
    /// slash) and the host and port it matches (no port when it is the scheme's default: any port), or null when it
    /// isn't an http or https origin without a path, query, fragment or user.
    /// </summary>
    internal static (string Origin, string Host, int? Port)? ParseOrigin(string text)
    {
        var trimmed = text?.Trim() ?? "";
        if (trimmed.IndexOfAny(['?', '#', '@', ' ', '\\']) >= 0 || !Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https") || uri.HostNameType == UriHostNameType.Unknown || uri.AbsolutePath != "/" || uri.UserInfo.Length > 0)
        {
            return null;
        }
        var host = Normalize(uri.IdnHost);
        var authority = uri.HostNameType == UriHostNameType.IPv6 ? $"[{host.Trim('[', ']')}]" : host;
        return uri.IsDefaultPort ? ($"{uri.Scheme}://{authority}", host, null) : ($"{uri.Scheme}://{authority}:{uri.Port}", host, uri.Port);
    }

    /// <summary>A configured host name as host and optional port, or null when it isn't one (a scheme, a path, a user).</summary>
    internal static (string Host, int? Port)? Parse(string name)
    {
        var text = name?.Trim() ?? "";
        if (text.Length == 0 || text.IndexOfAny(['/', '?', '#', '@', ' ', '\\']) >= 0)
        {
            return null;
        }
        int? port = null;
        var colon = text.LastIndexOf(':');
        if (colon > text.LastIndexOf(']'))
        {
            if (!int.TryParse(text.AsSpan(colon + 1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var p) || p is < 1 or > 65535)
            {
                return null;
            }
            port = p;
            text = text[..colon];
        }
        if (!Uri.TryCreate("http://" + text, UriKind.Absolute, out var uri) || uri.HostNameType == UriHostNameType.Unknown || !uri.IsDefaultPort)
        {
            return null;
        }
        return (Normalize(uri.IdnHost), port);
    }

    private static string Normalize(string host) => host.TrimEnd('.').ToLowerInvariant();
}
