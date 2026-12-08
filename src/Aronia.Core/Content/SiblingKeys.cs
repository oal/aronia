namespace Aronia.Content;

/// <summary>
/// A look-up of a site's tree, under one parent, at the siblings a placement doesn't place itself
/// (<see cref="SiblingPlacer"/>): the published pages outside a publish, read beforehand.
/// </summary>
public interface ISiblingKeys
{
    /// <summary>The greatest sort key under the parent (null without children).</summary>
    string? Last(string siteId, Guid? parentId);

    /// <summary>The least sort key at or after <paramref name="key"/> under the parent, and the least one after that.</summary>
    (string? AtOrAfter, string? Next) From(string siteId, Guid? parentId, string key);
}

/// <summary>A look-up a placement needs: <see cref="ISiblingKeys.Last"/> when <paramref name="Key"/> is null, else <see cref="ISiblingKeys.From"/>.</summary>
public readonly record struct SiblingProbe(string SiteId, Guid? ParentId, string? Key);

/// <summary>The answers to <see cref="SiblingProbe"/>s read beforehand; a look-up nobody asked for is a bug, not a miss.</summary>
public sealed class SiblingKeyProbes : ISiblingKeys
{
    private readonly Dictionary<(string, Guid?), string?> _last = [];
    private readonly Dictionary<(string, Guid?, string), (string?, string?)> _from = [];

    public static SiblingKeyProbes Empty { get; } = new();

    /// <summary>
    /// With <see cref="RecordMisses"/>, a look-up nobody asked for answers as if there were no siblings and is kept here,
    /// for a caller that computes keys as it goes (a preview stack) to read them and place again.
    /// </summary>
    public HashSet<SiblingProbe> Misses { get; } = [];

    public bool RecordMisses { get; init; }

    public void SetLast(string siteId, Guid? parentId, string? last) => _last[(siteId, parentId)] = last;

    public void SetFrom(string siteId, Guid? parentId, string key, string? atOrAfter, string? next) => _from[(siteId, parentId, key)] = (atOrAfter, next);

    public string? Last(string siteId, Guid? parentId) =>
        _last.TryGetValue((siteId, parentId), out var last) ? last
            : Miss(new SiblingProbe(siteId, parentId, null)) ? null
            : throw new InvalidOperationException($"No sibling probe read the last key under {parentId?.ToString() ?? "the root"}.");

    public (string? AtOrAfter, string? Next) From(string siteId, Guid? parentId, string key) =>
        _from.TryGetValue((siteId, parentId, key), out var from) ? from
            : Miss(new SiblingProbe(siteId, parentId, key)) ? (null, null)
            : throw new InvalidOperationException($"No sibling probe read the keys from '{key}' under {parentId?.ToString() ?? "the root"}.");

    private bool Miss(SiblingProbe probe) => RecordMisses && Misses.Add(probe) | true;
}

/// <summary>Siblings held in memory (every child of the parents asked about).</summary>
public sealed class SiblingKeyList(IEnumerable<(string SiteId, Guid? ParentId, string Key)> siblings) : ISiblingKeys
{
    private readonly Dictionary<(string, Guid?), List<string>> _keys = siblings
        .GroupBy(s => (s.SiteId, s.ParentId))
        .ToDictionary(g => g.Key, g => g.Select(s => s.Key).Order(StringComparer.Ordinal).ToList());

    public string? Last(string siteId, Guid? parentId) => _keys.TryGetValue((siteId, parentId), out var keys) && keys.Count > 0 ? keys[^1] : null;

    public (string? AtOrAfter, string? Next) From(string siteId, Guid? parentId, string key)
    {
        if (!_keys.TryGetValue((siteId, parentId), out var keys))
        {
            return (null, null);
        }
        var index = keys.BinarySearch(key, StringComparer.Ordinal);
        if (index < 0)
        {
            index = ~index;
        }
        else
        {
            // The first of equal keys.
            while (index > 0 && keys[index - 1] == key)
            {
                index--;
            }
        }
        return (index < keys.Count ? keys[index] : null, index + 1 < keys.Count ? keys[index + 1] : null);
    }
}

