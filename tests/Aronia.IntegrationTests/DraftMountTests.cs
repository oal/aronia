using System.Net;
using System.Text.Json.Nodes;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// A layer's own mount (docs/spec/03-content-model.md#routes) lasts as long as what the layer drafts gives it one: once its
/// settings, or the page they point to, aren't drafted there any more, the pages it drafts hang off the published mount.
/// </summary>
public sealed class DraftMountTests
{
    private sealed record Setup(string Root, string News, string Other, string Settings, string? Changeset);

    private static async Task<Setup> SetupAsync(AroniaTestHost host, bool inChangeset)
    {
        var root = await Routes.PageAsync(host, "home");
        var (news, other) = (await Routes.PageAsync(host, "news", root), await Routes.PageAsync(host, "other", root));
        var settings = await Routes.SettingsAsync(host, news);
        return new Setup(root, news, other, settings, inChangeset ? await Cs.CreateAsync(host) : null);
    }

    private static Task<long> MountsAsync(AroniaTestHost host) =>
        Database.ScalarAsync(host, "SELECT count(*) FROM aronia.draft_routes WHERE kind = 'mount'");

    private static async Task<string> StoryAsync(AroniaTestHost host, string slug, string? changeset) =>
        await Entries.CreateAsync(host, changeset is null ? Routes.Story(slug) : Routes.Story(slug).With("changeset", changeset));

    /// <summary>The URL a draft has in its layer.</summary>
    private static Task<string?> DraftedAtAsync(AroniaTestHost host, string entry, string? changeset) =>
        Database.ScalarTextAsync(host, "SELECT path FROM aronia.draft_routes WHERE entry_id = $1::uuid AND layer_id = $2::uuid AND kind = 'canonical'",
            entry, changeset ?? Guid.Empty.ToString());

    private static async Task PointAsync(AroniaTestHost host, Setup at, string page) =>
        (await Cs.PatchAsync(host, at.Settings, at.Changeset, new JsonObject { ["newsPage"] = page })).Expect(HttpStatusCode.OK);

    private static async Task DiscardAsync(AroniaTestHost host, string entry, string? changeset) =>
        (await host.Authoring.PostConfirmed($"entries/{entry}/drafts/discard", changeset is null ? new JsonObject { ["target"] = "shared" } : new JsonObject { ["changeset"] = changeset }))
            .Expect(HttpStatusCode.OK);

    /// <summary>A page the layer creates under the root.</summary>
    private static Task<string> PageInAsync(AroniaTestHost host, Setup at, string slug)
    {
        var page = Entries.LandingPage(slug, "Drafted", site: "main", parent: at.Root);
        return Entries.CreateAsync(host, at.Changeset is { } changeset ? page.With("changeset", changeset) : page);
    }

    /// <summary>How the layer's draft of an entry goes.</summary>
    private static async Task DropAsync(AroniaTestHost host, string way, string entry, string? changeset, JsonObject undo)
    {
        switch (way)
        {
            case "discard":
                await DiscardAsync(host, entry, changeset);
                break;
            case "undo":
                (await Cs.PatchAsync(host, entry, changeset, undo)).Expect(HttpStatusCode.OK);
                break;
            case "remove":
                (await host.Authoring.PostConfirmed($"changesets/{changeset}/entries/{entry}/remove", new JsonObject())).Expect(HttpStatusCode.OK);
                break;
        }
    }

    [Theory]
    [InlineData("discard", false)]
    [InlineData("undo", false)]
    [InlineData("discard", true)]
    [InlineData("undo", true)]
    [InlineData("remove", true)]
    public async Task A_layer_that_stops_drafting_the_settings_goes_back_to_the_published_mount(string way, bool inChangeset)
    {
        await using var host = await Routes.StartAsync();
        var at = await SetupAsync(host, inChangeset);
        await PointAsync(host, at, at.Other);
        var before = await StoryAsync(host, "before", at.Changeset);
        Assert.Equal("/other/2027/before", await DraftedAtAsync(host, before, at.Changeset));

        await DropAsync(host, way, at.Settings, at.Changeset, new JsonObject { ["newsPage"] = at.News });

        Assert.Equal(0, await MountsAsync(host));
        Assert.Equal("/news/2027/before", await DraftedAtAsync(host, before, at.Changeset));
        var after = await StoryAsync(host, "after", at.Changeset);
        Assert.Equal("/news/2027/after", await DraftedAtAsync(host, after, at.Changeset));
    }

