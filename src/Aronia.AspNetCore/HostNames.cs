using System.Globalization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Matching;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Aronia.Operations.Entries;
using Aronia.Schema;

namespace Aronia.AspNetCore;

/// <summary>
/// The origin people open the CMS at: <c>Aronia:Admin:Origin</c>, else <c>Aronia:Identity:Issuer</c>; null when neither is set.
/// <c>AddIdentity()</c> and <c>AddAdmin()</c> answer it from their options, which code may set too.
/// </summary>
internal interface ICmsOrigin
{
    string? Configured { get; }

    /// <summary>The issuer, whose name sign-in, its links and the OAuth metadata are at: it answers too where it isn't the origin's.</summary>
    string? Issuer { get; }
}

internal sealed class ConfiguredCmsOrigin(IConfiguration configuration) : ICmsOrigin
{
    public string? Configured => configuration["Aronia:Admin:Origin"] is { Length: > 0 } origin ? origin : Issuer;

    public string? Issuer => configuration["Aronia:Identity:Issuer"];
}

/// <summary>That this host renders a site itself (<c>AddRazorSite</c>), and which: one by id, or every site it serves.</summary>
internal sealed record RenderedSite(string? Site)
{
    /// <summary>The front end's own addresses, where no page can be.</summary>
    public const string Path = "/__aronia";

    public bool Renders(string siteId) => Site is null || Site == siteId;
}

/// <summary>An endpoint of the CMS: the Authoring API, the Query API, the admin, sign-in, MCP and the health checks.</summary>
internal sealed record CmsSurface(bool Health = false);

/// <summary>An endpoint of the site this host renders.</summary>
internal sealed record SiteSurface;

/// <summary>What answers at a request's host name, of a host that renders a site.</summary>
/// <param name="Cms">The CMS's APIs, the admin, sign-in and MCP, at their own addresses: no page can be at one there.</param>
/// <param name="Site">The site's pages.</param>
/// <param name="Health">The health checks at <c>/health</c>.</param>
internal readonly record struct Surfaces(bool Cms, bool Site, bool Health)
{
    public bool Answers(Endpoint endpoint) =>
        endpoint.Metadata.GetMetadata<CmsSurface>() is { } surface ? surface.Health ? Health : Cms : endpoint.Metadata.GetMetadata<SiteSurface>() is null || Site;
}

/// <summary>
/// Which host name is whose (docs/spec/02-architecture.md#one-process-two-host-names-m19). The CMS's are its origin's and, where
/// the issuer is on another, the issuer's. A site, or a locale of one with a host per locale, shares an address with the CMS when
/// its origin is one of them, or when the host renders the site itself and either has no origin. Where a rendered site has a host
/// name of its own, each answers on its own only: the site's pages never run on the admin's origin, and the CMS's addresses are
/// free for pages on the site's. Host names are compared in their ASCII form, as a browser sends them.
/// </summary>
internal sealed class HostNames : ISharedAddresses
{
    private readonly SiteOrigins _origins;
    private readonly SchemaRegistry _registry;
    private readonly RenderedSite? _rendered;
    private readonly bool _siteOnly;
    private readonly IReadOnlyList<(string Origin, string Host, int? Port)> _cms;

    /// <summary>Whether no rendered site shares an address with the CMS: a name that is nobody's then gets none of the CMS's APIs.</summary>
    private readonly Lazy<bool> _apart;

    private readonly Lock _renderedLock = new();
    private SchemaView? _renderedView;
    private (string Site, string Locale, string? Host, int? Port)[] _renderedLocales = [];

    public HostNames(SiteOrigins origins, SchemaRegistry registry, ICmsOrigin cms, IOptions<AroniaHostOptions> host, RenderedSite? rendered = null)
    {
        (_origins, _registry, _rendered, _siteOnly) = (origins, registry, rendered, host.Value.SiteOnly);
        var own = SiteOrigins.ParseOrigin(OriginOf(cms.Configured) ?? "");
        Cms = own?.Origin;
        _cms = [.. new[] { own, SiteOrigins.ParseOrigin(OriginOf(cms.Issuer) ?? "") }.OfType<(string, string, int?)>().Distinct()];
        _apart = new Lazy<bool>(() => _cms.Count > 0 && _rendered is not null && !_siteOnly
            && !Rendered().Any(l => l.Host is null || _cms.Any(c => c.Host == l.Host && c.Port == l.Port)));
    }

    /// <summary>The CMS's origin (<c>https://cms.example.com</c>), or null when none is configured.</summary>
    public string? Cms { get; }

