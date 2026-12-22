using System.Net;
using System.Text.Json.Nodes;
using Aronia.Hosting;
using Aronia.Problems;
using Aronia.Testing;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>
/// Pages below two anchors (a mount, a reference prefix), or below one and in the tree, never get one URL (#311,
/// docs/spec/03-content-model.md#as-built-m2-d, collisions): whichever of them moves, however they meet.
/// </summary>
/// <remarks>
/// The model has products at <c>/{category}/{slug}</c>, stories below the settings' news page and guides (legal pages) below
/// their guides page, so that a category, a mount and a tree page can all be at one path.
/// </remarks>
public sealed class AnchorCollisionTests
{
    private static void Model(JsonObject m)
    {
        var settings = SchemaPlanTests.Type(m, "settings")["fields"]!.AsArray();
        var guides = EditedModel.Field(m, "settings", "newsPage").DeepClone();
        guides["key"] = "guidesPage";
        settings.Add(guides);
        Tokens(m, "product", "ref:category:slug", "slug");
        Tokens(m, "story", "mount:settings:newsPage", "slug");
        Tokens(m, "legalPage", "mount:settings:guidesPage", "slug");
        SchemaPlanTests.Type(m, "legalPage").Remove("parentTypes");
        SchemaPlanTests.Type(m, "legalPage").Remove("leaf");
    }

    private static void Tokens(JsonObject m, string type, params string[] tokens) =>
        SchemaPlanTests.Type(m, type)["route"] = new JsonObject { ["tokens"] = new JsonArray([.. tokens.Select(t => (JsonNode)t)]), ["tree"] = false };

    /// <summary>A home page, <c>/news</c> with the story <c>/news/p</c>, <c>/guides</c> (a mount without pages), and <c>/bikes/p</c> in a category.</summary>
    private sealed record Site(AroniaTestHost Host, string Root, string News, string Guides, string Settings, string Story, string Bikes, string Product) : IAsyncDisposable
    {
        public static async Task<Site> StartAsync(Action<JsonObject>? more = null)
        {
            EditedModel.Use(m =>
            {
                Model(m);
                more?.Invoke(m);
            });
            var host = await EditedModel.StartAsync();
            var root = await Routes.PageAsync(host, "home");
            var news = await Routes.PageAsync(host, "news", root);
            var guides = await Routes.PageAsync(host, "guides", root);
            var settings = await Entries.CreateAndPublishAsync(host, new JsonObject
            {
                ["type"] = "settings", ["site"] = "main", ["fields"] = new JsonObject { ["newsPage"] = news, ["guidesPage"] = guides },
            });
            var story = await Entries.CreateAndPublishAsync(host, Routes.Story("p"));
            var bikes = await CategoryAsync(host, "bikes");
            var product = await Entries.CreateAndPublishAsync(host, Product_("p", bikes));
            return new Site(host, root, news, guides, settings, story, bikes, product);
        }

        public ValueTask DisposeAsync() => Host.DisposeAsync();
    }

