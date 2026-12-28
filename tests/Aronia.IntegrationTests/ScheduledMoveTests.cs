using System.Net;
using System.Text.Json.Nodes;
using Aronia.Operations.Changesets;
using Aronia.Testing;
using Aronia.TestStorage;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Operations;

namespace Aronia.IntegrationTests;

/// <summary>
/// A scheduled changeset that moves a tree section, or anything else that would meet the pages below one, is found out when the second of
/// the two is scheduled or published, whichever that is, not when it comes due (#327,
/// docs/spec/03-content-model.md#scheduled-changesets-are-future-published-state).
/// </summary>
/// <remarks>Products are at <c>/{category}/{slug}</c> (or <c>/s/{category}/{slug}</c>) and stories at <c>{news page}/{year}/{slug}</c>, so that a category, a mount and a section can be at one path.</remarks>
public sealed class ScheduledMoveTests
{
    /// <summary>
    /// The section <c>/s</c> with <c>/s/q</c> and <c>/s/q/deep</c>, the page <c>/other</c>, <c>/bikes/q</c>, a category <c>/x</c> with the product
    /// <c>/x/z</c>, and the story <c>/news/2027/q</c>.
    /// </summary>
    private sealed record Site(AroniaTestHost Host, string Root, string Section, string Child, string Deep, string Other, string Bikes, string Product, string Shelf, string News, string Story,
        string Settings) : IAsyncDisposable
    {
        public static async Task<Site> StartAsync(bool productsBelowS = false)
        {
            EditedModel.Use(m =>
            {
                Tokens(m, "product", productsBelowS ? ["literal:s", "ref:category:slug", "slug"] : ["ref:category:slug", "slug"]);
                Tokens(m, "story", "mount:settings:newsPage", "field:publishedOn:yyyy", "slug");
            });
            var host = await EditedModel.StartAsync();
            var root = await Routes.PageAsync(host, "home");
            var section = await Routes.PageAsync(host, "s", root);
            var child = await Routes.PageAsync(host, "q", section);
            var deep = await Routes.PageAsync(host, "deep", child);
            var other = await Routes.PageAsync(host, "other", root);
            var bikes = await CategoryAsync(host, "bikes");
            var product = await Entries.CreateAndPublishAsync(host, NewProduct("q", bikes));
            var shelf = await CategoryAsync(host, "x");
            await Entries.CreateAndPublishAsync(host, NewProduct("z", shelf));
            var news = await Routes.PageAsync(host, "news", root);
            var settings = await Routes.SettingsAsync(host, news);
            var story = await Entries.CreateAndPublishAsync(host, Routes.Story("q"));
            return new Site(host, root, section, child, deep, other, bikes, product, shelf, news, story, settings);
        }

        public ValueTask DisposeAsync() => Host.DisposeAsync();
    }

    private static void Tokens(JsonObject m, string type, params string[] tokens) =>
        SchemaPlanTests.Type(m, type)["route"] = new JsonObject { ["tokens"] = new JsonArray([.. tokens.Select(t => (JsonNode)t)]), ["tree"] = false };

