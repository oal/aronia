using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Hosting;
using Aronia.Operations.Changesets;
using Aronia.Problems;
using Aronia.Storage;
using Aronia.Testing;
using Aronia.TestModel;
using Aronia.Operations;

namespace Aronia.IntegrationTests;

/// <summary>
/// Addresses of the CMS on a host name it shares with a site (M19-C, docs/spec/03-content-model.md#reserved-addresses-m19): no
/// way of publishing puts a page or a manual redirect there, and nothing is reserved where the CMS has a host name of its own.
/// </summary>
public sealed class ReservedAddressTests
{
    private static readonly Dictionary<string, string?> Apart = new()
    {
        ["Aronia:Sites:main:Origin"] = "https://www.example.com",
        ["Aronia:Sites:docs:Origin"] = "https://docs.example.com",
        ["Aronia:Admin:Origin"] = "https://cms.example.com",
    };

    private static readonly Dictionary<string, string?> Shared = new(Apart) { ["Aronia:Admin:Origin"] = "https://www.example.com" };

    private static readonly Dictionary<string, string?> HostsWithSharedNb = new()
    {
        ["Aronia:Sites:hosts:Locales:en:Origin"] = "https://www.example.com",
        ["Aronia:Sites:hosts:Locales:nb:Origin"] = "https://www.example.no",
        ["Aronia:Admin:Origin"] = "https://www.example.no",
    };

    private static readonly Dictionary<string, string?> HostsWithApartNb = new(HostsWithSharedNb) { ["Aronia:Admin:Origin"] = "https://cms.example.com" };

