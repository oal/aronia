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
        var mapped = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var locale in site.Locales)
        {
            var word = Words.Of(locale).SearchPath;
            var address = SearchAddress(site.PathPrefix(locale), word);
            if (!mapped.Add(address))
            {
                continue;
            }
            app.MapMethods(address, ["GET", "HEAD"], (string? q) => new SitePageResult<SearchPage>(new { Query = q, Word = word }))
                .RequireRateLimit(RateLimitPolicies.Query);
        }
        // Where every language has a prefix, /search sends to the default language's search, keeping its query.
        if (!mapped.Contains("/search") && site.PathsNameLocale)
        {
            var defaultLocale = site.DefaultLocale;
            var target = SearchAddress(site.PathPrefix(defaultLocale), Words.Of(defaultLocale).SearchPath);
            app.MapMethods("/search", ["GET", "HEAD"], (HttpContext context) =>
                    Results.Redirect(target + context.Request.QueryString, permanent: false, preserveMethod: true))
                .RequireRateLimit(RateLimitPolicies.Query);
        }
    }

    private const string HomeKey = "AroniaStarter.Home";

    /// <summary>The front page's URL in the request's locale, or "/" when none is published.</summary>
    public static async Task<string> HomeAsync(SiteRequest request)
    {
        if (request.HttpContext.Items.TryGetValue(HomeKey, out var cached) && cached is string known)
        {
            return known;
        }
        string home;
        try
        {
            var tree = await request.Site.TreeAsync(depth: 1);
            home = tree.Items is [var front, ..] ? request.UrlOf(front.Url, front.UrlLocale) ?? "/" : "/";
        }
        catch (ProblemException problem) when (problem.Problem.Code == ProblemCode.NotFound)
        {
            home = "/";
        }
        request.HttpContext.Items[HomeKey] = home;
        return home;
    }

    private static string SearchAddress(string prefix, string word) => prefix.TrimEnd('/') + "/" + word;
}
