using System.Globalization;
using System.Xml.Linq;
using Aronia.AspNetCore;
using Aronia.RateLimits;
using Aronia.Razor;
using AroniaStarter.Cms.Templates;
using AroniaStarter.Model;

namespace AroniaStarter.Cms;

/// <summary>The addresses that aren't entries: the feed and the search page.</summary>
public static class BlogEndpoints
{
    public static void MapBlog(this IEndpointRouteBuilder app)
    {
        // The front page's feed, at /feed.xml: the twenty newest posts. Its links are absolute, as feed readers need them.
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

        // Search sits under each front page, at the word each language gives it: /search and /nb/sok.
        foreach (var name in Words.SearchPaths)
        {
            var word = name;
            app.MapPageEndpoint<FrontPage>(word, (SitePage<FrontPage> front, string? q) =>
                front.Name == Words.Of(front.Request.Locale).SearchPath
                    ? new SitePageResult<SearchPage>(new { Query = q })
                    : Results.NotFound());
            // HEAD too: MapGet alone answers it with 405. The rate limit is the one the site's reads have.
            app.MapMethods("/" + word, ["GET", "HEAD"], (string? q) => new SitePageResult<SearchPage>(new { Query = q, Address = word }))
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
        var tree = await request.Site.TreeAsync(depth: 1);
        var home = tree.Items is [var front, ..] ? request.UrlOf(front.Url, front.UrlLocale) ?? "/" : "/";
        request.HttpContext.Items[HomeKey] = home;
        return home;
    }
}
