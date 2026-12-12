using System.Net;
using System.Text.Json.Nodes;

namespace Aronia.IntegrationTests;

/// <summary>
/// The <c>hostPerLocale</c> URL strategy: each locale on its own origin (Aronia:Sites:{site}:Locales:{locale}:Origin and
/// :Aliases), no locale in paths, so the root is "/" in every locale. Resolving by path takes the locale; by URL the host
/// names it; redirects, canonical links and alternates carry it.
/// </summary>
public sealed class HostPerLocaleTests
{
    private static string Url(string url) => "resolve?url=" + Uri.EscapeDataString(url);

    private static string Ref(string text) => "entries/" + Uri.EscapeDataString(text);

    private static JsonObject Article(string slug, string heading, string author, string? parent = null)
    {
        var body = Entries.Article(slug, heading, author, parent);
        body["site"] = "hosts";
        return body;
    }

    /// <summary>A root (en "/", nb "/") and a guide (en "/guide", nb "/veiledning"), both published in both locales.</summary>
    private static async Task<(string Author, string Root, string Guide)> SeedAsync(Aronia.Testing.AroniaTestHost host)
    {
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var root = await Entries.CreateAsync(host, Article("home", "Home", author));
        await AddNbAsync(host, root, "hjem", "Hjem");
        var guide = await Entries.CreateAsync(host, Article("guide", "Guide", author, root));
        await AddNbAsync(host, guide, "veiledning", "Veiledning");
        return (author, root, guide);
    }

    private static async Task AddNbAsync(Aronia.Testing.AroniaTestHost host, string id, string slug, string heading)
    {
        (await host.Authoring.PostJson($"entries/{id}/locales", new JsonObject { ["locale"] = "nb", ["fields"] = new JsonObject { ["slug"] = slug, ["heading"] = heading } }))
            .Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
    }

    private static string Flatten(Exception error) => error.InnerException is null ? error.Message : error.Message + " " + Flatten(error.InnerException);

