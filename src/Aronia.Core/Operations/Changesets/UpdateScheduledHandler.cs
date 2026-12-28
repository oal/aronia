using System.Globalization;
using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Events;
using Aronia.Json;
using Aronia.Operations.Access;
using Aronia.Operations.Entries;
using Aronia.Problems;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Operations.Changesets;

/// <summary>
/// <c>changesets.updateScheduled</c>: takes the selected entries' newer shared drafts into the changeset, validates it as
/// scheduling does and keeps it scheduled for the same time, in one transaction. Where approval is required, stops before
/// scheduling and asks for a review instead, keeping the time as the wish.
/// </summary>
internal sealed class UpdateScheduledChangesetHandler : IOperationHandler<UpdateScheduledChangeset, ChangesetUpdateScheduledResult>
{
    public async ValueTask<ChangesetUpdateScheduledResult> Handle(UpdateScheduledChangeset op, OperationContext ctx, CancellationToken ct)
    {
        // ADR 0019: the publish lock first, then the changeset row, then its entries in id order.
        await ctx.Content.AcquirePublishLockAsync(ct).ConfigureAwait(false);
        var changeset = await ChangesetRules.LockAsync(ctx, op.Changeset, exclusive: true, ct).ConfigureAwait(false);
        if (changeset.State != ChangesetStates.Scheduled)
        {
            var (hint, fix) = changeset.State switch
            {
                ChangesetStates.Failed => ("Unschedule it first (changesets.unschedule), fix it, and schedule it again (changesets.schedule).",
                    new ProblemFix("changesets.unschedule", new JsonObject { ["changeset"] = changeset.Id.ToString() })),
                ChangesetStates.Open or ChangesetStates.InReview or ChangesetStates.Approved => ("Only a scheduled changeset can be updated. Schedule it first (changesets.schedule).",
                    new ProblemFix("changesets.schedule", new JsonObject { ["changeset"] = changeset.Id.ToString() })),
                _ => ("Only a scheduled changeset can be updated.", null),
            };
            throw Fail.Conflict(ConflictReason.ChangesetNotOpen, $"The changeset {ChangesetLabels.Of(changeset)} ({changeset.Id}) is {changeset.State.Replace('_', ' ')}.", hint,
                extensions: new JsonObject { ["changeset"] = changeset.Id.ToString() }, fix: fix);
        }
        var publishAt = changeset.PublishAt ?? throw new InvalidOperationException("A scheduled changeset has a publish time.");
        // A changeset waiting for its retry after an unexpected error can be updated: the worker's next run takes it,
        // with the fixed content, at its old time. A due changeset that isn't waiting for a retry is refused.
        var waitingRetry = changeset.RetryAt is { } retry && retry > ctx.Now;
        if (publishAt <= ctx.Now && !waitingRetry)
        {
            throw Fail.Usage(UsageReason.BadInput, "'publishAt' must be in the future.",
                "Unschedule it first (changesets.unschedule), then publish it (changesets.publish).",
                [new ProblemError("/publishAt", "badInput", "Not in the future")]);
        }

        var (ids, _) = await ctx.Content.ListChangesetEntriesAsync(changeset.Id, null, int.MaxValue, ct).ConfigureAwait(false);
        var selected = SelectEntries(op, ids);
        await ctx.Content.LockEntriesAsync([.. ids], ct).ConfigureAwait(false);
        // Rights of unscheduling, editing the entries and scheduling together (grant limits; M21-B's verification).
        await ChangesetPublishing.RequireLimitsAsync(ctx, changeset, ct, scheduling: true).ConfigureAwait(false);
        var inputs = await ctx.Content.GetEntryInputsAsync(ids, ct).ConfigureAwait(false);
        var loaded = new Dictionary<Guid, LoadedEntry>();
        foreach (var id in ids)
        {
            loaded[id] = inputs.TryGetValue(id, out var input)
                ? EntryLoader.Load(ctx, input, changeset.Id)
                : throw Fail.NotFound(NotFoundReason.Entry, $"There is no entry '{id}'.");
        }

        var changes = await ctx.Content.GetChangesAsync(changeset.Id, ct).ConfigureAwait(false);
        var plan = PlanTakes(ctx, loaded, selected, changes);
        if (plan.Conflicts.Count > 0)
        {
            throw Conflict(plan.Conflicts);
        }
        if (plan.Entries.Count == 0)
        {
            return new ChangesetUpdateScheduledResult
            {
                Changeset = await ChangesetViews.BuildAsync(ctx, changeset, ct).ConfigureAwait(false),
                PublishAt = publishAt,
                Updated = false,
                Warnings = [new WriteWarning("nothingNewer", null, "No shared draft of the selected entries has changes newer than what is scheduled; nothing changed.")],
            };
        }

        // Taking content in is an edit: record the author (and drop an approval after the write when it was reopened as
        // approved). The new content changes the hash, so where approval is required the changeset leaves the schedule.
        changeset = await ChangesetRules.ForWriteAsync(ctx, changeset, ct).ConfigureAwait(false);
        var subject = await ChangesetReviews.SubjectAsync(ctx, changeset, ctx.Actor, ct).ConfigureAwait(false);
        var approvalRequired = ctx.Approvals.Requires(subject) is not null;
        FutureState? oldTimeline = null;
        if (approvalRequired)
        {
            // Leaving the schedule mustn't break a later scheduled changeset that relies on this one.
            var note = new ChangesetPublishing.GuardNote(
                "The update needs approval first, and",
                "Unschedule that changeset first: this update needs approval, so it leaves the schedule.");
            changeset = await ChangesetScheduling.UnscheduleAsync(ctx, changeset, ct, keepPublishAt: true, guardNote: note).ConfigureAwait(false);
            // Back to approved when an old approval still counts of the old content, so the write below drops it.
            changeset = await ChangesetRules.ForWriteAsync(ctx, changeset, ct).ConfigureAwait(false);
        }
        else
        {
            // Judge later scheduled changesets against the timeline with the old content, so one that depends on this
            // changeset is no obstacle unless the new content breaks it.
            oldTimeline = await OldTimelineAsync(ctx, changeset, publishAt, ct).ConfigureAwait(false);
        }

        await TakeSharedAsync(ctx, changeset, plan, ct).ConfigureAwait(false);

        if (approvalRequired)
        {
            // The edit drops an old approval and moves it to in_review, with the wish kept in publish_at.
            await ChangesetReviews.FlushWritesAsync(ctx, ct).ConfigureAwait(false);
            changeset = await ctx.Content.GetChangesetAsync(changeset.Id, ct).ConfigureAwait(false) ?? throw ChangesetAccess.Unknown(changeset.Id);
            // Validate the new content at the time it was scheduled for (even though it leaves the schedule now).
            await ChangesetScheduling.ValidateScheduleAsync(ctx, changeset, publishAt, null, ct, checkApproval: false, guardLater: false).ConfigureAwait(false);
            ctx.ChangedPublishedState = true;
            var reviewing = await ChangesetScheduling.RequestReviewAsync(ctx, changeset, null, ct, validate: false).ConfigureAwait(false);
            var wanted = publishAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
            return new ChangesetUpdateScheduledResult
            {
                Changeset = await ChangesetViews.BuildAsync(ctx, reviewing, ct).ConfigureAwait(false),
                PublishAt = publishAt,
                Updated = true,
                ApprovalRequired = true,
                Warnings = [new WriteWarning("approvalRequired", null,
                    $"The new content needs a person's approval: the changeset is in review for {wanted}, and isn't scheduled until it is approved and scheduled again.")],
            };
        }

        var hash = await ChangesetScheduling.ValidateScheduleAsync(ctx, changeset, publishAt, null, ct, checkApproval: false, guardBaseline: oldTimeline).ConfigureAwait(false);
        var scheduled = await ChangesetScheduling.ApplyScheduleAsync(ctx, changeset, publishAt, hash, ct).ConfigureAwait(false);
        return new ChangesetUpdateScheduledResult
        {
            Changeset = scheduled.Changeset,
            PublishAt = publishAt,
            Updated = true,
            Warnings = scheduled.Warnings,
        };
    }

