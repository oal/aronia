using System.Net;
using System.Text.Json.Nodes;
using Aronia.Testing;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>
/// Pages that share an address and leave it in one publish (a changeset, a schema plan or a direct publish) leave the
/// old address for the page that was served there before the publish: canonical over fallback, then the oldest fallback
/// entry. History rows never stay over a live canonical or fallback route, and manual redirects are never touched.
/// </summary>
public sealed class SharedRouteHistoryPublishTests
{
    private static void Tick(AroniaTestHost host) => host.Clock.Advance(TimeSpan.FromMinutes(1));

    private static async Task AddNbAsync(AroniaTestHost host, string entry, string slug, string? changeset = null, bool publish = true)
    {
        var made = await host.Authoring.PostJson($"entries/{entry}/locales", new JsonObject
        {
            ["locale"] = "nb", ["from"] = "en", ["fields"] = new JsonObject { ["slug"] = slug, ["heading"] = "Heading " + slug },
        });
        if (made.Status != HttpStatusCode.Created)
        {
            (await Cs.PatchAsync(host, entry, changeset, new JsonObject { ["slug"] = slug }, "nb")).Expect(HttpStatusCode.OK);
        }
        if (changeset is null && publish)
        {
            await Routes.PublishAsync(host, entry);
        }
    }

    private static async Task RenameEnAsync(AroniaTestHost host, string entry, string slug, string? changeset = null)
    {
        (await Cs.PatchAsync(host, entry, changeset, new JsonObject { ["slug"] = slug }, "en")).Expect(HttpStatusCode.OK);
        if (changeset is null)
        {
            await Routes.PublishAsync(host, entry);
        }
    }

    private static async Task PublishChangesetAsync(AroniaTestHost host, string changeset) =>
        (await host.Authoring.PostConfirmed($"changesets/{changeset}/publish", new JsonObject())).Expect(HttpStatusCode.OK);

    private static async Task<string> AtAsync(AroniaTestHost host, string path, string site)
    {
        var answer = await Routes.ResolveAsync(host, path, site);
        if (answer.Status != HttpStatusCode.OK)
        {
            return ((int)answer.Status).ToString();
        }
        return (string?)answer.Json["kind"] == "entry"
            ? "entry " + (string?)answer.Json["entry"]!["id"]
            : $"{(string?)answer.Json["kind"]} {(string?)answer.Json["location"]}";
    }

    private static Task<long> HistoryRowsAsync(AroniaTestHost host, string site, string path) =>
        Database.ScalarAsync(host, "SELECT count(*) FROM aronia.routes WHERE site_id = $1 AND path = $2 AND kind = 'redirect' AND source_entry_id IS NULL", site, path);

    private static async Task<(AroniaTestHost Host, string Root, string Section, Func<string, string?, Task<string>> Make)> TreeAsync()
    {
        var host = await Routes.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        Task<string> Make(string slug, string? parent) =>
            Entries.CreateAndPublishAsync(host, Entries.Article(slug, "Heading " + slug, author, parent).With("site", "canonical"));
        var root = await Make("home", null);
        await AddNbAsync(host, root, "hjem");
        var section = await Make("sec", root);
        await AddNbAsync(host, section, "seksjon");
        return (host, root, section, Make);
    }

    private static async Task<(string C, string F)> PairAsync(AroniaTestHost host, bool canonicalFirst, Func<string, Task<string>> make)
    {
        string canonical, fallback;
        if (canonicalFirst)
        {
            canonical = await make("cee");
            await AddNbAsync(host, canonical, "x");
            Tick(host);
            fallback = await make("x");
        }
        else
        {
            fallback = await make("x");
            Tick(host);
            canonical = await make("cee");
            await AddNbAsync(host, canonical, "x");
        }
        return (canonical, fallback);
    }

