using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Aronia.Jobs;
using Aronia.Storage;
using Aronia.TestStorage;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

public sealed record LoopStartedRun(Guid Id, string Job, string ConcurrencyKey, string Trigger);

/// <summary>What the jobs loop's test jobs saw, and the barriers they wait on.</summary>
public sealed class JobLoopProbe
{
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, TaskCompletionSource> _releases = [];
    private readonly Dictionary<string, int> _runningByKey = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _mostByKey = new(StringComparer.Ordinal);
    private readonly List<LoopStartedRun> _started = [];
    private readonly List<Guid> _ended = [];
    private readonly List<Guid> _cancelled = [];
    private readonly List<(string Method, string Message)> _refusedCalls = [];
    private readonly ManualResetEventSlim _syncRelease = new(false);
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _releaseAll;
    private int _running;
    private int _mostRunning;

    public TaskCompletionSource? Unwind { get; set; }

    public IReadOnlyList<LoopStartedRun> Started
    {
        get
        {
            lock (_gate)
            {
                return [.. _started];
            }
        }
    }

    public IReadOnlyList<Guid> Ended
    {
        get
        {
            lock (_gate)
            {
                return [.. _ended];
            }
        }
    }

    public IReadOnlyList<Guid> Cancelled
    {
        get
        {
            lock (_gate)
            {
                return [.. _cancelled];
            }
        }
    }

    public IReadOnlyList<(string Method, string Message)> RefusedCalls
    {
        get
        {
            lock (_gate)
            {
                return [.. _refusedCalls];
            }
        }
    }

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

