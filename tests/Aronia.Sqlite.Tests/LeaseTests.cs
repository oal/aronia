using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Aronia.Jobs;
using Aronia.Operations;
using Aronia.Plans;
using Aronia.Storage;

namespace Aronia.Sqlite.Tests;

/// <summary>What a worker claims or keeps after waiting for the one writer is leased from when it got its turn, not from when it asked.</summary>
public sealed class LeaseTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly JobLog _log = new();
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2027, 3, 1, 12, 0, 0, TimeSpan.Zero));

    /// <summary>Runs work in a flow of its own, as a worker does, and gives it time to come to wait for the writer.</summary>
    private static async Task<Task<T>> ApartAsync<T>(Func<Task<T>> work)
    {
        Task<T> task;
        using (ExecutionContext.SuppressFlow())
        {
            task = Task.Run(work, Ct);
        }
        await Task.Delay(300, Ct);
        return task;
    }

    /// <summary>Someone who has the right to write from when their turn comes until they are told to give it up.</summary>
    private sealed class OtherWriter
    {
        private readonly TaskCompletionSource _has = new(TaskCreationOptions.RunContinuationsAsynchronously), _end = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task<bool> _work = null!;

        public static async Task<OtherWriter> QueueAsync(SqliteHost host)
        {
            var writer = new OtherWriter();
            writer._work = await ApartAsync(async () =>
            {
                await using var session = (SqliteSession)await host.Storage.BeginAsync(Ct);
                await session.BecomeWriterAsync(Ct);
                writer._has.SetResult();
                await writer._end.Task.WaitAsync(Ct);
                return true;
            });
            return writer;
        }

        public Task HasTurnAsync() => _has.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct);

        public async Task EndAsync()
        {
            _end.SetResult();
            await _work;
        }
    }

    private Task<SqliteHost> StartAsync(Started? started = null) => SqliteHost.StartAsync(cms =>
    {
        cms.Services.AddSingleton<TimeProvider>(_clock);
        cms.Services.AddSingleton(started ?? new Started());
        cms.AddJob<OpenJob>();
        cms.Services.AddScoped<Leftover>();
        cms.AddJob<HeedlessJob>();
        cms.Services.AddSingleton<ILoggerProvider>(_log);
    }, new Dictionary<string, string?> { ["Aronia:Plans:DryRunStepLimit"] = "3", ["Aronia:Plans:ChunkSize"] = "2" });

    /// <summary>How often the job was started, and what ends it.</summary>
    public sealed class Started
    {
        public int Count;

        public bool CleanupFails { get; init; }

        public TaskCompletionSource End { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public sealed class OpenJob(Started started) : IJob
    {
        public static JobDefinition Definition => new("test.open", null);

        public async Task<JsonNode?> RunAsync(JobContext context, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref started.Count);
            await started.End.Task.WaitAsync(cancellationToken);
            return null;
        }
    }

    /// <summary>Works on when it is told to stop, and what it used fails to clean up when asked to.</summary>
    public sealed class HeedlessJob(Started started, Leftover leftover) : IJob
    {
        public static JobDefinition Definition => new("test.heedless", null);

        public async Task<JsonNode?> RunAsync(JobContext context, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref started.Count);
            await started.End.Task.WaitAsync(Ct);
            leftover.Fails = started.CleanupFails;
            return null;
        }
    }

    public sealed class Leftover : IDisposable
    {
        public bool Fails { get; set; }

        public void Dispose()
        {
            if (Fails)
            {
                throw new InvalidOperationException("The cleanup failed.");
            }
        }
    }

    /// <summary>The warnings about jobs.</summary>
    private sealed class JobLog : ILoggerProvider, ILogger
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _lines = new();

        public string[] Lines => [.. _lines];

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning && formatter(state, exception) is var line && line.StartsWith("Job ", StringComparison.Ordinal))
            {
                _lines.Enqueue(line);
            }
        }

        public void Dispose()
        {
        }
    }

    private static async Task<JobRunRow> JobRunAsync(SqliteHost host, Guid id)
    {
        await using var session = await host.Storage.BeginReadAsync(Ct);
        return (await session.Platform.GetJobRunAsync(id, Ct))!;
    }

    private static async Task<RunRow> RunAsync(SqliteHost host, Guid id)
    {
        await using var session = await host.Storage.BeginReadAsync(Ct);
        return (await session.Operations.GetRunAsync(id, Ct))!;
    }

    [Fact]
    public async Task A_job_claimed_after_a_wait_longer_than_its_lease_runs_once_and_keeps_its_lease()
    {
        var started = new Started();
        await using var host = await StartAsync(started);
        var scheduler = host.Services.GetRequiredService<JobScheduler>();
        var queued = await host.Services.GetRequiredService<IJobQueue>().QueueAsync<OpenJob>(ct: Ct);
        var lease = scheduler.Options.Lease;

        var publish = await OtherWriter.QueueAsync(host);
        var working = await ApartAsync(() => scheduler.RunPendingAsync(Ct));
        _clock.Advance(2 * lease);
        await publish.EndAsync();
        await Task.Delay(500, Ct);

        var run = await JobRunAsync(host, queued.Run);
        Assert.Equal((1, 1), (started.Count, run.Attempts));
        Assert.Equal((_clock.GetUtcNow() + lease, _clock.GetUtcNow(), _clock.GetUtcNow()), (run.LeaseUntil, run.StartedAt, run.HeartbeatAt));

        // A heartbeat waits past the end of the lease, and a worker that comes then waits behind it.
        publish = await OtherWriter.QueueAsync(host);
        _clock.Advance(lease / 3);
        await Task.Delay(300, Ct);
        _clock.Advance(2 * lease);
        var other = await ApartAsync(() => scheduler.RunPendingAsync(Ct));
        await publish.EndAsync();
        Assert.Equal(0, await other.WaitAsync(TimeSpan.FromSeconds(20), Ct));
        run = await JobRunAsync(host, queued.Run);
        Assert.Equal((1, 1), (started.Count, run.Attempts));
        Assert.Equal(_clock.GetUtcNow() + lease, run.LeaseUntil);

        started.End.SetResult();
        Assert.Equal(1, await working.WaitAsync(TimeSpan.FromSeconds(20), Ct));
        Assert.Equal((JobRunStates.Succeeded, 1), ((await JobRunAsync(host, queued.Run)).State, started.Count));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_job_that_ends_while_its_heartbeat_waits_past_its_lease_isnt_started_again(bool succeeds)
    {
        var started = new Started();
        await using var host = await StartAsync(started);
        var scheduler = host.Services.GetRequiredService<JobScheduler>();
        var queued = await host.Services.GetRequiredService<IJobQueue>().QueueAsync<OpenJob>(ct: Ct);
        var lease = scheduler.Options.Lease;
        var working = await ApartAsync(() => scheduler.RunPendingAsync(Ct));

        // A heartbeat waits for the writer, the lease runs out, and another claim comes to wait behind it. Then the job ends.
        var publish = await OtherWriter.QueueAsync(host);
        _clock.Advance(lease / 3);
        await Task.Delay(300, Ct);
        _clock.Advance(2 * lease);
        var other = await ApartAsync(() => scheduler.RunPendingAsync(Ct));
        if (succeeds)
        {
            started.End.SetResult();
        }
        else
        {
            started.End.SetException(new InvalidOperationException("The job failed."));
        }
        await Task.Delay(300, Ct);
        await publish.EndAsync();

        Assert.Equal((1, 0), (await working.WaitAsync(TimeSpan.FromSeconds(20), Ct), await other.WaitAsync(TimeSpan.FromSeconds(20), Ct)));
        var run = await JobRunAsync(host, queued.Run);
        Assert.Equal((1, 1, succeeds ? JobRunStates.Succeeded : JobRunStates.Queued), (started.Count, run.Attempts, run.State));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_job_that_ends_after_its_run_was_taken_over_leaves_the_outcome_and_says_so_once(bool noticed)
    {
        var started = new Started();
        await using var host = await StartAsync(started);
        var scheduler = host.Services.GetRequiredService<JobScheduler>();
        var queued = await host.Services.GetRequiredService<IJobQueue>().QueueAsync<HeedlessJob>(ct: Ct);
        var working = await ApartAsync(() => scheduler.RunPendingAsync(Ct));

        // Another worker took the run over and recorded its outcome.
        await using (var session = await host.Storage.BeginAsync(Ct))
        {
            Assert.True(await session.Platform.FinishJobRunAsync(queued.Run, 1, JobRunStates.Failed, null, "Theirs.", _clock.GetUtcNow(), null, Ct));
            await session.CommitAsync(Ct);
        }
        if (noticed)
        {
            _clock.Advance(scheduler.Options.Lease / 3);
            for (var i = 0; _log.Lines.Length == 0 && i < 200; i++)
            {
                await Task.Delay(50, Ct);
            }
            Assert.Single(_log.Lines);
        }
        started.End.SetResult();
        await working.WaitAsync(TimeSpan.FromSeconds(20), Ct);

        var run = await JobRunAsync(host, queued.Run);
        Assert.Equal((JobRunStates.Failed, "Theirs."), (run.State, run.Error));
        Assert.Contains("lost its lease", Assert.Single(_log.Lines), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_job_whose_cleanup_fails_stays_a_success()
    {
        var started = new Started { CleanupFails = true };
        started.End.SetResult();
        await using var host = await StartAsync(started);
        var queued = await host.Services.GetRequiredService<IJobQueue>().QueueAsync<HeedlessJob>(ct: Ct);

        Assert.Equal(1, await host.Services.GetRequiredService<JobScheduler>().RunPendingAsync(Ct));

        Assert.Equal((JobRunStates.Succeeded, 1), ((await JobRunAsync(host, queued.Run)).State, started.Count));
        Assert.Contains("succeeded, but cleaning up", Assert.Single(_log.Lines), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_claim_that_waited_doesnt_take_a_job_whose_heartbeat_waits_behind_it()
    {
        var started = new Started();
        await using var host = await StartAsync(started);
        var scheduler = host.Services.GetRequiredService<JobScheduler>();
        var queue = host.Services.GetRequiredService<IJobQueue>();
        var lease = scheduler.Options.Lease;
        var first = await queue.QueueAsync<OpenJob>(ct: Ct);
        var second = await queue.QueueAsync<OpenJob>(new JobQueueOptions { ConcurrencyKey = "another", NotBefore = _clock.GetUtcNow() + (lease / 6) }, Ct);
        var working = await ApartAsync(() => scheduler.RunPendingAsync(Ct));

        // The claim comes for the second job; by the time it gets to write, the first one's lease has run out too.
        var publish = await OtherWriter.QueueAsync(host);
        _clock.Advance(lease / 6);
        var other = await ApartAsync(() => scheduler.RunPendingAsync(Ct));
        _clock.Advance(lease / 6);
        await Task.Delay(300, Ct);
        _clock.Advance(2 * lease);
        await publish.EndAsync();
        await Task.Delay(500, Ct);

        Assert.Equal((1, 1, 2), ((await JobRunAsync(host, first.Run)).Attempts, (await JobRunAsync(host, second.Run)).Attempts, started.Count));
        started.End.SetResult();
        Assert.Equal((1, 1), (await working.WaitAsync(TimeSpan.FromSeconds(20), Ct), await other.WaitAsync(TimeSpan.FromSeconds(20), Ct)));
    }

    [Fact]
    public async Task A_claim_that_waited_doesnt_take_a_run_that_wasnt_due_when_it_asked()
    {
        await using var host = await StartAsync();
        async Task<Guid> QueueAsync(string key)
        {
            var accepted = await host.RunAsync(new ApplyPlan
            {
                Plan = new PlanDocument
                {
                    Namespace = Guid.Parse("3f0b5c8e-6a2d-4c1e-9b7a-1d2e3f4a5b6c"),
                    Steps = [.. Enumerable.Range(0, 5).Select(i => new PlanStep { Create = "author", Key = $"{key}{i}", Fields = new JsonObject { ["name"] = $"Author {i}" } })],
                },
            });
            return accepted.Run!.Id;
        }
        async Task<Guid?> ClaimAsync()
        {
            await using var session = await host.Storage.BeginAsync(Ct);
            var run = await session.Operations.ClaimRunAsync(_clock, RunProcessor.Lease, Ct);
            await session.CommitAsync(Ct);
            return run?.Id;
        }
        var first = await QueueAsync("a");
        _clock.Advance(TimeSpan.FromSeconds(1));
        var second = await QueueAsync("b");
        Assert.Equal(first, await ClaimAsync());

        // Its worker's heartbeat may wait behind the claim that comes now for the second run.
        var publish = await OtherWriter.QueueAsync(host);
        var claim = await ApartAsync(ClaimAsync);
        _clock.Advance(2 * RunProcessor.Lease);
        await publish.EndAsync();
        Assert.Equal(second, await claim.WaitAsync(TimeSpan.FromSeconds(20), Ct));
        Assert.Equal(1, (await RunAsync(host, first)).Attempts);
    }

    [Fact]
    public async Task A_run_is_leased_from_when_its_claim_its_checkpoint_and_its_heartbeat_got_to_write()
    {
        await using var host = await StartAsync();
        var processor = host.Services.GetRequiredService<RunProcessor>();
        var accepted = await host.RunAsync(new ApplyPlan
        {
            Plan = new PlanDocument
            {
                Namespace = Guid.Parse("3f0b5c8e-6a2d-4c1e-9b7a-1d2e3f4a5b6c"),
                Steps = [.. Enumerable.Range(0, 5).Select(i => new PlanStep { Create = "author", Key = $"a{i}", Fields = new JsonObject { ["name"] = $"Author {i}" } })],
            },
        });
        var id = accepted.Run!.Id;

        // Writers take turns in the order they came, so the one after a worker's write shows what it wrote.
        var publish = await OtherWriter.QueueAsync(host);
        var working = await ApartAsync(() => processor.RunPendingAsync(Ct));
        var next = await OtherWriter.QueueAsync(host);
        _clock.Advance(2 * RunProcessor.Lease);
        await publish.EndAsync();
        await next.HasTurnAsync();
        var claimed = await RunAsync(host, id);
        Assert.Equal((RunStates.Running, 1, _clock.GetUtcNow() + RunProcessor.Lease), (claimed.State, claimed.Attempts, claimed.LeaseUntil));

        // Its first chunk waits now, then a heartbeat behind it.
        (publish, next) = (next, null!);
        await Task.Delay(300, Ct);
        next = await OtherWriter.QueueAsync(host);
        _clock.Advance(RunProcessor.Lease / 3);
        await Task.Delay(300, Ct);
        _clock.Advance(2 * RunProcessor.Lease);
        // Another worker finds the lease run out and comes to wait behind the heartbeat.
        var other = await ApartAsync(() => processor.RunPendingAsync(Ct));
        var last = await OtherWriter.QueueAsync(host);
        await publish.EndAsync();
        await next.HasTurnAsync();
        var chunk = await RunAsync(host, id);
        Assert.Equal((2, _clock.GetUtcNow() + RunProcessor.Lease), ((int)chunk.Checkpoint["next"]!, chunk.LeaseUntil));

        _clock.Advance(RunProcessor.Lease * 2);
        await next.EndAsync();
        await last.HasTurnAsync();
        var beaten = await RunAsync(host, id);
        Assert.Equal((1, _clock.GetUtcNow() + RunProcessor.Lease), (beaten.Attempts, beaten.LeaseUntil));
        await last.EndAsync();

        Assert.Equal(0, await other.WaitAsync(TimeSpan.FromSeconds(20), Ct));
        Assert.Equal(1, await working.WaitAsync(TimeSpan.FromSeconds(20), Ct));
        var run = await RunAsync(host, id);
        Assert.Equal((RunStates.Succeeded, 1, 5), (run.State, run.Attempts, (int)run.Progress["done"]!));
    }
}
