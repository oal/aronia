using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.ObjectPool;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Aronia.AspNetCore;
using Aronia.Content;
using Aronia.Media;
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
    QueryOptions query, SiteAssets assets, OtherMethods methods, PageEndpoints pageEndpoints, IAssetUrls urls, MediaOptions media, PageCache cache, TimeProvider clock, IStorage storage, IOptions<AroniaHostOptions> host, IServiceScopeFactory services, ILogger<SitePages> logger,
    IEnumerable<IPageCacheBypass> bypass)
{
    private readonly IPageCacheBypass[] _bypass = [.. bypass];
    private readonly ConcurrentDictionary<Type, byte> _untemplated = new();

    private readonly FrontEndAssetUrls _urls = new(urls);

    /// <summary>The streams pages are rendered into, kept with their arrays: a few, and none that a very large page grew.</summary>
    private static readonly ObjectPool<MemoryStream> Buffers = new DefaultObjectPool<MemoryStream>(new PageBuffers());

    private sealed class PageBuffers : PooledObjectPolicy<MemoryStream>
    {
        public override MemoryStream Create() => new();

        public override bool Return(MemoryStream obj)
        {
            obj.SetLength(0);
            return obj.Capacity <= 256 * 1024;
        }
    }

    /// <summary>What the pages may load (<see cref="RazorSiteOptions.ContentSecurity"/>); the same for every page, so a shared cache can keep them.</summary>
    private readonly string? _policy = options.ContentSecurity is { } allow ? SiteHeaders.Policy(WithMedia(allow, media), host.Value.EnvironmentKind == EnvironmentKind.Development) : null;

    private bool Development => host.Value.EnvironmentKind == EnvironmentKind.Development;

    /// <summary>With the address of the assets among the images and media, where they have one of their own over plain http (https is allowed as it is).</summary>
    private static ContentSecurity WithMedia(ContentSecurity allow, MediaOptions media) =>
        Uri.TryCreate(media.BaseUrl, UriKind.Absolute, out var url) && url.Scheme == Uri.UriSchemeHttp
            ? new ContentSecurity
            {
                Scripts = allow.Scripts, Styles = allow.Styles, Images = [.. allow.Images, url.GetLeftPart(UriPartial.Authority)], Media = [.. allow.Media, url.GetLeftPart(UriPartial.Authority)],
                Fonts = allow.Fonts, Connect = allow.Connect, Frames = allow.Frames, Forms = allow.Forms,
            }
            : allow;

    // ---------------------------------------------------------------------------------------------------------------
    // Requests
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>The page at the request's path, its redirect, or the site's 404 page.</summary>
    public async Task PageAsync(HttpContext context)
    {
        var request = context.RequestServices.GetRequiredService<SiteRequest>();
        var (deadline, ownsDeadline) = PageDeadline.Start(context, options.PageTimeout, clock);
        try
        {
            var target = await OpenAsync(context, request).ConfigureAwait(false);
            await AnswerAsync(context, request, target).ConfigureAwait(false);
            StatisticsRoutes.Answered(context, request, known: !target.Unknown);
        }
        catch (Exception exception) when (Handles(context, exception))
        {
            await FailAsync(context, request, AsPageTimeout(exception, deadline)).ConfigureAwait(false);
        }
        finally
        {
            if (ownsDeadline)
            {
                deadline?.Dispose();
            }
        }
    }

    /// <summary>A read cancelled because the page view's own time limit ran out is a <see cref="PageTimeoutException"/>, not a visitor who left.</summary>
    private static Exception AsPageTimeout(Exception exception, PageDeadline? deadline) =>
        exception is PageTimeoutException ? exception
        : deadline is { Expired: true } && exception is OperationCanceledException ? new PageTimeoutException(deadline.Limit, exception)
        : exception;

    /// <summary>The token the page's reads take: the page view's deadline (or the visitor's leaving), else the request's.</summary>
    private static CancellationToken ReadToken(HttpContext context) =>
        PageDeadline.Current(context)?.Token ?? context.RequestAborted;

    private async Task AnswerAsync(HttpContext context, SiteRequest request, RequestTarget target)
    {
        var token = ReadToken(context);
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
        if (_bypass.Any(rule => rule.Bypass(context)))
        {
            request.BypassCache = true;
            request.CacheControl = "no-store";
        }
        PageRender? render = null;
        if (KeyOf(context, request) is { } key)
        {
            var view = request.Site.Scope.View ?? registry.View;
            var (kept, mine) = await KeptOrRenderAsync(context, key, view, token).ConfigureAwait(false);
            if (kept is not null)
            {
                request.Kept = kept;
                await SendAsync(context, kept).ConfigureAwait(false);
                return;
            }
            render = mine;
            if (HttpMethods.IsGet(context.Request.Method) && cache.Begin() is { } ticket)
            {
                request.Keeping = new PageKeeping(key, ticket, view, new Dictionary<string, StringValues>(context.Response.Headers, StringComparer.OrdinalIgnoreCase));
                request.Render = render;
            }
        }
        try
        {
            await ResolveAndAnswerAsync(context, request, target).ConfigureAwait(false);
        }
        finally
        {
            // A render whose page is kept ends where that is decided (Keepable); any other ends here.
            if (render is { Held: false })
            {
                cache.End(render, again: context.RequestAborted.IsCancellationRequested);
            }
        }
    }

    /// <summary>
    /// The kept page a request is answered with, if there is one, also one that another request renders while this one waits: after a publish,
    /// everyone who asks for a page at once would render it (docs/spec/07-frontend.md#the-page-cache). Otherwise the request renders the page
    /// itself, and for those waiting when it was given the render.
    /// </summary>
    private async ValueTask<(KeptPage? Kept, PageRender? Render)> KeptOrRenderAsync(HttpContext context, PageKey key, SchemaView view, CancellationToken token)
    {
        // Only a GET's page is kept, so only a GET renders for others or waits.
        if (!HttpMethods.IsGet(context.Request.Method))
        {
            return (cache.Find(key, view), null);
        }
        DateTimeOffset? until = null;
        var waited = 0;
        while (true)
        {
            var (kept, lead, wait) = cache.Turn(key, view);
            if (wait is null)
            {
                return (kept, lead);
            }
            // Renders that keep nothing would otherwise have those left take turns, one render after another.
            if (waited++ == PageCache.MostRendersWaited)
            {
                return default;
            }
            // The two seconds are for all of its waiting, not for each render.
            until ??= clock.GetUtcNow() + PageCache.MostWait;
            if (!await cache.WaitAsync(wait, until.Value - clock.GetUtcNow(), token).ConfigureAwait(false))
            {
                return (cache.Find(key, view), null);
            }
        }
    }

    private async Task ResolveAndAnswerAsync(HttpContext context, SiteRequest request, RequestTarget target)
    {
        var path = request.RenderPath is { } rendered ? RequestedPath.AsGiven(rendered) : PathOf(context.Request);
        var resolved = await request.Site.ResolveAsync(path, context.RequestAborted).ConfigureAwait(false);
        if (resolved is ResolvedNothing && pageEndpoints.Split(path.Path) is var (parent, name) && await EndpointAsync(context, request, RequestedPath.OfServer(parent, ParentOf(path.Written)), name).ConfigureAwait(false))
        {
            return;
        }
        switch (resolved)
        {
            case ResolvedRedirect redirect:
                Redirect(context, request, HostRules.RedirectTo(redirect, target.Locale, request.Preview is not null, request.Address), redirect.Status);
                break;
            case ResolvedPage page:
                request.Page = page;
                request.Body = (TemplateFor(page), new Dictionary<string, object?> { ["Entry"] = page.Page.Entry });
                await RenderAsync(context, request, request.AnswerStatus ?? StatusCodes.Status200OK).ConfigureAwait(false);
                break;
            case ResolvedRestricted restricted:
                await RestrictedAsync(context, request, restricted).ConfigureAwait(false);
                break;
            case ResolvedGone:
                await NotFoundAsync(context, request, gone: true, StatusCodes.Status410Gone).ConfigureAwait(false);
                break;
            case ResolvedNothing when methods.Allowed(context) is { } allowed:
                // The app has something here for other methods: what ASP.NET Core answers without a site behind it.
                context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
                context.Response.Headers.Allow = allowed;
                context.Response.Headers.CacheControl = "no-store";
                break;
            case ResolvedNothing nothing:
                await NotFoundAsync(context, request, nothing.Gone).ConfigureAwait(false);
                break;
        }
    }

    /// <summary>
    /// Answers an endpoint of the page at <paramref name="parent"/> (docs/spec/07-frontend.md#page-endpoints): its handler, or the
    /// parent's redirect with the endpoint's name after it, or the parent's refusal. False where the parent has no such endpoint.
    /// </summary>
    private async Task<bool> EndpointAsync(HttpContext context, SiteRequest request, RequestedPath parent, string name)
    {
        var earlier = request.Site;
        if (earlier.Scope.Stega)
        {
            // Marks are for the page in the admin's pane, and would be junk in a feed or JSON. What the missed read tagged
            // doesn't matter here: a preview is never kept.
            request.Open(context, readers.Open(request.Site.Scope with { Stega = false }, request.RequestedLocale, map.Current.Includes),
                request.Address, request.Preview, request.OffOrigin, request.SitePerRequest);
        }
        switch (await request.Site.ResolveAsync(parent, context.RequestAborted).ConfigureAwait(false))
        {
            case ResolvedPage page when pageEndpoints.Find(page.Page.Entry.GetType(), name) is { } endpoint:
                request.Page = page;
                request.PageEndpoint = name;
                await AnswerAsync(context, request, endpoint).ConfigureAwait(false);
                return true;
            case ResolvedRedirect redirect:
                Redirect(context, request, PageEndpoints.Append(HostRules.RedirectTo(redirect, request.Site.Locale, request.Preview is not null, request.Address), name), redirect.Status);
                return true;
            case ResolvedGone:
                await NotFoundAsync(context, request, gone: true, StatusCodes.Status410Gone).ConfigureAwait(false);
                return true;
            case ResolvedRestricted restricted:
                await RestrictedAsync(context, request, restricted).ConfigureAwait(false);
                return true;
            default:
                // The site's 404 page, read as the path's.
                request.Open(context, earlier, request.Address, request.Preview, request.OffOrigin, request.SitePerRequest);
                return false;
        }
    }

    /// <summary>
    /// Runs a page endpoint's handler. What it writes is held until it returns, like a page, so the response carries the cache tags of
    /// every read; a 404 it answers without a body of its own is the site's 404 page.
    /// </summary>
    private async Task AnswerAsync(HttpContext context, SiteRequest request, PageEndpoints.Mapped endpoint)
    {
        var response = context.Response;
        var body = response.Body;
        using var answer = new MemoryStream();
        response.Body = answer;
        try
        {
            await endpoint.Handler(context).ConfigureAwait(false);
        }
        finally
        {
            response.Body = body;
        }
        if (request.NothingFound || response.StatusCode == StatusCodes.Status404NotFound && answer.Length == 0)
        {
            await AgainAsync(context, request, next => NotFoundAsync(context, next, gone: false)).ConfigureAwait(false);
            return;
        }
        if (response.Headers.Location is [{ } location])
        {
            response.Headers.Location = PreviewRules.Ascii(PathOf(location, context.Request));
        }
        Finish(context, request, response.StatusCode);
        response.ContentLength = answer.Length;
        if (!HttpMethods.IsHead(context.Request.Method))
        {
            await body.WriteAsync(answer.GetBuffer().AsMemory(0, (int)answer.Length), context.RequestAborted).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// A page of the app's own in the site's document and layout, or alone (<paramref name="bare"/>). In a page endpoint it is the
    /// endpoint's page, read and cached as the endpoint is.
    /// </summary>
    public async Task ComponentAsync(HttpContext context, Type component, IReadOnlyDictionary<string, object?> parameters, int status, bool bare = false)
    {
        var request = context.RequestServices.GetRequiredService<SiteRequest>();
        if (request.PageEndpoint is not null)
        {
            // The endpoint's handler returned it: the endpoint answers what it says, and fails as the endpoint.
            request.Body = (component, parameters);
            await RenderAsync(context, request, status, bare).ConfigureAwait(false);
            return;
        }
        if (!context.RequestServices.GetRequiredService<HostNames>().On(context).Site)
        {
            // The CMS's host name, where the site has another: the site's pages and their scripts never run on the admin's origin.
            // Where it is the app's page for a failure, that failure stays what the caller is told.
            var failure = context.Features.Get<IStatusCodeReExecuteFeature>()?.OriginalStatusCode
                ?? (context.Features.Get<IExceptionHandlerFeature>() is null ? null : status >= StatusCodes.Status400BadRequest ? status : StatusCodes.Status500InternalServerError);
            context.Response.StatusCode = failure ?? StatusCodes.Status404NotFound;
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers.Remove("ETag");
            context.Response.ContentType = null;
            return;
        }
        // What the app puts in it is the app's to call cacheable: it sets Cache-Control itself, before or while it renders (Finish
        // keeps to the visitor what was read with their groups).
        request.CacheControl = "no-store";
        var (deadline, ownsDeadline) = PageDeadline.Start(context, options.PageTimeout, clock);
        try
        {
            var target = await OpenAsync(context, request, named: true).ConfigureAwait(false);
            if (target.Unknown)
            {
                await NotFoundAsync(context, request, gone: false).ConfigureAwait(false);
                return;
            }
            request.Body = (component, parameters);
            await RenderAsync(context, request, status, bare).ConfigureAwait(false);
        }
        catch (Exception exception) when (Handles(context, exception))
        {
            await FailAsync(context, request, AsPageTimeout(exception, deadline)).ConfigureAwait(false);
        }
        finally
        {
            if (ownsDeadline)
            {
                deadline?.Dispose();
            }
        }
    }

    /// <summary>
    /// The site and locale a path is on, for a post that comes to an address of the front end's own
    /// (<c>/__aronia/form</c>): the request's host name picks the site, and the path (or the posted locale where
    /// paths name none) picks the locale. Null when the host name is no site's.
    /// </summary>
    public async Task<(string Site, string Locale, PreviewSession? Preview)?> LocateAsync(HttpContext context, string path, string? askedLocale = null)
    {
        ArgumentNullException.ThrowIfNull(path);
        var url = UrlOf(context.Request);
        var (preview, _) = await PreviewRoutes.ResolveAsync(context, context.RequestAborted).ConfigureAwait(false);
        var site = Site(url, preview, out var known);
        if (!known)
        {
            return null;
        }
        if (preview is not null && preview.Site != site.Id)
        {
            preview = null;
        }
        var address = origins.AddressOf(site.Id);
        var target = HostRules.Target(site, address, url is null ? null : origins.Match(url), url,
            preview is null ? null : PreviewRules.RequestedLocale(url ?? Nowhere, Header(context.Request)), preview is not null);
        if (target.Unknown)
        {
            return null;
        }
        var locale = target.Locale ?? (site.PathsNameLocale ? site.LocaleOfPath(path) : site.DefaultLocale);
        if (!site.PathsNameLocale && !string.IsNullOrEmpty(askedLocale) && site.Locales.Contains(askedLocale, StringComparer.Ordinal))
        {
            locale = askedLocale;
        }
        return (site.Id, locale, preview);
    }

    /// <summary>
    /// Renders the site's page at <paramref name="path"/> with <paramref name="status"/> for a form post: the posted
    /// page in the site's document and layout, never from nor into the page cache and never kept by a shared cache.
    /// What is there is resolved in the request's site and preview, in the path's locale.
    /// </summary>
    public async Task RenderPageAsync(HttpContext context, string path, int status, string? locale = null,
        Type? fallback = null, IReadOnlyDictionary<string, object?>? fallbackParameters = null, Action? onFallback = null)
    {
        ArgumentNullException.ThrowIfNull(path);
        var request = context.RequestServices.GetRequiredService<SiteRequest>();
        var (deadline, ownsDeadline) = PageDeadline.Start(context, options.PageTimeout, clock);
        try
        {
            request.BypassCache = true;
            request.CacheControl = "no-store";
            request.AnswerStatus = status;
            request.RenderPath = path;
            request.RenderLocale = locale;
            var target = await OpenAsync(context, request).ConfigureAwait(false);
            if (target.Unknown)
            {
                if (fallback is null)
                {
                    await NotFoundAsync(context, request, gone: false).ConfigureAwait(false);
                    return;
                }
                onFallback?.Invoke();
                await RenderFallbackAsync(context, request, fallback, fallbackParameters, status).ConfigureAwait(false);
                return;
            }
            if (fallback is null)
            {
                await ResolveAndAnswerAsync(context, request, target).ConfigureAwait(false);
                return;
            }
            // A form post never runs a page endpoint or a redirect: anything that isn't an entry's page draws the
            // form alone in the site's document.
            var resolved = await request.Site.ResolveAsync(RequestedPath.AsGiven(path), context.RequestAborted).ConfigureAwait(false);
            if (resolved is ResolvedPage page)
            {
                request.Page = page;
                request.Body = (TemplateFor(page), new Dictionary<string, object?> { ["Entry"] = page.Page.Entry });
                await RenderAsync(context, request, status).ConfigureAwait(false);
                return;
            }
            onFallback?.Invoke();
            await RenderFallbackAsync(context, request, fallback, fallbackParameters, status).ConfigureAwait(false);
        }
        catch (Exception exception) when (Handles(context, exception))
        {
            await FailAsync(context, request, AsPageTimeout(exception, deadline), sensitive: true).ConfigureAwait(false);
        }
        finally
        {
            if (ownsDeadline)
            {
                deadline?.Dispose();
            }
        }
    }

    /// <summary>Draws a component of a package alone in the site's document, with the status of a form post.</summary>
    private async Task RenderFallbackAsync(HttpContext context, SiteRequest request, Type fallback, IReadOnlyDictionary<string, object?>? parameters, int status)
    {
        request.Page = null;
        request.Body = (fallback, parameters is null ? new Dictionary<string, object?>() : new Dictionary<string, object?>(parameters));
        await RenderAsync(context, request, status).ConfigureAwait(false);
    }

    /// <summary>
    /// Finds what the request is for and opens the site for reading; with <paramref name="named"/>, in the path's own locale
    /// though nothing is resolved there (a page of the app's).
    /// </summary>
    public async Task<RequestTarget> OpenAsync(HttpContext context, SiteRequest request, bool named = false)
    {
        var token = ReadToken(context);
        var url = UrlOf(context.Request);
        // The reads themselves are given the visitor's token, never the page's deadline: Npgsql runs its cancellation
        // callbacks synchronously, and a database that never answers would keep them waiting. The deadline only bounds
        // how long the page waits for them.
        var requestAborted = context.RequestAborted;
        var (preview, previewPresented) = await PageDeadline.Within(PreviewRoutes.ResolveAsync(context, requestAborted), token).ConfigureAwait(false);
        request.PreviewPresented = previewPresented;
        var site = Site(url, preview, out var known);
        if (preview is not null && preview.Site != site.Id)
        {
            preview = null;
        }
        var address = origins.AddressOf(site.Id);
        var target = !known ? new RequestTarget(null, Unknown: true, OffOrigin: true)
            : HostRules.Target(site, address, url is null ? null : origins.Match(url), url, preview is null ? null : PreviewRules.RequestedLocale(url ?? Nowhere, Header(context.Request)), preview is not null);
        var locale = (request.RenderLocale is { } posted && !site.PathsNameLocale && site.Locales.Contains(posted, StringComparer.Ordinal) ? posted : null)
            ?? target.Locale ?? (named && site.PathsNameLocale ? site.LocaleOfPath(context.Request.Path.Value ?? "/") : null);
        var scope = await PageDeadline.Within(scopes.CreateAsync(new ReadRequest
        {
            Site = site.Id,
            VisitorGroups = preview is null && options.VisitorGroups is { } groups ? await groups(context).ConfigureAwait(false) : null,
            PreviewToken = preview?.Token,
            // Marks are for the admin's pane, which reads them; a preview in a tab of its own has plain text.
            Stega = preview?.AdminOrigin is not null,
            // Hints are for any preview (a tab of its own shows them too); nothing outside one.
            Hints = preview is not null,
            AssetUrls = _urls,
        }, requestAborted).AsTask(), token).ConfigureAwait(false);
        // The reader's own token is the limit alone (not the visitor leaving), so a read it stops throws
        // PageTimeoutException, which Blazor does not take for a cancelled component.
        var pageDeadline = PageDeadline.Current(context);
        var reader = readers.Open(scope with { RateKeys = RateLimiting.CountedKeys(context) }, locale, map.Current.Includes,
            pageDeadline?.Deadline ?? CancellationToken.None, pageDeadline?.Limit ?? TimeSpan.Zero, requestAborted);
        request.Open(context, reader, address, preview, target.OffOrigin, sitePerRequest: options.Site is null && registry.ServedSites.Count > 1);
        request.RequestedLocale = locale;
        return target;
    }

    /// <summary>The site a request that shows no page is for (null for a host name no site has), and whether it is in a preview.</summary>
    public async Task<(string? Site, bool Preview)> SiteOfAsync(HttpContext context)
    {
        var preview = await PreviewRoutes.SessionAsync(context).ConfigureAwait(false);
        var site = Site(UrlOf(context.Request), preview, out var known);
        return (known ? site.Id : null, preview is not null);
    }

    private static readonly Uri Nowhere = new("http://aronia.invalid/");

    /// <summary>The request's URL, its path as it was written: a decoded one can't be told from one with other characters encoded.</summary>
    internal static Uri? UrlOf(HttpRequest request) =>
        Uri.TryCreate($"{request.Scheme}://{request.Host.ToUriComponent()}{request.PathBase.ToUriComponent()}{PathOf(request).Written}{request.QueryString.ToUriComponent()}", UriKind.Absolute, out var url) ? url : null;

    /// <summary>The request's path below the app's own (<see cref="HttpRequest.PathBase"/>), with how the request line had it.</summary>
    internal static RequestedPath PathOf(HttpRequest request)
    {
        var path = request.Path.Value is { Length: > 0 } value ? value : "/";
        var target = request.HttpContext.Features.Get<IHttpRequestFeature>()?.RawTarget ?? "";
        var query = target.IndexOf('?', StringComparison.Ordinal);
        var written = query < 0 ? target : target[..query];
        var above = request.PathBase.ToUriComponent();
        return RequestedPath.OfServer(path, written.StartsWith('/') && written.StartsWith(above, StringComparison.OrdinalIgnoreCase) ? written[above.Length..] : null);
    }

    /// <summary>A path without its last segment.</summary>
    private static string ParentOf(string path) => path.LastIndexOf('/') is > 0 and var at ? path[..at] : "/";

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

    private async Task NotFoundAsync(HttpContext context, SiteRequest request, bool gone, int status = StatusCodes.Status404NotFound)
    {
        request.Page = null;
        if (map.Current.NotFound is not { } template)
        {
            Finish(context, request, status);
            await PlainAsync(context, request, status == StatusCodes.Status410Gone ? "Gone" : "Not found").ConfigureAwait(false);
            return;
        }
        request.Body = (template, new Dictionary<string, object?> { [nameof(NotFoundTemplate.Gone)] = gone });
        await RenderAsync(context, request, status).ConfigureAwait(false);
    }

    /// <summary>
    /// A members-only page the visitor isn't admitted to (M20): the app's <see cref="RazorSiteOptions.OnRestricted"/>, else
    /// the visitors' scheme's challenge (not signed in) or forbid. Never kept by a cache.
    /// </summary>
    private async Task RestrictedAsync(HttpContext context, SiteRequest request, ResolvedRestricted restricted)
    {
        request.Page = null;
        var response = context.Response;
        response.Headers.CacheControl = "private, no-store";
        response.Headers.AppendCommaSeparatedValues("Vary", "Cookie");
        Protect(context, request, html: true);
        if (options.OnRestricted is { } answer)
        {
            // The app's answer stands at the page's address, where a member gets the page.
            response.OnStarting(() =>
            {
                if (!IsOneVisitors(response.Headers.CacheControl.ToString()))
                {
                    response.Headers.CacheControl = "private, no-store";
                }
                return Task.CompletedTask;
            });
            response.StatusCode = restricted.SignedIn ? StatusCodes.Status403Forbidden : StatusCodes.Status401Unauthorized;
            await answer(context, restricted).ConfigureAwait(false);
            return;
        }
        var scheme = options.VisitorScheme;
        if (scheme is null)
        {
            response.StatusCode = restricted.SignedIn ? StatusCodes.Status403Forbidden : StatusCodes.Status401Unauthorized;
            await PlainAsync(context, request, restricted.SignedIn ? "Forbidden" : "Sign in to read this").ConfigureAwait(false);
            return;
        }
        if (restricted.SignedIn)
        {
            await context.ForbidAsync(scheme).ConfigureAwait(false);
        }
        else
        {
            await context.ChallengeAsync(scheme).ConfigureAwait(false);
        }
    }

    private void Redirect(HttpContext context, SiteRequest request, string location, int status)
    {
        Finish(context, request, status);
        context.Response.Headers.Location = PreviewRules.Ascii(location);
    }

    /// <summary>
    /// Renders the request's body in the site's document, or alone (<paramref name="bare"/>: a fragment, without the document, its
    /// layout or structured data). In a page endpoint the endpoint finishes the response.
    /// </summary>
    private async Task RenderAsync(HttpContext context, SiteRequest request, int status, bool bare = false)
    {
        // The locale is the path's once it is resolved, which may be after the request was opened. Chosen before the response is
        // touched: a choice that throws fails like any other part of the page.
        request.Culture = options.Culture?.Invoke(request);
        var response = context.Response;
        response.StatusCode = status;
        var body = response.Body;
        var page = Buffers.Get();
        response.Body = page;
        var endpoint = context.GetEndpoint();
        context.SetEndpoint(assets.With(endpoint));
        if (!context.Request.Host.HasValue)
        {
            // HTTP/1.0 may name no host, and Blazor needs an absolute base address.
            context.Request.Host = new HostString(Nowhere.Host);
        }
        var (culture, uiCulture) = (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture);
        if (request.Culture is { } pages)
        {
            // The page's locale, for what its templates write themselves (docs/spec/07-frontend.md#words-the-site-writes).
            CultureInfo.CurrentCulture = pages;
            CultureInfo.CurrentUICulture = pages;
        }
        try
        {
            // Every read has finished when this returns: the document and everything in it is rendered.
            await new RazorComponentResult(bare ? typeof(FragmentView) : options.App) { PreventStreamingRendering = true }.ExecuteAsync(context).ConfigureAwait(false);
        }
        finally
        {
            response.Body = body;
            context.SetEndpoint(endpoint);
            CultureInfo.CurrentCulture = culture;
            CultureInfo.CurrentUICulture = uiCulture;
            // What a Blazor app's script would read; a site has none. It is added, so a second render would fail on it.
            response.Headers.Remove("blazor-enhanced-nav");
        }
        // Whoever's read it was: once the page view's limit has expired by the time rendering ends, the answer is the
        // 503 error page, never a half-rendered page. The error page's own render (a 500 status) is not cut again.
        if (status < 500 && PageDeadline.Current(context) is { Expired: true } ended)
        {
            if (ended.RequestLeft)
            {
                throw new OperationCanceledException(context.RequestAborted);
            }
            throw new PageTimeoutException(ended.Limit);
        }
        if (request.NothingFound && status is not (StatusCodes.Status404NotFound or StatusCodes.Status410Gone))
        {
            if (request.PageEndpoint is not null)
            {
                // The endpoint answers it.
                return;
            }
            // The page itself found nothing to show (NavigationManager.NotFound()).
            await AgainAsync(context, request, next => NotFoundAsync(context, next, gone: false)).ConfigureAwait(false);
            return;
        }
        if (response.Headers.Location is [{ } location])
        {
            // NavigateTo in a template: Blazor makes the address absolute with the request's host name, which may be anyone's.
            response.Headers.Location = PreviewRules.Ascii(PathOf(location, context.Request));
        }
        var rendered = page.GetBuffer().AsMemory(0, (int)page.Length);
        // What the answer varies by before the site's own (Finish), which the page's key covers.
        var varies = response.Headers.Vary.ToString();
        var html = bare ? rendered : Markup.WithStructuredData(page, request.PageEndpoint is null ? StructuredData(request) : "");
        if (request.PageEndpoint is null)
        {
            Finish(context, request, response.StatusCode);
        }
        html = request.Site.Scope.Stega ? Markup.WithMarksInTextOnly(html) : html;
        var unchanged = request.PageEndpoint is null && IsUnchanged(context, html.Span);
        var keep = request.Keeping is { } keeping && request is { Page: not null, PageEndpoint: null } && !bare ? Keepable(context, request, keeping, html, varies) : null;
        if (keep is not null)
        {
            // The app's middleware may add to the headers as the response starts (a session's cookie, say), so what they came to decides.
            response.OnCompleted(() =>
            {
                keep();
                return Task.CompletedTask;
            });
        }
        if (unchanged)
        {
            response.StatusCode = StatusCodes.Status304NotModified;
            response.ContentType = null;
        }
        else
        {
            response.ContentType ??= Html;
            response.ContentLength = html.Length;
        }
        if (keep is not null)
        {
            // Started before the body is written, so those who wait for this page don't wait for a slow visitor to take it.
            await response.StartAsync(context.RequestAborted).ConfigureAwait(false);
            // From here keeping the page ends the render. Where starting threw (an OnStarting callback), the caller ends it.
            if (request.Render is { } held)
            {
                held.Held = true;
            }
            if (response.HasStarted)
            {
                keep();
            }
        }
        // In a page endpoint the body goes to the endpoint's buffer, which a HEAD request measures and doesn't send.
        if (!unchanged && (!HttpMethods.IsHead(context.Request.Method) || request.PageEndpoint is not null))
        {
            await body.WriteAsync(html, context.RequestAborted).ConfigureAwait(false);
            if (response.HasStarted)
            {
                keep?.Invoke();
            }
        }
        // Only here, where nothing reads or writes it anymore (a kept page is a copy); on every other way out it is left to the garbage collector.
        Buffers.Return(page);
    }

    /// <summary>
    /// Gives a finished page that may be kept its <c>ETag</c>, and says whether the request has that page already (docs/spec/07-frontend.md#the-razor-front-end-m19).
    /// The tag is weak: a proxy or the app may compress the page, and a strong one would then name other bytes, so they weaken or drop it.
    /// </summary>
    private static bool IsUnchanged(HttpContext context, ReadOnlySpan<byte> html)
    {
        var (request, response) = (context.Request, context.Response);
        if (response.StatusCode != StatusCodes.Status200OK || !(HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method)) || response.Headers.ETag.Count > 0
            || response.Headers.SetCookie.Count > 0 || response.Headers.CacheControl.ToString().Contains("no-store", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        var etag = QueryEndpoints.ETagOf(html);
        response.Headers.ETag = "W/" + etag;
        return QueryEndpoints.IfNoneMatch(request, etag);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // The page cache (docs/spec/07-frontend.md#the-page-cache)
    // ---------------------------------------------------------------------------------------------------------------

    private const string Html = "text/html; charset=utf-8";

    /// <summary>
    /// Where a request's page is in the page cache, or null for one that is always rendered: a preview, a visitor the page may show something
    /// of their own (also one the app is setting a cookie for, or has said <c>private</c> or <c>no-store</c> to), and a host name that isn't the site's configured origin (the page may name it, and it
    /// may be made up).
    /// </summary>
    private PageKey? KeyOf(HttpContext context, SiteRequest request)
    {
        if (!cache.Enabled || request.BypassCache || request.Preview is not null || request.PreviewPresented || request.OffOrigin || request.Site.Personal || context.User.Identity?.IsAuthenticated == true
            || context.Response.Headers is var early && (early.SetCookie.Count > 0 || KeptFromOthers(early.CacheControl.ToString()) || !PageCache.IsNeutral(early.Vary.ToString()))
            || !origins.Configured || UrlOf(context.Request) is not { } url || origins.Match(url) is not { Alias: false } match || match.Site.Id != request.Site.Scope.Site.Id
            || !url.IsDefaultPort && !(Uri.TryCreate(request.Address.OriginOf(match.Locale ?? match.Site.DefaultLocale), UriKind.Absolute, out var origin) && origin.Port == url.Port))
        {
            return null;
        }
        return PageKey.Of(match.Site.Id, url);
    }

    /// <summary>Answers with a kept page, with the headers it had.</summary>
    private async Task SendAsync(HttpContext context, KeptPage kept)
    {
        var response = context.Response;
        var early = response.Headers.Vary.ToString();
        foreach (var (name, value) in kept.Headers)
        {
            response.Headers[name] = value;
        }
        if (early.Length > 0)
        {
            // What the app's middleware says of this answer stays beside what the page's had.
            response.Headers.Vary = string.Join(", ", $"{early},{response.Headers.Vary}".Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase));
        }
        response.Headers[PageCache.Header] = "hit";
        if (kept.LimitedAt is { } at)
        {
            // So a cache between here and the visitor counts the time the page was kept here against the limit.
            response.Headers.Age = Math.Max(0, (long)(clock.GetUtcNow() - at).TotalSeconds).ToString(CultureInfo.InvariantCulture);
        }
        if (kept.ETag is { } etag && QueryEndpoints.IfNoneMatch(context.Request, etag))
        {
            response.StatusCode = StatusCodes.Status304NotModified;
            response.ContentType = null;
            return;
        }
        response.StatusCode = StatusCodes.Status200OK;
        response.ContentLength = kept.Html.Length;
        if (!HttpMethods.IsHead(context.Request.Method))
        {
            await response.Body.WriteAsync(kept.Html, context.RequestAborted).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// What keeps a finished page once its response has started; null for a page that isn't kept. A page is, if any shared cache may keep it, for as
    /// long as its <c>Cache-Control</c> says, and nothing it read was purged meanwhile. Not one that sets a cookie, has a <c>nonce</c> (the header
    /// that names it is new in every answer), varies by something its key doesn't have, shows search results (the search index follows a
    /// publish later than its purge does), or where a read threw. Nor one whose visitor left meanwhile: what a template awaited with their token was
    /// canceled, which Blazor lets pass, and the page lacks it.
    /// </summary>
    private Action? Keepable(HttpContext context, SiteRequest request, PageKeeping keeping, ReadOnlyMemory<byte> html, string varies)
    {
        var headers = context.Response.Headers;
        var before = keeping.Before.TryGetValue("Vary", out var early) ? early.ToString() : "";
        if (context.RequestAborted.IsCancellationRequested || context.Response.StatusCode != StatusCodes.Status200OK || request.Site.Personal || request.Site.Searched || request.Site.Failed || !request.Site.Cacheable || !PageCache.CoversVary(varies, before)
            || Lifetime(headers) is null || request.Site.CacheTags is not { Count: > 0 } tags || PageCache.HasNonce(html.Span))
        {
            return null;
        }
        var own = headers.Where(h => !PageCache.IsPerAnswer(h.Key) && !(keeping.Before.TryGetValue(h.Key, out var value) && value == h.Value))
            .Append(new("Content-Type", context.Response.ContentType ?? Html)).ToArray();
        var etag = headers.ETag is [{ } tag] && tag.StartsWith("W/", StringComparison.Ordinal) ? tag[2..] : null;
        var vary = headers.Vary.ToString();
        var page = new KeptPage(html.ToArray(), own, etag, tags, keeping.View, request.Page!.Page.Id, request.Page.Page.Locale) { LimitedAt = request.Limit.Seconds is null ? null : clock.GetUtcNow() };
        headers[PageCache.Header] = "miss";
        var asked = false;
        var render = request.Render;
        return () =>
        {
            if (asked)
            {
                return;
            }
            asked = true;
            var kept = false;
            var stale = false;
            if (PageCache.CoversVary(headers.Vary.ToString(), vary + ",origin") && Lifetime(headers) is { } lifetime)
            {
                kept = cache.Keep(keeping.Key, keeping.Ticket, page, lifetime, out stale);
            }
            if (render is not null)
            {
                cache.End(render, again: kept || stale);
            }
        };
    }

    /// <summary>How long an answer's headers let the cache keep it; null when they don't.</summary>
    private static TimeSpan? Lifetime(IHeaderDictionary headers) =>
        headers.SetCookie.Count > 0 || headers.ContentSecurityPolicy.ToString().Contains("'nonce-", StringComparison.Ordinal)
        || headers.ContentSecurityPolicyReportOnly.ToString().Contains("'nonce-", StringComparison.Ordinal) ? null : PageCache.LifetimeOf(headers.CacheControl.ToString());

    /// <summary>An absolute address on the request's own host as a path, and any other as it is.</summary>
    private static string PathOf(string location, HttpRequest request) =>
        Uri.TryCreate(location, UriKind.Absolute, out var url) && UrlOf(request) is { } here && url.Scheme == here.Scheme && SameHost(url, here) && !url.AbsolutePath.StartsWith("//", StringComparison.Ordinal)
            ? url.PathAndQuery + url.Fragment : location;

    /// <summary>Whether two addresses have the same host name and port, whichever form an internationalized name has in either.</summary>
    private static bool SameHost(Uri a, Uri b) => a.Port == b.Port && string.Equals(a.IdnHost, b.IdnHost, StringComparison.OrdinalIgnoreCase);

    /// <summary>The page's structured data as a script for its head (docs/spec/07-frontend.md#structured-data); nothing on a page that isn't an entry's.</summary>
    private string StructuredData(SiteRequest request) =>
        options.StructuredData && request.Page is { } page && JsonLdGraph.Build(page, request.OwnCanonicalUrl, request.Address, new JsonLdOptions
        {
            CanonicalUrl = request.CanonicalUrl, Title = request.Head?.Title, Description = request.Head?.Description, SiteName = options.SiteName, Organization = options.Organization,
            Nodes = request.JsonLd, ComponentNodes = request.JsonLdRoot.InOrder(),
        }) is { } graph ? $"<script type=\"application/ld+json\">{JsonLdGraph.Text(graph)}</script>" : "";

    /// <summary>The headers every answer has: how it may be cached, what it was made from, and where it may be framed.</summary>
    private void Finish(HttpContext context, SiteRequest request, int status)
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
        Protect(context, request, html: response.ContentType?.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) == true);
        // The headers are written from here on, so a later limit can't change them.
        request.Limit.Closed = true;
        if (request.Preview is not null)
        {
            response.Headers.CacheControl = "private, no-store";
        }
        else
        {
            if (options.VisitorGroups is not null)
            {
                response.Headers.AppendCommaSeparatedValues("Vary", "Cookie");
            }
            response.Headers.CacheControl = CacheControlOf(response, request, status, tags.Count > 0);
        }
        if (request.Limit.Seconds is { } limit)
        {
            response.Headers.CacheControl = CacheLimitRules.Apply(response.Headers.CacheControl.ToString(), limit);
            if (Development)
            {
                response.Headers[CacheLimitRules.Header] = request.Limit.Describe();
            }
        }
    }

    /// <summary>The protective headers (docs/spec/09-security.md#a-sites-pages): the admin may frame a page in its preview pane, and who the app allows any.</summary>
    private void Protect(HttpContext context, SiteRequest request, bool html) =>
        SiteHeaders.Write(context.Response.Headers, html, _policy, options.FrameAncestors, request.Preview?.AdminOrigin);

    /// <summary>
    /// How an answer may be kept. A page, a redirect, a not-found and a gone answer are until a tag purges them, so only with one; an error and
    /// what a made-up host name got never are. A page where a read threw is <c>no-store</c>. What the app or the template set as
    /// <c>private</c> or <c>no-store</c> stays; anything else it set is dropped where the answer was read with a visitor's groups.
    /// </summary>
    private string CacheControlOf(HttpResponse response, SiteRequest request, int status, bool tagged)
    {
        if (request.BypassCache)
        {
            return "no-store";
        }
        var own = response.Headers.CacheControl.ToString();
        var shared = request.Site.Personal && own.Length > 0 && !IsOneVisitors(own);
        if (shared)
        {
            own = "";
        }
        if ((request.Site.Failed || !request.Site.Cacheable) && !KeptFromOthers(own))
        {
            return "no-store";
        }
        if (request.OffOrigin || registry.IsOutdated || status is not (200 or (>= 300 and <= 308) or 404 or 410))
        {
            return status < 500 && KeptFromOthers(own) ? own : "no-store";
        }
        var answer = shared ? OneVisitors
            : own.Length > 0 && (KeptFromOthers(own) || request.CacheControl is not null) ? own
            : request.CacheControl is { } policy ? policy
            : request.Site.Personal ? OneVisitors
            : !tagged || LeavesTheSite(response) ? "no-store"
            : options.CacheControl;
        // A request that carried a preview cookie that was refused is never public: at most private, max-age=0
        // (no-store is stronger and stays), whatever the template set.
        return request.PreviewPresented && !answer.Contains("no-store", StringComparison.OrdinalIgnoreCase) ? OneVisitors : answer;
    }

    /// <summary>How an answer read with a visitor's groups is kept: by their browser alone.</summary>
    private const string OneVisitors = "private, max-age=0";

    /// <summary>Whether a <c>Cache-Control</c> keeps the whole answer from shared caches: a <c>private</c> that names headers is about those alone.</summary>
    private static bool IsOneVisitors(string cacheControl) =>
        CacheControlHeaderValue.TryParse(cacheControl, out var parsed) && (parsed.NoStore || parsed is { Private: true, Public: false, PrivateHeaders.Count: 0 });

    private static bool KeptFromOthers(string cacheControl) =>
        cacheControl.Contains("private", StringComparison.OrdinalIgnoreCase) || cacheControl.Contains("no-store", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether an answer names the host name it was asked on, which may be made up: a redirect that couldn't be a path.</summary>
    private static bool LeavesTheSite(HttpResponse response) =>
        response.Headers.Location is [{ } location] && Uri.TryCreate(location, UriKind.Absolute, out var url) && UrlOf(response.HttpContext.Request) is { } here && SameHost(url, here);

    /// <summary>
    /// Whether an exception gets the site's answer: not one of a visitor who left (a cancellation, or the page's
    /// timeout at the same moment), nor one too late to answer.
    /// </summary>
    internal static bool Handles(HttpContext context, Exception exception) =>
        !context.Response.HasStarted
        && !(exception is OperationCanceledException && context.RequestAborted.IsCancellationRequested)
        && !(exception is PageTimeoutException && context.RequestAborted.IsCancellationRequested);

    private async Task FailAsync(HttpContext context, SiteRequest request, Exception exception, bool sensitive = false)
    {
        if (exception is ProblemException { Problem: { Code: ProblemCode.Usage, Reason: "badCursor" } })
        {
            // The next page's cursor came back from the address bar, made up or from before a change: there is no such page.
            try
            {
                await AgainAsync(context, request, next => NotFoundAsync(context, next, gone: false)).ConfigureAwait(false);
                return;
            }
            catch (Exception second) when (Handles(context, second))
            {
                // The 404 page failed: that is what went wrong now.
                exception = second;
            }
        }
        if (Development && !sensitive)
        {
            // The developer exception page says what and where.
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(exception);
        }
        if (exception is not QuietException)
        {
            // A form post's page may hold a visitor's answer in an exception's message: there only the type and the
            // stack trace are logged. Other page failures log the exception as before.
            if (sensitive)
            {
                FailedSafely(context.Request.Path, context.TraceIdentifier, SafeFailure(exception));
            }
            else
            {
                Failed(exception, context.Request.Path, context.TraceIdentifier);
            }
        }
        var status = StatusOf(context, exception);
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
                if (sensitive)
                {
                    ErrorPageFailedSafely(SafeFailure(second));
                }
                else
                {
                    ErrorPageFailed(second);
                }
            }
        }
        Clear(context);
        context.Response.StatusCode = status;
        context.Response.Headers.CacheControl = "no-store";
        await PlainAsync(context, request, "Something went wrong").ConfigureAwait(false);
    }

    /// <summary>
    /// Runs what the site answers beside its pages (the sitemap, robots.txt, preview's routes): a failure is the same status and
    /// headers a page's is, in a line of text.
    /// </summary>
    public async Task GuardAsync(HttpContext context, Func<HttpContext, Task> answer)
    {
        SiteHeaders.Write(context.Response.Headers, html: false, policy: null, frameAncestors: [], admin: null);
        try
        {
            await answer(context).ConfigureAwait(false);
        }
        catch (Exception exception) when (!Development && Handles(context, exception))
        {
            Failed(exception, context.Request.Path, context.TraceIdentifier);
            Clear(context);
            context.Response.StatusCode = StatusOf(context, exception);
            context.Response.Headers.CacheControl = "no-store";
            context.Response.ContentType = "text/plain; charset=utf-8";
            await context.Response.WriteAsync("Something went wrong", context.RequestAborted).ConfigureAwait(false);
        }
    }

    /// <summary>500, or 503 while the database is restarting or out of reach, or the page view ran out of its time: crawlers and caches come back later.</summary>
    private int StatusOf(HttpContext context, Exception exception)
    {
        if (exception is not PageTimeoutException && !storage.IsUnavailable(exception) && exception is not ProblemException { Problem.Code: ProblemCode.Unavailable })
        {
            return StatusCodes.Status500InternalServerError;
        }
        context.Response.Headers.RetryAfter = "1";
        return StatusCodes.Status503ServiceUnavailable;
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

    /// <summary>
    /// Drops what a render that isn't sent wrote about itself; headers the app's middleware set stay, and so does that nobody else
    /// may keep the answer.
    /// </summary>
    private static void Clear(HttpContext context)
    {
        context.Response.Headers.ContentLength = null;
        context.Response.Headers.ContentType = default;
        if (!KeptFromOthers(context.Response.Headers.CacheControl.ToString()))
        {
            context.Response.Headers.CacheControl = default;
        }
        context.Response.Headers.Location = default;
    }

    private async Task PlainAsync(HttpContext context, SiteRequest request, string text)
    {
        Protect(context, request, html: true);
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

    /// <summary>The exception's type and stack traces, for each exception in the chain, and never its message.</summary>
    internal static string SafeFailure(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var text = new StringBuilder();
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (text.Length > 0)
            {
                text.Append("\nCaused by ");
            }
            var type = current.GetType();
            text.Append(type.FullName ?? type.Name);
            if (current.StackTrace is { Length: > 0 } stack)
            {
                text.Append('\n').Append(stack);
            }
        }
        return text.ToString();
    }

    [LoggerMessage(LogLevel.Error, "The page at {Path} failed to render ({TraceId}).")]
    private partial void Failed(Exception exception, PathString path, string traceId);

    [LoggerMessage(LogLevel.Error, "The site's error page failed to render too; the visitor got a plain one.")]
    private partial void ErrorPageFailed(Exception exception);

    [LoggerMessage(LogLevel.Error, "The page at {Path} failed to render ({TraceId}): {Failure}")]
    private partial void FailedSafely(PathString path, string traceId, string failure);

    [LoggerMessage(LogLevel.Error, "The site's error page failed to render too ({Failure}); the visitor got a plain one.")]
    private partial void ErrorPageFailedSafely(string failure);
}

/// <summary>
/// A component of the site alone, without the site's document, its layout or structured data: a fragment a script loads into a
/// page (docs/spec/07-frontend.md#page-endpoints). What a page endpoint or an ordinary endpoint returns:
/// <c>blog.MapPageEndpoint&lt;Blog&gt;("more", (SitePage&lt;Blog&gt; blog, string? after) =&gt; new SiteFragmentResult&lt;MorePosts&gt;(new { After = after }))</c>.
/// The component reads the site as a template does. From an endpoint of the app's own it is <c>no-store</c> unless the endpoint
/// or the component sets <c>Cache-Control</c>, and never public when read with a visitor's groups; from a page endpoint it is cached as the endpoint is. It is a 404 on the CMS's host
/// name where the site has another, as <see cref="SitePageResult{TComponent}"/> is.
/// </summary>
/// <typeparam name="TComponent">The component.</typeparam>
public sealed class SiteFragmentResult<TComponent>(object? parameters = null, int statusCode = StatusCodes.Status200OK) : IResult where TComponent : Microsoft.AspNetCore.Components.IComponent
{
    /// <inheritdoc/>
    public Task ExecuteAsync(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        return httpContext.RequestServices.GetRequiredService<SitePages>()
            .ComponentAsync(httpContext, typeof(TComponent), new Microsoft.AspNetCore.Routing.RouteValueDictionary(parameters), statusCode, bare: true);
    }
}

/// <summary>
/// A page of the app's own (a search page, a form's answer) in the site's document and layout: what an ordinary endpoint
/// returns. <c>app.MapMethods("/search", ["GET", "HEAD"], (string? q) => new SitePageResult&lt;SearchPage&gt;(new { Query = q }))</c>. The component reads
/// the site as a template does. It is <c>no-store</c> unless the endpoint or the page sets <c>Cache-Control</c>, and never public when
/// read with a visitor's groups. Like the site's
/// other pages it is a 404 on the CMS's host name where the site has another; the endpoint's handler has run by then.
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
