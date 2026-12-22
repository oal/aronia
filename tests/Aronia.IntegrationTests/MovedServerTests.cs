using System.Net;
using System.Text.Json.Nodes;
using Aronia.Events;
using Aronia.Sync;
using Aronia.Postgres;
using Aronia.Search;
using Aronia.Storage;
using Aronia.Testing;
using Aronia.TestModel;
using Aronia.TestStorage;
using Aronia.Webhooks;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Aronia.IntegrationTests;

/// <summary>
/// A database moved to another Postgres server with <c>pg_dump</c>: the event log's transaction ids are the old server's, which the
/// new one, counting from its own, may take a long time to reach (ADR 0022's <i>Another server's ids</i>). Every consumer goes on where it was.
/// </summary>
public sealed class MovedServerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static void SkipOnSqlite() =>
        Assert.SkipWhen(SqliteTestStorage.Selected, "About Postgres' transaction ids. SQLite's log is ordered by position alone.");

    private static void Configure(Hosting.AroniaBuilder cms)
    {
        cms.AddSite<MainSite>().AddSite<DocsSite>().AddJob<NotifyJob, NotifyInput>().AddEventHandler<QueueOnPublish>().AddEventHandler<FailingHandler>();
        cms.Services.AddSingleton<HandlerProbe>();
    }

    private static Task<AroniaTestHost> StartAsync(AroniaPostgres? server = null) => AroniaTestHost.StartAsync<TestModel.TestModel>(Configure, server: server);

    private static IEventLog Log(AroniaTestHost host) => host.Services.GetRequiredService<IStorage>().EventLog;

    private static string NameOf(AroniaTestHost host) => new NpgsqlConnectionStringBuilder(host.ConnectionString).Database!;

    private static async Task<List<string>> SearchAsync(AroniaTestHost host, string text) =>
        [.. (await host.Query.GetJson($"search?site=docs&q={text}")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray().Select(i => (string)i!["id"]!)];

    /// <summary>The feed read from a cursor to its end: the entries it names, and where to go on.</summary>
    private static async Task<(List<string> Entries, string Next)> FeedAsync(AroniaTestHost host, string? since = null)
    {
        var feed = (await host.Query.GetJson("feed?site=docs&limit=100" + (since is null ? "" : "&since=" + Uri.EscapeDataString(since)))).Expect(HttpStatusCode.OK).Json;
        Assert.False((bool)feed["more"]!);
        return ([.. feed["items"]!.AsArray().Select(i => (string)i!["id"]!).Distinct()], (string)feed["next"]!);
    }

    [Fact]
    public async Task A_dump_restored_on_another_server_is_read_on_from_where_every_consumer_was()
    {
        SkipOnSqlite();
        await using var old = await AroniaPostgres.StartAsync(new Dictionary<string, string>());
        await using var receiver = await FakeReceiver.StartAsync();
        byte[] dump;
        string author, root, waiting, cursor, syncCursor;
        await using (var source = await StartAsync(old))
        {
            // A server that has been in use for a while.
            await Database.ExecuteAsync(source, "CREATE PROCEDURE burn() LANGUAGE plpgsql AS $$ BEGIN FOR i IN 1..50000 LOOP PERFORM pg_current_xact_id(); COMMIT; END LOOP; END $$");
            await Database.ExecuteAsync(source, "CALL burn()");
            (await source.Authoring.PostJson("webhooks", new JsonObject { ["name"] = "front-end", ["url"] = receiver.Url("hook"), ["events"] = new JsonArray("entry.published") }))
                .Expect(HttpStatusCode.Created);
            source.Clock.Advance(TimeSpan.FromSeconds(1));
            (author, root) = await Entries.DocsRootAsync(source);
            await RunAsync(source);
            Assert.Equal(2, receiver.Requests.Count);
            (_, cursor) = await FeedAsync(source);
            syncCursor = (await source.ExecuteAsync(new GetSyncChanges())).Next!;
            // Published, and nobody has read of it when the dump is made.
            waiting = await Entries.CreateAndPublishAsync(source, Entries.Article("waiting", "Waiting", author, parent: root));
            dump = await old.DumpAsync(NameOf(source), Ct);
        }
        receiver.Requests.Clear();

        await using var server = await AroniaPostgres.StartAsync(new Dictionary<string, string>());
        var host = await StartAsync(server);
        try
        {
            await Database.ExecuteAsync(host, "DROP SCHEMA aronia CASCADE");
            await server.RestoreAsync(NameOf(host), dump, Ct);
            Assert.True(await Database.ScalarAsync(host, "SELECT (SELECT max(tx_id) FROM aronia.events)::text::bigint - pg_snapshot_xmax(pg_current_snapshot())::text::bigint") > 10_000);
            host = await host.RestartAsync();
            var published = await Entries.CreateAndPublishAsync(host, Entries.Article("published", "Published", author, parent: root));

            await RunAsync(host);

            // What was waiting and what came after, once each (in any order: the sender sends several at a time); nothing of what they had before.
            Assert.Equal(new[] { waiting, published }.Order(), receiver.Requests.Select(r => (string)JsonNode.Parse(r.Body)!["data"]!["entryId"]!).Order());
            Assert.Equal(2, host.Services.GetRequiredService<HandlerProbe>().CallsOf("test.queue"));
            Assert.Equal([waiting], await SearchAsync(host, "Waiting"));
            Assert.Equal([published], await SearchAsync(host, "Published"));
            Assert.All((await host.Authoring.GetJson("status")).Expect(HttpStatusCode.OK).Json["consumers"]!.AsArray(), c => Assert.Equal(0, (long)c!["pending"]!));

            // A reader with a cursor of the old server's is told to start over, rather than that there is nothing new.
            (await host.Query.GetJson("feed?site=docs&since=" + Uri.EscapeDataString(cursor))).Problem(HttpStatusCode.BadRequest, "usage", "badCursor");
            (await host.Authoring.GetJson("sync/changes?since=" + Uri.EscapeDataString(syncCursor))).Problem(HttpStatusCode.BadRequest, "usage", "badCursor");
            var (entries, next) = await FeedAsync(host);
            Assert.Equal(new[] { author, root, waiting, published }.Order(), entries.Order());
            var later = await Entries.CreateAndPublishAsync(host, Entries.Article("later", "Later", author, parent: root));
            await host.WaitForEventsAsync(Ct);
            Assert.Contains(later, (await FeedAsync(host, next)).Entries);
        }
        finally
        {
            await host.DisposeAsync();
        }

        static async Task RunAsync(AroniaTestHost host)
        {
            await host.RunEventHandlersAsync(cancellationToken: Ct);
            await host.Services.GetRequiredService<SearchIndexer>().RunAsync(Ct);
            await host.Services.GetRequiredService<WebhookDispatcher>().RunAsync(Ct);
            await host.Services.GetRequiredService<WebhookSender>().RunAsync(Ct);
        }
    }

    // Without a second server: the database of the shared one, with ids far ahead of it.

    private const string Ahead = "(tx_id::text::bigint + 1000000000)::text::xid8";

    private static async Task MoveAsync(AroniaTestHost host)
    {
        await host.WaitForEventsAsync(Ct);
        await Database.ExecuteAsync(host, $"UPDATE aronia.events SET tx_id = {Ahead}");
        await Database.ExecuteAsync(host, $"UPDATE aronia.consumers SET tx_id = {Ahead} WHERE position > 0");
        await Database.ExecuteAsync(host, $"UPDATE aronia.handler_failures SET tx_id = {Ahead}");
    }

    private static async Task InsertAsync(AroniaTestHost host, string type, long tx) =>
        await Database.ExecuteAsync(host,
            "INSERT INTO aronia.events (id, type, retention, actor, payload, at, tx_id) VALUES (uuidv7(), $1, 'audit', '{\"kind\":\"system\",\"id\":\"system\",\"client\":null}', '{}', now(), $2::text::xid8)",
            type, tx);

    private static async Task<List<long>> UnreadAsync(AroniaTestHost host, EventCursor cursor)
    {
        await host.WaitForEventsAsync(Ct);
        return [.. (await Log(host).ReadAsync(cursor, 10_000, Ct)).Select(e => e.Position)];
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Every_consumer_has_the_same_events_left_wherever_it_was(int seed)
    {
        SkipOnSqlite();
        var random = new Random(seed);
        var host = await StartAsync();
        try
        {
            await Database.ExecuteAsync(host, "DELETE FROM aronia.consumers");
            // Transactions of several events that overlapped: their ids and positions don't follow each other.
            const long First = 5_000_000_000;
            for (var i = 0; i < 80; i++)
            {
                await InsertAsync(host, "test.event", First + i / 4 + random.Next(6));
            }
            var order = new List<EventCursor>();
            await using (var connection = await TestDb.OpenAsync(host.ConnectionString))
            await using (var command = connection.Command("SELECT tx_id::text, position FROM aronia.events e ORDER BY e.tx_id, position"))
            await using (var reader = await command.ExecuteReaderAsync(Ct))
            {
                while (await reader.ReadAsync(Ct))
                {
                    order.Add(new EventCursor(ulong.Parse(reader.GetString(0), System.Globalization.CultureInfo.InvariantCulture), reader.GetInt64(1)));
                }
            }
            // One that never read, one at the end, and others anywhere, some at the same place.
            var left = new Dictionary<string, List<long>> { ["start"] = [.. order.Select(e => e.Position)], ["end"] = [] };
            await PutAsync("start", EventCursor.Start);
            await PutAsync("end", order[^1]);
            for (var i = 0; i < 12; i++)
            {
                var at = random.Next(order.Count);
                left[$"c{i}"] = [.. order.Skip(at + 1).Select(e => e.Position)];
                await PutAsync($"c{i}", order[at]);
            }

            host = await host.RestartAsync();
            await InsertAsync(host, "test.new", await Database.ScalarAsync(host, "SELECT pg_current_xact_id()::text::bigint"));
            var last = await Database.ScalarAsync(host, "SELECT max(position) FROM aronia.events");
            foreach (var (name, positions) in left)
            {
                var unread = await UnreadAsync(host, (await Log(host).GetCursorAsync(name, Ct))!.Value);
                Assert.Equal(last, unread[^1]);
                Assert.Equal(positions.Order(), unread.SkipLast(1).Order());
            }

            // Nothing is left to do: the next start writes nothing.
            const string State = "SELECT md5(string_agg(e::text, ' ' ORDER BY position)) || (SELECT string_agg(c::text, ' ' ORDER BY name) FROM aronia.consumers c WHERE name NOT LIKE 'handler:%') FROM (SELECT position, tx_id, xmin FROM aronia.events) e";
            var before = await Database.ScalarTextAsync(host, State);
            host = await host.RestartAsync();
            Assert.Equal(before, await Database.ScalarTextAsync(host, State));
        }
        finally
        {
            await host.DisposeAsync();
        }

        async Task PutAsync(string name, EventCursor cursor) =>
            await Database.ExecuteAsync(host, "INSERT INTO aronia.consumers (name, tx_id, position, updated_at) VALUES ($1, $2::text::xid8, $3, now())", name, (long)cursor.TxId, cursor.Position);
    }

    [Fact]
    public async Task Hosts_that_start_at_once_number_the_log_once_and_a_failed_event_is_still_retried_and_then_passed()
    {
        SkipOnSqlite();
        var host = await StartAsync();
        try
        {
            var (author, root) = await Entries.DocsRootAsync(host);
            await host.RunEventHandlersAsync(cancellationToken: Ct);
            var failing = await Entries.CreateAsync(host, Entries.Article("failing", "Failing", author, parent: root));
            host.Services.GetRequiredService<HandlerProbe>().FailOn[Guid.Parse(failing)] = true;
            (await host.Authoring.PostJson($"entries/{failing}/publish")).Expect(HttpStatusCode.OK);
            await host.RunEventHandlersAsync("test.failing", Ct);
            Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.handler_failures WHERE state = 'retrying'"));
            await MoveAsync(host);

            var others = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => host.StartReplicaAsync()));
            foreach (var other in others)
            {
                await other.DisposeAsync();
            }
            host = await host.RestartAsync();

            // The failure is still its event's, and the cursor waits before it.
            Assert.Equal(1, await Database.ScalarAsync(host, """
                SELECT count(*) FROM aronia.handler_failures f JOIN aronia.events e ON e.id = f.event_id AND e.tx_id = f.tx_id AND e.position = f.position
                JOIN aronia.consumers c ON c.name = 'handler:test.failing' AND (c.tx_id, c.position) < (f.tx_id, f.position)
                """));
            host.Clock.Advance(TimeSpan.FromHours(1));
            await host.RunEventHandlersAsync(cancellationToken: Ct);
            var probe = host.Services.GetRequiredService<HandlerProbe>();
            Assert.Equal(1, probe.CallsOf("test.failing"));
            Assert.Equal(1, probe.CallsOf("test.queue"));
            Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.handler_failures"));
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task What_was_written_on_the_new_server_before_the_log_was_numbered_is_read_too()
    {
        SkipOnSqlite();
        var host = await StartAsync();
        try
        {
            var (author, root) = await Entries.DocsRootAsync(host);
            await host.RunEventHandlersAsync(cancellationToken: Ct);
            await MoveAsync(host);
            await Entries.CreateAndPublishAsync(host, Entries.Article("between", "Between", author, parent: root));

            host = await host.RestartAsync();
            await host.RunEventHandlersAsync(cancellationToken: Ct);
            Assert.Equal(1, host.Services.GetRequiredService<HandlerProbe>().CallsOf("test.queue"));
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_cursor_from_before_the_move_is_refused_after_the_new_server_has_reached_its_id_too()
    {
        SkipOnSqlite();
        var host = await StartAsync();
        try
        {
            await Entries.DocsRootAsync(host);
            await host.WaitForEventsAsync(Ct);
            // These ids are in this server's range, as the old ones are once it has got that far.
            var before = await Log(host).GetEndAsync(Ct);
            Assert.True(await Log(host).KnowsAsync(before, Ct));
            await MoveAsync(host);
            host = await host.RestartAsync();
            Assert.False(await Log(host).KnowsAsync(before, Ct));
            Assert.True(await Log(host).KnowsAsync(await Log(host).GetEndAsync(Ct), Ct));
            Assert.True(await Log(host).KnowsAsync(EventCursor.Start, Ct));

            // Also when the event it names has been pruned.
            await Database.ExecuteAsync(host, "DELETE FROM aronia.events WHERE position = $1", before.Position);
            Assert.False(await Log(host).KnowsAsync(before, Ct));

            // One given out here is known, its event pruned or not.
            await Entries.CreateAndPublishAsync(host, Entries.Author("Nora"));
            await host.WaitForEventsAsync(Ct);
            var here = await Log(host).GetEndAsync(Ct);
            Assert.True(await Log(host).KnowsAsync(here, Ct));
            await Database.ExecuteAsync(host, "DELETE FROM aronia.events WHERE position = $1", here.Position);
            Assert.True(await Log(host).KnowsAsync(here, Ct));
        }
        finally
        {
            await host.DisposeAsync();
        }
    }
}
