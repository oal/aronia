using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Operations.Changesets;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Operations.Entries;

/// <summary>
/// Draft documents and draft routes per layer (ADR 0013): the shape of published documents, for an entry as it reads in
/// one layer (the shared drafts, or one changeset). Every draft write projects the entry in its layer, in the same
/// transaction; a publish reprojects the entry in every layer that has a draft of it, because a draft reads as its
/// changed fields over what is published now. An unpublish or delete inside a changeset is a tombstone. Preview (M4)
/// reads published documents plus a stack of layers.
/// </summary>
internal static class DraftProjection
{
    /// <summary>
    /// The path of a layer's own mount where the layer has none and the published state has one (its settings point at no
    /// page there), of the routes it derives for the pages below the published one, and of a tree page the layer drafts without
    /// a slug, or whose path is too long (<see cref="RoutePaths.IsTooLong(string, string)"/>), with every page below it: they have no address in the layer.
    /// </summary>
    internal const string NoPath = "";

    private static ValueTask<EntryRow?> GetEntryAsync(OperationContext ctx, Guid id, CancellationToken ct) =>
        ctx.DraftProjection.GetEntryAsync(ctx, id, ct);

    private static ValueTask<IReadOnlyList<RouteRow>> GetPublishedRoutesAsync(OperationContext ctx, Guid id, CancellationToken ct) =>
        ctx.DraftProjection.GetPublishedRoutesAsync(ctx, id, ct);

    private static ValueTask<RouteRow?> GetCanonicalRouteAsync(OperationContext ctx, string siteId, string locale, Guid id, CancellationToken ct) =>
        ctx.DraftProjection.GetCanonicalRouteAsync(ctx, siteId, locale, id, ct);

    private static ValueTask<string?> GetDraftRouteAsync(OperationContext ctx, Guid layerId, string siteId, string locale, Guid entryId, CancellationToken ct) =>
        ctx.DraftProjection.GetDraftRouteAsync(ctx, layerId, siteId, locale, entryId, ct);

    private static ValueTask<IReadOnlyList<DraftRouteRow>> GetEntryDraftRoutesAsync(OperationContext ctx, Guid layerId, IReadOnlyCollection<Guid> entryIds,
        CancellationToken ct) =>
        ctx.DraftProjection.GetEntryDraftRoutesAsync(ctx, layerId, entryIds, ct);

    private static ValueTask<IReadOnlyList<DraftRouteRow>> GetDerivedDraftRoutesAsync(OperationContext ctx, IReadOnlyCollection<Guid> layerIds, IReadOnlyCollection<Guid> derivedFrom,
        CancellationToken ct) =>
        ctx.DraftProjection.GetDerivedDraftRoutesAsync(ctx, layerIds, derivedFrom, ct);

    private static ValueTask<IReadOnlyList<(Guid Layer, Guid Entry, Guid Parent)>> GetDraftedChildrenAsync(OperationContext ctx, IReadOnlyCollection<Guid> layerIds,
        IReadOnlyCollection<Guid> parentIds, CancellationToken ct) =>
        ctx.DraftProjection.GetDraftedChildrenAsync(ctx, layerIds, parentIds, ct);

    private static ValueTask<IReadOnlyList<RouteRow>> GetAnchorsAsync(OperationContext ctx, string siteId, CancellationToken ct) =>
        ctx.DraftProjection.GetAnchorsAsync(ctx, siteId, ct);

    private static ValueTask<Guid?> FindSingletonAsync(OperationContext ctx, string type, string? siteId, string key, CancellationToken ct) =>
        ctx.DraftProjection.FindSingletonAsync(ctx, type, siteId, key, ct);

    private static ValueTask<DraftRouteRow?> GetLayerMountAsync(OperationContext ctx, Guid layerId, string siteId, string locale, string key, CancellationToken ct) =>
        ctx.DraftProjection.GetLayerMountAsync(ctx, layerId, siteId, locale, key, ct);

    private static ValueTask<LoadedEntry> LoadLayerEntryAsync(OperationContext ctx, Guid id, Guid? layer, CancellationToken ct) =>
        ctx.DraftProjection.LoadEntryAsync(ctx, id, layer, ct);

    private static ValueTask ReplaceDraftDocumentsAsync(OperationContext ctx, Guid layerId, LoadedEntry loaded, IReadOnlyList<DraftDocumentRow> documents,
        IReadOnlyList<DraftRouteRow> routes, long sourceRevision, CancellationToken ct) =>
        ctx.DraftProjection.ReplaceDraftDocumentsAsync(ctx, layerId, loaded, documents, routes, sourceRevision, ct);

    private static ValueTask DeleteDraftDocumentsAsync(OperationContext ctx, Guid entryId, IReadOnlyCollection<Guid> keep, CancellationToken ct) =>
        ctx.DraftProjection.DeleteDraftDocumentsAsync(ctx, entryId, keep, ct);

    private static ValueTask SetLayerMountAsync(OperationContext ctx, Guid layerId, string siteId, string locale, string key, Guid? pageId, string? path,
        DateTimeOffset now, CancellationToken ct) =>
        ctx.DraftProjection.SetLayerMountAsync(ctx, layerId, siteId, locale, key, pageId, path, now, ct);

    /// <summary>
    /// Projects an entry's draft documents and routes in the layer it was loaded in, then the pages that have to be projected
    /// again after it (<see cref="ReprojectAsync"/>), and those after them.
    /// </summary>
    public static ValueTask ProjectLayerAsync(OperationContext ctx, LoadedEntry loaded, IReadOnlyList<ChangeRow> entryChanges, CancellationToken ct)
    {
        if (ctx.DeferredProjections is { } deferred && loaded.Layer == deferred.Changeset)
        {
            deferred.Entries.Add(loaded.Entry.Id);
            return ValueTask.CompletedTask;
        }
        return WithReprojectedAsync(ctx, () => ProjectOneAsync(ctx, loaded, entryChanges, ct), ct);
    }

    /// <summary>
    /// Projects what waited (<see cref="OperationContext.DeferredProjections"/>) as its changeset has it now, each entry once, after what its
    /// path comes from: a page's parent, then what gives other pages a prefix, a mount's settings, and the rest. An entry whose
    /// turn is still to come isn't projected again for one before it.
    /// </summary>
    public static async ValueTask ProjectDeferredAsync(OperationContext ctx, DeferredProjections deferred, CancellationToken ct)
    {
        if (deferred.Entries.Count == 0)
        {
            return;
        }
        var inputs = await ctx.Content.GetEntryInputsAsync(deferred.Entries, ct).ConfigureAwait(false);
        var waiting = inputs.Values.ToDictionary(i => i.Entry.Id, i => EntryLoader.Load(ctx, i, deferred.Changeset));
        var order = InPathOrder(ctx.Schema, waiting);
        // What was projected before the steps ran, or by them, says nothing about this pass.
        ctx.ReprojectedChildren.Clear();
        await WithReprojectedAsync(ctx, async () =>
        {
            var asked = ctx.Reprojecting!;
            var again = new HashSet<Guid>();
            var elsewhere = new List<(Guid Layer, IReadOnlyCollection<Guid> Entries)>();
            foreach (var loaded in order)
            {
                ct.ThrowIfCancellationRequested();
                await ProjectOneAsync(ctx, loaded, inputs[loaded.Entry.Id].Changes, ct).ConfigureAwait(false);
                waiting.Remove(loaded.Entry.Id);
                while (asked.TryDequeue(out var next))
                {
                    if (next.Layer != deferred.Changeset)
                    {
                        elsewhere.Add(next);
                        continue;
                    }
                    foreach (var id in next.Entries)
                    {
                        if (waiting.ContainsKey(id))
                        {
                            // Its own turn does it, and a page above it may still have to ask for it after that.
                            ctx.ReprojectedChildren.Remove((next.Layer, id));
                        }
                        else
                        {
                            again.Add(id);
                        }
                    }
                }
            }
            elsewhere.ForEach(asked.Enqueue);
            if (again.Count > 0)
            {
                asked.Enqueue((deferred.Changeset, again));
            }
        }, ct).ConfigureAwait(false);
    }

    /// <summary>Entries of one layer in the order their paths are worked out in: tree pages, each after its parent, and what others' paths come from first.</summary>
    private static List<LoadedEntry> InPathOrder(ContentSchema schema, IReadOnlyDictionary<Guid, LoadedEntry> entries)
    {
        var mounts = MountSettings(schema);
        var ordered = new List<LoadedEntry>(entries.Count);
        var placed = new HashSet<Guid>();
        var above = new Stack<LoadedEntry>();
        foreach (var page in entries.Values.Where(e => e.Type.IsTreePage))
        {
            // Up to the first that is in the order already (or has been met on the way: a cycle, which publishing refuses).
            for (var next = page; next is not null && placed.Add(next.Entry.Id); next = next.CurrentParent is { } parent ? entries.GetValueOrDefault(parent) : null)
            {
                above.Push(next);
            }
            while (above.TryPop(out var top))
            {
                ordered.Add(top);
            }
        }
        ordered.AddRange(entries.Values.Where(e => !e.Type.IsTreePage)
            .OrderBy(e => IsReferencePrefixSource(schema, e.Type) ? 0 : mounts.Contains(e.Type.Key) ? 1 : 2));
        return ordered;
    }

