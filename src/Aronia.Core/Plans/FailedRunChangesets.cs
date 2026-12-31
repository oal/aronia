using System.Text.Json.Nodes;
using Aronia.Operations;
using Aronia.Operations.Changesets;
using Aronia.Storage;

namespace Aronia.Plans;

/// <summary>
/// A changeset made by a failed or cancelled <c>plans.apply</c> run, which a corrected plan may replace: when the plan
/// creates an entry that exists only in it, the changeset is abandoned first and the plan applies afresh in its own.
/// Only the actor's own, untouched, empty-of-others' plan output is replaced:
/// <list type="bullet">
/// <item>a failed or cancelled <c>plans.apply</c> run of the same actor made it (<c>createdChangeset</c>);</item>
/// <item>it is open and at version 1;</item>
/// <item>its only author is that actor;</item>
/// <item>it has no live lease and no saved version;</item>
/// <item>no queued or running run names it;</item>
/// <item>no draft's <c>UpdatedAt</c> or change's <c>CreatedAt</c> is later than that run's <c>FinishedAt</c>.</item>
/// </list>
/// Replacing rather than reusing it keeps the result the same as a plan under the limit: a key or field dropped in
/// the correction would otherwise stay in the changeset and be published.
/// </summary>
internal static class FailedRunChangesets
{
    /// <summary>A locked changeset to replace, with the entries in it and those it created.</summary>
    internal sealed record Replacement(ChangesetRow Changeset, IReadOnlyList<Guid> Entries, HashSet<Guid> Created);

    /// <summary>
    /// The changesets holding entries among <paramref name="ids"/> (other than <paramref name="target"/>) that a plan of
    /// this actor may replace, tested without locks.
    /// </summary>
    public static ValueTask<IReadOnlyList<Guid>> FindAsync(OperationContext ctx, IReadOnlyCollection<Guid> ids, Guid? target, CancellationToken ct) =>
        FindAsync(ctx.Session, ctx.Actor, ctx.Now, ids, target, ct);

