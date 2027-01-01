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
        Assert.False(options.IsMatchedList(MatchedContext.MatchedItem));
        Assert.False(options.IsMatchedList(MatchedContext.Invariant));
        Assert.True(option.FindField("value")!.IsItemInvariant(MatchedContext.Invariant));

        Assert.True(choices.IsItemInvariant(MatchedContext.MatchedItem));
        Assert.Equal(MatchedContext.Invariant, choices.ChildContext(MatchedContext.MatchedItem));
        Assert.True(choiceText.IsItemInvariant(MatchedContext.Invariant));
        Assert.True(choice.FindField("key")!.IsItemInvariant(MatchedContext.Invariant));
        Assert.False(choices.IsMatchedList(MatchedContext.MatchedItem));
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
    public void A_field_replaced_inside_a_matched_item_starts_empty_for_invariance()
    {
        var older = ManifestOf(matched: true, invariant: false, objectInvariant: false, "sha256:older");
        var newer = ManifestOf(matched: true, invariant: false, objectInvariant: false, "sha256:newer");
        var input = newer["types"]!.AsArray().Single(t => (string?)t!["key"] == "input")!;
        var fields = input["fields"]!.AsArray();
        var fresh = (JsonObject)TypeField(newer, "input", "options").DeepClone();
        fields.Remove(fields.Single(f => (string?)f!["key"] == "options")!);
        fresh["key"] = "fresh";
        fields.Add(fresh);
        TypeField(newer, "option", "value")["matchedInvariant"] = true;

        var plan = SchemaPlanner.Plan(ContentSchema.Parse(older.ToJsonString()), ContentSchema.Parse(newer.ToJsonString()));

        Assert.All(plan.Steps, s => Assert.True(s.Supported));
        var step = Assert.Single(plan.Steps, s => s.Type == "option" && s.Field == "value");
        Assert.Equal(SchemaStepKind.AlterField, step.Kind);
        Assert.True(step.ConsumerSafe);
    }

    [Fact]
    public void A_plain_object_list_replaced_inside_a_matched_item_is_allowed_when_an_ordinary_list_still_holds_it()
    {
        var older = ManifestOf(matched: true, invariant: false, objectInvariant: false, "sha256:older");
        var newer = ManifestOf(matched: true, invariant: false, objectInvariant: false, "sha256:newer");
        foreach (var manifest in new[] { older, newer })
        {
            var other = (JsonObject)TypeField(manifest, "input", "choices").DeepClone();
            other["key"] = "otherChoices";
            manifest["types"]!.AsArray().Single(t => (string?)t!["key"] == "form")!["fields"]!.AsArray().Add(other);
        }
        var input = newer["types"]!.AsArray().Single(t => (string?)t!["key"] == "input")!;
        var fields = input["fields"]!.AsArray();
        var fresh = (JsonObject)TypeField(newer, "input", "choices").DeepClone();
        fields.Remove(fields.Single(f => (string?)f!["key"] == "choices")!);
        fresh["key"] = "fresh";
        fields.Add(fresh);
        newer["objects"]!.AsArray().Single(o => (string?)o!["name"] == "Choice")!["fields"]!.AsArray().Single(f => (string?)f!["key"] == "key")!["matchedInvariant"] = true;

        var plan = SchemaPlanner.Plan(ContentSchema.Parse(older.ToJsonString()), ContentSchema.Parse(newer.ToJsonString()));

        Assert.All(plan.Steps, s => Assert.True(s.Supported));
        var step = Assert.Single(plan.Steps, s => s.Object == "Choice" && s.Field == "key");
        Assert.Equal(SchemaStepKind.AlterField, step.Kind);
        Assert.True(step.ConsumerSafe);
    }

    [Fact]
    public void Renaming_the_matched_list_type_component_and_field_at_once_checks_the_matched_list()
    {
        var older = ManifestOf(matched: true, invariant: false, objectInvariant: false, "sha256:older");
        var newer = ManifestOf(matched: true, invariant: false, objectInvariant: false, "sha256:newer");
        var types = newer["types"]!.AsArray();
        var form = types.Single(t => (string?)t!["key"] == "form")!;
        form["key"] = "form2";
        form["renamedFrom"] = new JsonArray("form");
        var formFields = form["fields"]!.AsArray();
        var inputs = (JsonObject)formFields.Single(f => (string?)f!["key"] == "inputs")!;
        inputs["key"] = "inputs2";
        inputs["renamedFrom"] = new JsonArray("inputs");
        inputs["components"] = new JsonArray("input2");
        foreach (var key in new[] { "extra", "body" })
        {
            formFields.Single(f => (string?)f!["key"] == key)!["components"] = new JsonArray("input2");
        }
        var input = types.Single(t => (string?)t!["key"] == "input")!;
        input["key"] = "input2";
        input["renamedFrom"] = new JsonArray("input");
        var name = (JsonObject)TypeField(newer, "input2", "name");
        name["key"] = "name2";
        name["renamedFrom"] = new JsonArray("name");
        name["matchedInvariant"] = true;

        var plan = SchemaPlanner.Plan(ContentSchema.Parse(older.ToJsonString()), ContentSchema.Parse(newer.ToJsonString()));

        var step = Assert.Single(plan.Steps, s => s.Type == "input2" && s.Field == "name2" && s.Check == SchemaCheck.MatchedList);
        Assert.Equal(SchemaStepKind.AlterField, step.Kind);
        Assert.True(step.Supported);
        Assert.Contains("entries.alignList", step.UnsupportedHint, StringComparison.Ordinal);
    }

    [Fact]
    public void Replacing_one_of_two_matched_lists_checks_the_matched_list_when_the_other_stays()
    {
        var older = ManifestOf(matched: true, invariant: false, objectInvariant: false, "sha256:older");
        var newer = ManifestOf(matched: true, invariant: false, objectInvariant: false, "sha256:newer");
        foreach (var manifest in new[] { older, newer })
        {
            var second = (JsonObject)FormField(manifest, "inputs").DeepClone();
            second["key"] = "inputs2";
            manifest["types"]!.AsArray().Single(t => (string?)t!["key"] == "form")!["fields"]!.AsArray().Add(second);
        }
        var form = newer["types"]!.AsArray().Single(t => (string?)t!["key"] == "form")!;
        var fields = form["fields"]!.AsArray();
        var replaced = (JsonObject)FormField(newer, "inputs").DeepClone();
        fields.Remove(fields.Single(f => (string?)f!["key"] == "inputs")!);
        replaced["key"] = "replaced";
        fields.Add(replaced);
        TypeField(newer, "input", "name")["matchedInvariant"] = true;

        var plan = SchemaPlanner.Plan(ContentSchema.Parse(older.ToJsonString()), ContentSchema.Parse(newer.ToJsonString()));

        var step = Assert.Single(plan.Steps, s => s.Type == "input" && s.Field == "name");
        Assert.Equal(SchemaStepKind.AlterField, step.Kind);
        Assert.Equal(SchemaCheck.MatchedList, step.Check);
        Assert.True(step.Supported);
        Assert.Contains("entries.alignList", step.UnsupportedHint, StringComparison.Ordinal);
    }

    [Fact]
    public void Every_site_matched_list_hint_suggests_a_change_that_plans_as_allowed()
    {
        static void AllSupported(SchemaPlan plan)
        {
            Assert.All(plan.Steps, s => Assert.True(s.Supported));
        }

        // Align each entry's languages with entries.alignList, or put [Matched] on a new field.
        var older = ManifestOf(matched: false, invariant: false, objectInvariant: false, "sha256:older");
        var newer = ManifestOf(matched: true, invariant: false, objectInvariant: false, "sha256:newer");
        var matchedStep = Assert.Single(SchemaPlanner.Plan(ContentSchema.Parse(older.ToJsonString()), ContentSchema.Parse(newer.ToJsonString())).Steps,
            s => s.Type == "form" && s.Field == "inputs");
        Assert.True(matchedStep.Supported);
        Assert.Equal(SchemaCheck.MatchedList, matchedStep.Check);
        Assert.Contains("entries.alignList", matchedStep.UnsupportedHint, StringComparison.Ordinal);
        AllSupported(SchemaPlanner.Plan(ContentSchema.Parse(newer.ToJsonString()), ContentSchema.Parse(older.ToJsonString())));
        var withNewMatched = ManifestOf(matched: false, invariant: false, objectInvariant: false, "sha256:newer");
        var newMatched = AddFormField(withNewMatched, FormField(withNewMatched, "inputs"));
        newMatched["key"] = "newInputs";
        newMatched["matched"] = true;
        AllSupported(SchemaPlanner.Plan(ContentSchema.Parse(older.ToJsonString()), ContentSchema.Parse(withNewMatched.ToJsonString())));

        // A field that becomes localized and matched in one deploy: leave it invariant, or put it on a new field.
        var invariantField = ManifestOf(matched: false, invariant: false, objectInvariant: false, "sha256:older");
        FormField(invariantField, "inputs")["localized"] = false;
        FormField(invariantField, "inputs").Remove("matched");
        var localizedAndMatched = ManifestOf(matched: true, invariant: false, objectInvariant: false, "sha256:newer");
        var oneStep = Assert.Single(SchemaPlanner.Plan(ContentSchema.Parse(invariantField.ToJsonString()), ContentSchema.Parse(localizedAndMatched.ToJsonString())).Steps,
            s => s.Type == "form" && s.Field == "inputs" && !s.Supported);
        Assert.StartsWith("Leave the field invariant, or put [Matched] on a new field", oneStep.UnsupportedHint, StringComparison.Ordinal);
        Assert.DoesNotContain("in the next", oneStep.UnsupportedHint, StringComparison.Ordinal);
        Assert.DoesNotContain("localized first", oneStep.UnsupportedHint, StringComparison.Ordinal);
        var keptInvariant = ManifestOf(matched: false, invariant: false, objectInvariant: false, "sha256:kept");
        FormField(keptInvariant, "inputs")["localized"] = false;
        FormField(keptInvariant, "inputs").Remove("matched");
        AllSupported(SchemaPlanner.Plan(ContentSchema.Parse(invariantField.ToJsonString()), ContentSchema.Parse(keptInvariant.ToJsonString())));
        var newField = ManifestOf(matched: false, invariant: false, objectInvariant: false, "sha256:newer");
        FormField(newField, "inputs")["localized"] = false;
        FormField(newField, "inputs").Remove("matched");
        var fresh = AddFormField(newField, FormField(newField, "inputs"));
        fresh["key"] = "freshInputs";
        fresh["localized"] = true;
        fresh["matched"] = true;
        AllSupported(SchemaPlanner.Plan(ContentSchema.Parse(invariantField.ToJsonString()), ContentSchema.Parse(newField.ToJsonString())));

        // Align each entry's languages with entries.alignList, or put [Invariant] on a new field.
        var withoutInvariant = ManifestOf(matched: true, invariant: false, objectInvariant: false, "sha256:older");
        var withInvariant = ManifestOf(matched: true, invariant: true, objectInvariant: false, "sha256:newer");
        var invariantStep = Assert.Single(SchemaPlanner.Plan(ContentSchema.Parse(withoutInvariant.ToJsonString()), ContentSchema.Parse(withInvariant.ToJsonString())).Steps,
            s => s.Type == "input" && s.Field == "name");
        Assert.True(invariantStep.Supported);
        Assert.Equal(SchemaCheck.MatchedList, invariantStep.Check);
        Assert.Contains("entries.alignList", invariantStep.UnsupportedHint, StringComparison.Ordinal);
        AllSupported(SchemaPlanner.Plan(ContentSchema.Parse(withInvariant.ToJsonString()), ContentSchema.Parse(withoutInvariant.ToJsonString())));
        var freshInvariant = ManifestOf(matched: true, invariant: false, objectInvariant: false, "sha256:newer");
        freshInvariant["types"]!.AsArray().Single(t => (string?)t!["key"] == "input")!["fields"]!.AsArray().Add(new JsonObject
        {
            ["key"] = "fresh", ["kind"] = "text", ["format"] = null, ["required"] = false, ["nullable"] = true,
            ["localized"] = false, ["matchedInvariant"] = true, ["default"] = null, ["constraints"] = new JsonObject(), ["builtIn"] = false,
        });
        AllSupported(SchemaPlanner.Plan(ContentSchema.Parse(withoutInvariant.ToJsonString()), ContentSchema.Parse(freshInvariant.ToJsonString())));
    }

    [Fact]
    public void Every_package_matched_list_hint_suggests_a_change_that_plans_as_allowed()
    {
        static void AllSupported(SchemaPlan plan) => Assert.All(plan.Steps, s => Assert.True(s.Supported));

        // Align each entry's languages with entries.alignList, then apply again, or go back to the package's earlier version.
        var older = ManifestOf(matched: false, invariant: false, objectInvariant: false, "sha256:older");
        var newer = ManifestOf(matched: true, invariant: false, objectInvariant: false, "sha256:newer");
        var matched = SchemaPlanner.Plan(ContentSchema.Parse(older.ToJsonString()),
            ContentSchema.Parse(newer.ToJsonString(), new HashSet<string> { "form" }, null));
        var step = Assert.Single(matched.Steps, s => s.Type == "form" && s.Field == "inputs");
        Assert.True(step.Supported);
        Assert.Equal(SchemaCheck.MatchedList, step.Check);
        Assert.Contains("Align each entry's languages with entries.alignList", step.UnsupportedHint, StringComparison.Ordinal);
        Assert.Contains("schema check", step.UnsupportedHint, StringComparison.Ordinal);
        Assert.Contains("go back to the package's earlier version", step.UnsupportedHint, StringComparison.Ordinal);
        AllSupported(SchemaPlanner.Plan(ContentSchema.Parse(newer.ToJsonString()), ContentSchema.Parse(older.ToJsonString())));
        var withSiteField = ManifestOf(matched: false, invariant: false, objectInvariant: false, "sha256:newer");
        withSiteField["types"]!.AsArray().Add(new JsonObject
        {
            ["key"] = "siteForm", ["name"] = "SiteForm", ["kind"] = "entry", ["localized"] = true, ["titleField"] = "title", ["route"] = null,
            ["fields"] = new JsonArray(
                new JsonObject { ["key"] = "title", ["kind"] = "text", ["format"] = null, ["required"] = true, ["nullable"] = false, ["localized"] = true, ["default"] = null, ["constraints"] = new JsonObject(), ["builtIn"] = false },
                new JsonObject { ["key"] = "inputs", ["kind"] = "components", ["format"] = null, ["required"] = false, ["nullable"] = false, ["localized"] = true, ["matched"] = true, ["default"] = new JsonArray(), ["constraints"] = new JsonObject(), ["builtIn"] = false, ["components"] = new JsonArray("input") }),
        });
        AllSupported(SchemaPlanner.Plan(ContentSchema.Parse(older.ToJsonString(), new HashSet<string> { "form" }, null),
            ContentSchema.Parse(withSiteField.ToJsonString(), new HashSet<string> { "form" }, null)));

        // A field that becomes localized and matched in one deploy: the package hint also just says to go back.
        var invariantPackage = ManifestOf(matched: false, invariant: false, objectInvariant: false, "sha256:older");
        FormField(invariantPackage, "inputs")["localized"] = false;
        FormField(invariantPackage, "inputs").Remove("matched");
        var localizedPackage = ManifestOf(matched: true, invariant: false, objectInvariant: false, "sha256:newer");
        var oneStep = Assert.Single(SchemaPlanner.Plan(ContentSchema.Parse(invariantPackage.ToJsonString()),
            ContentSchema.Parse(localizedPackage.ToJsonString(), new HashSet<string> { "form" }, null)).Steps, s => s.Type == "form" && s.Field == "inputs" && !s.Supported);
        Assert.Contains("Go back to the package's earlier version (leaving the field invariant)", oneStep.UnsupportedHint, StringComparison.Ordinal);
        Assert.DoesNotContain("in the next", oneStep.UnsupportedHint, StringComparison.Ordinal);
        AllSupported(SchemaPlanner.Plan(ContentSchema.Parse(invariantPackage.ToJsonString()),
            ContentSchema.Parse(invariantPackage.ToJsonString(), new HashSet<string> { "form" }, null)));

        // Align each entry's languages with entries.alignList for item invariance, then apply again, or go back to the package's earlier version.
        var withoutInvariant = ManifestOf(matched: true, invariant: false, objectInvariant: false, "sha256:older");
        var withInvariant = ManifestOf(matched: true, invariant: true, objectInvariant: false, "sha256:newer");
        var invariantStep = Assert.Single(SchemaPlanner.Plan(ContentSchema.Parse(withoutInvariant.ToJsonString()),
            ContentSchema.Parse(withInvariant.ToJsonString(), new HashSet<string> { "input" }, null)).Steps, s => s.Type == "input" && s.Field == "name");
        Assert.True(invariantStep.Supported);
        Assert.Equal(SchemaCheck.MatchedList, invariantStep.Check);
        Assert.Contains("Align each entry's languages with entries.alignList", invariantStep.UnsupportedHint, StringComparison.Ordinal);
        Assert.Contains("go back to the package's earlier version", invariantStep.UnsupportedHint, StringComparison.Ordinal);
        AllSupported(SchemaPlanner.Plan(ContentSchema.Parse(withInvariant.ToJsonString()), ContentSchema.Parse(withoutInvariant.ToJsonString())));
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
    public void A_matched_list_step_from_a_package_suggests_aligning_or_going_back_to_the_packages_earlier_version()
    {
        var older = ContentSchema.Parse(ManifestOf(matched: false, invariant: false, objectInvariant: false, "sha256:older").ToJsonString());
        var newer = ContentSchema.Parse(ManifestOf(matched: true, invariant: false, objectInvariant: false, "sha256:newer").ToJsonString(),
            new HashSet<string> { "form" }, null);

        var plan = SchemaPlanner.Plan(older, newer);

        var step = Assert.Single(plan.Steps, s => s.Type == "form" && s.Field == "inputs");
        Assert.Equal(SchemaStepKind.AlterField, step.Kind);
        Assert.Equal(SchemaCheck.MatchedList, step.Check);
        Assert.Contains("entries.alignList", step.UnsupportedHint, StringComparison.Ordinal);
        Assert.Contains("package's earlier version", step.UnsupportedHint, StringComparison.Ordinal);
    }

    [Fact]
    public void Adding_invariance_to_a_component_field_inside_an_existing_matched_list_checks_the_matched_list_directly_and_nested()
    {
        var older = ContentSchema.Parse(ManifestOf(matched: true, invariant: false, objectInvariant: false, "sha256:older").ToJsonString());
        var newer = ContentSchema.Parse(ManifestOf(matched: true, invariant: true, objectInvariant: false, "sha256:newer").ToJsonString());

        var plan = SchemaPlanner.Plan(older, newer);

        var direct = Assert.Single(plan.Steps, s => s.Type == "input" && s.Field == "name");
        Assert.Equal(SchemaStepKind.AlterField, direct.Kind);
        Assert.Equal(SchemaCheck.MatchedList, direct.Check);
        Assert.True(direct.Supported);
        Assert.Contains("entries.alignList", direct.UnsupportedHint, StringComparison.Ordinal);
        var nested = Assert.Single(plan.Steps, s => s.Type == "option" && s.Field == "value");
        Assert.Equal(SchemaStepKind.AlterField, nested.Kind);
        Assert.Equal(SchemaCheck.MatchedList, nested.Check);
        Assert.True(nested.Supported);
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
    public void Turning_matched_on_for_an_existing_field_checks_the_entries_languages()
    {
        var older = ContentSchema.Parse(ManifestOf(matched: false, invariant: false, objectInvariant: false, "sha256:older").ToJsonString());
        var newer = ContentSchema.Parse(ManifestOf(matched: true, invariant: false, objectInvariant: false, "sha256:newer").ToJsonString());

        var on = SchemaPlanner.Plan(older, newer);

        var matched = Assert.Single(on.Steps, s => s.Type == "form" && s.Field == "inputs");
        Assert.Equal(SchemaStepKind.AlterField, matched.Kind);
        Assert.Equal(SchemaCheck.MatchedList, matched.Check);
        Assert.True(matched.Supported);
        Assert.Equal([("form", "inputs")], matched.MatchedLists);
        Assert.Contains("Turn on [Matched] for 'form.inputs'", matched.Description, StringComparison.Ordinal);
        Assert.Contains("entries.alignList", matched.Description, StringComparison.Ordinal);
        Assert.Contains("entries.alignList", matched.UnsupportedHint, StringComparison.Ordinal);
        Assert.True(on.CanApply);
    }
}
