using System.Collections.Concurrent;
using System.Net;
using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Events;
using Aronia.Hosting;
using Aronia.Jobs;
using Aronia.Operations;
using Aronia.Operations.Changesets;
using Aronia.Operations.Entries;
using Aronia.Plans;
using Aronia.Postgres;
using Aronia.Problems;
using Aronia.Storage;
using Aronia.TestStorage;
using Aronia.Testing;
using Aronia.Webhooks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Aronia.IntegrationTests;

/// <summary>
/// A write waits for what another transaction holds for a bounded time (ADR 0022's <i>Waiting</i>) and then answers a
/// typed 503, never the database's command timeout (issue 730).
/// </summary>
public sealed class LockWaitTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<AroniaTestHost> StartAsync() =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<TestModel.MainSite>().AddSite<TestModel.DocsSite>(),
            configuration: new Dictionary<string, string?> { ["Aronia:Storage:EntriesWait"] = "00:00:01" });

    /// <summary>A transaction that holds a lock until it is disposed. Async, so SQLite's ambient session doesn't reach the caller.</summary>
    private static async Task<IStorageSession> HoldAsync(AroniaTestHost host, Func<IStorageSession, ValueTask> take)
    {
        var session = await host.Services.GetRequiredService<IStorage>().BeginAsync(Ct);
        await take(session);
        return session;
    }

    /// <summary>SQLite has one right to write and can't say what its holder is doing, so there every wait is <c>writeBusy</c>.</summary>
    private static string Reason(string onPostgres) => SqliteTestStorage.Selected ? "writeBusy" : onPostgres;

    [Fact]
    public async Task A_write_into_a_busy_changeset_says_so_and_says_to_retry()
    {
        await using var host = await StartAsync();
        var page = await Routes.PageAsync(host, "home");
        var changeset = (Guid)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "Held" })).Expect(HttpStatusCode.Created).Json["id"]!;
        var write = new JsonObject { ["changeset"] = changeset.ToString(), ["set"] = new JsonObject { ["summary"] = "Later" } };
        await using (await HoldAsync(host, async s => await s.Content.LockChangesetAsync(changeset, exclusive: true, Ct)))
        {
            var refused = await host.Authoring.PatchJson($"entries/{page}", write.DeepClone());
            refused.Problem(HttpStatusCode.ServiceUnavailable, "unavailable", Reason("changesetBusy"));
            Assert.Equal("5", refused.Header("Retry-After"));
        }
        (await host.Authoring.PatchJson($"entries/{page}", write.DeepClone())).Expect(HttpStatusCode.OK);
    }

    // Every statement that takes an advisory lock (Postgres)

    private static void SkipOnSqlite() =>
        Assert.SkipWhen(SqliteTestStorage.Selected, "About Postgres' advisory locks. SQLite has the one writer, which the tests above hold.");

    private static readonly Guid First = new("01900000-0000-7000-8000-000000000001");

    private static List<Guid> Ids(int count) => [First, .. Enumerable.Range(1, count - 1).Select(_ => Guid.CreateVersion7()).Order()];

    private static ValueTask TakeAsync(IStorageSession s, string what) => what switch
    {
        "publish" => s.Content.AcquirePublishLockAsync(Ct),
        "changeset" => new ValueTask(s.Content.LockChangesetAsync(First, exclusive: true, Ct).AsTask()),
        "placement" => s.Content.LockPlacementAsync("main", null, First, beforeWrites: false, Ct),
        "entry" => s.Content.LockEntriesAsync(Ids(1), Ct),
        "entries" => s.Content.LockEntriesAsync(Ids(5), Ct),
        "manyEntries" => s.Content.LockEntriesAsync(Ids(80), Ct),
        "allDraftRoutes" => new ValueTask(s.Content.LockDraftRoutesAsync(null, Ct).AsTask()),
        "draftRoutes" => new ValueTask(s.Content.LockDraftRoutesAsync(First, Ct).AsTask()),
        "userAccess" => s.Identity.LockUserAccessAsync("someone", exclusive: true, Ct),
        "tokens" => s.Operations.LockTokensAsync(Ct),
        "consumer" => s.Events.ClaimConsumerAsync("someone", Ct),
        "comments" => new ValueTask(s.Content.CountOpenCommentsForUpdateAsync(First, Ct).AsTask()),
        _ => throw new ArgumentOutOfRangeException(nameof(what)),
    };

    [Theory]
    [InlineData("publish", "writeBusy")]
    [InlineData("changeset", "changesetBusy")]
    [InlineData("placement", "writeBusy")]
    [InlineData("entry", "writeBusy")]
    [InlineData("entries", "writeBusy")]
    [InlineData("manyEntries", "writeBusy")]
    [InlineData("allDraftRoutes", "writeBusy")]
    [InlineData("draftRoutes", "writeBusy")]
    [InlineData("userAccess", "writeBusy")]
    [InlineData("tokens", "writeBusy")]
    [InlineData("consumer", "writeBusy")]
    [InlineData("comments", "writeBusy")]
    public async Task Every_advisory_lock_is_waited_for_a_bounded_time_and_leaves_lock_timeout_as_it_was(string what, string reason)
    {
        SkipOnSqlite();
        await using var host = await StartAsync();
        var storage = host.Services.GetRequiredService<IStorage>();

        await using (var free = await storage.BeginAsync(Ct))
        {
            await TakeAsync(free, what);
            Assert.Equal("0", await LockTimeoutAsync(free));
        }
        await using var holder = await HoldAsync(host, s => TakeAsync(s, what));
        await using var waiter = await storage.BeginAsync(Ct);
        var refused = await Assert.ThrowsAsync<ProblemException>(async () => await TakeAsync(waiter, what).AsTask().WaitAsync(TimeSpan.FromSeconds(20), Ct));
        Assert.Equal(reason, refused.Problem.Reason);
        Assert.False(storage.IsTransient(refused));
        Assert.True(storage.IsBusy(refused));
    }

    private static async Task<string?> LockTimeoutAsync(IStorageSession session)
    {
        await using var command = new NpgsqlCommand("SELECT current_setting('lock_timeout')", ((PostgresSession)session).Connection);
        return (string?)await command.ExecuteScalarAsync(Ct);
    }

    /// <summary>
    /// A database's own shorter <c>lock_timeout</c> stands, and a wait it ends on a row lock is <c>writeBusy</c> too: run again as
    /// for a deadlock, it would wait four times as long and then answer 500.
    /// </summary>
    [Fact]
    public async Task A_row_lock_that_the_databases_lock_timeout_ends_is_a_problem_and_not_run_again()
    {
        SkipOnSqlite();
        var logs = new ConcurrentQueue<string>();
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
        {
            cms.AddSite<TestModel.MainSite>().AddSite<TestModel.DocsSite>();
            cms.Services.AddSingleton<ILoggerProvider>(new Messages(logs));
        });
        var page = await Routes.PageAsync(host, "home");
        await Database.ExecuteAsync(host, "DO $$ BEGIN EXECUTE format('ALTER DATABASE %I SET lock_timeout = %L', current_database(), '500ms'); END $$");
        // A database's setting reaches new connections only.
        await using var restarted = await host.RestartAsync();
        var write = new JsonObject { ["set"] = new JsonObject { ["summary"] = "Later" } };

        await using (var other = new NpgsqlConnection(restarted.ConnectionString))
        {
            await other.OpenAsync(Ct);
            await using var transaction = await other.BeginTransactionAsync(Ct);
            await using var command = new NpgsqlCommand("SELECT 1 FROM aronia.entries WHERE id = $1 FOR UPDATE", other) { Parameters = { new() { Value = Guid.Parse(page) } } };
            await command.ExecuteScalarAsync(Ct);
            var refused = await restarted.Authoring.PatchJson($"entries/{page}", write.DeepClone());
            refused.Problem(HttpStatusCode.ServiceUnavailable, "unavailable", "writeBusy");
            Assert.DoesNotContain(logs, m => m.Contains("Retrying", StringComparison.Ordinal));
        }
        (await restarted.Authoring.PatchJson($"entries/{page}", write.DeepClone())).Expect(HttpStatusCode.OK);
    }

    private sealed class Messages(ConcurrentQueue<string> messages) : ILoggerProvider, ILogger
    {
        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            messages.Enqueue(formatter(state, exception));

        public void Dispose()
        {
        }
    }

    /// <summary>
    /// A statement that waits for two holders, one after the other, is within each wait's bound but not the command's timeout.
    /// The server answers the cancel, so this is a busy wait and not a database that stopped answering.
    /// </summary>
    [Fact]
    public async Task A_statement_that_waits_for_one_holder_after_another_past_the_command_timeout_is_busy()
    {
        SkipOnSqlite();
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
        {
            cms.AddSite<TestModel.MainSite>().AddSite<TestModel.DocsSite>();
            // Five seconds a lock, six for the whole statement.
            var postgres = (PostgresStorageOptions)cms.Services.Single(d => d.ServiceType == typeof(PostgresStorageOptions)).ImplementationInstance!;
            postgres.ConnectionString = new NpgsqlConnectionStringBuilder(postgres.ConnectionString) { CommandTimeout = 6 }.ConnectionString;
        }, configuration: new Dictionary<string, string?> { ["Aronia:Storage:EntriesWait"] = "00:00:05" });
        var (_, pages) = await Cs.PagesAsync(host, "a", "b");
        var changeset = await Cs.CreateAsync(host, "Both");
        foreach (var page in pages)
        {
            (await Cs.PatchAsync(host, page, changeset, new JsonObject { ["heading"] = "New" })).Expect(HttpStatusCode.OK);
        }
        var ids = pages.Select(Guid.Parse).Order().ToList();
        await using var second = await HoldAsync(host, s => s.Content.LockEntriesAsync([ids[1]], Ct));
        Task<Reply> publishing;
        await using (await HoldAsync(host, s => s.Content.LockEntriesAsync([ids[0]], Ct)))
        {
            publishing = host.Authoring.PostJson($"changesets/{changeset}/publish", null);
            while (await Database.ScalarAsync(host, "SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND NOT granted AND database = (SELECT oid FROM pg_database WHERE datname = current_database())") == 0)
            {
                Assert.False(publishing.IsCompleted);
                await Task.Delay(50, Ct);
            }
            await Task.Delay(TimeSpan.FromSeconds(3), Ct);
        }
        (await publishing.WaitAsync(TimeSpan.FromSeconds(30), Ct)).Problem(HttpStatusCode.ServiceUnavailable, "unavailable", "writeBusy");
    }

    // What runs outside a call

    private static Task<AroniaTestHost> StartHandlerAsync<THandler>(BusyProbe probe, string actor = "system:test.busy-handler")
        where THandler : class, IEventHandler =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
        {
            cms.Services.AddSingleton(probe);
            cms.AddSite<TestModel.MainSite>().AddSite<TestModel.DocsSite>().AddEventHandler<THandler>();
        }, configuration: new Dictionary<string, string?>
        {
            ["Aronia:Storage:EntriesWait"] = "00:00:01",
            ["Aronia:Access:Grants:handler:User"] = actor,
            ["Aronia:Access:Grants:handler:Roles:0"] = "admin",
        });

    private static async Task<JsonNode?> WaitingOnAsync(AroniaTestHost host, string handler) =>
        (await host.Authoring.GetJson("handlers")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray().Single(h => (string?)h!["name"] == handler)!["waitingOn"];

    [Fact]
    public async Task A_busy_handler_shows_what_it_waits_on_keeps_its_attempts_and_can_be_skipped()
    {
        var probe = new BusyProbe { Fails = true };
        await using var host = await StartHandlerAsync<BusyHandler>(probe);
        var page = await Routes.PageAsync(host, "home");
        async Task RunAsync()
        {
            await host.RunEventHandlersAsync(cancellationToken: Ct);
            host.Clock.Advance(TimeSpan.FromHours(1));
        }

        // One failure of its own, then busy: the count stays.
        await RunAsync();
        (probe.Fails, probe.Busy) = (false, true);
        await RunAsync();
        await RunAsync();
        var waiting = (await WaitingOnAsync(host, "test.busy-handler"))!;
        Assert.Equal(1, (int)waiting["attempts"]!);
        Assert.Equal("changesetBusy", (string?)waiting["reason"]);
        Assert.Contains("changeset", (string)waiting["error"]!, StringComparison.Ordinal);

        // Handled: nothing is left of it.
        probe.Busy = false;
        Assert.Equal(1, await host.RunEventHandlersAsync(cancellationToken: Ct));
        Assert.Equal(Guid.Parse(page), Assert.Single(probe.Handled));
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.handler_failures"));

        // Busy from the start: no attempt, and it can be skipped.
        probe.Busy = true;
        await Routes.PageAsync(host, "second", page);
        await RunAsync();
        Assert.Equal(0, (int)(await WaitingOnAsync(host, "test.busy-handler"))!["attempts"]!);
        var dry = (await host.Authoring.PostJson("handlers/test.busy-handler/skip?dryRun=true")).Expect(HttpStatusCode.OK);
        Assert.Equal("changesetBusy", (string?)dry.Json["skipped"]!["reason"]);
        var refused = await host.Authoring.PostJson("handlers/test.busy-handler/skip");
        Assert.Contains("waits for another operation", (string)refused.Json["detail"]!, StringComparison.Ordinal);
        Assert.DoesNotContain("failed on", (string)refused.Json["detail"]!, StringComparison.Ordinal);
        (await host.Authoring.PostConfirmed("handlers/test.busy-handler/skip")).Expect(HttpStatusCode.OK);
        Assert.Null(await WaitingOnAsync(host, "test.busy-handler"));
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.handler_failures WHERE state = 'parked'"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_handler_that_waits_for_every_entry_keeps_its_attempts(bool inItsOwnSession)
    {
        SkipEntriesOnSqlite("entries");
        var probe = new BusyProbe { LocksItself = inItsOwnSession };
        await using var host = await StartHandlerAsync<EntryWritingHandler>(probe, "system:test.entry-writing");
        probe.Entry = Guid.Parse(await Routes.PageAsync(host, "home"));

        await using (await HoldAsync(host, "entries", default))
        {
            await host.RunEventHandlersAsync(cancellationToken: Ct);
        }

        var waiting = (await WaitingOnAsync(host, "test.entry-writing"))!;
        Assert.Equal(0, (int)waiting["attempts"]!);
        Assert.Equal("entriesBusy", (string?)waiting["reason"]);
        var dry = (await host.Authoring.PostJson("handlers/test.entry-writing/skip?dryRun=true")).Expect(HttpStatusCode.OK);
        Assert.Equal("entriesBusy", (string?)dry.Json["skipped"]!["reason"]);
        host.Clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(1, await host.RunEventHandlersAsync(cancellationToken: Ct));
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.handler_failures"));
    }

    [Fact]
    public async Task A_handler_that_waits_for_itself_can_be_seen_and_skipped()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "On SQLite an operation a handler runs joins the handler's transaction, so it doesn't wait for it.");
        await using var host = await StartHandlerAsync<SelfWaitingHandler>(new BusyProbe(), "system:test.self-waiting");
        await Routes.PageAsync(host, "home");

        await host.RunEventHandlersAsync(cancellationToken: Ct);

        var waiting = (await WaitingOnAsync(host, "test.self-waiting"))!;
        Assert.Equal(0, (int)waiting["attempts"]!);
        (await host.Authoring.PostConfirmed("handlers/test.self-waiting/skip")).Expect(HttpStatusCode.OK);
        Assert.Null(await WaitingOnAsync(host, "test.self-waiting"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_busy_replay_is_parked_again_and_the_replays_behind_it_are_handled(bool waitsForItself)
    {
        Assert.SkipWhen(waitsForItself && SqliteTestStorage.Selected, "On SQLite an operation a handler runs joins the handler's transaction, so it doesn't wait for it.");
        var probe = new BusyProbe { Fails = true };
        await using var host = await StartHandlerAsync<ReplayedHandler>(probe, "system:test.replayed");
        var first = await Routes.PageAsync(host, "home");
        var second = await Routes.PageAsync(host, "second", first);
        async Task<JsonArray> ParkedAsync() =>
            (await host.Authoring.GetJson("handlers/failures?handler=test.replayed")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        async Task<JsonNode> ViewAsync() =>
            (await host.Authoring.GetJson("handlers")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray().Single(h => (string?)h!["name"] == "test.replayed")!;

        await host.RunEventHandlersAsync(cancellationToken: Ct);
        Assert.Equal(2, (await ParkedAsync()).Count);
        Assert.All(await ParkedAsync(), f => Assert.Null(f!["reason"]));

        (probe.Fails, probe.Entry) = (false, Guid.Parse(first));
        (probe.Busy, probe.WaitsForItself) = (!waitsForItself, waitsForItself);
        (await host.Authoring.PostJson("handlers/test.replayed/replay")).Expect(HttpStatusCode.OK);
        Assert.Equal(1, await host.RunEventHandlersAsync(cancellationToken: Ct));

        Assert.Equal(Guid.Parse(second), Assert.Single(probe.Handled));
        var left = Assert.Single(await ParkedAsync())!;
        Assert.Equal("parked", (string?)left["state"]);
        Assert.Equal(1, (int)left["attempts"]!);
        // SQLite can't say what its writer holds, but this handler throws the changeset's problem itself.
        Assert.Equal(waitsForItself ? "writeBusy" : "changesetBusy", (string?)left["reason"]);
        Assert.Contains("longer than a write waits", (string)left["error"]!, StringComparison.Ordinal);
        Assert.Equal(0, (int)(await ViewAsync())["replaying"]!);

        // Not tried again until someone asks.
        host.Clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(0, await host.RunEventHandlersAsync(cancellationToken: Ct));
        Assert.Equal((string?)left["lastFailedAt"], (string?)Assert.Single(await ParkedAsync())!["lastFailedAt"]);

        (probe.Busy, probe.WaitsForItself) = (false, false);
        (await host.Authoring.PostJson("handlers/test.replayed/replay")).Expect(HttpStatusCode.OK);
        Assert.Equal(1, await host.RunEventHandlersAsync(cancellationToken: Ct));
        Assert.Empty(await ParkedAsync());
    }

    // Startup (issue 779)

    private static Task<AroniaTestHost> StartLoggingAsync(ConcurrentQueue<string> logs) =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
        {
            cms.AddSite<TestModel.MainSite>().AddSite<TestModel.DocsSite>();
            cms.Services.AddSingleton<ILoggerProvider>(new Messages(logs));
        }, configuration: new Dictionary<string, string?> { ["Aronia:Storage:EntriesWait"] = "00:00:01" });

    /// <summary>A database that applied an older manifest, so that the next start has a rename to apply, under the publish lock.</summary>
    private static Task PretendOlderAsync(AroniaTestHost host) => SchemaPlanTests.PretendAppliedAsync(host, m =>
    {
        var page = SchemaPlanTests.Type(m, "landingPage");
        var heading = (JsonObject)page["fields"]!.AsArray().Single(f => (string?)f!["key"] == "heading")!;
        heading["key"] = "title";
        heading.Remove("renamedFrom");
        page["titleField"] = "title";
    });

    private static int Waits(ConcurrentQueue<string> logs) => logs.Count(m => m.StartsWith("Startup has waited", StringComparison.Ordinal));

    private static async Task SaidItWaitsAsync(ConcurrentQueue<string> logs, int times, Task starting)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        while (Waits(logs) < times)
        {
            if (starting.IsCompleted)
            {
                await starting;
                Assert.Fail("Startup didn't wait.");
            }
            await Task.Delay(50, deadline.Token);
        }
    }

    private static Task<long> OlderRevisionsAsync(AroniaTestHost host) => Database.ScalarAsync(host, "SELECT count(*) FROM aronia.schema_revisions");

    [Fact]
    public async Task A_start_with_a_plan_waits_for_the_publish_lock_past_what_a_write_waits_and_says_so()
    {
        var logs = new ConcurrentQueue<string>();
        await using var host = await StartLoggingAsync(logs);
        await PretendOlderAsync(host);
        var initializer = host.Services.GetRequiredService<AroniaInitializer>();
        initializer.SchemaWaits = (TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        Task starting;
        await using (await HoldAsync(host, s => s.Content.AcquirePublishLockAsync(Ct)))
        {
            starting = Task.Run(() => initializer.ApplySchemaAsync(Ct), Ct);
            // Several attempts, each as long as a write waits.
            await SaidItWaitsAsync(logs, 3, starting);
            Assert.Equal(1, await OlderRevisionsAsync(host));
        }
        await starting.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        Assert.Equal(2, await OlderRevisionsAsync(host));
        Assert.Contains(logs, m => m.StartsWith("Startup has waited", StringComparison.Ordinal)
            && m.Contains(SqliteTestStorage.Selected ? "right to write" : "publish lock", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_start_that_waits_ends_when_the_host_is_told_to_stop()
    {
        var logs = new ConcurrentQueue<string>();
        await using var host = await StartLoggingAsync(logs);
        await PretendOlderAsync(host);
        var initializer = host.Services.GetRequiredService<AroniaInitializer>();
        initializer.SchemaWaits = (TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        await using var holder = await HoldAsync(host, s => s.Content.AcquirePublishLockAsync(Ct));
        var starting = Task.Run(() => initializer.ApplySchemaAsync(stop.Token), Ct);
        // In its second, long, attempt.
        await SaidItWaitsAsync(logs, 1, starting);
        await Task.Delay(TimeSpan.FromSeconds(1), Ct);

        await stop.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => starting.WaitAsync(TimeSpan.FromSeconds(20), Ct));
    }

    [Fact]
    public async Task A_new_host_starts_once_the_publish_lock_is_free()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "A second process can't open a SQLite database, so nothing holds its writer while a host starts.");
        var logs = new ConcurrentQueue<string>();
        var host = await StartLoggingAsync(logs);
        await PretendOlderAsync(host);
        await using var other = new PostgresStorage(new PostgresStorageOptions { ConnectionString = host.ConnectionString });
        Task<AroniaTestHost> starting;
        await using (var holder = await other.BeginAsync(Ct))
        {
            await holder.Content.AcquirePublishLockAsync(Ct);
            starting = host.RestartAsync();
            await SaidItWaitsAsync(logs, 1, starting);
        }

        await using var restarted = await starting.WaitAsync(TimeSpan.FromSeconds(60), Ct);
        Assert.Equal(2, await OlderRevisionsAsync(restarted));
    }

    // What has acted outside Aronia is never run again for a wait

    [Theory]
    [InlineData("job")]
    [InlineData("handler")]
    [InlineData("http")]
    public async Task A_message_that_was_sent_is_not_sent_again_because_the_write_after_it_waited(string by)
    {
        await using var receiver = await FakeReceiver.StartAsync();
        var probe = new BusyProbe();
        var logs = new ConcurrentQueue<string>();
        var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
        {
            cms.Services.AddSingleton(probe);
            cms.AddSite<TestModel.MainSite>().AddSite<TestModel.DocsSite>().AddJob<SendJob>().AddEventHandler<SendingHandler>();
        }, configuration: new Dictionary<string, string?>
        {
            ["Aronia:Storage:EntriesWait"] = "00:00:01",
            ["Aronia:Access:Grants:job:User"] = "system:test.send",
            ["Aronia:Access:Grants:job:Roles:0"] = "admin",
            ["Aronia:Access:Grants:handler:User"] = "system:test.sending-handler",
            ["Aronia:Access:Grants:handler:Roles:0"] = "admin",
        });
        if (!SqliteTestStorage.Selected)
        {
            // No advisory lock stands between the message and its record: the database's own limit ends the wait here.
            await Database.ExecuteAsync(host, "DO $$ BEGIN EXECUTE format('ALTER DATABASE %I SET lock_timeout = %L', current_database(), '500ms'); END $$");
            host = await host.RestartAsync();
        }
        await using var disposing = host;
        probe.Webhook = Guid.Parse((string)(await host.Authoring.PostJson("webhooks", new JsonObject
        {
            ["name"] = "front-end", ["url"] = receiver.Url(), ["events"] = new JsonArray("entry.*"),
        })).Expect(HttpStatusCode.Created).Json["webhook"]!["id"]!);

        // The receiver takes what the send's record needs before it answers.
        var held = new TaskCompletionSource<IAsyncDisposable>(TaskCreationOptions.RunContinuationsAsynchronously);
        receiver.Respond = async context =>
        {
            if (!held.Task.IsCompleted)
            {
                held.TrySetResult(await HoldDeliveriesAsync(host));
            }
            context.Response.StatusCode = 204;
        };

        if (by == "handler")
        {
            await Routes.PageAsync(host, "home");
        }
        else if (by == "job")
        {
            (await host.Authoring.PostJson("jobs/test.send/run", new JsonObject())).Expect(HttpStatusCode.Accepted);
        }
        var path = $"webhooks/{probe.Webhook}/test";
        Task working = by switch
        {
            "job" => host.Services.GetRequiredService<JobScheduler>().RunPendingAsync(Ct),
            "handler" => host.RunEventHandlersAsync(cancellationToken: Ct),
            _ => host.Authoring.PostConfirmed(path),
        };
        var hold = await held.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        // Several times what a write waits here.
        await Task.Delay(TimeSpan.FromSeconds(5), Ct);
        await hold.DisposeAsync();
        await working.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        Assert.Single(receiver.Requests);
        if (by == "handler")
        {
            // A failure like any other, so the handler's attempts bound what it sends again.
            Assert.Equal(1, await Database.ScalarAsync(host, "SELECT attempts FROM aronia.handler_failures"));
        }
        if (working is Task<Reply> call)
        {
            var reply = await call;
            reply.Problem(HttpStatusCode.Conflict, "conflict", "concurrentChange");
            Assert.Null(reply.Header("Retry-After"));
        }
    }

    private static async Task<IAsyncDisposable> HoldDeliveriesAsync(AroniaTestHost host)
    {
        if (SqliteTestStorage.Selected)
        {
            // Any write lock is the one right to write.
            return await HoldAsync(host, async s => await s.Content.LockChangesetAsync(First, exclusive: true, CancellationToken.None));
        }
        var connection = new NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync();
        var transaction = await connection.BeginTransactionAsync();
        await using var command = new NpgsqlCommand("LOCK TABLE aronia.webhook_deliveries IN EXCLUSIVE MODE", connection, transaction);
        await command.ExecuteNonQueryAsync();
        return connection;
    }

    [Fact]
    public async Task A_job_that_times_out_while_it_waits_says_what_it_waited_for()
    {
        var probe = new BusyProbe();
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
        {
            cms.Services.AddSingleton(probe);
            cms.AddSite<TestModel.MainSite>().AddSite<TestModel.DocsSite>().AddJob<ImpatientJob>();
        }, configuration: new Dictionary<string, string?>
        {
            ["Aronia:Storage:EntriesWait"] = "00:00:01",
            ["Aronia:Access:Grants:busy:User"] = "system:test.impatient-write",
            ["Aronia:Access:Grants:busy:Roles:0"] = "admin",
        });
        probe.Entry = Guid.Parse(await Routes.PageAsync(host, "home"));
        probe.Changeset = Guid.Parse(await Cs.CreateAsync(host, "Held"));
        var run = (await host.Authoring.PostJson("jobs/test.impatient-write/run", new JsonObject())).Expect(HttpStatusCode.Accepted);

        var working = host.Services.GetRequiredService<JobScheduler>().RunPendingAsync(Ct);
        await probe.Started.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        await using (await HoldAsync(host, async s => await s.Content.LockChangesetAsync(probe.Changeset, exclusive: true, Ct)))
        {
            probe.Go.SetResult();
            // Past the job's timeout.
            await Task.Delay(TimeSpan.FromSeconds(7), Ct);
        }
        // On SQLite the outcome is written once the writer is free.
        await working.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        var view = (await host.Authoring.GetJson($"jobs/runs/{(string)run.Json["id"]!}")).Expect(HttpStatusCode.OK).Json;
        Assert.Contains("longer than the job's timeout", (string)view["error"]!, StringComparison.Ordinal);
        Assert.Contains("waiting for another operation", (string)view["error"]!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_job_that_gave_up_a_wait_and_times_out_later_does_not_name_it()
    {
        var probe = new BusyProbe();
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
        {
            cms.Services.AddSingleton(probe);
            cms.AddSite<TestModel.MainSite>().AddSite<TestModel.DocsSite>().AddJob<GivingUpJob>();
        }, configuration: new Dictionary<string, string?>
        {
            ["Aronia:Storage:EntriesWait"] = "00:00:01",
            ["Aronia:Access:Grants:busy:User"] = "system:test.giving-up-write",
            ["Aronia:Access:Grants:busy:Roles:0"] = "admin",
        });
        probe.Entry = Guid.Parse(await Routes.PageAsync(host, "home"));
        probe.Changeset = Guid.Parse(await Cs.CreateAsync(host, "Held"));
        var run = (await host.Authoring.PostJson("jobs/test.giving-up-write/run", new JsonObject())).Expect(HttpStatusCode.Accepted);

        var working = host.Services.GetRequiredService<JobScheduler>().RunPendingAsync(Ct);
        await probe.Started.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        await using (await HoldAsync(host, async s => await s.Content.LockChangesetAsync(probe.Changeset, exclusive: true, Ct)))
        {
            probe.Go.SetResult();
            // Past the job's timeout.
            await Task.Delay(TimeSpan.FromSeconds(9), Ct);
        }
        await working.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        var view = (await host.Authoring.GetJson($"jobs/runs/{(string)run.Json["id"]!}")).Expect(HttpStatusCode.OK).Json;
        Assert.Contains("longer than the job's timeout", (string)view["error"]!, StringComparison.Ordinal);
        Assert.DoesNotContain("waiting for another operation", (string)view["error"]!, StringComparison.Ordinal);
    }

    /// <summary>Holds the changeset, or so many entries that one lock covers every entry (ADR 0022's <i>Many entries</i>): Postgres only.</summary>
    private static Task<IStorageSession> HoldAsync(AroniaTestHost host, string what, Guid changeset) => HoldAsync(host, what == "entries"
        ? s => s.Content.LockEntriesAsync(Ids(20_000), Ct)
        : async s => await s.Content.LockChangesetAsync(changeset, exclusive: true, Ct));

    private static void SkipEntriesOnSqlite(string what) =>
        Assert.SkipWhen(what == "entries" && SqliteTestStorage.Selected, "About Postgres' lock over every entry. SQLite has the one writer, which answers writeBusy.");

    [Theory]
    [InlineData("changeset")]
    [InlineData("entries")]
    public async Task A_jobs_operation_waits_for_another_operation_without_spending_an_attempt(string what)
    {
        SkipEntriesOnSqlite(what);
        var probe = new BusyProbe();
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
        {
            cms.Services.AddSingleton(probe);
            cms.AddSite<TestModel.MainSite>().AddSite<TestModel.DocsSite>().AddJob<BusyJob>();
        }, configuration: new Dictionary<string, string?>
        {
            ["Aronia:Storage:EntriesWait"] = "00:00:01",
            ["Aronia:Access:Grants:busy:User"] = "system:test.busy-write",
            ["Aronia:Access:Grants:busy:Roles:0"] = "admin",
        });
        probe.Entry = Guid.Parse(await Routes.PageAsync(host, "home"));
        probe.Changeset = Guid.Parse(await Cs.CreateAsync(host, "Held"));
        var run = (await host.Authoring.PostJson("jobs/test.busy-write/run", new JsonObject())).Expect(HttpStatusCode.Accepted);

        var working = host.Services.GetRequiredService<JobScheduler>().RunPendingAsync(Ct);
        await probe.Started.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        await using (await HoldAsync(host, what, probe.Changeset))
        {
            probe.Go.SetResult();
            // Longer than a write waits here (a second), several times over.
            await Task.Delay(TimeSpan.FromSeconds(4), Ct);
            Assert.False(working.IsCompleted);
        }
        await working.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        var view = (await host.Authoring.GetJson($"jobs/runs/{(string)run.Json["id"]!}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("succeeded", (string?)view["state"]);
        Assert.Equal(1, (int)view["attempts"]!);
    }

    [Fact]
    public async Task A_due_changeset_that_is_busy_stays_scheduled_for_the_next_tick()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "A loop on SQLite waits for the one writer as long as it takes.");
        await using var host = await StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a");
        var changeset = await Cs.CreateAsync(host, "Tomorrow");
        (await Cs.PatchAsync(host, pages[0], changeset, new JsonObject { ["heading"] = "Tomorrow" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddHours(1).ToString("O") }))
            .Expect(HttpStatusCode.OK);
        host.Clock.Advance(TimeSpan.FromHours(1));
        var publisher = host.Services.GetRequiredService<DueWorkPublisher>();

        await using (await HoldAsync(host, async s => await s.Content.LockChangesetAsync(Guid.Parse(changeset), exclusive: true, Ct)))
        {
            Assert.Equal(0, await publisher.RunDueAsync(Ct));
        }
        Assert.Equal("scheduled", (string?)(await Cs.GetAsync(host, changeset))["state"]);
        Assert.Equal(1, await publisher.RunDueAsync(Ct));
        Assert.Equal("published", (string?)(await Cs.GetAsync(host, changeset))["state"]);
    }

    [Fact]
    public async Task A_plan_run_waits_for_a_busy_publish_lock_and_goes_on()
    {
        var logs = new ConcurrentQueue<string>();
        Assert.SkipWhen(SqliteTestStorage.Selected, "A run on SQLite waits for the one writer as long as it takes.");
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
            {
                cms.AddSite<TestModel.MainSite>().AddSite<TestModel.DocsSite>();
                cms.Services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Information));
                cms.Services.AddSingleton<ILoggerProvider>(new Messages(logs));
            },
            configuration: new Dictionary<string, string?>
            {
                ["Aronia:Plans:DryRunStepLimit"] = "3", ["Aronia:Plans:ChunkSize"] = "2", ["Aronia:Storage:EntriesWait"] = "00:00:01",
            });
        var accepted = (await host.Authoring.PostJson("plans/apply", new JsonObject
        {
            ["plan"] = new JsonObject
            {
                ["version"] = 1,
                ["namespace"] = Guid.NewGuid().ToString(),
                ["changeset"] = new JsonObject { ["title"] = "Authors" },
                ["publish"] = true,
                ["steps"] = new JsonArray([.. Enumerable.Range(0, 5).Select(i => (JsonNode)new JsonObject
                {
                    ["create"] = "author", ["key"] = $"a{i}", ["fields"] = new JsonObject { ["name"] = $"Author {i}" },
                })]),
            },
        })).Expect(HttpStatusCode.Accepted);
        var run = Guid.Parse((string)accepted.Json["run"]!["id"]!);
        var processor = host.Services.GetRequiredService<RunProcessor>();

        Task<int> working;
        await using (await HoldAsync(host, s => s.Content.AcquirePublishLockAsync(Ct)))
        {
            working = processor.RunPendingAsync(Ct);
            // Longer than a write waits here (a second), several times over.
            await Task.Delay(TimeSpan.FromSeconds(4), Ct);
            Assert.False(working.IsCompleted);
        }
        Assert.Equal(1, await working.WaitAsync(TimeSpan.FromSeconds(30), Ct));
        // It gave up waiting and tried again, rather than sitting out one long wait.
        Assert.Contains(logs, m => m.Contains("waits again for another operation", StringComparison.Ordinal));
        Assert.Equal("succeeded", (string?)(await host.Authoring.GetJson($"runs/{run}")).Expect(HttpStatusCode.OK).Json["state"]);
    }
}