    /// <summary>The mount page, or the page above it, has another slug in the layer: the mount moves there with it, and back.</summary>
    [Theory]
    [InlineData("discard", false, false)]
    [InlineData("undo", false, false)]
    [InlineData("discard", true, false)]
    [InlineData("undo", true, false)]
    [InlineData("remove", true, false)]
    [InlineData("discard", false, true)]
    [InlineData("undo", false, true)]
    [InlineData("discard", true, true)]
    [InlineData("undo", true, true)]
    [InlineData("remove", true, true)]
    public async Task A_layer_that_stops_drafting_the_mounts_page_goes_back_to_the_published_mount(string way, bool inChangeset, bool above)
    {
        await using var host = await Routes.StartAsync();
        var at = await SetupAsync(host, inChangeset);
        var (moved, prefix) = (at.News, "");
        if (above)
        {
            var deep = await Routes.PageAsync(host, "deep", at.Other);
            (await Cs.PatchAsync(host, at.Settings, null, new JsonObject { ["newsPage"] = deep })).Expect(HttpStatusCode.OK);
            await Routes.PublishAsync(host, at.Settings);
            (moved, prefix) = (at.Other, "/deep");
        }
        (await Routes.SlugAsync(host, moved, "moved", at.Changeset)).Expect(HttpStatusCode.OK);
        var story = await StoryAsync(host, "story", at.Changeset);
        Assert.Equal($"/moved{prefix}/2027/story", await DraftedAtAsync(host, story, at.Changeset));

        await DropAsync(host, way, moved, at.Changeset, new JsonObject { ["slug"] = above ? "other" : "news" });

        Assert.Equal(0, await MountsAsync(host));
        Assert.Equal($"{(above ? "/other/deep" : "/news")}/2027/story", await DraftedAtAsync(host, story, at.Changeset));
    }

