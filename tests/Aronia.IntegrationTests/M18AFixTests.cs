using System.Collections.Concurrent;
using System.Net;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Aronia.Events;
using Aronia.Jobs;
using Aronia.Operations.Entries;
using Aronia.Storage;
using Aronia.TestStorage;
using Aronia.Testing;
using Aronia.TestModel;
using Aronia.Operations;

namespace Aronia.IntegrationTests;

/// <summary>What the fix tests' handlers and jobs saw.</summary>
public sealed class FixProbe
{
    public ConcurrentQueue<(string Handler, Guid Event)> Calls { get; } = new();

    public int Running;

    public int MostRunning;

    public ConcurrentDictionary<string, int> RunningByKey { get; } = new();

    public ConcurrentDictionary<string, int> MostByKey { get; } = new();

    public int CallsOf(string handler) => Calls.Count(c => c.Handler == handler);
}

/// <summary>Takes a while, counting how many of it (and of its key) run at once.</summary>
public sealed class OverlapJob(FixProbe probe) : IJob<NotifyInput>
{
    public static JobDefinition Definition => new("test.overlap", null);

    public static JsonTypeInfo<NotifyInput> InputType => HandlerTestJson.Default.NotifyInput;

    public async Task<JsonNode?> RunAsync(JobContext context, NotifyInput? input, CancellationToken cancellationToken)
    {
        var key = context.Run.ConcurrencyKey;
        var now = Interlocked.Increment(ref probe.Running);
        var mine = probe.RunningByKey.AddOrUpdate(key, 1, (_, n) => n + 1);
        lock (probe)
        {
            probe.MostRunning = Math.Max(probe.MostRunning, now);
            probe.MostByKey[key] = Math.Max(probe.MostByKey.GetValueOrDefault(key), mine);
        }
        await Task.Delay(150, cancellationToken);
        probe.RunningByKey.AddOrUpdate(key, 0, (_, n) => n - 1);
        Interlocked.Decrement(ref probe.Running);
        return null;
    }
}

/// <summary>Records every published event it handles, in order.</summary>
public sealed class OrderHandler(FixProbe probe) : IEventHandler
{
    public static EventHandlerDefinition Definition => new("test.order", ["entry.published"]);

    public async Task HandleAsync(EventHandlerContext context, LoggedEvent e, CancellationToken cancellationToken)
    {
        // A little time, so two loops over one handler overlap.
        await Task.Delay(20, cancellationToken);
        probe.Calls.Enqueue((Definition.Name, e.Event.Id));
    }
}

/// <summary>Slower than SlowAfter, well inside its timeout.</summary>
public sealed class DawdlingHandler(FixProbe probe) : IEventHandler
{
    public static EventHandlerDefinition Definition => new("test.dawdle", ["entry.published"]) { Types = ["author"] };

    public async Task HandleAsync(EventHandlerContext context, LoggedEvent e, CancellationToken cancellationToken)
    {
        await Task.Delay(400, cancellationToken);
        probe.Calls.Enqueue((Definition.Name, e.Event.Id));
    }
}

/// <summary>Stuck in a database lock wait, ignoring its token: a consumer's claim another connection holds.</summary>
public sealed class StuckHandler(FixProbe probe) : IEventHandler
{
    public static EventHandlerDefinition Definition => new("test.stuck", ["entry.published"]) { Types = ["author"], Timeout = TimeSpan.FromSeconds(1), MaxAttempts = 1 };

    public async Task HandleAsync(EventHandlerContext context, LoggedEvent e, CancellationToken cancellationToken)
    {
        probe.Calls.Enqueue((Definition.Name, e.Event.Id));
        await context.Session.Events.ClaimConsumerAsync("test.blocker", CancellationToken.None);
    }
}

/// <summary>The recommended pattern: on an author's creation, queue a job that creates an author (and must not feed it).</summary>
public sealed class LoopingHandler(FixProbe probe) : IEventHandler
{
    public static EventHandlerDefinition Definition => new("test.loop", ["entry.created"]) { Types = ["author"] };

    public async Task HandleAsync(EventHandlerContext context, LoggedEvent e, CancellationToken cancellationToken)
    {
        probe.Calls.Enqueue((Definition.Name, e.Event.Id));
        await context.Jobs.QueueAsync<EchoAuthorJob, NotifyInput>(new(e.Event.EntryId!.Value), ct: cancellationToken);
    }
}

/// <summary>Creates an author through an operation, as itself.</summary>
public sealed class EchoAuthorJob : IJob<NotifyInput>
{
    public static JobDefinition Definition => new("test.echo-author", null) { MaxAttempts = 1 };