public sealed class BusyProbe
{
    public volatile bool Busy;

    public volatile bool Fails;

    public volatile bool WaitsForItself;

    /// <summary>Whether <see cref="EntryWritingHandler"/> takes its entry in its own session, not through an operation.</summary>
    public volatile bool LocksItself;

    /// <summary>Set by a job once its run is claimed; it writes when <see cref="Go"/> is.</summary>
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource Go { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task GateAsync()
    {
        Started.TrySetResult();
        await Go.Task;
    }

    public Guid Webhook { get; set; }

    public Guid Entry { get; set; }

    public Guid Changeset { get; set; }

    public ConcurrentQueue<Guid> Handled { get; } = new();
}

/// <summary>Fails as an operation it runs would while another holds what it needs.</summary>
public sealed class BusyHandler(BusyProbe probe) : IEventHandler
{
    public static EventHandlerDefinition Definition => new("test.busy-handler", ["entry.published"]) { MaxAttempts = 3 };

    public Task HandleAsync(EventHandlerContext context, LoggedEvent e, CancellationToken cancellationToken)
    {
        if (probe.Fails)
        {
            throw new InvalidOperationException("Not this time.");
        }
        if (probe.Busy)
        {
            throw Fail.ChangesetBusy();
        }
        probe.Handled.Enqueue(e.Event.EntryId!.Value);
        return Task.CompletedTask;
    }
}

public sealed class BusyJob(BusyProbe probe) : IJob
{
    public static JobDefinition Definition => new("test.busy-write", null) { Description = "Writes into a changeset." };

