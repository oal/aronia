using Aronia.Schema;

namespace Aronia.Core.Tests;

public sealed class SchemaPlannerTests
{
    [Fact]
    public void A_first_plan_adds_every_site_and_type()
    {
        var plan = SchemaPlanner.Plan(null, TestSchemas.Schema);

        Assert.Null(plan.FromHash);
        Assert.Equal([SchemaStepKind.AddSite, SchemaStepKind.AddType], plan.Steps.Select(s => s.Kind));
        Assert.True(plan.CanApply);
        Assert.All(plan.Steps, s => Assert.True(s.ConsumerSafe));
    }

    [Fact]
    public void The_same_manifest_plans_nothing()
    {
        var plan = SchemaPlanner.Plan(TestSchemas.Schema, TestSchemas.Schema);
        Assert.True(plan.IsEmpty);
        Assert.Empty(plan.Steps);
    }

    [Fact]
    public void An_added_field_is_a_safe_addField_step()
    {
        var older = TestSchemas.With("sha256:older", (
            """{ "key": "summary", "kind": "text", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false },""", ""));

        var plan = SchemaPlanner.Plan(older, TestSchemas.Schema);

        var step = Assert.Single(plan.Steps);
        Assert.Equal(SchemaStepKind.AddField, step.Kind);
        Assert.Equal("summary", step.Field);
        Assert.True(step.ConsumerSafe);
        Assert.True(plan.CanApply);
    }

    [Fact]
    public void Without_a_title_field_other_text_fields_rebuild_the_titles()
    {
        // No [Title]: an entry is named by its first text field with a value, so another text field (or one hidden from
        // readers) means other titles, and the documents are built again.
        const string untitled = "\"titleField\": null";
        var older = TestSchemas.With("sha256:older", ("\"titleField\": \"heading\"", untitled), (
            """{ "key": "summary", "kind": "text", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false },""", ""));
        var newer = TestSchemas.With("sha256:newer", ("\"titleField\": \"heading\"", untitled));
        var hidden = TestSchemas.With("sha256:hidden", ("\"titleField\": \"heading\"", untitled), (
            "\"key\": \"summary\", \"kind\": \"text\",", "\"key\": \"summary\", \"visibility\": [\"nobody\"], \"kind\": \"text\","));

        var added = SchemaPlanner.Plan(older, newer).Steps.Single(s => s.Kind == SchemaStepKind.AlterType);
        Assert.True(added.ConsumerSafe);
        Assert.True(added.ExpandCompatible);
        Assert.Contains("'heading', 'summary', 'tagline'", added.Description, StringComparison.Ordinal);
        Assert.Equal([SchemaActionKind.RebuildDocuments], added.Actions.Select(a => a.Kind));
        Assert.Contains(SchemaPlanner.Plan(newer, hidden).Steps, s => s.Kind == SchemaStepKind.AlterType && s.Description.Contains("'heading', 'tagline'", StringComparison.Ordinal));

        // With [Title] the other text fields don't name anything.
        Assert.DoesNotContain(SchemaPlanner.Plan(TestSchemas.With("sha256:older", (
            """{ "key": "summary", "kind": "text", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false },""", "")), TestSchemas.Schema).Steps,
            s => s.Kind == SchemaStepKind.AlterType);
    }

    [Fact]
    public void Making_a_field_required_is_supported_but_breaking_for_consumers()
    {
        var older = TestSchemas.With("sha256:older", (
            "\"key\": \"publishedOn\", \"kind\": \"date\", \"format\": null, \"required\": true, \"nullable\": false",
            "\"key\": \"publishedOn\", \"kind\": \"date\", \"format\": null, \"required\": false, \"nullable\": true"));

        var step = Assert.Single(SchemaPlanner.Plan(older, TestSchemas.Schema).Steps);

        Assert.Equal(SchemaStepKind.Require, step.Kind);
        Assert.False(step.ConsumerSafe);
        Assert.True(step.Supported);
    }

