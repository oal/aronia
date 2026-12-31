using System.Net;
using System.Text.Json.Nodes;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// A draft document's visibility (docs/spec/09-security.md#visibility-m20) is the entry's own in the layer, its type's
/// minimum and its parent's effective one, so it follows each of them: for drafts of the page that changed, of the pages
/// below it, and of pages drafted under any of these that were never published.
/// </summary>
public sealed class DraftVisibilityTests
{
    private sealed record Tree(string Home, string Section, string Page, string Deep, string New, string Below, string InChangeset, string Changeset);

    private static async Task<string> FolderAsync(AroniaTestHost host, string slug, string parent) =>
        await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "folderPage", ["site"] = "main", ["parent"] = parent, ["fields"] = new JsonObject { ["heading"] = slug, ["slug"] = slug } });

    private static Task<string> DraftedAsync(AroniaTestHost host, string slug, string parent, string? changeset = null)
    {
        var body = Entries.LandingPage(slug, slug, "main", parent);
        return Entries.CreateAsync(host, changeset is null ? body : body.With("changeset", changeset));
    }

    /// <summary>Home, a folder under it, two pages deep below that (drafted in both layers), and pages drafted under each that were never published.</summary>
    private static async Task<Tree> SeedAsync(AroniaTestHost host)
    {
        var home = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        var section = await FolderAsync(host, "section", home);
        var page = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("page", "Page", "main", section));
        var deep = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("deep", "Deep", "main", page));
        var changeset = await Cs.CreateAsync(host);
        foreach (var layer in new[] { null, changeset })
        {
            (await Cs.PatchAsync(host, page, layer, new JsonObject { ["summary"] = "Edited" })).Expect(HttpStatusCode.OK);
            (await Cs.PatchAsync(host, deep, layer, new JsonObject { ["summary"] = "Edited" })).Expect(HttpStatusCode.OK);
        }
        return new Tree(home, section, page, deep, await DraftedAsync(host, "new", section), await DraftedAsync(host, "below", deep),
            await DraftedAsync(host, "layered", page, changeset), changeset);
    }

    /// <summary>Each drafted page's visibility in each layer, by name.</summary>
    private static async Task AssertAsync(AroniaTestHost host, Tree at, string expected)
    {
        foreach (var (name, entry) in new[] { ("page", at.Page), ("deep", at.Deep), ("new", at.New), ("below", at.Below), ("layered", at.InChangeset) })
        {
            Assert.Equal((name, expected), (name, await Database.ScalarTextAsync(host,
                "SELECT CASE WHEN min(visibility) = max(visibility) THEN min(visibility) ELSE min(visibility) || ' and ' || max(visibility) END FROM aronia.draft_documents WHERE entry_id = $1::uuid", entry)));
        }
    }

    private static async Task SetAsync(AroniaTestHost host, string entry, string visibility, string? changeset = null)
    {
        var body = new JsonObject { ["visibility"] = new JsonArray(visibility) };
        (await host.Authoring.PostConfirmed($"entries/{entry}/visibility", changeset is null ? body : body.With("changeset", changeset))).Expect(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("folderPage")]
    [InlineData("landingPage")]
    public async Task A_plan_that_changes_a_minimum_visibility_reaches_the_drafts(string type)
    {
        EditedModel.Use(_ => { });
        await using var host = await EditedModel.StartAsync();
        var at = await SeedAsync(host);
        await AssertAsync(host, at, "public");

        EditedModel.Use(m => SchemaPlanTests.Type(m, type)["visibility"] = new JsonArray("members"));
        await using var narrowed = await host.RestartAsync();
        await AssertAsync(narrowed, at, "members");

        EditedModel.Use(m => SchemaPlanTests.Type(m, type)["visibility"] = new JsonArray("members", "staff"));
        await using var widened = await narrowed.RestartAsync();
        await SchemaPlanTests.ApplyAsync(widened, allowDestructive: true);
        await AssertAsync(widened, at, "members|staff");
    }

    [Fact]
    public async Task A_changed_minimum_reaches_the_drafts_below_a_page_that_was_taken_down()
    {
        EditedModel.Use(_ => { });
        await using var host = await EditedModel.StartAsync();
        var home = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", "main"));
        var down = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("down", "Down", "main", home));
        (await host.Authoring.PostJson($"entries/{down}/unpublish")).Expect(HttpStatusCode.OK);
        var draft = await Entries.CreateAsync(host, Entries.LandingPage("draft", "Draft", "main", down));

        EditedModel.Use(m => SchemaPlanTests.Type(m, "landingPage")["visibility"] = new JsonArray("members"));
        await using var newer = await host.RestartAsync();

        foreach (var entry in new[] { down, draft })
        {
            Assert.Equal("members", await Database.ScalarTextAsync(newer, "SELECT min(visibility) FROM aronia.draft_documents WHERE entry_id = $1::uuid", entry));
        }
        Assert.Equal("public", await Database.ScalarTextAsync(newer, "SELECT effective_visibility FROM aronia.entries WHERE id = $1::uuid", down));
    }

    [Fact]
    public async Task A_plan_that_changes_the_minimum_of_shared_entries_reaches_their_drafts()
    {
        EditedModel.Use(_ => { });
        await using var host = await EditedModel.StartAsync();
        var (published, drafted) = (await Entries.CreateAndPublishAsync(host, Entries.Author("Kari")), await Entries.CreateAsync(host, Entries.Author("Ola")));
        var changeset = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, published, changeset, new JsonObject { ["name"] = "Kari N" })).Expect(HttpStatusCode.OK);

        EditedModel.Use(m => SchemaPlanTests.Type(m, "author")["visibility"] = new JsonArray("staff"));
        await using var newer = await host.RestartAsync();

        foreach (var entry in new[] { published, drafted })
        {
            Assert.Equal("staff", await Database.ScalarTextAsync(newer, "SELECT CASE WHEN min(visibility) = max(visibility) THEN min(visibility) ELSE min(visibility) || ' and ' || max(visibility) END FROM aronia.draft_documents WHERE entry_id = $1::uuid", entry));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Setting_a_visibility_reaches_the_drafts_below(bool inChangeset)
    {
        await using var host = await Hosts.StartAsync();
        var at = await SeedAsync(host);
        var changeset = inChangeset ? await Cs.CreateAsync(host) : null;

        await SetAsync(host, at.Section, "members", changeset);
        if (changeset is not null)
        {
            await AssertAsync(host, at, "public");
            (await host.Authoring.PostConfirmed($"changesets/{changeset}/publish", new JsonObject())).Expect(HttpStatusCode.OK);
        }

        await AssertAsync(host, at, "members");
        await SetAsync(host, at.Section, "public");
        await AssertAsync(host, at, "public");
    }

    /// <summary>
    /// Setting a page's visibility projects the drafts below it again; each page is read and written in the batch, not with
    /// round trips of its own, whatever their number or layer.
    /// </summary>
    [Fact]
    public async Task Setting_a_visibility_projects_many_drafts_below_in_the_same_round_trips()
    {
        Assert.SkipWhen(Aronia.TestStorage.SqliteTestStorage.Selected, "Counts Postgres round trips; what is read and written is decided in the core, for both storages.");
        await using var host = await Hosts.StartAsync();
        var home = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        var changeset = await Cs.CreateAsync(host);
        var live = new Dictionary<int, long>();
        var unplaced = new Dictionary<int, long>();
        foreach (var size in new[] { 10, 200 })
        {
            var published = await Entries.CreateAndPublishAsync(host, Entries.LandingPage($"live-{size}", "Live", "main", home));
            var draft = await DraftedAsync(host, $"unplaced-{size}", home);
            for (var i = 0; i < size; i++)
            {
                var layer = i % 2 == 0 ? null : changeset;
                await DraftedAsync(host, $"d-{size}-{i}", published, layer);
                await DraftedAsync(host, $"u-{size}-{i}", draft, layer);
            }
            live[size] = await DerivedDraftRouteTests.RoundTripsAsync(host, async () =>
                await host.ExecuteAsync(new Aronia.Operations.Entries.SetEntryVisibility { Entry = new Aronia.Content.EntryRef(Guid.Parse(published)), Visibility = ["members"] }));
            unplaced[size] = await DerivedDraftRouteTests.RoundTripsAsync(host, async () =>
                await host.ExecuteAsync(new Aronia.Operations.Entries.SetEntryVisibility { Entry = new Aronia.Content.EntryRef(Guid.Parse(draft)), Visibility = ["members"] }));
        }
        // The order of the drafts' layers follows their ids, and one more batch may be sent where the layer changes.
        Assert.InRange(live[200], live[10] - 1, live[10] + 1);
        Assert.InRange(unplaced[200], unplaced[10] - 1, unplaced[10] + 1);
    }

    /// <summary>Below a page that isn't live too: taken down whole or by its locale, or never published, set now or in a changeset.</summary>
    [Theory]
    [InlineData("unpublished", false)]
    [InlineData("unpublished", true)]
    [InlineData("byLocale", false)]
    [InlineData("byLocale", true)]
    [InlineData("new", false)]
    public async Task Setting_the_visibility_of_a_page_that_isnt_live_reaches_the_drafts_below(string how, bool inChangeset)
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var down = await Entries.CreateAsync(host, Entries.Article("down", "Down", author, parent: root));
        if (how != "new")
        {
            (await host.Authoring.PostConfirmed($"entries/{down}/publish", new JsonObject())).Expect(HttpStatusCode.OK);
            (await host.Authoring.PostConfirmed($"entries/{down}/unpublish", how == "byLocale" ? new JsonObject { ["locales"] = new JsonArray("en") } : new JsonObject())).Expect(HttpStatusCode.OK);
        }
        var other = await Cs.CreateAsync(host);
        string[] drafts = [await Entries.CreateAsync(host, Entries.Article("draft", "Draft", author, parent: down)),
            await Entries.CreateAsync(host, Entries.Article("layered", "Layered", author, parent: down).With("changeset", other))];
        var changeset = inChangeset ? await Cs.CreateAsync(host) : null;

        foreach (var visibility in new[] { "members", "public" })
        {
            await SetAsync(host, down, visibility, changeset);
            if (changeset is not null)
            {
                (await host.Authoring.PostConfirmed($"changesets/{changeset}/publish", new JsonObject())).Expect(HttpStatusCode.OK);
                changeset = await Cs.CreateAsync(host);
            }
            foreach (var draft in drafts)
            {
                Assert.Equal(visibility, await Database.ScalarTextAsync(host, "SELECT max(visibility) FROM aronia.draft_documents WHERE entry_id = $1::uuid", draft));
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Moving_a_page_reaches_the_drafts_below(bool inChangeset)
    {
        await using var host = await Hosts.StartAsync();
        var at = await SeedAsync(host);
        var members = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("members", "Members", "main", at.Home));
        await SetAsync(host, members, "members");
        var changeset = inChangeset ? await Cs.CreateAsync(host) : null;

        (await Routes.MoveAsync(host, at.Section, changeset is null ? new JsonObject { ["parent"] = members } : new JsonObject { ["parent"] = members, ["changeset"] = changeset })).Expect(HttpStatusCode.OK);
        if (changeset is not null)
        {
            await AssertAsync(host, at, "public");
            (await host.Authoring.PostConfirmed($"changesets/{changeset}/publish", new JsonObject())).Expect(HttpStatusCode.OK);
        }

        await AssertAsync(host, at, "members");
    }

    /// <summary>A page that isn't published takes its visibility when it publishes; pages drafted under it follow then.</summary>
    [Fact]
    public async Task Publishing_a_page_for_the_first_time_reaches_the_drafts_below()
    {
        await using var host = await Hosts.StartAsync();
        var home = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        var section = await DraftedAsync(host, "section", home);
        var below = await DraftedAsync(host, "below", section);
        await SetAsync(host, section, "members");

        (await host.Authoring.PostConfirmed($"entries/{section}/publish", new JsonObject())).Expect(HttpStatusCode.OK);

        Assert.Equal("members", await Database.ScalarTextAsync(host, "SELECT visibility FROM aronia.draft_documents WHERE entry_id = $1::uuid", below));
    }

    /// <summary>The same when what it takes is the visibility of the page above it.</summary>
    [Fact]
    public async Task Publishing_a_page_for_the_first_time_under_a_narrower_one_reaches_the_drafts_below()
    {
        await using var host = await Hosts.StartAsync();
        var home = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        var members = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("members", "Members", "main", home));
        await SetAsync(host, members, "members");
        var section = await DraftedAsync(host, "section", members);
        var below = await DraftedAsync(host, "below", section);

        (await host.Authoring.PostConfirmed($"entries/{section}/publish", new JsonObject())).Expect(HttpStatusCode.OK);

        Assert.Equal("members", await Database.ScalarTextAsync(host, "SELECT visibility FROM aronia.draft_documents WHERE entry_id = $1::uuid", below));
    }

    /// <summary>A page taken down keeps its drafted place, and takes the visibility above it when it is published again.</summary>
    [Theory]
    [InlineData("delete")]
    [InlineData("unpublish")]
    public async Task Publishing_a_page_again_reaches_the_drafts_below(string taken)
    {
        await using var host = await Hosts.StartAsync();
        var home = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        var parent = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("parent", "Parent", "main", home));
        var section = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("section", "Section", "main", parent));
        var below = await DraftedAsync(host, "below", section);

        (await host.Authoring.PostConfirmed($"entries/{section}/{taken}", new JsonObject())).Expect(HttpStatusCode.OK);
        await SetAsync(host, parent, "members");
        if (taken == "delete")
        {
            (await host.Authoring.PostConfirmed($"entries/{section}/restore", new JsonObject())).Expect(HttpStatusCode.OK);
        }
        (await Cs.PatchAsync(host, section, null, new JsonObject { ["summary"] = "Again" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostConfirmed($"entries/{section}/publish", new JsonObject())).Expect(HttpStatusCode.OK);

        Assert.Equal("members", await Database.ScalarTextAsync(host, "SELECT visibility FROM aronia.draft_documents WHERE entry_id = $1::uuid", below));
    }
}