    /// <summary>The future state this changeset leaves as it was before the update, for comparing later scheduled changesets.</summary>
    private static async ValueTask<FutureState> OldTimelineAsync(OperationContext ctx, ChangesetRow changeset, DateTimeOffset publishAt, CancellationToken ct)
    {
        var (before, _) = await ChangesetPublishing.StateBeforeAsync(ctx, (publishAt, changeset.Id), changeset.Id, ct).ConfigureAwait(false);
        var (applied, _) = await ChangesetPublishing.SimulateAsync(ctx, changeset, before, ct).ConfigureAwait(false);
        return applied ?? before;
    }

    private static List<Guid> SelectEntries(UpdateScheduledChangeset op, IReadOnlyList<Guid> ids)
    {
        if (op.Entries is null)
        {
            return [.. ids];
        }
        if (op.Entries.Count == 0)
        {
            throw Fail.Usage(UsageReason.BadInput, "'entries' can't be empty.", "Leave 'entries' out to update every entry of the changeset.",
                [new ProblemError("/entries", "badInput", "at least one entry")]);
        }
        var all = ids.ToHashSet();
        var selected = new List<Guid>();
        for (var i = 0; i < op.Entries.Count; i++)
        {
            var id = op.Entries[i];
            if (!all.Contains(id))
            {
                throw Fail.Usage(UsageReason.BadInput, $"The changeset has no entry '{id}'.", "Name entries the changeset has, or leave 'entries' out for all of them.",
                    [new ProblemError($"/entries/{i}", "badInput", "not in the changeset")]);
            }
            if (!selected.Contains(id))
            {
                selected.Add(id);
            }
        }
        return selected;
    }

