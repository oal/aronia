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
    /// <c>GET /resolve?url=</c> picks the site by its host.
    /// </summary>
    public string? Origin { get; set; }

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
}

/// <summary>A served site a URL's host names, and whether it named it by an alias (which redirects to the origin).</summary>
public sealed record SiteMatch(SiteDefinition Site, bool Alias);

/// <summary>
/// Where each served site is public in this environment (<c>Aronia:Sites:{site}:Origin</c>, <c>:Aliases</c>,
/// <c>:Indexable</c>; docs/spec/03-content-model.md#sites), and which site a URL belongs to by its host. When no site
/// has an origin and the host serves one site, every host is that site's.
/// </summary>
public sealed class SiteOrigins : IUrlSites
{
    private readonly List<(string Host, int? Port, SiteDefinition Site, bool Alias)> _entries = [];
    private readonly IReadOnlyList<SiteDefinition> _served;
    private readonly Dictionary<string, SiteAddress> _addresses = new(StringComparer.Ordinal);
    private readonly bool _indexableByDefault;

    public SiteOrigins(IOptions<AroniaHostOptions> options, SchemaRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(registry);
        _served = registry.ServedSites;
        _indexableByDefault = options.Value.EnvironmentKind == EnvironmentKind.Production;
        if (Problems(options.Value.Sites) is { Count: > 0 } problems)
        {
            throw new InvalidOperationException(string.Join(" ", problems));
        }
        foreach (var (siteId, site) in options.Value.Sites)
        {
            var served = registry.FindServedSite(siteId)
                ?? throw new InvalidOperationException($"Aronia:Sites names '{siteId}', which this host doesn't serve. The served sites are: {string.Join(", ", _served.Select(s => s.Id))}.");
            string? origin = null;
            if (site.Origin is { } text && ParseOrigin(text) is { } parsed)
            {
                origin = parsed.Origin;
                _entries.Add((parsed.Host, parsed.Port, served, false));
            }
            var aliases = new List<string>();
            foreach (var name in site.Aliases)
            {
                var (host, port) = Parse(name)!.Value;
                if (!_entries.Any(e => e.Host == host && e.Port == port))
                {
                    _entries.Add((host, port, served, true));
                    aliases.Add(name.Trim());
                }
            }
            _addresses[served.Id] = new SiteAddress(origin, aliases, site.Indexable ?? _indexableByDefault);
        }
    }

    /// <summary>A site's origin, aliases and whether it may be indexed, as this environment configures them.</summary>
    public SiteAddress AddressOf(string siteId) => _addresses.TryGetValue(siteId, out var address) ? address : new SiteAddress(null, [], _indexableByDefault);

    /// <summary>Whether any site has an origin.</summary>
    public bool Configured => _entries.Count > 0;

    /// <summary>The served site whose origin or aliases match the URL's host (and port), or null.</summary>
    public SiteDefinition? Find(Uri url) => Match(url)?.Site;

    /// <summary>The served site whose origin or aliases match the URL's host (and port), and whether by an alias; or null.</summary>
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
        return entry.Site is null ? null : new SiteMatch(entry.Site, entry.Alias);
    }

    /// <summary>
    /// The configuration problems of <c>Aronia:Sites</c> that need no schema: an origin or alias that isn't one, a path in an
    /// origin, aliases without an origin, an alias that is the origin, and a host given to two sites.
    /// </summary>
    internal static List<string> Problems(IReadOnlyDictionary<string, AroniaSiteOptions> sites)
    {
        var problems = new List<string>();
        var taken = new Dictionary<(string Host, int? Port), string>();
        void Take(string site, string name, string host, int? port)
        {
            if (taken.TryGetValue((host, port), out var other))
            {
                if (other != site)
                {
                    problems.Add($"Aronia:Sites gives the host '{name}' to both '{other}' and '{site}'.");
                }
                return;
            }
            taken[(host, port)] = site;
        }
        foreach (var (site, options) in sites)
        {
            (string Origin, string Host, int? Port)? origin = null;
            if (options.Origin is { } text)
            {
                origin = ParseOrigin(text);
                if (origin is null)
                {
                    problems.Add(Uri.TryCreate(text.Trim(), UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && uri.AbsolutePath != "/"
                        ? $"Aronia:Sites:{site}:Origin is '{text}', which has a path ('{uri.AbsolutePath}'). An origin is a scheme, a host and an optional port: a site lives at the root of its origin."
                        : $"Aronia:Sites:{site}:Origin is '{text}', which isn't an origin: give the scheme and the host (and a port if it isn't the scheme's), such as https://www.example.com or http://localhost:3000.");
                }
                else
                {
                    Take(site, text.Trim(), origin.Value.Host, origin.Value.Port);
                }
            }
            if (options.Aliases.Count > 0 && options.Origin is null)
            {
                problems.Add($"Aronia:Sites:{site}:Aliases is set, but Aronia:Sites:{site}:Origin isn't: an alias redirects to the origin. Set the origin.");
            }
            foreach (var name in options.Aliases)
            {
                if (Parse(name) is not { } alias)
                {
                    problems.Add($"Aronia:Sites:{site}:Aliases has '{name}', which isn't a host name (with an optional port), such as example.com or www.example.org:8443.");
                    continue;
                }
                if (origin is { } o && MatchesOrigin(o, alias))
                {
                    problems.Add($"Aronia:Sites:{site}:Aliases has '{name}', which is the origin's host ({o.Origin}): a URL on it would redirect to itself. Remove it from the aliases.");
                    continue;
                }
                Take(site, name.Trim(), alias.Host, alias.Port);
            }
        }
        return problems;
    }

    /// <summary>
    /// Whether an alias names the origin itself: the same host, and no port, or the port the origin is on (its own, or
    /// its scheme's default when it names none). <see cref="Match"/> prefers a name with a port, so such an alias would
    /// win over the origin and redirect a URL to itself.
    /// </summary>
    private static bool MatchesOrigin((string Origin, string Host, int? Port) origin, (string Host, int? Port) alias) =>
        origin.Host == alias.Host && (alias.Port is null || alias.Port == (origin.Port ?? new Uri(origin.Origin).Port));

    /// <summary>The keys a site's section takes (<c>Aronia:Sites:{site}:…</c>).</summary>
    internal static readonly string[] SiteKeys = ["Origin", "Aliases", "Indexable"];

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
