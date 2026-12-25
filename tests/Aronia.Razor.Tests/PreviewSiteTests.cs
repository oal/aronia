using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Aronia.AspNetCore;
using Aronia.Content;
using Aronia.Testing;
using static Aronia.Razor.Tests.SiteHost;

namespace Aronia.Razor.Tests;

/// <summary>Preview of a site the host renders: the handshake, the drafts, their marks, and the overlay (docs/spec/07-frontend.md#preview).</summary>
public sealed class PreviewSiteTests
{
    private const string Admin = "https://cms.example.org";
    private const string Slot = "AAAAbbbb1111";

    /// <summary>Says where the admin is, as Aronia.Admin does.</summary>
    private sealed class AdminAt : IPreviewAdminOrigin
    {
        public string? Of(Microsoft.AspNetCore.Http.HttpContext context) => Admin;
    }

    private static Task<AroniaTestHost> StartAsync(string? site = "main") =>
        SiteHost.StartAsync(site: site, more: cms => cms.Services.AddSingleton<IPreviewAdminOrigin, AdminAt>()).SeededAsync(
            Page("home", "start", null, "Start", site: "hosts"), Variant("start", "nb", "start", "Begynnelsen"), Page("story", "plum", "start", "Plum", site: "hosts"), Variant("plum", "nb", "plomme", "Plomme"));

    private static async Task<string> TokenAsync(AroniaTestHost host, string site = "main")
    {
        var reply = await host.SendAsync("preview-tokens", new JsonObject { ["site"] = site, ["shared"] = true });
        Assert.True(reply.Status == HttpStatusCode.Created, reply.Text);
        return (string)reply.Json["secret"]!;
    }

    private static Task<Reply> EnterAsync(AroniaTestHost host, string token, string path, string? admin = Admin, string? slot = Slot, string? locale = null, string origin = "https://www.example.com", params (string, string)[] headers) =>
        host.GetAsync(origin + "/__aronia/preview", HttpMethod.Post, new FormUrlEncodedContent(new[] { ("token", token), ("path", path), ("admin", admin), ("slot", slot), ("locale", locale) }
            .Where(f => f.Item2 is not null).Select(f => KeyValuePair.Create(f.Item1, f.Item2!))), [("Sec-Fetch-Site", "same-origin"), .. headers]);

    /// <summary>A form sent without a Content-Length, as a chunked body is.</summary>
    private sealed class UnsizedForm : HttpContent
    {
        private readonly byte[] _form;

        public UnsizedForm(string form)
        {
            _form = System.Text.Encoding.UTF8.GetBytes(form);
            Headers.ContentType = new("application/x-www-form-urlencoded");
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => stream.WriteAsync(_form).AsTask();

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    /// <summary>The Cookie header a browser sends after a reply.</summary>
    private static (string, string) Cookie(Reply reply) => ("Cookie", string.Join("; ", reply.Cookies.Select(c => c.Split(';')[0]).Where(c => !c.EndsWith('='))));

    [Fact]
    public async Task The_handshake_swaps_the_links_token_for_a_cookie_and_refuses_everything_else()
    {
        await using var host = await StartAsync();
        var token = await TokenAsync(host);

        var bootstrap = await host.GetAsync("/__aronia/preview?path=/en/jam");
        Assert.Equal((HttpStatusCode.OK, "private, no-store", "no-referrer"), (bootstrap.Status, bootstrap.Header("Cache-Control"), bootstrap.Header("Referrer-Policy")));
        var script = Regex.Match(bootstrap.Text, "<script>(.*)</script>").Groups[1].Value;
        Assert.Equal(PreviewRules.BootstrapScript(secure: true), script);
        Assert.Contains("'sha256-" + Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(script))) + "'", bootstrap.Header("Content-Security-Policy"), StringComparison.Ordinal);

