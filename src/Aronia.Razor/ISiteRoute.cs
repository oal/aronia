using Microsoft.AspNetCore.Routing;

namespace Aronia.Razor;

/// <summary>
/// Addresses a package maps on the site's own host beside its pages, such as <c>/__aronia/form</c>. The endpoints
/// answer on the site's host names only and carry no rate limit of their own until they add one.
/// </summary>
internal interface ISiteRoute
{
    /// <summary>Maps the package's addresses on the site's host.</summary>
    void Map(IEndpointRouteBuilder endpoints);
}
