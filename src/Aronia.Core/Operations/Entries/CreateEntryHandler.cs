using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Events;
using Aronia.Json;
using Aronia.Operations.Changesets;
using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.Operations.Entries;

internal sealed class CreateEntryHandler : IOperationHandler<CreateEntry, EntryWriteResult>
{
    public ValueTask<EntryWriteResult> Handle(CreateEntry op, OperationContext ctx, CancellationToken ct) => CreateAsync(op, ctx, ct, applyStartingContent: ctx.AppliesStartingContent);

    /// <summary>
    /// Creates an entry; <paramref name="stored"/> is the source's fields when it is a copy.
    /// <paramref name="applyStartingContent"/> is true only for <c>entries.create</c>: plans, copies and internal creates
    /// never fill a type's starting content (docs/spec/03-content-model.md#starting-content).
    /// </summary>
    internal static async ValueTask<EntryWriteResult> CreateAsync(CreateEntry op, OperationContext ctx, CancellationToken ct, JsonObject? stored = null,
        bool applyStartingContent = false)
    {
        var type = ResolveType(ctx.Schema, op.Type);
        var siteId = CheckSite(ctx, type, op.Site);
        // Before anything of the site's content is looked up.
        EntryLimits.RequireSite(ctx, siteId);
        // A shared-draft tree page can re-key unplaced siblings (draft_places), which changesets publishing read: take
        // the publish lock before any entry, changeset or placement lock (ADR 0022).
        if (type.IsTreePage && !ChangeRecording.Recorded(ctx, op.Changeset, op.Target))
        {
            await ctx.Content.AcquirePublishLockAsync(ct).ConfigureAwait(false);
        }
        var target = await WriteTargets.ResolveAsync(ctx, op.Changeset, op.Target, ct).ConfigureAwait(false);
        // Sync creates an entry whose source has no published language with the invariant part alone: no variant's empty
        // draft, and no parent yet (sync has none to send; the page is placed when a language is published).
        var withoutLanguage = type.HasVariants && op.Id is { } requested && ctx.CreatedWithoutLanguage?.Contains(requested) == true;
        if (!withoutLanguage)
        {
            ValidatePlacement(type, op.Parent, op.After, op.Before);
        }
        Guid? parentId = null;
        if (op.Parent is { } parentRef)
        {
            // The placement lock under the parent before reading it: changesets.removeEntry takes it under a page the changeset
            // created before it purges the page, so a create that waited reads the parent as the removal left it (#204).
            // The lock taken below, before the siblings' keys are read, is then the same one.
            await MoveEntryHandler.LockPlacementAsync(ctx, siteId!, target.Changeset?.Id, parentRef.Id, ct).ConfigureAwait(false);
            parentId = await CheckParentAsync(ctx, type, parentRef, siteId!, target.Layer, ct).ConfigureAwait(false);
            if (type.IsTreePage && !ctx.DepthCheckedByPublish && await ctx.Content.GetTreeDepthAsync(parentRef.Id, target.Changeset?.Id, ct).ConfigureAwait(false) >= RoutePaths.MaxDepth)
            {
                throw Routing.TooDeep(null, null, "/parent");
            }
        }
        if (type.IsTreePage)
        {
            // Before the siblings' keys are read, and before the first write: two creates under one parent take turns.
            await MoveEntryHandler.LockPlacementAsync(ctx, siteId!, target.Changeset?.Id, parentId, ct).ConfigureAwait(false);
        }

        var id = op.Id ?? ctx.NewId();
        if (await ctx.Content.GetEntryAsync(id, ct).ConfigureAwait(false) is not null)
        {
            throw Fail.Conflict(ConflictReason.EntryExists, $"An entry with the id '{id}' already exists.", "Leave out 'id' to have one generated, or update the existing entry.");
        }

        // Starting content is merged under this call's own input: only fields it leaves out, only where the actor may
        // write. Its fields get fresh component keys in the patch below.
        var fromStarting = new HashSet<string>(StringComparer.Ordinal);
        var fields = applyStartingContent ? StartingContent.Apply(ctx, type, op.Fields, fromStarting) : op.Fields;

        var singletonKey = type.IsSingleton ? await SingletonKeyAsync(ctx, type, siteId!, fields, ct).ConfigureAwait(false) : null;

        // A tree page's place among its siblings: after or before the one named (published or not), else after them all,
        // in the shared draft or as the changeset leaves its pages. The shared draft records it as the page's drafted place,
        // a changeset as its create's (docs/spec/03-content-model.md#entries).
        string? sortKey = null;
        IReadOnlyList<MoveEntryHandler.ReKey> reKeys = [];
        if (type.IsTreePage)
        {
            if (op.After is null && op.Before is null)
            {
                sortKey = FractionalIndex.Between(target.Changeset is { } layer
                    ? ctx.PlanEntries?.LastKeys.TryGetValue((layer.Id, siteId!, parentId), out var known) == true ? known : await MoveEntryHandler.LastKeyAsync(ctx, layer.Id, siteId!, parentId, id, ct).ConfigureAwait(false)
                    : await ctx.Content.GetLastChildKeyAsync(siteId!, parentId, ct).ConfigureAwait(false), null);
            }
            else
            {
                (var low, var high, reKeys) = await MoveEntryHandler.NeighboursAsync(ctx, target.Changeset?.Id, siteId!, parentId, id, op.After, op.Before, ct)
                    .ConfigureAwait(false);
                sortKey = FractionalIndex.Between(low, high);
            }
        }

        // An entry created in a changeset exists only there until the changeset publishes.
        var entry = new EntryRow(id, type.Key, siteId, "active", ctx.Now, ctx.Actor.ToRef(), Revision: 1) {
            CreatedIn = target.Layer,
            SingletonKey = singletonKey,
            // Its own visibility: it takes effect when the entry first publishes (with its type's minimum and its parent's).
            Visibility = op.Visibility is { } names ? ctx.Schema.ParseVisibility(names, "/visibility").Encoded : VisibilityRule.Public.Encoded,
            // Content brought in from elsewhere keeps its original publish time: its first publish records it.
            OriginalPublishedAt = op.PublishedAt is { } at ? OriginalPublishTimes.Check(ctx, at, "/publishedAt") : null,
        };
        var locale = EntryLoader.ResolveLocale(ctx, entry, type, op.Locale);
        if (!type.HasVariants)
        {
            locale = op.Locale;
        }
        if (withoutLanguage)
        {
            locale = null;
        }

        var defaults = type.CreateDefaults();
        var outcome = await EntryWrites.PatchAsync(ctx, type, defaults, fields, null, siteId, FieldRights.ForNew(ctx, type), ct, target.Layer, stored,
            freshKeysInFields: fromStarting.Count == 0 ? null : fromStarting).ConfigureAwait(false);
        const long revision = 1;
        // Grant limits: a page is created where its parent (or its route's anchor) is, in the layer written (ADR 0033).
        await EntryLimits.RequireCreateAsync(ctx, id, siteId, type, parentId, outcome.Snapshot, target.Layer, type.HasVariants && !withoutLanguage ? [null, locale] : [null], ct).ConfigureAwait(false);
        ctx.LimitChecked.Add(id);

        await ctx.Content.InsertEntryAsync(entry, ct).ConfigureAwait(false);
        ctx.CreatedEntries.Add(id);
        await MoveEntryHandler.ApplyReKeysAsync(ctx, target.Changeset?.Id, reKeys, ct).ConfigureAwait(false);
        var parts = new List<PartState> { NewPart(ctx, type.Invariant, id, PartRow.Invariant, outcome, revision, target.Layer) };
        if (type.HasVariants && !withoutLanguage)
        {
            parts.Add(NewPart(ctx, type.Variant, id, locale!, outcome, revision, target.Layer));
        }

        var saved = new List<PartState>();
        foreach (var part in parts)
        {
            await ctx.Content.InsertPartAsync(part.Part, ct).ConfigureAwait(false);
            var draft = await EntryWrites.SaveDraftAsync(ctx, part, outcome.Snapshot, parentId, revision, ct,
                outcome.ChangedFields.Where(f => part.Schema.FindField(f) is not null)).ConfigureAwait(false);
            saved.Add(part with { Draft = draft });
        }
        // The create's own writes were judged at its place above; any later write in this operation (a plan's step that
        // fills the entry in, a duplicate's other locales) is checked as every other write is.
        ctx.LimitChecked.Remove(id);
        DraftPlaceRow? place = null;
        if (type.IsTreePage && target.Changeset is null)
        {
            place = new DraftPlaceRow(id, parentId, sortKey);
            await ctx.Content.SetDraftPlaceAsync(id, parentId, sortKey, ct).ConfigureAwait(false);
        }
        var created = new JsonObject();
        if (target.Changeset is { } changeset)
        {
            if (type.IsTreePage)
            {
                created["parent"] = parentId?.ToString();
                created["sortKey"] = sortKey;
                if (ctx.PlanEntries?.LastKeys is { } lastKeys)
                {
                    // A page put after all its siblings is the last one now; one placed among them is looked up again.
                    if (op.After is null && op.Before is null)
                    {
                        lastKeys[(changeset.Id, siteId!, parentId)] = sortKey;
                    }
                    else
                    {
                        lastKeys.Remove((changeset.Id, siteId!, parentId));
                    }
                }
            }
            await ctx.Content.InsertChangeAsync(new ChangeRow(changeset.Id, id, null, ChangeKinds.Create, created, ctx.Now, ctx.Actor.ToRef()), ct).ConfigureAwait(false);
        }

        ctx.Emit(EventTypes.EntryCreated, id, target.Layer, new EntryCreatedPayload(type.Key, siteId, parentId, type.HasVariants && !withoutLanguage ? locale : null), AroniaJson.Context.EntryCreatedPayload);
        foreach (var part in saved)
        {
            EntryWrites.EmitDraftSaved(ctx, id, part, revision, part.Draft?.ChangedFields ?? [], outcome.ChangedFields.Where(f => part.Schema.FindField(f) is not null));
        }

        var loaded = new LoadedEntry(entry, type, saved[0], saved.Skip(1).ToDictionary(p => p.Locale, StringComparer.Ordinal), null) { SharedPlace = place };
        await DraftProjection.ProjectLayerAsync(ctx, loaded, target.Changeset is { } cs
            ? [new ChangeRow(cs.Id, id, null, ChangeKinds.Create, (JsonObject)created.DeepClone(), ctx.Now, ctx.Actor.ToRef())]
            : [], ct).ConfigureAwait(false);
        var changed = saved.SelectMany(p => p.Draft?.ChangedFields ?? []).ToList();
        return new EntryWriteResult
        {
            Entry = await EntryLoader.BuildViewAsync(ctx, loaded, locale, ct).ConfigureAwait(false),
            Target = target.ToResult(),
            Draft = new DraftInfo(revision, changed, []),
            Changes = outcome.Changes,
            Warnings = [.. await EntryLoader.WarningsAsync(ctx, type, outcome.Snapshot, ct).ConfigureAwait(false), .. outcome.Notes],
            Links = new WriteLinks(null, null, null),
            Undo = null,
            Unchanged = false,
            DryRun = ctx.DryRun,
        };
    }