    private sealed record ConflictInfo(Guid Entry, string? Locale, string Field, string Detail, JsonNode? Shared, JsonNode? Changeset);

    private sealed record PartTake(PartState Part, DraftRow Shared, DraftRow? ChangesetDraft, JsonObject? MergedView, JsonObject? MergedBases,
        IReadOnlyList<string> ViewChanged, JsonObject? UnknownChangedValues = null);

    private sealed record EntryTakes(Guid EntryId, LoadedEntry Loaded, IReadOnlyList<PartTake> Parts);

    private sealed class TakePlan
    {
        public List<EntryTakes> Entries { get; } = [];

        public List<ConflictInfo> Conflicts { get; } = [];
    }

    /// <summary>
    /// Works out which parts of the selected entries have a shared draft newer than the changeset's content for them, and
    /// their merged content: a shared draft replaces the part where the changeset has no draft, and merges field by field
    /// where it has one, with a conflict marker on a field both changed to different values. Changeset drafts are already
    /// loaded in the changeset's layer with their shared drafts beside them. Fields the running schema doesn't know are
    /// carried with the same rules and reach the changeset. Reads nothing.
    /// </summary>
    private static TakePlan PlanTakes(OperationContext ctx, IReadOnlyDictionary<Guid, LoadedEntry> loaded, IReadOnlyList<Guid> selected, IReadOnlyList<ChangeRow> changes)
    {
        var plan = new TakePlan();
        foreach (var id in selected.Order())
        {
            if (!loaded.TryGetValue(id, out var entry))
            {
                continue;
            }
            var takes = new List<PartTake>();
            foreach (var part in entry.AllParts.OrderBy(p => p.Locale, StringComparer.Ordinal))
            {
                if (part.SharedInChangeset is not { } shared || (shared.ChangedFields.Count == 0 && shared.Conflicts.Count == 0))
                {
                    continue;
                }
                var locale = part.IsInvariant ? null : part.Locale;
                foreach (var marker in shared.Conflicts.OfType<JsonObject>())
                {
                    if ((string?)marker["field"] is { } field)
                    {
                        plan.Conflicts.Add(new ConflictInfo(id, locale, field, "the shared draft has an unresolved conflict", null, null));
                    }
                }
                if (part.Draft is { } draft)
                {
                    foreach (var marker in draft.Conflicts.OfType<JsonObject>())
                    {
                        if ((string?)marker["field"] is { } field)
                        {
                            plan.Conflicts.Add(new ConflictInfo(id, locale, field, "the changeset has an unresolved conflict", null, null));
                        }
                    }
                    if (plan.Conflicts.Any(c => c.Entry == id && c.Locale == locale))
                    {
                        continue;
                    }
                    var baseFields = part.BaseFields;
                    var baseRaw = part.Schema.Carry(baseFields, part.Base?.Data);
                    var sharedRaw = Drafts.Overlay(baseRaw, shared.Data, shared.ChangedFields);
                    var sharedView = part.Schema.Upgrade(sharedRaw);
                    var draftFields = part.Schema.Upgrade(draft.Data);
                    var draftRaw = part.RawCurrent;
                    // A three-way merge of the changeset's draft over the published base with the shared draft's changes over it.
                    var rebase = Conflicts.Rebase(part.Schema, draftFields, draft.ChangedFields, draft.Bases, draft.Conflicts, baseFields, sharedView,
                        part.Published?.Id ?? part.LastPublished?.Id, ctx.Now);
                    foreach (var field in rebase.Conflicted)
                    {
                        plan.Conflicts.Add(new ConflictInfo(id, locale, field, "the shared draft and the changeset changed it to different values",
                            sharedView[field]?.DeepClone(), draftFields[field]?.DeepClone()));
                    }
                    if (rebase.Conflicted.Count > 0)
                    {
                        continue;
                    }
                    // Unknown top-level fields are opaque here: merge them by the same three-way rule.
                    var unknownChanged = new List<string>();
                    var unknownViewChanged = new List<string>();
                    var unknownValues = new JsonObject();
                    var unknownConflict = false;
                    var unknownKeys = new SortedSet<string>(StringComparer.Ordinal);
                    foreach (var key in baseRaw.Select(p => p.Key).Concat(sharedRaw.Select(p => p.Key)).Concat(draftRaw.Select(p => p.Key))
                        .Concat(shared.ChangedFields).Concat(draft.ChangedFields))
                    {
                        if (part.Schema.Type.IsUnknownKey(key))
                        {
                            unknownKeys.Add(key);
                        }
                    }
                    foreach (var key in unknownKeys)
                    {
                        var baseHas = baseRaw.TryGetPropertyValue(key, out var baseValue);
                        var sharedHas = sharedRaw.TryGetPropertyValue(key, out var sharedValue);
                        var draftHas = draftRaw.TryGetPropertyValue(key, out var draftValue);
                        var sharedChanged = shared.ChangedFields.Contains(key, StringComparer.Ordinal);
                        var draftChanged = draft.ChangedFields.Contains(key, StringComparer.Ordinal);
                        JsonNode? merged;
                        if (sharedChanged && draftChanged)
                        {
                            if (!JsonNode.DeepEquals(sharedValue, draftValue))
                            {
                                plan.Conflicts.Add(new ConflictInfo(id, locale, key, "the shared draft and the changeset changed it to different values",
                                    sharedValue?.DeepClone(), draftValue?.DeepClone()));
                                unknownConflict = true;
                                continue;
                            }
                            merged = sharedValue?.DeepClone();
                        }
                        else if (sharedChanged)
                        {
                            merged = sharedValue?.DeepClone();
                        }
                        else if (draftChanged)
                        {
                            merged = draftValue?.DeepClone();
                        }
                        else
                        {
                            merged = baseValue?.DeepClone();
                        }
                        var mergedHas = baseHas || sharedHas || draftHas || sharedChanged || draftChanged;
                        if (mergedHas != baseHas || (mergedHas && !JsonNode.DeepEquals(merged, baseValue)))
                        {
                            unknownChanged.Add(key);
                            unknownValues[key] = merged?.DeepClone();
                        }
                        if (mergedHas != draftHas || (mergedHas && !JsonNode.DeepEquals(merged, draftValue)))
                        {
                            unknownViewChanged.Add(key);
                        }
                    }
                    if (unknownConflict)
                    {
                        continue;
                    }
                    var combined = part.Schema.Upgrade(Drafts.Overlay(sharedView, draft.Data,
                        rebase.ChangedFields.Where(f => part.Schema.FindField(f) is not null)));
                    var knownViewChanged = part.Schema.ChangedFields(combined, part.CurrentFields);
                    var viewChanged = knownViewChanged.Concat(unknownViewChanged).Distinct(StringComparer.Ordinal).ToList();
                    if (viewChanged.Count == 0)
                    {
                        continue;
                    }
                    Forking.EnsureNotTakenDown(part, changes);
                    var mergedChanged = part.Schema.ChangedFields(combined, baseFields);
                    var bases = new JsonObject();
                    foreach (var field in mergedChanged)
                    {
                        var fromChangeset = rebase.ChangedFields.Contains(field, StringComparer.Ordinal);
                        var b = fromChangeset ? rebase.Bases[field] : shared.Bases[field];
                        bases[field] = b?.DeepClone() ?? (JsonNode?)(part.Base?.Id.ToString());
                    }
                    foreach (var field in unknownChanged)
                    {
                        var fromChangesetOnly = draft.ChangedFields.Contains(field, StringComparer.Ordinal) && !shared.ChangedFields.Contains(field, StringComparer.Ordinal);
                        var b = fromChangesetOnly ? draft.Bases[field] : shared.Bases[field] ?? draft.Bases[field];
                        bases[field] = b?.DeepClone() ?? (JsonNode?)(part.Base?.Id.ToString());
                    }
                    takes.Add(new PartTake(part, shared, draft, combined, bases, viewChanged, unknownValues));
                }
                else
                {
                    if (plan.Conflicts.Any(c => c.Entry == id && c.Locale == locale))
                    {
                        continue;
                    }
                    Forking.EnsureNotTakenDown(part, changes);
                    takes.Add(new PartTake(part, shared, null, null, null, []));
                }
            }
            if (takes.Count > 0)
            {
                plan.Entries.Add(new EntryTakes(id, entry, takes));
            }
        }
        return plan;
    }

