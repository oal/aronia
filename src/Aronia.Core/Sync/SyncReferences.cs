namespace Aronia.Sync;

/// <summary>
/// What a page's entries refer to among themselves. A page may be one long chain of references, so each is looked at once, whatever
/// their order: never the whole page again for each entry that is taken out or placed.
/// </summary>
internal static class SyncReferences
{
    /// <summary>
    /// The entries that can't be written because one they refer to is neither here nor written with them, each with the first
    /// such reference: those whose own are missing in the page's order, then those that referred to one of these, and so on.
    /// </summary>
    public static IReadOnlyList<(int Index, Guid Reference)> Missing(IReadOnlyList<(Guid Entry, IReadOnlyCollection<Guid> References)> entries, Func<Guid, bool> isHere, CancellationToken ct)
    {
        var writing = entries.Select(e => e.Entry).ToHashSet();
        var referrers = Referrers(entries);
        var missing = new List<(int, Guid)>();
        var left = new bool[entries.Count];
        var asked = Enumerable.Range(0, entries.Count).ToList();
        while (asked.Count > 0)
        {
            var round = new List<int>();
            foreach (var index in asked)
            {
                ct.ThrowIfCancellationRequested();
                var (entry, references) = entries[index];
                if (references.FirstOrDefault(r => r != entry && !writing.Contains(r) && !isHere(r)) is var reference && reference != Guid.Empty)
                {
                    missing.Add((index, reference));
                    left[index] = true;
                    round.Add(index);
                }
            }
            // Each round is judged by what was being written when it began.
            writing.ExceptWith(round.Select(index => entries[index].Entry));
            asked = [.. round.SelectMany(index => referrers.GetValueOrDefault(entries[index].Entry) ?? []).Where(index => !left[index]).Distinct().Order()];
        }
        return missing;
    }

    /// <summary>
    /// The entries' indexes in an order their writes can go in: each after those it refers to, in rounds of what is ready, and a cycle
    /// entered at its first entry in the page's order.
    /// </summary>
    public static IReadOnlyList<int> Order(IReadOnlyList<(Guid Entry, IReadOnlyCollection<Guid> References)> entries, CancellationToken ct)
    {
        var inPage = entries.Select(e => e.Entry).ToHashSet();
        var waitsFor = entries.Select(e => e.References.Where(r => r != e.Entry && inPage.Contains(r)).Distinct().Count()).ToArray();
        var referrers = Referrers(entries);
        var placed = new bool[entries.Count];
        var written = new HashSet<Guid>();
        var ordered = new List<int>(entries.Count);
        var ready = Enumerable.Range(0, entries.Count).Where(index => waitsFor[index] == 0).ToList();
        var first = 0;
        while (ordered.Count < entries.Count)
        {
            if (ready.Count == 0)
            {
                while (placed[first])
                {
                    first++;
                }
                ready.Add(first);
            }
            var next = new List<int>();
            foreach (var index in ready)
            {
                ct.ThrowIfCancellationRequested();
                placed[index] = true;
                ordered.Add(index);
                if (written.Add(entries[index].Entry))
                {
                    next.AddRange((referrers.GetValueOrDefault(entries[index].Entry) ?? []).Where(referrer => --waitsFor[referrer] == 0));
                }
            }
            ready = [.. next.Where(index => !placed[index]).Order()];
        }
        return ordered;
    }

    /// <summary>By entry, the indexes of the others that refer to it, each once.</summary>
    private static Dictionary<Guid, List<int>> Referrers(IReadOnlyList<(Guid Entry, IReadOnlyCollection<Guid> References)> entries)
    {
        var referrers = new Dictionary<Guid, List<int>>();
        for (var index = 0; index < entries.Count; index++)
        {
            foreach (var reference in entries[index].References.Distinct())
            {
                if (reference == entries[index].Entry)
                {
                    continue;
                }
                if (!referrers.TryGetValue(reference, out var list))
                {
                    referrers[reference] = list = [];
                }
                list.Add(index);
            }
        }
        return referrers;
    }
}
