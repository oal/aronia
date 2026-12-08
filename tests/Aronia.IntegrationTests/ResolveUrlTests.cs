using System.Text.Json.Nodes;
using System.Net;

namespace Aronia.IntegrationTests;

/// <summary><c>GET /resolve?url=</c>: the site picked by the URL's host (Aronia:Sites:{site}:Hosts), then resolved like a path.</summary>
public sealed class ResolveUrlTests
{
    private static Task<Aronia.Testing.AroniaTestHost> StartAsync() => Hosts.StartAsync(new Dictionary<string, string?>
    {
        ["Aronia:Sites:main:Hosts:0"] = "www.example.com",
        ["Aronia:Sites:main:Hosts:1"] = "example.com",
        ["Aronia:Sites:docs:Hosts:0"] = "docs.example.org",
        ["Aronia:Sites:docs:Hosts:1"] = "localhost:3000",
    });

    private static string Url(string url) => "resolve?url=" + Uri.EscapeDataString(url);

    [Fact]
    public async Task Operation_input_names_an_entry_by_its_path_or_url()
    {
        await using var host = await StartAsync();
        var home = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        var about = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("about", "About", site: "main", parent: home));
        var (_, docsRoot) = await Entries.DocsRootAsync(host);

        // In the route (its slashes escaped), in the body, and as a full URL of a configured host.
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
    public async Task A_url_resolves_in_the_site_its_host_names_like_the_path_does()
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
        // A name without a port matches any port and any case; the scheme doesn't matter.
        Assert.Equal(home, (string?)(await host.Query.GetJson(Url("http://EXAMPLE.com:8080/"))).Expect(HttpStatusCode.OK).Json["entry"]!["id"]);

        // The locale prefix and misses behave as the path does.
        var docs = (await host.Query.GetJson(Url("https://docs.example.org/en"))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(docsRoot, (string?)docs["entry"]!["id"]);
        Assert.Equal("en", (string?)docs["entry"]!["locale"]);
        var missByPath = (await host.Query.GetJson("sites/docs/resolve?path=/en/nothing-here")).Problem(HttpStatusCode.NotFound, "not_found", "route");
        var missByUrl = (await host.Query.GetJson(Url("https://docs.example.org/en/nothing-here"))).Problem(HttpStatusCode.NotFound, "not_found", "route");
        Assert.Equal((string?)missByPath["detail"], (string?)missByUrl["detail"]);
        Assert.Equal(docsRoot, (string?)(await host.Query.GetJson(Url("http://localhost:3000/en"))).Expect(HttpStatusCode.OK).Json["entry"]!["id"]);

        // A name with a port matches that port only; unknown hosts and bad URLs are typed problems.
        (await host.Query.GetJson(Url("http://localhost:4000/en"))).Problem(HttpStatusCode.NotFound, "not_found", "host");
        (await host.Query.GetJson(Url("https://cms.example.net/"))).Problem(HttpStatusCode.NotFound, "not_found", "host");
        (await host.Query.GetJson(Url("ftp://example.com/"))).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        (await host.Query.GetJson(Url("/just/a/path"))).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        (await host.Query.GetJson("resolve")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
    }

    [Fact]
    public async Task Without_host_names_a_host_serving_several_sites_cant_pick_one_and_bad_names_fail_at_startup()
    {
        await using (var host = await Hosts.StartAsync())
        {
            (await host.Query.GetJson(Url("https://www.example.com/"))).Problem(HttpStatusCode.NotFound, "not_found", "host");
        }
        await Assert.ThrowsAnyAsync<Exception>(() => Hosts.StartAsync(new Dictionary<string, string?> { ["Aronia:Sites:nope:Hosts:0"] = "example.com" }));
        await Assert.ThrowsAnyAsync<Exception>(() => Hosts.StartAsync(new Dictionary<string, string?> { ["Aronia:Sites:main:Hosts:0"] = "https://example.com/" }));
        await Assert.ThrowsAnyAsync<Exception>(() => Hosts.StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Sites:main:Hosts:0"] = "example.com", ["Aronia:Sites:docs:Hosts:0"] = "example.com",
        }));
    }
}
