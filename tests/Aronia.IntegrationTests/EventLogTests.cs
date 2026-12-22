using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Aronia.Events;
using Aronia.Storage;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>
/// The event log: appended in the writing transaction, read by consumers in (transaction, position) order up to the
/// oldest transaction still in flight, so an event a late-committing transaction wrote is never skipped.
/// </summary>
public sealed class EventLogTests
{
    internal static async Task InsertEventAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string type)
    {
        await using var command = new NpgsqlCommand(
            "INSERT INTO aronia.events (id, type, retention, actor, payload, at) VALUES (uuidv7(), $1, 'audit', '{\"kind\":\"system\",\"id\":\"system\",\"client\":null}', '{}', now())",
            connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = type });
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// Reads until <paramref name="count"/> events have arrived. The visibility horizon is cluster-wide, so transactions
    /// of other tests' databases on the same server can hold events back for a moment; that delays them, never skips them.
    /// </summary>
    private static async Task<List<string>> DrainAsync(IEventLog log, string consumer, int count)
    {
        var seen = new List<string>();
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (seen.Count < count && DateTime.UtcNow < deadline)
        {
            seen.AddRange(await DrainAsync(log, consumer));
            if (seen.Count < count)
            {
                await Task.Delay(50, TestContext.Current.CancellationToken);
            }
        }
        return seen;
    }

    /// <summary>Reads the whole log until it satisfies <paramref name="done"/> (see <see cref="DrainAsync(IEventLog, string, int)"/> for why it may take a moment).</summary>
    private static async Task<IReadOnlyList<LoggedEvent>> ReadUntilAsync(IEventLog log, Func<IReadOnlyList<LoggedEvent>, bool> done)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (true)
        {
            var events = await log.ReadAsync(EventCursor.Start, 10_000, TestContext.Current.CancellationToken);
            if (done(events) || DateTime.UtcNow > deadline)
            {
                return events;
            }
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
    }

    private static async Task<List<string>> DrainAsync(IEventLog log, string consumer)
    {
        var seen = new List<string>();
        while (true)
        {
            await using var batch = await log.ClaimAsync(consumer, 100, TestContext.Current.CancellationToken);
            Assert.NotNull(batch);
            if (batch.Events.Count == 0)
            {
                return seen;
            }
            seen.AddRange(batch.Events.Select(e => e.Event.Type));
            await batch.AcknowledgeAsync(batch.Events[^1].Cursor, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task Consumers_read_every_event_once_in_order()
    {
        await using var host = await Hosts.StartAsync();
        var log = host.Services.GetRequiredService<IStorage>().EventLog;
        var start = await DrainAsync(log, "test", 1);

        var id = await Entries.CreateAsync(host, Entries.LandingPage("home", site: "main"));
        await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));

        var read = await DrainAsync(log, "test", 6);
        Assert.Equal(["entry.created", "entry.draftSaved", "entry.created", "entry.draftSaved", "entry.draftSaved", "entry.published"], read);
        Assert.Empty(await DrainAsync(log, "test"));
        Assert.NotNull(await log.GetCursorAsync("test", TestContext.Current.CancellationToken));
        Assert.Contains("schema.applied", start);

        var all = await ReadUntilAsync(log, events => events.Any(e => e.Event.Type == "entry.published"));
        var created = all.First(e => e.Event.Type == "entry.created");
        Assert.Equal(Guid.Parse(id), created.Event.EntryId);
        Assert.Equal("landingPage", (string?)created.Event.Payload["type"]);
        Assert.Equal(EventRetention.Audit, created.Event.Retention);
        Assert.Equal(EventRetention.Draft, all.First(e => e.Event.Type == "entry.draftSaved").Event.Retention);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_event_from_a_transaction_that_commits_late_is_never_skipped(bool lateWritesFirst)
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "With one writer, transactions commit in the order of their events.");
        await using var host = await Hosts.StartAsync();
        var log = host.Services.GetRequiredService<IStorage>().EventLog;
        await DrainAsync(log, "test", 1);
        var ct = TestContext.Current.CancellationToken;

        // A (the late transaction) starts first. Either it writes its event first, so its position is lower than B's
        // although it commits after B (a cursor on position alone would skip it), or it writes last, so its position is
        // higher but its transaction id lower.
        await using var a = new NpgsqlConnection(host.ConnectionString);
        await a.OpenAsync(ct);
        await using var ta = await a.BeginTransactionAsync(ct);
        if (lateWritesFirst)
        {
            await InsertEventAsync(a, ta, "test.a");
        }
        else
        {
            await using var xid = new NpgsqlCommand("SELECT pg_current_xact_id()", a, ta);
            await xid.ExecuteScalarAsync(ct);
        }

        await using (var b = new NpgsqlConnection(host.ConnectionString))
        {
            await b.OpenAsync(ct);
            await using var tb = await b.BeginTransactionAsync(ct);
            await InsertEventAsync(b, tb, "test.b");
            await tb.CommitAsync(ct);
        }
        if (!lateWritesFirst)
        {
            await InsertEventAsync(a, ta, "test.a");
        }

        // B has committed, but A is still in flight with an older transaction id: nothing is handed out yet, because a
        // reader that took B and moved its cursor past it might never see A.
        Assert.Empty(await DrainAsync(log, "test"));

        await ta.CommitAsync(ct);
        Assert.Equal(["test.a", "test.b"], await DrainAsync(log, "test", 2));
        Assert.Empty(await DrainAsync(log, "test"));
        Assert.Equal(lateWritesFirst ? 1 : 0, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.events a, aronia.events b WHERE a.type = 'test.a' AND b.type = 'test.b' AND a.position < b.position"));
    }

    [Fact]
    public async Task A_consumer_is_claimed_by_one_worker_at_a_time()
    {
        await using var host = await Hosts.StartAsync();
        var log = host.Services.GetRequiredService<IStorage>().EventLog;
        await using var first = await log.ClaimAsync("indexer", 10, TestContext.Current.CancellationToken);
        Assert.NotNull(first);
        Assert.Null(await log.ClaimAsync("indexer", 10, TestContext.Current.CancellationToken));
        await using var other = await log.ClaimAsync("webhooks", 10, TestContext.Current.CancellationToken);
        Assert.NotNull(other);

        // Releasing without acknowledging leaves the cursor where it was.
        var count = first.Events.Count;
        await first.DisposeAsync();
        await using var again = await log.ClaimAsync("indexer", 10, TestContext.Current.CancellationToken);
        Assert.Equal(count, again!.Events.Count);
    }

    [Fact]
    public async Task Every_event_type_declares_a_retention_class_and_payloads_are_typed()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var log = host.Services.GetRequiredService<IStorage>().EventLog;
        var events = await ReadUntilAsync(log, all => all.Any(e => e.Event.Type == "entry.published" && e.Event.EntryId == Guid.Parse(root)));

        Assert.All(events, e => Assert.Equal(EventTypes.All.Single(t => t.Name == e.Event.Type).Retention, e.Event.Retention));
        var published = events.Last(e => e.Event.Type == "entry.published" && e.Event.EntryId == Guid.Parse(root)).Event;
        Assert.Equal(["en"], JsonAssert.Strings(published.Payload["locales"]));
        var parts = published.Payload["parts"]!.AsArray();
        Assert.Equal(2, parts.Count);
        Assert.Contains(parts, p => p!["locale"] is null);
        Assert.Contains(parts, p => (string?)p!["locale"] == "en");
        Assert.Equal("/en", (string?)published.Payload["routes"]![0]!["path"]);
        Assert.Equal(Aronia.Operations.ActorKind.User, published.Actor.Kind);
        _ = author;
    }
}