    [Fact]
    public async Task Startup_checks_each_locales_origin_and_refuses_the_keys_of_the_other_strategies()
    {
        async Task FailsAsync(Dictionary<string, string?> configuration, string message)
        {
            var error = await Assert.ThrowsAnyAsync<Exception>(() => Hosts.StartWithHostsAsync(configuration));
            Assert.Contains(message, Flatten(error), StringComparison.Ordinal);
        }

        // The site's own origin and aliases aren't used with a host per locale; a locale's are refused elsewhere.
        await FailsAsync(new() { ["Aronia:Sites:hosts:Origin"] = "https://www.example.com" }, "Aronia:Sites:hosts:Origin and :Aliases aren't used");
        await FailsAsync(new() { ["Aronia:Sites:hosts:Origin"] = "https://www.example.com", ["Aronia:Sites:hosts:Aliases:0"] = "example.com" },
            "Aronia:Sites:hosts:Origin and :Aliases aren't used");
        await FailsAsync(new() { ["Aronia:Sites:main:Locales:en:Origin"] = "https://www.example.com" }, "Aronia:Sites:main:Locales is set, but 'main' doesn't serve each locale on its own host");
        // A locale the site doesn't have, a setting a locale doesn't take, and the same checks as a site's origin.
        await FailsAsync(new() { ["Aronia:Sites:hosts:Locales:de:Origin"] = "https://www.example.de" }, "names 'de', which isn't a locale of 'hosts'");
        await FailsAsync(new() { ["Aronia:Sites:hosts:Locales:en:Orgin"] = "https://www.example.com" }, "Aronia:Sites:hosts:Locales:en:Orgin isn't a setting of a locale");
        await FailsAsync(new() { ["Aronia:Sites:hosts:Locales:en:Origin"] = "https://www.example.com/en" }, "which has a path ('/en')");
        await FailsAsync(new() { ["Aronia:Sites:hosts:Locales:nb:Aliases:0"] = "example.no" }, "an alias redirects to the origin");
        await FailsAsync(new()
        {
            ["Aronia:Sites:hosts:Locales:en:Origin"] = "https://www.example.com", ["Aronia:Sites:hosts:Locales:nb:Origin"] = "https://www.example.com",
        }, "to both 'hosts:en' and 'hosts:nb'");
        await FailsAsync(new()
        {
            ["Aronia:Sites:main:Origin"] = "https://www.example.com", ["Aronia:Sites:hosts:Locales:en:Origin"] = "https://www.example.org",
            ["Aronia:Sites:hosts:Locales:en:Aliases:0"] = "www.example.com",
        }, "to both 'hosts:en' and 'main'");
        await FailsAsync(new()
        {
            ["Aronia:Sites:hosts:Locales:en:Origin"] = "https://www.example.com", ["Aronia:Sites:hosts:Locales:en:Aliases:0"] = "www.example.com:443",
        }, "would redirect to itself");
        // Outside development and test, every locale needs one.
        await FailsAsync(new()
        {
            ["Aronia:Environment"] = "production", ["Aronia:Authoring:DevelopmentToken"] = null,
            ["Aronia:Sites:hosts:Locales:en:Origin"] = "https://www.example.com",
        }, "and nb has none here: set Aronia:Sites:hosts:Locales:nb:Origin");

        // In development a locale without one is fine: it is only reachable by path with its locale.
        await using var host = await Hosts.StartWithHostsAsync(new Dictionary<string, string?> { ["Aronia:Sites:hosts:Locales:en:Origin"] = "https://www.example.com" });
        var (_, root, _) = await SeedAsync(host);
        var site = (await host.Query.GetJson("sites/hosts")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("https://www.example.com", (string?)site["origin"]);
        Assert.Equal("""{"en":"https://www.example.com"}""", site["origins"]!.ToJsonString());
        Assert.Equal(root, (string?)(await host.Query.GetJson("sites/hosts/resolve?path=/&locale=nb")).Expect(HttpStatusCode.OK).Json["entry"]!["id"]);
    }

    [Fact]
    public async Task Sites_list_each_locales_origin_and_the_default_locales_as_the_sites()
    {
        await using var host = await Hosts.StartWithHostsAsync();
        var site = (await host.Query.GetJson("sites/hosts")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("hostPerLocale", (string?)site["urlStrategy"]);
        Assert.Equal("https://www.example.com", (string?)site["origin"]);
        Assert.Equal("""{"en":"https://www.example.com","nb":"https://www.example.no"}""", site["origins"]!.ToJsonString());
        var listed = (await host.Query.GetJson("sites")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray().Single(s => (string?)s!["id"] == "hosts")!;
        site.Remove("meta");
        Assert.Equal(site.ToJsonString(), listed.ToJsonString());

        // The Authoring API's list adds each locale's aliases.
        var authored = (await host.Authoring.GetJson("sites")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray().Single(s => (string?)s!["id"] == "hosts")!;
        Assert.Equal("https://www.example.com", (string?)authored["origin"]);
        Assert.Empty(authored["aliases"]!.AsArray());
        Assert.Equal("""{"en":"https://www.example.com","nb":"https://www.example.no"}""", authored["origins"]!.ToJsonString());
        Assert.Equal("""{"en":[],"nb":["example.no"]}""", authored["localeAliases"]!.ToJsonString());
    }

    [Fact]
    public async Task Resolving_by_path_takes_the_locale_and_by_url_the_host_names_it()
    {
        await using var host = await Hosts.StartWithHostsAsync();
        var (_, root, guide) = await SeedAsync(host);

        // The root is "/" in each locale; without a locale the path is ambiguous, a usage problem.
        var en = (await host.Query.GetJson("sites/hosts/resolve?path=/&locale=en")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(root, (string?)en["entry"]!["id"]);
        Assert.Equal("en", (string?)en["entry"]!["locale"]);
        Assert.Equal("Home", (string?)en["entry"]!["fields"]!["heading"]);
        var nb = (await host.Query.GetJson("sites/hosts/resolve?path=/&locale=nb")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("nb", (string?)nb["entry"]!["locale"]);
        Assert.Equal("Hjem", (string?)nb["entry"]!["fields"]!["heading"]);
        var missing = (await host.Query.GetJson("sites/hosts/resolve?path=/")).Problem(HttpStatusCode.BadRequest, "usage", "missingLocale");
        Assert.Contains("locale", (string?)missing["detail"], StringComparison.Ordinal);
        (await host.Query.GetJson("sites/hosts/resolve?path=/&locale=de")).Expect(HttpStatusCode.BadRequest);

        // A path of one locale isn't the other's.
        Assert.Equal(guide, (string?)(await host.Query.GetJson("sites/hosts/resolve?path=/veiledning&locale=nb")).Expect(HttpStatusCode.OK).Json["entry"]!["id"]);
        (await host.Query.GetJson("sites/hosts/resolve?path=/veiledning&locale=en")).Problem(HttpStatusCode.NotFound, "not_found", "route");

        // By URL: the host picks the site and the locale, and the answer is the path's with that locale.
        var byPath = (await host.Query.GetJson("sites/hosts/resolve?path=/veiledning&locale=nb")).Expect(HttpStatusCode.OK);
        var byUrl = (await host.Query.GetJson(Url("https://www.example.no/veiledning?utm_source=mail"))).Expect(HttpStatusCode.OK);
        Assert.Equal(byPath.Json.ToJsonString(), byUrl.Json.ToJsonString());
        Assert.Equal(byPath.Header("ETag"), byUrl.Header("ETag"));
        Assert.Equal("Guide", (string?)(await host.Query.GetJson(Url("https://www.example.com/guide"))).Expect(HttpStatusCode.OK).Json["entry"]!["fields"]!["heading"]);
        (await host.Query.GetJson(Url("https://www.example.com/veiledning"))).Problem(HttpStatusCode.NotFound, "not_found", "route");

        // An alias of a locale redirects to that locale's origin, with the locale beside the location.
        var alias = (await host.Query.GetJson(Url("http://example.no/veiledning?page=2"))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("redirect", (string?)alias["kind"]);
        Assert.Equal("https://www.example.no/veiledning?page=2", (string?)alias["location"]);
        Assert.Equal("nb", (string?)alias["locale"]);

        // Sitemaps and listings read routes by locale; the routes carry their locale.
        var routes = (await host.Query.GetJson("sites/hosts/routes")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.Contains(routes, r => (string?)r!["path"] == "/" && (string?)r["locale"] == "nb");
        Assert.Contains(routes, r => (string?)r!["path"] == "/" && (string?)r["locale"] == "en");
    }

    [Fact]
    public async Task Alternates_and_the_canonical_link_carry_their_locale_across_hosts()
    {
        await using var host = await Hosts.StartWithHostsAsync();
        var (author, root, _) = await SeedAsync(host);
        // Live in en only: nb's host serves it at its en path (fallback routing in canonical mode), canonical to en's.
        var only = await Entries.CreateAndPublishAsync(host, Article("only-en", "Only in English", author, root));

        var page = (await host.Query.GetJson("sites/hosts/resolve?path=/guide&locale=en")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("/guide", (string?)page["entry"]!["sys"]!["url"]);
        Assert.Equal("""{"nb":"/veiledning"}""", page["entry"]!["sys"]!["alternates"]!.ToJsonString());
        Assert.Null(page["route"]!["canonical"]);

        var fallback = (await host.Query.GetJson(Url("https://www.example.no/only-en"))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(only, (string?)fallback["entry"]!["id"]);
        Assert.Equal("en", (string?)fallback["entry"]!["locale"]);
        Assert.Equal("/only-en", (string?)fallback["route"]!["canonical"]);
        Assert.Equal("en", (string?)fallback["route"]!["canonicalLocale"]);
        // On en's own host it is the canonical page itself.
        Assert.Null((await host.Query.GetJson(Url("https://www.example.com/only-en"))).Expect(HttpStatusCode.OK).Json["route"]!["canonical"]);
    }

    [Fact]
    public async Task Route_history_and_manual_redirects_are_per_locale_and_redirects_carry_it()
    {
        await using var host = await Hosts.StartWithHostsAsync();
        var (_, _, guide) = await SeedAsync(host);

        // A slug changed in nb leaves nb's old path redirecting, and en's untouched.
        (await host.Authoring.PatchJson($"entries/{guide}", new JsonObject { ["locale"] = "nb", ["set"] = new JsonObject { ["slug"] = "rettledning" } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{guide}/publish")).Expect(HttpStatusCode.OK);
        var moved = (await host.Query.GetJson("sites/hosts/resolve?path=/veiledning&locale=nb")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("redirect", (string?)moved["kind"]);
        Assert.Equal("/rettledning", (string?)moved["location"]);
        Assert.Equal("nb", (string?)moved["locale"]);
        (await host.Query.GetJson("sites/hosts/resolve?path=/veiledning&locale=en")).Problem(HttpStatusCode.NotFound, "not_found", "route");

        // A manual redirect names the locale its path is in (required here), and points at a page in any locale.
        JsonObject Redirect(string from, string? fromLocale, JsonObject to) => new()
        {
            ["type"] = "redirect", ["site"] = "hosts",
            ["fields"] = new JsonObject { ["from"] = from, ["fromLocale"] = fromLocale, ["to"] = to.DeepClone(), ["status"] = 302 },
        };
        var toGuide = new JsonObject { ["kind"] = "internal", ["ref"] = guide };
        var refused = (await host.Authoring.PostJson("entries", Redirect("/kampanje", null, toGuide))).Expect(HttpStatusCode.Created).Json;
        var noLocale = (string)refused["entry"]!["id"]!;
        var problem = (await host.Authoring.PostJson($"entries/{noLocale}/publish")).Expect(HttpStatusCode.UnprocessableEntity).Json;
        Assert.Contains("/fields/fromLocale", problem.ToJsonString(), StringComparison.Ordinal);

        await Entries.CreateAndPublishAsync(host, Redirect("/kampanje", "nb", toGuide));
        var campaign = (await host.Query.GetJson(Url("https://www.example.no/kampanje"))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("redirect", (string?)campaign["kind"]);
        Assert.Equal(302, (int?)campaign["status"]);
        Assert.Equal("/rettledning", (string?)campaign["location"]);
        Assert.Equal("nb", (string?)campaign["locale"]);
        (await host.Query.GetJson(Url("https://www.example.com/kampanje"))).Problem(HttpStatusCode.NotFound, "not_found", "route");
    }

    [Fact]
    public async Task Batch_and_preview_resolve_with_the_locale()
    {
        await using var host = await Hosts.StartWithHostsAsync();
        var (_, root, _) = await SeedAsync(host);

        var batch = (await host.Query.PostJson("batch", new JsonObject
        {
            ["en"] = new JsonObject { ["resolve"] = new JsonObject { ["site"] = "hosts", ["path"] = "/", ["locale"] = "en" } },
            ["nb"] = new JsonObject { ["resolve"] = new JsonObject { ["site"] = "hosts", ["path"] = "/", ["locale"] = "nb" } },
            ["none"] = new JsonObject { ["resolve"] = new JsonObject { ["site"] = "hosts", ["path"] = "/" } },
        })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("Home", (string?)batch["en"]!["entry"]!["fields"]!["heading"]);
        Assert.Equal("Hjem", (string?)batch["nb"]!["entry"]!["fields"]!["heading"]);
        Assert.Equal("missingLocale", (string?)batch["none"]!["reason"]);

        // A preview token resolves the draft in the locale asked for.
        (await host.Authoring.PatchJson($"entries/{root}", new JsonObject { ["locale"] = "nb", ["set"] = new JsonObject { ["heading"] = "Hjem (utkast)" } })).Expect(HttpStatusCode.OK);
        var token = await PreviewTests.PreviewTokenAsync(host, "hosts", shared: true);
        Assert.Equal("Hjem (utkast)", (string?)(await host.Query.GetJson("sites/hosts/resolve?path=/&locale=nb", PreviewTests.With(token))).Expect(HttpStatusCode.OK).Json["entry"]!["fields"]!["heading"]);
        Assert.Equal("Home", (string?)(await host.Query.GetJson("sites/hosts/resolve?path=/&locale=en", PreviewTests.With(token))).Expect(HttpStatusCode.OK).Json["entry"]!["fields"]!["heading"]);
        Assert.Equal("Hjem", (string?)(await host.Query.GetJson("sites/hosts/resolve?path=/&locale=nb")).Expect(HttpStatusCode.OK).Json["entry"]!["fields"]!["heading"]);
        (await host.Query.GetJson("sites/hosts/resolve?path=/", PreviewTests.With(token))).Problem(HttpStatusCode.BadRequest, "usage", "missingLocale");
    }

    [Fact]
    public async Task An_entry_is_named_by_its_url_or_its_path_with_a_locale()
    {
        await using var host = await Hosts.StartWithHostsAsync();
        var (author, root, guide) = await SeedAsync(host);
        // en's "/tips" is nb's "/guide": "/guide" names a different page in each locale.
        var tips = await Entries.CreateAsync(host, Article("tips", "Tips", author, root));
        await AddNbAsync(host, tips, "guide", "Tips");

        async Task<string?> IdAsync(string text) => (string?)(await host.Authoring.GetJson(Ref(text))).Expect(HttpStatusCode.OK).Json["id"];
        Assert.Equal(guide, await IdAsync("https://www.example.com/guide"));
        Assert.Equal(tips, await IdAsync("https://www.example.no/guide"));
        Assert.Equal(tips, await IdAsync("https://example.no/guide"));
        Assert.Equal(guide, await IdAsync("hosts:en:/guide"));
        Assert.Equal(tips, await IdAsync("hosts:nb:/guide"));
        // A path the same page has in every locale, or one locale has, names it; one naming two pages is ambiguous.
        Assert.Equal(root, await IdAsync("hosts:/"));
        Assert.Equal(guide, await IdAsync("hosts:/veiledning"));
        var ambiguous = (await host.Authoring.GetJson(Ref("hosts:/guide"))).Problem(HttpStatusCode.BadRequest, "usage", "badRef");
        Assert.Contains("several locales", (string?)ambiguous["detail"], StringComparison.Ordinal);

        // A parent by path with its locale.
        var created = (await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "article", ["site"] = "hosts", ["parent"] = "https://www.example.no/guide",
            ["fields"] = new JsonObject { ["slug"] = "mer", ["heading"] = "Mer", ["publishedOn"] = "2027-03-01", ["author"] = author },
        })).Expect(HttpStatusCode.Created).Json;
        Assert.Equal(tips, (string?)created["entry"]!["sys"]!["parent"]);
    }
}
