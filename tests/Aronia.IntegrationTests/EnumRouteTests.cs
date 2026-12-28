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
/// A renamed enum member in a route pattern (docs/spec/04-schema.md#schema-migrations): the affected pages' URLs move when
/// the plan is applied. Stories are mounted by level (a field per locale), products hang off a category and have a level
/// too, and landing pages have one their URLs don't use.
/// </summary>
public sealed class EnumRouteTests
{
    private static Action<JsonObject> Model(string[] levels, JsonObject? renamedFrom = null, Action<JsonObject>? more = null) => m =>
    {
        m["enums"]!.AsArray().Insert(0, new JsonObject { ["name"] = "Level", ["values"] = new JsonArray([.. levels.Select(l => (JsonNode)l)]) });
        if (renamedFrom is not null)
        {
            m["enums"]![0]!["renamedFrom"] = renamedFrom.DeepClone();
        }
        foreach (var (type, localized, required) in new[] { ("story", true, true), ("product", false, true), ("landingPage", false, false) })
        {
            SchemaPlanTests.Type(m, type)["fields"]!.AsArray().Add(new JsonObject
            {
                ["key"] = "level", ["kind"] = "enum", ["format"] = null, ["required"] = required, ["nullable"] = !required, ["localized"] = localized,
                ["default"] = null, ["constraints"] = new JsonObject(), ["builtIn"] = false, ["enum"] = "Level",
            });
        }
        SchemaPlanTests.Type(m, "story")["route"]!["tokens"] = new JsonArray("mount:settings:newsPage", "field:level", "slug");
        SchemaPlanTests.Type(m, "product")["route"]!["tokens"] = new JsonArray("literal:products", "ref:category:slug", "field:level", "slug");
        more?.Invoke(m);
    };

    private static Action<JsonObject> Older => Model(["info", "warning"]);

    /// <summary><c>info</c> is <c>advice</c> now.</summary>
    private static Action<JsonObject> Renamed(Action<JsonObject>? more = null) => Model(["advice", "warning"], new JsonObject { ["advice"] = new JsonArray("info") }, more);

    /// <summary><c>info</c> became <c>warning</c>, which was a member already.</summary>
    private static Action<JsonObject> Merged => Model(["warning"], new JsonObject { ["warning"] = new JsonArray("info") });

    private static JsonObject Story(string slug, string level, string site = "main")
    {
        var story = Routes.Story(slug, site: site);
        story["fields"]!["level"] = level;
        return story;
    }

    /// <summary>The docs site's root and the news page stories are mounted under, in both locales, in main too.</summary>
    private static async Task MountAsync(AroniaTestHost host, string site)
    {
        var root = await Routes.PageAsync(host, "home", site: site);
        await Routes.SettingsAsync(host, await Routes.PageAsync(host, "news", root, site), site);
    }