    private static PartState NewPart(OperationContext ctx, global::Aronia.Schema.PartSchema schema, Guid id, string locale, PatchOutcome outcome, long revision, Guid? layer)
    {
        var fields = outcome.ChangedFields.Where(f => schema.FindField(f) is not null);
        // In a changeset, the shared view doesn't exist until the changeset publishes; the changeset draft carries the revisions.
        var part = (layer is null
            ? new PartRow(id, locale, null, null, null, revision, Revisions(fields, revision), ctx.Now, ctx.Now)
            : new PartRow(id, locale, null, null, null, 0, [], ctx.Now, ctx.Now)) with { CreatedRevision = revision };
        return new PartState(schema, part, null, null) { Layer = layer };
    }

    /// <summary>
    /// A singleton's key within its site (empty for a plain singleton, the key field's value for a keyed one), refused
    /// when the site already has that singleton. The database's unique index settles a race between two creates.
    /// </summary>
    private static async ValueTask<string> SingletonKeyAsync(OperationContext ctx, global::Aronia.Schema.ContentTypeSchema type, string siteId, JsonObject? fields, CancellationToken ct)
    {
        var key = "";
        if (type.SingletonKey is { } field)
        {
            var value = fields?[field] is JsonValue json && json.GetValueKind() == System.Text.Json.JsonValueKind.String ? json.GetValue<string>() : null;
            if (value is null || value.Trim().Length == 0)
            {
                throw Fail.Usage(UsageReason.BadInput, $"A {type.Key} is named by its '{field}' within its site; set it when creating it.",
                    type.FindField(field) is { Retired: true }
                        ? $"'{field}' is retired, so no new {type.Key} can be created. Remove [Retired] in the model to create one."
                        : $"Send fields.{field}.",
                    [new ProblemError("/fields/" + field, "badInput", "Required to create the entry")]);
            }
            if (type.FindField(field) is { } keyField)
            {
                // Check the value as stored (the untrimmed field value), so a key that would break its rules once published is refused now.
                var issues = FieldValues.CheckField(keyField, new JsonObject { [field] = value }, "/fields", null, ctx.Patterns);
                if (issues.Count > 0)
                {
                    throw Fail.Validation(ValidationReason.FieldInvalid, $"The {type.Key} can't be created",
                        string.Join(" ", issues.Select(i => i.Message)) + ".",
                        $"Choose a '{field}' that fits the field's rules.",
                        [.. issues.Select(i => new ProblemError(i.Path, "fieldInvalid", i.Message))]);
                }
            }
            key = value.Trim();
        }
        if (await ctx.Content.FindSingletonAsync(type.Key, siteId, key, ct).ConfigureAwait(false) is { } existing)
        {
            throw Fail.Conflict(ConflictReason.SingletonExists,
                key.Length == 0 ? $"The site '{siteId}' already has its {type.Key} ('{existing}')." : $"The site '{siteId}' already has the {type.Key} '{key}' ('{existing}').",
                "Update that entry instead (entries.singleton finds it).",
                extensions: new JsonObject { ["entry"] = existing.ToString() });
        }
        return key;
    }

