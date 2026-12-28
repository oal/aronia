using System.Net;
using System.Text.Json.Nodes;
using Aronia.Hosting;
using Aronia.Operations.Changesets;
using Aronia.Problems;
using Aronia.Testing;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Operations;

namespace Aronia.IntegrationTests;

/// <summary>
/// One plan gives what its changes give one plan at a time, whichever order the plan names the types in and the entries'
/// ids have (docs/spec/04-schema.md#applying-plans): what a layer's drafts are mounted under, minimum visibilities beside
/// recomputed routes, and types whose routes trade paths.
/// </summary>
public sealed class SchemaPlanOrderTests
{
    private static async Task<AroniaTestHost> ApplyAsync(AroniaTestHost host, Action<JsonObject> model)
    {
        EditedModel.Use(model);
        return await host.RestartAsync();
    }

    /// <summary>Ids follow the clock, so entries created a second apart have ids in that order.</summary>
    private static void Later(AroniaTestHost host) => host.Clock.Advance(TimeSpan.FromSeconds(1));

    private static async Task<ProblemException> RefusedAsync(AroniaTestHost host, Action<JsonObject> model)
    {
        EditedModel.Use(model);
        return Assert.IsType<ProblemException>((await Assert.ThrowsAsync<AroniaStartupException>(host.StartReplicaAsync)).InnerException);
    }

