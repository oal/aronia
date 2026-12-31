using System.Globalization;
using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Operations.Changesets;
using Aronia.Problems;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Operations.Entries;

/// <summary>
/// entries.alignList: aligns the languages of one matched list of one entry. The language named by <c>from</c> keeps its
/// items and order first; items only other languages have are put after them, in the site's language order. Each
/// language keeps its own texts in the items it pairs by key and shape; invariant values follow <c>from</c> (or the
/// first language that holds the item). Writes drafts only, in one revision, through <see cref="EntryWrites.SaveDraftAsync"/>;
/// the editor publishes them.
/// </summary>
internal sealed class AlignListHandler : IOperationHandler<AlignList, EntryWriteResult>
{
    public ValueTask<EntryWriteResult> Handle(AlignList op, OperationContext ctx, CancellationToken ct) => AlignAsync(op, ctx, ct);

    private static async ValueTask<EntryWriteResult> AlignAsync(AlignList op, OperationContext ctx, CancellationToken ct)
    {
        var target = await WriteTargets.ResolveAsync(ctx, op.Changeset, op.Target, ct, entry: op.Entry.Id).ConfigureAwait(false);
        var loaded = await EntryLoader.LoadAsync(ctx, op.Entry, lockEntry: false, ct, layer: target.Layer).ConfigureAwait(false);
        var type = loaded.Type;
        if (!type.HasVariants || !type.HasMatchedList)
        {
            throw Fail.Usage(UsageReason.NotSupported, $"'{type.Key}' has no matched list to align.",
                "Mark a localized Components field [Matched] in the model first.");
        }
        if (UpdateEntryHandler.FindField(type, op.Field) is not { } found)
        {
            throw Fail.Usage(UsageReason.UnknownField, $"'{type.Key}' has no field '{op.Field}'.",
                $"The fields are: {string.Join(", ", type.Fields.Select(f => f.Key))}.",
                [new ProblemError("/field", "unknownField", $"No field '{op.Field}'")]);
        }
        if (!found.IsMatchedList(MatchedContext.Entry))
        {
            throw Fail.Usage(UsageReason.NotSupported, $"'{found.Key}' is not a matched list.",
                "Use a localized Components field marked [Matched] on the entry type.",
                [new ProblemError("/field", "notSupported", $"'{found.Key}' isn't a matched list")]);
        }
        var field = found;
        IReadOnlyList<ChangeRow>? changes = target.Layer is not null
            ? await ctx.Content.GetEntryChangesAsync(loaded.Entry.Id, ct).ConfigureAwait(false)
            : null;
        var available = MatchedWrites.AvailableLocales(loaded, target, changes);
        var from = EntryLoader.ResolveLocale(ctx, loaded.Entry, type, op.From)!;
        if (!available.Contains(from, StringComparer.Ordinal))
        {
            throw Fail.Usage(UsageReason.BadInput, $"The entry has no '{from}' variant in this layer to align from.",
                available.Count == 0 ? "Add a variant with entries.addLocale first." : $"It has: {string.Join(", ", available)}.",
                [new ProblemError("/from", "badInput", $"no '{from}' variant")]);
        }
        var siteOrder = EntryLoader.EntryLocales(ctx.Schema, loaded.Entry);
        int Order(string locale)
        {
            var index = siteOrder.ToList().IndexOf(locale);
            return index < 0 ? int.MaxValue : index;
        }
        var locales = available.OrderBy(Order).ThenBy(l => l, StringComparer.Ordinal).ToList();
        var before = new Dictionary<string, JsonArray?>(StringComparer.Ordinal);
        foreach (var locale in locales)
        {
            before[locale] = loaded.Variant(locale)!.CurrentFields[field.Key] as JsonArray;
        }
        var alignments = MatchedLists.Align(ctx.Schema, field, MatchedContext.Entry, from,
            locales.Select(l => (Locale: l, List: before[l])).ToList());
        await CheckBaseRevisionAsync(ctx, op, loaded, target, field, alignments, before, ct).ConfigureAwait(false);
        var changed = alignments.Where(a => a.Changed).ToList();
        if (changed.Count == 0)
        {
            var drafts = loaded.PartsFor(from).Where(p => p.Draft is not null).ToList();
            var unchangedDraft = drafts.Count == 0 ? null : DraftCompletion.DraftInfo(drafts, drafts.Max(d => d.Draft!.Revision));
            return new EntryWriteResult
            {
                Entry = await EntryLoader.BuildViewAsync(ctx, loaded, from, ct, unchangedDraft?.Conflicts).ConfigureAwait(false),
                Target = target.ToResult(),
                Draft = unchangedDraft,
                Changes = [],
                Warnings = await EntryLoader.WarningsAsync(ctx, type, loaded.CurrentFields(from), ct).ConfigureAwait(false),
                Links = new WriteLinks(null, null, null),
                Undo = null,
                Unchanged = true,
                DryRun = ctx.DryRun,
            };
        }
        var changedLocales = changed.Select(a => a.Locale).Order(StringComparer.Ordinal).ToList();
        // Rule 7: in a changeset, changing items checks the right to change every language the entry has,
        // also one that exists only in the shared drafts.
        var rightsLocales = target.Layer is not null
            ? loaded.Variants.Keys.Concat(changedLocales).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList()
            : changedLocales;
        await MatchedWrites.RequireRightsAsync(ctx, loaded, rightsLocales, _ => [field.Key], ct).ConfigureAwait(false);
        var plans = new List<(MatchedLists.Alignment Alignment, PartState Original, JsonObject After)>();
        foreach (var alignment in changed.OrderBy(a => Order(a.Locale)).ThenBy(a => a.Locale, StringComparer.Ordinal))
        {
            var original = loaded.Variant(alignment.Locale)!;
            var after = (JsonObject)original.CurrentFields.DeepClone();
            after[field.Key] = alignment.List.DeepClone();
            if (ComponentKeys.FindDuplicate(ctx.Schema, type.Variant, after) is { } duplicate)
            {
                throw Fail.Validation(ValidationReason.FieldInvalid, "A field value is invalid",
                    $"Aligning the matched list in '{alignment.Locale}' would use the key '{duplicate.Key}' more than once in that language's draft.",
                    "Give the item another key, or remove the item in that language that holds it.",
                    [new ProblemError(duplicate.Pointer, "fieldInvalid", $"The key '{duplicate.Key}' is already used in '{alignment.Locale}'")]);
            }
            EntryWrites.CheckFieldWrites(ctx, type, original.CurrentFields, after, [field.Key]);
            plans.Add((alignment, original, after));
        }
        foreach (var (alignment, original, _) in plans)
        {
            if (!alignment.LostTexts && !alignment.LostInvariantValues)
            {
                continue;
            }
            var loss = alignment.LostTexts && alignment.LostInvariantValues
                ? "removed or replaced texts and invariant values"
                : alignment.LostTexts ? "removed or replaced texts" : "replaced invariant values";
            ctx.Warn(new WriteWarning("textsLost", "/fields/" + field.Key,
                $"Aligning the matched list '{field.Key}' in '{alignment.Locale}' {loss} that had been written there; they are kept in {MatchedWrites.Where(original)}.") { Locales = [alignment.Locale] });
        }
        var checkpoints = new Dictionary<string, Guid>(StringComparer.Ordinal);
        var completed = await DraftCompletion.CompleteAsync(ctx, target, loaded.Entry.Id, revision =>
        {
            var writes = new List<DraftCompletion.PartWrite>();
            foreach (var (alignment, original, after) in plans)
            {
                var part = original;
                if (target.Layer is not null && part.Draft is null)
                {
                    part = Forking.Fork(ctx, part, null, revision, out _);
                }
                var locale = alignment.Locale;
                writes.Add(new DraftCompletion.PartWrite(part, after, [field.Key], [field.Key])
                {
                    RowFields = [field.Key],
                    CheckpointBeforeRemoval = alignment.LostTexts || alignment.LostInvariantValues,
                    CheckpointPart = original,
                    OnCheckpoint = version => checkpoints[locale] = version.Id,
                });
            }
            return new ValueTask<DraftCompletion.Plan>(new DraftCompletion.Plan(loaded, loaded.CurrentParent, writes, Carry: null, DraftLocale: from));
        }, ct).ConfigureAwait(false);
        var writtenChanges = new List<FieldChange>();
        if (changed.FirstOrDefault(a => a.Locale == from) is { } fromAlignment)
        {
            FieldChanges.Of(field, field.Key, before[from], fromAlignment.List, item: false, writtenChanges);
        }
        IReadOnlyList<OtherLocale> otherLocales = [.. changed
            .Where(a => a.Locale != from)
            .OrderBy(a => a.Locale, StringComparer.Ordinal)
            .Select(a => new OtherLocale(a.Locale, completed.Revision, completed.Loaded.Variant(a.Locale)?.Draft?.ChangedFields ?? []))];
        return new EntryWriteResult
        {
            Entry = await EntryLoader.BuildViewAsync(ctx, completed.Loaded, from, ct, completed.Draft?.Conflicts).ConfigureAwait(false),
            Target = target.ToResult(),
            Draft = completed.Draft,
            Changes = writtenChanges,
            OtherLocales = otherLocales,
            Warnings = await EntryLoader.WarningsAsync(ctx, type, completed.Loaded.CurrentFields(from), ct).ConfigureAwait(false),
            Links = new WriteLinks(null, null, null),
            Undo = Undo(op, field, completed.Revision, target, loaded, changed, before, checkpoints),
            Unchanged = false,
            DryRun = ctx.DryRun,
        };
    }

