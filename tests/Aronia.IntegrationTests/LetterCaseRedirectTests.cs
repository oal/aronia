using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Reading;
using Aronia.Testing;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>
/// A path that matches nothing exactly, but matches an address when letter case is ignored, answers a permanent redirect
/// to that address (docs/spec/06-api.md#resolve). Exact routes, manual redirects and gone answers win first.
/// </summary>
public sealed class LetterCaseRedirectTests
{
    private static JsonObject Redirect(string from, JsonObject to, int? status = null, string site = "main") => new()
    {
        ["type"] = "redirect",
        ["site"] = site,
        ["fields"] = new JsonObject { ["from"] = from, ["to"] = to, ["status"] = status },
    };

    private static JsonObject To(string entry) => new() { ["kind"] = "internal", ["ref"] = entry };

    private static JsonObject Href(string href) => new() { ["kind"] = "external", ["href"] = href };

    private static JsonObject Gone(string from, string site = "main") => new()
    {
        ["type"] = "redirect",
        ["site"] = site,
        ["fields"] = new JsonObject { ["from"] = from, ["status"] = 410 },
    };

    private static string Url(string url) => "resolve?url=" + Uri.EscapeDataString(url);

    [Fact]
    public async Task A_wrong_case_path_redirects_permanently_to_the_page_s_canonical_address_on_every_surface()
    {
        await using var host = await Hosts.StartAsync(new Dictionary<string, string?> { ["Aronia:Sites:main:Origin"] = "https://www.example.com" });
        var root = await Routes.PageAsync(host, "home");
        var about = await Routes.PageAsync(host, "about", root);

        // The exact address still serves the page, without the route tag a redirect carries.
        var exact = (await Routes.ResolveAsync(host, "/about")).Expect(HttpStatusCode.OK);
        Assert.Equal((about, "entry"), ((string?)exact.Json["entry"]!["id"], (string?)exact.Json["kind"]));
        Assert.DoesNotContain("r:main:en", exact.Header("Cache-Tag")!.Split(','));

        foreach (var path in new[] { "/About", "/ABOUT", "/aBoUt", "/About/", "/About?x=1", "/%41bout", "/Ab%6Fut" })
        {
            var reply = (await Routes.ResolveAsync(host, path)).Expect(HttpStatusCode.OK);
            Assert.Equal(("redirect", "/about", 301, "en", (string?)null), ((string?)reply.Json["kind"], (string?)reply.Json["location"], (int?)reply.Json["status"],
                (string?)reply.Json["locale"], (string?)reply.Json["entry"]));
            var tags = reply.Header("Cache-Tag")!.Split(',');
            Assert.Contains("r:main:en", tags);
            Assert.Contains($"e:{about}", tags);
        }
        // Decoding once before the case is read: a lower-case escape of a lower-case letter is the exact page.
        Assert.Equal(about, await Routes.EntryAtAsync(host, "/a%62out"));
        Assert.Equal(about, await Routes.EntryAtAsync(host, "/about/"));

        // resolve?url=, batch, GraphQL and the typed reads all get the same redirect.
        var byUrl = (await host.Query.GetJson(Url("https://www.example.com/About?q=1"))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(("/about", 301), ((string?)byUrl["location"], (int?)byUrl["status"]));
        var batch = (await host.Query.PostJson("batch", new JsonObject { ["r"] = new JsonObject { ["resolve"] = new JsonObject { ["site"] = "main", ["path"] = "/About" } } })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(("/about", 301), ((string?)batch["r"]!["location"], (int?)batch["r"]!["status"]));
        var graph = (await host.Query.PostJson("graphql", new JsonObject
        {
            ["query"] = "query { resolve(site: \"main\", path: \"/About\") { ... on Redirect { location status } } }",
        })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(("/about", 301), ((string?)graph["data"]!["resolve"]!["location"], (int?)graph["data"]!["resolve"]!["status"]));
        var readers = host.Services.GetRequiredService<SiteReaders>();
        var site = await readers.OpenAsync(new ReadRequest { Site = "main" }, null, TestContext.Current.CancellationToken);
        var typed = Assert.IsType<ResolvedRedirect>(await site.ResolveAsync("/About", TestContext.Current.CancellationToken));
        Assert.Equal(("/about", 301, "en"), (typed.Location, typed.Status, typed.Locale));
    }

    [Fact]
    public async Task Exact_routes_and_redirects_win_and_the_lower_lookup_follows_redirects_and_gone()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var about = await Routes.PageAsync(host, "about", root);
        var legacy = await Routes.PageAsync(host, "legacy", root);
        await Entries.CreateAndPublishAsync(host, Redirect("/About", Href("https://example.org/editor")));
        await Entries.CreateAndPublishAsync(host, Redirect("/old", Href("/new"), 302));
        await Entries.CreateAndPublishAsync(host, Gone("/closed"));
        await Entries.CreateAndPublishAsync(host, Redirect("/Upper", Href("https://example.org/upper")));
        await Entries.CreateAndPublishAsync(host, Redirect("/oldest/*", Href("/new")));
        (await Routes.SlugAsync(host, legacy, "brand-new")).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(host, legacy);

        // An exact manual redirect at the other case wins; another case of the page's address still goes to the page.
        Assert.Equal(("https://example.org/editor", 301), await Routes.RedirectAsync(host, "/About"));
        Assert.Equal(("/about", 301), await Routes.RedirectAsync(host, "/ABOUT"));

        // The second lookup is the same lookup: it follows a manual redirect with its status, and a gone answer.
        Assert.Equal(("/new", 302), await Routes.RedirectAsync(host, "/OLD"));
        Assert.Equal(("/new", 302), await Routes.RedirectAsync(host, "/Old?x=1"));
        Assert.Equal("gone", (string?)(await Routes.ResolveAsync(host, "/Closed")).Expect(HttpStatusCode.OK).Json["kind"]);
        Assert.Equal("gone", (string?)(await Routes.ResolveAsync(host, "/CLOSED")).Expect(HttpStatusCode.OK).Json["kind"]);

        // A page's earlier address leads straight to where it is now, in one redirect.
        Assert.Equal(("/brand-new", 301), await Routes.RedirectAsync(host, "/Legacy"));

        // A prefix redirect found in another letter case keeps the rest in the lower-cased spelling (encoding as written).
        Assert.Equal(("/new/a%3Fb", 301), await Routes.RedirectAsync(host, "/OLDEST/A%3Fb"));

        // A stored address with upper case is only found as written: it is not folded for the lookup.
        Assert.Equal(("https://example.org/upper", 301), await Routes.RedirectAsync(host, "/Upper"));
        (await Routes.ResolveAsync(host, "/upper")).Problem(HttpStatusCode.NotFound, "not_found", "route");
        (await Routes.ResolveAsync(host, "/UPPER")).Problem(HttpStatusCode.NotFound, "not_found", "route");

        // Beyond ASCII, both providers fold in C# with the invariant culture, after decoding once; an encoded slash or a
        // byte that isn't UTF-8 stays as it is.
        await Entries.CreateAndPublishAsync(host, Redirect("/blåbær", Href("/berries")));
        Assert.Equal(("/berries", 301), await Routes.RedirectAsync(host, "/BL%C3%85B%C3%86R"));
        Assert.Equal(("/berries", 301), await Routes.RedirectAsync(host, "/BlåBær"));
        await Entries.CreateAndPublishAsync(host, Redirect("/enc%2Foded", Href("/slash")));
        Assert.Equal(("/slash", 301), await Routes.RedirectAsync(host, "/ENC%2FODED"));
        await Entries.CreateAndPublishAsync(host, Redirect("/å%FF", Href("/bad")));
        Assert.Equal(("/bad", 301), await Routes.RedirectAsync(host, "/%C3%85%FF"));
    }

    [Fact]
    public async Task A_manual_redirect_cant_loop_by_changing_only_letter_case()
    {
        await using var host = await Routes.StartAsync();
        await Routes.PageAsync(host, "home");
        var self = await Entries.CreateAsync(host, Redirect("/loop-self", Href("/LOOP-SELF")));
        (await host.Authoring.PostJson($"entries/{self}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "redirectLoop");
        await Entries.CreateAndPublishAsync(host, Redirect("/loop-first", Href("/LOOP-SECOND")));
        var second = await Entries.CreateAsync(host, Redirect("/loop-second", Href("/LOOP-FIRST")));
        (await host.Authoring.PostJson($"entries/{second}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "redirectLoop");
    }

    [Fact]
    public async Task A_wrong_case_miss_is_tagged_so_publishing_at_the_address_purges_it()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");

        var miss = await Routes.ResolveAsync(host, "/NoSuch");
        miss.Problem(HttpStatusCode.NotFound, "not_found", "route");
        Assert.Contains("r:main:en", miss.Header("Cache-Tag")!.Split(','));

        await Routes.PageAsync(host, "nosuch", root);
        Assert.Equal(("/nosuch", 301), await Routes.RedirectAsync(host, "/NoSuch"));

        // With locale prefixes the lower-cased path names another locale's address too, so both locales' tags are on the miss.
        var docsMiss = await Routes.ResolveAsync(host, "/NB/NoSuch", "docs");
        docsMiss.Problem(HttpStatusCode.NotFound, "not_found", "route");
        var tags = docsMiss.Header("Cache-Tag")!.Split(',');
        Assert.Contains("r:docs:en", tags);
        Assert.Contains("r:docs:nb", tags);
        Assert.Contains("/NB/NoSuch", (string?)docsMiss.Json["detail"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Letter_case_lookups_follow_locale_prefixes_fallback_routes_and_hosts()
    {
        await using var host = await Routes.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        async Task<(string Root, string Guide)> Seed(string site)
        {
            var root = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Home", author).With("site", site));
            var guide = await Entries.CreateAndPublishAsync(host, Entries.Article("guide", "Guide", author, root).With("site", site));
            return (root, guide);
        }
        var (_, docsGuide) = await Seed("docs");
        var (redirectingRoot, redirectingGuide) = await Seed("redirecting");
        var (canonicalRoot, canonicalGuide) = await Seed("canonical");
        _ = (docsGuide, redirectingRoot, canonicalRoot);

        // With a locale prefix, the folded path names the locale.
        Assert.Equal(("/en/guide", 301), await Routes.RedirectAsync(host, "/EN/Guide", "docs"));
        Assert.Equal("en", (string?)(await Routes.ResolveAsync(host, "/EN/Guide", "docs")).Expect(HttpStatusCode.OK).Json["locale"]);

        // Fallback in redirect mode and in canonical mode: the wrong case answers a permanent redirect to the fallback's URL,
        // where the exact address still redirects with 302 or serves the fallback's content.
        Assert.Equal(("/en/guide", 302), await Routes.RedirectAsync(host, "/nb/guide", "redirecting"));
        Assert.Equal(("/en/guide", 301), await Routes.RedirectAsync(host, "/NB/Guide", "redirecting"));
        Assert.Equal(301, (int?)(await Routes.ResolveAsync(host, "/NB/Guide", "redirecting")).Expect(HttpStatusCode.OK).Json["status"]);
        var exactCanonical = (await Routes.ResolveAsync(host, "/nb/guide", "canonical")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(("entry", canonicalGuide), ((string?)exactCanonical["kind"], (string?)exactCanonical["entry"]!["id"]));
        Assert.Equal("/guide", (string?)exactCanonical["route"]!["canonical"]);
        Assert.Equal(("/guide", 301), await Routes.RedirectAsync(host, "/NB/Guide", "canonical"));
        _ = redirectingGuide;

        // A path whose page is gone from route history still answers 404 gone, with its route tag.
        (await Routes.ResolveAsync(host, "/EN/Missing", "docs")).Problem(HttpStatusCode.NotFound, "not_found", "route");
    }

    [Fact]
    public async Task A_host_per_locale_site_finds_the_path_in_the_locale_the_host_or_query_names()
    {
        await using var host = await Hosts.StartWithHostsAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var root = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Home", author).With("site", "hosts"));
        var guide = await Entries.CreateAndPublishAsync(host, Entries.Article("guide", "Guide", author, root).With("site", "hosts"));
        (await host.Authoring.PostJson($"entries/{root}/locales", new JsonObject
        {
            ["locale"] = "nb", ["fields"] = new JsonObject { ["slug"] = "hjem", ["heading"] = "Hjem" },
        })).Expect(HttpStatusCode.Created);
        await Routes.PublishAsync(host, root);
        var nb = await Entries.CreateAsync(host, Entries.Article("veiledning", "Veiledning", author, root).With("site", "hosts"));
        (await host.Authoring.PostJson($"entries/{nb}/locales", new JsonObject
        {
            ["locale"] = "nb", ["fields"] = new JsonObject { ["slug"] = "veiledning", ["heading"] = "Veiledning" },
        })).Expect(HttpStatusCode.Created);
        await Routes.PublishAsync(host, nb);
        _ = guide;

        var en = (await host.Query.GetJson("sites/hosts/resolve?path=/Guide&locale=en")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(("/guide", 301, "en"), ((string?)en["location"], (int?)en["status"], (string?)en["locale"]));
        var nbByPath = (await host.Query.GetJson("sites/hosts/resolve?path=/VEILEDNING&locale=nb")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(("/veiledning", 301, "nb"), ((string?)nbByPath["location"], (int?)nbByPath["status"], (string?)nbByPath["locale"]));
        // By URL the host names the locale, and a redirect to another locale's URL says which.
        var nbByUrl = (await host.Query.GetJson(Url("https://www.example.no/VEILEDNING"))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(("/veiledning", 301, "nb"), ((string?)nbByUrl["location"], (int?)nbByUrl["status"], (string?)nbByUrl["locale"]));
        (await host.Query.GetJson("sites/hosts/resolve?path=/Guide")).Problem(HttpStatusCode.BadRequest, "usage", "missingLocale");
        _ = nb;
    }

    [Fact]
    public async Task A_preview_stack_redirects_a_wrong_case_address_to_where_the_page_is_in_the_stack()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var about = await Routes.PageAsync(host, "about", root);
        (await Routes.SlugAsync(host, about, "about-us")).Expect(HttpStatusCode.OK);
        var draft = Entries.LandingPage("draft-page", "Draft", site: "main", parent: root);
        var draftId = (await host.Authoring.PostJson("entries", draft)).Expect(HttpStatusCode.Created).Json;
        var token = await PreviewTests.PreviewTokenAsync(host, "main", shared: true);

        var moved = await host.Query.GetJson("sites/main/resolve?path=/About", PreviewTests.With(token));
        moved.Expect(HttpStatusCode.OK);
        Assert.Equal(("/about-us", 301), ((string?)moved.Json["location"], (int?)moved.Json["status"]));
        var draftPage = await host.Query.GetJson("sites/main/resolve?path=/Draft-Page", PreviewTests.With(token));
        draftPage.Expect(HttpStatusCode.OK);
        Assert.Equal(("/draft-page", 301), ((string?)draftPage.Json["location"], (int?)draftPage.Json["status"]));
        Assert.Equal((string?)draftId["entry"]!["id"], (string?)(await host.Query.GetJson("sites/main/resolve?path=/draft-page", PreviewTests.With(token))).Expect(HttpStatusCode.OK).Json["entry"]!["id"]);
        // Without the preview token the published address is still found.
        Assert.Equal(("/about", 301), await Routes.RedirectAsync(host, "/About"));
    }

    [Fact]
    public async Task Redirects_check_says_why_a_wrong_case_address_redirects_without_an_entry_behind_a_page()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var about = await Routes.PageAsync(host, "about", root);
        var redirect = await Entries.CreateAndPublishAsync(host, Redirect("/old", Href("/new")));

        async Task<JsonObject> CheckAsync(string address) =>
            (await host.Authoring.GetJson("redirects/check?site=main&address=" + Uri.EscapeDataString(address))).Expect(HttpStatusCode.OK).Json;

        var pageCheck = await CheckAsync("/About");
        Assert.Equal("page", (string?)pageCheck["outcome"]);
        var pageStep = pageCheck["steps"]![0]!["redirect"]!;
        Assert.Equal(("letterCase", "/about", 301, "/about"), ((string?)pageStep["origin"], (string?)pageStep["from"], (int?)pageStep["status"], (string?)pageStep["location"]));
        Assert.Null(pageStep["entry"]);
        Assert.Null(pageStep["movedAt"]);
        Assert.Null(pageStep["expiresAt"]);
        Assert.Equal(about, (string?)pageCheck["steps"]![1]!["page"]!["id"]);
        Assert.Equal("/About (letterCase 301) > /about: page",
            string.Join(" > ", pageCheck["steps"]!.AsArray().Select(s => s!["redirect"] is { } r ? $"{s["address"]} ({r["origin"]} {r["status"]})" : (string)s["address"]!)) + ": " + (string?)pageCheck["outcome"]);

        var redirectCheck = await CheckAsync("/OLD");
        Assert.Equal("nothing", (string?)redirectCheck["outcome"]);
        var redirectStep = redirectCheck["steps"]![0]!["redirect"]!;
        Assert.Equal(("letterCase", "/old", 301, "/new", redirect), ((string?)redirectStep["origin"], (string?)redirectStep["from"], (int?)redirectStep["status"],
            (string?)redirectStep["location"], (string?)redirectStep["entry"]!["id"]));
    }

    [Fact]
    public async Task A_normal_hit_costs_no_more_round_trips_and_an_upper_case_miss_one_more_lookup()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Counts round trips to a server; the statements are the same on both.");
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        await Routes.PageAsync(host, "about", root);

        // Warm the kept plans.
        await Routes.ResolveAsync(host, "/about");
        await Routes.ResolveAsync(host, "/nothing");
        var exact = await DerivedDraftRouteTests.RoundTripsAsync(host, () => Routes.ResolveAsync(host, "/about"));
        var exactAgain = await DerivedDraftRouteTests.RoundTripsAsync(host, () => Routes.ResolveAsync(host, "/about"));
        Assert.Equal(exact, exactAgain);
        var lowerMiss = await DerivedDraftRouteTests.RoundTripsAsync(host, () => Routes.ResolveAsync(host, "/nothing"));
        var upperMiss = await DerivedDraftRouteTests.RoundTripsAsync(host, () => Routes.ResolveAsync(host, "/Nothing"));
        var upperHit = await DerivedDraftRouteTests.RoundTripsAsync(host, () => Routes.ResolveAsync(host, "/About"));
        // Npgsql round trips (a batch counts once) and the queries they carry, excluding the per-batch set_config:
        // a page: 3 trips and 5 queries, unchanged;
        // a lower-case 404: 3 trips and 4 indexed route queries;
        // an upper-case 404: the same lookup twice, 6 trips and 8 queries;
        // an upper-case page: the miss (3 trips, 4 queries) and the canonical route (1), 4 trips and 5 queries.
        Assert.Equal(3, exact);
        Assert.Equal(3, lowerMiss);
        Assert.Equal(6, upperMiss);
        Assert.Equal(4, upperHit);
    }
}
