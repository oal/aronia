using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Aronia.Operations.Access;
using Aronia.Operations.Changesets;
using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.Operations.Runs;

/// <summary>How far a run is: steps done of the total.</summary>
public sealed record RunProgress(int Done, int Total);

/// <summary>A long-running operation (docs/spec/06-api.md#long-running-operations): its state, progress, and result or problem.</summary>
public sealed record RunView(
    Guid Id,
    string Operation,
    string State,
    RunProgress Progress,
    JsonNode? Result,
    JsonObject? Problem,
    bool CancelRequested,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? FinishedAt)
{
    private static readonly HashSet<Guid> None = [];

    internal static RunView From(Actor actor, RunRow r, IReadOnlySet<Guid>? unseen = null)
    {
        var hidden = unseen ?? None;
        var ownUnseen = ChangesetAccess.RunChangeset(r) is { } own && hidden.Contains(own);
        return new(r.Id, r.Operation, r.State,
            new RunProgress((int?)r.Progress["done"] ?? 0, (int?)r.Progress["total"] ?? 0),
            ChangesetAccess.ShownResult(actor, r.Result, hidden, ownUnseen),
            ChangesetAccess.ShownProblem(actor, r.Problem, hidden, ownUnseen),
            r.CancelRequested, r.CreatedAt, r.UpdatedAt, r.FinishedAt);
    }
}

public sealed record RunList(IReadOnlyList<RunView> Items, string? Next);

/// <summary>A result that may be a run instead (202 Accepted, with the run's location).</summary>
public interface IAcceptedAsRun
{
    RunView? Run { get; }
}

[Operation("runs.get", Effect = Effect.Read, Scope = Scopes.ContentRead,
    Summary = "Read a run: its state (queued, running, succeeded, failed, cancelled), progress, and result or problem. Poll it until it finishes.")]
