using System.Security.Cryptography;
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
                context.Response.Headers.ContentSecurityPolicy =
                    $"default-src 'none'; script-src 'sha256-{Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(script)))}'; form-action 'self'";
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
        var posted = await PostedAsync(context).ConfigureAwait(false);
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

    public static void Exit(HttpContext context)
    {
        context.Response.Headers.CacheControl = NoStore;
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

    /// <summary>The preview a request is in: the token its slot's cookie holds, while it works; null outside preview.</summary>
    public static async Task<PreviewSession?> SessionAsync(HttpContext context)
    {
        var cookies = CookieHeader(context);
        if (cookies is null || SitePages.UrlOf(context.Request) is not { } url)
        {
            return null;
        }
        var header = SitePages.Header(context.Request);
        var slot = PreviewRules.RequestedSlot(url, header);
        var selector = PreviewRules.ReadsSelector(header);
        if (PreviewRules.TokenFrom(cookies, slot, selector) is not { } token)
        {
            return null;
        }
        try
        {
            var row = await QueryEndpoints.PreviewTokenAsync(context, token).ConfigureAwait(false);
            var named = PreviewRules.AdminOriginFrom(cookies, slot, selector);
            // Before the page reads anything: what is written while it renders is newer than this position.
            var position = await QueryEndpoints.LatestStackEventAsync(context, row).ConfigureAwait(false);
            return new PreviewSession(QueryEndpoints.PreviewSessionJson(row, named is not null && named == AdminOrigin(context) ? named : null, position), token, row.ExpiresAt);
        }
        catch (ProblemException problem) when (problem.Problem.Code == ProblemCode.Unauthenticated)
        {
            // Expired or revoked: the published site.
            return null;
        }
    }

    private static string? AdminOrigin(HttpContext context) => PreviewRules.NormalizeOrigin(context.RequestServices.GetService<IPreviewAdminOrigin>()?.Of(context));

    private static string? CookieHeader(HttpContext context) => context.Request.Headers.Cookie is { Count: > 0 } cookies ? string.Join("; ", cookies.AsEnumerable()) : null;

    private static async Task<Func<string, string?>> PostedAsync(HttpContext context)
    {
        var request = context.Request;
        if (request.ContentLength > MaxForm)
        {
            return _ => null;
        }
        using var reader = new StreamReader(request.Body, Encoding.UTF8);
        var buffer = new char[MaxForm];
        var read = await reader.ReadBlockAsync(buffer, context.RequestAborted).ConfigureAwait(false);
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

/// <summary>The overlay's script: the committed build of <c>packages/razor</c>, read once.</summary>
internal static class OverlayScript
{
    private static readonly byte[] Content = Read();

    private static readonly string Hash = Convert.ToHexStringLower(SHA256.HashData(Content))[..16];

    /// <summary>Its address, which changes with its content.</summary>
    public static string Url { get; } = $"{PreviewRules.Path}/overlay.js?v={Hash}";

    public static async Task WriteAsync(HttpContext context)
    {
        var response = context.Response;
        response.Headers.CacheControl = context.Request.Query["v"] == Hash ? "public, max-age=31536000, immutable" : "no-cache";
        response.Headers.ETag = $"\"{Hash}\"";
        response.Headers.XContentTypeOptions = "nosniff";
        if (context.Request.Headers.IfNoneMatch == response.Headers.ETag)
        {
            response.StatusCode = StatusCodes.Status304NotModified;
            return;
        }
        response.ContentType = "text/javascript; charset=utf-8";
        response.ContentLength = Content.Length;
        if (!HttpMethods.IsHead(context.Request.Method))
        {
            await response.Body.WriteAsync(Content, context.RequestAborted).ConfigureAwait(false);
        }
    }

    private static byte[] Read()
    {
        using var stream = typeof(OverlayScript).Assembly.GetManifestResourceStream("Aronia.Razor.bundle/overlay.js")
            ?? throw new InvalidOperationException("Aronia.Razor has no embedded overlay script: its build embeds packages/razor/dist (see AGENTS.md).");
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }
}
