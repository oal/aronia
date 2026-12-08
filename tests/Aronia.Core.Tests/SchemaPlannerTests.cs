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
