using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Aronia.Operations;
using Aronia.Storage;

namespace Aronia.Jobs;

/// <summary>
/// A job's declaration (docs/spec/10-platform.md#jobs): its name, schedule (cron or interval; null: run by hand only),
/// timeout, concurrency key (one run at a time per key; the name by default), whether it removes data
/// (<see cref="Destructive"/>: a manual run needs <c>allowDestructive</c>, which nothing else implies), and how many
/// attempts a failing run gets.
/// </summary>
public sealed record JobDefinition(string Name, string? Schedule)
{
    public bool Destructive { get; init; }

    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(10);

    public string? ConcurrencyKey { get; init; }

    public int MaxAttempts { get; init; } = 3;

    public string Description { get; init; } = "";
}

/// <summary>
/// A job declared in code. The declaration is a static member, so registering a job reads no attributes at run time:
/// <c>public static JobDefinition Definition =&gt; new("versions.prune", "0 3 * * *") { Destructive = true };</c>
/// </summary>
public interface IJob
{
    static abstract JobDefinition Definition { get; }

    /// <summary>Does the work. The result (a small summary) is recorded with the run.</summary>
    Task<JsonNode?> RunAsync(JobContext context, CancellationToken cancellationToken);
}

/// <summary>What a running job gets: its run, the clock, storage, and a heartbeat that keeps its lease.</summary>
public sealed class JobContext(JobRunRow run, TimeProvider clock, IStorage storage, Func<CancellationToken, Task> heartbeat)
{
    public JobRunRow Run { get; } = run;

    public TimeProvider Clock { get; } = clock;

    public IStorage Storage { get; } = storage;

    /// <summary>Extends the run's lease; long jobs call it between batches (the scheduler also beats on a timer).</summary>
    public Task HeartbeatAsync(CancellationToken cancellationToken) => heartbeat(cancellationToken);
}

/// <summary>A job the host has: its declaration and its type (resolved from DI when it runs).</summary>
public sealed record JobRegistration(JobDefinition Definition, Type Type)
{
    public JobSchedule? Schedule { get; } = Definition.Schedule is { } text ? JobSchedule.Parse(text) : null;

    public string ConcurrencyKey => Definition.ConcurrencyKey ?? Definition.Name;
}

/// <summary>Scheduler settings (<c>Aronia:Jobs</c>).</summary>
public sealed class JobOptions
{
    /// <summary>
    /// Whether this process runs jobs (in the worker role). Turn it off for a restored copy of another environment, so it
    /// never runs that environment's maintenance (docs/spec/10-platform.md#jobs); restored-mode detection is v1.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>How often the scheduler looks for due jobs when nothing wakes it (default 15 seconds).</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>How long a claimed run's lease lasts between heartbeats (default 1 minute).</summary>
    public TimeSpan Lease { get; set; } = TimeSpan.FromMinutes(1);
}

/// <summary>The telemetry of the worker loops: the <c>Aronia.Workers</c> activity source and meter.</summary>
public static class WorkerTelemetry
{
    public static readonly ActivitySource ActivitySource = new("Aronia.Workers");

    public static readonly Meter Meter = new("Aronia.Workers");

    public static readonly Counter<long> JobRuns = Meter.CreateCounter<long>("aronia.job.runs", description: "Job runs finished, by job and outcome");

    public static readonly Histogram<double> JobDuration = Meter.CreateHistogram<double>("aronia.job.duration", "ms", "How long job runs take, by job and outcome");

    public static readonly Counter<long> WebhookDeliveries = Meter.CreateCounter<long>("aronia.webhook.deliveries", description: "Webhook delivery attempts, by outcome");

    public static readonly Counter<long> WebhookFailures = Meter.CreateCounter<long>("aronia.webhook.failures", description: "Webhook delivery attempts that failed");

    public static readonly Histogram<long> CacheTagFanOut = Meter.CreateHistogram<long>("aronia.publish.cache_tags", description: "Cache tags per published event (the fan-out of a publish)");

