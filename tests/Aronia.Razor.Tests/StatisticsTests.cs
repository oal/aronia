using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Statistics;
using Aronia.Testing;
using static Aronia.Razor.Tests.SiteHost;

namespace Aronia.Razor.Tests;

/// <summary>The site's side of the statistics (docs/spec/10-platform.md#statistics): what a page has for the browser, what the browser posts, and bots' requests.</summary>
public sealed class StatisticsTests
{
    public const string Gpt = "Mozilla/5.0 AppleWebKit/537.36 (KHTML, like Gecko; compatible; GPTBot/1.3; +https://openai.com/gptbot)";
    public const string Browser = "Mozilla/5.0 (X11; Linux x86_64; rv:140.0) Gecko/20100101 Firefox/140.0";
    private const string Collect = "/__aronia/collect";
    private static readonly (string, string) Same = ("Sec-Fetch-Site", "same-origin");

    private sealed class Counted : IStatisticsCollector
    {
        public ConcurrentQueue<StatisticsEvent> Events { get; } = new();

        public void Add(StatisticsEvent e) => Events.Enqueue(e);

        /// <summary>What was counted since the last time.</summary>
        public List<StatisticsEvent> Take()
        {
            var taken = Events.ToList();
            Events.Clear();
            return taken;
        }
    }

    private static Task<AroniaTestHost> StartAsync(Counted counted, Dictionary<string, string?>? extra = null) =>
        SiteHost.StartAsync(configuration: new(Public.Concat(extra ?? [])), more: cms => cms.Services.AddSingleton<IStatisticsCollector>(counted)).SeededAsync();

    public static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    public static StringContent View(Guid entry) => Json(ViewOf(entry));

    private static string ViewOf(Guid entry) => $$"""{"type":"view","entry":"{{entry}}","locale":"en","entrance":true,"referrer":"www.example.org","source":null}""";

    private static Task<Reply> PostAsync(AroniaTestHost host, HttpContent? content, params (string, string)[] headers) =>
        host.GetAsync(Collect, HttpMethod.Post, content, [("User-Agent", Browser), .. headers]);