    public void ReleaseSynchronously() => _syncRelease.Set();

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
            _started.Add(new LoopStartedRun(run.Id, run.Job, run.ConcurrencyKey, run.Trigger));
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
            _ended.Add(run);
            _running--;
            _runningByKey[concurrencyKey] = _runningByKey.GetValueOrDefault(concurrencyKey) - 1;
            Signal();
        }
    }

    private void RecordCancelled(Guid run)
    {
        lock (_gate)
        {
            _cancelled.Add(run);
            Signal();
        }
    }

    public void RecordRefusedCall(string method, string message)
    {
        lock (_gate)
        {
            _refusedCalls.Add((method, message));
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

    public void BlockSynchronously(JobContext context, CancellationToken cancellationToken)
    {
        RecordStarted(context.Run);
        try
        {
            _syncRelease.Wait(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            RecordCancelled(context.Run.Id);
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

/// <summary>Blocks asynchronously until the test releases its run.</summary>
public sealed class LoopBlockingJob(JobLoopProbe probe) : IJob
{
    public static JobDefinition Definition => new("test.loop.blocking", null) { MaxAttempts = 1 };

    public Task<JsonNode?> RunAsync(JobContext context, CancellationToken cancellationToken) => probe.BlockAsync(context, cancellationToken);
}

/// <summary>Blocks synchronously, before it returns a task, until the test releases its run.</summary>
public sealed class LoopSyncBlockingJob(JobLoopProbe probe) : IJob
{
    public static JobDefinition Definition => new("test.loop.syncBlocking", null) { MaxAttempts = 1 };

    public Task<JsonNode?> RunAsync(JobContext context, CancellationToken cancellationToken)
    {
        probe.BlockSynchronously(context, cancellationToken);
        return Task.FromResult<JsonNode?>(null);
    }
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

/// <summary>Calls RunPendingAsync and RunDueAsync from inside a run, recording what each answered.</summary>
public sealed class LoopCallsSchedulerJob(JobLoopProbe probe) : IJob
{
    public static JobDefinition Definition => new("test.loop.callsScheduler", null) { MaxAttempts = 1 };

    public async Task<JsonNode?> RunAsync(JobContext context, CancellationToken cancellationToken)
    {
        var scheduler = context.Services.GetRequiredService<JobScheduler>();
        (string Method, Func<Task> Call)[] calls =
        [
            ("RunPendingAsync", () => scheduler.RunPendingAsync(cancellationToken)),
            ("RunDueAsync", () => scheduler.RunDueAsync(cancellationToken)),
        ];
        foreach (var (method, call) in calls)
        {
            try
            {
                await call().ConfigureAwait(false);
                probe.RecordRefusedCall(method, "no exception");
            }
            catch (InvalidOperationException ex)
            {
                probe.RecordRefusedCall(method, ex.Message);
            }
        }
        return null;
    }
}

/// <summary>The worker's jobs loop keeps queueing due schedules and starting queued runs while other runs are in progress.</summary>
public sealed class JobLoopTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<AroniaTestHost> StartAsync(IReadOnlyDictionary<string, string?>? configuration = null, bool quickScheduled = false, bool scheduledBlocking = false,
        ILoggerProvider? logs = null)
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
                .AddJob<LoopSyncBlockingJob>()
                .AddJob<LoopQuickJob>()
                .AddJob<LoopCallsSchedulerJob>();
            if (quickScheduled)
            {
                cms.AddJob<LoopQuickScheduledJob>();
            }
            if (scheduledBlocking)
            {
                cms.AddJob<LoopScheduledBlockingJob>();
            }
            cms.Services.AddSingleton<JobLoopProbe>();
            if (logs is not null)
            {
                cms.Services.AddSingleton(logs);
            }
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
        var scheduled = probe.Started.First(s => s.Job == "test.loop.quickScheduled");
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
    public async Task A_synchronously_blocking_job_doesnt_stop_the_loop()
    {
        await using var host = await StartAsync();
        var probe = host.Services.GetRequiredService<JobLoopProbe>();
        var queue = host.Services.GetRequiredService<IJobQueue>();
        var blocking = await queue.QueueAsync<LoopSyncBlockingJob>(ct: Ct);
        await probe.WaitForAsync(() => probe.Started.Any(s => s.Id == blocking.Run), "the synchronous run to start", Ct);
        try
        {
            var quick = await queue.QueueAsync<LoopQuickJob>(ct: Ct);
            await probe.WaitForAsync(() => probe.Ended.Contains(quick.Run), "the quick run to finish", Ct);
            Assert.DoesNotContain(blocking.Run, probe.Ended);
        }
        finally
        {
            probe.ReleaseSynchronously();
        }
        await probe.WaitForAsync(() => probe.Ended.Contains(blocking.Run), "the synchronous run to finish", Ct);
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
    public async Task A_run_waiting_for_a_retry_doesnt_skip_the_jobs_scheduled_slot()
    {
        await using var host = await StartAsync(new Dictionary<string, string?> { ["Aronia:Roles"] = "web" }, scheduledBlocking: true);
        var storage = host.Services.GetRequiredService<IStorage>();
        var scheduler = host.Services.GetRequiredService<JobScheduler>();
        await scheduler.QueueDueAsync(Ct);
        var now = host.Clock.GetUtcNow();
        host.Clock.Advance(TimeSpan.FromSeconds(2));

        var retry = new JobRunRow(Guid.CreateVersion7(now), "test.loop.scheduledBlocking", "test.loop.scheduledBlocking",
            JobRunTriggers.Schedule, JobRunStates.Queued, null, 1, now, null, null, null, null, null, null, now);
        await using (var session = await storage.BeginAsync(Ct))
        {
            await session.Platform.InsertJobRunAsync(retry, Ct);
            await session.CommitAsync(Ct);
        }
        await scheduler.QueueDueAsync(Ct);

        Assert.Equal(2, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.job_runs WHERE job = 'test.loop.scheduledBlocking' AND trigger = 'schedule'"));
        Assert.Equal(1, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.job_runs WHERE job = 'test.loop.scheduledBlocking' AND state = 'queued' AND attempts = 0"));
    }

    [Fact]
    public async Task Taking_a_scheduled_slot_is_atomic_across_workers_whose_clocks_differ()
    {
        await using var host = await StartAsync(new Dictionary<string, string?> { ["Aronia:Roles"] = "web" });
        var storage = host.Services.GetRequiredService<IStorage>();
        var nowA = host.Clock.GetUtcNow();
        var nextA = nowA.AddMinutes(5);
        var nowB = nextA;
        await using (var setup = await storage.BeginAsync(Ct))
        {
            await setup.Platform.EnsureJobAsync("test.loop.slot", nowA.AddMinutes(-1), nowA, Ct);
            await setup.CommitAsync(Ct);
        }

        await using var a = await storage.BeginAsync(Ct);
        Assert.True(await a.Platform.TakeScheduledSlotAsync("test.loop.slot", nowA, nextA, Ct));
        var runA = new JobRunRow(Guid.CreateVersion7(nowA), "test.loop.slot", "test.loop.slot",
            JobRunTriggers.Schedule, JobRunStates.Queued, null, 0, nowA, null, null, null, null, null, null, nowA);
        await a.Platform.InsertJobRunAsync(runA, Ct);

        Task<bool> b;
        using (ExecutionContext.SuppressFlow())
        {
            b = Task.Run(async () =>
            {
                await using var session = await storage.BeginAsync(Ct);
                var taken = await session.Platform.TakeScheduledSlotAsync("test.loop.slot", nowB, nowB.AddMinutes(5), Ct);
                await session.CommitAsync(Ct);
                return taken;
            }, Ct);
        }
        if (SqliteTestStorage.Selected)
        {
            await Task.Delay(500, Ct);
        }
        else
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            while (await Database.ScalarAsync(host,
                "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock' AND query LIKE 'UPDATE jobs SET next_run_at%'") == 0)
            {
                Assert.True(DateTime.UtcNow < deadline, "The second worker didn't wait for the jobs row.");
                await Task.Delay(25, Ct);
            }
        }
        await a.CommitAsync(Ct);

        Assert.False(await b.WaitAsync(TimeSpan.FromSeconds(15), Ct));
        Assert.Equal(1, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.job_runs WHERE job = 'test.loop.slot' AND trigger = 'schedule'"));
        Assert.Equal(1, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.jobs WHERE name = $1 AND next_run_at > $2", "test.loop.slot", nowB));
    }

    [Fact]
    public async Task RunPendingAsync_and_RunDueAsync_return_without_a_slot_when_nothing_is_runnable()
    {
        await using var host = await StartAsync(new Dictionary<string, string?> { ["Aronia:Jobs:MaxConcurrent"] = "1" });
        var probe = host.Services.GetRequiredService<JobLoopProbe>();
        var scheduler = host.Services.GetRequiredService<JobScheduler>();
        var slow = await host.Services.GetRequiredService<IJobQueue>().QueueAsync<LoopBlockingJob>(ct: Ct);
        await probe.WaitForAsync(() => probe.Started.Any(s => s.Id == slow.Run), "the loop run to start", Ct);

        Assert.Equal(0, await scheduler.RunPendingAsync(Ct).WaitAsync(TimeSpan.FromSeconds(3), Ct));
        Assert.Equal(0, await scheduler.RunDueAsync(Ct).WaitAsync(TimeSpan.FromSeconds(3), Ct));

        probe.Release(slow.Run);
        await probe.WaitForAsync(() => probe.Ended.Contains(slow.Run), "the loop run to finish", Ct);
    }

    [Fact]
    public async Task RunPendingAsync_and_RunDueAsync_inside_a_job_throw_and_say_to_queue_instead()
    {
        await using var host = await StartAsync(new Dictionary<string, string?> { ["Aronia:Roles"] = "web" });
        var probe = host.Services.GetRequiredService<JobLoopProbe>();
        var scheduler = host.Services.GetRequiredService<JobScheduler>();
        await host.Services.GetRequiredService<IJobQueue>().QueueAsync<LoopCallsSchedulerJob>(ct: Ct);

        Assert.Equal(1, await scheduler.RunPendingAsync(Ct));
        var refused = probe.RefusedCalls;
        Assert.Equal(2, refused.Count);
        Assert.Contains(refused, r => r.Method == "RunPendingAsync");
        Assert.Contains(refused, r => r.Method == "RunDueAsync");
        Assert.All(refused, r =>
        {
            Assert.NotEqual("no exception", r.Message);
            Assert.Contains("IJobQueue", r.Message, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task A_slot_freed_by_a_direct_call_wakes_the_loop()
    {
        await using var host = await StartAsync(new Dictionary<string, string?> { ["Aronia:Roles"] = "web" });
        var scheduler = host.Services.GetRequiredService<JobScheduler>();
        await host.Services.GetRequiredService<IJobQueue>().QueueAsync<LoopQuickJob>(ct: Ct);
        var woken = scheduler.Woken;
        Assert.False(woken.IsCompleted);

        Assert.Equal(1, await scheduler.RunPendingAsync(Ct));
        Assert.True(woken.IsCompleted);
    }

    private static async Task PollAsync(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, $"The jobs loop didn't reach: {what}.");
            await Task.Delay(20, Ct);
        }
    }

    [Fact]
    public async Task Runs_whose_outcome_cant_be_written_hold_up_a_queued_run_for_one_interval_at_most()
    {
        const int Runs = 4;
        using var logs = new CapturingLoggerProvider();
        int Failures() => logs.Entries.Count(e => e.Level == LogLevel.Error && e.Message.StartsWith("The jobs loop failed", StringComparison.Ordinal));
        await using var host = await StartAsync(new Dictionary<string, string?> { ["Aronia:Jobs:MaxConcurrent"] = "4", ["Aronia:Jobs:Interval"] = "00:00:10" }, logs: logs);
        var probe = host.Services.GetRequiredService<JobLoopProbe>();
        var queue = host.Services.GetRequiredService<IJobQueue>();
        // The blocking job's runs can start, but not end: writing their outcome fails, and so does writing that they failed.
        await Database.ExecuteAsync(host, TestDb.Either("""
            CREATE FUNCTION aronia.test_fail_finish() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF OLD.job = 'test.loop.blocking' AND OLD.state = 'running' THEN RAISE EXCEPTION 'outcome refused'; END IF;
                RETURN NEW;
            END $$;
            CREATE TRIGGER test_fail_finish BEFORE UPDATE ON aronia.job_runs FOR EACH ROW EXECUTE FUNCTION aronia.test_fail_finish();
            """, """
            CREATE TRIGGER test_fail_finish BEFORE UPDATE ON job_runs WHEN OLD.job = 'test.loop.blocking' AND OLD.state = 'running'
            BEGIN SELECT RAISE(ABORT, 'outcome refused'); END;
            """));
        // A run's activity stops as the run ends, after its last write failed.
        var over = new ConcurrentDictionary<string, bool>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Aronia.Workers",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity => over[(string)activity.GetTagItem("aronia.job.run")!] = true,
        };
        ActivitySource.AddActivityListener(listener);
        var blocked = new List<Guid>();
        for (var i = 0; i < Runs; i++)
        {
            blocked.Add((await queue.QueueAsync<LoopBlockingJob>(new JobQueueOptions { ConcurrencyKey = $"run{i}" }, Ct)).Run);
        }
        await probe.WaitForAsync(() => probe.Started.Count == Runs, "the runs to start", Ct);

        probe.ReleaseAll();
        await PollAsync(() => blocked.All(id => over.ContainsKey(id.ToString())) && Failures() > 0, "every run over and a failed pass");
        var quick = await queue.QueueAsync<LoopQuickJob>(ct: Ct);
        // One interval, in steps and with half of one to spare, since the loop may begin its wait a moment after it logs.
        for (var i = 0; i < 15 && !probe.Ended.Contains(quick.Run); i++)
        {
            host.Clock.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(20, Ct);
        }
        await probe.WaitForAsync(() => probe.Ended.Contains(quick.Run), "the quick run to finish within an interval", Ct);
        await PollAsync(() => Failures() == Runs, "each run's failure logged");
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
