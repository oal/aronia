using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.StaticAssets;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Aronia.AspNetCore;
using Aronia.Hosting;
using Aronia.Forms.Razor;
using Aronia.Media.NetVips;
using Aronia.Razor.Tests.Site;
using Aronia.TestStorage;
using Aronia.Testing;

namespace Aronia.Razor.Tests;

/// <summary>A host that renders the test site, its content, and a browser's requests to it.</summary>
internal static class SiteHost
{
    private static readonly Guid Ns = Guid.Parse("5b0c1f0e-8a3d-4e0b-9a55-6f0e4d3c2b1c");

    public static Guid Id(string key) => Aronia.Plans.DeterministicId.Create(Ns, key);

    /// <summary>The origins both sites have, and that search engines may index them.</summary>
    public static Dictionary<string, string?> Public => new()
    {
        ["Aronia:Sites:main:Origin"] = "https://www.example.com",
        ["Aronia:Sites:main:Aliases:0"] = "old.example.com",
        ["Aronia:Sites:main:Indexable"] = "true",
        ["Aronia:Sites:hosts:Locales:en:Origin"] = "https://example.com",
        ["Aronia:Sites:hosts:Locales:nb:Origin"] = "https://example.no",
        ["Aronia:Sites:hosts:Indexable"] = "true",
    };

    /// <summary>The app's own endpoints, which the site's pages come after.</summary>
    private sealed class OwnEndpoints : IAroniaEndpoints
    {
        public void Map(IEndpointRouteBuilder endpoints)
        {
            endpoints.MapGet("/en/search", (string? q) => new SitePageResult<SearchPage>(new { Query = q }));
            // Pages of the app's own that say themselves how they are cached.
            endpoints.MapGet("/en/search/cached", (HttpContext context, string cache, int? status) =>
            {
                context.Response.Headers.CacheControl = cache;
                return new SitePageResult<SearchPage>(statusCode: status ?? StatusCodes.Status200OK);
            });
            endpoints.MapGet("/en/search/fragment", (HttpContext context, string cache) =>
            {
                context.Response.Headers.CacheControl = cache;
                return new SiteFragmentResult<StoryList>();
            });
            endpoints.MapGet("/own/{**rest}", () => "the app's own");
            endpoints.MapPost("/en/relish", () => "posted");
            // Page endpoints (docs/spec/07-frontend.md#page-endpoints).
            endpoints.MapPageEndpoint<Home>("feed.xml", async (SitePage<Home> home) =>
            {
                var stories = await home.Site.Query<Story>().OrderBy(s => s.Rank).ToListAsync();
                var feed = new XElement("rss", new XAttribute("version", "2.0"), new XElement("channel",
                    new XElement("title", home.Entry.Heading),
                    new XElement("link", home.Request.AbsoluteUrl(home.Request.UrlOf(home.Resolved.Page))),
                    stories.Select(s => new XElement("item", new XElement("title", s.Entry.Heading), new XElement("link", home.Request.AbsoluteUrl(home.Request.UrlOf(s)))))));
                return Results.Text(feed.ToString(SaveOptions.DisableFormatting), "application/rss+xml; charset=utf-8");
            });
            endpoints.MapPageEndpoint<Home>("more", (string? after) => new SiteFragmentResult<StoryList>(new { After = after }));
            endpoints.MapPageEndpoint<Home>("jam", () => "hidden by the page");
            endpoints.MapPageEndpoint<Story>("data.json", (SitePage<Story> story) => new { heading = story.Entry.Heading, intro = story.Entry.Intro, url = story.Request.CanonicalUrl, name = story.Name });
            endpoints.MapPageEndpoint<Story>("print", () => new SitePageResult<PrintPage>());
            endpoints.MapPageEndpoint<Home>("cached", (HttpContext context, string cache) =>
            {
                context.Response.Headers.CacheControl = cache;
                return new SiteFragmentResult<StoryList>();
            });
            endpoints.MapPageEndpoint<Story>("none", () => Results.NotFound());
            endpoints.MapPageEndpoint<IPlain>("data.json", (SitePage<IPlain> plain) => new { plain = plain.Entry.Heading });
            endpoints.MapPost("/send/{number:int}", (int number) => number);
            endpoints.MapPut("/send/{number:int}", (int number) => number);
            // A file as MapStaticAssets maps it, by its fingerprinted name and compressed beside it.
            endpoints.MapGet("/site.abc123.css", () => "").WithMetadata(new StaticAssetDescriptor
            {
                Route = "site.abc123.css", AssetPath = "site.css", Properties = [new StaticAssetProperty("fingerprint", "abc123"), new StaticAssetProperty("label", "site.css")],
            });
            endpoints.MapGet("/site.css.br", () => "").WithMetadata(new StaticAssetDescriptor
            {
                Route = "site.abc123.css", AssetPath = "site.css.br", Selectors = [new StaticAssetSelector("Content-Encoding", "br", "1.0")], Properties = [new StaticAssetProperty("label", "site.css")],
            });
        }
    }