    /// <summary>
    /// Does some work and then projects again what it asked for with <see cref="ReprojectAsync"/>, in the order asked: a page
    /// before those below it, however deep they are. Work inside other such work leaves that to the outer one.
    /// </summary>
    private static async ValueTask WithReprojectedAsync(OperationContext ctx, Func<ValueTask> work, CancellationToken ct)
    {
        if (ctx.Reprojecting is not null)
        {
            await work().ConfigureAwait(false);
            return;
        }
        var waiting = ctx.Reprojecting = new Queue<(Guid Layer, IReadOnlyCollection<Guid> Entries)>();
        try
        {
            await work().ConfigureAwait(false);
            while (waiting.TryDequeue(out var next))
            {
                ct.ThrowIfCancellationRequested();
                var layer = next.Layer == ChangesetRules.SharedLayer ? (Guid?)null : next.Layer;
                // Full entry inputs are loaded in bulk here, not among the cache's per-read shapes.
                var inputs = await ctx.Content.GetEntryInputsAsync(next.Entries, ct).ConfigureAwait(false);
                foreach (var id in next.Entries)
                {
                    if (inputs.TryGetValue(id, out var input))
                    {
                        await ProjectOneAsync(ctx, EntryLoader.Load(ctx, input, layer), input.Changes, ct).ConfigureAwait(false);
                    }
                }
            }
        }
        finally
        {
            ctx.Reprojecting = null;
        }
    }

    private static async ValueTask ProjectOneAsync(OperationContext ctx, LoadedEntry loaded, IReadOnlyList<ChangeRow> entryChanges, CancellationToken ct)
    {
        var entry = loaded.Entry;
        var type = loaded.Type;
        var layerId = loaded.Layer ?? ChangesetRules.SharedLayer;
        // A restore the layer records shows the entry only while it is deleted: once it is active again (restored directly),
        // a layer without drafts of it has nothing of its own to show.
        var changes = LayerChanges(loaded, entryChanges);
        // The drafts this projection reads; the store writes nothing if they have been replaced since (a stale projection).
        var source = loaded.AllParts.Select(p => p.Draft?.Revision ?? 0).DefaultIfEmpty(0).Max();
        // A mount's settings move the layer's mount, and with it the routes of the published pages below it, which a publish
        // of such a page derives at the same time (ADR 0022). A page whose path comes from routes (its parent, a reference
        // prefix or a mount) has its draft documents and routes derived from them too, so it takes the layer's side of the
        // draft-routes lock before reading it: shared, or exclusive when its own rows show that it changes a path or derives
        // routes for others. A publish that changes what those derive from takes the global lock exclusive.
        var mountSettings = type.IsSingleton && MountSettings(ctx.Schema).Contains(type.Key);
        var prefixes = IsReferencePrefixSource(ctx.Schema, type);
        var derives = type.IsTreePage || type.Route?.Reference is not null || type.Route?.Mount is not null || prefixes || mountSettings;
        var empty = !loaded.AllParts.Any(p => p.Draft is not null) && changes.Count == 0;
        IReadOnlyList<DraftRouteRow>? rows = null;
        if (derives && ctx.DraftProjection.NeedsDraftRoutesLock(ctx, layerId))
        {
            (var exclusive, rows) = await NeedsExclusiveLayerAsync(ctx, loaded, layerId, changes, mountSettings, prefixes, ct).ConfigureAwait(false);
            await ctx.DraftProjection.TakeDraftRoutesLockAsync(ctx, layerId, exclusive, ct).ConfigureAwait(false);
        }
        if (empty)
        {
            await ReplaceDraftDocumentsAsync(ctx, layerId, loaded, [], [], source, ct).ConfigureAwait(false);
            if (derives)
            {
                // What it derived goes, and it and those pages follow the next drafted page above them, if any; so do the
                // pages the layer drafts under it.
                var derived = await GetDerivedDraftRoutesAsync(ctx, [layerId], [entry.Id], ct).ConfigureAwait(false);
                await DeriveForAsync(ctx, [entry.Id, .. derived.Select(r => r.EntryId)], layerId, ct, type.IsTreePage ? [(layerId, entry.Id)] : []).ConfigureAwait(false);
            }
            // Undone, the settings or a page give the layer no mount of its own any more.
            await SyncDroppedAsync(ctx, loaded, ct).ConfigureAwait(false);
            return;
        }

        var site = entry.SiteId is { } siteId ? ctx.Schema.FindSite(siteId) : null;
        var published = type.IsTreePage ? (await GetPublishedRoutesAsync(ctx, entry.Id, ct).ConfigureAwait(false)).Where(r => r.Kind == RouteRow.Canonical).ToList() : [];
        var (documents, routes) = await BuildAsync(ctx, loaded, layerId, changes, null, ct).ConfigureAwait(false);
        await ReplaceDraftDocumentsAsync(ctx, layerId, loaded, documents, routes, source, ct).ConfigureAwait(false);
        // A page that is where it was in the layer moves nothing that follows it there: the pages below it and a mount at one of them.
        var stays = type.IsTreePage && !mountSettings && rows is not null && StaysWhereItWas(entry.Id, routes, published, rows);
        if (site is not null && type.IsTreePage && !stays)
        {
            await DeriveSubtreeAsync(ctx, layerId, entry.Id, site, routes, published, ct).ConfigureAwait(false);
        }
        // A singleton moves a mount with its settings, or as the page the mount is at.
        if (site is not null && !stays && (type.IsTreePage || mountSettings || (type.IsSingleton && type.IsPage)))
        {
            await SyncLayerMountsAsync(ctx, layerId, site, ct).ConfigureAwait(false);
        }
        if (prefixes)
        {
            await DeriveBelowReferenceAsync(ctx, layerId, entry.Id, ct).ConfigureAwait(false);
        }
    }

    /// <summary>The structural changes a layer applies to the entry this load shows.</summary>
    private static List<ChangeRow> LayerChanges(LoadedEntry loaded, IReadOnlyList<ChangeRow> entryChanges) =>
        loaded.Layer is { } layer
            ? [.. entryChanges.Where(c => c.ChangesetId == layer && c.EntryId == loaded.Entry.Id
                && c.Kind != ChangeKinds.PublishUntil && (c.Kind != ChangeKinds.Restore || loaded.Entry.Lifecycle != "active"))]
            : [];

    /// <summary>
    /// Whether projecting <paramref name="loaded"/> into a layer needs its draft-routes lock exclusively, decided before
    /// taking any layer lock from the entry's drafts and then (when <see cref="RowsFor"/> is not null) its own rows in
    /// the layer: a mount's settings, a reference prefix source (published or not: a never-published one can move the
    /// drafts below it while they are created), a move, a new locale, a route field changed from what is published, or
    /// none of its drafts left. A tree page otherwise needs its rows, read in one query.
    /// </summary>
    private static (bool Exclusive, SiteDefinition? RowsFor) NeedsExclusiveBeforeRows(OperationContext ctx, LoadedEntry loaded, IReadOnlyList<ChangeRow> changes,
        bool mountSettings, bool prefixes)
    {
        if (!loaded.AllParts.Any(p => p.Draft is not null) && changes.Count == 0)
        {
            return (true, null);
        }
        if (mountSettings)
        {
            return (true, null);
        }
        if (prefixes)
        {
            return (true, null);
        }
        if (loaded.Type is not { IsTreePage: true, Route: { } route } || loaded.Entry.SiteId is not { } siteId || ctx.Schema.FindSite(siteId) is not { } site)
        {
            return (false, null);
        }
        if (loaded.Moved
            || (loaded.AllParts.Any(p => p.Published is not null) && loaded.AllParts.Any(p => p.Published is null && p.Draft is not null)))
        {
            return (true, null);
        }
        var fields = new HashSet<string>(StringComparer.Ordinal) { "slug" };
        foreach (var token in route.Tokens)
        {
            if (token.Field is { } field)
            {
                fields.Add(field);
            }
        }
        foreach (var part in loaded.AllParts)
        {
            if (part.Published is null)
            {
                continue;
            }
            var current = part.CurrentFields;
            var published = part.Schema.Upgrade(part.Published.Data);
            foreach (var field in fields)
            {
                if (part.Schema.FindField(field) is not null && !JsonNode.DeepEquals(current[field], published[field]))
                {
                    return (true, null);
                }
            }
        }
        return (false, site);
    }

    /// <summary>
    /// Whether the page's rows in the layer need its exclusive lock: it has routes derived from or for it, its own route's
    /// last segment (its slug) differs from its current slug, any unpublished locale has no own route there yet, or its
    /// first path is in a layer with a mount of its own. A tree page's slug is changed only by its own writers, which
    /// hold its entry lock, so reading the rows before the lock is safe.
    /// </summary>
    private static bool NeedsExclusiveWithRows(LoadedEntry loaded, SiteDefinition site, IEnumerable<DraftRouteRow> rows)
    {
        if (rows.Any(r => r.DerivedFrom == loaded.Entry.Id || (r.DerivedFrom is not null && r.EntryId == loaded.Entry.Id)))
        {
            return true;
        }
        var own = rows.Where(r => r.Kind == RouteRow.Canonical && r.EntryId == loaded.Entry.Id && r.DerivedFrom is null)
            .GroupBy(r => r.Locale).ToDictionary(g => g.Key, g => g.First().Path);
        if (loaded.CurrentParent is not null)
        {
            foreach (var locale in site.Locales)
            {
                if (own.TryGetValue(locale, out var path) &&
                    path[(path.LastIndexOf('/') + 1)..] != ((string?)loaded.CurrentFields(locale)["slug"] ?? ""))
                {
                    return true;
                }
            }
        }
        var firstPath = loaded.Type.HasVariants
            ? loaded.Variants.Any(v => v.Value.Published is null && !own.ContainsKey(v.Key))
            : loaded.Invariant.Published is null && own.Count == 0;
        return (own.Count == 0 && rows.Any(r => r.Kind == RouteRow.Mount && r.SiteId == site.Id)) || firstPath;
    }

    /// <summary>Whether the projection needs the layer's lock exclusively, with the page's rows there when they show that it doesn't.</summary>
    private static async ValueTask<(bool Exclusive, IReadOnlyList<DraftRouteRow>? Rows)> NeedsExclusiveLayerAsync(OperationContext ctx, LoadedEntry loaded, Guid layerId,
        IReadOnlyList<ChangeRow> changes, bool mountSettings, bool prefixes, CancellationToken ct)
    {
        var (exclusive, rowsFor) = NeedsExclusiveBeforeRows(ctx, loaded, changes, mountSettings, prefixes);
        if (exclusive || rowsFor is null)
        {
            return (exclusive, null);
        }
        // Read direct: the cache may hold what another transaction changed while this waited for a lock.
        var rows = await ctx.Content.GetDraftRouteLockRowsAsync([layerId], [loaded.Entry.Id], [rowsFor.Id], ct).ConfigureAwait(false);
        return NeedsExclusiveWithRows(loaded, rowsFor, rows) ? (true, null) : (false, rows);
    }