    /// <summary>The content type a create step names, with its entry/retired rules.</summary>
    internal static global::Aronia.Schema.ContentTypeSchema ResolveType(global::Aronia.Schema.ContentSchema schema, string typeName)
    {
        var type = schema.FindTypeOrAlias(typeName)
            ?? throw Fail.Usage(UsageReason.UnknownType, $"There is no content type '{typeName}'.",
                $"The content types are: {string.Join(", ", schema.Types.Where(t => t.CanBeEntry).Select(t => t.Key))}.");
        if (!type.CanBeEntry)
        {
            throw Fail.Usage(UsageReason.UnknownType, $"'{type.Key}' is a component type, so it lives inside entries rather than as one.",
                "Add it to a component field of an entry, or mark the component type Standalone to share it as an entry.");
        }
        if (type.Retired)
        {
            throw Fail.Usage(UsageReason.UnknownType, $"'{type.Key}' is retired: its entries are still served, but no new ones are created.",
                "Create an entry of the type that replaces it.");
        }
        return type;
    }

    /// <summary>The site a create step's entry belongs to, checked against what this host serves and the type's [AllowedIn].</summary>
    internal static string? CheckSite(OperationContext ctx, global::Aronia.Schema.ContentTypeSchema type, string? named)
    {
        var siteId = ResolveSite(ctx, named, type.SiteScoped);
        if (siteId is null ? !type.MayBelongToNoSite : !type.AllowedIn(siteId))
        {
            // Pages, singletons and redirects have a site by now (ResolveSite), so this is the type's [AllowedIn].
            var allowedSites = type.AllowedSites ?? [];
            throw Fail.Usage(UsageReason.BadInput,
                $"'{type.Key}' entries belong to {(allowedSites.Count == 1 ? "the site" : "one of the sites")} {string.Join(", ", allowedSites.Select(s => $"'{s}'"))}" +
                    (siteId is null ? ", so they can't be shared." : $", not '{siteId}'."),
                $"Create it with site set to {string.Join(" or ", allowedSites.Select(s => $"'{s}'"))}.",
                [new ProblemError("/site", "badInput", "The type isn't allowed in this site")]);
        }
        return siteId;
    }

