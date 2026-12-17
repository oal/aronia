using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Json;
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
    /// <summary>Projects an entry's draft documents and routes in the layer it was loaded in.</summary>
    public static async ValueTask ProjectLayerAsync(OperationContext ctx, LoadedEntry loaded, IReadOnlyList<ChangeRow> entryChanges, CancellationToken ct)
    {
        var entry = loaded.Entry;
        var type = loaded.Type;
        var layerId = loaded.Layer ?? ChangesetRules.SharedLayer;
        // A restore the layer records shows the entry only while it is deleted: once it is active again (restored directly),
        // a layer without drafts of it has nothing of its own to show.
        var changes = loaded.Layer is { } layer
            ? entryChanges.Where(c => c.ChangesetId == layer && c.EntryId == entry.Id && (c.Kind != ChangeKinds.Restore || entry.Lifecycle != "active")).ToList()
            : [];
        // The drafts this projection reads; the store writes nothing if they have been replaced since (a stale projection).
        var source = loaded.AllParts.Select(p => p.Draft?.Revision ?? 0).DefaultIfEmpty(0).Max();
        if (!loaded.AllParts.Any(p => p.Draft is not null) && changes.Count == 0)
        {
            await ctx.Content.ReplaceDraftDocumentsAsync(layerId, entry.Id, [], [], loaded.Layer, source, ct).ConfigureAwait(false);
            if (type.IsTreePage || IsReferencePrefixSource(ctx.Schema, type))
            {
                await ctx.Content.ReplaceDerivedDraftRoutesAsync(layerId, entry.Id, [], ct).ConfigureAwait(false);
            }
            // Undone, the settings or a page give the layer no mount of its own any more.
            await SyncDroppedAsync(ctx, loaded, ct).ConfigureAwait(false);
            return;
        }

        var site = entry.SiteId is { } siteId ? ctx.Schema.FindSite(siteId) : null;
        var (documents, routes) = await BuildAsync(ctx, loaded, layerId, changes, null, ct).ConfigureAwait(false);
        await ctx.Content.ReplaceDraftDocumentsAsync(layerId, entry.Id, documents, routes, loaded.Layer, source, ct).ConfigureAwait(false);
        if (site is not null && type.IsTreePage)
        {
            await DeriveSubtreeAsync(ctx, layerId, entry.Id, site, routes, ct).ConfigureAwait(false);
        }
        if (site is not null && (type.IsTreePage || type.IsSingleton))
        {
            await SyncLayerMountsAsync(ctx, layerId, site, ct).ConfigureAwait(false);
        }
        if (IsReferencePrefixSource(ctx.Schema, type))
        {
            await DeriveBelowReferenceAsync(ctx, layerId, entry.Id, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// How a tree page finds its parent's path in the view being projected: in a layer, the parent's draft route there or
    /// its published route; in a stack's overlay, the parent's path in the stack.
    /// </summary>
    internal delegate ValueTask<string?> ParentPath(Guid parentId, string locale, CancellationToken ct);

    /// <summary>A mount's path for an overlay (the highest layer of the stack that moves it, else the published one); null when it has none.</summary>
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
        foreach (var key in Publishing.DocumentKeys(ctx.Schema, entry))
        {
            var locale = key.Locale;
            var tombstone = changes.Any(c => c.Kind == ChangeKinds.Delete || (c.Kind == ChangeKinds.Unpublish && (c.Locale is null || c.Locale == locale)));
            if (tombstone)
            {
                var marker = new JsonObject { ["id"] = entry.Id.ToString(), ["type"] = entry.Type, ["locale"] = locale, ["tombstone"] = true };
                documents.Add(new DraftDocumentRow(layerId, key.SiteId, entry.Id, locale, true, entry.Type, marker.ToJsonString(), [], [$"e:{entry.Id}"], ctx.Schema.Hash, null));
                continue;
            }
            var exists = loaded.Invariant.Exists && (!type.HasVariants || loaded.VisibleVariant(locale) is not null);
            if (!active || !exists)
            {
                continue;
            }

            var raw = loaded.RawCurrent(locale);
            var fields = type.Upgrade(raw);
            var main = type.HasVariants ? loaded.Variant(locale)! : loaded.Invariant;
            string? url = null;
            if (type.IsPage && site is not null && site.Locales.Contains(locale) &&
                await DraftRouteAsync(ctx, layerId, loaded, site, locale, fields, parentPath, mountPath, ct).ConfigureAwait(false) is { } route)
            {
                url = route.Path;
                routes.Add(route);
            }

            var live = loaded.IsLive(locale);
            var changed = loaded.PartsFor(locale).Any(p => p.Draft is { ChangedFields.Count: > 0 });
            var documentFields = raw.Any(p => type.IsUnknownKey(p.Key)) ? type.Invariant.Carry(fields, raw) : (JsonObject)fields.DeepClone();
            ComputedValues.Add(ctx.Registry, type, documentFields, strict: false);
            var document = new PublishedEntry
            {
                Id = entry.Id,
                Type = entry.Type,
                Locale = locale,
                Sys = new PublishedSys
                {
                    Site = entry.SiteId,
                    Version = main.Published?.Id ?? Guid.Empty,
                    Status = !live ? EntryStatus.Unpublished : changed ? EntryStatus.Changed : EntryStatus.Published,
                    Title = EntryLoader.Title(type, fields),
                    Url = url,
                    CreatedAt = entry.CreatedAt,
                    // When the parts it reads last changed (a draft written, a part saved), not when it was built: a stack's
                    // overlay builds per request, and its documents read the same on every request.
                    UpdatedAt = loaded.PartsFor(locale).Max(p => p.Draft is { } d && d.UpdatedAt > p.Part.UpdatedAt ? d.UpdatedAt : p.Part.UpdatedAt),
                    PublishedAt = main.Part.PublishedAt ?? ctx.Now,
                    FirstPublishedAt = main.Part.FirstPublishedAt ?? ctx.Now,
                    Parent = type.IsPage ? loaded.CurrentParent : null,
                    RequestedLocale = locale,
                },
                Fields = documentFields,
            };
            var doc = JsonSerializer.SerializeToNode(document, AroniaJson.Context.PublishedEntry)!.AsObject();
            if (main.Published is null)
            {
                // A draft document of a part that was never published has no version and no publish times.
                doc["sys"]!["version"] = null;
                doc["sys"]!["publishedAt"] = null;
                doc["sys"]!["firstPublishedAt"] = null;
            }
            var refIds = ValueWalker.References(ctx.Schema, type, fields).Select(r => r.Target).Distinct().ToList();
            documents.Add(new DraftDocumentRow(layerId, key.SiteId, entry.Id, locale, false, entry.Type, doc.ToJsonString(), refIds, [$"e:{entry.Id}"],
                ctx.Schema.Hash, main.Part.PublishedAt) { Visibility = visibility ??= await EffectiveAsync(ctx, loaded, ct).ConfigureAwait(false) });
        }
        return (documents, routes);
    }

    /// <summary>
    /// A draft document's effective visibility (docs/spec/09-security.md#visibility): the entry's own as the layer has it,
    /// its type's minimum and, for a tree page, its drafted parent's published effective visibility; what the layer's
    /// documents would be published with, so a preview stack shows a visibility change.
    /// </summary>
    private static async ValueTask<string> EffectiveAsync(OperationContext ctx, LoadedEntry loaded, CancellationToken ct)
    {
        var parent = loaded.Type.IsTreePage && loaded.CurrentParent is { } parentId
            ? (await ctx.Content.GetEffectiveVisibilitiesAsync([parentId], ct).ConfigureAwait(false)).GetValueOrDefault(parentId)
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
        if (!await ctx.Content.HasLayerDocumentAsync(layerId, target, ct).ConfigureAwait(false))
        {
            return await Routing.ReferencePrefixAsync(ctx, new FutureState(ctx), site, locale, key, target, ct).ConfigureAwait(false);
        }
        var value = await ctx.Content.GetLayerFieldAsync(layerId, target, site.Id, locale, reference.TargetField!, ct).ConfigureAwait(false);
        if (Routing.Slugify(value is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null) is not { } segment)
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
        var derived = new List<DraftRouteRow>();
        var below = await ctx.Content.GetRoutesBelowReferenceAsync(entryId, ct).ConfigureAwait(false);
        foreach (var group in below.GroupBy(r => (r.SiteId, r.Locale, r.AnchorKey, r.AnchorPath)))
        {
            if (ctx.Schema.FindSite(group.Key.SiteId) is not { } site || group.Key.AnchorKey is not { } key || group.Key.AnchorPath is not { } published)
            {
                continue;
            }
            var prefix = await LayerReferencePrefixAsync(ctx, layerId, site, group.Key.Locale, key, entryId, ct).ConfigureAwait(false);
            if (prefix == published)
            {
                continue;
            }
            foreach (var route in group)
            {
                if ((await ctx.Content.GetDraftRoutesAsync(layerId, route.EntryId, ct).ConfigureAwait(false)).Any(IsOwn)
                    || await ctx.Content.HasLayerDocumentAsync(layerId, route.EntryId, ct).ConfigureAwait(false))
                {
                    // Drafted in the layer: its own projection decides its path.
                    continue;
                }
                if (prefix is not null)
                {
                    derived.Add(new DraftRouteRow(layerId, site.Id, route.Locale, RouteRow.Join(prefix, RouteRow.RelativeTo(published, route.Path)), route.EntryId,
                        RouteRow.Canonical, ctx.Now) { DerivedFrom = entryId, AnchorKey = key, AnchorEntryId = entryId });
                }
            }
        }
        await ctx.Content.ReplaceDerivedDraftRoutesAsync(layerId, entryId, derived, ct).ConfigureAwait(false);
        var routed = ctx.Schema.Types.Where(t => t.Route?.Reference is not null).Select(t => t.Key).ToList();
        var layer = layerId == ChangesetRules.SharedLayer ? (Guid?)null : layerId;
        foreach (var id in await ctx.Content.GetDraftedEntriesAsync(layerId, routed, ct).ConfigureAwait(false))
        {
            if (id == entryId)
            {
                continue;
            }
            var drafted = await EntryLoader.LoadAsync(ctx, new EntryRef(id), lockEntry: false, ct, includeDeleted: true, layer: layer).ConfigureAwait(false);
            await ProjectLayerAsync(ctx, drafted, await ctx.Content.GetEntryChangesAsync(id, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// <see cref="RefreshAsync(OperationContext, Guid, CancellationToken)"/> for many entries, in the order given, with
    /// what each reads loaded for all of them at once (the publishing pipeline's refresh).
    /// </summary>
    public static async ValueTask RefreshAsync(OperationContext ctx, IReadOnlyList<Guid> entryIds, CancellationToken ct)
    {
        var inputs = await ctx.Content.GetEntryInputsAsync([.. entryIds.Distinct()], ct).ConfigureAwait(false);
        var deriving = await ctx.Content.GetDerivingEntriesAsync(entryIds, ct).ConfigureAwait(false);
        var mounts = await MountRefresh.StartAsync(ctx, [.. inputs.Values.Select(i => i.Entry)], ct).ConfigureAwait(false);
        foreach (var entryId in entryIds.Distinct())
        {
            var keep = new List<Guid>();
            if (inputs.TryGetValue(entryId, out var input))
            {
                var entry = input.Entry;
                var layers = input.Drafts.Select(d => d.ChangesetId).Concat(input.Changes.Select(c => (Guid?)c.ChangesetId)).Distinct().ToList();
                foreach (var layer in layers)
                {
                    if (entry.CreatedIn is { } createdIn && createdIn != layer)
                    {
                        continue;
                    }
                    await ProjectLayerAsync(ctx, EntryLoader.Load(ctx, input, layer), input.Changes, ct).ConfigureAwait(false);
                    keep.Add(layer ?? ChangesetRules.SharedLayer);
                }
            }
            await ctx.Content.DeleteDraftDocumentsAsync(entryId, keep, ct).ConfigureAwait(false);
            mounts?.Keep(entryId, keep);
        }
        await DeriveAgainAsync(ctx, deriving, ct).ConfigureAwait(false);
        await SyncMountsAsync(ctx, mounts, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Reprojects an entry in every layer that has a draft of it or a structural change to it, and removes it from the
    /// layers that no longer do: what a publish, or discarding a draft, does after writing.
    /// </summary>
    public static async ValueTask RefreshAsync(OperationContext ctx, Guid entryId, CancellationToken ct)
    {
        var drafts = await ctx.Content.GetDraftsAsync(entryId, ct).ConfigureAwait(false);
        var changes = await ctx.Content.GetEntryChangesAsync(entryId, ct).ConfigureAwait(false);
        var layers = drafts.Select(d => d.ChangesetId).Concat(changes.Select(c => (Guid?)c.ChangesetId)).Distinct().ToList();
        var entry = await ctx.Content.GetEntryAsync(entryId, ct).ConfigureAwait(false);
        var deriving = await ctx.Content.GetDerivingEntriesAsync([entryId], ct).ConfigureAwait(false);
        var mounts = entry is null ? null : await MountRefresh.StartAsync(ctx, [entry], ct).ConfigureAwait(false);
        var keep = new List<Guid>();
        foreach (var layer in layers)
        {
            if (entry is null || (entry.CreatedIn is { } createdIn && createdIn != layer))
            {
                continue;
            }
            var loaded = await EntryLoader.LoadAsync(ctx, new EntryRef(entryId), lockEntry: false, ct, includeDeleted: true, layer: layer).ConfigureAwait(false);
            await ProjectLayerAsync(ctx, loaded, changes, ct).ConfigureAwait(false);
            keep.Add(layer ?? ChangesetRules.SharedLayer);
        }
        await ctx.Content.DeleteDraftDocumentsAsync(entryId, keep, ct).ConfigureAwait(false);
        mounts?.Keep(entryId, keep);
        await DeriveAgainAsync(ctx, deriving, ct).ConfigureAwait(false);
        await SyncMountsAsync(ctx, mounts, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Refreshing a page removes the routes drafted entries above it derived for it in layers that don't draft the page
    /// itself, and the page may have moved or gone in published state: those entries derive theirs again, from what they
    /// draft (an entry whose draft is gone there has nothing to derive from).
    /// </summary>
    private static async ValueTask DeriveAgainAsync(OperationContext ctx, IReadOnlyList<(Guid Layer, Guid DerivedFrom)> deriving, CancellationToken ct)
    {
        if (deriving.Count == 0)
        {
            return;
        }
        // What was projected from them until now read their routes as they were.
        ctx.ReprojectedChildren.Clear();
        foreach (var (layer, id) in deriving)
        {
            if (!await ctx.Content.HasLayerDocumentAsync(layer, id, ct).ConfigureAwait(false) || await ctx.Content.GetEntryAsync(id, ct).ConfigureAwait(false) is not { } entry ||
                ctx.Schema.FindType(entry.Type) is not { } type)
            {
                continue;
            }
            if (type.IsTreePage && entry.SiteId is { } siteId && ctx.Schema.FindSite(siteId) is { } site)
            {
                var own = (await ctx.Content.GetDraftRoutesAsync(layer, id, ct).ConfigureAwait(false)).Where(IsOwn).ToList();
                await DeriveSubtreeAsync(ctx, layer, id, site, own, ct).ConfigureAwait(false);
            }
            if (IsReferencePrefixSource(ctx.Schema, type))
            {
                await DeriveBelowReferenceAsync(ctx, layer, id, ct).ConfigureAwait(false);
            }
        }
    }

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
    /// didn't have, without touching the drafts that move it.
    /// </summary>
    public static async ValueTask SyncLayerMountsAsync(OperationContext ctx, CancellationToken ct)
    {
        if (MountSettings(ctx.Schema).Count > 0)
        {
            await SyncLayerMountsAsync(ctx, await MountingLayersAsync(ctx, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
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
        (await DraftRouteAsync(ctx, layerId, loaded, site, locale, loaded.CurrentFields(locale), null, null, ct).ConfigureAwait(false))?.Path;

    /// <summary>
    /// A page's route in a layer, from its values there: a tree page under its parent's route in the layer (or its
    /// published route); a mounted page under the layer's mount (or the published one); a reference prefix from the
    /// referenced entry's published value. Null when it has no path in the layer yet.
    /// </summary>
    private static async ValueTask<DraftRouteRow?> DraftRouteAsync(OperationContext ctx, Guid layerId, LoadedEntry loaded, SiteDefinition site, string locale, JsonObject fields,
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
                : await ctx.Content.GetDraftRouteAsync(layerId, site.Id, locale, parentId, ct).ConfigureAwait(false)
                  ?? (await ctx.Content.GetCanonicalRouteAsync(site.Id, locale, parentId, ct).ConfigureAwait(false))?.Path;
            return parent is null ? null : Make(RoutePaths.TreePath(site, locale, parent, slug));
        }

        string? anchorPath = null;
        Guid? anchorEntry = null;
        if (route.Mount is not null && mountPath is not null)
        {
            anchorPath = await mountPath(route.AnchorKey!, locale, ct).ConfigureAwait(false);
        }
        else if (route.Mount is not null)
        {
            anchorPath = await ctx.Content.GetLayerMountAsync(layerId, site.Id, locale, route.AnchorKey!, ct).ConfigureAwait(false)
                ?? (await ctx.Content.GetAnchorsAsync(site.Id, ct).ConfigureAwait(false)).FirstOrDefault(a => a.Kind == RouteRow.Mount && a.AnchorKey == route.AnchorKey && a.Locale == locale)?.Path;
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
        var rest = new List<string>();
        foreach (var token in route.AfterAnchor)
        {
            var segment = token.Kind switch
            {
                RouteTokenKind.Literal => token.Text,
                RouteTokenKind.Slug => slug.Length > 0 ? slug : null,
                RouteTokenKind.Field => Routing.Segment(loaded.Type.FindField(token.Field!), fields[token.Field!], token.Format),
                _ => null,
            };
            if (segment is null)
            {
                return null;
            }
            rest.Add(segment);
        }
        var path = anchorPath is null ? site.PathPrefix(locale) + "/" + string.Join('/', rest) : RouteRow.Join(anchorPath, string.Join('/', rest));
        return Make(path) with { AnchorKey = route.AnchorKey, AnchorEntryId = anchorEntry };
    }

    /// <summary>
    /// A drafted tree page whose path in the layer differs from its published path moves its subtree in the layer: its
    /// published descendants without drafts there get routes derived from its layer path; drafted ones are projected
    /// again (and derive for their own subtrees). ADR 0013: a draft slug change recomputes that layer's subtree routes.
    /// </summary>
    private static async ValueTask DeriveSubtreeAsync(OperationContext ctx, Guid layerId, Guid entryId, SiteDefinition site, IReadOnlyList<DraftRouteRow> own,
        CancellationToken ct)
    {
        var derived = new List<DraftRouteRow>();
        var reproject = new List<Guid>();
        foreach (var route in own)
        {
            var published = await ctx.Content.GetCanonicalRouteAsync(site.Id, route.Locale, entryId, ct).ConfigureAwait(false);
            if (published is null || published.Path == route.Path)
            {
                continue;
            }
            var drafted = new List<string>();
            foreach (var descendant in await ctx.Content.GetDescendantRoutesAsync(entryId, site.Id, route.Locale, ct).ConfigureAwait(false))
            {
                if (drafted.Any(p => descendant.Path.StartsWith(p + "/", StringComparison.Ordinal)))
                {
                    continue;
                }
                if ((await ctx.Content.GetDraftRoutesAsync(layerId, descendant.EntryId, ct).ConfigureAwait(false)).Any(IsOwn))
                {
                    // A drafted descendant computes its own path (and its subtree's) from its parent's in the layer.
                    drafted.Add(descendant.Path);
                    reproject.Add(descendant.EntryId);
                    continue;
                }
                derived.Add(new DraftRouteRow(layerId, site.Id, route.Locale, FutureState.Rewrite(descendant.Path, published.Path, route.Path), descendant.EntryId,
                    RouteRow.Canonical, ctx.Now) { DerivedFrom = entryId });
            }
        }
        // Pages the layer drafts under this one, or under one it moves (created in the layer, or drafted there), whose own path
        // in the layer isn't below their parent's there any more: projected again, so a parent renamed in the layer moves them.
        var parents = own.Concat(derived).ToLookup(r => r.EntryId);
        foreach (var (child, parent) in await ctx.Content.GetDraftedChildrenAsync(layerId, [entryId, .. derived.Select(r => r.EntryId).Distinct()], ct).ConfigureAwait(false))
        {
            var childRoutes = await ctx.Content.GetDraftRoutesAsync(layerId, child, ct).ConfigureAwait(false);
            if (parents[parent].Any(r => !childRoutes.Any(c => IsOwn(c) && c.Locale == r.Locale && c.Path.StartsWith(r.Path == "/" ? "/" : r.Path + "/", StringComparison.Ordinal)))
                && ctx.ReprojectedChildren.Add((layerId, child)))
            {
                reproject.Add(child);
            }
        }
        await ctx.Content.ReplaceDerivedDraftRoutesAsync(layerId, entryId, derived, ct).ConfigureAwait(false);
        foreach (var id in reproject.Distinct())
        {
            var layer = layerId == ChangesetRules.SharedLayer ? (Guid?)null : layerId;
            var descendant = await EntryLoader.LoadAsync(ctx, new EntryRef(id), lockEntry: false, ct, includeDeleted: true, layer: layer).ConfigureAwait(false);
            await ProjectLayerAsync(ctx, descendant, await ctx.Content.GetEntryChangesAsync(id, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// A layer's own mount paths: where each mount is in the layer (the singleton's page reference as drafted there, and
    /// that page's path in the layer), recorded when it differs from the published mount, so preview resolves pages
    /// below a mount the layer moves. Drafted pages below a mount that changed are projected again.
    /// </summary>
    private static async ValueTask SyncLayerMountsAsync(OperationContext ctx, Guid layerId, SiteDefinition site, CancellationToken ct)
    {
        var mounts = ctx.Schema.Types.Where(t => t.Route?.Mount is not null).GroupBy(t => t.Route!.AnchorKey!).ToList();
        if (mounts.Count == 0)
        {
            return;
        }
        var layer = layerId == ChangesetRules.SharedLayer ? (Guid?)null : layerId;
        var published = await ctx.Content.GetAnchorsAsync(site.Id, ct).ConfigureAwait(false);
        var changedTypes = new List<string>();
        foreach (var group in mounts)
        {
            var mount = group.First().Route!.Mount!;
            var settingsId = await ctx.Content.FindSingletonAsync(mount.SettingsType!, site.Id, "", ct).ConfigureAwait(false);
            LoadedEntry? settings = null;
            if (settingsId is { } id && await ctx.Content.GetEntryAsync(id, ct).ConfigureAwait(false) is { Lifecycle: "active" } row && (row.CreatedIn is null || row.CreatedIn == layer))
            {
                settings = await EntryLoader.LoadAsync(ctx, new EntryRef(id), lockEntry: false, ct, layer: layer).ConfigureAwait(false);
            }
            foreach (var locale in site.Locales)
            {
                string? path = null;
                Guid? page = null;
                if (settings is not null && Routing.RefId(settings.CurrentFields(locale)[mount.Field!]) is { } pageId)
                {
                    page = pageId;
                    path = await ctx.Content.GetDraftRouteAsync(layerId, site.Id, locale, pageId, ct).ConfigureAwait(false)
                        ?? (await ctx.Content.GetCanonicalRouteAsync(site.Id, locale, pageId, ct).ConfigureAwait(false))?.Path;
                }
                var current = published.FirstOrDefault(a => a.Kind == RouteRow.Mount && a.AnchorKey == group.Key && a.Locale == locale)?.Path;
                var before = await ctx.Content.GetLayerMountAsync(layerId, site.Id, locale, group.Key, ct).ConfigureAwait(false);
                var layerPath = path == current ? null : path;
                if (layerPath != before)
                {
                    await ctx.Content.SetLayerMountAsync(layerId, site.Id, locale, group.Key, page, layerPath, ctx.Now, ct).ConfigureAwait(false);
                    changedTypes.AddRange(group.Select(t => t.Key));
                }
            }
        }
        if (changedTypes.Count == 0)
        {
            return;
        }
        foreach (var id in await ctx.Content.GetDraftedEntriesAsync(layerId, changedTypes.Distinct().ToList(), ct).ConfigureAwait(false))
        {
            var drafted = await EntryLoader.LoadAsync(ctx, new EntryRef(id), lockEntry: false, ct, includeDeleted: true, layer: layer).ConfigureAwait(false);
            await ProjectLayerAsync(ctx, drafted, await ctx.Content.GetEntryChangesAsync(id, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
        }
    }
}
