using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.DependencyInjection;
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

    /// <summary>Whether it runs on a restored database before adoption (it is outbound by default, so it doesn't).</summary>
    public bool RunsWhenRestored { get; init; }

    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(10);

    public string? ConcurrencyKey { get; init; }

    public int MaxAttempts { get; init; } = 3;

    public string Description { get; init; } = "";

    /// <summary>
    /// For a job with typed input (<see cref="IJob{TInput}"/>): whether it runs without input too. A scheduled run passes
    /// none, so a job with input and a schedule must say so; a job whose input is required has no plain "run now".
    /// </summary>
    public bool InputOptional { get; init; }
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

/// <summary>
/// A job that takes typed input (docs/spec/10-platform.md#jobs-with-input-m18-a), registered with
/// <c>cms.AddJob&lt;TJob, TInput&gt;()</c> and queued from code with <see cref="IJobQueue"/>. The input is a record in a
/// source-generated JSON serializer context (<see cref="InputType"/>), stored on the run; its JSON schema is what
/// <c>jobs.run</c> checks input from the CLI and the admin against. A scheduled run passes none
/// (<see cref="JobDefinition.InputOptional"/>).
/// </summary>
public interface IJob<TInput> where TInput : class
{
    static abstract JobDefinition Definition { get; }

    /// <summary>The input's contract, from a source-generated <c>JsonSerializerContext</c>.</summary>
    static abstract JsonTypeInfo<TInput> InputType { get; }

    /// <summary>Does the work with the run's input (null only when <see cref="JobDefinition.InputOptional"/>). The result is recorded with the run.</summary>
    Task<JsonNode?> RunAsync(JobContext context, TInput? input, CancellationToken cancellationToken);
}

/// <summary>What a running job gets: its run, the clock, storage, a heartbeat that keeps its lease, and operations to run as itself.</summary>
public sealed class JobContext(JobRunRow run, TimeProvider clock, IStorage storage, Func<CancellationToken, Task> heartbeat, IServiceProvider? services = null)
{
    public JobRunRow Run { get; } = run;

    /// <summary>What an operation of the job's is waiting for another one with, while it is.</summary>
    internal string? WaitingFor { get; private set; }

    /// <summary>The token the run's timeout cancels: a wait it ends is still what the run waited for.</summary>
    internal CancellationToken RunCancellation { get; init; }

    public TimeProvider Clock { get; } = clock;

    /// <summary>Storage, for Aronia's built-in jobs. A site's jobs change content only through <see cref="ExecuteAsync{TResult}"/> or <see cref="ExecuteConfirmedAsync{TResult}"/>.</summary>
    public IStorage Storage { get; } = storage;

    /// <summary>The services of the run's scope.</summary>
    public IServiceProvider Services { get; } = services ?? EmptyServices.Instance;

    /// <summary>Extends the run's lease; long jobs call it between batches (the scheduler also beats on a timer).</summary>
    public Task HeartbeatAsync(CancellationToken cancellationToken) => heartbeat(cancellationToken);

    /// <summary>
    /// Runs an operation as the job (<c>system:{job name}</c>, holding only what <c>Aronia:Access:Grants</c> gives that id,
    /// and reading content), with every rule applying as for any caller. Pass an idempotency key (the run's id, say) when
    /// a retry of the run must not repeat it.
    /// </summary>
    public Task<TResult> ExecuteAsync<TResult>(Operations.IOperation<TResult> operation, CancellationToken cancellationToken, string? idempotencyKey = null) =>
        CodeActors.WaitingOutBusyAsync(() => CodeActors.ExecuteAsync(Services, Run.Job, operation, idempotencyKey, cancellationToken, Operations.Actor.OriginOf(Run.Actor)),
            waiting => WaitingFor = waiting, RunCancellation, cancellationToken);