[HttpEndpoint("GET", "runs/{run}")]
[OperationExample("Poll a run", """{ "run": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90" }""")]
[OperationReasons(NotFoundReason.Run)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record GetRun : IOperation<RunView>
{
    public required Guid Run { get; init; }
}

[Operation("runs.list", Effect = Effect.Read, Scope = Scopes.ContentRead,
    Summary = "List your runs, newest first (everyone's with audit.read and all=true).")]
[HttpEndpoint("GET", "runs")]
[OperationExample("Your runs", "{}")]
[OperationReasons(RefusedReason.MissingPermission)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ListRuns : IOperation<RunList>
{
    public bool All { get; init; }

    [System.ComponentModel.DataAnnotations.Range(1, 500)]
    public int? Limit { get; init; }
}

[Operation("runs.cancel", Effect = Effect.Write, Scope = Scopes.ContentRead, Idempotent = true,
    Summary = "Ask a run to stop: it stops after the chunk it is applying, keeping what it wrote (a plan's changeset stays unpublished). Applying the plan again resumes it.")]
[HttpEndpoint("POST", "runs/{run}/cancel")]
[OperationExample("Cancel a run", """{ "run": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90" }""")]
[OperationReasons(NotFoundReason.Run, ConflictReason.RunFinished)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CancelRun : IOperation<RunView>
{
    public required Guid Run { get; init; }
}

internal static class Runs
{
    private static readonly HashSet<Guid> NoUnseen = [];

    /// <summary>
    /// Refuses a run of an operation marked NoAgents to an agent or the assistant, as the executor does for the operation
    /// itself. A run of an operation the catalog no longer knows is refused to them too: removing a module doesn't expose
    /// its stored results.
    /// </summary>
    public static Problem? AgentRefusal(Actor actor, RunRow row, OperationCatalog catalog)
    {
        if (catalog.Find(row.Operation) is { } operation)
        {
            return OperationExecutor.AgentRefusal(actor, operation);
        }
        return actor.Agent || actor.IsAssistant
            ? Fail.Refused(RefusedReason.AgentNotAllowed,
                $"Only people and the site's own code can reach a run of '{row.Operation}', which the catalog no longer has: an agent or the assistant can't.",
                "Ask a person who administers the host to read or cancel it.").Problem
            : null;
    }

    private static void EnsureAgentAllowed(OperationContext ctx, RunRow row, OperationCatalog catalog)
    {
        if (AgentRefusal(ctx.Actor, row, catalog) is { } refused)
        {
            throw new ProblemException(refused);
        }
    }

    /// <summary>The view of a stored run for this actor, reading no changesets beyond the ones it names.</summary>
    public static async ValueTask<RunView> ViewAsync(OperationContext ctx, RunRow row, OperationCatalog catalog, CancellationToken ct)
    {
        EnsureAgentAllowed(ctx, row, catalog);
        if (ctx.Actor.ReadableSites is null)
        {
            return RunView.From(ctx.Actor, row, NoUnseen);
        }
        return (await ViewsAsync(ctx, [row], catalog, ct).ConfigureAwait(false))[0];
    }

    /// <summary>
    /// The views of stored runs for this actor: one read for all rows of a list, none for an actor who reads every site. The
    /// changeset of their own run that is deleted since (<see cref="Plans.PlanRuns"/>) hides nothing from them; whoever reads the
    /// run with <c>audit.read</c> can't be told whose sites it was about, so for them it stays one they don't see.
    /// </summary>
    public static async ValueTask<IReadOnlyList<RunView>> ViewsAsync(OperationContext ctx, IReadOnlyList<RunRow> rows, OperationCatalog catalog, CancellationToken ct)
    {
        foreach (var row in rows)
        {
            EnsureAgentAllowed(ctx, row, catalog);
        }
        if (ctx.Actor.ReadableSites is null)
        {
            return [.. rows.Select(row => RunView.From(ctx.Actor, row, NoUnseen))];
        }
        var ids = rows.SelectMany(ChangesetAccess.StoredChangesets).ToHashSet();
        var unseen = await ChangesetAccess.UnseenAsync(ctx, ids, ct).ConfigureAwait(false);
        var asked = rows.Where(row => IsOwn(ctx, row)).Select(ChangesetAccess.RunChangeset).OfType<Guid>().Where(unseen.Contains).ToHashSet();
        if (asked.Count == 0)
        {
            return [.. rows.Select(row => RunView.From(ctx.Actor, row, unseen))];
        }
        var existing = await ctx.Content.GetChangesetsAsync(asked, ct).ConfigureAwait(false);
        return [.. rows.Select(row => RunView.From(ctx.Actor, row,
            IsOwn(ctx, row) && ChangesetAccess.RunChangeset(row) is { } own && asked.Contains(own) && !existing.ContainsKey(own)
                ? unseen.Where(id => id != own).ToHashSet()
                : unseen))];
    }

    /// <summary>A run to read: the actor's own, or anyone's with <c>audit.read</c>; one of a NoAgents operation is refused to an agent or the assistant.</summary>
    public static async ValueTask<RunRow> ReadAsync(OperationContext ctx, Guid id, OperationCatalog catalog, CancellationToken ct)
    {
        if (await ctx.Session.Operations.GetRunAsync(id, ct).ConfigureAwait(false) is { } row && (IsOwn(ctx, row) || ctx.Actor.HasPermission(Permissions.AuditRead)))
        {
            EnsureAgentAllowed(ctx, row, catalog);
            return row;
        }
        throw NotFound(id);
    }

    /// <summary>The actor's own run, locked to be changed: <c>audit.read</c> only reads, and a NoAgents operation's run is refused to an agent or the assistant.</summary>
    public static async ValueTask<RunRow> LockOwnAsync(OperationContext ctx, Guid id, OperationCatalog catalog, CancellationToken ct)
    {
        if (await ctx.Session.Operations.LockRunAsync(id, ct).ConfigureAwait(false) is { } row && IsOwn(ctx, row))
        {
            EnsureAgentAllowed(ctx, row, catalog);
            return row;
        }
        throw NotFound(id);
    }

    private static bool IsOwn(OperationContext ctx, RunRow row) => row.Actor.Id == ctx.Actor.Id;

    private static ProblemException NotFound(Guid id) =>
        Fail.NotFound(NotFoundReason.Run, $"There is no run '{id}' of yours.", "Use the run id the long-running operation returned (runs.list).");
}

internal sealed class GetRunHandler(OperationCatalog catalog) : IOperationHandler<GetRun, RunView>
{
    public async ValueTask<RunView> Handle(GetRun op, OperationContext ctx, CancellationToken ct) =>
        await Runs.ViewAsync(ctx, await Runs.ReadAsync(ctx, op.Run, catalog, ct).ConfigureAwait(false), catalog, ct).ConfigureAwait(false);
}

internal sealed class ListRunsHandler(OperationCatalog catalog) : IOperationHandler<ListRuns, RunList>
{
    public async ValueTask<RunList> Handle(ListRuns op, OperationContext ctx, CancellationToken ct)
    {
        if (op.All && !ctx.Actor.HasPermission(Permissions.AuditRead))
        {
            throw Fail.Refused(RefusedReason.MissingPermission, "Listing everyone's runs needs the permission 'audit.read'.", "List your own (leave out all).");
        }
        // A run of a NoAgents operation, or of one the catalog no longer knows, is not a stored result an agent or the
        // assistant may read: the query keeps only what they may see, before the limit, so their older runs still fill
        // their page.
        var allowed = ctx.Actor.Agent || ctx.Actor.IsAssistant
            ? catalog.Operations.Where(o => !o.Metadata.NoAgents).Select(o => o.Name).ToList()
            : null;
        var rows = await ctx.Session.Operations.ListRunsAsync(op.All ? null : ctx.Actor.Id, Math.Clamp(op.Limit ?? 50, 1, 500), allowed, ct).ConfigureAwait(false);
        return new RunList(await Runs.ViewsAsync(ctx, rows, catalog, ct).ConfigureAwait(false), null);
    }
}

internal sealed class CancelRunHandler(OperationCatalog catalog) : IOperationHandler<CancelRun, RunView>
{
    public async ValueTask<RunView> Handle(CancelRun op, OperationContext ctx, CancellationToken ct)
    {
        var row = await Runs.LockOwnAsync(ctx, op.Run, catalog, ct).ConfigureAwait(false);
        if (RunStates.IsFinished(row.State))
        {
            if (row.State == RunStates.Cancelled)
            {
                return await Runs.ViewAsync(ctx, row, catalog, ct).ConfigureAwait(false);
            }
            throw Fail.Conflict(ConflictReason.RunFinished, $"The run has {row.State}, so it can't be cancelled.", "Read its result with runs.get.");
        }
        row = row.State == RunStates.Queued
            ? row with { State = RunStates.Cancelled, CancelRequested = true, UpdatedAt = ctx.Now, FinishedAt = ctx.Now }
            : row with { CancelRequested = true, UpdatedAt = ctx.Now };
        await ctx.Session.Operations.UpdateRunAsync(row, ct).ConfigureAwait(false);
        return await Runs.ViewAsync(ctx, row, catalog, ct).ConfigureAwait(false);
    }
}