    /// <summary>Published, the layer's mount is the published one: the layers that don't draft the settings have none, and one that does keeps its own.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Publishing_the_settings_leaves_no_mount_behind(bool inChangeset)
    {
        await using var host = await Routes.StartAsync();
        var at = await SetupAsync(host, inChangeset);
        var third = await Routes.PageAsync(host, "third", at.Root);
        var elsewhere = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, at.Settings, elsewhere, new JsonObject { ["newsPage"] = third })).Expect(HttpStatusCode.OK);
        await PointAsync(host, at, at.Other);
        var shared = await StoryAsync(host, "shared", null);

        if (inChangeset)
        {
            (await host.Authoring.PostJson($"changesets/{at.Changeset}/publish")).Expect(HttpStatusCode.OK);
        }
        else
        {
            await Routes.PublishAsync(host, at.Settings);
        }

        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.draft_routes WHERE kind = 'mount' AND layer_id <> $1::uuid", elsewhere));
        Assert.Equal("/other/2027/shared", await DraftedAtAsync(host, shared, null));
        Assert.Equal("/third/2027/kept", await DraftedAtAsync(host, await StoryAsync(host, "kept", elsewhere), elsewhere));

        // The page the published mount is at moves, and the drafts follow it.
        (await Routes.SlugAsync(host, at.Other, "renamed")).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(host, at.Other);
        Assert.Equal("/renamed/2027/shared", await DraftedAtAsync(host, shared, null));
        Assert.Equal("/renamed/2027/next", await DraftedAtAsync(host, await StoryAsync(host, "next", null), null));
    }

    /// <summary>A layer may move the page the published settings come to point to: its mount is the page's path there.</summary>
    [Fact]
    public async Task Publishing_settings_that_point_to_a_page_a_changeset_moves_gives_the_changeset_the_mount()
    {
        await using var host = await Routes.StartAsync();
        var at = await SetupAsync(host, inChangeset: true);
        (await Routes.SlugAsync(host, at.Other, "moved", at.Changeset)).Expect(HttpStatusCode.OK);
        var story = await StoryAsync(host, "story", at.Changeset);
        Assert.Equal("/news/2027/story", await DraftedAtAsync(host, story, at.Changeset));

        (await Cs.PatchAsync(host, at.Settings, null, new JsonObject { ["newsPage"] = at.Other })).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(host, at.Settings);

        Assert.Equal("/moved/2027/story", await DraftedAtAsync(host, story, at.Changeset));
    }

    /// <summary>
    /// The layer's settings go from a page to another at the same path in the layer (one drafted where the other is
    /// published): the layer's mount is at the other page from then on, so it moves when a publish elsewhere moves that page (#273).
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_mount_that_goes_to_another_page_at_the_same_path_follows_that_page(bool inChangeset)
    {
        await using var host = await Routes.StartAsync();
        var at = await SetupAsync(host, inChangeset);
        var draft = await Entries.CreateAsync(host, inChangeset
            ? Entries.LandingPage("other", "Drafted", site: "main", parent: at.Root).With("changeset", at.Changeset!)
            : Entries.LandingPage("other", "Drafted", site: "main", parent: at.Root));
        await PointAsync(host, at, draft);
        var story = await StoryAsync(host, "story", at.Changeset);
        Assert.Equal("/other/2027/story", await DraftedAtAsync(host, story, at.Changeset));

        await PointAsync(host, at, at.Other);
        var elsewhere = await Cs.CreateAsync(host);
        (await Routes.SlugAsync(host, at.Other, "renamed", elsewhere)).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{elsewhere}/publish")).Expect(HttpStatusCode.OK);

        Assert.Equal("/renamed/2027/story", await DraftedAtAsync(host, story, at.Changeset));
        Assert.Equal("/renamed/2027/next", await DraftedAtAsync(host, await StoryAsync(host, "next", at.Changeset), at.Changeset));
    }

    /// <summary>
    /// The layer's own mount page has the path the published mount has: the layer still has a mount of its own, so its
    /// drafts, and the published pages below the published mount, stay under it when a publish elsewhere moves the published one (#292).
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_mount_at_the_published_ones_path_stays_there_when_the_published_one_moves(bool inChangeset)
    {
        await using var host = await Routes.StartAsync();
        var at = await SetupAsync(host, inChangeset);
        var told = await Entries.CreateAndPublishAsync(host, Routes.Story("told"));
        await PointAsync(host, at, await PageInAsync(host, at, "news"));
        var story = await StoryAsync(host, "story", at.Changeset);
        Assert.Equal("/news/2027/story", await DraftedAtAsync(host, story, at.Changeset));

        var elsewhere = await Cs.CreateAsync(host);
        (await Routes.SlugAsync(host, at.News, "old", elsewhere)).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{elsewhere}/publish")).Expect(HttpStatusCode.OK);

        Assert.Equal("/news/2027/story", await DraftedAtAsync(host, story, at.Changeset));
        Assert.Equal("/news/2027/next", await DraftedAtAsync(host, await StoryAsync(host, "next", at.Changeset), at.Changeset));
        var token = await PreviewAddressTests.TokenAsync(host, at.Changeset);
        Assert.Equal(told, await PreviewAddressTests.AtAsync(host, token, "/news/2027/told"));
        Assert.Equal(told, await Routes.EntryAtAsync(host, "/old/2027/told"));
    }

    /// <summary>Settings that point back to the published mount's page leave the layer no mount of its own, nor routes derived from it.</summary>
    [Fact]
    public async Task A_mount_that_goes_back_to_the_published_page_at_the_same_path_is_gone()
    {
        await using var host = await Routes.StartAsync();
        var at = await SetupAsync(host, inChangeset: true);
        await Entries.CreateAndPublishAsync(host, Routes.Story("told"));
        await PointAsync(host, at, await PageInAsync(host, at, "news"));
        Assert.Equal(1, await MountsAsync(host));

        await PointAsync(host, at, at.News);

        Assert.Equal(0, await MountsAsync(host));
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.draft_routes WHERE derived_from IS NOT NULL"));
    }

    /// <summary>
    /// In a stack, a changeset whose mount page has the published mount's path wins over a mount the shared drafts below it
    /// move, as publishing the two in order would: for the pages either drafts, and the published ones.
    /// </summary>
    [Fact]
    public async Task A_mount_at_the_published_ones_path_wins_over_one_a_lower_layer_moves()
    {
        await using var host = await Routes.StartAsync();
        var at = await SetupAsync(host, inChangeset: true);
        var told = await Entries.CreateAndPublishAsync(host, Routes.Story("told"));
        (await Cs.PatchAsync(host, at.Settings, null, new JsonObject { ["newsPage"] = at.Other })).Expect(HttpStatusCode.OK);
        await PointAsync(host, at, await PageInAsync(host, at, "news"));
        var (lower, upper) = (await StoryAsync(host, "lower", null), await StoryAsync(host, "upper", at.Changeset));

        var shared = await PreviewAddressTests.TokenAsync(host, null);
        Assert.Equal(told, await PreviewAddressTests.AtAsync(host, shared, "/other/2027/told"));
        var token = await PreviewTests.PreviewTokenAsync(host, "main", shared: true, at.Changeset!);
        foreach (var (slug, entry) in new[] { ("told", told), ("lower", lower), ("upper", upper) })
        {
            Assert.Equal(entry, await PreviewAddressTests.AtAsync(host, token, $"/news/2027/{slug}"));
            Assert.NotEqual(entry, await PreviewAddressTests.AtAsync(host, token, $"/other/2027/{slug}"));
        }
    }

    /// <summary>
    /// A page nobody published has no slug once its draft is discarded, and so no address: a mount drafted at it has none either,
    /// and nor do the stories below, published or drafted (#425).
    /// </summary>
    [Fact]
    public async Task A_mount_at_a_page_without_a_slug_has_no_path()
    {
        await using var host = await Routes.StartAsync();
        var at = await SetupAsync(host, inChangeset: false);
        var told = await Entries.CreateAndPublishAsync(host, Routes.Story("told"));
        var page = await PageInAsync(host, at, "drafted");
        await PointAsync(host, at, page);
        var drafted = await StoryAsync(host, "new", null);
        Assert.Equal("/drafted/2027/told", await DraftedAtAsync(host, told, null));

        await DiscardAsync(host, page, null);

        Assert.Equal("", await DraftedAtAsync(host, page, null));
        Assert.Equal("", await DraftedAtAsync(host, told, null));
        Assert.Null(await DraftedAtAsync(host, drafted, null));
        var shared = await PreviewAddressTests.TokenAsync(host, null);
        Assert.Null(await PreviewAddressTests.AtAsync(host, shared, "/news/2027/told"));

        (await Routes.SlugAsync(host, page, "again")).Expect(HttpStatusCode.OK);
        shared = await PreviewAddressTests.TokenAsync(host, null);
        Assert.Equal(told, await PreviewAddressTests.AtAsync(host, shared, "/again/2027/told"));
        Assert.Equal(drafted, await PreviewAddressTests.AtAsync(host, shared, "/again/2027/new"));
    }

    /// <summary>
    /// The same where no mount is published: there is none to hide, so the layer records no mount (#471), until one is published
    /// that the layer's settings don't point to.
    /// </summary>
    [Fact]
    public async Task A_mount_at_a_page_without_a_slug_is_recorded_only_over_a_published_one()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var news = await Routes.PageAsync(host, "news", root);
        var page = await Entries.CreateAsync(host, Entries.LandingPage("drafted", "Drafted", site: "main", parent: root));
        var settings = await Entries.CreateAsync(host, new JsonObject { ["type"] = "settings", ["site"] = "main", ["fields"] = new JsonObject { ["newsPage"] = page } });
        var drafted = await StoryAsync(host, "new", null);
        Assert.Equal("/drafted/2027/new", await DraftedAtAsync(host, drafted, null));

        await DiscardAsync(host, page, null);

        Assert.Equal("", await DraftedAtAsync(host, page, null));
        Assert.Null(await DraftedAtAsync(host, drafted, null));
        Assert.Equal(0, await MountsAsync(host));
        var shared = await PreviewAddressTests.TokenAsync(host, null);
        Assert.Null(await PreviewAddressTests.AtAsync(host, shared, "/drafted/2027/new"));
        Assert.Null(await PreviewAddressTests.AtAsync(host, shared, "/2027/new"));

        var changeset = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, settings, changeset, new JsonObject { ["newsPage"] = news })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostConfirmed($"changesets/{changeset}/publish", new JsonObject())).Expect(HttpStatusCode.OK);

        Assert.Equal(1, await MountsAsync(host));
        shared = await PreviewAddressTests.TokenAsync(host, null);
        Assert.Null(await PreviewAddressTests.AtAsync(host, shared, "/news/2027/new"));

        (await Routes.SlugAsync(host, page, "again")).Expect(HttpStatusCode.OK);
        shared = await PreviewAddressTests.TokenAsync(host, null);
        Assert.Equal(drafted, await PreviewAddressTests.AtAsync(host, shared, "/again/2027/new"));
    }

    [Fact]
    public async Task Abandoning_a_changeset_removes_its_mount()
    {
        await using var host = await Routes.StartAsync();
        var at = await SetupAsync(host, inChangeset: true);
        await PointAsync(host, at, at.Other);
        await StoryAsync(host, "story", at.Changeset);
        Assert.Equal(1, await MountsAsync(host));

        (await host.Authoring.PostConfirmed($"changesets/{at.Changeset}/abandon", new JsonObject())).Expect(HttpStatusCode.OK);

        Assert.Equal(0, await MountsAsync(host));
        Assert.Equal("/news/2027/after", await DraftedAtAsync(host, await StoryAsync(host, "after", null), null));
    }

    /// <summary>Settings made in the changeset, and removed from it, gave it its only mount.</summary>
    [Fact]
    public async Task Removing_settings_made_in_a_changeset_removes_its_mount()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var news = await Routes.PageAsync(host, "news", root);
        var changeset = await Cs.CreateAsync(host);
        var settings = await Entries.CreateAsync(host, new JsonObject { ["type"] = "settings", ["site"] = "main", ["changeset"] = changeset, ["fields"] = new JsonObject { ["newsPage"] = news } });
        var story = await StoryAsync(host, "story", changeset);
        Assert.Equal("/news/2027/story", await DraftedAtAsync(host, story, changeset));

        await DropAsync(host, "remove", settings, changeset, []);

        Assert.Equal(0, await MountsAsync(host));
        Assert.Null(await DraftedAtAsync(host, story, changeset));
    }

    /// <summary>The shared draft's settings move into a changeset: the shared draft's mount goes, and the changeset has it.</summary>
    [Fact]
    public async Task Moving_the_settings_draft_into_a_changeset_moves_its_mount()
    {
        await using var host = await Routes.StartAsync();
        var at = await SetupAsync(host, inChangeset: false);
        await PointAsync(host, at, at.Other);
        var changeset = await Cs.CreateAsync(host);

        (await host.Authoring.PostJson($"changesets/{changeset}/entries", new JsonObject { ["entry"] = at.Settings, ["move"] = true })).Expect(HttpStatusCode.OK);

        Assert.Equal("/news/2027/shared", await DraftedAtAsync(host, await StoryAsync(host, "shared", null), null));
        Assert.Equal("/other/2027/layered", await DraftedAtAsync(host, await StoryAsync(host, "layered", changeset), changeset));
    }
}