    /// <summary>
    /// Whether a page's routes in a layer are what they were before it was projected: its own there (<paramref name="rows"/>, which have none
    /// derived for it or from it), or the published ones where it had none. It must also be where it is published, or pages below it may
    /// be missing the routes derived from it. The rows were read before the lock, so a page above it can have moved it since: it is then projected
    /// again by that page's projection, with those below it, and compared here with a path it no longer has.
    /// </summary>
    private static bool StaysWhereItWas(Guid entryId, IReadOnlyList<DraftRouteRow> routes, IReadOnlyCollection<RouteRow> published, IReadOnlyList<DraftRouteRow> rows)
    {
        if (Moved(routes, published).Any())
        {
            return false;
        }
        var were = published.ToDictionary(r => (r.SiteId, r.Locale), r => r.Path);
        foreach (var row in rows.Where(r => r.EntryId == entryId && IsOwn(r)))
        {
            were[(row.SiteId, row.Locale)] = row.Path;
        }
        return were.Count == routes.Count && routes.All(r => were.TryGetValue((r.SiteId, r.Locale), out var was) && was == r.Path);
    }

    /// <summary>A page's own routes in a layer that differ from its published ones, each with the published one.</summary>
    private static IEnumerable<(DraftRouteRow Own, RouteRow Published)> Moved(IEnumerable<DraftRouteRow> own, IReadOnlyCollection<RouteRow> published) =>
        from route in own
        from stored in published
        where stored.SiteId == route.SiteId && stored.Locale == route.Locale && stored.Path != route.Path
        select (route, stored);

    /// <summary>
    /// How a tree page finds its parent's path in the view being projected: in a layer, the parent's draft route there or
    /// its published route; in a stack's overlay, the parent's path in the stack.
    /// </summary>
    internal delegate ValueTask<string?> ParentPath(Guid parentId, string locale, CancellationToken ct);

    /// <summary>A mount's path for an overlay (where the page the stack's merged settings point to is in the stack); null when it has none.</summary>
    internal delegate ValueTask<string?> MountPath(string key, string locale, CancellationToken ct);

    /// <summary>
    /// The draft documents and routes of an entry as <paramref name="loaded"/> has it, without writing them: what a layer
    /// projects, and what a stack's overlay (<see cref="StackOverlayBuilder"/>) builds from merged drafts.
    /// <paramref name="changes"/> are the structural changes that apply (tombstones, restores).
    /// </summary>
    internal static async ValueTask<(List<DraftDocumentRow> Documents, List<DraftRouteRow> Routes)> BuildAsync(OperationContext ctx, LoadedEntry loaded, Guid layerId,
        IReadOnlyList<ChangeRow> changes, ParentPath? parentPath, CancellationToken ct, MountPath? mountPath = null)
    {
        var entry = loaded.Entry;
        var type = loaded.Type;
        var site = entry.SiteId is { } siteId ? ctx.Schema.FindSite(siteId) : null;
        var restored = changes.Any(c => c.Kind == ChangeKinds.Restore);
        var active = entry.Lifecycle == "active" || restored;
        var documents = new List<DraftDocumentRow>();
        var routes = new List<DraftRouteRow>();
        string? visibility = null;
        var schemaHash = ctx.View.IsOlder ? ctx.View.AppliedHash : ctx.Schema.Hash;
        foreach (var key in Publishing.DocumentKeys(ctx.Schema, entry))
        {
            var locale = key.Locale;
            var tombstone = changes.Any(c => c.Kind == ChangeKinds.Delete || (c.Kind == ChangeKinds.Unpublish && (c.Locale is null || c.Locale == locale)));
            if (tombstone)
            {
                var marker = new JsonObject { ["id"] = entry.Id.ToString(), ["type"] = entry.Type, ["locale"] = locale, ["tombstone"] = true };
                documents.Add(new DraftDocumentRow(layerId, key.SiteId, entry.Id, locale, true, entry.Type, marker.ToJsonString(), [], [$"e:{entry.Id}"], schemaHash, null));
                continue;
            }
            var exists = loaded.Invariant.Exists && (!type.HasVariants || loaded.VisibleVariant(locale) is not null);
            if (!active || !exists)
            {
                continue;
            }

            var values = DocumentAssembly.Merge(loaded, locale, draft: true);
            var main = type.HasVariants ? loaded.Variant(locale)! : loaded.Invariant;
            string? url = null;
            if (type.IsPage && site is not null && site.Locales.Contains(locale) &&
                await DraftRouteAsync(ctx, layerId, loaded, site, locale, values.Upgraded, parentPath, mountPath, ct).ConfigureAwait(false) is { } route)
            {
                url = route.Path == NoPath ? null : route.Path;
                routes.Add(route);
            }

            var live = loaded.IsLive(locale);
            var changed = loaded.PartsFor(locale).Any(p => p.Draft is { ChangedFields.Count: > 0 });
            var body = DocumentAssembly.Draft(ctx, loaded, key, values, new DocumentAssembly.Sys(
                main.Published?.Id,
                !live ? EntryStatus.Unpublished : changed ? EntryStatus.Changed : EntryStatus.Published,
                url,
                null,
                // When the parts it reads last changed (a draft written, a part saved), not when it was built: a stack's
                // overlay builds per request, and its documents read the same on every request.
                loaded.PartsFor(locale).Max(p => p.Draft is { } d && d.UpdatedAt > p.Part.UpdatedAt ? d.UpdatedAt : p.Part.UpdatedAt),
                main.Published is null ? null : main.Part.PublishedAt ?? ctx.Now,
                main.Published is null ? null : main.Part.FirstPublishedAt ?? ctx.Now));
            documents.Add(new DraftDocumentRow(layerId, key.SiteId, entry.Id, locale, false, entry.Type, body.DocumentJson, body.RefIds, [$"e:{entry.Id}"],
                schemaHash, main.Part.PublishedAt)
            {
                Visibility = visibility ??= await EffectiveAsync(ctx, loaded, ct).ConfigureAwait(false),
                SortKeysJson = body.SortKeysJson,
            });
        }
        return (documents, routes);
    }

    /// <summary>
    /// A draft document's effective visibility (docs/spec/09-security.md#visibility-m20): the entry's own as the layer has it,
    /// its type's minimum and, for a tree page, its drafted parent's published effective visibility (for a parent that isn't live, the
    /// one it was last live with, with its own and its type's minimum now); what the layer's documents would be published with, so a
    /// preview stack shows a visibility change.
    /// </summary>
    private static async ValueTask<string> EffectiveAsync(OperationContext ctx, LoadedEntry loaded, CancellationToken ct)
    {
        var parent = loaded.Type.IsTreePage && loaded.CurrentParent is { } parentId
            && await GetEntryAsync(ctx, parentId, ct).ConfigureAwait(false) is { } above
            ? Visibilities.Effective(ctx.Schema, above.Type, above.Visibility, above.EffectiveVisibility).Encoded
            : null;
        return Visibilities.Effective(loaded.Type, loaded.Visibility, parent).Encoded;
    }

    /// <summary>A page's route from its own draft in the layer; not one derived from a drafted page above it, nor the layer's mount at it.</summary>
    private static bool IsOwn(DraftRouteRow route) => route.DerivedFrom is null && route.Kind == RouteRow.Canonical;

    /// <summary>Whether entries of a type give other pages a path prefix (a route pattern's reference segment points at it, such as a category's slug).</summary>
    internal static bool IsReferencePrefixSource(ContentSchema schema, ContentTypeSchema type) =>
        schema.Types.Any(t => t.Route?.Reference is { } reference && t.FindField(reference.Field!) is { } field && field.Targets.Contains(type.Key));

    /// <summary>
    /// A reference prefix in a layer: from the referenced entry's value as the layer has it (its draft document there),
    /// else its published value.
    /// </summary>
    private static async ValueTask<string?> LayerReferencePrefixAsync(OperationContext ctx, Guid layerId, SiteDefinition site, string locale, string key, Guid target,
        CancellationToken ct)
    {
        var type = ctx.Schema.Types.FirstOrDefault(t => t.Route?.AnchorKey == key);
        if (type?.Route?.Reference is not { } reference)
        {
            return null;
        }
        // Layer documents and their fields are not among the cache's reads; they come from storage.
        if (!await ctx.Content.HasLayerDocumentAsync(layerId, target, ct).ConfigureAwait(false))
        {
            return await Routing.ReferencePrefixAsync(ctx, new FutureState(ctx), site, locale, key, target, ct).ConfigureAwait(false);
        }
        var value = await ctx.Content.GetLayerFieldAsync(layerId, target, site.Id, locale, reference.TargetField!, ct).ConfigureAwait(false);
        if (Routing.ReferenceSegment(Routing.ReferenceField(ctx, type, reference), value) is not { } segment)
        {
            return null;
        }
        return site.PathPrefix(locale) + "/" + string.Join('/', type.Route.BeforeAnchor.Select(t => t.Text!).Append(segment));
    }

