using System.Collections.Concurrent;
using System.Net;
using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Events;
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

    [Fact]
    public async Task A_handler_that_is_busy_is_not_counted_as_having_failed()
    {
        var probe = new BusyProbe { Busy = true };
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
        {
            cms.Services.AddSingleton(probe);
            cms.AddSite<TestModel.MainSite>().AddSite<TestModel.DocsSite>().AddEventHandler<BusyHandler>();
        });
        var page = await Routes.PageAsync(host, "home");

        await host.RunEventHandlersAsync(cancellationToken: Ct);
        await host.RunEventHandlersAsync(cancellationToken: Ct);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.handler_failures"));

        probe.Busy = false;
        Assert.Equal(1, await host.RunEventHandlersAsync(cancellationToken: Ct));
        Assert.Equal(Guid.Parse(page), Assert.Single(probe.Handled));
    }

    [Fact]
    public async Task A_jobs_operation_waits_for_a_busy_changeset_without_spending_an_attempt()
    {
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

        Task<int> working;
        await using (await HoldAsync(host, async s => await s.Content.LockChangesetAsync(probe.Changeset, exclusive: true, Ct)))
        {
            working = host.Services.GetRequiredService<JobScheduler>().RunPendingAsync(Ct);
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
        var publisher = host.Services.GetRequiredService<ScheduledPublisher>();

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

    public Guid Entry { get; set; }

    public Guid Changeset { get; set; }

    public ConcurrentQueue<Guid> Handled { get; } = new();
}

/// <summary>Fails as an operation it runs would while another holds what it needs.</summary>
public sealed class BusyHandler(BusyProbe probe) : IEventHandler
{
    public static EventHandlerDefinition Definition => new("test.busy-handler", ["entry.published"]) { MaxAttempts = 1 };

    public Task HandleAsync(EventHandlerContext context, LoggedEvent e, CancellationToken cancellationToken)
    {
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
        await context.ExecuteAsync(new UpdateEntry
        {
            Entry = new EntryRef(probe.Entry), Changeset = probe.Changeset, Set = new JsonObject { ["summary"] = "From a job" },
        }, cancellationToken);
        return null;
    }
}
