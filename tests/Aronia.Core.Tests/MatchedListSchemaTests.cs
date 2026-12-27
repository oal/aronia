using System.Text.Json.Nodes;
using Aronia.Schema;

namespace Aronia.Core.Tests;

/// <summary>
/// Matched lists and invariant item fields in the parsed schema (docs/spec/03-content-model.md#components):
/// the core's answers for nested lists and item fields, the older host following the applied model, and the schema plan.
/// </summary>
public sealed class MatchedListSchemaTests
{
    private static ContentSchema Schema(bool matched, bool invariant, bool objectInvariant, string hash = "sha256:test")
    {
        var json = $$"""
            {
              "formatVersion": 1,
              "hash": "{{hash}}",
              "sites": [ { "id": "main", "locales": ["en", "nb"], "defaultLocale": "en", "urlStrategy": "localePrefix" } ],
              "types": [
                {
                  "key": "form", "name": "Form", "kind": "entry", "localized": true, "titleField": "title", "route": null,
                  "fields": [
                    { "key": "title", "kind": "text", "format": null, "required": true, "nullable": false, "localized": true, "default": null, "constraints": {}, "builtIn": false },
                    { "key": "inputs", "kind": "components", "format": null, "required": false, "nullable": false, "localized": true, {{(matched ? "\"matched\": true, " : "")}}"default": [], "constraints": {}, "builtIn": false, "components": ["input"] },
                    { "key": "extra", "kind": "components", "format": null, "required": false, "nullable": false, "localized": true, "default": [], "constraints": {}, "builtIn": false, "components": ["input"] },
                    { "key": "body", "kind": "richText", "format": null, "required": false, "nullable": false, "localized": true,
                      "default": { "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [] }, "constraints": {}, "builtIn": false, "components": ["input"] }
                  ]
                },
                {
                  "key": "input", "name": "Input", "kind": "component", "localized": false, "titleField": null, "route": null, "standalone": false,
                  "fields": [
                    { "key": "name", "kind": "text", "format": null, "required": false, "nullable": true, "localized": false, {{(invariant ? "\"matchedInvariant\": true, " : "")}}"default": null, "constraints": {}, "builtIn": false },
                    { "key": "label", "kind": "text", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false },
                    { "key": "options", "kind": "components", "format": null, "required": false, "nullable": false, "localized": false, "default": [], "constraints": {}, "builtIn": false, "components": ["option"] },
                    { "key": "choices", "kind": "objects", "format": null, "required": false, "nullable": false, "localized": false, "default": [], "constraints": {}, "builtIn": false, "object": "Choice" }
                  ]
                },
                {
                  "key": "option", "name": "Option", "kind": "component", "localized": false, "titleField": null, "route": null, "standalone": false,
                  "fields": [
                    { "key": "value", "kind": "text", "format": null, "required": false, "nullable": true, "localized": false, {{(invariant ? "\"matchedInvariant\": true, " : "")}}"default": null, "constraints": {}, "builtIn": false },
                    { "key": "text", "kind": "text", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false }
                  ]
                }
              ],
              "objects": [
                {
                  "name": "Choice",
                  "fields": [
                    { "key": "key", "kind": "text", "format": null, "required": false, "nullable": true, "localized": false, {{(objectInvariant ? "\"matchedInvariant\": true, " : "")}}"default": null, "constraints": {}, "builtIn": false },
                    { "key": "text", "kind": "text", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false }
                  ]
                }
              ]
            }
            """;
        return ContentSchema.Parse(json);
    }

