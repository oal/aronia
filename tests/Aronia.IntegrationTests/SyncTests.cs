using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Media.NetVips;
using Aronia.Operations;
using Aronia.Operations.Entries;
using Aronia.Operations.Tokens;
using Aronia.Problems;
using Aronia.Sync;
using Aronia.AspNetCore;
using Aronia.TestStorage;
using Aronia.Storage;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>
/// Environment sync (M10-B, docs/spec/11-dx-testing.md#environment-sync) between two hosts on two databases: a pull
/// follows the source's change feed from the cursor the target keeps into a sync changeset, upserting by id, and publishes
/// it; the three-way check leaves entries the target changed as conflicts until theirs; scrub replaces [PersonalData]
/// values; files fall through from the source on first use, checked by their hash; a failed step resumes from the cursor;
/// a push waits for approval on a production-like target and applies directly in development; another schema is refused.
/// </summary>
public sealed class SyncTests : IDisposable
{
    private readonly string _sourceBlobs = Directory.CreateTempSubdirectory("aronia-sync-source-").FullName;
    private readonly string _targetBlobs = Directory.CreateTempSubdirectory("aronia-sync-target-").FullName;

    public void Dispose()
    {
        foreach (var folder in new[] { _sourceBlobs, _targetBlobs })
        {
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<AroniaTestHost> SourceAsync() =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>().UseFileSystemBlobs(_sourceBlobs).UseNetVips(),
            configuration: new Dictionary<string, string?> { ["Aronia:EnvironmentName"] = "prod" }, listen: true);

    private async Task<AroniaTestHost> TargetAsync(AroniaTestHost source, Dictionary<string, string?>? extra = null, FlakySource? flaky = null, string? token = null)
    {
        token ??= (await source.ExecuteAsync(new CreateToken { Name = "Sync to development", Scopes = ["content:read"] })).Secret;
        var configuration = new Dictionary<string, string?>
        {
            ["Aronia:Sync:Sources:prod:Url"] = source.Address!.ToString(),
            ["Aronia:Sync:Sources:prod:Token"] = token,
        };
        foreach (var (key, value) in extra ?? [])
        {
            configuration[key] = value;
        }
        return await AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
        {
            cms.AddSite<MainSite>().AddSite<DocsSite>().UseFileSystemBlobs(_targetBlobs).UseNetVips();
            if (flaky is not null)
            {
                cms.Services.AddSingleton<ISyncSourceClient>(sp => flaky.Wrap(new HttpSyncSourceClient(sp.GetRequiredService<SyncOptions>(), sp.GetService<Operations.HostInfo>())));
            }
        }, configuration: configuration);
    }

    /// <summary>Runs sync.pull until it says there is nothing more (aronia sync pull's loop), and returns every step.</summary>
    private static async Task<List<JsonObject>> PullAsync(AroniaTestHost target, JsonObject? options = null)
    {
        var steps = new List<JsonObject>();
        for (var i = 0; i < 50; i++)
        {
            var input = (JsonObject?)options?.DeepClone() ?? [];
            input["source"] = "prod";
            if (i > 0)
            {
                input.Remove("reset");
            }
            var step = (await target.Authoring.PostJson("sync/pull", input)).Expect(HttpStatusCode.OK).Json;
            steps.Add(step);
            if ((bool?)step["more"] != true)
            {
                return steps;
            }
        }
        throw new InvalidOperationException("sync.pull didn't finish");
    }