    private static Task<string> CategoryAsync(AroniaTestHost host, string slug) =>
        Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "category", ["fields"] = new JsonObject { ["name"] = slug, ["slug"] = slug } });

    private static JsonObject Product_(string slug, string category) =>
        new() { ["type"] = "product", ["site"] = "main", ["fields"] = new JsonObject { ["slug"] = slug, ["name"] = slug, ["category"] = category } };

    private static JsonObject Guide(string slug) =>
        new() { ["type"] = "legalPage", ["site"] = "main", ["fields"] = new JsonObject { ["slug"] = slug, ["heading"] = slug } };

    /// <summary>Publishes changes to several entries at once (the category's slug is its English variant's), in one changeset.</summary>
    private static async Task<Reply> ChangeAsync(Site site, params (string Entry, string Field, string Value)[] changes)
    {
        var changeset = await DraftAsync(site, changes);
        return await site.Host.Authoring.PostJson($"changesets/{changeset}/publish");
    }

    private static async Task<string> DraftAsync(Site site, params (string Entry, string Field, string Value)[] changes)
    {
        site.Host.Clock.Advance(TimeSpan.FromMinutes(1));
        var changeset = await Cs.CreateAsync(site.Host);
        foreach (var (entry, field, value) in changes)
        {
            (await Cs.PatchAsync(site.Host, entry, changeset, new JsonObject { [field] = value }, entry == site.Bikes ? "en" : null)).Expect(HttpStatusCode.OK);
        }
        return changeset;
    }

    /// <summary>The refusal names the URL and both pages, and nothing is written.</summary>
    private static async Task RefusedAsync(Site site, Reply reply, string path, params string[] pages)
    {
        var problem = reply.Problem(HttpStatusCode.Conflict, "conflict", "routeTaken");
        Assert.Equal(path, (string?)problem["path"]);
        Assert.Equal(pages.Order(StringComparer.Ordinal), new[] { (string)problem["entry"]!, (string)problem["conflictingEntry"]! }.Order(StringComparer.Ordinal));
        await OnePageAtEachUrlAsync(site.Host);
    }

    private static async Task OnePageAtEachUrlAsync(AroniaTestHost host) => Assert.Equal(0, await Database.ScalarAsync(host, PropertyTests.Invariants.SharedUrlsSql));

    // One anchor moves

    [Fact]
    public async Task A_mount_page_renamed_to_a_categorys_path()
    {
        await using var site = await Site.StartAsync();
        await RefusedAsync(site, await ChangeAsync(site, (site.News, "slug", "bikes")), "/bikes/p", site.Story, site.Product);
        // Without a page of each at one URL they can share the path.
        (await ChangeAsync(site, (site.News, "slug", "bikes"), (site.Story, "slug", "q"))).Expect(HttpStatusCode.OK);
        Assert.Equal((site.Story, site.Product), (await Routes.EntryAtAsync(site.Host, "/bikes/q"), await Routes.EntryAtAsync(site.Host, "/bikes/p")));
        await OnePageAtEachUrlAsync(site.Host);
    }

    [Fact]
    public async Task A_category_renamed_to_a_mounts_path()
    {
        await using var site = await Site.StartAsync();
        await RefusedAsync(site, await ChangeAsync(site, (site.Bikes, "slug", "news")), "/news/p", site.Story, site.Product);
    }

    [Fact]
    public async Task A_setting_pointed_at_the_page_of_another_mount()
    {
        await using var site = await Site.StartAsync();
        var guide = await Entries.CreateAndPublishAsync(site.Host, Guide("p"));
        await RefusedAsync(site, await ChangeAsync(site, (site.Settings, "guidesPage", site.News)), "/news/p", site.Story, guide);
        // Two mounts at one page are fine as long as their pages' URLs differ, and stay so when the page moves.
        (await ChangeAsync(site, (site.Settings, "guidesPage", site.News), (guide, "slug", "q"))).Expect(HttpStatusCode.OK);
        (await ChangeAsync(site, (site.News, "slug", "archive"))).Expect(HttpStatusCode.OK);
        Assert.Equal((site.Story, guide), (await Routes.EntryAtAsync(site.Host, "/archive/p"), await Routes.EntryAtAsync(site.Host, "/archive/q")));
    }

    /// <summary>An anchor above or below the other: their pages' paths meet further down.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_anchor_that_comes_above_or_below_another(bool aboveMoves)
    {
        // Stories at {news page}/{year}/{slug}.
        await using var site = await Site.StartAsync(m => Tokens(m, "story", "mount:settings:newsPage", "field:publishedOn:yyyy", "slug"));
        var years = await Routes.PageAsync(site.Host, aboveMoves ? "2027" : "years", aboveMoves ? site.Guides : site.News);
        (await ChangeAsync(site, (site.Settings, "guidesPage", years))).Expect(HttpStatusCode.OK);
        var guide = await Entries.CreateAndPublishAsync(site.Host, Guide("p"));
        await RefusedAsync(site, aboveMoves
            ? await ChangeAsync(site, (site.Settings, "newsPage", site.Guides))
            : await ChangeAsync(site, (years, "slug", "2027")), aboveMoves ? "/guides/2027/p" : "/news/2027/p", site.Story, guide);
        // Another page of the upper one, and another path of the lower one, aren't in the way.
        (await ChangeAsync(site, (guide, "slug", "q"), aboveMoves ? (site.Settings, "newsPage", site.Guides) : (years, "slug", "2027"))).Expect(HttpStatusCode.OK);
        await OnePageAtEachUrlAsync(site.Host);
    }

    [Fact]
    public async Task A_mount_moved_to_the_home_page_comes_above_every_category()
    {
        await using var site = await Site.StartAsync(m => Tokens(m, "story", "mount:settings:newsPage", "literal:bikes", "slug"));
        await RefusedAsync(site, await ChangeAsync(site, (site.Settings, "newsPage", site.Root)), "/bikes/p", site.Story, site.Product);
        (await ChangeAsync(site, (site.Settings, "newsPage", site.Root), (site.Product, "slug", "q"))).Expect(HttpStatusCode.OK);
        Assert.Equal((site.Story, site.Product), (await Routes.EntryAtAsync(site.Host, "/bikes/p"), await Routes.EntryAtAsync(site.Host, "/bikes/q")));
    }

    // Several changes in one publish: only where it leaves them counts

    [Fact]
    public async Task Two_anchors_that_come_to_one_path_in_one_publish()
    {
        await using var site = await Site.StartAsync();
        await RefusedAsync(site, await ChangeAsync(site, (site.News, "slug", "x"), (site.Bikes, "slug", "x")), "/x/p", site.Story, site.Product);
    }

    [Fact]
    public async Task Anchors_that_swap_paths_do_not_meet()
    {
        await using var site = await Site.StartAsync();
        (await ChangeAsync(site, (site.News, "slug", "bikes"), (site.Bikes, "slug", "news"))).Expect(HttpStatusCode.OK);
        Assert.Equal((site.Story, site.Product), (await Routes.EntryAtAsync(site.Host, "/bikes/p"), await Routes.EntryAtAsync(site.Host, "/news/p")));
        var guide = await Entries.CreateAndPublishAsync(site.Host, Guide("p"));
        (await ChangeAsync(site, (site.Settings, "newsPage", site.Guides), (site.Settings, "guidesPage", site.News))).Expect(HttpStatusCode.OK);
        Assert.Equal((site.Story, guide), (await Routes.EntryAtAsync(site.Host, "/guides/p"), await Routes.EntryAtAsync(site.Host, "/bikes/p")));
        await OnePageAtEachUrlAsync(site.Host);
    }

    /// <summary>More pages meet in passing than one read of collisions takes, and one of them stays.</summary>
    [Fact]
    public async Task Many_pages_that_leave_do_not_hide_one_that_stays()
    {
        await using var site = await Site.StartAsync();
        var leaving = new List<(string, string, string)> { (site.News, "slug", "bikes"), (site.Story, "slug", "z"), (site.Product, "slug", "z") };
        foreach (var i in Enumerable.Range(10, 25))
        {
            await Entries.CreateAndPublishAsync(site.Host, Routes.Story($"p{i}"));
            leaving.Add((await Entries.CreateAndPublishAsync(site.Host, Product_($"p{i}", site.Bikes)), "slug", $"q{i}"));
        }
        await RefusedAsync(site, await ChangeAsync(site, [.. leaving]), "/bikes/z", site.Story, site.Product);
        leaving[1] = (site.Story, "slug", "y");
        var (story, product) = (await Entries.CreateAndPublishAsync(site.Host, Routes.Story("x")), await Entries.CreateAndPublishAsync(site.Host, Product_("x", site.Bikes)));
        await RefusedAsync(site, await ChangeAsync(site, [.. leaving]), "/bikes/x", story, product);
    }

    /// <summary>A page the same publish puts below the other anchor, or below the moving one.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_page_published_where_an_anchor_brings_another(bool belowTheMovingOne)
    {
        await using var site = await Site.StartAsync();
        (await ChangeAsync(site, (site.Product, "slug", "q"))).Expect(HttpStatusCode.OK);
        if (!belowTheMovingOne)
        {
            await RefusedAsync(site, await ChangeAsync(site, (site.News, "slug", "bikes"), (site.Product, "slug", "p")), "/bikes/p", site.Story, site.Product);
            return;
        }
        var changeset = await DraftAsync(site, (site.News, "slug", "cars"));
        var second = await Entries.CreateAsync(site.Host, Routes.Story("p").With("changeset", changeset));
        await RefusedAsync(site, await site.Host.Authoring.PostJson($"changesets/{changeset}/publish"), "/cars/p", site.Story, second);
    }

    // A page is created or renamed below one while the other's is there

    [Fact]
    public async Task A_page_created_renamed_or_recategorized_onto_the_others()
    {
        await using var site = await Site.StartAsync();
        (await ChangeAsync(site, (site.News, "slug", "bikes"), (site.Story, "slug", "q"))).Expect(HttpStatusCode.OK);
        var created = await Entries.CreateAsync(site.Host, Routes.Story("p"));
        await RefusedAsync(site, await site.Host.Authoring.PostJson($"entries/{created}/publish"), "/bikes/p", created, site.Product);
        await RefusedAsync(site, await ChangeAsync(site, (site.Story, "slug", "p")), "/bikes/p", site.Story, site.Product);
        var cars = await CategoryAsync(site.Host, "cars");
        var car = await Entries.CreateAndPublishAsync(site.Host, Product_("q", cars));
        await RefusedAsync(site, await ChangeAsync(site, (car, "category", site.Bikes)), "/bikes/q", site.Story, car);
    }

    // The tree

    /// <summary>A subtree that moves brings a page to one below an anchor that is there, comes there too, or both.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_subtree_moved_onto_an_anchors_pages(bool mountMovesThere)
    {
        await using var site = await Site.StartAsync();
        var section = await Routes.PageAsync(site.Host, "section", site.Root);
        var child = await Routes.PageAsync(site.Host, "p", section);
        if (mountMovesThere)
        {
            await RefusedAsync(site, await ChangeAsync(site, (site.Settings, "newsPage", section)), "/section/p", site.Story, child);
            await RefusedAsync(site, await ChangeAsync(site, (site.Settings, "newsPage", section), (section, "slug", "part")), "/part/p", site.Story, child);
            return;
        }
        await RefusedAsync(site, await ChangeAsync(site, (section, "slug", "bikes")), "/bikes/p", child, site.Product);
        (await ChangeAsync(site, (section, "slug", "bikes"), (site.Bikes, "slug", "section"))).Expect(HttpStatusCode.OK);
        Assert.Equal((child, site.Product), (await Routes.EntryAtAsync(site.Host, "/bikes/p"), await Routes.EntryAtAsync(site.Host, "/section/p")));
    }

    // Sites and locales

    [Fact]
    public async Task Another_locale_or_site_has_paths_of_its_own()
    {
        EditedModel.Use(Model);
        await using var host = await EditedModel.StartAsync();
        // The docs site: /en/… and /nb/….
        var root = await Routes.PageAsync(host, "home", site: "docs");
        var news = await Routes.PageAsync(host, "news", root, "docs");
        await Routes.SettingsAsync(host, news, "docs");
        var nb = await Entries.CreateAndPublishAsync(host, Routes.Story("p", site: "docs", locale: "nb"));
        var category = await CategoryAsync(host, "bikes");
        // One in the other locale, and one on the other site.
        await Entries.CreateAndPublishAsync(host, Product_("p", category));
        (await host.Authoring.PatchJson($"entries/{category}", new JsonObject { ["set"] = new JsonObject { ["slug"] = "sykler", ["name"] = "Sykler" }, ["locale"] = "nb" })).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(host, category);
        var product = await Entries.CreateAndPublishAsync(host, Product_("p", category).With("site", "docs"));

        (await Routes.SlugAsync(host, news, "bikes")).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(host, news);
        Assert.Equal((nb, product), (await Routes.EntryAtAsync(host, "/nb/bikes/p", "docs"), await Routes.EntryAtAsync(host, "/en/bikes/p", "docs")));

        // In one locale they do meet.
        (await Routes.SlugAsync(host, news, "sykler")).Expect(HttpStatusCode.OK);
        var problem = (await host.Authoring.PostJson($"entries/{news}/publish")).Problem(HttpStatusCode.Conflict, "conflict", "routeTaken");
        Assert.Equal(("/nb/sykler/p", "nb"), ((string?)problem["path"], (string?)problem["locale"]));
        await OnePageAtEachUrlAsync(host);
    }

    /// <summary>A fallback route is no page's own URL: a page that is there wins, as it does over any fallback route.</summary>
    [Fact]
    public async Task A_fallback_route_does_not_hold_a_url()
    {
        EditedModel.Use(m =>
        {
            Model(m);
            m["sites"]!.AsArray().Single(s => (string?)s!["id"] == "docs")!["fallbackRouting"] = "canonical";
        });
        await using var host = await EditedModel.StartAsync();
        var root = await Routes.PageAsync(host, "home", site: "docs");
        var news = await Routes.PageAsync(host, "news", root, "docs");
        await Routes.SettingsAsync(host, news, "docs");
        var story = await Entries.CreateAndPublishAsync(host, Routes.Story("p", site: "docs", locale: "en"));
        Assert.Equal(story, await Routes.EntryAtAsync(host, "/nb/news/p", "docs"));
        var category = await CategoryAsync(host, "cars");
        (await host.Authoring.PatchJson($"entries/{category}", new JsonObject { ["set"] = new JsonObject { ["slug"] = "bikes", ["name"] = "Sykler" }, ["locale"] = "nb" })).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(host, category);
        var product = await Entries.CreateAndPublishAsync(host, Product_("p", category).With("site", "docs"));

        (await Routes.SlugAsync(host, news, "bikes")).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(host, news);
        Assert.Equal((product, story), (await Routes.EntryAtAsync(host, "/nb/bikes/p", "docs"), await Routes.EntryAtAsync(host, "/en/bikes/p", "docs")));
    }

    // Scheduled changesets

    private static async Task ScheduleAsync(AroniaTestHost host, string changeset, int hours = 1) =>
        (await host.Authoring.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddHours(hours).ToString("O") })).Expect(HttpStatusCode.OK);

    [Theory]
    [InlineData("mount", "category")]
    [InlineData("category", "mount")]
    [InlineData("mount", "page")]
    [InlineData("page", "mount")]
    public async Task A_change_that_meets_what_a_scheduled_changeset_brings(string scheduled, string now)
    {
        await using var site = await Site.StartAsync();
        (await ChangeAsync(site, (site.Product, "slug", "q"), (site.Bikes, "slug", "cycles"))).Expect(HttpStatusCode.OK);
        var other = await Entries.CreateAndPublishAsync(site.Host, Product_("p", site.Bikes));
        var cars = await CategoryAsync(site.Host, "cars");
        (string, string, string)[] Change(string what) => what switch
        {
            // With the category at /cycles: they meet at /x/p. With a page published in cars, at /cars/p.
            "mount" => [(site.News, "slug", scheduled == "page" || now == "page" ? "cars" : "x")],
            "category" => [(site.Bikes, "slug", "x")],
            _ => [(site.Product, "category", cars), (site.Product, "slug", "p")],
        };
        await ScheduleAsync(site.Host, await DraftAsync(site, Change(scheduled)));

        var problem = (await ChangeAsync(site, Change(now))).Problem(HttpStatusCode.UnprocessableEntity, "validation", "breaksScheduled");
        Assert.Equal("routeTaken", (string?)problem["cause"]!["reason"]);
        Assert.Contains(now == "page" || scheduled == "page" ? "/cars/p" : "/x/p", (string?)problem["detail"], StringComparison.Ordinal);
        // Something else can publish, and the changeset still does when it is due.
        (await ChangeAsync(site, (other, "name", "Another"))).Expect(HttpStatusCode.OK);
        await OnePageAtEachUrlAsync(site.Host);
    }

    [Fact]
    public async Task A_changeset_scheduled_after_one_it_would_meet()
    {
        await using var site = await Site.StartAsync();
        await ScheduleAsync(site.Host, await DraftAsync(site, (site.News, "slug", "x")));
        var second = await DraftAsync(site, (site.Bikes, "slug", "x"));
        var refused = await site.Host.Authoring.PostJson($"changesets/{second}/schedule", new JsonObject { ["publishAt"] = site.Host.Clock.GetUtcNow().AddHours(2).ToString("O") });
        await RefusedAsync(site, refused, "/x/p", site.Story, site.Product);
    }

    // Schema plans

    [Fact]
    public async Task A_schema_plan_that_brings_two_types_together_is_refused()
    {
        await using var site = await Site.StartAsync(m => Tokens(m, "product", "literal:shop", "ref:category:slug", "slug"));
        (await ChangeAsync(site, (site.News, "slug", "bikes"))).Expect(HttpStatusCode.OK);
        EditedModel.Use(Model);
        var refused = Assert.IsType<ProblemException>((await Assert.ThrowsAsync<AroniaStartupException>(site.Host.StartReplicaAsync)).InnerException);
        Assert.Equal("routeTaken", refused.Problem.Reason);
        Assert.Equal((string?)"/bikes/p", (string?)refused.Problem.Extensions!["path"]);
        await OnePageAtEachUrlAsync(site.Host);
    }

    // A database from before the check

    [Fact]
    public async Task Pages_that_share_a_url_already_do_not_stop_other_publishes()
    {
        await using var site = await Site.StartAsync();
        var other = await Entries.CreateAndPublishAsync(site.Host, Routes.Story("other"));
        // As an earlier version left it.
        await Database.ExecuteAsync(site.Host, "UPDATE aronia.routes SET path = '/bikes' WHERE kind = 'mount' AND anchor_key LIKE '%newsPage' OR kind = 'canonical' AND path = '/news'");
        (await Cs.PatchAsync(site.Host, site.News, null, new JsonObject { ["slug"] = "bikes" })).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(site.Host, site.News);
        Assert.Equal(1, await Database.ScalarAsync(site.Host, PropertyTests.Invariants.SharedUrlsSql));

        (await ChangeAsync(site, (other, "slug", "another"))).Expect(HttpStatusCode.OK);
        (await ChangeAsync(site, (site.News, "heading", "Bikes"), (site.Settings, "guidesPage", site.News), (site.Bikes, "name", "Bicycles"))).Expect(HttpStatusCode.OK);
        await Entries.CreateAndPublishAsync(site.Host, Product_("new", site.Bikes));
        // Either page says what to change, and changing it works.
        await Assert.ThrowsAnyAsync<Exception>(() => OnePageAtEachUrlAsync(site.Host));
        var problem = (await ChangeAsync(site, (site.Story, "heading", "Told"))).Problem(HttpStatusCode.Conflict, "conflict", "routeTaken");
        Assert.Equal(("/bikes/p", site.Product), ((string?)problem["path"], (string?)problem["conflictingEntry"]));
        (await ChangeAsync(site, (site.Story, "slug", "told"))).Expect(HttpStatusCode.OK);
        await OnePageAtEachUrlAsync(site.Host);
    }

    [Fact]
    public async Task An_anchor_that_leaves_a_shared_url_can_move()
    {
        await using var site = await Site.StartAsync();
        await Database.ExecuteAsync(site.Host, "UPDATE aronia.routes SET path = '/bikes' WHERE kind = 'mount' AND anchor_key LIKE '%newsPage' OR kind = 'canonical' AND path = '/news'");
        (await ChangeAsync(site, (site.News, "slug", "stories"))).Expect(HttpStatusCode.OK);
        await OnePageAtEachUrlAsync(site.Host);
    }
}