    public async Task<JsonNode?> RunAsync(JobContext context, CancellationToken cancellationToken)
    {
        await probe.GateAsync();
        await context.ExecuteAsync(new UpdateEntry
        {
            Entry = new EntryRef(probe.Entry), Changeset = probe.Changeset, Set = new JsonObject { ["summary"] = "From a job" },
        }, cancellationToken);
        return null;
    }
}

/// <summary>Parks at once what fails; for the probe's entry, can be busy or wait for itself.</summary>
public sealed class ReplayedHandler(BusyProbe probe) : IEventHandler
{
    public static EventHandlerDefinition Definition => new("test.replayed", ["entry.published"]) { MaxAttempts = 1 };

    public async Task HandleAsync(EventHandlerContext context, LoggedEvent e, CancellationToken cancellationToken)
    {
        var entry = e.Event.EntryId!.Value;
        if (probe.Fails)
        {
            throw new InvalidOperationException("Not this time.");
        }
        if (entry == probe.Entry && probe.Busy)
        {
            throw Fail.ChangesetBusy();
        }
        if (entry == probe.Entry && probe.WaitsForItself)
        {
            await context.Session.Content.LockEntriesAsync([entry], cancellationToken);
            await context.ExecuteAsync(new UpdateEntry { Entry = new EntryRef(entry), Set = new JsonObject { ["summary"] = "Mine" } }, cancellationToken);
        }
        probe.Handled.Enqueue(entry);
    }
}

public sealed class GivingUpJob(BusyProbe probe) : IJob
{
    public static JobDefinition Definition => new("test.giving-up-write", null) { Description = "Writes into a changeset, or not.", Timeout = TimeSpan.FromSeconds(6) };

