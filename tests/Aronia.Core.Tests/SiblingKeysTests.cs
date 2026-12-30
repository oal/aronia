using Aronia.Content;
using Aronia.Operations.Entries;
using Aronia.Problems;
using Aronia.Query;
using Aronia.Storage;

namespace Aronia.Core.Tests;

/// <summary>Siblings never share a sort key (docs/spec/03-content-model.md#entries).</summary>
public sealed class SiblingKeysTests
{
    private static readonly Guid Parent = Guid.CreateVersion7();

    private static SiblingPlacer Placer(params string[] published) => new(new SiblingKeyList(published.Select(k => ("main", (Guid?)Parent, k))));

    private static void Ordered(params string[] keys)
    {
        for (var i = 1; i < keys.Length; i++)
        {
            Assert.True(string.CompareOrdinal(keys[i - 1], keys[i]) < 0, $"'{keys[i - 1]}' isn't before '{keys[i]}'");
        }
    }

    [Fact]
    public void A_free_recorded_key_is_kept()
    {
        Assert.Equal("V02", Placer("V01", "V03").Place("main", Parent, "V02"));
    }

    [Fact]
    public void A_taken_key_moves_right_after_its_holder_and_later_ones_follow_in_order()
    {
        var placer = Placer("V01", "V02", "V03");
        var first = placer.Place("main", Parent, "V02");
        var second = placer.Place("main", Parent, "V02");
        var third = placer.Place("main", Parent, "V02");
        Ordered("V02", first, second, third, "V03");
        Ordered("V03", placer.Append("main", Parent));
    }

    [Fact]
    public void Pages_of_one_publish_at_one_key_keep_their_order_and_a_kept_key_counts()
    {
        var placer = Placer("V05");
        Assert.Equal("V02", placer.Place("main", Parent, "V02"));
        var next = placer.Place("main", Parent, "V02");
        Ordered("V02", next, "V05");

        var keeping = Placer();
        keeping.Keep("main", Parent, "V02");
        var moved = keeping.Place("main", Parent, "V02");
        Ordered("V02", moved);
        Ordered(moved, keeping.Append("main", Parent));
    }

    [Fact]
    public void A_tied_neighbour_is_a_typed_conflict()
    {
        PlacementRow Row(Guid id, string key) => new(id, Parent, key, "main");
        var (a, b, c) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        var refused = Assert.Throws<ProblemException>(() => MoveEntryHandler.Neighbours([Row(a, "V01"), Row(b, "V01"), Row(c, "V02")], new EntryRef(a), null));
        Assert.Equal("noRoomBetween", refused.Problem.Reason);
        Assert.Equal(("V01", "V02"), MoveEntryHandler.Neighbours([Row(a, "V01"), Row(c, "V02")], new EntryRef(a), null));
        // A tie on the other side of the gap is no obstacle: the page goes before (or after) all of the tied ones.
        Assert.Equal(("V01", "V02"), MoveEntryHandler.Neighbours([Row(a, "V01"), Row(b, "V02"), Row(c, "V02")], new EntryRef(a), null));
        Assert.Equal(("V01", "V02"), MoveEntryHandler.Neighbours([Row(a, "V01"), Row(b, "V01"), Row(c, "V02")], null, new EntryRef(c)));
    }