    [Fact]
    public void The_schema_answers_whether_nested_lists_are_matched_and_item_fields_invariant_in_their_context()
    {
        var schema = Schema(matched: true, invariant: true, objectInvariant: true);
        var form = schema.FindType("form")!;
        var input = schema.FindType("input")!;
        var option = schema.FindType("option")!;
        var inputs = form.FindField("inputs")!;
        var extra = form.FindField("extra")!;
        var body = form.FindField("body")!;
        var name = input.FindField("name")!;
        var label = input.FindField("label")!;
        var options = input.FindField("options")!;
        var choices = input.FindField("choices")!;
        var choice = schema.Objects.Single(o => o.Name == "Choice");
        var key = choice.FindField("key")!;
        var value = option.FindField("value")!;

        Assert.True(inputs.Matched);
        Assert.True(inputs.IsMatchedList(insideMatchedItem: false));
        Assert.True(form.IsMatchedList(inputs, insideMatchedItem: false));
        Assert.False(extra.IsMatchedList(insideMatchedItem: false));
        // A matched list's values (and a single component inside an item) are inside a matched item; rich text is not.
        Assert.True(inputs.InsideMatchedItem(insideMatchedItem: false));
        Assert.False(body.InsideMatchedItem(insideMatchedItem: false));

        Assert.True(name.MatchedInvariant);
        Assert.True(name.IsItemInvariant(insideMatchedItem: true));
        Assert.True(input.IsItemInvariant(name, insideMatchedItem: true));
        Assert.False(name.IsItemInvariant(insideMatchedItem: false));
        Assert.False(label.IsItemInvariant(insideMatchedItem: true));

        // Nested component lists and list-of-object fields inside a matched item are matched too; outside it they are not unless marked.
        Assert.True(options.IsMatchedList(insideMatchedItem: true));
        Assert.False(options.IsMatchedList(insideMatchedItem: false));
        Assert.True(form.IsMatchedList(options, insideMatchedItem: true));
        Assert.True(choices.IsMatchedList(insideMatchedItem: true));
        Assert.False(choices.IsMatchedList(insideMatchedItem: false));
        Assert.True(choices.InsideMatchedItem(insideMatchedItem: true));

        // A plain object item field is invariant in its matched list's items.
        Assert.True(key.MatchedInvariant);
        Assert.True(key.IsItemInvariant(insideMatchedItem: true));
        Assert.False(key.IsItemInvariant(insideMatchedItem: false));
        Assert.True(value.IsItemInvariant(insideMatchedItem: true));
    }

    [Fact]
    public void A_manifest_without_the_new_members_reads_as_before()
    {
        var schema = Schema(matched: false, invariant: false, objectInvariant: false);
        var form = schema.FindType("form")!;
        var input = schema.FindType("input")!;
        Assert.False(form.FindField("inputs")!.Matched);
        Assert.False(form.FindField("inputs")!.IsMatchedList(false));
        Assert.False(input.FindField("name")!.MatchedInvariant);
        Assert.False(input.FindField("name")!.IsItemInvariant(true));
        Assert.False(schema.Objects.Single(o => o.Name == "Choice").FindField("key")!.MatchedInvariant);
    }

    [Fact]
    public void An_older_host_following_the_applied_model_joins_the_new_members()
    {
        var older = Schema(matched: false, invariant: false, objectInvariant: false, hash: "sha256:older");
        var newer = Schema(matched: true, invariant: true, objectInvariant: true, hash: "sha256:newer");
        var history = new SchemaHistory(SchemaHistory.Fold(new SchemaHistoryData(), older, newer, 2), new Dictionary<string, int>());
        var copy = older.With(history);
        newer.AttachHistory(history);
        copy.Follow(newer, SchemaPlanner.Plan(copy, newer));

        var form = copy.FindType("form")!;
        Assert.True(form.FindField("inputs")!.Matched);
        Assert.True(form.FindField("inputs")!.IsMatchedList(false));
        Assert.True(copy.FindType("input")!.FindField("name")!.MatchedInvariant);
        Assert.True(copy.Objects.Single(o => o.Name == "Choice").FindField("key")!.MatchedInvariant);
        // The host's own model stays unchanged.
        Assert.False(older.FindType("form")!.FindField("inputs")!.Matched);
    }

    [Fact]
    public void The_schema_history_keeps_the_new_members_of_a_removed_component_type()
    {
        var older = Schema(matched: true, invariant: true, objectInvariant: true, hash: "sha256:older");
        var manifest = System.Text.Json.Nodes.JsonNode.Parse(older.Json)!.AsObject();
        manifest["hash"] = "sha256:newer";
        var types = manifest["types"]!.AsArray();
        var formFields = types.Single(t => (string?)t!["key"] == "form")!["fields"]!.AsArray();
        foreach (var key in new[] { "inputs", "extra", "body" })
        {
            formFields.Remove(formFields.Single(f => (string?)f!["key"] == key)!);
        }
        types.Remove(types.Single(t => (string?)t!["key"] == "input")!);
        var newer = ContentSchema.Parse(manifest.ToJsonString());

        var history = SchemaHistory.Fold(new SchemaHistoryData(), older, newer, 2);
        var serialized = SchemaHistory.Parse(new SchemaHistory(history, new Dictionary<string, int>()).Serialize());

        var removed = serialized.Removed!["input"];
        Assert.True(removed.Fields.Single(f => f.Key == "name").MatchedInvariant);
        Assert.False(removed.Fields.Single(f => f.Key == "label").MatchedInvariant);
    }

