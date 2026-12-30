using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.StaticAssets;

namespace Aronia.Razor;

/// <summary>
/// The app's static files for <c>@Assets["site.css"]</c>, which gives their fingerprinted URLs. Blazor learns them from the
/// page's endpoint, which <c>MapRazorComponents().WithStaticAssets()</c> fills in; a site's pages are no such endpoints. The
/// URLs start with <c>/</c>, as a page may be at any depth.
/// </summary>
internal sealed class SiteAssets(EndpointDataSource endpoints)
{
    private ResourceAssetCollection? _collection;
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Endpoint, Endpoint> _withAssets = [];

    /// <summary>The request's endpoint, knowing the static files too.</summary>
    public Endpoint? With(Endpoint? endpoint) =>
        endpoint is null || endpoint.Metadata.GetMetadata<ResourceAssetCollection>() is not null ? endpoint
            : _withAssets.GetValue(endpoint, e => new Endpoint(e.RequestDelegate, new EndpointMetadataCollection(e.Metadata.Append(Collection)), e.DisplayName));

    // Read once, at the first page: every endpoint is mapped by then, whatever the order.
    private ResourceAssetCollection Collection => _collection ??= new ResourceAssetCollection(
        [.. from endpoint in endpoints.Endpoints
            let file = endpoint.Metadata.GetMetadata<StaticAssetDescriptor>()
            // One with a selector is a compressed copy of another.
            where file is not null && file.Selectors.Count == 0
            select new ResourceAsset("/" + file.Route.TrimStart('/'), [.. file.Properties.Select(p => new ResourceAssetProperty(p.Name, p.Value))])]);
}
