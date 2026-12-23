using System.Text.Json.Nodes;
using System.Net;

namespace Aronia.IntegrationTests;

/// <summary>
/// <c>GET /resolve?url=</c>: the site picked by the URL's host (Aronia:Sites:{site}:Origin and :Aliases), then resolved like
/// a path on the origin, or redirected to the origin from an alias.
/// </summary>
public sealed class ResolveUrlTests
{
    private static Task<Aronia.Testing.AroniaTestHost> StartAsync() => Hosts.StartAsync(new Dictionary<string, string?>
    {
        ["Aronia:Sites:main:Origin"] = "https://www.example.com",
        ["Aronia:Sites:main:Aliases:0"] = "example.com",
        ["Aronia:Sites:main:Aliases:1"] = "www.example.org:8443",
        ["Aronia:Sites:docs:Origin"] = "http://localhost:3000",
        ["Aronia:Sites:docs:Aliases:0"] = "docs.example.org",
    });

    private static string Url(string url) => "resolve?url=" + Uri.EscapeDataString(url);

    [Fact]
    public async Task Operation_input_names_an_entry_by_its_path_or_url()
    {
        await using var host = await StartAsync();
        var home = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        var about = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("about", "About", site: "main", parent: home));
        var (_, docsRoot) = await Entries.DocsRootAsync(host);