    /// <summary>A tree page's parent and sibling rules that need no storage.</summary>
    internal static void ValidatePlacement(global::Aronia.Schema.ContentTypeSchema type, EntryRef? parent, EntryRef? after, EntryRef? before)
    {
        if (parent is not null && !type.IsTreePage)
        {
            throw Fail.Usage(UsageReason.BadInput,
                type.IsPage ? $"'{type.Key}' pages aren't placed in the tree (their route pattern doesn't use .Parent()), so they have no parent."
                    : $"'{type.Key}' isn't a page, so it has no tree parent.",
                "Leave out 'parent'.");
        }
        if (parent is null && type.IsTreePage && !type.AllowsRoot)
        {
            throw Fail.Validation(ValidationReason.NotAllowedChild, "The page needs a parent",
                $"'{type.Key}' pages go under a page of type {string.Join(" or ", (type.Manifest.ParentTypes ?? []).Select(t => $"'{t}'"))}, so it can't be the site's root.",
                "Name a parent of an allowed type.",
                [new ProblemError("/parent", "notAllowedChild", "A parent of an allowed type is required")]);
        }
        if ((after ?? before) is not null && !type.IsTreePage)
        {
            throw Fail.Usage(UsageReason.BadInput, $"'{type.Key}' entries aren't placed in a site's tree, so they have no siblings to go after or before.",
                "Leave out 'after' and 'before'.", [new ProblemError(after is not null ? "/after" : "/before", "badInput", "Not available here")]);
        }
    }