    private static JsonObject ManifestOf(bool matched, bool invariant, bool objectInvariant, string hash)
    {
        var manifest = System.Text.Json.Nodes.JsonNode.Parse(Schema(matched, invariant, objectInvariant).Json)!.AsObject();
        manifest["hash"] = hash;
        return manifest;
    }

    private static void AddShared(JsonObject manifest, bool matchedInvariant)
    {
        JsonObject Field(string key, bool localized, bool itemInvariant = false)
        {
            var field = new JsonObject
            {
                ["key"] = key, ["kind"] = "text", ["format"] = null, ["required"] = false, ["nullable"] = true, ["localized"] = localized,
                ["default"] = null, ["constraints"] = new JsonObject(), ["builtIn"] = false,
            };
            if (itemInvariant)
            {
                field["matchedInvariant"] = true;
            }
            return field;
        }

        manifest["types"]!.AsArray().Add(new JsonObject
        {
            ["key"] = "shared", ["name"] = "Shared", ["kind"] = "component", ["localized"] = true,
            ["titleField"] = null, ["route"] = null, ["standalone"] = true,
            ["fields"] = new JsonArray(Field("code", localized: false, matchedInvariant), Field("label", localized: true)),
        });
    }

    private static JsonObject FormField(JsonObject manifest, string key) =>
        (JsonObject)manifest["types"]!.AsArray().Single(t => (string?)t!["key"] == "form")!["fields"]!.AsArray().Single(f => (string?)f!["key"] == key)!;

    private static JsonObject AddFormField(JsonObject manifest, JsonObject field)
    {
        var clone = (JsonObject)field.DeepClone();
        manifest["types"]!.AsArray().Single(t => (string?)t!["key"] == "form")!["fields"]!.AsArray().Add(clone);
        return clone;
    }

    [Fact]
    public void A_new_matched_field_over_an_existing_component_with_invariant_fields_is_allowed()
    {
        var older = ManifestOf(matched: false, invariant: false, objectInvariant: false, "sha256:older");
        AddShared(older, matchedInvariant: false);
        var newer = ManifestOf(matched: false, invariant: false, objectInvariant: false, "sha256:newer");
        AddShared(newer, matchedInvariant: true);
        var added = AddFormField(newer, FormField(older, "extra"));
        added["key"] = "newInputs";
        added["components"] = new System.Text.Json.Nodes.JsonArray("shared");
        added["matched"] = true;

        var plan = SchemaPlanner.Plan(ContentSchema.Parse(older.ToJsonString()), ContentSchema.Parse(newer.ToJsonString()));

        Assert.DoesNotContain(plan.Steps, s => !s.Supported);
        Assert.True(plan.CanApply);
        var step = Assert.Single(plan.Steps, s => s.Type == "shared" && s.Field == "code");
        Assert.Equal(SchemaStepKind.AlterField, step.Kind);
        Assert.True(step.ConsumerSafe);
        Assert.Contains("newInputs", plan.Steps.Select(s => s.Field));
    }

    [Fact]
    public void A_component_type_newly_allowed_in_an_existing_matched_list_is_allowed()
    {
        var older = ManifestOf(matched: true, invariant: false, objectInvariant: false, "sha256:older");
        AddShared(older, matchedInvariant: false);
        var newer = ManifestOf(matched: true, invariant: false, objectInvariant: false, "sha256:newer");
        AddShared(newer, matchedInvariant: true);
        FormField(newer, "inputs")["components"] = new System.Text.Json.Nodes.JsonArray("input", "shared");

        var plan = SchemaPlanner.Plan(ContentSchema.Parse(older.ToJsonString()), ContentSchema.Parse(newer.ToJsonString()));

        Assert.DoesNotContain(plan.Steps, s => !s.Supported);
        Assert.True(plan.CanApply);
        var step = Assert.Single(plan.Steps, s => s.Type == "shared" && s.Field == "code");
        Assert.Equal(SchemaStepKind.AlterField, step.Kind);
        Assert.True(step.ConsumerSafe);
    }