    /// <summary>
    /// baseRevision is checked as a patch's: it may be older than the view as long as the matched list did not change
    /// in any language written since, and a base written in another layer is refused.
    /// </summary>
    private static async ValueTask CheckBaseRevisionAsync(OperationContext ctx, AlignList op, LoadedEntry loaded, ResolvedTarget target,
        FieldSchema field, IReadOnlyList<MatchedLists.Alignment> alignments, IReadOnlyDictionary<string, JsonArray?> before, CancellationToken ct)
    {
        if (op.BaseRevision is not { } baseRevision)
        {
            return;
        }
        var revision = loaded.Revision(op.From);
        if (baseRevision > revision)
        {
            var (hint, fix) = BaseRevisions.Reread(ctx, loaded, op.From, target, "send that sys.revision as baseRevision");
            throw Fail.Conflict(ConflictReason.RevisionMismatch,
                $"The base revision {baseRevision} is newer than the entry's revision in {BaseRevisions.View(ctx, target)}, {revision}.", hint, fix: fix);
        }
        var changed = alignments.Where(a => a.Changed).ToList();
        // The base read is one view (the from language): another language's list may have a newer revision
        // without making that read stale, since aligning merges their items by key.
        var conflicts = changed.Where(a => a.Locale == op.From && loaded.FieldRevision(field.Key, a.Locale) > baseRevision).ToList();
        if (conflicts.Count == 0)
        {
            if (baseRevision != revision && changed.Count > 0
                && await ctx.Session.Events.IsRevisionOfAnotherLayerAsync(loaded.Entry.Id, baseRevision, target.Layer, ct).ConfigureAwait(false))
            {
                var (hint, fix) = BaseRevisions.Reread(ctx, loaded, op.From, target, "send that sys.revision as baseRevision");
                throw Fail.Conflict(ConflictReason.RevisionMismatch,
                    $"The base revision {baseRevision} was read in another view, not in {BaseRevisions.View(ctx, target)}, which is at revision {revision}.", hint, fix: fix);
            }
            return;
        }
        var details = new JsonArray();
        foreach (var conflict in conflicts)
        {
            details.Add((JsonNode)new JsonObject
            {
                ["locale"] = conflict.Locale,
                ["field"] = field.Key,
                ["current"] = before[conflict.Locale]?.DeepClone(),
                ["yours"] = conflict.List.DeepClone(),
            });
        }
        var (reread, read) = BaseRevisions.Reread(ctx, loaded, op.From, target, "decide which values to keep, and send that sys.revision as baseRevision");
        var problem = Fail.Conflict(ConflictReason.FieldConflict,
            $"The matched list '{field.Key}' changed in {string.Join(", ", conflicts.Select(c => $"'{c.Locale}'"))} in {BaseRevisions.View(ctx, target)} since revision {baseRevision.ToString(CultureInfo.InvariantCulture)}.",
            reread,
            [.. conflicts.Select(c => new ProblemError("/field", "fieldConflict", $"'{field.Key}' changed in '{c.Locale}' since revision {baseRevision}") { Locale = c.Locale })],
            new JsonObject { ["fields"] = details, ["revision"] = revision }, read);
        throw new ProblemException(problem.Problem with { EntryType = loaded.Type.Key });
    }