    /// <summary>
    /// A drafted entry other pages take a path prefix from (a category whose slug changes in the layer): the published
    /// pages below its prefixes get routes in the layer under the layer's prefix (derived from it, like a tree page's
    /// subtree), pages drafted in the layer are projected again (their own routes take the layer's prefix), and a prefix
    /// the layer leaves unchanged derives nothing. Closes the M2-D gap: preview resolves the moved paths.
    /// </summary>
    private static async ValueTask DeriveBelowReferenceAsync(OperationContext ctx, Guid layerId, Guid entryId, CancellationToken ct)
    {
        var before = await GetDerivedDraftRoutesAsync(ctx, [layerId], [entryId], ct).ConfigureAwait(false);
        var moved = new List<(string Prefix, RouteRow Route)>();
        // Published routes below a reference are not cached; they are read from storage.
        var below = await ctx.Content.GetRoutesBelowReferenceAsync(entryId, ct).ConfigureAwait(false);
        foreach (var group in below.GroupBy(r => (r.SiteId, r.Locale, r.AnchorKey, r.AnchorPath)))
        {
            if (ctx.Schema.FindSite(group.Key.SiteId) is not { } site || group.Key.AnchorKey is not { } key || group.Key.AnchorPath is not { } published)
            {
                continue;
            }
            var prefix = await LayerReferencePrefixAsync(ctx, layerId, site, group.Key.Locale, key, entryId, ct).ConfigureAwait(false);
            if (prefix is not null && prefix != published)
            {
                moved.AddRange(group.Select(r => (prefix, r)));
            }
        }
        // Drafted in the layer: its own projection decides its path.
        var ids = moved.Select(m => m.Route.EntryId).Distinct().ToList();
        var drafted = (await GetEntryDraftRoutesAsync(ctx, layerId, ids, ct).ConfigureAwait(false)).Where(IsOwn).Select(r => r.EntryId).ToHashSet();
        // Which layers draft an entry, and the layer's drafted entries, are not cached reads.
        drafted.UnionWith((await ctx.Content.GetDraftingLayersAsync(ids, ct).ConfigureAwait(false)).Where(d => d.Layer == layerId).Select(d => d.Entry));
        await SaveDerivedAsync(ctx, before, [.. moved.Where(m => !drafted.Contains(m.Route.EntryId)).Select(m => BelowReference(ctx, layerId, m.Route, m.Prefix))], ct).ConfigureAwait(false);
        var routed = ctx.Schema.Types.Where(t => t.Route?.Reference is not null).Select(t => t.Key).ToList();
        await ReprojectAsync(ctx, layerId, [.. (await ctx.Content.GetDraftedEntriesAsync(layerId, routed, ct).ConfigureAwait(false)).Where(id => id != entryId)], ct).ConfigureAwait(false);
    }

    /// <summary>The route of a published page below a reference prefix the layer changes.</summary>
    private static DraftRouteRow BelowReference(OperationContext ctx, Guid layerId, RouteRow route, string prefix) =>
        new(layerId, route.SiteId, route.Locale, Bounded(RouteRow.Join(prefix, RouteRow.RelativeTo(route.AnchorPath!, route.Path)), route.Path), route.EntryId, RouteRow.Canonical, ctx.Now)
        {
            DerivedFrom = route.AnchorEntryId, AnchorKey = route.AnchorKey, AnchorEntryId = route.AnchorEntryId,
        };

    /// <summary>
    /// Brings derived routes from what is stored to what they should be, writing only the differences: most publishes below a
    /// page a layer renames change none. Returns the pages whose route in a layer changed.
    /// </summary>
    private static async ValueTask<HashSet<(Guid Layer, Guid Entry)>> SaveDerivedAsync(OperationContext ctx, IReadOnlyCollection<DraftRouteRow> before, IReadOnlyCollection<DraftRouteRow> after,
        CancellationToken ct)
    {
        static (Guid, Guid, string, string) Key(DraftRouteRow r) => (r.LayerId, r.EntryId, r.SiteId, r.Locale);
        var stored = before.ToLookup(Key);
        var wanted = after.Select(Key).ToHashSet();
        var written = after.Where(r => stored[Key(r)].ToList() is not [var s] || s with { CreatedAt = r.CreatedAt } != r).ToList();
        var removed = before.Where(r => !wanted.Contains(Key(r))).ToList();
        if (removed.Count > 0 || written.Count > 0)
        {
            await ctx.DraftProjection.SaveDerivedDraftRoutesAsync(ctx, removed, written, ct).ConfigureAwait(false);
        }
        return [.. removed.Concat(written).Select(r => (r.LayerId, r.EntryId))];
    }

    /// <summary>
    /// Projects drafted entries again in a layer, in the order given, with what they are built from read for all of them at
    /// once: after the projection that asks for it, when there is one (<see cref="WithReprojectedAsync"/>).
    /// </summary>
    private static ValueTask ReprojectAsync(OperationContext ctx, Guid layerId, IReadOnlyCollection<Guid> entryIds, CancellationToken ct) =>
        entryIds.Count == 0 ? ValueTask.CompletedTask : WithReprojectedAsync(ctx, () =>
        {
            ctx.Reprojecting!.Enqueue((layerId, entryIds));
            return ValueTask.CompletedTask;
        }, ct);

