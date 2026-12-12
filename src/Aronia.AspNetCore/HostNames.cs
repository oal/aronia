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
}

internal sealed class ConfiguredCmsOrigin(IConfiguration configuration) : ICmsOrigin
{
    public string? Configured => configuration["Aronia:Admin:Origin"] is { Length: > 0 } origin ? origin : configuration["Aronia:Identity:Issuer"];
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

/// <summary>
/// Which host name is whose (docs/spec/02-architecture.md#one-process-two-host-names-m19). A site and the CMS share an address
/// when their origins are the same, or when the host renders the site itself and either has no origin. Where a rendered site has
/// a host name of its own, each answers on its own only: the site's pages never run on the admin's origin, and the CMS's
/// addresses are free for pages on the site's.
/// </summary>
internal sealed class HostNames(SiteOrigins origins, SchemaRegistry registry, ICmsOrigin cms, IOptions<AroniaHostOptions> host, RenderedSite? rendered = null) : ISharedAddresses
{
    private readonly (string Origin, string Host, int? Port)? _cms = SiteOrigins.ParseOrigin(OriginOf(cms.Configured) ?? "");

    /// <summary>The CMS's origin (<c>https://cms.example.com</c>), or null when none is configured.</summary>
    public string? Cms => _cms?.Origin;

    public SharedAddress? Of(string siteId, string locale)
    {
        var origin = origins.AddressOf(siteId).OriginOf(locale);
        if (origin is not null && _cms is { } own)
        {
            var (_, name, port) = SiteOrigins.ParseOrigin(origin)!.Value;
            return name == own.Host && port == own.Port ? new SharedAddress(port is { } p ? string.Create(CultureInfo.InvariantCulture, $"{name}:{p}") : name) : null;
        }
        return rendered?.Renders(siteId) == true && !host.Value.SiteOnly ? new SharedAddress(null) : null;
    }

    /// <summary>The rendered sites' locales, and whether none of them shares the CMS's address.</summary>
    private bool Apart => _apart ??= _cms is not null && rendered is not null && !host.Value.SiteOnly &&
        registry.ServedSites.Where(s => rendered.Renders(s.Id)).All(s => s.Locales.All(l => Of(s.Id, l) is null));

    private bool? _apart;

    /// <summary>The host name the CMS's APIs answer on alone, as a Host header has it; null where they answer on every one.</summary>
    internal string? OwnHost => Apart ? _cms!.Value.Port is { } port ? string.Create(CultureInfo.InvariantCulture, $"{_cms.Value.Host}:{port}") : _cms.Value.Host : null;

    /// <summary>Where a host's Query API is: a site-only host has it under the site's own address alone.</summary>
    internal static string QueryBasePathOf(IServiceProvider services) =>
        (services.GetRequiredService<IOptions<AroniaHostOptions>>().Value.SiteOnly ? RenderedSite.Path : "") + "/api/query/v1/";

    /// <summary>Whether an endpoint answers on the request's host name.</summary>
    public bool Answers(Endpoint endpoint, HttpContext context) =>
        !Apart ||
        (endpoint.Metadata.GetMetadata<CmsSurface>() is { } surface ? IsCms(context.Request.Host) || surface.Health && !IsSite(context.Request)
            : endpoint.Metadata.GetMetadata<SiteSurface>() is null || !IsCms(context.Request.Host));

    /// <summary>Whether the CMS's APIs are at their own addresses on the request's host name, where a page can't be then.</summary>
    public bool HasCms(HttpContext context) => !host.Value.SiteOnly && (!Apart || IsCms(context.Request.Host));

    private bool IsCms(HostString name)
    {
        var (_, host, port) = _cms!.Value;
        return string.Equals(name.Host.TrimEnd('.').Trim('[', ']'), host.Trim('[', ']'), StringComparison.OrdinalIgnoreCase) && (name.Port == port || port is null && name.Port is 80 or 443);
    }

    private bool IsSite(HttpRequest request) =>
        Uri.TryCreate($"{request.Scheme}://{request.Host}", UriKind.Absolute, out var url) && origins.Match(url)?.Site is { } site && rendered!.Renders(site.Id);

    /// <summary>
    /// The preview route of the site this host renders, with <c>{token}</c> where the token goes: on the site's origin, or on
    /// <paramref name="here"/> where the CMS shares it. Null when the host renders no site.
    /// </summary>
    public string? PreviewUrl(string here)
    {
        if (rendered is null || registry.ServedSites.FirstOrDefault(s => rendered.Renders(s.Id)) is not { } site)
        {
            return null;
        }
        var origin = Of(site.Id, site.DefaultLocale) is { HostName: null } ? here : origins.AddressOf(site.Id).OriginOf(site.DefaultLocale);
        return $"{origin ?? here}{RenderedSite.Path}/preview?path=/#token={{token}}";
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
        for (var i = 0; i < candidates.Count; i++)
        {
            if (candidates.IsValidCandidate(i) && !names.Answers(candidates[i].Endpoint, httpContext))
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
