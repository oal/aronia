namespace Aronia.PropertyTests;

/// <summary>
/// Which <c>baseRevision</c> a write may carry (docs/spec/06-api.md#concurrency-and-idempotency): every <c>sys.revision</c> a
/// reader was shown, by entry and view (the shared draft, or a changeset, closed ones included), and the layer each number was
/// written in. It is built from what reads answer alone, so it doesn't repeat how the core finds a number's layer.
/// </summary>
public sealed class RevisionModel
{
    private readonly List<(int Entry, Guid? View, long Revision)> _reads = [];
    private readonly HashSet<(int Entry, Guid? View, long Revision)> _shown = [];
    private readonly Dictionary<(int Entry, long Revision), Layer> _layers = [];
    private readonly HashSet<(int Entry, Guid? View, long Revision)> _new = [];

    /// <summary>A number's layer: one view's, or (<paramref name="Published"/>) a publish's, which every view may show.</summary>
    private sealed record Layer(bool Published, Guid? View);

    /// <summary>A read of an entry in a view showed this revision.</summary>
    public void Read(int entry, Guid? view, long revision)
    {
        if (_shown.Add((entry, view, revision)))
        {
            _reads.Add((entry, view, revision));
            _new.Add((entry, view, revision));
        }
    }

    /// <summary>
    /// After a step's reads: a number seen for the first time is a publish's (<paramref name="published"/>: storage has it as a part's
    /// published revision), or was written in the one view that shows it. The worker may publish twice in one step
    /// (<paramref name="worker"/>), so all of a tick's are publishes'.
    /// </summary>
    public void Settle(IReadOnlySet<(int Entry, long Revision)> published, bool worker)
    {
        foreach (var key in published)
        {
            _layers.TryAdd(key, new Layer(true, null));
        }
        foreach (var group in _new.GroupBy(r => (r.Entry, r.Revision)))
        {
            if (_layers.TryGetValue(group.Key, out var known))
            {
                if (!known.Published && group.Any(r => r.View != known.View))
                {
                    throw new PropertyFailure($"Revision {group.Key.Revision} of entry {group.Key.Entry}, written in {Name(known.View)}, is shown in another view too.");
                }
                continue;
            }
            if (!worker && group.Count() > 1)
            {
                throw new PropertyFailure($"Revision {group.Key.Revision} of entry {group.Key.Entry} was written in one step and is shown in {string.Join(" and ", group.Select(r => Name(r.View)))}.");
            }
            // A worker publishes in a tick, but a publish's carry takes its own draft revision
            // in the shared view; only revisions of views in the tick are publishes.
            var views = group.Select(r => r.View).Distinct().ToList();
            _layers[group.Key] = worker && !(views.Count == 1 && views[0] is null)
                ? new Layer(true, null)
                : new Layer(false, views[0]);
        }
        _new.Clear();
    }

    /// <summary>One of the revisions read of an entry, in any view.</summary>
    public (Guid? View, long Revision) Pick(int entry, int index)
    {
        var reads = _reads.Where(r => r.Entry == entry).ToList();
        // Newest first, so small indexes are recent reads.
        var read = reads[reads.Count - 1 - index % reads.Count];
        return (read.View, read.Revision);
    }

    /// <summary>Whether a read in the view showed the revision: a write there that carries it follows a read of its own.</summary>
    public bool ShownIn(int entry, Guid? view, long revision) => _shown.Contains((entry, view, revision));

    /// <summary>Whether the revision was written in another layer than the view's: the write is refused with it.</summary>
    public bool Elsewhere(int entry, Guid? view, long revision) => _layers.TryGetValue((entry, revision), out var layer) && !layer.Published && layer.View != view;

    private static string Name(Guid? view) => view is { } changeset ? $"changeset {changeset}" : "the shared draft";
}
