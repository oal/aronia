using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Aronia.AspNetCore;
using Aronia.Json;
using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.Razor;

/// <summary>
/// Preview's routes under <c>/__aronia/preview</c> (docs/spec/07-frontend.md#preview): the bootstrap page, entering, leaving,
/// the event stream and the overlay's script. What <c>handlePreviewRequest</c> in <c>@aronia-cms/preview</c> does, with the
/// token checked in process.
/// </summary>
internal static class PreviewRoutes
{
    private const string NoStore = "private, no-store";

    /// <summary>The most an entering POST may hold: a token, an origin and a path.</summary>
    private const int MaxForm = 16 * 1024;

    public static async Task RouteAsync(HttpContext context)
    {
        context.Response.Headers.CacheControl = NoStore;
        var secure = context.RequestServices.GetRequiredService<RazorSiteOptions>().SecurePreviewCookies;
        switch (context.Request.Method)
        {
            case "GET" or "HEAD":
                var script = PreviewRules.BootstrapScript(secure);
                context.Response.Headers["Referrer-Policy"] = "no-referrer";
                context.Response.Headers.ContentSecurityPolicy = PreviewRules.BootstrapContentSecurityPolicy(secure);
                context.Response.ContentType = "text/html; charset=utf-8";
                if (!HttpMethods.IsHead(context.Request.Method))
                {
                    await context.Response.WriteAsync(PreviewRules.BootstrapPage(script), context.RequestAborted).ConfigureAwait(false);
                }
                break;
            case "POST":
                await EnterAsync(context, secure).ConfigureAwait(false);
                break;
            default:
                context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
                context.Response.Headers.Allow = "GET, POST";
                break;
        }
    }

    private static async Task EnterAsync(HttpContext context, bool secure)
    {
        var header = SitePages.Header(context.Request);
        if (SitePages.UrlOf(context.Request) is not { } url || !PreviewRules.IsSameOriginPost(url, header))
        {
            await RefuseAsync(context, StatusCodes.Status403Forbidden, "Preview is entered from this site's own preview link only.").ConfigureAwait(false);
            return;
        }
        if (await PostedAsync(context).ConfigureAwait(false) is not { } posted)
        {
            await RefuseAsync(context, StatusCodes.Status413PayloadTooLarge, "The posted form is too large.").ConfigureAwait(false);
            return;
        }
        if (posted("token") is not { } token || !PreviewRules.IsToken(token))
        {
            await RefuseAsync(context, StatusCodes.Status400BadRequest, "Post a preview token (arp_…) as 'token'.").ConfigureAwait(false);
            return;
        }
        TokenRow row;
        try
        {
            row = await QueryEndpoints.PreviewTokenAsync(context, token).ConfigureAwait(false);
        }
        catch (ProblemException problem) when (problem.Problem.Code == ProblemCode.Unauthenticated)
        {
            await RefuseAsync(context, StatusCodes.Status401Unauthorized, $"The preview link isn't valid: {problem.Problem.Detail}").ConfigureAwait(false);
            return;
        }
        Redirect(context, PreviewRules.Enter(CookieHeader(context), token, posted("path"), posted("admin"), posted("slot"), posted("locale"), AdminOrigin(context), row.ExpiresAt, secure));
    }

    public static async Task ExitAsync(HttpContext context)
    {
        context.Response.Headers.CacheControl = NoStore;
        if (!PreviewRules.MayExit(context.Request.Headers["Sec-Fetch-Site"].FirstOrDefault()))
        {
            await RefuseAsync(context, StatusCodes.Status403Forbidden, "Preview is left from this site's own pages only.").ConfigureAwait(false);
            return;
        }
        Redirect(context, PreviewRules.Exit(context.Request.Query["path"].FirstOrDefault(), context.Request.Query["slot"].FirstOrDefault(),
            context.RequestServices.GetRequiredService<RazorSiteOptions>().SecurePreviewCookies));
    }