/// <summary>
/// How one publish places a tree page among its siblings (docs/spec/03-content-model.md#entries): it keeps its key, it
/// goes at a key a changeset recorded (a move or a create after or before a sibling), or it goes after its siblings.
/// </summary>
public readonly record struct PlacementRequest(PlacementKind Kind, string Key)
{
    public static PlacementRequest Keep(string key) => new(PlacementKind.Keep, key);

    public static PlacementRequest Recorded(string key) => new(PlacementKind.Recorded, key);

    /// <param name="appendKey">How the page sorts among the others the publish appends under the same parent.</param>
    public static PlacementRequest Append(string appendKey) => new(PlacementKind.Append, appendKey);

    /// <summary>
    /// What a publish does with a live tree page under <paramref name="parent"/>: the key its layer chose (a recorded
    /// move, <paramref name="desired"/>, unless that is where the page already is), the key it has (<paramref name="stored"/>,
    /// still under that parent), the key a create after or before a sibling recorded (<paramref name="created"/>, for a
    /// page not placed yet, still under the parent it was created under), else after its siblings, ordered among the
    /// others appended there by its create's order and then id.
    /// </summary>
    public static PlacementRequest For(Guid entry, Guid? parent, (Guid? Parent, string Key)? desired, (Guid? Parent, string Key)? stored,
        (Guid? Parent, string? Key, string? Order)? created)
    {
        if (desired is { } d && d != stored && d.Parent == parent && d.Key.Length > 0)
        {
            return Recorded(d.Key);
        }
        if (stored is { } s && s.Parent == parent)
        {
            return Keep(s.Key);
        }
        if (stored is null && created is { Key: { Length: > 0 } createdKey } c && c.Parent == parent)
        {
            return Recorded(createdKey);
        }
        return Append(AppendKey(entry, created is { } place && place.Parent == parent ? place.Order : null));
    }

    /// <summary>
    /// How a page that goes after its siblings sorts among the others the publish places so: by its create's order
    /// (none for a page moved there without a position), then by id.
    /// </summary>
    public static string AppendKey(Guid entry, string? order) => (order ?? "") + "!" + entry;
}

public enum PlacementKind
{
    Keep,
    Recorded,
    Append,
}

/// <summary>
/// The sort keys one publish gives the tree pages it places, so that siblings never share a key
/// (docs/spec/03-content-model.md#entries). The pages that keep their key are told first (<see cref="Keep"/>); then the
/// pages at recorded keys, in order (<see cref="Place"/>); then the pages that go after their siblings, in order
/// (<see cref="Append"/>). A recorded key a sibling already holds (one placed since the key was recorded) moves right
/// after that sibling, after the pages of the same publish that went there before it: <c>Between(key, next)</c>, the
/// next key under the parent above it. Publishing places pages so, and a preview stack places its layers' pages so,
/// layer by layer.
/// </summary>
public sealed class SiblingPlacer(ISiblingKeys others)
{
    private readonly Dictionary<(string, Guid?), SortedSet<string>> _placed = [];

    // For each recorded key that was taken: the last key a page recorded at it went to in this publish.
    private readonly Dictionary<(string, Guid?, string), string> _tails = [];

    /// <summary>A page of the publish that keeps its key under the parent.</summary>
    public void Keep(string siteId, Guid? parentId, string key) => Placed(siteId, parentId).Add(key);

    /// <summary>The key a page recorded at <paramref name="key"/> goes to (the key itself, unless a sibling holds it).</summary>
    public string Place(string siteId, Guid? parentId, string key)
    {
        var placed = Placed(siteId, parentId);
        var (atOrAfter, next) = others.From(siteId, parentId, key);
        if (atOrAfter != key && !placed.Contains(key))
        {
            placed.Add(key);
            return key;
        }
        // The least key of the others above the recorded one: none of theirs lies between it and that.
        var above = atOrAfter == key ? next : atOrAfter;
        var from = _tails.GetValueOrDefault((siteId, parentId, key)) ?? key;
        var bound = placed.Max is { } max && string.CompareOrdinal(max, from) > 0
            ? placed.GetViewBetween(from, max).FirstOrDefault(k => string.CompareOrdinal(k, from) > 0)
            : null;
        if (above is not null && (bound is null || string.CompareOrdinal(above, bound) < 0))
        {
            bound = above;
        }
        var result = FractionalIndex.Between(from, bound);
        placed.Add(result);
        _tails[(siteId, parentId, key)] = result;
        return result;
    }

    /// <summary>The key a page that goes after its siblings gets: a step after the greatest.</summary>
    public string Append(string siteId, Guid? parentId)
    {
        var placed = Placed(siteId, parentId);
        var last = others.Last(siteId, parentId);
        if (placed.Max is { } max && (last is null || string.CompareOrdinal(max, last) > 0))
        {
            last = max;
        }
        var result = FractionalIndex.Between(last, null);
        placed.Add(result);
        return result;
    }

    /// <summary>A request's key: <see cref="Keep"/>'s, <see cref="Place"/>'s or <see cref="Append"/>'s.</summary>
    public string Resolve(string siteId, Guid? parentId, PlacementRequest request) => request.Kind switch
    {
        PlacementKind.Keep => KeepAndReturn(siteId, parentId, request.Key),
        PlacementKind.Recorded => Place(siteId, parentId, request.Key),
        _ => Append(siteId, parentId),
    };

    private string KeepAndReturn(string siteId, Guid? parentId, string key)
    {
        Keep(siteId, parentId, key);
        return key;
    }

    private SortedSet<string> Placed(string siteId, Guid? parentId)
    {
        if (!_placed.TryGetValue((siteId, parentId), out var placed))
        {
            placed = _placed[(siteId, parentId)] = new SortedSet<string>(StringComparer.Ordinal);
        }
        return placed;
    }
}
