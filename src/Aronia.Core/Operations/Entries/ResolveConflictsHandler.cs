using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Operations.Changesets;
using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.Operations.Entries;

/// <summary>
/// Resolves conflict markers on a draft (docs/spec/03-content-model.md#three-kinds-of-state-per-part): keep the draft's
/// value (<c>mine</c>, now based on the published version that changed it), take the published value (<c>theirs</c>,
/// so the field leaves the draft; for an entry moved out of a changeset, the value it had there), or set a new value.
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

        if (op.Resolutions.GroupBy(r => r.Field, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1) is { } twice)
        {
            throw Fail.Usage(UsageReason.BadInput, $"'{twice.Key}' is named more than once.",
                "Name each field once. When it still has a conflict afterwards, read the draft again and resolve that one in another call.",
                [new ProblemError("/resolutions", "badInput", $"'{twice.Key}' is named more than once")]);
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
            // The other side is what is published, or the value a changeset had when the entry was moved out of it.
            var theirs = Conflicts.TryGetChangesetValue(part.Draft.Conflicts, field.Key, out var moved) ? moved : part.BaseFields[field.Key];
            published[field.Key] = theirs?.DeepClone();
            switch (resolution.Take)
            {
                case "theirs":
                    set[field.Key] = theirs?.DeepClone();
                    break;
                case "value":
                    set[field.Key] = resolution.Value?.DeepClone();
                    break;
            }
        }

        // A matched list's items are the same in every language: keeping this language's list is a change of the other side's to it.
        var writerBefore = loaded.CurrentFields(locale);
        foreach (var kept in op.Resolutions.Where(r => r.Take == "mine"))
        {
            writerBefore[kept.Field] = published[kept.Field]?.DeepClone();
        }

        // Clear the markers first, and base the kept values on the published version that changed them.
        var working = loaded;
        foreach (var (partLocale, resolutions) in resolved)
        {
            var part = working.AllParts.First(p => p.Locale == partLocale);
            var draft = part.Draft!;
            var bases = (JsonObject)draft.Bases.DeepClone();
            var conflicts = draft.Conflicts;
            foreach (var r in resolutions)
            {
                conflicts = Conflicts.Decided(conflicts, r.Field, set.TryGetPropertyValue(r.Field, out var value) ? value : part.CurrentFields[r.Field]);
                if (!Conflicts.Fields(conflicts).Contains(r.Field))
                {
                    bases[r.Field] = part.Published?.Id.ToString();
                }
            }
            working = working.WithPart(part with { Draft = draft with { Conflicts = conflicts, Bases = bases } });
        }

        var current = working.CurrentFields(locale);
        var rights = await FieldRights.ForAsync(ctx, loaded, locale, ct).ConfigureAwait(false);
        var outcome = await EntryWrites.PatchAsync(ctx, working, current, set, null, rights, ct, stored: published).ConfigureAwait(false);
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
            var draft = await EntryWrites.SaveDraftAsync(ctx, saved, outcome.Snapshot, working.CurrentParent, revision, ct, viewChanged).ConfigureAwait(false);
            saved = saved with { Draft = draft };
            after = after.WithPart(saved);
            EntryWrites.EmitDraftSaved(ctx, loaded.Entry.Id, saved, revision, draft?.ChangedFields ?? [], resolved[partLocale].Select(r => r.Field));
        }

        var entryChanges = await ctx.Content.GetEntryChangesAsync(loaded.Entry.Id, ct).ConfigureAwait(false);
        var plan = MatchedWrites.Plan(ctx, after, target, locale, writerBefore, outcome.Snapshot, entryChanges, [.. op.Resolutions.Select(r => r.Field)]);
        var carried = await MatchedWrites.SaveAsync(ctx, after, target, plan, revision, working.CurrentParent, ct).ConfigureAwait(false);
        after = carried.Loaded;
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