    /// <summary>The stack's changes as server-sent events, for the token in the slot's cookie (a script may not read it).</summary>
    public static async Task StreamAsync(HttpContext context)
    {
        context.Response.Headers.CacheControl = NoStore;
        var slot = context.Request.Query["slot"].FirstOrDefault();
        if (PreviewRules.TokenFrom(CookieHeader(context), PreviewRules.IsSlot(slot) ? slot : null, selector: true) is not { } token)
        {
            await RefuseAsync(context, StatusCodes.Status401Unauthorized, "Not in preview.").ConfigureAwait(false);
            return;
        }
        try
        {
            await QueryEndpoints.PreviewStreamAsync(context, token).ConfigureAwait(false);
        }
        catch (ProblemException problem) when (!context.Response.HasStarted)
        {
            await RefuseAsync(context, problem.Problem.Status, "The preview stream isn't available.").ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The token in the preview cookie(s) the request carries, valid or not (its slot's cookie, or the plain one):
    /// null when it names none.
    /// </summary>
    public static string? TokenIn(HttpContext context)
    {
        var cookies = CookieHeader(context);
        if (cookies is null || SitePages.UrlOf(context.Request) is not { } url)
        {
            return null;
        }
        var header = SitePages.Header(context.Request);
        return PreviewRules.TokenFrom(cookies, PreviewRules.RequestedSlot(url, header), PreviewRules.ReadsSelector(header));
    }

    /// <summary>The preview a request is in: the token its slot's cookie holds, while it works; null outside preview.</summary>
    public static async Task<PreviewSession?> SessionAsync(HttpContext context, CancellationToken cancellationToken = default) =>
        (await ResolveAsync(context, cancellationToken).ConfigureAwait(false)).Preview;

    /// <summary>
    /// The preview a request is in and whether it carries a preview token at all, read once: the token's cookie is
    /// looked at, and resolved only when there is one.
    /// </summary>
    public static async Task<(PreviewSession? Preview, bool Present)> ResolveAsync(HttpContext context, CancellationToken cancellationToken = default)
    {
        var cookies = CookieHeader(context);
        if (cookies is null || SitePages.UrlOf(context.Request) is not { } url)
        {
            return (null, false);
        }
        var header = SitePages.Header(context.Request);
        var slot = PreviewRules.RequestedSlot(url, header);
        var selector = PreviewRules.ReadsSelector(header);
        if (PreviewRules.TokenFrom(cookies, slot, selector) is not { } token)
        {
            return (null, false);
        }
        var stopping = cancellationToken.CanBeCanceled ? cancellationToken : context.RequestAborted;
        try
        {
            var row = await QueryEndpoints.PreviewTokenAsync(context, token, stopping).ConfigureAwait(false);
            var named = PreviewRules.AdminOriginFrom(cookies, slot, selector);
            // Before the page reads anything: what is committed while it renders is new to this cursor.
            var events = await QueryEndpoints.StackEventsAsync(context, row, cancellationToken: stopping).ConfigureAwait(false);
            return (new PreviewSession(QueryEndpoints.PreviewSessionJson(row, named is not null && named == AdminOrigin(context) ? named : null, events.Cursor), token, row.ExpiresAt), true);
        }
        catch (ProblemException problem) when (problem.Problem.Code == ProblemCode.Unauthenticated)
        {
            // Expired or revoked: the published site.
            return (null, true);
        }
    }

    private static string? AdminOrigin(HttpContext context) => PreviewRules.NormalizeOrigin(context.RequestServices.GetService<IPreviewAdminOrigin>()?.Of(context));

    private static string? CookieHeader(HttpContext context)
    {
        var cookies = context.Request.Headers.Cookie;
        if (cookies.Count == 0)
        {
            return null;
        }
        var header = cookies.Count == 1 ? cookies[0] : string.Join("; ", cookies.AsEnumerable());
        // Every preview cookie's name starts with PreviewRules.Cookie, so anything else holds no preview.
        return header is { Length: > 0 } text && text.Contains(PreviewRules.Cookie, StringComparison.Ordinal) ? text : null;
    }

    /// <summary>What was posted, by name; null when it is longer than <see cref="MaxForm"/>.</summary>
    private static async Task<Func<string, string?>?> PostedAsync(HttpContext context)
    {
        var request = context.Request;
        if (request.ContentLength > MaxForm)
        {
            return null;
        }
        using var reader = new StreamReader(request.Body, Encoding.UTF8);
        var buffer = new char[MaxForm + 1];
        var read = await reader.ReadBlockAsync(buffer, context.RequestAborted).ConfigureAwait(false);
        if (read > MaxForm)
        {
            return null;
        }
        var text = new string(buffer, 0, read);
        if (request.ContentType?.Contains("application/json", StringComparison.OrdinalIgnoreCase) == true)
        {
            try
            {
                return RequestJson.Parse(text) is JsonObject json ? name => json[name] is JsonValue value && value.TryGetValue<string>(out var s) ? s : null : _ => null;
            }
            catch (JsonException)
            {
                return _ => null;
            }
        }
        var form = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(text);
        return name => form.TryGetValue(name, out var values) ? values[0] : null;
    }

    private static void Redirect(HttpContext context, (string Location, IReadOnlyList<string> Cookies) to)
    {
        context.Response.StatusCode = StatusCodes.Status303SeeOther;
        context.Response.Headers.Location = PreviewRules.Ascii(to.Location);
        foreach (var cookie in to.Cookies)
        {
            context.Response.Headers.Append("Set-Cookie", cookie);
        }
    }

    private static async Task RefuseAsync(HttpContext context, int status, string detail)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/problem+json";
        await context.Response.WriteAsync(new JsonObject { ["title"] = "Preview refused", ["status"] = status, ["detail"] = detail }.ToJsonString(), context.RequestAborted).ConfigureAwait(false);
    }
}
