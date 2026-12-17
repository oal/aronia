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
            var posts = await front.Site.Query<Post>().OrderByDescending(p => p.PublishedOn).Take(20).ToListAsync();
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

        // HEAD too: MapGet alone answers it with 405. The rate limit is the one the site's reads have.
        app.MapMethods("/search", ["GET", "HEAD"], (string? q) => new SitePageResult<SearchPage>(new { Query = q }))
            .RequireRateLimit(RateLimitPolicies.Query);
    }
}
