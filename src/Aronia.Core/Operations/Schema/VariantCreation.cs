using Aronia.Content;
using Aronia.Operations.Entries;
using Aronia.Storage;

namespace Aronia.Operations.Schema;

/// <summary>
/// The <see cref="Aronia.Schema.SchemaActionKind.CreateVariants"/> action for one entry: its type gained its first
/// localized field, so without variants it would be live in no locale (docs/spec/03-content-model.md). Each of the
/// entry's locales gets a variant holding the localized fields' values from the invariant part, with the entry's
/// published state kept: a published variant version where the invariant part is published (an unpublished one's last
/// version where it was unpublished), and, in every layer whose invariant draft changes a localized field (or where
/// the entry was never published), a variant draft with those values. The invariant drafts stop listing the fields.
/// Runs under the plan's publish and entry locks; one entry is one unit of work, so a resumable run (M3) can commit
/// between batches.
/// </summary>
internal static class VariantCreation
{
    public static async ValueTask CreateAsync(OperationContext ctx, Guid id, ICollection<string> tags, CancellationToken ct)
    {
        if (await ctx.Content.GetEntryAsync(id, ct).ConfigureAwait(false) is not { } entry || ctx.Schema.FindType(entry.Type) is not { HasVariants: true } type)
        {
            return;
        }
        var parts = await ctx.Content.GetPartsAsync(id, ct).ConfigureAwait(false);
        if (parts.FirstOrDefault(p => p.Locale == PartRow.Invariant) is not { } invariant)
        {
            return;
        }
        var locales = EntryLoader.EntryLocales(ctx.Schema, entry).Where(l => parts.All(p => p.Locale != l)).ToList();
        if (locales.Count == 0)
        {
            return;
        }

        // What the invariant part is (or was last) published as: the localized fields' values the variants start from.
        VersionRow? baseVersion = null;
        if (invariant.PublishedVersionId is { } publishedId)
        {
            baseVersion = (await ctx.Content.GetVersionsAsync([publishedId], ct).ConfigureAwait(false)).FirstOrDefault();
        }
        else if (invariant.FirstPublishedAt is not null)
        {
            baseVersion = (await ctx.Content.GetLastVersionsAsync(id, [PartRow.Invariant], ct).ConfigureAwait(false)).FirstOrDefault();
        }

        baseVersion = baseVersion is null ? null : baseVersion with { Data = ctx.Schema.History.Rekey(type, baseVersion.Data, baseVersion.SchemaHash) };

        var revision = await ctx.Content.NextRevisionAsync(id, ct).ConfigureAwait(false);
        var variantFields = type.Variant.Fields.Select(f => f.Key).ToList();
        foreach (var locale in locales)
        {
            // The part first (versions belong to it), then its version, then the part pointing at it.
            var revisions = CreateEntryHandler.Revisions(variantFields, revision);
            var part = new PartRow(id, locale, null, null, null, revision, revisions, ctx.Now, ctx.Now) { CreatedRevision = revision };
            await ctx.Content.InsertPartAsync(part, ct).ConfigureAwait(false);
            if (baseVersion is null)
            {
                continue;
            }
            var data = type.Variant.Upgrade(baseVersion.Data);
            var version = new VersionRow(ctx.NewId(), id, locale, await ctx.Content.GetLastVersionNumberAsync(id, locale, ct).ConfigureAwait(false) + 1,
                "published", data, null, ctx.VersionHash, [], null, ctx.Actor.ToRef(), ctx.Now);
            await ctx.Content.InsertVersionAsync(version, ct).ConfigureAwait(false);
            await ctx.Content.InsertVersionReferencesAsync(EntryWrites.VersionReferences(ctx.Schema, type.Variant, id, locale, version.Id, data), ct).ConfigureAwait(false);
            var published = invariant.PublishedVersionId is not null;
            await ctx.Content.UpdatePartAsync(part with
            {
                PublishedVersionId = published ? version.Id : null,
                PublishedAt = published ? invariant.PublishedAt : null,
                FirstPublishedAt = invariant.FirstPublishedAt,
                PublishedRevision = revision,
                PublishedFieldRevisions = (System.Text.Json.Nodes.JsonObject)revisions.DeepClone(),
            }, ct).ConfigureAwait(false);
            await ctx.Content.SetPublishedReferencesAsync(id, locale, published ? version.Id : null, version.Id, null, ct).ConfigureAwait(false);
        }

        // Drafts, layer by layer: the variants take the invariant draft's changes to localized fields.
        var drafts = await ctx.Content.GetDraftsAsync(id, ct).ConfigureAwait(false);
        foreach (var layer in drafts.Where(d => d.Locale == PartRow.Invariant).Select(d => d.ChangesetId).Distinct().ToList())
        {
            var loaded = await EntryLoader.LoadAsync(ctx, new EntryRef(id), lockEntry: false, ct, includeDeleted: true, layer: layer).ConfigureAwait(false);
            var current = loaded.Invariant;
            if (current.Draft is not { } draft)
            {
                continue;
            }
            var localizedChanges = draft.ChangedFields.Where(f => type.FindField(f) is { Localized: true }).ToList();
            if (layer is { } changesetId)
            {
                // The changeset's drafts are written again (new variants, moved changes): an approval of it as it was is dropped.
                ctx.RecordContentChange(changesetId);
            }
            foreach (var (locale, variant) in loaded.Variants)
            {
                // A variant's view already reads the invariant part's values (published and drafted) for fields it hasn't set.
                if ((variant.Base is null && locales.Contains(locale)) || localizedChanges.Count > 0)
                {
                    var view = variant.CurrentFields;
                    if (locales.Contains(locale))
                    {
                        // A new variant's version holds the published values; the invariant draft's changes go over them.
                        foreach (var key in localizedChanges)
                        {
                            if (type.FindField(key)!.TryRead(draft.Data, out var value))
                            {
                                view[key] = value?.DeepClone();
                            }
                        }
                    }
                    await EntryWrites.SaveDraftAsync(ctx, variant, view, null, revision, ct, localizedChanges, autosave: false).ConfigureAwait(false);
                }
            }
            if (localizedChanges.Count > 0)
            {
                // The invariant draft keeps the values (an older replica may read them), but no longer changes those fields.
                await EntryWrites.SaveDraftAsync(ctx, current, current.CurrentFields, draft.ParentId, revision, ct, autosave: false).ConfigureAwait(false);
            }
        }

        if (entry is { Lifecycle: "active", CreatedIn: null })
        {
            // The published documents are projected again (the variant reads what the invariant part published), so
            // the schema.applied event names the entry for cache purges.
            tags.Add($"e:{id}");
            await Publishing.ProjectAsync(ctx, await EntryLoader.LoadAsync(ctx, new EntryRef(id), lockEntry: false, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
        }
        await DraftProjection.RefreshAsync(ctx, id, ct).ConfigureAwait(false);
    }
}
