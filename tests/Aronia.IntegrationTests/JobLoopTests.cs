using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Jobs;
using Aronia.Storage;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>What the jobs loop's test jobs saw, and the barriers they wait on.</summary>
public sealed class JobLoopProbe
{
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, TaskCompletionSource> _releases = [];
    private readonly Dictionary<string, int> _runningByKey = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _mostByKey = new(StringComparer.Ordinal);
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _releaseAll;
    private int _running;
    private int _mostRunning;

    public TaskCompletionSource? Unwind { get; set; }

    public List<(Guid Id, string Job, string ConcurrencyKey, string Trigger)> Started { get; } = [];

    public List<Guid> Ended { get; } = [];

    public List<Guid> Cancelled { get; } = [];

    public int MostRunning
    {
        get
        {
            lock (_gate)
            {
                return _mostRunning;
            }
        }
    }

    public int MostRunningOf(string concurrencyKey)
    {
        lock (_gate)
        {
            return _mostByKey.GetValueOrDefault(concurrencyKey);
        }
    }

    public void Release(Guid run)
    {
        lock (_gate)
        {
            if (!_releases.TryGetValue(run, out var release))
            {
                release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _releases[run] = release;
            }
            release.TrySetResult();
        }
    }

    public void ReleaseAll()
    {
        lock (_gate)
        {
            _releaseAll = true;
            foreach (var release in _releases.Values)
            {
                release.TrySetResult();
            }
        }
    }

    private Task WaitForReleaseAsync(Guid run)
    {
        lock (_gate)
        {
            if (_releaseAll)
            {
                return Task.CompletedTask;
            }
            if (!_releases.TryGetValue(run, out var release))
            {
                release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _releases[run] = release;
            }
            return release.Task;
        }
    }

    private void RecordStarted(JobRunRow run)
    {
        lock (_gate)
        {
            Started.Add((run.Id, run.Job, run.ConcurrencyKey, run.Trigger));
            _running++;
            _mostRunning = Math.Max(_mostRunning, _running);
            var keyRunning = _runningByKey.GetValueOrDefault(run.ConcurrencyKey) + 1;
            _runningByKey[run.ConcurrencyKey] = keyRunning;
            _mostByKey[run.ConcurrencyKey] = Math.Max(_mostByKey.GetValueOrDefault(run.ConcurrencyKey), keyRunning);
            Signal();
        }
    }

    private void RecordEnded(Guid run, string concurrencyKey)
    {
        lock (_gate)
        {
            Ended.Add(run);
            _running--;
            _runningByKey[concurrencyKey] = _runningByKey.GetValueOrDefault(concurrencyKey) - 1;
            Signal();
        }
    }

    private void RecordCancelled(Guid run)
    {
        lock (_gate)
        {
            Cancelled.Add(run);
            Signal();
        }
    }

    private void Signal()
    {
        lock (_gate)
        {
            var previous = _changed;
            _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            previous.TrySetResult();
        }
    }

    public async Task WaitForAsync(Func<bool> condition, string what, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (true)
        {
            Task changed;
            lock (_gate)
            {
                if (condition())
                {
                    return;
                }
                changed = _changed.Task;
            }
            var remaining = deadline - DateTime.UtcNow;
            Assert.True(remaining > TimeSpan.Zero, $"The jobs loop didn't reach: {what}.");
            try
            {
                await changed.WaitAsync(remaining, ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // Check the condition once more, then report it.
            }
        }
    }

    public async Task<JsonNode?> BlockAsync(JobContext context, CancellationToken cancellationToken)
    {
        RecordStarted(context.Run);
        try
        {
            await WaitForReleaseAsync(context.Run.Id).WaitAsync(cancellationToken).ConfigureAwait(false);
            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            RecordCancelled(context.Run.Id);
            if (Unwind is { } unwind)
            {
                await unwind.Task.ConfigureAwait(false);
            }
            throw;
        }
        finally
        {
            RecordEnded(context.Run.Id, context.Run.ConcurrencyKey);
        }
    }

    public JsonNode? Complete(JobContext context)
    {
        RecordStarted(context.Run);
        RecordEnded(context.Run.Id, context.Run.ConcurrencyKey);
        return null;
    }
}

/// <summary>Blocks until the test releases its run.</summary>
public sealed class LoopBlockingJob(JobLoopProbe probe) : IJob
{
    public static JobDefinition Definition => new("test.loop.blocking", null) { MaxAttempts = 1 };

