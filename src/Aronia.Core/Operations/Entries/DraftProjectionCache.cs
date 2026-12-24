using Aronia.Content;
using Aronia.Storage;

namespace Aronia.Operations.Entries;

/// <summary>
/// What projects a batch of entries again reads once for all of them: the entries, their published and draft routes, the pages
/// drafted under them and the layers' mounts. Writes through it drop or update what they changed, so what is projected after
/// them reads what the transaction wrote. A publish's reprojection and <c>entries.setVisibility</c> project many entries in one
/// transaction; reads for each one made the work grow with their number.
/// </summary>
internal sealed class DraftProjectionCache
{
    private readonly OperationContext _ctx;
    private readonly Dictionary<Guid, EntryRow> _entries = [];
    private readonly HashSet<Guid> _entryKnown = [];
    private readonly Dictionary<Guid, IReadOnlyList<RouteRow>> _publishedRoutes = [];
    private readonly HashSet<Guid> _publishedRoutesKnown = [];
    private readonly Dictionary<Guid, Dictionary<Guid, List<DraftRouteRow>>> _draftRoutes = [];
    private readonly Dictionary<Guid, HashSet<Guid>> _draftRouteKnown = [];
    private readonly Dictionary<Guid, Dictionary<Guid, List<DraftRouteRow>>> _derived = [];
    private readonly Dictionary<Guid, HashSet<Guid>> _derivedKnown = [];
    private readonly Dictionary<(Guid Layer, Guid Parent), HashSet<Guid>> _children = [];
    private readonly HashSet<(Guid Layer, Guid Parent)> _childrenKnown = [];
    private readonly Dictionary<(Guid Layer, Guid Child), HashSet<Guid>> _childParents = [];
    private readonly Dictionary<string, IReadOnlyList<RouteRow>> _anchors = [];
    private readonly Dictionary<(string Type, string? Site, string Key), Guid?> _singletons = [];
    private readonly Dictionary<(Guid Layer, string Site, string Locale, string Key), DraftRouteRow> _mounts = [];
    private readonly HashSet<string> _mountKeys = [];
    private readonly Dictionary<(Guid? Layer, Guid Entry), LoadedEntry> _loaded = [];

    public DraftProjectionCache(OperationContext ctx) => _ctx = ctx;

    /// <summary>The layers whose draft-routes lock the batch already holds (its projections take none of their own).</summary>
    public HashSet<Guid> LockedLayers { get; } = [];

    /// <summary>Reads the routes, derived routes, drafted children and mounts for <paramref name="ids"/> and their parents in one statement each.</summary>
    public async ValueTask InitializeAsync(IReadOnlyCollection<Guid> ids, IReadOnlyDictionary<Guid, EntryInputs> inputs,
        IReadOnlyCollection<Guid> parentIds, IReadOnlyCollection<Guid> layers, CancellationToken ct)
    {
        foreach (var input in inputs.Values)
        {
            _entries[input.Entry.Id] = input.Entry;
            _entryKnown.Add(input.Entry.Id);
        }
        var missingEntries = parentIds.Where(id => !_entryKnown.Contains(id)).Distinct().ToList();
        if (missingEntries.Count > 0)
        {
            var parents = await _ctx.Content.GetEntryInputsAsync(missingEntries, ct).ConfigureAwait(false);
            foreach (var input in parents.Values)
            {
                _entries[input.Entry.Id] = input.Entry;
            }
            _entryKnown.UnionWith(missingEntries);
        }
        var known = ids.Concat(parentIds).Distinct().ToList();
        if (known.Count == 0)
        {
            return;
        }
        var published = await _ctx.Content.GetEntryRoutesAsync(known, ct).ConfigureAwait(false);
        foreach (var id in known)
        {
            _publishedRoutes[id] = [.. published[id]];
            _publishedRoutesKnown.Add(id);
        }
        var draftRoutes = await _ctx.Content.GetEntryDraftRoutesAsync(null, known, ct).ConfigureAwait(false);
        foreach (var layer in layers)
        {
            _draftRouteKnown[layer] = [.. known];
            _draftRoutes[layer] = [];
        }
        foreach (var row in draftRoutes)
        {
            if (_draftRoutes.TryGetValue(row.LayerId, out var byEntry))
            {
                List<DraftRouteRow> list = byEntry.TryGetValue(row.EntryId, out var existing) ? existing : byEntry[row.EntryId] = [];
                list.Add(row);
            }
        }
        if (layers.Count > 0)
        {
            var derived = await _ctx.Content.GetDerivedDraftRoutesAsync(layers.ToList(), known, ct).ConfigureAwait(false);
            foreach (var layer in layers)
            {
                _derivedKnown[layer] = [.. known];
                _derived[layer] = [];
            }
            foreach (var row in derived)
            {
                if (_derived.TryGetValue(row.LayerId, out var byDerived) && row.DerivedFrom is { } from)
                {
                    List<DraftRouteRow> list = byDerived.TryGetValue(from, out var existing) ? existing : byDerived[from] = [];
                    list.Add(row);
                }
            }
            var children = await _ctx.Content.GetDraftedChildrenAsync(layers.ToList(), known, ct).ConfigureAwait(false);
            foreach (var layer in layers)
            {
                foreach (var parent in known)
                {
                    _childrenKnown.Add((layer, parent));
                    _children[(layer, parent)] = [];
                }
            }
            foreach (var (layer, entry, parent) in children)
            {
                AddChild(layer, parent, entry);
            }
        }
        var keys = _ctx.Schema.Types.Where(t => t.Route?.Mount is not null).Select(t => t.Route!.AnchorKey!).ToHashSet(StringComparer.Ordinal);
        if (keys.Count > 0)
        {
            var mounts = await _ctx.Content.GetLayerMountsAsync([.. keys], ct).ConfigureAwait(false);
            foreach (var mount in mounts)
            {
                _mounts[(mount.LayerId, mount.SiteId, mount.Locale, mount.AnchorKey!)] = mount;
            }
            _mountKeys.UnionWith(keys);
        }
    }

