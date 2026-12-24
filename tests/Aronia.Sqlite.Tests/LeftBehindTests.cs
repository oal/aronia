using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Events;
using Aronia.Jobs;
using Aronia.Storage;

namespace Aronia.Sqlite.Tests;

/// <summary>
/// Work that goes on in a session after whoever waits for it has given up and ended it, as an event handler past its timeout does: nothing of it may be
/// written, and nobody after it may notice. <c>ARONIA_STRESS_ROUNDS</c> runs the races longer.
/// </summary>
public sealed class LeftBehindTests : IDisposable
{
    private static readonly int Rounds = int.TryParse(Environment.GetEnvironmentVariable("ARONIA_STRESS_ROUNDS"), CultureInfo.InvariantCulture, out var rounds) ? rounds : 1000;

    private readonly string _folder = Directory.CreateTempSubdirectory("aronia-sqlite-").FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    /// <summary>A store with a table of the test's own.</summary>
    private sealed class Rows(IStorageSession session) : SqliteStoreBase((SqliteSession)session)
    {
        public async ValueTask AddAsync(string by)
        {
            await WriteAsync("INSERT INTO test_rows (by) VALUES ($1)", CancellationToken.None, Sql.Text(by));
            await ListAsync("SELECT count(*) FROM test_rows", r => r.GetInt64(0), CancellationToken.None);
        }

        /// <summary>A write that takes some minutes.</summary>
        public ValueTask AddManyAsync() =>
            WriteAsync("INSERT INTO test_rows (by) WITH RECURSIVE n (i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 2000000000) SELECT 'left' FROM n WHERE i % 1000000000 = 0", CancellationToken.None);
    }

    private async Task<SqliteStorage> OpenAsync()
    {
        var storage = new SqliteStorage(new SqliteStorageOptions { Path = Path.Combine(_folder, "aronia.db"), LockTimeout = TimeSpan.Zero, Durability = SqliteDurability.Normal });
        await storage.MigrateAsync(Ct);
        await storage.Connections.WriteAsync(db => { db.Run("CREATE TABLE test_rows (by TEXT NOT NULL)"); return 0; }, Ct);
        return storage;
    }

    /// <summary>Writes until it is refused.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "However it ends, it has ended.")]
    private static async Task WriteOnAsync(Func<ValueTask> write)
    {
        try
        {
            while (true)
            {
                await write();
            }
        }
        catch (Exception)
        {
            // Refused.
        }
    }

