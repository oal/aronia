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

    private sealed record TakeDownResult(int Entries, Dictionary<PartKey, Problem> Refused, bool Busy);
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
            var result = await ProcessMomentAsync(moment.Moment, moment.Changeset, attempted, cancellationToken).ConfigureAwait(false);
            handled += result.Handled;
            if (result.Busy)
            {
                break;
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
            var finalHandled = 0;
            var finalRefused = new Dictionary<PartKey, Problem>();
            if (skip.Count > 0)
            {
                foreach (var (key, problem) in refused.Where(p => skip.Contains(p.Key)))
                {
                    finalRefused[key] = problem;
                }
            }
            var retried = await TakeDownMomentsAsync(now, skip, retry: true, cancellationToken).ConfigureAwait(false);
            handled += retried.Entries;
            finalHandled += retried.Entries;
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
    private async Task<(DateTimeOffset Moment, Guid? Changeset)?> NextMomentAsync(DateTimeOffset now, HashSet<PartKey> attempted, CancellationToken ct)
    {
        DateTimeOffset? earliest = null;
        Guid? first = null;
        await using var session = await storage.BeginReadAsync(ct).ConfigureAwait(false);
        var parts = await session.Content.GetDuePublishUntilAsync(now, ct).ConfigureAwait(false);
        foreach (var row in parts)
        {
            if (!attempted.Contains(new PartKey(row.EntryId, row.Locale)) && DueMoment(row) is { } moment && (earliest is null || moment < earliest))
            {
                earliest = moment;
            }
        }
        foreach (var changeset in await session.Content.GetScheduledChangesetsAsync(ct).ConfigureAwait(false))
        {
            if (changeset.PublishAt is not { } publishAt || publishAt > now || changeset.RetryAt is { } retry && retry > now)
            {
                continue;
            }
            var moment = changeset.RetryAt ?? publishAt;
            if (earliest is null || moment < earliest || moment == earliest && (first is null || changeset.Id.CompareTo(first.Value) < 0))
            {
                earliest = moment;
                first = changeset.Id;
            }
        }
        return earliest is { } at ? (at, first) : null;
    }

    private static DateTimeOffset? DueMoment(PartUntilRow row) =>
        row.PublishUntil is not { } until ? null : row.Failure is not null && row.RetryAt is { } retry ? retry : until;

    /// <summary>Processes one moment: its due takedowns and the first due changeset at it.</summary>
    private async Task<MomentResult> ProcessMomentAsync(DateTimeOffset moment, Guid? changesetId, HashSet<PartKey> attempted, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        // How much is due at this moment, to decide whether the changeset joins the takedown transaction.
        IReadOnlyList<PartUntilRow> due;
        var dueChangesets = new List<ChangesetRow>();
        await using (var read = await storage.BeginReadAsync(ct).ConfigureAwait(false))
        {
            due = await DuePartsAsync(read, moment, now, attempted, ct).ConfigureAwait(false);
            dueChangesets = [.. (await read.Content.GetScheduledChangesetsAsync(ct).ConfigureAwait(false))
                .Where(c => c.State == ChangesetStates.Scheduled && c.PublishAt is { } at && at <= now && (c.RetryAt is null || c.RetryAt <= now)
                    && (c.RetryAt ?? at) == moment)
                .OrderBy(c => c.PublishAt).ThenBy(c => c.Id)];
        }
        var entries = due.Select(r => r.EntryId).Distinct().Count();
        var firstChangeset = changesetId ?? dueChangesets.FirstOrDefault()?.Id;

        if (due.Count > 0 && firstChangeset is { } cs && entries <= MaxEntriesPerTransaction)
        {
            var joint = await TryJointMomentAsync(moment, cs, attempted, ct).ConfigureAwait(false);
            if (joint.Busy)
            {
                return new MomentResult(0, [], true, false);
            }
            if (joint.Handled > 0)
            {
                return joint;
            }
            // The joint plan was refused: take down what can come down, then let the changeset be judged on what is stored.
        }

        var allRefused = new Dictionary<PartKey, Problem>();
        var changed = false;
        var handled = 0;
        if (entries > MaxEntriesPerTransaction)
        {
            var batched = await TakeDownMomentAsync(moment, attempted, ct).ConfigureAwait(false);
            handled += batched.Handled;
            changed |= batched.Changed;
            if (batched.Busy)
            {
                return new MomentResult(handled, allRefused, true, changed);
            }
            foreach (var (key, problem) in batched.Refused)
            {
                allRefused[key] = problem;
            }
        }
        else if (firstChangeset is not null)
        {
            var taken = await TakeDownOnceAsync(moment, attempted, onlyEntries: null, ct).ConfigureAwait(false);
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
        }
        else if (due.Count > 0)
        {
            var taken = await TakeDownOnceAsync(moment, attempted, onlyEntries: null, ct).ConfigureAwait(false);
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
        }

        // Changesets due at this moment, one transaction each, judged on what is really stored now.
        foreach (var csId in dueChangesets.Select(c => c.Id))
        {
            var scheduled = await TryScheduledPublishAsync(csId, ct).ConfigureAwait(false);
            handled += scheduled.Handled;
            changed |= scheduled.Changed;
            if (scheduled.Busy)
            {
                return new MomentResult(handled, allRefused, true, changed);
            }
        }
        return new MomentResult(handled, allRefused, false, changed);
    }

    private async Task<IReadOnlyList<PartUntilRow>> DuePartsAsync(IStorageSession session, DateTimeOffset moment, DateTimeOffset now,
        HashSet<PartKey> attempted, CancellationToken ct)
    {
        var rows = await session.Content.GetDuePublishUntilAsync(now, ct).ConfigureAwait(false);
        return [.. rows.Where(r => DueMoment(r) is { } at && at <= moment && !attempted.Contains(new PartKey(r.EntryId, r.Locale)))] ;
    }

    /// <summary>Joins all due takedowns at a moment and the changeset due at it in one transaction. Returns 0 without Busy when the plan is refused, so the caller takes down what can and tries the changeset alone.</summary>
    private async Task<MomentResult> TryJointMomentAsync(DateTimeOffset moment, Guid changesetId, HashSet<PartKey> attempted, CancellationToken ct)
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
            var due = await DuePartsAsync(session, moment, now, attempted, ct).ConfigureAwait(false);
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
            var changesetPlans = await ChangesetPublishing.LoadPlansAsync(ctx, changeset, null, lockEntries: false, ct, read: changesetInputs).ConfigureAwait(false);
            var plansById = changesetPlans.ToDictionary(p => p.Before.Entry.Id);
            var takedownInputs = takedownEntries.Where(inputsAll.ContainsKey).ToDictionary(id => id, id => inputsAll[id]);
            var loaded = takedownInputs.ToDictionary(p => p.Key, p => EntryLoader.Load(ctx, p.Value, null));
            var takedownParts = TakedownParts(due, loaded);
            foreach (var (entryId, parts) in takedownParts)
            {
                if (plansById.TryGetValue(entryId, out var plan))
                {
                    plansById[entryId] = MergeTakedown(plan, parts);
                }
                else
                {
                    plansById[entryId] = new EntryPlan(loaded[entryId]) { Unpublish = parts, Takedown = parts };
                }
            }
            var plans = plansById.Values.ToList();
            var takedownOnly = takedownEntries.Where(id => !changesetEntries.Contains(id)).ToHashSet();
            var parties = plans.ToDictionary(p => p.Before.Entry.Id, p => takedownOnly.Contains(p.Before.Entry.Id)
                ? new PublishParty(Actor.System, null, true)
                : new PublishParty(actor, changeset.Id, false));
            var outcomes = Publisher.Prepare(ctx, plans, changeset.Id);
            var state = new FutureState(ctx).Clone();
            var problems = new List<ChangesetProblem>();
            await Publisher.ValidateAsync(ctx, state, outcomes, changeset.Id, ct, problems).ConfigureAwait(false);
            if (problems.Count > 0)
            {
                await session.RollbackAsync(ct).ConfigureAwait(false);
                return new MomentResult(0, [], false, false);
            }
            var changesetOutcomes = outcomes.Where(o => !takedownOnly.Contains(o.After.Entry.Id)).ToList();
            await Publisher.CheckWideningAsync(ctx, state, changesetOutcomes, ct).ConfigureAwait(false);
            await EntryLimits.RequirePublishAsync(ctx, changesetOutcomes, ct).ConfigureAwait(false);
            var hash = await ChangesetRules.CheckContentHashAsync(ctx, changeset, null, ct).ConfigureAwait(false);
            await ChangesetReviews.EnsureApprovedAsync(ctx, changeset, hash, ct).ConfigureAwait(false);

            // The without-current-changeset state for later scheduled changesets: the end times came due too.
            var baseline = new FutureState(ctx);
            var baselineOutcomes = Publisher.Prepare(ctx, takedownParts.Select(p => new EntryPlan(loaded[p.Key]) { Unpublish = p.Value, Takedown = p.Value }).ToList(), null);
            foreach (var outcome in baselineOutcomes)
            {
                baseline.Apply(outcome.After);
            }
            var scheduled = (await session.Content.GetScheduledChangesetsAsync(ct).ConfigureAwait(false)).Where(s => s.Id != changeset.Id).ToList();
            var endTimesChanged = changesetOutcomes.Any(o => o.Plan.PublishUntilChanges.Any(c => c.Value is not null));
            await ChangesetPublishing.GuardScheduledAsync(ctx, scheduled, state, baseline, ct, endTimesChanged: endTimesChanged).ConfigureAwait(false);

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
            return new MomentResult(takedownEntries.Count + 1, [], false, true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && storage.IsBusy(ex))
        {
            LogBusy(logger, ex.Message);
            await session.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            return new MomentResult(0, [], true, false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && (storage.IsTransient(ex) || storage.IsUnavailable(ex)))
        {
            LogRetrying(logger, ex, changesetId, "");
            await session.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            return new MomentResult(0, [], true, false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Refused or an unexpected failure before commit: roll back and let the fallback try the takedowns and the changeset apart.
            LogJointRefused(logger, ex, changesetId);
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

    /// <summary>Takes down every possible entry at a moment, in bounded transactions, retrying across batch boundaries while anything still comes down.</summary>
    private async Task<MomentResult> TakeDownMomentAsync(DateTimeOffset moment, HashSet<PartKey> attempted, CancellationToken ct)
    {
        var handled = 0;
        var changed = false;
        var refused = new Dictionary<PartKey, Problem>();
        for (var pass = 0; pass < MaxTakedownPasses; pass++)
        {
            await using var read = await storage.BeginReadAsync(ct).ConfigureAwait(false);
            var due = await DuePartsAsync(read, moment, clock.GetUtcNow(), attempted, ct).ConfigureAwait(false);
            var entries = due.Select(r => r.EntryId).Distinct().Order().ToList();
            if (entries.Count == 0)
            {
                break;
            }
            refused.Clear();
            var progress = false;
            foreach (var batch in entries.Chunk(MaxEntriesPerTransaction))
            {
                var batchSet = batch.ToHashSet();
                var taken = await TakeDownOnceAsync(moment, attempted, batchSet, ct).ConfigureAwait(false);
                if (taken.Busy)
                {
                    return new MomentResult(handled, refused, true, changed);
                }
                handled += taken.Entries;
                progress |= taken.Entries > 0;
                changed |= taken.Entries > 0;
                foreach (var (key, problem) in taken.Refused)
                {
                    refused[key] = problem;
                }
            }
            if (!progress)
            {
                break;
            }
            // Those that came down are no longer due; the next pass tries what was refused beside them.
        }
        return new MomentResult(handled, refused, false, changed);
    }

    /// <summary>The final retry over every due end time, after all moments' changesets have run, skipping what was already refused with nothing changed since.</summary>
    private async Task<TakeDownResult> TakeDownMomentsAsync(DateTimeOffset now, HashSet<PartKey> skip, bool retry, CancellationToken ct)
    {
        var handled = 0;
        var refused = new Dictionary<PartKey, Problem>();
        for (var pass = 0; pass < MaxTakedownPasses; pass++)
        {
            await using var read = await storage.BeginReadAsync(ct).ConfigureAwait(false);
            var rows = await read.Content.GetDuePublishUntilAsync(now, ct).ConfigureAwait(false);
            var due = rows.Where(r => !skip.Contains(new PartKey(r.EntryId, r.Locale))).ToList();
            if (due.Count == 0)
            {
                break;
            }
            var entries = due.Select(r => r.EntryId).Distinct().Order().ToList();
            refused.Clear();
            var progress = false;
            foreach (var batch in entries.Chunk(MaxEntriesPerTransaction))
            {
                var batchSet = batch.ToHashSet();
                await using var session = await storage.BeginAsync(ct).ConfigureAwait(false);
                try
                {
                    await session.Content.AcquirePublishLockAsync(ct).ConfigureAwait(false);
                    var batchRows = await session.Content.GetDuePublishUntilAsync(now, ct).ConfigureAwait(false);
                    var mine = batchRows.Where(r => batchSet.Contains(r.EntryId) && !skip.Contains(new PartKey(r.EntryId, r.Locale))).ToList();
                    if (mine.Count == 0)
                    {
                        await session.RollbackAsync(ct).ConfigureAwait(false);
                        continue;
                    }
                    var entryIds = mine.Select(r => r.EntryId).Distinct().ToList();
                    await session.Content.LockEntriesAsync(entryIds, ct).ConfigureAwait(false);
                    var taken = await TakeDownInSessionAsync(session, mine, ct).ConfigureAwait(false);
                    handled += taken.Entries;
                    progress |= taken.Entries > 0;
                    foreach (var (key, problem) in taken.Refused)
                    {
                        refused[key] = problem;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException && (storage.IsBusy(ex) || storage.IsTransient(ex) || storage.IsUnavailable(ex)))
                {
                    LogBusy(logger, ex.Message);
                    await session.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                    return new TakeDownResult(handled, refused, true);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    await session.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                    LogRetrying(logger, ex, Guid.Empty, "");
                    return new TakeDownResult(handled, refused, true);
                }
            }
            if (!progress)
            {
                break;
            }
        }
        return new TakeDownResult(handled, refused, false);
    }

    /// <summary>Takes down every possible due part for these entries (or all due entries) at a moment, in one transaction.</summary>
    private async Task<TakeDownResult> TakeDownOnceAsync(DateTimeOffset moment, HashSet<PartKey> attempted, IReadOnlyCollection<Guid>? onlyEntries, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        await using var session = await storage.BeginAsync(ct).ConfigureAwait(false);
        try
        {
            await session.Content.AcquirePublishLockAsync(ct).ConfigureAwait(false);
            var rows = await DuePartsAsync(session, moment, now, attempted, ct).ConfigureAwait(false);
            if (onlyEntries is not null)
            {
                rows = [.. rows.Where(r => onlyEntries.Contains(r.EntryId))];
            }
            if (rows.Count == 0)
            {
                await session.RollbackAsync(ct).ConfigureAwait(false);
                return new TakeDownResult(0, [], false);
            }
            var entryIds = rows.Select(r => r.EntryId).Distinct().ToList();
            await session.Content.LockEntriesAsync(entryIds, ct).ConfigureAwait(false);
            var result = await TakeDownInSessionAsync(session, rows, ct).ConfigureAwait(false);
            if (result.Entries == 0 && result.Refused.Count == 0)
            {
                await session.RollbackAsync(ct).ConfigureAwait(false);
            }
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException && storage.IsBusy(ex))
        {
            LogBusy(logger, ex.Message);
            await session.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            return new TakeDownResult(0, [], true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && (storage.IsTransient(ex) || storage.IsUnavailable(ex)))
        {
            LogRetrying(logger, ex, Guid.Empty, "");
            await session.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            return new TakeDownResult(0, [], true);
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
            return new TakeDownResult(0, [], false);
        }
        var selected = loaded.Keys.ToDictionary(id => id, id => dueParts[id].Select(p => p.Locale).ToHashSet(StringComparer.Ordinal));
        var root = new FutureState(ctx);
        var problemsByEntry = new Dictionary<Guid, Problem>();
        List<EntryOutcome>? outcomes = null;
        FutureState? state = null;
        var totalParts = dueParts.Values.Sum(p => p.Count);
        var calls = 0;
        var maxCalls = totalParts * 4 + 16;
        while (true)
        {
            foreach (var id in loaded.Keys)
            {
                Normalize(loaded[id], selected[id]);
            }
            var remaining = selected.Where(s => s.Value.Count > 0).ToDictionary(s => s.Key, s => s.Value);
            if (remaining.Count == 0)
            {
                break;
            }
            var plans = remaining.Select(kvp => new EntryPlan(loaded[kvp.Key])
            {
                Unpublish = [.. loaded[kvp.Key].AllParts.Where(p => p.Published is not null && kvp.Value.Contains(p.Locale))],
                Takedown = [.. loaded[kvp.Key].AllParts.Where(p => p.Published is not null && kvp.Value.Contains(p.Locale))],
            }).ToList();
            var trial = PrepareTakedown(ctx, plans);
            var trialState = root.Clone();
            var problems = new List<ChangesetProblem>();
            ProblemException? thrown = null;
            calls++;
            try
            {
                await Publisher.ValidateAsync(ctx, trialState, trial, null, ct, problems).ConfigureAwait(false);
            }
            catch (ProblemException ex) when (!Fail.IsBusy(ex))
            {
                thrown = ex;
            }
            if (thrown is null && problems.Count == 0)
            {
                outcomes = trial;
                state = trialState;
                break;
            }
            if (calls > maxCalls)
            {
                // Bounded attempts: what is left stays up and is failed at the end of the run.
                foreach (var id in remaining.Keys)
                {
                    problemsByEntry[id] = thrown?.Problem ?? problems.FirstOrDefault(p => p.Entry == id)?.Problem ?? new Problem
                    {
                        Code = ProblemCode.Internal, Title = "The entry couldn't be taken down at its end time",
                    };
                }
                break;
            }
            if (thrown is not null)
            {
                var culprit = thrown.Entry is { } named && remaining.ContainsKey(named)
                    ? named
                    : await FindRouteCulpritAsync(ctx, root, loaded, selected, thrown, ct).ConfigureAwait(false);
                if (culprit is { } bad)
                {
                    problemsByEntry[bad] = thrown.Problem;
                    selected[bad].Clear();
                }
                else
                {
                    // No entry named: keep every selected entry up rather than drop one that something live needs.
                    foreach (var id in remaining.Keys)
                    {
                        problemsByEntry[id] = thrown.Problem;
                        selected[id].Clear();
                    }
                }
                continue;
            }
            var fail = problems.Select(p => p.Entry).Where(id => id is { } e && remaining.ContainsKey(e)).Select(p => p!.Value).Distinct().ToList();
            if (fail.Count == 0)
            {
                foreach (var id in remaining.Keys)
                {
                    problemsByEntry[id] = problems.FirstOrDefault(p => p.Entry == id)?.Problem ?? new Problem
                    {
                        Code = ProblemCode.Internal, Title = "The entry couldn't be taken down at its end time",
                    };
                }
                break;
            }
            foreach (var id in fail)
            {
                var problem = problems.First(p => p.Entry == id).Problem;
                problemsByEntry[id] = problem;
                var parts = selected[id].ToList();
                if (parts.Count == 1)
                {
                    selected[id].Clear();
                    continue;
                }
                // A language is judged by itself: find the one part whose removal settles this entry's refusal.
                string? drop = null;
                foreach (var locale in parts)
                {
                    var clone = parts.Where(l => l != locale).ToHashSet(StringComparer.Ordinal);
                    Normalize(loaded[id], clone);
                    var trialSelected = selected.ToDictionary(s => s.Key, s => s.Key == id ? clone : s.Value.ToHashSet(StringComparer.Ordinal));
                    var trialRemaining = trialSelected.Where(s => s.Value.Count > 0).ToDictionary(s => s.Key, s => s.Value);
                    if (trialRemaining.Count == 0)
                    {
                        drop = locale;
                        break;
                    }
                    var trialPlans = trialRemaining.Select(kvp => new EntryPlan(loaded[kvp.Key])
                    {
                        Unpublish = [.. loaded[kvp.Key].AllParts.Where(p => p.Published is not null && kvp.Value.Contains(p.Locale))],
                        Takedown = [.. loaded[kvp.Key].AllParts.Where(p => p.Published is not null && kvp.Value.Contains(p.Locale))],
                    }).ToList();
                    var trialOutcomes = PrepareTakedown(ctx, trialPlans);
                    var subProblems = new List<ChangesetProblem>();
                    calls++;
                    ProblemException? subThrown = null;
                    try
                    {
                        await Publisher.ValidateAsync(ctx, root.Clone(), trialOutcomes, null, ct, subProblems).ConfigureAwait(false);
                    }
                    catch (ProblemException ex) when (!Fail.IsBusy(ex))
                    {
                        subThrown = ex;
                    }
                    if (subThrown is null && subProblems.All(p => p.Entry != id) || subThrown?.Entry == id)
                    {
                        drop = locale;
                        break;
                    }
                }
                if (drop is not null)
                {
                    selected[id].Remove(drop);
                    Normalize(loaded[id], selected[id]);
                }
                else
                {
                    selected[id].Clear();
                }
            }
        }

        if (outcomes is null)
        {
            // Nothing can come down: every due row that is still published stays and is failed at the end.
            await session.RollbackAsync(ct).ConfigureAwait(false);
            var refusedNow = new Dictionary<PartKey, Problem>();
            foreach (var row in rows)
            {
                if (problemsByEntry.TryGetValue(row.EntryId, out var problem))
                {
                    refusedNow[new PartKey(row.EntryId, row.Locale)] = problem;
                }
            }
            return new TakeDownResult(0, refusedNow, false);
        }

        // Later scheduled changesets must still be able to publish; if not, leave these up (they retry and fail at the end).
        var scheduled = await session.Content.GetScheduledChangesetsAsync(ct).ConfigureAwait(false);
        try
        {
            await ChangesetPublishing.GuardScheduledAsync(ctx, scheduled, state!, root, ct).ConfigureAwait(false);
        }
        catch (ProblemException ex) when (!storage.IsBusy(ex))
        {
            await session.RollbackAsync(ct).ConfigureAwait(false);
            var all = new Dictionary<PartKey, Problem>();
            foreach (var row in rows)
            {
                all[new PartKey(row.EntryId, row.Locale)] = ex.Problem;
            }
            return new TakeDownResult(0, all, false);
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
            var down = selected.TryGetValue(row.EntryId, out var finalSelection)
                && (row.Locale == PartRow.Invariant ? finalSelection.Contains(PartRow.Invariant) : finalSelection.Contains(row.Locale) || finalSelection.Contains(PartRow.Invariant));
            if (!down && problemsByEntry.TryGetValue(row.EntryId, out var problem))
            {
                refused[new PartKey(row.EntryId, row.Locale)] = problem;
            }
        }
        LogTakenDown(logger, takenEntries.Count);
        return new TakeDownResult(takenEntries.Count, refused, false);
    }
    private static void Normalize(LoadedEntry entry, HashSet<string> selected)
    {
        if (!selected.Contains(PartRow.Invariant))
        {
            return;
        }
        var liveVariants = entry.AllParts.Where(p => p.Published is not null && !p.IsInvariant).Select(p => p.Locale).ToList();
        if (liveVariants.Any(locale => !selected.Contains(locale)))
        {
            selected.Remove(PartRow.Invariant);
        }
    }

    private static List<EntryOutcome> PrepareTakedown(OperationContext ctx, IReadOnlyList<EntryPlan> plans) =>
        Publisher.Prepare(ctx, plans, null);

    private async Task<Guid?> FindRouteCulpritAsync(OperationContext ctx, FutureState root, IReadOnlyDictionary<Guid, LoadedEntry> loaded,
        Dictionary<Guid, HashSet<string>> selected, ProblemException original, CancellationToken ct)
    {
        var signature = original.Problem.Reason ?? original.Problem.Code.WireName();
        foreach (var id in selected.Keys.Order())
        {
            if (selected[id].Count == 0)
            {
                continue;
            }
            var trialSelected = selected.ToDictionary(s => s.Key, s => s.Key == id ? new HashSet<string>(StringComparer.Ordinal) : s.Value.ToHashSet(StringComparer.Ordinal));
            var remaining = trialSelected.Where(s => s.Value.Count > 0).ToList();
            if (remaining.Count == 0)
            {
                return id;
            }
            var plans = remaining.Select(kvp => new EntryPlan(loaded[kvp.Key])
            {
                Unpublish = [.. loaded[kvp.Key].AllParts.Where(p => p.Published is not null && kvp.Value.Contains(p.Locale))],
                Takedown = [.. loaded[kvp.Key].AllParts.Where(p => p.Published is not null && kvp.Value.Contains(p.Locale))],
            }).ToList();
            var outcomes = PrepareTakedown(ctx, plans);
            var problems = new List<ChangesetProblem>();
            try
            {
                await Publisher.ValidateAsync(ctx, root.Clone(), outcomes, null, ct, problems).ConfigureAwait(false);
            }
            catch (ProblemException ex) when (!Fail.IsBusy(ex))
            {
                if ((ex.Problem.Reason ?? ex.Problem.Code.WireName()) != signature || ex.Problem.Detail != original.Problem.Detail)
                {
                    return id;
                }
                continue;
            }
            if (problems.Count == 0)
            {
                return id;
            }
        }
        return null;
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
            catch (ProblemException ex) when (!storage.IsBusy(ex))
            {
                failure = acting?.Explain(ex.Problem) ?? ex.Problem;
            }
            catch (Exception ex) when (ex is not OperationCanceledException && storage.IsDataError(ex))
            {
                failure = new Problem { Code = ProblemCode.Internal, Title = "The changeset couldn't be published", Detail = ex.Message };
            }
            catch (Exception ex) when (ex is not OperationCanceledException && (storage.IsTransient(ex) || storage.IsUnavailable(ex) || storage.IsBusy(ex)))
            {
                LogRetrying(logger, ex, changeset.Id, ChangesetNames.English(changeset));
                await session.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                return new ScheduledOutcome(0, true, false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await session.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                await RecordAttemptAsync(changesetId, descriptor, storage.IsOutOfLocks(ex) ? Fail.LockTableFull() : ex, ct).ConfigureAwait(false);
                return new ScheduledOutcome(1, false, false);
            }
            await session.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            await RecordFailureAsync(changesetId, descriptor, failure, ct).ConfigureAwait(false);
            return new ScheduledOutcome(1, false, false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && storage.IsBusy(ex))
        {
            LogBusy(logger, ex.Message);
            await session.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            return new ScheduledOutcome(0, true, false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && (storage.IsTransient(ex) || storage.IsUnavailable(ex)))
        {
            LogRetrying(logger, ex, changesetId, "");
            await session.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            return new ScheduledOutcome(0, true, false);
        }
    }

    private async Task RecordAttemptAsync(Guid changesetId, OperationDescriptor descriptor, Exception error, CancellationToken ct)
    {
        int attempts;
        await using (var session = await storage.BeginAsync(ct).ConfigureAwait(false))
        {
            await session.Content.AcquirePublishLockAsync(ct).ConfigureAwait(false);
            var changeset = await session.Content.LockChangesetAsync(changesetId, exclusive: true, ct).ConfigureAwait(false);
            if (changeset is null || changeset.State != ChangesetStates.Scheduled)
            {
                await session.RollbackAsync(ct).ConfigureAwait(false);
                return;
            }
            attempts = changeset.Attempts + 1;
            if (attempts < MaxAttempts)
            {
                await session.Content.UpdateChangesetAsync(changeset with { Attempts = attempts, RetryAt = clock.GetUtcNow() + Backoff(attempts) }, ct).ConfigureAwait(false);
                await session.CommitAsync(ct).ConfigureAwait(false);
                return;
            }
            await session.RollbackAsync(ct).ConfigureAwait(false);
        }
        await RecordFailureAsync(changesetId, descriptor, new Problem
        {
            Code = ProblemCode.Internal,
            Title = "The changeset couldn't be published",
            Detail = $"Publishing failed {attempts} times with an unexpected error: {error.GetType().Name}: {error.Message}",
        }, ct).ConfigureAwait(false);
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

    /// <summary>Records each still-refused due part's problem, backoff and event once, in one transaction. Returns how many entries had a failure recorded.</summary>
    private async Task<int> RecordFailuresAsync(IReadOnlyDictionary<PartKey, Problem> failures, CancellationToken ct)
    {
        if (failures.Count == 0)
        {
            return 0;
        }
        var descriptor = catalog.Get(typeof(UnpublishEntry));
        var entryIds = failures.Keys.Select(k => k.Entry).Distinct().Order().ToList();
        await using var session = await storage.BeginAsync(ct).ConfigureAwait(false);
        await session.Content.AcquirePublishLockAsync(ct).ConfigureAwait(false);
        await session.Content.LockEntriesAsync(entryIds, ct).ConfigureAwait(false);
        var inputs = await session.Content.GetEntryInputsAsync(entryIds, ct).ConfigureAwait(false);
        var context = new OperationContext(descriptor, Actor.System, dryRun: false, clock, session, registry, changesetPolicy, services)
        {
            Approvals = approvals, Access = access, Policy = policy, LimitPermissions = OperationContext.LimitPermissionsOf(descriptor, null),
        };
        var now = clock.GetUtcNow();
        var recorded = 0;
        foreach (var value in inputs.Values)
        {
            var loaded = EntryLoader.Load(context, value, null);
            var entryId = loaded.Entry.Id;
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
                continue;
            }
            recorded++;
            if (first && firstProblem is not null)
            {
                context.Emit(EventTypes.EntryPublishUntilFailed, entryId, null,
                    new EntryPublishUntilFailedPayload(loaded.Entry.Type, loaded.Entry.SiteId, locales, firstProblem.Code.WireName(), firstProblem.Reason),
                    AroniaJson.Context.EntryPublishUntilFailedPayload, [$"e:{entryId}"]);
            }
            LogFailedPart(logger, entryId, firstProblem?.Reason ?? firstProblem?.Code.WireName() ?? "");
        }
        if (recorded > 0)
        {
            await session.Events.AppendAsync(context.Events, ct).ConfigureAwait(false);
        }
        await session.CommitAsync(ct).ConfigureAwait(false);
        _ = now;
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

    [LoggerMessage(Level = LogLevel.Information, Message = "The due plan for changeset {Changeset} was refused together")]
    private static partial void LogJointRefused(ILogger logger, Exception exception, Guid changeset);

    [LoggerMessage(Level = LogLevel.Error, Message = "Publishing scheduled changeset {Changeset} ({Name}) failed for a reason that isn't the changeset's; trying again on the next tick")]
    private static partial void LogRetrying(ILogger logger, Exception exception, Guid changeset, string name);
}