    internal static ProblemException UnservedSite(OperationContext ctx, string site) =>
        Fail.Usage(UsageReason.BadInput, $"This host doesn't serve a site '{InputBinding.Shorten(site)}'.", $"The sites are: {ctx.ServedSiteIds}.");

    private static string? ResolveSite(OperationContext ctx, string? named, bool isPage)
    {
        if (named is { } site)
        {
            if (ctx.Registry.FindServedSite(site) is null)
            {
                throw UnservedSite(ctx, site);
            }
            return site;
        }
        if (!isPage)
        {
            return null;
        }
        return ctx.Registry.ServedSites.Count == 1
            ? ctx.Registry.ServedSites[0].Id
            : throw Fail.Usage(UsageReason.BadInput, "Pages, singletons and redirects belong to a site, and this host serves more than one.",
                $"Name the site: {ctx.ServedSiteIds}.");
    }

    /// <summary>
    /// Puts a tree page the changeset created right after <paramref name="after"/> and/or before <paramref name="before"/>
    /// among its siblings as the changeset leaves them now (a plan's create step, once the steps before it ran): its
    /// <c>create</c> change records the key instead of its order.
    /// </summary>
    internal static async ValueTask PlaceAsync(OperationContext ctx, Guid changeset, Guid entry, EntryRef? after, EntryRef? before, CancellationToken ct)
    {
        var row = await ctx.Content.GetEntryAsync(entry, ct).ConfigureAwait(false);
        var create = (await ctx.Content.GetEntryChangesAsync(entry, ct).ConfigureAwait(false)).FirstOrDefault(c => c.ChangesetId == changeset && c.Kind == ChangeKinds.Create);
        if (row?.SiteId is not { } siteId || create is null || ctx.Schema.FindType(row.Type)?.IsTreePage != true)
        {
            throw Fail.Usage(UsageReason.BadInput, $"'{entry}' isn't a tree page this changeset created, so it has no siblings to go after or before.");
        }
        var parent = Guid.TryParse((string?)create.Payload["parent"], out var p) ? p : (Guid?)null;
        await MoveEntryHandler.LockPlacementAsync(ctx, siteId, changeset, parent, ct).ConfigureAwait(false);
        var (low, high, reKeys) = await MoveEntryHandler.NeighboursAsync(ctx, changeset, siteId, parent, entry, after, before, ct).ConfigureAwait(false);
        await MoveEntryHandler.ApplyReKeysAsync(ctx, changeset, reKeys, ct).ConfigureAwait(false);
        await ctx.Content.DeleteChangesAsync(changeset, entry, ChangeKinds.Create, ct).ConfigureAwait(false);
        await ctx.Content.InsertChangeAsync(create with { Payload = new JsonObject { ["parent"] = parent?.ToString(), ["sortKey"] = FractionalIndex.Between(low, high) } }, ct)
            .ConfigureAwait(false);
    }

