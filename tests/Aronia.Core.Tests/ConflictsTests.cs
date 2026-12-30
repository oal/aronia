using System.Text.Json.Nodes;
using Aronia.Content;

namespace Aronia.Core.Tests;

/// <summary>Field-level merging of drafts with published changes: rebase, conflict markers, and their simulation.</summary>
public sealed class ConflictsTests
{
    private static readonly DateTimeOffset At = new(2027, 3, 1, 9, 0, 0, TimeSpan.Zero);

    private static JsonObject Values(params (string Field, string? Value)[] values)
    {
        var result = TestSchemas.Article.CreateDefaults();
        foreach (var (field, value) in values)
        {
            result[field] = value;
        }
        return result;
    }

    private static RebaseOutcome Rebase(JsonObject draft, string[] changed, JsonObject oldBase, JsonObject newBase, JsonArray? markers = null) =>
        Conflicts.Rebase(TestSchemas.Article, draft, changed, new JsonObject { ["heading"] = "v1", ["summary"] = "v1" }, markers ?? [], oldBase, newBase, Guid.Empty, At);

    [Fact]
    public void A_field_published_elsewhere_shows_up_in_a_draft_that_didnt_change_it()
    {
        var oldBase = Values(("heading", "Old"), ("summary", "Old summary"));
        var newBase = Values(("heading", "Old"), ("summary", "New summary"));
        var draft = Values(("heading", "Mine"), ("summary", "Old summary"));

        var outcome = Rebase(draft, ["heading"], oldBase, newBase);

        Assert.Equal(["heading"], outcome.ChangedFields);
        JsonAssertEmpty(outcome.Conflicts);
        Assert.Equal(["summary"], outcome.ViewChanged);
    }

    [Fact]
    public void A_field_changed_on_both_sides_to_different_values_gets_a_marker()
    {
        var outcome = Rebase(Values(("heading", "Mine")), ["heading"], Values(("heading", "Old")), Values(("heading", "Theirs")));

        Assert.Equal(["heading"], outcome.ChangedFields);
        Assert.Equal(["heading"], outcome.Conflicted);
        var marker = Assert.Single(outcome.Conflicts)!;
        Assert.Equal("heading", (string?)marker["field"]);
        Assert.Equal("Theirs", (string?)marker["theirs"]);
        Assert.Equal("Mine", (string?)marker["mine"]);
        Assert.Equal("v1", (string?)marker["base"]);
        Assert.Empty(outcome.ViewChanged);
    }

    [Fact]
    public void Identical_values_leave_the_draft_instead_of_conflicting()
    {
        var markers = new JsonArray(Conflicts.Marker("heading", null, null, "Earlier", "Same", At));
        var outcome = Rebase(Values(("heading", "Same")), ["heading"], Values(("heading", "Old")), Values(("heading", "Same")), markers);

        Assert.Empty(outcome.ChangedFields);
        Assert.Equal(["heading"], outcome.Dropped);
        JsonAssertEmpty(outcome.Conflicts);
        Assert.Empty(outcome.ViewChanged);
    }

    [Fact]
    public void A_publish_that_leaves_a_changed_field_alone_keeps_its_marker()
    {
        var markers = new JsonArray(Conflicts.Marker("heading", null, null, "Theirs", "Mine", At));
        var outcome = Rebase(Values(("heading", "Mine")), ["heading"], Values(("heading", "Theirs")), Values(("heading", "Theirs"), ("summary", "x")), markers);

        Assert.Equal("heading", (string?)Assert.Single(outcome.Conflicts)!["field"]);
        Assert.Empty(outcome.Conflicted);
    }

    [Fact]
    public void Rebasing_onto_an_unchanged_base_changes_nothing()
    {
        var draft = Values(("heading", "Mine"));
        var current = Values(("heading", "Old"), ("summary", "Old"));

        var outcome = Conflicts.Rebase(TestSchemas.Article, draft, ["heading"], new JsonObject { ["heading"] = "v1" }, [], current, current, Guid.NewGuid(), At);
        Assert.Equal(["heading"], outcome.ChangedFields);
        Assert.Empty(outcome.Conflicts);
        Assert.Empty(outcome.ViewChanged);
    }

    [Fact]
    public void Markers_follow_the_changed_fields()
    {
        var markers = new JsonArray(Conflicts.Marker("heading", null, null, "a", "b", At), Conflicts.Marker("summary", null, null, "a", "b", At));
        Assert.Equal(["heading"], Conflicts.Fields(Conflicts.OnlyChanged(markers, ["heading"])));
        Assert.Equal(["summary"], Conflicts.Fields(Conflicts.Decided(markers, "heading", "b")));
    }

    [Theory]
    [InlineData("Other", 2)]
    [InlineData("Mine", 1)]
    public void A_publish_leaves_a_changesets_marker_and_its_field(string published, int markers)
    {
        var outcome = Rebase(Values(("heading", "Mine")), ["heading"], Values(("heading", "Old")), Values(("heading", published)), [Kept()]);

        Assert.Equal(["heading"], outcome.ChangedFields);
        Assert.Empty(outcome.Dropped);
        Assert.Equal(markers, outcome.Conflicts.Count);
        Assert.Equal("Theirs", (string?)outcome.Conflicts[0]!["theirs"]);
    }

    [Fact]
    public void Two_conflicts_on_a_field_are_decided_one_at_a_time()
    {
        var both = new JsonArray(Kept(), Conflicts.Marker("heading", null, null, "Published", "Mine", At));

        var left = Assert.Single(Conflicts.Decided(both, "heading", "Theirs"))!;
        Assert.Equal("Published", (string?)left["theirs"]);
        Assert.Equal("Theirs", (string?)left["mine"]);
        Assert.Empty(Conflicts.Decided([left.DeepClone()], "heading", "Theirs"));
    }

    /// <summary>A marker that holds the value "Theirs" of a changeset.</summary>
    private static JsonObject Kept()
    {
        var marker = Conflicts.Marker("heading", null, null, "Theirs", "Mine", At);
        marker[Conflicts.FromChangeset] = Guid.Empty.ToString();
        return marker;
    }

    private static void JsonAssertEmpty(JsonArray array) => Assert.Empty(array);
}