    /// <summary>
    /// An undo that sets the primary language's list back to what it was before aligning; the other changed languages
    /// name the checkpoint or published version holding their texts in restoreTexts.
    /// </summary>
    private static UndoCall? Undo(AlignList op, FieldSchema field, long revision, ResolvedTarget target, LoadedEntry beforeLoaded,
        IReadOnlyList<MatchedLists.Alignment> changed, IReadOnlyDictionary<string, JsonArray?> before, IReadOnlyDictionary<string, Guid> checkpoints)
    {
        if (changed.Count == 0)
        {
            return null;
        }
        var writer = changed.FirstOrDefault(a => a.Locale == op.From) ?? changed.OrderBy(a => a.Locale, StringComparer.Ordinal).First();
        var set = new JsonObject { [field.Key] = before[writer.Locale]?.DeepClone() };
        var input = new JsonObject
        {
            ["entry"] = beforeLoaded.Entry.Id.ToString(),
            ["locale"] = writer.Locale,
            ["set"] = set,
            ["baseRevision"] = revision,
        };
        var restoreTexts = new JsonObject();
        foreach (var alignment in changed.Where(a => a.Locale != writer.Locale).OrderBy(a => a.Locale, StringComparer.Ordinal))
        {
            if (checkpoints.TryGetValue(alignment.Locale, out var checkpoint))
            {
                restoreTexts[alignment.Locale] = checkpoint.ToString();
            }
            else if (alignment.LostTexts || alignment.LostInvariantValues)
            {
                restoreTexts[alignment.Locale] = beforeLoaded.Variant(alignment.Locale)?.Base?.Id.ToString();
            }
            else
            {
                restoreTexts[alignment.Locale] = null;
            }
        }
        if (restoreTexts.Count > 0)
        {
            input["restoreTexts"] = restoreTexts;
        }
        if (target.Changeset is { } changeset)
        {
            input["changeset"] = changeset.Id.ToString();
        }
        else
        {
            input["target"] = "shared";
        }
        return new UndoCall("entries.update", input);
    }
}
