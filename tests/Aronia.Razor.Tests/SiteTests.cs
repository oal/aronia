using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Content;
using Aronia.Razor.Tests.Site;
using Aronia.Testing;
using Aronia.TestStorage;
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
        Assert.Contains("<meta property=\"og:description\" content=\"Boil it.\"", head, StringComparison.Ordinal);
        Assert.Contains("<meta property=\"og:type\" content=\"article\"", head, StringComparison.Ordinal);
        Assert.Contains("<meta property=\"og:url\" content=\"https://www.example.com/en/jam\"", head, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(head, "property=\"og:title\""));
        Assert.Single(Regex.Matches(head, "property=\"og:url\""));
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

    /// <summary>Pages are rendered into buffers used again: a shorter page after a longer one, and pages at once, hold nothing of another.</summary>
    [Fact]
    public async Task Pages_rendered_after_and_beside_each_other_are_each_their_own()
    {
        await using var host = await SiteHost.StartAsync().SeededAsync(Page("story", "long", "home", "Long", $$"""
            "rank": 9, "body": { "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [ { "type": "paragraph", "content": [ { "type": "text", "text": "{{string.Concat(Enumerable.Repeat("long ", 20_000))}}" } ] } ] }
            """));
        string[] paths = ["/en/long", "/en/jam", "/en", "/en/nothing-here", "/en/chutney"];
        var alone = new List<string>();
        foreach (var path in paths)
        {
            alone.Add((await host.GetAsync(path)).Text);
        }
        Assert.True(alone[0].Length > 100_000);
        for (var round = 0; round < 3; round++)
        {
            var beside = await Task.WhenAll(paths.Concat(paths).Select(async path => (await host.GetAsync(path)).Text));
            Assert.Equal(alone.Concat(alone), beside);
        }
    }

    [Fact]
    public async Task Open_graph_tags_are_escaped()
    {
        await using var host = await SiteHost.StartAsync().SeededAsync(Page("story", "evil", "home", "</script><script>alert(1)</script>", "\"rank\": 9, \"intro\": \"<!-- <script> & å\""));
        var page = await host.GetAsync("/en/evil");
        Assert.Contains("<meta property=\"og:title\" content=\"&lt;/script&gt;&lt;script&gt;alert(1)&lt;/script&gt;\"", page.Text, StringComparison.Ordinal);
        Assert.Contains("<meta property=\"og:description\" content=\"&lt;!-- &lt;script&gt; &amp; å\"", page.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_template_reads_an_assets_duration_and_upload_time()
    {
        await using var host = await SiteHost.StartAsync().SeededAsync();
        byte[] mp4 = [0, 0, 0, 0x18, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'i', (byte)'s', (byte)'o', (byte)'m', 0, 0, 0, 0];
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(mp4);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        form.Add(file, "file", "Tour.mp4");
        var uploaded = await host.Authoring.PostAsync(new Uri("uploads", UriKind.Relative), form, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, uploaded.StatusCode);
        var blob = JsonNode.Parse(await uploaded.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))!["blob"]!;
        var sha = (string)blob["sha256"]!;
        var uploadedAt = (string)blob["createdAt"]!;
        await host.SqlAsync($"UPDATE aronia.blobs SET duration = 42.5 WHERE sha256 = '{sha}'");
        await host.SeedAsync(
            $$"""{ "create": "video", "key": "tour", "locale": "en", "fields": { "blob": { "sha256": "{{sha}}" }, "title": "Tour" } }""",
            SiteHost.Page("plain", "clip", "home", "Clip", """ "clip": { "$key": "tour" } """));

        var page = await host.GetAsync("/en/clip");
        Assert.Equal(HttpStatusCode.OK, page.Status);
        Assert.Contains($"<p id=\"clip\">42.5 {uploadedAt[..19]}</p>", page.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_template_reads_an_old_asset_blob_without_upload_time()
    {
        await using var host = await SiteHost.StartAsync().SeededAsync();
        byte[] mp4 = [0, 0, 0, 0x18, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'i', (byte)'s', (byte)'o', (byte)'m', 0, 0, 0, 0];
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(mp4);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        form.Add(file, "file", "Tour.mp4");
        var uploaded = await host.Authoring.PostAsync(new Uri("uploads", UriKind.Relative), form, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, uploaded.StatusCode);
        var blob = JsonNode.Parse(await uploaded.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))!["blob"]!;
        var sha = (string)blob["sha256"]!;
        await host.SqlAsync($"UPDATE aronia.blobs SET duration = 42.5 WHERE sha256 = '{sha}'");
        await host.SeedAsync(
            $$"""{ "create": "video", "key": "tour", "locale": "en", "fields": { "blob": { "sha256": "{{sha}}" }, "title": "Tour" } }""",
            SiteHost.Page("plain", "clip", "home", "Clip", """ "clip": { "$key": "tour" } """));

        // An asset saved before createdAt was stored has no createdAt in fields.blob.
        await using (var db = await TestDb.OpenAsync(host))
        {
            var stored = JsonNode.Parse((string)(await db.ScalarAsync("SELECT doc::text FROM aronia.published_documents WHERE type = $1", "video"))!)!;
            stored["fields"]!["blob"]!.AsObject().Remove("createdAt");
            await db.ExecuteAsync("UPDATE aronia.published_documents SET doc = $1::jsonb WHERE type = $2", stored.ToJsonString(), "video");
        }

        var page = await host.GetAsync("/en/clip");
        Assert.Equal(HttpStatusCode.OK, page.Status);
        Assert.Contains("<p id=\"clip\">42.5 </p>", page.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_page_has_structured_data_of_the_site_and_what_its_template_says()
    {
        void Named(RazorSiteOptions site) => (site.SiteName, site.Organization) = ("Jams", new JsonObject
        {
            ["@type"] = "Organization", ["name"] = "Jams AS", ["url"] = "/about", ["logo"] = "/logo.png", ["image"] = "images/jam.jpg",
        });
        await using var host = await SiteHost.StartAsync(Named).SeededAsync(Page("story", "evil", "home", "</script><script>alert(1)</script>", "\"rank\": 9, \"intro\": \"<!-- <script> & å\""));
        var nodes = Graph(await host.GetAsync("/en/jam"));
        Assert.Equal(["Organization", "WebSite", "WebPage", "BreadcrumbList", "Article"], nodes.Select(n => (string)n["@type"]!));
        Assert.Equal(("https://www.example.com/about", "https://www.example.com/logo.png", "https://www.example.com/images/jam.jpg"),
            ((string?)nodes[0]["url"], (string?)nodes[0]["logo"], (string?)nodes[0]["image"]));
        Assert.Equal(("Jams", "https://www.example.com/#organization"), ((string?)nodes[1]["name"], (string?)nodes[1]["publisher"]!["@id"]));
        Assert.Equal(("https://www.example.com/en/jam", "Jam", "Boil it.", "en"), ((string?)nodes[2]["@id"], (string?)nodes[2]["name"], (string?)nodes[2]["description"], (string?)nodes[2]["inLanguage"]));
        var published = JsonNode.Parse((await host.GetAsync("/api/query/v1/sites/main/resolve?path=/en/jam")).Text)!["entry"]!["sys"]!;
        Assert.Equal(((string?)published["firstPublishedAt"], (string?)published["publishedAt"]), ((string?)nodes[2]["datePublished"], (string?)nodes[2]["dateModified"]));
        Assert.Equal(["Jams", "Jam"], nodes[3]["itemListElement"]!.AsArray().Select(i => (string)i!["name"]!));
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
    public async Task Component_views_add_structured_data_after_the_templates_in_document_order()
    {
        await using var host = await SiteHost.StartAsync();
        await host.SeedAsync(
            SiteHost.Page("home", "home", null, "Home", """
                "sections": [
                  { "type": "badge", "key": "first", "fields": { "label": "First" } },
                  { "type": "stack", "key": "outer", "fields": { "expanded": true, "items": [
                    { "type": "badge", "key": "inner", "fields": { "label": "Inner" } },
                    { "type": "stack", "key": "deep", "fields": { "expanded": true, "items": [
                      { "type": "badge", "key": "leaf", "fields": { "label": "Leaf" } } ] } }
                  ] } },
                  { "type": "badge", "key": "last", "fields": { "label": "Last" } },
                  { "type": "stack", "key": "closed", "fields": { "expanded": false, "items": [
                    { "type": "badge", "key": "hidden", "fields": { "label": "Hidden" } } ] } },
                  { "type": "badge", "key": "empty", "fields": {} }
                ]
                """),
            SiteHost.Page("story", "one", "home", "One", "\"rank\": 1"));

        var page = await host.GetAsync("/en");
        Assert.Equal(HttpStatusCode.OK, page.Status);
        var nodes = Graph(page);
        // The template's node first, and what the page is about; then the views' nodes in document order: a view's own
        // nodes, then its nested views' in rendered order, then its next sibling's. A view that isn't rendered adds nothing.
        Assert.Equal(["WebSite", "WebPage", "ItemList", "Thing", "ItemList", "Thing", "ItemList", "Thing", "Thing", "ItemList"], nodes.Select(n => (string)n["@type"]!));
        Assert.Equal(["First", "Stack", "Inner", "Stack", "Leaf", "Last", "Stack"], nodes.Skip(3).Select(n => (string?)n["name"]));
        Assert.Equal(["https://www.example.com/en#itemlist", "https://www.example.com/en#thing", "https://www.example.com/en#itemlist-2", "https://www.example.com/en#thing-2", "https://www.example.com/en#itemlist-3",
            "https://www.example.com/en#thing-3", "https://www.example.com/en#thing-4", "https://www.example.com/en#itemlist-4"],
            nodes.Skip(2).Select(n => (string?)n["@id"]));
        Assert.Equal("https://www.example.com/en", (string?)nodes[2]["mainEntityOfPage"]!["@id"]);
        Assert.All(nodes.Skip(3), n => Assert.Null(n["mainEntityOfPage"]));
        Assert.DoesNotContain(nodes, n => (string?)n["name"] == "Hidden");

        static JsonObject[] Graph(Reply page)
        {
            var match = Regex.Match(page.Text[..page.Text.IndexOf("</head>", StringComparison.Ordinal)], "<script type=\"application/ld\\+json\">([^<>&]+)</script>");
            Assert.True(match.Success, page.Text);
            return [.. JsonNode.Parse(match.Groups[1].Value)!["@graph"]!.AsArray().OfType<JsonObject>()];
        }
    }

    [Fact]
    public async Task A_component_view_rendered_directly_inside_another_adds_its_structured_data_in_document_order()
    {
        await using var host = await SiteHost.StartAsync();
        await host.SeedAsync(
            SiteHost.Page("home", "home", null, "Home", """
                "sections": [
                  { "type": "badge", "key": "first", "fields": { "label": "First" } },
                  { "type": "stack", "key": "outer", "fields": { "expanded": true, "items": [
                    { "type": "badge", "key": "inner", "fields": { "label": "Inner" } } ] } },
                  { "type": "direct", "key": "direct", "fields": { "label": "Direct" } },
                  { "type": "badge", "key": "last", "fields": { "label": "Last" } }
                ]
                """),
            SiteHost.Page("story", "one", "home", "One", "\"rank\": 1"));

        var page = await host.GetAsync("/en");
        Assert.Equal(HttpStatusCode.OK, page.Status);
        Assert.Contains("<span class=\"badge\">Direct inside</span>", page.Text, StringComparison.Ordinal);
        var nodes = Graph(page);
        // The direct child is not dropped and comes right after its parent, before the next sibling.
        Assert.Equal(["WebSite", "WebPage", "ItemList", "Thing", "ItemList", "Thing", "ItemList", "Thing", "Thing"], nodes.Select(n => (string)n["@type"]!));
        Assert.Equal(["First", "Stack", "Inner", "Direct", "Direct inside", "Last"], nodes.Skip(3).Select(n => (string?)n["name"]));
        Assert.Equal(["https://www.example.com/en#itemlist", "https://www.example.com/en#thing", "https://www.example.com/en#itemlist-2", "https://www.example.com/en#thing-2",
            "https://www.example.com/en#itemlist-3", "https://www.example.com/en#thing-3", "https://www.example.com/en#thing-4"],
            nodes.Skip(2).Select(n => (string?)n["@id"]));

        static JsonObject[] Graph(Reply page)
        {
            var match = Regex.Match(page.Text[..page.Text.IndexOf("</head>", StringComparison.Ordinal)], "<script type=\"application/ld\\+json\">([^<>&]+)</script>");
            Assert.True(match.Success, page.Text);
            return [.. JsonNode.Parse(match.Groups[1].Value)!["@graph"]!.AsArray().OfType<JsonObject>()];
        }
    }

    [Fact]
    public async Task Component_views_are_not_the_main_entity_when_the_template_adds_no_nodes()
    {
        await using var host = await SiteHost.StartAsync().SeededAsync(SiteHost.Page("plain", "solo", "home", "Solo", """
            "sections": [ { "type": "badge", "key": "a", "fields": { "label": "Solo", "anchor": "https://www.example.com/en/solo#custom" } } ],
            "feature": { "type": "badge", "key": "b", "fields": { "label": "Feature" } }
            """));

        var page = await host.GetAsync("/en/solo");
        Assert.Equal(HttpStatusCode.OK, page.Status);
        var nodes = Graph(page);
        Assert.Equal(["WebSite", "WebPage", "BreadcrumbList", "Thing", "Thing"], nodes.Select(n => (string)n["@type"]!));
        Assert.Equal(["Solo", "Feature"], nodes.Skip(3).Select(n => (string?)n["name"]));
        Assert.Equal(["https://www.example.com/en/solo#custom", "https://www.example.com/en/solo#thing"], nodes.Skip(3).Select(n => (string?)n["@id"]));
        Assert.All(nodes, n => Assert.Null(n["mainEntityOfPage"]));

        static JsonObject[] Graph(Reply page)
        {
            var match = Regex.Match(page.Text[..page.Text.IndexOf("</head>", StringComparison.Ordinal)], "<script type=\"application/ld\\+json\">([^<>&]+)</script>");
            Assert.True(match.Success, page.Text);
            return [.. JsonNode.Parse(match.Groups[1].Value)!["@graph"]!.AsArray().OfType<JsonObject>()];
        }
    }

    [Fact]
    public async Task Component_views_in_rich_text_add_structured_data_in_document_order()
    {
        await using var host = await SiteHost.StartAsync();
        await host.SeedAsync(
            SiteHost.Page("home", "home", null, "Home", "\"sections\": []"),
            SiteHost.Page("story", "rich", "home", "Rich", """
                "body": { "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [
                  { "type": "paragraph", "content": [{ "type": "text", "text": "Text" }] },
                  { "type": "component", "attrs": { "key": "inline", "componentType": "badge", "fields": { "label": "Inline" } } }
                ] }
                """),
            SiteHost.Page("story", "one", "home", "One", "\"rank\": 1"));

        var page = await host.GetAsync("/en/rich");
        Assert.Equal(HttpStatusCode.OK, page.Status);
        var nodes = Graph(page);
        Assert.Equal(["WebSite", "WebPage", "BreadcrumbList", "Thing"], nodes.Select(n => (string)n["@type"]!));
        Assert.Equal("Inline", (string?)nodes[3]["name"]);
        Assert.Null(nodes[3]["mainEntityOfPage"]);

        static JsonObject[] Graph(Reply page)
        {
            var match = Regex.Match(page.Text[..page.Text.IndexOf("</head>", StringComparison.Ordinal)], "<script type=\"application/ld\\+json\">([^<>&]+)</script>");
            Assert.True(match.Success, page.Text);
            return [.. JsonNode.Parse(match.Groups[1].Value)!["@graph"]!.AsArray().OfType<JsonObject>()];
        }
    }

    /// <summary>Over a real server, which refuses a response whose header has a control character (the test server doesn't).</summary>
    [Fact]
    public async Task A_redirect_whose_location_has_a_line_break_answers()
    {
        await using var host = await SiteHost.StartAsync(listen: true).SeededAsync();
        foreach (var (from, to) in new[]
        {
            ("/en/broken", new JsonObject { ["kind"] = "external", ["href"] = "/en/ja\r\nm\n" }),
            ("/en/old/*", new JsonObject { ["kind"] = "internal", ["ref"] = Id("jam").ToString() }),
        })
        {
            var created = await host.SendAsync("entries", new JsonObject { ["type"] = "redirect", ["site"] = "main", ["fields"] = new JsonObject { ["from"] = from, ["to"] = to } });
            Assert.True(created.Status == HttpStatusCode.Created, created.Text);
            var published = await host.SendAsync($"entries/{(string?)JsonNode.Parse(created.Text)!["entry"]!["id"]}/publish", new JsonObject());
            Assert.True(published.Status == HttpStatusCode.OK, published.Text);
        }
        using var client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }) { BaseAddress = host.Address };
        await RedirectsAsync("/en/broken", "/en/jam");
        await RedirectsAsync("/en/old/a%0D%0Ab", "/en/jam/a%0D%0Ab");
        // One stored before the address was cleaned as it is published.
        await host.SqlAsync("UPDATE aronia.routes SET location = '/en/ja\r\nm\n' WHERE path = '/en/broken'");
        await RedirectsAsync("/en/broken", "/en/jam");

        async Task RedirectsAsync(string path, string location)
        {
            using var reply = await client.GetAsync(new Uri(path, UriKind.Relative), TestContext.Current.CancellationToken);
            Assert.Equal((path, 301, location), (path, (int)reply.StatusCode, reply.Headers.TryGetValues("Location", out var values) ? values.Single() : null));
        }
    }

    [Fact]
    public async Task A_gone_redirect_answers_410_with_the_sites_not_found_page()
    {
        await using var host = await SiteHost.StartAsync().SeededAsync();
        var created = await host.SendAsync("entries", new JsonObject
        {
            ["type"] = "redirect", ["site"] = "main", ["fields"] = new JsonObject { ["from"] = "/en/gone", ["status"] = 410 },
        });
        Assert.True(created.Status == HttpStatusCode.Created, created.Text);
        var id = (string?)JsonNode.Parse(created.Text)!["entry"]!["id"]!;
        var published = await host.SendAsync($"entries/{id}/publish", new JsonObject());
        Assert.True(published.Status == HttpStatusCode.OK, published.Text);
        var prefix = await host.SendAsync("entries", new JsonObject
        {
            ["type"] = "redirect", ["site"] = "main", ["fields"] = new JsonObject { ["from"] = "/en/old/*", ["status"] = 410 },
        });
        Assert.True(prefix.Status == HttpStatusCode.Created, prefix.Text);
        var prefixId = (string?)JsonNode.Parse(prefix.Text)!["entry"]!["id"]!;
        Assert.True((await host.SendAsync($"entries/{prefixId}/publish", new JsonObject())).Status == HttpStatusCode.OK);

        foreach (var (path, entry) in new[] { ("/en/gone", id), ("/en/old/a/b", prefixId) })
        {
            var gone = await host.GetAsync(path);
            Assert.Equal((HttpStatusCode.Gone, Shared), (gone.Status, gone.Header("Cache-Control")));
            Assert.Contains("This page is gone", gone.Text, StringComparison.Ordinal);
            Assert.Contains("r:main:en", gone.Tags);
            Assert.Contains($"e:{entry}", gone.Tags);
        }
        // The page cache keeps only 200s: a gone answer is rendered again.
        Assert.Equal(HttpStatusCode.Gone, (await host.GetAsync("/en/gone", HttpMethod.Head)).Status);
    }

    /// <summary>Over a real server and a bare socket: a client would encode the path its own way first.</summary>
    [Fact]
    public async Task A_prefix_redirect_and_an_alias_keep_the_path_as_the_visitor_wrote_it()
    {
        await using var host = await SiteHost.StartAsync(listen: true).SeededAsync();
        foreach (var (from, to) in new[]
        {
            ("/en/old/*", new JsonObject { ["kind"] = "internal", ["ref"] = Id("jam").ToString() }), ("/en/ext/*", new JsonObject { ["kind"] = "external", ["href"] = "https://example.org/x" }),
            ("/en/top/*", new JsonObject { ["kind"] = "external", ["href"] = "/" }),
        })
        {
            var created = await host.SendAsync("entries", new JsonObject { ["type"] = "redirect", ["site"] = "main", ["fields"] = new JsonObject { ["from"] = from, ["to"] = to } });
            Assert.True(created.Status == HttpStatusCode.Created, created.Text);
            var published = await host.SendAsync($"entries/{(string?)JsonNode.Parse(created.Text)!["entry"]!["id"]}/publish", new JsonObject());
            Assert.True(published.Status == HttpStatusCode.OK, published.Text);
        }
        foreach (var rest in FixtureTests.Fixture("redirects/paths.json")["rests"]!.AsArray())
        {
            var (sent, kept) = ((string)rest!["sent"]!, (string)rest["kept"]!);
            await LeadsAsync("www.example.com", "/en/old/" + sent, 301, "/en/jam/" + kept);
            await LeadsAsync("www.example.com", "/en/ext/" + sent + "?page=2", 301, "https://example.org/x/" + kept);
            await LeadsAsync("www.example.com", "/en/top/" + sent, 301, "/" + kept);
            await LeadsAsync("old.example.com", $"/en/old/{sent}?q={sent}", 308, $"https://www.example.com/en/old/{sent}?q={sent}");
        }
        var table = FixtureTests.Fixture("redirects/paths.json");
        foreach (var from in table["froms"]!.AsArray().Concat(table["misses"]!.AsArray()).Select(row => (string)row!["from"]!).Distinct())
        {
            var created = await host.SendAsync("entries", new JsonObject { ["type"] = "redirect", ["site"] = "main", ["fields"] = new JsonObject { ["from"] = "/en/from/" + from, ["to"] = new JsonObject { ["kind"] = "external", ["href"] = "https://example.org/" + Uri.EscapeDataString(from) } } });
            Assert.True(created.Status == HttpStatusCode.Created, created.Text);
            var published = await host.SendAsync($"entries/{(string?)JsonNode.Parse(created.Text)!["entry"]!["id"]}/publish", new JsonObject());
            Assert.True(published.Status == HttpStatusCode.OK, published.Text);
        }
        foreach (var row in table["froms"]!.AsArray())
        {
            await LeadsAsync("www.example.com", "/en/from/" + (string)row!["sent"]!, 301, "https://example.org/" + Uri.EscapeDataString((string)row["from"]!));
        }
        foreach (var row in table["misses"]!.AsArray())
        {
            await LeadsAsync("www.example.com", "/en/from/" + (string)row!["sent"]!, 404, null);
        }
        // The path is matched as the server decoded it: an encoded letter is the letter, and an encoded question mark a character.
        await LeadsAsync("www.example.com", "/en/%6Fld/a%3Fb", 301, "/en/jam/a%3Fb");
        await LeadsAsync("www.example.com", "/en/x/../old/a%3Fb", 301, "/en/jam/a%3Fb");
        await LeadsAsync("www.example.com", "/en/j%61m", 200, null);
        await LeadsAsync("www.example.com", "/en/jam%3Fx", 404, null);

        async Task LeadsAsync(string name, string target, int status, string? location)
        {
            using var client = new System.Net.Sockets.TcpClient();
            await client.ConnectAsync(host.Address!.Host, host.Address.Port, TestContext.Current.CancellationToken);
            await using var stream = client.GetStream();
            await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes($"GET {target} HTTP/1.1\r\nHost: {name}\r\nConnection: close\r\n\r\n"), TestContext.Current.CancellationToken);
            using var reader = new StreamReader(stream, System.Text.Encoding.Latin1);
            var head = (await reader.ReadToEndAsync(TestContext.Current.CancellationToken)).Split("\r\n\r\n")[0].Split("\r\n");
            Assert.Equal((target, status, location), (target, int.Parse(head[0].Split(' ')[1], System.Globalization.CultureInfo.InvariantCulture),
                head.FirstOrDefault(h => h.StartsWith("Location: ", StringComparison.OrdinalIgnoreCase))?["Location: ".Length..]));
        }
    }

    [Fact]
    public async Task A_page_a_browser_has_already_is_not_sent_again()
    {
        await using var host = await SiteHost.StartAsync(o => o.VisitorGroups = context =>
        {
            // An app that sets a cookie on some requests.
            if (context.Request.Headers.ContainsKey("X-Test-Cookie"))
            {
                context.Response.Cookies.Append("seen", "1");
            }
            return ValueTask.FromResult<IReadOnlyCollection<string>?>(context.Request.Headers["X-Test-Groups"] is { Count: > 0 } groups ? groups.ToString().Split(',') : null);
        }, more: cms => cms.Services.AddResponseCompression(o => o.EnableForHttps = true).AddSingleton<IStartupFilter>(new Compressed())).SeededAsync();
        var page = await host.GetAsync("/en/jam");
        var etag = page.Header("ETag")!;
        // Weak, so it holds for the compressed page too.
        Assert.Matches("^W/\"[0-9a-f]{32}\"$", etag);
        var compressed = await host.GetAsync("/en/jam", headers: ("Accept-Encoding", "br"));
        Assert.Equal(("br", etag), (compressed.Header("Content-Encoding"), compressed.Header("ETag")));
        Assert.Equal(etag, (await host.GetAsync("/en/jam", HttpMethod.Head)).Header("ETag"));

        foreach (var method in new[] { HttpMethod.Get, HttpMethod.Head })
        {
            foreach (var has in new[] { etag, etag[2..], $"\"other\", {etag}", "*" })
            {
                var same = await host.GetAsync("/en/jam", method, headers: [("If-None-Match", has), ("Accept-Encoding", "br")]);
                Assert.Equal((has, HttpStatusCode.NotModified, "", etag), (has, same.Status, same.Text, same.Header("ETag")));
                Assert.Equal((Shared, page.Header("Vary"), page.Header("Cache-Tag")), (same.Header("Cache-Control"), same.Header("Vary")?.Replace(", Accept-Encoding", "", StringComparison.Ordinal), same.Header("Cache-Tag")));
                Assert.Null(same.Header("Content-Type"));
            }
        }
        Assert.Equal(HttpStatusCode.OK, (await host.GetAsync("/en/jam", headers: ("If-None-Match", "W/\"other\""))).Status);
        Assert.Equal(HttpStatusCode.OK, (await host.GetAsync("/en/relish", headers: ("If-None-Match", etag))).Status);

        // What isn't a page that may be kept has none, and is always sent.
        foreach (var (what, path, header) in new[]
        {
            ("no-store", "/en/search?q=jam", ("X-Test", "1")), ("a 404", "/en/nothing", ("X-Test", "1")), ("a page endpoint", "/en/jam/print", ("X-Test", "1")),
            ("a cookie", "/en/jam", ("X-Test-Cookie", "1")),
        })
        {
            var sent = await host.GetAsync(path, headers: [header, ("If-None-Match", "*")]);
            Assert.Equal((what, (string?)null), (what, sent.Header("ETag")));
            Assert.NotEqual((what, ""), (what, sent.Text));
        }

        // A member's page is theirs to keep.
        var member = await host.GetAsync("/en/jam", headers: ("X-Test-Groups", "members"));
        var again = await host.GetAsync("/en/jam", headers: [("X-Test-Groups", "members"), ("If-None-Match", member.Header("ETag")!)]);
        Assert.Equal((HttpStatusCode.NotModified, "private, max-age=0"), (again.Status, again.Header("Cache-Control")));

        // Published again, it is another page.
        await host.EditAsync("jam", new JsonObject { ["intro"] = "Boil it longer." });
        Assert.Equal(HttpStatusCode.OK, (await host.SendAsync($"entries/{Id("jam")}/publish", new JsonObject())).Status);
        var changed = await host.GetAsync("/en/jam", headers: ("If-None-Match", etag));
        Assert.Equal(HttpStatusCode.OK, changed.Status);
        Assert.Contains("Boil it longer.", changed.Text, StringComparison.Ordinal);
        Assert.NotEqual(etag, changed.Header("ETag"));
    }

    private sealed class Compressed : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.UseResponseCompression();
            next(app);
        };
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
    public async Task What_is_not_found_is_cached_as_the_page_said_or_not_at_all()
    {
        await using var host = await SiteHost.StartAsync().SeededAsync();
        // The template said who may keep it before it found nothing; a page of the app's own is kept by nobody unless it says so.
        foreach (var (path, expected) in new[]
        {
            ("/en?nothing&cache=no-store", "no-store"), ("/en?nothing&cache=private,%20max-age=60", "private, max-age=60"), ("/en?after=made-up&cache=no-store", "no-store"),
            ("/en/search?q=nothing", "no-store"), ("/en/search?after=made-up", "no-store"), ("/en?nothing", Shared), ("/en?after=made-up", Shared),
        })
        {
            var gone = await host.GetAsync(path);
            Assert.Equal((path, HttpStatusCode.NotFound, expected), (path, gone.Status, gone.Header("Cache-Control")));
            Assert.Contains("<h1>No such page</h1>", gone.Text, StringComparison.Ordinal);
        }
        // What can be purged names what it was made from, the list that couldn't be read too.
        Assert.Contains("l:main:story:en", (await host.GetAsync("/en?after=made-up")).Tags);
    }

    [Fact]
    public async Task A_page_with_a_list_is_purged_by_publishing_what_the_list_doesnt_show_yet()
    {
        // The front page lists the two stories of lowest rank: jam and chutney, not relish.
        await using var host = await SiteHost.StartAsync().SeededAsync();
        var before = await host.GetAsync("/en");
        Assert.DoesNotContain("Relish", before.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(before.Tags, t => t.Replace("-", "", StringComparison.Ordinal) == $"e:{Id("relish"):N}");

        // An edit that puts relish first: its publish shares the list's tag with the page.
        await host.EditAsync("relish", new JsonObject { ["rank"] = 0 });
        Assert.Equal(HttpStatusCode.OK, (await host.SendAsync($"entries/{Id("relish")}/publish", new JsonObject())).Status);
        Assert.Contains("l:main:story:en", (await PublishedTagsAsync(host, Id("relish"))).Intersect(before.Tags));
        var edited = await host.GetAsync("/en");
        Assert.Contains("<a href=\"/en/relish\">Relish</a>", edited.Text, StringComparison.Ordinal);

        // A new story, which nothing cached names yet: the same.
        await host.SeedAsync(Page("story", "pickle", "home", "Pickle", "\"rank\": -1"));
        Assert.Contains("l:main:story:en", (await PublishedTagsAsync(host, Id("pickle"))).Intersect(edited.Tags));
        Assert.Contains("<a href=\"/en/pickle\">Pickle</a>", (await host.GetAsync("/en")).Text, StringComparison.Ordinal);

        static async Task<string[]> PublishedTagsAsync(AroniaTestHost host, Guid entry)
        {
            // A plan's publish is a changeset's: the changeset's event carries every tag of it.
            await using var connection = await TestDb.OpenAsync(host);
            await using var command = connection.Command(
                "SELECT cache_tags FROM aronia.events WHERE type IN ('entry.published', 'changeset.published') AND $1 = ANY(cache_tags) ORDER BY position DESC LIMIT 1", $"e:{entry}");
            await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
            Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
            return TestDb.Texts(reader, 0);
        }
    }

    [Fact]
    public async Task An_address_of_the_apps_that_takes_other_methods_says_which()
    {
        await using var host = await SiteHost.StartAsync().SeededAsync();
        foreach (var (method, path, allow) in new[] { (HttpMethod.Head, "/own/x", "GET"), (HttpMethod.Get, "/send/1", "POST, PUT"), (HttpMethod.Get, "/api/authoring/v1/plans/apply", "POST") })
        {
            var refused = await host.GetAsync(path, method);
            Assert.Equal((path, HttpStatusCode.MethodNotAllowed, allow), (path, refused.Status, refused.Header("Allow")));
            Assert.DoesNotContain("public", refused.Header("Cache-Control") ?? "", StringComparison.Ordinal);
            Assert.DoesNotContain("No such page", refused.Text, StringComparison.Ordinal);
        }
        // Neither the app's nor the site's: no such page. A page at an address the app only posts to is the page.
        Assert.Equal(HttpStatusCode.NotFound, (await host.GetAsync("/send/one")).Status);
        Assert.Contains("<title>Relish</title>", (await host.GetAsync("/en/relish")).Text, StringComparison.Ordinal);
        Assert.Equal("posted", (await host.GetAsync("/en/relish", HttpMethod.Post)).Text);
    }

    [Fact]
    public async Task A_redirect_from_a_template_is_a_path_of_the_site()
    {
        await using var host = await SiteHost.StartAsync().SeededAsync();
        foreach (var (to, location, cache) in new[]
        {
            ("/en/jam?a=1%23x", "/en/jam?a=1#x", Shared), ("https://www.example.org/x", "https://www.example.org/x", Shared),
            // Two slashes would be another host's address to a browser.
            ("https://anything.example.net//evil.example", "https://anything.example.net//evil.example", "no-store"),
        })
        {
            var redirect = await host.GetAsync("https://anything.example.net/en?to=" + Uri.EscapeDataString(Uri.UnescapeDataString(to)));
            Assert.Equal((to, HttpStatusCode.Redirect, location, cache), (to, redirect.Status, redirect.Header("Location"), redirect.Header("Cache-Control")));
        }
    }

    [Fact]
    public async Task What_fails_beside_the_pages_says_so_and_nothing_keeps_it()
    {
        await using var seeded = await SiteHost.StartAsync().SeededAsync();
        await using var host = await seeded.RestartAsync(new Dictionary<string, string?>(Public) { ["Aronia:Environment"] = "test", ["Aronia:Authoring:DevelopmentToken"] = null });
        // A 404 page that fails is the error page, however the page wasn't found.
        foreach (var path in new[] { "/en/nothing?broken", "/en?nothing&broken", "/en?after=made-up&broken", "/en/search?after=made-up&broken" })
        {
            var error = await host.GetAsync(path);
            Assert.Equal((path, HttpStatusCode.InternalServerError, "no-store"), (path, error.Status, error.Header("Cache-Control")));
            Assert.Contains("<h1>Something broke</h1>", error.Text, StringComparison.Ordinal);
        }
        await host.SqlAsync("ALTER TABLE aronia.routes RENAME TO routes_gone");
        await host.SqlAsync("ALTER TABLE aronia.api_tokens RENAME TO api_tokens_gone");
        using var enter = new FormUrlEncodedContent([new("token", "arp_" + new string('a', 43)), new("path", "/en")]);
        foreach (var (reply, name) in new[]
        {
            (await host.GetAsync("/sitemap.xml"), "sitemap"),
            (await host.GetAsync("/robots.txt", headers: ("Cookie", Cookie)), "robots"),
            (await host.GetAsync("/__aronia/preview", HttpMethod.Post, enter, ("Origin", "https://www.example.com")), "enter"),
            (await host.GetAsync("/__aronia/preview/stream", headers: ("Cookie", Cookie)), "stream"),
        })
        {
            Assert.Equal((name, HttpStatusCode.InternalServerError), (name, reply.Status));
            Assert.Contains("no-store", reply.Header("Cache-Control"), StringComparison.Ordinal);
            Assert.DoesNotContain("api_tokens", reply.Text, StringComparison.Ordinal);
            Assert.Contains("Something went wrong", reply.Text, StringComparison.Ordinal);
        }
    }

    /// <summary>docs/spec/09-security.md#a-sites-pages.</summary>
    [Fact]
    public async Task Every_answer_carries_the_protective_headers()
    {
        await using var plain = await SiteHost.StartAsync().SeededAsync();
        // Without ContentSecurity a page says who may frame it, and nothing about what it loads.
        Assert.Equal("frame-ancestors 'self'", (await plain.GetAsync("/en")).Header("Content-Security-Policy"));

        await using var framed = await SiteHost.StartAsync(o => o.FrameAncestors = ["https://partner.example.com"]).SeededAsync();
        Assert.Equal("frame-ancestors 'self' https://partner.example.com", (await framed.GetAsync("/en")).Header("Content-Security-Policy"));

        await using var seeded = await SiteHost.StartAsync(o => o.ContentSecurity = new() { Scripts = ["https://stats.example.org"] }).SeededAsync();
        await using var host = await seeded.RestartAsync(new Dictionary<string, string?>(Public)
        {
            ["Aronia:Environment"] = "test", ["Aronia:Authoring:DevelopmentToken"] = null, ["Aronia:Media:BaseUrl"] = "http://files.example.org/media", ["Aronia:PageCache:Megabytes"] = "8",
        });
        // A page, one from the page cache, a page of the app's own, a missing one and one that failed.
        foreach (var path in new[] { "/en/jam", "/en/jam", "/en/search?q=jam", "/en/nothing", "/en/nothing?broken" })
        {
            var page = await host.GetAsync(path);
            Assert.Equal((path, "nosniff", "strict-origin-when-cross-origin"), (path, page.Header("X-Content-Type-Options"), page.Header("Referrer-Policy")));
            var policy = page.Header("Content-Security-Policy")!;
            Assert.Contains("script-src 'self' https://stats.example.org;", policy, StringComparison.Ordinal);
            Assert.Contains("img-src 'self' data: https: http://files.example.org;", policy, StringComparison.Ordinal);
            Assert.EndsWith("; frame-ancestors 'self'", policy, StringComparison.Ordinal);
        }
        foreach (var path in new[] { "/sitemap.xml", "/robots.txt", "/en/feed.xml" })
        {
            var file = await host.GetAsync(path);
            Assert.Equal((path, HttpStatusCode.OK, "nosniff", null), (path, file.Status, file.Header("X-Content-Type-Options"), file.Header("Content-Security-Policy")));
        }
    }

    [Fact]
    public async Task What_isnt_one_source_fails_the_start()
    {
        var refused = await Assert.ThrowsAnyAsync<Exception>(async () => await SiteHost.StartAsync(o => o.ContentSecurity = new() { Scripts = ["https://a.example https://b.example"] }));
        Assert.Contains("isn't one source", refused.ToString(), StringComparison.Ordinal);
        var framing = await Assert.ThrowsAnyAsync<Exception>(async () => await SiteHost.StartAsync(o => o.FrameAncestors = ["'none'"]));
        Assert.Contains("isn't one source", framing.ToString(), StringComparison.Ordinal);
    }

    private static readonly string Cookie = "aronia_preview=arp_" + new string('a', 43);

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
    public async Task A_paged_list_gives_each_of_its_pages_a_canonical_url()
    {
        await using var host = await SiteHost.StartAsync().SeededAsync(Variant("home", "nb", "hjem", "Hjem"));
        var first = await host.GetAsync("/en");
        Assert.Contains("<link rel=\"canonical\" href=\"https://www.example.com/en\"", first.Text, StringComparison.Ordinal);
        Assert.Contains("<meta property=\"og:url\" content=\"https://www.example.com/en\"", first.Text, StringComparison.Ordinal);

        // The next page's, without what else the address has; its other tags and its structured data say the same.
        var next = Regex.Match(first.Text, "href=\"(\\?after=[^\"]+)\"").Groups[1].Value;
        var second = await host.GetAsync("/en" + next + "&utm_source=x");
        var url = "https://www.example.com/en" + next;
        Assert.Single(Regex.Matches(second.Text, "rel=\"canonical\""));
        Assert.Contains($"<link rel=\"canonical\" href=\"{url}\"", second.Text, StringComparison.Ordinal);
        Assert.Contains($"<meta property=\"og:url\" content=\"{url}\"", second.Text, StringComparison.Ordinal);
        Assert.Contains("<link rel=\"alternate\" hreflang=\"nb\" href=\"https://www.example.com/nb\"", second.Text, StringComparison.Ordinal);
        Assert.Contains($"\"url\":\"{url}\"", second.Text, StringComparison.Ordinal);
        Assert.Contains("\"@id\":\"https://www.example.com/#website\"", second.Text, StringComparison.Ordinal);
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
    public async Task The_sitemap_isnt_shared_when_HiddenFromSearch_caught_a_failed_read()
    {
        string? failing = null;
        await using var host = await SiteHost.StartAsync(o => o.HiddenFromSearch = async (site, ct) =>
            {
                try
                {
                    return [.. (await site.Query<Story>().ToListAsync(site.Locale == failing ? new CancellationToken(canceled: true) : ct)).Where(s => s.Entry.Seo.Hidden).Select(s => s.Id)];
                }
                catch (OperationCanceledException)
                {
                    return [];
                }
            })
            .SeededAsync(Variant("home", "nb", "hjem", "Hjem"), Variant("jam", "nb", "syltetoy", "Syltetøy"), Page("story", "secret", "home", "Secret", "\"seo\": { \"hidden\": true }"),
                Variant("secret", "nb", "hemmelig", "Hemmelig"));

        foreach (var locale in new[] { "en", "nb" })
        {
            failing = locale;
            var unread = await host.GetAsync("/sitemap.xml");
            Assert.Equal((HttpStatusCode.OK, "application/xml; charset=utf-8", "no-store"), (unread.Status, unread.Header("Content-Type"), unread.Header("Cache-Control")));
            Assert.Contains("<loc>https://www.example.com/en/jam</loc>", unread.Text, StringComparison.Ordinal);

            failing = null;
            var map = await host.GetAsync("/sitemap.xml");
            Assert.Equal((HttpStatusCode.OK, "application/xml; charset=utf-8", "public, max-age=0, s-maxage=3600, stale-while-revalidate=60"), (map.Status, map.Header("Content-Type"), map.Header("Cache-Control")));
            Assert.Contains("<loc>https://www.example.com/nb/hemmelig</loc>", map.Text, StringComparison.Ordinal);
            Assert.DoesNotContain("secret", map.Text, StringComparison.Ordinal);
        }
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
        var main = await host.GetAsync("https://www.example.com/en");
        Assert.Contains("<h1>Hjem", main.Text, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, (await host.GetAsync("https://proxy.example.net/en")).Status);

        // The host name picked the site, so a cache keeps a page per host, though main's paths name the locale; so for its
        // feeds, its redirects and what it can't find.
        Assert.Equal(("Host", Shared), (main.Header("Vary"), main.Header("Cache-Control")));
        Assert.Equal("Host", (await host.GetAsync("https://www.example.com/sitemap.xml")).Header("Vary"));
        Assert.Equal("Host", (await host.GetAsync("https://www.example.com/en/nothing-here")).Header("Vary"));
        Assert.Equal("Host", (await host.GetAsync("https://old.example.com/en/jam")).Header("Vary"));
    }

    [Fact]
    public async Task A_visitors_groups_decide_what_they_get_and_nobody_else_does()
    {
        await using var host = await SiteHost.StartAsync(o => o.VisitorGroups = context =>
            ValueTask.FromResult<IReadOnlyCollection<string>?>(context.Request.Headers["X-Test-Groups"] is { Count: > 0 } groups ? groups.ToString().Split(',') : null)).SeededAsync();
        await host.SqlAsync($"UPDATE aronia.published_documents SET visibility = 'members' WHERE entry_id = '{Id("jam")}'");

        // Members-only (M20): without a visitors' scheme, a plain 401 for someone not signed in and 403 for someone signed in.
        var anyone = await host.GetAsync("/en/jam");
        Assert.Equal((HttpStatusCode.Unauthorized, "private, no-store"), (anyone.Status, anyone.Header("Cache-Control")));
        Assert.Contains("Cookie", anyone.Header("Vary"), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, (await host.GetAsync("/en/jam", headers: ("X-Test-Groups", "staff"))).Status);
        var member = await host.GetAsync("/en/jam", headers: ("X-Test-Groups", "members"));
        Assert.Equal((HttpStatusCode.OK, "private, max-age=0"), (member.Status, member.Header("Cache-Control")));
        Assert.Contains("Jam", (await host.GetAsync("/en", headers: ("X-Test-Groups", "members"))).Text, StringComparison.Ordinal);
        Assert.DoesNotContain(">Jam<", (await host.GetAsync("/en")).Text, StringComparison.Ordinal);
        Assert.DoesNotContain("/en/jam<", (await host.GetAsync("/sitemap.xml", headers: ("X-Test-Groups", "members"))).Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("public, max-age=60", "private, max-age=0")]
    [InlineData("max-age=60", "private, max-age=0")]
    [InlineData("public, private=\"Set-Cookie\", max-age=60", "private, max-age=0")]
    [InlineData("private, max-age=60", "private, max-age=60")]
    [InlineData("no-store", "no-store")]
    public async Task What_is_read_with_a_visitors_groups_is_the_visitors_whatever_the_app_says(string set, string personal)
    {
        await using var host = await SiteHost.StartAsync(o => o.VisitorGroups = context =>
            ValueTask.FromResult<IReadOnlyCollection<string>?>(context.Request.Headers["X-Test-Groups"] is { Count: > 0 } groups ? groups.ToString().Split(',') : null)).SeededAsync();
        var cache = "cache=" + Uri.EscapeDataString(set);
        // An app's own page, a fragment, a page endpoint, a template and a template that finds nothing.
        foreach (var path in new[] { "/en/search/cached?" + cache, "/en/search/fragment?" + cache, "/en/cached?" + cache, "/en?" + cache, "/en?nothing&" + cache })
        {
            var member = await host.GetAsync(path, headers: ("X-Test-Groups", "members"));
            Assert.Equal((path, personal), (path, member.Header("Cache-Control")));
            Assert.Contains("Cookie", member.Header("Vary"), StringComparison.Ordinal);
        }
        // What nobody signed in to read is cached as the app's endpoint says, as before.
        foreach (var path in new[] { "/en/search/cached?" + cache, "/en/search/fragment?" + cache })
        {
            Assert.Equal((path, set), (path, (await host.GetAsync(path)).Header("Cache-Control")));
        }
        // What an app's own page finds nothing for, and an error, are nobody's to share either.
        Assert.DoesNotContain("public", (await host.GetAsync("/en/search/cached?after=made-up&cache=public", headers: ("X-Test-Groups", "members"))).Header("Cache-Control"), StringComparison.Ordinal);
        var failed = await host.GetAsync("/en/search/cached?status=500&" + cache, headers: ("X-Test-Groups", "members"));
        Assert.Equal((HttpStatusCode.InternalServerError, "no-store"), (failed.Status, failed.Header("Cache-Control")));
    }

    [Fact]
    public async Task What_OnRestricted_answers_is_never_shared()
    {
        await using var host = await SiteHost.StartAsync(o => o.OnRestricted = (context, restricted) =>
        {
            context.Response.Headers.CacheControl = context.Request.Query["cache"].ToString();
            return context.Response.WriteAsync("sign in", context.RequestAborted);
        }).SeededAsync();
        await host.SqlAsync($"UPDATE aronia.published_documents SET visibility = 'members' WHERE entry_id = '{Id("jam")}'");
        Assert.Equal("private, no-store", (await host.GetAsync("/en/jam?cache=public")).Header("Cache-Control"));
        Assert.Equal("private, max-age=5", (await host.GetAsync("/en/jam?cache=private,%20max-age=5")).Header("Cache-Control"));
    }

    [Fact]
    public async Task OnRestricted_answers_a_members_only_page_in_place_of_the_challenge()
    {
        await using var host = await SiteHost.StartAsync(o =>
        {
            o.VisitorGroups = context => ValueTask.FromResult<IReadOnlyCollection<string>?>(context.Request.Headers["X-Test-Groups"] is { Count: > 0 } groups ? groups.ToString().Split(',') : null);
            o.OnRestricted = (context, restricted) => context.Response.WriteAsync(
                $"{(restricted.SignedIn ? "forbidden" : "sign in")}: {string.Join('&', restricted.Visibility.Select(r => string.Join('|', r)))}", context.RequestAborted);
        }).SeededAsync();
        await host.SqlAsync($"UPDATE aronia.published_documents SET visibility = 'members' WHERE entry_id = '{Id("jam")}'");

        var anyone = await host.GetAsync("/en/jam");
        Assert.Equal((HttpStatusCode.Unauthorized, "sign in: members", "private, no-store"), (anyone.Status, anyone.Text, anyone.Header("Cache-Control")));
        var staff = await host.GetAsync("/en/jam", headers: ("X-Test-Groups", "staff"));
        Assert.Equal((HttpStatusCode.Forbidden, "forbidden: members"), (staff.Status, staff.Text));
    }
}