    /// <summary>
    /// <see cref="FindAsync(OperationContext, IReadOnlyCollection{Guid}, Guid?, CancellationToken)"/> in a session of its
    /// own (a read before a run takes its write turn): it reads nothing but what it tests, and takes no locks.
    /// </summary>
    public static async ValueTask<IReadOnlyList<Guid>> FindAsync(IStorageSession session, Actor actor, DateTimeOffset now,
        IReadOnlyCollection<Guid> ids, Guid? target, CancellationToken ct)
    {
        if (ids.Count == 0)
        {
            return [];
        }
        var heads = await session.Content.GetEntryHeadsAsync(ids, ct).ConfigureAwait(false);
        return await FindInHeadsAsync(session, actor, now, heads.Values, target, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The changesets named by these entry heads' <c>CreatedIn</c> (other than <paramref name="target"/>) that a plan
    /// of this actor may replace, tested without locks and without reading the entries again.
    /// </summary>
    public static ValueTask<IReadOnlyList<Guid>> FindInHeadsAsync(OperationContext ctx, IEnumerable<EntryHead> heads, Guid? target, CancellationToken ct) =>
        FindInHeadsAsync(ctx.Session, ctx.Actor, ctx.Now, heads, target, ct);

    private static async ValueTask<IReadOnlyList<Guid>> FindInHeadsAsync(IStorageSession session, Actor actor, DateTimeOffset now,
        IEnumerable<EntryHead> heads, Guid? target, CancellationToken ct)
    {
        var candidates = heads
            .Where(h => h.CreatedIn is { } createdIn && createdIn != target)
            .Select(h => h.CreatedIn!.Value)
            .Distinct()
            .Order()
            .ToList();
        var found = new List<Guid>();
        foreach (var id in candidates)
        {
            if (await session.Content.GetChangesetAsync(id, ct).ConfigureAwait(false) is { } changeset
                && await IsReplaceableAsync(session, actor, now, changeset, ct).ConfigureAwait(false))
            {
                found.Add(id);
            }
        }
        return found;
    }

    /// <summary>
    /// Tests a changeset the caller has locked exclusively and, when it is replaceable, gathers what abandoning it
    /// removes. Returns null when it isn't replaceable any more. The caller locks all of its entries with its own in one
    /// call before its first write.
    /// </summary>
    public static async ValueTask<Replacement?> ReplacementAsync(OperationContext ctx, ChangesetRow lockedChangeset, CancellationToken ct)
    {
        if (!await IsReplaceableAsync(ctx.Session, ctx.Actor, ctx.Now, lockedChangeset, ct).ConfigureAwait(false))
        {
            return null;
        }
        var gathered = await ChangesetAbandoning.GatherAsync(ctx, lockedChangeset, ct).ConfigureAwait(false);
        return new Replacement(lockedChangeset, gathered.Entries, gathered.Created);
    }

    /// <summary>
    /// Locks the candidate changesets exclusively, in id order, and tests them again under the lock. The entries of the
    /// returned replacements are not locked here: the caller locks every one of them with its own in one call before its
    /// first write.
    /// </summary>
    public static async ValueTask<IReadOnlyList<Replacement>> LockAsync(OperationContext ctx, IReadOnlyCollection<Guid> candidates, CancellationToken ct)
    {
        var replacements = new List<Replacement>();
        foreach (var id in candidates.Distinct().Order())
        {
            if (await ctx.Content.LockChangesetAsync(id, exclusive: true, ct).ConfigureAwait(false) is { } changeset
                && await ReplacementAsync(ctx, changeset, ct).ConfigureAwait(false) is { } replacement)
            {
                replacements.Add(replacement);
            }
        }
        return replacements;
    }

    /// <summary>
    /// Abandons a replacement the caller has locked, with all of its entries already locked. Observes its content hash,
    /// so a dry run's confirm token goes stale if the changeset changes.
    /// </summary>
    public static async ValueTask RemoveAsync(OperationContext ctx, Replacement replacement, CancellationToken ct)
    {
        var hash = await ChangesetRules.ContentHashAsync(ctx, replacement.Changeset.Id, ct).ConfigureAwait(false);
        ctx.Observe($"changeset-content:{replacement.Changeset.Id}", hash);
        var gathered = new ChangesetAbandoning.Gathered(replacement.Changeset, replacement.Entries, replacement.Created);
        await ChangesetAbandoning.RequireLimitsAsync(ctx, gathered, ct).ConfigureAwait(false);
        await ChangesetAbandoning.RemoveAsync(ctx, gathered, hash, ct).ConfigureAwait(false);
    }

    /// <summary>Whether this changeset meets every condition of the summary, read now (the caller holds its lock to decide to change it).</summary>
    private static async ValueTask<bool> IsReplaceableAsync(IStorageSession session, Actor actor, DateTimeOffset now, ChangesetRow changeset, CancellationToken ct)
    {
        if (changeset.State != ChangesetStates.Open || changeset.Version != 1)
        {
            return false;
        }
        if (!await ChangesetAccess.SeesAsync(session.Content, actor, changeset.Id, ct).ConfigureAwait(false))
        {
            return false;
        }
        var runs = await session.Operations.FindRunsWithChangesetAsync(changeset.Id, ct).ConfigureAwait(false);
        if (runs.Any(r => r.State is RunStates.Queued or RunStates.Running))
        {
            return false;
        }
        // A failed or cancelled plans.apply run of this actor made it; its end is when the plan's own work stopped.
        var maker = runs.FirstOrDefault(r => r.Operation == PlanRuns.ApplyOperation
            && r.State is RunStates.Failed or RunStates.Cancelled
            && r.Actor.Kind == actor.Kind && r.Actor.Id == actor.Id
            && r.Input["createdChangeset"] is JsonValue value && value.TryGetValue<bool>(out var made) && made);
        if (maker?.FinishedAt is not { } finishedAt)
        {
            return false;
        }
        foreach (var author in await session.Content.GetAuthorsAsync(changeset.Id, ct).ConfigureAwait(false))
        {
            if (author.Kind != actor.Kind || author.Id != actor.Id)
            {
                return false;
            }
        }
        if (await session.Content.AnyLeaseInChangesetAsync(changeset.Id, now, ct).ConfigureAwait(false)
            || await session.Content.AnyVersionOfChangesetAsync(changeset.Id, ct).ConfigureAwait(false))
        {
            return false;
        }
        // Anyone who edited it by hand afterwards (the same actor included) leaves a draft or change newer than the run's end.
        if ((await session.Content.GetChangesetDraftsAsync(changeset.Id, ct).ConfigureAwait(false)).Any(d => d.UpdatedAt > finishedAt)
            || (await session.Content.GetChangesAsync(changeset.Id, ct).ConfigureAwait(false)).Any(c => c.CreatedAt > finishedAt))
        {
            return false;
        }
        return true;
    }
}