    public async Task<JsonNode?> RunAsync(JobContext context, CancellationToken cancellationToken)
    {
        await probe.GateAsync();
        using var mine = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        mine.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            await context.ExecuteAsync(new UpdateEntry
            {
                Entry = new EntryRef(probe.Entry), Changeset = probe.Changeset, Set = new JsonObject { ["summary"] = "From a job" },
            }, mine.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
        }
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        return null;
    }
}

/// <summary>Writes the probe's entry, through an operation or by locking it in its own session.</summary>
public sealed class EntryWritingHandler(BusyProbe probe) : IEventHandler
{
    public static EventHandlerDefinition Definition => new("test.entry-writing", ["entry.published"]) { MaxAttempts = 1 };

    public async Task HandleAsync(EventHandlerContext context, LoggedEvent e, CancellationToken cancellationToken)
    {
        if (probe.LocksItself)
        {
            await context.Session.Content.LockEntriesAsync([probe.Entry], cancellationToken);
        }
        else
        {
            await context.ExecuteAsync(new UpdateEntry { Entry = new EntryRef(probe.Entry), Set = new JsonObject { ["summary"] = "Mine" } }, cancellationToken);
        }
    }
}

/// <summary>Locks an entry in its own transaction and then runs an operation that writes it: it waits for itself.</summary>
public sealed class SelfWaitingHandler : IEventHandler
{
    public static EventHandlerDefinition Definition => new("test.self-waiting", ["entry.published"]) { MaxAttempts = 1 };