    public static Task<AroniaTestHost> StartAsync(Action<RazorSiteOptions>? configure = null, Dictionary<string, string?>? configuration = null, string? site = "main", Action<AroniaBuilder>? more = null, bool listen = false)
    {
        var blobs = Path.Combine(Path.GetTempPath(), "aronia-razor-tests");
        return AroniaTestHost.StartAsync<SiteModel>(cms =>
        {
            cms.AddSite<MainSite>().AddSite<HostsSite>().UseFileSystemBlobs(blobs).UseNetVips().AddRazorForms().AddRazorSite<App>(o =>
            {
                o.Site = site;
                configure?.Invoke(o);
            });
            cms.Services.AddSingleton<IAroniaEndpoints, OwnEndpoints>();
            more?.Invoke(cms);
        }, configuration: configuration ?? Public, listen: listen);
    }

    public static async Task SeedAsync(this AroniaTestHost host, params string[] steps)
    {
        var plan = JsonNode.Parse($$"""{ "version": 1, "namespace": "{{Ns}}", "changeset": { "title": "Seed" }, "publish": true, "steps": [ {{string.Join(",\n", steps)}} ] }""")!;
        var reply = await host.SendAsync("plans/apply", new JsonObject { ["plan"] = plan });
        Assert.True(reply.Status == HttpStatusCode.OK, reply.Text);
    }

    /// <summary>The usual content: a front page with two people's stories under it.</summary>
    public static async Task<AroniaTestHost> SeededAsync(this Task<AroniaTestHost> starting, params string[] more)
    {
        var host = await starting;
        await host.SeedAsync([
            """{ "create": "person", "key": "nora", "fields": { "name": "Nora" } }""",
            """{ "create": "person", "key": "kari", "fields": { "name": "Kari Ås", "editor": { "$key": "nora" } } }""",
            """{ "create": "banner", "key": "shared", "fields": { "text": "Lent" } }""",
            Page("home", "home", null, "Hjem på Ås 🫙", """
                "sections": [
                  { "type": "banner", "key": "own", "fields": { "text": "Own" } }, { "type": "banner", "key": "lent", "ref": { "$key": "shared" } },
                  { "type": "aside", "key": "none", "fields": { "text": "Unseen" } },
                  { "type": "columns", "key": "cols", "fields": { "items": [ { "type": "quote", "key": "deep", "fields": { "text": "Deep", "by": { "$key": "nora" } } } ] } } ]
                """),
            Page("story", "jam", "home", "Jam", """
                "intro": "Boil it.", "rank": 1, "author": { "$key": "kari" }, "more": { "kind": "internal", "ref": { "$key": "chutney" } }, "fact": { "type": "fact", "key": "f", "fields": { "text": "Sweet" } },
                "body": { "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [ { "type": "paragraph", "content": [ { "type": "text", "text": "Text" } ] },
                  { "type": "component", "attrs": { "componentType": "quote", "key": "q", "fields": { "text": "Inside", "by": { "$key": "nora" } } } } ] }
                """),
            Page("story", "chutney", "home", "Chutney", "\"rank\": 2"),
            Page("story", "relish", "home", "Relish", "\"rank\": 3"),
            .. more]);
        return host;
    }