    public async ValueTask<EntryRow?> GetEntryAsync(Guid id, CancellationToken ct)
    {
        if (_entries.TryGetValue(id, out var row))
        {
            return row;
        }
        if (_entryKnown.Contains(id))
        {
            return null;
        }
        var entry = await _ctx.Content.GetEntryAsync(id, ct).ConfigureAwait(false);
        _entryKnown.Add(id);
        if (entry is not null)
        {
            _entries[id] = entry;
        }
        return entry;
    }

    public async ValueTask<IReadOnlyList<RouteRow>> GetPublishedRoutesAsync(Guid id, CancellationToken ct)
    {
        if (!_publishedRoutesKnown.Contains(id))
        {
            await LoadPublishedRoutesAsync([id], ct).ConfigureAwait(false);
        }
        return _publishedRoutes.GetValueOrDefault(id) ?? [];
    }

    public async ValueTask<RouteRow?> GetCanonicalPublishedAsync(string siteId, string locale, Guid id, CancellationToken ct)
    {
        var routes = await GetPublishedRoutesAsync(id, ct).ConfigureAwait(false);
        return routes.FirstOrDefault(r => r.Kind == RouteRow.Canonical && r.SiteId == siteId && r.Locale == locale);
    }

    private async ValueTask LoadPublishedRoutesAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        var missing = ids.Where(id => !_publishedRoutesKnown.Contains(id)).Distinct().ToList();
        if (missing.Count == 0)
        {
            return;
        }
        var routes = await _ctx.Content.GetEntryRoutesAsync(missing, ct).ConfigureAwait(false);
        foreach (var id in missing)
        {
            _publishedRoutes[id] = [.. routes[id]];
            _publishedRoutesKnown.Add(id);
        }
    }

    public async ValueTask<string?> GetDraftRouteAsync(Guid layerId, string siteId, string locale, Guid entryId, CancellationToken ct)
    {
        await EnsureDraftRoutesAsync(layerId, [entryId], ct).ConfigureAwait(false);
        if (!_draftRoutes.TryGetValue(layerId, out var byEntry) || !byEntry.TryGetValue(entryId, out var routes))
        {
            return null;
        }
        return routes
            .Where(r => r.SiteId == siteId && r.Locale == locale && r.Kind == RouteRow.Canonical && r.EntryId == entryId)
            .OrderBy(r => r.DerivedFrom is not null)
            .Select(r => r.Path)
            .FirstOrDefault();
    }

    public async ValueTask<IReadOnlyList<DraftRouteRow>> GetEntryDraftRoutesAsync(Guid layerId, IReadOnlyCollection<Guid> entryIds, CancellationToken ct)
    {
        if (entryIds.Count == 0)
        {
            return [];
        }
        await EnsureDraftRoutesAsync(layerId, entryIds, ct).ConfigureAwait(false);
        var byEntry = _draftRoutes.GetValueOrDefault(layerId);
        if (byEntry is null)
        {
            return [];
        }
        var seen = new HashSet<Guid>();
        var rows = new List<DraftRouteRow>();
        foreach (var id in entryIds)
        {
            if (seen.Add(id) && byEntry.TryGetValue(id, out var list))
            {
                rows.AddRange(list);
            }
        }
        rows.Sort((a, b) => (a.LayerId, a.EntryId, a.SiteId, a.Locale).CompareTo((b.LayerId, b.EntryId, b.SiteId, b.Locale)));
        return rows;
    }

    private async ValueTask EnsureDraftRoutesAsync(Guid layerId, IEnumerable<Guid> entryIds, CancellationToken ct)
    {
        var known = _draftRouteKnown.TryGetValue(layerId, out var set) ? set : _draftRouteKnown[layerId] = [];
        var missing = entryIds.Where(id => !known.Contains(id)).Distinct().ToList();
        if (missing.Count == 0)
        {
            return;
        }
        var rows = await _ctx.Content.GetEntryDraftRoutesAsync(layerId, missing, ct).ConfigureAwait(false);
        var byEntry = _draftRoutes.TryGetValue(layerId, out var map) ? map : _draftRoutes[layerId] = [];
        foreach (var id in missing)
        {
            known.Add(id);
            byEntry[id] = [];
        }
        foreach (var row in rows)
        {
            List<DraftRouteRow> list = byEntry.TryGetValue(row.EntryId, out var existing) ? existing : byEntry[row.EntryId] = [];
            list.Add(row);
        }
    }

    public async ValueTask<IReadOnlyList<DraftRouteRow>> GetDerivedDraftRoutesAsync(IReadOnlyCollection<Guid> layerIds, IReadOnlyCollection<Guid> derivedFrom,
        CancellationToken ct)
    {
        if (layerIds.Count == 0 || derivedFrom.Count == 0)
        {
            return [];
        }
        var missingLayers = layerIds.Where(layer => derivedFrom.Any(from => !_derivedKnown.TryGetValue(layer, out var known) || !known.Contains(from))).Distinct().ToList();
        if (missingLayers.Count > 0)
        {
            var missingFrom = derivedFrom.Where(from => missingLayers.Any(layer => !_derivedKnown.TryGetValue(layer, out var known) || !known.Contains(from))).Distinct().ToList();
            var rows = await _ctx.Content.GetDerivedDraftRoutesAsync(missingLayers, missingFrom, ct).ConfigureAwait(false);
            foreach (var layer in missingLayers)
            {
                var known = _derivedKnown.TryGetValue(layer, out var set) ? set : _derivedKnown[layer] = [];
                var map = _derived.TryGetValue(layer, out var byDerived) ? byDerived : _derived[layer] = [];
                foreach (var from in missingFrom)
                {
                    if (known.Add(from))
                    {
                        map[from] = [];
                    }
                }
            }
            foreach (var row in rows)
            {
                if (row.DerivedFrom is { } from && _derivedKnown.TryGetValue(row.LayerId, out var known) && known.Contains(from))
                {
                    var map = _derived[row.LayerId];
                    List<DraftRouteRow> list = map.TryGetValue(from, out var existing) ? existing : map[from] = [];
                    if (!list.Contains(row))
                    {
                        list.Add(row);
                    }
                }
            }
        }
        var layers = layerIds.ToHashSet();
        var froms = derivedFrom.ToHashSet();
        var result = new List<DraftRouteRow>();
        foreach (var layer in layers)
        {
            if (!_derived.TryGetValue(layer, out var map))
            {
                continue;
            }
            foreach (var from in froms)
            {
                if (map.TryGetValue(from, out var rows))
                {
                    result.AddRange(rows);
                }
            }
        }
        result.Sort((a, b) => (a.LayerId, a.EntryId, a.SiteId, a.Locale).CompareTo((b.LayerId, b.EntryId, b.SiteId, b.Locale)));
        return result;
    }

    public async ValueTask<IReadOnlyList<(Guid Layer, Guid Entry, Guid Parent)>> GetDraftedChildrenAsync(IReadOnlyCollection<Guid> layerIds,
        IReadOnlyCollection<Guid> parentIds, CancellationToken ct)
    {
        if (layerIds.Count == 0 || parentIds.Count == 0)
        {
            return [];
        }
        foreach (var layer in layerIds.Distinct())
        {
            var missing = parentIds.Where(parent => !_childrenKnown.Contains((layer, parent))).Distinct().ToList();
            if (missing.Count == 0)
            {
                continue;
            }
            var rows = await _ctx.Content.GetDraftedChildrenAsync([layer], missing, ct).ConfigureAwait(false);
            foreach (var parent in missing)
            {
                _childrenKnown.Add((layer, parent));
                _children[(layer, parent)] = [];
            }
            foreach (var (rowLayer, entry, parent) in rows)
            {
                AddChild(rowLayer, parent, entry);
            }
        }
        var result = new List<(Guid Layer, Guid Entry, Guid Parent)>();
        foreach (var layer in layerIds.Distinct())
        {
            foreach (var parent in parentIds.Distinct())
            {
                if (_children.TryGetValue((layer, parent), out var children))
                {
                    result.AddRange(children.Select(entry => (layer, entry, parent)));
                }
            }
        }
        result.Sort((a, b) => (a.Layer, a.Entry, a.Parent).CompareTo((b.Layer, b.Entry, b.Parent)));
        return result;
    }

    public async ValueTask<IReadOnlyList<RouteRow>> GetAnchorsAsync(string siteId, CancellationToken ct)
    {
        if (_anchors.TryGetValue(siteId, out var anchors))
        {
            return anchors;
        }
        anchors = await _ctx.Content.GetAnchorsAsync(siteId, ct).ConfigureAwait(false);
        _anchors[siteId] = anchors;
        return anchors;
    }

    public async ValueTask<Guid?> FindSingletonAsync(string type, string? siteId, string key, CancellationToken ct)
    {
        var cacheKey = (type, siteId, key);
        if (_singletons.TryGetValue(cacheKey, out var id))
        {
            return id;
        }
        id = await _ctx.Content.FindSingletonAsync(type, siteId, key, ct).ConfigureAwait(false);
        _singletons[cacheKey] = id;
        return id;
    }

    public async ValueTask<DraftRouteRow?> GetLayerMountAsync(Guid layerId, string siteId, string locale, string key, CancellationToken ct)
    {
        if (!_mountKeys.Contains(key))
        {
            var mounts = await _ctx.Content.GetLayerMountsAsync([key], ct).ConfigureAwait(false);
            foreach (var mount in mounts)
            {
                _mounts[(mount.LayerId, mount.SiteId, mount.Locale, mount.AnchorKey!)] = mount;
            }
            _mountKeys.Add(key);
        }
        return _mounts.GetValueOrDefault((layerId, siteId, locale, key));
    }

    public async ValueTask<LoadedEntry> LoadEntryAsync(Guid id, Guid? layer, CancellationToken ct)
    {
        if (_loaded.TryGetValue((layer, id), out var loaded))
        {
            return loaded;
        }
        loaded = await EntryLoader.LoadAsync(_ctx, new EntryRef(id), lockEntry: false, ct, layer: layer).ConfigureAwait(false);
        _loaded[(layer, id)] = loaded;
        return loaded;
    }

    /// <summary>The storage wrote the entry's projected documents and routes (or would have, were its drafts still the newest).</summary>
    public void ReplacedDraftDocuments(Guid layerId, LoadedEntry loaded, IReadOnlyList<DraftDocumentRow> documents)
    {
        var entry = loaded.Entry.Id;
        InvalidateDraftRoutes(layerId, entry);
        ForgetDerivedEntry(layerId, entry);
        UpdateChildren(layerId, entry, loaded.Type.IsTreePage, loaded.CurrentParent, documents.Any(d => !d.Tombstone));
    }

    public void DeletedDraftDocuments(Guid entryId, IReadOnlyCollection<Guid> keep)
    {
        // The SQL removes only the entry's own draft routes; its derived routes stay, and DeriveForAsync reads them after the cache is gone.
        foreach (var layer in _draftRouteKnown.Keys)
        {
            if (!keep.Contains(layer))
            {
                InvalidateDraftRoutes(layer, entryId);
                UpdateChildren(layer, entryId, isTreePage: false, parent: null, hasDocuments: false);
            }
        }
    }

    public void SavedDerivedDraftRoutes(IReadOnlyCollection<DraftRouteRow> removed, IReadOnlyCollection<DraftRouteRow> written)
    {
        foreach (var group in removed.Concat(written).GroupBy(r => (r.LayerId, r.SiteId, r.Locale), r => r.EntryId))
        {
            var (layer, site, locale) = group.Key;
            var entries = group.ToHashSet();
            if (_derived.TryGetValue(layer, out var byDerived))
            {
                foreach (var (from, rows) in byDerived.ToList())
                {
                    var before = rows.Count;
                    rows.RemoveAll(r => r.SiteId == site && r.Locale == locale && entries.Contains(r.EntryId));
                    if (rows.Count != before && _derivedKnown.TryGetValue(layer, out var known))
                    {
                        known.Remove(from);
                    }
                }
            }
            if (_draftRouteKnown.TryGetValue(layer, out var routeKnown) && _draftRoutes.TryGetValue(layer, out var byEntry))
            {
                foreach (var entry in entries)
                {
                    if (routeKnown.Contains(entry) && byEntry.TryGetValue(entry, out var rows))
                    {
                        rows.RemoveAll(r => r.SiteId == site && r.Locale == locale && r.DerivedFrom is not null);
                    }
                }
            }
        }
        foreach (var row in written)
        {
            if (row.DerivedFrom is not { } from)
            {
                continue;
            }
            if (_derivedKnown.TryGetValue(row.LayerId, out var known) && known.Contains(from))
            {
                var map = _derived.TryGetValue(row.LayerId, out var byDerived) ? byDerived : _derived[row.LayerId] = [];
                List<DraftRouteRow> list = map.TryGetValue(from, out var existing) ? existing : map[from] = [];
                list.Add(row);
            }
            if (_draftRouteKnown.TryGetValue(row.LayerId, out var routeKnown) && routeKnown.Contains(row.EntryId))
            {
                var byEntry = _draftRoutes.TryGetValue(row.LayerId, out var m) ? m : _draftRoutes[row.LayerId] = [];
                List<DraftRouteRow> list = byEntry.TryGetValue(row.EntryId, out var existing) ? existing : byEntry[row.EntryId] = [];
                list.Add(row);
            }
        }
    }

    public void SetLayerMount(Guid layerId, string siteId, string locale, string key, Guid? pageId, string? path, DateTimeOffset now)
    {
        if (pageId is { } page && path is not null)
        {
            _mounts[(layerId, siteId, locale, key)] = new DraftRouteRow(layerId, siteId, locale, path, page, RouteRow.Mount, now) { AnchorKey = key };
        }
        else
        {
            _mounts.Remove((layerId, siteId, locale, key));
        }
    }

    private void InvalidateDraftRoutes(Guid layerId, Guid entryId)
    {
        if (_draftRouteKnown.TryGetValue(layerId, out var known))
        {
            known.Remove(entryId);
        }
        if (_draftRoutes.TryGetValue(layerId, out var byEntry))
        {
            byEntry.Remove(entryId);
        }
    }

    private void ForgetDerivedEntry(Guid layerId, Guid entryId)
    {
        if (!_derived.TryGetValue(layerId, out var byDerived))
        {
            return;
        }
        foreach (var (from, rows) in byDerived)
        {
            if (rows.RemoveAll(r => r.EntryId == entryId) > 0 && _derivedKnown.TryGetValue(layerId, out var known))
            {
                known.Remove(from);
            }
        }
    }

    private void AddChild(Guid layer, Guid parent, Guid entry)
    {
        var children = _children.TryGetValue((layer, parent), out var set) ? set : _children[(layer, parent)] = [];
        children.Add(entry);
        var parents = _childParents.TryGetValue((layer, entry), out var parentsSet) ? parentsSet : _childParents[(layer, entry)] = [];
        parents.Add(parent);
    }

    private void UpdateChildren(Guid layer, Guid entry, bool isTreePage, Guid? parent, bool hasDocuments)
    {
        if (_childParents.Remove((layer, entry), out var oldParents))
        {
            foreach (var old in oldParents)
            {
                _children.GetValueOrDefault((layer, old))?.Remove(entry);
            }
        }
        if (isTreePage && hasDocuments && parent is { } newParent)
        {
            if (_children.TryGetValue((layer, newParent), out var children))
            {
                children.Add(entry);
                if (!_childParents.TryGetValue((layer, entry), out var set))
                {
                    _childParents[(layer, entry)] = set = [];
                }
                set.Add(newParent);
            }
        }
    }
}