    private static async Task ScheduleAsync(AroniaTestHost host, string changeset) =>
        (await host.Authoring.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddHours(1).ToString("O") })).Expect(HttpStatusCode.OK);

    private static async Task<string?> PreviewedAsync(AroniaTestHost host, string changeset, string path)
    {
        var token = await PreviewTests.PreviewTokenAsync(host, "main", shared: false, changeset);
        var reply = await host.Query.GetJson($"sites/main/resolve?path={path}", PreviewTests.With(token));
        return reply.Status == HttpStatusCode.OK ? (string?)reply.Json["entry"]?["id"] : null;
    }

    // What a changeset mounts pages under

    private static void Title(JsonObject m) => SchemaPlanTests.Type(m, "landingPage")["titleField"] = "summary";

    private static void Mount(JsonObject m) => EditedModel.RenameField(m, "settings", "newsPage", "storiesPage");

    private static void Mounted(JsonObject m) => EditedModel.RenameField(m, "story", "heading", "headline");

    private static readonly Dictionary<string, Action<JsonObject>> Changes = new() { ["title"] = Title, ["mount"] = Mount, ["mounted"] = Mounted };

    /// <summary>
    /// A changeset's mount is another page than the published one: its settings point elsewhere, or the changeset moves the
    /// page they point to. Its stories preview below it after the plan, whichever of the pages has the lower id.
    /// </summary>
    [Theory]
    [InlineData("title,mount", true, false)]
    [InlineData("title,mount", false, false)]
    [InlineData("title,mounted", true, false)]
    [InlineData("title,mounted", false, false)]
    [InlineData("mount", true, false)]
    [InlineData("title,mount", true, true)]
    [InlineData("mount", true, true)]
    [InlineData("title,mount,mounted", false, true)]
    public async Task A_changesets_own_mount_survives_the_plan(string plan, bool publishedFirst, bool movesPage)
    {
        EditedModel.Use(_ => { });
        await using var older = await EditedModel.StartAsync();
        var root = await Routes.PageAsync(older, "home");
        var ids = new Dictionary<string, string>();
        foreach (var slug in publishedFirst ? new[] { "news", "other" } : ["other", "news"])
        {
            Later(older);
            ids[slug] = await Routes.PageAsync(older, slug, root);
        }
        Later(older);
        var settings = await Routes.SettingsAsync(older, ids["news"]);
        var changeset = await Cs.CreateAsync(older);
        if (movesPage)
        {
            (await Routes.SlugAsync(older, ids["news"], "moved", changeset)).Expect(HttpStatusCode.OK);
        }
        else
        {
            (await Cs.PatchAsync(older, settings, changeset, new JsonObject { ["newsPage"] = ids["other"] })).Expect(HttpStatusCode.OK);
        }
        Later(older);
        var story = await Entries.CreateAsync(older, Routes.Story("created").With("changeset", changeset));
        var path = movesPage ? "/moved/2027/created" : "/other/2027/created";
        Assert.Equal(story, await PreviewedAsync(older, changeset, path));

        await using var host = await ApplyAsync(older, m =>
        {
            foreach (var change in plan.Split(','))
            {
                Changes[change](m);
            }
        });

        Assert.Equal(story, await PreviewedAsync(host, changeset, path));
        // A page drafted after the plan hangs off the same mount.
        Assert.Equal(await Entries.CreateAsync(host, Routes.Story("after").With("changeset", changeset)), await PreviewedAsync(host, changeset, path.Replace("created", "after", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Publishing_the_page_a_changeset_mounts_pages_under_keeps_the_mount_and_moves_it_with_the_page()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var (news, other) = (await Routes.PageAsync(host, "news", root), await Routes.PageAsync(host, "other", root));
        var settings = await Routes.SettingsAsync(host, news);
        var changeset = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, settings, changeset, new JsonObject { ["newsPage"] = other })).Expect(HttpStatusCode.OK);
        var story = await Entries.CreateAsync(host, Routes.Story("created").With("changeset", changeset));

        (await Cs.PatchAsync(host, other, null, new JsonObject { ["heading"] = "Another" })).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(host, other);
        Assert.Equal(story, await PreviewedAsync(host, changeset, "/other/2027/created"));

        (await Routes.SlugAsync(host, other, "elsewhere")).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(host, other);
        Assert.Equal(story, await PreviewedAsync(host, changeset, "/elsewhere/2027/created"));
        Assert.Null(await PreviewedAsync(host, changeset, "/other/2027/created"));
    }

    // A minimum visibility beside recomputed routes

    private static void Fallback(JsonObject m) => m["sites"]!.AsArray().Single(s => (string?)s!["id"] == "docs")!["fallbackRouting"] = "redirect";

    private static void Staff(JsonObject m) => SchemaPlanTests.Type(m, "author")["visibility"] = new JsonArray("staff");

    [Theory]
    [InlineData("together")]
    [InlineData("routing first")]
    [InlineData("visibility first")]
    public async Task A_type_narrows_below_what_requires_it_in_the_plan_that_recomputes_its_routes(string order)
    {
        EditedModel.Use(_ => { });
        await using var older = await EditedModel.StartAsync();
        var (author, article) = await Entries.DocsRootAsync(older);
        Assert.Equal(HttpStatusCode.NotFound, (await Routes.ResolveAsync(older, "/nb", "docs")).Status);

        var host = order == "together" ? older : await ApplyAsync(older, order == "routing first" ? Fallback : Staff);
        await using var halfway = host;
        await using var newer = await ApplyAsync(host, m =>
        {
            Fallback(m);
            Staff(m);
        });

        // The routes are the new ones, and the author is nobody's who the new model doesn't admit.
        Assert.Equal(("/en", 302), await Routes.RedirectAsync(newer, "/nb", "docs"));
        var served = (await Routes.ResolveAsync(newer, "/en", "docs")).Expect(HttpStatusCode.OK).Json["entry"]!;
        Assert.Equal(article, (string?)served["id"]);
        Assert.Null(served["fields"]!["author"]);
        Assert.Equal("restricted", (string?)(await newer.Query.GetJson($"entries/{author}?site=docs")).Json["reason"]);
        Assert.Empty((await newer.Query.GetJson("entries?site=docs&type=author")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray());

        // What is published stays until it is published again, when the new rules hold.
        (await Cs.PatchAsync(newer, article, null, new JsonObject { ["heading"] = "Welcome" }, "en")).Expect(HttpStatusCode.OK);
        Assert.Equal("referenceRestricted", (string?)(await newer.Authoring.PostJson($"entries/{article}/publish")).Json["reason"]);
    }

    // Types whose routes trade paths

    private static Action<JsonObject> Patterns(string[] product, string[] story) => m =>
    {
        // Products keep their category, stories get one, so either can hang off it.
        SchemaPlanTests.Type(m, "story")["fields"]!.AsArray().Add(EditedModel.Field(m, "product", "category").DeepClone());
        EditedModel.Field(m, "story", "category")["required"] = false;
        EditedModel.Field(m, "story", "category")["nullable"] = true;
        SchemaPlanTests.Type(m, "product")["route"]!["tokens"] = new JsonArray([.. product.Select(t => (JsonNode)t)]);
        SchemaPlanTests.Type(m, "story")["route"]!["tokens"] = new JsonArray([.. story.Select(t => (JsonNode)t)]);
    };

    private static async Task<string> PageAsync(AroniaTestHost host, string type, string slug, string category)
    {
        var fields = new JsonObject { ["slug"] = slug, ["category"] = category, [type == "product" ? "name" : "heading"] = slug };
        if (type == "story")
        {
            fields["publishedOn"] = "2027-03-01";
        }
        return await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = type, ["site"] = "main", ["fields"] = fields });
    }

    private static Task<string> CategoryAsync(AroniaTestHost host) =>
        Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "category", ["fields"] = new JsonObject { ["name"] = "Bikes", ["slug"] = "bikes" } });

    /// <summary>The plan names products first, so each case is there with the types in either part.</summary>
    [Theory]
    [InlineData("product", "story")]
    [InlineData("story", "product")]
    public async Task A_type_takes_a_path_another_type_frees_in_the_same_plan(string taking, string freeing)
    {
        static Action<JsonObject> With(string taking, string[] takes, string[] frees) => taking == "product" ? Patterns(takes, frees) : Patterns(frees, takes);
        EditedModel.Use(With(taking, ["literal:a", "slug"], ["literal:b", "slug"]));
        await using var older = await EditedModel.StartAsync();
        var category = await CategoryAsync(older);
        var (taker, freer) = (await PageAsync(older, taking, "x", category), await PageAsync(older, freeing, "x", category));

        await using var host = await ApplyAsync(older, With(taking, ["literal:b", "slug"], ["literal:c", "slug"]));

        Assert.Equal((taker, freer), (await Routes.EntryAtAsync(host, "/b/x"), await Routes.EntryAtAsync(host, "/c/x")));
        Assert.Equal(("/b/x", 301), await Routes.RedirectAsync(host, "/a/x"));
    }

    /// <summary>
    /// Both types have an x, and one page the other type has no counterpart to: where a page is now there is no redirect,
    /// and where none is the old URL leads to the page that was there.
    /// </summary>
    [Theory]
    [InlineData("literal:a", "slug", "literal:b", "slug")]
    [InlineData("literal:a", "ref:category:slug", "slug", "literal:b", "ref:category:slug", "slug")]
    [InlineData("literal:a", "ref:category:slug", "slug", "literal:b", "ref:category:slug", "field:publishedOn:yyyy", "slug")]
    public async Task Two_types_swap_paths(params string[] tokens)
    {
        var second = Array.IndexOf(tokens, "literal:b");
        var (a, b) = (tokens[..second], tokens[second..]);
        static string[] At(string[] pattern, string literal) => [literal, .. pattern[1..]];
        string[] Product(string literal) => At(a, literal);
        // A story's pattern may also gain the year as it moves.
        EditedModel.Use(Patterns(Product("literal:a"), At(a, "literal:b")));
        await using var older = await EditedModel.StartAsync();
        var category = await CategoryAsync(older);
        var below = a.Length > 2 ? "/bikes" : "";
        var year = b.Length > a.Length ? "/2027" : "";
        var ids = new Dictionary<string, string>();
        foreach (var (type, slug) in new[] { ("product", "x"), ("product", "p"), ("story", "x"), ("story", "s") })
        {
            ids[type + slug] = await PageAsync(older, type, slug, category);
        }
        Assert.Equal(ids["productp"], await Routes.EntryAtAsync(older, $"/a{below}/p"));

        await using var host = await ApplyAsync(older, Patterns(Product("literal:b"), At(b, "literal:a")));

        Assert.Equal(ids["productx"], await Routes.EntryAtAsync(host, $"/b{below}/x"));
        Assert.Equal(ids["productp"], await Routes.EntryAtAsync(host, $"/b{below}/p"));
        Assert.Equal(ids["storyx"], await Routes.EntryAtAsync(host, $"/a{below}{year}/x"));
        Assert.Equal(ids["storys"], await Routes.EntryAtAsync(host, $"/a{below}{year}/s"));
        Assert.Equal(($"/b{below}/p", 301), await Routes.RedirectAsync(host, $"/a{below}/p"));
        Assert.Equal(($"/a{below}{year}/s", 301), await Routes.RedirectAsync(host, $"/b{below}/s"));
        if (year.Length > 0)
        {
            // No story is at /a/bikes/x: the product that was there is what the URL leads to.
            Assert.Equal(($"/b{below}/x", 301), await Routes.RedirectAsync(host, $"/a{below}/x"));
        }
    }

    /// <summary>A plan that moves a prefix onto a path that another prefix left before it: the URLs from there still lead to their pages (#278).</summary>
    [Fact]
    public async Task A_type_that_comes_to_a_prefixs_old_path_leaves_the_urls_from_there()
    {
        EditedModel.Use(Patterns(["literal:a", "ref:category:slug", "slug"], ["literal:b", "ref:category:slug", "slug"]));
        await using var older = await EditedModel.StartAsync();
        var first = await CategoryAsync(older);
        var (left, shared) = (await PageAsync(older, "product", "p", first), await PageAsync(older, "product", "x", first));
        Later(older);
        (await Cs.PatchAsync(older, first, null, new JsonObject { ["slug"] = "cycles" }, "en")).Expect(System.Net.HttpStatusCode.OK);
        await Routes.PublishAsync(older, first);
        var story = await PageAsync(older, "story", "x", await CategoryAsync(older));
        Later(older);

        await using var host = await ApplyAsync(older, Patterns(["literal:a", "ref:category:slug", "slug"], ["literal:a", "ref:category:slug", "slug"]));

        Assert.Equal((story, shared), (await Routes.EntryAtAsync(host, "/a/bikes/x"), await Routes.EntryAtAsync(host, "/a/cycles/x")));
        Assert.Equal(("/a/cycles/p", 301), await Routes.RedirectAsync(host, "/a/bikes/p"));
        Assert.Equal(left, await Routes.EntryAtAsync(host, "/a/cycles/p"));
    }

    /// <summary>
    /// A plan that returns a prefix to a path it had and changes what is below it: only the prefix redirect that ends there knew
    /// the pages' URLs from the first time (#278). Another type below the same category stays elsewhere, comes along, or comes along changed.
    /// </summary>
    [Theory]
    [InlineData("literal:z", "literal:z", false)]
    [InlineData("literal:a", "literal:b", false)]
    [InlineData("literal:a", "literal:b", true)]
    public async Task A_prefix_that_returns_to_its_path_with_another_pattern_below_it_keeps_every_url(string other, string otherBetween, bool otherChanges)
    {
        static string[] Story(string literal, bool changed) => changed ? [literal, "ref:category:slug", "field:publishedOn:yyyy", "slug"] : [literal, "ref:category:slug", "slug"];
        // Products have no date: their pattern gains the name.
        static string[] Product(string literal, bool changed) => changed ? [literal, "ref:category:slug", "field:name", "slug"] : [literal, "ref:category:slug", "slug"];
        EditedModel.Use(Patterns(Product(other, false), Story("literal:a", false)));
        await using var first = await EditedModel.StartAsync();
        var category = await CategoryAsync(first);
        var urls = new UrlsSoFar();
        await urls.AddAsync(first, await PageAsync(first, "product", "p", category), await PageAsync(first, "story", "s", category));
        Later(first);
        await using var second = await ApplyAsync(first, Patterns(Product(otherBetween, false), Story("literal:b", false)));
        await urls.CheckAsync(second);
        Later(second);

        await using var host = await ApplyAsync(second, Patterns(Product(other, otherChanges), Story("literal:a", true)));

        await urls.CheckAsync(host);
        Assert.Contains("/a/bikes/2027/s", urls.All);
        Later(host);
        await RenameAsync(host, category, "cycles");
        await urls.CheckAsync(host);
    }

    // Two types below one category's prefix

    /// <summary>
    /// The prefix is two anchors at one path, which move together: a rename of the category leaves one prefix redirect for each
    /// and no redirect per page, there and back. Only the pages that left their paths themselves have redirects of their own.
    /// </summary>
    [Fact]
    public async Task Two_types_below_one_prefix_follow_the_category_without_a_redirect_per_page()
    {
        EditedModel.Use(Patterns(["literal:a", "ref:category:slug", "slug"], ["literal:a", "ref:category:slug", "slug"]));
        await using var host = await EditedModel.StartAsync();
        var category = await CategoryAsync(host);
        var urls = new UrlsSoFar();
        string[] pages = [await PageAsync(host, "product", "p", category), await PageAsync(host, "product", "q", category),
            await PageAsync(host, "story", "s", category), await PageAsync(host, "story", "t", category)];
        await urls.AddAsync(host, pages);
        foreach (var (slug, prefixes) in new[] { ("cycles", 1), ("wheels", 2), ("bikes", 2), ("cycles", 2) })
        {
            Later(host);
            await RenameAsync(host, category, slug);
            await urls.CheckAsync(host);
            Assert.Equal(0, await RedirectsAsync(host, "redirect"));
            Assert.Equal(2 * prefixes, await RedirectsAsync(host, "prefixRedirect"));
        }

        // A page of either type that leaves its path is still known at each one it had below the prefix's.
        foreach (var page in new[] { pages[0], pages[2] })
        {
            Later(host);
            (await Cs.PatchAsync(host, page, null, new JsonObject { ["slug"] = "new-" + page })).Expect(HttpStatusCode.OK);
            await Routes.PublishAsync(host, page);
        }
        Assert.Equal(6, await RedirectsAsync(host, "redirect"));
        Later(host);
        await RenameAsync(host, category, "rides");
        await urls.CheckAsync(host);
        Assert.Equal(6, await RedirectsAsync(host, "redirect"));
    }

    /// <summary>A plan that parts the two types: the paths they left together keep leading to both types' pages, wherever each prefix goes next.</summary>
    [Theory]
    [InlineData("literal:b", "literal:a")]
    [InlineData("literal:a", "literal:b")]
    [InlineData("literal:b", "literal:c")]
    public async Task Two_types_that_a_plan_parts_keep_the_urls_they_had_below_one_prefix(string product, string story)
    {
        EditedModel.Use(Patterns(["literal:a", "ref:category:slug", "slug"], ["literal:a", "ref:category:slug", "slug"]));
        await using var older = await EditedModel.StartAsync();
        var category = await CategoryAsync(older);
        var urls = new UrlsSoFar();
        await urls.AddAsync(older, await PageAsync(older, "product", "p", category), await PageAsync(older, "story", "s", category));
        foreach (var slug in new[] { "cycles", "wheels" })
        {
            Later(older);
            await RenameAsync(older, category, slug);
            await urls.CheckAsync(older);
        }
        Later(older);

        await using var parted = await ApplyAsync(older, Patterns([product, "ref:category:slug", "slug"], [story, "ref:category:slug", "slug"]));

        await urls.CheckAsync(parted);
        foreach (var slug in new[] { "cycles", "rides" })
        {
            Later(parted);
            await RenameAsync(parted, category, slug);
            await urls.CheckAsync(parted);
        }
        Later(parted);
        // And together again (the first model itself would be a rollback).
        await using var host = await ApplyAsync(parted, Patterns(["literal:d", "ref:category:slug", "slug"], ["literal:d", "ref:category:slug", "slug"]));
        await urls.CheckAsync(host);
        Later(host);
        await RenameAsync(host, category, "bikes");
        await urls.CheckAsync(host);
    }

    /// <summary>One type's last page leaves the category: its prefix is gone, and the other type's pages are still found at the paths both had.</summary>
    [Theory]
    [InlineData("product", "story")]
    [InlineData("story", "product")]
    public async Task A_type_that_has_no_page_left_below_a_shared_prefix_leaves_the_other_types_urls(string leaving, string staying)
    {
        EditedModel.Use(Patterns(["literal:a", "ref:category:slug", "slug"], ["literal:a", "ref:category:slug", "slug"]));
        await using var host = await EditedModel.StartAsync();
        var category = await CategoryAsync(host);
        var other = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "category", ["fields"] = new JsonObject { ["name"] = "Cars", ["slug"] = "cars" } });
        var urls = new UrlsSoFar();
        var leaver = await PageAsync(host, leaving, "l", category);
        await urls.AddAsync(host, leaver, await PageAsync(host, staying, "s", category));
        foreach (var slug in new[] { "cycles", "wheels" })
        {
            Later(host);
            await RenameAsync(host, category, slug);
            await urls.CheckAsync(host);
        }
        Later(host);
        (await Cs.PatchAsync(host, leaver, null, new JsonObject { ["category"] = other })).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(host, leaver);
        await urls.CheckAsync(host);
        foreach (var (moved, slug) in new[] { (category, "rides"), (other, "wheels"), (category, "bikes") })
        {
            Later(host);
            await RenameAsync(host, moved, slug);
            await urls.CheckAsync(host);
        }
    }

    /// <summary>Two settings fields that point to one page are two mounts at one path, which part when one points elsewhere.</summary>
    [Fact]
    public async Task Two_mounts_at_one_page_keep_every_url_together_and_apart()
    {
        EditedModel.Use(TwoMounts);
        await using var host = await EditedModel.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var (news, other) = (await Routes.PageAsync(host, "news", root), await Routes.PageAsync(host, "other", root));
        var settings = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "settings", ["site"] = "main", ["fields"] = new JsonObject { ["newsPage"] = news, ["productsPage"] = news },
        });
        var urls = new UrlsSoFar();
        await urls.AddAsync(host, await PageAsync(host, "product", "p", await CategoryAsync(host)), await Entries.CreateAndPublishAsync(host, Routes.Story("s")));
        foreach (var slug in new[] { "stories", "archive", "news", "stories" })
        {
            Later(host);
            (await Routes.SlugAsync(host, news, slug)).Expect(HttpStatusCode.OK);
            await Routes.PublishAsync(host, news);
            await urls.CheckAsync(host);
        }
        // The page's own old paths, and none for the pages below the mounts.
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.routes WHERE kind = 'redirect' AND entry_id <> $1::uuid", news));
        Later(host);
        (await Cs.PatchAsync(host, settings, null, new JsonObject { ["productsPage"] = other })).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(host, settings);
        await urls.CheckAsync(host);
        foreach (var (page, slug) in new[] { (news, "latest"), (other, "goods"), (news, "news") })
        {
            Later(host);
            (await Routes.SlugAsync(host, page, slug)).Expect(HttpStatusCode.OK);
            await Routes.PublishAsync(host, page);
            await urls.CheckAsync(host);
        }
    }

    [Fact]
    public async Task A_mount_that_gets_another_page_at_its_path_leaves_the_urls_of_the_mount_that_left_it()
    {
        EditedModel.Use(TwoMounts);
        await using var host = await EditedModel.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var (news, other, next) = (await Routes.PageAsync(host, "news", root), await Routes.PageAsync(host, "other", root), await Routes.PageAsync(host, "next", root));
        var settings = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "settings", ["site"] = "main", ["fields"] = new JsonObject { ["newsPage"] = news, ["productsPage"] = news },
        });
        var urls = new UrlsSoFar();
        await urls.AddAsync(host, await PageAsync(host, "product", "p", await CategoryAsync(host)), await Entries.CreateAndPublishAsync(host, Routes.Story("s")));
        Later(host);
        (await Cs.PatchAsync(host, settings, null, new JsonObject { ["productsPage"] = other })).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(host, settings);
        await urls.CheckAsync(host);

        Later(host);
        var changeset = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, news, changeset, new JsonObject { ["slug"] = "oldnews" })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, next, changeset, new JsonObject { ["slug"] = "news" })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, settings, changeset, new JsonObject { ["newsPage"] = next })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
        await urls.CheckAsync(host);
    }

    private static void TwoMounts(JsonObject m)
    {
        var field = EditedModel.Field(m, "settings", "newsPage").DeepClone();
        field["key"] = "productsPage";
        SchemaPlanTests.Type(m, "settings")["fields"]!.AsArray().Add(field);
        SchemaPlanTests.Type(m, "product")["route"]!["tokens"] = new JsonArray("mount:settings:productsPage", "slug");
    }

    private static Task<long> RedirectsAsync(AroniaTestHost host, string kind) =>
        Database.ScalarAsync(host, "SELECT count(*) FROM aronia.routes WHERE kind = $1", kind);

    private static async Task RenameAsync(AroniaTestHost host, string category, string slug)
    {
        (await Cs.PatchAsync(host, category, null, new JsonObject { ["slug"] = slug }, "en")).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(host, category);
    }

    /// <summary>Every URL some pages have had: each leads to its page, now and after whatever moves it.</summary>
    private sealed class UrlsSoFar
    {
        private readonly Dictionary<string, string> _pages = [];

        public IEnumerable<string> All => _pages.Keys;

        public async Task AddAsync(AroniaTestHost host, params string[] pages)
        {
            foreach (var page in pages)
            {
                _pages[await EarlierPrefixRedirectTests.UrlAsync(host, page)] = page;
            }
        }

        public async Task CheckAsync(AroniaTestHost host)
        {
            await AddAsync(host, [.. _pages.Values.Distinct()]);
            foreach (var (url, page) in _pages)
            {
                Assert.Equal((url, page), (url, await EarlierPrefixRedirectTests.FollowAsync(host, url)));
            }
        }
    }

    /// <summary>Another page at the same path in the end state refuses the plan, whichever type is first, and nothing is applied.</summary>
    [Fact]
    public async Task Types_that_end_up_on_one_path_refuse_the_plan()
    {
        EditedModel.Use(Patterns(["literal:a", "slug"], ["literal:b", "slug"]));
        await using var host = await EditedModel.StartAsync();
        var category = await CategoryAsync(host);
        var (product, story) = (await PageAsync(host, "product", "x", category), await PageAsync(host, "story", "x", category));

        Assert.Equal("routeTaken", (await RefusedAsync(host, Patterns(["literal:c", "slug"], ["literal:c", "slug"]))).Problem.Reason);

        Assert.Equal((product, story), (await Routes.EntryAtAsync(host, "/a/x"), await Routes.EntryAtAsync(host, "/b/x")));
    }

    /// <summary>
    /// A scheduled changeset that would publish on a path the plan gives to another page refuses it: one whose own page
    /// moves there with the plan, and one whose page is there and has it taken (through a moved prefix too).
    /// </summary>
    [Theory]
    [InlineData("story", "literal:a", "literal:b", "literal:c", "literal:c")]
    [InlineData("story", "literal:a", "literal:b", "literal:b", "literal:b")]
    [InlineData("product", "literal:a", "literal:b", "literal:b", "literal:b")]
    public async Task A_scheduled_changesets_page_on_a_path_of_the_end_state_refuses_the_plan(string scheduled, string product, string story, string newProduct, string newStory)
    {
        foreach (var prefix in new[] { false, true })
        {
            string[] At(string literal) => prefix ? [literal, "ref:category:slug", "slug"] : [literal, "slug"];
            EditedModel.Use(Patterns(At(product), At(story)));
            await using var host = await EditedModel.StartAsync();
            var category = await CategoryAsync(host);
            await PageAsync(host, scheduled == "story" ? "product" : "story", "x", category);
            var changeset = await Cs.CreateAsync(host);
            var body = new JsonObject
            {
                ["type"] = scheduled, ["site"] = "main", ["changeset"] = changeset,
                ["fields"] = new JsonObject { ["slug"] = "x", ["category"] = category, [scheduled == "story" ? "heading" : "name"] = "x" },
            };
            if (scheduled == "story")
            {
                body["fields"]!["publishedOn"] = "2027-03-01";
            }
            await Entries.CreateAsync(host, body);
            await ScheduleAsync(host, changeset);

            Assert.Equal("breaksScheduled", (await RefusedAsync(host, Patterns(At(newProduct), At(newStory)))).Problem.Reason);
        }
    }

    /// <summary>
    /// A new pattern that takes a value a scheduled changeset's page leaves empty (a text field, a reference) would make the
    /// changeset fail when it comes due, so it refuses the plan.
    /// </summary>
    [Theory]
    [InlineData("field:summary")]
    [InlineData("ref:category:slug")]
    public async Task A_pattern_that_needs_a_value_a_scheduled_changesets_page_leaves_empty_refuses_the_plan(string token)
    {
        static Action<JsonObject> With(string[] story) => m =>
        {
            Patterns(["literal:a", "slug"], story)(m);
            SchemaPlanTests.Type(m, "story")["fields"]!.AsArray().Add(new JsonObject
            {
                ["key"] = "summary", ["kind"] = "text", ["format"] = null, ["required"] = false, ["nullable"] = true, ["localized"] = false,
                ["default"] = null, ["constraints"] = new JsonObject(), ["builtIn"] = false,
            });
        };
        EditedModel.Use(With(["literal:b", "slug"]));
        await using var host = await EditedModel.StartAsync();
        await CategoryAsync(host);
        var changeset = await Cs.CreateAsync(host);
        await Entries.CreateAsync(host, new JsonObject
        {
            ["type"] = "story", ["site"] = "main", ["changeset"] = changeset,
            ["fields"] = new JsonObject { ["slug"] = "x", ["heading"] = "x", ["publishedOn"] = "2027-03-01" },
        });
        await ScheduleAsync(host, changeset);

        var refused = await RefusedAsync(host, With(["literal:b", token, "slug"]));

        Assert.Equal("breaksScheduled", refused.Problem.Reason);
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.schema_revisions"));
    }

    [Fact]
    public async Task A_scheduled_changesets_page_moves_with_types_that_swap_paths()
    {
        EditedModel.Use(Patterns(["literal:a", "slug"], ["literal:b", "slug"]));
        await using var older = await EditedModel.StartAsync();
        var category = await CategoryAsync(older);
        var product = await PageAsync(older, "product", "x", category);
        var changeset = await Cs.CreateAsync(older);
        var story = await Entries.CreateAsync(older, Routes.Story("x").With("changeset", changeset));
        await ScheduleAsync(older, changeset);

        await using var host = await ApplyAsync(older, Patterns(["literal:b", "slug"], ["literal:a", "slug"]));

        host.Clock.Advance(TimeSpan.FromHours(2));
        await host.Services.GetRequiredService<DueWorkPublisher>().RunDueAsync(TestContext.Current.CancellationToken);
        Assert.Equal((product, story), (await Routes.EntryAtAsync(host, "/b/x"), await Routes.EntryAtAsync(host, "/a/x")));
    }
}
