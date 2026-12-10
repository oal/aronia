using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Events;
using Aronia.Json;
using Aronia.Problems;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Operations.Entries;

/// <summary>Writing patches into an entry's shared drafts, across its invariant part and a variant.</summary>
internal static class EntryWrites
{
    /// <summary>
    /// Normalises a patch, resolves the references it contains, and applies it to <paramref name="current"/> (the
    /// entry's view in one locale). Components without keys get new ones, and keys must be unique.
    /// </summary>
    public static async ValueTask<PatchOutcome> PatchAsync(OperationContext ctx, ContentTypeSchema type, JsonObject current, JsonObject? set, IReadOnlyList<string>? unset,
        string? siteId, CancellationToken ct, Guid? layer = null)
    {
        var normalizer = new ValueNormalizer(ctx.Schema) { MaxRichTextNodes = ctx.RichText.MaxNodes, MarkdownKeys = ctx.MarkdownKeys };
        var prepared = Drafts.Prepare(type, current, set, unset, normalizer);
        await ReferenceResolver.ResolveAsync(ctx.Content, normalizer.References, ct, layer, siteId).ConfigureAwait(false);
        await ResolveBlobsAsync(ctx, type, normalizer.Blobs, ct).ConfigureAwait(false);
        var outcome = Drafts.Apply(current, prepared) with { Notes = normalizer.Notes };
        // Each part's rich text as written stays within its node limit (06).
        normalizer.CheckRichTextNodes(outcome.Snapshot);
        CheckFieldPermissions(ctx, type, outcome.ChangedFields);
        // Keys are unique within a part: the invariant part's fields, and a variant's.
        ComponentKeys.CheckUnique(ctx.Schema, type.Invariant, outcome.Snapshot);
        ComponentKeys.CheckUnique(ctx.Schema, type.Variant, outcome.Snapshot);
        return outcome;
    }

    /// <summary>
    /// Checks each blob value against <c>blobs</c>: the blob was uploaded, and its media type fits the asset's kind (an
    /// image asset holds an image). The value gets the blob's media type, size, dimensions and duration (and the
    /// upload's name when it has none), so reads need no second lookup.
    /// </summary>
    private static async ValueTask ResolveBlobsAsync(OperationContext ctx, ContentTypeSchema type, IReadOnlyList<PendingBlob> blobs, CancellationToken ct)
    {
        if (blobs.Count == 0)
        {
            return;
        }
        var rows = (await ctx.Platform.GetBlobsAsync([.. blobs.Select(b => (string)b.Node["sha256"]!).Distinct()], ct).ConfigureAwait(false))
            .ToDictionary(b => b.Sha256, StringComparer.Ordinal);
        foreach (var pending in blobs)
        {
            var sha = (string)pending.Node["sha256"]!;
            if (!rows.TryGetValue(sha, out var blob))
            {
                throw FieldValues.Invalid(pending.Field, pending.Pointer + "/sha256", $"names the blob {sha[..12]}…, which isn't uploaded", "Upload the file first (POST /uploads, aronia upload).");
            }
            if (!Media.MediaTypes.Fits(type.Manifest.AssetKind, blob.MediaType))
            {
                throw Fail.Usage(UsageReason.BadUpload, $"'{type.Key}' is an {type.Manifest.AssetKind} asset, and the blob {sha[..12]}… is {blob.MediaType}.",
                    $"Upload an {type.Manifest.AssetKind} file, or use an asset type that holds this kind of file.",
                    [new ProblemError(pending.Pointer, "badUpload", blob.MediaType)]);
            }
            pending.Node["name"] = Media.MediaTypes.SafeName((string?)pending.Node["name"] ?? (string?)blob.Metadata["name"], blob.MediaType);
            pending.Node["mediaType"] = blob.MediaType;
            pending.Node["size"] = blob.Size;
            pending.Node["width"] = blob.Width;
            pending.Node["height"] = blob.Height;
            pending.Node["duration"] = blob.Duration;
        }
    }

