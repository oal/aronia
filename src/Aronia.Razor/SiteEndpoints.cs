using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Aronia.AspNetCore;
using Aronia.Query;
using Aronia.RateLimits;
using Aronia.Reading;
using Aronia.Schema;

namespace Aronia.Razor;

/// <summary>
/// The site's addresses, mapped with <c>MapAronia()</c>: preview's routes, those of the statistics where the host counts any, <c>sitemap.xml</c>, <c>robots.txt</c>, and every path
/// no other endpoint of the app has. The last three come after everything else by their order, so an app's own endpoint or
/// static file at the same address wins, whichever was mapped first.
/// </summary>
internal sealed partial class SiteEndpoints(ILogger<SiteEndpoints> logger) : ISiteEndpoints
{
    /// <summary>The most URLs a sitemap may have (sitemaps.org).</summary>
    private const int MaxUrls = 50_000;

    private static readonly string[] Read = [HttpMethods.Get, HttpMethods.Head];

    public void Map(IEndpointRouteBuilder endpoints)
    {
        var site = endpoints.MapGroup("").WithMetadata(new SiteSurface());
        site.RequireRateLimit(RateLimitPolicies.Query);
        site.ExcludeFromDescription();
        site.Map(PreviewRules.Path, Guarded(PreviewRoutes.RouteAsync));
        site.MapMethods(PreviewRules.Path + "/exit", [HttpMethods.Get], PreviewRoutes.ExitAsync);
        site.MapMethods(PreviewRules.Path + "/stream", [HttpMethods.Get], Guarded(PreviewRoutes.StreamAsync));
        site.MapMethods(EmbeddedScript.Overlay.Path, Read, EmbeddedScript.Overlay.WriteAsync);
        if (StatisticsRoutes.Collector(endpoints.ServiceProvider) is not null)
        {
            // A policy of its own: what browsers post never uses up the reads of the pages.
            site.Map(StatisticsRoutes.CollectPath, StatisticsRoutes.CollectAsync).RequireRateLimit(RateLimitPolicies.Statistics);
            site.MapMethods(StatisticsRoutes.Script.Path, Read, StatisticsRoutes.Script.WriteAsync);
        }
        site.MapMethods("/sitemap.xml", Read, Guarded(SitemapAsync)).WithOrder(int.MaxValue - 1);
        site.MapMethods("/robots.txt", Read, Guarded(RobotsAsync)).WithOrder(int.MaxValue - 1);
        site.MapMethods("{**path}", Read, PageAsync).WithOrder(int.MaxValue).WithDisplayName("Aronia site pages");
        // Addresses packages map on the site's own host (forms' /__aronia/form and script), with their own limits.
        var package = endpoints.MapGroup("").WithMetadata(new SiteSurface());
        foreach (var route in endpoints.ServiceProvider.GetServices<ISiteRoute>())
        {
            route.Map(package);
        }
    }

    private static RequestDelegate Guarded(RequestDelegate answer) =>
        context => context.RequestServices.GetRequiredService<SitePages>().GuardAsync(context, next => answer(next));

    private static Task PageAsync(HttpContext context)
    {
        var path = context.Request.Path;
        if (path.StartsWithSegments(RenderedSite.Path, StringComparison.OrdinalIgnoreCase) || context.RequestServices.GetRequiredService<HostNames>().On(context).Cms &&
            (path.StartsWithSegments("/api/authoring", StringComparison.OrdinalIgnoreCase) || path.StartsWithSegments("/api/query", StringComparison.OrdinalIgnoreCase)))
        {
            // An address of the CMS that it doesn't have: the API's own problem (ApiFallbackProblems), not the site's 404 page.
            var allowed = context.RequestServices.GetRequiredService<OtherMethods>().Allowed(context);
            context.Response.StatusCode = allowed is null ? StatusCodes.Status404NotFound : StatusCodes.Status405MethodNotAllowed;
            context.Response.Headers.Allow = allowed;
            return Task.CompletedTask;
        }
        return context.RequestServices.GetRequiredService<SitePages>().PageAsync(context);
    }

