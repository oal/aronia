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

    private static JsonObject Article(string slug, string heading, string author, string? parent = null, JsonObject? extra = null)
    {
        var body = Entries.Article(slug, heading, author, parent, extra: extra);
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

    [Fact]
    public async Task Of_two_pages_with_one_fallback_path_the_older_is_served_whichever_was_published_first()
    {
        await using var host = await Hosts.StartWithHostsAsync();
        var (author, root, _) = await SeedAsync(host);
        // One section has the path /news in nb, its own there; the other would have it from en, and is hidden by the first.
        var own = await Entries.CreateAsync(host, Article("updates", "Updates", author, root));
        await AddNbAsync(host, own, "news", "Nyheter");
        var hidden = await Entries.CreateAndPublishAsync(host, Article("news", "News", author, root));
        var older = await Entries.CreateAsync(host, Article("spring", "Older", author, hidden));
        // Ids carry the time they were made at, and the test clock stands still.
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        var newer = await Entries.CreateAsync(host, Article("spring", "Newer", author, own));

        foreach (var page in new[] { newer, older })
        {
            (await host.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK);
        }

        Assert.Equal(older, (string?)(await host.Query.GetJson("sites/hosts/resolve?path=/news/spring&locale=nb")).Expect(HttpStatusCode.OK).Json["entry"]!["id"]);
        (await host.Authoring.PostJson($"entries/{older}/unpublish")).Expect(HttpStatusCode.OK);
        Assert.Equal(newer, (string?)(await host.Query.GetJson("sites/hosts/resolve?path=/news/spring&locale=nb")).Expect(HttpStatusCode.OK).Json["entry"]!["id"]);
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
        // One locale's alias on the default port of another's origin would take that origin's URLs.
        await FailsAsync(new()
        {
            ["Aronia:Sites:hosts:Locales:en:Origin"] = "https://example.com", ["Aronia:Sites:hosts:Locales:nb:Origin"] = "https://www.example.no",
            ["Aronia:Sites:hosts:Locales:nb:Aliases:0"] = "example.com:443",
        }, "to both 'hosts:en' and 'hosts:nb'");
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
    public async Task References_links_and_breadcrumbs_under_fallback_are_the_reading_locales_urls()
    {
        await using var host = await Hosts.StartWithHostsAsync();
        var (author, root, guide) = await SeedAsync(host);
        // Live in en only, below the guide: nb's host serves them at nb's fallback routes, below "/veiledning".
        var only = await Entries.CreateAndPublishAsync(host, Article("only-en", "Only in English", author, guide));
        var deep = await Entries.CreateAndPublishAsync(host, Article("deep", "Deep", author, only));

        // A page in both locales pointing at the en-only page three ways: a reference, a link, and a rich-text link.
        var target = new JsonObject { ["id"] = only };
        var body = JsonNode.Parse($$"""
            { "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [ { "type": "paragraph", "content": [
              { "type": "text", "text": "read", "marks": [ { "type": "link", "attrs": { "kind": "internal", "ref": { "id": "{{only}}" } } } ] } ] } ] }
            """)!.AsObject();
        var link = new JsonObject { ["kind"] = "internal", ["ref"] = only, ["anchor"] = "top" };
        var referrer = await Entries.CreateAsync(host, Article("links", "Links", author, root, extra: new JsonObject
        {
            ["related"] = target.DeepClone(), ["callToAction"] = link.DeepClone(), ["body"] = body.DeepClone(),
        }));
        (await host.Authoring.PostJson($"entries/{referrer}/locales", new JsonObject
        {
            ["locale"] = "nb", ["fields"] = new JsonObject { ["slug"] = "lenker", ["heading"] = "Lenker", ["callToAction"] = link.DeepClone(), ["body"] = body.DeepClone() },
        })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{referrer}/publish")).Expect(HttpStatusCode.OK);

        static void Points(JsonNode? sys, string url, string locale)
        {
            Assert.Equal(url, (string?)sys!["url"]);
            Assert.Equal(locale, (string?)sys["locale"]);
        }
        // Read in nb: the URLs nb's host serves (its fallback routes), named as nb's.
        var nb = (await host.Query.GetJson("sites/hosts/resolve?path=/lenker&locale=nb")).Expect(HttpStatusCode.OK);
        var fields = nb.Json["entry"]!["fields"]!;
        Points(fields["related"]!["sys"], "/veiledning/only-en", "nb");
        Assert.Equal("/veiledning/only-en#top", (string?)fields["callToAction"]!["url"]);
        Assert.Equal("nb", (string?)fields["callToAction"]!["locale"]);
        Points(fields["body"]!["content"]![0]!["content"]![0]!["marks"]![0]!["attrs"]!["ref"]!["sys"], "/veiledning/only-en", "nb");
        // The fallback route moves with nb's routes, not with a publish of the page: its tag purges the response.
        Assert.Contains($"e:{only}", nb.Header("Cache-Tag")!.Split(','));
        // Read in en: en's own URLs.
        var en = (await host.Query.GetJson("sites/hosts/resolve?path=/links&locale=en")).Expect(HttpStatusCode.OK).Json["entry"]!["fields"]!;
        Points(en["related"]!["sys"], "/guide/only-en", "en");
        Assert.Equal("en", (string?)en["callToAction"]!["locale"]);
        // An expanded reference is its document (en's), at the URL nb's host serves it at (its fallback route), named as
        // nb's; its own URL is an alternate. In en, its own.
        var whole = (await host.Query.GetJson($"entries/{referrer}?site=hosts&locale=nb&select=related{{heading}}")).Expect(HttpStatusCode.OK).Json;
        var expanded = whole["fields"]!["related"]!;
        Assert.Equal("en", (string?)expanded["locale"]);
        Points(expanded["sys"], "/veiledning/only-en", "nb");
        Assert.Equal("""{"en":"/guide/only-en"}""", expanded["sys"]!["alternates"]!.ToJsonString());
        var wholeEn = (await host.Query.GetJson($"entries/{referrer}?site=hosts&locale=en&select=related{{heading}}")).Expect(HttpStatusCode.OK).Json;
        Points(wholeEn["fields"]!["related"]!["sys"], "/guide/only-en", "en");
        Assert.Equal("{}", wholeEn["fields"]!["related"]!["sys"]!["alternates"]!.ToJsonString());
        // The referrer itself, read in its own locale, names it too.
        Points(whole["sys"], "/lenker", "nb");

        // A listing in nb: its items from en's content are at nb's URLs too; nb's own at theirs.
        var listed = (await host.Query.GetJson("entries?site=hosts&type=article&locale=nb&select=heading&limit=50")).Expect(HttpStatusCode.OK);
        var items = listed.Json["items"]!.AsArray().ToDictionary(i => (string)i!["id"]!);
        Assert.Equal("en", (string?)items[only]!["locale"]);
        Points(items[only]!["sys"], "/veiledning/only-en", "nb");
        Points(items[deep]!["sys"], "/veiledning/only-en/deep", "nb");
        Points(items[guide]!["sys"], "/veiledning", "nb");
        Assert.Equal("""{"en":"/guide"}""", items[guide]!["sys"]!["alternates"]!.ToJsonString());
        Assert.Contains($"e:{only}", listed.Header("Cache-Tag")!.Split(','));
        // A page served at nb's fallback route names it as nb's, its canonical URL being en's.
        var servedOnly = (await host.Query.GetJson(Url("https://www.example.no/veiledning/only-en"))).Expect(HttpStatusCode.OK).Json;
        Points(servedOnly["entry"]!["sys"], "/veiledning/only-en", "nb");
        Assert.Equal("/guide/only-en", (string?)servedOnly["route"]!["canonical"]);
        Assert.Equal("en", (string?)servedOnly["route"]!["canonicalLocale"]);

        // Breadcrumbs of a page served from its fallback's content are nb's: its ancestors at nb's URLs, the en-only
        // parent at its fallback route.
        var served = (await host.Query.GetJson(Url("https://www.example.no/veiledning/only-en/deep"))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(deep, (string?)served["entry"]!["id"]);
        var crumbs = served["breadcrumbs"]!.AsArray();
        Assert.Equal([root, guide, only], crumbs.Select(c => (string?)c!["id"]));
        Assert.Equal(["Hjem", "Veiledning", "Only in English"], crumbs.Select(c => (string?)c!["sys"]!["title"]));
        Assert.Equal(["/", "/veiledning", "/veiledning/only-en"], crumbs.Select(c => (string?)c!["sys"]!["url"]));
        Assert.All(crumbs, c => Assert.Equal("nb", (string?)c!["sys"]!["locale"]));
        var enCrumbs = (await host.Query.GetJson(Url("https://www.example.com/guide/only-en/deep"))).Expect(HttpStatusCode.OK).Json["breadcrumbs"]!.AsArray();
        Assert.Equal(["/", "/guide", "/guide/only-en"], enCrumbs.Select(c => (string?)c!["sys"]!["url"]));
        Assert.All(enCrumbs, c => Assert.Equal("en", (string?)c!["sys"]!["locale"]));

        // GraphQL carries the same.
        var graph = (await host.Query.PostJson("graphql", new JsonObject
        {
            ["query"] = """
                { resolve(site: "hosts", path: "/lenker", locale: "nb") { ... on EntryRoute {
                    entry { ... on Article { related { sys { url locale } } callToAction { url locale } } }
                    breadcrumbs { url locale } } } }
                """,
        })).Expect(HttpStatusCode.OK).Json;
        Assert.Null(graph["errors"]);
        var resolved = graph["data"]!["resolve"]!;
        Assert.Equal("""{"url":"/veiledning/only-en","locale":"nb"}""", resolved["entry"]!["related"]!["sys"]!.ToJsonString());
        Assert.Equal("""{"url":"/veiledning/only-en#top","locale":"nb"}""", resolved["entry"]!["callToAction"]!.ToJsonString());
        Assert.Equal("""[{"url":"/","locale":"nb"}]""", resolved["breadcrumbs"]!.ToJsonString());
    }

    [Fact]
    public async Task A_page_served_from_its_fallbacks_content_links_to_the_reading_locales_urls()
    {
        await using var host = await Hosts.StartWithHostsAsync();
        var (author, root, guide) = await SeedAsync(host);
        var only = await Entries.CreateAndPublishAsync(host, Article("only-en", "Only in English", author, guide));
        // Live in en only, so nb's host serves en's document at nb's fallback route: its references are shaped from en's
        // document, but their URLs must be the ones nb's host serves (the guide's nb route, the en-only page's fallback).
        await Entries.CreateAndPublishAsync(host, Article("en-links", "English links", author, root, extra: new JsonObject
        {
            ["related"] = new JsonObject { ["id"] = only },
            ["callToAction"] = new JsonObject { ["kind"] = "internal", ["ref"] = guide },
        }));

        var nb = (await host.Query.GetJson(Url("https://www.example.no/en-links"))).Expect(HttpStatusCode.OK);
        var fields = nb.Json["entry"]!["fields"]!;
        Assert.Equal("en", (string?)nb.Json["entry"]!["locale"]);
        Assert.Equal("""{"title":"Only in English","url":"/veiledning/only-en","locale":"nb"}""", fields["related"]!["sys"]!.ToJsonString());
        Assert.Equal("/veiledning", (string?)fields["callToAction"]!["url"]);
        Assert.Equal("nb", (string?)fields["callToAction"]!["locale"]);
        Assert.Contains($"e:{only}", nb.Header("Cache-Tag")!.Split(','));
        Assert.Contains($"e:{guide}", nb.Header("Cache-Tag")!.Split(','));

        // In en the same page's references are en's.
        var en = (await host.Query.GetJson(Url("https://www.example.com/en-links"))).Expect(HttpStatusCode.OK).Json["entry"]!["fields"]!;
        Assert.Equal("""{"title":"Only in English","url":"/guide/only-en","locale":"en"}""", en["related"]!["sys"]!.ToJsonString());
        Assert.Equal("/guide", (string?)en["callToAction"]!["url"]);
        Assert.Equal("en", (string?)en["callToAction"]!["locale"]);
    }

    [Fact]
    public async Task A_reading_locales_url_is_shown_only_to_readers_who_see_what_it_serves()
    {
        await using var host = await Hosts.StartWithHostsAsync();
        var (author, root, guide) = await SeedAsync(host);
        // An en-only page below the guide (nb's host serves it at /veiledning/below), and an en-only page pointing at the
        // guide, which nb's host serves from en's content: its references are shaped from en's document.
        var below = await Entries.CreateAndPublishAsync(host, Article("below", "Below", author, guide));
        var pointer = await Entries.CreateAndPublishAsync(host, Article("pointer", "Pointer", author, root, extra: new JsonObject
        {
            ["related"] = new JsonObject { ["id"] = guide },
            ["callToAction"] = new JsonObject { ["kind"] = "internal", ["ref"] = guide },
        }));
        // The guide's nb variant is for members only; en's is public.
        await Database.ExecuteAsync(host, "UPDATE aronia.published_documents SET visibility = 'members' WHERE entry_id = $1::uuid AND locale = 'nb'", guide);
        var token = (string)(await host.Authoring.PostJson("tokens", new JsonObject { ["kind"] = "read", ["name"] = "Members", ["site"] = "hosts", ["groups"] = new JsonArray("members") }))
            .Expect(HttpStatusCode.Created).Json["secret"]!;
        void Member(HttpRequestMessage r) => r.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);

        // Anonymous: nb's path of the guide serves what the reader can't see, so the stub and the link carry the guide's
        // own URL (en's, on en's host), and nothing of nb's path leaks. The response still carries the guide's tag: nb's
        // variant becoming public (or its route moving) purges it.
        var anonymous = (await host.Query.GetJson(Url("https://www.example.no/pointer"))).Expect(HttpStatusCode.OK);
        var fields = anonymous.Json["entry"]!["fields"]!;
        Assert.Equal("""{"title":"Guide","url":"/guide","locale":"en"}""", fields["related"]!["sys"]!.ToJsonString());
        Assert.Equal("/guide", (string?)fields["callToAction"]!["url"]);
        Assert.Equal("en", (string?)fields["callToAction"]!["locale"]);
        Assert.DoesNotContain("veiledning", anonymous.Json.ToJsonString(), StringComparison.Ordinal);
        Assert.Contains($"e:{guide}", anonymous.Header("Cache-Tag")!.Split(','));
        Assert.False(anonymous.Response.Headers.CacheControl!.Private);
        // Expanded, the guide is en's document at its own URL.
        var expanded = (await host.Query.GetJson($"entries/{pointer}?site=hosts&locale=nb&select=related{{heading}}")).Expect(HttpStatusCode.OK).Json["fields"]!["related"]!;
        Assert.Equal("/guide", (string?)expanded["sys"]!["url"]);
        Assert.Equal("en", (string?)expanded["sys"]!["locale"]);
        // Breadcrumbs read in nb's chain leave the hidden ancestor out.
        var crumbs = (await host.Query.GetJson(Url("https://www.example.no/veiledning/below"))).Expect(HttpStatusCode.OK).Json["breadcrumbs"]!.AsArray();
        Assert.Equal([root], crumbs.Select(c => (string?)c!["id"]));

        // A member sees nb's variant: the reading locale's URLs, in a private response.
        var member = (await host.Query.GetJson(Url("https://www.example.no/pointer"), Member)).Expect(HttpStatusCode.OK);
        var memberFields = member.Json["entry"]!["fields"]!;
        Assert.Equal("""{"title":"Guide","url":"/veiledning","locale":"nb"}""", memberFields["related"]!["sys"]!.ToJsonString());
        Assert.Equal("/veiledning", (string?)memberFields["callToAction"]!["url"]);
        Assert.Equal("nb", (string?)memberFields["callToAction"]!["locale"]);
        Assert.True(member.Response.Headers.CacheControl!.Private);
        var memberExpanded = (await host.Query.GetJson($"entries/{pointer}?site=hosts&locale=nb&select=related{{heading}}", Member)).Expect(HttpStatusCode.OK).Json["fields"]!["related"]!;
        Assert.Equal("/veiledning", (string?)memberExpanded["sys"]!["url"]);
        Assert.Equal("nb", (string?)memberExpanded["sys"]!["locale"]);
        var memberCrumbs = (await host.Query.GetJson(Url("https://www.example.no/veiledning/below"), Member)).Expect(HttpStatusCode.OK).Json["breadcrumbs"]!.AsArray();
        Assert.Equal([root, guide], memberCrumbs.Select(c => (string?)c!["id"]));
        Assert.Equal(["/", "/veiledning"], memberCrumbs.Select(c => (string?)c!["sys"]!["url"]));
    }

    [Fact]
    public async Task Route_history_and_manual_redirects_are_per_locale_and_redirects_carry_it()
    {
        await using var host = await Hosts.StartWithHostsAsync();
        var (author, root, guide) = await SeedAsync(host);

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

        // A redirect on nb's host can point at a page live only in nb, and not at one its locale's chain can't reach.
        var onlyNb = await Entries.CreateAsync(host, Article("bare-norsk", "Bare norsk", author, root));
        await AddNbAsync(host, onlyNb, "bare-norsk", "Bare norsk");
        (await host.Authoring.PostJson($"entries/{onlyNb}/unpublish", new JsonObject { ["locales"] = new JsonArray("en") })).Expect(HttpStatusCode.OK);
        await Entries.CreateAndPublishAsync(host, Redirect("/gammel", "nb", new JsonObject { ["kind"] = "internal", ["ref"] = onlyNb }));
        var onlyNbRedirect = (await host.Query.GetJson(Url("https://www.example.no/gammel"))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("/bare-norsk", (string?)onlyNbRedirect["location"]);
        var wrongLocale = await Entries.CreateAsync(host, Redirect("/gammel-en", "en", new JsonObject { ["kind"] = "internal", ["ref"] = onlyNb }));
        (await host.Authoring.PostJson($"entries/{wrongLocale}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "requiredRefNotLive");

        // A redirect that doesn't say its locale is refused for that, also when its target goes down with it.
        var changeset = await Cs.CreateAsync(host);
        var unnamed = Redirect("/uten", "nb", new JsonObject { ["kind"] = "internal", ["ref"] = guide }).With("changeset", changeset);
        unnamed["fields"]!.AsObject().Remove("fromLocale");
        await Entries.CreateAsync(host, unnamed);
        (await host.Authoring.PostJson($"entries/{guide}/unpublish", new JsonObject { ["locales"] = new JsonArray("en"), ["changeset"] = changeset })).Expect(HttpStatusCode.OK);
        var validated = (await host.Authoring.PostJson($"changesets/{changeset}/validate")).Expect(HttpStatusCode.OK).Json;
        Assert.Contains("fromLocale", validated.ToJsonString(), StringComparison.Ordinal);
        Assert.DoesNotContain("\"referenced\"", validated.ToJsonString(), StringComparison.Ordinal);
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