    /// <summary>
    /// A field marked <c>[RequiresPermission&lt;T&gt;]</c> changes only for an actor whose effective permissions include
    /// it (docs/spec/09-security.md#permissions): the rule holds for every surface because every write's patch passes here.
    /// Unchanged values sent back (a whole part replaced with what was read) need no permission.
    /// </summary>
    public static void CheckFieldPermissions(OperationContext ctx, ContentTypeSchema type, IEnumerable<string> changedFields)
    {
        foreach (var key in changedFields)
        {
            if (type.FindField(key)?.Manifest.RequiresPermission is { } permission && !ctx.Actor.HasPermission(permission))
            {
                throw Fail.Refused(RefusedReason.MissingPermission,
                    $"Changing '{type.Key}.{key}' needs the permission '{permission}', which {ctx.Actor.Name ?? ctx.Actor.Id} doesn't have.",
                    "Leave the field out of the change, or ask for a role that has the permission.");
            }
        }
    }

    /// <summary>
    /// Saves a part's draft in its layer from the entry's view after a write: the part's fields (plus values of fields
    /// the running schema doesn't know), the fields it changes relative to what is published, the published version each
    /// changed field was based on, and the conflict markers still on changed fields. A shared draft that changes nothing
    /// on a published part is removed; a changeset draft stays (the part stays in the changeset until it is removed).
    /// A changeset draft records the revision of each field whose view changed (<paramref name="viewChanged"/>). The
    /// draft's references are re-indexed.
    /// </summary>
    /// <remarks>
    /// The draft as it stood first goes to the autosave history when it was last written in an earlier bucket
    /// (<see cref="Checkpoints.AutosaveAsync"/>), and the part's edit leases are checked (<see cref="EditLeases.CheckWriteAsync"/>);
    /// schema actions, which aren't edits, pass <paramref name="autosave"/> false and do neither.
    /// </remarks>
    /// <returns>The saved draft, or null when none remains.</returns>
    public static async ValueTask<DraftRow?> SaveDraftAsync(OperationContext ctx, PartState part, JsonObject view, Guid? parentId, long revision, CancellationToken ct,
        IEnumerable<string>? viewChanged = null, bool autosave = true)
    {
        if (autosave)
        {
            // An edit: someone else's edit lease on the part warns it (or refuses it, with blocking leases).
            await EditLeases.CheckWriteAsync(ctx, part.Part.EntryId, part.Locale, part.Layer, ct).ConfigureAwait(false);
            await Checkpoints.AutosaveAsync(ctx, part, parentId, ct).ConfigureAwait(false);
        }
        var schema = part.Schema;
        var fields = schema.Upgrade(view);
        var snapshot = schema.Carry(fields, part.RawCurrent);
        var changed = schema.ChangedFields(fields, part.BaseFields);
        changed.AddRange(part.UnknownChangedFields.Where(f => !changed.Contains(f)));
        var entryId = part.Part.EntryId;
        var layer = part.Layer;

        if (changed.Count == 0 && part.Published is not null && layer is null)
        {
            await ctx.Content.DeleteDraftAsync(entryId, part.Locale, null, ct).ConfigureAwait(false);
            return null;
        }

        var bases = new JsonObject();
        foreach (var field in changed)
        {
            bases[field] = part.Draft?.Bases[field]?.DeepClone() ?? (JsonNode?)part.Base?.Id.ToString();
        }
        JsonObject? fieldRevisions = null;
        if (layer is not null)
        {
            fieldRevisions = (JsonObject)(part.Draft?.FieldRevisions ?? part.Part.PublishedFieldRevisions).DeepClone();
            foreach (var field in viewChanged ?? [])
            {
                fieldRevisions[field] = revision;
            }
        }
        var conflicts = Conflicts.OnlyChanged(part.Draft?.Conflicts ?? [], changed);
        var draft = new DraftRow(entryId, part.Locale, layer, revision, snapshot, part.IsInvariant ? parentId : null, changed, bases, conflicts, ctx.Actor.ToRef(), ctx.Now)
        {
            FieldRevisions = fieldRevisions,
        };
        await ctx.Content.SaveDraftAsync(draft, ct).ConfigureAwait(false);
        await ctx.Content.ReplaceDraftReferencesAsync(entryId, part.Locale, layer, DraftReferences(ctx.Schema, part.Schema, entryId, part.Locale, layer, fields, changed), ct).ConfigureAwait(false);
        return draft;
    }