    public Task<JsonNode?> RunAsync(JobContext context, CancellationToken cancellationToken) => probe.BlockAsync(context, cancellationToken);
}

/// <summary>Finishes at once.</summary>
public sealed class LoopQuickJob(JobLoopProbe probe) : IJob
{
    public static JobDefinition Definition => new("test.loop.quick", null) { MaxAttempts = 1 };

    public Task<JsonNode?> RunAsync(JobContext context, CancellationToken cancellationToken) => Task.FromResult(probe.Complete(context));
}

/// <summary>Finishes at once, on a short schedule.</summary>
public sealed class LoopQuickScheduledJob(JobLoopProbe probe) : IJob
{
    public static JobDefinition Definition => new("test.loop.quickScheduled", "1s") { MaxAttempts = 1 };

    public Task<JsonNode?> RunAsync(JobContext context, CancellationToken cancellationToken) => Task.FromResult(probe.Complete(context));
}

/// <summary>Blocks until the test releases its run, on a short schedule.</summary>
public sealed class LoopScheduledBlockingJob(JobLoopProbe probe) : IJob
{
    public static JobDefinition Definition => new("test.loop.scheduledBlocking", "1s") { MaxAttempts = 1 };

    public Task<JsonNode?> RunAsync(JobContext context, CancellationToken cancellationToken) => probe.BlockAsync(context, cancellationToken);
}

/// <summary>The worker's jobs loop keeps queueing due schedules and starting queued runs while other runs are in progress.</summary>
public sealed class JobLoopTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<AroniaTestHost> StartAsync(IReadOnlyDictionary<string, string?>? configuration = null, bool quickScheduled = false, bool scheduledBlocking = false)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Aronia:Roles"] = "web,worker",
            ["Aronia:Jobs:Interval"] = "00:00:01",
            ["Aronia:Jobs:Lease"] = "01:00:00",
        };
        foreach (var (key, value) in configuration ?? new Dictionary<string, string?>())
        {
            settings[key] = value;
        }
        return AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
        {
            cms.AddSite<MainSite>().AddSite<DocsSite>()
                .AddJob<LoopBlockingJob>()
                .AddJob<LoopQuickJob>();
            if (quickScheduled)
            {
                cms.AddJob<LoopQuickScheduledJob>();
            }
            if (scheduledBlocking)
            {
                cms.AddJob<LoopScheduledBlockingJob>();
            }
            cms.Services.AddSingleton<JobLoopProbe>();
        }, configuration: settings);
    }

    private static async Task WaitForJobRowAsync(AroniaTestHost host, string job)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.jobs WHERE name = $1", job) == 0)
        {
            Assert.True(DateTime.UtcNow < deadline, $"The jobs loop didn't register '{job}'.");
            await Task.Delay(20, Ct);
        }
    }

    private static async Task<string?> NextRunAtAsync(AroniaTestHost host, string job) =>
        await Database.ScalarTextAsync(host, "SELECT next_run_at::text FROM aronia.jobs WHERE name = $1", job);

    private static async Task AdvanceSlotAsync(AroniaTestHost host, string job)
    {
        var before = await NextRunAtAsync(host, job);
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (await NextRunAtAsync(host, job) == before)
        {
            Assert.True(DateTime.UtcNow < deadline, $"The jobs loop didn't move '{job}' to its next slot.");
            host.Clock.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(20, Ct);
        }
    }

    private static async Task AdvanceUntilAsync(AroniaTestHost host, Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, $"The jobs loop didn't reach: {what}.");
            host.Clock.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(20, Ct);
        }
    }

    private static async Task WaitForRunCountsAsync(AroniaTestHost host, string job, long total, long queued, long running)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (true)
        {
            var counts = (
                await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.job_runs WHERE job = $1", job),
                await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.job_runs WHERE job = $1 AND state = 'queued'", job),
                await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.job_runs WHERE job = $1 AND state = 'running'", job));
            if (counts == (total, queued, running))
            {
                return;
            }
            Assert.True(DateTime.UtcNow < deadline,
                $"Expected '{job}' to have {total} runs ({running} running, {queued} queued), had {counts.Item1} ({counts.Item3} running, {counts.Item2} queued).");
            await Task.Delay(20, Ct);
        }
    }

    [Fact]
    public async Task A_schedule_that_comes_due_while_a_job_runs_is_queued_and_finishes_before_the_release()
    {
        await using var host = await StartAsync(quickScheduled: true);
        var probe = host.Services.GetRequiredService<JobLoopProbe>();
        await WaitForJobRowAsync(host, "test.loop.quickScheduled");
        var slow = await host.Services.GetRequiredService<IJobQueue>().QueueAsync<LoopBlockingJob>(ct: Ct);
        await probe.WaitForAsync(() => probe.Started.Any(s => s.Id == slow.Run), "the slow run to start", Ct);

        await AdvanceUntilAsync(host, () => probe.Started.Any(s => s.Job == "test.loop.quickScheduled"), "the scheduled run to start");
        var scheduled = probe.Started.Single(s => s.Job == "test.loop.quickScheduled");
        await probe.WaitForAsync(() => probe.Ended.Contains(scheduled.Id), "the scheduled run to finish", Ct);
        Assert.DoesNotContain(slow.Run, probe.Ended);

        probe.Release(slow.Run);
        await probe.WaitForAsync(() => probe.Ended.Contains(slow.Run), "the slow run to finish", Ct);
    }

    [Fact]
    public async Task A_run_queued_from_code_while_a_job_runs_starts_before_the_release()
    {
        await using var host = await StartAsync();
        var probe = host.Services.GetRequiredService<JobLoopProbe>();
        var queue = host.Services.GetRequiredService<IJobQueue>();
        var slow = await queue.QueueAsync<LoopBlockingJob>(ct: Ct);
        await probe.WaitForAsync(() => probe.Started.Any(s => s.Id == slow.Run), "the slow run to start", Ct);

        var quick = await queue.QueueAsync<LoopQuickJob>(ct: Ct);
        await probe.WaitForAsync(() => probe.Ended.Contains(quick.Run), "the quick run to finish", Ct);
        Assert.DoesNotContain(slow.Run, probe.Ended);

        probe.Release(slow.Run);
        await probe.WaitForAsync(() => probe.Ended.Contains(slow.Run), "the slow run to finish", Ct);
    }

    [Fact]
    public async Task With_MaxConcurrent_two_a_third_run_waits_for_a_slot()
    {
        await using var host = await StartAsync(new Dictionary<string, string?> { ["Aronia:Jobs:MaxConcurrent"] = "2" });
        var probe = host.Services.GetRequiredService<JobLoopProbe>();
        var queue = host.Services.GetRequiredService<IJobQueue>();
        var queued = new List<Guid>();
        for (var i = 0; i < 3; i++)
        {
            queued.Add((await queue.QueueAsync<LoopBlockingJob>(new JobQueueOptions { ConcurrencyKey = $"run{i}" }, Ct)).Run);
        }
        await probe.WaitForAsync(() => probe.Started.Count >= 2, "two runs to start", Ct);

        host.Clock.Advance(TimeSpan.FromSeconds(1));
        await Task.Delay(200, Ct);
        Assert.Equal(2, probe.Started.Count);
        Assert.Equal(2, probe.MostRunning);
        var waiting = Assert.Single(queued, id => probe.Started.All(s => s.Id != id));

        probe.Release(probe.Started[0].Id);
        await probe.WaitForAsync(() => probe.Started.Any(s => s.Id == waiting), "the third run to start", Ct);
        probe.ReleaseAll();
        await probe.WaitForAsync(() => queued.All(probe.Ended.Contains), "all three runs to finish", Ct);
    }

    [Fact]
    public async Task Two_runs_with_the_same_concurrency_key_never_overlap_in_the_worker_loop()
    {
        await using var host = await StartAsync(new Dictionary<string, string?> { ["Aronia:Jobs:MaxConcurrent"] = "4" });
        var probe = host.Services.GetRequiredService<JobLoopProbe>();
        var queue = host.Services.GetRequiredService<IJobQueue>();
        var first = await queue.QueueAsync<LoopBlockingJob>(new JobQueueOptions { ConcurrencyKey = "shared" }, Ct);
        var second = await queue.QueueAsync<LoopBlockingJob>(new JobQueueOptions { ConcurrencyKey = "shared" }, Ct);
        await probe.WaitForAsync(() => probe.Started.Count >= 1, "the first run to start", Ct);

        host.Clock.Advance(TimeSpan.FromSeconds(1));
        await Task.Delay(200, Ct);
        Assert.Single(probe.Started);
        Assert.Equal(1, probe.MostRunningOf("shared"));

        probe.Release(first.Run);
        await probe.WaitForAsync(() => probe.Started.Any(s => s.Id == second.Run), "the second run to start", Ct);
        Assert.Equal(1, probe.MostRunningOf("shared"));
        probe.Release(second.Run);
        await probe.WaitForAsync(() => probe.Ended.Contains(first.Run) && probe.Ended.Contains(second.Run), "both runs to finish", Ct);
    }

    [Fact]
    public async Task A_scheduled_job_that_outlasts_several_slots_leaves_one_scheduled_run_queued()
    {
        await using var host = await StartAsync(scheduledBlocking: true);
        var probe = host.Services.GetRequiredService<JobLoopProbe>();
        await WaitForJobRowAsync(host, "test.loop.scheduledBlocking");

        await AdvanceSlotAsync(host, "test.loop.scheduledBlocking");
        await probe.WaitForAsync(() => probe.Started.Any(s => s.Job == "test.loop.scheduledBlocking"), "the first scheduled run to start", Ct);

        // The next slot queues one run behind the running one. More slots are skipped while that run waits.
        await AdvanceSlotAsync(host, "test.loop.scheduledBlocking");
        await WaitForRunCountsAsync(host, "test.loop.scheduledBlocking", total: 2, queued: 1, running: 1);
        for (var i = 0; i < 4; i++)
        {
            await AdvanceSlotAsync(host, "test.loop.scheduledBlocking");
        }
        await WaitForRunCountsAsync(host, "test.loop.scheduledBlocking", total: 2, queued: 1, running: 1);

        probe.ReleaseAll();
        await probe.WaitForAsync(() => probe.Ended.Count == 2, "both scheduled runs to finish", Ct);
    }

    [Fact]
    public async Task A_run_queued_from_code_doesnt_skip_the_jobs_scheduled_slot()
    {
        await using var host = await StartAsync(scheduledBlocking: true);
        var probe = host.Services.GetRequiredService<JobLoopProbe>();
        await WaitForJobRowAsync(host, "test.loop.scheduledBlocking");
        var code = await host.Services.GetRequiredService<IJobQueue>().QueueAsync<LoopScheduledBlockingJob>(ct: Ct);
        await probe.WaitForAsync(() => probe.Started.Any(s => s.Id == code.Run), "the code run to start", Ct);

        await AdvanceSlotAsync(host, "test.loop.scheduledBlocking");
        await WaitForRunCountsAsync(host, "test.loop.scheduledBlocking", total: 2, queued: 1, running: 1);
        Assert.Equal(1, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.job_runs WHERE job = 'test.loop.scheduledBlocking' AND trigger = 'schedule' AND state = 'queued'"));

        probe.ReleaseAll();
        await probe.WaitForAsync(() => probe.Ended.Count == 2, "both runs to finish", Ct);
    }

    [Fact]
    public async Task Taking_a_scheduled_slot_is_atomic_across_workers_and_skips_while_a_scheduled_run_is_queued()
    {
        await using var host = await StartAsync(new Dictionary<string, string?> { ["Aronia:Roles"] = "web" });
        var storage = host.Services.GetRequiredService<IStorage>();
        var now = host.Clock.GetUtcNow();
        await using (var session = await storage.BeginAsync(Ct))
        {
            await session.Platform.EnsureJobAsync("test.loop.slot", now.AddMinutes(-1), now, Ct);
            await session.CommitAsync(Ct);
        }

        // Four workers see the same due slot at once: exactly one takes it.
        Task<bool>[] attempts;
        using (ExecutionContext.SuppressFlow())
        {
            attempts = [.. Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
            {
                await using var session = await storage.BeginAsync(Ct);
                var taken = await session.Platform.TakeScheduledSlotAsync("test.loop.slot", now, now.AddMinutes(5), Ct);
                await session.CommitAsync(Ct);
                return taken;
            }, Ct))];
        }
        await Task.WhenAll(attempts);
        Assert.Equal(1, attempts.Count(t => t.Result));

        // With a scheduled run still queued, a due slot moves on and queues nothing.
        await Database.ExecuteAsync(host, "UPDATE aronia.jobs SET next_run_at = $1 WHERE name = $2", now.AddMinutes(-1), "test.loop.slot");
        var queued = new JobRunRow(Guid.CreateVersion7(now), "test.loop.slot", "test.loop.slot", JobRunTriggers.Schedule, JobRunStates.Queued,
            null, 0, now, null, null, null, null, null, null, now);
        await using (var session = await storage.BeginAsync(Ct))
        {
            await session.Platform.InsertJobRunAsync(queued, Ct);
            await session.CommitAsync(Ct);
        }
        await using (var session = await storage.BeginAsync(Ct))
        {
            Assert.False(await session.Platform.TakeScheduledSlotAsync("test.loop.slot", now, now.AddMinutes(5), Ct));
            await session.CommitAsync(Ct);
        }
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.jobs WHERE name = $1 AND next_run_at > $2", "test.loop.slot", now));
    }

    [Fact]
    public async Task Stopping_the_host_while_a_job_runs_cancels_it_and_waits_for_it_to_unwind()
    {
        var host = await StartAsync();
        var probe = host.Services.GetRequiredService<JobLoopProbe>();
        var disposed = false;
        try
        {
            var unwind = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            probe.Unwind = unwind;
            var queued = await host.Services.GetRequiredService<IJobQueue>().QueueAsync<LoopBlockingJob>(ct: Ct);
            await probe.WaitForAsync(() => probe.Started.Any(s => s.Id == queued.Run), "the run to start", Ct);

            var stopping = host.DisposeAsync().AsTask();
            disposed = true;
            await probe.WaitForAsync(() => probe.Cancelled.Contains(queued.Run), "the run to see cancellation", Ct);
            Assert.False(stopping.IsCompleted);
            unwind.TrySetResult();
            await stopping.WaitAsync(TimeSpan.FromSeconds(30), Ct);
            Assert.Contains(queued.Run, probe.Ended);
        }
        finally
        {
            probe.Unwind?.TrySetResult();
            if (!disposed)
            {
                await host.DisposeAsync();
            }
        }
    }
}