    public static string Page(string type, string key, string? parent, string heading, string? fields = null, string site = "main", string locale = "en") =>
        $$"""{ "create": "{{type}}", "key": "{{key}}", "site": "{{site}}", {{(parent is null ? "" : $$"""
            "parent": { "$key": "{{parent}}" },
            """)}} "locale": "{{locale}}", "fields": { "slug": "{{key}}", "heading": {{JsonValue.Create(heading).ToJsonString()}}{{(fields is null ? "" : ", " + fields)}} } }""";

    /// <summary>A variant of a page in another locale.</summary>
    public static string Variant(string key, string locale, string slug, string heading) =>
        $$"""{ "set": { "$key": "{{key}}" }, "locale": "{{locale}}", "fields": { "slug": "{{slug}}", "heading": "{{heading}}" } }""";

    public sealed record Reply(HttpStatusCode Status, string Text, HttpResponseMessage Response)
    {
        public JsonNode Json => JsonNode.Parse(Text)!;

        public string? Header(string name) =>
            Response.Headers.NonValidated.TryGetValues(name, out var values) || Response.Content.Headers.NonValidated.TryGetValues(name, out values) ? string.Join(", ", values) : null;

        public string[] Cookies => Response.Headers.TryGetValues("Set-Cookie", out var values) ? [.. values] : [];

        public string[] Tags => Header("Cache-Tag")?.Split(',') ?? [];
    }

    /// <summary>A call to the Authoring API as the local developer.</summary>
    public static async Task<Reply> SendAsync(this AroniaTestHost host, string path, JsonNode body, HttpMethod? method = null)
    {
        using var request = new HttpRequestMessage(method ?? HttpMethod.Post, path) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
        var response = await host.Authoring.SendAsync(request, TestContext.Current.CancellationToken);
        return new Reply(response.StatusCode, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), response);
    }

    /// <summary>Writes fields into an entry's shared draft in English.</summary>
    public static async Task EditAsync(this AroniaTestHost host, string key, JsonObject set)
    {
        var reply = await host.SendAsync($"entries/{Id(key)}", new JsonObject { ["set"] = set, ["locale"] = "en" }, HttpMethod.Patch);
        Assert.True(reply.Status == HttpStatusCode.OK, reply.Text);
    }

    /// <summary>A request for a page, as a browser makes it.</summary>
    public static async Task<Reply> GetAsync(this AroniaTestHost host, string url, HttpMethod? method = null, HttpContent? content = null, params (string Name, string Value)[] headers)
    {
        using var client = new HttpClient(host.CreateHandler());
        using var request = new HttpRequestMessage(method ?? HttpMethod.Get, url.StartsWith('/') ? "https://www.example.com" + url : url) { Content = content };
        foreach (var (name, value) in headers)
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }
        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        return new Reply(response.StatusCode, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), response);
    }

    /// <summary>Uploads a picture and makes it a story's hero.</summary>
    public static async Task PictureAsync(this AroniaTestHost host, string key)
    {
        using var pixels = NetVips.Image.Black(1200, 800, 3);
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(pixels.Cast(NetVips.Enums.BandFormat.Uchar).JpegsaveBuffer());
        file.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
        form.Add(file, "file", "Jam jar.jpg");
        var uploaded = await host.Authoring.PostAsync(new Uri("uploads", UriKind.Relative), form, TestContext.Current.CancellationToken);
        var sha = (string)JsonNode.Parse(await uploaded.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))!["blob"]!["sha256"]!;
        await host.SeedAsync($$"""{ "create": "image", "key": "jar", "locale": "en", "fields": { "blob": { "sha256": "{{sha}}", "focalPoint": { "x": 0.25, "y": 0.75 } }, "alt": "A \"jar\"" } }""",
            $$"""{ "set": { "$key": "{{key}}" }, "locale": "en", "fields": { "hero": { "$key": "jar" } } }""");
    }

    public static async Task SqlAsync(this AroniaTestHost host, string sql)
    {
        await using var connection = await TestDb.OpenAsync(host);
        await using var command = connection.Command(sql);
        // -1 for a statement that isn't about rows (0 on SQLite).
        Assert.True(await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken) != 0 || (connection.IsSqlite && sql.StartsWith("ALTER", StringComparison.Ordinal)), "The statement changed nothing.");
    }
}