    private static async Task<(AroniaTestHost Host, string News)> MountAsync()
    {
        EditedModel.Use(m => m["sites"]!.AsArray().Single(s => (string?)s!["id"] == "docs")!["fallbackRouting"] = "canonical");
        var host = await EditedModel.StartAsync();
        var root = await Routes.PageAsync(host, "home", site: "docs");
        var news = await Routes.PageAsync(host, "news", root, "docs");
        await Routes.SettingsAsync(host, news, "docs");
        return (host, news);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Two_pages_sharing_a_tree_address_renamed_in_one_changeset_leave_it_to_the_canonical_page(bool canonicalFirst, bool canonicalAddedFirst)
    {
        var (host, _, section, make) = await TreeAsync();
        await using var _ = host;
        var (canonical, fallback) = await PairAsync(host, canonicalFirst, slug => make(slug, section));
        Assert.Equal("entry " + canonical, await AtAsync(host, "/nb/seksjon/x", "canonical"));
        Tick(host);
        var changeset = await Cs.CreateAsync(host);
        if (canonicalAddedFirst)
        {
            await AddNbAsync(host, canonical, "cny", changeset);
            await RenameEnAsync(host, fallback, "fny", changeset);
        }
        else
        {
            await RenameEnAsync(host, fallback, "fny", changeset);
            await AddNbAsync(host, canonical, "cny", changeset);
        }
        await PublishChangesetAsync(host, changeset);
        Assert.Equal("redirect /nb/seksjon/cny", await AtAsync(host, "/nb/seksjon/x", "canonical"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Two_fallback_pages_leaving_one_address_in_one_changeset_leave_it_to_the_oldest(bool fallbackOneRenamedFirst)
    {
        var (host, root, _, make) = await TreeAsync();
        await using var _ = host;
        var sectionOne = await make("s", root);
        var fallbackOne = await make("x", sectionOne);
        Tick(host);
        var sectionTwo = await make("tt", root);
        await AddNbAsync(host, sectionTwo, "s");
        var fallbackTwo = await make("x", sectionTwo);
        Assert.Equal("entry " + fallbackOne, await AtAsync(host, "/nb/s/x", "canonical"));
        Tick(host);
        var changeset = await Cs.CreateAsync(host);
        if (fallbackOneRenamedFirst)
        {
            await RenameEnAsync(host, fallbackOne, "one", changeset);
            await RenameEnAsync(host, fallbackTwo, "two", changeset);
        }
        else
        {
            await RenameEnAsync(host, fallbackTwo, "two", changeset);
            await RenameEnAsync(host, fallbackOne, "one", changeset);
        }
        await PublishChangesetAsync(host, changeset);
        Assert.Equal("redirect /nb/s/one", await AtAsync(host, "/nb/s/x", "canonical"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Two_pages_sharing_a_mounted_address_renamed_in_one_changeset_leave_it_to_the_canonical_page(bool canonicalFirst)
    {
        var (host, _) = await MountAsync();
        await using var _host = host;
        var (canonical, fallback) = await PairAsync(host, canonicalFirst, slug =>
            Entries.CreateAndPublishAsync(host, Routes.Story(slug, site: "docs", locale: "en")));
        Assert.Equal("entry " + canonical, await AtAsync(host, "/nb/news/2027/x", "docs"));
        Tick(host);
        var changeset = await Cs.CreateAsync(host);
        await AddNbAsync(host, canonical, "cny", changeset);
        await RenameEnAsync(host, fallback, "fny", changeset);
        await PublishChangesetAsync(host, changeset);
        Assert.Equal("redirect /nb/news/2027/cny", await AtAsync(host, "/nb/news/2027/x", "docs"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Section_and_hidden_fallback_renamed_together_leave_the_old_address_to_the_canonical_page(bool canonicalFirst)
    {
        var (host, _, section, make) = await TreeAsync();
        await using var _ = host;
        var (canonical, fallback) = await PairAsync(host, canonicalFirst, slug => make(slug, section));
        Tick(host);
        var changeset = await Cs.CreateAsync(host);
        await AddNbAsync(host, section, "del", changeset);
        await RenameEnAsync(host, fallback, "fny", changeset);
        await PublishChangesetAsync(host, changeset);
        Assert.Equal("entry " + canonical, await AtAsync(host, "/nb/del/x", "canonical"));
        Assert.Equal("redirect /nb/del/x", await AtAsync(host, "/nb/seksjon/x", "canonical"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Mount_returning_over_a_canonical_rename_leaves_the_live_fallback_address_with_no_history_row(bool canonicalFirst)
    {
        var (host, news) = await MountAsync();
        await using var _ = host;
        var (canonical, fallback) = await PairAsync(host, canonicalFirst, slug =>
            Entries.CreateAndPublishAsync(host, Routes.Story(slug, site: "docs", locale: "en")));
        Tick(host);
        await RenameEnAsync(host, news, "blog");
        Tick(host);
        var changeset = await Cs.CreateAsync(host);
        await RenameEnAsync(host, news, "news", changeset);
        await AddNbAsync(host, canonical, "cny", changeset);
        await PublishChangesetAsync(host, changeset);
        Assert.Equal("entry " + fallback, await AtAsync(host, "/nb/news/2027/x", "docs"));
        var over = await HistoryRowsAsync(host, "docs", "/nb/news/2027/x");
        Tick(host);
        await RenameEnAsync(host, news, "tid");
        Assert.Equal((0L, "redirect /nb/tid/2027/x"), (over, await AtAsync(host, "/nb/news/2027/x", "docs")));
    }

    [Fact]
    public async Task A_section_leaving_over_another_sections_fallback_clears_the_history_row_at_that_live_address()
    {
        var (host, root, _, make) = await TreeAsync();
        await using var _ = host;
        var sectionOne = await make("s", root);
        var fallbackOne = await make("x", sectionOne);
        Tick(host);
        var sectionTwo = await make("tt", root);
        await AddNbAsync(host, sectionTwo, "s");
        var canonical = await make("cc", sectionTwo);
        await AddNbAsync(host, canonical, "x");
        Assert.Equal("entry " + canonical, await AtAsync(host, "/nb/s/x", "canonical"));
        Tick(host);
        await AddNbAsync(host, sectionTwo, "t");
        Assert.Equal("entry " + fallbackOne, await AtAsync(host, "/nb/s/x", "canonical"));
        var over = await HistoryRowsAsync(host, "canonical", "/nb/s/x");
        Tick(host);
        await RenameEnAsync(host, sectionOne, "u");
        Assert.Equal("redirect /nb/u/x", await AtAsync(host, "/nb/s/x", "canonical"));
        Assert.Equal(0L, over);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_schema_plan_moving_a_shared_address_keeps_the_canonical_page_as_its_owner(bool canonicalFirst)
    {
        var (oldHost, _) = await MountAsync();
        await using var _ = oldHost;
        var (canonical, fallback) = await PairAsync(oldHost, canonicalFirst, slug =>
            Entries.CreateAndPublishAsync(oldHost, Routes.Story(slug, site: "docs", locale: "en")));
        Tick(oldHost);
        EditedModel.Use(m =>
        {
            m["sites"]!.AsArray().Single(s => (string?)s!["id"] == "docs")!["fallbackRouting"] = "canonical";
            SchemaPlanTests.Type(m, "story")["route"] = new JsonObject
            {
                ["tokens"] = new JsonArray("mount:settings:newsPage", "slug"), ["tree"] = false,
            };
        });
        await using var host = await oldHost.RestartAsync();
        Assert.Equal("entry " + canonical, await AtAsync(host, "/nb/news/x", "docs"));
        Assert.Equal("redirect /nb/news/x", await AtAsync(host, "/nb/news/2027/x", "docs"));
        // The owner matters once the two part.
        Tick(host);
        await AddNbAsync(host, canonical, "cny");
        Assert.Equal("redirect /nb/news/cny", await AtAsync(host, "/nb/news/2027/x", "docs"));
        Assert.Equal("entry " + fallback, await AtAsync(host, "/nb/news/x", "docs"));
    }

    [Fact]
    public async Task Old_addresses_survive_renames_unpublish_delete_and_restore_and_manual_redirects_are_untouched()
    {
        var (host, root, section, make) = await TreeAsync();
        await using var _ = host;
        var page = await make("p", section);
        foreach (var slug in new[] { "a", "b", "c" })
        {
            Tick(host);
            await RenameEnAsync(host, page, slug);
        }
        foreach (var slug in new[] { "p", "a", "b" })
        {
            Assert.Equal("redirect /nb/seksjon/c", await AtAsync(host, "/nb/seksjon/" + slug, "canonical"));
        }
        Tick(host);
        await AddNbAsync(host, section, "del");
        foreach (var slug in new[] { "p", "a", "b", "c" })
        {
            Assert.Equal("redirect /nb/del/c", await AtAsync(host, "/nb/seksjon/" + slug, "canonical"));
        }

        // A manual redirect from what is a fallback page's address is never touched by route history.
        var manual = await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "redirect", ["site"] = "canonical",
            ["fields"] = new JsonObject { ["from"] = "/nb/del/c", ["to"] = new JsonObject { ["kind"] = "external", ["href"] = "https://example.com/" } },
        });
        Assert.Equal(HttpStatusCode.Created, manual.Status);
        await host.Authoring.PostJson($"entries/{manual.Json!["entry"]!["id"]}/publish");
        var manualRows = await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.routes WHERE source_entry_id IS NOT NULL");
        Assert.Equal(1L, manualRows);
        Tick(host);
        await RenameEnAsync(host, page, "d");
        Tick(host);
        await RenameEnAsync(host, page, "c");
        Tick(host);
        await AddNbAsync(host, section, "seksjon");
        Tick(host);
        await AddNbAsync(host, section, "del");
        Assert.Equal(manualRows, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.routes WHERE source_entry_id IS NOT NULL"));

        (await host.Authoring.PostConfirmed($"entries/{page}/unpublish", new JsonObject())).Expect(HttpStatusCode.OK);
        Tick(host);
        await Routes.PublishAsync(host, page);
        foreach (var slug in new[] { "p", "a", "b", "c", "d" })
        {
            Assert.Equal(slug == "d" ? "404" : "redirect /nb/del/c", await AtAsync(host, "/nb/seksjon/" + slug, "canonical"));
        }
        (await host.Authoring.PostConfirmed($"entries/{page}/unpublish", new JsonObject())).Expect(HttpStatusCode.OK);
        var deleted = await host.Authoring.SendJsonAsync(HttpMethod.Delete, $"entries/{page}", null);
        if (deleted.Status == HttpStatusCode.OK)
        {
            (await host.Authoring.PostJson($"entries/{page}/restore", new JsonObject())).Expect(HttpStatusCode.OK);
        }
        Tick(host);
        await Routes.PublishAsync(host, page);
        Assert.Equal("redirect /nb/del/c", await AtAsync(host, "/nb/seksjon/a", "canonical"));
        Assert.Equal(manualRows, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.routes WHERE source_entry_id IS NOT NULL"));
    }

    [Fact]
    public async Task Swapping_pages_and_moving_a_mount_round_trip_keep_every_old_address()
    {
        var (host, news) = await MountAsync();
        await using var _ = host;
        Task<string> Make(string slug) => Entries.CreateAndPublishAsync(host, Routes.Story(slug, site: "docs", locale: "en"));
        var (a, b) = (await Make("a"), await Make("b"));
        for (var round = 0; round < 2; round++)
        {
            Tick(host);
            var changeset = await Cs.CreateAsync(host);
            await RenameEnAsync(host, a, round == 0 ? "b" : "a", changeset);
            await RenameEnAsync(host, b, round == 0 ? "a" : "b", changeset);
            await PublishChangesetAsync(host, changeset);
            Assert.Equal("entry " + (round == 0 ? b : a), await AtAsync(host, "/nb/news/2027/a", "docs"));
            Assert.Equal(0L, await HistoryRowsAsync(host, "docs", "/nb/news/2027/a") + await HistoryRowsAsync(host, "docs", "/nb/news/2027/b"));
        }
        Tick(host);
        await RenameEnAsync(host, news, "blog");
        Assert.Equal("redirect /nb/blog/2027/a", await AtAsync(host, "/nb/news/2027/a", "docs"));
        Tick(host);
        await RenameEnAsync(host, a, "z");
        Assert.Equal("redirect /nb/blog/2027/z", await AtAsync(host, "/nb/news/2027/a", "docs"));
        Tick(host);
        await RenameEnAsync(host, news, "news");
        Assert.Equal("redirect /nb/news/2027/z", await AtAsync(host, "/nb/news/2027/a", "docs"));
        Assert.Equal("redirect /nb/news/2027/z", await AtAsync(host, "/nb/blog/2027/a", "docs"));
        Assert.Equal("entry " + b, await AtAsync(host, "/nb/news/2027/b", "docs"));
        Assert.Equal("redirect /nb/news/2027/b", await AtAsync(host, "/nb/blog/2027/b", "docs"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Renaming_the_mount_page_and_hidden_fallback_in_one_changeset_keeps_old_address_on_canonical(bool canonicalFirst)
    {
        var (host, news) = await MountAsync();
        await using var _ = host;
        var (canonical, fallback) = await PairAsync(host, canonicalFirst, slug =>
            Entries.CreateAndPublishAsync(host, Routes.Story(slug, site: "docs", locale: "en")));
        Assert.Equal("entry " + canonical, await AtAsync(host, "/nb/news/2027/x", "docs"));
        Tick(host);
        var changeset = await Cs.CreateAsync(host);
        await RenameEnAsync(host, news, "blog", changeset);
        await RenameEnAsync(host, fallback, "fny", changeset);
        await PublishChangesetAsync(host, changeset);
        Assert.Equal("entry " + canonical, await AtAsync(host, "/nb/blog/2027/x", "docs"));
        Assert.Equal("redirect /nb/blog/2027/x", await AtAsync(host, "/nb/news/2027/x", "docs"));
    }

    [Fact]
    public async Task Renaming_the_mount_page_and_taking_hidden_fallback_down_in_one_changeset_keeps_old_address_on_canonical()
    {
        var (host, news) = await MountAsync();
        await using var _ = host;
        var (_, fallback) = await PairAsync(host, true, slug =>
            Entries.CreateAndPublishAsync(host, Routes.Story(slug, site: "docs", locale: "en")));
        Tick(host);
        var changeset = await Cs.CreateAsync(host);
        await RenameEnAsync(host, news, "blog", changeset);
        (await host.Authoring.PostJson($"entries/{fallback}/unpublish", new JsonObject { ["changeset"] = changeset })).Expect(HttpStatusCode.OK);
        await PublishChangesetAsync(host, changeset);
        Assert.Equal("redirect /nb/blog/2027/x", await AtAsync(host, "/nb/news/2027/x", "docs"));
    }

    private static Action<JsonObject> StoryPattern(params string[] tokens) => model =>
    {
        model["sites"]!.AsArray().Single(s => (string?)s!["id"] == "docs")!["fallbackRouting"] = "canonical";
        SchemaPlanTests.Type(model, "story")["fields"]!.AsArray().Add(EditedModel.Field(model, "product", "category").DeepClone());
        EditedModel.Field(model, "story", "category")["required"] = false;
        EditedModel.Field(model, "story", "category")["nullable"] = true;
        SchemaPlanTests.Type(model, "story")["route"]!["tokens"] = new JsonArray([.. tokens.Select(t => (JsonNode)t)]);
    };

    private static async Task<(AroniaTestHost Host, string Category, Func<string, Task<string>> Make)> ReferencePairHostAsync()
    {
        EditedModel.Use(StoryPattern("literal:s", "ref:category:slug", "slug"));
        var host = await EditedModel.StartAsync();
        var category = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "category", ["fields"] = new JsonObject { ["name"] = "Bikes", ["slug"] = "bikes" },
        });
        (await host.Authoring.PostJson($"entries/{category}/locales", new JsonObject
        {
            ["locale"] = "nb", ["from"] = "en", ["fields"] = new JsonObject { ["slug"] = "sykler" },
        })).Expect(HttpStatusCode.Created);
        await Routes.PublishAsync(host, category);
        return (host, category, async slug =>
        {
            var body = Routes.Story(slug, site: "docs", locale: "en");
            body["fields"]!["category"] = category;
            return await Entries.CreateAndPublishAsync(host, body);
        });
    }

    [Fact]
    public async Task Renaming_a_reference_prefix_category_and_hidden_fallback_in_one_changeset_keeps_old_address_on_canonical()
    {
        var (host, category, make) = await ReferencePairHostAsync();
        await using var _ = host;
        var (canonical, fallback) = await PairAsync(host, true, make);
        Assert.Equal("entry " + canonical, await AtAsync(host, "/nb/s/sykler/x", "docs"));
        Tick(host);
        var changeset = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, category, changeset, new JsonObject { ["slug"] = "hjul" }, "nb")).Expect(HttpStatusCode.OK);
        await RenameEnAsync(host, fallback, "fny", changeset);
        await PublishChangesetAsync(host, changeset);
        Assert.Equal("redirect /nb/s/hjul/x", await AtAsync(host, "/nb/s/sykler/x", "docs"));
    }

    [Fact]
    public async Task A_tree_fallback_hidden_behind_a_mounted_story_stays_behind_it_after_the_section_moves_and_it_is_renamed()
    {
        await using var host = await Routes.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var home = await Routes.PageAsync(host, "home", site: "canonical");
        var news = await Routes.PageAsync(host, "news", home, "canonical");
        var year = await Routes.PageAsync(host, "2027", news, "canonical");
        await Routes.SettingsAsync(host, news, "canonical");
        var treeFallback = await Entries.CreateAndPublishAsync(host, Entries.Article("x", "T", author, year).With("site", "canonical"));
        var mountedCanonical = await Entries.CreateAndPublishAsync(host, Routes.Story("cee", site: "canonical", locale: "en"));
        await AddNbAsync(host, mountedCanonical, "x");
        Assert.Equal("entry " + mountedCanonical, await AtAsync(host, "/nb/news/2027/x", "canonical"));
        Tick(host);
        (await Routes.SlugAsync(host, news, "blog")).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(host, news);
        Assert.Equal("redirect /nb/blog/2027/x", await AtAsync(host, "/nb/news/2027/x", "canonical"));
        Tick(host);
        await RenameEnAsync(host, treeFallback, "tny");
        Assert.Equal("entry " + mountedCanonical, await AtAsync(host, "/nb/blog/2027/x", "canonical"));
        Assert.Equal("redirect /nb/blog/2027/x", await AtAsync(host, "/nb/news/2027/x", "canonical"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_schema_plan_moving_a_story_prefix_and_pattern_rest_keeps_no_never_served_address(bool pair)
    {
        var (oldHost, _, make) = await ReferencePairHostAsync();
        await using var old = oldHost;
        string fallback;
        if (pair)
        {
            var (_, pairedFallback) = await PairAsync(oldHost, true, make);
            fallback = pairedFallback;
        }
        else
        {
            fallback = await make("x");
        }
        Tick(oldHost);
        EditedModel.Use(StoryPattern("literal:t", "ref:category:slug", "field:publishedOn:yyyy", "slug"));
        await using var host = await oldHost.RestartAsync();
        Assert.Equal(0L, await HistoryRowsAsync(host, "docs", "/nb/t/sykler/x"));
        Assert.Equal("redirect /nb/t/sykler/2027/x", await AtAsync(host, "/nb/s/sykler/x", "docs"));
        if (pair)
        {
            Tick(host);
            await RenameEnAsync(host, fallback, "fny");
            Assert.Equal("redirect /nb/t/sykler/2027/x", await AtAsync(host, "/nb/s/sykler/x", "docs"));
        }
    }
}
