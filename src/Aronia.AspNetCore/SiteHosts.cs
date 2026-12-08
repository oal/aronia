using Microsoft.Extensions.Options;
using Aronia.Schema;

namespace Aronia.AspNetCore;

/// <summary>A served site's options under <c>Aronia:Sites:{site}</c>.</summary>
public sealed class AroniaSiteOptions
{
    /// <summary>
    /// The host names the site answers on (<c>example.com</c>, <c>www.example.com</c>, <c>localhost:3000</c>): what
    /// <c>GET /resolve?url=</c> picks the site by. A name without a port matches the host on any port; one with a port,
    /// only that port (the scheme's default when the URL has none). Host names are per environment, so they live in
    /// configuration rather than in the site's code.
    /// </summary>
    public List<string> Hosts { get; set; } = [];
}

/// <summary>
/// Which served site a URL belongs to, by its host (<c>Aronia:Sites:{site}:Hosts</c>; docs/spec/06-api.md). When no
/// site has host names and the host serves one site, every host is that site's.
/// </summary>
public sealed class SiteHosts : Aronia.Content.IUrlSites
{
    private readonly List<(string Host, int? Port, SiteDefinition Site)> _entries = [];
    private readonly IReadOnlyList<SiteDefinition> _served;
    private readonly Dictionary<string, List<string>> _names = new(StringComparer.Ordinal);

    public SiteHosts(IOptions<AroniaHostOptions> options, SchemaRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(registry);
        _served = registry.ServedSites;
        foreach (var (siteId, site) in options.Value.Sites)
        {
            var served = registry.FindServedSite(siteId)
                ?? throw new InvalidOperationException($"Aronia:Sites names '{siteId}', which this host doesn't serve. The served sites are: {string.Join(", ", _served.Select(s => s.Id))}.");
            foreach (var name in site.Hosts)
            {
                var (host, port) = Parse(name) ?? throw new InvalidOperationException(
                    $"Aronia:Sites:{siteId}:Hosts has '{name}', which isn't a host name (with an optional port), such as www.example.com or localhost:3000.");
                if (_entries.FirstOrDefault(e => e.Host == host && e.Port == port) is { Site: not null } taken && taken.Site.Id != served.Id)
                {
                    throw new InvalidOperationException($"Aronia:Sites gives the host '{name}' to both '{taken.Site.Id}' and '{served.Id}'.");
                }
                _entries.Add((host, port, served));
                (_names.TryGetValue(served.Id, out var names) ? names : _names[served.Id] = []).Add(name.Trim());
            }
        }
    }

    /// <summary>The host names configured for a site (<c>Aronia:Sites:{site}:Hosts</c>), as written there.</summary>
    public IReadOnlyList<string> HostsOf(string siteId) => _names.TryGetValue(siteId, out var names) ? names : [];

    /// <summary>Whether any site has host names.</summary>
    public bool Configured => _entries.Count > 0;

    /// <summary>The served site whose host names match the URL's host (and port), or null.</summary>
    public SiteDefinition? Find(Uri url)
    {
        ArgumentNullException.ThrowIfNull(url);
        if (!Configured)
        {
            return _served.Count == 1 ? _served[0] : null;
        }
        var host = Normalize(url.IdnHost);
        var port = url.Port;
        // A name with a port wins over the same name without one.
        return _entries.FirstOrDefault(e => e.Host == host && e.Port == port).Site
            ?? _entries.FirstOrDefault(e => e.Host == host && e.Port is null).Site;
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
