using Aronia.Content;
using Aronia.Schema;

namespace Aronia.Core.Tests;

/// <summary>
/// Visibility as requirements that must all hold, each admitting a reader in one of its names (M20-A,
/// docs/spec/09-security.md#visibility-m20): its canonical form, what it admits, implication and widening; and the schema plan's
/// steps for groups and type minimums.
/// </summary>
public sealed class VisibilityRuleTests
{
    private static HashSet<string> Reader(params string[] names) => new(names, StringComparer.Ordinal);

    [Theory]
    [InlineData(new[] { "public" }, "public")]
    [InlineData(new[] { "signedIn" }, "signedIn")]
    [InlineData(new[] { "staff", "members", "staff" }, "members|staff")]
    [InlineData(new[] { "members", "signedIn" }, "signedIn")]
    public void An_own_visibility_has_one_canonical_form(string[] names, string encoded)
    {
        var rule = VisibilityRule.Of(names);
        Assert.Equal(encoded, rule.Encoded);
        Assert.Equal(rule, VisibilityRule.Parse(encoded));
    }

    [Fact]
    public void Requirements_combine_and_drop_what_another_implies()
    {
        var members = VisibilityRule.Of(["members"]);
        var either = VisibilityRule.Of(["members", "staff"]);
        Assert.Equal("members", members.And(either).Encoded);
        Assert.Equal("members", members.And(VisibilityRule.SignedIn).Encoded);
        Assert.Equal("members&vip", members.And(VisibilityRule.Of(["vip"])).Encoded);
        Assert.Equal(members, members.And(VisibilityRule.Public));
        Assert.Equal("members&vip", VisibilityRule.Parse("vip&members").Encoded);
    }

    [Fact]
    public void A_reader_is_admitted_when_every_requirement_holds()
    {
        var rule = VisibilityRule.Parse("members|staff&vip");
        Assert.True(rule.Admits(Reader("public", "signedIn", "members", "vip")));
        Assert.False(rule.Admits(Reader("public", "signedIn", "members")));
        Assert.False(rule.Admits(Reader("public")));
        Assert.True(VisibilityRule.SignedIn.Admits(Reader("public", "signedIn")));
        Assert.True(VisibilityRule.Public.Admits(Reader("public")));
    }

    [Fact]
    public void Narrowing_implies_and_widening_needs_confirming()
    {
        var members = VisibilityRule.Of(["members"]);
        Assert.True(members.Implies(VisibilityRule.SignedIn));
        Assert.False(VisibilityRule.SignedIn.Implies(members));
        Assert.True(members.Implies(VisibilityRule.Of(["members", "staff"])));
        Assert.True(VisibilityRule.Public.Widens(members));
        Assert.True(VisibilityRule.Of(["members", "staff"]).Widens(members));
        Assert.False(members.Widens(VisibilityRule.Public));
        Assert.False(members.Widens(members));
    }

    [Fact]
    public void Group_names_are_renamed_in_every_requirement()
    {
        var renamed = VisibilityRule.Parse("members|staff&vip").Rename(new Dictionary<string, string> { ["members"] = "readers" });
        Assert.Equal("readers|staff&vip", renamed.Encoded);
    }

    [Fact]
    public void Public_mixed_with_others_or_a_bad_name_is_refused()
    {
        Assert.Throws<ArgumentException>(() => VisibilityRule.Of(["public", "members"]));
        Assert.Throws<ArgumentException>(() => VisibilityRule.Of([]));
        Assert.Throws<ArgumentException>(() => VisibilityRule.Of(["a|b"]));
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Schema plans
    // ---------------------------------------------------------------------------------------------------------------

    private const string Groups = "\"types\": [";

    private static ContentSchema WithGroups(string hash, string groups, string? minimum = null) => TestSchemas.With(hash,
        [(Groups, $"\"visibilityGroups\": [{groups}],\n\"types\": ["), .. minimum is null ? Array.Empty<(string, string)>() : [("\"titleField\": \"heading\",", $"\"titleField\": \"heading\", \"visibility\": [{minimum}],")]]);

    [Fact]
    public void An_added_group_is_a_safe_step_and_a_removed_one_is_checked_for_use()
    {
        var with = WithGroups("sha256:groups", """{ "key": "members" }""");
        var added = Assert.Single(SchemaPlanner.Plan(TestSchemas.Schema, with).Steps);
        Assert.Equal((SchemaStepKind.AddGroup, "members", true), (added.Kind, added.Group, added.ConsumerSafe));

        var removed = Assert.Single(SchemaPlanner.Plan(with, TestSchemas.Schema).Steps);
        Assert.Equal((SchemaStepKind.Prune, "members", SchemaCheck.GroupInUse), (removed.Kind, removed.Group, removed.Check));
    }

    [Fact]
    public void A_renamed_group_is_a_rename_step_that_renames_it_everywhere()
    {
        var before = WithGroups("sha256:before", """{ "key": "subscribers" }""");
        var after = WithGroups("sha256:after", """{ "key": "members", "renamedFrom": ["subscribers"] }""");
        var step = Assert.Single(SchemaPlanner.Plan(before, after).Steps);
        Assert.Equal((SchemaStepKind.Rename, "members", "subscribers"), (step.Kind, step.Group, step.From));
        Assert.Equal(SchemaActionKind.RenameGroup, Assert.Single(step.Actions).Kind);
    }

    [Fact]
    public void A_types_minimum_recomputes_visibility_and_widening_it_is_destructive()
    {
        var open = WithGroups("sha256:open", """{ "key": "members" }""");
        var closed = WithGroups("sha256:closed", """{ "key": "members" }""", "\"members\"");
        var narrowing = Assert.Single(SchemaPlanner.Plan(open, closed).Steps);
        Assert.Equal((SchemaStepKind.AlterType, false), (narrowing.Kind, narrowing.Destructive));
        Assert.Equal(SchemaActionKind.RecomputeVisibility, Assert.Single(narrowing.Actions).Kind);
        var widening = Assert.Single(SchemaPlanner.Plan(closed, open).Steps);
        Assert.True(widening.Destructive);
    }
}