    private static async ValueTask<Guid> CheckParentAsync(OperationContext ctx, global::Aronia.Schema.ContentTypeSchema type, EntryRef parentRef, string siteId, Guid? layer,
        CancellationToken ct)
    {
        var parent = await ctx.Content.GetEntryAsync(parentRef.Id, ct).ConfigureAwait(false);
        if (parent is null || parent.Lifecycle != "active" || (parent.CreatedIn is { } createdIn && createdIn != layer)
            || (parent.SiteId != siteId && !ctx.Actor.ReadsSite(parent.SiteId)))
        {
            throw Fail.NotFound(NotFoundReason.Entry, $"The parent '{parentRef.Id}' doesn't exist.");
        }
        var parentType = ctx.Schema.FindType(parent.Type);
        if (parentType is not { IsPage: true } || parent.SiteId != siteId)
        {
            throw Fail.Validation(ValidationReason.NotAllowedChild, "The parent can't hold this page",
                $"The parent must be a page in the site '{siteId}'.",
                errors: [new ProblemError("/parent", "notAllowedChild", "The parent must be a tree page in the same site")]);
        }
        // Tree rules: the parent's [ChildTypes<…>] and [LeafPage], and the child's [ParentTypes<…>].
        if (!parentType.AllowsChild(type))
        {
            var why = parentType.Manifest.Leaf ? $"'{parentType.Key}' is a leaf page and takes no children"
                : parentType.Manifest.ChildTypes is { } children && !children.Contains(type.Key)
                    ? $"'{parentType.Key}' takes children of type {(children.Count == 0 ? "none" : string.Join(", ", children.Select(c => $"'{c}'")))}"
                    : $"'{type.Key}' goes under {string.Join(" or ", (type.Manifest.ParentTypes ?? []).Select(t => $"'{t}'"))}";
            throw Fail.Validation(ValidationReason.NotAllowedChild, "The parent can't hold this page", $"A '{type.Key}' can't be a child of this '{parentType.Key}': {why}.",
                "Choose a parent of an allowed type.",
                [new ProblemError("/parent", "notAllowedChild", why)]);
        }
        return parent.Id;
    }

    internal static JsonObject Revisions(IEnumerable<string> fields, long revision)
    {
        var result = new JsonObject();
        foreach (var field in fields)
        {
            result[field] = revision;
        }
        return result;
    }
}
