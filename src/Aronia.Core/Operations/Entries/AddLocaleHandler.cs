using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Events;
using Aronia.Operations.Changesets;
using Aronia.Problems;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Operations.Entries;

/// <summary>
/// Adds a variant: a new locale's shared draft, empty or copied from another locale's current values. The variant
/// goes live when it is published (after the invariant part).
/// </summary>
internal sealed class AddLocaleHandler : IOperationHandler<AddLocale, EntryWriteResult>
{
    public ValueTask<EntryWriteResult> Handle(AddLocale op, OperationContext ctx, CancellationToken ct) => AddAsync(op, ctx, ct, keepUnseenItems: true);

    /// <summary>
    /// Adds a variant; <paramref name="stored"/> is the source's fields when its values are copied from another entry.
    /// <paramref name="keepUnseenItems"/> is the operation's rule for a matched list given whole: it keeps the items
    /// the new language starts with (or copies from <c>from</c>) that it doesn't name.
    /// </summary>
    internal static async ValueTask<EntryWriteResult> AddAsync(AddLocale op, OperationContext ctx, CancellationToken ct, JsonObject? stored = null, bool keepUnseenItems = false)
    {
        var target = await WriteTargets.ResolveAsync(ctx, op.Changeset, op.Target, ct, entry: op.Entry.Id).ConfigureAwait(false);
        var loaded = await EntryLoader.LoadAsync(ctx, op.Entry, lockEntry: false, ct, layer: target.Layer).ConfigureAwait(false);
        var type = loaded.Type;
        if (!type.HasVariants)
        {
            throw Fail.Usage(UsageReason.NotSupported, $"'{type.Key}' has no localized fields, so its one invariant part is served in every locale.",
                "Mark fields [Localized] in the model to give the type variants.");
        }
        var locale = EntryLoader.ResolveLocale(ctx, loaded.Entry, type, op.Locale)!;
        if (loaded.VisibleVariant(locale) is not null)
        {
            throw Fail.Conflict(ConflictReason.VariantExists, $"The entry already has a '{locale}' variant.", "Write to it with entries.update and locale set.");
        }
        PartState? from = null;
        if (op.From is { } fromLocale)
        {
            EntryLoader.ResolveLocale(ctx, loaded.Entry, type, fromLocale);
            from = loaded.VisibleVariant(fromLocale)
                ?? throw Fail.Usage(UsageReason.BadInput, $"The entry has no '{fromLocale}' variant to copy from.",
                    $"It has: {string.Join(", ", loaded.Variants.Keys)}.");
        }
        foreach (var (path, _) in op.Fields ?? [])
        {
            if (UpdateEntryHandler.FieldOf(type, path) is { Localized: false } field)
            {
                var canonical = field.Key + path[EntryWrites.TopField(path).Length..];
                throw Fail.Usage(UsageReason.BadInput, $"'{canonical}' is an invariant field; a variant holds localized fields only.",
                    "Change invariant fields with entries.update.", [new ProblemError("/fields/" + canonical, "badInput", "Not a localized field")]);
            }
        }

        // The new variant's view: the invariant part as it is, and the localized fields from the source locale or defaults.
        var view = loaded.Invariant.CurrentFields;
        // A copied matched list is the source's list, so it is edited from the source's stored base version too.
        var copiedBases = from is not null && type.HasMatchedList
            ? type.Fields.Where(f => f.IsMatchedList(MatchedContext.Entry)).ToDictionary(f => f.Key, f => MatchedWrites.StoredBaseOf(from, f.Key))
            : null;
        // Without a source locale, a field localized since the invariant part was written starts from the value the other variants read.
        var start = type.Variant.CreateDefaults();
        foreach (var (key, value) in loaded.Fallback ?? [])
        {
            start[key] = type.FindField(key)?.UpgradeValue(value?.DeepClone()) ?? value?.DeepClone();
        }
        IReadOnlyList<ChangeRow>? changesetChanges = null;
        if (type.HasMatchedList && target.Changeset is { } sourceChangeset)
        {
            changesetChanges = [.. (await ctx.Content.GetChangesAsync(sourceChangeset.Id, ct).ConfigureAwait(false)).Where(c => c.EntryId == loaded.Entry.Id)];
        }
        MatchedWrites.Context? matched = null;
        // A new language without from gets the items of the default language (or the first language it has) with empty
        // texts; with from it is a copy, below.
        if (type.HasMatchedList && op.From is null)
        {
            matched = new MatchedWrites.Context(ctx.Schema, loaded, target, changesetChanges);
            matched.SeedNewVariant(locale, start);
        }
        foreach (var (key, value) in start)
        {
            view[key] = value?.DeepClone();
        }
        var rights = await FieldRights.ForAsync(ctx, loaded, locale, ct).ConfigureAwait(false);
        IReadOnlyList<string> notCopied = [];
        if (from is not null)
        {
            // Copying writes the fields: those the actor may not change, and those nobody can, stay as a new variant has them.
            var held = (JsonObject)view.DeepClone();
            var copied = from.CurrentFields;
            notCopied = rights.LeaveOutOfCopy(copied);
            UnknownFields.StripRetired(ctx.Schema, type, copied);
            foreach (var (key, value) in copied)
            {
                view[key] = value?.DeepClone();
            }
            EntryWrites.CheckFieldWrites(ctx, type, held, view, copied.Select(f => f.Key));
        }
        var beforeNew = type.Upgrade(view);
        var given = keepUnseenItems && type.HasMatchedList && type.HasVariants && op.Fields is not null
            ? MatchedWrites.KeepUnseenItems(ctx.Schema, type, op.Fields, beforeNew)
            : op.Fields;
        var outcome = await EntryWrites.PatchAsync(ctx, loaded, beforeNew, given, null, rights, ct, stored).ConfigureAwait(false);

        // What the new language carries to the entry's other languages, when its values change matched items.
        var carryPlan = type.HasMatchedList
            ? (matched ?? new MatchedWrites.Context(ctx.Schema, loaded, target, changesetChanges))
                .Plan(locale, beforeNew, outcome.Snapshot, given?.Select(p => EntryWrites.TopField(p.Key)).ToHashSet(StringComparer.Ordinal))
            : MatchedWrites.CarryPlan.None;

        var variantFields = type.Variant.Fields.Select(f => f.Key).ToList();
        // The part's row may exist already: the variant was added in a changeset, or in the shared draft, but not in this layer.
        var existing = loaded.Variant(locale);
        var insert = existing is null;
        var completed = await DraftCompletion.CompleteAsync(ctx, target, loaded.Entry.Id, async revision =>
        {
            PartRow row;
            if (existing is null)
            {
                row = (target.Layer is null
                    ? new PartRow(loaded.Entry.Id, locale, null, null, null, revision, CreateEntryHandler.Revisions(variantFields, revision), ctx.Now, ctx.Now)
                    : new PartRow(loaded.Entry.Id, locale, null, null, null, 0, [], ctx.Now, ctx.Now)) with { CreatedRevision = revision };
            }
            else
            {
                row = existing.Part;
            }
            if (target.Changeset is not null)
            {
                if (changesetChanges is null)
                {
                    changesetChanges = [.. (await ctx.Content.GetChangesAsync(target.Layer!.Value, ct).ConfigureAwait(false)).Where(c => c.EntryId == loaded.Entry.Id)];
                }
                Forking.EnsureNotTakenDown(existing ?? new PartState(type.Variant, row, null, null), changesetChanges);
            }
            var part = new PartState(type.Variant, row, null, null) { Layer = target.Layer, SharedInChangeset = target.Layer is null ? null : existing?.SharedDraft,
                LiveLanguage = EntryLoader.LiveLanguage(ctx.Schema, loaded.Entry, loaded.Variants) };
            return new DraftCompletion.Plan(loaded, null,
                [new DraftCompletion.PartWrite(part, outcome.Snapshot, variantFields, variantFields)
                {
                    RowFields = variantFields,
                    WrittenFields = [.. outcome.ChangedFields.Where(f => type.Variant.FindField(f) is not null)],
                    InsertPart = insert,
                    VariantCreated = new VariantCreatedPayload(locale, op.From),
                    VariantCreatedAfterSave = true,
                    Bases = copiedBases,
                }],
                carryPlan)
            {
                SummaryFromLastSavedPart = true,
            };
        }, ct).ConfigureAwait(false);
        var after = completed.Loaded;
        return new EntryWriteResult
        {
            Entry = await EntryLoader.BuildViewAsync(ctx, after, locale, ct).ConfigureAwait(false),
            Target = target.ToResult(),
            Draft = completed.Draft,
            Changes = outcome.Changes,
            OtherLocales = completed.OtherLocales,
            Warnings = [.. await EntryLoader.WarningsAsync(ctx, type, outcome.Snapshot, ct).ConfigureAwait(false), .. outcome.Notes,
                .. notCopied.Where(f => !(op.Fields ?? []).Any(p => EntryWrites.TopField(p.Key) == f)).Select(f => new WriteWarning("fieldNotCopied", "/fields/" + f,
                    $"'{f}' holds a value that {ctx.Actor.Name ?? ctx.Actor.Id} doesn't have the permission to set, so it isn't copied from '{op.From}'"))],
            Links = new WriteLinks(null, null, null),
            Undo = null,
            Unchanged = false,
            DryRun = ctx.DryRun,
        };
    }
}
