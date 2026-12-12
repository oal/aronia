using System.Collections.Concurrent;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Aronia.AspNetCore;
using Aronia.Content;
using Aronia.Problems;
using Aronia.Query;
using Aronia.Reading;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Razor;

/// <summary>
/// Answers the requests for the site's pages (docs/spec/07-frontend.md#requests): finds the site, the locale and the preview
/// a request is for, resolves its path, and renders the template in the site's document. The response carries the cache tags
/// of everything read while it rendered, so it is rendered whole before anything is sent.
/// </summary>
internal sealed partial class SitePages(RazorSiteOptions options, TemplateMap map, SiteReaders readers, ReadScopes scopes, SiteOrigins origins, SchemaRegistry registry,
    QueryOptions query, SiteAssets assets, IStorage storage, IOptions<AroniaHostOptions> host, IServiceScopeFactory services, ILogger<SitePages> logger)
{
    private readonly ConcurrentDictionary<Type, byte> _untemplated = new();

    private bool Development => host.Value.EnvironmentKind == EnvironmentKind.Development;

    // ---------------------------------------------------------------------------------------------------------------
    // Requests
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>The page at the request's path, its redirect, or the site's 404 page.</summary>
    public async Task PageAsync(HttpContext context)
    {
        var request = context.RequestServices.GetRequiredService<SiteRequest>();
        try
        {
            var target = await OpenAsync(context, request).ConfigureAwait(false);
            if (target.Redirect is { } origin)
            {
                Redirect(context, request, origin, StatusCodes.Status308PermanentRedirect);
                return;
            }
            if (target.Unknown)
            {
                await NotFoundAsync(context, request, gone: false).ConfigureAwait(false);
                return;
            }
            switch (await request.Site.ResolveAsync(context.Request.Path.Value is { Length: > 0 } path ? path : "/", context.RequestAborted).ConfigureAwait(false))
            {
                case ResolvedRedirect redirect:
                    Redirect(context, request, HostRules.RedirectTo(redirect, target.Locale, request.Preview is not null, request.Address), redirect.Status);
                    break;
                case ResolvedPage page:
                    request.Page = page;
                    request.Body = (TemplateFor(page), new Dictionary<string, object?> { ["Entry"] = page.Page.Entry });
                    await RenderAsync(context, request, StatusCodes.Status200OK).ConfigureAwait(false);
                    break;
                case ResolvedNothing nothing:
                    await NotFoundAsync(context, request, nothing.Gone).ConfigureAwait(false);
                    break;
            }
        }
        catch (Exception exception) when (Handles(context, exception))
        {
            await FailAsync(context, request, exception).ConfigureAwait(false);
        }
    }

    /// <summary>A page of the app's own in the site's document and layout.</summary>
    public async Task ComponentAsync(HttpContext context, Type component, IReadOnlyDictionary<string, object?> parameters, int status)
    {
        var request = context.RequestServices.GetRequiredService<SiteRequest>();
        try
        {
            var target = await OpenAsync(context, request, named: true).ConfigureAwait(false);
            if (target.Unknown)
            {
                await NotFoundAsync(context, request, gone: false).ConfigureAwait(false);
                return;
            }
            request.Body = (component, parameters);
            // What the app puts in it is the app's to call cacheable: it sets Cache-Control itself, before or while it renders.
            await RenderAsync(context, request, status, "no-store").ConfigureAwait(false);
        }
        catch (Exception exception) when (Handles(context, exception))
        {
            await FailAsync(context, request, exception).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Finds what the request is for and opens the site for reading; with <paramref name="named"/>, in the path's own locale
    /// though nothing is resolved there (a page of the app's).
    /// </summary>
    public async Task<RequestTarget> OpenAsync(HttpContext context, SiteRequest request, bool named = false)
    {
        var url = UrlOf(context.Request);
        var preview = await PreviewRoutes.SessionAsync(context).ConfigureAwait(false);
        var site = Site(url, preview, out var known);
        if (preview is not null && preview.Site != site.Id)
        {
            preview = null;
        }
        var address = origins.AddressOf(site.Id);
        var target = !known ? new RequestTarget(null, Unknown: true, OffOrigin: true)
            : HostRules.Target(site, address, url is null ? null : origins.Match(url), url, preview is null ? null : PreviewRules.RequestedLocale(url ?? Nowhere, Header(context.Request)), preview is not null);
        var locale = target.Locale ?? (named && site.PathsNameLocale ? site.LocaleOfPath(context.Request.Path.Value ?? "/") : null);
        var scope = await scopes.CreateAsync(new ReadRequest
        {
            Site = site.Id,
            VisitorGroups = preview is null && options.VisitorGroups is { } groups ? await groups(context).ConfigureAwait(false) : null,
            PreviewToken = preview?.Token,
            // Marks are for the admin's pane, which reads them; a preview in a tab of its own has plain text.
            Stega = preview?.AdminOrigin is not null,
        }, context.RequestAborted).ConfigureAwait(false);
        var reader = readers.Open(scope with { RateKeys = RateLimiting.CountedKeys(context) }, locale, map.Current.Includes);
        request.Open(context, reader, address, preview, target.OffOrigin);
        return target;
    }

    private static readonly Uri Nowhere = new("http://aronia.invalid/");

    internal static Uri? UrlOf(HttpRequest request) => Uri.TryCreate(request.GetEncodedUrl(), UriKind.Absolute, out var url) ? url : null;

    internal static Func<string, string?> Header(HttpRequest request) => name => request.Headers.TryGetValue(name, out var values) ? values[0] : null;

    /// <summary>The site a request is for: the one configured, the host's only one, the preview token's, or the one whose host name it came to.</summary>
    private SiteDefinition Site(Uri? url, PreviewSession? preview, out bool known)
    {
        known = true;
        if (options.Site is not null || registry.ServedSites.Count == 1)
        {
            return scopes.Site(options.Site);
        }
        if (preview is not null && registry.FindServedSite(preview.Site) is { } previewed)
        {
            return previewed;
        }
        if (url is not null && origins.Match(url)?.Site is { } matched)
        {
            return matched;
        }
        // A host name no site has: the first site for a health check and where nothing is indexed, else nobody's.
        var first = registry.ServedSites[0];
        known = url is not null && HostRules.IsProbe(url) || !origins.AddressOf(first.Id).Indexable;
        return first;
    }

    private Type TemplateFor(ResolvedPage page)
    {
        var type = page.Page.Entry.GetType();
        if (map.TemplateFor(type) is { } template)
        {
            return template;
        }
        var missing = new InvalidOperationException(
            $"No template renders the page type '{page.Page.Type}' ({type.FullName}): add a Razor component with '@inherits PageTemplate<{type.Name}>' to {string.Join(" or ", options.Assemblies.Select(a => a.GetName().Name))}.");
        if (!Development && !_untemplated.TryAdd(type, 0))
        {
            // Logged once per type: visitors get the error page every time.
            throw new QuietException(missing);
        }
        throw missing;
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Responses
    // ---------------------------------------------------------------------------------------------------------------

    private async Task NotFoundAsync(HttpContext context, SiteRequest request, bool gone)
    {
        request.Page = null;
        if (map.Current.NotFound is not { } template)
        {
            Finish(context, request, StatusCodes.Status404NotFound);
            await PlainAsync(context, "Not found").ConfigureAwait(false);
            return;
        }
        request.Body = (template, new Dictionary<string, object?> { [nameof(NotFoundTemplate.Gone)] = gone });
        await RenderAsync(context, request, StatusCodes.Status404NotFound).ConfigureAwait(false);
    }

    private void Redirect(HttpContext context, SiteRequest request, string location, int status)
    {
        Finish(context, request, status);
        context.Response.Headers.Location = PreviewRules.Ascii(location);
    }

    private async Task RenderAsync(HttpContext context, SiteRequest request, int status, string? cacheControl = null)
    {
        var response = context.Response;
        response.StatusCode = status;
        var body = response.Body;
        using var page = new MemoryStream();
        response.Body = page;
        var endpoint = context.GetEndpoint();
        context.SetEndpoint(assets.With(endpoint));
        try
        {
            // Every read has finished when this returns: the document and everything in it is rendered.
            await new RazorComponentResult(options.App) { PreventStreamingRendering = true }.ExecuteAsync(context).ConfigureAwait(false);
        }
        finally
        {
            response.Body = body;
            context.SetEndpoint(endpoint);
            // What a Blazor app's script would read; a site has none. It is added, so a second render would fail on it.
            response.Headers.Remove("blazor-enhanced-nav");
        }
        if (request.NothingFound && status != StatusCodes.Status404NotFound)
        {
            // The page itself found nothing to show (NavigationManager.NotFound()).
            await AgainAsync(context, request, next => NotFoundAsync(context, next, gone: false)).ConfigureAwait(false);
            return;
        }
        Finish(context, request, response.StatusCode, cacheControl);
        var html = Markup.WithStructuredData(page.GetBuffer().AsMemory(0, (int)page.Length), StructuredData(request));
        html = request.Site.Scope.Stega ? Markup.WithMarksInTextOnly(html) : html;
        response.ContentType ??= "text/html; charset=utf-8";
        response.ContentLength = html.Length;
        if (!HttpMethods.IsHead(context.Request.Method))
        {
            await body.WriteAsync(html, context.RequestAborted).ConfigureAwait(false);
        }
    }

    /// <summary>The page's structured data as a script for its head (docs/spec/07-frontend.md#structured-data); nothing on a page that isn't an entry's.</summary>
    private string StructuredData(SiteRequest request) =>
        options.StructuredData && request.Page is { } page && JsonLdGraph.Build(page, request.CanonicalUrl, request.Address, new JsonLdOptions
        {
            Title = request.Head?.Title, Description = request.Head?.Description, SiteName = options.SiteName, Organization = options.Organization, Nodes = request.JsonLd,
        }) is { } graph ? $"<script type=\"application/ld+json\">{JsonLdGraph.Text(graph)}</script>" : "";

    /// <summary>The headers every answer has: how it may be cached, what it was made from, and where it may be framed.</summary>
    private void Finish(HttpContext context, SiteRequest request, int status, string? cacheControl = null)
    {
        var response = context.Response;
        response.StatusCode = status;
        var tags = query.Budget(request.Site.CacheTags, request.Site.Scope.Site.Id);
        if (tags.Count > 0)
        {
            response.Headers[query.TagHeader] = string.Join(',', tags);
        }
        if (request.VariesByHost)
        {
            response.Headers.AppendCommaSeparatedValues("Vary", "Host");
        }
        if (request.Preview is { } preview)
        {
            response.Headers.CacheControl = "private, no-store";
            if (preview.AdminOrigin is { } admin)
            {
                // The admin's pane frames the page. A form's antiforgery token asks for X-Frame-Options, which can't name another origin.
                response.Headers.Remove("X-Frame-Options");
                if (response.Headers.ContentSecurityPolicy.Count == 0)
                {
                    response.Headers.ContentSecurityPolicy = $"frame-ancestors 'self' {admin}";
                }
            }
            return;
        }
        if (options.VisitorGroups is not null)
        {
            response.Headers.AppendCommaSeparatedValues("Vary", "Cookie");
        }
        var own = response.Headers.CacheControl.ToString();
        if (own.Contains("private", StringComparison.OrdinalIgnoreCase) || own.Contains("no-store", StringComparison.OrdinalIgnoreCase) || (cacheControl is not null && own.Length > 0))
        {
            return;
        }
        // An error is never kept for a year, nor is what a made-up host name got; a page, a redirect and a not-found are, by tag.
        response.Headers.CacheControl = cacheControl is not null ? cacheControl
            : request.OffOrigin || status is not (200 or (>= 300 and <= 308) or 404 or 410) ? "no-store"
            : request.Site.Personal ? "private, max-age=0"
            : options.CacheControl;
    }

    /// <summary>Whether an exception gets the site's answer: not one of a visitor who left, nor one too late to answer.</summary>
    private static bool Handles(HttpContext context, Exception exception) =>
        !context.Response.HasStarted && !(exception is OperationCanceledException && context.RequestAborted.IsCancellationRequested);

    private async Task FailAsync(HttpContext context, SiteRequest request, Exception exception)
    {
        if (exception is ProblemException { Problem: { Code: ProblemCode.Usage, Reason: "badCursor" } })
        {
            // The next page's cursor came back from the address bar, made up or from before a change: there is no such page.
            await AgainAsync(context, request, next => NotFoundAsync(context, next, gone: false)).ConfigureAwait(false);
            return;
        }
        if (Development)
        {
            // The developer exception page says what and where.
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(exception);
        }
        if (exception is not QuietException)
        {
            Failed(exception, context.Request.Path, context.TraceIdentifier);
        }
        // The database is restarting or out of reach: crawlers and caches come back later.
        var status = storage.IsUnavailable(exception) || exception is ProblemException { Problem.Code: ProblemCode.Unavailable } ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status500InternalServerError;
        if (status == StatusCodes.Status503ServiceUnavailable)
        {
            context.Response.Headers.RetryAfter = "1";
        }
        if (map.Current.Error is { } template && request.Opened)
        {
            try
            {
                await AgainAsync(context, request, next =>
                {
                    next.Body = (template, new Dictionary<string, object?> { [nameof(ErrorTemplate.TraceId)] = context.TraceIdentifier });
                    return RenderAsync(context, next, status);
                }).ConfigureAwait(false);
                return;
            }
            catch (Exception second) when (Handles(context, second))
            {
                ErrorPageFailed(second);
            }
        }
        Clear(context);
        context.Response.StatusCode = status;
        context.Response.Headers.CacheControl = "no-store";
        await PlainAsync(context, "Something went wrong").ConfigureAwait(false);
    }

    /// <summary>Renders another page for the request, with services of its own: a render that stopped halfway leaves its state behind.</summary>
    private async Task AgainAsync(HttpContext context, SiteRequest request, Func<SiteRequest, Task> render)
    {
        Clear(context);
        var earlier = context.RequestServices;
        await using var scope = services.CreateAsyncScope();
        context.RequestServices = scope.ServiceProvider;
        try
        {
            var next = scope.ServiceProvider.GetRequiredService<SiteRequest>();
            next.Continue(request);
            await render(next).ConfigureAwait(false);
        }
        finally
        {
            context.RequestServices = earlier;
        }
    }

    /// <summary>Drops what a render that isn't sent wrote about itself; headers the app's middleware set stay.</summary>
    private static void Clear(HttpContext context)
    {
        context.Response.Headers.ContentLength = null;
        context.Response.Headers.ContentType = default;
        context.Response.Headers.CacheControl = default;
        context.Response.Headers.Location = default;
    }

    private static async Task PlainAsync(HttpContext context, string text)
    {
        var html = Encoding.UTF8.GetBytes($"<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"robots\" content=\"noindex\"><title>{text}</title></head><body><h1>{text}</h1></body></html>");
        context.Response.ContentType = "text/html; charset=utf-8";
        context.Response.ContentLength = html.Length;
        if (!HttpMethods.IsHead(context.Request.Method))
        {
            await context.Response.Body.WriteAsync(html, context.RequestAborted).ConfigureAwait(false);
        }
    }

    /// <summary>A failure logged before.</summary>
    private sealed class QuietException(Exception inner) : Exception(inner.Message, inner);

    [LoggerMessage(LogLevel.Error, "The page at {Path} failed to render ({TraceId}).")]
    private partial void Failed(Exception exception, PathString path, string traceId);

    [LoggerMessage(LogLevel.Error, "The site's error page failed to render too; the visitor got a plain one.")]
    private partial void ErrorPageFailed(Exception exception);
}

/// <summary>
/// A page of the app's own (a search page, a form's answer) in the site's document and layout: what an ordinary endpoint
/// returns. <c>app.MapGet("/search", (string? q) => new SitePageResult&lt;SearchPage&gt;(new { Query = q }))</c>. The component reads
/// the site as a template does. It is <c>no-store</c> unless the endpoint or the page sets <c>Cache-Control</c>.
/// </summary>
/// <typeparam name="TComponent">The component to show where a page's template would be, in its own <c>@layout</c> or the default one.</typeparam>
public sealed class SitePageResult<TComponent>(object? parameters = null, int statusCode = StatusCodes.Status200OK) : IResult where TComponent : Microsoft.AspNetCore.Components.IComponent
{
    /// <inheritdoc/>
    public Task ExecuteAsync(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        return httpContext.RequestServices.GetRequiredService<SitePages>()
            .ComponentAsync(httpContext, typeof(TComponent), new Microsoft.AspNetCore.Routing.RouteValueDictionary(parameters), statusCode);
    }
}