    [Fact]
    public void A_stack_places_its_layers_as_publishing_them_in_order_does()
    {
        // Two layers each move a page after the parent's last child (both recorded V02); a shared page below them goes
        // there first (V02). Each recorded key then goes right after the sibling holding it, which is the shared page both
        // times: the upper layer's page lands between it and the lower layer's.
        var (b, p, q, s) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        var published = new Dictionary<Guid, (Guid? Parent, string Key)> { [p] = (b, "V01"), [q] = (b, "V02") };
        var pages = new List<StackLayerPage>
        {
            new(s, 1) { HasDocument = true, DocumentParent = Parent },
            new(p, 2) { HasDocument = true, DocumentParent = Parent, Moved = true, MoveParent = Parent, MoveKey = "V02" },
            new(q, 3) { HasDocument = true, DocumentParent = Parent, Moved = true, MoveParent = Parent, MoveKey = "V02" },
        };
        var others = new SiblingKeyProbes();
        foreach (var probe in StackPlacements.Probes("main", pages))
        {
            if (probe.Key is null)
            {
                others.SetLast(probe.SiteId, probe.ParentId, probe.ParentId == Parent ? "V01" : null);
            }
            else
            {
                others.SetFrom(probe.SiteId, probe.ParentId, probe.Key, null, null);
            }
        }
        var placed = StackPlacements.Place("main", published, pages, others);
        Assert.Equal("V02", placed[s].Key);
        Ordered(placed[s].Key, placed[q].Key, placed[p].Key);
        Assert.All(new[] { s, p, q }, id => Assert.Equal(Parent, placed[id].Parent));
    }

    [Fact]
    public void A_page_one_layer_takes_down_and_a_later_one_puts_back_returns_to_its_place()
    {
        // M14-A2: publishing the lower layer leaves the page's drafts at the place it had (its draft key), so publishing
        // the upper layer puts it back there, before its old next sibling, not after the siblings.
        var a = Guid.CreateVersion7();
        var published = new Dictionary<Guid, (Guid? Parent, string Key)> { [a] = (Parent, "V01") };
        var pages = new List<StackLayerPage>
        {
            new(a, 1) { Removed = true },
            new(a, 2) { HasDocument = true, DocumentParent = Parent },
        };
        var probes = StackPlacements.Probes("main", pages).Concat(StackPlacements.LeftProbes("main", published, pages)).ToList();
        Assert.Contains(new SiblingProbe("main", Parent, "V01"), probes);
        var others = new SiblingKeyProbes();
        foreach (var probe in probes)
        {
            // A sibling the stack doesn't touch holds V02.
            if (probe.Key is null)
            {
                others.SetLast(probe.SiteId, probe.ParentId, probe.ParentId == Parent ? "V02" : null);
            }
            else
            {
                others.SetFrom(probe.SiteId, probe.ParentId, probe.Key, "V02", null);
            }
        }
        var placed = StackPlacements.Place("main", published, pages, others);
        Assert.Equal((Parent, "V01"), placed[a]);
    }

    [Theory]
    [InlineData(true, false, "V02")]
    [InlineData(false, false, "V02")]
    [InlineData(true, true, "V02")]
    public void A_page_a_layer_leaves_unplaced_and_moves_is_put_back_where_it_moved(bool placed, bool removedTwice, string expected)
    {
        var a = Guid.CreateVersion7();
        var old = Guid.CreateVersion7();
        var published = new Dictionary<Guid, (Guid? Parent, string Key)>();
        if (placed)
        {
            published[a] = (old, "V07");
        }
        var pages = new List<StackLayerPage>
        {
            new(a, 1) { Removed = placed, Moved = true, MoveParent = Parent, MoveKey = "V02" },
            new(a, 3) { HasDocument = true, DocumentParent = old, DocumentKey = placed ? null : "V07" },
        };
        if (removedTwice)
        {
            pages.Add(new(a, 2) { Removed = true });
        }
        var placedPages = StackPlacements.Place("main", published, pages, new SiblingKeyList([("main", Parent, "V01"), ("main", Parent, "V03")]));
        Assert.Equal((Parent, expected), placedPages[a]);
    }

    [Fact]
    public void A_page_two_layers_take_down_is_put_back_where_it_was()
    {
        var a = Guid.CreateVersion7();
        var published = new Dictionary<Guid, (Guid? Parent, string Key)> { [a] = (Parent, "V02") };
        var pages = new List<StackLayerPage>
        {
            new(a, 1) { Removed = true },
            new(a, 2) { Removed = true },
            new(a, 3) { HasDocument = true, DocumentParent = Parent },
        };
        var placed = StackPlacements.Place("main", published, pages, new SiblingKeyList([("main", Parent, "V01"), ("main", Parent, "V03")]));
        Assert.Equal((Parent, "V02"), placed[a]);
    }