    private static void Wait(int microseconds)
    {
        var from = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(from).TotalMicroseconds < microseconds)
        {
            Thread.SpinWait(20);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_session_ended_under_a_writer_keeps_nothing_of_it(bool nested)
    {
        using var storage = await OpenAsync();
        var left = new List<Task>();
        async Task RoundAsync(int round)
        {
            var ended = new TaskCompletionSource();
            await using (var session = await storage.BeginAsync(Ct))
            {
                var rows = new Rows(session);
                await rows.AddAsync("left");
                var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                left.Add(Task.Run(async () =>
                {
                    started.SetResult();
                    if (!nested)
                    {
                        await WriteOnAsync(() => rows.AddAsync("left"));
                        return;
                    }
                    // As an operation inside a handler. It may begin after the handler's session has ended, and is then on its own: it never commits here.
                    await WriteOnAsync(async () =>
                    {
                        await using var inner = await storage.BeginAsync(CancellationToken.None);
                        await new Rows(inner).AddAsync("left");
                        await inner.RollbackAsync(CancellationToken.None);
                        if (ended.Task.IsCompleted)
                        {
                            throw new OperationCanceledException();
                        }
                    });
                }, Ct));
                await started.Task;
                Wait(round * 7 % 150);
                await session.RollbackAsync(Ct);
                ended.SetResult();
            }
            await using var next = await storage.BeginAsync(Ct);
            await new Rows(next).AddAsync("next");
            await next.CommitAsync(Ct);
        }
        for (var round = 0; round < Rounds; round++)
        {
            await RoundAsync(round).WaitAsync(TimeSpan.FromSeconds(30), Ct);
        }
        await Task.WhenAll(left).WaitAsync(TimeSpan.FromSeconds(30), Ct);

        using var check = storage.Connections.Connect();
        Assert.Equal([$"next {Rounds}"], check.List("SELECT by || ' ' || count(*) FROM test_rows GROUP BY by", r => r.GetString(0)));
        Assert.Equal("ok", check.List("PRAGMA integrity_check", r => r.GetString(0))[0]);
    }

    [Fact]
    public async Task A_statement_under_way_is_stopped_when_its_session_ends()
    {
        using var storage = await OpenAsync();
        var session = await storage.BeginAsync(Ct);
        var rows = new Rows(session);
        await rows.AddAsync("left");
        var under = Task.Run(() => rows.AddManyAsync().AsTask(), Ct);
        await Task.Delay(100, Ct);
        Assert.False(under.IsCompleted);

        var from = Stopwatch.GetTimestamp();
        await Task.Run(() => session.RollbackAsync(Ct).AsTask(), Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.InRange(Stopwatch.GetElapsedTime(from).TotalSeconds, 0, 5);
        await Assert.ThrowsAnyAsync<Exception>(() => under);
        await session.DisposeAsync();

        await using (var next = await storage.BeginAsync(Ct))
        {
            await new Rows(next).AddAsync("next");
            await next.CommitAsync(Ct);
        }
        using var check = storage.Connections.Connect();
        Assert.Equal(["next"], check.List("SELECT by FROM test_rows", r => r.GetString(0)));
    }

    [Fact]
    public async Task The_right_to_write_is_given_up_however_a_rollback_fails()
    {
        using var storage = await OpenAsync();
        await using (var session = await storage.BeginAsync(Ct))
        {
            await new Rows(session).AddAsync("left");
            // Its connection is gone: no SqliteException, but whatever the driver says of that.
            ((SqliteSession)session).Db.Dispose();
            await Record.ExceptionAsync(async () => await session.RollbackAsync(Ct));
        }
        await using var next = await storage.BeginAsync(Ct);
        await new Rows(next).AddAsync("next").AsTask().WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await next.CommitAsync(Ct);
    }

    [Fact]
    public async Task A_claim_asked_for_after_the_session_ended_is_not_kept()
    {
        using var storage = await OpenAsync();
        var session = await storage.BeginAsync(Ct);
        await session.DisposeAsync();
        await Record.ExceptionAsync(async () => await session.Events.TryClaimConsumerAsync("test", Ct));

        await using var next = await storage.BeginAsync(Ct);
        Assert.True(await next.Events.TryClaimConsumerAsync("test", Ct));
    }

    // --- A real handler and a real job

    public sealed class Probe
    {
        public Func<EventHandlerContext, Task> Handler { get; set; } = _ => Task.CompletedTask;

        public Func<JobContext, Task> Job { get; set; } = _ => Task.CompletedTask;
    }

    public sealed class SlowHandler(Probe probe) : IEventHandler
    {
        public static EventHandlerDefinition Definition => new("test.slow", ["entry.published"]) { Timeout = TimeSpan.FromMilliseconds(100), MaxAttempts = 1, OnFailure = HandlerFailureMode.Park };

        // Looks at no token, and never gives up its thread.
        public Task HandleAsync(EventHandlerContext context, LoggedEvent e, CancellationToken cancellationToken) => probe.Handler(context);
    }

    public sealed class SlowJob(Probe probe) : IJob
    {
        public static JobDefinition Definition => new("test.slow-job", null) { MaxAttempts = 1 };

        public async Task<JsonNode?> RunAsync(JobContext context, CancellationToken cancellationToken)
        {
            await probe.Job(context);
            return null;
        }
    }

    private static async Task<(SqliteHost Host, SqliteStorage Storage)> HostAsync(Probe probe)
    {
        var host = await SqliteHost.StartAsync(cms =>
        {
            cms.AddJob<SlowJob>().AddEventHandler<SlowHandler>();
            cms.Services.AddSingleton(probe);
        }, sqlite: o => o.Durability = SqliteDurability.Normal);
        var storage = host.Services.GetRequiredService<SqliteStorage>();
        await storage.Connections.WriteAsync(db => { db.Run("CREATE TABLE test_rows (by TEXT NOT NULL)"); return 0; }, Ct);
        Assert.Equal(1, await host.Services.GetRequiredService<EventHandlers>().RunAsync(Ct));
        return (host, storage);
    }

    [Fact]
    [Trait("Timing", "true")]
    public async Task A_handlers_deadline_is_watched_while_it_keeps_its_thread()
    {
        var probe = new Probe();
        var (host, storage) = await HostAsync(probe);
        await using var _ = host;
        var left = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        probe.Handler = async context =>
        {
            var rows = new Rows(context.Session);
            await rows.AddAsync("left");
            Thread.Sleep(3000);
            left.SetResult((await Record.ExceptionAsync(async () => await rows.AddAsync("left")))!);
        };
        await host.PageAsync("one");

        var from = Stopwatch.GetTimestamp();
        await host.Services.GetRequiredService<EventHandlers>().RunAsync(Ct);
        // Half the deadline at least: .NET's timers go by a coarser clock than Stopwatch, and can end a little early by it.
        Assert.InRange(Stopwatch.GetElapsedTime(from).TotalSeconds, 0.05, 2);
        Assert.Contains("took longer than its timeout", await host.HandlerErrorAsync(), StringComparison.Ordinal);
        // Others write while it sleeps on, and what it then tries is refused.
        await storage.Connections.WriteAsync(db => db.Execute("DELETE FROM test_rows"), Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(1), Ct);
        Assert.IsType<ObjectDisposedException>(await left.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct));
        Assert.Equal(0, await host.CountAsync("test_rows"));
    }

    [Fact]
    public async Task Handlers_past_their_timeout_and_jobs_that_leave_work_behind_write_nothing_after_they_ended()
    {
        var probe = new Probe();
        var (host, storage) = await HostAsync(probe);
        await using var _ = host;
        var left = new System.Collections.Concurrent.ConcurrentBag<Task>();
        probe.Handler = context =>
        {
            var rows = new Rows(context.Session);
            var work = WriteOnAsync(() => rows.AddAsync("left"));
            left.Add(work);
            return work;
        };
        probe.Job = async _ =>
        {
            await using var session = await storage.BeginAsync(Ct);
            var rows = new Rows(session);
            await rows.AddAsync("left");
            left.Add(Task.Run(() => WriteOnAsync(() => rows.AddAsync("left")), Ct));
            Wait(Random.Shared.Next(200));
        };
        var (handlers, jobs) = (host.Services.GetRequiredService<EventHandlers>(), host.Services.GetRequiredService<JobScheduler>());
        var rounds = Math.Max(5, Rounds / 100);
        var page = await host.PageAsync("one");
        for (var round = 0; round < rounds; round++)
        {
            await host.RunAsync(new Operations.Entries.UpdateEntry { Entry = page, Set = new JsonObject { ["heading"] = $"Round {round}" } });
            await host.RunAsync(new Operations.Entries.PublishEntry { Entry = page });
            for (var job = 0; job < 5; job++)
            {
                await host.RunAsync(new RunJob { Job = "test.slow-job" });
            }
            var both = Task.WhenAll(Task.Run(() => handlers.RunAsync(Ct), Ct), Task.Run(() => jobs.RunPendingAsync(Ct), Ct));
            do
            {
                await storage.Connections.WriteAsync(db => db.Execute("INSERT INTO test_rows VALUES ('next')"), Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(20), Ct);
            }
            while (!both.IsCompleted);
            await both;
        }
        await Task.WhenAll(left).WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.Equal(0, await host.CountAsync("test_rows WHERE by <> 'next'"));
        // One for the first publish of the page too.
        Assert.Equal(rounds + 1, await host.CountAsync("handler_failures WHERE state = 'parked' AND error LIKE '%took longer%'"));
        Assert.Equal(rounds * 5, await host.CountAsync("job_runs WHERE job = 'test.slow-job' AND state = 'succeeded'"));
    }
}