    public async Task HandleAsync(EventHandlerContext context, LoggedEvent e, CancellationToken cancellationToken)
    {
        var entry = e.Event.EntryId!.Value;
        await context.Session.Content.LockEntriesAsync([entry], cancellationToken);
        await context.ExecuteAsync(new UpdateEntry { Entry = new EntryRef(entry), Set = new JsonObject { ["summary"] = "Mine" } }, cancellationToken);
    }
}

public sealed class SendingHandler(BusyProbe probe) : IEventHandler
{
    public static EventHandlerDefinition Definition => new("test.sending-handler", ["entry.published"]);

    public Task HandleAsync(EventHandlerContext context, LoggedEvent e, CancellationToken cancellationToken) =>
        context.ExecuteConfirmedAsync(new TestWebhook { Webhook = probe.Webhook }, cancellationToken);
}

public sealed class SendJob(BusyProbe probe) : IJob
{
    public static JobDefinition Definition => new("test.send", null) { Description = "Sends a test message." };

    public async Task<JsonNode?> RunAsync(JobContext context, CancellationToken cancellationToken)
    {
        await context.ExecuteConfirmedAsync(new TestWebhook { Webhook = probe.Webhook }, cancellationToken);
        return null;
    }
}

public sealed class ImpatientJob(BusyProbe probe) : IJob
{
    public static JobDefinition Definition => new("test.impatient-write", null) { Description = "Writes into a changeset.", Timeout = TimeSpan.FromSeconds(4) };

    public async Task<JsonNode?> RunAsync(JobContext context, CancellationToken cancellationToken)
    {
        await probe.GateAsync();
        await context.ExecuteAsync(new UpdateEntry
        {
            Entry = new EntryRef(probe.Entry), Changeset = probe.Changeset, Set = new JsonObject { ["summary"] = "From a job" },
        }, cancellationToken);
        return null;
    }
}