    /// <summary>
    /// Like <see cref="ExecuteAsync{TResult}"/>, for an operation that needs confirming: it runs the operation's dry
    /// run and then the call with the token that gave, without exposing either. An operation that needs no
    /// confirmation runs too. A retry with the same idempotency key returns its first result without a dry run; a
    /// change between the dry run and the call fails as a conflict and changes nothing.
    /// </summary>
    public Task<TResult> ExecuteConfirmedAsync<TResult>(Operations.IOperation<TResult> operation, CancellationToken cancellationToken, string? idempotencyKey = null) =>
        CodeActors.WaitingOutBusyAsync(() => CodeActors.ExecuteConfirmedAsync(Services, Run.Job, operation, idempotencyKey, cancellationToken, Operations.Actor.OriginOf(Run.Actor)),
            waiting => WaitingFor = waiting, RunCancellation, cancellationToken);

    private sealed class EmptyServices : IServiceProvider
    {
        public static readonly EmptyServices Instance = new();

        public object? GetService(Type serviceType) => null;
    }
}

/// <summary>Runs operations as the site's own code (<see cref="Operations.Actor.ForCode"/>): event handlers and jobs.</summary>
internal static class CodeActors
{
    /// <summary>
    /// A job's operation that waited for another one for as long as a write waits is tried again, until the job's timeout cancels it:
    /// failing the run would spend one of its few attempts on what someone else holds (#730).
    /// </summary>
    public static async Task<TResult> WaitingOutBusyAsync<TResult>(Func<Task<TResult>> call, Action<string?> waiting, CancellationToken run,
        CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                try
                {
                    return await call().ConfigureAwait(false);
                }
                catch (Problems.ProblemException ex) when (Problems.Fail.IsBusy(ex))
                {
                    waiting(ex.Problem.Detail);
                    await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            // The wait is over however the call ends, unless the run's own timeout ended it.
            if (!run.IsCancellationRequested)
            {
                waiting(null);
            }
        }
    }

