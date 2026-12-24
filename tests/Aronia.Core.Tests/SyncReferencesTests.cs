using System.Diagnostics;
using Aronia.Sync;

namespace Aronia.Core.Tests;

/// <summary>What a sync page's entries refer to among themselves: the answers of going over the whole page again each time, without doing so.</summary>
public sealed class SyncReferencesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Guid Id(int n) => new(n + 1, 0, 0, [0, 0, 0, 0, 0, 0, 0, 1]);

    private static List<(Guid Entry, IReadOnlyCollection<Guid> References)> Page(Random random)
    {
        var count = random.Next(1, 12);
        // References to entries past the page's: 12 to 15 are here, the rest nowhere.
        return [.. Enumerable.Range(0, count).OrderBy(_ => random.Next())
            .Select(n => (Id(n), (IReadOnlyCollection<Guid>)[.. Enumerable.Range(0, random.Next(0, 4)).Select(_ => Id(random.Next(20) == 0 ? 16 : random.Next(0, random.Next(4) == 0 ? 16 : count)))]))];
    }

    private static bool IsHere(Guid id) => Enumerable.Range(12, 4).Any(n => Id(n) == id);

    [Fact]
    public void Entries_whose_references_are_missing_go_round_by_round()
    {
        for (var seed = 0; seed < 3000; seed++)
        {
            var page = Page(new Random(seed));
            var expected = new List<(int, Guid)>();
            var left = page.Select((_, i) => i).ToList();
            for (var changed = true; changed;)
            {
                changed = false;
                var writing = left.Select(i => page[i].Entry).ToHashSet();
                foreach (var index in left.ToList())
                {
                    if (page[index].References.FirstOrDefault(r => r != page[index].Entry && !writing.Contains(r) && !IsHere(r)) is var missing && missing != Guid.Empty)
                    {
                        expected.Add((index, missing));
                        left.Remove(index);
                        changed = true;
                    }
                }
            }
            Assert.Equal(expected, SyncReferences.Missing(page, IsHere, Ct));
        }
    }

    [Fact]
    public void Entries_are_ordered_after_what_they_refer_to_in_rounds()
    {
        for (var seed = 0; seed < 3000; seed++)
        {
            var page = Page(new Random(seed));
            var inPage = page.Select(p => p.Entry).ToHashSet();
            var done = new HashSet<Guid>();
            var expected = new List<int>();
            var left = page.Select((_, i) => i).ToList();
            while (left.Count > 0)
            {
                var ready = left.Where(i => page[i].References.All(r => r == page[i].Entry || !inPage.Contains(r) || done.Contains(r))).ToList();
                foreach (var index in ready.Count == 0 ? [left[0]] : ready)
                {
                    expected.Add(index);
                    done.Add(page[index].Entry);
                    left.Remove(index);
                }
            }
            Assert.Equal(expected, SyncReferences.Order(page, Ct));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_page_that_is_one_long_chain_is_gone_over_once(bool reversed)
    {
        const int length = 200_000;
        var chain = Enumerable.Range(0, length).Select(n => (Entry: Id(n), References: (IReadOnlyCollection<Guid>)[Id(n + 1)])).ToList();
        if (reversed)
        {
            chain.Reverse();
        }
        var clock = Stopwatch.StartNew();
        Assert.Equal(length, SyncReferences.Missing(chain, _ => false, Ct).Count);
        Assert.Equal(length, SyncReferences.Order(chain, Ct).Count);
        // Once for each entry in the chain would be 20 billion steps.
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), $"It took {clock.Elapsed}.");
    }

    [Fact]
    public void A_cancelled_call_stops()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var page = Page(new Random(1));
        Assert.Throws<OperationCanceledException>(() => SyncReferences.Missing(page, IsHere, cancelled.Token));
        Assert.Throws<OperationCanceledException>(() => SyncReferences.Order(page, cancelled.Token));
    }
}
