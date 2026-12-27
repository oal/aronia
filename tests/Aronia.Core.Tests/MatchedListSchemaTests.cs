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
        Assert.True(inputs.IsMatchedList(MatchedContext.Entry));
        Assert.False(extra.IsMatchedList(MatchedContext.Entry));
        // A matched list's values are inside a matched item; rich text starts an embedded context.
        Assert.Equal(MatchedContext.MatchedItem, inputs.ChildContext(MatchedContext.Entry));
        Assert.Equal(MatchedContext.Embedded, body.ChildContext(MatchedContext.Entry));

        Assert.True(name.MatchedInvariant);
        Assert.True(name.IsItemInvariant(MatchedContext.MatchedItem));
        Assert.False(name.IsItemInvariant(MatchedContext.Embedded));
        Assert.False(label.IsItemInvariant(MatchedContext.MatchedItem));

        // Nested component lists and list-of-object fields inside a matched item are matched too; outside it they are not unless marked.
        Assert.True(options.IsMatchedList(MatchedContext.MatchedItem));
        Assert.False(options.IsMatchedList(MatchedContext.Entry));
        Assert.False(options.IsMatchedList(MatchedContext.Embedded));
        Assert.True(choices.IsMatchedList(MatchedContext.MatchedItem));
        Assert.False(choices.IsMatchedList(MatchedContext.Entry));
        Assert.False(choices.IsMatchedList(MatchedContext.Embedded));
        Assert.Equal(MatchedContext.MatchedItem, choices.ChildContext(MatchedContext.MatchedItem));

        // A plain object item field is invariant in its matched list's items.
        Assert.True(key.MatchedInvariant);
        Assert.True(key.IsItemInvariant(MatchedContext.MatchedItem));
        Assert.False(key.IsItemInvariant(MatchedContext.Embedded));
        Assert.True(value.IsItemInvariant(MatchedContext.MatchedItem));
    }

    [Fact]
    public void A_standalone_components_matched_list_counts_only_on_its_own_entries()
    {
        var manifest = ManifestOf(matched: false, invariant: true, objectInvariant: false, "sha256:test");
        var form = manifest["types"]!.AsArray().Single(t => (string?)t!["key"] == "form")!;
        var fields = form["fields"]!.AsArray();
        JsonObject Field(string key, string kind, bool localized, bool matched = false, string? components = null)
        {
            var field = new JsonObject
            {
                ["key"] = key, ["kind"] = kind, ["format"] = null, ["required"] = false, ["nullable"] = kind == "component",
                ["localized"] = localized, ["default"] = kind == "components" ? new JsonArray() : null,
                ["constraints"] = new JsonObject(), ["builtIn"] = false,
            };
            if (matched)
            {
                field["matched"] = true;
            }
            if (components is not null)
            {
                field["components"] = new JsonArray(components);
            }
            return field;
        }
        fields.Add(Field("single", "component", localized: true, components: "shared"));
        fields.Add(Field("ordinary", "components", localized: true, components: "shared"));
        fields.Add(Field("rich", "richText", localized: true, components: "shared"));
        var shared = new JsonObject
        {
            ["key"] = "shared", ["name"] = "Shared", ["kind"] = "component", ["localized"] = true,
            ["titleField"] = null, ["route"] = null, ["standalone"] = true,
            ["fields"] = new JsonArray(Field("rows", "components", localized: true, matched: true, components: "input"), Field("label", "text", localized: true)),
        };
        manifest["types"]!.AsArray().Add(shared);
        var schema = ContentSchema.Parse(manifest.ToJsonString());
        var sharedType = schema.FindType("shared")!;
        var rows = sharedType.FindField("rows")!;
        var inputName = schema.FindType("input")!.FindField("name")!;
        var entry = schema.FindType("form")!;

        Assert.True(rows.IsMatchedList(MatchedContext.Entry));
        Assert.Equal(MatchedContext.MatchedItem, rows.ChildContext(MatchedContext.Entry));
        foreach (var field in new[] { entry.FindField("single")!, entry.FindField("ordinary")!, entry.FindField("rich")! })
        {
            Assert.Equal(MatchedContext.Embedded, field.ChildContext(MatchedContext.Entry));
        }
        Assert.False(rows.IsMatchedList(MatchedContext.Embedded));
        Assert.Equal(MatchedContext.Embedded, rows.ChildContext(MatchedContext.Embedded));
        Assert.False(inputName.IsItemInvariant(MatchedContext.Embedded));
        Assert.True(rows.IsMatchedList(MatchedContext.MatchedItem));
        Assert.True(inputName.IsItemInvariant(MatchedContext.MatchedItem));
    }

    [Fact]
    public void An_invariant_item_value_makes_everything_wrapped_in_it_invariant()
    {
        var manifest = ManifestOf(matched: true, invariant: false, objectInvariant: false, "sha256:test");
        var input = manifest["types"]!.AsArray().Single(t => (string?)t!["key"] == "input")!;
        var fields = input["fields"]!.AsArray();
        fields.Single(f => (string?)f!["key"] == "name")!["matchedInvariant"] = true;
        fields.Single(f => (string?)f!["key"] == "options")!["matchedInvariant"] = true;
        fields.Single(f => (string?)f!["key"] == "choices")!["matchedInvariant"] = true;
        fields.Add(new JsonObject
        {
            ["key"] = "detail", ["kind"] = "component", ["format"] = null, ["required"] = false, ["nullable"] = true,
            ["localized"] = false, ["matchedInvariant"] = true, ["default"] = null, ["constraints"] = new JsonObject(),
            ["builtIn"] = false, ["components"] = new JsonArray("option"),
        });
        var schema = ContentSchema.Parse(manifest.ToJsonString());
        var inputType = schema.FindType("input")!;
        var option = schema.FindType("option")!;
        var choice = schema.Objects.Single(o => o.Name == "Choice");
        var detail = inputType.FindField("detail")!;
        var options = inputType.FindField("options")!;
        var choices = inputType.FindField("choices")!;
        var optionText = option.FindField("text")!;
        var choiceText = choice.FindField("text")!;

        Assert.True(detail.IsItemInvariant(MatchedContext.MatchedItem));
        Assert.Equal(MatchedContext.Invariant, detail.ChildContext(MatchedContext.MatchedItem));
        Assert.True(optionText.IsItemInvariant(MatchedContext.Invariant));
        Assert.False(optionText.IsItemInvariant(MatchedContext.MatchedItem));
        Assert.Equal(MatchedContext.Invariant, optionText.ChildContext(MatchedContext.Invariant));

        Assert.True(options.IsItemInvariant(MatchedContext.MatchedItem));
        Assert.Equal(MatchedContext.Invariant, options.ChildContext(MatchedContext.MatchedItem));
        Assert.False(options.IsMatchedList(MatchedContext.Invariant));
        Assert.True(option.FindField("value")!.IsItemInvariant(MatchedContext.Invariant));

        Assert.True(choices.IsItemInvariant(MatchedContext.MatchedItem));
        Assert.Equal(MatchedContext.Invariant, choices.ChildContext(MatchedContext.MatchedItem));
        Assert.True(choiceText.IsItemInvariant(MatchedContext.Invariant));
        Assert.True(choice.FindField("key")!.IsItemInvariant(MatchedContext.Invariant));
        Assert.False(choices.IsMatchedList(MatchedContext.Invariant));
    }

    [Fact]
    public void A_manifest_without_the_new_members_reads_as_before()
    {
        var schema = Schema(matched: false, invariant: false, objectInvariant: false);
        var form = schema.FindType("form")!;
        var input = schema.FindType("input")!;
        Assert.False(form.FindField("inputs")!.Matched);
        Assert.False(form.FindField("inputs")!.IsMatchedList(MatchedContext.Entry));
        Assert.False(input.FindField("name")!.MatchedInvariant);
        Assert.False(input.FindField("name")!.IsItemInvariant(MatchedContext.MatchedItem));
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
        Assert.True(form.FindField("inputs")!.IsMatchedList(MatchedContext.Entry));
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

    private static JsonObject TypeField(JsonObject manifest, string typeKey, string fieldKey) =>
        (JsonObject)manifest["types"]!.AsArray().Single(t => (string?)t!["key"] == typeKey)!["fields"]!.AsArray().Single(f => (string?)f!["key"] == fieldKey)!;

    private static JsonObject FormField(JsonObject manifest, string key) => TypeField(manifest, "form", key);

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
    public void A_reused_plain_object_class_whose_new_field_starts_empty_is_allowed()
    {
        var older = ManifestOf(matched: true, invariant: false, objectInvariant: false, "sha256:older");
        var newer = ManifestOf(matched: true, invariant: false, objectInvariant: false, "sha256:newer");
        var oldFields = (JsonObject)older["types"]!.AsArray().Single(t => (string?)t!["key"] == "input")!["fields"]!.AsArray().Single(f => (string?)f!["key"] == "choices")!.DeepClone();
        var newFields = newer["types"]!.AsArray().Single(t => (string?)t!["key"] == "input")!["fields"]!.AsArray();
        newFields.Remove(newFields.Single(f => (string?)f!["key"] == "choices")!);
        var fresh = (JsonObject)oldFields.DeepClone();
        fresh["key"] = "fresh";
        newFields.Add(fresh);
        newer["objects"]!.AsArray().Single(o => (string?)o!["name"] == "Choice")!["fields"]!.AsArray().Single(f => (string?)f!["key"] == "key")!["matchedInvariant"] = true;

        var plan = SchemaPlanner.Plan(ContentSchema.Parse(older.ToJsonString()), ContentSchema.Parse(newer.ToJsonString()));

        Assert.All(plan.Steps, s => Assert.True(s.Supported));
        var step = Assert.Single(plan.Steps, s => s.Object == "Choice" && s.Field == "key");
        Assert.Equal(SchemaStepKind.AlterField, step.Kind);
        Assert.True(step.ConsumerSafe);
    }

    [Fact]
    public void A_matched_list_replaced_by_a_new_matched_field_is_allowed()
    {
        var older = ManifestOf(matched: true, invariant: false, objectInvariant: false, "sha256:older");
        var newer = ManifestOf(matched: true, invariant: false, objectInvariant: false, "sha256:newer");
        var form = newer["types"]!.AsArray().Single(t => (string?)t!["key"] == "form")!;
        var fields = form["fields"]!.AsArray();
        var oldInputs = (JsonObject)FormField(newer, "inputs").DeepClone();
        fields.Remove(fields.Single(f => (string?)f!["key"] == "inputs")!);
        oldInputs["key"] = "inputs2";
        fields.Add(oldInputs);
        TypeField(newer, "input", "name")["matchedInvariant"] = true;

        var plan = SchemaPlanner.Plan(ContentSchema.Parse(older.ToJsonString()), ContentSchema.Parse(newer.ToJsonString()));

        Assert.All(plan.Steps, s => Assert.True(s.Supported));
        var step = Assert.Single(plan.Steps, s => s.Type == "input" && s.Field == "name");
        Assert.Equal(SchemaStepKind.AlterField, step.Kind);
        Assert.True(step.ConsumerSafe);
    }

    [Fact]
    public void A_field_localized_and_matched_in_one_deploy_says_that_is_not_possible_in_one_step()
    {
        var older = ManifestOf(matched: false, invariant: false, objectInvariant: false, "sha256:older");
        FormField(older, "inputs")["localized"] = false;
        FormField(older, "inputs").Remove("matched");
        var newer = ManifestOf(matched: true, invariant: false, objectInvariant: false, "sha256:newer");

        var plan = SchemaPlanner.Plan(ContentSchema.Parse(older.ToJsonString()), ContentSchema.Parse(newer.ToJsonString()));

        var step = Assert.Single(plan.Steps, s => s.Type == "form" && s.Field == "inputs" && !s.Supported);
        Assert.Contains("isn't possible in one step yet", step.Description, StringComparison.Ordinal);
        Assert.DoesNotContain("existing entries may have different items in each language", step.Description, StringComparison.Ordinal);
        Assert.Contains("can't become localized and matched in one step yet", step.UnsupportedHint, StringComparison.Ordinal);
    }

    [Fact]
    public void A_matched_list_step_from_a_package_tells_the_person_to_go_back_to_the_packages_earlier_version()
    {
        var older = ContentSchema.Parse(ManifestOf(matched: false, invariant: false, objectInvariant: false, "sha256:older").ToJsonString());
        var newer = ContentSchema.Parse(ManifestOf(matched: true, invariant: false, objectInvariant: false, "sha256:newer").ToJsonString(),
            new HashSet<string> { "form" }, null);

        var plan = SchemaPlanner.Plan(older, newer);

        var step = Assert.Single(plan.Steps, s => s.Type == "form" && s.Field == "inputs");
        Assert.Equal(SchemaStepKind.Unsupported, step.Kind);
        Assert.Contains("package's earlier version", step.UnsupportedHint, StringComparison.Ordinal);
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