        var entered = await EnterAsync(host, token, "/en/jam?x=1");
        Assert.Equal((HttpStatusCode.SeeOther, $"/en/jam?x=1&aronia_slot={Slot}", "private, no-store"), (entered.Status, entered.Header("Location"), entered.Header("Cache-Control")));
        Assert.Contains(entered.Cookies, c => c.StartsWith($"aronia_preview_s_{Slot}={token}; Path=/; HttpOnly; Secure; SameSite=None; Partitioned; Expires=", StringComparison.Ordinal));
        Assert.Contains(entered.Cookies, c => c.StartsWith($"aronia_preview_admin_s_{Slot}=https%3A%2F%2Fcms.example.org", StringComparison.Ordinal));

        foreach (var (reply, status) in new[]
        {
            (await EnterAsync(host, token, "/", headers: ("Origin", "https://evil.example.net")), HttpStatusCode.SeeOther),
            (await host.GetAsync("/__aronia/preview", HttpMethod.Post, new FormUrlEncodedContent([new("token", token)]), ("Sec-Fetch-Site", "cross-site")), HttpStatusCode.Forbidden),
            (await host.GetAsync("/__aronia/preview", HttpMethod.Post, new FormUrlEncodedContent([new("token", token)]), ("Origin", "https://evil.example.net")), HttpStatusCode.Forbidden),
            (await EnterAsync(host, "arp_no-such-token-here", "/"), HttpStatusCode.Unauthorized),
            (await EnterAsync(host, "nonsense", "/"), HttpStatusCode.BadRequest),
            (await host.GetAsync("/__aronia/preview", HttpMethod.Put), HttpStatusCode.MethodNotAllowed),
            (await EnterAsync(host, token, "/" + new string('a', 17 * 1024)), HttpStatusCode.RequestEntityTooLarge),
            (await host.GetAsync("/__aronia/preview", HttpMethod.Post, new UnsizedForm($"token={token}&path=/{new string('a', 17 * 1024)}")), HttpStatusCode.RequestEntityTooLarge),
            (await host.GetAsync("/__aronia/preview/stream"), HttpStatusCode.Unauthorized),
        })
        {
            Assert.Equal(status, reply.Status);
            Assert.Equal("private, no-store", reply.Header("Cache-Control"));
            Assert.True(status == HttpStatusCode.SeeOther || reply.Cookies.Length == 0);
        }
        // A redirect stays on the site, and JSON works as a form does.
        Assert.StartsWith("/?", (await EnterAsync(host, token, "//evil.example.net")).Header("Location"), StringComparison.Ordinal);
        Assert.Equal("/en", (await host.GetAsync("/__aronia/preview", HttpMethod.Post, new StringContent($$"""{"token":"{{token}}","path":"/en"}""", System.Text.Encoding.UTF8, "application/json"))).Header("Location"));
        foreach (var malformed in new[] { "{", """{"token":"\ud800"}""", """{"token":"a","token":"b"}""", """{"token":"a","\ud800":1}""" })
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await host.GetAsync("/__aronia/preview", HttpMethod.Post, new StringContent(malformed, System.Text.Encoding.UTF8, "application/json"))).Status);
        }

        foreach (var other in new[] { HttpMethod.Post, HttpMethod.Head, HttpMethod.Delete })
        {
            Assert.Empty((await host.GetAsync($"/__aronia/preview/exit?slot={Slot}", other, headers: Cookie(entered))).Cookies);
        }
        // Another site's link or redirect doesn't end anyone's preview.
        var elsewhere = await host.GetAsync($"/__aronia/preview/exit?path=/en/jam&slot={Slot}", headers: [Cookie(entered), ("Sec-Fetch-Site", "cross-site")]);
        Assert.Equal(HttpStatusCode.Forbidden, elsewhere.Status);
        Assert.Empty(elsewhere.Cookies);
        var exit = await host.GetAsync($"/__aronia/preview/exit?path=/en/jam&slot={Slot}", headers: [Cookie(entered), ("Sec-Fetch-Site", "same-origin")]);
        Assert.Equal((HttpStatusCode.SeeOther, "/en/jam"), (exit.Status, exit.Header("Location")));
        Assert.All(exit.Cookies, c => Assert.Contains("Max-Age=0", c, StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_admins_pane_shows_drafts_marked_for_editing_and_nothing_keeps_them()
    {
        await using var host = await StartAsync();
        await host.EditAsync("jam", new JsonObject { ["heading"] = "Drafted", ["intro"] = "Stir it." });
        var entered = await EnterAsync(host, await TokenAsync(host), "/en/jam");
        var page = await host.GetAsync(entered.Header("Location")!, headers: [Cookie(entered), ("Sec-Fetch-Dest", "iframe")]);

        Assert.Equal((HttpStatusCode.OK, "private, no-store"), (page.Status, page.Header("Cache-Control")));
        Assert.Null(page.Header("ETag"));
        Assert.Equal("frame-ancestors 'self' " + Admin, page.Header("Content-Security-Policy"));
        // Text in the body carries its address; the title, the description and a class name are plain.
        var h1 = Regex.Match(page.Text, "<h1 data-aronia=\"([^\"]+)\">(.*?)</h1>");
        Assert.Equal($"{Id("jam")}:en:heading", h1.Groups[1].Value);
        Assert.Equal($"{Id("jam")}:en:heading", Stega.Decode(WebUtility.HtmlDecode(h1.Groups[2].Value)));
        Assert.Contains("<title>Drafted</title>", page.Text, StringComparison.Ordinal);
        Assert.Contains("<article class=\"Drafted\">", page.Text, StringComparison.Ordinal);
        Assert.Contains("name=\"description\" content=\"Stir it.\"", page.Text, StringComparison.Ordinal);
        Assert.Contains("noindex", page.Text, StringComparison.Ordinal);
        Assert.Contains("\"headline\":\"Drafted\"", page.Text, StringComparison.Ordinal);
        Assert.Contains($"data-aronia=\"{Id("jam")}:en:seo.description\"", page.Text, StringComparison.Ordinal);
        Assert.Contains($"<aside data-aronia=\"{Id("jam")}:en:fact.text\">", page.Text, StringComparison.Ordinal);
        Assert.Contains($"<blockquote data-aronia=\"{Id("jam")}:en:body[k:q].text\">", page.Text, StringComparison.Ordinal);

        var session = JsonNode.Parse(WebUtility.HtmlDecode(Regex.Match(page.Text, "<aronia-preview data-session=\"([^\"]+)\">").Groups[1].Value))!;
        Assert.Equal(("preview", "main", Admin), ((string?)session["kind"], (string?)session["site"], (string?)session["adminOrigin"]));
        var script = await host.GetAsync(Regex.Match(page.Text, "<script type=\"module\" src=\"([^\"]+)\">").Groups[1].Value);
        Assert.Equal((HttpStatusCode.OK, "text/javascript; charset=utf-8", "public, max-age=31536000, immutable"), (script.Status, script.Header("Content-Type"), script.Header("Cache-Control")));
        Assert.Contains("aronia-preview", script.Text, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotModified, (await host.GetAsync("/__aronia/preview/overlay.js", headers: ("If-None-Match", script.Header("ETag")!))).Status);

        // Components by key, down through the ones that hold them; a shared one's fields are its own entry's, from its root. A listing's items are their own.
        var home = await host.GetAsync("/en?aronia_slot=" + Slot, headers: Cookie(entered));
        Assert.Contains($"<h2 data-aronia=\"{Id("home")}:en:sections[k:own].text\">", home.Text, StringComparison.Ordinal);
        Assert.Contains($"data-aronia=\"{Id("home")}:en:sections[k:cols].items[k:deep].text\"", home.Text, StringComparison.Ordinal);
        Assert.Contains($"<section id=\"lent\"><h2 data-aronia=\"{Id("shared")}:en:text\">", home.Text, StringComparison.Ordinal);
        Assert.Contains($"data-aronia=\"{Id("jam")}:en:heading\"", home.Text, StringComparison.Ordinal);

        // Everyone else has the published page, a tab beside the pane included.
        Assert.Contains("<h1>Jam</h1>", (await host.GetAsync("/en/jam")).Text, StringComparison.Ordinal);
        Assert.Contains("<h1>Jam</h1>", (await host.GetAsync("/en/jam", headers: [Cookie(entered), ("Sec-Fetch-Dest", "document")])).Text, StringComparison.Ordinal);
        // A path with nothing in the stack is the site's 404, still in preview.
        var missing = await host.GetAsync("/en/nothing?aronia_slot=" + Slot, headers: Cookie(entered));
        Assert.Equal((HttpStatusCode.NotFound, "private, no-store"), (missing.Status, missing.Header("Cache-Control")));
        Assert.Contains("<aronia-preview", missing.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_pages_endpoints_show_its_drafts_without_marks_and_a_fragment_keeps_its_addresses()
    {
        await using var host = await StartAsync();
        await host.EditAsync("jam", new JsonObject { ["heading"] = "Drafted" });
        var entered = await EnterAsync(host, await TokenAsync(host), "/en/jam");
        // What a script on the page in the pane fetches: the slot in its header.
        (string, string)[] pane = [Cookie(entered), ("aronia-preview-slot", Slot)];

        var json = await host.GetAsync("/en/jam/data.json", headers: pane);
        Assert.Equal((HttpStatusCode.OK, "private, no-store"), (json.Status, json.Header("Cache-Control")));
        Assert.Equal("Drafted", (string?)JsonNode.Parse(json.Text)!["heading"]);
        var feed = await host.GetAsync("/en/feed.xml", headers: pane);
        Assert.Contains("<title>Drafted</title>", feed.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(Stega.Delimiter.ToString(), feed.Text + json.Text, StringComparison.Ordinal);

        var fragment = await host.GetAsync("/en/more", headers: pane);
        Assert.Equal("private, no-store", fragment.Header("Cache-Control"));
        Assert.Contains($"<a href=\"/en/jam\" data-aronia=\"{Id("jam")}:en:heading\">Drafted</a>", fragment.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("<aronia-preview", fragment.Text, StringComparison.Ordinal);
        // Everyone else has the published ones.
        Assert.Equal("Jam", (string?)JsonNode.Parse((await host.GetAsync("/en/jam/data.json")).Text)!["heading"]);
    }

    [Fact]
    public async Task A_shared_components_view_addresses_its_own_entry_in_the_locale_its_document_was_read_in()
    {
        // A story with the English-only shared banner in a component field and in its rich text, in English and Norwegian.
        const string Shared = """
            "feature": { "type": "banner", "key": "feat", "ref": { "$key": "shared" } },
            "body": { "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [ { "type": "paragraph", "content": [ { "type": "text", "text": "Text" } ] },
              { "type": "component", "attrs": { "componentType": "banner", "key": "inline", "ref": { "$key": "shared" } } } ] }
            """;
        await using var host = await StartAsync();
        await host.SeedAsync(Page("story", "pickle", "home", "Pickle", Shared), Variant("home", "nb", "hjem", "Hjem"),
            $$"""{ "set": { "$key": "pickle" }, "locale": "nb", "fields": { "slug": "sylteagurk", "heading": "Sylteagurk", {{Shared}} } }""");
        var token = await TokenAsync(host);
        var banner = $"<section id=\"feat\"><h2 data-aronia=\"{Id("shared")}:en:text\">";
        var inline = $"<section id=\"inline\"><h2 data-aronia=\"{Id("shared")}:en:text\">";

        foreach (var (locale, path, story) in new[] { ("en", "/en/pickle", "en"), ("nb", "/nb/sylteagurk", "nb") })
        {
            var entered = await EnterAsync(host, token, path, locale: locale);
            var page = await host.GetAsync(entered.Header("Location")!, headers: [Cookie(entered), ("Sec-Fetch-Dest", "iframe")]);
            Assert.Equal(HttpStatusCode.OK, page.Status);
            Assert.Contains($"<h1 data-aronia=\"{Id("pickle")}:{story}:heading\">", page.Text, StringComparison.Ordinal);
            // Through ComponentItem and RichTextView: the shared entry's own address, in English, the locale its document was read in.
            Assert.Contains(banner, page.Text, StringComparison.Ordinal);
            Assert.Contains(inline, page.Text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_preview_in_a_tab_of_its_own_has_the_badge_without_marks()
    {
        await using var host = await StartAsync();
        await host.EditAsync("jam", new JsonObject { ["heading"] = "Drafted" });
        var token = await TokenAsync(host);
        foreach (var admin in new[] { null, "https://evil.example.net" })
        {
            var entered = await EnterAsync(host, token, "/en/jam", admin, slot: null);
            var page = await host.GetAsync("/en/jam", headers: [Cookie(entered), ("Sec-Fetch-Dest", "document")]);
            Assert.Contains(">Drafted</h1>", page.Text, StringComparison.Ordinal);
            Assert.Contains("&quot;adminOrigin&quot;:null", page.Text, StringComparison.Ordinal);
            Assert.Equal("frame-ancestors 'self'", page.Header("Content-Security-Policy"));
        }
        // A token that stopped working is the published site.
        host.Clock.Advance(TimeSpan.FromDays(400));
        Assert.Contains("<h1>Jam</h1>", (await host.GetAsync("/en/jam", headers: ("Cookie", "aronia_preview=" + token))).Text, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.GetAsync("/__aronia/preview/stream", headers: ("Cookie", "aronia_preview=" + token))).Status);
    }

    [Fact]
    public async Task No_cache_keeps_the_sitemap_or_robots_of_a_preview()
    {
        // Two sites on one host name: the preview's token names the one that is answered.
        await using var host = await StartAsync(site: null);
        foreach (var path in new[] { "/sitemap.xml", "/robots.txt" })
        {
            var published = await host.GetAsync("https://www.example.com" + path);
            Assert.Contains("s-maxage=3600", published.Header("Cache-Control"), StringComparison.Ordinal);
            foreach (var site in new[] { "main", "hosts" })
            {
                var entered = await EnterAsync(host, await TokenAsync(host, site), "/en/jam");
                var previewed = await host.GetAsync($"https://www.example.com{path}?aronia_slot={Slot}", headers: Cookie(entered));
                Assert.Equal((HttpStatusCode.OK, "private, no-store"), (previewed.Status, previewed.Header("Cache-Control")));
                if (path == "/robots.txt")
                {
                    Assert.Contains("Disallow: /", previewed.Text, StringComparison.Ordinal);
                }
                else
                {
                    Assert.Equal("noindex", previewed.Header("X-Robots-Tag"));
                }
            }
        }
    }

    [Fact]
    public async Task With_a_host_per_locale_the_pane_names_the_locale_on_one_origin()
    {
        await using var host = await StartAsync("hosts");
        var entered = await EnterAsync(host, await TokenAsync(host, "hosts"), "/plomme", locale: "nb", origin: "https://example.com");
        Assert.Equal($"/plomme?aronia_locale=nb&aronia_slot={Slot}", entered.Header("Location"));
        var page = await host.GetAsync("https://example.com" + entered.Header("Location"), headers: Cookie(entered));
        Assert.Contains("<html lang=\"nb\">", page.Text, StringComparison.Ordinal);
        Assert.Contains("<title>Plomme</title>", page.Text, StringComparison.Ordinal);
        // The site that the token isn't for is the published one.
        var other = await EnterAsync(host, await TokenAsync(host, "main"), "/plum", origin: "https://example.com");
        Assert.DoesNotContain("<aronia-preview", (await host.GetAsync("https://example.com" + other.Header("Location"), headers: Cookie(other))).Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_stream_tells_the_overlay_that_a_draft_changed()
    {
        await using var host = await StartAsync();
        var token = await TokenAsync(host);
        var cookie = $"aronia_preview_s_{Slot}={token}";
        // The page carries the cursor it was rendered at, so the stream tells the overlay that a draft was saved before it opened.
        async Task<string> RenderedAtAsync() => Cursor((await host.GetAsync("/en/jam?aronia_slot=" + Slot, headers: ("Cookie", cookie))).Text);
        var before = await RenderedAtAsync();
        Assert.False(await MissedAsync(host, "slot=" + Slot, cookie, before));
        await host.EditAsync("jam", new JsonObject { ["heading"] = "Drafted" });
        Assert.True(await MissedAsync(host, "slot=" + Slot, cookie, before));
        Assert.False(await MissedAsync(host, "slot=" + Slot, cookie, await RenderedAtAsync()));
    }

    [Fact]
    public async Task Hints_render_in_preview_from_the_page_document_and_not_published()
    {
        await using var host = await StartAsync();
        var token = await TokenAsync(host);

        // An empty story: its Intro, Body (rich text) and Hero (asset) hint in preview, in the page document's language.
        var entered = await EnterAsync(host, token, "/en/chutney");
        var page = await host.GetAsync(entered.Header("Location")!, headers: [Cookie(entered), ("Sec-Fetch-Dest", "iframe")]);
        Assert.Equal(HttpStatusCode.OK, page.Status);
        foreach (var (path, kind, label, text) in new[] { ("intro", "text", "Intro", "What the story is about"), ("body", "richText", "Body", "Write the story"), ("hero", "asset", "Hero", "Add a picture") })
        {
            var hint = Regex.Match(page.Text, $"<span class=\"aronia-hint\" data-aronia=\"{Id("chutney")}:en:{path}\" data-aronia-hint=\"\" data-kind=\"{kind}\" role=\"note\" aria-label=\"{label}: {text}\">{text}</span>");
            Assert.True(hint.Success, $"{path}: {page.Text[(page.Text.IndexOf("aronia-hint", StringComparison.Ordinal) is var at and >= 0 ? Math.Max(0, at - 80) : 0)..][..Math.Min(500, page.Text.Length)]}");
        }
        Assert.DoesNotContain("style=", page.Text.Substring(page.Text.IndexOf("aronia-hint", StringComparison.Ordinal) - 100, 400), StringComparison.Ordinal);

        // A draft shared banner with an empty text hints in its own entry and of the page's map through ComponentView.
        await host.EditAsync("shared", new JsonObject { ["text"] = "" });
        var home = await host.GetAsync("/en?aronia_slot=" + Slot, headers: [("Cookie", $"aronia_preview_s_{Slot}={token}; aronia_preview_admin_s_{Slot}={Uri.EscapeDataString(Admin)}"), ("Sec-Fetch-Dest", "iframe")]);
        Assert.Contains($"<span class=\"aronia-hint\" data-aronia=\"{Id("shared")}:en:text\" data-aronia-hint=\"\" data-kind=\"text\" role=\"note\" aria-label=\"Text: Say it in the banner\">Say it in the banner</span>", home.Text, StringComparison.Ordinal);

        // A draft rich text with an empty component hints at its place in the field through RichTextView.
        await host.EditAsync("jam", new JsonObject
        {
            ["body"] = new JsonObject
            {
                ["type"] = "doc", ["attrs"] = new JsonObject { ["schemaVersion"] = 1 },
                ["content"] = new JsonArray(new JsonObject
                {
                    ["type"] = "component",
                    ["attrs"] = new JsonObject { ["key"] = "q", ["componentType"] = "quote", ["fields"] = new JsonObject { ["text"] = "" } },
                }),
            },
        });
        var story = await host.GetAsync("/en/jam?aronia_slot=" + Slot, headers: [("Cookie", $"aronia_preview_s_{Slot}={token}"), ("Sec-Fetch-Dest", "iframe")]);
        Assert.Contains($"<span class=\"aronia-hint\" data-aronia=\"{Id("jam")}:en:body[k:q].text\" data-aronia-hint=\"\" data-kind=\"text\" role=\"note\" aria-label=\"Text: A quotation\">A quotation</span>", story.Text, StringComparison.Ordinal);

        // Published pages carry no hint markup at all, and a plain preview read without a token asks for none.
        var published = await host.GetAsync("/en/chutney");
        Assert.DoesNotContain("aronia-hint", published.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("data-aronia-hint", published.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_shared_banner_dropped_from_a_changeset_only_preview_is_not_hinted_as_an_empty_body()
    {
        await using var host = await StartAsync();
        var changeset = (string)(await host.SendAsync("changesets", new JsonObject { ["title"] = "Shared banner only" })).Json["id"]!;
        var token = (string)(await host.SendAsync("preview-tokens", new JsonObject
        {
            ["site"] = "main",
            ["changesets"] = new JsonArray(changeset),
        })).Json["secret"]!;
        var entered = await EnterAsync(host, token, "/en/chutney");
        var cookie = Cookie(entered);
        var body = $"<span class=\"aronia-hint\" data-aronia=\"{Id("chutney")}:en:body\"";
        var before = await host.GetAsync(entered.Header("Location")!, headers: [cookie, ("Sec-Fetch-Dest", "iframe")]);
        Assert.Contains(body, before.Text, StringComparison.Ordinal);

        // A shared banner only in the shared draft, and a changeset whose story body holds only it.
        var banner = (string)(await host.SendAsync("entries", new JsonObject
        {
            ["type"] = "banner",
            ["locale"] = "en",
            ["fields"] = new JsonObject { ["text"] = "Shared banner" },
        })).Json["entry"]!["id"]!;
        var patched = await host.SendAsync($"entries/{Id("chutney")}", new JsonObject
        {
            ["changeset"] = changeset,
            ["locale"] = "en",
            ["set"] = new JsonObject
            {
                ["body"] = new JsonObject
                {
                    ["type"] = "doc",
                    ["attrs"] = new JsonObject { ["schemaVersion"] = 1 },
                    ["content"] = new JsonArray(new JsonObject
                    {
                        ["type"] = "component",
                        ["attrs"] = new JsonObject { ["key"] = "b", ["componentType"] = "banner", ["ref"] = banner },
                    }),
                },
            },
        }, HttpMethod.Patch);
        Assert.Equal(HttpStatusCode.OK, patched.Status);

        // The preview has the changeset only, not the shared draft, so the shared banner is not live and is dropped.
        // The body had a value, so its placeholder is not shown as if the field were empty.
        var after = await host.GetAsync(entered.Header("Location")!, headers: [cookie, ("Sec-Fetch-Dest", "iframe")]);
        Assert.Equal(HttpStatusCode.OK, after.Status);
        Assert.DoesNotContain(body, after.Text, StringComparison.Ordinal);
    }

    /// <summary>The cursor the page's overlay is given.</summary>
    internal static string Cursor(string html) =>
        (string)JsonNode.Parse(WebUtility.HtmlDecode(Regex.Match(html, "<aronia-preview data-session=\"([^\"]+)\">").Groups[1].Value))!["cursor"]!;

    /// <summary>Whether the preview stream says, as it starts, that something changed since a page's cursor.</summary>
    internal static async Task<bool> MissedAsync(AroniaTestHost host, string query, string cookie, string cursor)
    {
        using var client = new HttpClient(host.CreateHandler());
        return await MissedAsync(client, $"https://www.example.com/__aronia/preview/stream?{query}&since={Uri.EscapeDataString(cursor)}", cookie);
    }

    internal static async Task<bool> MissedAsync(HttpClient client, string url, string cookie)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("Cookie", cookie);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
        Assert.Equal((HttpStatusCode.OK, "text/event-stream"), (response.StatusCode, response.Content.Headers.ContentType?.MediaType));
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(TestContext.Current.CancellationToken));
        while (await reader.ReadLineAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken) is { } line)
        {
            if (line.StartsWith("data: ", StringComparison.Ordinal))
            {
                return (bool)JsonNode.Parse(line["data: ".Length..])!["changed"]!;
            }
        }
        throw new InvalidOperationException("The stream ended.");
    }
}
