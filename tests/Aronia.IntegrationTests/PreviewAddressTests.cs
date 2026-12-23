using System.Diagnostics;
using System.Net;
using System.Text.Json.Nodes;
using Aronia.Testing;
using Aronia.TestStorage;
using Npgsql;

namespace Aronia.IntegrationTests;

/// <summary>
/// A layer previews its pages at the addresses publishing it would give them (docs/spec/03-content-model.md#preview), in the
/// shared draft and in a changeset, also below a change the layer drafted to a page or a mount above them.
/// </summary>
public sealed class PreviewAddressTests
{
    internal static async Task<string> TokenAsync(AroniaTestHost host, string? changeset) =>
        changeset is null ? await PreviewTests.PreviewTokenAsync(host, "main", shared: true) : await PreviewTests.PreviewTokenAsync(host, "main", shared: false, changeset);

    /// <summary>The entry at a path in the layer's preview, or null for a redirect or nothing.</summary>
    internal static async Task<string?> AtAsync(AroniaTestHost host, string token, string path)
    {
        var reply = await host.Query.GetJson($"sites/main/resolve?path={Uri.EscapeDataString(path)}", PreviewTests.With(token));
        return reply.Status == HttpStatusCode.OK && (string?)reply.Json["kind"] == "entry" ? (string?)reply.Json["entry"]!["id"] : null;
    }

    /// <summary>A page's own <c>sys.url</c> in the layer's preview.</summary>
    private static async Task<string?> UrlAsync(AroniaTestHost host, string token, string page) =>
        (string?)(await host.Query.GetJson($"entries/{page}?site=main", PreviewTests.With(token))).Expect(HttpStatusCode.OK).Json["sys"]!["url"];

    private static async Task<string?> LayerAsync(AroniaTestHost host, bool shared) => shared ? null : await Cs.CreateAsync(host);

    private static JsonObject In(JsonObject body, string? changeset) => changeset is null ? body : body.With("changeset", changeset);

    /// <summary>Drops a page's draft in a layer: discarded, or the edit undone.</summary>
    private static async Task DropAsync(AroniaTestHost host, string entry, string? layer, string how, JsonObject undo) =>
        (how == "undo" ? await Cs.PatchAsync(host, entry, layer, undo)
            : layer is null ? await host.Authoring.PostConfirmed($"entries/{entry}/drafts/discard", new JsonObject { ["target"] = "shared" })
            : await host.Authoring.PostJson($"entries/{entry}/drafts/discard", new JsonObject { ["changeset"] = layer })).Expect(HttpStatusCode.OK);

    /// <summary>A page whose slug a layer clears has no address there, and nor has any page below it, until it has a slug again (#425).</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_page_without_a_slug_in_a_layer_has_no_address_there_nor_have_those_below_it(bool shared)
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var guides = await Routes.PageAsync(host, "guides", root);
        var setup = await Routes.PageAsync(host, "setup", guides);
        await Routes.SettingsAsync(host, setup);
        var layer = await LayerAsync(host, shared);
        var child = await Entries.CreateAsync(host, In(Entries.LandingPage("child", "Child", "main", guides), layer));
        var deeper = await Entries.CreateAsync(host, In(Entries.LandingPage("deeper", "Deeper", "main", setup), layer));
        var pages = new[] { (guides, ""), (setup, "/setup"), (child, "/child"), (deeper, "/setup/deeper") };
        // What the preview's tree, a reference to a page in it (the settings' to setup) and the admin's tree say of the addresses.
        async Task<Dictionary<string, string?>> TreeAsync(string token) =>
            (await host.Query.GetJson("sites/main/tree?depth=3", PreviewTests.With(token))).Expect(HttpStatusCode.OK).Json["items"]!.AsArray()
                .ToDictionary(i => (string)i!["id"]!, i => (string?)i!["sys"]!["url"]);
        async Task<string?> StubAsync(string token) =>
            (string?)(await host.Query.GetJson("sites/main/singletons/settings", PreviewTests.With(token))).Expect(HttpStatusCode.OK).Json["fields"]!["newsPage"]!["sys"]!["url"];
        async Task<Dictionary<string, string?>> AdminTreeAsync() =>
            (await host.Authoring.GetJson("sites/main/tree?depth=3" + (layer is null ? "" : $"&changeset={layer}"))).Expect(HttpStatusCode.OK).Json["items"]!.AsArray()
                .ToDictionary(i => (string)i!["id"]!, i => (string?)i!["url"]);

