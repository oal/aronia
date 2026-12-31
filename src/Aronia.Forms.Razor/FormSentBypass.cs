using Aronia.Razor;

namespace Aronia.Forms.Razor;

/// <summary>Keeps a request that carries a form's sent cookie, or the query parameter of the page after a 303, out of the page cache.</summary>
internal sealed class FormSentBypass : IPageCacheBypass
{
    public bool Bypass(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Request.Cookies.ContainsKey(FormSentCookie.Name) || FormSentQuery.IsPresent(context.Request);
    }
}
