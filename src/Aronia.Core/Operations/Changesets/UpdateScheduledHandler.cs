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
/// <c>changesets.updateScheduled</c>: takes the selected entries' shared drafts that differ into the changeset, validates
/// it as scheduling does and keeps it scheduled for the same time, in one transaction. Shared changed fields win over
/// the changeset's; by default only the parts the changeset already has are taken in, and <c>locales</c> names the
/// parts to take in. Where approval is required, stops before scheduling and asks for a review instead, keeping the
/// time as the wish.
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
        if (op.Locales is { Count: 0 })
        {
            throw Fail.Usage(UsageReason.BadInput, "'locales' can't be empty.", "Leave 'locales' out to update the parts the changeset already has.",
                [new ProblemError("/locales", "badInput", "at least one locale")]);
        }

        var (ids, _) = await ctx.Content.ListChangesetEntriesAsync(changeset.Id, null, int.MaxValue, ct).ConfigureAwait(false);
        var selected = SelectEntries(op, ids);
        await ctx.Content.LockEntriesAsync([.. ids], ct).ConfigureAwait(false);
        var inputs = await ctx.Content.GetEntryInputsAsync(ids, ct).ConfigureAwait(false);
        var loaded = new Dictionary<Guid, LoadedEntry>();
        foreach (var id in ids)
        {
            loaded[id] = inputs.TryGetValue(id, out var input)
                ? EntryLoader.Load(ctx, input, changeset.Id)
                : throw Fail.NotFound(NotFoundReason.Entry, $"There is no entry '{id}'.");
        }

        // Only the parts chosen for this update need the actor's rights, so a locale-limited grant can update its own language.
        await RequireTakeLimitsAsync(ctx, loaded, selected, op.Locales, ct).ConfigureAwait(false);

        var changes = await ctx.Content.GetChangesAsync(changeset.Id, ct).ConfigureAwait(false);
        var plan = PlanTakes(ctx, loaded, selected, changes, op.Locales, op.Entries is not null);
        if (plan.Conflicts.Count > 0)
        {
            throw Conflict(plan.Conflicts);
        }
        if (plan.Entries.Count == 0)
        {
            var warnings = new List<WriteWarning>(plan.Warnings);
            if (warnings.Count == 0)
            {
                warnings.Add(new WriteWarning("nothingToTake", null, "No shared draft of the selected entries differs from what is scheduled; nothing changed."));
            }
            return new ChangesetUpdateScheduledResult
            {
                Changeset = await ChangesetViews.BuildAsync(ctx, changeset, ct).ConfigureAwait(false),
                PublishAt = publishAt,
                Updated = false,
                Warnings = warnings,
            };
        }
        var taken = plan.Entries
            .SelectMany(e => e.Parts.Select(p => new ChangesetUpdateScheduledTaken(e.EntryId, p.Part.IsInvariant ? null : p.Part.Locale, p.Taken, p.Replaced)))
            .ToList();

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
            changeset = await ChangesetScheduling.UnscheduleAsync(ctx, changeset, ct, keepPublishAt: true, guardNote: note, checkLimits: false).ConfigureAwait(false);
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
            await ChangesetScheduling.ValidateScheduleAsync(ctx, changeset, publishAt, null, ct, checkApproval: false, guardLater: false, checkLimits: false).ConfigureAwait(false);
            ctx.ChangedPublishedState = true;
            var reviewing = await ChangesetScheduling.RequestReviewAsync(ctx, changeset, null, ct, validate: false).ConfigureAwait(false);
            var wanted = publishAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
            return new ChangesetUpdateScheduledResult
            {
                Changeset = await ChangesetViews.BuildAsync(ctx, reviewing, ct).ConfigureAwait(false),
                PublishAt = publishAt,
                Updated = true,
                ApprovalRequired = true,
                Taken = taken,
                Warnings = [.. plan.Warnings, new WriteWarning("approvalRequired", null,
                    $"The new content needs a person's approval: the changeset is in review for {wanted}, and isn't scheduled until it is approved and scheduled again.")],
            };
        }

        var hash = await ChangesetScheduling.ValidateScheduleAsync(ctx, changeset, publishAt, null, ct, checkApproval: false, guardBaseline: oldTimeline, checkLimits: false).ConfigureAwait(false);
        var scheduled = await ChangesetScheduling.ApplyScheduleAsync(ctx, changeset, publishAt, hash, ct).ConfigureAwait(false);
        return new ChangesetUpdateScheduledResult
        {
            Changeset = scheduled.Changeset,
            PublishAt = publishAt,
            Updated = true,
            Taken = taken,
            Warnings = [.. plan.Warnings, .. scheduled.Warnings],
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

    private static string PartName(PartState part) => part.IsInvariant ? "invariant" : part.Locale;

    private static IReadOnlySet<string>? RequestedLocales(OperationContext ctx, LoadedEntry entry, IReadOnlyList<string>? locales)
    {
        if (locales is null)
        {
            return null;
        }
        var requested = new HashSet<string>(StringComparer.Ordinal);
        foreach (var locale in locales)
        {
            if (locale == "invariant")
            {
                requested.Add(locale);
                continue;
            }
            if (!entry.Type.HasVariants)
            {
                throw Fail.Usage(UsageReason.BadInput, $"'{entry.Type.Key}' has no localized fields, so its only part is \"invariant\".",
                    "Use 'invariant' or leave 'locales' out.");
            }
            EntryLoader.CheckLocale(ctx.Schema, entry.Entry.SiteId, locale);
            requested.Add(locale);
        }
        return requested;
    }

    private static bool IsAllowed(PartState part, IReadOnlySet<string>? requested) =>
        requested is not null ? requested.Contains(PartName(part)) : part.Draft is not null;

    /// <summary>
    /// Grant limits for the parts this update writes: the taken parts' locales (and the invariant part), not the whole changeset.
    /// A refusal names the language.
    /// </summary>
    private static async ValueTask RequireTakeLimitsAsync(OperationContext ctx, IReadOnlyDictionary<Guid, LoadedEntry> loaded, IReadOnlyList<Guid> selected,
        IReadOnlyList<string>? locales, CancellationToken ct)
    {
        foreach (var id in selected.Order())
        {
            var entry = loaded[id];
            var requested = RequestedLocales(ctx, entry, locales);
            if (EntryLimits.Unlimited(ctx))
            {
                continue;
            }
            foreach (var part in entry.AllParts.OrderBy(p => p.Locale, StringComparer.Ordinal))
            {
                if (!IsAllowed(part, requested))
                {
                    continue;
                }
                var place = await EntryLimits.PlaceAsync(ctx, entry, [EntryLimits.LocaleOf(part.Locale)], ct).ConfigureAwait(false);
                if (ctx.Policy.AuthorizeEntries(ctx.Actor, ctx.Operation, ctx.LimitPermissions, [place]) is { } refusal)
                {
                    var language = PartName(part);
                    throw new ProblemException(refusal with
                    {
                        Detail = $"{refusal.Detail} The language is '{language}'.",
                        Errors = [.. refusal.Errors.Select(e => e with { Message = $"{e.Message} (language '{language}')" })],
                    });
                }
            }
        }
    }

    private sealed record ConflictInfo(Guid Entry, string? Locale, string Field, string Detail);

    private sealed record PartTake(PartState Part, DraftRow Shared, DraftRow? ChangesetDraft, JsonObject MergedRaw, JsonObject MergedBases,
        IReadOnlyList<string> ViewChanged, IReadOnlyList<string> Taken, IReadOnlyList<string> Replaced, IReadOnlyList<string> UnknownChanged);

    private sealed record EntryTakes(Guid EntryId, LoadedEntry Loaded, IReadOnlyList<PartTake> Parts);

    private sealed class TakePlan
    {
        public List<EntryTakes> Entries { get; } = [];

        public List<ConflictInfo> Conflicts { get; } = [];

        public List<WriteWarning> Warnings { get; } = [];
    }

    /// <summary>
    /// Works out the parts to take in: shared draft fields that differ from the changeset's are overlaid on it, shared
    /// changed fields winning, with the language selection's default (parts the changeset already drafts) or its named
    /// <c>locales</c>. Existing conflict markers still refuse. Reads nothing.
    /// </summary>
    private static TakePlan PlanTakes(OperationContext ctx, IReadOnlyDictionary<Guid, LoadedEntry> loaded, IReadOnlyList<Guid> selected,
        IReadOnlyList<ChangeRow> changes, IReadOnlyList<string>? locales, bool entriesNamed)
    {
        var plan = new TakePlan();
        foreach (var id in selected.Order())
        {
            var entry = loaded[id];
            var requested = RequestedLocales(ctx, entry, locales);
            var takes = new List<PartTake>();
            foreach (var part in entry.AllParts.OrderBy(p => p.Locale, StringComparer.Ordinal))
            {
                if (part.SharedInChangeset is not { } shared || (shared.ChangedFields.Count == 0 && shared.Conflicts.Count == 0))
                {
                    continue;
                }
                var locale = part.IsInvariant ? null : part.Locale;
                var allowed = IsAllowed(part, requested);
                var draft = part.Draft;
                var mergedRaw = (JsonObject)part.RawCurrent.DeepClone();
                foreach (var field in shared.ChangedFields)
                {
                    mergedRaw[field] = shared.Data[field]?.DeepClone();
                }
                var mergedKnown = part.Schema.Upgrade(mergedRaw);
                var knownViewChanged = part.Schema.ChangedFields(mergedKnown, part.CurrentFields);
                var unknownKeys = new SortedSet<string>(StringComparer.Ordinal);
                foreach (var key in mergedRaw.Select(p => p.Key).Concat(part.RawCurrent.Select(p => p.Key)))
                {
                    if (part.Schema.Type.IsUnknownKey(key))
                    {
                        unknownKeys.Add(key);
                    }
                }
                var unknownViewChanged = unknownKeys.Where(k => mergedRaw.ContainsKey(k) != part.RawCurrent.ContainsKey(k)
                    || !JsonNode.DeepEquals(mergedRaw[k], part.RawCurrent[k])).ToList();
                var viewChanged = knownViewChanged.Concat(unknownViewChanged).Distinct(StringComparer.Ordinal).ToList();
                if (viewChanged.Count == 0 && shared.Conflicts.Count == 0)
                {
                    continue;
                }

                // A shared draft of an entry the changeset takes down: skipped with a warning unless the entry was named.
                var down = changes.FirstOrDefault(c => c.EntryId == id &&
                    (c.Kind == ChangeKinds.Delete || (c.Kind == ChangeKinds.Unpublish && (c.Locale is null || c.Locale == part.Locale))));
                if (down is not null)
                {
                    if (entriesNamed)
                    {
                        throw Fail.Usage(UsageReason.BadInput,
                            $"The changeset takes the entry '{id}' down, so its shared draft for '{PartName(part)}' can't be taken in.",
                            "Remove that change from the changeset (changesets.removeEntry), or use another changeset.",
                            [new ProblemError($"/entries/{id}", "badInput", "The changeset takes the entry down")]);
                    }
                    plan.Warnings.Add(new WriteWarning("takenDownLeftOut", null,
                        $"The changeset takes the entry '{id}' down, so its shared draft for '{PartName(part)}' was left out."));
                    continue;
                }

                if (!allowed)
                {
                    if (viewChanged.Count > 0 || shared.Conflicts.Count > 0)
                    {
                        plan.Warnings.Add(new WriteWarning("localeLeftOut", null,
                            $"The shared draft of entry '{id}' for '{PartName(part)}' differs from the changeset's, so it was left out. Name it in 'locales' to take it in."));
                    }
                    continue;
                }

                var markerConflict = false;
                foreach (var marker in shared.Conflicts.OfType<JsonObject>())
                {
                    if ((string?)marker["field"] is { } field)
                    {
                        plan.Conflicts.Add(new ConflictInfo(id, locale, field, "the shared draft has an unresolved conflict"));
                        markerConflict = true;
                    }
                }
                if (draft is not null)
                {
                    foreach (var marker in draft.Conflicts.OfType<JsonObject>())
                    {
                        if ((string?)marker["field"] is { } field)
                        {
                            plan.Conflicts.Add(new ConflictInfo(id, locale, field, "the changeset has an unresolved conflict"));
                            markerConflict = true;
                        }
                    }
                }
                if (markerConflict || viewChanged.Count == 0)
                {
                    continue;
                }

                var baseFields = part.BaseFields;
                var baseRaw = part.Schema.Carry(baseFields, part.Base?.Data);
                var knownChanged = part.Schema.ChangedFields(mergedKnown, baseFields);
                var unknownChanged = new SortedSet<string>(StringComparer.Ordinal);
                foreach (var key in mergedRaw.Select(p => p.Key).Concat(baseRaw.Select(p => p.Key)))
                {
                    if (part.Schema.Type.IsUnknownKey(key)
                        && (mergedRaw.ContainsKey(key) != baseRaw.ContainsKey(key) || !JsonNode.DeepEquals(mergedRaw[key], baseRaw[key])))
                    {
                        unknownChanged.Add(key);
                    }
                }
                var bases = new JsonObject();
                foreach (var field in knownChanged.Concat(unknownChanged))
                {
                    JsonNode? b = shared.ChangedFields.Contains(field, StringComparer.Ordinal)
                        ? shared.Bases[field]
                        : draft?.Bases[field];
                    bases[field] = b?.DeepClone() ?? (JsonNode?)part.Base?.Id.ToString();
                }
                var taken = viewChanged.Where(f => shared.ChangedFields.Contains(f, StringComparer.Ordinal)).ToList();
                var replaced = draft is null ? [] : taken.Where(f => draft.ChangedFields.Contains(f, StringComparer.Ordinal)).ToList();
                takes.Add(new PartTake(part, shared, draft, mergedRaw, bases, viewChanged, taken, replaced, [.. unknownChanged]));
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
                ["current"] = null,
                ["yours"] = null,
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
        var target = new ResolvedTarget(changeset);
        foreach (var group in plan.Entries.OrderBy(e => e.EntryId))
        {
            var loaded = group.Loaded;
            // The shared drafts thrown away take a revision of their own, before the changeset's: a revision belongs to one
            // layer, and an entry's events are in the order of its revisions.
            var discardRevision = await ctx.Content.NextRevisionAsync(group.EntryId, ct).ConfigureAwait(false);
            var draftRevision = await ctx.Content.NextRevisionAsync(group.EntryId, ct).ConfigureAwait(false);
            var forked = new List<string?>();
            var merged = new List<DraftCompletion.PartWrite>();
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
                    // The draft as it stood goes to autosave; the merged view, including the unknown fields this layer
                    // carries, is written over it. The merged bases are the ones computed for each field.
                    var writePart = part with
                    {
                        Draft = take.ChangesetDraft with
                        {
                            Bases = (JsonObject)take.MergedBases.DeepClone(),
                        },
                    };
                    merged.Add(new DraftCompletion.PartWrite(writePart, take.MergedRaw, take.ViewChanged, take.ViewChanged)
                    {
                        RowFields = take.ViewChanged,
                        UnknownChanged = take.UnknownChanged,
                        CheckpointBeforeRemoval = take.Replaced.Count > 0,
                    });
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
            foreach (var write in merged)
            {
                var saved = await DraftCompletion.SavePartAsync(ctx, target, loaded.CurrentParent, draftRevision, write, ct).ConfigureAwait(false);
                loaded = loaded.WithPart(saved);
            }

            var entryChanges = await ctx.Content.GetEntryChangesAsync(group.EntryId, ct).ConfigureAwait(false);
            await DraftProjection.ProjectLayerAsync(ctx, loaded, entryChanges, ct).ConfigureAwait(false);
            await DraftProjection.RefreshAsync(ctx, group.EntryId, ct).ConfigureAwait(false);
        }
    }
}