    /// <summary>
    /// Reprojects entries, in the order given, in every layer that has a draft of them or a structural change to them, and
    /// removes them from the layers that no longer do: what a publish, or discarding a draft, does after writing. What each
    /// reads is loaded for all of them at once. With <paramref name="lockDraftRoutes"/> false the caller already took the
    /// global draft-routes lock exclusively (a publish that changes what other drafts derive from), or its changes touch
    /// no other entry's routes (a publish of a heading only). This takes every layer lock it needs before projecting:
    /// exclusively for a layer whose projection changes a path or whose drafts are dropped, shared for the rest, chosen
    /// from each entry's own rows; above a quarter of the server's lock table they become one global exclusive lock.
    /// <paramref name="publishing"/> is the changeset being published, whose layer is deleted after the writes.
    /// <paramref name="moving"/> is a move of the entry to another parent, which changes its path in every layer that
    /// drafts it.
    /// </summary>
    public static async ValueTask RefreshAsync(OperationContext ctx, IReadOnlyList<Guid> entryIds, CancellationToken ct, bool lockDraftRoutes = true, Guid? publishing = null, bool moving = false)
    {
        List<Guid> ids = [.. entryIds.Distinct()];
        // First read only the layers and metadata: a publish or a discard usually keeps no layer at all, and the
        // documents' bodies aren't needed to decide. The whole inputs are read for the entries that keep one.
        var light = await ctx.Content.GetEntryInputsAsync(ids, ct, onlyKeys: []).ConfigureAwait(false);
        var inputs = new Dictionary<Guid, EntryInputs>(light);
        var keep = ids.ToDictionary(id => id, id => inputs.TryGetValue(id, out var input)
            ? input.Drafts.Select(d => d.ChangesetId).Concat(input.Changes.Select(c => (Guid?)c.ChangesetId)).Distinct()
                .Where(layer => input.Entry.CreatedIn is not { } createdIn || createdIn == layer).ToList()
            : []);
        var kept = ids.Where(id => keep[id].Count > 0).ToList();
        if (kept.Count > 0)
        {
            var full = await ctx.Content.GetEntryInputsAsync(kept, ct).ConfigureAwait(false);
            foreach (var id in kept)
            {
                if (full.TryGetValue(id, out var input))
                {
                    inputs[id] = input;
                }
                else
                {
                    // The entry went between the two reads: there is no document to project from its empty light input.
                    inputs.Remove(id);
                    keep[id] = [];
                }
            }
        }
        bool Dropped(Guid entry, Guid layer) => !keep[entry].Contains(layer == ChangesetRules.SharedLayer ? null : layer);
        var routed = inputs.Values.Where(i => ctx.Schema.FindType(i.Entry.Type) is { } type && (type.IsPage || IsReferencePrefixSource(ctx.Schema, type))).Select(i => i.Entry.Id).ToList();
        var targets = new HashSet<Guid>(routed);
        List<(Guid Entry, Guid Layer)> dropped = [];
        var settingsTypes = MountSettings(ctx.Schema);
        if (lockDraftRoutes && (routed.Count > 0 || inputs.Values.Any(i => settingsTypes.Contains(i.Entry.Type))))
        {
            // Before any draft document is written, so nobody who derives routes waits for one this holds (ADR 0022). A mount's
            // settings move the layers' mounts, and so the routes they derive below them.
            await ctx.Content.LockDraftRoutesAsync(null, ct).ConfigureAwait(false);
        }
        List<Guid> droppedLayers = [];
        if (routed.Count > 0)
        {
            dropped = [.. (await ctx.Content.GetDraftingLayersAsync(routed, ct).ConfigureAwait(false)).Where(d => Dropped(d.Entry, d.Layer))];
            droppedLayers = [.. dropped.Select(d => d.Layer).Distinct()];
        }
        bool Derives(EntryRow entry) => ctx.Schema.FindType(entry.Type) is { } type
            && (type.IsTreePage || type.Route?.Reference is not null || type.Route?.Mount is not null
                || IsReferencePrefixSource(ctx.Schema, type) || (type.IsSingleton && settingsTypes.Contains(type.Key)));
        var deriving = inputs.Values.Where(input => Derives(input.Entry)).ToList();
        var layers = keep.Values.SelectMany(v => v).Select(layer => layer ?? ChangesetRules.SharedLayer).Distinct().ToList();
        var lockLayers = deriving.SelectMany(input => keep[input.Entry.Id]).Select(layer => layer ?? ChangesetRules.SharedLayer).Distinct().ToList();
        var exclusiveLayers = new HashSet<Guid>(droppedLayers);
        if (moving)
        {
            // The shared draft's too when the page has no draft there: its place is shared.
            exclusiveLayers.Add(ChangesetRules.SharedLayer);
            exclusiveLayers.UnionWith(lockLayers);
        }
        if (publishing is { } publishedLayer && lockLayers.Contains(publishedLayer))
        {
            // The changeset being published has its content deleted after the writes; take its layer exclusively from the
            // start rather than holding it shared until the delete asks for it exclusively.
            exclusiveLayers.Add(publishedLayer);
        }
        var checks = new List<(Guid Layer, LoadedEntry Loaded, SiteDefinition? RowsFor, bool Exclusive)>();
        foreach (var input in deriving)
        {
            foreach (var layer in keep[input.Entry.Id])
            {
                var layerId = layer ?? ChangesetRules.SharedLayer;
                var loaded = EntryLoader.Load(ctx, input, layer);
                var type = loaded.Type;
                var mountSettings = type.IsSingleton && settingsTypes.Contains(type.Key);
                var prefixes = IsReferencePrefixSource(ctx.Schema, type);
                var (exclusive, rowsFor) = NeedsExclusiveBeforeRows(ctx, loaded, LayerChanges(loaded, input.Changes), mountSettings, prefixes);
                checks.Add((layerId, loaded, rowsFor, exclusive));
            }
        }
        var rowChecks = checks.Where(c => !c.Exclusive && c.RowsFor is not null).ToList();
        if (rowChecks.Count > 0)
        {
            // One query for all the tree pages whose lock depends on their own rows (their own routes, routes derived from
            // them, and the layers' mounts), not one per page.
            var lockRows = await ctx.Content.GetDraftRouteLockRowsAsync(
                [.. rowChecks.Select(c => c.Layer).Distinct()], [.. rowChecks.Select(c => c.Loaded.Entry.Id).Distinct()],
                [.. rowChecks.Select(c => c.RowsFor!.Id).Distinct()], ct).ConfigureAwait(false);
            var canonical = lockRows.Where(r => r.Kind == RouteRow.Canonical).ToLookup(r => (r.LayerId, r.EntryId));
            var derived = lockRows.Where(r => r.DerivedFrom is not null).ToLookup(r => (r.LayerId, r.DerivedFrom!.Value));
            var mountRows = lockRows.Where(r => r.Kind == RouteRow.Mount).ToLookup(r => (r.LayerId, r.SiteId));
            for (var i = 0; i < checks.Count; i++)
            {
                var check = checks[i];
                if (check.Exclusive || check.RowsFor is not { } site)
                {
                    continue;
                }
                var rows = canonical[(check.Layer, check.Loaded.Entry.Id)].Concat(derived[(check.Layer, check.Loaded.Entry.Id)]).Concat(mountRows[(check.Layer, site.Id)]);
                if (NeedsExclusiveWithRows(check.Loaded, site, rows))
                {
                    checks[i] = check with { Exclusive = true };
                }
            }
        }
        foreach (var check in checks.Where(c => c.Exclusive))
        {
            exclusiveLayers.Add(check.Layer);
        }
        // Take the global draft-routes lock and every layer lock this refresh needs, in layer order and before any
        // projection reads routes (ADR 0022). A layer whose projection changes a path is locked exclusively from here,
        // so it never has to upgrade a shared lock it holds; above a quarter of the server's lock table they all become
        // one exclusive global lock instead.
        var sharedLayers = lockLayers.Where(layer => !exclusiveLayers.Contains(layer)).ToList();
        if (exclusiveLayers.Count > 0 || sharedLayers.Count > 0)
        {
            await ctx.Content.LockDraftRoutesLayersAsync(exclusiveLayers, sharedLayers, ct).ConfigureAwait(false);
        }
        else if (deriving.Count > 0)
        {
            await ctx.Content.LockDraftRoutesSharedAsync(ct).ConfigureAwait(false);
        }
        var decided = new HashSet<Guid>(exclusiveLayers);
        decided.UnionWith(sharedLayers);
        if (droppedLayers.Count > 0)
        {
            // The pages an entry derived routes for where it isn't drafted any more follow the next drafted page above them.
            // Read direct: this batch hasn't opened its cache yet, and an outer batch's cache may predate the locks just taken.
            targets.UnionWith((await ctx.Content.GetDerivedDraftRoutesAsync(droppedLayers, [.. dropped.Select(d => d.Entry).Distinct()], ct)
                .ConfigureAwait(false)).Where(r => Dropped(r.DerivedFrom!.Value, r.LayerId)).Select(r => r.EntryId));
        }
        var mounts = await MountRefresh.StartAsync(ctx, [.. inputs.Values.Select(i => i.Entry)], ct).ConfigureAwait(false);
        // A batch reads what its projections share once, and holds its writes back to send them together (a publish's
        // pipeline does the same); each projection then costs the same however many entries the batch holds.
        var previous = ctx.DraftProjection;
        var previousDecided = ctx.DraftRouteLocksDecided;
        var deferring = false;
        var keepLayers = ids.ToDictionary(id => id, id => (IReadOnlyCollection<Guid>)[.. keep[id].Select(layer => layer ?? ChangesetRules.SharedLayer)]);
        if (ids.Count > 1)
        {
            // What goes, goes first and together: the batch then reads what is left, and no projection reads a route of a page that isn't
            // drafted in its layer any more, whatever order they come in.
            await ctx.Content.DeleteDraftDocumentsAsync(keepLayers, ct).ConfigureAwait(false);
        }
        try
        {
            deferring = await ctx.DraftProjection.OpenBatchAsync(ctx, ids, inputs, ParentIds(inputs).ToList(), layers, decided, ct).ConfigureAwait(false);
            foreach (var entryId in ids)
            {
                foreach (var layer in keep[entryId])
                {
                    await ProjectLayerAsync(ctx, EntryLoader.Load(ctx, inputs[entryId], layer), inputs[entryId].Changes, ct).ConfigureAwait(false);
                }
                if (ids.Count == 1)
                {
                    await DeleteDraftDocumentsAsync(ctx, entryId, keepLayers[entryId], ct).ConfigureAwait(false);
                }
                mounts?.Keep(entryId, keepLayers[entryId]);
            }
            // What follows reads what the projections wrote, not what the batch read before them.
            ctx.DraftProjection = previous;
            if (targets.Count > 0)
            {
                // What was projected until now read the derived routes as they were.
                ctx.ReprojectedChildren.Clear();
                // The pages a layer drafts under a tree page it doesn't draft any more take the path the page has there now (#195).
                await DeriveForAsync(ctx, targets, null, ct,
                    [.. dropped.Where(d => ctx.Schema.FindType(inputs[d.Entry].Entry.Type) is { IsTreePage: true }).Select(d => (d.Layer, d.Entry))]).ConfigureAwait(false);
            }
            await SyncMountsAsync(ctx, mounts, ct).ConfigureAwait(false);
            if (deferring)
            {
                await ctx.Content.FlushWritesAsync(ct).ConfigureAwait(false);
            }
        }
        catch
        {
            ctx.DraftProjection = previous;
            ctx.DraftRouteLocksDecided = previousDecided;
            if (deferring)
            {
                ctx.Content.DeferWrites(false);
            }
            throw;
        }
        finally
        {
            ctx.DraftProjection = previous;
            ctx.DraftRouteLocksDecided = previousDecided;
        }
    }

    private static IEnumerable<Guid> ParentIds(IReadOnlyDictionary<Guid, EntryInputs> inputs)
    {
        foreach (var input in inputs.Values)
        {
            if (input.Placement?.ParentId is { } placed)
            {
                yield return placed;
            }
            if (input.Place?.ParentId is { } place)
            {
                yield return place;
            }
            foreach (var draft in input.Drafts)
            {
                if (draft.ParentId is { } parent)
                {
                    yield return parent;
                }
            }
            foreach (var change in input.Changes)
            {
                if (change.Kind is ChangeKinds.Create or ChangeKinds.Move && Guid.TryParse((string?)change.Payload["parent"], out var parent))
                {
                    yield return parent;
                }
            }
        }
    }

    /// <summary><see cref="RefreshAsync(OperationContext, IReadOnlyList{Guid}, CancellationToken, bool)"/> for one entry.</summary>
    public static ValueTask RefreshAsync(OperationContext ctx, Guid entryId, CancellationToken ct) => RefreshAsync(ctx, [entryId], ct);