    private static async Task ScheduleAsync(AroniaTestHost host, string changeset) =>
        (await host.Authoring.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddHours(1).ToString("O") })).Expect(HttpStatusCode.OK);

    private static Task<long> MovedAsync(AroniaTestHost host, string entry) =>
        Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events WHERE type = 'entry.moved' AND entry_id = $1::uuid", entry);

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    // The attribute comes a deploy after the member went (#406).
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task The_urls_of_pages_with_the_member_in_their_route_move_when_the_plan_is_applied(bool renamesTypes, bool late)
    {
        EditedModel.Use(Older);
        await using var older = await EditedModel.StartAsync();
        await MountAsync(older, "main");
        await MountAsync(older, "docs");
        var main = await Entries.CreateAndPublishAsync(older, Story("a", "info"));
        var kept = await Entries.CreateAndPublishAsync(older, Story("kept", "warning"));
        var docs = await Entries.CreateAsync(older, Story("a", "info", "docs"));
        (await older.Authoring.PostJson($"entries/{docs}/locales", new JsonObject
        {
            ["locale"] = "nb", ["fields"] = new JsonObject { ["slug"] = "en-a", ["heading"] = "En a", ["level"] = "info" },
        })).Expect(HttpStatusCode.Created);
        await Routes.PublishAsync(older, docs, new JsonObject { ["locales"] = new JsonArray("en", "nb") });
        var bikes = await Entries.CreateAndPublishAsync(older, new JsonObject { ["type"] = "category", ["fields"] = new JsonObject { ["name"] = "Bikes", ["slug"] = "bikes" } });
        var product = await Entries.CreateAndPublishAsync(older, new JsonObject
        {
            ["type"] = "product", ["site"] = "main", ["fields"] = new JsonObject { ["slug"] = "roadster", ["name"] = "Roadster", ["category"] = bikes, ["level"] = "info" },
        });
        // A page with the member in a field its URL doesn't use.
        var elsewhere = await Entries.CreateAndPublishAsync(older, Entries.LandingPage("elsewhere", site: "main",
            parent: await Routes.EntryAtAsync(older, "/"), extra: new JsonObject { ["level"] = "info" }));
        var drafted = await Entries.CreateAsync(older, Story("drafted", "info"));
        var changeset = await Cs.CreateAsync(older);
        (await Cs.PatchAsync(older, main, changeset, new JsonObject { ["heading"] = "Scheduled" })).Expect(HttpStatusCode.OK);
        var created = Story("created", "info");
        created["changeset"] = changeset;
        var inChangeset = await Entries.CreateAsync(older, created);
        await ScheduleAsync(older, changeset);
        Assert.Equal(docs, await Routes.EntryAtAsync(older, "/nb/news/info/en-a", "docs"));
        var published = await Database.ScalarTextAsync(older, "SELECT CAST(published_version_id AS text) FROM aronia.parts WHERE entry_id = $1::uuid AND locale = 'en'", main);
        var versions = await Database.ScalarAsync(older, "SELECT count(*) FROM aronia.versions");

        if (late)
        {
            EditedModel.Use(Model(["advice", "warning"]));
        }
        await using var last = late ? await older.RestartAsync() : null;
        Assert.Equal(late ? main : null, last is null ? null : await Routes.EntryAtAsync(last, "/news/info/a"));

        EditedModel.Use(Renamed(m =>
        {
            if (renamesTypes)
            {
                EditedModel.RenameField(m, "settings", "newsPage", "storiesPage");
                EditedModel.RenameType(m, "story", "dispatch");
                EditedModel.RenameType(m, "settings", "website");
            }
        }));
        await using var host = await (last ?? older).RestartAsync();

        // Every locale and site, with a redirect from the old path; pages at another member stay.
        foreach (var (entry, site, from, to) in new[]
        {
            (main, "main", "/news/info/a", "/news/advice/a"), (docs, "docs", "/en/news/info/a", "/en/news/advice/a"), (docs, "docs", "/nb/news/info/en-a", "/nb/news/advice/en-a"),
            (product, "main", "/products/bikes/info/roadster", "/products/bikes/advice/roadster"),
        })
        {
            Assert.Equal(entry, await Routes.EntryAtAsync(host, to, site));
            Assert.Equal((to, 301), await Routes.RedirectAsync(host, from, site));
        }
        Assert.Equal(kept, await Routes.EntryAtAsync(host, "/news/warning/kept"));
        Assert.Equal(elsewhere, await Routes.EntryAtAsync(host, "/elsewhere"));
        Assert.Equal((1, 1, 0, 0), (await MovedAsync(host, main), await MovedAsync(host, product), await MovedAsync(host, kept), await MovedAsync(host, elsewhere)));

        // The event purges the page, and the misses and route sets of its site and locale.
        foreach (var tag in new[] { $"e:{main}", "r:main:en", $"l:main:{(renamesTypes ? "dispatch" : "story")}:en" })
        {
            Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events WHERE type = 'entry.moved' AND entry_id = $1::uuid AND $2 = ANY(cache_tags)", main, tag));
        }

        // Nothing was published: the document holds the new member and URL, the version is the one from before.
        var served = (await Routes.ResolveAsync(host, "/news/advice/a")).Json["entry"]!;
        Assert.Equal(("advice", "/news/advice/a", "Story a"), ((string?)served["fields"]!["level"], (string?)served["sys"]!["url"], (string?)served["fields"]!["heading"]));
        Assert.Equal(published, await Database.ScalarTextAsync(host, "SELECT CAST(published_version_id AS text) FROM aronia.parts WHERE entry_id = $1::uuid AND locale = 'en'", main));
        Assert.Equal(versions, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.versions"));

        // Drafted pages preview at their new paths, in the shared draft and in the changeset.
        var shared = PreviewTests.With(await PreviewTests.PreviewTokenAsync(host, "main", shared: true));
        var stack = PreviewTests.With(await PreviewTests.PreviewTokenAsync(host, "main", shared: false, changeset));
        foreach (var (reader, entry, path) in new[] { (shared, drafted, "/news/advice/drafted"), (stack, inChangeset, "/news/advice/created"), (stack, main, "/news/advice/a") })
        {
            Assert.Equal(entry, (string?)(await host.Query.GetJson($"sites/main/resolve?path={path}", reader)).Expect(HttpStatusCode.OK).Json["entry"]?["id"]);
        }

        // The scheduled changeset publishes there, and a correction later moves nothing.
        host.Clock.Advance(TimeSpan.FromHours(2));
        await host.Services.GetRequiredService<DueWorkPublisher>().RunDueAsync(TestContext.Current.CancellationToken);
        Assert.Equal(inChangeset, await Routes.EntryAtAsync(host, "/news/advice/created"));
        Assert.Equal("Scheduled", (string?)(await Routes.ResolveAsync(host, "/news/advice/a")).Json["entry"]!["fields"]!["heading"]);
    }

    private static async Task<ProblemException> RefusedAsync(AroniaTestHost older)
    {
        EditedModel.Use(Merged);
        return Assert.IsType<ProblemException>((await Assert.ThrowsAsync<AroniaStartupException>(older.StartReplicaAsync)).InnerException);
    }

    [Fact]
    public async Task Pages_that_would_share_a_path_refuse_the_plan_and_nothing_is_applied()
    {
        EditedModel.Use(Older);
        await using var older = await EditedModel.StartAsync();
        await MountAsync(older, "main");
        var first = await Entries.CreateAndPublishAsync(older, Story("first", "info"));
        var info = await Entries.CreateAndPublishAsync(older, Story("a", "info"));
        var warning = await Entries.CreateAndPublishAsync(older, Story("a", "warning"));

        var refused = await RefusedAsync(older);

        Assert.Equal("routeTaken", refused.Problem.Reason);
        Assert.Contains("/news/warning/a", refused.Message, StringComparison.Ordinal);
        foreach (var (entry, path) in new[] { (first, "/news/info/first"), (info, "/news/info/a"), (warning, "/news/warning/a") })
        {
            Assert.Equal(entry, await Routes.EntryAtAsync(older, path));
        }
        Assert.Equal(1, await Database.ScalarAsync(older, "SELECT count(*) FROM aronia.schema_revisions"));
    }

    [Fact]
    public async Task A_path_a_scheduled_changeset_takes_refuses_the_plan()
    {
        EditedModel.Use(Older);
        await using var older = await EditedModel.StartAsync();
        await MountAsync(older, "main");
        await Entries.CreateAndPublishAsync(older, Story("a", "info"));
        var changeset = await Cs.CreateAsync(older);
        var created = Story("a", "warning");
        created["changeset"] = changeset;
        await Entries.CreateAsync(older, created);
        await ScheduleAsync(older, changeset);

        Assert.Equal("breaksScheduled", (await RefusedAsync(older)).Problem.Reason);
    }

    /// <summary>
    /// Two pages only scheduled changesets have, on one path once the members are one: in one changeset, or in two that come
    /// due after each other. Stories hang off a mount, products off a category, whether anything is published below them or not.
    /// </summary>
    [Theory]
    [InlineData("story", false, false)]
    [InlineData("story", false, true)]
    [InlineData("story", true, false)]
    [InlineData("story", true, true)]
    [InlineData("product", false, false)]
    [InlineData("product", false, true)]
    [InlineData("product", true, false)]
    [InlineData("product", true, true)]
    public async Task New_pages_of_scheduled_changesets_that_would_share_a_path_refuse_the_plan(string type, bool separate, bool published)
    {
        EditedModel.Use(Older);
        await using var older = await EditedModel.StartAsync();
        await MountAsync(older, "main");
        var category = await Entries.CreateAndPublishAsync(older, new JsonObject { ["type"] = "category", ["fields"] = new JsonObject { ["name"] = "Bikes", ["slug"] = "bikes" } });
        JsonObject Page(string slug, string level) => type == "story"
            ? Story(slug, level)
            : new JsonObject { ["type"] = "product", ["site"] = "main", ["fields"] = new JsonObject { ["slug"] = slug, ["name"] = slug, ["category"] = category, ["level"] = level } };
        var below = type == "story" ? "/news" : "/products/bikes";
        var live = published ? await Entries.CreateAndPublishAsync(older, Page("live", "info")) : null;
        var first = await Cs.CreateAsync(older);
        var second = separate ? await Cs.CreateAsync(older) : first;
        await Entries.CreateAsync(older, Page("a", "info").With("changeset", first));
        await Entries.CreateAsync(older, Page("a", "warning").With("changeset", second));
        foreach (var changeset in new[] { first, second }.Distinct())
        {
            await ScheduleAsync(older, changeset);
        }

        Assert.Equal("breaksScheduled", (await RefusedAsync(older)).Problem.Reason);

        Assert.Equal(live, await Routes.EntryAtAsync(older, below + "/info/live"));
        Assert.Equal(1, await Database.ScalarAsync(older, "SELECT count(*) FROM aronia.schema_revisions"));
    }

    /// <summary>A published page and a scheduled changeset's new one, whichever of them has the member that goes.</summary>
    [Theory]
    [InlineData("info", "warning")]
    [InlineData("warning", "info")]
    public async Task A_scheduled_changesets_new_page_that_would_share_a_published_pages_path_refuses_the_plan(string published, string created)
    {
        EditedModel.Use(Older);
        await using var older = await EditedModel.StartAsync();
        await MountAsync(older, "main");
        var live = await Entries.CreateAndPublishAsync(older, Story("a", published));
        var changeset = await Cs.CreateAsync(older);
        await Entries.CreateAsync(older, Story("a", created).With("changeset", changeset));
        await ScheduleAsync(older, changeset);

        Assert.Equal("breaksScheduled", (await RefusedAsync(older)).Problem.Reason);

        Assert.Equal(live, await Routes.EntryAtAsync(older, $"/news/{published}/a"));
    }
}