    public static JsonTypeInfo<NotifyInput> InputType => HandlerTestJson.Default.NotifyInput;

    public async Task<JsonNode?> RunAsync(JobContext context, NotifyInput? input, CancellationToken cancellationToken)
    {
        await context.ExecuteAsync(new CreateEntry { Type = "author", Fields = new JsonObject { ["name"] = "Echo" } }, cancellationToken, context.Run.Id.ToString());
        return null;
    }
}

/// <summary>A handler named like a job: refused at startup.</summary>
public sealed class NamedLikeAJob : IEventHandler
{
    public static EventHandlerDefinition Definition => new("test.notify", ["entry.published"]);

    public Task HandleAsync(EventHandlerContext context, LoggedEvent e, CancellationToken cancellationToken) => Task.CompletedTask;
}

internal sealed class CapturingLoggerProvider : ILoggerProvider
{
    public ConcurrentQueue<(LogLevel Level, string Category, string Message)> Entries { get; } = new();

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

    public void Dispose()
    {
    }

    private sealed class Logger(CapturingLoggerProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                owner.Entries.Enqueue((logLevel, category, formatter(state, exception)));
            }
        }
    }
}

/// <summary>
/// M18-A's verification fixes: failure rows that outlived the cursor (adoption, reset, events a handler stopped
/// wanting), the job queue joining an operation's transaction, a timed-out handler stuck in the database, the loop guard
/// through jobs a handler queued, and the concurrency tests the first cut lacked.
/// </summary>
public sealed class M18AFixTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<AroniaTestHost> StartAsync(Action<Hosting.AroniaBuilder> handlers, IReadOnlyDictionary<string, string?>? configuration = null) =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
        {
            cms.AddSite<MainSite>().AddSite<DocsSite>().AddJob<NotifyJob, NotifyInput>();
            cms.Services.AddSingleton<HandlerProbe>();
            cms.Services.AddSingleton<FixProbe>();
            handlers(cms);
        }, configuration: configuration);

    private static async Task<Guid> EventIdAsync(AroniaTestHost host, string type) =>
        Guid.Parse((await Database.ScalarTextAsync(host, "SELECT id::text FROM aronia.events WHERE type = $1 ORDER BY tx_id DESC, position DESC LIMIT 1", type))!);

    private static Task InsertFailureAsync(AroniaTestHost host, string handler, Guid eventId, string state) =>
        Database.ExecuteAsync(host, """
            INSERT INTO aronia.handler_failures (handler, event_id, tx_id, position, event_type, state, attempts, error, first_failed_at, last_failed_at, next_attempt_at)
            SELECT $1, id, tx_id, position, type, $2, 1, 'boom', now(), now(), now() FROM aronia.events WHERE id = $3
            """, handler, state, eventId);

    [Fact]
    public async Task A_retrying_row_for_an_event_the_handler_passes_is_dropped_and_one_behind_the_cursor_isnt_a_wait()
    {
        await using var host = await StartAsync(cms => cms.AddEventHandler<FailingHandler>());
        await Entries.CreateAsync(host, Entries.Author("Kari"));
        await host.WaitForEventsAsync(Ct);
        // As if the handler once matched entry.created (a deploy narrowed it): a retrying row on an event it now passes.
        var created = await EventIdAsync(host, "entry.created");
        await InsertFailureAsync(host, "test.failing", created, "retrying");
        await host.RunEventHandlersAsync(cancellationToken: Ct);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.handler_failures"));

        // A retrying row the cursor is already past (left by an older version) is no wait: list, doctor and skip agree.
        await InsertFailureAsync(host, "test.failing", created, "retrying");
        var view = (await host.Authoring.GetJson("handlers")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray().Single(h => (string?)h!["name"] == "test.failing")!;
        Assert.Null(view["waitingOn"]);
        (await host.Authoring.PostConfirmed("handlers/test.failing/skip")).Problem(HttpStatusCode.Conflict, "conflict", "handlerNotBlocked");
    }

    [Fact]
    public async Task Reset_removes_handler_failures_and_adoption_removes_the_outbound_handlers_failures()
    {
        await using (var host = await StartAsync(cms => cms.AddEventHandler<FailingHandler>()))
        {
            await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
            await host.WaitForEventsAsync(Ct);
            await InsertFailureAsync(host, "test.failing", await EventIdAsync(host, "entry.published"), "parked");
            (await host.Authoring.PostConfirmed("system/reset")).Expect(HttpStatusCode.OK);
            Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.handler_failures"));
        }

        var restored = await StartAsync(cms => cms.AddEventHandler<FailingHandler>());
        try
        {
            await Entries.CreateAndPublishAsync(restored, Entries.Author("Kari"));
            await restored.WaitForEventsAsync(Ct);
            var published = await EventIdAsync(restored, "entry.published");
            await InsertFailureAsync(restored, "test.failing", published, "parked");
            // A handler this host doesn't declare isn't outbound here: its rows are someone else's to forget.
            await InsertFailureAsync(restored, "gone", published, "parked");
            await Database.ExecuteAsync(restored, "UPDATE aronia.environment SET environment_id = $1, name = 'prod', kind = 'production'", Guid.CreateVersion7());
            restored = await restored.RestartAsync();
            (await restored.Authoring.PostConfirmed("environment/adopt")).Expect(HttpStatusCode.OK);
            Assert.Equal(0, await Database.ScalarAsync(restored, "SELECT count(*) FROM aronia.handler_failures WHERE handler = 'test.failing'"));
            Assert.Equal(1, await Database.ScalarAsync(restored, "SELECT count(*) FROM aronia.handler_failures WHERE handler = 'gone'"));
        }
        finally
        {
            await restored.DisposeAsync();
        }
    }

    [Fact]
    public async Task An_operations_job_queue_joins_its_transaction_so_a_failure_or_a_dry_run_queues_nothing_and_records_who_queued()
    {
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
        {
            cms.AddSite<MainSite>().AddJob<NotifyJob, NotifyInput>();
            cms.Services.AddSingleton<HandlerProbe>();
            cms.AddOperations(TestModuleOperations.Descriptors, TestModuleOperations.AddHandlers, TestModuleJsonContext.Default);
        });
        var entry = Guid.NewGuid();
        (await host.Authoring.PostJson("test-module/echo", new JsonObject { ["message"] = "x", ["notify"] = entry, ["failAfter"] = true })).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        (await host.Authoring.PostJson("test-module/echo?dryRun=true", new JsonObject { ["message"] = "x", ["notify"] = entry })).Expect(HttpStatusCode.OK);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.job_runs WHERE job = 'test.notify'"));

        var done = (await host.Authoring.PostJson("test-module/echo", new JsonObject { ["message"] = "x", ["notify"] = entry })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.job_runs WHERE job = 'test.notify'"));
        var run = (await host.Authoring.GetJson($"jobs/runs/{(string?)done["run"]}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("code", (string?)run["trigger"]);
        Assert.Equal("local-developer", (string?)run["actor"]!["id"]);
        // The same key while it waits: the dry run returns the waiting run, as the real call would.
        var dry = (await host.Authoring.PostJson("test-module/echo?dryRun=true", new JsonObject { ["message"] = "x", ["notify"] = entry })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal((string?)done["run"], (string?)dry["run"]);
        await host.Services.GetRequiredService<JobScheduler>().RunPendingAsync(Ct);
        Assert.Equal(entry, Assert.Single(host.Services.GetRequiredService<HandlerProbe>().Notified)!.Entry);
    }

    [Fact]
    public async Task A_timed_out_handler_stuck_in_a_lock_wait_is_recorded_as_failed_and_releases_its_claim()
    {
        await using var host = await StartAsync(cms => cms.AddEventHandler<StuckHandler>());
        await using var holder = SqliteTestStorage.Selected ? (IAsyncDisposable)await ClaimedSessionAsync(host) : await AdvisoryLockAsync(host);

        await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        // Waiting for the event is no part of the attempt the clock bounds.
        await host.WaitForEventsAsync(Ct);
        var started = System.Diagnostics.Stopwatch.StartNew();
        // The lock is still held: the attempt times out, its session is ended, and the failure is recorded under the claim.
        Assert.Equal(0, await host.RunEventHandlersAsync(cancellationToken: Ct));
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(15), $"took {started.Elapsed}");
        Assert.Equal(1, host.Services.GetRequiredService<FixProbe>().CallsOf("test.stuck"));
        var failure = Assert.Single((await host.Authoring.GetJson("handlers/failures")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray())!;
        Assert.Equal("parked", (string?)failure["state"]);
        Assert.Contains("took longer than its timeout", (string?)failure["error"], StringComparison.Ordinal);
        if (!SqliteTestStorage.Selected)
        {
            // The claim was free for the failure's record: the stuck session's connection was ended under it.
            Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND database = (SELECT oid FROM pg_database WHERE datname = current_database())"));
        }
        await holder.DisposeAsync();
        Assert.Equal(0, await host.RunEventHandlersAsync(cancellationToken: Ct));
    }

    /// <summary>Holds the claim StuckHandler waits for, outside a transaction: it holds back no consumer's horizon.</summary>
    private static async Task<NpgsqlConnection> AdvisoryLockAsync(AroniaTestHost host)
    {
        // Not pooled: closing it ends its session-level locks.
        var holder = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(host.ConnectionString) { Pooling = false }.ConnectionString);
        await holder.OpenAsync(Ct);
        await using var command = new NpgsqlCommand("SELECT pg_advisory_lock(hashtextextended('aronia:consumer:aronia:test.blocker', 0))", holder);
        await command.ExecuteScalarAsync(Ct);
        return holder;
    }

    private static async Task<IStorageSession> ClaimedSessionAsync(AroniaTestHost host)
    {
        var holder = await host.Services.GetRequiredService<IStorage>().BeginAsync(Ct);
        await holder.Events.ClaimConsumerAsync("test.blocker", Ct);
        return holder;
    }

    [Fact]
    public async Task A_job_a_handler_queued_acts_with_the_handler_as_its_origin_so_the_handler_never_sees_what_it_did()
    {
        var grants = new Dictionary<string, string?> { ["Aronia:Access:Grants:echo:User"] = "system:test.echo-author", ["Aronia:Access:Grants:echo:Roles:0"] = "editor" };
        await using var host = await StartAsync(cms => cms.AddEventHandler<LoopingHandler>().AddJob<EchoAuthorJob, NotifyInput>(), grants);
        var scheduler = host.Services.GetRequiredService<JobScheduler>();
        await Entries.CreateAsync(host, Entries.Author("Kari"));
        for (var i = 0; i < 3; i++)
        {
            await host.RunEventHandlersAsync(cancellationToken: Ct);
            await scheduler.RunPendingAsync(Ct);
        }
        Assert.Equal(1, host.Services.GetRequiredService<FixProbe>().CallsOf("test.loop"));
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.job_runs WHERE job = 'test.echo-author' AND state = 'succeeded'"));
        Assert.Equal("system:test.loop", await Database.ScalarTextAsync(host, "SELECT actor->>'id' FROM aronia.job_runs WHERE job = 'test.echo-author'"));
        Assert.Equal("test.loop", await Database.ScalarTextAsync(host,
            "SELECT actor->>'origin' FROM aronia.events WHERE type = 'entry.created' AND actor->>'id' = 'system:test.echo-author'"));

        // What it scheduled carries the origin when it comes due too: the publish runs as the job, checked again.
        var changeset = Guid.Parse(await Cs.CreateAsync(host));
        (await host.Authoring.PostJson("entries", new JsonObject { ["type"] = "author", ["changeset"] = changeset.ToString(), ["fields"] = new JsonObject { ["name"] = "Ada" } }))
            .Expect(HttpStatusCode.Created);
        var access = host.Services.GetRequiredService<Operations.Access.AccessOptions>();
        await host.Executor.ExecuteAsync(new Operations.Changesets.ScheduleChangeset { Changeset = changeset, PublishAt = host.Clock.GetUtcNow().AddHours(1) },
            new Operations.ExecutionOptions(Operations.Actor.ForCode("test.echo-author", access, "test.loop")), Ct);
        host.Clock.Advance(TimeSpan.FromHours(2));
        Assert.Equal(1, await host.Services.GetRequiredService<Operations.DueWorkPublisher>().RunDueAsync(Ct));
        Assert.Equal("test.loop", await Database.ScalarTextAsync(host, "SELECT actor->>'origin' FROM aronia.events WHERE type = 'changeset.published'"));

        // A handler and a job can't share a name (they would be one actor).
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(cms => cms.AddEventHandler<NamedLikeAJob>()));
        Assert.Contains("both named 'test.notify'", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Jobs_overlap_up_to_MaxConcurrent_and_never_within_one_concurrency_key()
    {
        await using var host = await StartAsync(cms => cms.AddJob<OverlapJob, NotifyInput>(), new Dictionary<string, string?> { ["Aronia:Jobs:MaxConcurrent"] = "3" });
        var queue = host.Services.GetRequiredService<IJobQueue>();
        for (var i = 0; i < 6; i++)
        {
            await queue.QueueAsync<OverlapJob, NotifyInput>(new(Guid.NewGuid()), new JobQueueOptions { ConcurrencyKey = $"free{i}" }, Ct);
        }
        for (var i = 0; i < 4; i++)
        {
            await queue.QueueAsync<OverlapJob, NotifyInput>(new(Guid.NewGuid()), new JobQueueOptions { ConcurrencyKey = "shared" }, Ct);
        }
        var scheduler = host.Services.GetRequiredService<JobScheduler>();
        // Two workers' loops at once, as two replicas would run them.
        var counts = await Task.WhenAll(scheduler.RunPendingAsync(Ct), scheduler.RunPendingAsync(Ct));
        Assert.Equal(10, counts.Sum());
        var probe = host.Services.GetRequiredService<FixProbe>();
        Assert.Equal(3, probe.MostRunning);
        Assert.Equal(1, probe.MostByKey["shared"]);
        Assert.Equal(10, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.job_runs WHERE job = 'test.overlap' AND state = 'succeeded'"));

        // One loop: the cap holds, and is reached.
        probe.MostRunning = 0;
        for (var i = 0; i < 6; i++)
        {
            await queue.QueueAsync<OverlapJob, NotifyInput>(new(Guid.NewGuid()), new JobQueueOptions { ConcurrencyKey = $"again{i}" }, Ct);
        }
        Assert.Equal(6, await scheduler.RunPendingAsync(Ct));
        Assert.Equal(3, probe.MostRunning);
    }

    [Fact]
    public async Task Two_transactions_queueing_one_key_make_one_run()
    {
        await using var host = await StartAsync(_ => { });
        var storage = host.Services.GetRequiredService<IStorage>();
        var queue = host.Services.GetRequiredService<JobQueue>();
        var options = new JobQueueOptions { Key = "race" };
        await using var first = await storage.BeginAsync(Ct);
        var a = await queue.In(first).QueueAsync<NotifyJob, NotifyInput>(new(Guid.NewGuid()), options, Ct);
        // In a flow of its own: begun in this one it would be inside the first (SQLite).
        Task<QueuedJobRun> second;
        using (ExecutionContext.SuppressFlow())
        {
            second = Task.Run(async () =>
            {
                await using var session = await storage.BeginAsync(Ct);
                var b = await queue.In(session).QueueAsync<NotifyJob, NotifyInput>(new(Guid.NewGuid()), options, Ct);
                await session.CommitAsync(Ct);
                return b;
            }, Ct);
        }
        await Task.Delay(200, Ct);
        Assert.False(second.IsCompleted);
        await first.CommitAsync(Ct);
        var b = await second;
        Assert.False(a.Existing);
        Assert.True(b.Existing);
        Assert.Equal(a.Run, b.Run);
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.job_runs WHERE job = 'test.notify'"));
    }

    [Fact]
    public async Task A_handler_handles_events_in_log_order_once_each_even_with_two_loops_at_once()
    {
        await using var host = await StartAsync(cms => cms.AddEventHandler<OrderHandler>());
        var (author, root) = await Entries.DocsRootAsync(host);
        for (var i = 0; i < 4; i++)
        {
            await Entries.CreateAndPublishAsync(host, Entries.Article($"order{i}", $"Order {i}", author, parent: root));
        }
        await host.WaitForEventsAsync(Ct);
        var handlers = host.Services.GetRequiredService<EventHandlers>();
        var counts = await Task.WhenAll(handlers.RunAsync("test.order", Ct), handlers.RunAsync("test.order", Ct));
        await handlers.RunAsync("test.order", Ct);
        var expected = new List<Guid>();
        await using (var connection = await TestDb.OpenAsync(host))
        {
            await using var command = connection.Command("SELECT id FROM aronia.events WHERE type = 'entry.published' ORDER BY tx_id, position");
            await using var reader = await command.ExecuteReaderAsync(Ct);
            while (await reader.ReadAsync(Ct))
            {
                expected.Add(reader.GetGuid(0));
            }
        }
        var seen = host.Services.GetRequiredService<FixProbe>().Calls.Select(c => c.Event).ToList();
        Assert.Equal(6, expected.Count);
        Assert.Equal(expected, seen);
        Assert.Equal(6, counts.Sum());
    }

    [Fact]
    public async Task A_handler_slower_than_SlowAfter_logs_a_warning_naming_it()
    {
        var logs = new CapturingLoggerProvider();
        await using var host = await StartAsync(cms =>
        {
            cms.AddEventHandler<DawdlingHandler>();
            cms.Services.AddSingleton<ILoggerProvider>(logs);
        }, new Dictionary<string, string?> { ["Aronia:EventHandlers:SlowAfter"] = "00:00:00.100" });
        await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        Assert.Equal(1, await host.RunEventHandlersAsync(cancellationToken: Ct));
        var warning = Assert.Single(logs.Entries, e => e.Category == typeof(EventHandlers).FullName && e.Message.Contains("test.dawdle", StringComparison.Ordinal));
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Contains("a job does", warning.Message, StringComparison.Ordinal);
    }
}