    [Fact]
    public void Adding_invariance_to_a_component_field_inside_an_existing_matched_list_is_refused_directly_and_nested()
    {
        var older = ContentSchema.Parse(ManifestOf(matched: true, invariant: false, objectInvariant: false, "sha256:older").ToJsonString());
        var newer = ContentSchema.Parse(ManifestOf(matched: true, invariant: true, objectInvariant: false, "sha256:newer").ToJsonString());

        var plan = SchemaPlanner.Plan(older, newer);

        Assert.False(plan.CanApply);
        var direct = Assert.Single(plan.Steps, s => s.Type == "input" && s.Field == "name");
        Assert.Equal(SchemaStepKind.Unsupported, direct.Kind);
        Assert.False(direct.Supported);
        Assert.Equal("Take [Invariant] away again, or put it on a new field and move the content there, since turning it on for a list with content isn't possible yet.", direct.UnsupportedHint);
        var nested = Assert.Single(plan.Steps, s => s.Type == "option" && s.Field == "value");
        Assert.Equal(SchemaStepKind.Unsupported, nested.Kind);
        Assert.False(nested.Supported);
    }

    [Fact]
    public void Adding_invariance_to_a_component_field_held_only_by_ordinary_lists_is_allowed()
    {
        var older = ContentSchema.Parse(ManifestOf(matched: false, invariant: false, objectInvariant: false, "sha256:older").ToJsonString());
        var newer = ContentSchema.Parse(ManifestOf(matched: false, invariant: true, objectInvariant: false, "sha256:newer").ToJsonString());

        var plan = SchemaPlanner.Plan(older, newer);

        Assert.DoesNotContain(plan.Steps, s => !s.Supported);
        Assert.True(plan.CanApply);
        var step = Assert.Single(plan.Steps, s => s.Type == "input" && s.Field == "name");
        Assert.Equal(SchemaStepKind.AlterField, step.Kind);
        Assert.True(step.ConsumerSafe);
    }

    [Fact]
    public void The_plan_turns_matched_and_item_invariance_off_with_safe_steps()
    {
        var older = ContentSchema.Parse(ManifestOf(matched: true, invariant: true, objectInvariant: true, "sha256:older").ToJsonString());
        var newer = ContentSchema.Parse(ManifestOf(matched: false, invariant: false, objectInvariant: false, "sha256:newer").ToJsonString());

        var off = SchemaPlanner.Plan(older, newer);

        Assert.All(off.Steps, s => Assert.True(s.Supported));
        Assert.True(off.CanApply);
        var unmatched = Assert.Single(off.Steps, s => s.Type == "form" && s.Field == "inputs");
        Assert.Equal(SchemaStepKind.AlterField, unmatched.Kind);
        Assert.True(unmatched.ConsumerSafe);
        Assert.True(unmatched.ExpandCompatible);
        Assert.Contains("Stop keeping the items of 'form.inputs' matched", unmatched.Description, StringComparison.Ordinal);
        var mutable = Assert.Single(off.Steps, s => s.Type == "input" && s.Field == "name");
        Assert.Equal(SchemaStepKind.AlterField, mutable.Kind);
        Assert.True(mutable.ConsumerSafe);
        var objectMutable = Assert.Single(off.Steps, s => s.Object == "Choice" && s.Field == "key");
        Assert.Equal(SchemaStepKind.AlterField, objectMutable.Kind);
        Assert.True(objectMutable.ConsumerSafe);
    }

    [Fact]
    public void Turning_matched_on_for_an_existing_field_is_refused()
    {
        var older = ContentSchema.Parse(ManifestOf(matched: false, invariant: false, objectInvariant: false, "sha256:older").ToJsonString());
        var newer = ContentSchema.Parse(ManifestOf(matched: true, invariant: false, objectInvariant: false, "sha256:newer").ToJsonString());

        var on = SchemaPlanner.Plan(older, newer);

        var matched = Assert.Single(on.Steps, s => s.Type == "form" && s.Field == "inputs");
        Assert.Equal(SchemaStepKind.Unsupported, matched.Kind);
        Assert.False(matched.Supported);
        Assert.Contains("Turn on [Matched] for 'form.inputs'", matched.Description, StringComparison.Ordinal);
        Assert.Contains("entries.alignList", matched.Description, StringComparison.Ordinal);
        Assert.Equal("Take [Matched] away again, or put it on a new field and move the content there, since turning it on for a list with content isn't possible yet.", matched.UnsupportedHint);
        Assert.False(on.CanApply);
    }
}
