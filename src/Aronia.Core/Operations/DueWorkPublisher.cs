using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Aronia.Content;
using Aronia.Events;
using Aronia.Json;
using Aronia.Operations.Changesets;
using Aronia.Operations.Entries;
using Aronia.Problems;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Operations;

/// <summary>
/// Due work at a time: scheduled changesets and entry end times in one time line. After downtime each moment is
/// processed in order as it would have been then. Everything ending at or before a moment comes down in one
/// <see cref="Entries.Publisher"/> plan judged on the state after all of it is down; a changeset due at that moment is
/// published in the same transaction, validated on the state after both. A refusal leaves out what is refused and what
/// still-live content needs, records the problem only for what is still refused at the end of the run, and never holds
/// up another entry, language or changeset.
/// </summary>
public sealed partial class DueWorkPublisher(
    IStorage storage,
    IOperationPolicy policy,
    IChangesetPolicy changesetPolicy,
    SchemaRegistry registry,
    OperationCatalog catalog,
    TimeProvider clock,
    ILogger<DueWorkPublisher> logger,
    Access.AccessOptions access,
    IApprovalPolicy approvals,
    IServiceProvider services,
    HostInfo? host = null)
{
    /// <summary>Attempts that fail for a reason that isn't the changeset's before it fails.</summary>
    public const int MaxAttempts = 5;

    /// <summary>The wait before the next attempt after <paramref name="attempts"/> failed ones: 30 s, doubling, at most an hour.</summary>
    public static TimeSpan Backoff(int attempts) => TimeSpan.FromSeconds(Math.Min(3600, 30 * Math.Pow(2, Math.Max(0, attempts - 1))));

    /// <summary>The most entries one takedown plan and transaction takes, so thousands ending at midnight don't lock all at once.</summary>
    public const int MaxEntriesPerTransaction = 500;

    /// <summary>Passes over a moment's takedown batches, so entries that need each other across a batch boundary can still come down.</summary>
    private const int MaxTakedownPasses = 8;

    private readonly record struct PartKey(Guid Entry, string Locale);

    /// <summary>Test seam: lowers <see cref="SelectTakedownsAsync"/>'s call budget to exercise exhaustion.</summary>
    internal int? SelectionCallLimit { get; set; }

    private sealed record TakeDownResult(int Entries, Dictionary<PartKey, Problem> Refused, bool Busy, Problem? GuardProblem = null);
    private sealed record TakeDownAttempt(TakeDownResult? Result, bool Busy, bool Unexpected, IReadOnlyList<PartUntilRow> Rows);
    private sealed record MomentResult(int Handled, Dictionary<PartKey, Problem> Refused, bool Busy, bool Changed);
    private sealed record ScheduledOutcome(int Handled, bool Busy, bool Changed);

    /// <summary>Runs every due changeset and takedown at or before now. Returns how many entries it took down or recorded a failed try for, and how many changesets it published, failed or put back to retry.</summary>
    public async Task<int> RunDueAsync(CancellationToken cancellationToken = default)
    {
        if (host?.SiteOnly == true || !registry.IsApplied)
        {
            return 0;
        }
        var now = clock.GetUtcNow();
        await using (var probe = await storage.BeginReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!await probe.Content.HasDueChangesetAsync(now, cancellationToken).ConfigureAwait(false)
                && !await probe.Content.HasDuePublishUntilAsync(now, cancellationToken).ConfigureAwait(false))
            {
                return 0;
            }
        }

        var handled = 0;
        var attempted = new HashSet<PartKey>();
        var refused = new Dictionary<PartKey, Problem>();
        var refusedEpoch = new Dictionary<PartKey, int>();
        var epoch = 0;
        while (!cancellationToken.IsCancellationRequested && registry.AcceptsWork)
        {
            var next = await NextMomentAsync(now, attempted, cancellationToken).ConfigureAwait(false);
            if (next is not { } moment)
            {
                break;
            }
            var result = await ProcessMomentAsync(moment, attempted, cancellationToken).ConfigureAwait(false);
            handled += result.Handled;
            if (result.Busy)
            {
                return handled;
            }
            var refusedAtEpoch = epoch;
            if (result.Changed)
            {
                epoch++;
            }
            foreach (var (key, problem) in result.Refused)
            {
                attempted.Add(key);
                refused[key] = problem;
                refusedEpoch[key] = refusedAtEpoch;
            }
        }

        // Retry what might have become possible after later moments, then record the failures that still stand.
        if (!cancellationToken.IsCancellationRequested && registry.AcceptsWork)
        {
            var skip = refusedEpoch.Where(p => p.Value == epoch).Select(p => p.Key).ToHashSet();
            var finalRefused = new Dictionary<PartKey, Problem>();
            if (skip.Count > 0)
            {
                foreach (var (key, problem) in refused.Where(p => skip.Contains(p.Key)))
                {
                    finalRefused[key] = problem;
                }
            }
            var retried = await TakeDownBatchesAsync(now, now, skip, cancellationToken).ConfigureAwait(false);
            handled += retried.Entries;
            if (retried.Busy)
            {
                return handled;
            }
            foreach (var key in refused.Keys.Where(k => !skip.Contains(k)).ToList())
            {
                refused.Remove(key);
            }
            foreach (var (key, problem) in retried.Refused)
            {
                finalRefused[key] = problem;
            }
            foreach (var (key, problem) in finalRefused)
            {
                refused[key] = problem;
            }
            if (finalRefused.Count > 0)
            {
                var failedEntries = await RecordFailuresAsync(finalRefused, cancellationToken).ConfigureAwait(false);
                handled += failedEntries;
            }
        }
        return handled;
    }

    /// <summary>The earliest due moment among pending parts and changesets, or null when none is due.</summary>
    private async Task<DateTimeOffset?> NextMomentAsync(DateTimeOffset now, HashSet<PartKey> attempted, CancellationToken ct)
    {
        DateTimeOffset? earliest = null;
        await using var session = await storage.BeginReadAsync(ct).ConfigureAwait(false);
        var scheduled = await session.Content.GetScheduledChangesetsAsync(ct).ConfigureAwait(false);
        var endChanges = await EndTimeChangesAsync(session, scheduled, null, ct).ConfigureAwait(false);
        foreach (var row in await session.Content.GetDuePublishUntilAsync(now, ct).ConfigureAwait(false))
        {
            if (IsHeld(row, endChanges) || attempted.Contains(new PartKey(row.EntryId, row.Locale)) || DueMoment(row) is not { } rowMoment)
            {
                continue;
            }
            earliest = earliest is null || rowMoment < earliest ? rowMoment : earliest;
        }
        foreach (var changeset in scheduled)
        {
            if (changeset.PublishAt is not { } publishAt || publishAt > now || changeset.RetryAt is { } retry && retry > now)
            {
                continue;
            }
            var moment = changeset.RetryAt ?? publishAt;
            earliest = earliest is null || moment < earliest ? moment : earliest;
        }
        return earliest;
    }

    private static DateTimeOffset? DueMoment(PartUntilRow row) =>
        row.PublishUntil is not { } until ? null : row.Failure is not null && row.RetryAt is { } retry ? retry : until;

    /// <summary>Whether a due part is held by a scheduled changeset that changes its end time at or before that time.</summary>
    private static bool IsHeld(PartUntilRow row, IReadOnlyDictionary<PartKey, DateTimeOffset> endChanges) =>
        row.PublishUntil is { } until && endChanges.TryGetValue(new PartKey(row.EntryId, row.Locale), out var at) && at <= until;

    /// <summary>The earliest publish time of a scheduled changeset that sets or clears each part's end time; backoff doesn't change it.</summary>
    private static async ValueTask<Dictionary<PartKey, DateTimeOffset>> EndTimeChangesAsync(IStorageSession session, IReadOnlyList<ChangesetRow> scheduled,
        Guid? ownChangeset, CancellationToken ct)
    {
        var times = scheduled.Where(c => c.Id != ownChangeset && c.State == ChangesetStates.Scheduled && c.PublishAt is not null)
            .ToDictionary(c => c.Id, c => c.PublishAt!.Value);
        if (times.Count == 0) return [];
        var result = new Dictionary<PartKey, DateTimeOffset>();
        foreach (var change in await session.Content.GetChangesAsync([.. times.Keys], ct).ConfigureAwait(false))
        {
            if (change.Kind != ChangeKinds.PublishUntil)
            {
                continue;
            }
            var key = new PartKey(change.EntryId, change.Locale ?? PartRow.Invariant);
            if (!result.TryGetValue(key, out var earlier) || times[change.ChangesetId] < earlier)
            {
                result[key] = times[change.ChangesetId];
            }
        }
        return result;
    }

    /// <summary>Processes one moment: each due changeset tries to join the takedowns not yet done, then what remains comes down, then remaining changesets.</summary>
    private async Task<MomentResult> ProcessMomentAsync(DateTimeOffset moment, HashSet<PartKey> attempted, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        List<ChangesetRow> dueChangesets;
        IReadOnlyList<ChangesetRow> scheduled;
        await using (var read = await storage.BeginReadAsync(ct).ConfigureAwait(false))
        {
            scheduled = await read.Content.GetScheduledChangesetsAsync(ct).ConfigureAwait(false);
            dueChangesets = [.. scheduled.Where(c => c.PublishAt is { } at && at <= now && (c.RetryAt is null || c.RetryAt <= now)
                && (c.RetryAt ?? at) == moment).OrderBy(c => c.PublishAt).ThenBy(c => c.Id)];
        }
        var residual = new List<Guid>();
        var handled = 0;
        var changed = false;
        var allRefused = new Dictionary<PartKey, Problem>();
        foreach (var cs in dueChangesets)
        {
            IReadOnlyList<PartUntilRow> due;
            await using (var read = await storage.BeginReadAsync(ct).ConfigureAwait(false))
            {
                // A part refused at an earlier moment in this run is still due and may join this changeset: nothing is
                // recorded until the run ends, and the changeset may be what makes the joint plan right.
                due = await DuePartsAsync(read, moment, now, [], ct, cs.Id, scheduled).ConfigureAwait(false);
            }
            if (due.Count == 0)
            {
                residual.Add(cs.Id);
                continue;
            }
            IReadOnlyCollection<Guid>? related = null;
            if (due.Select(r => r.EntryId).Distinct().Count() > MaxEntriesPerTransaction)
            {
                try
                {
                    related = await SelectRelatedDueEntriesAsync(moment, cs.Id, due, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException && (storage.IsBusy(ex) || storage.IsTransient(ex) || storage.IsUnavailable(ex)))
                {
                    if (storage.IsBusy(ex))
                    {
                        LogBusy(logger, ex.Message);
                    }
                    else
                    {
                        var retryLog = LogParts(ex);
                        LogRetrying(logger, cs.Id, "", retryLog.Code, retryLog.Reason);
                    }
                    return new MomentResult(handled, allRefused, true, changed);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    var csLog = LogParts(ex);
                    LogJointRefused(logger, cs.Id, csLog.Code, csLog.Reason);
                    residual.Add(cs.Id);
                    continue;
                }
                if (related.Count == 0)
                {
                    residual.Add(cs.Id);
                    continue;
                }
            }
            var joint = await TryJointMomentAsync(moment, cs.Id, related, ct).ConfigureAwait(false);
            if (joint.Busy)
            {
                return new MomentResult(handled + joint.Handled, joint.Refused, true, changed || joint.Changed);
            }
            if (joint.Handled > 0)
            {
                return joint;
            }
            residual.Add(cs.Id);
        }

        // Takedowns not joined to any changeset, in one transaction when they fit or in bounded batches.
        var taken = await TakeDownAtAsync(moment, now, attempted, ct).ConfigureAwait(false);
        handled += taken.Entries;
        changed |= taken.Entries > 0;
        if (taken.Busy)
        {
            return new MomentResult(handled, taken.Refused, true, changed);
        }
        foreach (var (key, problem) in taken.Refused)
        {
            allRefused[key] = problem;
        }

        foreach (var csId in residual)
        {
            var scheduledOutcome = await TryScheduledPublishAsync(csId, ct).ConfigureAwait(false);
            handled += scheduledOutcome.Handled;
            changed |= scheduledOutcome.Changed;
            if (scheduledOutcome.Busy)
            {
                return new MomentResult(handled, allRefused, true, changed);
            }
        }

        // What a changeset held until it published or failed is due at this same moment, so the caller's next step takes it.
        return new MomentResult(handled, allRefused, false, changed);
    }

    private async Task<IReadOnlyList<PartUntilRow>> DuePartsAsync(IStorageSession session, DateTimeOffset moment, DateTimeOffset now,
        HashSet<PartKey> attempted, CancellationToken ct, Guid? ownChangeset = null, IReadOnlyList<ChangesetRow>? scheduled = null)
    {
        var rows = await session.Content.GetDuePublishUntilAsync(now, ct).ConfigureAwait(false);
        var due = rows.Where(r => DueMoment(r) is { } at && at <= moment && !attempted.Contains(new PartKey(r.EntryId, r.Locale))).ToList();
        if (due.Count == 0)
        {
            return due;
        }
        scheduled ??= await session.Content.GetScheduledChangesetsAsync(ct).ConfigureAwait(false);
        var endChanges = await EndTimeChangesAsync(session, scheduled, ownChangeset, ct).ConfigureAwait(false);
        return endChanges.Count == 0 ? due : [.. due.Where(r => !IsHeld(r, endChanges))];
    }

    /// <summary>
    /// For a moment over the transaction bound: the due entries the changeset has to do with, its own entries, the addresses
    /// it takes, what it refers to and what refers to it, its parents and children. Keeps the joint plan small.
    /// </summary>
    private async Task<HashSet<Guid>> SelectRelatedDueEntriesAsync(DateTimeOffset moment, Guid changesetId, IReadOnlyList<PartUntilRow> due, CancellationToken ct)
    {
        var dueIds = due.Select(r => r.EntryId).ToHashSet();
        var related = new HashSet<Guid>();
        await using var read = await storage.BeginReadAsync(ct).ConfigureAwait(false);
        var changeset = await read.Content.GetChangesetAsync(changesetId, ct).ConfigureAwait(false);
        var view = registry.View;
        if (changeset is not { State: ChangesetStates.Scheduled } || changeset.PublishAt is not { } publishAt || changeset.RetryAt is { } retry && retry > clock.GetUtcNow()
            || !view.AcceptsWork)
        {
            return related;
        }
        var descriptor = catalog.Get(typeof(PublishChangeset));
        var ctx = new OperationContext(descriptor, Actor.System, dryRun: false, clock, read, registry, changesetPolicy, services, confirmed: false, view);
        var entries = (await read.Content.ListChangesetEntriesAsync(changesetId, null, int.MaxValue, ct).ConfigureAwait(false)).Ids;
        foreach (var id in entries.Where(dueIds.Contains))
        {
            related.Add(id);
        }
        foreach (var id in entries)
        {
            related.Add(id);
        }
        var inputs = await read.Content.GetEntryInputsAsync(entries, ct).ConfigureAwait(false);
        var plans = await ChangesetPublishing.LoadPlansAsync(ctx, changeset, null, lockEntries: false, ct, read: entries.Where(inputs.ContainsKey).ToDictionary(id => id, id => inputs[id])).ConfigureAwait(false);
        var outcomes = Publisher.Prepare(ctx, plans, changeset.Id);
        var state = new FutureState(ctx);
        foreach (var outcome in outcomes)
        {
            state.Apply(outcome.After);
        }
        foreach (var outcome in outcomes)
        {
            if (outcome.After.CurrentParent is { } parent && dueIds.Contains(parent))
            {
                related.Add(parent);
            }
            if (outcome.After.Placement?.ParentId is { } placedParent && dueIds.Contains(placedParent))
            {
                related.Add(placedParent);
            }
            var required = Publishing.RequiredReferences(ctx, outcome.After, state.LiveKeys(outcome.After));
            foreach (var reference in required.Where(r => dueIds.Contains(r.Ref.Target)))
            {
                related.Add(reference.Ref.Target);
            }
        }
        foreach (var referrer in await state.RequiredReferrersAsync(entries, ct).ConfigureAwait(false))
        {
            if (dueIds.Contains(referrer.FromEntryId))
            {
                related.Add(referrer.FromEntryId);
            }
        }
        var placements = await read.Content.GetPlacementsAsync(entries, ct).ConfigureAwait(false);
        foreach (var placement in placements)
        {
            if (placement.ParentId is { } parent && dueIds.Contains(parent))
            {
                related.Add(parent);
            }
            foreach (var ancestor in placement.Ancestors.Where(dueIds.Contains))
            {
                related.Add(ancestor);
            }
        }
        var subtrees = await read.Content.GetSubtreesAsync(entries, ct).ConfigureAwait(false);
        foreach (var id in entries.SelectMany(id => subtrees[id]).Where(dueIds.Contains))
        {
            related.Add(id);
        }
        void NoteRouteConflict(Problem problem)
        {
            if (problem.Extensions?["conflictingEntry"] is JsonValue value && value.TryGetValue<string>(out var text)
                && Guid.TryParse(text, out var holder) && dueIds.Contains(holder))
            {
                related.Add(holder);
            }
        }
        var trialState = new FutureState(ctx);
        var problems = new List<ChangesetProblem>();
        try
        {
            await Publisher.ValidateAsync(ctx, trialState, outcomes, changeset.Id, ct, problems).ConfigureAwait(false);
        }
        catch (ProblemException ex) when (!Fail.IsBusy(ex))
        {
            NoteRouteConflict(ex.Problem);
        }
        foreach (var problem in problems)
        {
            NoteRouteConflict(problem.Problem);
        }
        related.IntersectWith(dueIds);
        return related;
    }

    /// <summary>Joins the due takedowns at a moment and the changeset due at it in one transaction, leaving out takedowns refused by themselves.</summary>
    private async Task<MomentResult> TryJointMomentAsync(DateTimeOffset moment, Guid changesetId,
        IReadOnlyCollection<Guid>? relatedEntries, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        await using var session = await storage.BeginAsync(ct).ConfigureAwait(false);
        try
        {
            await session.Content.AcquirePublishLockAsync(ct).ConfigureAwait(false);
            var changeset = await session.Content.LockChangesetAsync(changesetId, exclusive: true, ct).ConfigureAwait(false);
            if (changeset is not { State: ChangesetStates.Scheduled } || changeset.PublishAt is not { } publishAt || publishAt > now
                || changeset.RetryAt is { } retryBefore && retryBefore > now)
            {
                await session.RollbackAsync(ct).ConfigureAwait(false);
                return new MomentResult(0, [], false, false);
            }
            var scheduled = await session.Content.GetScheduledChangesetsAsync(ct).ConfigureAwait(false);
            var due = await DuePartsAsync(session, moment, now, [], ct, changesetId, scheduled).ConfigureAwait(false);
            if (relatedEntries is not null)
            {
                due = [.. due.Where(r => relatedEntries.Contains(r.EntryId))];
            }
            var takedownEntries = due.Select(r => r.EntryId).Distinct().ToList();
            var changesetEntries = (await session.Content.ListChangesetEntriesAsync(changesetId, null, int.MaxValue, ct).ConfigureAwait(false)).Ids;
            var allIds = takedownEntries.Concat(changesetEntries).Distinct().ToList();
            await session.Content.LockEntriesAsync(allIds, ct).ConfigureAwait(false);

            var view = registry.View;
            if (!view.AcceptsWork)
            {
                await session.RollbackAsync(ct).ConfigureAwait(false);
                return new MomentResult(0, [], false, false);
            }
            var descriptor = catalog.Get(typeof(PublishChangeset));
            var actor = await Access.StoredActors.RecheckAsync(session, access, changeset.ScheduledBy ?? Actor.System, now, ct).ConfigureAwait(false);
            var input = new PublishChangeset { Changeset = changeset.Id };
            var refusal = OperationExecutor.AgentRefusal(actor, descriptor) ?? await policy.AuthorizeAsync(actor, descriptor, input, ct).ConfigureAwait(false);
            if (refusal is not null)
            {
                await session.RollbackAsync(ct).ConfigureAwait(false);
                return new MomentResult(0, [], false, false);
            }
            var ctx = new OperationContext(descriptor, actor, dryRun: false, clock, session, registry, changesetPolicy, services, confirmed: false, view)
            {
                Approvals = approvals, Access = access, Policy = policy, LimitPermissions = OperationContext.LimitPermissionsOf(descriptor, input),
            };
            var inputsAll = await session.Content.GetEntryInputsAsync(allIds, ct).ConfigureAwait(false);
            var changesetInputs = changesetEntries.Where(inputsAll.ContainsKey).ToDictionary(id => id, id => inputsAll[id]);
            var fixedPlans = await ChangesetPublishing.LoadPlansAsync(ctx, changeset, null, lockEntries: false, ct, read: changesetInputs).ConfigureAwait(false);
            var fixedById = fixedPlans.ToDictionary(p => p.Before.Entry.Id);
            // The changeset's own plan decides its own end-time changes; another changeset's hold is already out of due.
            due = [.. due.Where(row => !(fixedById.TryGetValue(row.EntryId, out var plan) && plan.PublishUntilChanges.ContainsKey(row.Locale)))];
            takedownEntries = due.Select(r => r.EntryId).Distinct().ToList();
            var takedownInputs = takedownEntries.Where(inputsAll.ContainsKey).ToDictionary(id => id, id => inputsAll[id]);
            var loaded = takedownInputs.ToDictionary(p => p.Key, p => EntryLoader.Load(ctx, p.Value, null));
            var dueParts = TakedownParts(due, loaded);
            var root = new FutureState(ctx);
            var selection = await SelectTakedownsAsync(ctx, root, loaded, dueParts, fixedById, changeset.Id, publishAt, ct).ConfigureAwait(false);
            if (!selection.Valid)
            {
                await session.RollbackAsync(ct).ConfigureAwait(false);
                return new MomentResult(0, [], false, false);
            }
            var outcomes = selection.Outcomes;
            var state = selection.State;
            var takedownOnly = outcomes.Where(o => !changesetEntries.Contains(o.After.Entry.Id)).Select(o => o.After.Entry.Id).ToHashSet();
            var parties = outcomes.ToDictionary(o => o.After.Entry.Id, o => takedownOnly.Contains(o.After.Entry.Id)
                ? new PublishParty(Actor.System, null, true)
                : new PublishParty(actor, changeset.Id, false));
            var changesetOutcomes = outcomes.Where(o => !takedownOnly.Contains(o.After.Entry.Id)).ToList();
            await Publisher.CheckWideningAsync(ctx, state, changesetOutcomes, ct).ConfigureAwait(false);
            await EntryLimits.RequirePublishAsync(ctx, changesetOutcomes, ct).ConfigureAwait(false);
            var hash = await ChangesetRules.CheckContentHashAsync(ctx, changeset, null, ct).ConfigureAwait(false);
            await ChangesetReviews.EnsureApprovedAsync(ctx, changeset, hash, ct).ConfigureAwait(false);

            // The without-current-changeset state for later scheduled changesets: the end times came due too.
            var baseline = new FutureState(ctx);
            var baselineOutcomes = Publisher.Prepare(ctx, outcomes.Where(o => takedownOnly.Contains(o.After.Entry.Id) &&
                !fixedById.ContainsKey(o.After.Entry.Id)).Select(o => new EntryPlan(o.Before) { Unpublish = o.Plan.Unpublish, Takedown = o.Plan.Takedown }).ToList(), null);
            foreach (var outcome in baselineOutcomes)
            {
                baseline.Apply(outcome.After);
            }
            var endTimesChanged = changesetOutcomes.Any(o => o.Plan.PublishUntilChanges.Any(c => c.Value is not null));
            await ChangesetPublishing.GuardScheduledAsync(ctx, scheduled.Where(s => s.Id != changesetId), state, baseline, ct, endTimesChanged: endTimesChanged).ConfigureAwait(false);

            var drafted = await Publisher.LockSubtreesAsync(ctx, outcomes, ct).ConfigureAwait(false);
            var published = ChangesetRules.Touch(ctx, changeset) with
            {
                State = ChangesetStates.Published,
                PublishedAt = ctx.Now,
                ContentHash = hash,
                Failure = null,
            };
            await ctx.Content.UpdateChangesetAsync(published, ct).ConfigureAwait(false);
            await ctx.Content.RecordClosedSitesAsync(changeset.Id, ct).ConfigureAwait(false);
            var publications = await Publisher.WriteAsync(ctx, outcomes, changeset.Id, drafted, ct, parties: parties).ConfigureAwait(false);
            await ctx.Content.LockDraftRoutesAsync(changeset.Id, ct).ConfigureAwait(false);
            await ctx.Content.DeleteChangesetContentAsync(changeset.Id, ct).ConfigureAwait(false);
            var entries = publications
                .Where(p => parties[p.EntryId] is { ChangesetId: { } cs, Takedown: false } && cs == changeset.Id)
                .OrderBy(p => p.EntryId)
                .Select(p => new ChangesetPublishedEntry(p.EntryId, p.After.Entry.Type, p.Published, p.Unpublished, p.After.Entry.Lifecycle,
                    [.. Publishing.LiveKeys(ctx.Schema, p.After).Select(k => k.Locale)]))
                .ToList();
            var tags = publications.Where(p => parties[p.EntryId] is { Takedown: false }).SelectMany(p => p.CacheTags).Distinct().ToList();
            ctx.Emit(EventTypes.ChangesetPublished, null, changeset.Id, new ChangesetPublishedPayload(changeset.Title, hash, entries) { Kind = changeset.Kind, Owner = changeset.Owner },
                AroniaJson.Context.ChangesetPublishedPayload, tags);
            await ChangesetReviews.FlushWritesAsync(ctx, ct).ConfigureAwait(false);
            await session.Events.AppendAsync(ctx.Events, ct).ConfigureAwait(false);
            await session.CommitAsync(ct).ConfigureAwait(false);
            LogPublished(logger, changeset.Id, ChangesetNames.English(changeset));
            var refusedNow = new Dictionary<PartKey, Problem>();
            foreach (var row in due)
            {
                var downParts = dueParts.TryGetValue(row.EntryId, out var entryDue)
                    ? PartsFor(loaded[row.EntryId], entryDue, selection.Selected.GetValueOrDefault(row.EntryId) ?? [])
                    : [];
                if (!downParts.Any(p => p.Locale == row.Locale))
                {
                    refusedNow[new PartKey(row.EntryId, row.Locale)] = selection.Problems.GetValueOrDefault(row.EntryId) ?? GenericTakedownProblem();
                }
            }
            var takenDown = selection.Selected.Count(p => dueParts.TryGetValue(p.Key, out var due) && PartsFor(loaded[p.Key], due, p.Value).Count > 0);
            return new MomentResult(takenDown + 1, refusedNow, false, true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && (storage.IsBusy(ex) || storage.IsTransient(ex) || storage.IsUnavailable(ex)))
        {
            if (storage.IsBusy(ex))
            {
                LogBusy(logger, ex.Message);
            }
            else
            {
                var changesetLog = LogParts(ex);
                LogRetrying(logger, changesetId, "", changesetLog.Code, changesetLog.Reason);
            }
            await session.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            return new MomentResult(0, [], true, false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Refused or an unexpected failure before commit: roll back and let the fallback try the takedowns and the changeset apart.
            var jointLog = LogParts(ex);
            LogJointRefused(logger, changesetId, jointLog.Code, jointLog.Reason);
            await session.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            return new MomentResult(0, [], false, false);
        }
    }

    private static IReadOnlyDictionary<Guid, List<PartState>> TakedownParts(IReadOnlyList<PartUntilRow> due, IReadOnlyDictionary<Guid, LoadedEntry> loaded)
    {
        var result = new Dictionary<Guid, List<PartState>>();
        foreach (var group in due.GroupBy(r => r.EntryId))
        {
            if (!loaded.TryGetValue(group.Key, out var entry))
            {
                continue;
            }
            var whole = group.Any(r => r.Locale == PartRow.Invariant);
            List<PartState> parts = whole
                ? [.. entry.AllParts.Where(p => p.Published is not null)]
                : [.. entry.AllParts.Where(p => p.Published is not null && group.Any(r => r.Locale == p.Locale))];
            if (parts.Count > 0)
            {
                result[group.Key] = parts;
            }
        }
        return result;
    }

    private static EntryPlan MergeTakedown(EntryPlan plan, IReadOnlyList<PartState> dueParts)
    {
        var dueLocales = dueParts.Select(p => p.Locale).ToHashSet(StringComparer.Ordinal);
        var published = plan.Publish.Select(p => p.Locale).ToHashSet(StringComparer.Ordinal);
        var unpublished = plan.Unpublish.Select(p => p.Locale).ToHashSet(StringComparer.Ordinal);
        var add = dueParts.Where(p => !published.Contains(p.Locale) && !unpublished.Contains(p.Locale)).ToList();
        return plan with
        {
            Unpublish = [.. plan.Unpublish, .. add],
            Takedown = dueParts,
        };
    }

    /// <summary>Takes down due entries in one transaction when they fit, or in bounded batches.</summary>
    private async Task<TakeDownResult> TakeDownAtAsync(DateTimeOffset moment, DateTimeOffset now, HashSet<PartKey> excluded, CancellationToken ct)
    {
        IReadOnlyList<PartUntilRow> remaining;
        await using (var read = await storage.BeginReadAsync(ct).ConfigureAwait(false))
        {
            remaining = await DuePartsAsync(read, moment, now, excluded, ct).ConfigureAwait(false);
        }
        if (remaining.Count == 0)
        {
            return new TakeDownResult(0, [], false);
        }
        if (remaining.Select(r => r.EntryId).Distinct().Count() > MaxEntriesPerTransaction)
        {
            return await TakeDownBatchesAsync(moment, now, excluded, ct).ConfigureAwait(false);
        }
        return await TakeDownOnceAsync(moment, now, excluded, null, ct).ConfigureAwait(false);
    }

    /// <summary>Takes down due entries in batches of <see cref="MaxEntriesPerTransaction"/>, across passes while entries come down, isolating an unexpected failure.</summary>
    private async Task<TakeDownResult> TakeDownBatchesAsync(DateTimeOffset moment, DateTimeOffset now, HashSet<PartKey> excluded, CancellationToken ct)
    {
        var handled = 0;
        var refused = new Dictionary<PartKey, Problem>();
        for (var pass = 0; pass < MaxTakedownPasses; pass++)
        {
            await using var read = await storage.BeginReadAsync(ct).ConfigureAwait(false);
            var due = await DuePartsAsync(read, moment, now, excluded, ct).ConfigureAwait(false);
            var entries = due.Select(r => r.EntryId).Distinct().Order().ToList();
            if (entries.Count == 0)
            {
                break;
            }
            refused.Clear();
            var progress = false;
            foreach (var batch in entries.Chunk(MaxEntriesPerTransaction))
            {
                var taken = await TakeDownOnceAsync(moment, now, excluded, batch, ct).ConfigureAwait(false);
                if (taken.Busy)
                {
                    return new TakeDownResult(handled, refused, true);
                }
                handled += taken.Entries;
                progress |= taken.Entries > 0;
                foreach (var (key, problem) in taken.Refused)
                {
                    refused[key] = problem;
                }
            }
            if (!progress)
            {
                break;
            }
        }
        return new TakeDownResult(handled, refused, false);
    }

    /// <summary>Takes down what can come down from a batch, splitting until only what fails is refused, then trying its halves in smaller groups.</summary>
    private async Task<TakeDownResult> TakeDownOnceAsync(DateTimeOffset moment, DateTimeOffset now, HashSet<PartKey> excluded,
        IReadOnlyList<Guid>? entries, CancellationToken ct)
    {
        var handled = 0;
        var refused = new Dictionary<PartKey, Problem>();
        var initial = true;
        var stack = new Stack<IReadOnlyList<Guid>>();
        while (initial || stack.Count > 0)
        {
            var only = initial ? entries : stack.Pop();
            initial = false;
            var attempt = await TryTakeDownBatchAsync(moment, now, excluded, only, ct).ConfigureAwait(false);
            if (attempt.Busy)
            {
                return new TakeDownResult(handled, refused, true);
            }
            if (!attempt.Unexpected && attempt.Result is { GuardProblem: null })
            {
                handled += attempt.Result.Entries;
                foreach (var (key, refusedProblem) in attempt.Result.Refused)
                {
                    refused[key] = refusedProblem;
                }
                continue;
            }
            var problem = attempt.Result?.GuardProblem ?? GenericTakedownProblem();
            var batch = only ?? [.. attempt.Rows.Select(r => r.EntryId).Distinct().Order()];
            if (batch.Count > 1)
            {
                var half = batch.Count / 2;
                stack.Push([.. batch.Skip(half)]);
                stack.Push([.. batch.Take(half)]);
            }
            else if (batch.Count == 1)
            {
                foreach (var row in attempt.Rows)
                {
                    refused[new PartKey(row.EntryId, row.Locale)] = problem;
                }
            }
        }
        return new TakeDownResult(handled, refused, false);
    }

    /// <summary>One transaction for a batch: returns Unexpected without throwing when the database refuses one entry, so the caller isolates it.</summary>
    private async Task<TakeDownAttempt> TryTakeDownBatchAsync(DateTimeOffset moment, DateTimeOffset now, HashSet<PartKey> attempted,
        IReadOnlyCollection<Guid>? onlyEntries, CancellationToken ct)
    {
        await using var session = await storage.BeginAsync(ct).ConfigureAwait(false);
        IReadOnlyList<PartUntilRow> rows = [];
        try
        {
            await session.Content.AcquirePublishLockAsync(ct).ConfigureAwait(false);
            rows = await DuePartsAsync(session, moment, now, attempted, ct).ConfigureAwait(false);
            if (onlyEntries is not null)
            {
                rows = [.. rows.Where(r => onlyEntries.Contains(r.EntryId))];
            }
            if (rows.Count == 0)
            {
                await session.RollbackAsync(ct).ConfigureAwait(false);
                return new TakeDownAttempt(new TakeDownResult(0, [], false), false, false, rows);
            }
            var entryIds = rows.Select(r => r.EntryId).Distinct().ToList();
            await session.Content.LockEntriesAsync(entryIds, ct).ConfigureAwait(false);
            var result = await TakeDownInSessionAsync(session, rows, ct).ConfigureAwait(false);
            if (result.Entries == 0 && result.Refused.Count == 0) await session.RollbackAsync(ct).ConfigureAwait(false);
            return new TakeDownAttempt(result, false, false, rows);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && (storage.IsBusy(ex) || storage.IsTransient(ex) || storage.IsUnavailable(ex)))
        {
            LogBusy(logger, ex.Message);
            await session.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            return new TakeDownAttempt(null, true, false, rows);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogUnexpectedTakedown(logger, ex.GetType().Name);
            await session.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            if (rows.Count == 0)
            {
                // Nothing was read to isolate the failure to; the run ends and the worker waits for its next tick.
                throw;
            }
            return new TakeDownAttempt(null, false, true, rows);
        }
    }

    /// <summary>Takes down what can come down from these due rows in the session's transaction (the publish lock is held and entries locked), and returns what was refused.</summary>
    private async Task<TakeDownResult> TakeDownInSessionAsync(IStorageSession session, IReadOnlyList<PartUntilRow> rows, CancellationToken ct)
    {
        var descriptor = catalog.Get(typeof(UnpublishEntry));
        var view = registry.View;
        if (!view.AcceptsWork)
        {
            await session.RollbackAsync(ct).ConfigureAwait(false);
            return new TakeDownResult(0, [], false);
        }
        var ctx = new OperationContext(descriptor, Actor.System, dryRun: false, clock, session, registry, changesetPolicy, services, confirmed: false, view)
        {
            Approvals = approvals, Access = access, Policy = policy, LimitPermissions = OperationContext.LimitPermissionsOf(descriptor, null),
            AllowsPastPublishUntil = true,
        };
        var entryIds = rows.Select(r => r.EntryId).Distinct().ToList();
        var inputs = await session.Content.GetEntryInputsAsync(entryIds, ct).ConfigureAwait(false);
        var loaded = entryIds.Where(inputs.ContainsKey).ToDictionary(id => id, id => EntryLoader.Load(ctx, inputs[id], null));
        var dueParts = TakedownParts(rows, loaded);
        if (dueParts.Count == 0)
        {
            await session.RollbackAsync(ct).ConfigureAwait(false);
            var none = rows.ToDictionary(r => new PartKey(r.EntryId, r.Locale), _ => GenericTakedownProblem());
            return new TakeDownResult(0, none, false);
        }
        var root = new FutureState(ctx);
        var selection = await SelectTakedownsAsync(ctx, root, loaded, dueParts, null, null, null, ct).ConfigureAwait(false);
        var problemsByEntry = selection.Problems;
        if (!selection.Valid || selection.Outcomes.Count == 0)
        {
            await session.RollbackAsync(ct).ConfigureAwait(false);
            var refusedNow = new Dictionary<PartKey, Problem>();
            foreach (var row in rows)
            {
                refusedNow[new PartKey(row.EntryId, row.Locale)] = problemsByEntry.GetValueOrDefault(row.EntryId) ?? GenericTakedownProblem();
            }
            return new TakeDownResult(0, refusedNow, false);
        }
        var outcomes = selection.Outcomes;
        var state = selection.State;
        var selected = selection.Selected;

        // Later scheduled changesets must still be able to publish; if not, leave these up (they retry and fail at the end).
        var scheduled = await session.Content.GetScheduledChangesetsAsync(ct).ConfigureAwait(false);
        try
        {
            await ChangesetPublishing.GuardScheduledAsync(ctx, scheduled, state!, root, ct).ConfigureAwait(false);
        }
        catch (ProblemException ex) when (!storage.IsBusy(ex))
        {
            await session.RollbackAsync(ct).ConfigureAwait(false);
            return new TakeDownResult(0, [], false, ex.Problem);
        }

        var drafted = await Publisher.LockSubtreesAsync(ctx, outcomes, ct).ConfigureAwait(false);
        var parties = outcomes.ToDictionary(o => o.After.Entry.Id, _ => new PublishParty(Actor.System, null, true));
        var publications = await Publisher.WriteAsync(ctx, outcomes, null, drafted, ct, parties: parties).ConfigureAwait(false);
        await ChangesetReviews.FlushWritesAsync(ctx, ct).ConfigureAwait(false);
        await session.Events.AppendAsync(ctx.Events, ct).ConfigureAwait(false);
        await session.CommitAsync(ct).ConfigureAwait(false);

        var takenEntries = outcomes.Select(o => o.After.Entry.Id).Distinct().ToList();
        var refused = new Dictionary<PartKey, Problem>();
        foreach (var row in rows)
        {
            var downParts = dueParts.TryGetValue(row.EntryId, out var entryDue)
                ? PartsFor(loaded[row.EntryId], entryDue, selected.GetValueOrDefault(row.EntryId) ?? [])
                : [];
            var down = downParts.Any(p => p.Locale == row.Locale);
            if (!down)
            {
                refused[new PartKey(row.EntryId, row.Locale)] = problemsByEntry.GetValueOrDefault(row.EntryId) ?? GenericTakedownProblem();
            }
        }
        LogTakenDown(logger, takenEntries.Count);
        return new TakeDownResult(takenEntries.Count, refused, false);
    }
    private sealed record TakedownSelection(Dictionary<Guid, HashSet<string>> Selected, Dictionary<Guid, Problem> Problems,
        List<EntryOutcome> Outcomes, FutureState State, bool Valid);

    private static Problem GenericTakedownProblem() =>
        new() { Code = ProblemCode.Internal, Title = "The entry couldn't be taken down at its end time" };

    private static Problem ReferencedProblem(Problem problem) => problem with
    {
        Reason = "referenced",
        Title = "The entry is still required",
        Hint = "Change or unpublish those entries first. Required references can't point to an entry that isn't live.",
        Errors = [],
        Fix = null,
    };

    /// <summary>The selected parts that really come down: the invariant part goes only with every live variant it has.</summary>
    private static List<PartState> PartsFor(LoadedEntry entry, IReadOnlyList<PartState> due, HashSet<string> selected)
    {
        var parts = due.Where(p => selected.Contains(p.Locale)).ToList();
        if (parts.Any(p => p.IsInvariant))
        {
            var liveVariants = entry.AllParts.Where(p => p.Published is not null && !p.IsInvariant).Select(p => p.Locale).ToList();
            if (liveVariants.Any(locale => !selected.Contains(locale)))
            {
                parts.RemoveAll(p => p.IsInvariant);
            }
        }
        return parts;
    }

    /// <summary>
    /// Finds the largest set of due parts that can come down together, optionally beside a changeset's fixed plans:
    /// starts with what is due, drops what the publisher refuses, then tries each dropped part again while what is kept
    /// down is known. Bounded calls, no subsets enumerated. A changeset's own plans are never dropped.
    /// </summary>
    private async Task<TakedownSelection> SelectTakedownsAsync(OperationContext ctx, FutureState root,
        IReadOnlyDictionary<Guid, LoadedEntry> loaded, IReadOnlyDictionary<Guid, List<PartState>> dueParts,
        IReadOnlyDictionary<Guid, EntryPlan>? fixedPlans, Guid? changesetId, DateTimeOffset? publishMoment, CancellationToken ct)
    {
        var fixedById = fixedPlans is null ? [] : fixedPlans.ToDictionary(p => p.Key, p => p.Value);
        var fixedEntries = fixedById.Keys.ToHashSet();
        var allDue = dueParts.ToDictionary(p => p.Key, p => p.Value.Select(x => x.Locale).ToHashSet(StringComparer.Ordinal));
        var selected = allDue.ToDictionary(p => p.Key, p => p.Value.ToHashSet(StringComparer.Ordinal));
        var refused = new Dictionary<Guid, Problem>();
        var totalParts = dueParts.Values.Sum(p => p.Count);
        var maxCalls = SelectionCallLimit ?? Math.Max(32, totalParts * 8 + fixedById.Count * 4 + 16);
        var calls = 0;

        static Dictionary<Guid, HashSet<string>> Copy(Dictionary<Guid, HashSet<string>> source) =>
            source.ToDictionary(p => p.Key, p => p.Value.ToHashSet(StringComparer.Ordinal));

        static bool DropFrom(Dictionary<Guid, HashSet<string>> sel, Guid id)
        {
            if (!sel.TryGetValue(id, out var set) || set.Count == 0)
            {
                return false;
            }
            set.Clear();
            return true;
        }

        async ValueTask<(List<EntryOutcome>? Outcomes, FutureState? State, List<ChangesetProblem> Problems, ProblemException? Thrown, bool Exhausted)> ValidateAsync(
            Dictionary<Guid, HashSet<string>> sel)
        {
            if (++calls > maxCalls)
            {
                return (null, null, [], null, true);
            }
            var plansById = fixedById.ToDictionary(p => p.Key, p => p.Value);
            foreach (var (id, locales) in sel)
            {
                if (!dueParts.TryGetValue(id, out var due))
                {
                    continue;
                }
                var parts = PartsFor(loaded[id], due, locales);
                if (parts.Count == 0)
                {
                    continue;
                }
                plansById[id] = plansById.TryGetValue(id, out var fixedPlan)
                    ? MergeTakedown(fixedPlan, parts)
                    : new EntryPlan(loaded[id]) { Unpublish = parts, Takedown = parts };
            }
            if (plansById.Count == 0)
            {
                return ([], root.Clone(), [], null, false);
            }
            var outcomes = Publisher.Prepare(ctx, plansById.Values.ToList(), changesetId);
            var state = root.Clone();
            var problems = new List<ChangesetProblem>();
            ProblemException? thrown = null;
            try
            {
                await Publisher.ValidateAsync(ctx, state, outcomes, changesetId, ct, problems, publishMoment: publishMoment).ConfigureAwait(false);
            }
            catch (ProblemException ex) when (!Fail.IsBusy(ex))
            {
                thrown = ex;
            }
            return (outcomes, state, problems, thrown, false);
        }

        Problem? ProblemFor((List<EntryOutcome>? Outcomes, FutureState? State, List<ChangesetProblem> Problems, ProblemException? Thrown, bool Exhausted) result, Guid entry)
        {
            if (result.Thrown is { } thrown)
            {
                if (thrown.Entry == entry)
                {
                    return thrown.Problem;
                }
                if (thrown.Problem.Extensions?["conflictingEntry"] is JsonValue conflicting && conflicting.TryGetValue<string>(out var text)
                    && Guid.TryParse(text, out var conflict) && conflict == entry)
                {
                    return thrown.Problem;
                }
            }
            foreach (var cp in result.Problems)
            {
                if (cp.Entry == entry)
                {
                    if (cp.Problem.Reason == "requiredRefNotLive"
                        && cp.Problem.Errors.Where(e => e.Code == "requiredRefNotLive" && e.Target is not null).All(e => e.Target != entry))
                    {
                        continue;
                    }
                    return cp.Problem;
                }
                if (cp.Problem.Reason == "requiredRefNotLive"
                    && cp.Problem.Errors.Any(e => e.Code == "requiredRefNotLive" && e.Target == entry))
                {
                    return ReferencedProblem(cp.Problem);
                }
            }
            return null;
        }

        async ValueTask<(bool Dropped, bool Unfixable)> DropRefusedAsync(Dictionary<Guid, HashSet<string>> sel,
            (List<EntryOutcome>? Outcomes, FutureState? State, List<ChangesetProblem> Problems, ProblemException? Thrown, bool Exhausted) result,
            Dictionary<Guid, Problem> refusedNow)
        {
            var dropped = false;
            var unfixable = false;
            if (result.Thrown is { } thrown)
            {
                if (thrown.Entry is { } named && DropFrom(sel, named))
                {
                    refusedNow[named] = thrown.Problem;
                    dropped = true;
                }
                else if (thrown.Problem.Extensions?["conflictingEntry"] is JsonValue conflicting && conflicting.TryGetValue<string>(out var text)
                    && Guid.TryParse(text, out var conflict) && DropFrom(sel, conflict))
                {
                    refusedNow[conflict] = thrown.Problem;
                    dropped = true;
                }
                else
                {
                    var signature = thrown.Problem.Reason ?? thrown.Problem.Code.WireName();
                    foreach (var id in sel.Keys.Order())
                    {
                        if (sel[id].Count == 0)
                        {
                            continue;
                        }
                        var trial = Copy(sel);
                        trial[id].Clear();
                        var sub = await ValidateAsync(trial).ConfigureAwait(false);
                        if (sub.Exhausted)
                        {
                            return (dropped, true);
                        }
                        if (sub.Thrown is null || (sub.Thrown.Problem.Reason ?? sub.Thrown.Problem.Code.WireName()) != signature
                            || sub.Thrown.Problem.Detail != thrown.Problem.Detail)
                        {
                            DropFrom(sel, id);
                            refusedNow[id] = thrown.Problem;
                            dropped = true;
                            break;
                        }
                    }
                    if (!dropped)
                    {
                        unfixable = true;
                    }
                }
            }
            foreach (var cp in result.Problems)
            {
                var problem = cp.Problem;
                if (cp.Entry is not { } entry)
                {
                    unfixable = true;
                    continue;
                }
                if (problem.Reason == "requiredRefNotLive")
                {
                    var targets = problem.Errors.Where(e => e.Code == "requiredRefNotLive" && e.Target is not null)
                        .Select(e => e.Target!.Value).Distinct().ToList();
                    var handled = false;
                    foreach (var target in targets.Where(dueParts.ContainsKey))
                    {
                        if (DropFrom(sel, target))
                        {
                            refusedNow[target] = ReferencedProblem(problem);
                            dropped = true;
                        }
                        handled = true;
                    }
                    if (handled)
                    {
                        continue;
                    }
                }
                if (DropFrom(sel, entry))
                {
                    refusedNow[entry] = problem;
                    dropped = true;
                }
                else if (fixedEntries.Contains(entry) || !dueParts.ContainsKey(entry))
                {
                    unfixable = true;
                }
            }
            return (dropped, unfixable);
        }

        var invalid = new TakedownSelection(Copy(selected), refused, [], root.Clone(), false);
        TakedownSelection? lastValid = null;
        TakedownSelection Capture(Dictionary<Guid, HashSet<string>> sel, List<EntryOutcome> outcomes, FutureState state)
        {
            var captured = new TakedownSelection(Copy(sel), new Dictionary<Guid, Problem>(refused),
                outcomes, state, true);
            lastValid = captured;
            return captured;
        }

        var result = await ValidateAsync(selected).ConfigureAwait(false);
        var exhausted = result.Exhausted;
        while (!exhausted && (result.Thrown is not null || result.Problems.Count > 0))
        {
            var (dropped, unfixable) = await DropRefusedAsync(selected, result, refused).ConfigureAwait(false);
            if (!dropped)
            {
                if (unfixable || !selected.Values.Any(s => s.Count > 0))
                {
                    return lastValid ?? invalid;
                }
                // No entry could be named: keep everything up rather than drop the wrong one.
                foreach (var id in selected.Keys)
                {
                    if (DropFrom(selected, id))
                    {
                        refused[id] = result.Thrown?.Problem ?? GenericTakedownProblem();
                    }
                }
            }
            result = await ValidateAsync(selected).ConfigureAwait(false);
            exhausted = result.Exhausted;
        }
        if (result.Thrown is not null || result.Problems.Count > 0 || result.Outcomes is null || result.State is null)
        {
            return lastValid ?? invalid;
        }
        var valid = Capture(selected, result.Outcomes, result.State);

        // What is kept down is known now: try each dropped part again, until nothing more can come down.
        var changed = true;
        while (changed && !exhausted)
        {
            changed = false;
            foreach (var id in allDue.Keys.Order())
            {
                foreach (var locale in allDue[id].OrderBy(l => l == PartRow.Invariant ? 1 : 0).ThenBy(l => l, StringComparer.Ordinal).ToList())
                {
                    if (selected[id].Contains(locale))
                    {
                        continue;
                    }
                    if (locale == PartRow.Invariant)
                    {
                        var liveVariants = loaded[id].AllParts.Where(p => p.Published is not null && !p.IsInvariant).Select(p => p.Locale).ToList();
                        if (liveVariants.Any(v => !selected[id].Contains(v)))
                        {
                            continue;
                        }
                    }
                    var trial = Copy(selected);
                    trial[id].Add(locale);
                    var attempt = await ValidateAsync(trial).ConfigureAwait(false);
                    if (attempt.Exhausted)
                    {
                        exhausted = true;
                        break;
                    }
                    if (attempt.Thrown is null && attempt.Problems.Count == 0 && attempt.Outcomes is not null && attempt.State is not null)
                    {
                        selected = trial;
                        result = attempt;
                        changed = true;
                        if (allDue[id].All(l => selected[id].Contains(l)))
                        {
                            refused.Remove(id);
                        }
                        valid = Capture(selected, attempt.Outcomes, attempt.State);
                    }
                    else if (ProblemFor(attempt, id) is { } problem && !refused.ContainsKey(id))
                    {
                        refused[id] = problem;
                    }
                    else if (!refused.ContainsKey(id) && attempt.Problems.Count > 0)
                    {
                        // A kept entry refused the dropped one through requiredRefNotLive and the target is this entry.
                        refused[id] = ReferencedProblem(attempt.Problems[0].Problem);
                    }
                }
                if (exhausted)
                {
                    break;
                }
            }
        }
        return valid;
    }

    /// <summary>Publishes (or fails or retries) one due scheduled changeset on what is stored now, in a transaction of its own.</summary>
    private async Task<ScheduledOutcome> TryScheduledPublishAsync(Guid changesetId, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var descriptor = catalog.Get(typeof(PublishChangeset));
        await using var session = await storage.BeginAsync(ct).ConfigureAwait(false);
        try
        {
            await session.Content.AcquirePublishLockAsync(ct).ConfigureAwait(false);
            var changeset = await session.Content.LockChangesetAsync(changesetId, exclusive: true, ct).ConfigureAwait(false);
            if (changeset is not { State: ChangesetStates.Scheduled } || changeset.PublishAt is not { } publishAt || publishAt > now
                || changeset.RetryAt is { } retry && retry > now)
            {
                await session.RollbackAsync(ct).ConfigureAwait(false);
                return new ScheduledOutcome(0, false, false);
            }
            var view = registry.View;
            if (!view.AcceptsWork)
            {
                await session.RollbackAsync(ct).ConfigureAwait(false);
                return new ScheduledOutcome(0, false, false);
            }
            var input = new PublishChangeset { Changeset = changeset.Id };
            Actor? acting = null;
            Problem? failure = null;
            try
            {
                var actor = await Access.StoredActors.RecheckAsync(session, access, changeset.ScheduledBy ?? Actor.System, now, ct).ConfigureAwait(false);
                acting = actor;
                failure = OperationExecutor.AgentRefusal(actor, descriptor) ?? await policy.AuthorizeAsync(actor, descriptor, input, ct).ConfigureAwait(false);
                if (failure is null)
                {
                    var context = new OperationContext(descriptor, actor, dryRun: false, clock, session, registry, changesetPolicy, services, confirmed: false, view)
                    {
                        Approvals = approvals, Access = access, Policy = policy, LimitPermissions = OperationContext.LimitPermissionsOf(descriptor, input),
                    };
                    await ChangesetPublishing.PublishAsync(context, changeset, null, ct).ConfigureAwait(false);
                    await ChangesetReviews.FlushWritesAsync(context, ct).ConfigureAwait(false);
                    await session.Events.AppendAsync(context.Events, ct).ConfigureAwait(false);
                    await session.CommitAsync(ct).ConfigureAwait(false);
                    LogPublished(logger, changeset.Id, ChangesetNames.English(changeset));
                    return new ScheduledOutcome(1, false, true);
                }
            }
            catch (ProblemException ex) when (!storage.IsBusy(ex) && ex.Problem.Code != ProblemCode.Internal)
            {
                failure = acting?.Explain(ex.Problem) ?? ex.Problem;
            }
            catch (Exception ex) when (ex is not OperationCanceledException && storage.IsDataError(ex))
            {
                // The database's exception text can hold content; the problem is about the changeset, not its stored values.
                failure = new Problem { Code = ProblemCode.Internal, Title = "The changeset couldn't be published", Detail = "The database refused the change." };
            }
            catch (Exception ex) when (ex is not OperationCanceledException && (storage.IsTransient(ex) || storage.IsUnavailable(ex) || storage.IsBusy(ex)))
            {
                var retryLog = LogParts(ex);
                LogRetrying(logger, changeset.Id, ChangesetNames.English(changeset), retryLog.Code, retryLog.Reason);
                await session.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                return new ScheduledOutcome(0, true, false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await session.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                var failed = await RecordAttemptAsync(changesetId, descriptor, storage.IsOutOfLocks(ex) ? Fail.LockTableFull() : ex, ct).ConfigureAwait(false);
                return new ScheduledOutcome(1, false, failed);
            }
            await session.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            await RecordFailureAsync(changesetId, descriptor, failure, ct).ConfigureAwait(false);
            return new ScheduledOutcome(1, false, true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && (storage.IsBusy(ex) || storage.IsTransient(ex) || storage.IsUnavailable(ex)))
        {
            if (storage.IsBusy(ex))
            {
                LogBusy(logger, ex.Message);
            }
            else
            {
                var changesetLog = LogParts(ex);
                LogRetrying(logger, changesetId, "", changesetLog.Code, changesetLog.Reason);
            }
            await session.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            return new ScheduledOutcome(0, true, false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await session.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            var failed = await RecordAttemptAsync(changesetId, descriptor, storage.IsOutOfLocks(ex) ? Fail.LockTableFull() : ex, ct).ConfigureAwait(false);
            return new ScheduledOutcome(1, false, failed);
        }
    }

    private async Task<bool> RecordAttemptAsync(Guid changesetId, OperationDescriptor descriptor, Exception error, CancellationToken ct)
    {
        int attempts;
        await using (var session = await storage.BeginAsync(ct).ConfigureAwait(false))
        {
            await session.Content.AcquirePublishLockAsync(ct).ConfigureAwait(false);
            var changeset = await session.Content.LockChangesetAsync(changesetId, exclusive: true, ct).ConfigureAwait(false);
            if (changeset is null || changeset.State != ChangesetStates.Scheduled)
            {
                await session.RollbackAsync(ct).ConfigureAwait(false);
                return false;
            }
            attempts = changeset.Attempts + 1;
            if (attempts < MaxAttempts)
            {
                await session.Content.UpdateChangesetAsync(changeset with { Attempts = attempts, RetryAt = clock.GetUtcNow() + Backoff(attempts) }, ct).ConfigureAwait(false);
                await session.CommitAsync(ct).ConfigureAwait(false);
                return false;
            }
            await session.RollbackAsync(ct).ConfigureAwait(false);
        }
        await RecordFailureAsync(changesetId, descriptor, new Problem
        {
            Code = ProblemCode.Internal,
            Title = "The changeset couldn't be published",
            Detail = $"Publishing failed {attempts} times with an unexpected error.",
        }, ct).ConfigureAwait(false);
        return true;
    }

    private async Task RecordFailureAsync(Guid changesetId, OperationDescriptor descriptor, Problem problem, CancellationToken ct)
    {
        await using var session = await storage.BeginAsync(ct).ConfigureAwait(false);
        await session.Content.AcquirePublishLockAsync(ct).ConfigureAwait(false);
        var changeset = await session.Content.LockChangesetAsync(changesetId, exclusive: true, ct).ConfigureAwait(false);
        if (changeset is null || changeset.State != ChangesetStates.Scheduled)
        {
            await session.RollbackAsync(ct).ConfigureAwait(false);
            return;
        }
        var context = new OperationContext(descriptor, changeset.ScheduledBy ?? Actor.System, dryRun: false, clock, session, registry, changesetPolicy, services);
        var failed = ChangesetRules.Touch(context, changeset) with
        {
            State = ChangesetStates.Failed,
            Failure = TreeCycles.ToStored(problem),
            RetryAt = null,
        };
        await session.Content.UpdateChangesetAsync(failed, ct).ConfigureAwait(false);
        context.Emit(EventTypes.ChangesetFailed, null, changeset.Id,
            new ChangesetFailedPayload(changeset.Title, problem.Code.WireName(), problem.Reason)
            {
                Places = [.. problem.Errors.Select(e => new ChangesetFailedPlace(e.Pointer, e.Code, e.Entry, e.Locale)).Distinct().Take(ChangesetFailedPayload.MaxPlaces)],
                Kind = changeset.Kind,
                Owner = changeset.Owner,
            }, AroniaJson.Context.ChangesetFailedPayload);
        await session.Events.AppendAsync(context.Events, ct).ConfigureAwait(false);
        await session.CommitAsync(ct).ConfigureAwait(false);
        LogFailedChangeset(logger, changeset.Id, ChangesetNames.English(changeset), problem.Reason ?? problem.Code.WireName());
    }

    /// <summary>Records each still-refused due part's problem, backoff and event once, isolating each entry so one unwritable failure does not stop the others. Returns how many entries had a failure recorded.</summary>
    private async Task<int> RecordFailuresAsync(IReadOnlyDictionary<PartKey, Problem> failures, CancellationToken ct)
    {
        if (failures.Count == 0)
        {
            return 0;
        }
        var descriptor = catalog.Get(typeof(UnpublishEntry));
        var entryIds = failures.Keys.Select(k => k.Entry).Distinct().Order().ToList();
        var recorded = 0;
        foreach (var entryId in entryIds)
        {
            try
            {
                await using var session = await storage.BeginAsync(ct).ConfigureAwait(false);
                await session.Content.AcquirePublishLockAsync(ct).ConfigureAwait(false);
                await session.Content.LockEntriesAsync([entryId], ct).ConfigureAwait(false);
                var inputs = await session.Content.GetEntryInputsAsync([entryId], ct).ConfigureAwait(false);
                var context = new OperationContext(descriptor, Actor.System, dryRun: false, clock, session, registry, changesetPolicy, services)
                {
                    Approvals = approvals, Access = access, Policy = policy, LimitPermissions = OperationContext.LimitPermissionsOf(descriptor, null),
                };
                if (!inputs.TryGetValue(entryId, out var value))
                {
                    await session.RollbackAsync(ct).ConfigureAwait(false);
                    continue;
                }
                var loaded = EntryLoader.Load(context, value, null);
                var keys = failures.Keys.Where(k => k.Entry == entryId).ToList();
                var locales = new List<string?>();
                var first = false;
                Problem? firstProblem = null;
                foreach (var key in keys.OrderBy(k => k.Locale, StringComparer.Ordinal))
                {
                    var part = loaded.AllParts.FirstOrDefault(p => p.Locale == key.Locale);
                    if (part is null || part.Published is null || part.Part.PublishUntil is null)
                    {
                        continue;
                    }
                    var problem = Actor.System.Explain(failures[key]);
                    var stored = TreeCycles.ToStored(problem);
                    var attempts = part.Part.PublishUntilAttempts + 1;
                    var updated = part.Part with
                    {
                        PublishUntilFailure = stored,
                        PublishUntilAttempts = attempts,
                        PublishUntilRetryAt = clock.GetUtcNow() + Backoff(attempts),
                    };
                    await session.Content.UpdatePartAsync(updated, ct).ConfigureAwait(false);
                    locales.Add(part.IsInvariant ? null : part.Locale);
                    first |= part.Part.PublishUntilFailure is null;
                    firstProblem ??= problem;
                }
                if (locales.Count == 0)
                {
                    await session.RollbackAsync(ct).ConfigureAwait(false);
                    continue;
                }
                if (first && firstProblem is not null)
                {
                    context.Emit(EventTypes.EntryPublishUntilFailed, entryId, null,
                        new EntryPublishUntilFailedPayload(loaded.Entry.Type, loaded.Entry.SiteId, locales, firstProblem.Code.WireName(), firstProblem.Reason),
                        AroniaJson.Context.EntryPublishUntilFailedPayload, [$"e:{entryId}"]);
                }
                if (firstProblem is not null)
                {
                    LogFailedPart(logger, entryId, firstProblem.Reason ?? firstProblem.Code.WireName());
                }
                await session.Events.AppendAsync(context.Events, ct).ConfigureAwait(false);
                await session.CommitAsync(ct).ConfigureAwait(false);
                recorded++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogFailureNotRecorded(logger, entryId, ex.GetType().Name);
            }
        }
        return recorded;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Due work waits for the next tick: {Error}")]
    private static partial void LogBusy(ILogger logger, string error);

    [LoggerMessage(Level = LogLevel.Information, Message = "Published scheduled changeset {Changeset} ({Name})")]
    private static partial void LogPublished(ILogger logger, Guid changeset, string name);

    [LoggerMessage(Level = LogLevel.Information, Message = "Took {Count} entries down at their end time")]
    private static partial void LogTakenDown(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Taking entry {Entry} down at its end time failed: {Reason}")]
    private static partial void LogFailedPart(ILogger logger, Guid entry, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Scheduled changeset {Changeset} ({Name}) failed: {Reason}")]
    private static partial void LogFailedChangeset(ILogger logger, Guid changeset, string name, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Taking entries down failed unexpectedly ({Type}); isolating the entry")]
    private static partial void LogUnexpectedTakedown(ILogger logger, string type);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Recording the end-time failure for entry {Entry} failed unexpectedly ({Type}); trying again on the next tick")]
    private static partial void LogFailureNotRecorded(ILogger logger, Guid entry, string type);

    [LoggerMessage(Level = LogLevel.Information, Message = "The due plan for changeset {Changeset} was refused together: {Code} ({Reason})")]
    private static partial void LogJointRefused(ILogger logger, Guid changeset, string code, string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "Publishing scheduled changeset {Changeset} ({Name}) failed for a reason that isn't the changeset's ({Code}, {Reason}); trying again on the next tick")]
    private static partial void LogRetrying(ILogger logger, Guid changeset, string name, string code, string reason);

    /// <summary>The code and reason to log for a failure, without its exception text or its problem detail.</summary>
    private static (string Code, string Reason) LogParts(Exception exception) =>
        exception is ProblemException problem
            ? (problem.Problem.Code.WireName(), problem.Problem.Reason ?? "")
            : ("unexpected", exception.GetType().Name);
}
