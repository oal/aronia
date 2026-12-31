using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Operations.Tokens;
using Aronia.Storage;
using Aronia.Sync;
using Aronia.Testing;
using Aronia.TestModel;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>
/// One <c>sync.changes</c> call reads a bounded number of event pages (docs/spec/11-dx-testing.md#environment-sync): a
/// cursor far behind a quiet stretch of the log stops with <c>more</c> and the cursor reached, and the next call goes on
/// from there without losing or repeating an item.
/// </summary>
public sealed class SyncChangeFeedPageLimitTests
{
    private const int EventsPerCall = GetSyncChangesHandler.EventPage * GetSyncChangesHandler.MaxEventPages;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_feed_page_stops_at_the_event_page_cap_and_the_next_call_continues_without_gaps_or_duplicates()
    {
        await using var host = await Hosts.StartAsync();
        await Entries.CreateAndPublishAsync(host, Entries.Author("Baseline"));
        await host.WaitForEventsAsync(Ct);
        var since = (await host.ExecuteAsync(new GetSyncChanges { Limit = 500 })).Next;

        await InsertNoiseAsync(host, 3000);
        var matchedEarly = await Entries.CreateAndPublishAsync(host, Entries.Author("Early"));
        await InsertNoiseAsync(host, 9000);
        var matchedLate = await Entries.CreateAndPublishAsync(host, Entries.Author("Late"));
        await host.WaitForEventsAsync(Ct);

        var first = await host.ExecuteAsync(new GetSyncChanges { Since = since, Limit = 500 });
        Assert.True(first.More);
        Assert.Equal(matchedEarly, Assert.Single(first.Items).Entry.ToString());
        // The cursor is exactly the last event of the tenth full page read in this call.
        var log = host.Services.GetRequiredService<IStorage>().EventLog;
        var read = await log.ReadAsync(SyncCursor.Parse(since), EventsPerCall, Ct);
        Assert.Equal(EventsPerCall, read.Count);
        Assert.Equal(first.Next, SyncCursor.Format(read[^1].Cursor));
        Assert.NotEqual(since, first.Next);

        var second = await host.ExecuteAsync(new GetSyncChanges { Since = first.Next, Limit = 500 });
        Assert.False(second.More);
        Assert.Equal(matchedLate, Assert.Single(second.Items).Entry.ToString());
        Assert.NotEqual(first.Next, second.Next);
        var seen = first.Items.Concat(second.Items).Select(i => i.Entry.ToString()).ToList();
        Assert.Equal(2, seen.Count);
        Assert.Contains(matchedEarly, seen);
        Assert.Contains(matchedLate, seen);
    }

