using Aronia.Content;

namespace Aronia.Query;

/// <summary>
/// What one layer of a preview stack does to one tree page's place (<see cref="StackPlacements"/>), from its rows:
/// whether it has a document (not a tombstone) in the layer, in any locale, and the parent that document names; whether
/// it takes the page down (an invariant unpublish or a delete); its recorded move (parent and sort key, the key null
/// when the move named no neighbour); and its create (parent, and the sort key or order key it recorded).
/// </summary>
public sealed record StackLayerPage(Guid Entry, int Layer)
{
    public bool HasDocument { get; init; }

    public Guid? DocumentParent { get; init; }

    /// <summary>The draft sort key of the page's invariant draft in the layer (else the shared draft's): its place while unplaced.</summary>
    public string? DocumentKey { get; init; }

    public bool Removed { get; init; }

    public bool Moved { get; init; }

    public Guid? MoveParent { get; init; }

    public string? MoveKey { get; init; }

    public bool Created { get; init; }

    public Guid? CreateParent { get; init; }

    public string? CreateKey { get; init; }

    public string? CreateOrder { get; init; }
}

/// <summary>
/// Where publishing a preview stack's layers in order would place the tree pages they touch (docs/spec/06-api.md#trees):
/// each layer is one publish, from the bottom up. A layer's pages are placed as publishing places them
/// (<see cref="PlacementRequest.For"/> and <see cref="SiblingPlacer"/>, as <c>Publisher</c> does): the pages that keep
/// their key, then those at recorded keys (a move's, a create's, or an unplaced page's draft key; moved on past a sibling
/// that holds the key by then), then those that go
/// after their siblings, each group in its publish order; among the published siblings the stack doesn't touch, and the
/// pages the layers below placed.
/// </summary>
public static class StackPlacements
{
    /// <summary>The sibling look-ups <see cref="Place"/> asks (of the published pages the stack doesn't touch).</summary>
    public static IReadOnlyCollection<SiblingProbe> Probes(string siteId, IEnumerable<StackLayerPage> pages)
    {
        var probes = new HashSet<SiblingProbe>();
        foreach (var page in pages)
        {
            if (page.Moved)
            {
                probes.Add(new SiblingProbe(siteId, page.MoveParent, null));
                if (page.MoveKey is { Length: > 0 } key)
                {
                    probes.Add(new SiblingProbe(siteId, page.MoveParent, key));
                }
            }
            if (page.Created)
            {
                probes.Add(new SiblingProbe(siteId, page.CreateParent, null));
                if (page.CreateKey is { Length: > 0 } key)
                {
                    probes.Add(new SiblingProbe(siteId, page.CreateParent, key));
                }
            }
            if (page.HasDocument)
            {
                probes.Add(new SiblingProbe(siteId, page.DocumentParent, null));
                if (page.DocumentKey is { Length: > 0 } key)
                {
                    probes.Add(new SiblingProbe(siteId, page.DocumentParent, key));
                }
            }
        }
        return probes;
    }

    /// <summary>
    /// The look-ups a page taken down by one layer and put back by a later one needs (its published place, which publishing
    /// the first layer writes into its drafts as its draft key): asked once the touched pages' placements are read.
    /// </summary>
    public static IReadOnlyCollection<SiblingProbe> LeftProbes(string siteId, IReadOnlyDictionary<Guid, (Guid? Parent, string Key)> published,
        IReadOnlyCollection<StackLayerPage> pages)
    {
        var probes = new HashSet<SiblingProbe>();
        foreach (var entry in pages.GroupBy(p => p.Entry))
        {
            if (!published.TryGetValue(entry.Key, out var place))
            {
                continue;
            }
            var ordered = entry.OrderBy(p => p.Layer).ToList();
            var removedAt = ordered.FindIndex(p => p.Removed);
            if (removedAt >= 0 && ordered.Skip(removedAt + 1).Any(p => p.HasDocument && !p.Moved))
            {
                probes.Add(new SiblingProbe(siteId, place.Parent, null));
                probes.Add(new SiblingProbe(siteId, place.Parent, place.Key));
            }
        }
        return probes;
    }

    /// <summary>
    /// The places of the touched pages once every layer published: <paramref name="published"/> holds the touched pages'
    /// published placements, <paramref name="others"/> answers about the published pages the stack doesn't touch. A page
    /// no layer leaves placed isn't in the result.
    /// </summary>
    public static Dictionary<Guid, (Guid? Parent, string Key)> Place(string siteId, IReadOnlyDictionary<Guid, (Guid? Parent, string Key)> published,
        IReadOnlyCollection<StackLayerPage> pages, ISiblingKeys others)
    {
        var state = new Dictionary<Guid, (Guid? Parent, string Key)>(published);
        // The place a layer took a page down from: publishing that layer writes it into the page's drafts (every layer's),
        // so a layer above that puts the page back takes it as its draft key.
        var left = new Dictionary<Guid, (Guid? Parent, string Key)>();
        foreach (var layer in pages.GroupBy(p => p.Layer).OrderBy(g => g.Key))
        {
            var inLayer = layer.ToDictionary(p => p.Entry);
            var placer = new SiblingPlacer(others);
            foreach (var (entry, place) in state)
            {
                if (!inLayer.ContainsKey(entry))
                {
                    placer.Keep(siteId, place.Parent, place.Key);
                }
            }
            var requests = new List<(Guid Entry, Guid? Parent, PlacementRequest Request, string Order)>();
            foreach (var page in inLayer.Values)
            {
                (Guid? Parent, string Key)? stored = state.TryGetValue(page.Entry, out var place) ? place : null;
                if (page.Removed || (stored is null && !page.HasDocument))
                {
                    // Taken down, or not live: publishing the layer leaves it unplaced, its drafts at the place it had
                    // (published, or given by a layer below: the look-ups for a key placed here are asked once it is
                    // known, SiblingKeyProbes.Misses).
                    if (stored is { } gone)
                    {
                        left[page.Entry] = gone;
                    }
                    else
                    {
                        left.Remove(page.Entry);
                    }
                    state.Remove(page.Entry);
                    continue;
                }
                (Guid? Parent, string? Key) drafted = left.TryGetValue(page.Entry, out var gave) ? gave : (page.DocumentParent, page.DocumentKey);
                var parent = page.Moved ? page.MoveParent : stored is { } s ? s.Parent : page.HasDocument ? drafted.Parent : page.CreateParent;
                (Guid? Parent, string Key)? desired = page.Moved ? (page.MoveParent, page.MoveKey ?? "") : stored;
                // A page the layer created goes where its create put it; another page without a placement where its drafts
                // put it (its draft key), as the entry loader's Created says.
                (Guid? Parent, string? Key, string? Order)? created = page.Created && !page.Moved ? (page.CreateParent, page.CreateKey, page.CreateOrder)
                    : !page.Moved && stored is null && page.HasDocument && drafted.Key is { Length: > 0 } draftKey ? (drafted.Parent, draftKey, null)
                    : null;
                var request = PlacementRequest.For(page.Entry, parent, desired, stored, created);
                requests.Add((page.Entry, parent, request, PlacementRequest.AppendKey(page.Entry, created is { } c && c.Parent == parent ? c.Order : null)));
            }
            foreach (var kind in new[] { PlacementKind.Keep, PlacementKind.Recorded, PlacementKind.Append })
            {
                foreach (var (entry, parent, request, _) in requests.Where(r => r.Request.Kind == kind).OrderBy(r => r.Order, StringComparer.Ordinal))
                {
                    state[entry] = (parent, placer.Resolve(siteId, parent, request));
                }
            }
        }
        return state;
    }
}
