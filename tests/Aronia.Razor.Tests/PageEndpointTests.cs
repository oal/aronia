using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Content;
using static Aronia.Razor.Tests.SiteHost;

namespace Aronia.Razor.Tests;

/// <summary>Endpoints of a page (docs/spec/07-frontend.md#page-endpoints): a feed, a fragment, JSON and a page of the page's, at its path.</summary>
public sealed class PageEndpointTests
{
    private const string Shared = "public, max-age=0, s-maxage=31536000, stale-while-revalidate=60";

    [Theory]
    [InlineData("development", "https://localhost:5190/en")]
    [InlineData("test", "/en")]
    public async Task Without_an_origin_a_feed_links_to_the_requests_host_in_development_only(string environment, string link)
    {
        await using var host = await SiteHost.StartAsync(configuration: []).SeededAsync();
        await using var without = await host.StartReplicaAsync(new Dictionary<string, string?> { ["Aronia:Environment"] = environment, ["Aronia:Authoring:DevelopmentToken"] = null });
        var feed = await without.GetAsync("https://localhost:5190/en/feed.xml");
        Assert.Equal(HttpStatusCode.OK, feed.Status);
        Assert.Contains($"<link>{link}</link>", feed.Text, StringComparison.Ordinal);
        Assert.Contains($"<link>{link}/relish</link>", feed.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_feed_reads_as_its_page_does_and_is_purged_by_what_it_read()
    {
        await using var host = await SiteHost.StartAsync().SeededAsync(Variant("home", "nb", "hjem", "Hjem"));
        var feed = await host.GetAsync("/en/feed.xml");
        Assert.Equal((HttpStatusCode.OK, "application/rss+xml; charset=utf-8", Shared), (feed.Status, feed.Header("Content-Type"), feed.Header("Cache-Control")));
        Assert.Equal(
            "<rss version=\"2.0\"><channel><title>Hjem på Ås 🫙</title><link>https://www.example.com/en</link>"
            + "<item><title>Jam</title><link>https://www.example.com/en/jam</link></item><item><title>Chutney</title><link>https://www.example.com/en/chutney</link></item>"
            + "<item><title>Relish</title><link>https://www.example.com/en/relish</link></item></channel></rss>", feed.Text);
        // The page's tags and the list's: publishing a story or editing the front page purges it.
        Assert.Contains(feed.Tags, t => t.StartsWith("l:main:story:en", StringComparison.Ordinal));
        Assert.Contains($"e:{Id("home"):N}", feed.Tags.Select(t => t.Replace("-", "", StringComparison.Ordinal)));

        var head = await host.GetAsync("/en/feed.xml", HttpMethod.Head);
        Assert.Equal((HttpStatusCode.OK, ""), (head.Status, head.Text));
        foreach (var name in new[] { "Content-Length", "Content-Type", "Cache-Control", "Cache-Tag" })
        {
            Assert.Equal(feed.Header(name), head.Header(name));
        }
        // The other locale's front page has the endpoint too; where nothing is at "/", nothing is at its endpoint either.
        var nb = await host.GetAsync("/nb/feed.xml");
        Assert.Equal(HttpStatusCode.OK, nb.Status);
        Assert.Contains("<title>Hjem</title><link>https://www.example.com/nb</link>", nb.Text, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, (await host.GetAsync("/")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await host.GetAsync("/feed.xml")).Status);
    }

    [Fact]
    public async Task With_a_host_per_locale_the_root_pages_endpoint_is_on_each_locales_host()
    {
        await using var host = await SiteHost.StartAsync(site: "hosts").SeededAsync(
            Page("home", "start", null, "Start", site: "hosts"), Variant("start", "nb", "start", "Begynnelsen"), Page("story", "plum", "start", "Plum", site: "hosts"), Variant("plum", "nb", "plomme", "Plomme"));
        var en = await host.GetAsync("https://example.com/feed.xml");
        Assert.Equal(HttpStatusCode.OK, en.Status);
        Assert.Contains("<title>Start</title><link>https://example.com/</link>", en.Text, StringComparison.Ordinal);
        Assert.Contains("<link>https://example.com/plum</link>", en.Text, StringComparison.Ordinal);
        Assert.Equal("Host", en.Header("Vary"));
        var nb = await host.GetAsync("https://example.no/plomme/data.json");
        Assert.Equal("""{"heading":"Plomme","intro":null,"url":"https://example.no/plomme/data.json","name":"data.json"}""", nb.Text);
    }

    [Fact]
    public async Task A_fragment_is_its_component_alone()
    {
        await using var host = await SiteHost.StartAsync().SeededAsync();
        var more = await host.GetAsync("/en/more");
        Assert.Equal((HttpStatusCode.OK, "text/html; charset=utf-8", Shared), (more.Status, more.Header("Content-Type"), more.Header("Cache-Control")));
        var text = more.Text.Trim();
        Assert.StartsWith("<ul class=\"stories\">", text, StringComparison.Ordinal);
        Assert.DoesNotContain("<html", text, StringComparison.Ordinal);
        Assert.DoesNotContain("<main", text, StringComparison.Ordinal);
        Assert.DoesNotContain("ld+json", text, StringComparison.Ordinal);
        Assert.Contains("<a href=\"/en/jam\">Jam</a>", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Relish", text, StringComparison.Ordinal);
        Assert.Contains(more.Tags, t => t.StartsWith("l:main:story:en", StringComparison.Ordinal));
        // HEAD measures what GET sends.
        var head = await host.GetAsync("/en/more", HttpMethod.Head);
        Assert.Equal((HttpStatusCode.OK, "", more.Header("Content-Length")), (head.Status, head.Text, head.Header("Content-Length")));
        Assert.NotEqual("0", head.Header("Content-Length"));

        // Its link to the next part is the endpoint's, and the query is the handler's.
        var next = WebUtility.HtmlDecode(Regex.Match(text, "rel=\"next\" href=\"([^\"]+)\"").Groups[1].Value);
        Assert.StartsWith("/en/more?after=", next, StringComparison.Ordinal);
        Assert.Contains("Relish", (await host.GetAsync(next)).Text, StringComparison.Ordinal);
        // NavigationManager.NotFound() in it, and a cursor nobody gave out, are the site's 404 page.
        foreach (var path in new[] { "/en/more?after=none", "/en/more?after=made-up" })
        {
            var missing = await host.GetAsync(path);
            Assert.Equal(HttpStatusCode.NotFound, missing.Status);
            Assert.Contains("<h1>No such page</h1>", missing.Text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task An_endpoint_answers_for_the_page_type_it_is_mapped_for_where_no_page_is()
    {
        await using var host = await SiteHost.StartAsync().SeededAsync(Page("plain", "about", "home", "About"));
        var json = await host.GetAsync("/en/jam/data.json");
        Assert.Equal((HttpStatusCode.OK, Shared), (json.Status, json.Header("Cache-Control")));
        Assert.StartsWith("application/json", json.Header("Content-Type"), StringComparison.Ordinal);
        Assert.Equal("""{"heading":"Jam","intro":"Boil it.","url":"https://www.example.com/en/jam/data.json","name":"data.json"}""", json.Text);
        Assert.Contains($"e:{Id("jam"):N}", json.Tags.Select(t => t.Replace("-", "", StringComparison.Ordinal)));
        // An endpoint mapped for an interface answers for the types that have it; one for the type itself would come first.
        Assert.Equal("""{"plain":"About"}""", (await host.GetAsync("/en/about/data.json")).Text);

        // A page at the path wins over its parent's endpoint of that name.
        var page = await host.GetAsync("/en/jam");
        Assert.Contains("<h1>Jam</h1>", page.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("hidden by the page", page.Text, StringComparison.Ordinal);

        // A type without the endpoint, a page that isn't there, an endpoint that says there's nothing, and a slash at the end: the site's 404.
        foreach (var path in new[] { "/en/jam/feed.xml", "/en/jam/more", "/en/nothing/data.json", "/en/jam/none", "/en/jam/data.json/", "/en/jam/print/data.json" })
        {
            var missing = await host.GetAsync(path);
            Assert.True(missing.Status == HttpStatusCode.NotFound, path);
            Assert.Contains("<h1>No such page</h1>", missing.Text, StringComparison.Ordinal);
            Assert.Equal("text/html; charset=utf-8", missing.Header("Content-Type"));
        }
    }

    [Fact]
    public async Task A_page_of_the_pages_is_in_the_sites_document_at_the_endpoints_address()
    {
        await using var host = await SiteHost.StartAsync().SeededAsync(Variant("home", "nb", "hjem", "Hjem"), Variant("jam", "nb", "syltetoy", "Syltetøy"));
        var print = await host.GetAsync("/en/jam/print");
        Assert.Equal((HttpStatusCode.OK, Shared), (print.Status, print.Header("Cache-Control")));
        Assert.StartsWith("<!DOCTYPE html>", print.Text.TrimStart(), StringComparison.Ordinal);
        Assert.Contains("<title>Jam (print)</title>", print.Text, StringComparison.Ordinal);
        Assert.Contains("<meta property=\"og:title\" content=\"Jam\"", print.Text, StringComparison.Ordinal);
        Assert.Contains("<meta property=\"og:type\" content=\"article\"", print.Text, StringComparison.Ordinal);
        Assert.Contains("<meta property=\"og:url\" content=\"https://www.example.com/en/jam/print\"", print.Text, StringComparison.Ordinal);
        Assert.Contains("<h1 class=\"print\">Jam</h1>", print.Text, StringComparison.Ordinal);
        Assert.Contains("<link rel=\"canonical\" href=\"https://www.example.com/en/jam/print\"", print.Text, StringComparison.Ordinal);
        Assert.Contains("<link rel=\"alternate\" hreflang=\"nb\" href=\"https://www.example.com/nb/syltetoy/print\"", print.Text, StringComparison.Ordinal);
        Assert.Contains("<link rel=\"alternate\" hreflang=\"x-default\" href=\"https://www.example.com/en/jam/print\"", print.Text, StringComparison.Ordinal);
        // The page's structured data describes the page at its own address, not this one.
        Assert.DoesNotContain("ld+json", print.Text, StringComparison.Ordinal);
        Assert.Contains($"e:{Id("jam"):N}", print.Tags.Select(t => t.Replace("-", "", StringComparison.Ordinal)));
        var head = await host.GetAsync("/en/jam/print", HttpMethod.Head);
        Assert.Equal((HttpStatusCode.OK, "", print.Header("Content-Length")), (head.Status, head.Text, head.Header("Content-Length")));
    }

    [Fact]
    public async Task An_endpoint_follows_its_pages_redirect_and_refusal()
    {
        await using var host = await SiteHost.StartAsync(o => o.VisitorGroups = context =>
            ValueTask.FromResult<IReadOnlyCollection<string>?>(context.Request.Headers["X-Test-Groups"] is { Count: > 0 } groups ? groups.ToString().Split(',') : null)).SeededAsync();
        await host.EditAsync("jam", new JsonObject { ["slug"] = "jams" });
        Assert.Equal(HttpStatusCode.OK, (await host.SendAsync($"entries/{Id("jam")}/publish", new JsonObject())).Status);
        var moved = await host.GetAsync("/en/jam/data.json");
        Assert.Equal(((HttpStatusCode)301, "/en/jams/data.json"), (moved.Status, moved.Header("Location")));
        Assert.Equal(HttpStatusCode.OK, (await host.GetAsync("/en/jams/data.json")).Status);

        await host.SqlAsync($"UPDATE aronia.published_documents SET visibility = 'members' WHERE entry_id = '{Id("jam")}'");
        var anyone = await host.GetAsync("/en/jams/data.json");
        Assert.Equal((HttpStatusCode.Unauthorized, "private, no-store"), (anyone.Status, anyone.Header("Cache-Control")));
        var member = await host.GetAsync("/en/jams/data.json", headers: ("X-Test-Groups", "members"));
        Assert.Equal((HttpStatusCode.OK, "private, max-age=0"), (member.Status, member.Header("Cache-Control")));
        Assert.Contains("Cookie", member.Header("Vary"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_endpoint_is_mapped_once_and_is_as_visible_as_its_page()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddSingleton<PageEndpoints>();
        await using var app = builder.Build();
        app.MapPageEndpoint<Site.Home>("feed.xml", () => "fine");
        Assert.Throws<InvalidOperationException>(() => app.MapPageEndpoint<Site.Home>("feed.xml", () => "twice"));
        Assert.Throws<InvalidOperationException>(() => app.MapPageEndpoint<Site.Home>("stats.json", [Authorize] () => "guarded"));
        Assert.Throws<ArgumentException>(() => app.MapPageEndpoint<Site.Home>("a/b", () => "nested"));
    }

    [Fact]
    public void Names_are_one_segment_and_join_a_pages_url_before_its_query()
    {
        Assert.All(new[] { "feed.xml", "events.ics", "more", "a_b~c-1" }, name => Assert.True(PageEndpoints.IsName(name), name));
        Assert.All(new[] { "", ".", "..", "a/b", "a b", "å", "a?b", "a%2Fb" }, name => Assert.False(PageEndpoints.IsName(name), name));
        Assert.Equal("/en/blog/feed.xml", PageEndpoints.Append("/en/blog", "feed.xml"));
        Assert.Equal("/feed.xml", PageEndpoints.Append("/", "feed.xml"));
        Assert.Equal("/en/blog/feed.xml?aronia_locale=nb", PageEndpoints.Append("/en/blog?aronia_locale=nb", "feed.xml"));
        Assert.Equal("https://example.no/blogg/feed.xml", PageEndpoints.Append("https://example.no/blogg", "feed.xml"));
        Assert.Equal("https://example.no/feed.xml", PageEndpoints.Append("https://example.no/", "feed.xml"));

        var mapped = new PageEndpoints();
        mapped.Add(new PageEndpoints.Mapped(typeof(Site.IPlain), "data.json", _ => Task.CompletedTask));
        mapped.Add(new PageEndpoints.Mapped(typeof(Plain), "data.json", _ => Task.CompletedTask));
        Assert.Equal(typeof(Plain), mapped.Find(typeof(Plain), "data.json")?.PageType);
        Assert.Null(mapped.Find(typeof(Site.Story), "data.json"));
        Assert.Throws<InvalidOperationException>(() => mapped.Add(new PageEndpoints.Mapped(typeof(Plain), "data.json", _ => Task.CompletedTask)));
        Assert.Equal(("/en/blog", "data.json"), mapped.Split("/en/blog/data.json"));
        Assert.Equal(("/", "data.json"), mapped.Split("/data.json"));
        Assert.Null(mapped.Split("/en/blog/feed.xml"));
        Assert.Null(mapped.Split("/en/blog/data.json/"));
    }
}