    [Fact]
    public void A_page_a_layer_leaves_unplaced_and_moves_while_unplaced_is_put_back_where_it_moved()
    {
        var a = Guid.CreateVersion7();
        var old = Guid.CreateVersion7();
        var published = new Dictionary<Guid, (Guid? Parent, string Key)> { [a] = (old, "V07") };
        var pages = new List<StackLayerPage>
        {
            new(a, 1) { Removed = true },
            new(a, 2) { Moved = true, MoveParent = Parent, MoveKey = "V02" },
            new(a, 3) { HasDocument = true, DocumentParent = old },
        };
        var placed = StackPlacements.Place("main", published, pages, new SiblingKeyList([("main", Parent, "V01"), ("main", Parent, "V03")]));
        Assert.Equal((Parent, "V02"), placed[a]);
    }

    [Fact]
    public void A_move_without_a_key_keeps_the_published_key()
    {
        var a = Guid.CreateVersion7();
        var old = Guid.CreateVersion7();
        var published = new Dictionary<Guid, (Guid? Parent, string Key)> { [a] = (old, "V07") };
        var pages = new List<StackLayerPage>
        {
            new(a, 1) { Removed = true, Moved = true, MoveParent = Parent, MoveKey = "" },
            new(a, 2) { HasDocument = true, DocumentParent = old },
        };
        var placed = StackPlacements.Place("main", published, pages, new SiblingKeyList([("main", Parent, "V01"), ("main", Parent, "V03")]));
        Assert.Equal((Parent, "V07"), placed[a]);
    }

    [Fact]
    public void A_move_without_a_key_while_unplaced_keeps_the_key_a_lower_layer_left()
    {
        var a = Guid.CreateVersion7();
        var old = Guid.CreateVersion7();
        var published = new Dictionary<Guid, (Guid? Parent, string Key)> { [a] = (old, "V07") };
        var pages = new List<StackLayerPage>
        {
            new(a, 1) { Removed = true },
            new(a, 2) { Moved = true, MoveParent = Parent, MoveKey = null },
            new(a, 3) { HasDocument = true, DocumentParent = old },
        };
        var placed = StackPlacements.Place("main", published, pages, new SiblingKeyList([("main", Parent, "V01"), ("main", Parent, "V03")]));
        Assert.Equal((Parent, "V07"), placed[a]);
    }

    [Fact]
    public void Left_probes_a_take_down_and_move_at_the_move_place_not_the_published_place()
    {
        var a = Guid.CreateVersion7();
        var old = Guid.CreateVersion7();
        var published = new Dictionary<Guid, (Guid? Parent, string Key)> { [a] = (old, "V07") };
        var pages = new List<StackLayerPage>
        {
            new(a, 1) { Removed = true, Moved = true, MoveParent = Parent, MoveKey = "V02" },
            new(a, 2) { HasDocument = true, DocumentParent = old },
        };
        var probes = StackPlacements.LeftProbes("main", published, pages);
        Assert.DoesNotContain(new SiblingProbe("main", old, null), probes);
        Assert.DoesNotContain(new SiblingProbe("main", old, "V07"), probes);
        Assert.Contains(new SiblingProbe("main", Parent, "V02"), probes);
    }

    [Fact]
    public void Left_probes_the_move_parent_at_the_carried_key_when_a_move_has_none()
    {
        var a = Guid.CreateVersion7();
        var old = Guid.CreateVersion7();
        var published = new Dictionary<Guid, (Guid? Parent, string Key)> { [a] = (old, "V07") };
        var pages = new List<StackLayerPage>
        {
            new(a, 1) { Removed = true },
            new(a, 2) { Moved = true, MoveParent = Parent, MoveKey = "" },
            new(a, 3) { HasDocument = true, DocumentParent = old },
        };
        var probes = StackPlacements.LeftProbes("main", published, pages);
        Assert.DoesNotContain(new SiblingProbe("main", old, null), probes);
        Assert.DoesNotContain(new SiblingProbe("main", old, "V07"), probes);
        Assert.Contains(new SiblingProbe("main", Parent, "V07"), probes);
    }
}