    [Fact]
    public async Task A_feed_page_that_matches_nothing_still_returns_its_reached_cursor_for_the_next_call()
    {
        await using var host = await Hosts.StartAsync();
        await Entries.CreateAndPublishAsync(host, Entries.Author("Baseline"));
        await host.WaitForEventsAsync(Ct);
        var since = (await host.ExecuteAsync(new GetSyncChanges { Limit = 500 })).Next;

        await InsertNoiseAsync(host, 11_000);
        var matched = await Entries.CreateAndPublishAsync(host, Entries.Author("After the noise"));
        await host.WaitForEventsAsync(Ct);

        var first = await host.ExecuteAsync(new GetSyncChanges { Since = since, Limit = 500 });
        Assert.True(first.More);
        Assert.Empty(first.Items);
        Assert.NotEqual(since, first.Next);
        var log = host.Services.GetRequiredService<IStorage>().EventLog;
        var read = await log.ReadAsync(SyncCursor.Parse(since), EventsPerCall, Ct);
        Assert.Equal(EventsPerCall, read.Count);
        Assert.Equal(first.Next, SyncCursor.Format(read[^1].Cursor));

        var second = await host.ExecuteAsync(new GetSyncChanges { Since = first.Next, Limit = 500 });
        Assert.False(second.More);
        Assert.Equal(matched, Assert.Single(second.Items).Entry.ToString());
        Assert.NotEqual(first.Next, second.Next);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Pull_and_push_persist_the_cursor_of_a_zero_item_capped_page_and_continue(bool push)
    {
        await using var source = await AroniaTestHost.StartAsync<TestModel.TestModel>(
            cms => cms.AddSite<MainSite>().AddSite<DocsSite>(),
            configuration: new Dictionary<string, string?> { ["Aronia:EnvironmentName"] = "prod" }, listen: true);
        await Entries.CreateAndPublishAsync(source, Entries.Author("Baseline"));
        await source.WaitForEventsAsync(Ct);
        var token = (await source.ExecuteAsync(new CreateToken { Name = "Sync", Scopes = ["content:read"] })).Secret;
        await using var target = await AroniaTestHost.StartAsync<TestModel.TestModel>(
            cms => cms.AddSite<MainSite>().AddSite<DocsSite>(),
            configuration: new Dictionary<string, string?>
            {
                ["Aronia:Sync:Sources:prod:Url"] = source.Address!.ToString(),
                ["Aronia:Sync:Sources:prod:Token"] = token,
                ["Aronia:Sync:PushFrom:0"] = "prod",
            });

        if (push)
        {
            var baseline = await source.ExecuteAsync(new GetSyncChanges { Limit = 500 });
            Assert.False(baseline.More);
            var pushed = await target.ExecuteAsync(new SyncPush { Changes = baseline });
            while (pushed.More)
            {
                pushed = await target.ExecuteAsync(new SyncPush { Changes = baseline with { Items = [], Since = baseline.Next }, Finish = true });
            }
            Assert.Equal("published", pushed.Step);
        }
        else
        {
            var pulled = await target.ExecuteAsync(new SyncPull { Source = "prod" });
            while (pulled.More)
            {
                pulled = await target.ExecuteAsync(new SyncPull { Source = "prod" });
            }
            Assert.Equal("published", pulled.Step);
        }
        var before = (await target.ExecuteAsync(new ListSyncSources())).Items.Single().Cursor;
        Assert.NotNull(before);

        await InsertNoiseAsync(source, 11_000);
        var later = await Entries.CreateAndPublishAsync(source, Entries.Author("Later"));
        await source.WaitForEventsAsync(Ct);

        if (push)
        {
            var firstPage = await source.ExecuteAsync(new GetSyncChanges { Limit = 100, Since = before });
            Assert.True(firstPage.More);
            Assert.Empty(firstPage.Items);
            Assert.True(SyncCursor.Parse(firstPage.Next).IsAfter(SyncCursor.Parse(before)));
            var pushed = await target.ExecuteAsync(new SyncPush { Changes = firstPage });
            Assert.Equal("pushed", pushed.Step);
            Assert.True(pushed.More);
            Assert.Equal(firstPage.Next, pushed.Cursor);
            Assert.Null(pushed.Changeset);
            Assert.Empty(pushed.Applied);
            Assert.Equal(firstPage.Next, (await target.ExecuteAsync(new ListSyncSources())).Items.Single().Cursor);

            var secondPage = await source.ExecuteAsync(new GetSyncChanges { Limit = 100, Since = firstPage.Next });
            Assert.False(secondPage.More);
            Assert.Contains(secondPage.Items, i => i.Entry == Guid.Parse(later));
            var applied = await target.ExecuteAsync(new SyncPush { Changes = secondPage });
            Assert.Contains(applied.Applied, a => a.Entry == Guid.Parse(later));
            while (applied.More)
            {
                applied = await target.ExecuteAsync(new SyncPush { Changes = secondPage with { Items = [], Since = secondPage.Next }, Finish = true });
            }
            Assert.Equal("published", applied.Step);
        }
        else
        {
            var firstPage = await target.ExecuteAsync(new SyncPull { Source = "prod" });
            Assert.Equal("pulled", firstPage.Step);
            Assert.True(firstPage.More);
            Assert.Null(firstPage.Changeset);
            Assert.Empty(firstPage.Applied);
            Assert.Empty(firstPage.Conflicts);
            Assert.True(SyncCursor.Parse(firstPage.Cursor!).IsAfter(SyncCursor.Parse(before)));
            Assert.Equal(firstPage.Cursor, (await target.ExecuteAsync(new ListSyncSources())).Items.Single().Cursor);

            var applied = firstPage;
            while (applied.More)
            {
                applied = await target.ExecuteAsync(new SyncPull { Source = "prod" });
            }
            Assert.Equal("published", applied.Step);
        }
        (await target.Query.GetJson($"entries/{later}?site=docs&locale=en")).Expect(HttpStatusCode.OK);
    }

    /// <summary>Appends non-published events, which the change feed reads over without naming an entry.</summary>
    private static async Task InsertNoiseAsync(AroniaTestHost host, int count)
    {
        Assert.Equal(0, count % 100);
        const string actor = """'{"kind":"system","id":"system","client":null}'""";
        var rows = count / 100;
        await Database.ExecuteAsync(host, TestDb.Either($$"""
            INSERT INTO aronia.events (id, type, retention, actor, payload, at)
            SELECT gen_random_uuid(), 'test.noise', 'audit', {{actor}}::jsonb, '{}'::jsonb, now()
            FROM generate_series(1, {{count}})
            """, $$"""
            WITH RECURSIVE a(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM a WHERE i < 100),
                           b(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM b WHERE i < {{rows}})
            INSERT INTO events (id, type, retention, actor, payload, at)
            SELECT uuidv7(), 'test.noise', 'audit', {{actor}}, '{}', strftime('%Y-%m-%dT%H:%M:%f000Z', 'now')
            FROM a CROSS JOIN b
            """));
    }
}
