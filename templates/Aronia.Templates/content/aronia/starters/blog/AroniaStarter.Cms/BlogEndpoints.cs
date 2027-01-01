using System.Globalization;
using System.Xml.Linq;
using Microsoft.Extensions.DependencyInjection;
using Aronia.AspNetCore;
using Aronia.Problems;
using Aronia.RateLimits;
using Aronia.Razor;
using Aronia.Schema;
using AroniaStarter.Cms.Templates;
using AroniaStarter.Model;

namespace AroniaStarter.Cms;

/// <summary>The addresses that aren't entries: the feed and the search page.</summary>
public static class BlogEndpoints
{
    public static void MapBlog(this IEndpointRouteBuilder app)
    {
        // The front page's feed, under each front page: the twenty newest posts. Its links are absolute, as feed readers need them.
        app.MapPageEndpoint<FrontPage>("feed.xml", async (SitePage<FrontPage> front) =>
        {
            var posts = await front.Site.Query<Post>().Where("locale", front.Request.Locale).OrderByDescending(p => p.PublishedOn).Take(20).ToListAsync();
            var feed = new XElement("rss", new XAttribute("version", "2.0"), new XElement("channel",
                new XElement("title", front.Entry.Name),
                new XElement("link", front.Request.AbsoluteUrl(front.Request.UrlOf(front.Resolved.Page))),
                new XElement("description", front.Entry.Intro),
                posts.Select(post => new XElement("item",
                    new XElement("title", post.Entry.Heading),
                    new XElement("link", front.Request.AbsoluteUrl(front.Request.UrlOf(post))),
                    new XElement("guid", new XAttribute("isPermaLink", "false"), post.Id),
                    new XElement("pubDate", post.Entry.PublishedOn.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc).ToString("R", CultureInfo.InvariantCulture)),
                    new XElement("category", post.Entry.Category.Title),
                    new XElement("description", post.Entry.Summary)))));
            return Results.Text(feed.ToString(), "application/rss+xml; charset=utf-8");
        });

        // Search under each front page, at the word each language gives it: /search, /nb/sok. The routes are the app's
        // own, not page endpoints, so the page is never cached and has no alternates of the front page.
        var site = app.ServiceProvider.GetRequiredService<SchemaRegistry>().FindServedSite("main")
            ?? app.ServiceProvider.GetRequiredService<SchemaRegistry>().ServedSites[0];
        var origins = app.ServiceProvider.GetRequiredService<SiteOrigins>();
        var address = origins.AddressOf(site.Id);
        var mapped = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var mappedAddresses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // With a host per language, a language's search answers on that language's host only, so it doesn't hide a page at
        // the same path on another host. A language with no origin configured has no host of its own; the default language
        // answers on whatever host is asked only when no language has an origin.
        var hostPerLanguage = !site.PathsNameLocale;
        var anyHost = hostPerLanguage && site.Locales.Any(l => HostOf(address.OriginOf(l)) is not null);
        foreach (var locale in site.Locales)
        {
            var word = Words.Of(locale).SearchPath;
            var path = SearchAddress(site.PathPrefix(locale), word);
            var host = hostPerLanguage ? HostOf(address.OriginOf(locale)) : null;
            if (hostPerLanguage && host is null && (locale != site.DefaultLocale || anyHost))
            {
                continue;
            }
            if (!mapped.Add((host ?? "") + " " + path))
            {
                continue;
            }
            mappedAddresses.Add(path);
            var endpoint = app.MapMethods(path, ["GET", "HEAD"], (string? q) => new SitePageResult<SearchPage>(new { Query = q, Word = word }))
                .RequireRateLimit(RateLimitPolicies.Query);
            if (host is not null)
            {
                endpoint.RequireHost(host);
            }
        }
        // Where every language has a prefix, /search sends to the default language's search, keeping its query.
        if (!mappedAddresses.Contains("/search") && site.PathsNameLocale)
        {
            var defaultLocale = site.DefaultLocale;
            var target = SearchAddress(site.PathPrefix(defaultLocale), Words.Of(defaultLocale).SearchPath);
            app.MapMethods("/search", ["GET", "HEAD"], (HttpContext context) =>
                    Results.Redirect(target + context.Request.QueryString, permanent: false, preserveMethod: true))
                .RequireRateLimit(RateLimitPolicies.Query);
        }
    }

    private const string HomeKey = "AroniaStarter.Home";

    /// <summary>The front page's URL in the request's locale, or null when none is published.</summary>
    public static async Task<string?> FrontPageAsync(SiteRequest request)
    {
        if (request.HttpContext.Items.TryGetValue(HomeKey, out var cached))
        {
            return cached as string;
        }
        string? home;
        try
        {
            var tree = await request.Site.TreeAsync(depth: 1);
            home = tree.Items is [var front, ..] ? request.UrlOf(front.Url, front.UrlLocale) : null;
        }
        catch (ProblemException problem) when (problem.Problem.Code == ProblemCode.NotFound)
        {
            home = null;
        }
        request.HttpContext.Items[HomeKey] = home;
        return home;
    }

    /// <summary>The front page's URL in the request's locale, or "/" when none is published.</summary>
    public static async Task<string> HomeAsync(SiteRequest request) => await FrontPageAsync(request) ?? "/";

    /// <summary>The search page's address in the request's locale.</summary>
    public static string SearchUrl(SiteRequest request) =>
        SearchAddress(request.Site.Scope.Site.PathPrefix(request.Locale), Words.Of(request.Locale).SearchPath);

    private static string SearchAddress(string prefix, string word) => prefix.TrimEnd('/') + "/" + word;

    /// <summary>The host (and port, when it isn't the scheme's) of a configured origin, as a Host header carries it.</summary>
    private static string? HostOf(string? origin)
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri))
        {
            return null;
        }
        var host = uri.HostNameType == UriHostNameType.IPv6 ? $"[{uri.IdnHost.Trim('[', ']')}]" : uri.IdnHost;
        return uri.IsDefaultPort ? host : $"{host}:{uri.Port}";
    }
}
