using Microsoft.AspNetCore.Http;

namespace Aronia.Razor;

/// <summary>
/// Keeps a request out of the page cache: checked before a kept page is looked up. Used for a request with a
/// form's sent cookie or the query parameter of the page after a 303, so no visitor is shown another's message.
/// </summary>
internal interface IPageCacheBypass
{
    /// <summary>Whether the request must be rendered fresh and never read from the page cache.</summary>
    bool Bypass(HttpContext context);
}
