using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.AspNetCore;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Operations.Changesets;
using Aronia.Operations.Tokens;
using Aronia.Plans;
using Aronia.Problems;
using Aronia.Storage;
using Aronia.Sync;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// Sync and a pending changeset of sites the actor doesn't read (docs/spec/09-security.md#changesets-and-sites): a waiting one
/// refuses every sync step before the source is asked, and an ended one is settled and the sync goes on.
/// </summary>
public sealed class ChangesetSyncTests
{
    private const string Main = "main@example.com";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<AroniaTestHost> SourceAsync() =>
        await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<TestModel.MainSite>().AddSite<TestModel.DocsSite>(),
            configuration: new Dictionary<string, string?> { ["Aronia:EnvironmentName"] = "prod" }, listen: true);

    private static async Task<AroniaTestHost> TargetAsync(AroniaTestHost source, SyncTests.FlakySource? flaky = null)
    {
        var token = (await source.ExecuteAsync(new CreateToken { Name = "Sync to development", Scopes = ["content:read"] })).Secret;
        var configuration = new Dictionary<string, string?>
        {
            ["Aronia:Sync:Sources:prod:Url"] = source.Address!.ToString(),
            ["Aronia:Sync:Sources:prod:Token"] = token,
            ["Aronia:Sync:PageSize"] = "1",
            ["Aronia:Sync:PushFrom:0"] = "prod",
            ["Aronia:Access:Grants:main@example.com:Roles:0"] = "editor",
            ["Aronia:Access:Grants:main@example.com:Site"] = "main",
        };
        return await AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
        {
            cms.AddSite<TestModel.MainSite>().AddSite<TestModel.DocsSite>();
            if (flaky is not null)
            {
                cms.Services.AddSingleton<ISyncSourceClient>(sp => flaky.Wrap(new HttpSyncSourceClient(sp.GetRequiredService<SyncOptions>(), sp.GetService<HostInfo>())));
            }
        }, configuration: configuration);
    }

    private static Actor MainActor(AroniaTestHost host)
    {
        var actor = Actor.ForUser(Main, host.Services.GetRequiredService<AccessOptions>(), ["*"]);
        Assert.Equal(["main"], actor.ReadableSites);
        return actor;
    }

    private static Task<T> AsAsync<T>(AroniaTestHost host, Actor actor, IOperation<T> operation) =>
        host.Executor.ExecuteAsync(operation, new ExecutionOptions(actor));

    private static async Task<List<SyncResult>> PullToEndAsync(AroniaTestHost target, Actor actor, bool reset = false)
    {
        var steps = new List<SyncResult>();
        for (var i = 0; i < 50; i++)
        {
            var step = await AsAsync(target, actor, new SyncPull { Source = "prod", Reset = reset && i == 0 });
            steps.Add(step);
            if (!step.More)
            {
                return steps;
            }
        }
        throw new InvalidOperationException("sync.pull didn't finish");
    }

    private static async Task WaitForFeedAsync(AroniaTestHost source, Func<IReadOnlyList<SyncItem>, bool> shows)
    {
        await source.WaitForEventsAsync(Ct);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!shows((await source.ExecuteAsync(new GetSyncChanges { Limit = 500 })).Items))
        {
            Assert.True(DateTime.UtcNow < deadline, "the source's change feed shows the change");
            await Task.Delay(50, Ct);
        }
    }

    private sealed record Content(Guid First, Guid DocsRoot, Guid Second, Guid Third);

    /// <summary>
    /// A fresh source whose feed's first page (one entry) is a docs-only page, followed by two main pages. The first entry is
    /// the docs page so a push of the first page opens a pending changeset the main reader doesn't see.
    /// </summary>
    private static async Task<(Content Content, Guid DocsRoot)> SeedPushSourceAsync(AroniaTestHost source)
    {
        var docsRoot = Guid.Parse(await Entries.CreateAndPublishAsync(source, Entries.LandingPage("help", "Docs help", site: "docs")));
        var first = Guid.Parse(await Entries.CreateAndPublishAsync(source, Entries.LandingPage("home", "Home", site: "main")));
        var second = Guid.Parse(await Entries.CreateAndPublishAsync(source, Entries.LandingPage("second", "Second", site: "main", parent: first.ToString())));
        await WaitForFeedAsync(source, items => items.Any(i => i.Entry == docsRoot && i.Live) && items.Any(i => i.Entry == first && i.Live)
            && items.Any(i => i.Entry == second && i.Live));
        return (new Content(first, docsRoot, second, Guid.Empty), docsRoot);
    }

    /// <summary>
    /// The target first gets the source's main page. Then the source publishes a docs-only page (which the target pulls alone
    /// into an open sync changeset the main reader doesn't see) and two main pages after it.
    /// </summary>
    private static async Task<(Content Content, Guid Pending)> SeedPendingAsync(AroniaTestHost source, AroniaTestHost target)
    {
        var first = Guid.Parse(await Entries.CreateAndPublishAsync(source, Entries.LandingPage("home", "Home", site: "main")));
        await WaitForFeedAsync(source, items => items.Any(i => i.Entry == first && i.Live));
        Assert.Equal("published", (await PullToEndAsync(target, target.Actor))[^1].Step);

        var docsRoot = Guid.Parse(await Entries.CreateAndPublishAsync(source, Entries.LandingPage("help", "Docs help", site: "docs")));
        var second = Guid.Parse(await Entries.CreateAndPublishAsync(source, Entries.LandingPage("second", "Second", site: "main", parent: first.ToString())));
        var third = Guid.Parse(await Entries.CreateAndPublishAsync(source, Entries.LandingPage("third", "Third", site: "main", parent: first.ToString())));
        await WaitForFeedAsync(source, items => items.Any(i => i.Entry == docsRoot && i.Live) && items.Any(i => i.Entry == second && i.Live) && items.Any(i => i.Entry == third && i.Live));

        var pending = await target.ExecuteAsync(new SyncPull { Source = "prod" });
        Assert.Equal("pulled", pending.Step);
        Assert.True(pending.More);
        var pendingId = pending.Changeset!.Value;
        Assert.Equal(1, await Database.ScalarAsync(target, "SELECT count(*) FROM aronia.drafts WHERE changeset_id = $1 AND entry_id = $2", pendingId, docsRoot));
        Assert.Equal(0, await Database.ScalarAsync(target, "SELECT count(*) FROM aronia.drafts d JOIN aronia.entries e ON e.id = d.entry_id WHERE d.changeset_id = $1 AND e.site_id = 'main'", pendingId));
        return (new Content(first, docsRoot, second, third), pendingId);
    }

    private sealed record Snapshot(string? Cursor, Guid? Pending, bool CaughtUp, string Bases, string Changesets, string PendingBases)
    {
        public override string ToString() => $"{Cursor}|{Pending}|{CaughtUp}|{Bases}|{Changesets}|{PendingBases}";
    }

    private static async Task<Snapshot> SnapshotAsync(AroniaTestHost host, string source, IEnumerable<Guid> entries)
    {
        await using var read = await host.Services.GetRequiredService<IStorage>().BeginReadAsync(Ct);
        var row = await read.Platform.GetSyncSourceAsync(source, Ct);
        var bases = await read.Platform.GetSyncEntriesAsync(source, [.. entries], Ct);
        var pendingBases = row?.PendingChangeset is { } pending ? await read.Platform.GetSyncPendingBasesAsync(source, pending, Ct) : new Dictionary<Guid, SyncBaseRow>();
        var changesets = await read.Content.ListChangesetsAsync(null, null, 200, Ct);
        static string Key(IReadOnlyDictionary<Guid, SyncBaseRow> map) => string.Join(",", map.OrderBy(p => p.Key).Select(p => $"{p.Key}={p.Value.Hash}:{p.Value.State}"));
        static string PendingKey(IReadOnlyDictionary<Guid, SyncBaseRow> map) => string.Join(",", map.OrderBy(p => p.Key).Select(p => $"{p.Key}={p.Value.Hash}:{p.Value.State}"));
        return new Snapshot(row?.Cursor, row?.PendingChangeset, row?.CaughtUp ?? false, Key(bases),
            string.Join(",", changesets.OrderBy(c => c.Id).Select(c => $"{c.Id}:{c.State}:{c.Version}")), PendingKey(pendingBases));
    }

    private static async Task AssertUnchangedAsync(Func<Task<Snapshot>> capture, Snapshot before, Func<Task> refused)
    {
        var exception = await Assert.ThrowsAsync<ProblemException>(refused);
        Assert.Equal("conflict", exception.Problem.Code.WireName());
        Assert.Equal("syncChangesetWaiting", exception.Problem.Reason);
        var text = $"{exception.Problem.Title} {exception.Problem.Detail} {exception.Problem.Hint} {string.Join(';', exception.Problem.Errors.Select(e => e.Pointer + " " + e.Message))} {exception.Problem.Extensions?.ToJsonString()}";
        Assert.DoesNotContain("docs", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Sync from prod", text, StringComparison.Ordinal);
        Assert.Equal(before, await capture());
    }

    [Fact]
    public async Task Pull_and_pull_with_reset_refuse_an_unseen_waiting_pending_changeset_before_the_source_and_write_nothing()
    {
        await using var source = await SourceAsync();
        var flaky = new SyncTests.FlakySource();
        await using var target = await TargetAsync(source, flaky);
        var (content, pending) = await SeedPendingAsync(source, target);
        var actor = MainActor(target);
        var entries = new[] { content.First, content.DocsRoot, content.Second, content.Third };

        var before = await SnapshotAsync(target, "prod", entries);
        Assert.Equal(pending, before.Pending);
        Assert.NotNull(before.Cursor);
        var reads = flaky.FeedReads;
        var refused = await Assert.ThrowsAsync<ProblemException>(() => AsAsync(target, actor, new SyncPull { Source = "prod" }));
        Assert.Equal("conflict", refused.Problem.Code.WireName());
        Assert.Equal("syncChangesetWaiting", refused.Problem.Reason);
        var text = $"{refused.Problem.Title} {refused.Problem.Detail} {refused.Problem.Hint} {refused.Problem.Errors?.FirstOrDefault()?.Message} {refused.Problem.Extensions?.ToJsonString()}";
        Assert.DoesNotContain("docs", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Sync from prod", text, StringComparison.Ordinal);
        Assert.DoesNotContain(pending.ToString(), text, StringComparison.Ordinal);
        Assert.DoesNotContain(content.DocsRoot.ToString(), text, StringComparison.Ordinal);
        Assert.Equal("Another sync changeset is waiting here, with entries in sites you don't read.", refused.Problem.Detail);
        Assert.Contains("publish or abandon", refused.Problem.Hint!, StringComparison.Ordinal);
        Assert.Equal(reads, flaky.FeedReads);
        Assert.Equal(before, await SnapshotAsync(target, "prod", entries));

        await AssertUnchangedAsync(() => SnapshotAsync(target, "prod", entries), before,
            () => AsAsync(target, actor, new SyncPull { Source = "prod", Reset = true }));
        Assert.Equal(reads, flaky.FeedReads);
        Assert.Equal(before, await SnapshotAsync(target, "prod", entries));
    }

    [Fact]
    public async Task Push_pages_and_finishing_refuse_an_unseen_waiting_pending_changeset_and_write_nothing()
    {
        await using var source = await SourceAsync();
        await using var target = await TargetAsync(source);
        var (content, _) = await SeedPushSourceAsync(source);
        var actor = MainActor(target);
        var entries = new[] { content.DocsRoot, content.First, content.Second };
        var key = SyncDirections.PushKey(new SyncEnvironment(await SourceEnvironmentAsync(source), "prod", "production"));

        // A real feed page whose one item is the docs page: it opens a pending sync changeset for the push source.
        var firstPage = await source.ExecuteAsync(new GetSyncChanges { Limit = 1 });
        Assert.Equal(content.DocsRoot, Assert.Single(firstPage.Items).Entry);
        Assert.True(firstPage.More);
        var pushed = await AsAsync(target, target.Actor, new SyncPush { Changes = firstPage });
        Assert.Equal("pushed", pushed.Step);
        var pendingPush = pushed.Changeset!.Value;
        Assert.Equal(1, await Database.ScalarAsync(target, "SELECT count(*) FROM aronia.drafts WHERE changeset_id = $1 AND entry_id = $2", pendingPush, content.DocsRoot));

        var before = await SnapshotAsync(target, key, entries);
        Assert.Equal(pendingPush, before.Pending);

        var pages = new List<SyncChanges>();
        for (string? since = firstPage.Next; pages.Count < 2;)
        {
            var page = await source.ExecuteAsync(new GetSyncChanges { Since = since, Limit = 1 });
            pages.Add(page);
            since = page.Next;
        }
        Assert.Equal([content.First, content.Second], pages.Select(p => p.Items.Single().Entry));

        foreach (var page in pages)
        {
            var push = await Assert.ThrowsAsync<ProblemException>(() => AsAsync(target, actor, new SyncPush { Changes = page }));
            Assert.Equal(("conflict", "syncChangesetWaiting"), (push.Problem.Code.WireName(), push.Problem.Reason));
            Assert.Equal("Another sync changeset is waiting here, with entries in sites you don't read.", push.Problem.Detail);
            Assert.DoesNotContain("docs", (push.Problem.Detail + push.Problem.Hint + push.Problem.Extensions?.ToJsonString()), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(pendingPush.ToString(), (push.Problem.Detail + push.Problem.Hint + push.Problem.Extensions?.ToJsonString()), StringComparison.Ordinal);
            Assert.Equal(before, await SnapshotAsync(target, key, entries));
        }

        var finish = pages[^1] with { Items = [], Since = firstPage.Next };
        var finishing = await Assert.ThrowsAsync<ProblemException>(() => AsAsync(target, actor, new SyncPush { Changes = finish, Finish = true }));
        Assert.Equal(("conflict", "syncChangesetWaiting"), (finishing.Problem.Code.WireName(), finishing.Problem.Reason));
        Assert.Equal(before, await SnapshotAsync(target, key, entries));
    }

    private static async Task<Guid> SourceEnvironmentAsync(AroniaTestHost source)
    {
        await using var read = await source.Services.GetRequiredService<IStorage>().BeginReadAsync(Ct);
        return (await read.Platform.GetEnvironmentAsync(Ct))!.EnvironmentId;
    }

    [Theory]
    [InlineData("published")]
    [InlineData("abandoned")]
    public async Task Pull_settles_an_ended_unseen_pending_changeset_as_bookkeeping_and_goes_on(string ending)
    {
        await using var source = await SourceAsync();
        await using var target = await TargetAsync(source);
        var (content, pending) = await SeedPendingAsync(source, target);
        if (ending == "published")
        {
            await target.ExecuteAsync(new PublishChangeset { Changeset = pending });
        }
        else
        {
            await target.ExecuteConfirmedAsync(new AbandonChangeset { Changeset = pending });
        }
        var actor = MainActor(target);
        var steps = await PullToEndAsync(target, actor);
        Assert.DoesNotContain(steps, s => s.Changeset == pending);
        Assert.DoesNotContain(steps, s => s.Conflicts.Any(c => c.Entry == content.DocsRoot));
        Assert.Equal("published", steps[^1].Step);
        Assert.Equal(0, await Database.ScalarAsync(target, "SELECT count(*) FROM aronia.sync_sources WHERE name = 'prod' AND pending_changeset IS NOT NULL"));
        Assert.Equal(1, await Database.ScalarAsync(target, "SELECT count(*) FROM aronia.parts WHERE entry_id = $1 AND published_version_id IS NOT NULL", content.Second));
        Assert.Equal(1, await Database.ScalarAsync(target, "SELECT count(*) FROM aronia.parts WHERE entry_id = $1 AND published_version_id IS NOT NULL", content.Third));
        Assert.Equal(ending == "published" ? 1 : 0,
            await Database.ScalarAsync(target, "SELECT count(*) FROM aronia.sync_entries WHERE source = 'prod' AND entry_id = $1", content.DocsRoot));
        Assert.True(await Database.ScalarAsync(target, "SELECT count(*) FROM aronia.sync_entries WHERE source = 'prod' AND entry_id = $1", content.First) >= 1);
    }

    [Theory]
    [InlineData("published")]
    [InlineData("abandoned")]
    public async Task Finishing_a_push_settles_an_ended_unseen_pending_changeset_as_bookkeeping(string ending)
    {
        await using var source = await SourceAsync();
        await using var target = await TargetAsync(source);
        var (content, _) = await SeedPushSourceAsync(source);
        var firstPage = await source.ExecuteAsync(new GetSyncChanges { Limit = 1 });
        Assert.Equal(content.DocsRoot, Assert.Single(firstPage.Items).Entry);
        var pushed = await target.ExecuteAsync(new SyncPush { Changes = firstPage });
        var pending = pushed.Changeset!.Value;
        if (ending == "published")
        {
            await target.ExecuteAsync(new PublishChangeset { Changeset = pending });
        }
        else
        {
            await target.ExecuteConfirmedAsync(new AbandonChangeset { Changeset = pending });
        }
        var actor = MainActor(target);
        var key = SyncDirections.PushKey(new SyncEnvironment(await SourceEnvironmentAsync(source), "prod", "production"));
        DateTimeOffset beforeUpdated;
        await using (var read = await target.Services.GetRequiredService<IStorage>().BeginReadAsync(Ct))
        {
            beforeUpdated = (await read.Platform.GetSyncSourceAsync(key, Ct))!.UpdatedAt;
        }
        var unnamedBefore = await Database.ScalarAsync(target, "SELECT count(*) FROM aronia.events WHERE type = 'sync.applied' AND changeset_id IS NULL");
        target.Clock.Advance(TimeSpan.FromMinutes(1));
        var finished = await AsAsync(target, actor, new SyncPush { Changes = firstPage with { Items = [], Since = firstPage.Next }, Finish = true });
        Assert.Equal("upToDate", finished.Step);
        Assert.Null(finished.Changeset);
        await using (var read = await target.Services.GetRequiredService<IStorage>().BeginReadAsync(Ct))
        {
            Assert.True((await read.Platform.GetSyncSourceAsync(key, Ct))!.UpdatedAt > beforeUpdated);
        }
        Assert.Equal(ending == "published" ? unnamedBefore + 1 : unnamedBefore,
            await Database.ScalarAsync(target, "SELECT count(*) FROM aronia.events WHERE type = 'sync.applied' AND changeset_id IS NULL"));
        Assert.Equal(0, await Database.ScalarAsync(target, "SELECT count(*) FROM aronia.sync_sources WHERE name = $1 AND pending_changeset IS NOT NULL", key));
        Assert.Equal(ending == "published" ? 1 : 0,
            await Database.ScalarAsync(target, "SELECT count(*) FROM aronia.sync_entries WHERE source = $1 AND entry_id = $2", key, content.DocsRoot));
        // The next page still applies, and the result names its own changeset, never the ended one.
        var page = await source.ExecuteAsync(new GetSyncChanges { Since = firstPage.Next, Limit = 1 });
        var applied = await AsAsync(target, actor, new SyncPush { Changes = page });
        Assert.Equal("pushed", applied.Step);
        Assert.NotEqual(pending, applied.Changeset);
        Assert.NotEqual(Guid.Empty, applied.Changeset);
    }

    [Theory]
    [InlineData("published")]
    [InlineData("abandoned")]
    public async Task Push_settles_an_ended_unseen_pending_changeset_as_bookkeeping_and_goes_on(string ending)
    {
        await using var source = await SourceAsync();
        await using var target = await TargetAsync(source);
        var (content, _) = await SeedPushSourceAsync(source);
        var firstPage = await source.ExecuteAsync(new GetSyncChanges { Limit = 1 });
        Assert.Equal(content.DocsRoot, Assert.Single(firstPage.Items).Entry);
        var pushed = await AsAsync(target, target.Actor, new SyncPush { Changes = firstPage });
        var pending = pushed.Changeset!.Value;
        if (ending == "published")
        {
            await target.ExecuteAsync(new PublishChangeset { Changeset = pending });
        }
        else
        {
            await target.ExecuteConfirmedAsync(new AbandonChangeset { Changeset = pending });
        }
        var actor = MainActor(target);
        var page = await source.ExecuteAsync(new GetSyncChanges { Since = firstPage.Next, Limit = 1 });
        Assert.Equal(content.First, Assert.Single(page.Items).Entry);
        var applied = await AsAsync(target, actor, new SyncPush { Changes = page });
        Assert.NotEqual(pending, applied.Changeset);
        Assert.Equal("pushed", applied.Step);
        var next = await AsAsync(target, actor, new SyncPush { Changes = page with { Items = [], Since = page.Next }, Finish = true });
        Assert.Equal("published", next.Step);
        Assert.NotEqual(pending, next.Changeset);
        Assert.Equal(1, await Database.ScalarAsync(target, "SELECT count(*) FROM aronia.parts WHERE entry_id = $1 AND published_version_id IS NOT NULL", content.First));
        var key = SyncDirections.PushKey(new SyncEnvironment(await SourceEnvironmentAsync(source), "prod", "production"));
        Assert.Equal(ending == "published" ? 1 : 0,
            await Database.ScalarAsync(target, "SELECT count(*) FROM aronia.sync_entries WHERE source = $1 AND entry_id = $2", key, content.DocsRoot));
        Assert.Equal(0, await Database.ScalarAsync(target, "SELECT count(*) FROM aronia.sync_sources WHERE name = $1 AND pending_changeset IS NOT NULL", key));
    }
}