    /// <summary>
    /// Waits until the source's change feed shows what a test wrote: the event log is read in transaction order, so other
    /// tests' transactions on the shared server can hold a commit back for a moment (delayed, never skipped).
    /// </summary>
    private static async Task WaitForFeedAsync(AroniaTestHost source, Func<IReadOnlyList<SyncItem>, bool> shows, string? since = null)
    {
        await source.WaitForEventsAsync(Ct);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!shows((await source.ExecuteAsync(new GetSyncChanges { Limit = 500, Since = since })).Items))
        {
            Assert.True(DateTime.UtcNow < deadline, "the source's change feed shows the change");
            await Task.Delay(50, Ct);
        }
    }

    /// <summary>The cursor in the source's feed the target keeps: an item's state is read as it is now, so a later change shows only in events after it.</summary>
    private static async Task<string?> CursorAsync(AroniaTestHost target) =>
        (string?)(await target.Authoring.GetJson("sync/sources")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray().FirstOrDefault()?["cursor"];

    private static async Task<JsonObject?> SyncSourceAsync(AroniaTestHost target, string name = "prod") =>
        (await target.Authoring.GetJson("sync/sources")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray()
            .SingleOrDefault(i => (string?)i!["name"] == name) as JsonObject;

    private static bool Shows(IReadOnlyList<SyncItem> items, string entry, Func<SyncItem, bool>? state = null) =>
        items.LastOrDefault(i => i.Entry == Guid.Parse(entry)) is { } item && (state ?? (i => i.Live))(item);

    private static string? Name(SyncItem item) => (string?)item.Invariant?["name"];

    private static async Task<DateTimeOffset?> StoredUntilAsync(AroniaTestHost host, string entry, string locale = "")
    {
        var value = await Database.ScalarTextAsync(host, "SELECT publish_until::text FROM aronia.parts WHERE entry_id = $1 AND locale = $2", Guid.Parse(entry), locale);
        return value is null ? null : DateTimeOffset.Parse(value, CultureInfo.InvariantCulture);
    }

    private static async Task<DateTimeOffset?> ChangeUntilAsync(AroniaTestHost host, string changeset)
    {
        var payload = await Database.ScalarTextAsync(host, "SELECT payload::text FROM aronia.changes WHERE changeset_id = $1 AND kind = 'publishUntil'", Guid.Parse(changeset));
        return payload is null ? null : DateTimeOffset.Parse((string)JsonNode.Parse(payload)!["publishUntil"]!, CultureInfo.InvariantCulture);
    }

    private static Task<long> LivePartsAsync(AroniaTestHost host, string entry) =>
        Database.ScalarAsync(host, "SELECT count(*) FROM aronia.parts WHERE entry_id = $1 AND published_version_id IS NOT NULL", Guid.Parse(entry));

    /// <summary>A field of a Query API entry read (its document's fields).</summary>
    private static string? Field(JsonObject read, string key) => (string?)(read["entry"]?["fields"]?[key] ?? read["fields"]?[key]);

    private static List<string> Conflicts(IEnumerable<JsonObject> steps) =>
        [.. steps.SelectMany(s => s["conflicts"]!.AsArray()).Select(c => (string)c!["entry"]!)];

    [Fact]
    public async Task A_pull_brings_published_content_by_id_into_a_sync_changeset_and_publishes_it()
    {
        await using var source = await SourceAsync();
        var author = await Entries.CreateAndPublishAsync(source, Entries.Author("Kari Writer", "Writes about bikes.").Also(a => a["fields"]!["email"] = "kari@example.com"));
        var (_, root) = await Entries.DocsRootAsync(source);
        var article = await Entries.CreateAndPublishAsync(source, Entries.Article("bikes", "Bikes", author, parent: root));
        // A Norwegian variant of the author, and a draft on the source that isn't published (it stays there).
        (await source.Authoring.PostJson($"entries/{author}/locales", new JsonObject { ["locale"] = "nb", ["fields"] = new JsonObject { ["bio"] = "Skriver om sykler." } }))
            .Expect(HttpStatusCode.Created);
        (await source.Authoring.PostJson($"entries/{author}/publish")).Expect(HttpStatusCode.OK);
        var draftOnly = await Entries.CreateAsync(source, Entries.Author("Ola"));
        await Comments.CreateAsync(source, article);
        await WaitForFeedAsync(source, items => Shows(items, article) && Shows(items, author, i => i.Variants?.ContainsKey("nb") == true));

        await using var target = await TargetAsync(source);
        var steps = await PullAsync(target);
        Assert.Equal("published", (string?)steps[^1]["step"]);
        Assert.Empty(Conflicts(steps));
        var changeset = (string)steps[^1]["changeset"]!;
        var cs = (await target.Authoring.GetJson($"changesets/{changeset}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("published", (string?)cs["state"]);
        Assert.Equal("sync", (string?)cs["kind"]);

        // The same ids, published, with the source's values in each locale; nothing that was only a draft there.
        var read = (await target.Query.GetJson($"entries/{article}?site=docs&locale=en")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("Bikes", Field(read, "heading"));
        var nb = (await target.Query.GetJson($"entries/{author}?site=docs&locale=nb")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("Skriver om sykler.", Field(nb, "bio"));
        Assert.Equal("kari@example.com", Field(nb, "email"));
        (await target.Authoring.GetJson($"entries/{draftOnly}")).Problem(HttpStatusCode.NotFound, "not_found", "entry");
        Assert.True(await Database.CountEventsAsync(target, "sync.applied") >= 1);

        // A comment is about its own environment's work: the source's stays there, and the target's outlives the next pulls.
        Assert.Equal(0, (int)(await Comments.ListAsync(target, "?state=all"))["total"]!);
        var comment = (string)(await Comments.CreateAsync(target, article, anchor: new JsonObject { ["path"] = "heading", ["quote"] = "Bikes" }))["id"]!;

        // The target keeps the cursor: pulling again finds nothing new and leaves no changeset behind.
        var sources = (await target.Authoring.GetJson("sync/sources")).Expect(HttpStatusCode.OK).Json;
        var kept = sources["items"]!.AsArray().Single()!;
        Assert.Equal("prod", (string?)kept["name"]);
        Assert.Equal("prod", (string?)kept["environment"]!["name"]);
        Assert.NotNull((string?)kept["cursor"]);
        var again = await PullAsync(target);
        Assert.Equal("upToDate", (string?)again[^1]["step"]);
        Assert.Equal(1, await Database.ScalarAsync(target, "SELECT count(*) FROM aronia.changesets WHERE kind = 'sync'"));

        // A change and a removal on the source come over as the next sync.
        (await source.Authoring.PatchJson($"entries/{article}", new JsonObject { ["locale"] = "en", ["set"] = new JsonObject { ["heading"] = "Bicycles" } })).Expect(HttpStatusCode.OK);
        (await source.Authoring.PostJson($"entries/{article}/publish")).Expect(HttpStatusCode.OK);
        await WaitForFeedAsync(source, items => Shows(items, article, i => (string?)i.Variants?["en"]["heading"] == "Bicycles"), await CursorAsync(target));
        var third = await PullAsync(target);
        Assert.True((string?)third[^1]["step"] == "published", string.Join("\n", third.Select(s => s.ToJsonString())));
        Assert.Equal("Bicycles", Field((await target.Query.GetJson($"entries/{article}?site=docs&locale=en")).Expect(HttpStatusCode.OK).Json, "heading"));
        var after = await Comments.GetAsync(target, comment);
        Assert.Equal("open", (string?)after["state"]);
        Assert.True((bool)after["textChanged"]!);
        (await source.Authoring.PostJson($"entries/{article}/unpublish")).Expect(HttpStatusCode.OK);
        await WaitForFeedAsync(source, items => Shows(items, article, i => !i.Live), await CursorAsync(target));
        await PullAsync(target);
        (await target.Query.GetJson($"entries/{article}?site=docs&locale=en")).Problem(HttpStatusCode.NotFound, "not_found", "entry");
    }

    [Fact]
    public async Task A_published_pull_reports_caught_up_at_the_feed_end()
    {
        await using var source = await SourceAsync();
        var author = await Entries.CreateAndPublishAsync(source, Entries.Author("Kari"));
        await WaitForFeedAsync(source, items => Shows(items, author));
        await using var target = await TargetAsync(source);

        var steps = await PullAsync(target);
        Assert.Equal("published", (string?)steps[^1]["step"]);
        var cursor = (string?)steps[^1]["cursor"];
        Assert.NotNull(cursor);
        var row = await SyncSourceAsync(target);
        Assert.NotNull(row);
        Assert.Equal(cursor, (string?)row["cursor"]);
        Assert.Null((string?)row["pendingChangeset"]);
        Assert.True((bool)row["caughtUp"]!);

        // TargetAsync created the sync token on the source after WaitForFeedAsync. On Postgres the event log's horizon is
        // cluster-wide, so other suites' open transactions can hold that non-content event back from the first pull;
        // the next pull reads it (still upToDate) and moves the cursor to it. What must hold is that the cursor ends at
        // the source feed's own position, not at the first pull's text.
        await source.WaitForEventsAsync(Ct);
        var feed = await source.ExecuteAsync(new GetSyncChanges { Limit = 500 });

        var again = await PullAsync(target);
        Assert.Equal("upToDate", (string?)again[^1]["step"]);
        var reached = (string?)again[^1]["cursor"];
        Assert.Equal(feed.Next, reached);
        Assert.False(SyncCursor.Parse(cursor).IsAfter(SyncCursor.Parse(reached)));
        var settled = await SyncSourceAsync(target);
        Assert.Equal(reached, (string?)settled!["cursor"]);
        Assert.True((bool)settled["caughtUp"]!);

        // The kept cursor is the feed's end: reading from it finds nothing and leaves it there.
        var after = await source.ExecuteAsync(new GetSyncChanges { Since = reached, Limit = 500 });
        Assert.Empty(after.Items);
        Assert.Equal(reached, after.Next);
    }

    [Fact]
    public async Task A_published_push_reports_caught_up()
    {
        await using var source = await SourceAsync();
        var author = await Entries.CreateAndPublishAsync(source, Entries.Author("Kari"));
        await WaitForFeedAsync(source, items => Shows(items, author));
        await using var target = await TargetAsync(source);

        var changes = await source.ExecuteAsync(new GetSyncChanges());
        Assert.False(changes.More);
        Assert.Equal("pushed", (await target.ExecuteAsync(new SyncPush { Changes = changes })).Step);
        var finished = await target.ExecuteAsync(new SyncPush { Changes = changes with { Items = [], Since = changes.Next }, Finish = true });
        Assert.Equal("published", finished.Step);

        var row = await SyncSourceAsync(target, SyncDirections.PushKey(changes.Environment));
        Assert.NotNull(row);
        Assert.Equal(changes.Next, (string?)row["cursor"]);
        Assert.Null((string?)row["pendingChangeset"]);
        Assert.True((bool)row["caughtUp"]!);
    }

    [Theory]
    [InlineData("abandoned")]
    [InlineData("failed")]
    public async Task An_abandoned_or_failed_sync_changeset_reports_not_caught_up(string ending)
    {
        await using var source = await SourceAsync();
        var author = await Entries.CreateAndPublishAsync(source, Entries.Author("Kari"));
        await WaitForFeedAsync(source, items => Shows(items, author));
        await using var target = await TargetAsync(source, new() { ["Aronia:Approvals:Required"] = "true" });

        var waiting = await PullAsync(target);
        Assert.Equal("awaitingApproval", (string?)waiting[^1]["step"]);
        var changeset = Guid.Parse((string)waiting[^1]["changeset"]!);
        var pending = await SyncSourceAsync(target);
        Assert.True((bool)pending!["caughtUp"]!);

        if (ending == "abandoned")
        {
            await target.ExecuteConfirmedAsync(new Operations.Changesets.AbandonChangeset { Changeset = changeset });
        }
        else
        {
            await Database.ExecuteAsync(target, "UPDATE aronia.changesets SET state = 'failed' WHERE id = $1", changeset);
        }
        var settled = await target.ExecuteAsync(new SyncPull { Source = "prod" });
        Assert.Equal("abandoned", settled.Step);
        var row = await SyncSourceAsync(target);
        Assert.NotNull(row);
        Assert.Null((string?)row["pendingChangeset"]);
        Assert.False((bool)row["caughtUp"]!);
    }

    [Fact]
    public async Task A_page_with_more_reports_not_caught_up_and_the_last_page_stays_caught_up_after_publishing()
    {
        await using var source = await SourceAsync();
        await Entries.CreateAndPublishAsync(source, Entries.Author("Kari"));
        await Entries.CreateAndPublishAsync(source, Entries.Author("Ola"));
        await WaitForFeedAsync(source, items => items.Count(i => i.Live) == 2);
        await using var target = await TargetAsync(source, new() { ["Aronia:Sync:PageSize"] = "1" });

        var first = (await target.Authoring.PostJson("sync/pull", new JsonObject { ["source"] = "prod" })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("pulled", (string?)first["step"]);
        Assert.True((bool)first["more"]!);
        var changeset = (string)first["changeset"]!;
        var partial = await SyncSourceAsync(target);
        Assert.Equal((string?)first["cursor"], (string?)partial!["cursor"]);
        Assert.Equal(changeset, (string?)partial["pendingChangeset"]);
        Assert.False((bool)partial["caughtUp"]!);

        var second = (await target.Authoring.PostJson("sync/pull", new JsonObject { ["source"] = "prod" })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("pulled", (string?)second["step"]);
        Assert.True((bool)second["more"]!);
        Assert.Equal(changeset, (string?)second["changeset"]);
        var readToEnd = await SyncSourceAsync(target);
        Assert.Equal((string?)second["cursor"], (string?)readToEnd!["cursor"]);
        Assert.Equal(changeset, (string?)readToEnd["pendingChangeset"]);
        Assert.True((bool)readToEnd["caughtUp"]!);

        var published = (await target.Authoring.PostJson("sync/pull", new JsonObject { ["source"] = "prod" })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("published", (string?)published["step"]);
        Assert.False((bool)published["more"]!);
        var done = await SyncSourceAsync(target);
        Assert.Equal((string?)second["cursor"], (string?)done!["cursor"]);
        Assert.Null((string?)done["pendingChangeset"]);
        Assert.True((bool)done["caughtUp"]!);
    }

    [Fact]
    public async Task A_sync_changeset_with_everything_set_aside_reports_not_caught_up()
    {
        await using var source = await SourceAsync();
        var root = await Routes.PageAsync(source, "home");
        await WaitForFeedAsync(source, items => Shows(items, root));
        await using var target = await TargetAsync(source);
        Assert.Equal("published", (string?)(await PullAsync(target))[^1]["step"]);

        // The target has its own /news; the source makes another one, which can only be set aside when published.
        var targetRoot = await Routes.EntryAtAsync(target, "/");
        Assert.NotNull(targetRoot);
        await Routes.PageAsync(target, "news", targetRoot);
        var news = await Routes.PageAsync(source, "news", root);
        await WaitForFeedAsync(source, items => Shows(items, news), await CursorAsync(target));

        var steps = await PullAsync(target);
        Assert.Contains(steps.SelectMany(s => s["conflicts"]!.AsArray()), c => (string?)c!["entry"] == news && (string?)c["reason"] == "invalid");
        var row = await SyncSourceAsync(target);
        Assert.NotNull(row);
        Assert.Equal((string?)steps[^1]["cursor"], (string?)row["cursor"]);
        Assert.Null((string?)row["pendingChangeset"]);
        Assert.False((bool)row["caughtUp"]!);
    }

    [Fact]
    public async Task A_sync_changeset_deleted_because_all_was_set_aside_opens_the_comments_fixed_in_it()
    {
        await using var source = await SourceAsync();
        var root = await Routes.PageAsync(source, "home");
        await WaitForFeedAsync(source, items => Shows(items, root));
        await using var target = await TargetAsync(source);
        Assert.Equal("published", (string?)(await PullAsync(target))[^1]["step"]);
        await Routes.PageAsync(target, "news", await Routes.EntryAtAsync(target, "/"));
        var news = await Routes.PageAsync(source, "news", root);
        await WaitForFeedAsync(source, items => Shows(items, news), await CursorAsync(target));
        var comment = (string)(await Comments.CreateAsync(target, root))["id"]!;

        string? changeset = null;
        for (var more = true; more;)
        {
            var step = (await target.Authoring.PostJson("sync/pull", new JsonObject { ["source"] = "prod" })).Expect(HttpStatusCode.OK).Json;
            more = (bool?)step["more"] == true;
            if (changeset is null && (string?)step["changeset"] is { } pending)
            {
                changeset = pending;
                await Comments.FixAsync(target, comment, pending);
            }
        }

        Assert.NotNull(changeset);
        (await target.Authoring.GetJson("changesets/" + changeset)).Problem(HttpStatusCode.NotFound, "not_found", "changeset");
        await CommentReviewTests.OpenedAsync(target, comment, changeset);
    }

    [Fact]
    public async Task Reset_clears_the_sync_source_state()
    {
        await using var source = await SourceAsync();
        var author = await Entries.CreateAndPublishAsync(source, Entries.Author("Kari"));
        await WaitForFeedAsync(source, items => Shows(items, author));
        await using var target = await TargetAsync(source);
        Assert.Equal("published", (string?)(await PullAsync(target))[^1]["step"]);
        Assert.True((bool)(await SyncSourceAsync(target))!["caughtUp"]!);

        (await target.Authoring.PostJson("system/reset", null)).Expect(HttpStatusCode.OK);
        Assert.Null(await SyncSourceAsync(target));
        Assert.Equal("published", (string?)(await PullAsync(target))[^1]["step"]);
        var again = await SyncSourceAsync(target);
        Assert.NotNull(again);
        Assert.True((bool)again["caughtUp"]!);
    }

    [Fact]
    public async Task An_entry_new_to_the_target_keeps_when_it_was_first_published_at_the_source_for_an_actor_with_content_backdate()
    {
        await using var source = await SourceAsync();
        var kari = await Entries.CreateAndPublishAsync(source, Entries.Author("Kari"));
        var firstPublished = source.Clock.GetUtcNow();
        source.Clock.Advance(TimeSpan.FromDays(2));
        var ola = await Entries.CreateAndPublishAsync(source, Entries.Author("Ola"));
        await WaitForFeedAsync(source, items => Shows(items, kari) && Shows(items, ola));
        Assert.Equal(firstPublished, (await source.ExecuteAsync(new GetSyncChanges { Limit = 500 })).Items.Last(i => i.Entry == Guid.Parse(kari)).FirstPublishedAt);
        static async Task<DateTimeOffset> FirstPublishedAsync(AroniaTestHost host, string id) => DateTimeOffset.Parse(
            (string)(await host.Query.GetJson($"entries/{id}?site=docs&locale=en")).Expect(HttpStatusCode.OK).Json["sys"]!["firstPublishedAt"]!, CultureInfo.InvariantCulture);

        // The local developer holds content.backdate: the copies keep the source's times, days before the target's now.
        await using (var target = await TargetAsync(source))
        {
            target.Clock.Advance(TimeSpan.FromDays(30));
            Assert.Equal("published", (string?)(await PullAsync(target))[^1]["step"]);
            Assert.Equal(firstPublished, await FirstPublishedAsync(target, kari));
            Assert.Equal(firstPublished.AddDays(2), await FirstPublishedAsync(target, ola));
        }

        // An admin (*, which doesn't stand for content.backdate) syncs too: the copies record the moment they publish here.
        await using (var target = await TargetAsync(source, new() { ["Aronia:Access:Grants:ada@example.com:Roles:0"] = "admin" }))
        {
            target.Clock.Advance(TimeSpan.FromDays(30));
            using var admin = target.CreateAuthoringClient(await target.Services.IssueUserTokenAsync("ada@example.com", "Ada", ["content:read", "content:write", "content:publish"], Ct));
            var steps = new List<JsonObject>();
            for (var more = true; more;)
            {
                var step = (await admin.PostJson("sync/pull", new JsonObject { ["source"] = "prod" })).Expect(HttpStatusCode.OK).Json;
                steps.Add(step);
                more = (bool?)step["more"] == true;
            }
            Assert.Equal("published", (string?)steps[^1]["step"]);
            Assert.Equal(target.Clock.GetUtcNow(), await FirstPublishedAsync(target, kari));
        }
    }

    [Fact]
    public async Task A_page_at_an_address_this_environments_cms_has_is_set_aside_and_the_rest_comes_over()
    {
        await using var source = await SourceAsync();
        var root = await Routes.PageAsync(source, "home");
        var admin = await Routes.PageAsync(source, "admin", root);
        var about = await Routes.PageAsync(source, "about", root);
        await WaitForFeedAsync(source, items => Shows(items, admin) && Shows(items, about));
        // One host name here, as an environment on one machine has.
        await using var target = await TargetAsync(source, new()
        {
            ["Aronia:Sites:main:Origin"] = "https://staging.example.com", ["Aronia:Admin:Origin"] = "https://staging.example.com",
        });
        var steps = await PullAsync(target);
        Assert.Equal("published", (string?)steps[^1]["step"]);
        Assert.Equal([admin], Conflicts(steps));
        Assert.Contains(steps.SelectMany(s => s["conflicts"]!.AsArray()), c => ((string?)c!["detail"])!.Contains("/admin", StringComparison.Ordinal));
        Assert.Equal(about, await Routes.EntryAtAsync(target, "/about"));
        Assert.Null(await Routes.EntryAtAsync(target, "/admin"));
    }

    /// <summary>
    /// An entry with a value its field no longer takes (#304) is set aside and the rest applies: one the source still has published,
    /// and one already in the sync changeset when the target's model changes before it publishes.
    /// </summary>
    [Fact]
    public async Task An_entry_with_a_component_its_field_no_longer_takes_is_set_aside()
    {
        await using var source = await SourceAsync();
        Task<string> NoteAsync(string heading) => Entries.CreateAndPublishAsync(source, new JsonObject
        {
            ["type"] = "note", ["locale"] = "en",
            ["fields"] = new JsonObject { ["heading"] = heading, ["sections"] = new JsonArray(new JsonObject { ["type"] = "faq", ["fields"] = new JsonObject() }) },
        });
        const string Stale = "SET data = jsonb_set(data, '{sections}', '[{\"key\":\"p\",\"type\":\"promo\",\"fields\":{\"text\":null}}]') WHERE entry_id = $1 AND locale = ''";
        var stale = await NoteAsync("Stale at the source");
        var late = await NoteAsync("Stale in the changeset");
        var fine = await NoteAsync("Fine");
        await Database.ExecuteAsync(source, "UPDATE aronia.versions " + Stale, Guid.Parse(stale));
        await WaitForFeedAsync(source, items => Shows(items, stale) && Shows(items, late) && Shows(items, fine));

        await using var target = await TargetAsync(source);
        var first = (await target.Authoring.PostJson("sync/pull", new JsonObject { ["source"] = "prod" })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal([stale], Conflicts([first]));
        await Database.ExecuteAsync(target, "UPDATE aronia.drafts " + Stale, Guid.Parse(late));
        var steps = await PullAsync(target);

        Assert.True((string?)steps[^1]["step"] == "published", string.Join("\n", steps.Select(s => s.ToJsonString())));
        Assert.Equal([late], Conflicts(steps));
        Assert.Contains(steps.SelectMany(s => s["conflicts"]!.AsArray()), c => ((string?)c!["detail"])!.Contains("doesn't allow the component type 'promo'", StringComparison.Ordinal));
        (await target.Query.GetJson($"entries/{fine}?site=docs&locale=en")).Expect(HttpStatusCode.OK);
        (await target.Query.GetJson($"entries/{late}?site=docs&locale=en")).Problem(HttpStatusCode.NotFound, "not_found", "entry");
    }

    /// <summary>A value the source has in a retired field, which breaks a rule inside it, sets nothing aside (#326): the target takes the rest of the entry.</summary>
    [Fact]
    public async Task An_entry_whose_retired_field_holds_a_refused_value_syncs()
    {
        await using var source = await SourceAsync();
        var author = await Entries.CreateAndPublishAsync(source, new JsonObject { ["type"] = "author", ["fields"] = new JsonObject { ["name"] = "Kari" } });
        await Database.ExecuteAsync(source, "UPDATE aronia.versions SET data = jsonb_set(data, '{links}', '[{\"key\":\"a\",\"fields\":{\"label\":\"" + new string('x', 41) +
            "\"}},{\"key\":\"b\",\"fields\":{\"label\":\"\"}}]') WHERE entry_id = $1 AND locale = ''", Guid.Parse(author));
        await WaitForFeedAsync(source, items => Shows(items, author));

        await using var target = await TargetAsync(source);
        var steps = await PullAsync(target);
        Assert.True((string?)steps[^1]["step"] == "published", string.Join("\n", steps.Select(s => s.ToJsonString())));
        Assert.Empty(Conflicts(steps));
        var served = (await target.Query.GetJson($"entries/{author}?site=docs&locale=en")).Expect(HttpStatusCode.OK).Json["fields"]!;
        Assert.Equal("Kari", (string?)served["name"]);
    }

    /// <summary>
    /// A page the target can't take (its address is the target's own page) is set aside with every page the source made
    /// under it: they are removed from the sync changeset from the bottom up, so removing a page created there never finds
    /// one still under it (#204), and they don't block later pulls.
    /// </summary>
    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task A_page_set_aside_takes_the_pages_created_under_it_along(int levels)
    {
        await using var source = await SourceAsync();
        var root = await Routes.PageAsync(source, "home");
        await WaitForFeedAsync(source, items => Shows(items, root));
        await using var target = await TargetAsync(source);
        Assert.Equal("published", (string?)(await PullAsync(target))[^1]["step"]);

        // The target has a /news of its own; the source makes another, with pages under it.
        var localNews = await Routes.PageAsync(target, "news", root);
        var pages = new List<string> { await Routes.PageAsync(source, "news", root) };
        for (var i = 1; i < levels; i++)
        {
            pages.Add(await Routes.PageAsync(source, $"level{i}", pages[^1]));
        }
        var about = await Routes.PageAsync(source, "about", root);
        await WaitForFeedAsync(source, items => pages.All(p => Shows(items, p)) && Shows(items, about), await CursorAsync(target));

        var steps = await PullAsync(target);
        Assert.True((string?)steps[^1]["step"] == "published", string.Join("\n", steps.Select(s => s.ToJsonString())));
        var reported = steps.SelectMany(s => s["conflicts"]!.AsArray()).ToDictionary(c => (string)c!["entry"]!, c => (string)c!["reason"]!);
        Assert.Equal(pages.Order(), reported.Keys.Order());
        Assert.All(reported.Values, reason => Assert.Equal("invalid", reason));
        foreach (var page in pages)
        {
            (await target.Authoring.GetJson($"entries/{page}")).Problem(HttpStatusCode.NotFound, "not_found", "entry");
        }
        Assert.Equal(localNews, await Routes.EntryAtAsync(target, "/news"));
        Assert.Equal(about, await Routes.EntryAtAsync(target, "/about"));
        // They don't block later pulls.
        Assert.Equal("upToDate", (string?)(await PullAsync(target))[^1]["step"]);
        Assert.Equal("upToDate", (string?)(await PullAsync(target))[^1]["step"]);
    }

    /// <summary>The source's feed page since the target's cursor, once <paramref name="shows"/> holds.</summary>
    private static async Task<SyncChanges> FeedAsync(AroniaTestHost source, AroniaTestHost target, Func<IReadOnlyList<SyncItem>, bool> shows)
    {
        var since = await CursorAsync(target);
        await WaitForFeedAsync(source, shows, since);
        var changes = await source.ExecuteAsync(new GetSyncChanges { Limit = 500, Since = since });
        Assert.False(changes.More);
        return changes;
    }

    /// <summary>Pushes a page into the target's open sync changeset without finishing it.</summary>
    private static async Task<Guid> PushOpenPageAsync(AroniaTestHost target, SyncChanges changes)
    {
        var result = await target.ExecuteAsync(new SyncPush { Changes = changes });
        Assert.Empty(result.Conflicts);
        return result.Changeset ?? throw new InvalidOperationException("the page opened no sync changeset");
    }

    private static async Task<SyncResult> FinishPushAsync(AroniaTestHost target, SyncChanges last)
    {
        var result = await target.ExecuteAsync(new SyncPush { Changes = last with { Items = [], Since = last.Next }, Finish = true });
        Assert.Empty(result.Conflicts);
        return result;
    }

    private static async Task HideAsync(AroniaTestHost host, string page) =>
        (await host.Authoring.PostConfirmed($"entries/{page}/visibility", new JsonObject { ["visibility"] = new JsonArray("members") })).Expect(HttpStatusCode.OK);

    private static async Task SetBioAsync(AroniaTestHost host, string author, string bio)
    {
        (await host.Authoring.PatchJson($"entries/{author}", new JsonObject { ["locale"] = "en", ["set"] = new JsonObject { ["bio"] = bio } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{author}/publish")).Expect(HttpStatusCode.OK);
    }

    private static JsonArray LinkTo(string entry) => new(new JsonObject
    {
        ["fields"] = new JsonObject { ["label"] = "Link", ["target"] = new JsonObject { ["kind"] = "internal", ["ref"] = entry } },
    });

    /// <summary>Brings the source's changes over by push, or by pull, and returns what was reported and the last step.</summary>
    private static async Task<(Dictionary<string, string> Reported, string? Last)> BringAsync(AroniaTestHost source, AroniaTestHost target, bool push, string? since)
    {
        if (!push)
        {
            var steps = await PullAsync(target);
            return (steps.SelectMany(s => s["conflicts"]!.AsArray()).ToDictionary(c => (string)c!["entry"]!, c => (string)c!["reason"]!), (string?)steps[^1]["step"]);
        }
        var changes = await source.ExecuteAsync(new GetSyncChanges { Limit = 500, Since = since });
        Assert.False(changes.More);
        var results = new List<SyncResult> { await target.ExecuteAsync(new SyncPush { Changes = changes }) };
        do
        {
            results.Add(await target.ExecuteAsync(new SyncPush { Changes = changes with { Items = [], Since = changes.Next }, Finish = true }));
        }
        while (results[^1].More);
        return (results.SelectMany(r => r.Conflicts).ToDictionary(c => c.Entry.ToString(), c => c.Reason), results[^1].Step);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Pages_deeper_than_one_may_be_are_set_aside_and_those_above_them_come_over(bool push)
    {
        await using var source = await SourceAsync();
        var root = await Routes.PageAsync(source, "home");
        // 68 pages, one below the other: from before there was a limit.
        var pages = new List<string> { root };
        for (var i = 1; i < 68; i++)
        {
            pages.Add(await Routes.PageAsync(source, $"p{i}", i == 40 ? root : pages[^1]));
        }
        await DeepTreeTests.PutUnderAsync(source, pages[40], pages[39]);
        await WaitForFeedAsync(source, items => pages.All(p => Shows(items, p)));
        await using var target = await TargetAsync(source);

        // The exemption is the sync's own: nobody else puts a page there, in its changeset either.
        var first = await source.ExecuteAsync(new GetSyncChanges { Limit = 500 });
        await using (var other = await TargetAsync(source))
        {
            var changeset = (await other.ExecuteAsync(new SyncPush { Changes = first })).Changeset!.Value.ToString();
            var below = Entries.LandingPage("below", site: "main", parent: pages[^1]);
            below["changeset"] = changeset;
            (await other.Authoring.PostJson("entries", below)).Problem(HttpStatusCode.UnprocessableEntity, "validation", "treeTooDeep");
            (await other.Authoring.PostJson("plans/apply", new JsonObject
            {
                ["plan"] = new JsonObject
                {
                    ["version"] = 1, ["changeset"] = new JsonObject { ["id"] = changeset, ["title"] = "Below" },
                    ["steps"] = new JsonArray(new JsonObject
                    {
                        ["create"] = "landingPage", ["id"] = Guid.NewGuid().ToString(), ["site"] = "main", ["parent"] = new JsonObject { ["id"] = pages[^1] },
                        ["fields"] = new JsonObject { ["slug"] = "below", ["heading"] = "Below", ["publishedOn"] = "2027-03-01" },
                    }),
                },
            })).Problem(HttpStatusCode.UnprocessableEntity, "validation", "treeTooDeep");
        }

        var (reported, last) = await BringAsync(source, target, push, null);
        Assert.Equal("published", last);
        Assert.Equal(pages[65..].Order(), reported.Keys.Order());
        Assert.All(reported.Values, reason => Assert.Equal("invalid", reason));
        Assert.Equal(pages[64], await Routes.EntryAtAsync(target, string.Concat(Enumerable.Range(1, 64).Select(i => $"/p{i}"))));
        if (!push)
        {
            // They don't block later pulls.
            Assert.Equal("upToDate", (string?)(await PullAsync(target))[^1]["step"]);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Moves_that_only_pass_through_a_tree_that_is_too_deep_come_over(bool push)
    {
        await using var source = await SourceAsync();
        var root = await Routes.PageAsync(source, "home");
        async Task<List<string>> ChainAsync(string name, int length, string parent)
        {
            var pages = new List<string>();
            for (var i = 1; i <= length; i++)
            {
                pages.Add(await Routes.PageAsync(source, $"{name}{i}", pages.LastOrDefault() ?? parent));
            }
            return pages;
        }
        var chain = await ChainAsync("c", 40, root);
        var x0 = await Routes.PageAsync(source, "x0", root);
        var x1 = await Routes.PageAsync(source, "x1", x0);
        var section = await ChainAsync("s", 30, x1);
        await WaitForFeedAsync(source, items => Shows(items, section[^1]));
        await using var target = await TargetAsync(source);
        Assert.Equal("published", (await BringAsync(source, target, push, null)).Last);
        var since = await CursorAsync(target);

        // The feed has x0 first, for its edit, where it is in the end: below the chain, with x1's section below it still.
        (await source.Authoring.PatchJson($"entries/{x0}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "Edited" } })).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(source, x0);
        (await Routes.MoveAsync(source, x1, new JsonObject { ["parent"] = root })).Expect(HttpStatusCode.OK);
        (await Routes.MoveAsync(source, x0, new JsonObject { ["parent"] = chain[^1] })).Expect(HttpStatusCode.OK);
        await WaitForFeedAsync(source, items => Shows(items, x1) && Shows(items, x0, i => i.Parent == Guid.Parse(chain[^1])), since);
        Assert.Equal(Guid.Parse(x0), (await source.ExecuteAsync(new GetSyncChanges { Limit = 500, Since = since })).Items[0].Entry);

        var (reported, last) = await BringAsync(source, target, push, since);
        Assert.Equal("published", last);
        Assert.Empty(reported);
        Assert.Equal(x0, await Routes.EntryAtAsync(target, string.Concat(Enumerable.Range(1, 40).Select(i => $"/c{i}")) + "/x0"));
        Assert.Equal(section[^1], await Routes.EntryAtAsync(target, "/x1" + string.Concat(Enumerable.Range(1, 30).Select(i => $"/s{i}"))));
    }

    [Fact]
    public async Task Entries_the_target_changed_are_conflicts_until_theirs_and_scrub_replaces_personal_data()
    {
        await using var source = await SourceAsync();
        var kari = await Entries.CreateAndPublishAsync(source, Entries.Author("Kari").Also(a => a["fields"]!["email"] = "kari@example.com"));
        var ola = await Entries.CreateAndPublishAsync(source, Entries.Author("Ola").Also(a => a["fields"]!["email"] = "ola@example.com"));
        await WaitForFeedAsync(source, items => Shows(items, kari) && Shows(items, ola));
        await using var target = await TargetAsync(source);

        // Scrubbed: the personal data never leaves the source; the rest does.
        var first = await PullAsync(target, new JsonObject { ["scrub"] = true });
        Assert.Equal("published", (string?)first[^1]["step"]);
        var scrubbed = (await target.Query.GetJson($"entries/{kari}?site=docs")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("Kari", Field(scrubbed, "name"));
        Assert.Null(Field(scrubbed, "email"));

        // The target changes Kari; the source changes both.
        (await target.Authoring.PatchJson($"entries/{kari}", new JsonObject { ["set"] = new JsonObject { ["name"] = "Kari (local)" } })).Expect(HttpStatusCode.OK);
        (await target.Authoring.PostJson($"entries/{kari}/publish")).Expect(HttpStatusCode.OK);
        foreach (var (id, name) in new[] { (kari, "Kari Nordmann"), (ola, "Ola Nordmann") })
        {
            (await source.Authoring.PatchJson($"entries/{id}", new JsonObject { ["set"] = new JsonObject { ["name"] = name } })).Expect(HttpStatusCode.OK);
            (await source.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        }
        await WaitForFeedAsync(source, items => Shows(items, kari, i => Name(i) == "Kari Nordmann") && Shows(items, ola, i => Name(i) == "Ola Nordmann"), await CursorAsync(target));
        var second = await PullAsync(target, new JsonObject { ["scrub"] = true });
        Assert.True(Conflicts(second).SequenceEqual([kari]), string.Join("\n", second.Select(s => s.ToJsonString())));
        Assert.Equal("changedHere", (string?)second.SelectMany(s => s["conflicts"]!.AsArray()).Single()!["reason"]);
        Assert.Equal("Kari (local)", Field((await target.Query.GetJson($"entries/{kari}?site=docs")).Expect(HttpStatusCode.OK).Json, "name"));
        Assert.Equal("Ola Nordmann", Field((await target.Query.GetJson($"entries/{ola}?site=docs")).Expect(HttpStatusCode.OK).Json, "name"));
        // Without theirs the conflict stays (and is reported again only when the source changes it again).
        Assert.Equal("upToDate", (string?)(await PullAsync(target))[^1]["step"]);

        // With theirs the conflicts an earlier pull left are read again and take the source's state.
        var theirs = await PullAsync(target, new JsonObject { ["theirs"] = true, ["scrub"] = true });
        Assert.Equal("published", (string?)theirs[^1]["step"]);
        var taken = (await target.Query.GetJson($"entries/{kari}?site=docs")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("Kari Nordmann", Field(taken, "name"));
        Assert.Null(Field(taken, "email"));
        Assert.Equal(0, await Database.ScalarAsync(target, "SELECT count(*) FROM aronia.sync_entries WHERE conflict"));

        // A conflict the source no longer has anything of (gone on both sides) is settled by the next pull with theirs, not read forever.
        await Database.ExecuteAsync(target, "INSERT INTO aronia.sync_entries (source, entry_id, hash, conflict, synced_at) VALUES ('prod', $1, '', true, now())", Guid.NewGuid());
        await PullAsync(target, new JsonObject { ["theirs"] = true });
        Assert.Equal(0, await Database.ScalarAsync(target, "SELECT count(*) FROM aronia.sync_entries WHERE conflict"));
    }

    [Fact]
    public async Task Files_fall_through_from_the_source_on_first_use_checked_by_their_hash()
    {
        await using var source = await SourceAsync();
        var upload = (await MediaTests.UploadAsync(source, MediaTests.Jpeg(320, 200), "lake.jpg", "image/jpeg")).Expect(HttpStatusCode.Created).Json;
        var sha = (string)upload["blob"]!["sha256"]!;
        var asset = await Entries.CreateAndPublishAsync(source, new JsonObject
        {
            ["type"] = "image",
            ["fields"] = new JsonObject { ["blob"] = new JsonObject { ["sha256"] = sha }, ["alt"] = "A lake" },
        });
        await WaitForFeedAsync(source, items => Shows(items, asset));
        await using var target = await TargetAsync(source);
        Assert.Equal("published", (string?)(await PullAsync(target))[^1]["step"]);

        // The blob is recorded with where it came from; its bytes aren't copied up front.
        Assert.Equal("prod", await Database.ScalarTextAsync(target, "SELECT metadata -> 'fallthrough' ->> 'source' FROM aronia.blobs WHERE sha256 = $1", sha));
        var key = (await Database.ScalarTextAsync(target, "SELECT storage_key FROM aronia.blobs WHERE sha256 = $1", sha))!;
        Assert.False(File.Exists(Path.Combine(_targetBlobs, key)));

        // A file that isn't what the feed says it is (its type, its size) isn't kept or served, whatever its hash.
        foreach (var (column, wrong, right) in new[] { ("media_type", "'image/png'", "'image/jpeg'"), ("size", "size + 1", "size - 1") })
        {
            await Database.ExecuteAsync(target, $"UPDATE aronia.blobs SET {column} = {wrong} WHERE sha256 = $1", sha);
            Assert.Equal(HttpStatusCode.NotFound, (await target.Query.GetAsync(new Uri($"/api/query/v1/assets/{asset}/lake.jpg?v={sha[..12]}", UriKind.Relative), Ct)).StatusCode);
            Assert.False(File.Exists(Path.Combine(_targetBlobs, key)));
            await Database.ExecuteAsync(target, $"UPDATE aronia.blobs SET {column} = {right} WHERE sha256 = $1", sha);
        }

        // The first request fetches them from the source (checked by their SHA-256) and keeps them.
        var original = await target.Query.GetAsync(new Uri($"/api/query/v1/assets/{asset}/lake.jpg?v={sha[..12]}", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.OK, original.StatusCode);
        var bytes = await original.Content.ReadAsByteArrayAsync(Ct);
        Assert.Equal(sha, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)));
        Assert.True(File.Exists(Path.Combine(_targetBlobs, key)));
        var resized = await target.Query.GetAsync(new Uri($"/api/query/v1/assets/{asset}/lake.jpg?v={sha[..12]}&w=128", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.OK, resized.StatusCode);

        // The asset changes on the source: the next pull finds the blob here already (read without locking it before the entries).
        (await source.Authoring.PatchJson($"entries/{asset}", new JsonObject { ["set"] = new JsonObject { ["alt"] = "A lake at dawn" } })).Expect(HttpStatusCode.OK);
        (await source.Authoring.PostJson($"entries/{asset}/publish")).Expect(HttpStatusCode.OK);
        await WaitForFeedAsync(source, items => Shows(items, asset, i => (string?)(i.Variants?.Values.FirstOrDefault() ?? i.Invariant)?["alt"] == "A lake at dawn"), await CursorAsync(target));
        Assert.Equal("published", (string?)(await PullAsync(target))[^1]["step"]);

        // A blob whose bytes the source doesn't answer with isn't kept (and the asset isn't served).
        await Database.ExecuteAsync(target, "UPDATE aronia.blobs SET metadata = jsonb_set(metadata, '{fallthrough,asset}', to_jsonb($1::text)) WHERE sha256 = $2", Guid.NewGuid().ToString(), sha);
        File.Delete(Path.Combine(_targetBlobs, key));
        var missing = await target.Query.GetAsync(new Uri($"/api/query/v1/assets/{asset}/lake.jpg?v={sha[..12]}", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.False(File.Exists(Path.Combine(_targetBlobs, key)));
    }

    /// <summary>Publishes an image of each size on the source and waits for the feed: (asset, sha256) each.</summary>
    private static async Task<List<(string Asset, string Sha)>> ImagesAsync(AroniaTestHost source, params int[] widths)
    {
        var images = new List<(string Asset, string Sha)>();
        foreach (var width in widths)
        {
            var upload = (await MediaTests.UploadAsync(source, MediaTests.Jpeg(width, 200), $"lake-{width}.jpg", "image/jpeg")).Expect(HttpStatusCode.Created).Json;
            var sha = (string)upload["blob"]!["sha256"]!;
            var asset = await Entries.CreateAndPublishAsync(source, new JsonObject
            {
                ["type"] = "image",
                ["fields"] = new JsonObject { ["blob"] = new JsonObject { ["sha256"] = sha }, ["alt"] = "A lake" },
            });
            images.Add((asset, sha));
        }
        await WaitForFeedAsync(source, items => images.All(i => Shows(items, i.Asset)));
        return images;
    }

    /// <summary>Runs sync.fetchFiles page by page (aronia sync files' loop), and returns every page.</summary>
    private static async Task<List<JsonObject>> FetchFilesAsync(AroniaTestHost target, int limit, bool dryRun = false)
    {
        var pages = new List<JsonObject>();
        string? after = null;
        for (var i = 0; i < 50; i++)
        {
            var input = new JsonObject { ["limit"] = limit };
            if (after is not null)
            {
                input["after"] = after;
            }
            var page = (await target.Authoring.PostJson("sync/files" + (dryRun ? "?dryRun=true" : ""), input)).Expect(HttpStatusCode.OK).Json;
            pages.Add(page);
            after = (string?)page["next"];
            if ((bool?)page["more"] != true)
            {
                return pages;
            }
        }
        throw new InvalidOperationException("sync.fetchFiles didn't finish");
    }

    private static List<string> Outcomes(IEnumerable<JsonObject> pages, string outcome) =>
        [.. pages.SelectMany(p => p["files"]!.AsArray()).Where(f => (string?)f!["outcome"] == outcome).Select(f => (string)f!["sha256"]!)];

    private static Uri AssetUrl(string asset, string sha, string extra = "") => new($"/api/query/v1/assets/{asset}/lake.jpg?v={sha[..12]}{extra}", UriKind.Relative);

    [Fact]
    public async Task Every_file_that_falls_through_is_fetched_at_once_and_served_after_the_source_stops()
    {
        AroniaTestHost? source = await SourceAsync();
        AroniaTestHost? target = null;
        try
        {
            var images = await ImagesAsync(source, 320, 330, 340);
            target = await TargetAsync(source);
            Assert.Equal("published", (string?)(await PullAsync(target))[^1]["step"]);
            Assert.Equal(3, await Database.ScalarAsync(target, "SELECT count(*) FROM aronia.blobs WHERE metadata -> 'fallthrough' ->> 'source' IS NOT NULL"));

            // One was asked for already, and fell through on first use.
            Assert.Equal(HttpStatusCode.OK, (await target.Query.GetAsync(AssetUrl(images[0].Asset, images[0].Sha), Ct)).StatusCode);

            // A dry run says what it would fetch, and keeps nothing.
            var dry = await FetchFilesAsync(target, 2, dryRun: true);
            Assert.Equal(2, Outcomes(dry, "wouldFetch").Count);
            Assert.Equal(3, await Database.ScalarAsync(target, "SELECT count(*) FROM aronia.blobs WHERE metadata -> 'fallthrough' ->> 'source' IS NOT NULL"));

            // Two pages: the two fetched, checked by their hash, and the one here already; none is left.
            var pages = await FetchFilesAsync(target, 2);
            Assert.Equal(2, pages.Count);
            Assert.Equal(new[] { images[1].Sha, images[2].Sha }.Order(StringComparer.Ordinal), Outcomes(pages, "fetched").Order(StringComparer.Ordinal));
            Assert.Equal([images[0].Sha], Outcomes(pages, "present"));
            Assert.Equal(0, (long)pages[^1]["left"]!);
            var first = pages[0]["files"]![0]!;
            Assert.Equal("prod", (string?)first["source"]);
            Assert.NotNull((string?)first["asset"]);
            Assert.Equal(0, await Database.ScalarAsync(target, "SELECT count(*) FROM aronia.blobs WHERE metadata -> 'fallthrough' ->> 'source' IS NOT NULL"));
            foreach (var (_, sha) in images)
            {
                Assert.True(File.Exists(Path.Combine(_targetBlobs, (await Database.ScalarTextAsync(target, "SELECT storage_key FROM aronia.blobs WHERE sha256 = $1", sha))!)));
            }

            // Again: nothing falls through any more, so nothing is fetched.
            var again = await FetchFilesAsync(target, 2);
            Assert.Single(again);
            Assert.Empty(again[0]["files"]!.AsArray());
            Assert.Equal(0, (long)again[0]["left"]!);

            // The source stops: every file, and a transform rendered here, is served from this environment's store.
            await source.DisposeAsync();
            source = null;
            foreach (var (asset, sha) in images)
            {
                var served = await target.Query.GetAsync(AssetUrl(asset, sha), Ct);
                Assert.Equal(HttpStatusCode.OK, served.StatusCode);
                Assert.Equal(sha, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(await served.Content.ReadAsByteArrayAsync(Ct))));
                Assert.Equal(HttpStatusCode.OK, (await target.Query.GetAsync(AssetUrl(asset, sha, "&w=128"), Ct)).StatusCode);
            }
        }
        finally
        {
            if (target is not null)
            {
                await target.DisposeAsync();
            }
            if (source is not null)
            {
                await source.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task A_fetch_that_fails_midway_says_what_failed_and_what_is_left_and_running_it_again_fetches_the_rest()
    {
        await using var source = await SourceAsync();
        var images = await ImagesAsync(source, 320, 330, 340);
        var flaky = new FlakySource { FilesBeforeFailing = 1 };
        await using var target = await TargetAsync(source, flaky: flaky);
        Assert.Equal("published", (string?)(await PullAsync(target))[^1]["step"]);

        // The source goes away after the first file: the others fail, and they still fall through.
        var pages = await FetchFilesAsync(target, 10);
        Assert.Single(Outcomes(pages, "fetched"));
        var failed = pages.SelectMany(p => p["files"]!.AsArray()).Where(f => (string?)f!["outcome"] == "failed").ToList();
        Assert.Equal(2, failed.Count);
        Assert.All(failed, f => Assert.Equal("unreachable", (string?)f!["reason"]));
        Assert.Equal(2, (long)pages[^1]["left"]!);
        Assert.Equal(2, await Database.ScalarAsync(target, "SELECT count(*) FROM aronia.blobs WHERE metadata -> 'fallthrough' ->> 'source' IS NOT NULL"));

        // Back again: a second run fetches only what is left.
        flaky.FilesBeforeFailing = null;
        var opened = flaky.FilesOpened;
        var again = await FetchFilesAsync(target, 10);
        Assert.Equal(2, Outcomes(again, "fetched").Count);
        Assert.Equal(opened + 2, flaky.FilesOpened);
        Assert.Equal(0, (long)again[^1]["left"]!);
        foreach (var (asset, sha) in images)
        {
            Assert.Equal(HttpStatusCode.OK, (await target.Query.GetAsync(AssetUrl(asset, sha), Ct)).StatusCode);
        }
    }

    /// <summary>The step that publishes the sync changeset binds its token to where the pages are placed here (docs/spec/06-api.md#dry-runs).</summary>
    [Theory]
    [InlineData("above", true)]
    [InlineData("visibility", true)]
    [InlineData("sibling", false)]
    public async Task An_agents_token_for_the_syncs_publish_binds_to_where_its_pages_are_placed(string change, bool stale)
    {
        await using var source = await SourceAsync();
        var home = await Routes.PageAsync(source, "home");
        var alpha = await Routes.PageAsync(source, "alpha", home);
        var beta = await Routes.PageAsync(source, "beta", home);
        var section = await Routes.PageAsync(source, "section", alpha);
        var sibling = await Routes.PageAsync(source, "sibling", section);
        await WaitForFeedAsync(source, items => Shows(items, sibling, i => i.Live));
        await using var target = await TargetAsync(source);
        await PullAsync(target);
        var page = await Routes.PageAsync(source, "page", section);
        await WaitForFeedAsync(source, items => Shows(items, page, i => i.Live), await CursorAsync(target));

        using var agent = target.CreateAuthoringClient();
        agent.DefaultRequestHeaders.Add("Aronia-Agent", "true");
        agent.DefaultRequestHeaders.Add("Aronia-Client", "claude");
        var input = new JsonObject { ["source"] = "prod" };
        string? token = null;
        for (var i = 0; i < 20 && token is null; i++)
        {
            var dry = (await agent.PostJson("sync/pull?dryRun=true", input.DeepClone())).Expect(HttpStatusCode.OK);
            token = dry.Header("Aronia-Confirm-Token");
            if (token is null)
            {
                (await agent.PostJson("sync/pull", input.DeepClone())).Expect(HttpStatusCode.OK);
            }
        }
        Assert.NotNull(token);

        (await (change switch
        {
            "above" => Routes.MoveAsync(target, alpha, new JsonObject { ["parent"] = beta }),
            "visibility" => target.Authoring.PostConfirmed($"entries/{alpha}/visibility", new JsonObject { ["visibility"] = new JsonArray("members") }),
            _ => Routes.MoveAsync(target, sibling, new JsonObject { ["parent"] = beta }),
        })).Expect(HttpStatusCode.OK);
        var reply = await agent.PostJson("sync/pull", input.DeepClone(), r => r.Headers.Add("Aronia-Confirm-Token", token));
        if (stale)
        {
            reply.Problem(HttpStatusCode.Conflict, "conflict", "approvalStale");
            reply = await agent.PostConfirmed("sync/pull", input.DeepClone());
        }
        Assert.Equal("published", (string?)reply.Expect(HttpStatusCode.OK).Json["step"]);
        Assert.Equal(page, await Routes.EntryAtAsync(target, change == "above" ? "/beta/alpha/section/page" : "/alpha/section/page") ?? (change == "visibility" ? page : null));
    }

    [Fact]
    public async Task On_a_restored_database_nothing_is_pulled_until_it_is_adopted()
    {
        await using var source = await SourceAsync();
        await Entries.CreateAndPublishAsync(source, Entries.Author("Kari"));
        var flaky = new FlakySource();
        var target = await TargetAsync(source, flaky: flaky);
        try
        {
            await Database.ExecuteAsync(target, "UPDATE aronia.environment SET environment_id = $1, name = 'prod', kind = 'production'", Guid.CreateVersion7());
            target = await target.RestartAsync();
            (await target.Authoring.PostJson("sync/pull", new JsonObject { ["source"] = "prod" })).Problem(HttpStatusCode.ServiceUnavailable, "unavailable", "restoredDatabase");
            Assert.Equal(0, flaky.FeedReads);

            var dry = (await target.Authoring.PostJson("environment/adopt?dryRun=true")).Expect(HttpStatusCode.OK);
            (await target.Authoring.PostJson("environment/adopt", null, r => r.Headers.Add("Aronia-Confirm-Token", dry.Header("Aronia-Confirm-Token")!))).Expect(HttpStatusCode.OK);
            await PullAsync(target);
            Assert.True(flaky.FeedReads > 0);
        }
        finally
        {
            await target.DisposeAsync();
        }
    }

    [Fact]
    public async Task The_feed_of_every_site_is_refused_to_a_reader_of_some()
    {
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>());
        var elsewhere = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "docs"));
        await WaitForFeedAsync(host, items => Shows(items, elsewhere, i => i.Live));
        var access = host.Services.GetRequiredService<Operations.Access.AccessOptions>();
        var limited = Actor.ForUser("nils@example.com", access, ["*"])
            .WithGrants([new Operations.Access.GrantedRole("viewer", new Operations.Access.GrantLimits { Site = "main" })], access);
        foreach (var asked in new[] { new GetSyncChanges(), new GetSyncChanges { Entries = elsewhere } })
        {
            var refused = await Assert.ThrowsAsync<ProblemException>(() => host.Executor.ExecuteAsync(asked, new ExecutionOptions(limited), Ct));
            Assert.Equal(ProblemCode.Refused, refused.Problem.Code);
            Assert.Equal("missingPermission", refused.Problem.Reason);
            Assert.DoesNotContain(elsewhere, refused.Problem.Detail, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF")]
    [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcde\n")]
    public async Task A_page_that_names_a_file_by_something_else_than_its_hash_is_refused_whole(string sha)
    {
        await using var source = await SourceAsync();
        await ImagesAsync(source, 320);
        var page = await source.ExecuteAsync(new GetSyncChanges());
        page = page with { Items = [.. page.Items.Select(i => i.Blobs is null ? i : i with { Blobs = [.. i.Blobs.Select(b => b with { Sha256 = sha })] })] };
        var flaky = new FlakySource { Answer = page };
        await using var target = await TargetAsync(source, flaky: flaky);

        (await target.Authoring.PostJson("sync/pull", new JsonObject { ["source"] = "prod" })).Problem(HttpStatusCode.ServiceUnavailable, "unavailable", "syncSourceUnavailable");
        var refused = await Assert.ThrowsAsync<ProblemException>(() => target.ExecuteAsync(new SyncPush { Changes = page }));
        Assert.Equal("badInput", refused.Problem.Reason);
        Assert.StartsWith("/changes/items/", Assert.Single(refused.Problem.Errors!).Pointer, StringComparison.Ordinal);
        Assert.Equal(0, await Database.ScalarAsync(target, "SELECT count(*) FROM aronia.blobs"));
    }

    [Fact]
    public async Task On_a_restored_database_no_file_is_fetched_until_it_is_adopted()
    {
        await using var source = await SourceAsync();
        await ImagesAsync(source, 320);
        var flaky = new FlakySource();
        var target = await TargetAsync(source, flaky: flaky);
        try
        {
            Assert.Equal("published", (string?)(await PullAsync(target))[^1]["step"]);
            await Database.ExecuteAsync(target, "UPDATE aronia.environment SET environment_id = $1, name = 'prod', kind = 'production'", Guid.CreateVersion7());
            target = await target.RestartAsync();

            (await target.Authoring.PostJson("sync/files", new JsonObject())).Problem(HttpStatusCode.ServiceUnavailable, "unavailable", "restoredDatabase");
            Assert.Equal(0, flaky.FilesOpened);
            Assert.Equal(1, await Database.ScalarAsync(target, "SELECT count(*) FROM aronia.blobs WHERE metadata -> 'fallthrough' ->> 'source' IS NOT NULL"));
        }
        finally
        {
            await target.DisposeAsync();
        }
    }

    [Fact]
    public async Task An_unknown_source_is_not_found_and_what_is_left_counts_every_source()
    {
        await using var source = await SourceAsync();
        await ImagesAsync(source, 320, 330);
        await using var target = await TargetAsync(source, new() { ["Aronia:Sync:Sources:old:Url"] = "http://127.0.0.1:9/" });
        Assert.Equal("published", (string?)(await PullAsync(target))[^1]["step"]);

        // A misspelled source is refused, never "nothing left".
        (await target.Authoring.PostJson("sync/files", new JsonObject { ["source"] = "prdo" })).Problem(HttpStatusCode.NotFound, "not_found", "syncSource");

        // Another source has no files here, but what is left still counts every source's.
        var other = (await target.Authoring.PostJson("sync/files", new JsonObject { ["source"] = "old" })).Expect(HttpStatusCode.OK).Json;
        Assert.Empty(other["files"]!.AsArray());
        Assert.Equal(2, (long)other["left"]!);
        Assert.False((bool)other["more"]!);
        Assert.Equal(2, await Database.ScalarAsync(target, "SELECT count(*) FROM aronia.blobs WHERE metadata -> 'fallthrough' ->> 'source' IS NOT NULL"));
    }

    [Fact]
    public async Task Only_files_their_asset_still_uses_are_fetched_or_counted()
    {
        await using var source = await SourceAsync();
        var images = await ImagesAsync(source, 320, 330);
        var flaky = new FlakySource();
        await using var target = await TargetAsync(source, flaky: flaky);
        Assert.Equal("published", (string?)(await PullAsync(target))[^1]["step"]);

        // The second blob's asset (as the sync recorded it) doesn't use it: nothing here does, so it is the collector's.
        await Database.ExecuteAsync(target, "UPDATE aronia.blobs SET metadata = jsonb_set(metadata, '{fallthrough,asset}', to_jsonb($1::text)) WHERE sha256 = $2",
            Guid.NewGuid().ToString(), images[1].Sha);

        var pages = await FetchFilesAsync(target, 10);
        Assert.Equal([images[0].Sha], Outcomes(pages, "fetched"));
        Assert.Single(pages.SelectMany(p => p["files"]!.AsArray()));
        Assert.Equal(0, (long)pages[^1]["left"]!);
        Assert.Equal(1, flaky.FilesOpened);
        var key = (await Database.ScalarTextAsync(target, "SELECT storage_key FROM aronia.blobs WHERE sha256 = $1", images[1].Sha))!;
        Assert.False(File.Exists(Path.Combine(_targetBlobs, key)));
    }

    [Fact]
    public async Task A_restricted_file_is_fetched_with_the_signed_url_its_source_gives_the_token_and_refused_once_the_token_is_revoked()
    {
        await using var source = await SourceAsync();
        var images = await ImagesAsync(source, 320, 330, 340);
        foreach (var (asset, _) in images)
        {
            (await source.Authoring.PostJson($"entries/{asset}/visibility", new JsonObject { ["visibility"] = new JsonArray("members") })).Expect(HttpStatusCode.OK);
        }
        await WaitForFeedAsync(source, items => images.All(i => Shows(items, i.Asset, item => item.Visibility is not null)));
        // The source serves them only on a signed URL.
        Assert.Equal(HttpStatusCode.Forbidden, (await source.Query.GetAsync(AssetUrl(images[0].Asset, images[0].Sha), Ct)).StatusCode);
        var created = await source.ExecuteAsync(new CreateToken { Name = "Sync to development", Scopes = ["content:read"] });
        await using var target = await TargetAsync(source, token: created.Secret);
        Assert.Equal("published", (string?)(await PullAsync(target))[^1]["step"]);

        // On first use: the target's own signed URL for a member, and the file fetched from the source with the one its feed gives the token.
        var member = (string)(await target.Authoring.PostJson("tokens", new JsonObject
        {
            ["kind"] = "read", ["name"] = "Front end", ["site"] = "main", ["groups"] = new JsonArray("members"),
        })).Expect(HttpStatusCode.Created).Json["secret"]!;
        var url = (string)(await target.Query.GetJson($"entries/{images[0].Asset}?site=main", r =>
        {
            r.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", member);
            r.Headers.TryAddWithoutValidation("Aronia-Visitor-Groups", "members");
        })).Expect(HttpStatusCode.OK).Json["fields"]!["blob"]!["url"]!;
        Assert.Contains("&access=", url, StringComparison.Ordinal);
        var served = await target.Query.GetAsync(new Uri(url, UriKind.RelativeOrAbsolute), Ct);
        Assert.Equal(HttpStatusCode.OK, served.StatusCode);
        Assert.Equal(images[0].Sha, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(await served.Content.ReadAsByteArrayAsync(Ct))));

        // At once: the next one, the same way.
        var first = (await target.Authoring.PostJson("sync/files", new JsonObject { ["limit"] = 2 })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(2, first["files"]!.AsArray().Count(f => (string?)f!["outcome"] is "fetched" or "present"));
        Assert.Equal(1, (long)first["left"]!);

        // The source revokes the token: what is left is refused, said so, and still falls through.
        await source.ExecuteAsync(new RevokeToken { Token = created.Token.Id });
        var refused = await FetchFilesAsync(target, 10);
        var failed = Assert.Single(refused.SelectMany(p => p["files"]!.AsArray()));
        Assert.Equal("failed", (string?)failed!["outcome"]);
        Assert.Equal("refused", (string?)failed["reason"]);
        Assert.Equal(1, (long)refused[^1]["left"]!);
    }

    [Fact]
    public async Task Review_only_authoring_readers_get_a_restricted_files_signature_and_the_target_keeps_none()
    {
        await using var source = await SourceAsync();
        var images = await ImagesAsync(source, 320);
        var (asset, sha) = images[0];
        (await source.Authoring.PostJson($"entries/{asset}/visibility", new JsonObject { ["visibility"] = new JsonArray("members") })).Expect(HttpStatusCode.OK);
        await WaitForFeedAsync(source, items => Shows(items, asset, item => item.Visibility is not null));
        var feed = $"sync/changes?entries={asset}";
        // Anonymous: refused.
        using (var anonymous = new HttpClient(source.CreateHandler()) { BaseAddress = source.Authoring.BaseAddress })
        {
            var r = await anonymous.GetAsync(feed, Ct);
            Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
            Assert.DoesNotContain("~", await r.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }
        // A Query API read token of a member (sees the asset there): can't read the feed at all.
        var member = (string)(await source.Authoring.PostJson("tokens", new JsonObject
        {
            ["kind"] = "read", ["name"] = "Front end", ["site"] = "main", ["groups"] = new JsonArray("members"),
        })).Expect(HttpStatusCode.Created).Json["secret"]!;
        var preview = (await source.ExecuteAsync(new CreateToken { Name = "Other", Scopes = ["schema:apply"] })).Secret;
        foreach (var secret in new[] { member, preview })
        {
            using var c = new HttpClient(source.CreateHandler()) { BaseAddress = source.Authoring.BaseAddress };
            c.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", secret);
            var r = await c.GetAsync(feed, Ct);
            Assert.True(r.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized, $"{r.StatusCode}");
            Assert.DoesNotContain("\"access\"", await r.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }
        // A content:read token: signed (as entries.get signs its stubs).
        var reader = await source.ExecuteAsync(new CreateToken { Name = "Sync", Scopes = ["content:read"] });
        string access;
        using (var c = new HttpClient(source.CreateHandler()) { BaseAddress = source.Authoring.BaseAddress })
        {
            c.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", reader.Secret);
            var json = (System.Text.Json.Nodes.JsonObject)System.Text.Json.Nodes.JsonNode.Parse(await (await c.GetAsync(feed, Ct)).Content.ReadAsStringAsync(Ct))!;
            access = (string)json["items"]![0]!["blobs"]![0]!["access"]!;
        }
        var mac = access.Split('~')[1];
        // A public asset: no signature.
        var open = (await ImagesAsync(source, 330))[0];
        await WaitForFeedAsync(source, items => Shows(items, open.Asset));
        Assert.Null((await source.ExecuteAsync(new GetSyncChanges { Entries = open.Asset })).Items[0].Blobs![0].Access);

        await using var target = await TargetAsync(source, token: reader.Secret);
        Assert.Equal("published", (string?)(await PullAsync(target))[^1]["step"]);
        Assert.Equal("prod", (string?)(await FetchFilesAsync(target, 10)).SelectMany(p => p["files"]!.AsArray()).Select(f => (string?)f!["source"]).Distinct().Single());
        await using (var db = await TestDb.OpenAsync(target))
        {
            foreach (var table in new[] { "blobs", "events", "versions", "drafts", "changesets", "sync_sources", "removed_files" })
            {
                Assert.True(await db.RowsNamingAsync(table, mac) == 0, $"{table} keeps the source's signature");
            }
        }
        // The target's own feed signs with its own key, never passes the source's on.
        var mine = (await target.ExecuteAsync(new GetSyncChanges { Entries = asset })).Items[0].Blobs![0].Access;
        Assert.NotNull(mine);
        Assert.NotEqual(access, mine);
    }

    [Fact]
    public async Task Requests_for_a_missing_file_share_one_fetch_a_slow_source_is_not_found_and_a_large_page_fails_the_step()
    {
        await using var source = await SourceAsync();
        var upload = (await MediaTests.UploadAsync(source, MediaTests.Jpeg(320, 200), "lake.jpg", "image/jpeg")).Expect(HttpStatusCode.Created).Json;
        var sha = (string)upload["blob"]!["sha256"]!;
        var asset = await Entries.CreateAndPublishAsync(source, new JsonObject
        {
            ["type"] = "image",
            ["fields"] = new JsonObject { ["blob"] = new JsonObject { ["sha256"] = sha }, ["alt"] = "A lake" },
        });
        await WaitForFeedAsync(source, items => Shows(items, asset));
        var url = new Uri($"/api/query/v1/assets/{asset}/lake.jpg?v={sha[..12]}", UriKind.Relative);

        // A source that never answers hits the timeout: not found (and logged), not a server error; nothing is kept.
        var never = new FlakySource { FileDelay = Timeout.InfiniteTimeSpan };
        await using (var timingOut = await TargetAsync(source, new Dictionary<string, string?> { ["Aronia:Sync:Timeout"] = "00:00:01" }, never))
        {
            Assert.Equal("published", (string?)(await PullAsync(timingOut))[^1]["step"]);
            Assert.Equal(HttpStatusCode.NotFound, (await timingOut.Query.GetAsync(url, Ct)).StatusCode);
            Assert.False(File.Exists(Path.Combine(_targetBlobs, (await Database.ScalarTextAsync(timingOut, "SELECT storage_key FROM aronia.blobs WHERE sha256 = $1", sha))!)));
        }

        // Within a timeout that only stops a hang: five requests at once share one fetch.
        var flaky = new FlakySource { FileDelay = TimeSpan.FromMilliseconds(300) };
        await using var target = await TargetAsync(source, new Dictionary<string, string?> { ["Aronia:Sync:Timeout"] = "00:00:30" }, flaky);
        Assert.Equal("published", (string?)(await PullAsync(target))[^1]["step"]);
        var before = flaky.FilesOpened;
        var replies = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => target.Query.GetAsync(url, Ct)));
        Assert.All(replies, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        Assert.Equal(before + 1, flaky.FilesOpened);

        // A page larger than the target reads from a source fails the step, and changes nothing.
        await using var capped = await TargetAsync(source, new Dictionary<string, string?> { ["Aronia:Sync:MaxResponseBytes"] = "200" });
        var refused = (await capped.Authoring.PostJson("sync/pull", new JsonObject { ["source"] = "prod" })).Problem(HttpStatusCode.ServiceUnavailable, "unavailable", "syncSourceUnavailable");
        Assert.Contains("MaxResponseBytes", (string?)refused["detail"], StringComparison.Ordinal);
        Assert.Equal(0, await Database.ScalarAsync(capped, "SELECT count(*) FROM aronia.sync_sources"));
    }

    [Fact]
    public async Task A_failed_step_resumes_from_the_cursor_the_target_kept()
    {
        await using var source = await SourceAsync();
        var authors = new List<string>();
        for (var i = 0; i < 5; i++)
        {
            authors.Add(await Entries.CreateAndPublishAsync(source, Entries.Author($"Author {i}")));
        }
        await WaitForFeedAsync(source, items => authors.All(a => Shows(items, a)));
        var flaky = new FlakySource();
        await using var target = await TargetAsync(source, new Dictionary<string, string?> { ["Aronia:Sync:PageSize"] = "2" }, flaky);

        // The first page is written into the sync changeset, with the cursor, in one transaction.
        var first = (await target.Authoring.PostJson("sync/pull", new JsonObject { ["source"] = "prod" })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("pulled", (string?)first["step"]);
        Assert.True((bool)first["more"]!);
        var cursor = (string?)first["cursor"];
        var changeset = (string)first["changeset"]!;

        // The source goes away: the step fails and changes nothing.
        flaky.Failing = true;
        (await target.Authoring.PostJson("sync/pull", new JsonObject { ["source"] = "prod" })).Problem(HttpStatusCode.ServiceUnavailable, "unavailable", "syncSourceUnavailable");
        var kept = (await target.Authoring.GetJson("sync/sources")).Expect(HttpStatusCode.OK).Json["items"]![0]!;
        Assert.Equal(cursor, (string?)kept["cursor"]);
        Assert.Equal(changeset, (string?)kept["pendingChangeset"]);

        // Back: it goes on from there into the same changeset, and publishes every author once.
        flaky.Failing = false;
        var rest = await PullAsync(target);
        Assert.Equal("published", (string?)rest[^1]["step"]);
        Assert.Equal(changeset, (string?)rest[^1]["changeset"]);
        foreach (var author in authors)
        {
            (await target.Query.GetJson($"entries/{author}?site=docs")).Expect(HttpStatusCode.OK);
        }
        Assert.Equal(1, await Database.ScalarAsync(target, "SELECT count(*) FROM aronia.changesets WHERE kind = 'sync'"));
        Assert.Equal(5, await Database.ScalarAsync(target, "SELECT count(*) FROM aronia.entries WHERE type = 'author'"));
    }

    [Fact]
    public async Task After_a_reset_the_next_pull_reads_the_source_from_the_start()
    {
        // #27: the cursor said the target was caught up, so a reset target pulled nothing again.
        await using var source = await SourceAsync();
        var authors = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            authors.Add(await Entries.CreateAndPublishAsync(source, Entries.Author($"Author {i}")));
        }
        await WaitForFeedAsync(source, items => authors.All(a => Shows(items, a)));
        await using var target = await TargetAsync(source, new Dictionary<string, string?> { ["Aronia:Sync:PageSize"] = "2" });
        Assert.Equal("published", (string?)(await PullAsync(target))[^1]["step"]);
        Assert.Equal(3, await Database.ScalarAsync(target, "SELECT count(*) FROM aronia.sync_entries"));

        // A change on the source, pulled into a sync changeset that isn't published yet.
        (await source.Authoring.PatchJson($"entries/{authors[0]}", new JsonObject { ["set"] = new JsonObject { ["name"] = "Kari" } })).Expect(HttpStatusCode.OK);
        (await source.Authoring.PostJson($"entries/{authors[0]}/publish")).Expect(HttpStatusCode.OK);
        await WaitForFeedAsync(source, items => Shows(items, authors[0], i => Name(i) == "Kari"), await CursorAsync(target));
        var step = (await target.Authoring.PostJson("sync/pull", new JsonObject { ["source"] = "prod" })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("pulled", (string?)step["step"]);
        Assert.Equal(1, await Database.ScalarAsync(target, "SELECT count(*) FROM aronia.sync_sources WHERE pending_changeset IS NOT NULL AND cursor IS NOT NULL"));

        // The reset forgets every sync: cursor, pending changeset, bases. The source's configuration stays.
        (await target.Authoring.PostJson("system/reset", null)).Expect(HttpStatusCode.OK);
        foreach (var table in new[] { "sync_sources", "sync_entries", "sync_pending_bases", "entries" })
        {
            Assert.Equal(0, await Database.ScalarAsync(target, $"SELECT count(*) FROM aronia.{table}"));
        }
        Assert.Empty((await target.Authoring.GetJson("sync/sources")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray());

        // The next pull is a first one: everything the source publishes comes down again, as it is now.
        var again = await PullAsync(target);
        Assert.Equal("published", (string?)again[^1]["step"]);
        Assert.Empty(Conflicts(again));
        foreach (var author in authors)
        {
            (await target.Query.GetJson($"entries/{author}?site=docs")).Expect(HttpStatusCode.OK);
        }
        Assert.Equal("Kari", Field((await target.Query.GetJson($"entries/{authors[0]}?site=docs")).Expect(HttpStatusCode.OK).Json, "name"));
        Assert.Equal(3, await Database.ScalarAsync(target, "SELECT count(*) FROM aronia.sync_entries"));
    }

    [Fact]
    public async Task A_pull_that_read_its_source_across_a_reset_reads_again_from_the_start()
    {
        // The source is read with nothing held, so a reset goes on meanwhile; the page read for the cursor it deleted isn't written.
        await using var source = await SourceAsync();
        var author = await Entries.CreateAndPublishAsync(source, Entries.Author("Kari"));
        await WaitForFeedAsync(source, items => Shows(items, author));
        var flaky = new FlakySource();
        await using var target = await TargetAsync(source, flaky: flaky);
        Assert.Equal("published", (string?)(await PullAsync(target))[^1]["step"]);
        Assert.NotNull(await CursorAsync(target));

        flaky.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var pull = target.Authoring.PostJson("sync/pull", new JsonObject { ["source"] = "prod" });
        await flaky.Reached.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        (await target.Authoring.PostJson("system/reset", null).WaitAsync(TimeSpan.FromSeconds(30), Ct)).Expect(HttpStatusCode.OK);
        Assert.False(pull.IsCompleted);
        flaky.Hold.SetResult();
        Assert.Equal(1, (int?)(await pull).Expect(HttpStatusCode.OK).Json["applied"]!.AsArray().Count);
        Assert.Equal("published", (string?)(await PullAsync(target))[^1]["step"]);
        (await target.Query.GetJson($"entries/{author}?site=docs")).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Pulls_hold_nothing_while_they_wait_for_the_source_and_one_that_read_what_another_wrote_goes_on_from_there()
    {
        await using var source = await SourceAsync();
        var author = await Entries.CreateAndPublishAsync(source, Entries.Author("Kari"));
        await WaitForFeedAsync(source, items => Shows(items, author));
        var flaky = new FlakySource { Hold = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        await using var target = await TargetAsync(source, flaky: flaky);

        var pulls = Enumerable.Range(0, 2).Select(_ => target.Authoring.PostJson("sync/pull", new JsonObject { ["source"] = "prod" })).ToList();
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (flaky.FeedReads < 2)
        {
            Assert.True(DateTime.UtcNow < deadline, "both pulls read the source");
            await Task.Delay(20, Ct);
        }
        if (!SqliteTestStorage.Selected)
        {
            Assert.Equal(0, await Database.ScalarAsync(target,
                "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND state LIKE 'idle in transaction%'"));
        }
        // The same person's writes, and a publish, go on meanwhile.
        var made = await Entries.CreateAndPublishAsync(target, Entries.Author("Nora")).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        (await target.Query.GetJson($"entries/{made}?site=docs")).Expect(HttpStatusCode.OK);
        Assert.All(pulls, p => Assert.False(p.IsCompleted));

        flaky.Hold.SetResult();
        // One writes the page; the other finds the changeset read to the feed's end, and publishes it.
        var steps = new List<string?>();
        foreach (var pull in pulls)
        {
            steps.Add((string?)(await pull).Expect(HttpStatusCode.OK).Json["step"]);
        }
        Assert.Equal(["published", "pulled"], steps.Order(StringComparer.Ordinal));
        Assert.Equal(2, flaky.FeedReads);
        (await target.Query.GetJson($"entries/{author}?site=docs")).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task The_feed_refuses_a_cursor_read_before_the_source_was_reset_and_a_target_is_told_how_to_go_on()
    {
        await using var source = await SourceAsync();
        var authors = new List<string>();
        for (var i = 0; i < 2; i++)
        {
            authors.Add(await Entries.CreateAndPublishAsync(source, Entries.Author($"Author {i}")));
        }
        await WaitForFeedAsync(source, items => authors.All(a => Shows(items, a)));
        await using var target = await TargetAsync(source);
        Assert.Equal("published", (string?)(await PullAsync(target))[^1]["step"]);
        var cursor = await CursorAsync(target);
        Assert.NotNull(cursor);

        // The source starts over with one of the two authors.
        (await source.Authoring.PostJson("system/reset", null)).Expect(HttpStatusCode.OK);
        var kept = await Entries.CreateAndPublishAsync(source, Entries.Author("Nora"));
        await WaitForFeedAsync(source, items => Shows(items, kept));
        // Its feed refuses the cursor read before the reset (the feed names none of what went)...
        (await source.Authoring.GetJson($"sync/changes?since={Uri.EscapeDataString(cursor!)}")).Problem(HttpStatusCode.BadRequest, "usage", "badCursor");
        // ...and from the start it reads past the reset.
        (await source.Authoring.GetJson("sync/changes")).Expect(HttpStatusCode.OK);

        // The target is told, and how to go on; nothing starts over by itself.
        var refused = (await target.Authoring.PostJson("sync/pull", new JsonObject { ["source"] = "prod" })).Problem(HttpStatusCode.Conflict, "conflict", "syncSourceChanged");
        Assert.Contains("--reset", (string?)refused["hint"], StringComparison.Ordinal);
        Assert.Equal(cursor, await CursorAsync(target));

        // Pulling with reset brings the source as it is now, and keeps here what the source deleted.
        Assert.Equal("published", (string?)(await PullAsync(target, new JsonObject { ["reset"] = true }))[^1]["step"]);
        (await target.Query.GetJson($"entries/{kept}?site=docs")).Expect(HttpStatusCode.OK);
        foreach (var author in authors)
        {
            (await target.Query.GetJson($"entries/{author}?site=docs")).Expect(HttpStatusCode.OK);
        }
    }

    /// <summary>
    /// A field in a sync feed under its earlier key (<c>RenamedFrom</c>) is written under its current key, and a value
    /// that can't be written is set aside as for any field.
    /// </summary>
    [Fact]
    public async Task A_field_that_arrives_under_its_earlier_name_is_stored_under_its_current_one()
    {
        await using var source = await SourceAsync();
        var root = await Routes.PageAsync(source, "home");
        await WaitForFeedAsync(source, items => Shows(items, root));
        await using var target = await TargetAsync(source);
        var page = await source.ExecuteAsync(new GetSyncChanges { Limit = 500 });
        var item = page.Items.Single(i => i.Entry == Guid.Parse(root));
        var values = item.Invariant!.DeepClone().AsObject();
        values["title"] = values["heading"]?.DeepClone();
        values.Remove("heading");
        page = page with { Items = [item with { Invariant = values }] };
        var results = new List<SyncResult> { await target.ExecuteAsync(new SyncPush { Changes = page }) };
        do
        {
            results.Add(await target.ExecuteAsync(new SyncPush { Changes = page with { Items = [], Since = page.Next }, Finish = true }));
        }
        while (results[^1].More);
        Assert.Empty(results.SelectMany(r => r.Conflicts));
        Assert.Equal("published", results[^1].Step);
        var read = (await target.Query.GetJson($"entries/{root}?site=main&locale=en")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("Heading home", Field(read, "heading"));
        Assert.Equal("Heading home", Field(read, "title"));
    }

    /// <summary>Runs a push page and its finish steps to the end, and returns every result.</summary>
    private static async Task<List<SyncResult>> PushPageAsync(AroniaTestHost target, SyncChanges page, bool reset = false)
    {
        var results = new List<SyncResult> { await target.ExecuteAsync(new SyncPush { Changes = page, Reset = reset }) };
        while (results[^1].More)
        {
            results.Add(await target.ExecuteAsync(new SyncPush { Changes = page with { Items = [], Since = page.Next }, Finish = true }));
        }
        return results;
    }

    [Fact]
    public async Task Pushing_the_same_item_again_under_its_earlier_name_is_up_to_date()
    {
        await using var source = await SourceAsync();
        var root = await Routes.PageAsync(source, "home");
        await WaitForFeedAsync(source, items => Shows(items, root));
        await using var target = await TargetAsync(source);
        var page = await source.ExecuteAsync(new GetSyncChanges { Limit = 500 });
        Assert.Equal("published", (await PushPageAsync(target, page))[^1].Step);
        var versions = await Database.ScalarAsync(target, "SELECT count(*) FROM aronia.versions WHERE entry_id = $1", Guid.Parse(root));
        var events = await Database.CountEventsAsync(target, "sync.applied");

        var item = page.Items.Single(i => i.Entry == Guid.Parse(root));
        var values = item.Invariant!.DeepClone().AsObject();
        values["title"] = values["heading"]?.DeepClone();
        values.Remove("heading");
        var again = await target.ExecuteAsync(new SyncPush { Changes = page with { Items = [item with { Invariant = values }] }, Reset = true });
        Assert.Equal("upToDate", again.Step);
        Assert.False(again.More);
        Assert.Null(again.Changeset);
        Assert.Empty(again.Conflicts);
        Assert.Equal(versions, await Database.ScalarAsync(target, "SELECT count(*) FROM aronia.versions WHERE entry_id = $1", Guid.Parse(root)));
        Assert.Equal(events, await Database.CountEventsAsync(target, "sync.applied"));
    }

    [Fact]
    public async Task Content_the_target_already_has_is_unchanged_under_its_earlier_name()
    {
        await using var source = await SourceAsync();
        var root = await Routes.PageAsync(source, "home");
        await WaitForFeedAsync(source, items => Shows(items, root));
        await using var target = await TargetAsync(source);
        target.Clock.Advance(TimeSpan.FromMinutes(1));
        await Entries.CreateAndPublishAsync(target, Entries.LandingPage("home", "Heading home", site: "main").With("id", root));
        var page = await source.ExecuteAsync(new GetSyncChanges { Limit = 500 });
        var item = page.Items.Single(i => i.Entry == Guid.Parse(root));
        var values = item.Invariant!.DeepClone().AsObject();
        values["title"] = values["heading"]?.DeepClone();
        values.Remove("heading");
        var result = await target.ExecuteAsync(new SyncPush { Changes = page with { Items = [item with { Invariant = values }] } });
        Assert.Empty(result.Conflicts);
        Assert.Equal("upToDate", result.Step);
        Assert.False(result.More);
    }

    [Fact]
    public async Task Both_names_in_a_sync_item_let_the_last_win_even_when_the_losing_value_is_invalid()
    {
        await using var source = await SourceAsync();
        var root = await Routes.PageAsync(source, "home");
        await WaitForFeedAsync(source, items => Shows(items, root));
        await using var target = await TargetAsync(source);
        var page = await source.ExecuteAsync(new GetSyncChanges { Limit = 500 });
        var item = page.Items.Single(i => i.Entry == Guid.Parse(root));
        var values = item.Invariant!.DeepClone().AsObject();
        var heading = values["heading"]!.DeepClone();
        values["heading"] = new string('x', 81);
        values["title"] = heading;
        var results = await PushPageAsync(target, page with { Items = [item with { Invariant = values }] });
        Assert.Empty(results.SelectMany(r => r.Conflicts));
        Assert.Equal("published", results[^1].Step);
        var read = (await target.Query.GetJson($"entries/{root}?site=main&locale=en")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("Heading home", Field(read, "heading"));
    }

    [Fact]
    public async Task A_push_waits_for_approval_on_a_production_like_target_and_applies_directly_in_development()
    {
        await using var local = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>());
        var kari = await Entries.CreateAndPublishAsync(local, Entries.Author("Kari"));
        await WaitForFeedAsync(local, items => Shows(items, kari));
        var changes = await local.ExecuteAsync(new GetSyncChanges());
        Assert.Contains(changes.Items, i => i.Entry == Guid.Parse(kari) && i.Live);

        // Staging: the push becomes a sync changeset waiting for a person's approval; nothing is published.
        await using var staging = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>(),
            configuration: new Dictionary<string, string?> { ["Aronia:Environment"] = "staging", ["Aronia:Sync:PushFrom:0"] = "development", ["Aronia:Authoring:DevelopmentToken"] = null });
        var pushed = await staging.ExecuteAsync(new SyncPush { Changes = changes });
        Assert.Equal("pushed", pushed.Step);
        var finished = await staging.ExecuteAsync(new SyncPush { Changes = changes with { Items = [], Since = changes.Next }, Finish = true });
        Assert.Equal("awaitingApproval", finished.Step);
        Assert.Equal($"/admin/changesets/{finished.Changeset}", finished.ApprovalPath);
        Assert.Equal("in_review", await Database.ScalarTextAsync(staging, "SELECT state FROM aronia.changesets WHERE id = $1", finished.Changeset!.Value));
        Assert.Equal(0, await Database.ScalarAsync(staging, "SELECT count(*) FROM aronia.parts WHERE entry_id = $1 AND published_version_id IS NOT NULL", Guid.Parse(kari)));
        // Pushing again while it waits says so.
        Assert.Equal("awaitingApproval", (await staging.ExecuteAsync(new SyncPush { Changes = changes with { Since = changes.Next } })).Step);

        // Development: applied directly.
        await using var development = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>());
        await development.ExecuteAsync(new SyncPush { Changes = changes });
        // A page that doesn't continue from the cursor the target keeps is refused.
        var gap = await Assert.ThrowsAsync<ProblemException>(() => development.ExecuteAsync(new SyncPush { Changes = changes with { Since = "1.1" } }));
        Assert.Equal(ProblemCode.Conflict, gap.Problem.Code);
        var direct = await development.ExecuteAsync(new SyncPush { Changes = changes with { Items = [], Since = changes.Next }, Finish = true });
        Assert.Equal("published", direct.Step);
        (await development.Query.GetJson($"entries/{kari}?site=docs")).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Pushes_are_taken_only_from_the_environments_the_target_lists()
    {
        await using var local = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>());
        var changes = await local.ExecuteAsync(new GetSyncChanges());
        Assert.Equal("development", changes.Environment.Name);
        async Task<Problem?> PushAsync(string kind, params string[] from)
        {
            var configuration = new Dictionary<string, string?> { ["Aronia:Environment"] = kind, ["Aronia:Authoring:DevelopmentToken"] = null };
            for (var i = 0; i < from.Length; i++)
            {
                configuration[$"Aronia:Sync:PushFrom:{i}"] = from[i];
            }
            await using var target = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>(), configuration: configuration);
            var pushed = await Record.ExceptionAsync(() => target.ExecuteAsync(new SyncPush { Changes = changes }));
            var finished = await Record.ExceptionAsync(() => target.ExecuteAsync(new SyncPush { Changes = changes with { Items = [], Since = changes.Next }, Finish = true }));
            Assert.Equal((pushed as ProblemException)?.Problem.Reason, (finished as ProblemException)?.Problem.Reason);
            Assert.True(pushed is null or ProblemException, pushed?.ToString());
            return (pushed as ProblemException)?.Problem;
        }

        var none = await PushAsync("staging");
        Assert.Equal((ProblemCode.Refused, "syncPushNotAccepted"), (none!.Code, none.Reason));
        Assert.Contains("Aronia:Sync:PushFrom", none.Detail, StringComparison.Ordinal);
        var other = await PushAsync("staging", "preview");
        Assert.Equal("syncPushNotAccepted", other!.Reason);
        Assert.Contains("'development'", other.Detail, StringComparison.Ordinal);
        // The hint adds to the list: what is there stays.
        // It names no number: the list may have gaps, which the bound options don't show.
        Assert.Contains("Aronia:Sync:PushFrom:<number>=development", none.Hint, StringComparison.Ordinal);
        Assert.Equal(none.Hint, other.Hint);
        Assert.Null(await PushAsync("staging", "preview", "development"));
        // Its database's id names it more narrowly.
        Assert.Null(await PushAsync("staging", changes.Environment.Id!.Value.ToString()));
        // A development environment takes any while it lists none, and goes by its list once it has one.
        Assert.Null(await PushAsync("development"));
        Assert.Equal("syncPushNotAccepted", (await PushAsync("development", "preview"))!.Reason);
    }

    [Fact]
    public async Task Another_schema_is_refused_with_a_hint_and_an_unknown_source_is_not_found()
    {
        await using var local = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>());
        var changes = await local.ExecuteAsync(new GetSyncChanges());
        await using var other = await AroniaTestHost.StartAsync<Example.Model.ExampleModel>(cms => cms.AddSite<Example.Model.MainSite>());
        var refused = await Assert.ThrowsAsync<ProblemException>(() => other.ExecuteAsync(new SyncPush { Changes = changes }));
        Assert.Equal("schemaMismatch", refused.Problem.Reason);
        Assert.Contains("content, not schema", refused.Problem.Detail, StringComparison.Ordinal);
        (await other.Authoring.PostJson("sync/pull", new JsonObject { ["source"] = "nowhere" })).Problem(HttpStatusCode.NotFound, "not_found", "syncSource");
    }

    [Fact]
    public async Task An_entry_deleted_and_restored_on_the_source_comes_back_and_one_deleted_here_comes_back_with_theirs()
    {
        await using var source = await SourceAsync();
        var kari = await Entries.CreateAndPublishAsync(source, Entries.Author("Kari"));
        var ola = await Entries.CreateAndPublishAsync(source, Entries.Author("Ola"));
        await WaitForFeedAsync(source, items => Shows(items, kari) && Shows(items, ola));
        await using var target = await TargetAsync(source);
        Assert.Equal("published", (string?)(await PullAsync(target))[^1]["step"]);

        // The source deletes Kari: so does the pull.
        (await source.Authoring.PostJson($"entries/{kari}/delete")).Expect(HttpStatusCode.OK);
        await WaitForFeedAsync(source, items => Shows(items, kari, i => i.Deleted), await CursorAsync(target));
        Assert.Equal("published", (string?)(await PullAsync(target))[^1]["step"]);
        (await target.Query.GetJson($"entries/{kari}?site=docs")).Problem(HttpStatusCode.NotFound, "not_found", "entry");

        // It restores and publishes Kari again: the next pull restores it here, with the source's values (and the one after
        // finds nothing new, instead of failing on the deleted entry every time).
        (await source.Authoring.PostJson($"entries/{kari}/restore")).Expect(HttpStatusCode.OK);
        (await source.Authoring.PatchJson($"entries/{kari}", new JsonObject { ["set"] = new JsonObject { ["name"] = "Kari Again" } })).Expect(HttpStatusCode.OK);
        (await source.Authoring.PostJson($"entries/{kari}/publish")).Expect(HttpStatusCode.OK);
        await WaitForFeedAsync(source, items => Shows(items, kari, i => i.Live), await CursorAsync(target));
        var back = await PullAsync(target);
        Assert.True((string?)back[^1]["step"] == "published", string.Join("\n", back.Select(s => s.ToJsonString())));
        Assert.Empty(Conflicts(back));
        var applied = back.SelectMany(s => (s["applied"] as JsonArray ?? []).OfType<JsonObject>()).ToList();
        var restored = applied.Single(s => (string?)s["action"] == "restore");
        Assert.Equal((kari, "author", "Kari Again", (string?)null), ((string?)restored["entry"], (string?)restored["type"], (string?)restored["title"], (string?)restored["key"]));
        Assert.Contains(applied, s => (string?)s["action"] != "restore" && (string?)s["entry"] == kari && (string?)s["type"] == "author" && (string?)s["title"] == "Kari Again");
        Assert.Equal("Kari Again", Field((await target.Query.GetJson($"entries/{kari}?site=docs")).Expect(HttpStatusCode.OK).Json, "name"));
        Assert.Equal("upToDate", (string?)(await PullAsync(target))[^1]["step"]);

        // The target deletes Ola itself while the source changes it: a conflict, and theirs restores it here.
        (await target.Authoring.PostJson($"entries/{ola}/delete")).Expect(HttpStatusCode.OK);
        (await source.Authoring.PatchJson($"entries/{ola}", new JsonObject { ["set"] = new JsonObject { ["name"] = "Ola Nordmann" } })).Expect(HttpStatusCode.OK);
        (await source.Authoring.PostJson($"entries/{ola}/publish")).Expect(HttpStatusCode.OK);
        await WaitForFeedAsync(source, items => Shows(items, ola, i => Name(i) == "Ola Nordmann"), await CursorAsync(target));
        Assert.Equal([ola], Conflicts(await PullAsync(target)));
        (await target.Query.GetJson($"entries/{ola}?site=docs")).Problem(HttpStatusCode.NotFound, "not_found", "entry");
        var theirs = await PullAsync(target, new JsonObject { ["theirs"] = true });
        Assert.True((string?)theirs[^1]["step"] == "published", string.Join("\n", theirs.Select(s => s.ToJsonString())));
        Assert.Equal("Ola Nordmann", Field((await target.Query.GetJson($"entries/{ola}?site=docs")).Expect(HttpStatusCode.OK).Json, "name"));
    }

    [Fact]
    public async Task A_locale_the_source_no_longer_publishes_comes_down_on_the_target()
    {
        await using var source = await SourceAsync();
        var kari = await Entries.CreateAndPublishAsync(source, Entries.Author("Kari", "Writes about bikes."));
        (await source.Authoring.PostJson($"entries/{kari}/locales", new JsonObject { ["locale"] = "nb", ["fields"] = new JsonObject { ["bio"] = "Skriver om sykler." } }))
            .Expect(HttpStatusCode.Created);
        (await source.Authoring.PostJson($"entries/{kari}/publish")).Expect(HttpStatusCode.OK);
        await WaitForFeedAsync(source, items => Shows(items, kari, i => i.Variants?.ContainsKey("nb") == true));
        await using var target = await TargetAsync(source);
        Assert.Equal("published", (string?)(await PullAsync(target))[^1]["step"]);
        const string publishedNb = "SELECT count(*) FROM aronia.parts WHERE entry_id = $1 AND locale = 'nb' AND published_version_id IS NOT NULL";
        Assert.Equal(1, await Database.ScalarAsync(target, publishedNb, Guid.Parse(kari)));

        // The source unpublishes its Norwegian variant: the pull unpublishes it here too, and leaves English live.
        (await source.Authoring.PostJson($"entries/{kari}/unpublish", new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
        await WaitForFeedAsync(source, items => Shows(items, kari, i => i.Live && i.Variants?.ContainsKey("nb") == false), await CursorAsync(target));
        var steps = await PullAsync(target);
        Assert.True((string?)steps[^1]["step"] == "published", string.Join("\n", steps.Select(s => s.ToJsonString())));
        Assert.Equal(0, await Database.ScalarAsync(target, publishedNb, Guid.Parse(kari)));
        Assert.Equal("Writes about bikes.", Field((await target.Query.GetJson($"entries/{kari}?site=docs&locale=en")).Expect(HttpStatusCode.OK).Json, "bio"));
        Assert.Equal("upToDate", (string?)(await PullAsync(target))[^1]["step"]);
    }

    [Fact]
    public async Task A_pull_carries_a_passed_end_time_into_its_changeset_publishes_it_and_takes_the_entry_down_next()
    {
        await using var source = await SourceAsync();
        var entry = await Entries.CreateAndPublishAsync(source, Entries.Author("Kari"));
        var until = source.Clock.GetUtcNow().AddHours(1);
        // A public call refuses a time in the past; sync carries the source's time even after it has passed here.
        (await source.Authoring.PostJson($"entries/{entry}/publish-until", new JsonObject { ["publishUntil"] = source.Clock.GetUtcNow().AddMinutes(-1).ToString("O") }))
            .Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        (await source.Authoring.PostJson($"entries/{entry}/publish-until", new JsonObject { ["publishUntil"] = until.ToString("O") })).Expect(HttpStatusCode.OK);
        await WaitForFeedAsync(source, items => Shows(items, entry, i => i.PublishUntil is not null));

        await using var target = await TargetAsync(source);
        target.Clock.Advance(TimeSpan.FromHours(2));
        var first = (await target.Authoring.PostJson("sync/pull", new JsonObject { ["source"] = "prod" })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("pulled", (string?)first["step"]);
        var changeset = (string)first["changeset"]!;
        // The sync changeset step records the carried time without applying it: the entry is not live here yet.
        Assert.Equal(until, await ChangeUntilAsync(target, changeset));
        Assert.Equal(0, await LivePartsAsync(target, entry));
        Assert.Null(await StoredUntilAsync(target, entry));

        // Publishing the changeset carries the passed time into published state; the worker takes the entry down next.
        var finished = (await target.Authoring.PostJson("sync/pull", new JsonObject { ["source"] = "prod" })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("published", (string?)finished["step"]);
        Assert.True(await LivePartsAsync(target, entry) > 0);
        Assert.Equal(until, await StoredUntilAsync(target, entry));
        Assert.Equal(1, await target.Services.GetRequiredService<DueWorkPublisher>().RunDueAsync(Ct));
        Assert.Equal(0, await LivePartsAsync(target, entry));
        Assert.Null(await StoredUntilAsync(target, entry));

        // The entry is already down here and the source still shows its passed time: each same sync settles as unchanged
        // and records where it is here as the base, bringing nothing up to take it down again.
        for (var i = 0; i < 2; i++)
        {
            var again = await PullAsync(target, new JsonObject { ["reset"] = true });
            Assert.Equal("upToDate", (string?)again[^1]["step"]);
            Assert.Null((string?)again[^1]["changeset"]);
            Assert.Empty(again[^1]["applied"]!.AsArray());
            Assert.Empty(again[^1]["conflicts"]!.AsArray());
        }
        Assert.Equal(SyncItems.Hash(new SyncItem(Guid.Parse(entry), "", null, Live: false, Deleted: false)),
            await Database.ScalarTextAsync(target, "SELECT hash FROM aronia.sync_entries WHERE source = 'prod' AND entry_id = $1", Guid.Parse(entry)));
        Assert.Equal(0, await target.Services.GetRequiredService<DueWorkPublisher>().RunDueAsync(Ct));
    }

    [Fact]
    public async Task A_push_carries_a_passed_end_time_into_its_changeset_publishes_it_and_takes_the_entry_down_next()
    {
        await using var local = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>());
        var entry = await Entries.CreateAndPublishAsync(local, Entries.Author("Kari"));
        var until = local.Clock.GetUtcNow().AddHours(1);
        (await local.Authoring.PostJson($"entries/{entry}/publish-until", new JsonObject { ["publishUntil"] = until.ToString("O") })).Expect(HttpStatusCode.OK);
        await WaitForFeedAsync(local, items => Shows(items, entry, i => i.PublishUntil is not null));
        var changes = await local.ExecuteAsync(new GetSyncChanges());

        await using var target = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>());
        target.Clock.Advance(TimeSpan.FromHours(2));
        var pushed = await target.ExecuteAsync(new SyncPush { Changes = changes });
        Assert.Equal("pushed", pushed.Step);
        Assert.NotNull(pushed.Changeset);
        // The push step records the carried time without applying it, as pull does.
        Assert.Equal(until, await ChangeUntilAsync(target, pushed.Changeset!.Value.ToString()));
        Assert.Equal(0, await LivePartsAsync(target, entry));
        Assert.Null(await StoredUntilAsync(target, entry));

        // Finishing the push publishes the changeset in development; the worker takes the entry down next.
        var finished = await target.ExecuteAsync(new SyncPush { Changes = changes with { Items = [], Since = changes.Next }, Finish = true });
        Assert.Equal("published", finished.Step);
        Assert.True(await LivePartsAsync(target, entry) > 0);
        Assert.Equal(until, await StoredUntilAsync(target, entry));
        Assert.Equal(1, await target.Services.GetRequiredService<DueWorkPublisher>().RunDueAsync(Ct));
        Assert.Equal(0, await LivePartsAsync(target, entry));
        Assert.Null(await StoredUntilAsync(target, entry));

        // Pushing the same page again after the entry is down settles it as unchanged, with where it is here as the base.
        for (var i = 0; i < 2; i++)
        {
            var again = await target.ExecuteAsync(new SyncPush { Changes = changes, Reset = true });
            Assert.Equal("upToDate", again.Step);
            Assert.Null(again.Changeset);
            Assert.Empty(again.Applied);
            Assert.Empty(again.Conflicts);
        }
        var key = SyncDirections.PushKey(changes.Environment);
        Assert.Equal(SyncItems.Hash(new SyncItem(Guid.Parse(entry), "", null, Live: false, Deleted: false)),
            await Database.ScalarTextAsync(target, "SELECT hash FROM aronia.sync_entries WHERE source = $1 AND entry_id = $2", key, Guid.Parse(entry)));
        Assert.Equal(0, await target.Services.GetRequiredService<DueWorkPublisher>().RunDueAsync(Ct));
    }

    [Fact]
    public async Task An_entry_that_would_not_write_or_publish_here_is_set_aside_and_the_rest_applies()
    {
        await using var source = await SourceAsync();
        var kari = await Entries.CreateAndPublishAsync(source, Entries.Author("Kari"));
        await WaitForFeedAsync(source, items => Shows(items, kari));
        await using var target = await TargetAsync(source);
        Assert.Equal("published", (string?)(await PullAsync(target))[^1]["step"]);

        // The target has an author named Ola of its own; the source makes another (names are unique), a third whose stored
        // values lost their required name, and changes Kari.
        var localOla = await Entries.CreateAndPublishAsync(target, Entries.Author("Ola"));
        var ola = await Entries.CreateAndPublishAsync(source, Entries.Author("Ola"));
        var broken = await Entries.CreateAndPublishAsync(source, Entries.Author("Per"));
        await Database.ExecuteAsync(source, "UPDATE aronia.versions SET data = data - 'name' WHERE entry_id = $1", Guid.Parse(broken));
        (await source.Authoring.PatchJson($"entries/{kari}", new JsonObject { ["set"] = new JsonObject { ["name"] = "Kari Nordmann" } })).Expect(HttpStatusCode.OK);
        (await source.Authoring.PostJson($"entries/{kari}/publish")).Expect(HttpStatusCode.OK);
        await WaitForFeedAsync(source, items => Shows(items, ola) && Shows(items, broken) && Shows(items, kari, i => Name(i) == "Kari Nordmann"), await CursorAsync(target));

        var steps = await PullAsync(target);
        Assert.True((string?)steps[^1]["step"] == "published", string.Join("\n", steps.Select(s => s.ToJsonString())));
        var reported = steps.SelectMany(s => s["conflicts"]!.AsArray()).ToDictionary(c => (string)c!["entry"]!, c => (string)c!["reason"]!);
        // The broken one is left out of the page; the duplicate name is found when the changeset validates, and set aside.
        Assert.Equal("invalid", reported[broken]);
        Assert.Equal("invalid", reported[ola]);
        Assert.Equal(2, reported.Count);
        Assert.Equal("Kari Nordmann", Field((await target.Query.GetJson($"entries/{kari}?site=docs")).Expect(HttpStatusCode.OK).Json, "name"));
        (await target.Query.GetJson($"entries/{localOla}?site=docs")).Expect(HttpStatusCode.OK);
        (await target.Query.GetJson($"entries/{ola}?site=docs")).Problem(HttpStatusCode.NotFound, "not_found", "entry");
        (await target.Query.GetJson($"entries/{broken}?site=docs")).Problem(HttpStatusCode.NotFound, "not_found", "entry");
        // They don't block later pulls.
        Assert.Equal("upToDate", (string?)(await PullAsync(target))[^1]["step"]);
    }

    [Fact]
    public async Task A_push_after_an_earlier_one_was_published_on_the_target_applies_the_change()
    {
        await using var local = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>());
        var kari = await Entries.CreateAndPublishAsync(local, Entries.Author("Kari"));
        var ola = await Entries.CreateAndPublishAsync(local, Entries.Author("Ola"));
        await WaitForFeedAsync(local, items => Shows(items, kari) && Shows(items, ola));
        var changes = await local.ExecuteAsync(new GetSyncChanges());

        await using var staging = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>(),
            configuration: new Dictionary<string, string?> { ["Aronia:Environment"] = "staging", ["Aronia:Sync:PushFrom:0"] = "development", ["Aronia:Authoring:DevelopmentToken"] = null });
        Assert.Equal("pushed", (await staging.ExecuteAsync(new SyncPush { Changes = changes })).Step);
        var waiting = await staging.ExecuteAsync(new SyncPush { Changes = changes with { Items = [], Since = changes.Next }, Finish = true });
        Assert.Equal("awaitingApproval", waiting.Step);
        // A person publishes it there.
        await staging.ExecuteAsync(new Operations.Changesets.PublishChangeset { Changeset = waiting.Changeset!.Value });

        // Kari changes here: the next push applies the change, and reports nothing it brought before as a conflict.
        (await local.Authoring.PatchJson($"entries/{kari}", new JsonObject { ["set"] = new JsonObject { ["name"] = "Kari Nordmann" } })).Expect(HttpStatusCode.OK);
        (await local.Authoring.PostJson($"entries/{kari}/publish")).Expect(HttpStatusCode.OK);
        await WaitForFeedAsync(local, items => Shows(items, kari, i => Name(i) == "Kari Nordmann"), changes.Next);
        var next = await local.ExecuteAsync(new GetSyncChanges { Since = changes.Next });
        var second = await staging.ExecuteAsync(new SyncPush { Changes = next });
        Assert.Equal("pushed", second.Step);
        Assert.Empty(second.Conflicts);
        Assert.Contains(second.Applied, a => a.Entry == Guid.Parse(kari) && a.Outcome == "updated");
        Assert.Equal(2, await Database.ScalarAsync(staging, "SELECT count(*) FROM aronia.sync_entries WHERE NOT conflict AND entry_id = ANY($1)",
            new[] { Guid.Parse(kari), Guid.Parse(ola) }));
        Assert.Equal("awaitingApproval", (await staging.ExecuteAsync(new SyncPush { Changes = next with { Items = [], Since = next.Next }, Finish = true })).Step);
    }

    [Fact]
    public async Task An_edit_on_the_target_after_a_person_published_a_pushed_changeset_is_a_conflict_on_the_next_push()
    {
        await using var local = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>());
        var kari = await Entries.CreateAndPublishAsync(local, Entries.Author("Kari"));
        var ola = await Entries.CreateAndPublishAsync(local, Entries.Author("Ola"));
        await WaitForFeedAsync(local, items => Shows(items, kari) && Shows(items, ola));
        var changes = await local.ExecuteAsync(new GetSyncChanges());

        await using var staging = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>(),
            configuration: new Dictionary<string, string?> { ["Aronia:Environment"] = "staging", ["Aronia:Sync:PushFrom:0"] = "development", ["Aronia:Authoring:DevelopmentToken"] = null });
        await staging.ExecuteAsync(new SyncPush { Changes = changes });
        var waiting = await staging.ExecuteAsync(new SyncPush { Changes = changes with { Items = [], Since = changes.Next }, Finish = true });
        Assert.Equal("awaitingApproval", waiting.Step);
        await staging.ExecuteAsync(new Operations.Changesets.PublishChangeset { Changeset = waiting.Changeset!.Value });
        // An editor on staging renames Kari and publishes, after the sync's publish.
        await staging.ExecuteAsync(new Operations.Entries.UpdateEntry { Entry = Guid.Parse(kari), Set = new JsonObject { ["name"] = "Kari (staging)" } });
        await staging.PublishAsync(Guid.Parse(kari));

        // Both change here: Ola's change applies; Kari's is a conflict, and staging's edit stays.
        foreach (var (id, name) in new[] { (kari, "Kari Nordmann"), (ola, "Ola Nordmann") })
        {
            (await local.Authoring.PatchJson($"entries/{id}", new JsonObject { ["set"] = new JsonObject { ["name"] = name } })).Expect(HttpStatusCode.OK);
            (await local.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        }
        await WaitForFeedAsync(local, items => Shows(items, kari, i => Name(i) == "Kari Nordmann") && Shows(items, ola, i => Name(i) == "Ola Nordmann"), changes.Next);
        var next = await local.ExecuteAsync(new GetSyncChanges { Since = changes.Next });
        var second = await staging.ExecuteAsync(new SyncPush { Changes = next });
        Assert.Equal([Guid.Parse(kari)], second.Conflicts.Select(c => c.Entry));
        Assert.Equal("changedHere", second.Conflicts.Single().Reason);
        Assert.Contains(second.Applied, a => a.Entry == Guid.Parse(ola) && a.Outcome == "updated");
        Assert.DoesNotContain(second.Applied, a => a.Entry == Guid.Parse(kari));
        Assert.Equal("Kari (staging)", await Database.ScalarTextAsync(staging,
            "SELECT v.data->>'name' FROM aronia.parts p JOIN aronia.versions v ON v.id = p.published_version_id WHERE p.entry_id = $1 AND p.locale = ''", Guid.Parse(kari)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_pushed_changeset_published_without_waiting_for_review_keeps_only_recorded_bases(bool withPendingRecords)
    {
        // A person publishes the sync changeset before it goes to review: what sync wrote is recorded as each page
        // is written, so only a real edit conflicts. Without any pending record (an old changeset), sync wrote
        // nothing that it can vouch for, so both entries conflict instead of silently taking the target's state.
        await using var local = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>());
        var kari = await Entries.CreateAndPublishAsync(local, Entries.Author("Kari"));
        var ola = await Entries.CreateAndPublishAsync(local, Entries.Author("Ola"));
        await WaitForFeedAsync(local, items => Shows(items, kari) && Shows(items, ola));
        var changes = await local.ExecuteAsync(new GetSyncChanges());

        await using var staging = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>(),
            configuration: new Dictionary<string, string?> { ["Aronia:Environment"] = "staging", ["Aronia:Sync:PushFrom:0"] = "development", ["Aronia:Authoring:DevelopmentToken"] = null });
        var pushed = await staging.ExecuteAsync(new SyncPush { Changes = changes });
        Guid changeset;
        if (withPendingRecords)
        {
            changeset = pushed.Changeset!.Value;
        }
        else
        {
            changeset = (await staging.ExecuteAsync(new SyncPush { Changes = changes with { Items = [], Since = changes.Next }, Finish = true })).Changeset!.Value;
            await Database.ExecuteAsync(staging, "DELETE FROM aronia.sync_pending_bases");
        }
        await staging.ExecuteAsync(new Operations.Changesets.PublishChangeset { Changeset = changeset });
        // An editor on staging renames Kari and publishes, after the sync's publish.
        await staging.ExecuteAsync(new Operations.Entries.UpdateEntry { Entry = Guid.Parse(kari), Set = new JsonObject { ["name"] = "Kari (staging)" } });
        await staging.PublishAsync(Guid.Parse(kari));

        foreach (var (id, name) in new[] { (kari, "Kari Nordmann"), (ola, "Ola Nordmann") })
        {
            (await local.Authoring.PatchJson($"entries/{id}", new JsonObject { ["set"] = new JsonObject { ["name"] = name } })).Expect(HttpStatusCode.OK);
            (await local.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        }
        await WaitForFeedAsync(local, items => Shows(items, kari, i => Name(i) == "Kari Nordmann") && Shows(items, ola, i => Name(i) == "Ola Nordmann"), changes.Next);
        var next = await local.ExecuteAsync(new GetSyncChanges { Since = changes.Next });
        var second = await staging.ExecuteAsync(new SyncPush { Changes = next });
        Assert.Contains(Guid.Parse(kari), second.Conflicts.Select(c => c.Entry));
        if (withPendingRecords)
        {
            Assert.Equal([Guid.Parse(kari)], second.Conflicts.Select(c => c.Entry));
            Assert.Contains(second.Applied, a => a.Entry == Guid.Parse(ola) && a.Outcome == "updated");
        }
        else
        {
            Assert.Equal(2, second.Conflicts.Count);
            Assert.Contains(Guid.Parse(ola), second.Conflicts.Select(c => c.Entry));
            Assert.DoesNotContain(second.Applied, a => a.Entry == Guid.Parse(ola));
            Assert.Equal("Ola", await Database.ScalarTextAsync(staging,
                "SELECT v.data->>'name' FROM aronia.parts p JOIN aronia.versions v ON v.id = p.published_version_id WHERE p.entry_id = $1 AND p.locale = ''", Guid.Parse(ola)));
        }
        Assert.Equal("Kari (staging)", await Database.ScalarTextAsync(staging,
            "SELECT v.data->>'name' FROM aronia.parts p JOIN aronia.versions v ON v.id = p.published_version_id WHERE p.entry_id = $1 AND p.locale = ''", Guid.Parse(kari)));
    }

    [Fact]
    public async Task Hashes_recorded_for_review_go_when_the_changeset_is_abandoned_or_published()
    {
        await using var local = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>());
        var kari = await Entries.CreateAndPublishAsync(local, Entries.Author("Kari"));
        await WaitForFeedAsync(local, items => Shows(items, kari));
        var changes = await local.ExecuteAsync(new GetSyncChanges());
        await using var staging = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>(),
            configuration: new Dictionary<string, string?> { ["Aronia:Environment"] = "staging", ["Aronia:Sync:PushFrom:0"] = "development", ["Aronia:Authoring:DevelopmentToken"] = null });
        await staging.ExecuteAsync(new SyncPush { Changes = changes });
        var waiting = await staging.ExecuteAsync(new SyncPush { Changes = changes with { Items = [], Since = changes.Next }, Finish = true });
        Assert.Equal(1, await Database.ScalarAsync(staging, "SELECT count(*) FROM aronia.sync_pending_bases"));

        // Abandoned in review: the next step settles it, and its hashes go (a finish, then a page).
        await staging.ExecuteConfirmedAsync(new Operations.Changesets.AbandonChangeset { Changeset = waiting.Changeset!.Value });
        Assert.Equal("abandoned", (await staging.ExecuteAsync(new SyncPush { Changes = changes with { Items = [], Since = changes.Next }, Finish = true })).Step);
        Assert.Equal(0, await Database.ScalarAsync(staging, "SELECT count(*) FROM aronia.sync_pending_bases"));

        // Again, abandoned, and settled by the next page instead of a finish.
        await staging.ExecuteAsync(new SyncPush { Changes = changes with { Since = changes.Next }, Reset = true });
        waiting = await staging.ExecuteAsync(new SyncPush { Changes = changes with { Items = [], Since = changes.Next }, Finish = true });
        Assert.Equal("awaitingApproval", waiting.Step);
        Assert.Equal(1, await Database.ScalarAsync(staging, "SELECT count(*) FROM aronia.sync_pending_bases"));
        await staging.ExecuteConfirmedAsync(new Operations.Changesets.AbandonChangeset { Changeset = waiting.Changeset!.Value });
        await staging.ExecuteAsync(new SyncPush { Changes = changes with { Items = [], Since = changes.Next } });
        Assert.Equal(0, await Database.ScalarAsync(staging, "SELECT count(*) FROM aronia.sync_pending_bases"));
    }

    [Fact]
    public async Task An_edit_on_the_target_after_a_person_published_a_pulled_changeset_is_a_conflict_on_the_next_pull()
    {
        await using var source = await SourceAsync();
        var kari = await Entries.CreateAndPublishAsync(source, Entries.Author("Kari"));
        var ola = await Entries.CreateAndPublishAsync(source, Entries.Author("Ola"));
        await WaitForFeedAsync(source, items => Shows(items, kari) && Shows(items, ola));
        await using var target = await TargetAsync(source, new() { ["Aronia:Approvals:Required"] = "true" });

        // The pull waits for an approval; a person approves and publishes it.
        var first = await PullAsync(target);
        Assert.Equal("awaitingApproval", (string?)first[^1]["step"]);
        await ApproveAndPublishAsync(target, Guid.Parse((string)first[^1]["changeset"]!));
        // An editor on the target renames Kari (in a changeset, approved and published: approvals are required here).
        var edit = await target.ExecuteAsync(new Operations.Changesets.CreateChangeset { Title = "Kari's name" });
        await target.ExecuteAsync(new Operations.Entries.UpdateEntry { Entry = Guid.Parse(kari), Changeset = edit.Id, Set = new JsonObject { ["name"] = "Kari (local)" } });
        await target.ExecuteAsync(new Operations.Changesets.RequestChangesetReview { Changeset = edit.Id });
        await ApproveAndPublishAsync(target, edit.Id);

        foreach (var (id, name) in new[] { (kari, "Kari Nordmann"), (ola, "Ola Nordmann") })
        {
            (await source.Authoring.PatchJson($"entries/{id}", new JsonObject { ["set"] = new JsonObject { ["name"] = name } })).Expect(HttpStatusCode.OK);
            (await source.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        }
        await WaitForFeedAsync(source, items => Shows(items, kari, i => Name(i) == "Kari Nordmann") && Shows(items, ola, i => Name(i) == "Ola Nordmann"), await CursorAsync(target));
        // The first step settles the published changeset; the next reads the page.
        Assert.Equal("published", (string?)(await PullAsync(target))[^1]["step"]);
        var second = await PullAsync(target);
        Assert.True(Conflicts(second).SequenceEqual([kari]), string.Join("\n", second.Select(s => s.ToJsonString())));
        Assert.Equal("awaitingApproval", (string?)second[^1]["step"]);
        Assert.Equal("Kari (local)", Field((await target.Query.GetJson($"entries/{kari}?site=docs")).Expect(HttpStatusCode.OK).Json, "name"));
        var waiting = Guid.Parse((string)second[^1]["changeset"]!);
        Assert.Equal(1, await Database.ScalarAsync(target, "SELECT count(DISTINCT entry_id) FROM aronia.drafts WHERE changeset_id = $1", waiting));
        Assert.Equal("Ola Nordmann", await Database.ScalarTextAsync(target, "SELECT data->>'name' FROM aronia.drafts WHERE changeset_id = $1 AND entry_id = $2", waiting, Guid.Parse(ola)));
    }

    [Fact]
    public async Task A_push_after_a_pull_from_the_same_environment_writes_its_change_without_a_conflict()
    {
        await using var source = await SourceAsync();
        var author = await Entries.CreateAndPublishAsync(source, Entries.Author("Kari", "Writes about bikes."));
        await WaitForFeedAsync(source, items => Shows(items, author));
        await using var target = await TargetAsync(source);
        var pulled = await PullAsync(target);
        Assert.Equal("published", (string?)pulled[^1]["step"]);
        Assert.Equal("Writes about bikes.", Field((await target.Query.GetJson($"entries/{author}?site=docs&locale=en")).Expect(HttpStatusCode.OK).Json, "bio"));

        // The source changes the author; the target still has what the pull wrote of it.
        await SetBioAsync(source, author, "Writes about bicycles.");
        await WaitForFeedAsync(source, items => Shows(items, author, i => (string?)i.Variants?["en"]["bio"] == "Writes about bicycles."));
        var changes = await source.ExecuteAsync(new GetSyncChanges { Limit = 500 });
        Assert.False(changes.More);
        var pushed = await PushPageAsync(target, changes);
        Assert.Empty(pushed.SelectMany(r => r.Conflicts));
        Assert.Equal("published", pushed[^1].Step);
        Assert.Equal("Writes about bicycles.", Field((await target.Query.GetJson($"entries/{author}?site=docs&locale=en")).Expect(HttpStatusCode.OK).Json, "bio"));
    }

    [Fact]
    public async Task A_pull_after_a_push_from_the_same_environment_writes_its_change_without_a_conflict()
    {
        await using var source = await SourceAsync();
        var author = await Entries.CreateAndPublishAsync(source, Entries.Author("Kari", "Writes about bikes."));
        await WaitForFeedAsync(source, items => Shows(items, author));
        await using var target = await TargetAsync(source);
        var changes = await source.ExecuteAsync(new GetSyncChanges { Limit = 500 });
        Assert.False(changes.More);
        var pushed = await PushPageAsync(target, changes);
        Assert.Equal("published", pushed[^1].Step);

        // The source changes the author; the target still has what the push wrote of it.
        await SetBioAsync(source, author, "Writes about bicycles.");
        await WaitForFeedAsync(source, items => Shows(items, author, i => (string?)i.Variants?["en"]["bio"] == "Writes about bicycles."));
        var pulled = await PullAsync(target);
        Assert.Empty(Conflicts(pulled));
        Assert.Equal("published", (string?)pulled[^1]["step"]);
        Assert.Equal("Writes about bicycles.", Field((await target.Query.GetJson($"entries/{author}?site=docs&locale=en")).Expect(HttpStatusCode.OK).Json, "bio"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_edit_made_in_the_target_is_a_changed_here_conflict_after_a_sync_from_the_same_environment(bool push)
    {
        await using var source = await SourceAsync();
        var author = await Entries.CreateAndPublishAsync(source, Entries.Author("Kari", "Source bio."));
        await WaitForFeedAsync(source, items => Shows(items, author));
        await using var target = await TargetAsync(source);
        var first = await source.ExecuteAsync(new GetSyncChanges { Limit = 500 });
        if (push)
        {
            Assert.Equal("published", (await PushPageAsync(target, first))[^1].Step);
        }
        else
        {
            Assert.Equal("published", (string?)(await PullAsync(target))[^1]["step"]);
        }

        // A real edit in the target.
        target.Clock.Advance(TimeSpan.FromMinutes(1));
        await SetBioAsync(target, author, "Edited here.");
        Assert.Equal("Edited here.", Field((await target.Query.GetJson($"entries/{author}?site=docs&locale=en")).Expect(HttpStatusCode.OK).Json, "bio"));

        // The source changes the same entry and publishes.
        await SetBioAsync(source, author, "Source bio two.");
        await WaitForFeedAsync(source, items => Shows(items, author, i => (string?)i.Variants?["en"]["bio"] == "Source bio two."));

        // Without --theirs: reported and left as the target has it.
        if (push)
        {
            var page = await source.ExecuteAsync(new GetSyncChanges { Since = first.Next, Limit = 500 });
            var conflict = await target.ExecuteAsync(new SyncPush { Changes = page });
            Assert.Equal([Guid.Parse(author)], conflict.Conflicts.Select(c => c.Entry));
            Assert.Equal("changedHere", conflict.Conflicts.Single().Reason);
            Assert.Equal("Edited here.", Field((await target.Query.GetJson($"entries/{author}?site=docs&locale=en")).Expect(HttpStatusCode.OK).Json, "bio"));

            // With --theirs the incoming state is written.
            var results = new List<SyncResult> { await target.ExecuteAsync(new SyncPush { Changes = page, Reset = true, Theirs = true }) };
            while (results[^1].More)
            {
                results.Add(await target.ExecuteAsync(new SyncPush { Changes = page with { Items = [], Since = page.Next }, Finish = true }));
            }
            Assert.Empty(results.SelectMany(r => r.Conflicts));
            Assert.Equal("Source bio two.", Field((await target.Query.GetJson($"entries/{author}?site=docs&locale=en")).Expect(HttpStatusCode.OK).Json, "bio"));
        }
        else
        {
            var conflict = await PullAsync(target);
            Assert.Equal([author], Conflicts(conflict));
            Assert.Equal("changedHere", (string?)conflict.SelectMany(s => s["conflicts"]!.AsArray()).Single()!["reason"]);
            Assert.Equal("Edited here.", Field((await target.Query.GetJson($"entries/{author}?site=docs&locale=en")).Expect(HttpStatusCode.OK).Json, "bio"));

            // With --theirs the earlier pull's conflicts are read again and the incoming state is written.
            var theirs = await PullAsync(target, new JsonObject { ["theirs"] = true });
            Assert.Empty(Conflicts(theirs));
            Assert.Equal("Source bio two.", Field((await target.Query.GetJson($"entries/{author}?site=docs&locale=en")).Expect(HttpStatusCode.OK).Json, "bio"));
        }
    }

    [Fact]
    public async Task A_pull_reset_keeps_the_push_rows_cursor_and_system_reset_clears_the_shared_bases()
    {
        await using var source = await SourceAsync();
        var author = await Entries.CreateAndPublishAsync(source, Entries.Author("Kari", "Writes about bikes."));
        await WaitForFeedAsync(source, items => Shows(items, author));
        await using var target = await TargetAsync(source);

        // A pull first, then a push from the same environment: both rows exist and share the base.
        Assert.Equal("published", (string?)(await PullAsync(target))[^1]["step"]);
        var first = await source.ExecuteAsync(new GetSyncChanges { Limit = 500 });
        Assert.Equal("upToDate", (await PushPageAsync(target, first))[^1].Step);
        var rows = (await target.Authoring.GetJson("sync/sources")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.Equal(2, rows.Count);
        var pullRow = rows.Single(r => (string?)r!["name"] == "prod")!;
        var pushRow = rows.Single(r => ((string?)r!["name"])!.StartsWith("push:", StringComparison.Ordinal))!;
        var pullCursor = (string?)pullRow["cursor"];
        var pushCursor = (string?)pushRow["cursor"];
        Assert.NotNull(pullCursor);
        Assert.NotNull(pushCursor);
        Assert.Equal(2, await Database.ScalarAsync(target, "SELECT count(*) FROM aronia.sync_entries WHERE entry_id = $1 AND hash <> ''", Guid.Parse(author)));

        // Pull --reset reads from the start again and records the new base on both rows, without moving the push cursor.
        await SetBioAsync(source, author, "Writes about bicycles.");
        await WaitForFeedAsync(source, items => Shows(items, author, i => (string?)i.Variants?["en"]["bio"] == "Writes about bicycles."));
        var reset = await PullAsync(target, new JsonObject { ["reset"] = true });
        Assert.Empty(Conflicts(reset));
        Assert.Equal("published", (string?)reset[^1]["step"]);
        Assert.Equal("Writes about bicycles.", Field((await target.Query.GetJson($"entries/{author}?site=docs&locale=en")).Expect(HttpStatusCode.OK).Json, "bio"));
        rows = (await target.Authoring.GetJson("sync/sources")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.NotEqual(pullCursor, (string?)rows.Single(r => (string?)r!["name"] == "prod")!["cursor"]);
        Assert.Equal(pushCursor, (string?)rows.Single(r => ((string?)r!["name"])!.StartsWith("push:", StringComparison.Ordinal))!["cursor"]);
        Assert.Equal(2, await Database.ScalarAsync(target, "SELECT count(*) FROM aronia.sync_entries WHERE entry_id = $1 AND hash <> ''", Guid.Parse(author)));

        // The system reset forgets both rows and their shared bases; the next pull is a first one again.
        (await target.Authoring.PostJson("system/reset", null)).Expect(HttpStatusCode.OK);
        foreach (var table in new[] { "sync_sources", "sync_entries", "sync_pending_bases" })
        {
            Assert.Equal(0, await Database.ScalarAsync(target, $"SELECT count(*) FROM aronia.{table}"));
        }
        var fresh = await PullAsync(target);
        Assert.Empty(Conflicts(fresh));
        Assert.Equal("published", (string?)fresh[^1]["step"]);
        Assert.Equal("Writes about bicycles.", Field((await target.Query.GetJson($"entries/{author}?site=docs&locale=en")).Expect(HttpStatusCode.OK).Json, "bio"));
    }

    [Fact]
    public async Task A_sync_in_one_direction_keeps_the_other_directions_pending_changeset_and_pending_bases()
    {
        await using var source = await SourceAsync();
        var author = await Entries.CreateAndPublishAsync(source, Entries.Author("Kari", "Bio."));
        await WaitForFeedAsync(source, items => Shows(items, author));
        await using var target = await TargetAsync(source, new() { ["Aronia:Approvals:Required"] = "true" });

        // A pull opens a pending changeset waiting for approval, with a pending base for its row.
        var pulled = await PullAsync(target);
        Assert.Equal("awaitingApproval", (string?)pulled[^1]["step"]);
        var pullChangeset = (string)pulled[^1]["changeset"]!;
        Assert.Equal(1, await Database.ScalarAsync(target, "SELECT count(*) FROM aronia.sync_pending_bases WHERE source = 'prod'"));

        // A push from the same environment leaves the pull's pending changeset and pending bases alone.
        var changes = await source.ExecuteAsync(new GetSyncChanges { Limit = 500 });
        var pushed = await target.ExecuteAsync(new SyncPush { Changes = changes });
        Assert.Equal([Guid.Parse(author)], pushed.Conflicts.Select(c => c.Entry));
        Assert.Equal("changedHere", pushed.Conflicts.Single().Reason);
        var rows = (await target.Authoring.GetJson("sync/sources")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.Equal(pullChangeset, (string?)rows.Single(r => (string?)r!["name"] == "prod")!["pendingChangeset"]);
        Assert.Null((string?)rows.Single(r => ((string?)r!["name"])!.StartsWith("push:", StringComparison.Ordinal))!["pendingChangeset"]);
        Assert.Equal(1, await Database.ScalarAsync(target, "SELECT count(*) FROM aronia.sync_pending_bases"));
        Assert.Equal(1, await Database.ScalarAsync(target, "SELECT count(*) FROM aronia.sync_pending_bases WHERE source = 'prod'"));
    }

    [Fact]
    public async Task An_older_settlement_does_not_overwrite_a_newer_base_from_the_other_direction()
    {
        await using var source = await SourceAsync();
        var author = await Entries.CreateAndPublishAsync(source, Entries.Author("Kari", "Bio one."));
        await WaitForFeedAsync(source, items => Shows(items, author));
        await using var target = await TargetAsync(source, new() { ["Aronia:Approvals:Required"] = "true" });

        // An initial pull, approved and published by a person, then settled.
        var initial = await PullAsync(target);
        Assert.Equal("awaitingApproval", (string?)initial[^1]["step"]);
        await ApproveAndPublishAsync(target, Guid.Parse((string)initial[^1]["changeset"]!));
        Assert.Equal("published", (string?)(await PullAsync(target))[^1]["step"]);
        Assert.Equal("Bio one.", Field((await target.Query.GetJson($"entries/{author}?site=docs&locale=en")).Expect(HttpStatusCode.OK).Json, "bio"));

        // The source changes the author; the pull opens a changeset waiting for approval.
        await SetBioAsync(source, author, "Bio two.");
        await WaitForFeedAsync(source, items => Shows(items, author, i => (string?)i.Variants?["en"]["bio"] == "Bio two."));
        var waiting = await PullAsync(target);
        Assert.Equal("awaitingApproval", (string?)waiting[^1]["step"]);
        var pullChangeset = Guid.Parse((string)waiting[^1]["changeset"]!);

        // A person publishes the pull changeset, but sync hasn't settled it yet.
        await ApproveAndPublishAsync(target, pullChangeset);
        Assert.Equal("Bio two.", Field((await target.Query.GetJson($"entries/{author}?site=docs&locale=en")).Expect(HttpStatusCode.OK).Json, "bio"));

        // Later, a push from the same source takes a newer state with --theirs and records a newer base.
        target.Clock.Advance(TimeSpan.FromHours(1));
        await SetBioAsync(source, author, "Bio three.");
        await WaitForFeedAsync(source, items => Shows(items, author, i => (string?)i.Variants?["en"]["bio"] == "Bio three."));
        var pushPage = await source.ExecuteAsync(new GetSyncChanges { Limit = 500 });
        Assert.False(pushPage.More);
        var pushed = await target.ExecuteAsync(new SyncPush { Changes = pushPage, Theirs = true });
        Assert.Empty(pushed.Conflicts);
        Assert.True(pushed.More);
        var finished = await target.ExecuteAsync(new SyncPush { Changes = pushPage with { Items = [], Since = pushPage.Next }, Finish = true });
        Assert.Equal("awaitingApproval", finished.Step);
        await ApproveAndPublishAsync(target, finished.Changeset!.Value);
        Assert.Equal("published", (await target.ExecuteAsync(new SyncPush { Changes = pushPage with { Items = [], Since = pushPage.Next }, Finish = true })).Step);
        Assert.Equal("Bio three.", Field((await target.Query.GetJson($"entries/{author}?site=docs&locale=en")).Expect(HttpStatusCode.OK).Json, "bio"));

        var pushBase = await Database.ScalarTextAsync(target, "SELECT hash FROM aronia.sync_entries WHERE source = 'prod' AND entry_id = $1", Guid.Parse(author));
        var pushSyncedAt = await Database.ScalarTextAsync(target, "SELECT CAST(synced_at AS text) FROM aronia.sync_entries WHERE source = 'prod' AND entry_id = $1", Guid.Parse(author));
        Assert.NotNull(pushBase);
        Assert.NotNull(pushSyncedAt);
        Assert.Equal(2, await Database.ScalarAsync(target, "SELECT count(*) FROM aronia.sync_entries WHERE entry_id = $1 AND hash = $2 AND CAST(synced_at AS text) = $3",
            Guid.Parse(author), pushBase, pushSyncedAt));
        var pendingBase = await Database.ScalarTextAsync(target,
            "SELECT hash FROM aronia.sync_pending_bases WHERE source = 'prod' AND changeset_id = $1 AND entry_id = $2", pullChangeset, Guid.Parse(author));
        Assert.NotNull(pendingBase);
        Assert.NotEqual(pushBase, pendingBase);

        // Settling the earlier pull changeset must not overwrite the newer push base.
        var settled = await PullAsync(target);
        Assert.Equal("published", (string?)settled[^1]["step"]);
        Assert.Equal(2, await Database.ScalarAsync(target, "SELECT count(*) FROM aronia.sync_entries WHERE entry_id = $1 AND hash = $2 AND CAST(synced_at AS text) = $3",
            Guid.Parse(author), pushBase, pushSyncedAt));

        // A later source change applies against that newer base with no false changedHere conflict.
        await SetBioAsync(source, author, "Bio four.");
        await WaitForFeedAsync(source, items => Shows(items, author, i => (string?)i.Variants?["en"]["bio"] == "Bio four."));
        var next = await PullAsync(target);
        Assert.Empty(Conflicts(next));
        Assert.Equal("awaitingApproval", (string?)next[^1]["step"]);
        await ApproveAndPublishAsync(target, Guid.Parse((string)next[^1]["changeset"]!));
        Assert.Equal("Bio four.", Field((await target.Query.GetJson($"entries/{author}?site=docs&locale=en")).Expect(HttpStatusCode.OK).Json, "bio"));
    }

    [Fact]
    public async Task An_older_settlement_does_not_shadow_a_newer_base_in_the_same_apply_call()
    {
        await using var source = await SourceAsync();
        var author = await Entries.CreateAndPublishAsync(source, Entries.Author("Kari", "Bio one."));
        await WaitForFeedAsync(source, items => Shows(items, author));
        await using var target = await TargetAsync(source, new() { ["Aronia:Approvals:Required"] = "true" });

        // A push changeset is published by a person but left unsettled on the push row.
        var firstPage = await source.ExecuteAsync(new GetSyncChanges { Limit = 500 });
        Assert.False(firstPage.More);
        var pushed = await target.ExecuteAsync(new SyncPush { Changes = firstPage });
        Assert.Empty(pushed.Conflicts);
        var finished = await target.ExecuteAsync(new SyncPush { Changes = firstPage with { Items = [], Since = firstPage.Next }, Finish = true });
        Assert.Equal("awaitingApproval", finished.Step);
        await ApproveAndPublishAsync(target, finished.Changeset!.Value);
        Assert.Equal("Bio one.", Field((await target.Query.GetJson($"entries/{author}?site=docs&locale=en")).Expect(HttpStatusCode.OK).Json, "bio"));

        // An hour later, a pull with theirs applies a newer state and settles it, writing the newer base to both rows.
        target.Clock.Advance(TimeSpan.FromHours(1));
        await SetBioAsync(source, author, "Bio two.");
        await WaitForFeedAsync(source, items => Shows(items, author, i => (string?)i.Variants?["en"]["bio"] == "Bio two."));
        var pulled = await PullAsync(target, new JsonObject { ["theirs"] = true });
        Assert.Empty(Conflicts(pulled));
        Assert.Equal("awaitingApproval", (string?)pulled[^1]["step"]);
        await ApproveAndPublishAsync(target, Guid.Parse((string)pulled[^1]["changeset"]!));
        Assert.Equal("published", (string?)(await PullAsync(target))[^1]["step"]);
        Assert.Equal("Bio two.", Field((await target.Query.GetJson($"entries/{author}?site=docs&locale=en")).Expect(HttpStatusCode.OK).Json, "bio"));
        var newerBase = await Database.ScalarTextAsync(target, "SELECT hash FROM aronia.sync_entries WHERE source = 'prod' AND entry_id = $1", Guid.Parse(author));
        Assert.NotNull(newerBase);
        Assert.Equal(2, await Database.ScalarAsync(target, "SELECT count(*) FROM aronia.sync_entries WHERE entry_id = $1 AND hash = $2", Guid.Parse(author), newerBase));

        // The next push settles the old push changeset (an older base) and applies a newer state without a false conflict.
        await SetBioAsync(source, author, "Bio three.");
        await WaitForFeedAsync(source, items => Shows(items, author, i => (string?)i.Variants?["en"]["bio"] == "Bio three."));
        var nextPage = await source.ExecuteAsync(new GetSyncChanges { Since = firstPage.Next, Limit = 500 });
        Assert.False(nextPage.More);
        var second = await target.ExecuteAsync(new SyncPush { Changes = nextPage });
        Assert.Empty(second.Conflicts);
        Assert.Contains(second.Applied, a => a.Entry == Guid.Parse(author) && a.Outcome == "updated");
        var secondFinish = await target.ExecuteAsync(new SyncPush { Changes = nextPage with { Items = [], Since = nextPage.Next }, Finish = true });
        Assert.Equal("awaitingApproval", secondFinish.Step);
        await ApproveAndPublishAsync(target, secondFinish.Changeset!.Value);
        Assert.Equal("Bio three.", Field((await target.Query.GetJson($"entries/{author}?site=docs&locale=en")).Expect(HttpStatusCode.OK).Json, "bio"));
        Assert.Equal(newerBase, await Database.ScalarTextAsync(target, "SELECT hash FROM aronia.sync_entries WHERE source = 'prod' AND entry_id = $1", Guid.Parse(author)));
    }

    /// <summary>The local developer approves the changeset in a session that stepped up just now (what the approval page does), and publishes it.</summary>
    private static async Task ApproveAndPublishAsync(AroniaTestHost host, Guid changeset)
    {
        var now = host.Clock.GetUtcNow();
        var session = Guid.CreateVersion7(now);
        await Database.ExecuteAsync(host, "INSERT INTO aronia.users (id, name, created_at) VALUES ('local-developer', 'Local developer', $1) ON CONFLICT DO NOTHING", now);
        await Database.ExecuteAsync(host, """
            INSERT INTO aronia.user_sessions (id, user_id, secret_hash, method, authenticated_at, created_at, expires_at, stepped_up_at, step_up_method)
            VALUES ($1, 'local-developer', $2, 'passkey', $3, $3, $4, $3, 'passkey')
            """, session, System.Security.Cryptography.RandomNumberGenerator.GetBytes(32), now, now.AddHours(1));
        var hash = (await host.ExecuteAsync(new Operations.Changesets.GetChangeset { Changeset = changeset })).ContentHash!;
        await host.Executor.ExecuteAsync(new Operations.Changesets.ApproveChangeset { Changeset = changeset, ContentHash = hash },
            new ExecutionOptions(Actor.LocalDeveloper("aronia-admin") with { SessionId = session }), Ct);
        await host.ExecuteAsync(new Operations.Changesets.PublishChangeset { Changeset = changeset });
    }

    [Fact]
    public async Task Outside_development_the_feed_is_always_scrubbed_and_unscrubbed_needs_the_setting_off_and_the_permission()
    {
        var staging = new Dictionary<string, string?>
        {
            ["Aronia:Environment"] = "staging", ["Aronia:Sync:PushFrom:0"] = "development", ["Aronia:Authoring:DevelopmentToken"] = null,
            ["Aronia:Access:Roles:sync-source:0"] = "content.read", ["Aronia:Access:Roles:sync-source:1"] = "sync.readPersonalData",
            ["Aronia:Access:Grants:ops@example.com:Roles:0"] = "sync-source", ["Aronia:Access:Grants:kari@example.com:Roles:0"] = "admin",
        };
        async Task<string?> EmailAsync(AroniaTestHost host, string author, Actor actor) =>
            (string?)(await host.Executor.ExecuteAsync(new GetSyncChanges { Entries = author }, new ExecutionOptions(actor), Ct)).Items.Single().Invariant?["email"];

        // RequireScrub unset outside development: scrubbed, even for an admin who didn't ask.
        await using (var required = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>(), configuration: staging))
        {
            var kari = await required.ExecuteAsync(new Operations.Entries.CreateEntry { Type = "author", Fields = new JsonObject { ["name"] = "Kari", ["email"] = "kari@example.com" } });
            await required.PublishAsync(kari.Entry.Id);
            var page = await required.ExecuteAsync(new GetSyncChanges { Entries = kari.Entry.Id.ToString() });
            Assert.True(page.Scrubbed);
            Assert.Null(page.Items.Single().Invariant?["email"]);
            var access = required.Services.GetRequiredService<Operations.Access.AccessOptions>();
            Assert.Null(await EmailAsync(required, kari.Entry.Id.ToString(), Actor.ForUser("ops@example.com", access, ["content:read"])));
        }

        // Off: only a reader with sync.readPersonalData gets the values; * (admin) doesn't stand for it.
        await using var allowed = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>(),
            configuration: new Dictionary<string, string?>(staging) { ["Aronia:Sync:RequireScrub"] = "false" });
        var ola = await allowed.ExecuteAsync(new Operations.Entries.CreateEntry { Type = "author", Fields = new JsonObject { ["name"] = "Ola", ["email"] = "ola@example.com" } });
        await allowed.PublishAsync(ola.Entry.Id);
        var options = allowed.Services.GetRequiredService<Operations.Access.AccessOptions>();
        Assert.Equal("ola@example.com", await EmailAsync(allowed, ola.Entry.Id.ToString(), Actor.ForUser("ops@example.com", options, ["content:read"])));
        Assert.Null(await EmailAsync(allowed, ola.Entry.Id.ToString(), Actor.ForUser("kari@example.com", options, ["admin"])));

        // A scrubbed page isn't pushed over real values: the target has Ola with her email (an unscrubbed push brought it).
        var scrubbed = await allowed.Executor.ExecuteAsync(new GetSyncChanges { Entries = ola.Entry.Id.ToString() }, new ExecutionOptions(Actor.ForUser("kari@example.com", options, ["admin"])), Ct);
        Assert.True(scrubbed.Scrubbed);
        var full = await allowed.Executor.ExecuteAsync(new GetSyncChanges { Entries = ola.Entry.Id.ToString() }, new ExecutionOptions(Actor.ForUser("ops@example.com", options, ["content:read"])), Ct);
        Assert.False(full.Scrubbed);
        await using var target = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>());
        var hash = target.Services.GetRequiredService<Schema.SchemaRegistry>().Schema.Hash;
        await target.ExecuteAsync(new SyncPush { Changes = full with { Schema = hash } });
        Assert.Equal("published", (await target.ExecuteAsync(new SyncPush { Changes = full with { Schema = hash, Items = [], Since = full.Next }, Finish = true })).Step);
        var refused = await Assert.ThrowsAsync<ProblemException>(() => target.ExecuteAsync(new SyncPush { Changes = scrubbed with { Schema = hash, Since = full.Next } }));
        Assert.Equal("environmentPolicy", refused.Problem.Reason);
        Assert.Contains(ola.Entry.Id.ToString(), refused.Problem.Detail, StringComparison.Ordinal);

        // Where the target has nothing of it (or nothing personal), a scrubbed page is pushed: it replaces no real value.
        await using var fresh = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>());
        Assert.Equal("pushed", (await fresh.ExecuteAsync(new SyncPush { Changes = scrubbed with { Schema = hash } })).Step);
    }

    [Fact]
    public async Task A_slug_with_an_underscore_and_repeated_hyphens_syncs()
    {
        await using var source = await SourceAsync();
        var root = await Entries.CreateAndPublishAsync(source, Entries.LandingPage("home", site: "main"));
        var page = await Entries.CreateAndPublishAsync(source, Entries.LandingPage("reports_2023--q4", "Reports", site: "main", parent: root));
        await WaitForFeedAsync(source, items => Shows(items, root) && Shows(items, page));
        await using var target = await TargetAsync(source);
        var steps = await PullAsync(target);
        Assert.Equal("published", (string?)steps[^1]["step"]);
        var resolved = (await target.Query.GetJson($"sites/main/resolve?path={Uri.EscapeDataString("/reports_2023--q4")}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(page, (string?)resolved["entry"]!["id"]);
        Assert.Equal("Reports", (string?)resolved["entry"]!["fields"]!["heading"]);
    }

    [Fact]
    public async Task Rule_16_sync_writes_each_language_as_the_source_has_it_without_carrying()
    {
        await using var source = await SourceAsync();
        JsonObject Input(string key, string label) => new()
        {
            ["key"] = key,
            ["type"] = "formInput",
            ["fields"] = new JsonObject { ["label"] = label, ["name"] = "inv-" + key },
        };
        var created = (await source.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "form", ["locale"] = "en", ["target"] = "shared",
            ["fields"] = new JsonObject { ["title"] = "Form", ["inputs"] = new JsonArray(Input("a", "A en")) },
        })).Expect(HttpStatusCode.Created).Json;
        var id = (string)created["entry"]!["id"]!;
        (await source.Authoring.PostJson($"entries/{id}/locales", new JsonObject
        {
            ["locale"] = "nb", ["from"] = "en", ["target"] = "shared",
            ["fields"] = new JsonObject { ["title"] = "Skjema", ["inputs"] = new JsonArray(Input("a", "A nb")) },
        })).Expect(HttpStatusCode.Created);
        (await source.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        await WaitForFeedAsync(source, items => Shows(items, id));

        // The source's published languages differ on purpose: en has b, nb has only a.
        var enWithB = new JsonArray(Input("a", "A en"), Input("b", "B en")).ToJsonString();
        await Database.ExecuteAsync(source,
            "UPDATE aronia.versions SET data = jsonb_set(data, '{inputs}', $2::jsonb) WHERE id = (SELECT published_version_id FROM aronia.parts WHERE entry_id = $1 AND locale = 'en')",
            Guid.Parse(id), enWithB);

        await using var target = await TargetAsync(source);
        var steps = await PullAsync(target);
        Assert.Equal("published", (string?)steps[^1]["step"]);
        List<string?> Keys(JsonNode entry) => [.. entry["fields"]!["inputs"]!.AsArray().Select(i => (string?)i!["key"])];
        var en = (await target.Authoring.GetJson($"entries/{id}?locale=en")).Expect(HttpStatusCode.OK).Json;
        var nb = (await target.Authoring.GetJson($"entries/{id}?locale=nb")).Expect(HttpStatusCode.OK).Json;
        // If sync carried from the first language written, nb's step would remove b from en (and nb would differ).
        Assert.Equal(["a", "b"], Keys(en));
        Assert.Equal(["a"], Keys(nb));
        Assert.Equal("A nb", (string?)nb["fields"]!["inputs"]![0]!["fields"]!["label"]);
    }

    [Fact]
    public async Task Sync_clears_carried_only_when_forking_a_shared_draft_so_a_live_source_language_publishes()
    {
        await using var source = await SourceAsync();
        JsonObject Input(string key, string label) => new()
        {
            ["key"] = key,
            ["type"] = "formInput",
            ["fields"] = new JsonObject { ["label"] = label, ["name"] = "inv-" + key },
        };
        var created = (await source.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "form", ["locale"] = "en", ["target"] = "shared",
            ["fields"] = new JsonObject { ["title"] = "Form", ["inputs"] = new JsonArray(Input("a", "A en")) },
        })).Expect(HttpStatusCode.Created).Json;
        var id = (string)created["entry"]!["id"]!;
        (await source.Authoring.PostJson($"entries/{id}/locales", new JsonObject
        {
            ["locale"] = "nb", ["from"] = "en", ["target"] = "shared",
            ["fields"] = new JsonObject { ["title"] = "Skjema", ["inputs"] = new JsonArray(Input("a", "A nb")) },
        })).Expect(HttpStatusCode.Created);
        (await source.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        await WaitForFeedAsync(source, items => Shows(items, id));

        await using var target = await TargetAsync(source);
        (await target.Authoring.PostJson("entries", new JsonObject
        {
            ["id"] = id, ["type"] = "form", ["locale"] = "en", ["target"] = "shared",
            ["fields"] = new JsonObject { ["title"] = "Form", ["inputs"] = new JsonArray(Input("a", "A en")) },
        })).Expect(HttpStatusCode.Created);
        (await target.Authoring.PostJson($"entries/{id}/locales", new JsonObject
        {
            ["locale"] = "nb", ["from"] = "en", ["target"] = "shared",
            ["fields"] = new JsonObject { ["title"] = "Skjema", ["inputs"] = new JsonArray(Input("a", "A nb")) },
        })).Expect(HttpStatusCode.Created);
        (await target.Authoring.PostJson($"entries/{id}/publish", new JsonObject { ["locales"] = new JsonArray("en") })).Expect(HttpStatusCode.OK);
        var storage = target.Services.GetRequiredService<IStorage>();
        await using (var session = await storage.BeginAsync(Ct))
        {
            var draft = (await session.Content.GetSharedDraftsAsync(Guid.Parse(id), Ct)).Single(d => d.Locale == "nb");
            await session.Content.SaveDraftAsync(draft with { CarriedOnly = true }, Ct);
            await session.CommitAsync(Ct);
        }

        var steps = await PullAsync(target, new JsonObject { ["theirs"] = true });
        Assert.True((string?)steps[^1]["step"] is "published" or "upToDate", string.Join("\n", steps.Select(s => s.ToJsonString())));
        Assert.True(await Database.ScalarAsync(target,
            "SELECT count(*) FROM aronia.published_documents WHERE entry_id = $1 AND locale = 'nb'", Guid.Parse(id)) > 0);
    }

    [Theory]
    [InlineData(true, "plain")]
    [InlineData(false, "plain")]
    [InlineData(true, "link")]
    [InlineData(false, "link")]
    public async Task A_page_moved_under_a_parent_created_in_the_same_sync_page_comes_over(bool push, string shape)
    {
        await using var source = await SourceAsync();
        var root = await Routes.PageAsync(source, "home");
        var guide = await Routes.PageAsync(source, "guide", root);
        var below = await Routes.PageAsync(source, "below", guide);
        await WaitForFeedAsync(source, items => Shows(items, below));
        await using var target = await TargetAsync(source);
        var (initial, first) = await BringAsync(source, target, push, null);
        Assert.Equal("published", first);
        Assert.Empty(initial);

        var since = await CursorAsync(target);
        var handbook = await Routes.PageAsync(source, "handbook", root);
        if (shape == "link")
        {
            // Handbook links to Guide, so sync orders Guide before Handbook.
            (await source.Authoring.PatchJson($"entries/{handbook}", new JsonObject
            {
                ["set"] = new JsonObject { ["links"] = LinkTo(guide) },
            })).Expect(HttpStatusCode.OK);
            await Routes.PublishAsync(source, handbook);
        }
        (await Routes.MoveAsync(source, guide, new JsonObject { ["parent"] = handbook })).Expect(HttpStatusCode.OK);
        await WaitForFeedAsync(source, items => Shows(items, handbook) && Shows(items, guide, i => i.Parent == Guid.Parse(handbook)), since);

        var (reported, last) = await BringAsync(source, target, push, since);
        Assert.Equal("published", last);
        Assert.Empty(reported);
        Assert.Equal(guide, await Routes.EntryAtAsync(target, "/handbook/guide"));
        Assert.Equal(below, await Routes.EntryAtAsync(target, "/handbook/guide/below"));
        Assert.Equal(("/handbook/guide", 301), await Routes.RedirectAsync(target, "/guide"));
        Assert.Equal(("/handbook/guide/below", 301), await Routes.RedirectAsync(target, "/guide/below"));
        if (!push)
        {
            Assert.Equal("upToDate", (string?)(await PullAsync(target))[^1]["step"]);
        }
    }

    [Theory]
    [InlineData(true, "deep")]
    [InlineData(false, "deep")]
    [InlineData(true, "turned")]
    [InlineData(false, "turned")]
    public async Task Several_new_levels_and_a_turned_tree_move_under_them_in_one_sync(bool push, string shape)
    {
        await using var source = await SourceAsync();
        var root = await Routes.PageAsync(source, "home");
        var guide = await Routes.PageAsync(source, "guide", root);
        var below = await Routes.PageAsync(source, "below", guide);
        await WaitForFeedAsync(source, items => Shows(items, below));
        await using var target = await TargetAsync(source);
        Assert.Equal("published", (await BringAsync(source, target, push, null)).Last);
        var since = await CursorAsync(target);

        if (shape == "deep")
        {
            var handbook = await Routes.PageAsync(source, "handbook", root);
            var one = await Routes.PageAsync(source, "one", handbook);
            var two = await Routes.PageAsync(source, "two", one);
            (await Routes.MoveAsync(source, guide, new JsonObject { ["parent"] = two })).Expect(HttpStatusCode.OK);
            (await Routes.SlugAsync(source, handbook, "manual")).Expect(HttpStatusCode.OK);
            await Routes.PublishAsync(source, handbook);
            await WaitForFeedAsync(source, items => Shows(items, guide, i => i.Parent == Guid.Parse(two)), since);

            var (reported, last) = await BringAsync(source, target, push, since);
            Assert.Equal("published", last);
            Assert.Empty(reported);
            Assert.Equal(guide, await Routes.EntryAtAsync(target, "/manual/one/two/guide"));
            Assert.Equal(below, await Routes.EntryAtAsync(target, "/manual/one/two/guide/below"));
        }
        else
        {
            // Below leaves Guide, gets a new page, and Guide moves under that one: the ancestor turns around.
            (await Routes.MoveAsync(source, below, new JsonObject { ["parent"] = root })).Expect(HttpStatusCode.OK);
            var fresh = await Routes.PageAsync(source, "fresh", below);
            (await Routes.MoveAsync(source, guide, new JsonObject { ["parent"] = fresh })).Expect(HttpStatusCode.OK);
            await WaitForFeedAsync(source, items => Shows(items, guide, i => i.Parent == Guid.Parse(fresh)), since);

            var (reported, last) = await BringAsync(source, target, push, since);
            Assert.Equal("published", last);
            Assert.Empty(reported);
            Assert.Equal(below, await Routes.EntryAtAsync(target, "/below"));
            Assert.Equal(guide, await Routes.EntryAtAsync(target, "/below/fresh/guide"));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_new_parent_whose_address_is_taken_here_sets_it_and_the_moved_page_aside(bool push)
    {
        await using var source = await SourceAsync();
        var root = await Routes.PageAsync(source, "home");
        var guide = await Routes.PageAsync(source, "guide", root);
        var below = await Routes.PageAsync(source, "below", guide);
        await WaitForFeedAsync(source, items => Shows(items, below));
        await using var target = await TargetAsync(source);
        Assert.Equal("published", (await BringAsync(source, target, push, null)).Last);
        var local = await Routes.PageAsync(target, "handbook", root);

        var since = await CursorAsync(target);
        var handbook = await Routes.PageAsync(source, "handbook", root);
        (await Routes.MoveAsync(source, guide, new JsonObject { ["parent"] = handbook })).Expect(HttpStatusCode.OK);
        await WaitForFeedAsync(source, items => Shows(items, handbook) && Shows(items, guide, i => i.Parent == Guid.Parse(handbook)), since);

        var (reported, last) = await BringAsync(source, target, push, since);
        Assert.Equal("upToDate", last);
        Assert.Equal(new[] { handbook, guide }.Order(), reported.Keys.Order());
        Assert.All(reported.Values, reason => Assert.Equal("invalid", reason));
        Assert.Equal(local, await Routes.EntryAtAsync(target, "/handbook"));
        Assert.Equal(guide, await Routes.EntryAtAsync(target, "/guide"));
        Assert.Equal(below, await Routes.EntryAtAsync(target, "/guide/below"));
    }

    [Fact]
    public async Task A_parent_created_in_an_earlier_page_of_an_open_sync_changeset_takes_a_move_in_the_next()
    {
        await using var source = await SourceAsync();
        var root = await Routes.PageAsync(source, "home");
        var guide = await Routes.PageAsync(source, "guide", root);
        var below = await Routes.PageAsync(source, "below", guide);
        await WaitForFeedAsync(source, items => Shows(items, below));
        await using var target = await TargetAsync(source);
        Assert.Equal("published", (await BringAsync(source, target, true, null)).Last);

        var handbook = await Routes.PageAsync(source, "handbook", root);
        var first = await FeedAsync(source, target, items => Shows(items, handbook));
        var changeset = await PushOpenPageAsync(target, first);
        (await Routes.MoveAsync(source, guide, new JsonObject { ["parent"] = handbook })).Expect(HttpStatusCode.OK);
        var second = await FeedAsync(source, target, items => Shows(items, guide, i => i.Parent == Guid.Parse(handbook)));
        Assert.Equal(changeset, await PushOpenPageAsync(target, second));
        var done = await FinishPushAsync(target, second);

        Assert.Equal("published", done.Step);
        Assert.Equal(guide, await Routes.EntryAtAsync(target, "/handbook/guide"));
        Assert.Equal(below, await Routes.EntryAtAsync(target, "/handbook/guide/below"));
    }

    [Theory]
    [InlineData(true, "publicToMembers")]
    [InlineData(false, "publicToMembers")]
    [InlineData(true, "nested")]
    [InlineData(false, "nested")]
    [InlineData(true, "linkCycle")]
    [InlineData(false, "linkCycle")]
    public async Task A_move_under_a_new_parent_keeps_the_visibility_that_parent_will_have(bool push, string shape)
    {
        await using var source = await SourceAsync();
        var root = await Routes.PageAsync(source, "home");
        var area = await Routes.PageAsync(source, "area", root);
        if (shape != "publicToMembers")
        {
            await HideAsync(source, area);
        }
        var guide = await Routes.PageAsync(source, "guide", area);
        var below = await Routes.PageAsync(source, "below", guide);
        await WaitForFeedAsync(source, items => Shows(items, below));
        await using var target = await TargetAsync(source);
        var (initial, first) = await BringAsync(source, target, push, null);
        Assert.Equal("published", first);
        Assert.Empty(initial);
        var since = await CursorAsync(target);

        var handbook = await Routes.PageAsync(source, "handbook", root);
        await HideAsync(source, handbook);
        var parent = handbook;
        if (shape == "nested")
        {
            parent = await Routes.PageAsync(source, "deeper", handbook);
            await HideAsync(source, parent);
        }
        if (shape == "linkCycle")
        {
            // Both pages link to each other: sync orders them as they come, before the move either way.
            (await source.Authoring.PatchJson($"entries/{guide}", new JsonObject { ["set"] = new JsonObject { ["links"] = LinkTo(handbook) } })).Expect(HttpStatusCode.OK);
            await Routes.PublishAsync(source, guide);
            (await source.Authoring.PatchJson($"entries/{handbook}", new JsonObject { ["set"] = new JsonObject { ["links"] = LinkTo(guide) } })).Expect(HttpStatusCode.OK);
            await Routes.PublishAsync(source, handbook);
        }
        (await Routes.MoveAsync(source, guide, new JsonObject { ["parent"] = parent })).Expect(HttpStatusCode.OK);
        await WaitForFeedAsync(source, items => Shows(items, handbook) && Shows(items, guide, i => i.Parent == Guid.Parse(parent)), since);

        var (reported, last) = await BringAsync(source, target, push, since);
        Assert.Equal("published", last);
        Assert.Empty(reported);
        var moved = (await target.Authoring.GetJson($"entries/{guide}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(parent, (string?)moved["sys"]!["parent"]);
        Assert.Equal("members", await Database.ScalarTextAsync(target, "SELECT effective_visibility FROM aronia.entries WHERE id = $1", Guid.Parse(guide)));
        Assert.Equal("members", await Database.ScalarTextAsync(target, "SELECT effective_visibility FROM aronia.entries WHERE id = $1", Guid.Parse(below)));
    }

    /// <summary>A change that can't be written is set aside alone: what the source took down or narrowed beside it still comes over.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task What_the_source_took_down_or_narrowed_comes_over_beside_changes_that_need_care_or_are_set_aside(bool push)
    {
        await using var source = await SourceAsync();
        var root = await Routes.PageAsync(source, "home");
        var guide = await Routes.PageAsync(source, "guide", root);
        var gone = await Routes.PageAsync(source, "gone", root);
        var hidden = await Routes.PageAsync(source, "hidden", root);
        var linked = await Routes.PageAsync(source, "linked", root);
        var linking = await Routes.PageAsync(source, "linking", root);
        (await source.Authoring.PatchJson($"entries/{linking}", new JsonObject { ["set"] = new JsonObject { ["links"] = LinkTo(linked) } })).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(source, linking);
        await WaitForFeedAsync(source, items => Shows(items, linking) && Shows(items, hidden));
        await using var target = await TargetAsync(source);
        Assert.Equal("published", (await BringAsync(source, target, push, null)).Last);
        var since = await CursorAsync(target);
        var taken = await Routes.PageAsync(target, "taken", root);

        // A page moved under a new one, one that links to a deleted one, and a new one whose address the target has taken.
        var handbook = await Routes.PageAsync(source, "handbook", root);
        (await Routes.MoveAsync(source, guide, new JsonObject { ["parent"] = handbook })).Expect(HttpStatusCode.OK);
        (await source.Authoring.PostJson($"entries/{linked}/delete")).Expect(HttpStatusCode.OK);
        (await source.Authoring.PatchJson($"entries/{linking}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "Changed" } })).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(source, linking);
        var clash = await Routes.PageAsync(source, "taken", root);
        (await source.Authoring.PostJson($"entries/{gone}/unpublish", new JsonObject())).Expect(HttpStatusCode.OK);
        await HideAsync(source, hidden);
        await WaitForFeedAsync(source, items => Shows(items, clash) && Shows(items, gone, i => !i.Live) && Shows(items, hidden, i => i.Visibility is not null), since);

        var (reported, last) = await BringAsync(source, target, push, since);
        Assert.Equal("published", last);
        Assert.Equal([clash], reported.Keys);
        Assert.Equal(0, await LivePartsAsync(target, gone));
        (await target.Query.GetJson($"entries/{hidden}?site=main")).Problem(HttpStatusCode.Unauthorized, "unauthenticated", "restricted");
        Assert.Equal(1, await LivePartsAsync(target, taken));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_members_only_page_moved_under_a_new_members_only_parent_is_not_widened(bool push)
    {
        await using var source = await SourceAsync();
        var root = await Routes.PageAsync(source, "home");
        var area = await Routes.PageAsync(source, "area", root);
        await HideAsync(source, area);
        var guide = await Routes.PageAsync(source, "guide", area);
        var below = await Routes.PageAsync(source, "below", guide);
        await WaitForFeedAsync(source, items => Shows(items, below));
        await using var target = await TargetAsync(source);
        Assert.Equal("published", (await BringAsync(source, target, push, null)).Last);
        var since = await CursorAsync(target);

        var handbook = await Routes.PageAsync(source, "handbook", root);
        await HideAsync(source, handbook);
        (await Routes.MoveAsync(source, guide, new JsonObject { ["parent"] = handbook })).Expect(HttpStatusCode.OK);
        await WaitForFeedAsync(source, items => Shows(items, handbook) && Shows(items, guide, i => i.Parent == Guid.Parse(handbook)), since);

        Guid changeset;
        if (push)
        {
            var changes = await FeedAsync(source, target, items => Shows(items, handbook) && Shows(items, guide, i => i.Parent == Guid.Parse(handbook)));
            changeset = await PushOpenPageAsync(target, changes);
            var diff = (await target.Authoring.GetJson($"changesets/{changeset}/diff")).Expect(HttpStatusCode.OK).Json;
            var diffGuide = diff["entries"]!.AsArray().Single(e => (string?)e!["entry"] == guide)!;
            Assert.Null(diffGuide["visibility"]);
            Assert.Equal("published", (await FinishPushAsync(target, changes)).Step);
        }
        else
        {
            var opened = (await target.Authoring.PostJson("sync/pull", new JsonObject { ["source"] = "prod" })).Expect(HttpStatusCode.OK).Json;
            Assert.Equal("pulled", (string?)opened["step"]);
            changeset = Guid.Parse((string)opened["changeset"]!);
            var diff = (await target.Authoring.GetJson($"changesets/{changeset}/diff")).Expect(HttpStatusCode.OK).Json;
            var diffGuide = diff["entries"]!.AsArray().Single(e => (string?)e!["entry"] == guide)!;
            Assert.Null(diffGuide["visibility"]);
            Assert.Equal("published", (string?)(await PullAsync(target))[^1]["step"]);
        }
        var moved = (await target.Authoring.GetJson($"entries/{guide}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(handbook, (string?)moved["sys"]!["parent"]);
        Assert.Equal("members", await Database.ScalarTextAsync(target, "SELECT effective_visibility FROM aronia.entries WHERE id = $1", Guid.Parse(guide)));
        Assert.Equal("members", await Database.ScalarTextAsync(target, "SELECT effective_visibility FROM aronia.entries WHERE id = $1", Guid.Parse(below)));
    }

    [Theory]
    [InlineData("preview")]
    [InlineData("removeParent")]
    [InlineData("removeChild")]
    [InlineData("abandon")]
    [InlineData("reverse")]
    [InlineData("reviewerMove")]
    public async Task An_open_push_changeset_holds_a_move_under_a_new_parent(string shape)
    {
        await using var source = await SourceAsync();
        var root = await Routes.PageAsync(source, "home");
        var guide = await Routes.PageAsync(source, "guide", root);
        var below = await Routes.PageAsync(source, "below", guide);
        var other = await Routes.PageAsync(source, "other", root);
        await WaitForFeedAsync(source, items => Shows(items, below) && Shows(items, other));
        await using var target = await TargetAsync(source);
        Assert.Equal("published", (await BringAsync(source, target, true, null)).Last);

        var handbook = await Routes.PageAsync(source, "handbook", root);
        (await Routes.MoveAsync(source, guide, new JsonObject { ["parent"] = handbook })).Expect(HttpStatusCode.OK);
        var feed = await FeedAsync(source, target, items => Shows(items, handbook) && Shows(items, guide, i => i.Parent == Guid.Parse(handbook)));
        var changeset = (await PushOpenPageAsync(target, feed)).ToString();

        switch (shape)
        {
            case "preview":
                var token = (string)(await target.Authoring.PostJson("preview-tokens", new JsonObject { ["site"] = "main", ["changesets"] = new JsonArray(changeset) }))
                    .Expect(HttpStatusCode.Created).Json["secret"]!;
                var tree = (await target.Query.GetJson($"sites/main/tree?root={handbook}&depth=2", PreviewTests.With(token))).Expect(HttpStatusCode.OK).Json;
                Assert.Contains(guide, tree.ToJsonString(), StringComparison.Ordinal);
                var resolved = (await target.Query.GetJson("sites/main/resolve?path=/handbook/guide/below", PreviewTests.With(token))).Expect(HttpStatusCode.OK).Json;
                Assert.Contains(below, resolved.ToJsonString(), StringComparison.Ordinal);
                Assert.Equal(guide, await Routes.EntryAtAsync(target, "/guide"));
                Assert.Equal("published", (await FinishPushAsync(target, feed)).Step);
                Assert.Equal(below, await Routes.EntryAtAsync(target, "/handbook/guide/below"));
                break;
            case "removeParent":
                var refused = await target.Authoring.PostJson($"changesets/{changeset}/entries/{handbook}/remove", new JsonObject());
                var problem = refused.Problem(HttpStatusCode.UnprocessableEntity, "validation", "draftedChildren");
                Assert.Contains("page(s) sit under", (string?)problem["detail"], StringComparison.Ordinal);
                Assert.Contains(guide, (string?)problem["detail"], StringComparison.Ordinal);
                break;
            case "removeChild":
                (await target.Authoring.PostJson($"changesets/{changeset}/entries/{guide}/remove", new JsonObject())).Expect(HttpStatusCode.OK);
                Assert.Equal("published", (await FinishPushAsync(target, feed)).Step);
                Assert.Equal(guide, await Routes.EntryAtAsync(target, "/guide"));
                Assert.Equal(below, await Routes.EntryAtAsync(target, "/guide/below"));
                break;
            case "abandon":
                (await target.Authoring.PostConfirmed($"changesets/{changeset}/abandon", new JsonObject())).Expect(HttpStatusCode.OK);
                Assert.Equal(guide, await Routes.EntryAtAsync(target, "/guide"));
                Assert.Equal(below, await Routes.EntryAtAsync(target, "/guide/below"));
                Assert.Null(await Routes.EntryAtAsync(target, "/handbook"));
                break;
            case "reverse":
                (await Routes.MoveAsync(source, guide, new JsonObject { ["parent"] = root })).Expect(HttpStatusCode.OK);
                (await source.Authoring.PostConfirmed($"entries/{handbook}/unpublish", new JsonObject())).Expect(HttpStatusCode.OK);
                var back = await FeedAsync(source, target, items => Shows(items, guide, i => i.Parent == Guid.Parse(root)) && Shows(items, handbook, i => !i.Live));
                await PushOpenPageAsync(target, back);
                Assert.Empty((await FinishPushAsync(target, back)).Conflicts);
                Assert.Equal(guide, await Routes.EntryAtAsync(target, "/guide"));
                Assert.Equal(below, await Routes.EntryAtAsync(target, "/guide/below"));
                Assert.Null(await Routes.EntryAtAsync(target, "/handbook"));
                break;
            case "reviewerMove":
                (await Routes.MoveAsync(target, other, new JsonObject { ["parent"] = handbook, ["changeset"] = changeset }))
                    .Problem(HttpStatusCode.UnprocessableEntity, "validation", "notAllowedChild");
                (await Routes.MoveAsync(target, other, new JsonObject { ["parent"] = guide, ["changeset"] = changeset })).Expect(HttpStatusCode.OK);
                Assert.Equal("published", (await FinishPushAsync(target, feed)).Step);
                Assert.Equal(other, await Routes.EntryAtAsync(target, "/handbook/guide/other"));
                break;
        }
    }

    [Fact]
    public async Task A_limited_grant_sync_actor_is_checked_and_can_move_under_a_new_parent_it_covers()
    {
        await using var source = await SourceAsync();
        var root = await Routes.PageAsync(source, "home");
        var guide = await Routes.PageAsync(source, "guide", root);
        var below = await Routes.PageAsync(source, "below", guide);
        await WaitForFeedAsync(source, items => Shows(items, below));
        await using var target = await TargetAsync(source, new()
        {
            ["Aronia:Access:Grants:narrow@example.com:Roles:0"] = "editor",
            ["Aronia:Access:Grants:narrow@example.com:Site"] = "main",
            ["Aronia:Access:Grants:narrow@example.com:Subtree"] = guide,
            ["Aronia:Access:Grants:broad@example.com:Roles:0"] = "editor",
            ["Aronia:Access:Grants:broad@example.com:Site"] = "main",
            ["Aronia:Access:Grants:broad@example.com:Subtree"] = root,
        });
        Assert.Equal("published", (string?)(await PullAsync(target))[^1]["step"]);
        var since = await CursorAsync(target);
        var handbook = await Routes.PageAsync(source, "handbook", root);
        (await Routes.MoveAsync(source, guide, new JsonObject { ["parent"] = handbook })).Expect(HttpStatusCode.OK);
        await WaitForFeedAsync(source, items => Shows(items, handbook) && Shows(items, guide, i => i.Parent == Guid.Parse(handbook)), since);

        // The new parent is outside a grant confined to Guide: sync refuses, and nothing is applied.
        using var narrow = target.CreateAuthoringClient(await target.Services.IssueUserTokenAsync("narrow@example.com", "Narrow editor",
            ["content:read", "content:write", "content:publish"], Ct));
        (await narrow.PostJson("sync/pull", new JsonObject { ["source"] = "prod" })).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        Assert.Equal(guide, await Routes.EntryAtAsync(target, "/guide"));
        Assert.Null(await Routes.EntryAtAsync(target, "/handbook"));

        // A grant that covers the new parent syncs the same page.
        using var broad = target.CreateAuthoringClient(await target.Services.IssueUserTokenAsync("broad@example.com", "Broad editor",
            ["content:read", "content:write", "content:publish"], Ct));
        var steps = new List<JsonObject>();
        for (var i = 0; i < 50; i++)
        {
            var step = (await broad.PostJson("sync/pull", new JsonObject { ["source"] = "prod" })).Expect(HttpStatusCode.OK).Json;
            steps.Add(step);
            if ((bool?)step["more"] != true)
            {
                break;
            }
        }
        Assert.Equal("published", (string?)steps[^1]["step"]);
        Assert.Equal(guide, await Routes.EntryAtAsync(target, "/handbook/guide"));
        Assert.Equal(below, await Routes.EntryAtAsync(target, "/handbook/guide/below"));
    }

    /// <summary>A sync source client that can be made to fail, or to be slow with files, around the real one; it counts the files it is asked for.</summary>
    internal sealed class FlakySource
    {
        public bool Failing { get; set; }

        /// <summary>How long a file takes to start arriving.</summary>
        public TimeSpan FileDelay { get; set; }

        /// <summary>When set, the files after this many can't be reached (as when the source host stops).</summary>
        public int? FilesBeforeFailing { get; set; }

        public int FilesOpened => _opened;

        /// <summary>While set, a read of the source's feed waits for it (a pull in flight).</summary>
        public TaskCompletionSource? Hold { get; set; }

        /// <summary>Set once a read of the feed waits for <see cref="Hold"/>.</summary>
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>When set, what the feed answers instead of the source's.</summary>
        public SyncChanges? Answer { get; set; }

        /// <summary>How many times the feed was read.</summary>
        public int FeedReads => _reads;

        private int _opened;
        private int _reads;

        public ISyncSourceClient Wrap(ISyncSourceClient inner) => new Client(this, inner);

        private sealed class Client(FlakySource owner, ISyncSourceClient inner) : ISyncSourceClient
        {
            public async ValueTask<SyncChanges> GetChangesAsync(string source, string? since, int limit, bool scrub, CancellationToken cancellationToken, IReadOnlyList<Guid>? entries = null)
            {
                Interlocked.Increment(ref owner._reads);
                if (owner.Hold is { } hold)
                {
                    owner.Reached.TrySetResult();
                    await hold.Task.WaitAsync(cancellationToken);
                }
                return owner.Failing
                    ? throw Fail.Unavailable(UnavailableReason.SyncSourceUnavailable, "The source is down.")
                    : owner.Answer ?? await inner.GetChangesAsync(source, since, limit, scrub, cancellationToken, entries);
            }

            public async ValueTask<Stream?> OpenAssetAsync(string source, Guid asset, string name, CancellationToken cancellationToken)
            {
                var opened = Interlocked.Increment(ref owner._opened);
                if (opened > owner.FilesBeforeFailing)
                {
                    throw new HttpRequestException("Connection refused");
                }
                await Task.Delay(owner.FileDelay, cancellationToken);
                return await inner.OpenAssetAsync(source, asset, name, cancellationToken);
            }
        }
    }
}