        (await Cs.PatchAsync(host, guides, layer, new JsonObject { ["slug"] = null })).Expect(HttpStatusCode.OK);

        var above = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, guides, above, new JsonObject { ["heading"] = "Above" })).Expect(HttpStatusCode.OK);
        var stack = layer is null ? await PreviewTests.PreviewTokenAsync(host, "main", shared: true, above) : await PreviewTests.PreviewTokenAsync(host, "main", shared: false, layer, above);
        foreach (var token in new[] { await TokenAsync(host, layer), stack })
        {
            foreach (var (page, below) in pages)
            {
                Assert.Null(await AtAsync(host, token, "/guides" + below));
            }
            var tree = await TreeAsync(token);
            foreach (var (page, _) in pages)
            {
                Assert.Null(await UrlAsync(host, token, page));
                Assert.Null(tree[page]);
            }
            Assert.Null(await StubAsync(token));
        }
        var admin = await AdminTreeAsync();
        Assert.All(pages, p => Assert.Null(admin[p.Item1]));
        // Published, nothing changed.
        Assert.Equal("/guides/setup", (string?)(await host.Query.GetJson($"entries/{setup}?site=main")).Json["sys"]!["url"]);

        (await Routes.SlugAsync(host, guides, "manuals", layer)).Expect(HttpStatusCode.OK);
        foreach (var token in new[] { await TokenAsync(host, layer), stack })
        {
            foreach (var (page, below) in pages)
            {
                Assert.Equal(page, await AtAsync(host, token, "/manuals" + below));
            }
            Assert.Equal("/manuals/setup", await StubAsync(token));
        }
        admin = await AdminTreeAsync();
        Assert.All(pages, p => Assert.Equal("/manuals" + p.Item2, admin[p.Item1]));
    }

    /// <summary>
    /// A page one layer moves out from below a page whose slug another clears keeps its address in a stack of both, and so do the
    /// pages below it that neither drafts, whichever layer is on top (#425).
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Pages_moved_out_from_below_one_without_a_slug_keep_their_addresses_in_a_stack(bool clearOnTop)
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var guides = await Routes.PageAsync(host, "guides", root);
        var other = await Routes.PageAsync(host, "other", root);
        var setup = await Routes.PageAsync(host, "setup", guides);
        var deep = await Routes.PageAsync(host, "deep", setup);
        var move = await Cs.CreateAsync(host);
        var clear = await Cs.CreateAsync(host);
        (await Routes.MoveAsync(host, setup, new JsonObject { ["parent"] = other, ["changeset"] = move })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, guides, clear, new JsonObject { ["slug"] = null })).Expect(HttpStatusCode.OK);

        var token = await PreviewTests.PreviewTokenAsync(host, "main", shared: false, clearOnTop ? [move, clear] : [clear, move]);
        Assert.Equal(setup, await AtAsync(host, token, "/other/setup"));
        Assert.Equal(deep, await AtAsync(host, token, "/other/setup/deep"));
        Assert.Equal("/other/setup/deep", await UrlAsync(host, token, deep));
        Assert.Null(await UrlAsync(host, token, guides));
    }

    [Theory]
    [InlineData(true, "discard")]
    [InlineData(false, "discard")]
    [InlineData(true, "undo")]
    [InlineData(false, "undo")]
    public async Task A_page_below_one_whose_draft_is_dropped_previews_below_its_published_path(bool shared, string how)
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var guides = await Routes.PageAsync(host, "guides", root);
        var setup = await Routes.PageAsync(host, "setup", guides);
        var layer = await LayerAsync(host, shared);
        var child = await Entries.CreateAsync(host, In(Entries.LandingPage("child", "Child", "main", guides), layer));
        var deeper = await Entries.CreateAsync(host, In(Entries.LandingPage("deeper", "Deeper", "main", setup), layer));
        (await Routes.SlugAsync(host, guides, "manuals", layer)).Expect(HttpStatusCode.OK);
        var token = await TokenAsync(host, layer);
        Assert.Equal(child, await AtAsync(host, token, "/manuals/child"));
        Assert.Equal(deeper, await AtAsync(host, token, "/manuals/setup/deeper"));

        await DropAsync(host, guides, layer, how, new JsonObject { ["slug"] = "guides" });

        token = await TokenAsync(host, layer);
        Assert.Equal(child, await AtAsync(host, token, "/guides/child"));
        Assert.Equal(deeper, await AtAsync(host, token, "/guides/setup/deeper"));
        Assert.Null(await AtAsync(host, token, "/manuals/child"));
    }

    /// <summary>A page a layer creates below a published page follows it when the page's new path is published.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_page_a_layer_creates_below_a_published_one_follows_its_published_rename(bool shared)
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var guides = await Routes.PageAsync(host, "guides", root);
        var layer = await LayerAsync(host, shared);
        var child = await Entries.CreateAsync(host, In(Entries.LandingPage("child", "Child", "main", guides), layer));

        (await Routes.SlugAsync(host, guides, "manuals")).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(host, guides);

        var token = await TokenAsync(host, layer);
        Assert.Equal(child, await AtAsync(host, token, "/manuals/child"));
        Assert.Null(await AtAsync(host, token, "/guides/child"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_page_published_below_one_a_layer_renames_previews_below_the_new_path(bool shared)
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var guides = await Routes.PageAsync(host, "guides", root);
        var layer = await LayerAsync(host, shared);
        (await Routes.SlugAsync(host, guides, "manuals", layer)).Expect(HttpStatusCode.OK);

        var fresh = await Routes.PageAsync(host, "fresh", guides);

        var token = await TokenAsync(host, layer);
        Assert.Equal(fresh, await AtAsync(host, token, "/manuals/fresh"));
        Assert.Null(await AtAsync(host, token, "/guides/fresh"));
    }

    [Theory]
    [InlineData(true, "discard")]
    [InlineData(false, "discard")]
    [InlineData(true, "undo")]
    [InlineData(false, "undo")]
    public async Task Pages_below_a_mount_a_layer_clears_have_no_address_there(bool shared, string how)
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var news = await Routes.PageAsync(host, "news", root);
        var settings = await Routes.SettingsAsync(host, news);
        var story = await Entries.CreateAndPublishAsync(host, Routes.Story("told"));
        var layer = await LayerAsync(host, shared);
        var drafted = await Entries.CreateAsync(host, In(Routes.Story("drafted"), layer));
        Assert.Equal(story, await AtAsync(host, await TokenAsync(host, layer), "/news/2027/told"));
        Assert.Equal(drafted, await AtAsync(host, await TokenAsync(host, layer), "/news/2027/drafted"));

        (await Cs.PatchAsync(host, settings, layer, new JsonObject { ["newsPage"] = null })).Expect(HttpStatusCode.OK);
        var later = await Entries.CreateAndPublishAsync(host, Routes.Story("later"));

        var token = await TokenAsync(host, layer);
        Assert.Equal(news, await AtAsync(host, token, "/news"));
        Assert.Null(await AtAsync(host, token, "/news/2027/told"));
        Assert.Null(await AtAsync(host, token, "/news/2027/drafted"));
        Assert.Null(await AtAsync(host, token, "/news/2027/later"));
        // Nor does their own URL say they have (#439).
        Assert.Null(await UrlAsync(host, token, story));
        Assert.Null(await UrlAsync(host, token, drafted));
        Assert.Equal("/news", await UrlAsync(host, token, news));
        // Published, nothing changed.
        Assert.Equal(story, await Routes.EntryAtAsync(host, "/news/2027/told"));

        // The layer's mount back where the published one is: so are the pages below it.
        await DropAsync(host, settings, layer, how, new JsonObject { ["newsPage"] = news });
        token = await TokenAsync(host, layer);
        Assert.Equal(story, await AtAsync(host, token, "/news/2027/told"));
        Assert.Equal(drafted, await AtAsync(host, token, "/news/2027/drafted"));
        Assert.Equal(later, await AtAsync(host, token, "/news/2027/later"));
    }

    [Theory]
    [InlineData(true, "rename")]
    [InlineData(false, "rename")]
    [InlineData(true, "point")]
    [InlineData(false, "point")]
    public async Task Pages_below_a_mount_a_layer_moves_preview_below_its_new_path(bool shared, string how)
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var news = await Routes.PageAsync(host, "news", root);
        var other = await Routes.PageAsync(host, "other", root);
        var settings = await Routes.SettingsAsync(host, news);
        var story = await Entries.CreateAndPublishAsync(host, Routes.Story("told"));
        var layer = await LayerAsync(host, shared);
        var drafted = await Entries.CreateAsync(host, In(Routes.Story("drafted"), layer));

        (how == "rename" ? await Routes.SlugAsync(host, news, "other-news", layer) : await Cs.PatchAsync(host, settings, layer, new JsonObject { ["newsPage"] = other })).Expect(HttpStatusCode.OK);
        var later = await Entries.CreateAndPublishAsync(host, Routes.Story("later"));

        var token = await TokenAsync(host, layer);
        var at = how == "rename" ? "/other-news" : "/other";
        Assert.Equal(story, await AtAsync(host, token, at + "/2027/told"));
        Assert.Equal(drafted, await AtAsync(host, token, at + "/2027/drafted"));
        Assert.Equal(later, await AtAsync(host, token, at + "/2027/later"));
        Assert.Null(await AtAsync(host, token, "/news/2027/told"));

        // A story the layer drafts and then doesn't: below the layer's mount again.
        (await Cs.PatchAsync(host, story, layer, new JsonObject { ["heading"] = "Drafted" })).Expect(HttpStatusCode.OK);
        await DropAsync(host, story, layer, "discard", []);
        Assert.Equal(story, await AtAsync(host, await TokenAsync(host, layer), at + "/2027/told"));

        if (layer is not null)
        {
            // What publishing the changeset gives.
            (await host.Authoring.PostConfirmed($"changesets/{layer}/publish", new JsonObject())).Expect(HttpStatusCode.OK);
            Assert.Equal(story, await Routes.EntryAtAsync(host, at + "/2027/told"));
            Assert.Equal(later, await Routes.EntryAtAsync(host, at + "/2027/later"));
        }
    }

    /// <summary>
    /// A layer with both its own route of a story and one derived for it (a draft write and a mount move in the layer at once
    /// can leave both for a moment) previews the story at its own route, whichever was written last.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_storys_own_route_in_a_layer_wins_over_one_derived_for_it(bool derivedLast)
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var news = await Routes.PageAsync(host, "news", root);
        var other = await Routes.PageAsync(host, "other", root);
        var settings = await Routes.SettingsAsync(host, news);
        var story = await Entries.CreateAndPublishAsync(host, Routes.Story("told"));
        var layer = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, settings, layer, new JsonObject { ["newsPage"] = other })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, story, layer, new JsonObject { ["heading"] = "Drafted" })).Expect(HttpStatusCode.OK);

        var copy = "SELECT layer_id, site_id, locale, '/other/2027/stale', entry_id, kind, created_at, anchor_key, anchor_entry_id, $2::uuid FROM aronia.draft_routes " +
            "WHERE layer_id = $1 AND entry_id = $3 AND kind = 'canonical' AND derived_from IS NULL";
        if (derivedLast)
        {
            await Database.ExecuteAsync(host, $"INSERT INTO aronia.draft_routes (layer_id, site_id, locale, path, entry_id, kind, created_at, anchor_key, anchor_entry_id, derived_from) {copy}",
                Guid.Parse(layer), Guid.Parse(settings), Guid.Parse(story));
        }
        else
        {
            // The derived row first, then the story's own written again after it.
            await Database.ExecuteAsync(host, "CREATE TABLE aronia.own_copy AS SELECT * FROM aronia.draft_routes WHERE layer_id = $1 AND entry_id = $2 AND kind = 'canonical' AND derived_from IS NULL",
                Guid.Parse(layer), Guid.Parse(story));
            await Database.ExecuteAsync(host, $"INSERT INTO aronia.draft_routes (layer_id, site_id, locale, path, entry_id, kind, created_at, anchor_key, anchor_entry_id, derived_from) {copy}",
                Guid.Parse(layer), Guid.Parse(settings), Guid.Parse(story));
            await Database.ExecuteAsync(host, "DELETE FROM aronia.draft_routes WHERE layer_id = $1 AND entry_id = $2 AND kind = 'canonical' AND derived_from IS NULL",
                Guid.Parse(layer), Guid.Parse(story));
            await Database.ExecuteAsync(host, "INSERT INTO aronia.draft_routes SELECT * FROM aronia.own_copy");
            await Database.ExecuteAsync(host, "DROP TABLE aronia.own_copy");
        }
        Assert.Equal(2L, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.draft_routes WHERE layer_id = $1 AND entry_id = $2 AND kind = 'canonical' AND locale = 'en'",
            Guid.Parse(layer), Guid.Parse(story)));

        var token = await TokenAsync(host, layer);
        Assert.Equal(story, await AtAsync(host, token, "/other/2027/told"));
        Assert.Null(await AtAsync(host, token, "/other/2027/stale"));
    }

    /// <summary>
    /// Pointing the mount at another page in a changeset while a story below it is published: each derives the story's route
    /// in the changeset from what the other changes, so whoever comes second waits for the first's draft-routes lock (ADR
    /// 0022), and the story previews below the changeset's mount either way.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Moving_a_mount_and_publishing_a_story_below_it_at_once_previews_the_story_below_the_new_mount(bool publishFirst)
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Holds a transaction open with a table lock; SQLite has one writer at a time.");
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var news = await Routes.PageAsync(host, "news", root);
        var other = await Routes.PageAsync(host, "other", root);
        var settings = await Routes.SettingsAsync(host, news);
        var story = await Entries.CreateAsync(host, Routes.Story("told"));
        var changeset = await Cs.CreateAsync(host);

        async Task PointAsync() => (await host.Authoring.PatchJson($"entries/{settings}",
            new JsonObject { ["set"] = new JsonObject { ["newsPage"] = other }, ["changeset"] = changeset }, r => r.Headers.Add("Idempotency-Key", "point"))).Expect(HttpStatusCode.OK);
        async Task PublishAsync() => (await host.Authoring.PostJson($"entries/{story}/publish", null, r => r.Headers.Add("Idempotency-Key", "publish"))).Expect(HttpStatusCode.OK);

        Task first, second;
        await using (var blocker = new NpgsqlConnection(host.ConnectionString))
        {
            await blocker.OpenAsync(TestContext.Current.CancellationToken);
            await using var transaction = await blocker.BeginTransactionAsync(TestContext.Current.CancellationToken);
            await using (var command = new NpgsqlCommand("LOCK TABLE aronia.idempotency_keys IN SHARE MODE", blocker, transaction))
            {
                await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
            }
            // Each stops where it stores its answer, the last thing it does before it commits.
            first = publishFirst ? PublishAsync() : PointAsync();
            await WaitingAsync(host, 1);
            second = publishFirst ? PointAsync() : PublishAsync();
            await WaitingAsync(host, 2);
            Assert.True(await TestDb.WaitsForLockAsync(host), "the second waits for the first one's draft-routes lock");
            await transaction.CommitAsync(TestContext.Current.CancellationToken);
        }
        await first;
        await second;

        var token = await TokenAsync(host, changeset);
        Assert.Equal(story, await AtAsync(host, token, "/other/2027/told"));
        Assert.Null(await AtAsync(host, token, "/news/2027/told"));
        Assert.Equal(story, await Routes.EntryAtAsync(host, "/news/2027/told"));
    }

    private static async Task WaitingAsync(AroniaTestHost host, int transactions)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (await Database.ScalarAsync(host, "SELECT count(DISTINCT pid) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'") < transactions)
        {
            Assert.True(DateTime.UtcNow < deadline, $"{transactions} of the host's transactions wait for a lock");
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>
    /// Moving a mount in a layer derives a route for each published story below it, in a number of round trips that doesn't
    /// grow with the stories. With ARONIA_PERF=1 it also moves one over 1,000 stories and reports the time.
    /// </summary>
    [Fact]
    public async Task Moving_a_mount_over_more_stories_does_not_cost_more_round_trips()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Counts Postgres round trips; what is read and written is decided in the core, for both storages.");
        var perf = Environment.GetEnvironmentVariable("ARONIA_PERF") == "1";
        var trips = new Dictionary<int, long>();
        foreach (var size in perf ? new[] { 5, 40, 1000 } : [5, 40])
        {
            await using var host = await Routes.StartAsync();
            var root = await Routes.PageAsync(host, "home");
            var news = await Routes.PageAsync(host, "news", root);
            var other = await Routes.PageAsync(host, "other", root);
            var settings = await Routes.SettingsAsync(host, news);
            var stories = await Cs.CreateAsync(host);
            for (var i = 0; i < size; i++)
            {
                await Entries.CreateAsync(host, In(Routes.Story($"story-{i}"), stories));
            }
            (await host.Authoring.PostConfirmed($"changesets/{stories}/publish", new JsonObject())).Expect(HttpStatusCode.OK);
            var layer = await Cs.CreateAsync(host);
            var clock = Stopwatch.StartNew();
            trips[size] = await DerivedDraftRouteTests.RoundTripsAsync(host, async () =>
                (await Cs.PatchAsync(host, settings, layer, new JsonObject { ["newsPage"] = other })).Expect(HttpStatusCode.OK));
            clock.Stop();
            Assert.Equal(size, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.draft_routes WHERE layer_id = $1::uuid AND path LIKE '/other/2027/story-%'", layer));
            TestContext.Current.TestOutputHelper?.WriteLine($"{size} stories: {trips[size]} round trips, {clock.ElapsedMilliseconds} ms");
        }
        Assert.Equal(trips[5], trips[40]);
        if (perf)
        {
            Assert.Equal(trips[5], trips[1000]);
        }
    }
}
