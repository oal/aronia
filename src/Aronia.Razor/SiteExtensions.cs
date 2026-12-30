using Microsoft.AspNetCore.Http;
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

/// <summary>
/// Keeps a request out of the page cache: checked before a kept page is looked up. Used for a request with a
/// form's sent cookie, so no visitor is shown another's message.
/// </summary>
internal interface IPageCacheBypass
{
    /// <summary>Whether the request must be rendered fresh and never read from the page cache.</summary>
    bool Bypass(HttpContext context);
}
