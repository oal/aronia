using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Content;
using Aronia.Razor.Tests.Site;
using Aronia.Testing;
using static Aronia.Razor.Tests.SiteHost;

namespace Aronia.Razor.Tests;

/// <summary>A site rendered by the host, over HTTP: pages, what isn't there, hosts, visitors and caching.</summary>
public sealed class SiteTests
{
    private const string Shared = "public, max-age=0, s-maxage=31536000, stale-while-revalidate=60";

    [Fact]
    public async Task A_page_is_its_template_in_the_sites_document_with_what_it_read()
    {
        await using var host = await SiteHost.StartAsync().SeededAsync(Variant("home", "nb", "hjem", "Hjem"), Variant("jam", "nb", "syltetoy", "Syltetøy"));
        var page = await host.GetAsync("/en/jam");
        Assert.Equal(HttpStatusCode.OK, page.Status);
        Assert.Equal("text/html; charset=utf-8", page.Header("Content-Type"));
        Assert.StartsWith("<!DOCTYPE html>", page.Text.TrimStart(), StringComparison.Ordinal);
        Assert.Contains("<html lang=\"en\">", page.Text, StringComparison.Ordinal);

        // The head: the entry's title, and what the template said instead of the default head, once.
        var head = page.Text[..page.Text.IndexOf("</head>", StringComparison.Ordinal)];
        Assert.Contains("<title>Jam</title>", head, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(head, "rel=\"canonical\""));
        Assert.Contains("<meta name=\"description\" content=\"Boil it.\"", head, StringComparison.Ordinal);
        Assert.Contains("<link rel=\"canonical\" href=\"https://www.example.com/en/jam\"", head, StringComparison.Ordinal);
        Assert.Contains("<link rel=\"alternate\" hreflang=\"nb\" href=\"https://www.example.com/nb/syltetoy\"", head, StringComparison.Ordinal);
        Assert.Contains("<link rel=\"alternate\" hreflang=\"x-default\" href=\"https://www.example.com/en/jam\"", head, StringComparison.Ordinal);
        Assert.Contains("<meta property=\"og:title\" content=\"Jam\"", head, StringComparison.Ordinal);
        Assert.DoesNotContain("noindex", head, StringComparison.Ordinal);

        // The body: its own layout, includes two references deep, rich text with a component whose view includes one, a link.
        Assert.Contains("<main class=\"wide\">", page.Text, StringComparison.Ordinal);
        Assert.Contains("<address>Kari Ås, edited by Nora</address>", page.Text, StringComparison.Ordinal);
        Assert.Contains("<div class=\"body\"><p>Text</p><blockquote>Inside (Nora)</blockquote></div>", page.Text, StringComparison.Ordinal);
        Assert.Contains("<aside>Sweet</aside>", page.Text, StringComparison.Ordinal);
        Assert.Contains("<a class=\"more\" href=\"/en/chutney\">Chutney</a>", page.Text, StringComparison.Ordinal);
        Assert.Contains("<a class=\"crumb\" href=\"/en\">", page.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("data-aronia", page.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("aronia-preview", page.Text, StringComparison.Ordinal);

        Assert.Equal(Shared, page.Header("Cache-Control"));
        Assert.Null(page.Header("Vary"));
        var tags = page.Tags;
        Assert.Contains($"e:{Id("jam"):N}", tags.Select(t => t.Replace("-", "", StringComparison.Ordinal)));
        Assert.Contains($"e:{Id("nora"):N}", tags.Select(t => t.Replace("-", "", StringComparison.Ordinal)));

        // The front page: letters as they are, components with a view in order, a list that adds its tags, and a warning's worth left out.
        var home = await host.GetAsync("/en");
        Assert.Contains("<h1>Hjem på Ås ", home.Text, StringComparison.Ordinal);
        Assert.Contains("<title>Hjem på Ås ", home.Text, StringComparison.Ordinal);
        Assert.Contains("🫙", WebUtility.HtmlDecode(home.Text), StringComparison.Ordinal);
        Assert.Matches("(?s)<section id=\"own\"><h2>Own</h2></section>\\s*<section id=\"lent\"><h2>Lent</h2></section>\\s*<div class=\"columns\"><blockquote>Deep \\(Nora\\)</blockquote></div>", home.Text);
        Assert.DoesNotContain("Unseen", home.Text, StringComparison.Ordinal);
        Assert.Contains("<a href=\"/en/jam\">Jam</a>", home.Text, StringComparison.Ordinal);
        Assert.Contains(home.Tags, t => t.StartsWith("l:main:story:en", StringComparison.Ordinal));
        Assert.DoesNotContain("wide", home.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_page_has_structured_data_of_the_site_and_what_its_template_says()
    {
        void Named(RazorSiteOptions site) => (site.SiteName, site.Organization) = ("Jams", new JsonObject { ["@type"] = "Organization", ["name"] = "Jams AS" });
        await using var host = await SiteHost.StartAsync(Named).SeededAsync(Page("story", "evil", "home", "</script><script>alert(1)</script>", "\"rank\": 9, \"intro\": \"<!-- <script> & å\""));
        var nodes = Graph(await host.GetAsync("/en/jam"));
        Assert.Equal(["Organization", "WebSite", "WebPage", "BreadcrumbList", "Article"], nodes.Select(n => (string)n["@type"]!));
        Assert.Equal(("Jams", "https://www.example.com/#organization"), ((string?)nodes[1]["name"], (string?)nodes[1]["publisher"]!["@id"]));
        Assert.Equal(("https://www.example.com/en/jam", "Jam", "Boil it.", "en"), ((string?)nodes[2]["@id"], (string?)nodes[2]["name"], (string?)nodes[2]["description"], (string?)nodes[2]["inLanguage"]));
        var published = JsonNode.Parse((await host.GetAsync("/api/query/v1/sites/main/resolve?path=/en/jam")).Text)!["entry"]!["sys"]!;
        Assert.Equal(((string?)published["firstPublishedAt"], (string?)published["publishedAt"]), ((string?)nodes[2]["datePublished"], (string?)nodes[2]["dateModified"]));
        Assert.Equal(["Hjem på Ås 🫙", "Jam"], nodes[3]["itemListElement"]!.AsArray().Select(i => (string)i!["name"]!));
        Assert.Equal(("https://www.example.com/en/jam", "https://www.example.com/#organization"), ((string?)nodes[4]["mainEntityOfPage"]!["@id"], (string?)nodes[4]["publisher"]!["@id"]));

        // What an editor wrote can't end the script, and what the template read while it rendered is in it.
        var evil = await host.GetAsync("/en/evil");
        Assert.Equal("</script><script>alert(1)</script>", (string?)Graph(evil)[^1]["headline"]);
        Assert.DoesNotContain("<script>alert", evil.Text, StringComparison.Ordinal);
        Assert.Equal(["Jam", "Chutney"], Graph(await host.GetAsync("/en"))[^1]["itemListElement"]!.AsArray().Select(i => (string)i!));

        // No page, no graph; nor for a site that writes its own, or one without an address.
        Assert.DoesNotContain("ld+json", (await host.GetAsync("/en/nothing")).Text, StringComparison.Ordinal);
        await using var off = await SiteHost.StartAsync(o => o.StructuredData = false).SeededAsync();
        Assert.DoesNotContain("ld+json", (await off.GetAsync("/en/jam")).Text, StringComparison.Ordinal);
        Assert.DoesNotContain("aronia:structured-data", (await off.GetAsync("/en/jam")).Text, StringComparison.Ordinal);

        static JsonObject[] Graph(Reply page) =>
            [.. JsonNode.Parse(Regex.Match(page.Text[..page.Text.IndexOf("</head>", StringComparison.Ordinal)], "<script type=\"application/ld\\+json\">([^<>&]+)</script>").Groups[1].Value)!["@graph"]!.AsArray().OfType<JsonObject>()];
    }

    [Fact]
    public async Task Paths_redirect_and_end_as_the_query_api_says()
    {
        await using var host = await SiteHost.StartAsync().SeededAsync();
        var get = await host.GetAsync("/en/jam");
        var head = await host.GetAsync("/en/jam", HttpMethod.Head);
        Assert.Equal((HttpStatusCode.OK, ""), (head.Status, head.Text));
        foreach (var name in new[] { "Content-Length", "Content-Type", "Cache-Control", "Cache-Tag" })
        {
            Assert.Equal(get.Header(name), head.Header(name));
        }
        // A query is the template's business; a trailing slash is another path, which redirects as the engine says.
        Assert.Equal(HttpStatusCode.OK, (await host.GetAsync("/en/jam?utm_source=x")).Status);

        await host.EditAsync("jam", new JsonObject { ["slug"] = "jams" });
        Assert.Equal(HttpStatusCode.OK, (await host.SendAsync($"entries/{Id("jam")}/publish", new JsonObject())).Status);
        var moved = await host.GetAsync("/en/jam");
        Assert.Equal(((HttpStatusCode)301, "/en/jams", Shared), (moved.Status, moved.Header("Location"), moved.Header("Cache-Control")));
        Assert.NotEmpty(moved.Tags);

        var missing = await host.GetAsync("/en/nothing");
        Assert.Equal(HttpStatusCode.NotFound, missing.Status);
        Assert.Contains("<h1>No such page</h1>", missing.Text, StringComparison.Ordinal);
        Assert.Contains("<title>Nothing here</title>", missing.Text, StringComparison.Ordinal);
        Assert.Contains("name=\"robots\" content=\"noindex\"", missing.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("canonical", missing.Text, StringComparison.Ordinal);
        Assert.Equal(Shared, missing.Header("Cache-Control"));
        Assert.NotEmpty(missing.Tags);
        // In its own locale, though nothing was resolved.
        Assert.Contains("<html lang=\"nb\">", (await host.GetAsync("/nb/ingenting")).Text, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, (await host.GetAsync("/en/nothing", HttpMethod.Head)).Status);

        // Found missing by the template, and a cursor nobody gave out.
        foreach (var path in new[] { "/en?nothing", "/en?after=made-up" })
        {
            var gone = await host.GetAsync(path);
            Assert.Equal(HttpStatusCode.NotFound, gone.Status);
            Assert.Contains("<h1>No such page</h1>", gone.Text, StringComparison.Ordinal);
        }
        var next = Regex.Match((await host.GetAsync("/en")).Text, "rel=\"next\" href=\"([^\"]+)\"").Groups[1].Value;
        var second = await host.GetAsync("/en" + WebUtility.HtmlDecode(next));
        Assert.Contains("Relish", second.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(">Chutney<", second.Text, StringComparison.Ordinal);

        // Nothing else of the CMS's or the app's is hidden by a page.
        Assert.Equal("the app's own", (await host.GetAsync("/own/anything")).Text);
        Assert.Equal(HttpStatusCode.OK, (await host.GetAsync("/api/query/v1/sites")).Status);
        var api = await host.GetAsync("/api/query/v1/nothing");
        Assert.Equal((HttpStatusCode.NotFound, "application/problem+json"), (api.Status, api.Response.Content.Headers.ContentType?.MediaType));
        Assert.Equal(HttpStatusCode.NotFound, (await host.GetAsync("/api/authoring/v1/nothing")).Status);
    }

    [Fact]
    public async Task What_an_editor_writes_is_never_markup()
    {
        const string Hostile = "\"><script>alert('1')</script> & <b>x</b>";
        await using var host = await SiteHost.StartAsync().SeededAsync(
            Page("story", "bad", "home", Hostile, $$"""
                "intro": {{JsonValue.Create(Hostile).ToJsonString()}}, "more": { "kind": "external", "href": "https://example.com/?a=1&b=\"x" },
                "fact": { "type": "fact", "key": "f", "fields": { "text": {{JsonValue.Create(Hostile).ToJsonString()}} } },
                "body": { "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [ { "type": "heading", "attrs": { "level": 2, "id": "a" }, "content": [ { "type": "text", "text": {{JsonValue.Create(Hostile).ToJsonString()}} } ] } ] }
                """));
        var page = await host.GetAsync("/en/bad");
        Assert.Equal(HttpStatusCode.OK, page.Status);
        Assert.Equal("<script type=\"application/ld+json\">", Assert.Single(Regex.Matches(page.Text, "<script[^>]*>")).Value);
        Assert.DoesNotContain("<b>", page.Text, StringComparison.Ordinal);
        // In the title, an attribute, a paragraph, rich text and a component.
        Assert.True(Regex.Matches(page.Text, "&lt;script&gt;").Count >= 6, page.Text);
    }

    [Fact]
    public async Task A_type_without_a_template_is_an_error_that_names_it()
    {
        await using var host = await SiteHost.StartAsync().SeededAsync(Page("orphan", "lost", "home", "Lost"), Page("plain", "plain", "home", "Simple"));
        // An interface's template renders the types that have none of their own.
        Assert.Contains("<title>Plain: Simple</title>", (await host.GetAsync("/en/plain")).Text, StringComparison.Ordinal);

        var development = await host.GetAsync("/en/lost");
        Assert.Equal(HttpStatusCode.InternalServerError, development.Status);
        Assert.Contains("No template renders the page type 'orphan'", WebUtility.HtmlDecode(development.Text), StringComparison.Ordinal);
        Assert.Contains("@inherits PageTemplate<Orphan>", WebUtility.HtmlDecode(development.Text), StringComparison.Ordinal);

        // Anywhere else: the site's own error page, which says nothing about the code and which nothing keeps.
        await using var live = await host.RestartAsync(new Dictionary<string, string?>(Public) { ["Aronia:Environment"] = "test", ["Aronia:Authoring:DevelopmentToken"] = null });
        foreach (var path in new[] { "/en/lost", "/en/lost", "/en?fail" })
        {
            var error = await live.GetAsync(path);
            Assert.Equal((HttpStatusCode.InternalServerError, "no-store"), (error.Status, error.Header("Cache-Control")));
            Assert.Contains("<h1>Something broke</h1>", error.Text, StringComparison.Ordinal);
            Assert.Matches("<p id=\"trace\">[^<]+</p>", error.Text);
            Assert.Contains("noindex", error.Text, StringComparison.Ordinal);
            Assert.DoesNotContain("Orphan", error.Text, StringComparison.Ordinal);
        }
        Assert.Equal(HttpStatusCode.OK, (await live.GetAsync("/en")).Status);

        // The database out of reach: come back later. Failing before anything is found, the page is still in the path's language.
        var down = await live.GetAsync("/en?down");
        Assert.Equal((HttpStatusCode.ServiceUnavailable, "1", "no-store"), (down.Status, down.Header("Retry-After"), down.Header("Cache-Control")));
        Assert.Contains("<h1>Something broke</h1>", down.Text, StringComparison.Ordinal);
        await live.SqlAsync("ALTER TABLE aronia.routes RENAME TO routes_gone");
        var unread = await live.GetAsync("/nb/lost");
        Assert.Equal(HttpStatusCode.InternalServerError, unread.Status);
        Assert.Contains("<html lang=\"nb\">", unread.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_sites_files_are_linked_by_their_fingerprinted_names()
    {
        await using var host = await SiteHost.StartAsync().SeededAsync();
        // From the root, as a page may be at any depth.
        foreach (var path in new[] { "/en", "/en/jam", "/en/nothing/here", "/en/search" })
        {
            Assert.Contains("<link rel=\"stylesheet\" href=\"/site.abc123.css\"", (await host.GetAsync(path)).Text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_page_of_the_apps_own_is_in_the_sites_document()
    {
        await using var host = await SiteHost.StartAsync().SeededAsync();
        var page = await host.GetAsync("/en/search?q=%3Cb%3E");
        Assert.Equal((HttpStatusCode.OK, "no-store"), (page.Status, page.Header("Cache-Control")));
        Assert.Contains("<main><h1>Results for &lt;b&gt; in en: 3</h1></main>", page.Text.ReplaceLineEndings(""), StringComparison.Ordinal);
        Assert.Contains("<title>Search</title>", page.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_sitemap_and_robots_follow_the_sites_address()
    {
        await using var host = await SiteHost.StartAsync(o => o.HiddenFromSearch = async (site, ct) => [.. (await site.Query<Story>().ToListAsync(ct)).Where(s => s.Entry.Seo.Hidden).Select(s => s.Id)])
            .SeededAsync(Variant("home", "nb", "hjem", "Hjem"), Variant("jam", "nb", "syltetoy", "Syltetøy"), Page("story", "secret", "home", "Secret", "\"seo\": { \"hidden\": true }"),
                // Hidden in English only: listed in Norwegian, naming no English one.
                Variant("secret", "nb", "hemmelig", "Hemmelig"));
        Assert.Contains("noindex", (await host.GetAsync("/en/secret")).Text, StringComparison.Ordinal);
        var map = await host.GetAsync("/sitemap.xml");
        Assert.Equal((HttpStatusCode.OK, "application/xml; charset=utf-8", "public, max-age=0, s-maxage=3600, stale-while-revalidate=60"), (map.Status, map.Header("Content-Type"), map.Header("Cache-Control")));
        Assert.Contains("<loc>https://www.example.com/en/jam</loc>", map.Text, StringComparison.Ordinal);
        Assert.Contains("<loc>https://www.example.com/nb/syltetoy</loc>", map.Text, StringComparison.Ordinal);
        Assert.Contains("hreflang=\"nb\" href=\"https://www.example.com/nb/syltetoy\"", map.Text, StringComparison.Ordinal);
        Assert.Contains("<loc>https://www.example.com/nb/hemmelig</loc>", map.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", map.Text, StringComparison.Ordinal);
        Assert.NotEmpty(map.Tags);
        Assert.Null(map.Header("X-Robots-Tag"));
        Assert.Equal("User-agent: *\nAllow: /\nSitemap: https://www.example.com/sitemap.xml\n", (await host.GetAsync("/robots.txt")).Text);

        // Not indexable: nothing for search engines anywhere.
        await using var staging = await host.RestartAsync(new Dictionary<string, string?> { ["Aronia:Sites:main:Indexable"] = "false" });
        Assert.Equal("User-agent: *\nDisallow: /\n", (await staging.GetAsync("/robots.txt")).Text);
        Assert.Equal("noindex", (await staging.GetAsync("/sitemap.xml")).Header("X-Robots-Tag"));
        Assert.Contains("noindex", (await staging.GetAsync("/en/jam")).Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_an_origin_the_sites_urls_are_paths()
    {
        await using var host = await SiteHost.StartAsync(configuration: []).SeededAsync();
        Assert.Contains("<link rel=\"canonical\" href=\"/en/jam\"", (await host.GetAsync("/en/jam")).Text, StringComparison.Ordinal);
        // A sitemap's have to be absolute: the request's own host, which nothing may keep.
        var map = await host.GetAsync("http://127.0.0.1:5180/sitemap.xml");
        Assert.Contains("<loc>http://127.0.0.1:5180/en/jam</loc>", map.Text, StringComparison.Ordinal);
        Assert.Equal("no-store", map.Header("Cache-Control"));
    }

    [Fact]
    public async Task An_alias_redirects_and_any_other_host_shows_the_site()
    {
        await using var host = await SiteHost.StartAsync().SeededAsync();
        var alias = await host.GetAsync("https://old.example.com/en/jam?a=1");
        Assert.Equal((HttpStatusCode.PermanentRedirect, "https://www.example.com/en/jam?a=1"), (alias.Status, alias.Header("Location")));
        Assert.Equal((HttpStatusCode.PermanentRedirect, "https://www.example.com/sitemap.xml"), Where(await host.GetAsync("https://old.example.com/sitemap.xml")));
        Assert.Equal(HttpStatusCode.OK, (await host.GetAsync("http://10.0.0.3/en/jam")).Status);
        Assert.Contains("href=\"https://www.example.com/en/jam\"", (await host.GetAsync("https://proxy.example.net/en/jam")).Text, StringComparison.Ordinal);

        static (HttpStatusCode, string?) Where(Reply reply) => (reply.Status, reply.Header("Location"));
    }

    [Fact]
    public async Task With_a_host_per_locale_the_host_says_the_locale()
    {
        await using var host = await SiteHost.StartAsync(site: "hosts").SeededAsync(
            Page("home", "start", null, "Start", site: "hosts"), Variant("start", "nb", "start", "Begynnelsen"),
            Page("story", "plum", "start", "Plum", site: "hosts"), Variant("plum", "nb", "plomme", "Plomme"),
            Page("story", "only", "start", "Only", "\"more\": { \"kind\": \"internal\", \"ref\": { \"$key\": \"plum\" } }", site: "hosts"));
        var en = await host.GetAsync("https://example.com/plum");
        Assert.Contains("<title>Plum</title>", en.Text, StringComparison.Ordinal);
        Assert.Contains("hreflang=\"nb\" href=\"https://example.no/plomme\"", en.Text, StringComparison.Ordinal);
        Assert.Equal(("Host", Shared), (en.Header("Vary"), en.Header("Cache-Control")));
        Assert.Contains("<html lang=\"nb\">", (await host.GetAsync("https://example.no/plomme")).Text, StringComparison.Ordinal);
        var missing = await host.GetAsync("https://example.no/ingenting");
        Assert.Equal(HttpStatusCode.NotFound, missing.Status);
        Assert.Contains("<html lang=\"nb\">", missing.Text, StringComparison.Ordinal);

        // English content at its path on the Norwegian host: canonical on its own, its breadcrumb at home.
        var fallback = await host.GetAsync("https://example.no/only");
        Assert.Equal(HttpStatusCode.OK, fallback.Status);
        Assert.Contains("<link rel=\"canonical\" href=\"https://example.com/only\"", fallback.Text, StringComparison.Ordinal);

        Assert.Contains("<loc>https://example.no/plomme</loc>", (await host.GetAsync("https://example.no/sitemap.xml")).Text, StringComparison.Ordinal);
        Assert.DoesNotContain("<loc>https://example.com/", (await host.GetAsync("https://example.no/sitemap.xml")).Text, StringComparison.Ordinal);
        Assert.EndsWith("Sitemap: https://example.no/sitemap.xml\n", (await host.GetAsync("https://example.no/robots.txt")).Text, StringComparison.Ordinal);

        // A made-up host on an indexable site is nobody's; a health check by address gets a page nothing keeps.
        var unknown = await host.GetAsync("https://proxy.example.net/plum");
        Assert.Equal((HttpStatusCode.NotFound, "no-store"), (unknown.Status, unknown.Header("Cache-Control")));
        var probe = await host.GetAsync("http://127.0.0.1/plum");
        Assert.Equal((HttpStatusCode.OK, "no-store"), (probe.Status, probe.Header("Cache-Control")));
        Assert.Contains("noindex", probe.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_host_of_several_sites_shows_the_one_the_request_came_to()
    {
        await using var host = await SiteHost.StartAsync(site: null).SeededAsync(Page("home", "start", null, "Start", site: "hosts"));
        Assert.Contains("<h1>Start</h1>", (await host.GetAsync("https://example.com/")).Text, StringComparison.Ordinal);
        Assert.Contains("<h1>Hjem", (await host.GetAsync("https://www.example.com/en")).Text, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, (await host.GetAsync("https://proxy.example.net/en")).Status);
    }

    [Fact]
    public async Task A_visitors_groups_decide_what_they_get_and_nobody_else_does()
    {
        await using var host = await SiteHost.StartAsync(o => o.VisitorGroups = context =>
            ValueTask.FromResult<IReadOnlyCollection<string>?>(context.Request.Headers["X-Test-Groups"] is { Count: > 0 } groups ? groups.ToString().Split(',') : null)).SeededAsync();
        await host.SqlAsync($"UPDATE aronia.published_documents SET visibility = 'members' WHERE entry_id = '{Id("jam")}'");

        var anyone = await host.GetAsync("/en/jam");
        Assert.Equal(HttpStatusCode.NotFound, anyone.Status);
        Assert.Contains("Cookie", anyone.Header("Vary"), StringComparison.Ordinal);
        var member = await host.GetAsync("/en/jam", headers: ("X-Test-Groups", "members"));
        Assert.Equal((HttpStatusCode.OK, "private, max-age=0"), (member.Status, member.Header("Cache-Control")));
        Assert.Contains("Jam", (await host.GetAsync("/en", headers: ("X-Test-Groups", "members"))).Text, StringComparison.Ordinal);
        Assert.DoesNotContain(">Jam<", (await host.GetAsync("/en")).Text, StringComparison.Ordinal);
        Assert.DoesNotContain("/en/jam<", (await host.GetAsync("/sitemap.xml", headers: ("X-Test-Groups", "members"))).Text, StringComparison.Ordinal);
    }
}
