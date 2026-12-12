using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Media;

namespace Aronia.AspNetCore;

/// <summary>
/// Asset URLs on the site a host renders: under <c>/__aronia</c>, which the site's host name has whatever the CMS's is
/// (docs/spec/02-architecture.md#site-only-hosts-m19). One that names a host of its own (<c>Aronia:Media:BaseUrl</c>, an external
/// transformer) stays as it is.
/// </summary>
internal sealed class FrontEndAssetUrls(IAssetUrls inner) : IAssetUrls
{
    public string? File(Guid assetId, JsonObject? blob) => Own(inner.File(assetId, blob));

    public string? Preset(Guid assetId, JsonObject? blob, string preset) => Own(inner.Preset(assetId, blob, preset));

    private static string? Own(string? url) => url?.StartsWith(AssetUrls.QueryBasePath + "/", StringComparison.Ordinal) == true ? RenderedSite.Path + url : url;

    /// <summary>The URLs for a Query API request: these when it came to the site's addresses, else null (the host's own).</summary>
    public static IAssetUrls? For(HttpContext context) =>
        context.Request.Path.StartsWithSegments(RenderedSite.Path, StringComparison.OrdinalIgnoreCase) && context.RequestServices.GetService<IAssetUrls>() is { } urls
            ? new FrontEndAssetUrls(urls) : null;
}