    private static Task<string> CategoryAsync(AroniaTestHost host, string slug) =>
        Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "category", ["fields"] = new JsonObject { ["name"] = slug, ["slug"] = slug } });

    private static JsonObject NewProduct(string slug, string category, string site = "main") =>
        new() { ["type"] = "product", ["site"] = site, ["fields"] = new JsonObject { ["slug"] = slug, ["name"] = slug, ["category"] = category } };

    // What changes, drafted in a changeset

    private delegate Task Change(Site site, string changeset);

    private static Change Slug(Func<Site, string> entry, string slug) => async (site, changeset) =>
        (await Cs.PatchAsync(site.Host, entry(site), changeset, new JsonObject { ["slug"] = slug }, entry(site) == site.Bikes || entry(site) == site.Shelf ? "en" : null)).Expect(HttpStatusCode.OK);

    private static Change Heading(Func<Site, string> entry, string heading) => async (site, changeset) =>
        (await Cs.PatchAsync(site.Host, entry(site), changeset, new JsonObject { ["heading"] = heading })).Expect(HttpStatusCode.OK);

    private static Change Under(Func<Site, string> entry, Func<Site, string> parent) => async (site, changeset) =>
        (await Routes.MoveAsync(site.Host, entry(site), new JsonObject { ["parent"] = parent(site), ["changeset"] = changeset })).Expect(HttpStatusCode.OK);

    /// <summary>Another place among the page's siblings, which puts it below their parent wherever an earlier changeset left it.</summary>
    private static Change Beside(Func<Site, string> entry, Func<Site, string> sibling) => async (site, changeset) =>
        (await Routes.MoveAsync(site.Host, entry(site), new JsonObject { ["after"] = sibling(site), ["changeset"] = changeset })).Expect(HttpStatusCode.OK);

    private static Change MountAt(Func<Site, string> page) => async (site, changeset) =>
        (await Cs.PatchAsync(site.Host, site.Settings, changeset, new JsonObject { ["newsPage"] = page(site) })).Expect(HttpStatusCode.OK);

    private static Change NewPage(string slug, Func<Site, string> parent) => (site, changeset) =>
        Entries.CreateAsync(site.Host, Entries.LandingPage(slug, slug, "main", parent(site)).With("changeset", changeset));

    private static Change Down(Func<Site, string> entry) => async (site, changeset) =>
        (await site.Host.Authoring.PostJson($"entries/{entry(site)}/unpublish", new JsonObject { ["changeset"] = changeset })).Expect(HttpStatusCode.OK);

    private static Change InCategory(Func<Site, string> product, Func<Site, string> category) => async (site, changeset) =>
        (await Cs.PatchAsync(site.Host, product(site), changeset, new JsonObject { ["category"] = category(site) })).Expect(HttpStatusCode.OK);

    private static Change NewBelow(string slug, Func<Site, string> category) => (site, changeset) => Entries.CreateAsync(site.Host, NewProduct(slug, category(site)).With("changeset", changeset));

    /// <summary>A manual redirect, to an external URL or an entry.</summary>
    private static Change Redirect(string from, Func<Site, string>? to = null) => (site, changeset) => Entries.CreateAsync(site.Host, new JsonObject
    {
        ["type"] = "redirect", ["site"] = "main", ["changeset"] = changeset,
        ["fields"] = new JsonObject
        {
            ["from"] = from,
            ["to"] = to is null ? new JsonObject { ["kind"] = "external", ["href"] = "https://example.com/" }
                : new JsonObject { ["kind"] = "internal", ["ref"] = new JsonObject { ["id"] = to(site) } },
        },
    });

    private static readonly Dictionary<string, Change[]> Changes = new(StringComparer.Ordinal)
    {
        ["section to /cars"] = [Slug(s => s.Section, "cars")],
        ["category to /cars"] = [Slug(s => s.Bikes, "cars")],
        ["new page /cars/r below the section"] = [NewPage("r", s => s.Section), Slug(s => s.Child, "p"), Slug(s => s.Section, "cars")],
        ["new product /bikes/r and category to /cars"] = [NewBelow("r", s => s.Bikes), Slug(s => s.Bikes, "cars")],
        ["section to /x"] = [Slug(s => s.Section, "x")],
        ["new product /x/q"] = [NewBelow("q", s => s.Shelf)],
        // A mount above the section's new path: /other/2027/q is a story's.
        ["section to /other/2027"] = [Slug(s => s.Section, "2027"), Under(s => s.Section, s => s.Other)],
        ["mount to /other"] = [MountAt(s => s.Other)],
        ["redirect from /cars/q"] = [Redirect("/cars/q")],
    };

    private static async Task<string> DraftAsync(Site site, params Change[] changes)
    {
        site.Host.Clock.Advance(TimeSpan.FromSeconds(1));
        var changeset = await Cs.CreateAsync(site.Host);
        foreach (var change in changes)
        {
            await change(site, changeset);
        }
        return changeset;
    }

    private static async Task<Reply> ScheduleAsync(Site site, int hours, params Change[] changes)
    {
        var changeset = await DraftAsync(site, changes);
        return await site.Host.Authoring.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = site.Host.Clock.GetUtcNow().AddHours(hours).ToString("O") });
    }

    private static async Task<Reply> PublishAsync(Site site, params Change[] changes) => await site.Host.Authoring.PostJson($"changesets/{await DraftAsync(site, changes)}/publish");

    /// <summary>Everything scheduled publishes when it is due.</summary>
    private static async Task AllPublishAsync(Site site, int hours = 9)
    {
        for (var hour = 0; hour < hours; hour++)
        {
            site.Host.Clock.Advance(TimeSpan.FromHours(1));
            await site.Host.Services.GetRequiredService<DueWorkPublisher>().RunDueAsync(TestContext.Current.CancellationToken);
        }
        Assert.Equal(0, await Database.ScalarAsync(site.Host, "SELECT count(*) FROM aronia.changesets WHERE state IN ('failed', 'scheduled')"));
        Assert.Equal(0, await Database.ScalarAsync(site.Host, PropertyTests.Invariants.SharedUrlsSql));
    }

    private static void Breaks(Reply reply, string path)
    {
        var problem = reply.Problem(HttpStatusCode.UnprocessableEntity, "validation", "breaksScheduled");
        Assert.Equal("routeTaken", (string?)problem["cause"]!["reason"]);
        Assert.Contains($"'{path}'", (string?)problem["detail"], StringComparison.Ordinal);
    }

    // Both orders, of two changesets that would give two pages one URL

    [Theory]
    [InlineData("category to /cars", "section to /cars", "/cars/q")]
    [InlineData("section to /cars", "category to /cars", "/cars/q")]
    [InlineData("new product /x/q", "section to /x", "/x/q")]
    [InlineData("section to /x", "new product /x/q", "/x/q")]
    [InlineData("mount to /other", "section to /other/2027", "/other/2027/q")]
    [InlineData("section to /other/2027", "mount to /other", "/other/2027/q")]
    [InlineData("new page /cars/r below the section", "new product /bikes/r and category to /cars", "/cars/r")]
    [InlineData("new product /bikes/r and category to /cars", "new page /cars/r below the section", "/cars/r")]
    public async Task Two_changesets_that_would_share_a_url(string first, string second, string path)
    {
        await using var site = await Site.StartAsync();
        (await ScheduleAsync(site, 2, Changes[first])).Expect(HttpStatusCode.OK);

        Breaks(await PublishAsync(site, Changes[second]), path);
        Breaks(await ScheduleAsync(site, 1, Changes[second]), path);
        var problem = (await ScheduleAsync(site, 3, Changes[second])).Problem(HttpStatusCode.Conflict, "conflict", "routeTaken");
        Assert.Equal(path, (string?)problem["path"]);
        await AllPublishAsync(site);
    }

    // Two categories with one prefix (#395), whose products have different slugs

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Two_categories_that_would_have_one_prefix(bool productsBelowS)
    {
        await using var site = await Site.StartAsync(productsBelowS);
        var path = productsBelowS ? "/s/cars" : "/cars";
        (await ScheduleAsync(site, 2, Changes["category to /cars"])).Expect(HttpStatusCode.OK);

        Breaks(await PublishAsync(site, Slug(s => s.Shelf, "cars")), path);
        Breaks(await ScheduleAsync(site, 1, Slug(s => s.Shelf, "cars")), path);
        var problem = (await ScheduleAsync(site, 3, Slug(s => s.Shelf, "cars"))).Problem(HttpStatusCode.Conflict, "conflict", "routeTaken");
        Assert.Equal(path, (string?)problem["path"]);
        Assert.Equal(site.Shelf, (string?)problem["entry"]);
        Assert.Equal(site.Bikes, (string?)problem["conflictingEntry"]);
        await AllPublishAsync(site);
    }

    [Fact]
    public async Task A_category_that_takes_the_prefix_another_leaves()
    {
        await using var site = await Site.StartAsync();
        (await ScheduleAsync(site, 1, Slug(s => s.Shelf, "bikes"))).Problem(HttpStatusCode.Conflict, "conflict", "routeTaken");
        (await ScheduleAsync(site, 2, Changes["category to /cars"])).Expect(HttpStatusCode.OK);
        (await ScheduleAsync(site, 1, Slug(s => s.Shelf, "bikes"))).Problem(HttpStatusCode.Conflict, "conflict", "routeTaken");
        (await ScheduleAsync(site, 3, Slug(s => s.Shelf, "bikes"))).Expect(HttpStatusCode.OK);
        var leaves = await Database.ScalarTextAsync(site.Host, "SELECT id::text FROM aronia.changesets WHERE state = 'scheduled' ORDER BY publish_at LIMIT 1");
        Breaks(await site.Host.Authoring.PostJson($"changesets/{leaves}/unschedule"), "/bikes");
        await AllPublishAsync(site);
        Assert.Equal(site.Product, await Routes.EntryAtAsync(site.Host, "/cars/q"));
    }

    /// <summary>A category's prefix isn't stored before it has a product, so one that a scheduled product brings is known from that alone.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_prefix_that_a_scheduled_product_brings(bool itsCategoryMoves)
    {
        await using var site = await Site.StartAsync();
        var empty = await CategoryAsync(site.Host, itsCategoryMoves ? "empty" : "cars");
        (await ScheduleAsync(site, 1, NewBelow("new", _ => empty))).Expect(HttpStatusCode.OK);
        Change moves = itsCategoryMoves
            ? async (s, changeset) => (await Cs.PatchAsync(s.Host, empty, changeset, new JsonObject { ["slug"] = "bikes" }, "en")).Expect(HttpStatusCode.OK)
            : Slug(s => s.Bikes, "cars");
        var problem = (await ScheduleAsync(site, 2, moves)).Problem(HttpStatusCode.Conflict, "conflict", "routeTaken");
        Assert.Equal(itsCategoryMoves ? "/bikes" : "/cars", (string?)problem["path"]);
        await AllPublishAsync(site);
    }

    /// <summary>A page that isn't live in a locale has a fallback route there, and its category a prefix.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_prefix_that_only_a_fallback_route_is_below(bool scheduled)
    {
        await using var host = await StartLocalizedAsync("canonical");
        var changesets = new List<string>();
        foreach (var slug in new[] { "bikes", "x" })
        {
            var category = await SyklerAsync(host, slug);
            changesets.Add(await Cs.CreateAsync(host));
            await Entries.CreateAsync(host, NewProduct(slug, category, "canonical").With("locale", "en").With("changeset", changesets[^1]));
        }
        Task<Reply> ScheduleAsync(string changeset, int hours) =>
            host.Authoring.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddHours(hours).ToString("O") });
        (scheduled ? await ScheduleAsync(changesets[0], 1) : await host.Authoring.PostJson($"changesets/{changesets[0]}/publish")).Expect(HttpStatusCode.OK);
        var problem = (await ScheduleAsync(changesets[1], 2)).Problem(HttpStatusCode.Conflict, "conflict", "routeTaken");
        Assert.Equal("/nb/products/sykler", (string?)problem["path"]);
    }

    /// <summary>A site of two locales with fallback routing, whose products are localized.</summary>
    private static async Task<AroniaTestHost> StartLocalizedAsync(string site, params string[] productsAt)
    {
        EditedModel.Use(m =>
        {
            if (productsAt.Length > 0)
            {
                Tokens(m, "product", productsAt);
            }
            var product = SchemaPlanTests.Type(m, "product");
            product["localized"] = true;
            foreach (var field in product["fields"]!.AsArray())
            {
                field!["localized"] = true;
            }
        });
        return site == "canonical"
            ? await AroniaTestHost.StartAsync<EditedModel>(cms => cms.AddSite<TestModel.CanonicalSite>())
            : await AroniaTestHost.StartAsync<EditedModel>(cms => cms.AddSite<TestModel.RedirectingSite>());
    }

    /// <summary>A category with a slug of its own in English, and <c>sykler</c> in Norwegian, where no product is live.</summary>
    private static async Task<string> SyklerAsync(AroniaTestHost host, string slug)
    {
        var category = await CategoryAsync(host, slug);
        (await Cs.PatchAsync(host, category, null, new JsonObject { ["slug"] = "sykler", ["name"] = "Sykler" }, "nb")).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(host, category);
        return category;
    }

    // A prefix goes with its last page, also when the same publish needs its path (#398)

    [Theory]
    [InlineData("canonical", true)]
    [InlineData("canonical", false)]
    [InlineData("redirecting", true)]
    [InlineData("redirecting", false)]
    public async Task A_fallback_prefix_that_one_publish_hands_over(string siteId, bool sameProduct)
    {
        await using var host = await StartLocalizedAsync(siteId);
        var (bikes, x) = (await SyklerAsync(host, "bikes"), await SyklerAsync(host, "x"));
        var product = await Entries.CreateAndPublishAsync(host, NewProduct("q", bikes, siteId).With("locale", "en"));
        Assert.Equal([bikes], await SyklerPrefixesAsync());

        // Not while the product stays below the other.
        var early = await Cs.CreateAsync(host);
        await Entries.CreateAsync(host, NewProduct("early", x, siteId).With("locale", "en").With("changeset", early));
        var problem = (await host.Authoring.PostJson($"changesets/{early}/publish")).Problem(HttpStatusCode.Conflict, "conflict", "routeTaken");
        Assert.Equal("/nb/products/sykler", (string?)problem["path"]);

        var changeset = await Cs.CreateAsync(host);
        if (sameProduct)
        {
            (await Cs.PatchAsync(host, product, changeset, new JsonObject { ["category"] = x }, "en")).Expect(HttpStatusCode.OK);
        }
        else
        {
            (await host.Authoring.PostJson($"entries/{product}/unpublish", new JsonObject { ["changeset"] = changeset })).Expect(HttpStatusCode.OK);
            await Entries.CreateAsync(host, NewProduct("r", x, siteId).With("locale", "en").With("changeset", changeset));
        }
        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal([x], await SyklerPrefixesAsync());

        async Task<string[]> SyklerPrefixesAsync() =>
            (await Database.ScalarTextAsync(host, "SELECT string_agg(anchor_entry_id::text, ',') FROM aronia.routes WHERE kind = 'anchor' AND path = '/nb/products/sykler'"))?.Split(',') ?? [];
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_prefix_that_the_last_page_leaves_before(bool productsBelowS)
    {
        await using var site = await Site.StartAsync(productsBelowS);
        var prefix = productsBelowS ? "/s" : "";
        var last = await Routes.EntryAtAsync(site.Host, prefix + "/x/z");
        var emptied = await DraftAsync(site, Down(_ => last!));
        (await site.Host.Authoring.PostJson($"changesets/{emptied}/schedule", new JsonObject { ["publishAt"] = site.Host.Clock.GetUtcNow().AddHours(2).ToString("O") })).Expect(HttpStatusCode.OK);

        (await ScheduleAsync(site, 1, Slug(s => s.Bikes, "x"))).Problem(HttpStatusCode.Conflict, "conflict", "routeTaken");
        (await ScheduleAsync(site, 3, Slug(s => s.Bikes, "x"))).Expect(HttpStatusCode.OK);
        // What would keep a page below the category is refused now, and so is a page that comes there later.
        Breaks(await site.Host.Authoring.PostJson($"changesets/{emptied}/unschedule"), prefix + "/x");
        Breaks(await PublishAsync(site, NewBelow("another", s => s.Shelf)), prefix + "/x");
        (await ScheduleAsync(site, 4, NewBelow("another", s => s.Shelf))).Problem(HttpStatusCode.Conflict, "conflict", "routeTaken");
        await AllPublishAsync(site);
        Assert.Equal(site.Product, await Routes.EntryAtAsync(site.Host, prefix + "/x/q"));
    }

    [Fact]
    public async Task A_prefix_whose_last_page_the_same_publish_takes_down()
    {
        await using var site = await Site.StartAsync();
        var last = await Routes.EntryAtAsync(site.Host, "/x/z");
        (await PublishAsync(site, Down(_ => last!), Slug(s => s.Bikes, "x"))).Expect(HttpStatusCode.OK);
        Assert.Equal(site.Product, await Routes.EntryAtAsync(site.Host, "/x/q"));
        Assert.Equal(1, await Database.ScalarAsync(site.Host, "SELECT count(*) FROM aronia.routes WHERE kind = 'anchor' AND path = '/x'"));
    }

    /// <summary>Two categories scheduled to one slug, of which only one has a product at any time, whichever that is.</summary>
    [Fact]
    public async Task The_last_product_moves_between_two_categories_scheduled_to_one_slug()
    {
        await using var site = await Site.StartAsync();
        var empty = await CategoryAsync(site.Host, "empty");
        (await ScheduleAsync(site, 2, Changes["category to /cars"][0],
            async (s, changeset) => (await Cs.PatchAsync(s.Host, empty, changeset, new JsonObject { ["slug"] = "cars" }, "en")).Expect(HttpStatusCode.OK))).Expect(HttpStatusCode.OK);
        Breaks(await PublishAsync(site, NewBelow("new", _ => empty)), "/cars");
        (await PublishAsync(site, InCategory(s => s.Product, _ => empty))).Expect(HttpStatusCode.OK);
        Breaks(await PublishAsync(site, NewBelow("new", s => s.Bikes)), "/cars");
        await AllPublishAsync(site);
        Assert.Equal(site.Product, await Routes.EntryAtAsync(site.Host, "/cars/q"));
    }

    // A category that loses the value its prefix is made from keeps the prefix while a page is below it (#409)

    private static Change Title(Func<Site, string> entry, string? title) => async (site, changeset) =>
        (await Cs.PatchAsync(site.Host, entry(site), changeset, new JsonObject { ["title"] = title }, "en")).Expect(HttpStatusCode.OK);

    private static async Task<string> TitledAsync(AroniaTestHost host, string english, string norwegian)
    {
        var category = await CategoryAsync(host, english);
        (await Cs.PatchAsync(host, category, null, new JsonObject { ["title"] = english }, "en")).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, category, null, new JsonObject { ["slug"] = norwegian, ["name"] = norwegian, ["title"] = norwegian }, "nb")).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(host, category);
        return category;
    }

    private static async Task TitleAsync(AroniaTestHost host, string category, string locale, string? title, string changeset) =>
        (await Cs.PatchAsync(host, category, changeset, new JsonObject { ["title"] = title }, locale)).Expect(HttpStatusCode.OK);

    private static Task<Reply> ScheduleAsync(AroniaTestHost host, string changeset, int hours) =>
        host.Authoring.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddHours(hours).ToString("O") });

    /// <summary>Products at <c>/{category.title}/{slug}</c>, which a category can lose, as its slug can't be empty.</summary>
    private static async Task<Site> StartTitledAsync()
    {
        EditedModel.Use(m => Tokens(m, "product", "ref:category:title", "slug"));
        var host = await EditedModel.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var section = await Routes.PageAsync(host, "s", root);
        var child = await Routes.PageAsync(host, "q", section);
        var (bikes, shelf) = (await TitledAsync("bikes"), await TitledAsync("x"));
        var product = await Entries.CreateAndPublishAsync(host, NewProduct("q", bikes));
        await Entries.CreateAndPublishAsync(host, NewProduct("z", shelf));
        return new Site(host, root, section, child, "", "", bikes, product, shelf, "", "", "");

        Task<string> TitledAsync(string title) => Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "category", ["fields"] = new JsonObject { ["name"] = title, ["slug"] = title, ["title"] = title },
        });
    }

    [Theory]
    [InlineData("canonical")]
    [InlineData("redirecting")]
    public async Task A_fallback_prefix_whose_category_loses_its_value(string siteId)
    {
        await using var host = await StartLocalizedAsync(siteId, "literal:products", "ref:category:title", "slug");
        var (bikes, x) = (await TitledAsync(host, "bikes", "sykler"), await TitledAsync(host, "x", "annet"));
        await Entries.CreateAndPublishAsync(host, NewProduct("q", bikes, siteId).With("locale", "en"));
        await Entries.CreateAndPublishAsync(host, NewProduct("z", x, siteId).With("locale", "en"));

        var both = await Cs.CreateAsync(host);
        await TitleAsync(host, bikes, "nb", null, both);
        await TitleAsync(host, x, "nb", "sykler", both);
        Taken(await host.Authoring.PostJson($"changesets/{both}/publish"));

        var (clears, takes) = (await Cs.CreateAsync(host), await Cs.CreateAsync(host));
        await TitleAsync(host, bikes, "nb", null, clears);
        await TitleAsync(host, x, "nb", "sykler", takes);
        (await ScheduleAsync(host, clears, 1)).Expect(HttpStatusCode.OK);
        Taken(await ScheduleAsync(host, takes, 2));
        host.Clock.Advance(TimeSpan.FromHours(1));
        await host.Services.GetRequiredService<DueWorkPublisher>().RunDueAsync(TestContext.Current.CancellationToken);
        Assert.Equal(bikes, await Database.ScalarTextAsync(host, "SELECT anchor_entry_id::text FROM aronia.routes WHERE kind = 'anchor' AND path = '/nb/products/sykler'"));
        Taken(await ScheduleAsync(host, takes, 2));

        void Taken(Reply reply)
        {
            var problem = reply.Problem(HttpStatusCode.Conflict, "conflict", "routeTaken");
            Assert.Equal("/nb/products/sykler", (string?)problem["path"]);
            Assert.Equal(bikes, (string?)problem["conflictingEntry"]);
        }
    }

    /// <summary>
    /// A changeset scheduled before moves the prefix: its category is taken down in Norwegian, which gives the prefix its English title. The one after
    /// that takes that away too, and the prefix stays there, not where it is stored.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_prefix_that_moves_before_its_category_loses_its_value(bool productIsScheduled)
    {
        await using var host = await StartLocalizedAsync("canonical", "literal:products", "ref:category:title", "slug");
        var (bikes, x) = (await TitledAsync(host, "bikes", "sykler"), await TitledAsync(host, "x", "annet"));
        await Entries.CreateAndPublishAsync(host, NewProduct("z", x, "canonical").With("locale", "en"));
        if (productIsScheduled)
        {
            var brings = await Cs.CreateAsync(host);
            await Entries.CreateAsync(host, NewProduct("q", bikes, "canonical").With("locale", "en").With("changeset", brings));
            (await ScheduleAsync(host, brings, 1)).Expect(HttpStatusCode.OK);
        }
        else
        {
            await Entries.CreateAndPublishAsync(host, NewProduct("q", bikes, "canonical").With("locale", "en"));
        }
        var (down, clears, bikesToo, sykler) = (await Cs.CreateAsync(host), await Cs.CreateAsync(host), await Cs.CreateAsync(host), await Cs.CreateAsync(host));
        (await host.Authoring.PostJson($"entries/{bikes}/unpublish", new JsonObject { ["changeset"] = down, ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
        (await ScheduleAsync(host, down, 2)).Expect(HttpStatusCode.OK);
        await TitleAsync(host, bikes, "en", null, clears);
        (await ScheduleAsync(host, clears, 3)).Expect(HttpStatusCode.OK);

        await TitleAsync(host, x, "nb", "bikes", bikesToo);
        var problem = (await ScheduleAsync(host, bikesToo, 4)).Problem(HttpStatusCode.Conflict, "conflict", "routeTaken");
        Assert.Equal("/nb/products/bikes", (string?)problem["path"]);
        await TitleAsync(host, x, "nb", "sykler", sykler);
        (await ScheduleAsync(host, sykler, 4)).Expect(HttpStatusCode.OK);

        for (var hour = 0; hour < 5; hour++)
        {
            host.Clock.Advance(TimeSpan.FromHours(1));
            await host.Services.GetRequiredService<DueWorkPublisher>().RunDueAsync(TestContext.Current.CancellationToken);
        }
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.changesets WHERE state IN ('failed', 'scheduled')"));
        Assert.Equal(bikes, await PrefixHolderAsync("/nb/products/bikes"));
        Assert.Equal(x, await PrefixHolderAsync("/nb/products/sykler"));

        Task<string?> PrefixHolderAsync(string path) =>
            Database.ScalarTextAsync(host, $"SELECT anchor_entry_id::text FROM aronia.routes WHERE kind = 'anchor' AND path = '{path}'");
    }

    /// <summary>The pages below the prefix keep their URLs, against another category and a page of the tree alike.</summary>
    [Fact]
    public async Task A_prefix_whose_category_loses_its_value()
    {
        await using var site = await StartTitledAsync();
        (await ScheduleAsync(site, 2, Title(s => s.Bikes, null))).Expect(HttpStatusCode.OK);
        await RefusedAsync();
        await AllPublishAsync(site, 2);
        Assert.Equal(site.Product, await Routes.EntryAtAsync(site.Host, "/bikes/q"));
        await RefusedAsync();

        async Task RefusedAsync()
        {
            (await ScheduleAsync(site, 3, Title(s => s.Shelf, "bikes"))).Problem(HttpStatusCode.Conflict, "conflict", "routeTaken");
            var problem = (await ScheduleAsync(site, 3, Slug(s => s.Section, "bikes"))).Problem(HttpStatusCode.Conflict, "conflict", "routeTaken");
            Assert.Equal("/bikes/q", (string?)problem["path"]);
        }
    }

    [Fact]
    public async Task A_category_without_its_prefixs_value_and_what_is_published_later()
    {
        await using var site = await StartTitledAsync();
        (await PublishAsync(site, Title(s => s.Bikes, null))).Expect(HttpStatusCode.OK);
        Assert.Equal(site.Product, await Routes.EntryAtAsync(site.Host, "/bikes/q"));

        // A page below it needs the value to be published again; the category doesn't.
        Change name = async (s, changeset) => (await Cs.PatchAsync(s.Host, s.Product, changeset, new JsonObject { ["name"] = "New" })).Expect(HttpStatusCode.OK);
        (await PublishAsync(site, name)).Problem(HttpStatusCode.UnprocessableEntity, "validation", "requiredRefNotLive");
        (await PublishAsync(site, async (s, changeset) => (await Cs.PatchAsync(s.Host, s.Bikes, changeset, new JsonObject { ["name"] = "New" }, "en")).Expect(HttpStatusCode.OK)))
            .Expect(HttpStatusCode.OK);
        Assert.Equal(site.Product, await Routes.EntryAtAsync(site.Host, "/bikes/q"));

        // The path is free once the last page has left it, in the same publish too.
        (await PublishAsync(site, Down(s => s.Product), Title(s => s.Shelf, "bikes"))).Expect(HttpStatusCode.OK);
        Assert.NotNull(await Routes.EntryAtAsync(site.Host, "/bikes/z"));
        await AllPublishAsync(site, 1);
    }

    /// <summary>A mount can be at a category's prefix, as long as their pages have URLs of their own.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_mount_and_a_category_that_come_to_one_path(bool mountFirst)
    {
        await using var site = await Site.StartAsync();
        var (mount, category) = (Slug(s => s.News, "cars"), Slug(s => s.Bikes, "cars"));
        (await ScheduleAsync(site, 1, mountFirst ? mount : category)).Expect(HttpStatusCode.OK);
        (await ScheduleAsync(site, 2, mountFirst ? category : mount)).Expect(HttpStatusCode.OK);
        await AllPublishAsync(site);
        Assert.Equal(site.Story, await Routes.EntryAtAsync(site.Host, "/cars/2027/q"));
        Assert.Equal(site.Product, await Routes.EntryAtAsync(site.Host, "/cars/q"));
    }

    /// <summary>A redirect from a path that a scheduled move gives to a page would never apply, so it is refused as one from a page's path is.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_redirect_from_a_path_a_section_brings_a_page_to(bool sectionFirst)
    {
        await using var site = await Site.StartAsync();
        if (!sectionFirst)
        {
            (await ScheduleAsync(site, 2, Changes["redirect from /cars/q"])).Expect(HttpStatusCode.OK);
            Breaks(await PublishAsync(site, Changes["section to /cars"]), "/cars/q");
            await AllPublishAsync(site);
            return;
        }
        (await ScheduleAsync(site, 2, Changes["section to /cars"])).Expect(HttpStatusCode.OK);
        (await ScheduleAsync(site, 3, Changes["redirect from /cars/q"])).Problem(HttpStatusCode.Conflict, "conflict", "routeTaken");
        await AllPublishAsync(site);
    }

    // A manual redirect from where a move brings a page (#344): refused when the page is there as the redirect is published, while a page can
    // come to a path that is redirected already, where it is served, and the redirect waits until it leaves

    /// <summary>What moves, with the path it brings a page to that isn't changed itself, and the path the page had.</summary>
    public static TheoryData<string, string, string> Moves => new()
    {
        { "category to /cars", "/cars/q", "/bikes/q" },
        { "section to /cars", "/cars/q", "/s/q" },
        { "mount to /other", "/other/2027/q", "/news/2027/q" },
    };

    private static void Taken(Reply reply, string path)
    {
        var problem = reply.Problem(HttpStatusCode.Conflict, "conflict", "routeTaken");
        Assert.Contains($"'{path}'", (string?)problem["detail"], StringComparison.Ordinal);
        Assert.Equal("/fields/from", (string?)problem["errors"]![0]!["pointer"]);
    }

    [Theory, MemberData(nameof(Moves))]
    public async Task A_redirect_after_the_move(string move, string path, string old)
    {
        await using var site = await Site.StartAsync();
        var page = await Routes.EntryAtAsync(site.Host, old);
        (await ScheduleAsync(site, 2, Changes[move])).Expect(HttpStatusCode.OK);
        Taken(await ScheduleAsync(site, 3, Redirect(path)), path);
        // What the move leaves is free, and so is a path below the new one that no page has.
        (await ScheduleAsync(site, 3, Redirect(old), Redirect(path + "/none"))).Expect(HttpStatusCode.OK);
        await AllPublishAsync(site);
        Assert.Equal(page, await Routes.EntryAtAsync(site.Host, path));
        Taken(await PublishAsync(site, Redirect(path)), path);
    }

    [Theory, MemberData(nameof(Moves))]
    public async Task A_redirect_before_the_move(string move, string path, string old)
    {
        await using var site = await Site.StartAsync();
        var page = await Routes.EntryAtAsync(site.Host, old);
        (await ScheduleAsync(site, 3, Redirect(path))).Expect(HttpStatusCode.OK);
        Breaks(await PublishAsync(site, Changes[move]), path);
        Breaks(await ScheduleAsync(site, 2, Changes[move]), path);
        (await ScheduleAsync(site, 4, Changes[move])).Expect(HttpStatusCode.OK);
        await AllPublishAsync(site);
        Assert.Equal(page, await Routes.EntryAtAsync(site.Host, path));
    }

    /// <summary>A page may come to a path that is redirected by then, whether the redirect was published before the move was scheduled or after.</summary>
    [Theory, MemberData(nameof(Moves))]
    public async Task A_redirect_published_before_the_move_is_due(string move, string path, string old)
    {
        foreach (var redirectFirst in new[] { true, false })
        {
            await using var site = await Site.StartAsync();
            var page = await Routes.EntryAtAsync(site.Host, old);
            if (redirectFirst)
            {
                (await PublishAsync(site, Redirect(path))).Expect(HttpStatusCode.OK);
                (await ScheduleAsync(site, 2, Changes[move])).Expect(HttpStatusCode.OK);
            }
            else
            {
                (await ScheduleAsync(site, 2, Changes[move])).Expect(HttpStatusCode.OK);
                (await PublishAsync(site, Redirect(path))).Expect(HttpStatusCode.OK);
            }
            await AllPublishAsync(site);
            Assert.Equal(page, await Routes.EntryAtAsync(site.Host, path));
            // And the redirect applies again when the page has left.
            (await PublishAsync(site, Slug(_ => page!, "gone"))).Expect(HttpStatusCode.OK);
            Assert.Equal(("https://example.com/", 301), await Routes.RedirectAsync(site.Host, path));
        }
    }

    [Theory, MemberData(nameof(Moves))]
    public async Task A_redirect_in_the_move_s_own_changeset(string move, string path, string old)
    {
        await using var site = await Site.StartAsync();
        Taken(await PublishAsync(site, [.. Changes[move], Redirect(path)]), path);
        Taken(await ScheduleAsync(site, 2, [.. Changes[move], Redirect(path)]), path);
        // From the page's old path is what one is for.
        (await ScheduleAsync(site, 2, [.. Changes[move], Redirect(old)])).Expect(HttpStatusCode.OK);
        await AllPublishAsync(site);
    }

    [Fact]
    public async Task Validating_names_every_redirect_from_where_the_changeset_brings_a_page()
    {
        await using var site = await Site.StartAsync();
        var changeset = await DraftAsync(site, [.. Changes["category to /cars"], .. Changes["mount to /other"], Redirect("/cars/q"), Redirect("/other/2027/q"), Redirect("/cars/free")]);
        var report = (await site.Host.Authoring.PostJson($"changesets/{changeset}/validate")).Expect(HttpStatusCode.OK).Json;
        var named = report["problems"]!.AsArray().Select(p => ((string?)p!["problem"]!["reason"], (string?)p["entry"])).ToList();
        Assert.Equal(2, named.Distinct().Count());
        Assert.All(named, n => Assert.Equal("routeTaken", n.Item1));
        foreach (var (_, entry) in named)
        {
            Assert.Equal("redirect", await Database.ScalarTextAsync(site.Host, $"SELECT type FROM aronia.entries WHERE id = '{entry}'"));
        }
    }

    /// <summary>One from everything below a path is for what no page is at, so pages can be there; it still can't lead below itself.</summary>
    [Theory, MemberData(nameof(Moves))]
    public async Task A_prefix_redirect_from_above_where_a_move_brings_a_page(string move, string path, string old)
    {
        await using var site = await Site.StartAsync();
        var page = await Routes.EntryAtAsync(site.Host, old);
        var above = path[..path.LastIndexOf('/')] + "/*";
        var loops = Redirect(above, _ => page!);
        (await PublishAsync(site, [.. Changes[move], loops])).Problem(HttpStatusCode.UnprocessableEntity, "validation", "redirectLoop");
        (await ScheduleAsync(site, 3, loops)).Expect(HttpStatusCode.OK);
        var broken = (await ScheduleAsync(site, 2, Changes[move])).Problem(HttpStatusCode.UnprocessableEntity, "validation", "breaksScheduled");
        Assert.Equal("redirectLoop", (string?)broken["cause"]!["reason"]);
        await AllPublishAsync(site);

        await using var other = await Site.StartAsync();
        page = await Routes.EntryAtAsync(other.Host, old);
        (await ScheduleAsync(other, 3, Redirect(above))).Expect(HttpStatusCode.OK);
        (await ScheduleAsync(other, 2, Changes[move])).Expect(HttpStatusCode.OK);
        (await ScheduleAsync(other, 4, Redirect(above, _ => page!))).Problem(HttpStatusCode.Conflict, "conflict", "routeTaken");
        (await ScheduleAsync(other, 4, Redirect(path + "/*"))).Expect(HttpStatusCode.OK);
        await AllPublishAsync(other);
        Assert.Equal(page, await Routes.EntryAtAsync(other.Host, path));
    }

    /// <summary>A redirect that is gone, or a page that has left again, isn't in the way.</summary>
    [Fact]
    public async Task A_redirect_and_a_page_that_are_at_one_path_at_different_times()
    {
        await using var site = await Site.StartAsync();
        (await PublishAsync(site, Redirect("/cars/q"))).Expect(HttpStatusCode.OK);
        var redirect = (await Database.ScalarTextAsync(site.Host, "SELECT id::text FROM aronia.entries WHERE type = 'redirect'"))!;
        Change down = async (s, changeset) =>
            (await s.Host.Authoring.PostJson($"entries/{redirect}/unpublish", new JsonObject { ["changeset"] = changeset })).Expect(HttpStatusCode.OK);
        (await ScheduleAsync(site, 1, [.. Changes["category to /cars"], down])).Expect(HttpStatusCode.OK);
        Taken(await ScheduleAsync(site, 2, Redirect("/cars/q")), "/cars/q");
        (await ScheduleAsync(site, 3, Slug(s => s.Product, "r"))).Expect(HttpStatusCode.OK);
        Taken(await ScheduleAsync(site, 2, Redirect("/cars/q")), "/cars/q");
        (await ScheduleAsync(site, 4, Redirect("/cars/q"))).Expect(HttpStatusCode.OK);
        // Another category that comes there with a page of its own, and goes on before the redirect.
        (await ScheduleAsync(site, 5, Redirect("/z/z"))).Expect(HttpStatusCode.OK);
        Breaks(await PublishAsync(site, Slug(s => s.Shelf, "z")), "/z/z");
        await AllPublishAsync(site);
    }

    /// <summary>A mount that a scheduled change takes back to where it is stored brings its pages back there.</summary>
    [Fact]
    public async Task A_redirect_from_a_path_a_mount_comes_back_to()
    {
        await using var site = await Site.StartAsync();
        (await ScheduleAsync(site, 2, Changes["mount to /other"])).Expect(HttpStatusCode.OK);
        (await ScheduleAsync(site, 4, Slug(s => s.Other, "news"), Slug(s => s.News, "old"))).Expect(HttpStatusCode.OK);
        Taken(await ScheduleAsync(site, 5, Redirect("/news/2027/q")), "/news/2027/q");
        // In between the pages are away.
        (await ScheduleAsync(site, 3, Redirect("/news/2027/q"))).Expect(HttpStatusCode.OK);
        (await ScheduleAsync(site, 5, Redirect("/other/2027/q"))).Expect(HttpStatusCode.OK);
        await AllPublishAsync(site);
    }

    /// <summary>A changeset that changes the section's page and leaves it where it is leaves the pages below it there too.</summary>
    [Fact]
    public async Task A_redirect_beside_an_edit_of_the_section_that_brings_a_page_there()
    {
        await using var site = await Site.StartAsync();
        (await ScheduleAsync(site, 2, Changes["section to /cars"])).Expect(HttpStatusCode.OK);
        Change[] edit = [Heading(s => s.Section, "Edited")];
        (await ScheduleAsync(site, 3, [.. edit, .. Changes["redirect from /cars/q"]])).Problem(HttpStatusCode.Conflict, "conflict", "routeTaken");
        (await ScheduleAsync(site, 3, edit)).Expect(HttpStatusCode.OK);
        (await ScheduleAsync(site, 4, Changes["redirect from /cars/q"])).Problem(HttpStatusCode.Conflict, "conflict", "routeTaken");
        (await ScheduleAsync(site, 4, Changes["category to /cars"])).Problem(HttpStatusCode.Conflict, "conflict", "routeTaken");
        await AllPublishAsync(site);
    }

    // What an earlier changeset leaves counts, not where it started or passed

    [Fact]
    public async Task A_section_that_has_moved_on_leaves_its_path()
    {
        await using var site = await Site.StartAsync();
        (await ScheduleAsync(site, 2, Changes["section to /cars"])).Expect(HttpStatusCode.OK);
        (await ScheduleAsync(site, 4, Under(s => s.Section, s => s.Other))).Expect(HttpStatusCode.OK);
        (await ScheduleAsync(site, 3, Changes["category to /cars"])).Problem(HttpStatusCode.Conflict, "conflict", "routeTaken");
        Breaks(await PublishAsync(site, Changes["category to /cars"]), "/cars/q");
        (await ScheduleAsync(site, 5, Changes["category to /cars"])).Expect(HttpStatusCode.OK);
        await AllPublishAsync(site);
        Assert.Equal((site.Product, site.Child), (await Routes.EntryAtAsync(site.Host, "/cars/q"), await Routes.EntryAtAsync(site.Host, "/other/cars/q")));
    }

    /// <summary>One that comes back to where it is stored comes from elsewhere all the same.</summary>
    [Fact]
    public async Task A_mount_that_comes_back_to_a_path_taken_meanwhile()
    {
        await using var site = await Site.StartAsync();
        (await ScheduleAsync(site, 2, Under(s => s.News, s => s.Other))).Expect(HttpStatusCode.OK);
        (await ScheduleAsync(site, 3, Slug(s => s.Section, "news"), Slug(s => s.Child, "2027"), Slug(s => s.Deep, "q"))).Expect(HttpStatusCode.OK);
        (await ScheduleAsync(site, 4, Slug(s => s.Bikes, "news"), Slug(s => s.Product, "z"))).Expect(HttpStatusCode.OK);
        var problem = (await ScheduleAsync(site, 5, MountAt(s => s.Section))).Problem(HttpStatusCode.Conflict, "conflict", "routeTaken");
        Assert.Equal("/news/2027/q", (string?)problem["path"]);
        await AllPublishAsync(site);
    }

    /// <summary>The page that meets the mount's isn't changed itself: it is there because of the section above it.</summary>
    [Fact]
    public async Task A_mount_that_comes_back_to_a_path_a_section_took_meanwhile()
    {
        await using var site = await Site.StartAsync();
        (await PublishAsync(site, Slug(s => s.Child, "2027"), Slug(s => s.Deep, "q"))).Expect(HttpStatusCode.OK);
        (await ScheduleAsync(site, 2, Under(s => s.News, s => s.Other))).Expect(HttpStatusCode.OK);
        (await ScheduleAsync(site, 3, Slug(s => s.Section, "news"))).Expect(HttpStatusCode.OK);
        var problem = (await ScheduleAsync(site, 4, MountAt(s => s.Section))).Problem(HttpStatusCode.Conflict, "conflict", "routeTaken");
        Assert.Equal("/news/2027/q", (string?)problem["path"]);
        await AllPublishAsync(site);
    }

    [Fact]
    public async Task A_section_that_comes_back_to_a_path_taken_meanwhile()
    {
        await using var site = await Site.StartAsync();
        (await ScheduleAsync(site, 2, Under(s => s.Section, s => s.Other))).Expect(HttpStatusCode.OK);
        (await ScheduleAsync(site, 3, Slug(s => s.Bikes, "s"))).Expect(HttpStatusCode.OK);
        var problem = (await ScheduleAsync(site, 4, Beside(s => s.Section, s => s.Other))).Problem(HttpStatusCode.Conflict, "conflict", "routeTaken");
        Assert.Equal("/s/q", (string?)problem["path"]);
        (await ScheduleAsync(site, 4, Beside(s => s.Section, s => s.Other), Slug(s => s.Child, "r"))).Expect(HttpStatusCode.OK);
        await AllPublishAsync(site);
    }

    /// <summary>A page that only went along with the section above it comes from elsewhere as well, when it comes back to its own path by another way.</summary>
    [Fact]
    public async Task A_page_below_a_section_that_comes_back_to_a_path_taken_meanwhile()
    {
        await using var site = await Site.StartAsync(productsBelowS: true);
        (await PublishAsync(site, Slug(s => s.Product, "deep"))).Expect(HttpStatusCode.OK);
        (await ScheduleAsync(site, 2, Changes["section to /cars"])).Expect(HttpStatusCode.OK);
        (await ScheduleAsync(site, 3, Slug(s => s.Bikes, "q"))).Expect(HttpStatusCode.OK);
        Change[] back = [Slug(s => s.Other, "s"), Under(s => s.Child, s => s.Other)];
        var problem = (await ScheduleAsync(site, 4, back)).Problem(HttpStatusCode.Conflict, "conflict", "routeTaken");
        Assert.Equal("/s/q/deep", (string?)problem["path"]);
        (await ScheduleAsync(site, 4, [.. back, Slug(s => s.Deep, "deeper")])).Expect(HttpStatusCode.OK);
        await AllPublishAsync(site);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Sections_and_categories_that_swap_paths(bool inOneChangeset)
    {
        await using var site = await Site.StartAsync();
        if (inOneChangeset)
        {
            (await ScheduleAsync(site, 2, Slug(s => s.Section, "bikes"), Slug(s => s.Bikes, "s"))).Expect(HttpStatusCode.OK);
        }
        else
        {
            // The section comes to a path of its own, which the category takes as the section goes below another page.
            (await ScheduleAsync(site, 2, Slug(s => s.Section, "cars"))).Expect(HttpStatusCode.OK);
            (await ScheduleAsync(site, 3, Under(s => s.Section, s => s.Other), Slug(s => s.Bikes, "cars"))).Expect(HttpStatusCode.OK);
            (await ScheduleAsync(site, 4, NewPage("bikes", s => s.Root), NewPage("s", s => s.Root))).Expect(HttpStatusCode.OK);
        }
        // Two sections in one changeset, over what is scheduled before.
        (await ScheduleAsync(site, 5, Slug(s => s.Other, "news"), Slug(s => s.News, "other"))).Expect(HttpStatusCode.OK);
        (await PublishAsync(site, NewPage("unrelated", s => s.Root))).Expect(HttpStatusCode.OK);
        await AllPublishAsync(site);
        Assert.Equal(site.Child, await Routes.EntryAtAsync(site.Host, inOneChangeset ? "/bikes/q" : "/news/cars/q"));
        Assert.Equal(site.Product, await Routes.EntryAtAsync(site.Host, inOneChangeset ? "/s/q" : "/cars/q"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_clash_that_a_changeset_in_between_resolves(bool pageMoves)
    {
        await using var site = await Site.StartAsync();
        (await ScheduleAsync(site, 1, Changes["section to /cars"])).Expect(HttpStatusCode.OK);
        var resolves = pageMoves ? Slug(s => s.Child, "r") : Slug(s => s.Product, "r");
        (await ScheduleAsync(site, 3, resolves)).Expect(HttpStatusCode.OK);
        (await ScheduleAsync(site, 2, Changes["category to /cars"])).Problem(HttpStatusCode.Conflict, "conflict", "routeTaken");
        var later = (await ScheduleAsync(site, 4, Changes["category to /cars"])).Expect(HttpStatusCode.OK);
        Assert.Equal("scheduled", (string?)later.Json["changeset"]!["state"]);
        // The one that resolves it can't go any more.
        var resolving = await Database.ScalarTextAsync(site.Host, "SELECT id::text FROM aronia.changesets WHERE state = 'scheduled' ORDER BY publish_at LIMIT 1 OFFSET 1");
        Breaks(await site.Host.Authoring.PostJson($"changesets/{resolving}/unschedule"), "/cars/q");
        await AllPublishAsync(site);
    }

    [Fact]
    public async Task Another_site_has_paths_of_its_own()
    {
        await using var site = await Site.StartAsync();
        // The category has products on the docs site only.
        (await PublishAsync(site, Slug(s => s.Product, "elsewhere"))).Expect(HttpStatusCode.OK);
        await Routes.PageAsync(site.Host, "home", site: "docs");
        await Entries.CreateAndPublishAsync(site.Host, NewProduct("q", site.Bikes, "docs"));
        (await ScheduleAsync(site, 2, Changes["section to /cars"])).Expect(HttpStatusCode.OK);
        (await ScheduleAsync(site, 3, Changes["category to /cars"])).Expect(HttpStatusCode.OK);
        await AllPublishAsync(site);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Another_locale_has_paths_of_its_own(bool sectionFirst)
    {
        await using var site = await Site.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(site.Host);
        await LocaleAsync(root, "nb", "hjem");
        var section = await Entries.CreateAndPublishAsync(site.Host, Entries.Article("s", "s", author, root));
        await LocaleAsync(section, "nb", "s");
        var child = await Entries.CreateAndPublishAsync(site.Host, Entries.Article("q", "q", author, section));
        await LocaleAsync(child, "nb", "q");
        (await Cs.PatchAsync(site.Host, site.Bikes, null, new JsonObject { ["slug"] = "sykler", ["name"] = "Sykler" }, "nb")).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(site.Host, site.Bikes);
        await Entries.CreateAndPublishAsync(site.Host, NewProduct("q", site.Bikes, "docs"));
        Change InLocale(string entry, string locale) => async (s, changeset) =>
            (await Cs.PatchAsync(s.Host, entry, changeset, new JsonObject { ["slug"] = "cars" }, locale)).Expect(HttpStatusCode.OK);

        var (first, second) = sectionFirst ? (section, site.Bikes) : (site.Bikes, section);
        (await ScheduleAsync(site, 2, InLocale(first, "nb"))).Expect(HttpStatusCode.OK);
        Breaks(await PublishAsync(site, InLocale(second, "nb")), "/nb/cars/q");
        (await PublishAsync(site, InLocale(second, "en"))).Expect(HttpStatusCode.OK);
        await AllPublishAsync(site);

        async Task LocaleAsync(string entry, string locale, string slug)
        {
            (await Cs.PatchAsync(site.Host, entry, null, new JsonObject { ["slug"] = slug, ["heading"] = slug }, locale)).Expect(HttpStatusCode.OK);
            await Routes.PublishAsync(site.Host, entry);
        }
    }

    // Pages an earlier changeset changes move along with what a later one moves

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_page_changed_earlier_moves_with_the_section_above_it(bool scheduled)
    {
        await using var site = await Site.StartAsync();
        var edit = Slug(s => s.Child, "r");
        (scheduled ? await ScheduleAsync(site, 1, edit) : await PublishAsync(site, edit)).Expect(HttpStatusCode.OK);
        (await ScheduleAsync(site, 2, Changes["section to /x"])).Expect(HttpStatusCode.OK);
        // It is at /x/r then, and no longer at /s/r.
        var problem = (await ScheduleAsync(site, 3, NewBelow("r", s => s.Shelf))).Problem(HttpStatusCode.Conflict, "conflict", "routeTaken");
        Assert.Equal("/x/r", (string?)problem["path"]);
        Breaks(await PublishAsync(site, NewBelow("r", s => s.Shelf)), "/x/r");
        (await ScheduleAsync(site, 3, NewPage("s", s => s.Root))).Expect(HttpStatusCode.OK);
        await AllPublishAsync(site);
    }

    /// <summary>The state of a publish made now is what scheduled changesets are laid over, and what they move goes along too.</summary>
    [Fact]
    public async Task A_page_published_now_moves_with_what_is_scheduled()
    {
        await using var site = await Site.StartAsync();
        (await ScheduleAsync(site, 1, Changes["section to /x"])).Expect(HttpStatusCode.OK);
        (await ScheduleAsync(site, 2, NewBelow("new", s => s.Shelf))).Expect(HttpStatusCode.OK);
        (await ScheduleAsync(site, 2, Slug(s => s.Bikes, "s"), Slug(s => s.Product, "later"))).Expect(HttpStatusCode.OK);
        // Below the section now, at /x/new after the first.
        Breaks(await PublishAsync(site, NewPage("new", s => s.Section)), "/x/new");
        // At /s/later only until the section goes.
        (await PublishAsync(site, NewPage("later", s => s.Section))).Expect(HttpStatusCode.OK);
        await AllPublishAsync(site);
    }

    /// <summary>A product that an earlier changeset publishes moves with its category.</summary>
    [Fact]
    public async Task A_product_changed_earlier_moves_with_its_category()
    {
        await using var site = await Site.StartAsync();
        (await ScheduleAsync(site, 1, Slug(s => s.Product, "r"))).Expect(HttpStatusCode.OK);
        (await ScheduleAsync(site, 2, Changes["category to /cars"])).Expect(HttpStatusCode.OK);
        var problem = (await ScheduleAsync(site, 3, Slug(s => s.Child, "r"), Slug(s => s.Section, "cars"))).Problem(HttpStatusCode.Conflict, "conflict", "routeTaken");
        Assert.Equal("/cars/r", (string?)problem["path"]);
        // Its old address below the category's old one is free.
        (await ScheduleAsync(site, 3, Slug(s => s.Child, "r"), Slug(s => s.Section, "bikes"))).Expect(HttpStatusCode.OK);
        await AllPublishAsync(site);
    }

    // What it costs

    /// <summary>
    /// Redirects ask nothing more unless something moves to a path above theirs, and then one statement for the pages of the tree there and one for each
    /// mount or prefix, however many redirects there are.
    /// </summary>
    [Fact]
    public async Task A_redirect_asks_only_where_something_moves_above_it()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Counts round trips to a server; the statements are the same on both.");
        await using var site = await Site.StartAsync();
        async Task<long> AskedAsync(params Change[] changes)
        {
            var changeset = await DraftAsync(site, changes);
            var asked = await DerivedDraftRouteTests.RoundTripsAsync(site.Host, async () => (await site.Host.Authoring.PostJson($"changesets/{changeset}/publish?dryRun=true")).Expect(HttpStatusCode.OK));
            // Or its drafts would cost the next one something.
            (await site.Host.Authoring.PostConfirmed($"changesets/{changeset}/abandon", new JsonObject())).Expect(HttpStatusCode.OK);
            return asked;
        }

        // The first one also reads what the host keeps.
        await AskedAsync(Redirect("/elsewhere"));
        foreach (var (move, above) in new[] { ("category to /cars", "/cars"), ("section to /cars", "/cars"), ("mount to /other", "/other/2027") })
        {
            var apart = await AskedAsync([.. Changes[move], Redirect("/elsewhere/one")]);
            Assert.Equal(apart + 1, await AskedAsync([.. Changes[move], Redirect(above + "/one")]));
            var many = await AskedAsync([.. Changes[move], .. Enumerable.Range(0, 5).Select(i => Redirect($"/elsewhere/{i}"))]);
            Assert.Equal(many + 1, await AskedAsync([.. Changes[move], .. Enumerable.Range(0, 5).Select(i => Redirect($"{above}/{i}"))]));
        }
    }

    /// <summary>
    /// A publish asks no more for a section scheduled to move than for one that isn't there, whatever is below it but for its pages
    /// themselves, and nothing at all with nothing scheduled.
    /// </summary>
    [Fact]
    public async Task A_publish_asks_no_more_for_more_pages()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Counts round trips to a server; the statements are the same on both.");
        await using var site = await Site.StartAsync();
        (await ScheduleAsync(site, 2, Changes["section to /cars"])).Expect(HttpStatusCode.OK);
        var asked = new List<long>();
        foreach (var pages in new[] { 1, 40 })
        {
            // Pages at /cars/new-…, which are looked up below the section, all at once.
            for (var i = 0; i < pages; i++)
            {
                await Routes.PageAsync(site.Host, $"below-{pages}-{i}", site.Section);
            }
            var cars = await CategoryAsync(site.Host, $"cars-{pages}");
            var changeset = await DraftAsync(site, [Slug(s => cars, $"cars{pages}"), .. Enumerable.Range(0, pages).Select(i => NewPage($"new-{pages}-{i}", s => s.Section))]);
            asked.Add(await DerivedDraftRouteTests.RoundTripsAsync(site.Host, async () =>
                (await site.Host.Authoring.PostJson($"changesets/{changeset}/publish?dryRun=true")).Expect(HttpStatusCode.OK)));
        }
        Assert.Equal(asked[0], asked[1]);
    }

    /// <summary>What a scheduled changeset adds to every publish doesn't grow with the mounted pages of the ones before it, as long as it doesn't move their mount.</summary>
    [Fact]
    public async Task A_scheduled_changeset_asks_no_more_after_more_mounted_pages()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Counts round trips to a server; the statements are the same on both.");
        var few = await AskedAsync(stories: 5, later: 6) - await AskedAsync(stories: 5, later: 2);
        var many = await AskedAsync(stories: 40, later: 6) - await AskedAsync(stories: 40, later: 2);
        Assert.Equal(few, many);

        static async Task<long> AskedAsync(int stories, int later)
        {
            await using var site = await Site.StartAsync();
            (await ScheduleAsync(site, 1, [.. Enumerable.Range(0, stories).Select(i => (Change)((s, changeset) => Entries.CreateAsync(s.Host, Routes.Story($"n{i}").With("changeset", changeset))))])).Expect(HttpStatusCode.OK);
            for (var i = 0; i < later; i++)
            {
                (await ScheduleAsync(site, 2 + i, NewPage($"later-{i}", s => s.Root))).Expect(HttpStatusCode.OK);
            }
            var changeset = await DraftAsync(site, NewPage("unrelated", s => s.Root));
            return await DerivedDraftRouteTests.RoundTripsAsync(site.Host, async () => (await site.Host.Authoring.PostJson($"changesets/{changeset}/publish?dryRun=true")).Expect(HttpStatusCode.OK));
        }
    }
}
