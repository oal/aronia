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
    /// entry's view in one locale). Components without keys get new ones, and keys must be unique. <paramref name="stored"/>
    /// is what the values were copied from, when that isn't the entry as it is: a version, or another entry
    /// (<see cref="UnknownFields"/>). When the patch changes nothing, the outcome's snapshot is <paramref name="current"/> itself.
    /// <paramref name="held"/> is what the field rules compare with, when that isn't <paramref name="current"/> alone.
    /// <paramref name="rights"/> says which fields the actor may change: a nested one they may not, which a whole value leaves
    /// out, keeps its value.
    /// </summary>
    public static async ValueTask<PatchOutcome> PatchAsync(OperationContext ctx, ContentTypeSchema type, JsonObject current, JsonObject? set, IReadOnlyList<string>? unset,
        string? siteId, FieldRights rights, CancellationToken ct, Guid? layer = null, JsonObject? stored = null, IReadOnlyDictionary<Guid, EntryHead>? heads = null,
        HeldValues? held = null, IReadOnlySet<string>? freshKeysInFields = null)
    {
        var unknown = UnknownFields.For(ctx.Schema, type, current, stored);
        var normalizer = new ValueNormalizer(ctx.Schema) { MaxRichTextNodes = ctx.RichText.MaxNodes, MarkdownKeys = ctx.MarkdownKeys, ParsedMarkdown = ctx.ParsedMarkdown, Unknown = unknown, KeepsLeftOut = rights.Keeps };
        var prepared = Drafts.Prepare(type, current, set, unset, normalizer, freshKeysInFields);
        // A whole value written without a retired field it holds keeps that field's value (it is read-only).
        RetiredFields.Carry(ctx.Schema, current, prepared);
        // And so does a nested field only a newer content model has.
        unknown?.Carry(prepared);
        // And one the actor may not change. In a fork the write is judged as what it gives against what the changeset shows,
        // and what it leaves out is then the shared draft's.
        var carried = rights.Carry(held?.Before ?? current, prepared, normalizer.LeftOut);
        await ReferenceResolver.ResolveAsync(ctx.Content, normalizer.References, ctx.Schema, heads, ct, layer, siteId, ctx.Actor.ReadsSite, ctx.KeepsDeletedReferences).ConfigureAwait(false);
        await ResolveBlobsAsync(ctx, type, normalizer.Blobs, ct).ConfigureAwait(false);
        // A patch that changes nothing has current itself as its snapshot: every caller builds current for the write alone.
        var outcome = Drafts.Apply(current, prepared, copyUnchanged: false) with { Notes = normalizer.Notes };
        CheckFieldWrites(ctx, type, current, outcome.Snapshot, held is null ? outcome.ChangedFields : Drafts.ChangedFields(type, outcome.Snapshot, held.Before), held);
        if (held is not null && normalizer.LeftOut.Count > 0)
        {
            // Where the shared draft has no such value (its object is null, or the item gone), that is the default.
            foreach (var (fields, field) in carried)
            {
                fields[field.Key] = field.CreateDefault();
            }
            rights.Carry(held.Shared, prepared, normalizer.LeftOut);
            outcome = Drafts.Apply(current, prepared, copyUnchanged: false) with { Notes = normalizer.Notes };
        }
        // Each part's rich text as written stays within its node limit (06).
        normalizer.CheckRichTextNodes(outcome.Snapshot);
        // Keys are unique within a part: the invariant part's fields, and a variant's.
        // A part is looked through only when the patch writes a value that can hold one.
        foreach (var part in new[] { type.Invariant, type.Variant })
        {
            if (prepared.Any(c => part.FindField(c.Field) is not null && (c.Schema is null || ComponentKeys.CanHold(c.Schema))))
            {
                ComponentKeys.CheckUnique(ctx.Schema, part, outcome.Snapshot);
            }
        }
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
    /// The field rules a write must keep, at every depth: inside plain objects, lists of them and components, whether the
    /// patch named the nested path or wrote a whole value around it (a list op, a whole object). Each rule compares the
    /// field's value before and after the write, so a value sent back unchanged is always accepted:
    /// <list type="bullet">
    /// <item>A field a newer content model renamed (on an older replica in a rolling deploy) can't change here.</item>
    /// <item>A <c>[Retired]</c> field is read-only: still served until it is pruned.</item>
    /// <item>A field marked <c>[RequiresPermission&lt;T&gt;]</c> changes only for an actor whose effective permissions
    /// include it (docs/spec/09-security.md#permissions).</item>
    /// </list>
    /// The rules hold for every surface because every write's patch passes here. A new item (or component) is compared
    /// with the field's default, so leaving such a field empty is accepted; removing an item writes none of its fields, and
    /// a whole value that leaves a retired field empty, or leaves out one the actor may not change, keeps its value
    /// (<see cref="RetiredFields.Carry"/>, <see cref="FieldRights.Carry"/>). A field nobody can
    /// change (retired, or renamed by a newer model) may also have the value it has in either view of <paramref name="held"/>,
    /// whose own values before the write the rules then go by.
    /// </summary>
    public static void CheckFieldWrites(OperationContext ctx, ContentTypeSchema type, JsonObject before, JsonObject after, IEnumerable<string> changedFields,
        HeldValues? held = null)
    {
        foreach (var key in changedFields)
        {
            if (type.FindField(key) is not { } field)
            {
                continue;
            }
            if (HasRules(ctx, ctx.Schema, field, []))
            {
                var also = held is null ? null : new[] { held.Shown, held.Shared }.Select(v => Sites(ctx.Schema, field, v)).ToList();
                foreach (var site in ChangedSites(ctx.Schema, field, held?.Before ?? before, after, also, f => Ruled(ctx, f), f => Narrowed(ctx, f)))
                {
                    Written(ctx, type, site);
                }
            }
            if (ctx.Schema.Applied is { } applied)
            {
                CheckUnknownWrites(ctx, applied, type, field, before, after);
            }
        }
    }

    /// <summary>
    /// The storage-free part of a write's field rules: storage rules (retired and newer keys) on the fields a patch
    /// changes, with the same walk through objects, items and components as <see cref="CheckFieldWrites"/>. A plan check
    /// calls this so it refuses what applying refuses without reading stored values.
    /// </summary>
    internal static IReadOnlyList<ProblemException> ReadOnlyProblems(ContentSchema schema, ContentTypeSchema type, JsonObject before, JsonObject after, IEnumerable<string> changedFields)
    {
        var problems = new List<ProblemException>();
        foreach (var key in changedFields)
        {
            if (type.FindField(key) is not { } field || !HasReadOnly(schema, field, []))
            {
                continue;
            }
            foreach (var site in ChangedSites(schema, field, before, after, null, ReadOnly, _ => false))
            {
                if (ReadOnlyProblem(type, site) is { } problem)
                {
                    problems.Add(problem);
                }
            }
        }
        return problems;
    }

    private static bool HasReadOnly(ContentSchema schema, FieldSchema field, HashSet<string> seen)
    {
        if (ReadOnly(field))
        {
            return true;
        }
        IEnumerable<IFieldSet> inner = field.Kind switch
        {
            FieldKind.Object or FieldKind.Objects when field.Object is { } obj => [obj],
            FieldKind.Component or FieldKind.Components or FieldKind.RichText =>
                field.Components.Where(seen.Add).Select(schema.FindType).OfType<IFieldSet>(),
            _ => [],
        };
        return inner.Any(set => set.Fields.Any(f => HasReadOnly(schema, f, seen)));
    }

    private static IEnumerable<FieldSite> ChangedSites(ContentSchema schema, FieldSchema field, JsonObject before, JsonObject after,
        IReadOnlyList<Dictionary<string, FieldSite>>? also, Func<FieldSchema, bool> ruled, Func<FieldSchema, bool> narrowed) =>
        ChangedSites(Sites(schema, field, before), Sites(schema, field, after), also, ruled, narrowed);

    private static IEnumerable<FieldSite> ChangedSites(Dictionary<string, FieldSite> old, Dictionary<string, FieldSite> now,
        IReadOnlyList<Dictionary<string, FieldSite>>? also, Func<FieldSchema, bool> ruled, Func<FieldSchema, bool> narrowed)
    {
        var changed = new List<FieldSite>();
        foreach (var (path, site) in now)
        {
            if ((ruled(site.Field) || narrowed(site.Field)) && !Same(site.Field, old.TryGetValue(path, out var prior) ? prior.Value : null, site.Value) && !HeldElsewhere(site))
            {
                changed.Add(site);
            }
        }
        foreach (var (path, site) in old)
        {
            // Gone with plain objects set to null around it (not with a removed item or component): its value is
            // cleared, which is a write.
            if ((ruled(site.Field) || narrowed(site.Field)) && !now.ContainsKey(path) && !Same(site.Field, site.Value, null) && ClearedByObject(path, old, now))
            {
                changed.Add(site);
            }
        }
        return changed;

        // The value a field nobody can change has in another view of the entry.
        bool HeldElsewhere(FieldSite site) =>
            ReadOnly(site.Field) && also?.Any(view => view.TryGetValue(site.Path, out var held) && Same(site.Field, held.Value, site.Value)) == true;
    }

    /// <summary>
    /// The same for nested fields only the <paramref name="applied"/> model has, by its rules, on a host with an older one: they
    /// change with a whole value from elsewhere (a restored version) or a plain object set to null.
    /// </summary>
    private static void CheckUnknownWrites(OperationContext ctx, ContentSchema applied, ContentTypeSchema type, FieldSchema field, JsonObject before, JsonObject after)
    {
        var (held, written) = (NestedSets(ctx.Schema, field, before), NestedSets(ctx.Schema, field, after));
        Dictionary<string, FieldSite>? old = null, now = null;
        foreach (var path in held.Keys.Union(written.Keys))
        {
            var inBefore = held.TryGetValue(path, out var b);
            var inAfter = written.TryGetValue(path, out var a);
            if (inBefore && inAfter && a.Set != b.Set)
            {
                inBefore = false; // another type of component under the key
            }
            var set = inAfter ? a.Set : b.Set;
            foreach (var key in (inBefore ? b.Fields : []).Concat(inAfter ? a.Fields : []).Select(p => p.Key).Distinct(StringComparer.Ordinal))
            {
                var (from, to) = (inBefore ? b.Fields[key] : null, inAfter ? a.Fields[key] : null);
                if (!UnknownFields.IsUnknown(set, key) || JsonNode.DeepEquals(from, to) ||
                    (!inAfter && !ClearedByObject(path + ".", old ??= Sites(ctx.Schema, field, before), now ??= Sites(ctx.Schema, field, after))))
                {
                    continue;
                }
                foreach (var theirs in UnknownFields.AppliedFields(set, key))
                {
                    // One this model has under an earlier key goes by both models' rules already.
                    if (!theirs.ReadKeys.Any(k => set.FindField(k) is not null) && HasRules(ctx, applied, theirs, []))
                    {
                        foreach (var site in ChangedSites(Theirs(theirs, from), Theirs(theirs, to), null, f => Ruled(ctx, f), f => Narrowed(ctx, f)))
                        {
                            Written(ctx, type, site);
                        }
                    }
                }
            }

            Dictionary<string, FieldSite> Theirs(FieldSchema theirs, JsonNode? value) =>
                Sites(applied, theirs, new JsonObject { [theirs.Key] = theirs.UpgradeValue(value?.DeepClone()) })
                    .ToDictionary(s => s.Key, s => s.Value with { Path = $"{path}.{s.Value.Path}", Pointer = (inAfter ? a.Pointer : b.Pointer) + s.Value.Pointer["/fields".Length..] }, StringComparer.Ordinal);
        }
    }

    /// <summary>Every object of nested fields under a top-level field, by path: plain objects, and the fields of items and components.</summary>
    private static Dictionary<string, (IFieldSet Set, JsonObject Fields, string Pointer)> NestedSets(ContentSchema schema, FieldSchema field, JsonObject values)
    {
        var sets = new Dictionary<string, (IFieldSet, JsonObject, string)>(StringComparer.Ordinal);
        foreach (var site in ValueWalker.Fields(schema, new ValueWalker.OneField(field), values))
        {
            if (site.Field is { Kind: FieldKind.Object, Object: { } obj } && site.Value is JsonObject fields)
            {
                sets.TryAdd(site.Path, (obj, fields, site.Pointer));
            }
        }
        foreach (var item in ValueWalker.Components(schema, new ValueWalker.OneField(field), values))
        {
            IFieldSet? set = item.Field.Kind == FieldKind.Objects ? item.Field.Object : (string?)(item.Item["componentType"] ?? item.Item["type"]) is { } key ? schema.FindType(key) : null;
            if (set is not null && !item.IsShared && item.Item["fields"] is JsonObject fields)
            {
                sets.TryAdd(item.Path, (set, fields, item.Pointer + "/fields"));
            }
        }
        return sets;
    }

    /// <summary>
    /// A changed field with a rule: refused when the rule keeps the actor from changing it; a field permission a limited
    /// grant gives only somewhere is asked for again where the entry is, with its draft write
    /// (docs/spec/09-security.md#grant-limits-m21).
    /// </summary>
    private static void Written(OperationContext ctx, ContentTypeSchema type, FieldSite site)
    {
        if (Ruled(ctx, site.Field))
        {
            Refuse(ctx, type, site);
        }
        ctx.FieldPermissionsWritten.UnionWith(site.Field.RequiredPermissions);
    }

    /// <summary>Whether a field's permission is one the actor holds only through a limited grant.</summary>
    internal static bool Narrowed(OperationContext ctx, FieldSchema field) =>
        ctx.Actor.Limited && field.RequiredPermissions.Any(p => !ctx.Actor.HasPermissionEverywhere(p));

    /// <summary>Whether a rule keeps this actor from changing the field.</summary>
    private static bool Ruled(OperationContext ctx, FieldSchema field) =>
        ReadOnly(field) || field.MissingPermission(ctx.Actor) is not null;

    /// <summary>Whether nobody can change the field here: it is retired, or a newer model renamed it.</summary>
    internal static bool ReadOnly(FieldSchema field) => field.Retired || field.NewerKeys.Count > 0;

    /// <summary>Whether a field, or any field its values can hold, has a rule (most don't: their values aren't walked).</summary>
    internal static bool HasRules(OperationContext ctx, ContentSchema schema, FieldSchema field, HashSet<string> seen)
    {
        if (Ruled(ctx, field) || Narrowed(ctx, field))
        {
            return true;
        }
        IEnumerable<IFieldSet> inner = field.Kind switch
        {
            FieldKind.Object or FieldKind.Objects when field.Object is { } obj => [obj],
            FieldKind.Component or FieldKind.Components or FieldKind.RichText =>
                field.Components.Where(seen.Add).Select(schema.FindType).OfType<IFieldSet>(),
            _ => [],
        };
        return inner.Any(set => set.Fields.Any(f => HasRules(ctx, schema, f, seen)));
    }

    /// <summary>
    /// Whether a path gone after a write went with a plain object set to null around it: the nearest enclosing field
    /// still there is a plain object, and every one between is too (an item or component removed on the way is a removal).
    /// </summary>
    private static bool ClearedByObject(string path, Dictionary<string, FieldSite> old, Dictionary<string, FieldSite> now)
    {
        for (var parent = Parent(path); parent is not null; parent = Parent(parent))
        {
            if (now.TryGetValue(parent, out var holder))
            {
                return holder.Field.Kind == FieldKind.Object;
            }
            if (!old.TryGetValue(parent, out var gone) || gone.Field.Kind != FieldKind.Object)
            {
                return false;
            }
        }
        return false;
    }

    /// <summary>The path of the field or item that holds a path's last field, or null at the top.</summary>
    private static string? Parent(string path)
    {
        var dot = path.LastIndexOf('.');
        return dot < 0 ? null : path[..dot];
    }

    private static void Refuse(OperationContext ctx, ContentTypeSchema type, FieldSite site)
    {
        if (ReadOnlyProblem(type, site) is { } readOnly)
        {
            throw readOnly;
        }
        var field = site.Field;
        var permission = field.MissingPermission(ctx.Actor);
        throw Fail.Refused(RefusedReason.MissingPermission,
            $"Changing '{type.Key}.{site.Path}' needs the permission '{permission}', which {ctx.Actor.Name ?? ctx.Actor.Id} doesn't have.",
            "Leave the field out of the change, or ask for a role that has the permission.");
    }

    /// <summary>The storage-free refusal for a field nobody may change (retired or renamed by a newer model); null for any other field.</summary>
    internal static ProblemException? ReadOnlyProblem(ContentTypeSchema type, FieldSite site)
    {
        var field = site.Field;
        if (field.NewerKeys.Count > 0)
        {
            return Fail.Unavailable(UnavailableReason.SchemaAhead,
                $"'{site.Path}' was renamed to '{field.NewerKeys[0]}' by a newer content model this database has applied, so this (older) host can't write it.",
                "Retry on a host running the newer model; the rolling deploy is still in progress.");
        }
        if (field.Retired)
        {
            return Fail.Usage(UsageReason.ReadOnlyField, $"'{site.Path}' is retired: it is still served, read-only, until it is pruned.",
                "Write the field that replaces it, or remove [Retired] to make it writable again.",
                [new ProblemError(site.Pointer, "readOnlyField", "The field is retired")]);
        }
        return null;
    }

    /// <summary>Every field under (and including) a top-level field, by path.</summary>
    private static Dictionary<string, FieldSite> Sites(ContentSchema schema, FieldSchema field, JsonObject values)
    {
        var sites = new Dictionary<string, FieldSite>(StringComparer.Ordinal);
        foreach (var site in ValueWalker.Fields(schema, new ValueWalker.OneField(field), values))
        {
            sites.TryAdd(site.Path, site);
        }
        return sites;
    }

    /// <summary>Equal values, or both empty (absent, null or the field's default).</summary>
    internal static bool Same(FieldSchema field, JsonNode? a, JsonNode? b) =>
        LooseEquals(a, b) || (Empty(field, a) && Empty(field, b));

    /// <summary>
    /// Deep equality where an object's absent property equals null: a value stored before a nested field existed reads
    /// back with that field null, and sending it back changes nothing.
    /// </summary>
    internal static bool LooseEquals(JsonNode? a, JsonNode? b)
    {
        switch (a, b)
        {
            case (JsonObject x, JsonObject y):
                foreach (var (key, value) in x)
                {
                    if (!LooseEquals(value, y[key]))
                    {
                        return false;
                    }
                }
                foreach (var (key, value) in y)
                {
                    if (!x.ContainsKey(key) && value is not null)
                    {
                        return false;
                    }
                }
                return true;
            case (JsonArray x, JsonArray y):
                if (x.Count != y.Count)
                {
                    return false;
                }
                for (var i = 0; i < x.Count; i++)
                {
                    if (!LooseEquals(x[i], y[i]))
                    {
                        return false;
                    }
                }
                return true;
            default:
                return JsonNode.DeepEquals(a, b);
        }
    }

    private static bool Empty(FieldSchema field, JsonNode? value) => value is null || JsonNode.DeepEquals(value, field.CreateDefault());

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
    /// schema actions, which aren't edits, pass <paramref name="autosave"/> false and do neither. <paramref name="merged"/> is the part's
    /// draft with another layer's merged into it: its bases, markers and author are the ones saved, while the history and the leases go by
    /// the draft as it stands.
    /// </remarks>
    /// <returns>The saved draft, or null when none remains.</returns>
    public static async ValueTask<DraftRow?> SaveDraftAsync(OperationContext ctx, PartState part, JsonObject view, Guid? parentId, long revision, CancellationToken ct,
        IEnumerable<string>? viewChanged = null, bool autosave = true, bool checkpointBeforeRemoval = false, JsonObject? checkpointBefore = null,
        IReadOnlyList<string>? unknownChanged = null, PartState? checkpointPart = null, DraftRow? merged = null, bool carriedOnly = false, bool checkAccess = true,
        Action<VersionRow>? onCheckpoint = null, IReadOnlyDictionary<string, JsonNode?>? bases = null)
    {
        if (autosave)
        {
            if (checkAccess)
            {
                // Grant limits: the entry where this layer has it, and where a changed route anchor takes it (ADR 0033).
                await CheckLimitsAsync(ctx, part, view, ct).ConfigureAwait(false);
                // An edit: someone else's edit lease on the part warns it (or refuses it, with blocking leases). A claim meets it only when this save changes its field.
                await EditLeases.CheckWriteAsync(ctx, part.Part.EntryId, part.Locale, part.Layer, ct, viewChanged?.ToList()).ConfigureAwait(false);
            }
            if (checkpointBeforeRemoval)
            {
                // Whether there is a draft to keep is decided on the part as it stood before any fork into a changeset.
                if (await Checkpoints.RemovalAsync(ctx, checkpointPart ?? part, parentId, ct, checkpointBefore).ConfigureAwait(false) is { } kept)
                {
                    onCheckpoint?.Invoke(kept);
                }
            }
            else
            {
                await Checkpoints.AutosaveAsync(ctx, part, parentId, ct).ConfigureAwait(false);
            }
        }
        if (merged is not null)
        {
            part = part with { Draft = merged };
        }
        var schema = part.Schema;
        var fields = schema.Upgrade(view);
        var changed = schema.ChangedFrom(fields, part.BaseStored);
        schema.CarryInto(fields, part.RawCarried);
        if (part.Published is null && part.LastPublished is null)
        {
            // An emptied matched list in a never-published language equals the empty default, but it is an edit:
            // keep its field changed so its removal reaches the languages that enter the changeset later.
            var before = part.CurrentFields;
            var edited = schema.Fields
                .Where(f => f.IsMatchedList(MatchedContext.Entry) && !changed.Contains(f.Key, StringComparer.Ordinal) &&
                    (part.Draft?.ChangedFields.Contains(f.Key, StringComparer.Ordinal) == true ||
                     !Drafts.SameValue(fields[f.Key], before[f.Key])))
                .Select(f => f.Key).ToHashSet(StringComparer.Ordinal);
            if (edited.Count > 0)
            {
                changed = [.. schema.Fields.Select(f => f.Key).Where(k => changed.Contains(k, StringComparer.Ordinal) || edited.Contains(k))];
            }
        }
        if (unknownChanged is not null)
        {
            // An explicit set of unknown changed fields (changesets.updateScheduled's merge): their values come from view.
            foreach (var field in unknownChanged)
            {
                if (view.TryGetPropertyValue(field, out var value))
                {
                    fields[field] = value?.DeepClone();
                }
                else
                {
                    fields.Remove(field);
                }
                if (!changed.Contains(field))
                {
                    changed.Add(field);
                }
            }
        }
        else
        {
            changed.AddRange(part.UnknownChangedFields.Where(f => !changed.Contains(f)));
        }
        var snapshot = fields;
        // A changeset's value kept under a marker stays until someone decides, also when the draft's own value is the published one.
        changed.AddRange(Conflicts.Kept(part.Draft?.Conflicts ?? []).Where(f => !changed.Contains(f)));
        var entryId = part.Part.EntryId;
        var layer = part.Layer;

        if (changed.Count == 0 && part.Published is not null && layer is null)
        {
            await ctx.Content.DeleteDraftAsync(entryId, part.Locale, null, ct).ConfigureAwait(false);
            // The other parts this write changed stand beside what is published.
            await ctx.Content.RecordBesideAsync(entryId, null, revision, ct).ConfigureAwait(false);
            return null;
        }

        var newBases = new JsonObject();
        foreach (var field in changed)
        {
            // A field keeps the base it was first changed from, also when that is none: nothing was live then.
            // A write that took another draft's list names the base that list was edited from.
            newBases[field] = bases is not null && bases.TryGetValue(field, out var given)
                ? given?.DeepClone()
                : part.Draft is { } old && old.ChangedFields.Contains(field) && old.Bases.TryGetPropertyValue(field, out var kept)
                    ? kept?.DeepClone()
                    : part.BaseOf(field);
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
        var draft = new DraftRow(entryId, part.Locale, layer, revision, snapshot, part.IsInvariant ? parentId : null, changed, newBases, conflicts, merged?.UpdatedBy ?? ctx.Actor.ToRef(), ctx.Now)
        {
            FieldRevisions = fieldRevisions,
            // A shared draft with no changed fields has nothing of a carry left in it. A changeset's draft keeps
            // the flag: an empty changeset draft of an unpublished language is still only the carry's.
            CarriedOnly = carriedOnly && (layer is not null || changed.Count > 0),
        };
        await ctx.Content.SaveDraftAsync(draft, ct).ConfigureAwait(false);
        await ctx.Content.RecordBesideAsync(entryId, layer, revision, ct).ConfigureAwait(false);
        await ctx.Content.ReplaceDraftReferencesAsync(entryId, part.Locale, layer, DraftReferences(ctx.Schema, part.Schema, entryId, part.Locale, layer, fields, changed, upgraded: true), ct).ConfigureAwait(false);
        return draft;
    }

    /// <summary>
    /// The grant limits a draft write keeps (docs/spec/09-security.md#grant-limits-m21): the actor may change the entry where
    /// the layer written has it, and, when the write changes the reference its route is anchored by, where that takes it.
    /// An entry this operation created was checked at its parent already.
    /// </summary>
    private static async ValueTask CheckLimitsAsync(OperationContext ctx, PartState part, JsonObject view, CancellationToken ct)
    {
        var permissions = EntryLimits.Take(ctx);
        if (EntryLimits.Unlimited(ctx, permissions) || ctx.LimitChecked.Contains(part.Part.EntryId))
        {
            return;
        }
        var loaded = await EntryLoader.LoadAsync(ctx, new EntryRef(part.Part.EntryId), lockEntry: false, ct, includeDeleted: true, layer: part.Layer).ConfigureAwait(false);
        var locales = EntryLimits.Of(part);
        await EntryLimits.RequireAsync(ctx, loaded, locales, ct, permissions).ConfigureAwait(false);
        var locale = part.IsInvariant ? (loaded.Entry.SiteId is { } site ? ctx.Schema.FindSite(site)?.DefaultLocale : null) : part.Locale;
        await EntryLimits.RequireAnchorAsync(ctx, loaded, loaded.CurrentFields(locale), view, locales, ct).ConfigureAwait(false);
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
        if (parentId == entryId || await ctx.Content.IsTermUnderAsync(parentId, entryId, ct).ConfigureAwait(false))
        {
            throw Fail.Validation(ValidationReason.FieldInvalid, "A field value is invalid",
                parentId == entryId ? "'parent' can't be the term itself." : "'parent' would make a cycle: the parent term is under this term.",
                "Choose a parent that isn't this term or one of its descendants.",
                [new ProblemError("/fields/parent", "fieldInvalid", "The parent would make a cycle")]);
        }
    }

    /// <summary>A draft's rows in the reference index: the references in the fields it changes (its other fields are the published version's).</summary>
    public static IReadOnlyList<ReferenceRow> DraftReferences(ContentSchema schema, PartSchema part, Guid entryId, string locale, Guid? changesetId, JsonObject fields, IReadOnlyCollection<string> changed,
        bool upgraded = false) =>
        [.. ValueWalker.References(schema, new ValueWalker.SomeFields(part, changed), upgraded ? fields : part.UpgradeOnly(fields, changed))
            .Select(r => Row(entryId, locale, null, changesetId, true, r))];

    /// <summary>A version's rows in the reference index.</summary>
    public static IReadOnlyList<ReferenceRow> VersionReferences(ContentSchema schema, PartSchema part, Guid entryId, string locale, Guid versionId, JsonObject fields) =>
        VersionReferences(entryId, locale, versionId, ValueWalker.References(schema, part, part.Upgrade(fields)));

    /// <summary>A version's rows in the reference index, of the references found in it.</summary>
    public static IReadOnlyList<ReferenceRow> VersionReferences(Guid entryId, string locale, Guid versionId, IEnumerable<ReferenceOccurrence> found) =>
        [.. found.Select(r => Row(entryId, locale, versionId, null, false, r))];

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

    /// <summary>The top-level field of a change's path, which for a list's order is <c>sections#order</c> (a patch path never is).</summary>
    public static string ChangedField(string path) => TopField(path.Split('#')[0]);

    public static void EmitDraftSaved(OperationContext ctx, Guid entryId, PartState part, long revision, IReadOnlyList<string> changedFields, IEnumerable<string> fields) =>
        ctx.Emit(EventTypes.EntryDraftSaved, entryId, part.Layer,
            new DraftSavedPayload(part.IsInvariant ? null : part.Locale, revision, changedFields, [.. fields]),
            AroniaJson.Context.DraftSavedPayload);

    /// <summary>
    /// Normalises and resolves a patch for an entry in a layer: references must point to entries that exist outside
    /// changesets, or in the changeset written to.
    /// </summary>
    public static ValueTask<PatchOutcome> PatchAsync(OperationContext ctx, LoadedEntry loaded, JsonObject current, JsonObject? set, IReadOnlyList<string>? unset, FieldRights rights, CancellationToken ct,
        JsonObject? stored = null, IReadOnlyDictionary<Guid, EntryHead>? heads = null, HeldValues? held = null, IReadOnlySet<string>? freshKeysInFields = null) =>
        PatchAsync(ctx, loaded.Type, current, set, unset, loaded.Entry.SiteId, rights, ct, loaded.Layer, stored, heads, held, freshKeysInFields);
}

/// <summary>
/// For a write that forks a part from the shared draft: what the field rules compare it with
/// (<see cref="EntryWrites.CheckFieldWrites"/>), each field's value <paramref name="Before"/> the write; what the changeset
/// has <paramref name="Shown"/> until then; and the <paramref name="Shared"/> draft's values, which the fields a whole value
/// leaves out and the actor can't change keep. A read-only field may be sent back from either view.
/// </summary>
internal sealed record HeldValues(JsonObject Before, JsonObject Shown, JsonObject Shared);