    private static ProblemException Conflict(IReadOnlyList<ConflictInfo> conflicts)
    {
        var names = conflicts.Select(c => $"'{c.Field}'" + (c.Locale is null ? "" : $" ({c.Locale})") + $" of '{c.Entry}'").Distinct().ToList();
        var fields = new JsonArray();
        foreach (var c in conflicts)
        {
            fields.Add((JsonNode)new JsonObject
            {
                ["entry"] = c.Entry.ToString(),
                ["locale"] = c.Locale,
                ["field"] = c.Field,
                ["shared"] = c.Shared?.DeepClone(),
                ["changeset"] = c.Changeset?.DeepClone(),
            });
        }
        return Fail.Conflict(ConflictReason.FieldConflict,
            $"{string.Join(", ", names)}: {conflicts[0].Detail}.",
            "Resolve the conflict in the changeset or the shared draft first, then update what is scheduled again.",
            [.. conflicts.Select(c => new ProblemError("/fields/" + c.Field, "fieldConflict", c.Detail) { Entry = c.Entry, Locale = c.Locale })],
            new JsonObject { ["fields"] = fields });
    }

    /// <summary>
    /// Writes the taken shared drafts into the changeset's drafts and discards them, with their checkpoints, references and
    /// projected documents: the same writes as moving a shared draft into a changeset, plus the merge into an existing draft.
    /// </summary>
    private static async ValueTask TakeSharedAsync(OperationContext ctx, ChangesetRow changeset, TakePlan plan, CancellationToken ct)
    {
        foreach (var group in plan.Entries.OrderBy(e => e.EntryId))
        {
            var loaded = group.Loaded;
            // The shared drafts thrown away take a revision of their own, before the changeset's: a revision belongs to one
            // layer, and an entry's events are in the order of its revisions.
            var discardRevision = await ctx.Content.NextRevisionAsync(group.EntryId, ct).ConfigureAwait(false);
            var draftRevision = await ctx.Content.NextRevisionAsync(group.EntryId, ct).ConfigureAwait(false);
            var forked = new List<string?>();
            var merged = new List<(PartState Part, DraftRow Draft, IReadOnlyList<string> ViewChanged)>();
            var discarded = new List<(PartState Part, DraftRow Shared)>();
            foreach (var take in group.Parts.OrderBy(p => p.Part.Locale, StringComparer.Ordinal))
            {
                var part = take.Part;
                if (take.ChangesetDraft is null)
                {
                    var forkedState = Forking.Fork(ctx, part, Forking.FromShared, draftRevision, out _);
                    await Forking.WriteForkAsync(ctx, forkedState, ct).ConfigureAwait(false);
                    loaded = loaded.WithPart(forkedState);
                    forked.Add(part.IsInvariant ? null : part.Locale);
                }
                else
                {
                    // The merge path uses SaveDraftAsync's own unknown-key carry: give the working draft the merged unknown
                    // values so its raw current view carries them, just as a draft forked from the shared draft does.
                    var data = (JsonObject)take.ChangesetDraft.Data.DeepClone();
                    var unknownChanged = new List<string>();
                    if (take.UnknownChangedValues is { } unknownValues)
                    {
                        foreach (var (key, value) in unknownValues)
                        {
                            data[key] = value?.DeepClone();
                            unknownChanged.Add(key);
                        }
                    }
                    var working = part with
                    {
                        Draft = take.ChangesetDraft with
                        {
                            Data = data,
                            ChangedFields = unknownChanged,
                            Bases = (JsonObject)take.MergedBases!.DeepClone(),
                            Conflicts = [],
                        },
                    };
                    var draft = await EntryWrites.SaveDraftAsync(ctx, working, take.MergedView!, loaded.CurrentParent, draftRevision, ct, take.ViewChanged, autosave: true)
                        .ConfigureAwait(false) ?? throw new InvalidOperationException("A changeset draft stays after a write.");
                    var updated = part with { Draft = draft };
                    loaded = loaded.WithPart(updated);
                    merged.Add((updated, draft, take.ViewChanged));
                }
                discarded.Add((part, take.Shared));
            }

            // The shared drafts leave, checkpointed so their work stays in the history.
            foreach (var (part, shared) in discarded)
            {
                if (shared.ChangedFields.Count > 0)
                {
                    var checkpoint = await Checkpoints.WriteAsync(ctx, part with { Layer = null, Draft = shared, SharedInChangeset = null }, CheckpointReasons.Discard,
                        $"Moved into the changeset {changeset.Id}", loaded.SharedParent, ctx.Actor.ToRef(), ctx.Now, ct).ConfigureAwait(false);
                    ctx.Emit(EventTypes.EntryCheckpointSaved, group.EntryId, null,
                        new CheckpointSavedPayload(part.IsInvariant ? null : part.Locale, checkpoint.Id, checkpoint.Number, checkpoint.Reason!, checkpoint.Note),
                        AroniaJson.Context.CheckpointSavedPayload);
                }
                await DraftDiscards.DiscardSharedAsync(ctx, part, shared, discardRevision, ct).ConfigureAwait(false);
            }
            // Events of the changeset's drafts after the shared drafts' events, in revision order.
            if (forked.Count > 0)
            {
                ctx.Emit(EventTypes.ChangesetEntryAdded, group.EntryId, changeset.Id, new ChangesetEntryPayload(group.EntryId, forked, Forking.FromShared) { Revision = draftRevision },
                    AroniaJson.Context.ChangesetEntryPayload);
            }
            foreach (var (part, draft, viewChanged) in merged)
            {
                EntryWrites.EmitDraftSaved(ctx, group.EntryId, part, draftRevision, draft.ChangedFields, viewChanged);
            }

            var entryChanges = await ctx.Content.GetEntryChangesAsync(group.EntryId, ct).ConfigureAwait(false);
            await DraftProjection.ProjectLayerAsync(ctx, loaded, entryChanges, ct).ConfigureAwait(false);
            await DraftProjection.RefreshAsync(ctx, group.EntryId, ct).ConfigureAwait(false);
        }
    }
}
