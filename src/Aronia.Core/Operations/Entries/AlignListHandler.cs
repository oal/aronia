using System.Globalization;
using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Operations.Changesets;
using Aronia.Problems;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Operations.Entries;

/// <summary>
/// entries.alignList: aligns the languages of one localized component list of one entry, with or without
/// <c>[Matched]</c>; without it the list is compared and aligned as if the attribute were on. The language named by
/// <c>from</c> keeps its items and order first; items only other languages have are put after them, in the site's
/// language order. Each language keeps its own texts in the items it pairs by key and shape; invariant values follow
/// <c>from</c> (or the first language that holds the item). Writes drafts only, in one revision, through
/// <see cref="EntryWrites.SaveDraftAsync"/>, and keeps a checkpoint of every language it changes; the editor publishes
/// them.
/// </summary>
internal sealed class AlignListHandler : IOperationHandler<AlignList, EntryWriteResult>
{
    public ValueTask<EntryWriteResult> Handle(AlignList op, OperationContext ctx, CancellationToken ct) => AlignAsync(op, ctx, ct);

    private static async ValueTask<EntryWriteResult> AlignAsync(AlignList op, OperationContext ctx, CancellationToken ct)
    {
        var target = await WriteTargets.ResolveAsync(ctx, op.Changeset, op.Target, ct, entry: op.Entry.Id).ConfigureAwait(false);
        var loaded = await EntryLoader.LoadAsync(ctx, op.Entry, lockEntry: false, ct, layer: target.Layer).ConfigureAwait(false);
        var type = loaded.Type;
        if (!type.HasVariants)
        {
            throw Fail.Usage(UsageReason.NotSupported, $"'{type.Key}' has no languages to align.",
                "Use a type with a localized Components field.",
                [new ProblemError("/entry", "notSupported", $"'{type.Key}' has no languages")]);
        }
        if (UpdateEntryHandler.FindField(type, op.Field) is not { } found)
        {
            throw Fail.Usage(UsageReason.UnknownField, $"'{type.Key}' has no field '{op.Field}'.",
                $"The fields are: {string.Join(", ", type.Fields.Select(f => f.Key))}.",
                [new ProblemError("/field", "unknownField", $"No field '{op.Field}'")]);
        }
        if (found.Kind != FieldKind.Components)
        {
            throw Fail.Usage(UsageReason.NotSupported, $"'{found.Key}' is not a component list.",
                "Use a localized Components field of the entry type, with or without [Matched].",
                [new ProblemError("/field", "notSupported", $"'{found.Key}' isn't a component list")]);
        }
        if (!found.Localized)
        {
            throw Fail.Usage(UsageReason.NotSupported, $"'{found.Key}' is not localized.",
                "Use a localized Components field of the entry type, with or without [Matched].",
                [new ProblemError("/field", "notSupported", $"'{found.Key}' isn't localized")]);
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
            if (FindTooDeep(ctx.Schema, field, after) is { } deep)
            {
                throw Fail.Validation(ValidationReason.FieldInvalid, "A field value is invalid",
                    $"Aligning '{field.Key}' would nest components more than {ValueNormalizer.MaxComponentDepth} levels deep in '{alignment.Locale}': the languages hold the same item at different levels.",
                    "Move the item to the same place in every language, or remove it in one of them, then align again.",
                    [new ProblemError(deep, "fieldInvalid", $"Components nest more than {ValueNormalizer.MaxComponentDepth} levels deep in '{alignment.Locale}'")]);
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
        var completed = await DraftCompletion.CompleteAsync(ctx, target, loaded.Entry.Id, async revision =>
        {
            var writes = new List<DraftCompletion.PartWrite>();
            foreach (var (alignment, original, after) in plans)
            {
                // Every language this changes is checkpointed first, so entries.restoreVersion can bring back what
                // was there in each one, whether it lost a value or not.
                var (version, _) = await Checkpoints.KeepAsync(ctx, original, loaded, CheckpointReasons.Autosave, ct).ConfigureAwait(false);
                checkpoints[alignment.Locale] = version.Id;
                var part = original;
                if (target.Layer is not null && part.Draft is null)
                {
                    part = Forking.Fork(ctx, part, null, revision, out _);
                }
                writes.Add(new DraftCompletion.PartWrite(part, after, [field.Key], [field.Key])
                {
                    RowFields = [field.Key],
                    // As a carry's: a language taken down stays down when the others publish, unless its draft was written.
                    CarriedOnly = original.Draft is { ChangedFields.Count: > 0 } ? original.Draft.CarriedOnly : true,
                });
            }
            return new DraftCompletion.Plan(loaded, loaded.CurrentParent, writes, Carry: null, DraftLocale: from);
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
            Checkpoints = checkpoints.Count == 0 ? null
                : checkpoints.OrderBy(p => p.Key, StringComparer.Ordinal).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal),
            Undo = null,
            Unchanged = false,
            DryRun = ctx.DryRun,
        };
    }

    /// <summary>The pointer of a field that holds components deeper than a write allows, which merging two languages' items can make.</summary>
    private static string? FindTooDeep(ContentSchema schema, FieldSchema field, JsonObject values)
    {
        foreach (var site in ValueWalker.Fields(schema, new ValueWalker.OneField(field), values))
        {
            var holds = site.Field.Kind switch
            {
                FieldKind.Component => site.Value is JsonObject,
                FieldKind.Components => site.Value is JsonArray { Count: > 0 },
                FieldKind.RichText => site.Value is JsonObject doc && ValueWalker.RichTextComponents(doc, "").Any(),
                _ => false,
            };
            var depth = 0;
            for (var around = holds ? site.Around : null; around is not null; around = around.Around)
            {
                depth += around.Field.Kind is FieldKind.Component or FieldKind.Components or FieldKind.RichText ? 1 : 0;
            }
            if (depth >= ValueNormalizer.MaxComponentDepth)
            {
                return site.Pointer;
            }
        }
        return null;
    }

    /// <summary>
    /// baseRevision is checked as a patch's: it may be older than the view as long as the list did not change in the
    /// language named by <c>from</c> since, and a base written in another layer is refused.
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
        if (changed.Count == 0)
        {
            return;
        }
        if (baseRevision != revision
            && await ctx.Session.Events.IsRevisionOfAnotherLayerAsync(loaded.Entry.Id, baseRevision, target.Layer, ct).ConfigureAwait(false))
        {
            var (hint, fix) = BaseRevisions.Reread(ctx, loaded, op.From, target, "send that sys.revision as baseRevision");
            throw Fail.Conflict(ConflictReason.RevisionMismatch,
                $"The base revision {baseRevision} was read in another view, not in {BaseRevisions.View(ctx, target)}, which is at revision {revision}.", hint, fix: fix);
        }
        // The base read is one view (the from language): another language's list may have a newer revision
        // without making that read stale, since aligning merges their items by key. The from list itself counts
        // also when aligning leaves it as it is, since the other languages follow it.
        var conflicts = alignments.Where(a => a.Locale == op.From && loaded.FieldRevision(field.Key, a.Locale) > baseRevision).ToList();
        if (conflicts.Count == 0)
        {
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
}