    [Fact]
    public async Task What_a_browser_counts_is_taken_from_the_sites_own_pages_only()
    {
        var counted = new Counted();
        await using var host = await StartAsync(counted);
        var view = ViewOf(Id("jam"));

        foreach (var (what, reply, status) in new (string, Task<Reply>, int)[]
        {
            ("same origin", PostAsync(host, Json(view), Same), 204),
            ("no Sec-Fetch-Site, its own Origin", PostAsync(host, Json(view), ("Origin", "https://www.example.com")), 204),
            ("another origin", PostAsync(host, Json(view), ("Origin", "https://evil.example.net")), 403),
            ("another port", PostAsync(host, Json(view), ("Origin", "https://www.example.com:8443")), 403),
            ("a malformed origin", PostAsync(host, Json(view), ("Origin", "\\\\\u202E")), 403),
            ("an origin with a malformed host", PostAsync(host, Json(view), ("Origin", "https://\u200E\u200E\u200E\u2066/")), 403),
            ("an opaque origin", PostAsync(host, Json(view), ("Origin", "null")), 403),
            ("neither", PostAsync(host, Json(view)), 403),
            ("another site, whatever its Origin", PostAsync(host, Json(view), ("Sec-Fetch-Site", "same-site"), ("Origin", "https://www.example.com")), 403),
            ("not JSON by its type", PostAsync(host, new StringContent(view, Encoding.UTF8, "text/plain"), Same), 415),
            ("no body", PostAsync(host, null, Same), 415),
            ("not JSON", PostAsync(host, Json("{"), Same), 400),
            ("a type only a server sends", PostAsync(host, Json("""{"type":"fetch","path":"/a","userAgent":"GPTBot"}"""), Same), 400),
            ("an unknown field", PostAsync(host, Json(view.Replace("\"type\"", "\"site\":\"docs\",\"type\"", StringComparison.Ordinal)), Same), 400),
            ("a missing field", PostAsync(host, Json(view.Replace(",\"source\":null", "", StringComparison.Ordinal)), Same), 400),
            ("a property twice", PostAsync(host, Json(view.Replace("\"entrance\"", "\"locale\":\"nb\",\"entrance\"", StringComparison.Ordinal)), Same), 400),
            ("half a surrogate pair", PostAsync(host, Json("""{"type":"missing","path":"/\ud800"}"""), Same), 400),
            ("a body over 4096 bytes", PostAsync(host, Json(view + new string(' ', 4097 - view.Length)), Same), 413),
            ("a body of 4096 bytes", PostAsync(host, Json(view + new string(' ', 4096 - view.Length)), Same), 204),
            ("GET", host.GetAsync(Collect, headers: Same), 405),
            ("another method", host.GetAsync(Collect, HttpMethod.Put, Json(view), Same), 405),
        })
        {
            var answered = await reply;
            Assert.Equal((what, status, "", "no-store"), (what, (int)answered.Status, answered.Text, answered.Header("Cache-Control")));
            Assert.Null(answered.Header("Access-Control-Allow-Origin"));
            Assert.Equal(status == 405 ? "POST" : null, answered.Header("Allow"));
        }
        // The site and the host are the request's.
        Assert.Equal(Enumerable.Repeat(new StatisticsEvent
        {
            Type = StatisticsEventType.View, Site = "main", Host = "www.example.com", Entry = Id("jam"), Locale = "en", Entrance = true, Referrer = "www.example.org",
        }, 3), counted.Take());

        // Dropped, and the browser never learns: an automated browser's, and one in a preview.
        Assert.Equal(HttpStatusCode.NoContent, (await host.GetAsync(Collect, HttpMethod.Post, Json(view), Same, ("User-Agent", Gpt))).Status);
        Assert.Empty(counted.Take());
        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(host, Json(view), Same, await PreviewAsync(host))).Status);
        Assert.Empty(counted.Take());
    }

    [Fact]
    public async Task Too_many_counts_from_a_network_are_refused_without_a_word()
    {
        var counted = new Counted();
        await using var host = await StartAsync(counted, new() { ["Aronia:RateLimits:Enabled"] = "true", ["Aronia:RateLimits:Statistics:PerNetwork"] = "3" });
        host.RemoteAddress = IPAddress.Parse("203.0.113.7");
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(host, View(Id("jam")), Same)).Status);
        }
        var refused = await PostAsync(host, View(Id("jam")), Same);
        Assert.Equal((HttpStatusCode.TooManyRequests, "", "no-store"), (refused.Status, refused.Text, refused.Header("Cache-Control")));
        Assert.Equal(3, counted.Take().Count);
        // Pages have a limit of their own.
        Assert.Equal(HttpStatusCode.OK, (await host.GetAsync("/en/jam")).Status);
    }

    [Fact]
    public async Task A_page_names_what_the_browser_counts()
    {
        await using var host = await StartAsync(new Counted());
        var page = await host.GetAsync("/en/jam");
        Assert.Contains($"<aronia-statistics entry=\"{Id("jam")}\" locale=\"en\"></aronia-statistics>", page.Text, StringComparison.Ordinal);
        var script = Regex.Match(page.Text, "<script type=\"module\" src=\"(/__aronia/statistics\\.js\\?v=[0-9a-f]{16})\" fetchpriority=\"low\"></script>").Groups[1].Value;
        foreach (var path in new[] { "/en/nothing", "/en?nothing" })
        {
            Assert.Contains("<aronia-statistics missing></aronia-statistics>", (await host.GetAsync(path)).Text, StringComparison.Ordinal);
        }
        // A page of the app's own isn't an entry; what it searched for is counted around its results.
        var search = (await host.GetAsync("/en/search?q=jam%20%22x%22")).Text;
        Assert.DoesNotContain("<aronia-statistics", search, StringComparison.Ordinal);
        Assert.Matches("<aronia-search term=\"jam &quot;x&quot;\" locale=\"en\" results=\"3\"><h1>Results for", search);
        Assert.Contains(script, search, StringComparison.Ordinal);
        Assert.DoesNotContain("aronia-search", (await host.GetAsync("/en/search?q=%20")).Text, StringComparison.Ordinal);
        // Nor is another page at an entry's address.
        Assert.DoesNotContain("aronia-statistics", (await host.GetAsync("/en/jam/print")).Text, StringComparison.Ordinal);
        var preview = await PreviewAsync(host);
        foreach (var path in new[] { "/en/jam", "/en/nothing", "/en/search?q=jam" })
        {
            Assert.DoesNotMatch("aronia-statistics|aronia-search|statistics\\.js", (await host.GetAsync(path, headers: preview)).Text);
        }

        var served = await host.GetAsync(script);
        Assert.Equal((HttpStatusCode.OK, "text/javascript; charset=utf-8", "public, max-age=31536000, immutable", "nosniff"),
            (served.Status, served.Header("Content-Type"), served.Header("Cache-Control"), served.Header("X-Content-Type-Options")));
        Assert.Contains(Collect, served.Text, StringComparison.Ordinal);
        Assert.Contains("aronia-search", served.Text, StringComparison.Ordinal);
        Assert.Equal("no-cache", (await host.GetAsync("/__aronia/statistics.js?v=older")).Header("Cache-Control"));
        Assert.Equal(HttpStatusCode.NotModified, (await host.GetAsync("/__aronia/statistics.js", headers: ("If-None-Match", served.Header("ETag")!))).Status);
        // Compressed for those who accept Brotli.
        var compressed = await host.GetAsync(script, headers: ("Accept-Encoding", "gzip, br"));
        Assert.Equal(("br", "Accept-Encoding", served.Header("Cache-Control")), (compressed.Header("Content-Encoding"), compressed.Header("Vary"), compressed.Header("Cache-Control")));
        Assert.Equal((null, "Accept-Encoding"), (served.Header("Content-Encoding"), served.Header("Vary")));
        Assert.NotEqual(served.Header("ETag"), compressed.Header("ETag"));
        using var text = new StreamReader(new BrotliStream(await compressed.Response.Content.ReadAsStreamAsync(TestContext.Current.CancellationToken), CompressionMode.Decompress));
        Assert.Equal(served.Text, await text.ReadToEndAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_host_that_counts_nothing_has_none_of_it()
    {
        await using var host = await SiteHost.StartAsync().SeededAsync();
        foreach (var path in new[] { "/en/jam", "/en/nothing", "/en/search?q=jam" })
        {
            Assert.DoesNotMatch("aronia-statistics|aronia-search|statistics\\.js", (await host.GetAsync(path)).Text);
        }
        Assert.Equal(HttpStatusCode.NotFound, (await host.GetAsync("/__aronia/statistics.js")).Status);
        Assert.Contains((await PostAsync(host, View(Id("jam")), Same)).Status, new[] { HttpStatusCode.NotFound, HttpStatusCode.MethodNotAllowed });
    }

    [Fact]
    public async Task A_bots_request_for_a_page_is_a_fetch_and_nothing_else_is()
    {
        var counted = new Counted();
        await using var host = await StartAsync(counted);
        async Task<List<StatisticsEvent>> AsAsync(string path, string userAgent = Gpt, HttpMethod? method = null, params (string, string)[] headers)
        {
            await host.GetAsync(path, method, null, [("User-Agent", userAgent), .. headers]);
            return counted.Take();
        }
        var fetch = new StatisticsEvent { Type = StatisticsEventType.Fetch, Site = "main", Host = "www.example.com", UserAgent = Gpt };
        Assert.Equal([fetch with { Entry = Id("jam"), Locale = "en" }], await AsAsync("/en/jam?utm_source=x"));
        // Also when the bot has the page already.
        Assert.Equal([fetch with { Entry = Id("jam"), Locale = "en" }], await AsAsync("/en/jam", headers: ("If-None-Match", "*")));
        Assert.Equal([fetch with { Path = "/en/nothing" }], await AsAsync("/en/nothing?q=secret"));
        // Missing by the template, at an entry's own address.
        Assert.Equal([fetch with { Path = "/en" }], await AsAsync("/en?nothing"));

        Assert.Empty(await AsAsync("/en/jam", Browser));
        Assert.Empty(await AsAsync("/en/nothing", Browser));
        Assert.Empty(await AsAsync("/en/jam", method: HttpMethod.Head));
        Assert.Empty(await AsAsync("/en/jam", headers: ("Sec-Purpose", "prefetch;prerender")));
        Assert.Empty(await AsAsync("/en/jam", headers: ("Purpose", "prefetch")));
        Assert.Empty(await AsAsync("/en/jam/data.json"));
        Assert.Empty(await AsAsync("/en/jam/print"));
        Assert.Empty(await AsAsync("/en/search?q=jam"));
        Assert.Empty(await AsAsync("/sitemap.xml"));
        Assert.Empty(await AsAsync("https://old.example.com/en/jam"));
        Assert.Empty(await AsAsync("/en/jam", headers: await PreviewAsync(host)));
        await host.SqlAsync($"UPDATE aronia.published_documents SET visibility = 'members' WHERE entry_id = '{Id("relish")}'");
        Assert.Empty(await AsAsync("/en/relish"));
    }

    /// <summary>The Cookie header of a browser that sees the site's shared draft.</summary>
    private static async Task<(string, string)> PreviewAsync(AroniaTestHost host)
    {
        var token = (string)(await host.SendAsync("preview-tokens", new JsonObject { ["site"] = "main", ["shared"] = true })).Json["secret"]!;
        var entered = await host.GetAsync("/__aronia/preview", HttpMethod.Post, new FormUrlEncodedContent([new("token", token), new("path", "/en/jam")]), Same);
        return ("Cookie", string.Join("; ", entered.Cookies.Select(c => c.Split(';')[0]).Where(c => !c.EndsWith('='))));
    }
}