        // In the route (its slashes escaped), in the body, and as a full URL on a site's origin or one of its aliases.
        Assert.Equal(about, (string?)(await host.Authoring.GetJson("entries/" + Uri.EscapeDataString("/about"))).Expect(HttpStatusCode.OK).Json["id"]);
        Assert.Equal(docsRoot, (string?)(await host.Authoring.GetJson("entries/" + Uri.EscapeDataString("https://docs.example.org/en"))).Expect(HttpStatusCode.OK).Json["id"]);
        Assert.Equal(docsRoot, (string?)(await host.Authoring.GetJson("entries/" + Uri.EscapeDataString("docs:/en"))).Expect(HttpStatusCode.OK).Json["id"]);
        (await host.Authoring.GetJson("entries/" + Uri.EscapeDataString("shop:/en"))).Problem(HttpStatusCode.BadRequest, "usage", "badRef");
        var moved = (await host.Authoring.PostConfirmed("entries/" + Uri.EscapeDataString("https://www.example.com/about") + "/move", new JsonObject { ["parent"] = "/" }))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Equal(about, (string?)moved["entry"]!["id"]);
        var related = (await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "landingPage", ["site"] = "main", ["parent"] = "/",
            ["fields"] = new JsonObject { ["slug"] = "contact", ["heading"] = "Contact", ["publishedOn"] = "2027-03-01" },
        })).Expect(HttpStatusCode.Created).Json;
        Assert.Equal(home, (string?)related["entry"]!["sys"]!["parent"]);

        // A path no page is published at, and a host no site answers on.
        (await host.Authoring.GetJson("entries/" + Uri.EscapeDataString("/nothing-here"))).Problem(HttpStatusCode.NotFound, "not_found", "route");
        (await host.Authoring.GetJson("entries/" + Uri.EscapeDataString("https://elsewhere.example.net/about"))).Problem(HttpStatusCode.BadRequest, "usage", "badRef");
    }

    [Fact]
    public async Task A_url_on_the_origin_resolves_like_the_path_and_one_on_an_alias_redirects_to_the_origin()
    {
        await using var host = await StartAsync();
        var home = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        var (_, docsRoot) = await Entries.DocsRootAsync(host);

        var byPath = (await host.Query.GetJson("sites/main/resolve?path=/")).Expect(HttpStatusCode.OK);
        var byUrl = (await host.Query.GetJson(Url("https://www.example.com/?utm_source=mail#top"))).Expect(HttpStatusCode.OK);
        Assert.Equal(home, (string?)byUrl.Json["entry"]!["id"]);
        Assert.Equal("main", (string?)byUrl.Json["route"]!["site"]);
        Assert.Equal(byPath.Json.ToJsonString(), byUrl.Json.ToJsonString());
        Assert.Equal(byPath.Header("ETag"), byUrl.Header("ETag"));
        Assert.Equal($"e:{home}", byUrl.Header("Cache-Tag"));
        Assert.Equal(byPath.Header("Cache-Control"), byUrl.Header("Cache-Control"));
        // An origin without a port matches its host on any port and in any case; the scheme doesn't matter.
        Assert.Equal(home, (string?)(await host.Query.GetJson(Url("http://WWW.example.com:8080/"))).Expect(HttpStatusCode.OK).Json["entry"]!["id"]);

        // The locale prefix and misses behave as the path does; an origin with a port matches that port only.
        var docs = (await host.Query.GetJson(Url("http://localhost:3000/en"))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(docsRoot, (string?)docs["entry"]!["id"]);
        Assert.Equal("en", (string?)docs["entry"]!["locale"]);
        var missByPath = (await host.Query.GetJson("sites/docs/resolve?path=/en/nothing-here")).Problem(HttpStatusCode.NotFound, "not_found", "route");
        var missByUrl = (await host.Query.GetJson(Url("http://localhost:3000/en/nothing-here"))).Problem(HttpStatusCode.NotFound, "not_found", "route");
        Assert.Equal((string?)missByPath["detail"], (string?)missByUrl["detail"]);
        (await host.Query.GetJson(Url("http://localhost:4000/en"))).Problem(HttpStatusCode.NotFound, "not_found", "host");

        // An alias redirects to the same path and query on the origin, whether anything is published there or not.
        var alias = (await host.Query.GetJson(Url("http://Example.com/en/news?page=2&q=a%20b#top"))).Expect(HttpStatusCode.OK);
        Assert.Equal("redirect", (string?)alias.Json["kind"]);
        Assert.Equal("https://www.example.com/en/news?page=2&q=a%20b", (string?)alias.Json["location"]);
        Assert.Equal(308, (int)alias.Json["status"]!);
        Assert.NotNull(alias.Header("ETag"));
        Assert.StartsWith("public", alias.Header("Cache-Control"));
        Assert.Equal("https://www.example.com/", (string?)(await host.Query.GetJson(Url("https://www.example.org:8443"))).Expect(HttpStatusCode.OK).Json["location"]);
        Assert.Equal("http://localhost:3000/en", (string?)(await host.Query.GetJson(Url("https://docs.example.org/en"))).Expect(HttpStatusCode.OK).Json["location"]);
        // An alias with a port matches that port only.
        (await host.Query.GetJson(Url("https://www.example.org/"))).Problem(HttpStatusCode.NotFound, "not_found", "host");

        // Unknown hosts and bad URLs are typed problems.
        (await host.Query.GetJson(Url("https://cms.example.net/"))).Problem(HttpStatusCode.NotFound, "not_found", "host");
        (await host.Query.GetJson(Url("ftp://example.com/"))).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        (await host.Query.GetJson(Url("/just/a/path"))).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        // Two that .NET throws on, one of them only once its host is read.
        foreach (var malformed in new[] { "\\\\\u202E", "https://\u200E\u200E\u200E\u2066/" })
        {
            (await host.Query.GetJson(Url(malformed))).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
            (await host.Authoring.GetJson("entries/" + Uri.EscapeDataString(malformed))).Problem(HttpStatusCode.BadRequest, "usage", "badRef");
            (await host.Authoring.PostJson("webhooks", new JsonObject { ["name"] = "Malformed", ["url"] = malformed, ["events"] = new JsonArray("entry.published") }))
                .Problem(HttpStatusCode.BadRequest, "usage", "unsafeUrl");
        }
        (await host.Query.GetJson("resolve")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
    }

    [Fact]
    public async Task A_batch_resolves_a_url_as_resolve_url_does_and_posts_a_select_too_long_for_one()
    {
        await using var host = await StartAsync();
        var home = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        await Entries.DocsRootAsync(host);
        string[] urls = ["https://www.example.com/", "http://localhost:3000/en", "http://Example.com/en/news?page=2", "http://localhost:3000/en/nothing-here",
            "https://cms.example.net/", "/just/a/path"];
        var batch = new JsonObject();
        for (var i = 0; i < urls.Length; i++)
        {
            batch["u" + i] = new JsonObject { ["resolveUrl"] = new JsonObject { ["url"] = urls[i] } };
        }
        var reply = (await host.Query.PostJson("batch", batch)).Expect(HttpStatusCode.OK).Json;
        for (var i = 0; i < urls.Length; i++)
        {
            // Each holds what GET /resolve?url= answers: its body, or its problem without the trace id.
            var alone = await host.Query.GetJson(Url(urls[i]));
            var expected = alone.Json.DeepClone().AsObject();
            expected.Remove("traceId");
            var item = reply["u" + i]!.DeepClone().AsObject();
            Assert.Equal(expected.ToJsonString(), item.ToJsonString());
        }
        Assert.Equal(home, (string?)reply["u0"]!["entry"]!["id"]);
        Assert.Equal("redirect", (string?)reply["u2"]!["kind"]);
        Assert.Equal("route", (string?)reply["u3"]!["reason"]);
        Assert.Equal("host", (string?)reply["u4"]!["reason"]);
        Assert.Equal("badInput", (string?)reply["u5"]!["reason"]);
        // The URL names the site: resolveUrl takes no site.
        Assert.Equal("badInput", (string?)(await host.Query.PostJson("batch", new JsonObject { ["u"] = new JsonObject { ["resolveUrl"] = new JsonObject { ["url"] = urls[0], ["site"] = "main" } } }))
            .Expect(HttpStatusCode.OK).Json["u"]!["reason"]);

        // A batch of one in a POST body (the client's fallback for a select too long for a URL) answers as the GET does.
        var select = "heading";
        var single = (await host.Query.GetJson(Url(urls[0]) + "&select=" + select)).Expect(HttpStatusCode.OK).Json;
        var posted = (await host.Query.PostJson("batch", new JsonObject { ["query"] = new JsonObject { ["resolveUrl"] = new JsonObject { ["url"] = urls[0], ["select"] = select } } }))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Equal(single.ToJsonString(), posted["query"]!.ToJsonString());
    }

    [Fact]
    public async Task An_alias_of_a_private_site_redirects_only_for_a_token_that_reads_it()
    {
        await using var host = await Hosts.StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Sites:main:Origin"] = "https://www.example.com", ["Aronia:Sites:main:Aliases:0"] = "example.com", ["Aronia:Query:PrivateSites:0"] = "main",
        });
        (await host.Query.GetJson(Url("https://example.com/about"))).Problem(HttpStatusCode.Unauthorized, "unauthenticated", "missingToken");
        var token = (string)(await host.Authoring.PostJson("tokens", new JsonObject { ["kind"] = "read", ["name"] = "Main server", ["site"] = "main" }))
            .Expect(HttpStatusCode.Created).Json["secret"]!;
        var reply = (await host.Query.GetJson(Url("https://example.com/about"), r => r.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token)))
            .Expect(HttpStatusCode.OK);
        Assert.Equal("https://www.example.com/about", (string?)reply.Json["location"]);
        Assert.True(reply.Response.Headers.CacheControl!.Private);
    }

    [Fact]
    public async Task Without_origins_a_host_serving_several_sites_cant_pick_one_and_bad_configuration_fails_at_startup()
    {
        await using (var host = await Hosts.StartAsync())
        {
            (await host.Query.GetJson(Url("https://www.example.com/"))).Problem(HttpStatusCode.NotFound, "not_found", "host");
        }
        // An empty origin is none (a deploy's template that leaves one site out), as an empty PreviewUrl is.
        await using (var host = await Hosts.StartAsync(new Dictionary<string, string?> { ["Aronia:Sites:main:Origin"] = "https://www.example.com", ["Aronia:Sites:docs:Origin"] = "" }))
        {
            var sites = (await host.Query.GetJson("sites")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
            Assert.Null(sites.Single(s => (string?)s!["id"] == "docs")!["origin"]);
            Assert.Equal("https://www.example.com", (string?)sites.Single(s => (string?)s!["id"] == "main")!["origin"]);
        }
        async Task FailsAsync(Dictionary<string, string?> configuration, string message)
        {
            var error = await Assert.ThrowsAnyAsync<Exception>(() => Hosts.StartAsync(configuration));
            Assert.Contains(message, Flatten(error), StringComparison.Ordinal);
        }
        await FailsAsync(new() { ["Aronia:Sites:nope:Origin"] = "https://example.com" }, "which this host doesn't serve");
        await FailsAsync(new() { ["Aronia:Sites:main:Origin"] = "example.com" }, "isn't an origin");
        await FailsAsync(new() { ["Aronia:Sites:main:Origin"] = "ftp://example.com" }, "isn't an origin");
        await FailsAsync(new() { ["Aronia:Sites:main:Origin"] = "https://example.com/blog" }, "which has a path ('/blog')");
        await FailsAsync(new() { ["Aronia:Sites:main:Origin"] = "https://example.com/?a=1" }, "isn't an origin");
        await FailsAsync(new() { ["Aronia:Sites:main:Origin"] = "https://example.com", ["Aronia:Sites:main:Aliases:0"] = "https://example.org/" }, "isn't a host name");
        await FailsAsync(new() { ["Aronia:Sites:main:Aliases:0"] = "example.org" }, "an alias redirects to the origin");
        await FailsAsync(new() { ["Aronia:Sites:main:Origin"] = "https://example.com", ["Aronia:Sites:main:Aliases:0"] = "EXAMPLE.com" }, "which is the origin's host");
        // An alias on the port the origin is on (its scheme's default) would win over the origin and redirect to itself.
        await FailsAsync(new() { ["Aronia:Sites:main:Origin"] = "https://example.com", ["Aronia:Sites:main:Aliases:0"] = "example.com:443" }, "would redirect to itself");
        await FailsAsync(new() { ["Aronia:Sites:main:Origin"] = "http://example.com", ["Aronia:Sites:main:Aliases:0"] = "example.com:80" }, "would redirect to itself");
        await FailsAsync(new() { ["Aronia:Sites:main:Origin"] = "http://localhost:3000", ["Aronia:Sites:main:Aliases:0"] = "localhost:3000" }, "would redirect to itself");
        // The old key and a typo fail rather than being ignored.
        await FailsAsync(new() { ["Aronia:Sites:main:Hosts:0"] = "www.example.com" }, "Aronia:Sites:main:Hosts was renamed: set Aronia:Sites:main:Origin");
        await FailsAsync(new() { ["Aronia:Sites:main:Orgin"] = "https://www.example.com" }, "Aronia:Sites:main:Orgin isn't a setting of a site");
        await FailsAsync(new() { ["Aronia:Sites:main:Origin"] = "https://example.com", ["Aronia:Sites:docs:Origin"] = "http://example.com" },
            "to both 'docs' and 'main'");
        await FailsAsync(new()
        {
            ["Aronia:Sites:main:Origin"] = "https://example.com", ["Aronia:Sites:docs:Origin"] = "https://docs.example.com", ["Aronia:Sites:docs:Aliases:0"] = "example.com",
        }, "to both 'docs' and 'main'");
        // A port-less origin is on its scheme's default port: another site's alias naming that port would take its URLs.
        await FailsAsync(new()
        {
            ["Aronia:Sites:main:Origin"] = "https://example.com", ["Aronia:Sites:docs:Origin"] = "https://docs.example.com", ["Aronia:Sites:docs:Aliases:0"] = "example.com:443",
        }, "to both 'docs' and 'main'");
        await FailsAsync(new()
        {
            ["Aronia:Sites:main:Origin"] = "https://www.example.com", ["Aronia:Sites:main:Aliases:0"] = "example.com",
            ["Aronia:Sites:docs:Origin"] = "https://docs.example.com", ["Aronia:Sites:docs:Aliases:0"] = "example.com:80",
        }, "to both 'docs' and 'main'");
    }

    [Fact]
    public async Task An_alias_on_another_port_or_scheme_of_the_origins_host_redirects_to_the_origin()
    {
        await using var host = await Hosts.StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Sites:main:Origin"] = "https://example.com", ["Aronia:Sites:main:Aliases:0"] = "example.com:80", ["Aronia:Sites:main:Aliases:1"] = "example.com:8443",
        });
        await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        Assert.Equal("https://example.com/", (string?)(await host.Query.GetJson(Url("http://example.com/"))).Expect(HttpStatusCode.OK).Json["location"]);
        Assert.Equal("https://example.com/", (string?)(await host.Query.GetJson(Url("https://example.com:8443/"))).Expect(HttpStatusCode.OK).Json["location"]);
        Assert.Equal("entry", (string?)(await host.Query.GetJson(Url("https://example.com/"))).Expect(HttpStatusCode.OK).Json["kind"]);
    }

    [Fact]
    public async Task A_port_less_alias_beside_an_origin_on_another_port_redirects_to_it()
    {
        // The origin's URLs name its port, which wins over the alias without one: no loop.
        await using var host = await Hosts.StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Sites:main:Origin"] = "https://example.com:8443", ["Aronia:Sites:main:Aliases:0"] = "example.com",
        });
        await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        Assert.Equal("https://example.com:8443/", (string?)(await host.Query.GetJson(Url("https://example.com/"))).Expect(HttpStatusCode.OK).Json["location"]);
        Assert.Equal("https://example.com:8443/", (string?)(await host.Query.GetJson(Url("http://example.com:8080/"))).Expect(HttpStatusCode.OK).Json["location"]);
        Assert.Equal("entry", (string?)(await host.Query.GetJson(Url("https://example.com:8443/"))).Expect(HttpStatusCode.OK).Json["kind"]);
    }

    private static string Flatten(Exception error) => error.InnerException is null ? error.Message : error.Message + " " + Flatten(error.InnerException);
}