    /// <summary>
    /// Refuses a term parent that would make a cycle: the term itself, or a term that has it among its ancestors (in any
    /// layer, from the reference index). This is early feedback; concurrent writes can each pass it, so the publish
    /// checks the published ancestry again under the publish lock (<see cref="Publishing.CheckTermParentAsync"/>).
    /// </summary>
    public static async ValueTask CheckTermParentAsync(OperationContext ctx, ContentTypeSchema type, Guid entryId, JsonObject snapshot, CancellationToken ct)
    {
        if (!type.IsTerm || snapshot["parent"] is not JsonObject parent || !Guid.TryParse((string?)parent["id"], out var parentId))
        {
            return;
        }
        var seen = new HashSet<Guid>();
        var pending = new Queue<Guid>([parentId]);
        while (pending.Count > 0)
        {
            var id = pending.Dequeue();
            if (id == entryId)
            {
                throw Fail.Validation(ValidationReason.FieldInvalid, "A field value is invalid",
                    parentId == entryId ? "'parent' can't be the term itself." : "'parent' would make a cycle: the parent term is under this term.",
                    "Choose a parent that isn't this term or one of its descendants.",
                    [new ProblemError("/fields/parent", "fieldInvalid", "The parent would make a cycle")]);
            }
            if (!seen.Add(id))
            {
                continue;
            }
            foreach (var row in await ctx.Content.GetReferencesFromAsync(id, publishedOnly: false, ct).ConfigureAwait(false))
            {
                if (row.FieldPath == "parent")
                {
                    pending.Enqueue(row.ToEntryId);
                }
            }
        }
    }

    /// <summary>A draft's rows in the reference index: the references in the fields it changes (its other fields are the published version's).</summary>
    public static IReadOnlyList<ReferenceRow> DraftReferences(ContentSchema schema, PartSchema part, Guid entryId, string locale, Guid? changesetId, JsonObject fields, IReadOnlyCollection<string> changed) =>
        [.. ValueWalker.References(schema, part, part.Upgrade(fields))
            .Where(r => changed.Contains(TopField(r.Path)))
            .Select(r => Row(entryId, locale, null, changesetId, true, r))];

    /// <summary>A version's rows in the reference index.</summary>
    public static IReadOnlyList<ReferenceRow> VersionReferences(ContentSchema schema, PartSchema part, Guid entryId, string locale, Guid versionId, JsonObject fields) =>
        [.. ValueWalker.References(schema, part, part.Upgrade(fields)).Select(r => Row(entryId, locale, versionId, null, false, r))];

    private static ReferenceRow Row(Guid entryId, string locale, Guid? versionId, Guid? changesetId, bool draft, ReferenceOccurrence r) =>
        new(entryId, locale, versionId, changesetId, draft, false, r.Path, r.Target, Kind(r.Kind), r.Required);

    public static string Kind(ReferenceKind kind) => kind switch
    {
        ReferenceKind.Asset => "asset",
        ReferenceKind.Link => "link",
        ReferenceKind.RichTextLink => "richTextLink",
        ReferenceKind.Component => "component",
        _ => "ref",
    };

    /// <summary>The top-level field of a path (<c>sections</c> in <c>sections[k:7Hq2].headline</c>).</summary>
    public static string TopField(string path)
    {
        var end = path.IndexOfAny(['.', '[']);
        return end < 0 ? path : path[..end];
    }

    public static void EmitDraftSaved(OperationContext ctx, Guid entryId, PartState part, long revision, IReadOnlyList<string> changedFields, IEnumerable<string> fields) =>
        ctx.Emit(EventTypes.EntryDraftSaved, entryId, part.Layer,
            new DraftSavedPayload(part.IsInvariant ? null : part.Locale, revision, changedFields, [.. fields]),
            AroniaJson.Context.DraftSavedPayload);

    /// <summary>
    /// Normalises and resolves a patch for an entry in a layer: references must point to entries that exist outside
    /// changesets, or in the changeset written to.
    /// </summary>
    public static ValueTask<PatchOutcome> PatchAsync(OperationContext ctx, LoadedEntry loaded, JsonObject current, JsonObject? set, IReadOnlyList<string>? unset, CancellationToken ct) =>
        PatchAsync(ctx, loaded.Type, current, set, unset, loaded.Entry.SiteId, ct, loaded.Layer);
}