    public static async Task<TResult> ExecuteAsync<TResult>(IServiceProvider services, string name, Operations.IOperation<TResult> operation, string? idempotencyKey,
        CancellationToken cancellationToken, string? origin = null)
    {
        var executor = services.GetRequiredService<OperationExecutor>();
        var access = services.GetService<Operations.Access.AccessOptions>() ?? new Operations.Access.AccessOptions();
        var actor = Actor.ForCode(name, access, origin);
        return await executor.ExecuteAsync(operation, new ExecutionOptions(actor) { IdempotencyKey = idempotencyKey }, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<TResult> ExecuteConfirmedAsync<TResult>(IServiceProvider services, string name, Operations.IOperation<TResult> operation, string? idempotencyKey,
        CancellationToken cancellationToken, string? origin = null)
    {
        var executor = services.GetRequiredService<OperationExecutor>();
        var access = services.GetService<Operations.Access.AccessOptions>() ?? new Operations.Access.AccessOptions();
        var actor = Actor.ForCode(name, access, origin);
        return await executor.ExecuteConfirmedAsync(operation, new ExecutionOptions(actor) { IdempotencyKey = idempotencyKey }, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// A job the host has: its declaration, its type (resolved from DI when it runs), and for a job with typed input the
/// input's contract and JSON schema.
/// </summary>
public sealed record JobRegistration(JobDefinition Definition, Type Type)
{
    public JobSchedule? Schedule { get; } = Definition.Schedule is { } text ? JobSchedule.Parse(text) : null;

    public string ConcurrencyKey => Definition.ConcurrencyKey ?? Definition.Name;

    /// <summary>The input's contract (null: the job takes none).</summary>
    public JsonTypeInfo? InputType { get; init; }

    /// <summary>The input's JSON schema (null: the job takes none).</summary>
    public JsonElement? InputSchema { get; init; }

    /// <summary>Whether a run needs input (a job with input that isn't <see cref="JobDefinition.InputOptional"/>).</summary>
    public bool InputRequired => InputType is not null && !Definition.InputOptional;

    /// <summary>Resolves the job and runs it (the input already checked against its contract).</summary>
    internal Func<IServiceProvider, JobContext, CancellationToken, Task<JsonNode?>> Invoke { get; init; } =
        (services, context, ct) => ((IJob)services.GetRequiredService(Type)).RunAsync(context, ct);

    /// <summary>A job without input.</summary>
    public static JobRegistration For<[System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicConstructors)] TJob>()
        where TJob : class, IJob => new(TJob.Definition, typeof(TJob));

    /// <summary>A job with typed input.</summary>
    public static JobRegistration For<[System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicConstructors)] TJob, TInput>()
        where TJob : class, IJob<TInput> where TInput : class
    {
        var definition = TJob.Definition;
        if (definition.Schedule is not null && !definition.InputOptional)
        {
            throw new InvalidOperationException($"Aronia: the job '{definition.Name}' has a schedule and typed input, so it must set InputOptional: a scheduled run passes none.");
        }
        var info = TJob.InputType;
        return new JobRegistration(definition, typeof(TJob))
        {
            InputType = info,
            InputSchema = OperationCatalog.SchemaOf(info),
            Invoke = (services, context, ct) =>
                services.GetRequiredService<TJob>().RunAsync(context, context.Run.Input is { } input ? input.Deserialize(info) : null, ct),
        };
    }

    /// <summary>
    /// Checks input for a run against the job's contract: the errors (with pointers) when it doesn't fit, none when it
    /// does. Input for a job that takes none, or none for a job that needs it, is an error too.
    /// </summary>
    public IReadOnlyList<Problems.ProblemError> CheckInput(JsonNode? input)
    {
        if (InputType is null)
        {
            return input is null ? [] : [new Problems.ProblemError("/input", "badInput", $"The job '{Definition.Name}' takes no input.")];
        }
        if (input is null)
        {
            return InputRequired ? [new Problems.ProblemError("/input", "badInput", $"The job '{Definition.Name}' needs input.")] : [];
        }
        var errors = InputBinding.Validate(InputSchema!.Value, input);
        if (errors.Count > 0)
        {
            return [.. errors.Select(e => e with { Pointer = "/input" + e.Pointer })];
        }
        try
        {
            _ = input.Deserialize(InputType);
            return [];
        }
        catch (JsonException ex)
        {
            return [new Problems.ProblemError("/input" + (ex.Path is { Length: > 1 } path ? "/" + path.TrimStart('$', '.').Replace('.', '/') : ""), "badInput", ex.Message)];
        }
    }
}

/// <summary>How a run queued from code waits and runs (docs/spec/10-platform.md#jobs-with-input-m18-a).</summary>
public sealed record JobQueueOptions
{
    /// <summary>Deduplicates: while a run of the job with this key waits to start, queueing again returns that run.</summary>
    public string? Key { get; init; }

    /// <summary>One running run per key: this one's, else the definition's, else the job's name.</summary>
    public string? ConcurrencyKey { get; init; }

    /// <summary>Not before this time.</summary>
    public DateTimeOffset? NotBefore { get; init; }
}

/// <summary>A run queued from code: its id, and whether it was a run already waiting with the same key.</summary>
public sealed record QueuedJobRun(Guid Run, string Job, bool Existing);

/// <summary>
/// Queues job runs from code (trigger <c>code</c>). In an event handler (<c>EventHandlerContext.Jobs</c>) or an operation
/// (<c>OperationContext.Jobs</c>) it joins that transaction, so a rollback (or a dry run) queues nothing; resolved from DI
/// it queues in its own.
/// </summary>
public interface IJobQueue
{
    /// <summary>Queues a run of a job with typed input.</summary>
    Task<QueuedJobRun> QueueAsync<TJob, TInput>(TInput input, JobQueueOptions? options = null, CancellationToken ct = default)
        where TJob : IJob<TInput> where TInput : class;

    /// <summary>Queues a run of a job without input.</summary>
    Task<QueuedJobRun> QueueAsync<TJob>(JobQueueOptions? options = null, CancellationToken ct = default) where TJob : IJob;
}

/// <summary>The job queue, in a session's transaction or (without one) in its own.</summary>
public sealed class JobQueue(JobScheduler scheduler, IStorage storage, IStorageSession? session = null, Action<Action>? onCommitted = null, ActorRef? queuedBy = null) : IJobQueue
{
    /// <summary>
    /// A queue that joins <paramref name="session"/>'s transaction (a rollback, or a dry run's, queues nothing);
    /// <paramref name="onCommitted"/> registers a callback for its commit (to wake the scheduler then), and
    /// <paramref name="queuedBy"/> is recorded as the runs' actor (an event handler's, so its loop guard knows the jobs' events).
    /// </summary>
    public JobQueue In(IStorageSession session, Action<Action>? onCommitted = null, ActorRef? queuedBy = null) => new(scheduler, storage, session, onCommitted, queuedBy);

    public Task<QueuedJobRun> QueueAsync<TJob, TInput>(TInput input, JobQueueOptions? options = null, CancellationToken ct = default)
        where TJob : IJob<TInput> where TInput : class
    {
        ArgumentNullException.ThrowIfNull(input);
        return QueueAsync(TJob.Definition.Name, JsonSerializer.SerializeToNode(input, TJob.InputType), options, ct);
    }

    public Task<QueuedJobRun> QueueAsync<TJob>(JobQueueOptions? options = null, CancellationToken ct = default) where TJob : IJob =>
        QueueAsync(TJob.Definition.Name, null, options, ct);

    private async Task<QueuedJobRun> QueueAsync(string name, JsonNode? input, JobQueueOptions? options, CancellationToken ct)
    {
        var job = scheduler.Find(name) ?? throw new InvalidOperationException($"Aronia: the job '{name}' isn't registered. Add it with cms.AddJob<…>().");
        if (job.CheckInput(input) is [var error, ..])
        {
            throw new ArgumentException($"The input for the job '{name}' doesn't fit its contract: {error.Pointer} {error.Message}", nameof(input));
        }
        if (session is not null)
        {
            var (run, existing) = await scheduler.QueueFromCodeAsync(session, job, input, options, ct, queuedBy).ConfigureAwait(false);
            onCommitted?.Invoke(scheduler.Wake);
            return new QueuedJobRun(run.Id, name, existing);
        }
        await using var own = await storage.BeginAsync(ct).ConfigureAwait(false);
        var (queued, was) = await scheduler.QueueFromCodeAsync(own, job, input, options, ct).ConfigureAwait(false);
        await own.CommitAsync(ct).ConfigureAwait(false);
        scheduler.Wake();
        return new QueuedJobRun(queued.Id, name, was);
    }
}

/// <summary>Scheduler settings (<c>Aronia:Jobs</c>).</summary>
public sealed class JobOptions
{
    /// <summary>
    /// Whether this process runs jobs (in the worker role). Turn it off for a restored copy of another environment, so it
    /// never runs that environment's maintenance (docs/spec/10-platform.md#jobs); restored-mode detection is v1.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>How often the scheduler looks for due jobs when nothing wakes it, and how long it waits after a failure, whatever would wake it (default 15 seconds).</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>How long a claimed run's lease lasts between heartbeats (default 1 minute).</summary>
    public TimeSpan Lease { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>The most runs in progress at once in this process (default 4).</summary>
    public int MaxConcurrent { get; set; } = 4;
}

/// <summary>The telemetry of the worker loops: the <c>Aronia.Workers</c> activity source and meter.</summary>
public static class WorkerTelemetry
{
    public static readonly ActivitySource ActivitySource = new("Aronia.Workers");

    public static readonly Meter Meter = new("Aronia.Workers");

    public static readonly Counter<long> JobRuns = Meter.CreateCounter<long>("aronia.job.runs", description: "Job runs finished, by job and outcome");

    public static readonly Histogram<double> JobDuration = Meter.CreateHistogram<double>("aronia.job.duration", "ms", "How long job runs take, by job and outcome");

    public static readonly Counter<long> HandlerEvents = Meter.CreateCounter<long>("aronia.handler.events", description: "Events event handlers handled, by handler");

    public static readonly Histogram<double> HandlerDuration = Meter.CreateHistogram<double>("aronia.handler.duration", "ms", "How long event handlers take per event, by handler");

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
    TimeProvider clock, ILogger<JobScheduler> logger, Hosting.EnvironmentState? environment = null, Schema.SchemaRegistry? registry = null)
{
    /// <summary>Whether runs start here: not beside an applied model this host can't work beside (docs/spec/02-architecture.md#hosts-on-an-older-model).</summary>
    private bool AcceptsWork => registry?.AcceptsWork != false;

    /// <summary>Whether jobs run here now: not on a restored database until it is adopted (docs/spec/11-dx-testing.md#environment-sync).</summary>
    private ValueTask<bool> AllowedAsync(CancellationToken ct) => environment?.AllowsOutboundAsync(ct) ?? ValueTask.FromResult(true);

    private readonly Dictionary<string, JobRegistration> _jobs = registrations.GroupBy(r => r.Definition.Name, StringComparer.Ordinal)
        .ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);
    private bool _ensured;

    public JobOptions Options => options;

    public IReadOnlyCollection<JobRegistration> Jobs => _jobs.Values;

    public JobRegistration? Find(string name) => _jobs.GetValueOrDefault(name);

    private static readonly AsyncLocal<bool> InsideJob = new();

    private const string CalledFromJob = "RunPendingAsync and RunDueAsync can't be called from inside a running job. Queue the run with IJobQueue instead.";

    private TaskCompletionSource _wake = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // One worker's slots for the whole process: the loop's runs and direct RunPendingAsync calls share them.
    private readonly SemaphoreSlim _slots = new(Math.Max(1, options.MaxConcurrent));

    private static void EnsureNotInJob()
    {
        if (InsideJob.Value)
        {
            throw new InvalidOperationException(CalledFromJob);
        }
    }

    /// <summary>Completes when a run is queued in this process (the loop then runs it without waiting for its interval).</summary>
    public Task Woken => Volatile.Read(ref _wake).Task;

    /// <summary>Wakes this process's loop (a run was queued, or a slot was freed); other replicas wake through <c>LISTEN/NOTIFY</c> or their interval.</summary>
    public void Wake() => Interlocked.Exchange(ref _wake, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();

    /// <summary>
    /// Queues the runs whose schedule came due, then runs what is queued until none is runnable. Returns the runs
    /// finished. Throws <see cref="InvalidOperationException"/> when called from inside a running job: queue the run
    /// with <see cref="IJobQueue"/> instead.
    /// </summary>
    public async Task<int> RunDueAsync(CancellationToken cancellationToken = default)
    {
        EnsureNotInJob();
        await QueueDueAsync(cancellationToken).ConfigureAwait(false);
        return await RunPendingAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Queues a run for each job whose schedule came due.</summary>
    public async Task QueueDueAsync(CancellationToken cancellationToken = default)
    {
        if (!AcceptsWork)
        {
            return;
        }
        var now = clock.GetUtcNow();
        await using var session = await storage.BeginAsync(cancellationToken).ConfigureAwait(false);
        if (!_ensured)
        {
            foreach (var job in _jobs.Values)
            {
                await session.Platform.EnsureJobAsync(job.Definition.Name, job.Schedule?.Next(now), now, cancellationToken).ConfigureAwait(false);
            }
        }
        // On a restored database only the jobs that run there come due (its jobs are registered all the same).
        var allowed = await AllowedAsync(cancellationToken).ConfigureAwait(false);
        var schedules = allowed || _jobs.Values.Any(j => j.Definition.RunsWhenRestored)
            ? await session.Platform.GetJobSchedulesAsync(cancellationToken).ConfigureAwait(false)
            : new Dictionary<string, DateTimeOffset?>();
        foreach (var job in _jobs.Values.Where(j => j.Schedule is not null && (allowed || j.Definition.RunsWhenRestored)))
        {
            if (schedules.GetValueOrDefault(job.Definition.Name) is { } due && due <= now
                && await session.Platform.TakeScheduledSlotAsync(job.Definition.Name, now, job.Schedule!.Next(now), cancellationToken).ConfigureAwait(false))
            {
                await session.Platform.InsertJobRunAsync(NewRun(job, JobRunTriggers.Schedule, null, now), cancellationToken).ConfigureAwait(false);
            }
        }
        await session.CommitAsync(cancellationToken).ConfigureAwait(false);
        _ensured = true;
    }

    /// <summary>Queues a run by hand (<c>jobs.run</c>), with input already checked, in the operation's transaction.</summary>
    public async Task<JobRunRow> QueueAsync(IStorageSession session, JobRegistration job, ActorRef actor, JsonNode? input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        var run = NewRun(job, JobRunTriggers.Manual, actor, clock.GetUtcNow()) with { Input = input?.DeepClone() };
        await session.Platform.InsertJobRunAsync(run, cancellationToken).ConfigureAwait(false);
        return run;
    }

    /// <summary>
    /// Queues a run from code (trigger <c>code</c>) in the caller's transaction: with <see cref="JobQueueOptions.Key"/>, a
    /// run of the job with that key waiting to start is returned instead. Workers are woken when the transaction commits.
    /// </summary>
    public async Task<(JobRunRow Run, bool Existing)> QueueFromCodeAsync(IStorageSession session, JobRegistration job, JsonNode? input, JobQueueOptions? options,
        CancellationToken cancellationToken, ActorRef? queuedBy = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(job);
        var now = clock.GetUtcNow();
        var run = NewRun(job, JobRunTriggers.Code, queuedBy, now) with
        {
            Input = input?.DeepClone(),
            Key = options?.Key,
            ConcurrencyKey = options?.ConcurrencyKey ?? job.ConcurrencyKey,
            NotBefore = options?.NotBefore is { } notBefore && notBefore > now ? notBefore : now,
        };
        var result = run.Key is null ? (run, false) : await session.Platform.InsertKeyedJobRunAsync(run, cancellationToken).ConfigureAwait(false);
        if (run.Key is null)
        {
            await session.Platform.InsertJobRunAsync(run, cancellationToken).ConfigureAwait(false);
        }
        if (!result.Item2)
        {
            await session.Platform.NotifyAsync(WakeChannels.Jobs, cancellationToken).ConfigureAwait(false);
        }
        return result;
    }

    /// <summary>
    /// Queues a run of a job for work a request or operation left behind (trigger <c>code</c>: the queued account emails), in the caller's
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
        if (await session.Platform.InsertJobRunUnlessQueuedAsync(NewRun(job, JobRunTriggers.Code, null, clock.GetUtcNow()), cancellationToken).ConfigureAwait(false))
        {
            await session.Platform.NotifyAsync(WakeChannels.Jobs, cancellationToken).ConfigureAwait(false);
        }
        return true;
    }

    private JobRunRow NewRun(JobRegistration job, string trigger, ActorRef? actor, DateTimeOffset now) =>
        new(Guid.CreateVersion7(now), job.Definition.Name, job.ConcurrencyKey, trigger, JobRunStates.Queued, actor, 0, now, null, null, null, null, null, null, now);

    /// <summary>
    /// One turn of the worker loop: starts the next runnable run if a slot is free (at most
    /// <see cref="JobOptions.MaxConcurrent"/> runs are in progress in this process, across every caller), and returns
    /// its task. Null when nothing is runnable, every slot is taken, or this host doesn't take work now.
    /// </summary>
    public Task<Task?> StartNextAsync(CancellationToken cancellationToken = default) => StartNextAsync(false, cancellationToken);

    private async Task<Task?> StartNextAsync(bool waitForSlot, CancellationToken cancellationToken)
    {
        if (!AcceptsWork)
        {
            return null;
        }
        var jobs = await AllowedAsync(cancellationToken).ConfigureAwait(false) ? null : WhenRestored();
        if (jobs is { Count: 0 })
        {
            return null;
        }
        if (waitForSlot)
        {
            await _slots.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        else if (!_slots.Wait(0))
        {
            return null;
        }
        JobRunRow? run;
        try
        {
            // Asked again after waiting: this host may no longer take work now.
            jobs = await AllowedAsync(cancellationToken).ConfigureAwait(false) ? null : WhenRestored();
            if (!AcceptsWork || jobs is { Count: 0 })
            {
                _slots.Release();
                return null;
            }
            run = await ClaimAsync(jobs, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            _slots.Release();
            throw;
        }
        if (run is null)
        {
            _slots.Release();
            return null;
        }
        return RunInSlotAsync(run, cancellationToken);
    }

    /// <summary>The names of the jobs that run on a restored database.</summary>
    private IReadOnlyCollection<string> WhenRestored() =>
        [.. _jobs.Values.Where(j => j.Definition.RunsWhenRestored).Select(j => j.Definition.Name)];

    private async Task<JobRunRow?> ClaimAsync(IReadOnlyCollection<string>? jobs, CancellationToken cancellationToken)
    {
        await using var session = await storage.BeginAsync(cancellationToken).ConfigureAwait(false);
        var run = await session.Platform.ClaimJobRunAsync(clock, options.Lease, cancellationToken, jobs).ConfigureAwait(false);
        await session.CommitAsync(cancellationToken).ConfigureAwait(false);
        return run;
    }

    private async Task<bool> HasRunnableAsync(CancellationToken cancellationToken)
    {
        await using var session = await storage.BeginReadAsync(cancellationToken).ConfigureAwait(false);
        var jobs = await AllowedAsync(cancellationToken).ConfigureAwait(false) ? null : WhenRestored();
        return await session.Platform.HasRunnableJobRunAsync(clock, cancellationToken, jobs).ConfigureAwait(false);
    }

    private async Task RunInSlotAsync(JobRunRow run, CancellationToken cancellationToken)
    {
        try
        {
            await ExecuteAsync(run, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _slots.Release();
            Wake();
        }
    }

    /// <summary>
    /// Runs queued runs until none is runnable, at most <see cref="JobOptions.MaxConcurrent"/> at once in the process.
    /// Returns how many finished (succeeded, failed or requeued for a retry), and returns without waiting for a slot
    /// when nothing is runnable. Throws <see cref="InvalidOperationException"/> when called from inside a running job:
    /// queue the run with <see cref="IJobQueue"/> instead.
    /// </summary>
    public async Task<int> RunPendingAsync(CancellationToken cancellationToken = default)
    {
        EnsureNotInJob();
        var finished = 0;
        if (!await AllowedAsync(cancellationToken).ConfigureAwait(false) && WhenRestored().Count == 0)
        {
            // A restored database runs no job (queued runs wait; adopting fails them) unless it runs when restored.
            return 0;
        }
        var running = new List<Task>();
        while (!cancellationToken.IsCancellationRequested)
        {
            var started = await StartNextAsync(false, cancellationToken).ConfigureAwait(false);
            if (started is not null)
            {
                running.Add(started);
                continue;
            }
            if (running.Count > 0)
            {
                // Wait for a run of ours to finish: it frees a slot and may free a concurrency key.
                var done = await Task.WhenAny(running).ConfigureAwait(false);
                running.Remove(done);
                await done.ConfigureAwait(false);
                finished++;
                continue;
            }
            // No slot was free (or this host doesn't take work now). Wait for one only when something is runnable:
            // beside a loop holding every slot with nothing queued, RunPendingAsync still returns.
            if (!AcceptsWork || (!await AllowedAsync(cancellationToken).ConfigureAwait(false) && WhenRestored().Count == 0)
                || !await HasRunnableAsync(cancellationToken).ConfigureAwait(false))
            {
                return finished;
            }
            started = await StartNextAsync(true, cancellationToken).ConfigureAwait(false);
            if (started is null)
            {
                return finished;
            }
            running.Add(started);
        }
        await Task.WhenAll(running).ConfigureAwait(false);
        return finished + running.Count;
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
        // The job has ended: no new beat begins, and one under way may find the outcome written. It isn't cancelled until then,
        // since it keeps the run's place before a claim that waits behind it (SQLite's one writer).
        var ended = false;
        // A heartbeat that fails (the database is briefly unreachable) is logged and tried again on the next beat; it
        // never faults the run. Losing the lease is explicit: the row no longer matches this attempt (the lease ran out
        // and another worker took the run over), so the job is cancelled and the other worker records the outcome.
        async Task Heartbeat(CancellationToken ct)
        {
            if (lost || ended)
            {
                return;
            }
            try
            {
                await using var session = await storage.BeginAsync(ct).ConfigureAwait(false);
                var held = await session.Platform.HeartbeatJobRunAsync(run.Id, run.Attempts, clock, options.Lease, ct).ConfigureAwait(false);
                await session.CommitAsync(ct).ConfigureAwait(false);
                if (!held && !ended)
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
        var succeeded = false;
        JobContext? context = null;
        string outcome;
        try
        {
            await using var scope = services.CreateAsyncScope();
            context = new JobContext(run, clock, storage, Heartbeat, scope.ServiceProvider) { RunCancellation = timeout.Token };
            // A job always runs on the thread pool: one that blocks synchronously before its first await must not keep the
            // scheduler from starting other runs beside it. InsideJob marks the job's flow for RunPendingAsync/RunDueAsync.
            var result = await Task.Run(() =>
            {
                InsideJob.Value = true;
                return job.Invoke(scope.ServiceProvider, context, timeout.Token);
            }, CancellationToken.None).ConfigureAwait(false);
            ended = true;
            if (!await FinishAsync(run, JobRunStates.Succeeded, result, null, null, cancellationToken).ConfigureAwait(false))
            {
                if (!lost)
                {
                    LogLeaseLost(logger, run.Job, run.Id, run.Attempts);
                }
                return;
            }
            succeeded = true;
            outcome = "succeeded";
        }
        catch (Exception ex) when (succeeded)
        {
            // What the job used failed to clean up after it: the run is recorded, and stays a success.
            LogCleanupFailed(logger, ex, run.Job, run.Id);
            outcome = "succeeded";
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            ended = true;
            if (lost)
            {
                // Another worker took the run over (this one's lease ran out): it records the outcome.
                return;
            }
            var message = !timeout.IsCancellationRequested ? StoredText.Of(ex.Message)
                : $"The run took longer than the job's timeout ({job.Definition.Timeout})."
                    + (context?.WaitingFor is { } held ? $" It was still waiting for another operation: {held}" : "");
            var retry = run.Attempts < job.Definition.MaxAttempts;
            LogJobFailed(logger, ex, run.Job, run.Id, run.Attempts, retry);
            if (!await FinishAsync(run, retry ? JobRunStates.Queued : JobRunStates.Failed, null, message,
                retry ? clock.GetUtcNow() + TimeSpan.FromSeconds(30 * Math.Pow(2, run.Attempts - 1)) : null, cancellationToken).ConfigureAwait(false))
            {
                LogLeaseLost(logger, run.Job, run.Id, run.Attempts);
                return;
            }
            outcome = retry ? "retrying" : "failed";
            activity?.SetStatus(ActivityStatusCode.Error, message);
        }
        finally
        {
            await beating.CancelAsync().ConfigureAwait(false);
            await beater.ConfigureAwait(false);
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

    /// <summary>Records a run's outcome; false when the run isn't this attempt's any more (another worker took it over, and records its own).</summary>
    private async Task<bool> FinishAsync(JobRunRow run, string state, JsonNode? result, string? error, DateTimeOffset? notBefore, CancellationToken cancellationToken)
    {
        await using var session = await storage.BeginAsync(cancellationToken).ConfigureAwait(false);
        var recorded = await session.Platform.FinishJobRunAsync(run.Id, run.Attempts, state, result, error, clock.GetUtcNow(), notBefore, cancellationToken).ConfigureAwait(false);
        await session.CommitAsync(cancellationToken).ConfigureAwait(false);
        return recorded;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {Job} run {Run}: a heartbeat failed; the run continues and beats again")]
    private static partial void LogHeartbeatFailed(ILogger logger, Exception exception, string job, Guid run);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {Job} run {Run} succeeded, but cleaning up after it failed")]
    private static partial void LogCleanupFailed(ILogger logger, Exception exception, string job, Guid run);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {Job} run {Run} lost its lease on attempt {Attempt}; another worker took it over")]
    private static partial void LogLeaseLost(ILogger logger, string job, Guid run, int attempt);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {Job} run {Run} failed on attempt {Attempt} (retrying: {Retry})")]
    private static partial void LogJobFailed(ILogger logger, Exception exception, string job, Guid run, int attempt, bool retry);
}
