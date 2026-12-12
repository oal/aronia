using System.Net;
using System.Text.Json.Nodes;

namespace Aronia.IntegrationTests;

/// <summary>
/// <c>GET /sites</c> and <c>GET /sites/{site}</c> on the Query API: each served site's locales, URL strategy, origin and
/// whether it may be indexed, from the environment's configuration (docs/adr/0029-site-host-names-in-configuration.md).
/// </summary>
public sealed class SiteOriginsTests
{
    private static void Bearer(HttpRequestMessage request, string token) => request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);

    [Fact]
    public async Task Sites_shows_each_public_sites_origin_per_locale_and_never_its_aliases()
    {
        await using var host = await Hosts.StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Sites:docs:Origin"] = "https://Docs.Example.org:443/", ["Aronia:Sites:docs:Aliases:0"] = "docs.example.com", ["Aronia:Sites:main:Origin"] = "http://localhost:3000",
            ["Aronia:Sites:main:Indexable"] = "true",
        });
        var reply = (await host.Query.GetJson("sites")).Expect(HttpStatusCode.OK);
        var items = reply.Json["items"]!.AsArray();
        Assert.Equal(["main", "docs"], items.Select(s => (string?)s!["id"]));
        var docs = items[1]!.AsObject();
        Assert.Equal(["en", "nb"], JsonAssert.Strings(docs["locales"]));
        Assert.Equal("en", (string?)docs["defaultLocale"]);
        Assert.Equal("localePrefix", (string?)docs["urlStrategy"]);
        Assert.Equal("https://docs.example.org", (string?)docs["origin"]);
        Assert.Equal("https://docs.example.org", (string?)docs["origins"]!["nb"]);
        Assert.Equal("https://docs.example.org", (string?)docs["origins"]!["en"]);
        // Test hosts run in development: not indexable unless configured so.
        Assert.False((bool)docs["indexable"]!);
        Assert.True((bool)items[0]!["indexable"]!);
        Assert.Equal("http://localhost:3000", (string?)items[0]!["origin"]);
        Assert.DoesNotContain("aliases", docs.Select(p => p.Key));
        Assert.DoesNotContain("docs.example.com", reply.Json.ToJsonString(), StringComparison.Ordinal);
        Assert.NotNull(reply.Header("ETag"));
        Assert.StartsWith("public", reply.Header("Cache-Control"));
        Assert.NotNull(reply.Header("Aronia-Schema"));

        var one = (await host.Query.GetJson("sites/docs")).Expect(HttpStatusCode.OK);
        Assert.Equal("https://docs.example.org", (string?)one.Json["origin"]);
        Assert.Equal(docs["origins"]!.ToJsonString(), one.Json["origins"]!.ToJsonString());
        JsonAssert.Empty(one.Json["meta"]!["cacheTags"]);
        (await host.Query.GetJson("sites/nope")).Problem(HttpStatusCode.NotFound, "not_found", "site");
        (await host.Query.GetJson("sites?site=main")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
    }

    [Fact]
    public async Task A_site_without_an_origin_has_none_and_indexable_follows_the_environment()
    {
        await using (var host = await Hosts.StartAsync())
        {
            var main = (await host.Query.GetJson("sites/main")).Expect(HttpStatusCode.OK).Json;
            Assert.Null((string?)main["origin"]);
            JsonAssert.Empty(main["origins"]);
            Assert.False((bool)main["indexable"]!);
        }
        await using (var host = await Hosts.StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Environment"] = "production", ["Aronia:Authoring:DevelopmentToken"] = null,
            ["Aronia:Sites:docs:Indexable"] = "false",
        }))
        {
            var items = (await host.Query.GetJson("sites")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
            Assert.True((bool)items[0]!["indexable"]!);
            Assert.False((bool)items[1]!["indexable"]!);
        }
    }

    [Fact]
    public async Task A_private_site_is_listed_only_with_a_token_for_it()
    {
        await using var host = await Hosts.StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Query:PrivateSites:0"] = "main", ["Aronia:Sites:main:Origin"] = "https://intranet.example.com",
        });
        var anonymous = (await host.Query.GetJson("sites")).Expect(HttpStatusCode.OK);
        Assert.Equal(["docs"], anonymous.Json["items"]!.AsArray().Select(s => (string?)s!["id"]));
        Assert.DoesNotContain("intranet", anonymous.Json.ToJsonString(), StringComparison.Ordinal);
        (await host.Query.GetJson("sites/main")).Problem(HttpStatusCode.Unauthorized, "unauthenticated", "missingToken");

        var mainToken = (string)(await host.Authoring.PostJson("tokens", new JsonObject { ["kind"] = "read", ["name"] = "Main server", ["site"] = "main" }))
            .Expect(HttpStatusCode.Created).Json["secret"]!;
        var docsToken = (string)(await host.Authoring.PostJson("tokens", new JsonObject { ["kind"] = "read", ["name"] = "Docs server", ["site"] = "docs" }))
            .Expect(HttpStatusCode.Created).Json["secret"]!;

        var withMain = (await host.Query.GetJson("sites", r => Bearer(r, mainToken))).Expect(HttpStatusCode.OK);
        Assert.Equal(["main", "docs"], withMain.Json["items"]!.AsArray().Select(s => (string?)s!["id"]));
        Assert.True(withMain.Response.Headers.CacheControl!.Private);
        Assert.Equal("https://intranet.example.com", (string?)(await host.Query.GetJson("sites/main", r => Bearer(r, mainToken))).Expect(HttpStatusCode.OK).Json["origin"]);

        var withDocs = (await host.Query.GetJson("sites", r => Bearer(r, docsToken))).Expect(HttpStatusCode.OK);
        Assert.Equal(["docs"], withDocs.Json["items"]!.AsArray().Select(s => (string?)s!["id"]));
        (await host.Query.GetJson("sites/main", r => Bearer(r, docsToken))).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        (await host.Query.GetJson("sites", r => Bearer(r, "arr_nope"))).Problem(HttpStatusCode.Unauthorized, "unauthenticated", "invalidToken");
    }
}
