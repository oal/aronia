using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.Jobs;

[Operation("jobs.list", Effect = Effect.Read, Scope = Scopes.Admin, Permissions = [Permissions.JobsRun],
    Summary = "List the declared jobs: each one's schedule, whether it is destructive, when it runs next and its latest run; and whether this host's scheduler runs jobs.")]
[HttpEndpoint("GET", "jobs")]
[OperationExample("Every job", "{}")]
[OperationReasons(RefusedReason.MissingPermission)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ListJobs : IOperation<JobList>;

[Operation("jobs.get", Effect = Effect.Read, Scope = Scopes.Admin, Permissions = [Permissions.JobsRun],
    Summary = "Read a job with its recent runs, newest first.")]
[HttpEndpoint("GET", "jobs/{job}")]
[OperationExample("A job and its runs", """{ "job": "retention.prune" }""")]
[OperationReasons(NotFoundReason.Job)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record GetJob : IOperation<JobDetail>
{
    public required string Job { get; init; }

    /// <summary>How many runs to return (default 20, at most 100).</summary>
    [System.ComponentModel.DataAnnotations.Range(1, 100)]
    public int? Limit { get; init; }
}

[Operation("jobs.run", Effect = Effect.Write, Scope = Scopes.Admin, Permissions = [Permissions.JobsRun],
    Summary = "Queue a run of a job now; the worker runs it (poll jobs.getRun). A destructive job needs allowDestructive: true, which nothing else implies.")]
[HttpEndpoint("POST", "jobs/{job}/run", SuccessStatus = 202)]
[OperationExample("Run the retention job now", """{ "job": "retention.prune" }""")]
[OperationReasons(NotFoundReason.Job, RefusedReason.DestructiveNotAllowed)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RunJob : IOperation<JobRunView>
{
    public required string Job { get; init; }

    /// <summary>Required for a destructive job (one that removes data, such as blobs.collect).</summary>
    public bool AllowDestructive { get; init; }
}

[Operation("jobs.getRun", Effect = Effect.Read, Scope = Scopes.Admin, Permissions = [Permissions.JobsRun],
    Summary = "Read a job run: its state (queued, running, succeeded, failed), attempts, result or error.")]
[HttpEndpoint("GET", "jobs/runs/{run}")]
[OperationExample("Poll a job run", """{ "run": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90" }""")]
[OperationReasons(NotFoundReason.JobRun)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record GetJobRun : IOperation<JobRunView>
{
    public required Guid Run { get; init; }
}

/// <summary>The declared jobs, and whether this host's scheduler runs them (<see cref="SchedulerOn"/>: the worker role with <c>Aronia:Jobs:Enabled</c>).</summary>
public sealed record JobList(IReadOnlyList<JobView> Items, bool SchedulerOn);

/// <summary>A declared job: its schedule (null: by hand only), timeout in seconds, the next scheduled run and the latest run.</summary>
public sealed record JobView(string Name, string? Schedule, string Description, bool Destructive, int TimeoutSeconds, DateTimeOffset? NextRunAt, JobRunView? LastRun);

public sealed record JobDetail(JobView Job, IReadOnlyList<JobRunView> Runs);

/// <summary>A job run: how it was triggered (<c>schedule</c>, <c>manual</c>, or <c>request</c>: queued by a request for work it left, such as a recovery email), its state, attempts, timestamps, and its result or error.</summary>
public sealed record JobRunView(
    Guid Id,
    string Job,
    string Trigger,
    string State,
    int Attempts,
    ActorRef? Actor,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? FinishedAt,
    JsonNode? Result,
    string? Error)
{
    public static JobRunView From(JobRunRow r) => new(r.Id, r.Job, r.Trigger, r.State, r.Attempts, r.Actor, r.CreatedAt, r.StartedAt, r.FinishedAt, r.Result, r.Error);
}

internal static class JobViews
{
    public static JobView View(JobRegistration job, IReadOnlyDictionary<string, DateTimeOffset?> schedules, JobRunRow? last) => new(
        job.Definition.Name, job.Definition.Schedule, job.Definition.Description, job.Definition.Destructive, (int)job.Definition.Timeout.TotalSeconds,
        schedules.GetValueOrDefault(job.Definition.Name), last is null ? null : JobRunView.From(last));

    public static JobRegistration Find(JobScheduler scheduler, string name) => scheduler.Find(name)
        ?? throw Fail.NotFound(NotFoundReason.Job, $"There is no job '{name}'.", $"The jobs are: {string.Join(", ", scheduler.Jobs.Select(j => j.Definition.Name).Order(StringComparer.Ordinal))}.");
}

internal sealed class ListJobsHandler(JobScheduler scheduler, HostInfo? host = null) : IOperationHandler<ListJobs, JobList>
{
    public async ValueTask<JobList> Handle(ListJobs op, OperationContext ctx, CancellationToken ct)
    {
        var schedules = await ctx.Platform.GetJobSchedulesAsync(ct).ConfigureAwait(false);
        var latest = await ctx.Platform.GetLatestJobRunsAsync(ct).ConfigureAwait(false);
        return new JobList([.. scheduler.Jobs.OrderBy(j => j.Definition.Name, StringComparer.Ordinal).Select(j => JobViews.View(j, schedules, latest.GetValueOrDefault(j.Definition.Name)))],
            scheduler.Options.Enabled && (host?.Roles ?? ["worker"]).Contains("worker", StringComparer.Ordinal));
    }
}

internal sealed class GetJobHandler(JobScheduler scheduler) : IOperationHandler<GetJob, JobDetail>
{
    public async ValueTask<JobDetail> Handle(GetJob op, OperationContext ctx, CancellationToken ct)
    {
        var job = JobViews.Find(scheduler, op.Job);
        var runs = await ctx.Platform.ListJobRunsAsync(op.Job, Math.Clamp(op.Limit ?? 20, 1, 100), ct).ConfigureAwait(false);
        var schedules = await ctx.Platform.GetJobSchedulesAsync(ct).ConfigureAwait(false);
        return new JobDetail(JobViews.View(job, schedules, runs.FirstOrDefault()), [.. runs.Select(JobRunView.From)]);
    }
}

internal sealed class RunJobHandler(JobScheduler scheduler) : IOperationHandler<RunJob, JobRunView>
{
    public async ValueTask<JobRunView> Handle(RunJob op, OperationContext ctx, CancellationToken ct)
    {
        var job = JobViews.Find(scheduler, op.Job);
        if (job.Definition.Destructive && !op.AllowDestructive)
        {
            throw Fail.Refused(RefusedReason.DestructiveNotAllowed, $"'{job.Definition.Name}' removes data, so running it by hand needs allowDestructive: true.",
                "Pass allowDestructive: true (aronia jobs run --allow-destructive) if you mean it.");
        }
        var run = await scheduler.QueueAsync(ctx.Session, job, ctx.Actor.ToRef(), ct).ConfigureAwait(false);
        ctx.OnCommitted(() => scheduler.Wake());
        return JobRunView.From(run);
    }
}

internal sealed class GetJobRunHandler : IOperationHandler<GetJobRun, JobRunView>
{
    public async ValueTask<JobRunView> Handle(GetJobRun op, OperationContext ctx, CancellationToken ct) =>
        JobRunView.From(await ctx.Platform.GetJobRunAsync(op.Run, ct).ConfigureAwait(false)
            ?? throw Fail.NotFound(NotFoundReason.JobRun, $"There is no job run {op.Run}.", "List a job's runs with jobs.get."));
}