    public SharedAddress? Of(string siteId, string locale)
    {
        var renders = _rendered?.Renders(siteId) == true && !_siteOnly;
        if (_origins.AddressOf(siteId).OriginOf(locale) is { } origin && _cms.Count > 0)
        {
            var (_, name, port) = SiteOrigins.ParseOrigin(origin)!.Value;
            return _cms.Any(c => c.Host == name && c.Port == port) ? new SharedAddress(NameOf(name, port), renders) : null;
        }
        return renders ? new SharedAddress(null, renders) : null;
    }

    /// <summary>The sites and locales this host renders, with their configured host names, worked out again when the registry's model changes.</summary>
    private (string Site, string Locale, string? Host, int? Port)[] Rendered()
    {
        var view = _registry.View;
        lock (_renderedLock)
        {
            if (!ReferenceEquals(_renderedView, view))
            {
                _renderedLocales = [.. _registry.ServedSites.Where(s => _rendered!.Renders(s.Id)).SelectMany(s => s.Locales.Select(l =>
                {
                    var origin = _origins.AddressOf(s.Id).OriginOf(l) is { } text ? SiteOrigins.ParseOrigin(text) : null;
                    return (Site: s.Id, Locale: l, Host: origin?.Host, Port: origin?.Port);
                }))];
                _renderedView = view;
            }
            return _renderedLocales;
        }
    }

    private static string NameOf(string host, int? port) => port is { } p ? string.Create(CultureInfo.InvariantCulture, $"{host}:{p}") : host;

    /// <summary>The host name the CMS's APIs answer on, as a Host header has it, where they don't on every one; else null.</summary>
    internal string? OwnHost => _apart.Value ? NameOf(_cms[0].Host, _cms[0].Port) : null;

    /// <summary>Where a host's Query API is: a site-only host has it under the site's own address alone.</summary>
    internal static string QueryBasePathOf(IServiceProvider services) =>
        (services.GetRequiredService<IOptions<AroniaHostOptions>>().Value.SiteOnly ? RenderedSite.Path : "") + "/api/query/v1/";

    /// <summary>What answers at the request's host name.</summary>
    public Surfaces On(HttpContext context)
    {
        var request = context.Request;
        if (_siteOnly || _rendered is null || _cms.Count == 0)
        {
            return new Surfaces(Cms: !_siteOnly, Site: true, Health: true);
        }
        if (SiteOrigins.Parse(request.Host.Value ?? "") is { } name)
        {
            bool IsHere(string host, int? port) => host == name.Host && (port == name.Port || port is null && name.Port is 80 or 443);
            if (_cms.Any(c => IsHere(c.Host, c.Port)))
            {
                return new Surfaces(Cms: true, Site: Rendered().Any(l => l.Host is null || IsHere(l.Host, l.Port)), Health: true);
            }
        }
        if (Uri.TryCreate($"{request.Scheme}://{request.Host}", UriKind.Absolute, out var url) && _origins.Match(url) is { } match && _rendered.Renders(match.Site.Id))
        {
            var shared = Of(match.Site.Id, match.Locale ?? match.Site.DefaultLocale) is not null;
            return new Surfaces(Cms: shared, Site: true, Health: shared);
        }
        return new Surfaces(Cms: !_apart.Value, Site: true, Health: true);
    }

    /// <summary>An absolute URL's origin, as the issuer may have a path.</summary>
    private static string? OriginOf(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? $"{uri.Scheme}://{uri.Authority}" : null;
}

/// <summary>Takes an endpoint out of routing on a host name that isn't its own, so the next one that matches answers.</summary>
internal sealed class HostNamesPolicy(HostNames names) : MatcherPolicy, IEndpointSelectorPolicy
{
    public override int Order => -1000;

    public bool AppliesToEndpoints(IReadOnlyList<Endpoint> endpoints) =>
        endpoints.Any(e => e.Metadata.GetMetadata<CmsSurface>() is not null || e.Metadata.GetMetadata<SiteSurface>() is not null);

    public Task ApplyAsync(HttpContext httpContext, CandidateSet candidates)
    {
        var here = names.On(httpContext);
        for (var i = 0; i < candidates.Count; i++)
        {
            if (candidates.IsValidCandidate(i) && !here.Answers(candidates[i].Endpoint))
            {
                candidates.SetValidity(i, false);
            }
        }
        return Task.CompletedTask;
    }
}

/// <summary>The admin's origin for previews in a host without the admin: the configured one (a site-only host's CMS is another host).</summary>
internal sealed class ConfiguredPreviewAdminOrigin(HostNames names) : IPreviewAdminOrigin
{
    public string? Of(HttpContext context) => names.Cms;
}
