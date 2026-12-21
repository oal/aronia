using System.Text.Json.Nodes;
using Aronia.Operations.Schema;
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

    /// <summary>The test manifest with two enums, in every place one can sit; <paramref name="renamed"/> once a member of each is renamed.</summary>
    private static ContentSchema WithEnums(bool renamed, bool ownFields = true)
    {
        static string Field(string key, string rest) =>
            $$"""{ "key": "{{key}}", {{rest}}, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false }""";
        const string Status = "\"kind\": \"enum\", \"enum\": \"Status\"";
        var own = ownFields
            ? $"{Field("status", Status)}, {Field("history", "\"kind\": \"list\", \"item\": { " + Status + " }")}, {Field("tone", "\"kind\": \"enum\", \"enum\": \"Tone\"")}, "
            : "";
        return TestSchemas.With(renamed ? "sha256:newer" : "sha256:older",
            ("""{ "key": "summary",""", $$"""{{own}}{{Field("card", "\"kind\": \"component\", \"components\": [\"card\"]")}}, {{Field("seo", "\"kind\": \"object\", \"object\": \"Seo\"")}}, { "key": "summary","""),
            ("""
                  ]
                }
              ]
            """, $$"""
                  ],
                  "computed": [ { "key": "effective", {{Status}}, "nullable": true } ]
                },
                { "key": "card", "name": "Card", "kind": "component", "localized": false, "titleField": null, "route": null, "standalone": false, "fields": [ {{Field("status", Status)}} ] }
              ],
              "objects": [ { "name": "Seo", "fields": [ {{Field("status", Status)}} ] } ],
              "enums": [
                { "name": "Status", "values": ["draft", "{{(renamed ? "published" : "live")}}"]{{(renamed ? ", \"renamedFrom\": { \"published\": [\"live\"] }" : "")}} },
                { "name": "Tone", "values": ["{{(renamed ? "calm" : "quiet")}}"]{{(renamed ? ", \"renamedFrom\": { \"calm\": [\"quiet\"] }" : "")}} }
              ]
            """));
    }

    [Fact]
    public void Renamed_enum_members_rebuild_a_types_documents_once()
    {
        var plan = SchemaPlanner.Plan(WithEnums(renamed: false), WithEnums(renamed: true));

        var renames = plan.Steps.Where(s => s.Kind == SchemaStepKind.Rename).ToList();
        Assert.Equal([("article", "status", "live"), ("article", "history", "live"), ("article", "tone", "quiet"), ("article", "effective", "live"), ("card", "status", "live"), ("Seo", "status", "live")],
            renames.Select(s => (s.Type ?? s.Object!, s.Field!, s.From!)));
        Assert.All(renames, s => Assert.False(s.ConsumerSafe || s.ExpandCompatible || s.Destructive));
        // The article's documents are projected again once for its own fields, and the card's step projects the documents that
        // embed a card again (#191), as the object's does for those that hold a Seo (#210), which applying the plan does once.
        Assert.Equal([(0, SchemaActionKind.RebuildDocuments, "article"), (4, SchemaActionKind.RebuildDocuments, "article"), (5, SchemaActionKind.RebuildDocuments, "article")],
            renames.SelectMany((s, i) => s.Actions.Select(a => (i, a.Kind, a.Type!))));
        var applied = Assert.Single(SchemaApplication.InOrder(plan));
        Assert.Equal((SchemaActionKind.RebuildDocuments, "article"), (applied.Kind, applied.Type));
    }

    [Fact]
    public void A_renamed_enum_member_reroutes_only_a_type_whose_route_pattern_uses_the_field()
    {
        static ContentSchema Routed(bool renamed)
        {
            var manifest = System.Text.Json.Nodes.JsonNode.Parse(WithEnums(renamed).Json)!;
            manifest["types"]!.AsArray().Single(t => (string?)t!["key"] == "article")!["route"] =
                System.Text.Json.Nodes.JsonNode.Parse("""{ "tokens": ["literal:news", "field:status", "slug"], "tree": false }""");
            return ContentSchema.Parse(manifest.ToJsonString());
        }
        var plan = SchemaPlanner.Plan(Routed(renamed: false), Routed(renamed: true));

        // The same enum in a list, a component and a computed value, and another enum: none is in the URL.
        var step = Assert.Single(plan.Steps, s => s.Actions.Any(a => a.Kind == SchemaActionKind.RerouteType));
        Assert.Equal(("article", "status", "live"), (step.Type, step.Field, step.From));
        Assert.Contains("the URLs of pages with 'live' move when the plan is applied (the old paths redirect)", step.Description, StringComparison.Ordinal);
        Assert.All(plan.Steps.Where(s => s != step), s => Assert.DoesNotContain("URL", s.Description, StringComparison.Ordinal));
        Assert.Equal([SchemaActionKind.RebuildDocuments, SchemaActionKind.RerouteType], SchemaApplication.InOrder(plan).Select(a => a.Kind));
    }

    [Fact]
    public void A_computed_enum_alone_rebuilds_the_documents()
    {
        // A document's computed values are served as stored, so a renamed member needs them computed again.
        var plan = SchemaPlanner.Plan(WithEnums(renamed: false, ownFields: false), WithEnums(renamed: true, ownFields: false));

        var step = plan.Steps.Single(s => s.Type == "article");
        Assert.Equal((SchemaStepKind.Rename, "effective", "live"), (step.Kind, step.Field, step.From));
        Assert.Equal([(SchemaActionKind.RebuildDocuments, "article")], step.Actions.Select(a => (a.Kind, a.Type!)));
    }

    [Fact]
    public void A_plain_objects_renames_rebuild_the_documents_that_hold_it_once_and_its_contract_step_rewrites_drafts_too()
    {
        // The Seo object holds a card object, which holds the renamed field and an enum: it is stored in the article only through Seo.
        static ContentSchema Nested(string key, string? from, bool renamedMember)
        {
            var manifest = JsonNode.Parse(WithEnums(renamedMember, ownFields: false).Json)!;
            manifest["hash"] = $"sha256:{key}{from}{renamedMember}";
            var seo = manifest["objects"]![0]!["fields"]!.AsArray();
            var status = seo[0]!.DeepClone();
            var holder = manifest["types"]!.AsArray().Single(t => (string?)t!["key"] == "article")!["fields"]!.AsArray().Single(f => (string?)f!["key"] == "seo")!.DeepClone();
            holder["key"] = "card";
            holder["object"] = "Card";
            seo[0] = holder;
            var label = JsonNode.Parse("""{ "kind": "text", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false }""")!;
            label["key"] = key;
            label["renamedFrom"] = from is null ? null : new JsonArray(from);
            manifest["objects"]!.AsArray().Add(new JsonObject { ["name"] = "Card", ["fields"] = new JsonArray(label, status) });
            return ContentSchema.Parse(manifest.ToJsonString());
        }
        static SchemaStep[] Steps(ContentSchema from, ContentSchema to) => [.. SchemaPlanner.Plan(from, to).Steps.Where(s => s.Object is not null)];

        var renames = Steps(Nested("label", null, renamedMember: false), Nested("caption", "label", renamedMember: true));
        Assert.Equal([("Card", "caption", "label", true), ("Card", "status", "live", false)], renames.Select(s => (s.Object!, s.Field!, s.From!, s.ConsumerSafe)));
        Assert.All(renames, s => Assert.True(s is { Kind: SchemaStepKind.Rename, ExpandCompatible: false, Destructive: false, Supported: true }));
        Assert.Equal([(0, SchemaActionKind.RebuildDocuments, "article")], renames.SelectMany((s, i) => s.Actions.Select(a => (i, a.Kind, a.Type!))));

        var contract = Assert.Single(Steps(Nested("caption", "label", renamedMember: true), Nested("caption", null, renamedMember: true)));
        Assert.True(contract is { Kind: SchemaStepKind.AlterField, Object: "Card", Field: "caption", ConsumerSafe: false, ExpandCompatible: false, Destructive: false });
        Assert.Equal([(SchemaActionKind.RewriteDrafts, "article"), (SchemaActionKind.RebuildDocuments, "article")], contract.Actions.Select(a => (a.Kind, a.Type!)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_second_field_a_plain_objects_field_names_as_its_earlier_key_is_pruned(bool captionThere)
    {
        // A field reads one earlier field's values, so the other's go, which has to be confirmed: as for a type's fields.
        static ContentSchema Texts(params (string Key, string[] From)[] fields)
        {
            var manifest = JsonNode.Parse(WithEnums(renamed: false).Json)!;
            manifest["hash"] = "sha256:" + string.Join('-', fields.Select(f => f.Key));
            manifest["objects"]![0]!["fields"] = new JsonArray([.. fields.Select(f => new JsonObject
            {
                ["key"] = f.Key, ["kind"] = "text", ["nullable"] = true, ["renamedFrom"] = f.From.Length == 0 ? null : new JsonArray([.. f.From.Select(k => (JsonNode)k)]),
            })]);
            return ContentSchema.Parse(manifest.ToJsonString());
        }
        var earlier = captionThere ? Texts(("caption", []), ("note", [])) : Texts(("label", []), ("note", []));

        var steps = SchemaPlanner.Plan(earlier, Texts(("caption", ["label", "note"]))).Steps.Where(s => s.Object is not null).ToList();

        Assert.Equal(captionThere ? [] : ["label"], steps.Where(s => s.Kind == SchemaStepKind.Rename).Select(s => s.From!));
        var prune = Assert.Single(steps, s => s.Kind == SchemaStepKind.Prune);
        Assert.Equal(("Seo", "note", true), (prune.Object, prune.Field, prune.Destructive));
        Assert.Equal([(SchemaActionKind.RewriteDrafts, "article"), (SchemaActionKind.RebuildDocuments, "article")], prune.Actions.Select(a => (a.Kind, a.Type!)));
    }

    [Fact]
    public void Actions_run_type_renames_first_then_values_then_documents_once_a_type_then_routes()
    {
        static SchemaAction Act(SchemaActionKind kind, string? type = null, string? field = null, string? from = null) => new() { Kind = kind, Type = type, Field = field, From = from };
        static SchemaStep Step(params SchemaAction[] actions) => new() { Kind = SchemaStepKind.AlterType, Description = "", ConsumerSafe = true, Actions = actions };
        var plan = new SchemaPlan
        {
            ToHash = "sha256:new",
            Steps =
            [
                Step(new SchemaAction { Kind = SchemaActionKind.RerouteSite, Site = "main" }),
                Step(Act(SchemaActionKind.RenameTypeKey, "banner", from: "hero"), Act(SchemaActionKind.RewriteDrafts, "memo"), Act(SchemaActionKind.RebuildDocuments, "memo")),
                Step(Act(SchemaActionKind.RerouteType, "memo")),
                Step(Act(SchemaActionKind.RenameTypeKey, "memo", from: "note"), Act(SchemaActionKind.RewriteDrafts, "memo"), Act(SchemaActionKind.RebuildDocuments, "memo")),
                Step(Act(SchemaActionKind.PruneField, "memo", "summary")),
                Step(Act(SchemaActionKind.PruneField, "article", "summary")),
            ],
        };

        Assert.Equal(
            [
                "RenameTypeKey banner", "RenameTypeKey memo", "RewriteDrafts memo", "PruneField memo", "PruneField article",
                "RebuildDocuments memo", "RebuildDocuments article", "RerouteSite main", "RerouteType memo",
            ],
            Operations.Schema.SchemaApplication.InOrder(plan).Select(a => $"{a.Kind} {a.Type ?? a.Site}"));
    }

    [Fact]
    public void Members_renamed_inside_components_and_objects_read_as_their_current_keys()
    {
        var article = WithEnums(renamed: true).FindType("article")!;

        Assert.Equal("""{"key":"c1","type":"card","fields":{"status":"published"}}""",
            article.FindField("card")!.UpgradeValue(JsonNode.Parse("""{ "key": "c1", "type": "card", "fields": { "status": "live" } }"""))!.ToJsonString());
        Assert.Equal("""{"status":"published"}""", article.FindField("seo")!.UpgradeValue(JsonNode.Parse("""{ "status": "live" }"""))!.ToJsonString());
    }
}
