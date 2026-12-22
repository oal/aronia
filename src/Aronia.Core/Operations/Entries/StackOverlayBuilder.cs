using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Operations.Changesets;
using Aronia.Problems;
using Aronia.Query;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Operations.Entries;

/// <summary>
/// A preview stack's overlay (ADR 0013): where a stack's layers overlap, what publishing them in order would give. The
/// query store names the overlap (entries changed in more than one layer, pages drafted in one layer whose parent has a
/// route in another or that another derives a route for, mounted pages drafted in one layer whose mount another layer
/// moves); for each such entry this
/// merges its layers' drafts field by field, bottom layer first (a higher layer's change to a field wins, the others
/// keep the lower layers' changes, as publishing merges them), takes the structural changes as publishing them in order
/// would (a lower layer's delete holds unless a higher layer restores the entry; its unpublish holds in a locale unless a
/// higher layer restores the entry or the higher layers draft every part it needs to be live there), and projects the result
/// with <see cref="DraftProjection.BuildAsync"/>, the projection every layer uses, with each tree page's parent path
/// and each mount's path read from the stack. The pages below one whose path the merge changes, or gives it, follow the
/// stack's own tree, level by level: each has its parent's path in the stack and its own slug.
/// </summary>
/// <remarks>
/// The entries are loaded set-based (<see cref="IContentStore.GetEntryInputsAsync"/>: a fixed number of statements
/// whatever the overlap) on the Query API's connections, so its <c>statement_timeout</c> applies, and everything above them
/// in one statement; the pages below take at most three statements per level, however many they are. Above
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

        /// <summary>Canonical paths as the layers alone give them, of the pages looked at: the overlay's, those above them, and those below changed ones.</summary>
        private readonly Dictionary<(string Locale, Guid Entry), string> _naive = [];

        /// <summary>The parents, in the stack, of the pages looked at that the overlay doesn't merge.</summary>
        private readonly Dictionary<Guid, Guid?> _parents = [];

        /// <summary>The slugs, by locale, of the pages looked at that a layer drafts without an address of its own.</summary>
        private readonly Dictionary<(string Locale, Guid Entry), string> _slugs = [];

        /// <summary>The paths, in the stack, of the pages looked at that the overlay doesn't merge.</summary>
        private readonly Dictionary<(string Locale, Guid Entry), string?> _paths = [];

        private readonly Dictionary<(string Key, string Locale), string?> _mounts = [];
        private IReadOnlyList<RouteRow>? _anchors;

        private IQueryStore Queries => owner.Storage.Query;

        public List<OverlayDocument> Documents { get; } = [];

        /// <summary>Overlay routes by (locale, entry).</summary>
        public Dictionary<(string Locale, Guid Entry), OverlayRoute> Routes { get; } = [];

        /// <summary>Overlay pages whose path in the stack differs from what the layers alone give: (locale, old path, new path).</summary>
        private readonly List<(string Locale, string From, string? To)> _moved = [];

        /// <summary>The overlay pages that the pages below may have another path under than the layers alone give them.</summary>
        private readonly HashSet<Guid> _changed = [];

        /// <summary>Loads every overlay entry in one go, merges each in memory, then reads the pages above them and the routes of them all.</summary>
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
            var pages = _prepared.Values.Where(p => p.Loaded.Type.IsPage && p.Loaded.Entry.SiteId == site.Id).ToList();
            var above = await Queries.GetStackAncestorsAsync(stack, site.Id, [.. pages.Select(p => p.Loaded.CurrentParent).OfType<Guid>().Distinct()], ct).ConfigureAwait(false);
            await LookAtAsync(above, [.. pages.Select(p => p.Loaded.Entry.Id)], ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Reads what the paths of some pages in the stack are worked out from: the routes the layers alone give them (and
        /// <paramref name="more"/>), and the slugs of those a layer drafts without giving them one.
        /// </summary>
        private async ValueTask LookAtAsync(IReadOnlyCollection<StackPageRow> pages, IReadOnlyCollection<Guid> more, CancellationToken ct)
        {
            var added = pages.Where(p => !_prepared.ContainsKey(p.EntryId) && _parents.TryAdd(p.EntryId, p.ParentId)).ToList();
            foreach (var route in await Queries.GetCanonicalRoutesAsync(stack, site.Id, [.. added.Select(p => p.EntryId).Concat(more)], ct).ConfigureAwait(false))
            {
                _naive[(route.Locale, route.EntryId)] = route.Path;
            }
            // An undrafted page has a route wherever it has a document.
            var unrouted = added.Where(p => p.Drafted && site.Locales.Any(l => !_naive.ContainsKey((l, p.EntryId)))).Select(p => p.EntryId).ToList();
            foreach (var document in await Queries.GetDocumentsInLocalesAsync(stack, site.Id, unrouted, site.Locales, ct, Cut(ctx.Schema.Types.Where(t => t.IsTreePage), ["slug"]))
                .ConfigureAwait(false))
            {
                if (ctx.Schema.FindType(document.Type) is { IsTreePage: true } type && (string?)Fields(type, document)["slug"] is { } slug)
                {
                    _slugs[(document.Locale, document.EntryId)] = slug;
                }
            }
        }

        /// <summary>Only some fields of some types' documents.</summary>
        private static DocumentFieldCut Cut(IEnumerable<ContentTypeSchema> types, IReadOnlyCollection<string> fields) =>
            new(types.ToDictionary(t => t.Key, t => (IReadOnlyList<string>?)[.. fields.SelectMany(f => t.FindField(f)?.ReadKeys ?? [f]).Distinct(StringComparer.Ordinal)], StringComparer.Ordinal));

        private static JsonObject Fields(ContentTypeSchema type, DocumentHit document) =>
            JsonNode.Parse(document.DocumentJson)!["fields"] is JsonObject fields ? type.Upgrade(fields) : [];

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
            var (documents, routes) = await DraftProjection.BuildAsync(ctx, loaded, prepared.TopLayer, prepared.Structural, PathAsync, ct, MountPathAsync).ConfigureAwait(false);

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
                if (_naive.GetValueOrDefault((document.Locale, id)) is var old && old != route?.Path)
                {
                    // Every page is below the site's root page, whose path stays.
                    if (old != "/")
                    {
                        _changed.Add(id);
                    }
                    if (old is not null)
                    {
                        _moved.Add((document.Locale, old, route?.Path));
                    }
                }
            }
            // Also where the page is where its highest layer has it: a layer below may have derived routes from another place.
            if (loaded.Type.IsTreePage && loaded.CurrentParent is not null && (loaded.Moved || loaded.AllParts.Any(p => p.Draft?.ChangedFields.Contains("slug") == true)))
            {
                _changed.Add(id);
            }
        }

        /// <summary>
        /// A page's path in the stack: the overlay's when it merges the page (merged first), else its parent's path in the stack
        /// and its slug. A page in a cycle of the layers' moves has the path its layers give it.
        /// </summary>
        private async ValueTask<string?> PathAsync(Guid id, string locale, CancellationToken ct)
        {
            if (_prepared.ContainsKey(id))
            {
                await EntryAsync(id, ct).ConfigureAwait(false);
            }
            if (Routes.TryGetValue((locale, id), out var own))
            {
                return own.Path;
            }
            var naive = _naive.GetValueOrDefault((locale, id));
            if (_paths.TryGetValue((locale, id), out var known))
            {
                return known;
            }
            _paths[(locale, id)] = naive;
            if (_parents.GetValueOrDefault(id) is not { } parent || (naive is null && !_slugs.ContainsKey((locale, id))))
            {
                return naive;
            }
            var above = await PathAsync(parent, locale, ct).ConfigureAwait(false);
            return _paths[(locale, id)] = above is null ? null : RoutePaths.TreePath(site, locale, above, naive is null ? _slugs[(locale, id)] : naive[(naive.LastIndexOf('/') + 1)..]);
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
        /// The pages below the overlay pages whose path changed, level by level, at their paths in the stack; those below one that
        /// is where the layers have it are too. Pages the overlay merges keep their own.
        /// </summary>
        public async ValueTask RewriteBelowAsync(CancellationToken ct)
        {
            await RewriteAnchoredAsync(ct).ConfigureAwait(false);
            IReadOnlyCollection<Guid> parents = _changed;
            var seen = new HashSet<Guid>(parents);
            while (parents.Count > 0)
            {
                var children = (await Queries.GetStackChildrenAsync(stack, site.Id, parents, ct).ConfigureAwait(false))
                    .Where(c => !_prepared.ContainsKey(c.EntryId) && seen.Add(c.EntryId)).ToList();
                if (children.Count == 0)
                {
                    return;
                }
                await LookAtAsync(children, [], ct).ConfigureAwait(false);
                var moved = new HashSet<Guid>();
                foreach (var child in children)
                {
                    foreach (var locale in site.Locales)
                    {
                        if (await PathAsync(child.EntryId, locale, ct).ConfigureAwait(false) is var path && path != _naive.GetValueOrDefault((locale, child.EntryId)))
                        {
                            Routes[(locale, child.EntryId)] = new OverlayRoute(site.Id, locale, child.EntryId, path, null, null, null);
                            moved.Add(child.EntryId);
                        }
                    }
                }
                parents = moved;
            }
        }

        /// <summary>Pages that hang off an anchor below an overlay page whose path moved: their routes as the layers give them, rewritten under the new path.</summary>
        private async ValueTask RewriteAnchoredAsync(CancellationToken ct)
        {
            foreach (var (locale, from, to) in _moved.Where(m => m.From != "/"))
            {
                foreach (var below in await Queries.GetRoutesBelowAsync(stack, site.Id, locale, from, ct).ConfigureAwait(false))
                {
                    if (below.AnchorKey is null || Routes.ContainsKey((locale, below.EntryId)))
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