    private static Task<AroniaTestHost> StartAsync(Dictionary<string, string?> configuration) =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>(), configuration: configuration);

    private static JsonNode Refused(Reply reply, string path, string? host = "www.example.com")
    {
        var problem = reply.Problem(HttpStatusCode.UnprocessableEntity, "validation", "addressReserved");
        Assert.Equal(path, (string?)problem["path"]);
        Assert.Equal(host, (string?)problem["sharedHostName"]);
        return problem;
    }

    [Fact]
    public async Task A_page_cant_be_published_at_an_address_of_the_cms_where_they_share_a_host_name()
    {
        await using var host = await StartAsync(Shared);
        var root = await Routes.PageAsync(host, "home");
        foreach (var slug in new[] { "admin", "api", "auth", "oauth", "mcp" })
        {
            var page = await Entries.CreateAsync(host, Entries.LandingPage(slug, parent: root).With("site", "main"));
            var problem = Refused(await host.Authoring.PostJson($"entries/{page}/publish"), "/" + slug);
            Assert.Equal(page, (string?)problem["entry"]);
            Assert.Equal("/" + slug, (string?)problem["reserved"]);
            Assert.Equal("/fields/slug", (string?)problem["errors"]![0]!["pointer"]);
            Assert.Contains("www.example.com", (string?)problem["detail"]);
            Refused(await host.Authoring.PostJson($"entries/{page}/publish?dryRun=true"), "/" + slug);
        }
        // A proxy in front of another front end leaves the host's health checks out, so that address is the site's.
        await Routes.PageAsync(host, "health", root);
        // Only the first segment counts, and only whole.
        await Routes.PageAsync(host, "administration", root);
        var about = await Routes.PageAsync(host, "about", root);
        await Routes.PageAsync(host, "admin", about);
        // The other site has a host name of its own.
        var docs = await Routes.PageAsync(host, "home", site: "docs");
        await Routes.PageAsync(host, "admin", docs, "docs");
    }

    [Fact]
    public async Task Every_way_of_publishing_refuses_it()
    {
        await using var host = await StartAsync(Shared);
        var root = await Routes.PageAsync(host, "home");
        var about = await Routes.PageAsync(host, "about", root);

        // A changeset: validated, dry run, published and scheduled.
        var cs = await Cs.CreateAsync(host);
        await Entries.CreateAsync(host, Entries.LandingPage("admin", parent: root).With("site", "main").With("changeset", cs));
        var validation = (await host.Authoring.PostJson($"changesets/{cs}/validate")).Expect(HttpStatusCode.OK).Json;
        Assert.False((bool)validation["valid"]!);
        Assert.Equal("addressReserved", (string?)validation["problem"]!["reason"]);
        Refused(await host.Authoring.PostJson($"changesets/{cs}/publish?dryRun=true"), "/admin");
        Refused(await host.Authoring.PostJson($"changesets/{cs}/publish"), "/admin");
        Refused(await host.Authoring.PostJson($"changesets/{cs}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddHours(1).ToString("O") }), "/admin");

        // A plan that publishes.
        var plan = JsonNode.Parse($$"""
            { "version": 1, "namespace": "{{Guid.NewGuid()}}", "publish": true, "steps": [
              { "create": "landingPage", "key": "api", "site": "main", "parent": "{{root}}", "fields": {{Entries.LandingPage("api")["fields"]!.ToJsonString()}} } ] }
            """)!;
        Refused(await host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = plan }), "/api");

        // A new slug, and a move to the top of the site, with the pages below.
        (await Routes.SlugAsync(host, about, "mcp")).Expect(HttpStatusCode.OK);
        Refused(await host.Authoring.PostJson($"entries/{about}/publish"), "/mcp");
        (await Routes.SlugAsync(host, about, "about")).Expect(HttpStatusCode.OK);
        var deep = await Routes.PageAsync(host, "api", about);
        Refused(await host.Authoring.PostConfirmed($"entries/{deep}/move", new JsonObject { ["parent"] = root }), "/api");
        Assert.Equal(deep, await Routes.EntryAtAsync(host, "/about/api"));

        // Manual redirects, also of everything below.
        JsonObject Redirect(string from) => new()
        {
            ["type"] = "redirect", ["site"] = "main",
            ["fields"] = new JsonObject { ["from"] = from, ["to"] = new JsonObject { ["kind"] = "external", ["href"] = "https://example.org/" } },
        };
        foreach (var from in new[] { "/admin", "/Admin/old", "/.well-known/security.txt", "/oauth/*", "/__aronia/x" })
        {
            var redirect = await Entries.CreateAsync(host, Redirect(from));
            var problem = (await host.Authoring.PostJson($"entries/{redirect}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "addressReserved");
            Assert.Equal("/fields/from", (string?)problem["errors"]![0]!["pointer"]);
        }
    }

    [Fact]
    public async Task With_a_host_name_of_its_own_for_the_cms_only_the_front_ends_address_is_reserved()
    {
        await using var host = await StartAsync(Apart);
        var root = await Routes.PageAsync(host, "home");
        var page = await Routes.PageAsync(host, "admin", root);
        Assert.Equal(page, await Routes.EntryAtAsync(host, "/admin"));
        var redirect = await Entries.CreateAsync(host, new JsonObject
        {
            ["type"] = "redirect", ["site"] = "main",
            ["fields"] = new JsonObject { ["from"] = "/__aronia/old", ["to"] = new JsonObject { ["kind"] = "external", ["href"] = "https://example.org/" } },
        });
        Refused(await host.Authoring.PostJson($"entries/{redirect}/publish"), "/__aronia/old", host: null);
    }

    [Fact]
    public async Task The_issuers_name_is_the_cms_s_too_where_the_admin_has_another()
    {
        await using var host = await StartAsync(new(Apart) { ["Aronia:Identity:Issuer"] = "https://www.example.com" });
        var root = await Routes.PageAsync(host, "home");
        var page = await Entries.CreateAsync(host, Entries.LandingPage("oauth", parent: root).With("site", "main"));
        var problem = Refused(await host.Authoring.PostJson($"entries/{page}/publish"), "/oauth");
        Assert.Contains("Aronia:Admin:Origin and Aronia:Identity:Issuer", (string?)problem["hint"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_page_that_was_there_first_stays_until_it_is_published_again()
    {
        var host = await StartAsync(Apart);
        var root = await Routes.PageAsync(host, "home");
        var page = await Routes.PageAsync(host, "admin", root);
        var child = await Routes.PageAsync(host, "below", page);

        await using var shared = await host.RestartAsync(new Dictionary<string, string?> { ["Aronia:Admin:Origin"] = "https://www.example.com" });
        Assert.Equal(page, await Routes.EntryAtAsync(shared, "/admin"));
        (await shared.Authoring.PatchJson($"entries/{child}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "New" } })).Expect(HttpStatusCode.OK);
        Refused(await shared.Authoring.PostJson($"entries/{child}/publish?dryRun=true"), "/admin/below");
        (await shared.Authoring.PatchJson($"entries/{page}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "New" } })).Expect(HttpStatusCode.OK);
        Refused(await shared.Authoring.PostJson($"entries/{page}/publish"), "/admin");
        // aronia doctor's findings.
        var addresses = (await shared.Authoring.GetJson("status")).Expect(HttpStatusCode.OK).Json["addresses"]!;
        Assert.Equal(("main", "www.example.com"), ((string?)addresses["shared"]!.AsArray().Single()!["site"], (string?)addresses["shared"]![0]!["hostName"]));
        Assert.Equal([$"{page} /admin /admin", $"{child} /admin/below /admin"], addresses["reserved"]!.AsArray().Select(p => $"{p!["entry"]} {p["path"]} {p["address"]}"));
        // Others publish, it can be taken down, and it can move away with what is below it.
        await Routes.PageAsync(shared, "news", root);
        (await Routes.SlugAsync(shared, page, "administration")).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(shared, page);
        Assert.Equal(child, await Routes.EntryAtAsync(shared, "/administration/below"));
        (await shared.Authoring.PostJson($"entries/{child}/unpublish")).Expect(HttpStatusCode.OK);
    }

    /// <summary>A changeset scheduled before the CMS shared the site's host name fails when it comes due, keeping its drafts.</summary>
    [Fact]
    public async Task A_scheduled_changeset_with_a_page_at_a_reserved_address_fails_when_due()
    {
        var host = await StartAsync(Apart);
        var root = await Routes.PageAsync(host, "home");
        var cs = await Cs.CreateAsync(host);
        var page = await Entries.CreateAsync(host, Entries.LandingPage("admin", parent: root).With("site", "main").With("changeset", cs));
        (await host.Authoring.PostJson($"changesets/{cs}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddHours(1).ToString("O") })).Expect(HttpStatusCode.OK);

        await using var shared = await host.RestartAsync(new Dictionary<string, string?> { ["Aronia:Admin:Origin"] = "https://www.example.com" });
        shared.Clock.Advance(TimeSpan.FromHours(2));
        Assert.Equal(1, await shared.Services.GetRequiredService<DueWorkPublisher>().RunDueAsync(TestContext.Current.CancellationToken));

        var view = await Cs.GetAsync(shared, cs);
        Assert.Equal("failed", (string?)view["state"]);
        Assert.Equal("addressReserved", (string?)view["failure"]!["reason"]);
        Assert.Null(await Routes.EntryAtAsync(shared, "/admin"));
        Assert.Equal(1, await Database.ScalarAsync(shared, "SELECT count(*) FROM aronia.drafts WHERE entry_id = $1", Guid.Parse(page)));
    }

    private static Action<JsonObject> ProductsAt(string literal) => m =>
        SchemaPlanTests.Type(m, "product")["route"]!["tokens"] = new JsonArray($"literal:{literal}", "ref:category:slug", "slug");

    private static Task<string> CategoryAsync(AroniaTestHost host) =>
        Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "category", ["fields"] = new JsonObject { ["name"] = "Bikes", ["slug"] = "bikes" } });

    private static JsonObject Product(string category) =>
        new() { ["type"] = "product", ["site"] = "main", ["fields"] = new JsonObject { ["slug"] = "x", ["name"] = "X", ["category"] = category } };

    private static async Task<ProblemException> PlanRefusedAsync(AroniaTestHost host, Action<JsonObject> model)
    {
        EditedModel.Use(model);
        return Assert.IsType<ProblemException>((await Assert.ThrowsAsync<AroniaStartupException>(host.StartReplicaAsync)).InnerException);
    }

    /// <summary>A plan whose new pattern puts live pages at a reserved address is refused, and nothing moves.</summary>
    [Fact]
    public async Task A_plan_that_moves_live_pages_to_a_reserved_address_is_refused()
    {
        EditedModel.Use(ProductsAt("products"));
        await using var host = await EditedModel.StartAsync(Shared);
        var product = await Entries.CreateAndPublishAsync(host, Product(await CategoryAsync(host)));

        var refused = await PlanRefusedAsync(host, ProductsAt("api"));

        Assert.Equal("addressReserved", refused.Problem.Reason);
        Assert.Equal(product, await Routes.EntryAtAsync(host, "/products/bikes/x"));
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.schema_revisions"));
    }

    private static Action<JsonObject> StoriesAt(string literal) => m =>
        SchemaPlanTests.Type(m, "story")["route"]!["tokens"] = new JsonArray($"literal:{literal}", "slug");

    /// <summary>
    /// A host-per-locale site whose nb host the CMS shares: a plan whose new pattern moves a live page's nb fallback route
    /// onto a reserved address (<c>/news/x</c> to <c>/api/x</c>) is refused, though the plan publishes no part and moves no
    /// page.
    /// </summary>
    [Fact]
    public async Task A_plan_that_moves_a_live_pages_fallback_route_to_a_reserved_address_is_refused()
    {
        EditedModel.Use(StoriesAt("news"));
        await using var host = await AroniaTestHost.StartAsync<EditedModel>(cms => cms.AddSite<HostsSite>(), configuration: HostsWithSharedNb);
        var story = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "story",
            ["site"] = "hosts",
            ["locale"] = "en",
            ["fields"] = new JsonObject { ["slug"] = "x", ["heading"] = "News", ["publishedOn"] = "2027-03-01" },
        });
        // Live in en only: in nb the page is served at its fallback route /news/x.
        Assert.Equal(story, (string?)(await host.Query.GetJson("sites/hosts/resolve?path=/news/x&locale=nb")).Expect(HttpStatusCode.OK).Json["entry"]!["id"]);

        var refused = await PlanRefusedAsync(host, StoriesAt("api"));

        Assert.Equal("addressReserved", refused.Problem.Reason);
        Assert.Equal("/api/x", (string?)refused.Problem.Extensions?["path"]);
        Assert.Equal("nb", (string?)refused.Problem.Extensions?["locale"]);
        Assert.Equal(story, (string?)(await host.Query.GetJson("sites/hosts/resolve?path=/news/x&locale=nb")).Expect(HttpStatusCode.OK).Json["entry"]!["id"]);
        (await host.Query.GetJson("sites/hosts/resolve?path=/api/x&locale=nb")).Expect(HttpStatusCode.NotFound);
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.schema_revisions"));
    }

    /// <summary>
    /// Taking down a locale of a page live there moves its canonical route to a fallback at the same address, which the
    /// page already had: where that address is the CMS's, the take-down is allowed.
    /// </summary>
    [Fact]
    public async Task Taking_down_a_locale_whose_fallback_is_at_the_same_reserved_address_is_allowed()
    {
        EditedModel.Use(StoriesAt("api"));
        await using var host = await AroniaTestHost.StartAsync<EditedModel>(cms => cms.AddSite<HostsSite>(), configuration: HostsWithApartNb);
        var story = await Entries.CreateAsync(host, new JsonObject
        {
            ["type"] = "story",
            ["site"] = "hosts",
            ["locale"] = "en",
            ["fields"] = new JsonObject { ["slug"] = "x", ["heading"] = "Api", ["publishedOn"] = "2027-03-01" },
        });
        (await host.Authoring.PostJson($"entries/{story}/locales", new JsonObject
        {
            ["locale"] = "nb",
            ["fields"] = new JsonObject { ["slug"] = "x", ["heading"] = "Api" },
        })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{story}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(story, (string?)(await host.Query.GetJson("sites/hosts/resolve?path=/api/x&locale=nb")).Expect(HttpStatusCode.OK).Json["entry"]!["id"]);

        await using var shared = await host.RestartAsync(new Dictionary<string, string?> { ["Aronia:Admin:Origin"] = "https://www.example.no" });
        (await shared.Authoring.PostJson($"entries/{story}/unpublish", new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
        Assert.Equal(story, (string?)(await shared.Query.GetJson("sites/hosts/resolve?path=/api/x&locale=nb")).Expect(HttpStatusCode.OK).Json["entry"]!["id"]);
    }

    /// <summary>A plan whose new pattern puts a scheduled changeset's new page at a reserved address breaks that changeset.</summary>
    [Fact]
    public async Task A_plan_that_moves_a_scheduled_page_to_a_reserved_address_is_refused()
    {
        EditedModel.Use(ProductsAt("products"));
        await using var host = await EditedModel.StartAsync(Shared);
        var cs = await Cs.CreateAsync(host);
        await Entries.CreateAsync(host, Product(await CategoryAsync(host)).With("changeset", cs));
        (await host.Authoring.PostJson($"changesets/{cs}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddHours(1).ToString("O") })).Expect(HttpStatusCode.OK);

        var refused = await PlanRefusedAsync(host, ProductsAt("api"));

        Assert.Equal("breaksScheduled", refused.Problem.Reason);
        Assert.Contains(refused.Problem.Errors, e => e.Code == "addressReserved");
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.schema_revisions"));
    }

    /// <summary>
    /// A changeset broken since it was scheduled by a host name the CMS now shares, not by any plan, doesn't refuse a plan that
    /// reroutes another type: it fails when it comes due, as it would without the plan.
    /// </summary>
    [Fact]
    public async Task A_changeset_at_an_address_reserved_since_it_was_scheduled_doesnt_refuse_a_plan_that_reroutes_another_type()
    {
        EditedModel.Use(ProductsAt("products"));
        var host = await EditedModel.StartAsync(Apart);
        var root = await Routes.PageAsync(host, "home");
        var cs = await Cs.CreateAsync(host);
        await Entries.CreateAsync(host, Entries.LandingPage("admin", parent: root).With("site", "main").With("changeset", cs));
        (await host.Authoring.PostJson($"changesets/{cs}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddHours(1).ToString("O") })).Expect(HttpStatusCode.OK);
        await using var shared = await host.RestartAsync(new Dictionary<string, string?> { ["Aronia:Admin:Origin"] = "https://www.example.com" });

        EditedModel.Use(ProductsAt("items"));
        await using var newer = await shared.StartReplicaAsync();

        Assert.Equal(2, await Database.ScalarAsync(newer, "SELECT count(*) FROM aronia.schema_revisions"));
        Assert.Equal("scheduled", (string?)(await Cs.GetAsync(newer, cs))["state"]);
    }

    private static Action<JsonObject> Site(string id, string key, string value) => m =>
    {
        ProductsAt("products")(m);
        m["sites"]!.AsArray().Single(s => (string?)s!["id"] == id)![key] = value;
    };

    /// <summary>
    /// A site's reroute that moves none of its canonical routes (here its fallback mode) doesn't refuse a plan over a changeset
    /// at an address reserved since it was scheduled.
    /// </summary>
    [Fact]
    public async Task A_site_reroute_that_moves_no_canonical_route_isnt_refused_by_a_changeset_at_an_address_reserved_since()
    {
        EditedModel.Use(ProductsAt("products"));
        var host = await EditedModel.StartAsync(Apart);
        var root = await Routes.PageAsync(host, "home");
        var cs = await Cs.CreateAsync(host);
        await Entries.CreateAsync(host, Entries.LandingPage("admin", parent: root).With("site", "main").With("changeset", cs));
        (await host.Authoring.PostJson($"changesets/{cs}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddHours(1).ToString("O") })).Expect(HttpStatusCode.OK);
        await using var shared = await host.RestartAsync(new Dictionary<string, string?> { ["Aronia:Admin:Origin"] = "https://www.example.com" });

        EditedModel.Use(Site("main", "fallbackRouting", "canonical"));
        await using var newer = await shared.StartReplicaAsync();

        Assert.Equal(2, await Database.ScalarAsync(newer, "SELECT count(*) FROM aronia.schema_revisions"));
        Assert.Equal("scheduled", (string?)(await Cs.GetAsync(newer, cs))["state"]);
    }

    /// <summary>A site's new URL strategy that moves a scheduled changeset's page onto a reserved address (<c>/en/admin</c> to <c>/admin</c>) refuses the plan.</summary>
    [Fact]
    public async Task A_url_strategy_that_moves_a_scheduled_page_to_a_reserved_address_is_refused()
    {
        EditedModel.Use(ProductsAt("products"));
        await using var host = await EditedModel.StartAsync(new Dictionary<string, string?>(Apart) { ["Aronia:Admin:Origin"] = "https://docs.example.com" });
        var root = await Routes.PageAsync(host, "home", site: "docs");
        var cs = await Cs.CreateAsync(host);
        await Entries.CreateAsync(host, Entries.LandingPage("admin", parent: root).With("site", "docs").With("changeset", cs));
        (await host.Authoring.PostJson($"changesets/{cs}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddHours(1).ToString("O") })).Expect(HttpStatusCode.OK);

        var refused = await PlanRefusedAsync(host, Site("docs", "urlStrategy", "localePrefixExceptDefault"));

        Assert.Equal("breaksScheduled", refused.Problem.Reason);
        Assert.Contains(refused.Problem.Errors, e => e.Code == "addressReserved");
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.schema_revisions"));
    }

    private static Action<JsonObject> DocsLocales(string locales) => m =>
    {
        ProductsAt("products")(m);
        var site = m["sites"]!.AsArray().Single(s => (string?)s!["id"] == "docs")!;
        var list = locales.Split(',');
        site["urlStrategy"] = "localePrefixExceptDefault";
        site["locales"] = new JsonArray([.. list.Select(l => (JsonNode)l)]);
        site["defaultLocale"] = list[0];
    };

    /// <summary>
    /// A new default locale takes its pages out from under their prefix: a scheduled changeset's <c>nb</c> article at
    /// <c>/nb/admin</c> would move to <c>/admin</c>, which the CMS has, so the plan is refused.
    /// </summary>
    [Fact]
    public async Task A_default_locale_that_moves_a_scheduled_page_to_a_reserved_address_is_refused()
    {
        EditedModel.Use(DocsLocales("en,nb"));
        await using var host = await EditedModel.StartAsync(new Dictionary<string, string?>(Apart) { ["Aronia:Admin:Origin"] = "https://docs.example.com" });
        var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "docs").With("locale", "en"));
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Ola").With("locale", "nb"));
        var cs = await Cs.CreateAsync(host);
        // Only in nb (an article's slug is localized): at /nb/admin until nb is the default locale.
        await Entries.CreateAsync(host, Entries.Article("admin", "Admin", author, root, "nb").With("changeset", cs));
        (await host.Authoring.PostJson($"changesets/{cs}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddHours(1).ToString("O") })).Expect(HttpStatusCode.OK);

        var refused = await PlanRefusedAsync(host, DocsLocales("nb,en"));

        Assert.Equal("breaksScheduled", refused.Problem.Reason);
        Assert.Contains(refused.Problem.Errors, e => e.Code == "addressReserved");
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.schema_revisions"));
    }

    /// <summary>
    /// A locale added after the others moves none of their routes: a changeset at an address reserved since it was scheduled
    /// doesn't refuse the plan.
    /// </summary>
    [Fact]
    public async Task An_added_locale_isnt_refused_by_a_changeset_at_an_address_reserved_since()
    {
        EditedModel.Use(DocsLocales("en,nb"));
        var host = await EditedModel.StartAsync(Apart);
        var root = await Entries.CreateAsync(host, Entries.LandingPage("home", site: "docs").With("locale", "en"));
        await Routes.PublishAsync(host, root);
        var cs = await Cs.CreateAsync(host);
        await Entries.CreateAsync(host, Entries.LandingPage("admin", site: "docs", parent: root).With("locale", "en").With("changeset", cs));
        (await host.Authoring.PostJson($"changesets/{cs}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddHours(1).ToString("O") })).Expect(HttpStatusCode.OK);
        await using var shared = await host.RestartAsync(new Dictionary<string, string?> { ["Aronia:Admin:Origin"] = "https://docs.example.com" });

        EditedModel.Use(DocsLocales("en,nb,de"));
        await using var newer = await shared.StartReplicaAsync();

        Assert.Equal(2, await Database.ScalarAsync(newer, "SELECT count(*) FROM aronia.schema_revisions"));
        Assert.Equal("scheduled", (string?)(await Cs.GetAsync(newer, cs))["state"]);
    }

    /// <summary>
    /// A host per locale keeps the default locale's prefix (empty) but puts its pages on the locale's own host name.
    /// Where that is the CMS's, the scheduled page at <c>/admin</c> moves onto a reserved address by the plan.
    /// </summary>
    [Fact]
    public async Task A_host_per_locale_that_puts_the_default_locale_on_the_cms_host_name_is_refused()
    {
        EditedModel.Use(Site("docs", "urlStrategy", "localePrefixExceptDefault"));
        var perLocale = false;
        await using var host = await AroniaTestHost.StartAsync<EditedModel>(cms =>
        {
            cms.AddSite<MainSite>();
            if (perLocale) { cms.AddSite<DocsPerLocale>(); } else { cms.AddSite<DocsExceptDefault>(); }
        }, configuration: Apart);
        var root = await Routes.PageAsync(host, "home", site: "docs");
        Assert.Equal("/", (string?)(await host.Authoring.GetJson($"entries/{root}")).Expect(HttpStatusCode.OK).Json["sys"]!["url"]);
        var cs = await Cs.CreateAsync(host);
        await Entries.CreateAsync(host, Entries.LandingPage("admin", parent: root).With("site", "docs").With("changeset", cs));
        (await host.Authoring.PostJson($"changesets/{cs}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddHours(1).ToString("O") })).Expect(HttpStatusCode.OK);

        EditedModel.Use(Site("docs", "urlStrategy", "hostPerLocale"));
        perLocale = true;
        AroniaTestHost? newer = null;
        var started = await Record.ExceptionAsync(async () => newer = await host.StartReplicaAsync(new Dictionary<string, string?>
        {
            ["Aronia:Sites:docs:Origin"] = null,
            ["Aronia:Sites:docs:Locales:en:Origin"] = "https://cms.example.com",
            ["Aronia:Sites:docs:Locales:nb:Origin"] = "https://nb.docs.example.com",
        }));
        if (newer is not null)
        {
            await using var _ = newer;
            var validation = (await newer.Authoring.PostJson($"changesets/{cs}/validate")).Expect(HttpStatusCode.OK).Json;
            Assert.Fail($"the plan applied (revisions: {await Database.ScalarAsync(newer, "SELECT count(*) FROM aronia.schema_revisions")}); the scheduled changeset now validates as: {validation.ToJsonString()}");
        }
        var refused = Assert.IsType<ProblemException>(Assert.IsType<AroniaStartupException>(started).InnerException);
        Assert.Contains(refused.Problem.Errors, e => e.Code == "addressReserved");
        Assert.Equal("breaksScheduled", refused.Problem.Reason);
    }

    private sealed class DocsExceptDefault : ISite
    {
        public static SiteDefinition Definition { get; } = new("docs", ["en", "nb"], UrlStrategy.LocalePrefixExceptDefault);
    }

    private sealed class DocsPerLocale : ISite
    {
        public static SiteDefinition Definition { get; } = new("docs", ["en", "nb"], UrlStrategy.HostPerLocale);
    }

    [Fact]
    public async Task Pages_below_an_anchor_are_found_by_their_first_segment()
    {
        await using var host = await StartAsync(Shared);
        var root = await Routes.PageAsync(host, "home");
        var settings = await Routes.SettingsAsync(host, await Routes.PageAsync(host, "news", root));
        var story = await Entries.CreateAndPublishAsync(host, Routes.Story("hello"));
        var anchor = Guid.Parse((await Database.ScalarTextAsync(host, "SELECT id::text FROM aronia.routes WHERE kind = 'mount'"))!);
        await using var session = await host.Services.GetRequiredService<IStorage>().BeginReadAsync(TestContext.Current.CancellationToken);
        Assert.Equal([(Guid.Parse(story), "2027/hello")], await session.Content.FindAnchoredUnderAsync(anchor, null, TestContext.Current.CancellationToken));
        Assert.Equal([(Guid.Parse(story), "2027/hello")], await session.Content.FindAnchoredUnderAsync(anchor, ["2027"], TestContext.Current.CancellationToken));
        Assert.Empty(await session.Content.FindAnchoredUnderAsync(anchor, ["hello", "202"], TestContext.Current.CancellationToken));
        Assert.Contains((Guid.Parse(story), "/news/2027/hello"), await session.Content.FindPagesUnderAsync("main", "en", ["news"], 10, TestContext.Current.CancellationToken));
        // The front page as the mount: its stories' own segments are checked, and these are free.
        (await host.Authoring.PatchJson($"entries/{settings}", new JsonObject { ["set"] = new JsonObject { ["newsPage"] = root } })).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(host, settings);
        Assert.Equal(story, await Routes.EntryAtAsync(host, "/2027/hello"));
        await using var after = await host.Services.GetRequiredService<IStorage>().BeginReadAsync(TestContext.Current.CancellationToken);
        Assert.Equal([(Guid.Parse(story), "/2027/hello")], await after.Content.FindPagesUnderAsync("main", "en", ["2027"], 10, TestContext.Current.CancellationToken));
    }
}