    public static readonly Counter<long> Transforms = Meter.CreateCounter<long>("aronia.media.transforms", description: "Image transform requests, by outcome (hit, rendered)");

    public static readonly Histogram<double> TransformDuration = Meter.CreateHistogram<double>("aronia.media.transform.duration", "ms", "How long rendering an image transform takes");
}

/// <summary>
/// The jobs scheduler (docs/spec/10-platform.md#jobs): queues a run when a job's schedule comes due (one replica takes
/// each slot: the update of <c>jobs.next_run_at</c> decides), and runs queued runs one at a time per concurrency key,
/// claimed with <c>FOR UPDATE SKIP LOCKED</c> under a lease that heartbeats extend. A failing run is retried with
/// backoff up to its job's attempts; a crashed worker's run is taken over when its lease runs out. Every run is recorded
/// in <c>job_runs</c>.
/// </summary>
public sealed partial class JobScheduler(IStorage storage, IServiceProvider services, IEnumerable<JobRegistration> registrations, JobOptions options,
    TimeProvider clock, ILogger<JobScheduler> logger, Hosting.EnvironmentState? environment = null)
{
    /// <summary>Whether jobs run here now: not on a restored database until it is adopted (docs/spec/11-dx-testing.md#environment-sync).</summary>
    private ValueTask<bool> AllowedAsync(CancellationToken ct) => environment?.AllowsOutboundAsync(ct) ?? ValueTask.FromResult(true);

    private readonly Dictionary<string, JobRegistration> _jobs = registrations.GroupBy(r => r.Definition.Name, StringComparer.Ordinal)
        .ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);
    private bool _ensured;

    public JobOptions Options => options;

    public IReadOnlyCollection<JobRegistration> Jobs => _jobs.Values;

    public JobRegistration? Find(string name) => _jobs.GetValueOrDefault(name);

    private TaskCompletionSource _wake = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes when a run is queued in this process (the loop then runs it without waiting for its interval).</summary>
    public Task Woken => Volatile.Read(ref _wake).Task;

    /// <summary>Wakes this process's loop (a run was queued); other replicas wake through <c>LISTEN/NOTIFY</c> or their interval.</summary>
    public void Wake() => Interlocked.Exchange(ref _wake, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();

    /// <summary>Queues the runs whose schedule came due, then runs what is queued. Returns the runs finished.</summary>
    public async Task<int> RunDueAsync(CancellationToken cancellationToken = default)
    {
        await QueueDueAsync(cancellationToken).ConfigureAwait(false);
        return await RunPendingAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Queues a run for each job whose schedule came due.</summary>
    public async Task QueueDueAsync(CancellationToken cancellationToken = default)
    {
        var now = clock.GetUtcNow();
        await using var session = await storage.BeginAsync(cancellationToken).ConfigureAwait(false);
        if (!_ensured)
        {
            foreach (var job in _jobs.Values)
            {
                await session.Platform.EnsureJobAsync(job.Definition.Name, job.Schedule?.Next(now), now, cancellationToken).ConfigureAwait(false);
            }
        }
        // On a restored database nothing comes due (its jobs are registered all the same).
        var schedules = await AllowedAsync(cancellationToken).ConfigureAwait(false)
            ? await session.Platform.GetJobSchedulesAsync(cancellationToken).ConfigureAwait(false)
            : new Dictionary<string, DateTimeOffset?>();
        foreach (var job in _jobs.Values.Where(j => j.Schedule is not null))
        {
            if (schedules.GetValueOrDefault(job.Definition.Name) is { } due && due <= now
                && await session.Platform.TakeScheduledSlotAsync(job.Definition.Name, now, job.Schedule!.Next(now), cancellationToken).ConfigureAwait(false))
            {
                await session.Platform.InsertJobRunAsync(NewRun(job, "schedule", null, now), cancellationToken).ConfigureAwait(false);
            }
        }
        await session.CommitAsync(cancellationToken).ConfigureAwait(false);
        _ensured = true;
    }

    /// <summary>Queues a run by hand (<c>jobs.run</c>), in the operation's transaction.</summary>
    public async Task<JobRunRow> QueueAsync(IStorageSession session, JobRegistration job, ActorRef actor, CancellationToken cancellationToken)
    {
        var run = NewRun(job, "manual", actor, clock.GetUtcNow());
        await session.Platform.InsertJobRunAsync(run, cancellationToken).ConfigureAwait(false);
        return run;
    }

    /// <summary>
    /// Queues a run of a job for work a request left behind (trigger <c>request</c>: the recovery emails), in the caller's
    /// transaction, unless a run of it is queued already (that one will do the work). Workers on other replicas are woken
    /// when the transaction commits; call <see cref="Wake"/> after the commit for this one. False when the job isn't declared.
    /// </summary>
    public async Task<bool> QueueForRequestAsync(IStorageSession session, string name, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (Find(name) is not { } job)
        {
            return false;
        }
        if (await session.Platform.InsertJobRunUnlessQueuedAsync(NewRun(job, "request", null, clock.GetUtcNow()), cancellationToken).ConfigureAwait(false))
        {
            await session.Platform.NotifyAsync(WakeChannels.Jobs, cancellationToken).ConfigureAwait(false);
        }
        return true;
    }

    private JobRunRow NewRun(JobRegistration job, string trigger, ActorRef? actor, DateTimeOffset now) =>
        new(Guid.CreateVersion7(now), job.Definition.Name, job.ConcurrencyKey, trigger, JobRunStates.Queued, actor, 0, now, null, null, null, null, null, null, now);

    /// <summary>Runs queued runs until none is runnable. Returns how many finished (succeeded, failed or requeued for a retry).</summary>
    public async Task<int> RunPendingAsync(CancellationToken cancellationToken = default)
    {
        var finished = 0;
        if (!await AllowedAsync(cancellationToken).ConfigureAwait(false))
        {
            // A restored database runs no job (queued runs wait; adopting fails them) until it is adopted.
            return 0;
        }
        while (!cancellationToken.IsCancellationRequested)
        {
            JobRunRow? run;
            await using (var session = await storage.BeginAsync(cancellationToken).ConfigureAwait(false))
            {
                var now = clock.GetUtcNow();
                run = await session.Platform.ClaimJobRunAsync(now, now + options.Lease, cancellationToken).ConfigureAwait(false);
                await session.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            if (run is null)
            {
                return finished;
            }
            await ExecuteAsync(run, cancellationToken).ConfigureAwait(false);
            finished++;
        }
        return finished;
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "A failing job is recorded on its run and retried; the scheduler keeps going.")]
    private async Task ExecuteAsync(JobRunRow run, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        using var activity = WorkerTelemetry.ActivitySource.StartActivity($"aronia job {run.Job}");
        activity?.SetTag("aronia.job", run.Job);
        activity?.SetTag("aronia.job.run", run.Id.ToString());
        activity?.SetTag("aronia.job.attempt", run.Attempts);
        if (!_jobs.TryGetValue(run.Job, out var job))
        {
            await FinishAsync(run, JobRunStates.Failed, null, $"The job '{run.Job}' isn't declared in this host.", null, cancellationToken).ConfigureAwait(false);
            return;
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(job.Definition.Timeout);
        var lost = false;
        // A heartbeat that fails (the database is briefly unreachable) is logged and tried again on the next beat; it
        // never faults the run. Losing the lease is explicit: the row no longer matches this attempt (the lease ran out
        // and another worker took the run over), so the job is cancelled and the other worker records the outcome.
        async Task Heartbeat(CancellationToken ct)
        {
            if (lost)
            {
                return;
            }
            try
            {
                await using var session = await storage.BeginAsync(ct).ConfigureAwait(false);
                var now = clock.GetUtcNow();
                var held = await session.Platform.HeartbeatJobRunAsync(run.Id, run.Attempts, now, now + options.Lease, ct).ConfigureAwait(false);
                await session.CommitAsync(ct).ConfigureAwait(false);
                if (!held)
                {
                    lost = true;
                    LogLeaseLost(logger, run.Job, run.Id, run.Attempts);
                    await timeout.CancelAsync().ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogHeartbeatFailed(logger, ex, run.Job, run.Id);
            }
        }
        using var beating = new CancellationTokenSource();
        var beater = BeatAsync(Heartbeat, beating.Token);
        string outcome;
        try
        {
            var instance = (IJob)(services.GetService(job.Type) ?? throw new InvalidOperationException($"The job type {job.Type.Name} isn't registered."));
            var result = await instance.RunAsync(new JobContext(run, clock, storage, Heartbeat), timeout.Token).ConfigureAwait(false);
            await beating.CancelAsync().ConfigureAwait(false);
            await beater.ConfigureAwait(false);
            await FinishAsync(run, JobRunStates.Succeeded, result, null, null, cancellationToken).ConfigureAwait(false);
            outcome = "succeeded";
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            await beating.CancelAsync().ConfigureAwait(false);
            await beater.ConfigureAwait(false);
            if (lost)
            {
                // Another worker took the run over (this one's lease ran out): it records the outcome.
                return;
            }
            var message = timeout.IsCancellationRequested ? $"The run took longer than the job's timeout ({job.Definition.Timeout})." : ex.Message;
            var retry = run.Attempts < job.Definition.MaxAttempts;
            LogJobFailed(logger, ex, run.Job, run.Id, run.Attempts, retry);
            await FinishAsync(run, retry ? JobRunStates.Queued : JobRunStates.Failed, null, message,
                retry ? clock.GetUtcNow() + TimeSpan.FromSeconds(30 * Math.Pow(2, run.Attempts - 1)) : null, cancellationToken).ConfigureAwait(false);
            outcome = retry ? "retrying" : "failed";
            activity?.SetStatus(ActivityStatusCode.Error, message);
        }
        var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        WorkerTelemetry.JobRuns.Add(1, new KeyValuePair<string, object?>("job", run.Job), new KeyValuePair<string, object?>("outcome", outcome));
        WorkerTelemetry.JobDuration.Record(elapsed, new KeyValuePair<string, object?>("job", run.Job), new KeyValuePair<string, object?>("outcome", outcome));
    }

    // A fixed schedule (a periodic timer, not a delay after each beat), so a beat that comes due while the previous one is
    // still writing isn't lost.
    private async Task BeatAsync(Func<CancellationToken, Task> heartbeat, CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(options.Lease / 3, clock);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                await heartbeat(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // The run finished.
        }
    }

    private async Task FinishAsync(JobRunRow run, string state, JsonNode? result, string? error, DateTimeOffset? notBefore, CancellationToken cancellationToken)
    {
        await using var session = await storage.BeginAsync(cancellationToken).ConfigureAwait(false);
        await session.Platform.FinishJobRunAsync(run.Id, run.Attempts, state, result, error, clock.GetUtcNow(), notBefore, cancellationToken).ConfigureAwait(false);
        await session.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {Job} run {Run}: a heartbeat failed; the run continues and beats again")]
    private static partial void LogHeartbeatFailed(ILogger logger, Exception exception, string job, Guid run);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {Job} run {Run} lost its lease on attempt {Attempt}; another worker took it over")]
    private static partial void LogLeaseLost(ILogger logger, string job, Guid run, int attempt);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {Job} run {Run} failed on attempt {Attempt} (retrying: {Retry})")]
    private static partial void LogJobFailed(ILogger logger, Exception exception, string job, Guid run, int attempt, bool retry);
}
