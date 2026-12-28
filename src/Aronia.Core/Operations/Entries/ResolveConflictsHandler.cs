using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Operations.Changesets;
using Aronia.Problems;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Operations.Entries;

/// <summary>
/// Resolves conflict markers on a draft (docs/spec/03-content-model.md#three-kinds-of-state-per-part): keep the draft's
/// value (<c>mine</c>, now based on the published version that changed it), take the published value (<c>theirs</c>,
/// so the field leaves the draft), or set a new value.
/// </summary>
internal sealed class ResolveConflictsHandler : IOperationHandler<ResolveConflicts, EntryWriteResult>
{
    public async ValueTask<EntryWriteResult> Handle(ResolveConflicts op, OperationContext ctx, CancellationToken ct)
    {
        var target = await WriteTargets.ResolveAsync(ctx, op.Changeset, op.Changeset is null ? "shared" : null, ct, entry: op.Entry.Id).ConfigureAwait(false);
        var loaded = await EntryLoader.LoadAsync(ctx, op.Entry, lockEntry: false, ct, layer: target.Layer).ConfigureAwait(false);
        var type = loaded.Type;
        var locale = EntryLoader.ResolveLocale(ctx, loaded.Entry, type, op.Locale ?? op.Entry.Locale);
        if (op.BaseRevision is { } baseRevision && baseRevision != loaded.Revision(locale))
        {
            var (hint, fix) = BaseRevisions.Reread(ctx, loaded, locale, target, "review its conflicts, and resolve them with that sys.revision as baseRevision");
            throw Fail.Conflict(ConflictReason.RevisionMismatch, $"The entry is at revision {loaded.Revision(locale)} in {BaseRevisions.View(ctx, target)}, not {baseRevision}.", hint, fix: fix);
        }

        var set = new JsonObject();
        var published = new JsonObject();
        var resolved = new Dictionary<string, List<ConflictResolution>>(StringComparer.Ordinal);
        foreach (var resolution in op.Resolutions)
        {
            var field = type.FindField(resolution.Field)
                ?? throw Fail.Usage(UsageReason.UnknownField, $"'{type.Key}' has no field '{resolution.Field}'.");
            var part = field.Localized && type.HasVariants ? loaded.Variant(locale) : loaded.Invariant;
            if (part?.Draft is null || !part.ConflictedFields.Contains(field.Key))
            {
                throw Fail.Usage(UsageReason.BadInput, $"'{field.Key}' has no conflict to resolve{(part is not null && !part.IsInvariant ? $" in '{part.Locale}'" : "")}.",
                    "Read the entry's draft.conflicts for the fields in conflict.", [new ProblemError("/resolutions", "badInput", $"No conflict on '{field.Key}'")]);
            }
            (resolved.TryGetValue(part.Locale, out var list) ? list : resolved[part.Locale] = []).Add(resolution);
            published[field.Key] = part.BaseFields[field.Key]?.DeepClone();
            switch (resolution.Take)
            {
                case "theirs":
                    set[field.Key] = part.BaseFields[field.Key]?.DeepClone();
                    break;
                case "value":
                    set[field.Key] = resolution.Value?.DeepClone();
                    break;
            }
        }

        // Clear the markers first, and base the kept values on the published version that changed them.
        var working = loaded;
        foreach (var (partLocale, resolutions) in resolved)
        {
            var part = working.AllParts.First(p => p.Locale == partLocale);
            var draft = part.Draft!;
            var bases = (JsonObject)draft.Bases.DeepClone();
            foreach (var r in resolutions)
            {
                bases[r.Field] = part.Published?.Id.ToString();
            }
            working = working.WithPart(part with { Draft = draft with { Conflicts = Conflicts.Without(draft.Conflicts, resolutions.Select(r => r.Field)), Bases = bases } });
        }

        var current = working.CurrentFields(locale);
        var rights = await FieldRights.ForAsync(ctx, loaded, locale, ct).ConfigureAwait(false);
        var outcome = await EntryWrites.PatchAsync(ctx, working, current, set, null, rights, ct, stored: published).ConfigureAwait(false);
        IReadOnlyList<ChangeRow>? entryChanges = null;
        if (target.Changeset is not null)
        {
            entryChanges = ctx.PlanEntries is { } planned
                ? await planned.ChangesAsync(ctx, loaded.Entry.Id, ct).ConfigureAwait(false)
                : await ctx.Content.GetEntryChangesAsync(loaded.Entry.Id, ct).ConfigureAwait(false);
        }
        // Resolving a conflict on a matched list carries its item change to the other languages (rule 9); a carried
        // change leaves an existing conflict marker of another language as it is.
        var carryPlan = MatchedWrites.CarryPlan.None;
        if (type.HasMatchedList && resolved.TryGetValue(locale ?? "", out var writerResolutions))
        {
            var touched = writerResolutions.Select(r => r.Field).Where(f => type.FindField(f) is { } field && field.IsMatchedList(MatchedContext.Entry))
                .ToHashSet(StringComparer.Ordinal);
            carryPlan = MatchedWrites.Plan(ctx, loaded, target, locale, current, outcome.Snapshot, entryChanges, touched);
        }
        var revision = await ctx.Content.NextRevisionAsync(loaded.Entry.Id, ct).ConfigureAwait(false);
        var after = working;
        foreach (var partLocale in resolved.Keys)
        {
            var part = working.AllParts.First(p => p.Locale == partLocale);
            var viewChanged = outcome.ChangedFields.Where(f => part.Schema.FindField(f) is not null).ToList();
            var saved = part;
            if (target.Layer is null)
            {
                var bumped = ViewRevisions.Bump(part.Part, viewChanged, revision, ctx.Now) with { Revision = revision };
                await ctx.Content.UpdatePartAsync(bumped, ct).ConfigureAwait(false);
                saved = part with { Part = bumped };
            }
            var draft = await EntryWrites.SaveDraftAsync(ctx, saved, outcome.Snapshot, working.CurrentParent, revision, ct, viewChanged,
                checkpointBeforeRemoval: carryPlan.WriterLostTexts && !part.IsInvariant, checkpointBefore: current).ConfigureAwait(false);
            saved = saved with { Draft = draft };
            after = after.WithPart(saved);
            EntryWrites.EmitDraftSaved(ctx, loaded.Entry.Id, saved, revision, draft?.ChangedFields ?? [], resolved[partLocale].Select(r => r.Field));
        }
        var carried = await MatchedWrites.SaveAsync(ctx, after, target, carryPlan, revision, working.CurrentParent, ct).ConfigureAwait(false);
        after = carried.Loaded;

        entryChanges ??= await ctx.Content.GetEntryChangesAsync(loaded.Entry.Id, ct).ConfigureAwait(false);
        await DraftProjection.ProjectLayerAsync(ctx, after, entryChanges, ct).ConfigureAwait(false);
        var remaining = after.PartsFor(locale).Where(p => p.Draft is not null).ToList();
        var resultDraft = remaining.Count == 0 ? null : UpdateEntryHandler.DraftInfo(remaining, revision);
        return new EntryWriteResult
        {
            Entry = await EntryLoader.BuildViewAsync(ctx, after, locale, ct, resultDraft?.Conflicts).ConfigureAwait(false),
            Target = target.ToResult(),
            Draft = resultDraft,
            Changes = outcome.Changes,
            OtherLocales = carried.OtherLocales,
            Warnings = [.. await EntryLoader.WarningsAsync(ctx, type, outcome.Snapshot, ct).ConfigureAwait(false), .. outcome.Notes],
            Links = new WriteLinks(null, null, null),
            Undo = null,
            Unchanged = false,
            DryRun = ctx.DryRun,
        };
    }
}
