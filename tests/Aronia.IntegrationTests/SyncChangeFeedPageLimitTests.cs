using Microsoft.Extensions.DependencyInjection;
using Aronia.Storage;
using Aronia.Sync;
using Aronia.Testing;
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
