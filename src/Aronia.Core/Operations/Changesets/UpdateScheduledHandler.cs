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
/// <c>changesets.updateScheduled</c>: takes in differing shared drafts of a scheduled changeset's entries (shared
/// changed fields win; default is the changeset's drafted parts, <c>locales</c> names parts), validates as scheduling
/// does and keeps the same time, in one transaction. Where approval is required it requests a review with a wish.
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
        // Updating makes the actor the scheduler of the whole changeset, so they need scheduling's rights to all of it.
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
        var plan = await PlanTakesAsync(ctx, loaded, selected, changes, op.Locales, op.Entries is not null, ct).ConfigureAwait(false);
        if (plan.Conflicts.Count > 0)
        {
            throw Conflict(plan.Conflicts);
        }
        if (plan.Entries.Count == 0)
        {
            var warnings = new List<WriteWarning>(plan.Warnings);
            if (warnings.Count == 0)
                warnings.Add(new WriteWarning("nothingToTake", null, "No shared draft has changes to take in."));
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

        // The rights and edit leases of every language taken in are checked before anything is written.
        foreach (var group in plan.Entries.Where(g => g.Loaded.Type.HasMatchedList && g.Loaded.Type.HasVariants))
        {
            var locales = group.Parts.Where(p => !p.Part.IsInvariant).Select(p => p.Part.Locale).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            await MatchedWrites.RequireEnteringAsync(ctx, group.Loaded, changeset.Id, locales, sharedLayer: true, ct).ConfigureAwait(false);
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
            try
            {
                await ChangesetScheduling.ValidateScheduleAsync(ctx, changeset, publishAt, null, ct, checkApproval: false, guardLater: false).ConfigureAwait(false);
            }
            catch (ProblemException ex) when (ex.Problem.Fix?.Operation == "changesets.removeEntry")
            {
                // The refusal rolls the update back, so the changeset is still scheduled and takes no writes.
                throw new ProblemException(ex.Problem with
                {
                    Hint = ex.Problem.Hint?.Replace(Publisher.TakeOut, Publisher.TakeOutScheduled, StringComparison.Ordinal),
                    Fix = new ProblemFix("changesets.unschedule", new JsonObject { ["changeset"] = changeset.Id.ToString() }),
                }) { Entry = ex.Entry };
            }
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

        var hash = await ChangesetScheduling.ValidateScheduleAsync(ctx, changeset, publishAt, null, ct, checkApproval: false, guardBaseline: oldTimeline).ConfigureAwait(false);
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
            return [.. ids];
        if (op.Entries.Count == 0)
            throw Fail.Usage(UsageReason.BadInput, "'entries' can't be empty.", "Leave 'entries' out to update every entry of the changeset.",
                [new ProblemError("/entries", "badInput", "at least one entry")]);
        var all = ids.ToHashSet();
        var selected = new List<Guid>();
        for (var i = 0; i < op.Entries.Count; i++)
        {
            var id = op.Entries[i];
            if (!all.Contains(id))
                throw Fail.Usage(UsageReason.BadInput, $"The changeset has no entry '{id}'.", "Name entries the changeset has, or leave 'entries' out for all of them.",
                    [new ProblemError($"/entries/{i}", "badInput", "not in the changeset")]);
            if (!selected.Contains(id))
                selected.Add(id);
        }
        return selected;
    }

    private static string PartName(PartState part) => part.IsInvariant ? "invariant" : part.Locale;

    /// <summary>The requested parts an entry can have: invariant always, a locale only where its type and site have it.</summary>
    private static HashSet<string>? RequestedLocales(OperationContext ctx, LoadedEntry entry, IReadOnlyList<string>? locales, bool strict)
    {
        if (locales is null)
            return null;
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
                if (strict)
                    throw Fail.Usage(UsageReason.BadInput, $"'{entry.Type.Key}' has no localized fields, so its only part is \"invariant\".",
                        "Use 'invariant' or leave 'locales' out.");
                continue;
            }
            if (EntryLoader.EntryLocales(ctx.Schema, entry.Entry).Contains(locale))
                requested.Add(locale);
            else if (strict)
                EntryLoader.CheckLocale(ctx.Schema, entry.Entry.SiteId, locale);
        }
        return requested;
    }

    private static bool IsAllowed(PartState part, IReadOnlySet<string>? requested) =>
        requested is not null ? requested.Contains(PartName(part)) : part.Draft is not null;

    /// <summary>
    /// Whether a warning about an entry's shared drafts may be shown: the actor may read them. Only a site limit narrows
    /// reading; a grant's other limits narrow what the actor may change.
    /// </summary>
    private static bool MayShow(OperationContext ctx, LoadedEntry entry) =>
        ctx.Actor.ReadsContent && ctx.Actor.ReadsSite(entry.Entry.SiteId);

    private sealed record ConflictInfo(Guid Entry, string? Locale, string Field, string Detail);

    private sealed record PartTake(PartState Part, JsonObject MergedRaw, JsonObject MergedBases,
        IReadOnlyList<string> ViewChanged, IReadOnlyList<string> Taken, IReadOnlyList<string> Replaced, IReadOnlyList<string> UnknownChanged);

    private sealed record EntryTakes(Guid EntryId, LoadedEntry Loaded, IReadOnlyList<PartTake> Parts,
        IReadOnlyDictionary<string, Dictionary<string, JsonObject>> BringBack,
        IReadOnlyDictionary<string, JsonArray> BringBackTemplates,
        IReadOnlyDictionary<string, HashSet<string>> RemovedByShared);

    private sealed record TakePlan(List<EntryTakes> Entries, List<ConflictInfo> Conflicts, List<WriteWarning> Warnings);

    /// <summary>Overlays differing shared draft fields (shared wins), for the changeset's drafted parts or named locales; existing conflict markers refuse. For an entry with a matched list and languages, taking in one language's shared draft takes in every language's shared draft together.</summary>
    private static async ValueTask<TakePlan> PlanTakesAsync(OperationContext ctx, IReadOnlyDictionary<Guid, LoadedEntry> loaded, IReadOnlyList<Guid> selected,
        IReadOnlyList<ChangeRow> changes, IReadOnlyList<string>? locales, bool entriesNamed, CancellationToken ct)
    {
        var plan = new TakePlan([], [], []);
        var withheld = false;
        var selectedEntries = selected.Order().Select(id => loaded[id]).ToList();
        if (locales is not null && !entriesNamed && selectedEntries.Count > 0)
        {
            foreach (var locale in locales.Distinct(StringComparer.Ordinal))
            {
                if (locale != "invariant" && !selectedEntries.Any(e => e.Type.HasVariants && EntryLoader.EntryLocales(ctx.Schema, e.Entry).Contains(locale)))
                {
                    var all = selectedEntries.Where(e => e.Type.HasVariants).SelectMany(e => EntryLoader.EntryLocales(ctx.Schema, e.Entry))
                        .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Append("invariant");
                    throw Fail.Usage(UsageReason.BadInput, $"No selected entry can have the locale '{locale}'.", $"Use one of: {string.Join(", ", all)}.",
                        [new ProblemError("/locales", "badInput", $"no selected entry has '{locale}'")]);
                }
            }
        }
        foreach (var id in selected.Order())
        {
            var entry = loaded[id];
            var requested = RequestedLocales(ctx, entry, locales, strict: entriesNamed);
            var candidates = new List<(PartState Part, DraftRow Shared, ChangeRow? Down)>();
            foreach (var part in entry.AllParts.OrderBy(p => p.Locale, StringComparer.Ordinal))
            {
                if (part.SharedInChangeset is not { } shared || (shared.ChangedFields.Count == 0 && shared.Conflicts.Count == 0))
                    continue;
                var down = changes.FirstOrDefault(c => c.EntryId == id &&
                    (c.Kind == ChangeKinds.Delete || (c.Kind == ChangeKinds.Unpublish && (c.Locale is null || c.Locale == part.Locale))));
                candidates.Add((part, shared, down));
            }
            // Rule 1: when one language's shared draft is taken in, every language with a shared draft is too.
            var bringsLanguages = !ctx.MatchedCarryDisabled && entry.Type.HasMatchedList && entry.Type.HasVariants &&
                candidates.Any(c => c.Down is null && !c.Part.IsInvariant && IsAllowed(c.Part, requested));
            // Which items come back: all taken shared drafts together decide, before any merge or carry, the items
            // they changed that the changeset removed. A language that lacks such an item gets it from its shared
            // draft if that has it, else its published version, else empty, at the item's place.
            var bringBack = new Dictionary<string, Dictionary<string, JsonObject>>(StringComparer.Ordinal);
            var bringBackTemplates = new Dictionary<string, JsonArray>(StringComparer.Ordinal);
            var matchedFields = entry.Type.Fields.Where(f => f.IsMatchedList(MatchedContext.Entry)).ToList();
            var storedBases = !ctx.MatchedCarryDisabled && matchedFields.Count > 0 && entry.Type.HasVariants
                ? await MatchedWrites.BaseFieldsAsync(ctx, entry, [.. entry.Variants.Values], matchedFields, ct).ConfigureAwait(false)
                : new Dictionary<string, JsonObject>();
            if (!ctx.MatchedCarryDisabled && entry.Type.HasMatchedList && entry.Type.HasVariants)
            {
                var takenShared = candidates.Where(c => !c.Part.IsInvariant && c.Down is null &&
                    (IsAllowed(c.Part, requested) || bringsLanguages) && c.Shared.Conflicts.Count == 0 && (c.Part.Draft?.Conflicts.Count ?? 0) == 0).ToList();
                if (takenShared.Count > 0)
                {
                    var removed = matchedFields.ToDictionary(f => f.Key, _ => new HashSet<string>(StringComparer.Ordinal), StringComparer.Ordinal);
                    foreach (var part in entry.Variants.Values.Where(p => p.Draft is not null).OrderBy(p => p.Locale, StringComparer.Ordinal))
                    {
                        var baseFields = storedBases[part.Locale];
                        foreach (var field in matchedFields)
                        {
                            var beforeKeys = new HashSet<string>(StringComparer.Ordinal);
                            MatchedLists.CollectKeys(ctx.Schema, field, MatchedContext.Entry, baseFields[field.Key] as JsonArray, beforeKeys);
                            var nowKeys = new HashSet<string>(StringComparer.Ordinal);
                            MatchedLists.CollectKeys(ctx.Schema, field, MatchedContext.Entry, part.CurrentFields[field.Key] as JsonArray, nowKeys);
                            foreach (var key in beforeKeys.Where(k => !nowKeys.Contains(k)))
                            {
                                removed[field.Key].Add(key);
                            }
                        }
                    }
                    foreach (var (part, shared, _) in takenShared)
                    {
                        var sharedView = part.Schema.Upgrade(shared.Data);
                        var baseFields = storedBases[part.Locale];
                        var neverPublished = part.Published is null && part.LastPublished is null;
                        foreach (var field in matchedFields)
                        {
                            var sharedList = sharedView[field.Key] as JsonArray;
                            if (sharedList is not null && !bringBackTemplates.ContainsKey(field.Key))
                            {
                                bringBackTemplates[field.Key] = (JsonArray)sharedList.DeepClone();
                            }
                            if (removed[field.Key].Count == 0)
                            {
                                continue;
                            }
                            if (!bringBack.TryGetValue(field.Key, out var items))
                            {
                                bringBack[field.Key] = items = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
                            }
                            var ownBase = baseFields[field.Key] as JsonArray;
                            var changed = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
                            MatchedLists.CollectBringBack(ctx.Schema, field, MatchedContext.Entry,
                                ownBase, sharedList, removed[field.Key], changed, ignoreTexts: neverPublished);
                            if (changed.Count == 0)
                            {
                                continue;
                            }
                            // What a publish of another language carried into this draft is nobody's edit here.
                            var edited = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
                            MatchedLists.CollectBringBack(ctx.Schema, field, MatchedContext.Entry,
                                MatchedWrites.WithPublishedCarries(ctx, entry, part, field, ownBase), sharedList, removed[field.Key], edited,
                                ignoreTexts: neverPublished);
                            foreach (var (key, item) in changed.Where(c => edited.ContainsKey(c.Key)))
                            {
                                items.TryAdd(key, item);
                            }
                        }
                    }
                    foreach (var empty in bringBack.Where(p => p.Value.Count == 0).Select(p => p.Key).ToList())
                    {
                        bringBack.Remove(empty);
                    }
                }
            }
            var takes = new List<PartTake>();
            var companions = new List<string>();
            var invariantTaken = false;
            foreach (var (part, shared, down) in candidates)
            {
                var locale = part.IsInvariant ? null : part.Locale;
                var allowed = IsAllowed(part, requested);
                var draft = part.Draft;
                var mergedRaw = (JsonObject)part.RawCurrent.DeepClone();
                var mergedLists = new Dictionary<string, MatchedLists.MatchedListMerge>(StringComparer.Ordinal);
                JsonObject? sharedView = null;
                foreach (var field in shared.ChangedFields)
                {
                    var schemaField = part.Schema.FindField(field);
                    if (draft is not null && schemaField is not null && schemaField.IsMatchedList(MatchedContext.Entry) &&
                        part.CurrentFields[field] is JsonArray changesetList && (sharedView ??= part.Schema.Upgrade(shared.Data))[field] is JsonArray sharedList)
                    {
                        // All three in the current model's shape; a never-published language's base is a live language's list.
                        var fieldBase = storedBases[part.Locale][field] as JsonArray;
                        var neverPublished = part.Published is null && part.LastPublished is null;
                        if (neverPublished)
                        {
                            // Those texts are another language's. With no text as the base, an empty text in a shared
                            // draft that started again is no change, and the changeset's text stays.
                            fieldBase = MatchedLists.EmptyCopy(ctx.Schema, schemaField, MatchedContext.Entry, fieldBase);
                        }
                        var merge = MatchedLists.Merge(ctx.Schema, schemaField, MatchedContext.Entry, fieldBase, sharedList, changesetList, ignoreTexts: neverPublished);
                        if (bringBack.TryGetValue(field, out var brought) && brought.Count > 0)
                        {
                            var ensured = MatchedLists.BringBack(ctx.Schema, schemaField, MatchedContext.Entry,
                                merge.List, brought.Keys, brought, sharedList, part.BaseFields[field] as JsonArray,
                                bringBackTemplates.GetValueOrDefault(field));
                            if (!JsonNode.DeepEquals(ensured, merge.List))
                            {
                                merge = merge with { List = ensured, Changed = true, Replaced = true };
                            }
                        }
                        mergedLists[field] = merge;
                        mergedRaw[field] = merge.List;
                    }
                    else
                    {
                        mergedRaw[field] = shared.Data[field]?.DeepClone();
                    }
                }
                var mergedKnown = part.Schema.Upgrade(mergedRaw);
                var viewChanged = part.Schema.ChangedFields(mergedKnown, part.CurrentFields)
                    .Concat(ChangedUnknownKeys(part.Schema, mergedRaw, part.RawCurrent)).Distinct(StringComparer.Ordinal).ToList();
                var hasMarkers = shared.Conflicts.Count > 0 || draft?.Conflicts.Count > 0;
                if (viewChanged.Count == 0 && !hasMarkers)
                    continue;

                // A shared draft of an entry the changeset takes down: skipped with a warning unless asked for.
                if (down is not null)
                {
                    var wholeDown = down.Kind == ChangeKinds.Delete || down.Locale is null;
                    var askedForPart = requested is not null && requested.Contains(PartName(part));
                    if (askedForPart || (locales is null && entriesNamed && wholeDown))
                    {
                        throw Fail.Usage(UsageReason.BadInput,
                            $"The changeset takes the entry '{id}' down, so its shared draft for '{PartName(part)}' can't be taken in.",
                            "Remove that change from the changeset (changesets.removeEntry), or name the other entries in 'entries'.",
                            [new ProblemError($"/entries/{id}", "badInput", "The changeset takes the entry down")]);
                    }
                    if (!MayShow(ctx, entry))
                        withheld = true;
                    else
                        plan.Warnings.Add(new WriteWarning("takenDownLeftOut", null,
                            $"The changeset takes the entry '{id}' down, so its shared draft for '{PartName(part)}' was left out."));
                    continue;
                }

                if (!allowed && !(bringsLanguages && !part.IsInvariant))
                {
                    if (!MayShow(ctx, entry))
                    {
                        withheld = true;
                    }
                    else
                    {
                        var message = $"The shared draft of entry '{id}' for '{PartName(part)}' differs from the changeset's, so it was left out.";
                        if (invariantTaken && !part.IsInvariant && part.Published is not null)
                            message += " The invariant part's shared fields were taken in, so this language publishes with them and its old text.";
                        plan.Warnings.Add(new WriteWarning("localeLeftOut", null, message + " Name it in 'locales' to take it in."));
                    }
                    continue;
                }
                if (!allowed && !part.IsInvariant)
                {
                    companions.Add(part.Locale);
                }

                bool Marked(DraftRow? source, string detail)
                {
                    if (source is null)
                        return false;
                    var found = false;
                    foreach (var marker in source.Conflicts.OfType<JsonObject>())
                    {
                        if ((string?)marker["field"] is { } field)
                        {
                            plan.Conflicts.Add(new ConflictInfo(id, locale, field, detail));
                            found = true;
                        }
                    }
                    return found;
                }
                if (Marked(shared, "the shared draft has an unresolved conflict") | Marked(draft, "the changeset has an unresolved conflict"))
                    continue;

                var baseFields = part.BaseFields;
                var baseRaw = part.Schema.Carry(baseFields, part.Base?.Data);
                var knownChanged = part.Schema.ChangedFields(mergedKnown, baseFields);
                var unknownChanged = ChangedUnknownKeys(part.Schema, mergedRaw, baseRaw);
                var bases = new JsonObject();
                foreach (var field in knownChanged.Concat(unknownChanged))
                {
                    JsonNode? b = mergedLists.TryGetValue(field, out var merge)
                        ? (merge.Replaced ? part.SharedBaseOf(field) : draft?.Bases[field] ?? (JsonNode?)part.Base?.Id.ToString())
                        : shared.ChangedFields.Contains(field, StringComparer.Ordinal)
                            ? shared.Bases[field]
                            : draft?.Bases[field];
                    bases[field] = b?.DeepClone() ?? (JsonNode?)part.Base?.Id.ToString();
                }
                var taken = viewChanged.Where(f => shared.ChangedFields.Contains(f, StringComparer.Ordinal)).ToList();
                var replaced = draft is null ? [] : taken.Where(f =>
                    mergedLists.TryGetValue(f, out var merge)
                        ? merge.Replaced
                        : draft.ChangedFields.Contains(f, StringComparer.Ordinal)).ToList();
                foreach (var field in replaced)
                {
                    if (mergedLists.TryGetValue(field, out var merge) && merge.LostTexts)
                    {
                        plan.Warnings.Add(new WriteWarning("textsLost", "/fields/" + field,
                            $"The shared drafts removed texts the changeset had in the matched list '{field}' in '{part.Locale}'; they are kept in a checkpoint in the entry's history.") { Locales = [part.Locale] });
                    }
                }
                takes.Add(new PartTake(part, mergedRaw, bases, viewChanged, taken, replaced, [.. unknownChanged]));
                invariantTaken |= part.IsInvariant;
            }
            if (companions.Count > 0)
            {
                var asked = requested?.Where(l => l != "invariant").Order(StringComparer.Ordinal).ToList();
                MatchedWrites.WarnEntering(ctx, companions, asked is { Count: > 0 } ? asked : null);
            }
            if (takes.Count > 0)
            {
                plan.Entries.Add(new EntryTakes(id, entry, takes, bringBack, bringBackTemplates, RemovedByShared(ctx, entry, takes, storedBases)));
            }
        }
        if (withheld)
            plan.Warnings.Add(new WriteWarning("localeLeftOut", null, "Shared drafts you may not read were left out."));
        return plan;
    }

    /// <summary>
    /// The matched items the taken shared drafts removed, by field. The removal wins over a change the changeset made
    /// to the item in any language, also one whose shared draft isn't taken in. An item a merge kept stays.
    /// </summary>
    private static Dictionary<string, HashSet<string>> RemovedByShared(OperationContext ctx, LoadedEntry entry, IReadOnlyList<PartTake> takes,
        IReadOnlyDictionary<string, JsonObject> storedBases)
    {
        var result = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        if (ctx.MatchedCarryDisabled || !entry.Type.HasMatchedList || !entry.Type.HasVariants)
        {
            return result;
        }
        foreach (var field in entry.Type.Fields.Where(f => f.IsMatchedList(MatchedContext.Entry)))
        {
            var removed = new HashSet<string>(StringComparer.Ordinal);
            var kept = new HashSet<string>(StringComparer.Ordinal);
            foreach (var take in takes.Where(t => !t.Part.IsInvariant))
            {
                MatchedLists.CollectKeys(ctx.Schema, field, MatchedContext.Entry, take.Part.Schema.Upgrade(take.MergedRaw)[field.Key] as JsonArray, kept);
                if (take.Part.SharedInChangeset is { } shared && shared.ChangedFields.Contains(field.Key, StringComparer.Ordinal))
                {
                    MatchedLists.CollectKeys(ctx.Schema, field, MatchedContext.Entry,
                        storedBases[take.Part.Locale][field.Key] as JsonArray, removed);
                    MatchedLists.CollectKeys(ctx.Schema, field, MatchedContext.Entry, take.Part.Schema.Upgrade(shared.Data)[field.Key] as JsonArray, kept);
                }
            }
            removed.ExceptWith(kept);
            if (removed.Count > 0)
            {
                result[field.Key] = removed;
            }
        }
        return result;
    }

    private static List<string> ChangedUnknownKeys(PartSchema schema, JsonObject left, JsonObject right)
    {
        var keys = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var key in left.Select(p => p.Key).Concat(right.Select(p => p.Key)))
        {
            if (schema.Type.IsUnknownKey(key))
            {
                keys.Add(key);
            }
        }
        return [.. keys.Where(k => left.ContainsKey(k) != right.ContainsKey(k) || !JsonNode.DeepEquals(left[k], right[k]))];
    }

    private static ProblemException Conflict(IReadOnlyList<ConflictInfo> conflicts)
    {
        var names = conflicts.Select(c => $"'{c.Field}'" + (c.Locale is null ? "" : $" ({c.Locale})") + $" of '{c.Entry}'").Distinct().ToList();
        var fields = new JsonArray([.. conflicts.Select(c => (JsonNode)new JsonObject
        {
            ["entry"] = c.Entry.ToString(), ["locale"] = c.Locale, ["field"] = c.Field, ["current"] = null, ["yours"] = null,
        })]);
        return Fail.Conflict(ConflictReason.FieldConflict,
            $"{string.Join(", ", names)}: {conflicts[0].Detail}.",
            "Resolve the conflict in the changeset or the shared draft first, then update what is scheduled again.",
            [.. conflicts.Select(c => new ProblemError("/fields/" + c.Field, "fieldConflict", c.Detail) { Entry = c.Entry, Locale = c.Locale })],
            new JsonObject { ["fields"] = fields });
    }

    /// <summary>
    /// Writes the taken shared drafts into the changeset's drafts and discards them with their checkpoints, references and
    /// projected documents. When a shared value replaces a changed value of the changeset's, that draft as it stood is
    /// checkpointed whatever the autosave interval.
    /// </summary>
    private static async ValueTask TakeSharedAsync(OperationContext ctx, ChangesetRow changeset, TakePlan plan, CancellationToken ct)
    {
        var target = new ResolvedTarget(changeset);
        foreach (var group in plan.Entries)
        {
            var loaded = group.Loaded;
            var takenIn = group.Parts.Where(p => !p.Part.IsInvariant).Select(p => p.Part.Locale).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            // A language that already had a changeset draft is existing too, also when its shared draft is taken in:
            // its difference carries into the entering languages before the entering ones carry back.
            var existing = group.Loaded.Variants.Values.Where(p => p.Draft is not null).Select(p => p.Locale)
                .Order(StringComparer.Ordinal).ToList();
            // The shared drafts thrown away take a revision of their own, before the changeset's: a revision belongs to one
            // layer, and an entry's events are in the order of its revisions.
            var discardRevision = await ctx.Content.NextRevisionAsync(group.EntryId, ct).ConfigureAwait(false);
            var draftRevision = await ctx.Content.NextRevisionAsync(group.EntryId, ct).ConfigureAwait(false);
            var forked = new List<string?>();
            var merged = new List<DraftCompletion.PartWrite>();
            var discarded = new List<(PartState Part, DraftRow Shared)>();
            foreach (var take in group.Parts)
            {
                var part = take.Part;
                if (part.Draft is null)
                {
                    var forkedState = Forking.Fork(ctx, part, Forking.FromShared, draftRevision, out _);
                    await Forking.WriteForkAsync(ctx, forkedState, ct).ConfigureAwait(false);
                    loaded = loaded.WithPart(forkedState);
                    forked.Add(part.IsInvariant ? null : part.Locale);
                }
                else
                {
                    // The draft as it stood goes to autosave; the merged view, including the unknown fields this layer
                    // carries, is written over it.
                    Forking.RecordSharedWriter(ctx, changeset.Id, part.SharedInChangeset!);
                    var writePart = part with { Draft = part.Draft with { Bases = (JsonObject)take.MergedBases.DeepClone() } };
                    merged.Add(new DraftCompletion.PartWrite(writePart, take.MergedRaw, take.ViewChanged, take.ViewChanged)
                    {
                        RowFields = take.ViewChanged,
                        UnknownChanged = take.UnknownChanged,
                        CheckpointBeforeRemoval = take.Replaced.Count > 0,
                        // The merged draft is carried only when both the changeset's and the shared draft are.
                        CarriedOnly = part.Draft.CarriedOnly && part.SharedInChangeset!.CarriedOnly,
                    });
                }
                discarded.Add((part, part.SharedInChangeset!));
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
            // Rule 3: carry the drafts already in the changeset into the entering ones, then the entering ones'
            // difference into the other drafts and live languages without one.
            if (takenIn.Count > 0)
            {
                loaded = (await MatchedWrites.ReconcileEnteringAsync(ctx, target, loaded, takenIn, existing, draftRevision,
                    loaded.CurrentParent, ct, group.BringBack, group.BringBackTemplates, group.RemovedByShared).ConfigureAwait(false)).Loaded;
            }

            var entryChanges = await ctx.Content.GetEntryChangesAsync(group.EntryId, ct).ConfigureAwait(false);
            await DraftProjection.ProjectLayerAsync(ctx, loaded, entryChanges, ct).ConfigureAwait(false);
            await DraftProjection.RefreshAsync(ctx, group.EntryId, ct).ConfigureAwait(false);
        }
    }
}
