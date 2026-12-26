using System.Collections.Concurrent;
using System.Net;
using System.Text.Json.Nodes;
using Aronia.Operations.Changesets;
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

    // What runs outside a call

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
        Assert.SkipWhen(SqliteTestStorage.Selected, "A run on SQLite waits for the one writer as long as it takes.");
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<TestModel.MainSite>().AddSite<TestModel.DocsSite>(),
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
        Assert.Equal("succeeded", (string?)(await host.Authoring.GetJson($"runs/{run}")).Expect(HttpStatusCode.OK).Json["state"]);
    }
}