    /// <summary>
    /// Every page's URL with its other locales' and its last change, for each locale or, with a host per locale, the request
    /// host's. It carries the routes listing's cache tags.
    /// </summary>
    private async Task SitemapAsync(HttpContext context)
    {
        var services = context.RequestServices;
        var request = services.GetRequiredService<SiteRequest>();
        var target = await services.GetRequiredService<SitePages>().OpenAsync(context, request).ConfigureAwait(false);
        if (Elsewhere(context, target))
        {
            return;
        }
        var engine = services.GetRequiredService<QueryEngine>();
        var query = services.GetRequiredService<QueryOptions>();
        var options = services.GetRequiredService<RazorSiteOptions>();
        var registry = services.GetRequiredService<SchemaRegistry>();
        // Published pages anyone may see: a preview and a visitor's own pages have no place in it.
        var readers = services.GetRequiredService<SiteReaders>();
        var scope = await services.GetRequiredService<ReadScopes>().CreateAsync(new ReadRequest { Site = request.Site.Scope.Site.Id }, context.RequestAborted).ConfigureAwait(false);
        var tags = new List<string>();
        var routes = new List<SeoRules.Route>();
        // Every locale's, also where the sitemap has one: a page points to its other locales.
        var hidden = new HashSet<(string Locale, Guid Entry)>();
        var failed = false;
        foreach (var locale in options.HiddenFromSearch is null ? [] : scope.Site.Locales)
        {
            var reader = readers.Open(scope, locale);
            hidden.UnionWith((await options.HiddenFromSearch!(reader, context.RequestAborted).ConfigureAwait(false)).Select(entry => (locale, entry)));
            tags.AddRange(reader.CacheTags);
            failed |= reader.Failed;
        }
        foreach (var locale in target.Locale is { } only ? [only] : scope.Site.Locales)
        {
            string? cursor = null;
            do
            {
                var page = await engine.RoutesAsync(scope, locale, query.MaxLimit, cursor, context.RequestAborted).ConfigureAwait(false);
                tags.AddRange(page.CacheTags);
                routes.AddRange(page.Body!["items"]!.AsArray().OfType<JsonObject>()
                    .Select(r => (Entry: Guid.Parse((string)r["id"]!), Route: r)).Where(r => !hidden.Contains((locale, r.Entry)))
                    .Select(r => new SeoRules.Route((string)r.Route["path"]!, locale, (string)r.Route["lastModified"]!,
                        r.Route["alternates"]!.AsObject().Where(a => !hidden.Contains((a.Key, r.Entry))).ToDictionary(a => a.Key, a => (string)a.Value!, StringComparer.Ordinal))));
                cursor = (string?)page.Body["next"];
            }
            while (cursor is not null && routes.Count <= MaxUrls);
        }
        if (routes.Count > MaxUrls)
        {
            TooManyUrls(scope.Site.Id, MaxUrls);
            routes.RemoveRange(MaxUrls, routes.Count - MaxUrls);
        }
        var budget = query.Budget(tags, scope.Site.Id);
        context.Response.Headers[query.TagHeader] = string.Join(',', budget);
        if (!request.Address.Indexable || request.Preview is not null)
        {
            context.Response.Headers["X-Robots-Tag"] = "noindex";
        }
        await WriteAsync(context, request, "application/xml; charset=utf-8", SeoRules.Sitemap(routes, locale => OriginOf(context, request, locale)),
            scope.Personal ? "private, max-age=0" : failed || registry.IsOutdated ? "no-store" : "public, max-age=0, s-maxage=3600, stale-while-revalidate=60").ConfigureAwait(false);
    }

    [LoggerMessage(LogLevel.Warning, "The site {Site} has more than {Limit} pages, the most a sitemap takes: sitemap.xml has the first. Map an endpoint of the app's own at /sitemap.xml that answers a sitemap index.")]
    private partial void TooManyUrls(string site, int limit);

    /// <summary>Nothing for search engines where the site isn't indexable (any environment but production, unless configured), else everything and the sitemap.</summary>
    private static async Task RobotsAsync(HttpContext context)
    {
        var request = context.RequestServices.GetRequiredService<SiteRequest>();
        var target = await context.RequestServices.GetRequiredService<SitePages>().OpenAsync(context, request).ConfigureAwait(false);
        if (Elsewhere(context, target))
        {
            return;
        }
        await WriteAsync(context, request, "text/plain; charset=utf-8", SeoRules.Robots(request.Indexable, OriginOf(context, request, request.Locale) + "/sitemap.xml"),
            "public, max-age=0, s-maxage=3600").ConfigureAwait(false);
    }

    /// <summary>Answers a request on a host name that isn't the site's own: an alias's redirect, or a 404.</summary>
    private static bool Elsewhere(HttpContext context, RequestTarget target)
    {
        if (target.Redirect is { } origin)
        {
            context.Response.StatusCode = StatusCodes.Status308PermanentRedirect;
            context.Response.Headers.Location = origin;
        }
        else if (target.Unknown)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
        }
        context.Response.Headers.CacheControl = "no-store";
        return target.Redirect is not null || target.Unknown;
    }

    /// <summary>A locale's origin, or the request's own for a host configured without one.</summary>
    private static string OriginOf(HttpContext context, SiteRequest request, string locale) =>
        request.Address.OriginOf(locale) ?? $"{context.Request.Scheme}://{context.Request.Host}";

    private static async Task WriteAsync(HttpContext context, SiteRequest request, string type, string text, string cacheControl)
    {
        var response = context.Response;
        var bytes = Encoding.UTF8.GetBytes(text);
        // Without a configured origin the URLs in it are the request's host's, which a cache mustn't give another; in a preview
        // it is for the site and the locale the preview names.
        response.Headers.CacheControl = request.Preview is not null ? "private, no-store" : request.OffOrigin || request.Address.OriginOf(request.Locale) is null ? "no-store" : cacheControl;
        if (request.VariesByHost)
        {
            response.Headers.Vary = "Host";
        }
        response.ContentType = type;
        response.ContentLength = bytes.Length;
        if (!HttpMethods.IsHead(context.Request.Method))
        {
            await response.Body.WriteAsync(bytes, context.RequestAborted).ConfigureAwait(false);
        }
    }
}