    /// <summary>
    /// Derives the routes some pages have in the layers (in <paramref name="onlyLayer"/>, when given) that move something
    /// above them without drafting the pages themselves: a tree page's from the nearest page above it that is drafted there,
    /// a page's below a reference prefix from the referenced entry. The reads don't depend on how many pages there are, nor on
    /// what else is below those above them. Pages the layer drafts below one whose route changed are projected again, and
    /// below the pages in <paramref name="left"/>, which have just stopped having routes of their own in a layer.
    /// </summary>
    private static async ValueTask DeriveForAsync(OperationContext ctx, IReadOnlyCollection<Guid> targets, Guid? onlyLayer, CancellationToken ct,
        IReadOnlyCollection<(Guid Layer, Guid Entry)>? left = null)
    {
        var published = await ctx.DraftProjection.GetPublishedRoutesAsync(ctx, targets, ct).ConfigureAwait(false);
        // Nearest first; the last id of a placement's tree path is the page itself.
        // Placements are not among the cache's reads; they come from storage.
        var above = (await ctx.Content.GetPlacementsAsync(targets, ct).ConfigureAwait(false))
            .ToDictionary(p => p.EntryId, p => p.TreePath.Split('/').SkipLast(1).Reverse().Select(Guid.Parse).ToList());
        var draftRoutes = (await ctx.DraftProjection.GetEntryDraftRoutesAsync(ctx, onlyLayer, [.. targets.Concat(above.Values.SelectMany(a => a)).Distinct()], ct).ConfigureAwait(false)).ToLookup(r => r.EntryId);
        var moving = above.Values.SelectMany(a => a).Distinct().Where(id => draftRoutes[id].Any(IsOwn)).ToList();
        var publishedAbove = await ctx.DraftProjection.GetPublishedRoutesAsync(ctx, moving, ct).ConfigureAwait(false);
        var anchored = targets.SelectMany(id => published[id]).Where(r => r is { Kind: RouteRow.Canonical, AnchorEntryId: not null, AnchorPath: not null }).ToList();
        // Which layers draft an entry are not cached reads.
        var drafting = anchored.Count == 0 ? Array.Empty<(Guid Entry, Guid Layer)>().ToLookup(d => d.Entry, d => d.Layer)
            : (await ctx.Content.GetDraftingLayersAsync([.. anchored.Select(r => r.AnchorEntryId!.Value).Concat(anchored.Select(r => r.EntryId)).Distinct()], ct).ConfigureAwait(false))
                .Where(d => onlyLayer is null || d.Layer == onlyLayer).ToLookup(d => d.Entry, d => d.Layer);

        var derived = new List<DraftRouteRow>();
        foreach (var id in targets)
        {
            // Drafted there: its own projection decides its path.
            var settled = draftRoutes[id].Where(IsOwn).Select(r => r.LayerId).ToHashSet();
            foreach (var ancestor in above.GetValueOrDefault(id) ?? [])
            {
                foreach (var layer in draftRoutes[ancestor].Where(IsOwn).GroupBy(r => r.LayerId).Where(g => settled.Add(g.Key)).ToList())
                {
                    derived.AddRange(from move in Moved(layer, [.. publishedAbove[ancestor].Where(r => r.Kind == RouteRow.Canonical)])
                                     from route in published[id]
                                     where route.Kind == RouteRow.Canonical && route.SiteId == move.Own.SiteId && route.Locale == move.Own.Locale
                                     select new DraftRouteRow(layer.Key, route.SiteId, route.Locale, Follow(route.Path, move.Published.Path, move.Own.Path), id, RouteRow.Canonical, ctx.Now)
                                     {
                                         DerivedFrom = ancestor,
                                     });
                }
            }
        }
        var prefixes = new Dictionary<(Guid, string, string, string, Guid), string?>();
        foreach (var route in anchored.Where(r => ctx.Schema.FindSite(r.SiteId) is not null))
        {
            var own = draftRoutes[route.EntryId].Where(IsOwn).Select(r => r.LayerId).Concat(drafting[route.EntryId]).ToHashSet();
            foreach (var layer in drafting[route.AnchorEntryId!.Value].Where(l => !own.Contains(l)))
            {
                var key = (layer, route.SiteId, route.Locale, route.AnchorKey!, route.AnchorEntryId.Value);
                if (!prefixes.TryGetValue(key, out var prefix))
                {
                    prefixes[key] = prefix = await LayerReferencePrefixAsync(ctx, layer, ctx.Schema.FindSite(route.SiteId)!, route.Locale, route.AnchorKey!, route.AnchorEntryId.Value, ct)
                        .ConfigureAwait(false);
                }
                if (prefix is not null && prefix != route.AnchorPath)
                {
                    derived.Add(BelowReference(ctx, layer, route, prefix));
                }
            }
        }

        derived.AddRange(await BelowMountsAsync(ctx, [.. targets.SelectMany(id => published[id])
            .Where(r => r is { Kind: RouteRow.Canonical, AnchorEntryId: null, AnchorPath: not null, AnchorKey: { } key } && key.StartsWith("mount:", StringComparison.Ordinal))], onlyLayer, ct)
            .ConfigureAwait(false));
        List<DraftRouteRow> before = [.. targets.SelectMany(id => draftRoutes[id]).Where(r => r.DerivedFrom is not null)];
        var changed = await SaveDerivedAsync(ctx, before, derived, ct).ConfigureAwait(false);
        changed.UnionWith(left?.Where(l => targets.Contains(l.Entry)) ?? []);
        if (changed.Count == 0)
        {
            return;
        }
        // A layer's mount follows the page its settings point to: a derived route that moved that page moves the mount, and with it
        // what is below the mount there.
        var routeSites = new Dictionary<(Guid Layer, Guid Entry), string>();
        foreach (var r in derived)
        {
            routeSites.TryAdd((r.LayerId, r.EntryId), r.SiteId);
        }
        foreach (var r in before)
        {
            routeSites.TryAdd((r.LayerId, r.EntryId), r.SiteId);
        }
        var changedMounts = new HashSet<(Guid Layer, string Site)>();
        foreach (var (layer, entry) in changed)
        {
            var site = routeSites.GetValueOrDefault((layer, entry)) ?? published[entry].FirstOrDefault()?.SiteId;
            if (site is not null && ctx.Schema.FindSite(site) is not null)
            {
                changedMounts.Add((layer, site));
            }
        }
        var paths = derived.ToDictionary(r => (r.LayerId, r.EntryId, r.SiteId, r.Locale), r => r.Path);
        var children = (await ctx.DraftProjection.GetDraftedChildrenAsync(ctx, [.. changed.Select(c => c.Layer).Distinct()], [.. changed.Select(c => c.Entry).Distinct()], ct).ConfigureAwait(false))
            .Where(c => changed.Contains((c.Layer, c.Parent)) && !draftRoutes[c.Parent].Any(r => IsOwn(r) && r.LayerId == c.Layer)).ToList();
        var childRoutes = (await ctx.DraftProjection.GetEntryDraftRoutesAsync(ctx, onlyLayer, [.. children.Select(c => c.Entry).Distinct()], ct).ConfigureAwait(false)).Where(IsOwn).ToLookup(r => (r.LayerId, r.EntryId));
        foreach (var layer in children.GroupBy(c => c.Layer))
        {
            await ReprojectAsync(ctx, layer.Key, [.. layer.Where(c => published[c.Parent].Where(r => r.Kind == RouteRow.Canonical)
                    .Any(r => !childRoutes[(c.Layer, c.Entry)].Any(own => own.Locale == r.Locale && IsChildPath(own.Path, paths.GetValueOrDefault((c.Layer, c.Parent, r.SiteId, r.Locale)) ?? r.Path))))
                .Select(c => c.Entry).Where(id => ctx.ReprojectedChildren.Add((layer.Key, id)))], ct).ConfigureAwait(false);
        }
        foreach (var (layer, site) in changedMounts)
        {
            await SyncLayerMountsAsync(ctx, layer, ctx.Schema.FindSite(site)!, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Where a page below one a layer moves goes with it: nowhere when that one has no address there.</summary>
    private static string Follow(string path, string from, string to) => to == NoPath ? NoPath : Bounded(FutureState.Rewrite(path, from, to), path);

    /// <summary>
    /// A path a page can be at, or none (<see cref="NoPath"/>): a draft whose path is too long, and longer than its published one
    /// (<paramref name="was"/>), is kept, and publishing refuses it (<see cref="Routing"/>).
    /// </summary>
    private static string Bounded(string path, string? was) => RoutePaths.IsTooLong(path, was) ? NoPath : path;

    /// <summary>Whether a path is one segment below a parent's; below <see cref="NoPath"/> only that is.</summary>
    private static bool IsChildPath(string path, string parent) => parent == NoPath ? path == NoPath : path.LastIndexOf('/') is var at and >= 0 && at < path.Length - 1 && (at == 0 ? "/" : path[..at]) == parent;

    /// <summary>
    /// The layers whose own mounts refreshing some entries can change: the ones with a mount at one of the pages (it may have
    /// moved in published state), the ones that stop drafting mount settings or a tree page (the mount goes with the draft),
    /// and, when a mount's settings are among the entries, every layer that drafts a page the published ones may point to now.
    /// </summary>
    private sealed class MountRefresh(IReadOnlyCollection<Guid> ids, IReadOnlyCollection<string> settingsSites, ILookup<Guid, (Guid Layer, string Site)> before)
    {
        private readonly HashSet<(Guid Layer, string Site)> _dropped = [];

        public IReadOnlyCollection<Guid> Ids => ids;

        /// <summary>The sites whose mounts' settings are refreshed.</summary>
        public IReadOnlyCollection<string> SettingsSites => settingsSites;

        public IReadOnlyCollection<(Guid Layer, string Site)> Dropped => _dropped;

        /// <summary>Reads what the layers draft before the refresh; null when none of the entries can have to do with a mount.</summary>
        public static async ValueTask<MountRefresh?> StartAsync(OperationContext ctx, IReadOnlyList<EntryRow> entries, CancellationToken ct)
        {
            var settings = MountSettings(ctx.Schema);
            var related = settings.Count == 0 ? [] : entries.Where(e => e.SiteId is not null && (settings.Contains(e.Type) || ctx.Schema.FindType(e.Type) is { IsTreePage: true })).ToList();
            if (related.Count == 0)
            {
                return null;
            }
            List<Guid> ids = [.. related.Select(e => e.Id)];
            var before = await ctx.Content.GetLayersDraftingAsync(ids, ct).ConfigureAwait(false);
            return new MountRefresh(ids, [.. related.Where(e => settings.Contains(e.Type)).Select(e => e.SiteId!).Distinct(StringComparer.Ordinal)],
                before.ToLookup(b => b.Entry, b => (b.Layer, b.Site)));
        }

        /// <summary>The layers that still draft an entry: the others dropped it.</summary>
        public void Keep(Guid entryId, IReadOnlyCollection<Guid> keep) => _dropped.UnionWith(before[entryId].Where(b => !keep.Contains(b.Layer)));
    }

    private static HashSet<string> MountSettings(ContentSchema schema) =>
        schema.Types.Select(t => t.Route?.Mount?.SettingsType).OfType<string>().ToHashSet(StringComparer.Ordinal);

    private static async ValueTask SyncMountsAsync(OperationContext ctx, MountRefresh? refresh, CancellationToken ct)
    {
        if (refresh is null)
        {
            return;
        }
        var layers = new HashSet<(Guid Layer, string Site)>(refresh.Dropped);
        // The layers and sites whose mounts are at pages, and those drafting mount settings or tree pages, are not cached reads.
        layers.UnionWith(await ctx.Content.GetMountLayersAsync(refresh.Ids, ct).ConfigureAwait(false));
        if (refresh.SettingsSites.Count > 0)
        {
            layers.UnionWith((await MountingLayersAsync(ctx, ct).ConfigureAwait(false)).Where(l => refresh.SettingsSites.Contains(l.Site)));
        }
        await SyncLayerMountsAsync(ctx, [.. layers.OrderBy(l => l.Layer).ThenBy(l => l.Site, StringComparer.Ordinal)], ct).ConfigureAwait(false);
    }

    /// <summary>
    /// A layer has nothing of an entry any more (its edit undone, or the entry it made removed): its mounts that came from
    /// the entry's draft go, and the pages it drafts below them are projected again.
    /// </summary>
    public static async ValueTask SyncDroppedAsync(OperationContext ctx, LoadedEntry dropped, CancellationToken ct)
    {
        if (dropped.Entry.SiteId is { } siteId && ctx.Schema.FindSite(siteId) is { } site && (dropped.Type.IsTreePage || dropped.Type.IsSingleton))
        {
            await SyncLayerMountsAsync(ctx, dropped.Layer ?? ChangesetRules.SharedLayer, site, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Brings the mounts of every layer that can have its own in line (one that drafts a mount's settings or a tree page),
    /// with the drafted pages below those that changed: a schema plan can give a mount a new key, or pages a mount they
    /// didn't have, without touching the drafts that move it. The routes each layer's own mount gives the published pages
    /// below it are derived again whether it changed or not, which repairs layers that moved a mount before those were kept.
    /// </summary>
    public static async ValueTask SyncLayerMountsAsync(OperationContext ctx, CancellationToken ct)
    {
        if (MountSettings(ctx.Schema).Count > 0)
        {
            await ctx.Content.LockDraftRoutesAsync(null, ct).ConfigureAwait(false);
            foreach (var (layer, siteId) in await MountingLayersAsync(ctx, ct).ConfigureAwait(false))
            {
                if (ctx.Schema.FindSite(siteId) is { } site)
                {
                    await SyncLayerMountsAsync(ctx, layer, site, ct, rederive: true).ConfigureAwait(false);
                }
            }
        }
    }

    /// <summary>The layers that can have a mount of their own: the ones that draft a mount's settings or a tree page.</summary>
    private static ValueTask<IReadOnlyList<(Guid Layer, string Site)>> MountingLayersAsync(OperationContext ctx, CancellationToken ct) =>
        ctx.Content.GetDraftedLayersAsync([.. MountSettings(ctx.Schema), .. ctx.Schema.Types.Where(t => t.IsTreePage).Select(t => t.Key)], ct);

    private static async ValueTask SyncLayerMountsAsync(OperationContext ctx, IReadOnlyList<(Guid Layer, string Site)> layers, CancellationToken ct)
    {
        foreach (var (layer, siteId) in layers)
        {
            if (ctx.Schema.FindSite(siteId) is { } site)
            {
                await SyncLayerMountsAsync(ctx, layer, site, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>The path a page's values in <paramref name="loaded"/> give it in a layer; null when it has none there.</summary>
    internal static async ValueTask<string?> PathAsync(OperationContext ctx, Guid layerId, LoadedEntry loaded, SiteDefinition site, string locale, CancellationToken ct) =>
        await DraftRouteAsync(ctx, layerId, loaded, site, locale, loaded.CurrentFields(locale), null, null, ct).ConfigureAwait(false) is { Path: not NoPath and var path } ? path : null;

    /// <summary>
    /// A page's route in a layer, from its values there: a tree page under its parent's route in the layer (or its
    /// published route); a mounted page under the layer's mount (or the published one); a reference prefix from the
    /// referenced entry's published value. Null when it has no path in the layer yet; at <see cref="NoPath"/> for a tree page
    /// without a slug there, or below one.
    /// </summary>
    private static async ValueTask<DraftRouteRow?> DraftRouteAsync(OperationContext ctx, Guid layerId, LoadedEntry loaded, SiteDefinition site, string locale, JsonObject fields,
        ParentPath? parentPath, MountPath? mountPath, CancellationToken ct)
    {
        var route = await UnboundedRouteAsync(ctx, layerId, loaded, site, locale, fields, parentPath, mountPath, ct).ConfigureAwait(false);
        return route is null || !RoutePaths.IsTooLong(route.Path) ? route
            : route with { Path = Bounded(route.Path, (await GetCanonicalRouteAsync(ctx, site.Id, locale, loaded.Entry.Id, ct).ConfigureAwait(false))?.Path) };
    }

    /// <summary><see cref="DraftRouteAsync"/>, however long its path.</summary>
    private static async ValueTask<DraftRouteRow?> UnboundedRouteAsync(OperationContext ctx, Guid layerId, LoadedEntry loaded, SiteDefinition site, string locale, JsonObject fields,
        ParentPath? parentPath, MountPath? mountPath, CancellationToken ct)
    {
        var entry = loaded.Entry;
        var route = loaded.Type.Route!;
        var slug = (string?)fields["slug"] ?? "";
        DraftRouteRow Make(string path) => new(layerId, site.Id, locale, path, entry.Id, RouteRow.Canonical, ctx.Now);
        if (route.IsTree)
        {
            if (loaded.CurrentParent is not { } parentId)
            {
                return Make(RoutePaths.TreePath(site, locale, null, slug));
            }
            var parent = parentPath is not null
                ? await parentPath(parentId, locale, ct).ConfigureAwait(false)
                : await GetDraftRouteAsync(ctx, layerId, site.Id, locale, parentId, ct).ConfigureAwait(false)
                  ?? (await GetCanonicalRouteAsync(ctx, site.Id, locale, parentId, ct).ConfigureAwait(false))?.Path;
            return parent is null ? null : Make(parent == NoPath || slug.Length == 0 ? NoPath : RoutePaths.TreePath(site, locale, parent, slug));
        }

        string? anchorPath = null;
        Guid? anchorEntry = null;
        if (route.Mount is not null && mountPath is not null)
        {
            anchorPath = await mountPath(route.AnchorKey!, locale, ct).ConfigureAwait(false);
        }
        else if (route.Mount is not null)
        {
            anchorPath = await GetLayerMountAsync(ctx, layerId, site.Id, locale, route.AnchorKey!, ct).ConfigureAwait(false) is { Path: var own }
                ? (own == NoPath ? null : own)
                : (await GetAnchorsAsync(ctx, site.Id, ct).ConfigureAwait(false)).FirstOrDefault(a => a.Kind == RouteRow.Mount && a.AnchorKey == route.AnchorKey && a.Locale == locale)?.Path;
        }
        else if (route.Reference is { } reference && Routing.RefId(fields[reference.Field!]) is { } target)
        {
            anchorEntry = target;
            anchorPath = await LayerReferencePrefixAsync(ctx, layerId, site, locale, route.AnchorKey!, target, ct).ConfigureAwait(false);
        }
        if (route.AnchorKey is not null && anchorPath is null)
        {
            return null;
        }
        if (RestOfPath(loaded.Type, fields) is not { } rest)
        {
            return null;
        }
        return Make(anchorPath is null ? site.PathPrefix(locale) + "/" + rest : RouteRow.Join(anchorPath, rest)) with { AnchorKey = route.AnchorKey, AnchorEntryId = anchorEntry };
    }

    /// <summary>The part of a page's path after its anchor (the whole of it after the site's prefix without one), from its values; null while one it needs is missing.</summary>
    internal static string? RestOfPath(ContentTypeSchema type, JsonObject fields)
    {
        var rest = new List<string>();
        foreach (var token in type.Route!.AfterAnchor)
        {
            var segment = token.Kind switch
            {
                RouteTokenKind.Literal => token.Text,
                RouteTokenKind.Slug => (string?)fields["slug"] is { Length: > 0 } slug ? slug : null,
                RouteTokenKind.Field => Routing.Segment(type.FindField(token.Field!), fields[token.Field!], token.Format),
                _ => null,
            };
            if (segment is null)
            {
                return null;
            }
            rest.Add(segment);
        }
        return string.Join('/', rest);
    }

    /// <summary>
    /// A drafted tree page whose path in the layer differs from its published path moves its subtree in the layer: its
    /// published descendants without drafts there get routes derived from its layer path; drafted ones are projected
    /// again (and derive for their own subtrees). ADR 0013: a draft slug change recomputes that layer's subtree routes.
    /// </summary>
    private static async ValueTask DeriveSubtreeAsync(OperationContext ctx, Guid layerId, Guid entryId, SiteDefinition site, IReadOnlyList<DraftRouteRow> own,
        IReadOnlyCollection<RouteRow> published, CancellationToken ct)
    {
        var before = await GetDerivedDraftRoutesAsync(ctx, [layerId], [entryId], ct).ConfigureAwait(false);
        var derived = new List<DraftRouteRow>();
        var reproject = new List<Guid>();
        var moved = new List<(DraftRouteRow Own, RouteRow Published, IReadOnlyList<RouteRow> Below)>();
        foreach (var (route, stored) in Moved(own, published))
        {
            // Published descendant routes below a page are not cached; they come from storage.
            moved.Add((route, stored, await ctx.Content.GetDescendantRoutesAsync(entryId, site.Id, route.Locale, ct).ConfigureAwait(false)));
        }
        // A drafted descendant computes its own path (and its subtree's) from its parent's in the layer.
        var drafted = (await GetEntryDraftRoutesAsync(ctx, layerId, [.. moved.SelectMany(m => m.Below).Select(r => r.EntryId).Distinct()], ct).ConfigureAwait(false))
            .Where(IsOwn).Select(r => r.EntryId).ToHashSet();
        foreach (var (route, stored, below) in moved)
        {
            var passed = new List<string>();
            foreach (var descendant in below)
            {
                if (passed.Any(p => descendant.Path.StartsWith(p + "/", StringComparison.Ordinal)))
                {
                    continue;
                }
                if (drafted.Contains(descendant.EntryId))
                {
                    passed.Add(descendant.Path);
                    reproject.Add(descendant.EntryId);
                    continue;
                }
                derived.Add(new DraftRouteRow(layerId, site.Id, route.Locale, Follow(descendant.Path, stored.Path, route.Path), descendant.EntryId,
                    RouteRow.Canonical, ctx.Now) { DerivedFrom = entryId });
            }
        }
        // Pages the layer drafts under this one, or under one it moves or moved until now (created in the layer, or drafted
        // there), whose own path in the layer isn't below their parent's there any more: projected again, so a parent renamed
        // in the layer moves them, and one renamed back takes them back.
        var parents = own.Concat(derived).ToLookup(r => r.EntryId);
        var back = before.Select(r => r.EntryId).Except(derived.Select(r => r.EntryId)).ToHashSet();
        var children = await GetDraftedChildrenAsync(ctx, [layerId], [entryId, .. derived.Select(r => r.EntryId).Concat(back).Distinct()], ct).ConfigureAwait(false);
        var childRoutes = (await GetEntryDraftRoutesAsync(ctx, layerId, [.. children.Select(c => c.Entry).Distinct()], ct).ConfigureAwait(false)).Where(IsOwn).ToLookup(r => r.EntryId);
        foreach (var (_, child, parent) in children)
        {
            if ((back.Contains(parent) || parents[parent].Any(r => !childRoutes[child].Any(c => c.Locale == r.Locale && IsChildPath(c.Path, r.Path))))
                && ctx.ReprojectedChildren.Add((layerId, child)))
            {
                reproject.Add(child);
            }
        }
        await SaveDerivedAsync(ctx, before, derived, ct).ConfigureAwait(false);
        await ReprojectAsync(ctx, layerId, [.. reproject.Distinct()], ct).ConfigureAwait(false);
    }

    /// <summary>
    /// A layer's own mount paths: where each mount is in the layer (the singleton's page reference as drafted there, and
    /// that page's path in the layer), recorded with that page when it isn't the published mount's page at its path, so preview
    /// resolves pages below a mount the layer moves. Drafted pages below a mount that changed are projected again.
    /// </summary>
    private static async ValueTask SyncLayerMountsAsync(OperationContext ctx, Guid layerId, SiteDefinition site, CancellationToken ct, bool rederive = false)
    {
        var mounts = ctx.Schema.Types.Where(t => t.Route?.Mount is not null).GroupBy(t => t.Route!.AnchorKey!).ToList();
        if (mounts.Count == 0)
        {
            return;
        }
        var layer = layerId == ChangesetRules.SharedLayer ? (Guid?)null : layerId;
        var published = await GetAnchorsAsync(ctx, site.Id, ct).ConfigureAwait(false);
        var changedTypes = new List<string>();
        var changedMounts = new List<(string Key, Guid Settings)>();
        foreach (var group in mounts)
        {
            var mount = group.First().Route!.Mount!;
            var settingsId = await FindSingletonAsync(ctx, mount.SettingsType!, site.Id, "", ct).ConfigureAwait(false);
            LoadedEntry? settings = null;
            if (settingsId is { } id && await GetEntryAsync(ctx, id, ct).ConfigureAwait(false) is { Lifecycle: "active" } row && (row.CreatedIn is null || row.CreatedIn == layer))
            {
                settings = await LoadLayerEntryAsync(ctx, id, layer, ct).ConfigureAwait(false);
            }
            foreach (var locale in site.Locales)
            {
                string? path = null;
                Guid? page = null;
                if (settings is not null && Routing.RefId(settings.CurrentFields(locale)[mount.Field!]) is { } pageId)
                {
                    page = pageId;
                    path = await GetDraftRouteAsync(ctx, layerId, site.Id, locale, pageId, ct).ConfigureAwait(false)
                        ?? (await GetCanonicalRouteAsync(ctx, site.Id, locale, pageId, ct).ConfigureAwait(false))?.Path;
                    path = path == NoPath ? null : path;
                }
                var current = published.FirstOrDefault(a => a.Kind == RouteRow.Mount && a.AnchorKey == group.Key && a.Locale == locale);
                var before = await GetLayerMountAsync(ctx, layerId, site.Id, locale, group.Key, ct).ConfigureAwait(false);
                // Another page at the published mount's path is the layer's own mount all the same: it stays there when the published
                // one moves (#292). No page there in the layer, where the published state has one: the layer has no mount (recorded
                // at its settings).
                var layerPath = path is null ? (current is null || settingsId is null ? null : NoPath)
                    : path == current?.Path && page == current.EntryId ? null : path;
                if (rederive && settingsId is { } settingsOf)
                {
                    changedMounts.Add((group.Key, settingsOf));
                }
                // The row names its page as well: a publish that moves that page finds the layer by it (GetMountLayersAsync). Two
                // pages can share a path here, a drafted one where another is published, so the same path can be at another page (#273).
                var at = page ?? settingsId;
                if (layerPath != before?.Path || (before is not null && before.EntryId != at))
                {
                    await SetLayerMountAsync(ctx, layerId, site.Id, locale, group.Key, at, layerPath, ctx.Now, ct).ConfigureAwait(false);
                }
                if (layerPath != before?.Path)
                {
                    changedTypes.AddRange(group.Select(t => t.Key));
                    if (settingsId is { } changedSettings)
                    {
                        changedMounts.Add((group.Key, changedSettings));
                    }
                }
            }
        }
        foreach (var (key, settingsId) in changedMounts.Distinct())
        {
            await DeriveBelowMountAsync(ctx, layerId, site, key, settingsId, ct).ConfigureAwait(false);
        }
        if (changedTypes.Count == 0)
        {
            return;
        }
        // A layer's drafted entries are not cached; they come from storage.
        await ReprojectAsync(ctx, layerId, await ctx.Content.GetDraftedEntriesAsync(layerId, changedTypes.Distinct().ToList(), ct).ConfigureAwait(false), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The routes a layer with its own mount (moved, or none where the published one is) gives the published pages below
    /// the published mount that it doesn't draft: under its mount's path, or no address (<see cref="NoPath"/>). Derived from
    /// the mount's settings, so they go with the layer's mount, and kept by <see cref="DeriveForAsync"/> as pages publish.
    /// </summary>
    private static async ValueTask DeriveBelowMountAsync(OperationContext ctx, Guid layerId, SiteDefinition site, string key, Guid settingsId, CancellationToken ct)
    {
        var mounts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var locale in site.Locales)
        {
            if (await GetLayerMountAsync(ctx, layerId, site.Id, locale, key, ct).ConfigureAwait(false) is { Path: var path })
            {
                mounts[locale] = path;
            }
        }
        // Published routes below a mount and the layers drafting their entries are not cached; they come from storage.
        var below = mounts.Count == 0 ? [] : await ctx.Content.GetRoutesBelowMountAsync(site.Id, key, ct).ConfigureAwait(false);
        var drafted = below.Count == 0 ? [] : (await ctx.Content.GetDraftingLayersAsync([.. below.Select(r => r.EntryId).Distinct()], ct).ConfigureAwait(false))
            .Where(d => d.Layer == layerId).Select(d => d.Entry).ToHashSet();
        var before = (await GetDerivedDraftRoutesAsync(ctx, [layerId], [settingsId], ct).ConfigureAwait(false)).Where(r => r.SiteId == site.Id && r.AnchorKey == key).ToList();
        var after = below.Where(r => !drafted.Contains(r.EntryId) && mounts.ContainsKey(r.Locale)).Select(r => BelowMount(ctx, layerId, r, mounts[r.Locale], settingsId)).ToList();
        await SaveDerivedAsync(ctx, before, after, ct).ConfigureAwait(false);
    }

    private static DraftRouteRow BelowMount(OperationContext ctx, Guid layerId, RouteRow route, string mountPath, Guid settingsId) =>
        new(layerId, route.SiteId, route.Locale, mountPath == NoPath ? NoPath : Bounded(RouteRow.Join(mountPath, RouteRow.RelativeTo(route.AnchorPath!, route.Path)), route.Path), route.EntryId,
            RouteRow.Canonical, ctx.Now)
        {
            DerivedFrom = settingsId, AnchorKey = route.AnchorKey,
        };

    /// <summary>The routes layers with their own mount give some published pages below the published mounts (<see cref="DeriveBelowMountAsync"/>).</summary>
    private static async ValueTask<List<DraftRouteRow>> BelowMountsAsync(OperationContext ctx, IReadOnlyList<RouteRow> mounted, Guid? onlyLayer, CancellationToken ct)
    {
        var derived = new List<DraftRouteRow>();
        if (mounted.Count == 0)
        {
            return derived;
        }
        var layerMounts = (await ctx.DraftProjection.GetLayerMountsAsync(ctx, [.. mounted.Select(r => r.AnchorKey!).Distinct()], ct).ConfigureAwait(false))
            .Where(m => onlyLayer is null || m.LayerId == onlyLayer).ToList();
        if (layerMounts.Count == 0)
        {
            return derived;
        }
        // Which layers draft an entry are not cached reads.
        var drafted = (await ctx.Content.GetDraftingLayersAsync([.. mounted.Select(r => r.EntryId).Distinct()], ct).ConfigureAwait(false)).ToLookup(d => d.Entry, d => d.Layer);
        var settings = new Dictionary<(string Site, string Key), Guid?>();
        foreach (var route in mounted)
        {
            foreach (var mount in layerMounts.Where(m => m.SiteId == route.SiteId && m.Locale == route.Locale && m.AnchorKey == route.AnchorKey && !drafted[route.EntryId].Contains(m.LayerId)))
            {
                if (!settings.TryGetValue((route.SiteId, route.AnchorKey!), out var settingsId))
                {
                    var token = ctx.Schema.Types.Select(t => t.Route).FirstOrDefault(r => r?.Mount is not null && r.AnchorKey == route.AnchorKey)?.Mount;
                    settings[(route.SiteId, route.AnchorKey!)] = settingsId = token is null ? null
                        : await FindSingletonAsync(ctx, token.SettingsType!, route.SiteId, "", ct).ConfigureAwait(false);
                }
                if (settingsId is { } id)
                {
                    derived.Add(BelowMount(ctx, mount.LayerId, route, mount.Path, id));
                }
            }
        }
        return derived;
    }
}

/// <summary>The entries a plan's steps have written in its changeset, whose draft documents and routes wait for the last step.</summary>
internal sealed record DeferredProjections(Guid Changeset)
{
    public HashSet<Guid> Entries { get; } = [];
}