    [Fact]
    public void A_removed_field_or_a_kind_change_blocks_the_plan()
    {
        var newer = TestSchemas.With("sha256:newer", (
            """{ "key": "summary", "kind": "text", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false },""", ""));
        var removed = SchemaPlanner.Plan(TestSchemas.Schema, newer);
        Assert.False(removed.CanApply);
        var prune = Assert.Single(removed.Steps);
        Assert.Equal(SchemaStepKind.Prune, prune.Kind);
        Assert.True(prune.Destructive);
        Assert.False(prune.ConsumerSafe);

        var kindChange = TestSchemas.With("sha256:kind", (
            "\"key\": \"opensAt\", \"kind\": \"time\"", "\"key\": \"opensAt\", \"kind\": \"text\""));
        var changed = SchemaPlanner.Plan(TestSchemas.Schema, kindChange);
        Assert.False(changed.CanApply);
    }

    private const string SummaryField =
        """{ "key": "summary", "kind": "text", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false },""";

    [Fact]
    public void A_field_renamed_without_RenamedFrom_stays_an_add_and_a_prune_whose_description_names_the_rename()
    {
        var newer = TestSchemas.With("sha256:newer", ("\"key\": \"summary\"", "\"key\": \"excerpt\""));

        var plan = SchemaPlanner.Plan(TestSchemas.Schema, newer);

        Assert.Equal([SchemaStepKind.AddField, SchemaStepKind.Prune], plan.Steps.Select(s => s.Kind));
        var prune = plan.Steps[1];
        Assert.True(prune.Destructive);
        Assert.Equal(
            "Remove field 'article.summary' (if 'article.excerpt' is this field renamed, add [RenamedFrom(\"summary\")] to it to keep the values; " +
            "otherwise mark it [Retired] first to keep serving it until consumers move off it)",
            prune.Description);
    }

    [Fact]
    public void A_removed_field_names_no_rename_when_the_added_field_differs_or_more_than_one_could_be_meant()
    {
        const string Generic = "Remove field 'article.summary' (mark it [Retired] first to keep serving it until consumers move off it, or [RenamedFrom] on its replacement)";

        // A different definition (a constraint) isn't a rename.
        var different = TestSchemas.With("sha256:different", (SummaryField, SummaryField.Replace("\"summary\"", "\"excerpt\"", StringComparison.Ordinal)
            .Replace("\"constraints\": {}", "\"constraints\": { \"maxLength\": 40 }", StringComparison.Ordinal)));
        Assert.Equal(Generic, SchemaPlanner.Plan(TestSchemas.Schema, different).Steps.Single(s => s.Kind == SchemaStepKind.Prune).Description);

        // Two added fields that both match: either could be meant.
        var two = TestSchemas.With("sha256:two", (SummaryField,
            SummaryField.Replace("\"summary\"", "\"excerpt\"", StringComparison.Ordinal) + SummaryField.Replace("\"summary\"", "\"teaser\"", StringComparison.Ordinal)));
        Assert.Equal(Generic, SchemaPlanner.Plan(TestSchemas.Schema, two).Steps.Single(s => s.Kind == SchemaStepKind.Prune).Description);

        // Two removed fields that match the one added field: either could be its old name.
        var older = TestSchemas.With("sha256:older", (SummaryField, SummaryField + SummaryField.Replace("\"summary\"", "\"standfirst\"", StringComparison.Ordinal)));
        var newer = TestSchemas.With("sha256:newer", (SummaryField, SummaryField.Replace("\"summary\"", "\"excerpt\"", StringComparison.Ordinal)));
        Assert.All(SchemaPlanner.Plan(older, newer).Steps.Where(s => s.Kind == SchemaStepKind.Prune),
            s => Assert.DoesNotContain("is this field renamed", s.Description, StringComparison.Ordinal));
    }

    [Fact]
    public void Constraint_and_default_changes_are_safe_alterField_steps()
    {
        var newer = TestSchemas.With("sha256:newer",
            ("\"constraints\": { \"maxLength\": 10 }", "\"constraints\": { \"maxLength\": 20 }"),
            ("\"default\": \"Hi\"", "\"default\": \"Hello\""));

        var plan = SchemaPlanner.Plan(TestSchemas.Schema, newer);

        Assert.Equal(2, plan.Steps.Count);
        Assert.All(plan.Steps, s => Assert.Equal(SchemaStepKind.AlterField, s.Kind));
        Assert.All(plan.Steps, s => Assert.True(s.ConsumerSafe));
    }
}
