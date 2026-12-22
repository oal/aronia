using Aronia.Content;
using Aronia.Operations.Changesets;
using Aronia.Problems;
using Aronia.Query;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Operations.Entries;

/// <summary>
/// A preview stack's overlay (ADR 0013): where a stack's layers overlap, what publishing them in order would give. The
/// query store names the overlap (entries drafted in more than one layer, pages drafted in one layer whose parent has a
/// route in another, mounted pages drafted in one layer whose mount another layer moves); for each such entry this
/// merges its layers' drafts field by field, bottom layer first (a higher layer's change to a field wins, the others
/// keep the lower layers' changes, as publishing merges them), takes the structural changes as publishing them in order
/// would (a lower layer's delete holds unless a higher layer restores the entry; its unpublish holds in a locale unless a
/// higher layer restores the entry or the higher layers draft every part it needs to be live there), and projects the result
/// with <see cref="DraftProjection.BuildAsync"/>, the projection every layer uses, with each tree page's parent path
/// and each mount's path read from the stack. Pages below an overlay page whose path changed get their stack routes
/// rewritten under the new path.
/// </summary>
/// <remarks>
/// The entries are loaded set-based (<see cref="IContentStore.GetEntryInputsAsync"/>: a fixed number of statements
/// whatever the overlap) on the Query API's connections, so its <c>statement_timeout</c> applies. Above
/// <see cref="QueryOptions.OverlayLimit"/> overlapping entries the rest read as their highest layer has them and the
/// overlay says how many it left out (<see cref="StackOverlay.LeftOut"/>, a warning in <c>meta</c> and the
/// <c>Aronia-Overlay</c> header). Nothing is stored: the overlay is built per request, so there is nothing to
/// invalidate; listings, filters and sorting still run in SQL over it.
/// </remarks>
internal sealed class StackOverlayBuilder(IStorage storage, SchemaRegistry registry, OperationCatalog catalog, IChangesetPolicy changesetPolicy, TimeProvider clock,
    IServiceProvider services, QueryOptions? options = null) : IStackOverlayBuilder
{
    private IStorage Storage => storage;

    public async ValueTask<StackOverlay> BuildAsync(StackSource stack, SiteDefinition site, SchemaView view, CancellationToken ct)
    {
        try
        {
            return await BuildCoreAsync(stack, site, view, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (storage.IsStatementTimeout(ex) && !ct.IsCancellationRequested)
        {
            throw Fail.Unavailable(UnavailableReason.QueryTimeout, "Merging the preview's layers took longer than the Query API allows.",
                "Preview fewer changesets at once, or publish some of them.");
        }
    }

    private async ValueTask<StackOverlay> BuildCoreAsync(StackSource stack, SiteDefinition site, SchemaView view, CancellationToken ct)
    {
        var naive = stack with { Overlay = null };
        var overlap = await storage.Query.FindStackOverlapAsync(naive, site.Id, ct).ConfigureAwait(false);
        if (overlap.Count == 0)
        {
            return StackOverlay.Empty;
        }
        var limit = Math.Max(0, options?.OverlayLimit ?? QueryOptions.DefaultOverlayLimit);
        var merged = overlap.Count > limit ? [.. overlap.Take(limit)] : overlap;
        await using var session = await storage.BeginQueryReadAsync(ct).ConfigureAwait(false);
        var ctx = new OperationContext(catalog.Get(typeof(GetEntry)), Actor.System, dryRun: true, clock, session, registry, changesetPolicy, services, confirmed: false, view);
        var run = new Run(this, ctx, naive, site, [.. merged]);
        await run.PrepareAsync(ct).ConfigureAwait(false);
        foreach (var id in merged)
        {
            await run.EntryAsync(id, ct).ConfigureAwait(false);
        }
        await run.RewriteBelowAsync(ct).ConfigureAwait(false);
        return new StackOverlay(run.Documents, [.. run.Routes.Values]) { LeftOut = overlap.Count - merged.Count };
    }

    /// <summary>An overlay entry, merged and ready to project.</summary>
    private sealed record Prepared(LoadedEntry Loaded, Guid TopLayer, long Priority, IReadOnlyList<ChangeRow> Structural);

    /// <summary>One overlay build: the entries merged so far and their routes.</summary>
    private sealed class Run(StackOverlayBuilder owner, OperationContext ctx, StackSource stack, SiteDefinition site, HashSet<Guid> overlap)
    {
        private readonly Dictionary<Guid, bool> _done = [];
        private readonly Dictionary<Guid, Prepared> _prepared = [];

        /// <summary>Canonical routes as the layers alone give them, of the overlay entries and their parents, by entry.</summary>
        private ILookup<Guid, RouteRow> _routes = Array.Empty<RouteRow>().ToLookup(r => r.EntryId);

        private readonly Dictionary<(string Key, string Locale), string?> _mounts = [];
        private IReadOnlyList<RouteRow>? _anchors;

        private IQueryStore Queries => owner.Storage.Query;

        public List<OverlayDocument> Documents { get; } = [];

        /// <summary>Overlay routes by (locale, entry).</summary>
        public Dictionary<(string Locale, Guid Entry), OverlayRoute> Routes { get; } = [];

        /// <summary>Overlay pages whose path in the stack differs from what the layers alone give: (locale, old path, new path).</summary>
        private readonly List<(string Locale, string From, string? To)> _moved = [];

        /// <summary>Loads every overlay entry in one go, merges each in memory, then reads the routes of the entries and their parents at once.</summary>
        public async ValueTask PrepareAsync(CancellationToken ct)
        {
            var inputs = await ctx.Content.GetEntryInputsAsync(overlap, ct).ConfigureAwait(false);
            foreach (var (id, input) in inputs)
            {
                try
                {
                    if (Merge(id, input) is { } prepared)
                    {
                        _prepared[id] = prepared;
                    }
                }
                catch (ProblemException)
                {
                    // An entry the running model can't load (its type is pending): it reads as its highest layer has it.
                }
            }
            var ids = new HashSet<Guid>(_prepared.Keys);
            foreach (var prepared in _prepared.Values)
            {
                if (prepared.Loaded.CurrentParent is { } parent)
                {
                    ids.Add(parent);
                }
            }
            _routes = (await Queries.GetCanonicalRoutesAsync(stack, site.Id, ids, ct).ConfigureAwait(false)).ToLookup(r => r.EntryId);
        }

        /// <summary>An entry's drafts merged across the stack's layers, bottom first, with the structural changes that hold; null when no layer has it.</summary>
        private Prepared? Merge(Guid id, EntryInputs inputs)
        {
            var entry = inputs.Entry;
            var drafts = inputs.Drafts;
            var changes = inputs.Changes;
            // The stack's layers that have something of the entry, bottom first (null is the shared drafts).
            var layers = new List<(Guid Id, Guid? Changeset, long Priority)>();
            for (var i = 0; i < stack.Layers.Count; i++)
            {
                var layerId = stack.Layers[i];
                Guid? changeset = layerId == StackSource.SharedLayer ? null : layerId;
                if ((entry.CreatedIn is { } createdIn && createdIn != changeset)
                    || (!drafts.Any(d => d.ChangesetId == changeset) && !changes.Any(c => changeset is not null && c.ChangesetId == changeset)))
                {
                    continue;
                }
                layers.Add((layerId, changeset, i + 1));
            }
            if (layers.Count == 0)
            {
                return null;
            }
            var top = layers[^1];
            var loaded = EntryLoader.Load(ctx, inputs, top.Changeset);
            // A move in a lower layer holds unless a higher one moves the page again.
            if (!loaded.Moved && loaded.Type.IsTreePage)
            {
                foreach (var layer in Enumerable.Reverse(layers).Skip(1).Where(l => l.Changeset is not null))
                {
                    if (changes.Any(c => c.ChangesetId == layer.Changeset && c.Kind == ChangeKinds.Move))
                    {
                        var moved = EntryLoader.Load(ctx, inputs, layer.Changeset);
                        loaded = loaded with { Placement = moved.Placement, Moved = true };
                        break;
                    }
                }
            }
            // Layers whose drafts apply, as publishing the layers in order would: none while the entry is deleted there (a
            // shared draft left over on a deleted entry, or drafts below a lower layer's delete, don't publish), from the
            // layer that restores it on.
            var applying = new HashSet<Guid>();
            var deleted = entry.Lifecycle != "active";
            foreach (var layer in layers)
            {
                var own = changes.Where(c => layer.Changeset is { } changeset && c.ChangesetId == changeset && c.EntryId == id).ToList();
                if (own.Any(c => c.Kind == ChangeKinds.Restore))
                {
                    deleted = false;
                }
                if (!deleted)
                {
                    applying.Add(layer.Id);
                }
                if (own.Any(c => c.Kind == ChangeKinds.Delete))
                {
                    deleted = true;
                }
            }
            // Each part's drafts merged bottom first: a field reads as the highest layer that changed it.
            foreach (var part in loaded.AllParts.ToList())
            {
                DraftRow? merged = null;
                foreach (var layer in layers.Where(l => applying.Contains(l.Id)))
                {
                    if (drafts.FirstOrDefault(d => d.ChangesetId == layer.Changeset && d.Locale == part.Locale) is not { } stored)
                    {
                        continue;
                    }
                    var draft = EntryLoader.WithCurrentKeys(loaded.Type, stored);
                    merged = merged is null ? draft : draft with
                    {
                        Data = Drafts.Overlay(merged.Data, draft.Data, draft.ChangedFields),
                        ChangedFields = [.. merged.ChangedFields.Union(draft.ChangedFields, StringComparer.Ordinal)],
                        ParentId = draft.ParentId ?? merged.ParentId,
                        Conflicts = [],
                        UpdatedAt = draft.UpdatedAt > merged.UpdatedAt ? draft.UpdatedAt : merged.UpdatedAt,
                    };
                }
                if (merged is not null)
                {
                    loaded = loaded.WithPart(part with { Draft = merged });
                }
            }
            // Structural changes as publishing the layers in order applies them: a delete in a lower layer holds unless a
            // higher layer restores the entry (publishing a higher layer's drafts of a deleted entry is refused). An unpublish
            // holds unless a higher layer restores the entry, and, per locale, unless the higher layers draft every part the
            // entry needs to be live there again (publishing a part's draft publishes it): the invariant part and the locale's
            // variant after a whole-entry unpublish, the variant after a variant's. A held unpublish that some locales escape
            // is kept as one unpublish per locale it still takes down.
            var structural = new List<ChangeRow>();
            var locales = Publishing.DocumentKeys(ctx.Schema, entry).Select(k => k.Locale).Distinct(StringComparer.Ordinal).ToList();
            for (var i = 0; i < layers.Count; i++)
            {
                var layer = layers[i];
                foreach (var change in changes.Where(c => layer.Changeset is { } changeset && c.ChangesetId == changeset && c.EntryId == id))
                {
                    if (change.Kind == ChangeKinds.Restore)
                    {
                        structural.RemoveAll(c => c.Kind is ChangeKinds.Delete or ChangeKinds.Unpublish);
                    }
                    if (change.Kind != ChangeKinds.Unpublish)
                    {
                        structural.Add(change);
                        continue;
                    }
                    var above = layers.Skip(i + 1).Select(l => l.Changeset).ToHashSet();
                    var drafted = drafts.Where(d => above.Contains(d.ChangesetId)).Select(d => d.Locale).ToHashSet(StringComparer.Ordinal);
                    var held = locales.Where(locale => change.Locale is { } variant
                        ? variant == locale && !drafted.Contains(variant)
                        : !drafted.Contains(PartRow.Invariant) || (loaded.Type.HasVariants && !drafted.Contains(locale))).ToList();
                    if (change.Locale is null && held.Count == locales.Count)
                    {
                        structural.Add(change);
                    }
                    else
                    {
                        structural.AddRange(held.Select(locale => change with { Locale = locale }));
                    }
                }
            }
            return new Prepared(loaded, top.Id, top.Priority, structural);
        }

        public async ValueTask EntryAsync(Guid id, CancellationToken ct)
        {
            if (!_done.TryAdd(id, false))
            {
                return;
            }
            try
            {
                if (_prepared.TryGetValue(id, out var prepared))
                {
                    await ProjectAsync(id, prepared, ct).ConfigureAwait(false);
                }
            }
            catch (ProblemException)
            {
                // An entry the running model can't project: it reads as its highest layer has it.
            }
            _done[id] = true;
        }

        private async ValueTask ProjectAsync(Guid id, Prepared prepared, CancellationToken ct)
        {
            var loaded = prepared.Loaded;
            var entry = loaded.Entry;
            var (documents, routes) = await DraftProjection.BuildAsync(ctx, loaded, prepared.TopLayer, prepared.Structural, ParentPathAsync, ct, MountPathAsync).ConfigureAwait(false);

            // What the layers alone give for the entry's routes, to see whether its path moved.
            var before = loaded.Type.IsPage && entry.SiteId == site.Id ? _routes[id].ToList() : [];
            foreach (var document in documents)
            {
                Documents.Add(new OverlayDocument(document.SiteId, id, document.Locale, document.Type, document.Visibility, document.Tombstone, document.DocumentJson,
                    document.PublishedAt, prepared.Priority));
                if (!loaded.Type.IsPage || document.SiteId != site.Id)
                {
                    continue;
                }
                var route = routes.FirstOrDefault(r => r.Locale == document.Locale && r.Kind == RouteRow.Canonical);
                string? anchorPath = null;
                if (route?.AnchorKey is { } key && key.StartsWith("mount:", StringComparison.Ordinal))
                {
                    anchorPath = await MountPathAsync(key, document.Locale, ct).ConfigureAwait(false);
                }
                Routes[(document.Locale, id)] = new OverlayRoute(site.Id, document.Locale, id, route?.Path, route?.AnchorKey, route?.AnchorEntryId, anchorPath);
                if (before.FirstOrDefault(r => r.Locale == document.Locale) is { } old && old.Path != route?.Path)
                {
                    _moved.Add((document.Locale, old.Path, route?.Path));
                }
            }
        }

        /// <summary>A parent's path in the stack: the overlay's when the parent is in it (merged first), else what the layers give.</summary>
        private async ValueTask<string?> ParentPathAsync(Guid parentId, string locale, CancellationToken ct)
        {
            if (overlap.Contains(parentId))
            {
                // A cycle (a parent being merged) falls back to what the layers give.
                if (!_done.TryGetValue(parentId, out var finished) || finished)
                {
                    await EntryAsync(parentId, ct).ConfigureAwait(false);
                    if (Routes.TryGetValue((locale, parentId), out var own))
                    {
                        return own.Path;
                    }
                }
            }
            if (!_routes.Contains(parentId))
            {
                _routes = _routes.SelectMany(g => g).Concat(await Queries.GetCanonicalRoutesAsync(stack, site.Id, [parentId], ct).ConfigureAwait(false)).ToLookup(r => r.EntryId);
            }
            return _routes[parentId].FirstOrDefault(r => r.Locale == locale)?.Path;
        }

        /// <summary>A mount's path in the stack: the highest layer that has the mount (moved there, or none), else the published one.</summary>
        private async ValueTask<string?> MountPathAsync(string key, string locale, CancellationToken ct)
        {
            if (_mounts.TryGetValue((key, locale), out var known))
            {
                return known;
            }
            string? path = null;
            for (var i = stack.Layers.Count - 1; i >= 0 && path is null; i--)
            {
                path = (await ctx.Content.GetLayerMountAsync(stack.Layers[i], site.Id, locale, key, ct).ConfigureAwait(false))?.Path;
            }
            if (path is null)
            {
                _anchors ??= await ctx.Content.GetAnchorsAsync(site.Id, ct).ConfigureAwait(false);
                path = _anchors.FirstOrDefault(a => a.Kind == RouteRow.Mount && a.AnchorKey == key && a.Locale == locale)?.Path;
            }
            // The highest layer with a mount of its own has none there: no page has a path below it in the stack.
            return _mounts[(key, locale)] = path == DraftProjection.NoPath ? null : path;
        }

        /// <summary>
        /// Pages below an overlay page whose path moved: their routes as the layers give them, rewritten under the new path
        /// (or without a path when the page has none in the stack). Pages already in the overlay keep their own.
        /// </summary>
        public async ValueTask RewriteBelowAsync(CancellationToken ct)
        {
            foreach (var (locale, from, to) in _moved)
            {
                if (from == "/")
                {
                    continue;
                }
                foreach (var below in await Queries.GetRoutesBelowAsync(stack, site.Id, locale, from, ct).ConfigureAwait(false))
                {
                    if (Routes.ContainsKey((locale, below.EntryId)))
                    {
                        continue;
                    }
                    Routes[(locale, below.EntryId)] = new OverlayRoute(site.Id, locale, below.EntryId, to is null ? null : FutureState.Rewrite(below.Path, from, to),
                        below.AnchorKey, below.AnchorEntryId, below.AnchorPath is { } anchor && to is not null && (anchor == from || anchor.StartsWith(from + "/", StringComparison.Ordinal))
                            ? FutureState.Rewrite(anchor, from, to) : below.AnchorPath);
                }
            }
        }
    }
}
