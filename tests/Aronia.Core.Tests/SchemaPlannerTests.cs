using System.Text.Json.Nodes;
using Aronia.Operations.Schema;
using Aronia.Schema;
using Aronia.Storage;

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
    public void Sort_keys_are_refreshed_before_a_key_index_is_made()
    {
        var plan = new SchemaPlan
        {
            ToHash = "sha256:new",
            Steps =
            [
                new SchemaStep
                {
                    Kind = SchemaStepKind.Index, Type = "sorted", Field = "lede", Description = "", ConsumerSafe = true, ExpandCompatible = true,
                    Actions =
                    [
                        new SchemaAction { Kind = SchemaActionKind.CreateIndex, Type = "sorted", Field = "lede", Index = "aronia_s_sorted_lede", Method = "btree", SortKeyIndex = true },
                        new SchemaAction { Kind = SchemaActionKind.RefreshSortKeys, Type = "sorted" },
                    ],
                },
            ],
        };
        Assert.Equal([SchemaActionKind.RefreshSortKeys, SchemaActionKind.CreateIndex],
            SchemaApplication.InOrder(plan).Select(a => a.Kind));
    }

    [Fact]
    public void Members_renamed_inside_components_and_objects_read_as_their_current_keys()
    {
        var article = WithEnums(renamed: true).FindType("article")!;

        Assert.Equal("""{"key":"c1","type":"card","fields":{"status":"published"}}""",
            article.FindField("card")!.UpgradeValue(JsonNode.Parse("""{ "key": "c1", "type": "card", "fields": { "status": "live" } }"""))!.ToJsonString());
        Assert.Equal("""{"status":"published"}""", article.FindField("seo")!.UpgradeValue(JsonNode.Parse("""{ "status": "live" }"""))!.ToJsonString());
    }

    /// <summary>
    /// The test manifest with an article whose fields hold plain objects (<paramref name="held"/>, a key and an object type each) and
    /// those types: a field is <c>key</c>, <c>key&lt;earlier</c>, <c>key:Object</c> or <c>key=enum</c> (of <paramref name="members"/>, each a key or <c>key&lt;earlier</c>), or <c>key=Name</c> of one of
    /// <paramref name="enums"/> (each a name and members).
    /// </summary>
    private static ContentSchema Holding(string held, string objects, string members = "draft live", string mood = "Mood", params string[] enums)
    {
        JsonObject Field(string spec)
        {
            var names = spec.Split('<');
            var parts = names[0].Split(':', '=');
            var field = new JsonObject { ["key"] = parts[0], ["kind"] = "text", ["nullable"] = true };
            if (names.Length > 1)
            {
                field["renamedFrom"] = new JsonArray([.. names[1].Split('|').Select(k => (JsonNode)k)]);
            }
            if (parts.Length > 1)
            {
                field["kind"] = names[0].Contains('=') ? "enum" : "object";
                field[names[0].Contains('=') ? "enum" : "object"] = parts[1] == "enum" ? mood : parts[1];
            }
            return field;
        }
        var manifest = JsonNode.Parse(WithEnums(renamed: false, ownFields: false).Json)!;
        manifest["hash"] = $"sha256:{held}/{objects}/{members}/{mood}/{string.Join('/', enums)}";
        var fields = manifest["types"]!.AsArray().Single(t => (string?)t!["key"] == "article")!["fields"]!.AsArray();
        fields.Remove(fields.Single(f => (string?)f!["key"] == "seo"));
        foreach (var field in held.Split(' '))
        {
            fields.Add(Field(field));
        }
        manifest["objects"] = new JsonArray([.. objects.Split("; ").Select(o => o.Split(' ')).Select(o => new JsonObject
        {
            ["name"] = o[0], ["fields"] = new JsonArray([.. o.Skip(1).Select(Field)]),
        })]);
        manifest["types"]!.AsArray().Add(new JsonObject { ["key"] = "author", ["name"] = "Author", ["kind"] = "entry", ["fields"] = new JsonArray(Field("name")) });
        foreach (var declared in enums.Prepend($"{mood} {members}").Select(e => e.Split(' ')))
        {
            var named = declared.Skip(1).Select(m => m.Split('<')).ToList();
            var renamed = new JsonObject(named.Where(m => m.Length > 1).Select(m => KeyValuePair.Create(m[0], (JsonNode?)new JsonArray([.. m[1].Split('|').Select(k => (JsonNode)k)]))));
            manifest["enums"]!.AsArray().Add(new JsonObject
            {
                ["name"] = declared[0], ["values"] = new JsonArray([.. named.Select(m => (JsonNode)m[0])]), ["renamedFrom"] = renamed.Count == 0 ? null : renamed,
            });
        }
        return ContentSchema.Parse(manifest.ToJsonString());
    }

    private static SchemaStep[] ObjectSteps(ContentSchema from, ContentSchema to) => [.. SchemaPlanner.Plan(from, to).Steps.Where(s => s.Object is not null)];

    private static string[] Named(IEnumerable<SchemaStep> steps) => [.. steps.Select(s => $"{s.Kind} {s.Object}.{s.Field}{(s.From is null ? "" : $" from {s.From}")}")];

    private static SchemaHistoryData History(params ContentSchema[] models)
    {
        var history = new SchemaHistoryData();
        for (var i = 0; i < models.Length; i++)
        {
            history = SchemaHistory.Fold(history, i == 0 ? null : models[i - 1], models[i], i + 1);
        }
        return history;
    }

    /// <summary>The model at an earlier revision as a host that followed the applied model, with the history of all revisions.</summary>
    private static ContentSchema OlderHost(ContentSchema older, ContentSchema applied, SchemaHistoryData data)
    {
        var history = new SchemaHistory(data, new Dictionary<string, int>());
        var code = older.With(history);
        var their = applied.With(history);
        code.Follow(their, SchemaPlanner.Plan(code, their));
        return code;
    }

    [Fact]
    public void An_older_host_reads_a_removed_fields_key_taken_by_a_rename_as_nothing()
    {
        var older = Holding("p q", "Link label");
        var removed = Holding("p", "Link label");
        var renamed = Holding("q<p", "Link label");
        var host = OlderHost(older, renamed, History(older, removed, renamed));
        var article = host.FindType("article")!;

        var fields = article.Upgrade(JsonNode.Parse("""{ "q": "Short" }""")!.AsObject());
        Assert.Null((string?)fields["p"]);
        Assert.Null((string?)fields["q"]);
    }

    [Fact]
    public void A_history_stored_before_keys_said_another_field_took_them_reads_an_older_host_as_it_did()
    {
        var older = Holding("p q", "Link label");
        var removed = Holding("p", "Link label");
        var renamed = Holding("q<p", "Link label");
        var data = History(older, removed, renamed);
        var stored = new SchemaHistory(data, new Dictionary<string, int>()).Serialize();
        Assert.Contains("\"another\":true", stored, StringComparison.Ordinal);
        var old = SchemaHistory.Parse(stored.Replace("\"another\":true", "\"another\":false", StringComparison.Ordinal));
        Assert.DoesNotContain(old.Taken!.Values.SelectMany(t => t.Values).SelectMany(r => r), r => r.Another);

        var host = OlderHost(older, renamed, old);
        var article = host.FindType("article")!;
        var fields = article.Upgrade(JsonNode.Parse("""{ "q": "Short" }""")!.AsObject());
        Assert.Null((string?)fields["p"]);
        Assert.Equal("Short", (string?)fields["q"]);
    }

    [Fact]
    public void An_older_host_reads_a_plain_objects_removed_field_key_taken_by_a_rename_as_nothing()
    {
        var older = Holding("a:Link", "Link p q");
        var removed = Holding("a:Link", "Link p");
        var renamed = Holding("a:Link", "Link q<p");
        var host = OlderHost(older, renamed, History(older, removed, renamed));
        var article = host.FindType("article")!;

        var fields = article.FindField("a")!.UpgradeValue(JsonNode.Parse("""{ "q": "N" }"""))!.AsObject();
        Assert.Null((string?)fields["p"]);
        Assert.Null((string?)fields["q"]);
    }

    [Fact]
    public void An_older_host_reads_a_component_types_removed_field_key_taken_by_a_rename_as_nothing()
    {
        var (models, _) = Deploy("hero:a,b", "hero:a", "hero:b<a");
        var host = OlderHost(models[0], models[2], models[2].History.Data);
        var article = host.FindType("article")!;

        var fields = article.Upgrade(JsonNode.Parse("""{ "sections": [ { "key": "x", "type": "hero", "fields": { "b": "B" } } ] }""")!.AsObject());
        var hero = fields["sections"]![0]!["fields"]!.AsObject();
        Assert.Null((string?)hero["a"]);
        Assert.Null((string?)hero["b"]);
    }

    [Theory]
    // On a field of the type, and inside another object, whose class is renamed or not.
    [InlineData("a:Link", "Link label note", "a:Nav", "Nav caption<label")]
    [InlineData("a:Seo", "Seo link:Link; Link label note", "a:Seo", "Seo link:Nav; Nav caption<label")]
    [InlineData("a:Seo", "Seo link:Link; Link label note", "a:Meta", "Meta to:Nav<link; Nav caption<label")]
    // The earlier class stays where another field holds it, and its name may go to another class.
    [InlineData("a:Link b:Link", "Link label note", "a:Nav b:Link", "Nav caption<label; Link label note")]
    [InlineData("a:Link", "Link label note", "a:Nav c:Link", "Nav caption<label; Link words")]
    public void A_plain_objects_class_and_fields_change_in_one_deploy(string held, string objects, string heldNow, string objectsNow)
    {
        var all = ObjectSteps(Holding(held, objects), Holding(heldNow, objectsNow));
        var steps = all.Where(s => s.Object == "Nav").ToList();

        Assert.Equal(["Rename Nav.caption from label", "Prune Nav.note"], Named(steps));
        Assert.Equal([(SchemaActionKind.RebuildDocuments, "article")], steps[0].Actions.Select(a => (a.Kind, a.Type!)));
        Assert.Equal([(SchemaActionKind.RewriteDrafts, "article"), (SchemaActionKind.RebuildDocuments, "article")], steps[1].Actions.Select(a => (a.Kind, a.Type!)));
        Assert.True(steps[1] is { Destructive: true, ConsumerSafe: false });
        Assert.All(steps, s => Assert.False(s.ExpandCompatible));
        Assert.DoesNotContain(all, s => s.Object == "Link");
    }

    [Fact]
    public void Plain_objects_are_paired_by_the_fields_that_hold_them_and_never_by_what_they_look_like()
    {
        // Two classes that swap names: each field's values keep their own class's fields.
        Assert.Equal(["Rename Link.heading from title", "Rename Card.caption from label"],
            Named(ObjectSteps(Holding("a:Link b:Card", "Link label; Card title"), Holding("a:Card b:Link", "Link heading<title; Card caption<label"))));

        // A class on a new field holds nothing of one whose field went, however alike they are.
        Assert.Empty(ObjectSteps(Holding("a:Link", "Link label"), Holding("b:Nav", "Nav caption<label")));

        // Two classes become one: each keeps what it has under its own key, and what the class doesn't name goes from each.
        Assert.Equal(["Rename Nav.caption from label", "Prune Nav.note", "Rename Nav.caption from title", "Prune Nav.note"],
            Named(ObjectSteps(Holding("a:Link b:Card", "Link label note; Card title note"), Holding("a:Nav b:Nav", "Nav caption<label|title"))));
    }

    [Fact]
    public void The_key_history_follows_a_plain_object_to_its_new_class()
    {
        // Renamed, no longer named and pruned under the earlier class; then the class is renamed, with another field.
        var history = History(Holding("a:Seo", "Seo link:Link; Link label note title"), Holding("a:Seo", "Seo link:Link; Link caption<label title"), Holding("a:Seo", "Seo link:Link; Link caption title"),
            Holding("a:Seo", "Seo link:Nav; Nav words<caption"));

        Assert.Equal(new Dictionary<string, string> { ["label"] = "words", ["caption"] = "words" }, history.ObjectFields!["Nav"]);
        Assert.Equal(new Dictionary<string, int> { ["note"] = 2, ["title"] = 4 }, history.ObjectPruned!["Nav"]);

        // A field added under the pruned key in the deploy that renames the class doesn't take the old values.
        history = History(Holding("a:Link", "Link label note"), Holding("a:Link", "Link label"), Holding("a:Nav", "Nav label note"));
        var reading = Assert.Single(history.ObjectTaken!["Nav"]["note"]);
        Assert.Equal((3, 0), (reading.Until, reading.Fields.Count));
    }

    /// <summary>
    /// Fields of a type and of a plain object it holds are added, renamed, removed and their keys used again, a deploy at a time, with the attributes kept
    /// or not (#345): what each model wrote is read, by every later one, as the field's that it was written for, and never as another's. So are drafts and
    /// documents, which say nothing of the model they are from: a plan has them written again where that would make a difference.
    /// </summary>
    [Fact]
    public void Every_version_is_read_as_the_fields_it_was_written_for_whatever_their_keys_were_and_are()
    {
        string[] keys = ["p", "q", "r", "s", "t"];
        for (var seed = 0; seed < 400; seed++)
        {
            var random = new Random(seed);
            var fields = new List<(int Id, string Key, string[] From)> { (0, "p", []), (1, "q", []) };
            var next = 2;
            var (models, revisions, versions, log) = (new List<ContentSchema>(), new Dictionary<string, int>(), new List<(JsonObject Data, int[] Ids)>(), new List<string>());
            var (drafts, documents) = (new List<JsonObject>(), new List<JsonObject>());
            var snapshots = new List<List<(int Id, string Key, string[] From)>>();
            var history = new SchemaHistoryData();
            for (var revision = 1; revision <= 7; revision++)
            {
                if (revision > 1)
                {
                    var before = fields.Select(f => f.Key).ToHashSet();
                    var now = new List<(int Id, string Key, string[] From)>();
                    string? Free() => keys.Where(k => !before.Contains(k) && now.All(f => f.Key != k)).OrderBy(_ => random.Next()).FirstOrDefault();
                    foreach (var field in fields)
                    {
                        // Its attribute stays, or goes.
                        var from = random.Next(3) == 0 ? [] : field.From;
                        switch (random.Next(10))
                        {
                            case 0 or 1 or 2 when Free() is { } key:
                                now.Add((field.Id, key, [field.Key, .. from.Where(k => k != key)]));
                                break;
                            case 3 when fields.Count > 1:
                                break;
                            default:
                                now.Add(field with { From = from });
                                break;
                        }
                    }
                    if (random.Next(2) == 0 && Free() is { } added)
                    {
                        now.Add((next++, added, []));
                    }
                    if (now.Count == 0)
                    {
                        now.Add(fields[0]);
                    }
                    fields = now;
                }
                var spec = string.Join(' ', fields.Select(f => f.Key + (f.From.Length > 0 ? "<" + string.Join('|', f.From) : "")));
                log.Add(spec);
                var model = Hashed($"{spec} o:Link", revision, $"Link {spec}");
                history = SchemaHistory.Fold(SchemaHistory.Parse(new SchemaHistory(history, revisions).Serialize()), models.LastOrDefault(), model, revision);
                revisions[model.Hash] = revision;
                model.AttachHistory(new SchemaHistory(history, revisions));
                models.Add(model);
                snapshots.Add([.. fields]);
                JsonObject Values(int number) => new(fields.Select(f => KeyValuePair.Create(f.Key, (JsonNode?)$"{f.Id}@{number}")));
                var data = Values(revision);
                data["o"] = Values(revision);
                var type = model.FindType("article")!;
                var actions = models.Count < 2 ? [] : SchemaPlanner.Plan(models[^2], model).Steps.SelectMany(s => s.Actions).Where(a => a.Type == "article").Select(a => a.Kind).ToHashSet();
                for (var i = 0; i < versions.Count; i++)
                {
                    drafts[i] = actions.Contains(SchemaActionKind.RewriteDrafts) ? type.Upgrade(model.History.Rekey(type, drafts[i], revision - 1)) : drafts[i];
                    documents[i] = actions.Contains(SchemaActionKind.RebuildDocuments) ? type.Upgrade(model.History.Rekey(type, versions[i].Data, $"sha256:{i + 1}")) : documents[i];
                }
                versions.Add((data, [.. fields.Select(f => f.Id)]));
                drafts.Add(data);
                documents.Add(data);
                foreach (var (version, i) in versions.Select((v, i) => (v, i)))
                {
                    var reads = new[] { model.History.Rekey(type, version.Data, $"sha256:{i + 1}"), drafts[i], documents[i] }.Select(type.Upgrade).ToList();
                    foreach (var field in fields)
                    {
                        var expected = version.Ids.Contains(field.Id) ? $"{field.Id}@{i + 1}" : null;
                        string?[] found = [.. reads.SelectMany(r => new[] { (string?)r[field.Key], (string?)r["o"]![field.Key] })];
                        Assert.True(found.All(f => f == expected),
                            $"Seed {seed}: '{field.Key}' of version {i + 1} should be {expected ?? "empty"}, not {string.Join(", ", found.Select(f => f ?? "empty"))} (version, draft, document; its object's beside each). Models: {string.Join(" / ", log)}");
                    }
                }
            }
            // Every earlier model, as a host that followed the last one, reads each stored value as its own or nothing, never another's.
            for (var hostRevision = 0; hostRevision < models.Count - 1; hostRevision++)
            {
                var historyObject = new SchemaHistory(models[^1].History.Data, revisions);
                var host = models[hostRevision].With(historyObject);
                var applied = models[^1].With(historyObject);
                host.Follow(applied, SchemaPlanner.Plan(host, applied));
                var hostType = host.FindType("article")!;
                var allowedAt = new Dictionary<int, HashSet<int>>();
                foreach (var field in snapshots[hostRevision])
                {
                    var live = new HashSet<int> { field.Id };
                    var held = new HashSet<string>(field.From.Append(field.Key), StringComparer.Ordinal);
                    var open = new HashSet<string>(StringComparer.Ordinal);
                    allowedAt[field.Id] = [.. live];
                    for (var r = hostRevision + 1; r < snapshots.Count; r++)
                    {
                        var curr = snapshots[r];
                        foreach (var id in live.ToList())
                        {
                            var found = curr.Where(f => f.Id == id).ToList();
                            if (found.Count > 0)
                            {
                                held.Add(found[0].Key);
                                held.UnionWith(found[0].From);
                            }
                            else
                            {
                                live.Remove(id);
                                open.UnionWith(held);
                            }
                        }
                        foreach (var key in open.ToList())
                        {
                            var found = curr.Where(f => f.Key == key).ToList();
                            if (found.Count > 0)
                            {
                                var now = found[0];
                                if (now.From.Length == 0 && !live.Contains(now.Id))
                                {
                                    // A key removed and added back fresh is the older model's field again, as on main.
                                    live.Add(now.Id);
                                    held.Add(key);
                                }
                                open.Remove(key);
                            }
                        }
                        allowedAt[field.Id].UnionWith(live);
                    }
                }
                foreach (var (version, i) in versions.Select((v, i) => (v, i)))
                {
                    var reads = new[] { historyObject.Rekey(hostType, version.Data, $"sha256:{i + 1}"), drafts[i], documents[i] }.Select(hostType.Upgrade).ToList();
                    foreach (var field in snapshots[hostRevision])
                    {
                        var allowed = allowedAt[field.Id].Where(version.Ids.Contains).Select(id => $"{id}@{i + 1}").ToHashSet(StringComparer.Ordinal);
                        string?[] found = [.. reads.SelectMany(r => new[] { (string?)r[field.Key], (string?)(r["o"] as JsonObject)?[field.Key] })];
                        Assert.True(found.All(f => f is null || allowed.Contains(f)),
                            $"Seed {seed}, host at revision {hostRevision + 1}: '{field.Key}' of version {i + 1} may only be {string.Join("/", allowed.DefaultIfEmpty("empty"))} or nothing, not {string.Join(", ", found.Select(f => f ?? "empty"))}. Models: {string.Join(" / ", log)}");
                    }
                }
            }
        }
    }

    /// <summary>
    /// A model whose articles have sections of the component types given, as <c>key&lt;earlier|earlier:field,field&lt;earlier,field=kind</c>. A field <c>in</c> has components of them too, and a kind
    /// with a capital is an enum, given as <c>Mood:member,member&lt;earlier</c>, or else a class.
    /// </summary>
    private static ContentSchema WithComponents(string spec, int revision)
    {
        var manifest = JsonNode.Parse(Holding("p", "Link url; Nav url", mood: "Unused", enums: [.. spec.Split(' ').Where(t => char.IsUpper(t[0])).Select(t => t.Replace(':', ' ').Replace(',', ' '))]).Json)!;
        manifest["hash"] = $"sha256:{revision}";
        var types = spec.Split(' ').Where(t => !char.IsUpper(t[0])).Select(t => t.Split(':')).Select(t => (Type: Named(t[0]), Fields: t.ElementAtOrDefault(1) ?? "id")).ToList();
        foreach (var (type, fields) in types)
        {
            (type["name"], type["kind"]) = ((string)type["key"]!, "component");
            type["fields"] = new JsonArray([.. fields.Split(',').Select(Named).Select(f =>
            {
                if ((string?)f["key"] == "in")
                {
                    (f["kind"], f["components"]) = ("components", Keys());
                    return (JsonNode)f;
                }
                f["nullable"] = true;
                var kind = ((string)f["key"]!).Split('=');
                (f["key"], f["kind"]) = (kind[0], kind.ElementAtOrDefault(1) ?? "text");
                if (kind.Length > 1 && char.IsUpper(kind[1][0]))
                {
                    var sort = spec.Contains(kind[1] + ":", StringComparison.Ordinal) ? "enum" : "object";
                    (f["kind"], f[sort]) = (sort, kind[1]);
                }
                return f;
            })]);
            manifest["types"]!.AsArray().Add(type);
        }
        manifest["types"]!.AsArray().Single(t => (string?)t!["key"] == "article")!["fields"]!.AsArray().Add(new JsonObject
        {
            ["key"] = "sections", ["kind"] = "components", ["components"] = Keys(),
        });
        return ContentSchema.Parse(manifest.ToJsonString());

        JsonArray Keys() => [.. types.Select(t => (JsonNode)(string)t.Type["key"]!)];

        static JsonObject Named(string named) => named.Split('<') is var names && names.Length > 1
            ? new() { ["key"] = names[0], ["renamedFrom"] = new JsonArray([.. names[1].Split('|').Select(k => (JsonNode)k)]) } : new() { ["key"] = names[0] };
    }

    /// <summary>How many random programs a test runs: another number when <c>ARONIA_PROPERTY_ITERATIONS</c> says so.</summary>
    private static int Programs(int usual) => int.TryParse(Environment.GetEnvironmentVariable("ARONIA_PROPERTY_ITERATIONS"), out var longer) ? longer : usual;

    private static JsonObject Section(string type, string field, string value) =>
        new() { ["sections"] = new JsonArray(new JsonObject { ["type"] = type, ["key"] = "a", ["fields"] = new JsonObject { [field] = value } }) };

    /// <summary>The models of successive deploys, each with the history until then; and what each plans.</summary>
    private static (List<ContentSchema> Models, List<SchemaPlan> Plans) Deploy(params string[] specs)
    {
        var (models, plans, revisions, history) = (new List<ContentSchema>(), new List<SchemaPlan>(), new Dictionary<string, int>(), new SchemaHistoryData());
        foreach (var spec in specs)
        {
            var model = WithComponents(spec, models.Count + 1);
            plans.Add(SchemaPlanner.Plan(models.LastOrDefault(), model));
            history = SchemaHistory.Fold(SchemaHistory.Parse(new SchemaHistory(history, revisions).Serialize()), models.LastOrDefault(), model, models.Count + 1);
            revisions[model.Hash] = models.Count + 1;
            model.AttachHistory(new SchemaHistory(history, revisions));
            models.Add(model);
        }
        return (models, plans);
    }

    /// <summary>
    /// Random deploys that rename component types, remove them, use keys again and name with [RenamedFrom] a type that an earlier deploy removed (#419): every version, draft
    /// and document has its components as the same type. One that is gone keeps the key it had last, until a type has that key or names it.
    /// </summary>
    [Fact]
    public void Every_component_is_of_the_type_it_was_written_as_whatever_the_keys_were_and_are()
    {
        string[] keys = ["p", "q", "r", "s", "t"];
        var late = 0;
        for (var seed = 0; seed < Programs(400); seed++)
        {
            var random = new Random(seed);
            var (types, specs) = (new List<(string Key, string[] From)> { ("p", []), ("q", []) }, new List<string>());
            // The key each version's component goes by now, and its draft and document.
            var stored = new List<(JsonObject Version, int Revision, string Now, JsonObject Draft, JsonObject Document)>();
            for (var revision = 1; revision <= 7; revision++)
            {
                var renamed = new Dictionary<string, string>();
                if (revision > 1)
                {
                    var before = types.Select(t => t.Key).ToHashSet();
                    var now = new List<(string Key, string[] From)>();
                    string? Free() => keys.Where(k => !before.Contains(k) && now.All(t => t.Key != k)).OrderBy(_ => random.Next()).FirstOrDefault();
                    foreach (var type in types)
                    {
                        var from = random.Next(3) == 0 ? [] : type.From;
                        switch (random.Next(8))
                        {
                            case 0 or 1 when Free() is { } key:
                                now.Add((key, [type.Key, .. from.Where(k => k != key)]));
                                renamed[type.Key] = key;
                                break;
                            case 2 when types.Count > 1:
                                break;
                            case 3 or 4 when Free() is { } former:
                                now.Add((type.Key, [.. from.Append(former).Distinct()]));
                                break;
                            default:
                                now.Add((type.Key, from));
                                break;
                        }
                    }
                    if (random.Next(2) == 0 && Free() is { } added)
                    {
                        now.Add((added, []));
                    }
                    types = now.Count > 0 ? now : [types[0]];
                    if (now.Count == 0)
                    {
                        renamed.Clear();
                    }
                }
                specs.Add(string.Join(' ', types.Select(t => t.Key + (t.From.Length > 0 ? "<" + string.Join('|', t.From) : ""))));
                var (models, plans) = Deploy([.. specs]);
                var (model, article) = (models[^1], models[^1].FindType("article")!);
                var actions = plans[^1].Steps.SelectMany(s => s.Actions).Where(a => a.Type == "article").Select(a => a.Kind).ToHashSet();
                late += plans[^1].Steps.Count(s => s.Check == SchemaCheck.FormerType && s.Kind == SchemaStepKind.Rename);
                for (var i = 0; i < stored.Count; i++)
                {
                    var (version, written, now, draft, document) = stored[i];
                    now = renamed.GetValueOrDefault(now, now);
                    if (types.All(t => t.Key != now))
                    {
                        // The models' types are in the order of the list.
                        now = types.FirstOrDefault(t => t.From.Contains(now)).Key ?? now;
                    }
                    var read = article.Upgrade(model.History.Rekey(article, version, $"sha256:{written}"));
                    draft = actions.Contains(SchemaActionKind.RewriteDrafts) ? article.Upgrade(model.History.Rekey(article, draft, revision - 1)) : draft;
                    document = actions.Contains(SchemaActionKind.RebuildDocuments) ? read : document;
                    stored[i] = (version, written, now, draft, document);
                    string?[] found = [.. new[] { read, draft, document }.Select(d => (string?)d["sections"]![0]!["type"])];
                    Assert.True(found.All(f => f == now), $"Seed {seed}: the component of version {written} should be of '{now}', not {string.Join(", ", found)} (version, draft, document). Models: {string.Join(" / ", specs)}");
                }
                foreach (var type in types)
                {
                    var data = Section(type.Key, "id", type.Key);
                    stored.Add((data, revision, type.Key, data, data));
                }
            }
        }
        Assert.True(late > 100);
    }

    [Theory]
    // Replaced first; and with the type that names it added in the same deploy.
    [InlineData("hero / banner / banner<hero", "Rename hero to banner safe")]
    [InlineData("hero / tile / tile banner<hero", "Rename hero to banner")]
    // Named by a type that was there, in the deploy that removes it.
    [InlineData("hero banner / banner<hero", "Rename hero to banner safe")]
    // Removed after a rename: by the key it had last, not by an earlier one.
    [InlineData("hero / banner<hero / poster / poster<banner", "Rename banner to poster safe")]
    [InlineData("hero / banner<hero / poster / poster<hero", "")]
    // Nothing new once it is applied, nor when the attribute comes with the rename, comes back or goes.
    [InlineData("hero / banner / banner<hero / banner<hero tile", "")]
    [InlineData("hero / banner<hero", "")]
    [InlineData("hero / banner<hero / banner / banner<hero", "")]
    [InlineData("hero / banner<hero / banner", "")]
    public void A_removed_component_type_named_later_is_renamed(string deploys, string expected)
    {
        var steps = Deploy(deploys.Split(" / ")).Plans[^1].Steps.Where(s => s.Check == SchemaCheck.FormerType).ToList();

        Assert.Equal(expected, string.Join(", ", steps.Select(s => $"{s.Kind} {s.From} to {s.Type}{(s is { ConsumerSafe: true, ExpandCompatible: true } ? " safe" : "")}")));
        Assert.All(steps, s => Assert.Equal([SchemaActionKind.RewriteDrafts, SchemaActionKind.RebuildDocuments], s.Actions.Where(a => a.Type == "article").Select(a => a.Kind)));
    }

    [Theory]
    // A field key of either was renamed, removed or used again: before, or in the same deploy.
    [InlineData("hero:a / hero:b<a / tile / banner<hero:b", "banner from hero: one of them has had a field key renamed, removed or used again")]
    [InlineData("hero:a,b / hero:a / hero:a,b / banner:a,b / banner<hero:a,b", "banner from hero: one of them has had a field key renamed, removed or used again")]
    [InlineData("hero:a banner:a,b / hero:a banner:a / banner<hero:a", "banner from hero: one of them has had a field key renamed, removed or used again")]
    [InlineData("hero:a banner:a,b / banner<hero:a", "banner from hero: one of them has had a field key renamed, removed or used again")]
    [InlineData("hero:a / tile / banner<hero:b<a", "banner from hero: one of them has had a field key renamed, removed or used again")]
    [InlineData("hero:a banner:a / hero:a banner:b<a / tile / banner<hero:a", "banner from hero: one of them has had a field key renamed, removed or used again")]
    // A field both have holds something else in the two.
    [InlineData("hero:a / tile / banner<hero:a=richText", "banner from hero: their fields 'a' hold values of different kinds, classes or enums")]
    [InlineData("hero:a banner:a=boolean / banner:a=boolean / banner<hero:a=boolean", "banner from hero: their fields 'a' hold values of different kinds, classes or enums")]
    [InlineData("hero:a banner:a=link / banner<hero:a=link", "banner from hero: their fields 'a' hold values of different kinds, classes or enums")]
    [InlineData("hero:a=Link / tile / banner<hero:a=Nav", "banner from hero: their fields 'a' hold values of different kinds, classes or enums")]
    [InlineData("Mood:calm hero:a=Mood / tile / Pace:calm banner<hero:a=Pace", "banner from hero: their fields 'a' hold values of different kinds, classes or enums")]
    // An enum member's key has gone to another member, in the removed one or in the one that names it.
    [InlineData("Mood:calm hero:a=Mood / Mood:quiet<calm hero:a=Mood / Mood:quiet,calm hero:a=Mood / Mood:quiet,calm tile / Mood:quiet,calm banner<hero:a=Mood", "banner from hero: an enum member's key in one of them has gone to another member")]
    [InlineData("Mood:calm hero:a=Mood banner:a=Mood / Mood:quiet<calm banner:a=Mood / Mood:quiet,calm banner:a=Mood / Mood:quiet,calm banner<hero:a=Mood", "banner from hero: an enum member's key in one of them has gone to another member")]
    // The key of a removed type is taken by a rename.
    [InlineData("hero:a / tile:a=boolean / hero<tile:a=boolean", "hero from hero: their fields 'a' hold values of different kinds, classes or enums")]
    // Nothing of it: also where only one of them has a field, or the enum's member was renamed alone.
    [InlineData("hero:a / tile / banner<hero:a", "")]
    [InlineData("hero:a,b=Link banner:a,c / banner:a,c / banner<hero:a,c", "")]
    [InlineData("hero:a / tile:a / hero<tile:a", "")]
    [InlineData("Mood:calm hero:a=Mood / Mood:quiet<calm hero:a=Mood / Mood:quiet<calm tile / Mood:quiet<calm banner<hero:a=Mood", "")]
    // What the step says to do instead; a type that comes back is itself.
    [InlineData("hero:a / hero:b<a / banner:b / banner:b hero:b", "")]
    public void A_removed_component_type_isnt_named_by_one_that_could_read_a_value_differently(string deploys, string refused)
    {
        var steps = Deploy(deploys.Split(" / ")).Plans[^1].Steps.Where(s => !s.Supported).ToList();

        Assert.Equal(refused, string.Join(", ", steps.Select(s => $"{s.Type} from {s.From}: {s.Description.Split(": ")[1].Split(", so stored")[0]}")));
        Assert.All(steps, s => Assert.Equal(SchemaCheck.FormerType, s.Check));
    }

    /// <summary>A history from before removed types were kept: nothing says what the fields were.</summary>
    [Fact]
    public void A_removed_component_type_that_isnt_recorded_isnt_named()
    {
        var (models, _) = Deploy("hero:a", "tile:a");
        var applied = models[^1].With(new SchemaHistory(models[^1].History.Data with { Removed = null, TypesTaken = null }, new Dictionary<string, int>()));

        Assert.Contains("isn't recorded", Assert.Single(SchemaPlanner.Plan(applied, WithComponents("banner<hero:a tile:a", 3)).Steps, s => !s.Supported).Description, StringComparison.Ordinal);
    }

    /// <summary>What the type that has a removed one's components has no field for is dropped, so a field that takes the key later doesn't read it.</summary>
    [Theory]
    [InlineData("hero:a,b / tile / banner<hero:b", "banner.a from hero", "banner<hero:a<b")]
    [InlineData("hero:a,b / tile / hero:b", "hero.a from hero", "hero:a<b")]
    public void A_field_of_a_removed_component_type_that_isnt_there_any_more_is_removed(string deploys, string removed, string later)
    {
        var (models, plans) = Deploy([.. deploys.Split(" / "), later]);
        var article = models[^1].FindType("article")!;

        Assert.Equal(removed, string.Join(", ", plans[2].Steps.Where(s => s is { Kind: SchemaStepKind.Prune, Field: not null, Destructive: true }).Select(s => $"{s.Type}.{s.Field} from {s.From}")));
        Assert.DoesNotContain(article.Upgrade(models[^1].History.Rekey(article, Section("hero", "a", "x"), "sha256:1"))["sections"]![0]!["fields"]!.AsObject(), f => f.Value is not null);
    }

    /// <summary>A type that comes back has its enum members' record: what was stored under a member's key before another one took it is the renamed member's (#352).</summary>
    [Theory]
    [InlineData("Mood:quiet,calm hero:a=Mood", "a")]
    [InlineData("Mood:quiet,calm hero:b=Mood<a", "b")]
    public void A_component_type_that_comes_back_reads_its_enum_members_as_it_did(string back, string field)
    {
        var (models, _) = Deploy("Mood:calm hero:a=Mood", "Mood:quiet<calm hero:a=Mood", "Mood:quiet,calm hero:a=Mood", "Mood:quiet,calm tile", back);
        var article = models[^1].FindType("article")!;

        string? Read(int revision) => (string?)article.Upgrade(models[^1].History.Rekey(article, Section("hero", "a", "calm"), $"sha256:{revision}"))["sections"]![0]!["fields"]![field];

        Assert.Equal("quiet quiet calm", $"{Read(1)} {Read(2)} {Read(3)}");
    }

    /// <summary>A type that comes back has its key again, for a host on the model from before it went too, and what embeds it is written again.</summary>
    [Fact]
    public void A_component_type_that_comes_back_has_its_own_key()
    {
        var (models, plans) = Deploy("hero / banner<hero / banner hero / banner / banner hero".Split(" / "));

        Assert.Equal(["'hero'"], models[^1].History.ReusedSince(models[0]));
        Assert.Empty(models[^1].History.ReusedSince(models[2]));
        Assert.Contains(plans[^1].Steps.Single(s => s.Kind == SchemaStepKind.AddType).Actions, a => a is { Kind: SchemaActionKind.RebuildDocuments, Type: "article" });
    }

    /// <summary>A component of the random programs below: the type and the fields its values are of now, by value. <c>Astray</c>: it has been in a component of a removed type, whose drafts keep it as it was.</summary>
    private sealed record Tracked(string Type, Dictionary<string, string> Fields, bool Astray = false);

    /// <summary>
    /// Random deploys that add, rename, remove and bring back component types and their fields, and name removed types with [RenamedFrom] (#419), over components in entries and in each other: a version,
    /// a draft and a document read alike after each, every value as the field it was written as, unless that is removed. Deploys the plan refuses for what is stored aren't applied. A component of a type
    /// that is removed is compared by its type alone, and one inside it not at all until the type is back.
    /// </summary>
    [Fact]
    public void Every_value_in_a_component_is_of_the_field_it_was_written_as()
    {
        string[] typeKeys = ["p", "q", "r", "s"], fieldKeys = ["a", "b", "c"];
        var (refusals, named, back) = (0, 0, 0);
        var programs = Programs(600);
        for (var seed = 0; seed < programs; seed++)
        {
            var random = new Random(seed);
            T Pick<T>(IEnumerable<T> of) => of.OrderBy(_ => random.Next()).First();
            string[] Some() => [.. fieldKeys.Where(_ => random.Next(3) > 0).DefaultIfEmpty("a")];
            var specs = new List<string>();
            var types = new Dictionary<string, (string[] From, Dictionary<string, string?> Fields)>();
            var last = new Dictionary<string, Dictionary<string, string?>>();
            var stored = new List<(JsonObject Version, int Revision, List<Tracked> Components, JsonObject Draft, JsonObject Document)>();
            for (var attempt = 0; attempt < 9; attempt++)
            {
                var next = new Dictionary<string, (string[] From, Dictionary<string, string?> Fields)>();
                foreach (var (key, type) in types)
                {
                    var free = typeKeys.Where(k => !types.ContainsKey(k) && !next.ContainsKey(k)).ToList();
                    var (now, from) = (key, random.Next(3) == 0 ? [] : type.From);
                    switch (random.Next(9))
                    {
                        case 0 when free.Count > 0:
                            (now, from) = (Pick(free), [key]);
                            break;
                        case 1 or 2 when types.Count > 1:
                            continue;
                        case 3 or 4 when free.Count > 0:
                            from = [.. from.Append(Pick(free)).Distinct()];
                            break;
                    }
                    var fields = type.Fields.ToDictionary(f => f.Key, f => random.Next(3) == 0 ? null : f.Value);
                    var unused = fieldKeys.Where(k => !fields.ContainsKey(k)).ToList();
                    switch (random.Next(10))
                    {
                        case 0 when unused.Count > 0:
                            fields[Pick(unused)] = null;
                            break;
                        case 1 when unused.Count > 0:
                            var old = Pick(fields.Keys);
                            fields.Remove(old);
                            fields[Pick(unused)] = old;
                            break;
                        case 2 when fields.Count > 1:
                            fields.Remove(Pick(fields.Keys));
                            break;
                    }
                    next[now] = (from, fields);
                }
                if ((next.Count == 0 || random.Next(3) == 0) && typeKeys.Where(k => !types.ContainsKey(k) && !next.ContainsKey(k)).ToList() is { Count: > 0 } unusedTypes)
                {
                    var (key, former) = (Pick(unusedTypes), last.Keys.Where(k => !types.ContainsKey(k) && !next.ContainsKey(k)).ToList());
                    string[] from = random.Next(2) == 0 && former.Any(k => k != key) ? [Pick(former.Where(k => k != key))] : [];
                    // Often with the fields the one it brings back or names had.
                    next[key] = (from, random.Next(2) == 0 && last.TryGetValue(from.FirstOrDefault() ?? key, out var its) ? its.ToDictionary(f => f.Key, _ => (string?)null) : Some().ToDictionary(f => f, _ => (string?)null));
                }
                if (next.Count == 0)
                {
                    continue;
                }
                // Two types that name one key, or two fields, say nothing certain of it.
                var claimed = new HashSet<string>(next.Keys);
                foreach (var key in next.Keys.ToList())
                {
                    var fields = new HashSet<string>(next[key].Fields.Keys);
                    next[key] = ([.. next[key].From.Where(claimed.Add)], next[key].Fields.ToDictionary(f => f.Key, f => f.Value is { } k && fields.Add(k) ? k : null));
                }
                var spec = string.Join(' ', next.Select(t => t.Key + (t.Value.From.Length > 0 ? "<" + string.Join('|', t.Value.From) : "") + ":" +
                    string.Join(',', t.Value.Fields.Select(f => f.Value is null ? f.Key : $"{f.Key}<{f.Value}")) + ",in"));
                var (models, plans) = Deploy([.. specs, spec]);
                var (model, article) = (models[^1], models[^1].FindType("article")!);
                var revision = models.Count;
                var where = $"Seed {seed}: {string.Join(" / ", [.. specs, spec])}";
                var late = plans[^1].Steps.Where(s => s.Check == SchemaCheck.FormerType && s.Field is null && stored.Any(e => e.Components.Any(c => c.Type == s.From))).ToList();
                Assert.All(plans[^1].Steps.Where(s => !s.Supported), s => Assert.Equal(SchemaCheck.FormerType, s.Check));
                if (late.Any(s => !s.Supported))
                {
                    refusals++;
                    continue;
                }
                specs.Add(spec);
                named += late.Count;
                back += next.Keys.Count(k => !types.ContainsKey(k) && last.ContainsKey(k));
                var actions = plans[^1].Steps.SelectMany(s => s.Actions).Where(a => a.Type == "article").Select(a => a.Kind).ToHashSet();
                for (var i = 0; i < stored.Count; i++)
                {
                    var (version, written, components, draft, document) = stored[i];
                    components = [.. components.Select(c => After(c, last, types, next))];
                    // Each is in the one before it.
                    var known = components.TakeWhile(c => next.ContainsKey(c.Type)).Count();
                    components = [.. components.Select((c, at) => c with { Astray = c.Astray || at > known })];
                    var read = article.Upgrade(model.History.Rekey(article, version, $"sha256:{written}"));
                    draft = actions.Contains(SchemaActionKind.RewriteDrafts) ? article.Upgrade(model.History.Rekey(article, draft, revision - 1)) : draft;
                    document = actions.Contains(SchemaActionKind.RebuildDocuments) ? read : document;
                    stored[i] = (version, written, components, draft, document);
                    foreach (var (name, data) in new[] { ("version", read), ("draft", article.Upgrade(draft)), ("document", article.Upgrade(document)) })
                    {
                        var compared = Enumerable.Range(0, components.Count).Where(at => at <= known && !(name == "draft" && components[at].Astray)).ToList();
                        var expected = string.Join(" ", compared.Select(at => components[at]).Select(c => Text(c.Type, c.Fields.Select(f => (f.Value, f.Key)))));
                        var found = Components(data).ToList();
                        var has = string.Join(" ", compared.Select(at => found[at]).Select(c => Text((string)c["type"]!, c["fields"]!.AsObject().Where(f => f.Key != "in" && f.Value is not null).Select(f => (f.Key, (string)f.Value!)))));
                        Assert.True(expected == has, $"{where}: the {name} of revision {written} has {has}, not {expected}");
                    }

                    // Of a type the model lacks, only that it is of it.
                    string Text(string type, IEnumerable<(string Field, string Value)> fields) =>
                        $"{type}({(next.ContainsKey(type) ? string.Join(",", fields.Select(f => $"{f.Field}={f.Value}").Order(StringComparer.Ordinal)) : "")})";
                }
                types = next;
                foreach (var (key, type) in types)
                {
                    last[key] = type.Fields;
                }
                foreach (var key in types.Keys)
                {
                    var tracked = new List<Tracked>();
                    JsonObject Of(string type, int deeper)
                    {
                        var fields = types[type].Fields.Keys.Where(_ => random.Next(4) > 0).ToDictionary(f => $"{type}.{f}.{stored.Count}.{deeper}", f => f);
                        tracked.Add(new Tracked(type, fields));
                        var values = new JsonObject();
                        foreach (var (value, field) in fields)
                        {
                            values[field] = value;
                        }
                        values["in"] = deeper == 0 ? new JsonArray() : new JsonArray(Of(Pick(types.Keys), deeper - 1));
                        return new JsonObject { ["type"] = type, ["key"] = "a", ["fields"] = values };
                    }
                    var data = new JsonObject { ["sections"] = new JsonArray(Of(key, random.Next(3))) };
                    stored.Add((data, revision, tracked, data, data));
                }
            }
        }
        Assert.True(refusals > programs / 20 && named > programs / 20 && back > programs / 10, $"{refusals} refused, {named} named, {back} back");

        static IEnumerable<JsonObject> Components(JsonObject values) => (values["sections"] ?? values["in"])!.AsArray().Select(c => c!.AsObject()).SelectMany(c => Components(c["fields"]!.AsObject()).Prepend(c));

        static Tracked After(Tracked component, Dictionary<string, Dictionary<string, string?>> last, Dictionary<string, (string[] From, Dictionary<string, string?> Fields)> was, Dictionary<string, (string[] From, Dictionary<string, string?> Fields)> now)
        {
            // The type of before that one is renamed from in this deploy.
            string? Renamed(string key) => was.ContainsKey(key) ? null : now[key].From.FirstOrDefault(was.ContainsKey);
            var key = now.ContainsKey(component.Type) ? component.Type : now.Keys.FirstOrDefault(k => Renamed(k) == component.Type) ?? now.FirstOrDefault(t => t.Value.From.Contains(component.Type)).Key;
            if (key is null)
            {
                return component;
            }
            var (current, before) = (now[key].Fields, last[component.Type]);
            var own = Renamed(key) is { } renamed ? renamed == component.Type : key == component.Type;
            return component with
            {
                Type = key,
                Fields = component.Fields.Select(f => (f.Key, Field: current.ContainsKey(f.Value) ? f.Value : own ? current.FirstOrDefault(c => c.Value == f.Value && !before.ContainsKey(c.Key)).Key : null))
                    .Where(f => f.Field is not null).ToDictionary(f => f.Key, f => f.Field!),
            };
        }
    }

    private static ContentSchema Hashed(string spec, int revision, string link = "Link url")
    {
        var manifest = JsonNode.Parse(Holding(spec, link).Json)!;
        manifest["hash"] = $"sha256:{revision}";
        return ContentSchema.Parse(manifest.ToJsonString());
    }

    /// <summary>What a plan says of a key that goes to another field: whose the stored values are (#345).</summary>
    [Theory]
    [InlineData("p -> q<p", "q<p p", SchemaStepKind.AddField, "p", "'p' was an earlier key of 'q': values stored under it before this stay that field's, and drafts move to 'q'")]
    [InlineData("p -> q<p", "q p", SchemaStepKind.AddField, "p", "'p' was an earlier key of 'q'")]
    [InlineData("p -> q<p", "p r<q", SchemaStepKind.AddField, "p", "'p' was an earlier key of 'r'")]
    [InlineData("p s -> q<p s", "q p<s", SchemaStepKind.Rename, "p", "'p' was an earlier key of 'q'")]
    public void A_plan_says_whose_the_values_under_a_key_used_again_are(string revisions, string now, SchemaStepKind kind, string key, string says)
    {
        var models = revisions.Split(" -> ").Append(now).Select(f => Holding($"{f} o:Link", $"Link {f}")).ToArray();
        models[^2].AttachHistory(new SchemaHistory(History(models[..^1]), new Dictionary<string, int>()));

        var plan = SchemaPlanner.Plan(models[^2], models[^1]);

        Assert.True(plan.CanApply);
        Assert.DoesNotContain(plan.Steps, s => s.Destructive);
        foreach (var step in new[] { Assert.Single(plan.Steps, s => s.Type == "article" && s.Field == key && s.Kind == kind), Assert.Single(plan.Steps, s => s.Object == "Link" && s.Field == key && s.Kind == kind) })
        {
            Assert.Contains(says, step.Description, StringComparison.Ordinal);
            Assert.Contains(step.Actions, a => a.Kind == SchemaActionKind.RewriteDrafts);
        }
    }

    /// <summary>A field renamed in the deploy that gives its key to another field: nothing stored says which of the two a value is of.</summary>
    [Theory]
    [InlineData("p", "q<p p")]
    [InlineData("p", "q=enum<p p")]
    [InlineData("p", "q<p p=enum")]
    [InlineData("p s", "q<p p<s")]
    public void A_field_renamed_as_its_key_goes_to_another_is_refused(string before, string now)
    {
        var (applied, code) = (Holding($"{before} o:Link", $"Link {before}"), Holding($"{now} o:Link", $"Link {now}"));

        var plan = SchemaPlanner.Plan(applied, code);

        Assert.False(plan.CanApply);
        foreach (var (path, step) in new[] { ("article", Assert.Single(plan.Steps, s => s is { Type: "article", Field: "q", Supported: false })), ("Link", Assert.Single(plan.Steps, s => s is { Object: "Link", Field: "q", Supported: false })) })
        {
            Assert.Equal((SchemaStepKind.Unsupported, false, false), (step.Kind, step.ConsumerSafe, step.ExpandCompatible));
            Assert.Equal($"Rename '{path}.p' to 'q' and use the key 'p' for another field in the same deploy: nothing stored says which of the two a value is of (deploy the rename first, and add the new 'p' " +
                "in a later deploy; or, if 'p' is still the same field, take [RenamedFrom(\"p\")] off 'q')", step.Description);
        }
    }

    /// <summary>A plan from the last of <paramref name="revisions"/> (its objects, <c>a</c> a Link and <c>b</c> a Card), with their key history, to one object type on both fields.</summary>
    private static (SchemaPlan Plan, ContentSchema Applied, ContentSchema Code) Merge(string revisions, string merged)
    {
        var models = revisions.Split(" -> ").Select(objects => Holding("a:Link b:Card", objects)).ToArray();
        var applied = models[^1];
        applied.AttachHistory(new SchemaHistory(History(models), new Dictionary<string, int>()));
        var name = merged.Split(' ')[0];
        var code = Holding($"a:{name} b:{name}", merged);
        return (SchemaPlanner.Plan(applied, code), applied, code);
    }

    /// <summary>Two object classes that read a stored key differently, now or before: which of them a value is of is stored nowhere, so they don't become one.</summary>
    [Theory]
    // An earlier key of a field in one is a field in the other, whether the attribute is still there or not.
    [InlineData("Link label; Card label -> Link label; Card caption<label", "Nav label caption", "label")]
    [InlineData("Link label; Card label -> Link label; Card caption<label -> Link label; Card caption", "Nav label caption", "label")]
    // An earlier key of two fields, one of which the class still names, or neither.
    [InlineData("Link x; Card x -> Link y<x; Card z<x", "Nav y<x z", "x")]
    [InlineData("Link x; Card x -> Link y<x; Card z<x", "Nav y z", "x")]
    // Two fields of the one class name it, in either order.
    [InlineData("Link label; Card label -> Link text<label; Card label", "Nav text<label caption<label", "label")]
    [InlineData("Link label; Card label -> Link text<label; Card label", "Nav caption<label text<label", "label")]
    // Removed from one, a field in the other; removed and added again in one, always a field in the other.
    [InlineData("Link label note; Card label note -> Link label note; Card label", "Nav label note", "note")]
    [InlineData("Link note; Card label note -> Link note; Card label -> Link note; Card label note", "Nav label note", "note")]
    // Removed from one by the merge itself, an earlier key in the other.
    [InlineData("Link x y; Card x -> Link x y; Card y<x -> Link x y; Card y", "Nav y", "x")]
    // One of the classes keeps its name.
    [InlineData("Link note label; Card note label -> Link label; Card note label", "Link note label", "note")]
    public void Two_plain_object_classes_that_read_a_key_differently_do_not_become_one(string revisions, string merged, string key)
    {
        var (plan, _, _) = Merge(revisions, merged);

        var step = Assert.Single(plan.Steps, s => !s.Supported);
        var name = merged.Split(' ')[0];
        Assert.Equal((SchemaStepKind.Unsupported, name), (step.Kind, step.Object));
        Assert.Equal($"Make the object types 'Link' and 'Card' one, '{name}': the stored key '{key}' isn't the same in each of them (renamed, removed or used again in one), and nothing stored says which of them " +
            $"a value is of (keep them apart, add new fields of type '{name}', migrate the content with a content migration, then retire the old fields)", step.Description);
        Assert.False(plan.CanApply || step.ConsumerSafe || step.ExpandCompatible || step.Destructive);

        // What it says to do instead: the classes stay apart, and a new field has the new one.
        var models = revisions.Split(" -> ");
        var objects = models[^1].Split("; ").Where(o => !merged.StartsWith(o.Split(' ')[0] + " ", StringComparison.Ordinal));
        var applied = Holding("a:Link b:Card", models[^1]);
        applied.AttachHistory(new SchemaHistory(History([.. models.Select(m => Holding("a:Link b:Card", m))]), new Dictionary<string, int>()));
        var held = merged.StartsWith("Link ", StringComparison.Ordinal) ? "a:Link b:Card c:Link" : "a:Link b:Card c:Nav";
        Assert.DoesNotContain(SchemaPlanner.Plan(applied, Holding(held, string.Join("; ", objects.Append(merged)))).Steps, s => !s.Supported);
    }

    /// <summary>Classes that do become one, with the field each stored key is read as, and until which revision it was another's or none's (<c>key:field@revision</c>).</summary>
    [Theory]
    [InlineData("Link label; Card label", "Nav label", "label:label")]
    [InlineData("Link label; Card title", "Nav label title", "label:label title:title")]
    // Earlier keys only one has, or that are the same field's in both, and keys both have removed.
    [InlineData("Link label; Card title -> Link words<label; Card words<title", "Nav words", "label:words title:words")]
    [InlineData("Link label note; Card label note -> Link words<label; Card words<label", "Nav caption<words", "label:caption words:caption note:")]
    [InlineData("Link label; Card label note -> Link label; Card label", "Card label", "label:label note:")]
    // A removed key only one had, added again now or before.
    [InlineData("Link label; Card label note -> Link label; Card label", "Nav label note", "label:label note:note@4")]
    [InlineData("Link label; Card label note -> Link label; Card label -> Link label; Card label note", "Nav label note", "label:label note:note@3")]
    // Only one ever had the key, and the class makes it a field of its own: what is stored under it stays the renamed field's.
    [InlineData("Link caption; Card label -> Link caption; Card caption<label", "Nav label caption", "label:label@4 caption:caption")]
    public void Two_plain_object_classes_with_no_such_key_become_one(string revisions, string merged, string reads)
    {
        var (plan, applied, code) = Merge(revisions, merged);

        Assert.DoesNotContain(plan.Steps, s => !s.Supported);
        var history = SchemaHistory.Fold(applied.History.Data, applied, code, 4);
        var obj = code.With(new SchemaHistory(history, new Dictionary<string, int>())).Objects.Single();
        Assert.Equal(reads, string.Join(' ', reads.Split(' ').Select(r => r.Split(':')[0]).Select(key =>
            $"{key}:{obj.Fields.FirstOrDefault(f => f.ReadKeys.Contains(key))?.Key}{(history.ObjectTaken?.GetValueOrDefault(obj.Name)?.GetValueOrDefault(key) is { } taken ? $"@{taken[^1].Until}" : "")}")));
    }

    [Fact]
    public void A_plain_objects_class_and_its_enums_members_change_in_one_deploy()
    {
        var steps = ObjectSteps(Holding("a:Link", "Link mood=enum label<title"), Holding("a:Nav", "Nav mood=enum label", "draft"));

        Assert.Equal(["AlterField Nav.mood", "AlterField Nav.label"], Named(steps));
        Assert.StartsWith("Change 'Nav.mood': remove the member(s) live", steps[0].Description, StringComparison.Ordinal);
        Assert.Contains("earlier key 'title'", steps[1].Description, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("draft", "remove the member(s) live", true)]
    [InlineData("draft live gone", "add the member(s) gone", false)]
    [InlineData("draft gone", "remove the member(s) live, add the member(s) gone", true)]
    public void An_enum_member_removed_or_added_in_a_plain_object_is_the_step_a_types_field_has(string members, string change, bool checks)
    {
        // Held by the type, by an object in it, and by two of its fields: one step for the object's field.
        const string Objects = "Seo link:Link; Link label mood=enum";
        var plan = SchemaPlanner.Plan(Holding("a:Seo b:Link own=enum", Objects), Holding("a:Seo b:Link own=enum", Objects, members));

        var own = Assert.Single(plan.Steps, s => s is { Type: "article", Field: "own" });
        var step = Assert.Single(plan.Steps, s => s.Object is not null);
        Assert.Equal(["AlterField Link.mood"], Named([step]));
        Assert.StartsWith($"Change 'Link.mood': {change}", step.Description, StringComparison.Ordinal);
        Assert.Equal(own with { Type = null, Object = "Link", Field = "mood", Description = own.Description.Replace("article.own", "Link.mood", StringComparison.Ordinal) }, step with { Actions = own.Actions, Affected = own.Affected });
        Assert.Empty(step.Actions);
        Assert.Equal(checks ? SchemaCheck.Values : SchemaCheck.None, step.Check);
        Assert.False(step.ConsumerSafe || step.ExpandCompatible || step.Destructive);
    }

    /// <summary>
    /// Members of an enum are renamed, merged, removed and their keys used again, a deploy at a time, with the attributes kept or not and the enum's class renamed at times (#352):
    /// what each model wrote reads, by every later one, as the member it was written as, while there is one. So do drafts, which a plan rewrites when they say it no more.
    /// </summary>
    [Fact]
    public void Every_version_is_read_as_the_member_it_was_written_as_whatever_the_keys_were_and_are()
    {
        const string Held = "a:Seo own=enum", Objects = "Seo mood=enum";
        string[] keys = ["p", "q", "r", "s", "t"];
        var reused = 0;
        for (var seed = 0; seed < 400; seed++)
        {
            var random = new Random(seed);
            var members = new List<(int Id, string Key, string[] From)> { (0, "p", []), (1, "q", []) };
            var (next, name) = (2, "Mood");
            var merged = new Dictionary<int, int>();
            int Now(int id) => merged.TryGetValue(id, out var into) ? Now(into) : id;
            var (revisions, versions, drafts, log) = (new Dictionary<string, int>(), new List<(string Hash, int Id, string Key)>(), new List<(int Id, JsonObject Data)>(), new List<string>());
            var documents = new List<(int Id, string Held)>();
            var (history, applied) = (new SchemaHistoryData(), (ContentSchema?)null);
            for (var revision = 1; revision <= 7; revision++)
            {
                if (revision > 1)
                {
                    var before = members.Select(m => m.Key).ToHashSet();
                    var now = new List<(int Id, string Key, string[] From)>();
                    string? Free() => keys.Where(k => !before.Contains(k) && now.All(m => m.Key != k)).OrderBy(_ => random.Next()).FirstOrDefault();
                    foreach (var member in members)
                    {
                        var from = random.Next(3) == 0 ? [] : member.From;
                        switch (random.Next(10))
                        {
                            case 0 or 1 or 2 or 3 when Free() is { } key:
                                // Not with a key another member has: a new member that names it is that one renamed.
                                now.Add((member.Id, key, [member.Key, .. from.Where(k => k != key && !before.Contains(k))]));
                                break;
                            case 4 when members.Count > 1:
                                break;
                            default:
                                now.Add(member with { From = from });
                                break;
                        }
                    }
                    if ((now.Count == 0 || random.Next(2) == 0) && Free() is { } fresh)
                    {
                        now.Add((next++, fresh, []));
                    }
                    now = [.. now.OrderBy(_ => random.Next())];
                    // One that goes while another names its key is that one's from now on.
                    foreach (var gone in members.Where(m => now.All(n => n.Id != m.Id && n.Key != m.Key)))
                    {
                        if (now.LastOrDefault(n => n.From.Contains(gone.Key)) is { From: not null } into)
                        {
                            merged[gone.Id] = into.Id;
                        }
                    }
                    members = now;
                    name = random.Next(6) == 0 ? name == "Mood" ? "Tone2" : "Mood" : name;
                }
                var spec = string.Join(' ', members.Select(m => m.From.Length == 0 ? m.Key : $"{m.Key}<{string.Join('|', m.From)}"));
                log.Add($"{name}: {spec}");
                var manifest = JsonNode.Parse(Holding(Held, Objects, spec, name).Json)!;
                manifest["hash"] = $"sha256:{revision}";
                var bare = ContentSchema.Parse(manifest.ToJsonString());
                var plan = SchemaPlanner.Plan(applied, bare);
                history = SchemaHistory.Fold(history, applied, bare, revision);
                revisions[bare.Hash] = revision;
                var code = bare.With(new SchemaHistory(SchemaHistory.Parse(new SchemaHistory(history, revisions).Serialize()), revisions));
                var article = code.FindType("article")!;
                static JsonObject Values(string key) => new() { ["own"] = key, ["a"] = new JsonObject { ["mood"] = key } };
                string Read(JsonObject data)
                {
                    var (own, inside) = ((string)article.FindField("own")!.UpgradeValue(data["own"])!, (string)article.FindField("a")!.UpgradeValue(data["a"])!["mood"]!);
                    Assert.Equal(own, inside);
                    return own;
                }
                if (plan.Steps.Any(s => s.Actions.Any(a => a.Kind == SchemaActionKind.RewriteDrafts)))
                {
                    reused++;
                    drafts = [.. drafts.Select(d => (d.Id, Values(Read(code.History.Rekey(article, d.Data, revision - 1)))))];
                }
                // Documents are read as they are: a plan has them written again when a member is renamed, and needn't when a key is used again.
                if (plan.Steps.Any(s => s.Actions.Any(a => a.Kind == SchemaActionKind.RebuildDocuments)))
                {
                    documents = [.. versions.Select(v => (v.Id, Read(code.History.Rekey(article, Values(v.Key), v.Hash))))];
                }
                foreach (var member in members)
                {
                    versions.Add((code.Hash, member.Id, member.Key));
                    documents.Add((member.Id, member.Key));
                    drafts.Add((member.Id, Values(member.Key)));
                }
                foreach (var (hash, id, key) in versions)
                {
                    if (members.FirstOrDefault(m => m.Id == Now(id)) is { Key: { } expected })
                    {
                        Assert.True(Read(code.History.Rekey(article, Values(key), hash)) == expected, $"seed {seed}, {hash} '{key}' isn't '{expected}': {string.Join(" / ", log)}");
                    }
                }
                foreach (var (id, held) in documents)
                {
                    if (members.FirstOrDefault(m => m.Id == Now(id)) is { Key: { } expected })
                    {
                        Assert.True(held == expected, $"seed {seed}, a document's '{held}' isn't '{expected}': {string.Join(" / ", log)}");
                    }
                }
                foreach (var (id, data) in drafts)
                {
                    if (members.FirstOrDefault(m => m.Id == Now(id)) is { Key: { } expected })
                    {
                        Assert.True(Read(data) == expected, $"seed {seed}, a draft's '{data["own"]}' isn't '{expected}': {string.Join(" / ", log)}");
                    }
                }
                applied = code;
            }
        }
        Assert.True(reused > 100, $"{reused} plans used a key again");
    }

    /// <summary>
    /// The same where fields move between enums, and enum classes become one or are split (#352): a value follows its key, or the rename the plan says, one deploy after the other in the enum
    /// its field had then, whatever other fields' enums did.
    /// </summary>
    [Fact]
    public void Every_version_is_read_as_the_member_it_was_written_as_whatever_enums_its_field_has_had()
    {
        string[] keys = ["p", "q", "r", "s", "t"], names = ["Mood", "Pace", "Feel"];
        var (moved, merged, reused, gone, unstored) = (0, 0, 0, 0, 0);
        for (var seed = 0; seed < 1200; seed++)
        {
            // In every other program little is stored, so the plan's analysis finds nothing for some steps.
            var (random, stores) = (new Random(seed), new Random(~seed));
            // Each field has an enum of its own to begin with. The first is also in an object.
            string[] fields = ["own", "other"], of = ["Mood", "Pace"];
            var enums = new Dictionary<string, List<(string Key, string[] From)>> { ["Mood"] = [("p", []), ("q", [])], ["Pace"] = [("p", []), ("q", [])] };
            var (revisions, log) = (new Dictionary<string, int>(), new List<string>());
            // The revision each field came to the enum it has.
            int[] came = [1, 1];
            // What each version, draft and document of a field stored, and the member it is now: null once that is gone. Then the key it had last, while no member has that, or the one
            // stored, or names either: until then it is no member's (#402).
            var versions = new List<(string Hash, int Field, string Key, string? Now, string? Gone)>();
            var drafts = new List<(int Field, string Key, string? Now)>();
            var documents = new List<(int Version, string Held)>();
            var (history, applied) = (new SchemaHistoryData(), (ContentSchema?)null);
            for (var revision = 1; revision <= 7; revision++)
            {
                if (revision > 1)
                {
                    var before = enums.ToDictionary(e => e.Key, e => e.Value.Select(m => m.Key).ToHashSet());
                    var had = of.Select(name => before[name]).ToArray();
                    var was = of.ToArray();
                    foreach (var name in enums.Keys.ToList())
                    {
                        enums[name] = Next(random, keys, enums[name], late: true);
                    }
                    switch (random.Next(5))
                    {
                        // A field moves to the enum the other has.
                        case 0 when of[0] != of[1]:
                            var mover = random.Next(2);
                            of[mover] = of[1 - mover];
                            moved++;
                            break;
                        // Two classes become one, under another name or that of one of them.
                        case 1 when of[0] != of[1]:
                            var into = names[random.Next(3)];
                            enums[into] = [.. enums[of[0]].Concat(enums[of[1]]).GroupBy(m => m.Key).Select(g => (g.Key, g.SelectMany(m => m.From).Distinct().ToArray()))];
                            of = [into, into];
                            merged++;
                            break;
                        // And one is split.
                        case 2 when of[0] == of[1]:
                            var apart = names.Where(n => n != of[0]).ElementAt(random.Next(2));
                            enums[apart] = [.. enums[of[0]].Select(m => (m.Key, random.Next(2) == 0 ? [] : m.From))];
                            of[random.Next(2)] = apart;
                            break;
                    }
                    enums = enums.Where(e => of.Contains(e.Key)).ToDictionary();
                    came = [.. came.Select((c, i) => of[i] == was[i] ? c : revision)];
                    string? Now(int field, string? key)
                    {
                        var members = enums[of[field]];
                        if (key is null || members.Any(m => m.Key == key))
                        {
                            return key;
                        }
                        var naming = members.Where(m => m.From.Contains(key)).Select(m => m.Key).ToList();
                        return naming.LastOrDefault(m => !had[field].Contains(m)) ?? naming.LastOrDefault();
                    }
                    versions = [.. versions.Select(v => (v with { Now = Now(v.Field, v.Now), Gone = v.Now ?? v.Gone }) is { Now: null, Gone: { } last } gone &&
                        !enums[of[v.Field]].Any(m => m.From.Append(m.Key).Intersect([last, v.Key]).Any()) ? gone : v with { Now = Now(v.Field, v.Now), Gone = null })];
                    drafts = [.. drafts.Select(d => d with { Now = Now(d.Field, d.Now) })];
                }
                var specs = enums.Select(e => $"{e.Key} {string.Join(' ', e.Value.Select(m => m.From.Length == 0 ? m.Key : $"{m.Key}<{string.Join('|', m.From)}"))}").ToArray();
                log.Add($"{string.Join(' ', of)}: {string.Join("; ", specs)}");
                var manifest = JsonNode.Parse(Holding($"a:Seo own={of[0]} other={of[1]}", $"Seo mood={of[0]} pace={of[1]}", mood: "Unused", enums: specs).Json)!;
                manifest["hash"] = $"sha256:{revision}";
                var bare = ContentSchema.Parse(manifest.ToJsonString());
                var plan = SchemaPlanner.Plan(applied, bare);
                history = SchemaHistory.Fold(history, applied, bare, revision);
                revisions[bare.Hash] = revision;
                var code = bare.With(new SchemaHistory(SchemaHistory.Parse(new SchemaHistory(history, revisions).Serialize()), revisions));
                var article = code.FindType("article")!;
                static JsonObject Values(int field, string key) => new() { [field == 0 ? "own" : "other"] = key, ["a"] = new JsonObject { [field == 0 ? "mood" : "pace"] = key } };
                string Read(int field, JsonObject data)
                {
                    var own = (string)article.FindField(fields[field])!.UpgradeValue(data[fields[field]])!;
                    Assert.Equal(own, (string)article.FindField("a")!.UpgradeValue(data["a"])![field == 0 ? "mood" : "pace"]!);
                    return own;
                }
                Assert.DoesNotContain(plan.Steps, s => !s.Supported);
                if (plan.Steps.Any(s => s.Actions.Any(a => a.Kind == SchemaActionKind.RewriteDrafts)))
                {
                    reused++;
                    drafts = [.. drafts.Select(d => d with { Key = Read(d.Field, code.History.Rekey(article, Values(d.Field, d.Key), revision - 1)) })];
                }
                // As the analysis: a step about a former member isn't in the plan when nothing stored reads as it.
                var steps = plan.Steps.Where(s => s.Check != SchemaCheck.FormerMember || Stored(s)).ToList();
                unstored += plan.Steps.Count - steps.Count;
                bool Stored(SchemaStep step)
                {
                    var set = step.Object is null ? applied!.FindType("article")! : (IFieldSet)applied!.Objects.Single(o => o.Name == step.Object);
                    var its = applied.History.KeysReadAs(set, step.Field!, step.StoredMember!);
                    var field = step.Field is "own" or "mood" ? 0 : 1;
                    return versions.Any(v => v.Field == field && its.Contains(v.Key));
                }
                if (steps.Any(s => s.Actions.Any(a => a.Kind == SchemaActionKind.RebuildDocuments)))
                {
                    documents = [.. versions.Select((v, i) => (i, Read(v.Field, code.History.Rekey(article, Values(v.Field, v.Key), v.Hash))))];
                }
                for (var field = 0; field < 2; field++)
                {
                    foreach (var (key, _) in enums[of[field]])
                    {
                        if (seed % 2 == 1 && stores.Next(5) != 0)
                        {
                            continue;
                        }
                        documents.Add((versions.Count, key));
                        versions.Add((code.Hash, field, key, key, null));
                        drafts.Add((field, key, key));
                    }
                }
                foreach (var (hash, field, key, _, _) in versions.Where(v => v.Gone is not null))
                {
                    gone++;
                    var read = Read(field, code.History.Rekey(article, Values(field, key), hash));
                    Assert.False(enums[of[field]].Any(m => m.Key == read), $"seed {seed}, {hash} {fields[field]} '{key}' is '{read}', which it never was: {string.Join(" / ", log)}");
                }
                foreach (var (hash, field, key, now, _) in versions.Where(v => v.Now is not null))
                {
                    var read = Read(field, code.History.Rekey(article, Values(field, key), hash));
                    Assert.True(read == now, $"seed {seed}, {hash} {fields[field]} '{key}' is '{read}', not '{now}': {string.Join(" / ", log)}");
                }
                foreach (var (version, held) in documents.Where(d => versions[d.Version].Now is not null))
                {
                    Assert.True(held == versions[version].Now, $"seed {seed}, a document's {fields[versions[version].Field]} '{held}' isn't '{versions[version].Now}': {string.Join(" / ", log)}");
                }
                // Whatever it was written as, a document holds the member its version is read as (#406): filters and counts go by it. But for a key that was renamed in an enum the
                // field left, and is a member again in the one it has: that one's history has nothing of it.
                foreach (var (version, held) in documents)
                {
                    var (hash, field, key, _, _) = versions[version];
                    var read = Read(field, code.History.Rekey(article, Values(field, key), hash));
                    Assert.True(held == read || !enums[of[field]].Any(m => m.Key == held || m.Key == read) || (read == key && revisions[hash] < came[field]),
                        $"seed {seed}, a document's {fields[field]} '{held}' is read as '{read}' from {hash} '{key}': {string.Join(" / ", log)}");
                }
                foreach (var (field, key, now) in drafts.Where(d => d.Now is not null))
                {
                    var read = Read(field, Values(field, key));
                    Assert.True(read == now, $"seed {seed}, a draft's {fields[field]} '{key}' is '{read}', not '{now}': {string.Join(" / ", log)}");
                }
                applied = code;
            }
        }
        Assert.True(moved > 100 && merged > 100 && reused > 100 && gone > 100 && unstored > 100, $"{moved} moves, {merged} merges, {gone} values of no member, {reused} plans rewrote drafts, {unstored} steps of nothing stored");
    }

    /// <summary>An enum's next members: some renamed, removed or added, with the attributes kept or not.</summary>
    private static List<(string Key, string[] From)> Next(Random random, string[] keys, List<(string Key, string[] From)> members, bool late = false)
    {
        var before = members.Select(m => m.Key).ToHashSet();
        var now = new List<(string Key, string[] From)>();
        string? Free() => keys.Where(k => !before.Contains(k) && now.All(m => m.Key != k)).OrderBy(_ => random.Next()).FirstOrDefault();
        foreach (var member in members)
        {
            var from = random.Next(3) == 0 ? [] : member.From;
            switch (random.Next(10))
            {
                case 0 or 1 or 2 when Free() is { } key:
                    now.Add((key, [member.Key, .. from.Where(k => k != key && !before.Contains(k))]));
                    break;
                case 3 when members.Count > 1:
                    break;
                default:
                    now.Add((member.Key, from));
                    break;
            }
        }
        if ((now.Count == 0 || random.Next(2) == 0) && Free() is { } fresh)
        {
            now.Add((fresh, []));
        }
        // An attribute that comes a deploy or more after the member it names went (#406), also one another member has had renamed.
        if (late && random.Next(4) == 0 && keys.Where(k => !before.Contains(k) && now.All(m => m.Key != k)).OrderBy(_ => random.Next()).FirstOrDefault() is { } former)
        {
            var at = random.Next(now.Count);
            now[at] = (now[at].Key, [.. now[at].From.Append(former).Distinct()]);
        }
        return [.. now.OrderBy(_ => random.Next())];
    }

    /// <summary>
    /// Two plain object classes, each with an enum field that can move between enums, become one (#402): unless the plan refuses it, every version is read as the member it was written as (or no
    /// member, once that is gone).
    /// </summary>
    [Fact]
    public void Object_classes_that_become_one_read_every_member_key_right()
    {
        string[] keys = ["p", "q", "r", "s"];
        var (accepted, refusals) = (0, 0);
        for (var seed = 0; seed < 600; seed++)
        {
            var random = new Random(seed);
            string[] of = ["Mood", "Pace"];
            var enums = new Dictionary<string, List<(string Key, string[] From)>> { ["Mood"] = [("p", []), ("q", [])], ["Pace"] = [("p", []), ("q", [])] };
            var (revisions, log) = (new Dictionary<string, int>(), new List<string>());
            var versions = new List<(string Hash, int Field, string Key, string? Now, string? Gone)>();
            var (history, applied) = (new SchemaHistoryData(), (ContentSchema?)null);
            var last = random.Next(3, 8);
            for (var revision = 1; revision <= last; revision++)
            {
                var had = of.Select(name => enums[name].Select(m => m.Key).ToHashSet()).ToArray();
                if (revision > 1)
                {
                    foreach (var name in enums.Keys.ToList())
                    {
                        enums[name] = Next(random, keys, enums[name]);
                    }
                    var to = random.Next(2);
                    of = revision == last ? [of[to], of[to]] : random.Next(3) == 0 ? [of[random.Next(2)], of[1]] : random.Next(3) == 0 ? [of[0], of[random.Next(2)]] : of;
                    versions = [.. versions.Select(v => (v with { Now = Now(v.Field, v.Now), Gone = v.Now ?? v.Gone }) is { Now: null, Gone: { } gone } none &&
                        !enums[of[v.Field]].Any(m => m.From.Append(m.Key).Intersect([gone, v.Key]).Any()) ? none : v with { Now = Now(v.Field, v.Now), Gone = null })];
                }
                string? Now(int field, string? key)
                {
                    var members = enums[of[field]];
                    if (key is null || members.Any(m => m.Key == key))
                    {
                        return key;
                    }
                    var naming = members.Where(m => m.From.Contains(key)).Select(m => m.Key).ToList();
                    return naming.LastOrDefault(m => !had[field].Contains(m)) ?? naming.LastOrDefault();
                }
                ContentSchema Model(IEnumerable<KeyValuePair<string, List<(string Key, string[] From)>>> with)
                {
                    var specs = with.Select(e => $"{e.Key} {string.Join(' ', e.Value.Select(m => m.From.Length == 0 ? m.Key : $"{m.Key}<{string.Join('|', m.From)}"))}").ToArray();
                    log.Add($"{string.Join(' ', of)}: {string.Join("; ", specs)}");
                    var manifest = JsonNode.Parse((revision == last ? Holding("a:Nav b:Nav", $"Nav mood={of[0]}", mood: "Unused", enums: specs)
                        : Holding("a:Link b:Card", $"Link mood={of[0]}; Card mood={of[1]}", mood: "Unused", enums: specs)).Json)!;
                    manifest["hash"] = $"sha256:{revision}";
                    return ContentSchema.Parse(manifest.ToJsonString());
                }
                var bare = Model(enums);
                var refused = SchemaPlanner.Plan(applied, bare).Steps.Where(s => !s.Supported).ToList();
                Assert.All(refused, s => Assert.Equal(("Nav", last), (s.Object, revision)));
                revisions[bare.Hash] = revision;
                if (refused.Count > 0)
                {
                    refusals++;
                    break;
                }
                history = SchemaHistory.Fold(history, applied, bare, revision);
                var code = bare.With(new SchemaHistory(SchemaHistory.Parse(new SchemaHistory(history, revisions).Serialize()), revisions));
                foreach (var (hash, field, key, now, gone) in versions.Where(v => v.Now is not null || v.Gone is not null))
                {
                    var article = code.FindType("article")!;
                    string at = field == 0 ? "a" : "b", from = field == 0 ? "Link" : "Card";
                    var read = (string)article.FindField(at)!.UpgradeValue(code.History.Rekey(article, new JsonObject { [at] = new JsonObject { ["mood"] = key } }, hash)[at])!["mood"]!;
                    var right = now is not null ? read == now : enums[of[field]].All(m => m.Key != read);
                    accepted += revision == last ? 1 : 0;
                    Assert.True(right, $"seed {seed}, {hash} {from} '{key}' is '{read}', not '{now}': {string.Join(" / ", log)}");
                }
                for (var field = 0; field < 2 && revision < last; field++)
                {
                    versions.AddRange(enums[of[field]].Select(m => (code.Hash, field, m.Key, (string?)m.Key, (string?)null)));
                }
                applied = code;
            }
        }
        Assert.True(accepted > 1000 && refusals > 100, $"{accepted} versions read, {refusals} refused");
    }

    /// <summary>
    /// A field that moves to an enum that once renamed a key the field still holds, with the attribute gone (#402): the key is of no member there, until the model says so. The enum's own
    /// fields go on reading it, and so does one that was of it when the member was renamed, wherever it has been since.
    /// </summary>
    [Fact]
    public void A_field_that_moves_to_another_enum_reads_none_of_its_earlier_renames()
    {
        static ContentSchema Model(string own, string mood, string pace = "calm loud") =>
            Holding($"a:Seo own={own} other=Mood", $"Seo mood={own}", mood: "Unused", enums: [$"Mood {mood}", $"Pace {pace}"]);
        ContentSchema[] models =
        [
            Model("Pace", "calm loud"), Model("Pace", "quiet<calm loud"), Model("Pace", "quiet loud"), Model("Mood", "quiet loud"),
            // Its own renames count from then on; and a field that goes away and comes back has what it had.
            Model("Mood", "still<quiet loud"), Model("Pace", "still loud", "still loud"), Model("Mood", "still loud", "still loud"), Model("Mood", "still<calm loud", "still loud"),
        ];
        var move = SchemaPlanner.Plan(models[2].With(new SchemaHistory(History(models[..3]), new Dictionary<string, int>())), models[3]);
        var step = Assert.Single(move.Steps, s => s is { Type: "article", Field: "own" });
        Assert.Contains("remove the member(s) calm, add the member(s) quiet", step.Description, StringComparison.Ordinal);

        Assert.Equal("calm quiet", Read(4, "calm", 1));
        Assert.Equal("calm still", Read(5, "calm", 1));
        Assert.Equal("still still", Read(5, "quiet", 4));
        Assert.Equal("calm still", Read(7, "calm", 1));
        Assert.Equal("still still", Read(7, "quiet", 4));
        // With [RenamedFrom] the model says so itself.
        Assert.Equal("still still", Read(8, "calm", 1));

        Assert.Equal([(SchemaStepKind.Rename, "article", "own", "calm"), (SchemaStepKind.Rename, "Seo", "mood", "calm")],
            Become(models[..7], models[7], out _).Where(s => s.Check == SchemaCheck.FormerMember).Select(s => (s.Kind, s.Type ?? s.Object!, s.Field!, s.From!)));

        // Pruned before the move, the key is still not the other enum's.
        ContentSchema[] gone = [Model("Pace", "calm loud"), Model("Pace", "quiet<calm loud", "loud"), Model("Pace", "quiet loud", "loud"), Model("Mood", "quiet loud", "loud")];
        Assert.Null(new SchemaHistory(History(gone), new Dictionary<string, int>()).EarlierMembers(gone[^1].FindType("article")!, gone[^1].FindType("article")!.FindField("own")!).GetValueOrDefault("calm"));

        // What a key stored under a revision reads as in 'own' and the object, and in 'other', by the model of a later one.
        string Read(int model, string key, int stored)
        {
            var revisions = models.Take(model).Select((m, i) => (m.Hash, i + 1)).ToDictionary(m => m.Hash, m => m.Item2);
            var code = models[model - 1].With(new SchemaHistory(History(models[..model]), revisions));
            var article = code.FindType("article")!;
            var data = code.History.Rekey(article, new JsonObject { ["own"] = key, ["other"] = key, ["a"] = new JsonObject { ["mood"] = key } }, models[stored - 1].Hash);
            Assert.Equal((string?)article.FindField("own")!.UpgradeValue(data["own"]), (string?)article.FindField("a")!.UpgradeValue(data["a"])!["mood"]);
            return $"{article.FindField("own")!.UpgradeValue(data["own"])} {article.FindField("other")!.UpgradeValue(data["other"])}";
        }
    }

    /// <summary>Object types that become one, of an enum that renamed a member before one of them had it (#402): refused, until the model says with the attribute that it is the same member.</summary>
    [Theory]
    [InlineData("calm loud", "Pace", "")]
    [InlineData("slow loud", "Pace", "")]
    // Of the enum already when they become one.
    [InlineData("calm loud", "Mood", "")]
    [InlineData("slow loud", "Mood", "")]
    [InlineData("calm loud", "Mood", "<calm")]
    public void Object_classes_of_an_enum_that_renamed_a_key_one_of_them_didnt_have_become_one_only_with_the_attribute(string pace, string moved, string attribute)
    {
        ContentSchema Model(string mood, string card) => Holding("a:Link b:Card", $"Link mood=Mood; Card mood={card}", mood: "Unused", enums: [$"Mood {mood}", $"Pace {pace}"]);
        var code = Holding("a:Nav b:Nav", "Nav mood=Mood", mood: "Unused", enums: [$"Mood quiet{attribute} loud"]);
        ContentSchema[] models = [Model("calm loud", "Pace"), Model("quiet<calm loud", "Pace"), Model("quiet loud", "Pace"), Model("quiet loud", moved)];

        var steps = Become(models, code, out var after).Where(s => !s.Supported).ToList();
        if (attribute.Length > 0)
        {
            Assert.Empty(steps);
            Assert.Equal("quiet", after.Objects.Single().FindField("mood")!.EnumRenames["calm"]);
            return;
        }
        var step = Assert.Single(steps);
        Assert.Contains("'Nav': the member key 'calm' in 'mood' isn't the same in each of them", step.Description, StringComparison.Ordinal);
    }

    /// <summary>Object types whose fields moved to the enum in different deploys say the same of the key: it is no member's, whenever that began.</summary>
    [Fact]
    public void Object_classes_that_read_a_key_as_no_member_become_one()
    {
        ContentSchema Model(string of, string card, string members) =>
            Holding("a:Link b:Card", $"Link mood={of}; Card mood={card}", mood: "Unused", enums: [$"Mood {members}", "Pace calm loud"]);
        ContentSchema[] models =
        [
            Model("Pace", "Pace", "calm loud"), Model("Pace", "Pace", "quiet<calm loud"), Model("Pace", "Pace", "quiet loud"), Model("Mood", "Pace", "quiet loud"), Model("Mood", "Mood", "quiet loud"),
        ];

        Assert.DoesNotContain(Become(models, Holding("a:Nav b:Nav", "Nav mood=Mood", mood: "Unused", enums: ["Mood quiet loud"]), out var after), s => !s.Supported);
        Assert.NotNull(after.History.MembersTakenIn(after.Objects.Single(), "mood"));
        Assert.False(after.Objects.Single().FindField("mood")!.EnumRenames.ContainsKey("calm"));
    }

    /// <summary>The plan from the last of some models to one more, with the history of them all.</summary>
    private static IReadOnlyList<SchemaStep> Become(ContentSchema[] models, ContentSchema code, out ContentSchema after)
    {
        after = code.With(new SchemaHistory(History([.. models, code]), new Dictionary<string, int>()));
        return SchemaPlanner.Plan(models[^1].With(new SchemaHistory(History(models), new Dictionary<string, int>())), code).Steps;
    }

    [Fact]
    public void A_member_that_goes_while_two_new_ones_name_it_is_the_last_ones()
    {
        var (applied, code) = (Holding("own=enum", "Seo label", "calm loud"), Holding("own=enum", "Seo label", "quiet<calm loud still<calm"));

        Assert.Contains(SchemaPlanner.Plan(applied, code).Steps, s => s.Description.StartsWith("Rename the member 'calm' of 'article.own' to 'still'", StringComparison.Ordinal));
        Assert.Equal("still", History(applied, code).Enums!["Mood"]["calm"]);
    }

    /// <summary>
    /// The keys whose reading a deploy changes though the applied model has no member under them (#406), after some deploys, each with the step that has the documents projected again, in a field
    /// and in an object; and that the next deploy with the same enum has none.
    /// </summary>
    [Theory]
    // The attribute comes a deploy after the member went, or more; and with a member of its own.
    [InlineData("calm loud; quiet loud; quiet<calm loud", "Rename calm to quiet", true)]
    [InlineData("calm loud; quiet loud; quiet loud; quiet<calm loud", "Rename calm to quiet", true)]
    [InlineData("calm loud; loud; quiet<calm loud", "Rename calm to quiet", false)]
    // In the deploy that renames the member again, and after one it was renamed to went.
    [InlineData("calm loud; quiet loud; still<quiet|calm loud", "Rename calm to still", false)]
    [InlineData("calm loud; quiet<calm loud; loud still; loud still<calm", "Rename calm to still", true)]
    // Two that name it: the last one's, and it stays the one's that had it.
    [InlineData("calm loud; quiet still loud; quiet<calm still<calm loud", "Rename calm to still", true)]
    [InlineData("calm loud; quiet<calm still loud; quiet<calm still<calm loud", "", true)]
    [InlineData("calm loud; quiet<calm still loud; quiet still<calm loud", "", true)]
    // The key is a member (again), so the attribute reads nothing.
    [InlineData("calm loud; quiet loud; quiet<calm loud calm", "", true)]
    [InlineData("calm loud; quiet loud; quiet loud calm; quiet<calm loud calm", "", true)]
    // The member it was renamed to comes back, or it is one again once that is gone.
    [InlineData("calm loud; quiet<calm loud; loud; quiet loud", "Rename calm to quiet", false)]
    [InlineData("calm loud; quiet<calm loud; loud; calm loud", "Again calm", false)]
    [InlineData("calm loud; quiet<calm loud; calm loud", "Again calm", false)]
    public void A_key_no_member_has_that_reads_as_another_than_before_has_the_documents_projected_again(string deploys, string expected, bool safe)
    {
        const string Held = "a:Seo own=enum", Objects = "Seo mood=enum";
        var models = deploys.Split("; ").Select((m, i) => Holding(Held, Objects, m, enums: [$"Deploy{i} x"])).ToArray();
        var steps = Become(models[..^1], models[^1], out var after).Where(s => s.Check == SchemaCheck.FormerMember).ToList();
        foreach (var its in new[] { steps.Where(s => s is { Type: "article", Field: "own" }), steps.Where(s => s is { Object: "Seo", Field: "mood" }) })
        {
            Assert.Equal(expected, string.Join(", ", its.Select(s => s.Kind == SchemaStepKind.Rename ? $"Rename {s.From} to {after.FindType("article")!.FindField("own")!.EnumRenames[s.From!]}" : $"Again {s.StoredMember}")));
            Assert.All(its, s => Assert.Equal((safe, safe, false), (s.ConsumerSafe, s.ExpandCompatible, s.Destructive)));
            // Each has the action itself: the analysis can leave the others out.
            Assert.All(its, s => Assert.Equal([(SchemaActionKind.RebuildDocuments, "article")], s.Actions.Select(a => (a.Kind, a.Type!))));
        }
        Assert.Equal(expected.Length == 0 ? 0 : 2 * expected.Split(", ").Length, steps.Count);

        Assert.Empty(Become(models, Holding(Held, Objects, deploys.Split("; ")[^1], enums: ["Deploy9 x"]), out _));
        // An older host that has the member goes on beside it.
        if (safe && expected.Length > 0)
        {
            var older = models[^2].With(after.History);
            Assert.Empty(SchemaPlanner.Incompatible(SchemaPlanner.Plan(older, after), after, older));
        }
    }

    [Theory]
    [InlineData("quiet<calm loud", "quiet<calm loud calm", "add the member(s) calm; Change 'article.own': use the key 'calm' again, an earlier key of the member 'quiet'", true)]
    [InlineData("quiet<calm loud", "quiet calm<loud", "use the key 'calm' again, an earlier key of the member 'quiet'", true)]
    // Renamed back, and undone with the attribute gone: nothing else can have the values.
    [InlineData("quiet<calm loud", "calm<quiet loud", "reorder its members", false)]
    [InlineData("quiet<calm loud", "calm loud", "remove the member(s) quiet, add the member(s) calm", false)]
    [InlineData("calm loud", "calm loud quiet<calm", "deploy the rename first and add 'calm' in a later deploy", false)]
    public void The_step_that_uses_a_members_earlier_key_again_says_whose_the_values_are_and_rewrites_drafts(string before, string after, string says, bool rewrites)
    {
        const string Held = "a:Seo own=enum", Objects = "Seo mood=enum";
        var (applied, code) = (Holding(Held, Objects, before), Holding(Held, Objects, after));
        var plan = SchemaPlanner.Plan(applied, code);

        var own = plan.Steps.Where(s => s is { Kind: SchemaStepKind.AlterField, Type: "article", Field: "own" }).ToList();
        Assert.Contains(says, string.Join("; ", own.Select(s => s.Description)), StringComparison.Ordinal);
        Assert.DoesNotContain(own, s => s.ExpandCompatible || s.Destructive);
        foreach (var steps in new[] { own, plan.Steps.Where(s => s is { Kind: SchemaStepKind.AlterField, Object: "Seo" }) })
        {
            Assert.Equal(rewrites ? [(SchemaActionKind.RewriteDrafts, "article")] : [], steps.SelectMany(s => s.Actions).Where(a => a.Kind == SchemaActionKind.RewriteDrafts).Select(a => (a.Kind, a.Type!)));
        }
    }

    /// <summary>Object types that become one, where a member's key has been another's in a field of one of them alone: refused where values are stored in the other, which would be read as that one's (#352).</summary>
    [Fact]
    public void Two_plain_object_classes_whose_enum_members_read_differently_do_not_become_one()
    {
        static ContentSchema Model(string mood) => Holding("a:Link b:Card", "Link mood=Mood; Card mood=Pace", mood: "Unused", enums: [$"Mood {mood}", "Pace calm quiet"]);
        ContentSchema[] models = [Model("calm loud"), Model("quiet<calm loud"), Model("quiet<calm loud calm")];
        var applied = models[^1];
        applied.AttachHistory(new SchemaHistory(History(models), new Dictionary<string, int>()));

        var step = Assert.Single(SchemaPlanner.Plan(applied, Holding("a:Nav b:Nav", "Nav mood=Mood", mood: "Unused", enums: ["Mood quiet loud calm"])).Steps, s => !s.Supported);
        Assert.Equal((SchemaStepKind.Unsupported, "Nav"), (step.Kind, step.Object));
        Assert.Contains("the member key 'calm' in 'mood' isn't the same in each of them", step.Description, StringComparison.Ordinal);

        // With the same enum in both, they read alike.
        static ContentSchema Same(string mood) => Holding("a:Link b:Card", "Link mood=Mood; Card mood=Mood", mood: "Unused", enums: [$"Mood {mood}"]);
        models = [Same("calm loud"), Same("quiet<calm loud"), Same("quiet<calm loud calm")];
        applied = models[^1];
        applied.AttachHistory(new SchemaHistory(History(models), new Dictionary<string, int>()));
        Assert.DoesNotContain(SchemaPlanner.Plan(applied, Holding("a:Nav b:Nav", "Nav mood=Mood", mood: "Unused", enums: ["Mood quiet loud calm"])).Steps, s => !s.Supported);
    }

    /// <summary>The model with one field of a type (<c>article.own</c>) or an object type (<c>Link.label</c>) changed.</summary>
    private static ContentSchema Edited(ContentSchema model, string edit, params string[] fields)
    {
        var manifest = JsonNode.Parse(model.Json)!;
        manifest["hash"] = $"{model.Hash}/{edit}";
        foreach (var parts in fields.Select(f => f.Split('.')))
        {
            var owner = manifest["types"]!.AsArray().SingleOrDefault(t => (string?)t!["key"] == parts[0]) ?? manifest["objects"]!.AsArray().Single(o => (string?)o!["name"] == parts[0]);
            var field = owner!["fields"]!.AsArray().Single(f => (string?)f!["key"] == parts[1])!;
            foreach (var (name, value) in JsonNode.Parse(edit)!.AsObject())
            {
                field[name] = value?.DeepClone();
            }
        }
        return ContentSchema.Parse(manifest.ToJsonString());
    }

    [Theory]
    [InlineData("a:Seo b:Link own", "Seo link:Link; Link label note", "Link", "label")]
    // Its class, the field and a field that holds the class renamed in the same deploy.
    [InlineData("a:Seo b:Nav own", "Seo link:Nav; Nav label note", "Nav", "label")]
    [InlineData("a:Seo b:Link own", "Seo link:Link; Link words<label note", "Link", "words")]
    [InlineData("a:Meta c:Nav<b own", "Meta to:Nav<link; Nav words<label note", "Nav", "words")]
    public void A_kind_change_inside_a_plain_object_is_refused_as_a_types_is(string held, string objects, string obj, string field)
    {
        var plan = SchemaPlanner.Plan(Holding("a:Seo b:Link own", "Seo link:Link; Link label note"),
            Edited(Holding(held, objects), """{ "kind": "boolean" }""", "article.own", $"{obj}.{field}"));

        var own = Assert.Single(plan.Steps, s => s is { Type: "article", Field: "own" });
        var step = Assert.Single(plan.Steps, s => s.Object == obj && s.Kind != SchemaStepKind.Rename);
        Assert.False(plan.CanApply);
        Assert.Equal((SchemaStepKind.Unsupported, false, false, false), (step.Kind, step.Supported, step.ConsumerSafe, step.ExpandCompatible));
        Assert.Equal((null, field), (step.Type, step.Field));
        Assert.Equal(own.Description.Replace("article.own", $"{obj}.{field}", StringComparison.Ordinal), step.Description);
    }

    [Fact]
    public void A_kind_change_of_an_object_types_lists_items_or_of_one_of_two_classes_that_become_one_is_refused()
    {
        const string List = """{ "kind": "list", "nullable": false, "item": { "kind": "text" } }""";
        var before = Edited(Holding("a:Link b:Card", "Link label; Card label"), List, "Link.label", "Card.label");
        var numbers = Edited(before, """{ "item": { "kind": "number", "format": "int32" } }""", "Link.label");
        Assert.Contains("'Link.label' from list of text to list of number", Assert.Single(ObjectSteps(before, numbers)).Description, StringComparison.Ordinal);

        var merged = Edited(Holding("a:Link b:Link", "Link label"), """{ "kind": "boolean" }""", "Link.label");
        var steps = ObjectSteps(Edited(Holding("a:Link b:Card", "Link label; Card label"), """{ "kind": "boolean" }""", "Link.label"), merged);
        Assert.Contains("'Link.label' from text to boolean", Assert.Single(steps, s => !s.Supported).Description, StringComparison.Ordinal);
    }

    [Fact]
    public void A_kind_change_inside_a_class_that_no_kept_field_holds_is_not_refused()
    {
        // 'a' and its values go and 'b' starts empty: only the class's name is the same.
        var plan = SchemaPlanner.Plan(Holding("a:Link", "Link label"), Edited(Holding("b:Link", "Link label"), """{ "kind": "boolean" }""", "Link.label"));
        Assert.Equal([], plan.Steps.Where(s => !s.Supported).Select(s => s.Description));
        Assert.Equal([SchemaStepKind.AddField, SchemaStepKind.Prune], plan.Steps.Select(s => s.Kind).Order());

        // One kept field is enough.
        Assert.Contains(ObjectSteps(Holding("a:Link c:Link", "Link label"), Edited(Holding("b:Link c:Link", "Link label"), """{ "kind": "boolean" }""", "Link.label")), s => !s.Supported);
    }

    [Theory]
    [InlineData("""{ "required": true, "nullable": false }""", SchemaStepKind.Require, "make 'Link.label' required")]
    [InlineData("""{ "constraints": { "maxLength": 10 } }""", SchemaStepKind.AlterField, "change its constraints (published values that break")]
    [InlineData("""{ "format": "email" }""", SchemaStepKind.AlterField, "check its format (email) (published values that break")]
    [InlineData("""{ "nullable": false, "default": "" }""", SchemaStepKind.AlterField, "disallow null, change its default")]
    [InlineData("""{ "targets": ["author", "article"] }""", SchemaStepKind.AlterField, "accept more types")]
    [InlineData("""{ "targets": ["article"] }""", SchemaStepKind.AlterField, "stop accepting author (published values that break")]
    [InlineData("""{ "allow": { "nodes": ["paragraph"], "marks": [] } }""", SchemaStepKind.AlterField, "allow fewer rich-text nodes or marks (published values that break")]
    public void A_rule_of_a_plain_objects_field_that_stored_values_or_front_ends_can_break_is_the_step_a_types_field_has(string edit, SchemaStepKind kind, string says)
    {
        var before = Holding("a:Seo b:Link own", "Seo link:Link; Link label");
        var field = edit.Contains("targets", StringComparison.Ordinal) ? """{ "kind": "refs", "nullable": false, "targets": ["author"] }""" : edit.Contains("allow\"", StringComparison.Ordinal) ? """{ "kind": "richText" }""" : "{}";
        before = Edited(before, field, "article.own", "Link.label");
        var plan = SchemaPlanner.Plan(before, Edited(before, edit, "article.own", "Link.label"));

        var own = Assert.Single(plan.Steps, s => s is { Type: "article", Field: "own" });
        var step = Assert.Single(plan.Steps, s => s.Object is not null);
        Assert.Equal(kind, step.Kind);
        Assert.Contains(says, step.Description, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(own with { Type = null, Object = "Link", Field = "label", Description = own.Description.Replace("article.own", "Link.label", StringComparison.Ordinal) }, step with { Actions = own.Actions, Affected = own.Affected, StoredObjects = own.StoredObjects });
        Assert.Empty(step.Actions);
    }

    [Theory]
    [InlineData("""{ "default": "Read more" }""")]
    [InlineData("""{ "constraints": { "maxLength": 100 } }""")]
    [InlineData("""{ "requiresPermission": "SeoPermission" }""")]
    [InlineData("""{ "retired": true }""")]
    [InlineData("""{ "multiLine": true }""")]
    [InlineData("""{ "hidden": true }""")]
    public void A_change_of_a_plain_objects_field_that_nothing_stored_can_break_has_no_step_of_its_own(string edit)
    {
        var before = Edited(Holding("a:Link", "Link label"), """{ "constraints": { "maxLength": 50 } }""", "Link.label");

        Assert.Empty(ObjectSteps(before, Edited(before, edit, "Link.label")));
    }

    [Fact]
    public void A_type_renamed_in_the_same_plan_is_no_other_target_of_a_plain_objects_field()
    {
        var before = Edited(Holding("a:Link", "Link to"), """{ "kind": "refs", "nullable": false, "targets": ["author"] }""", "Link.to");
        var manifest = JsonNode.Parse(Edited(before, """{ "targets": ["article"] }""", "Link.to").Json)!;
        manifest["objects"]![0]!["fields"]![0]!["targets"] = new JsonArray("writer");
        var author = manifest["types"]!.AsArray().Single(t => (string?)t!["key"] == "author")!;
        author["key"] = "writer";
        author["renamedFrom"] = new JsonArray("author");
        var after = ContentSchema.Parse(manifest.ToJsonString());

        Assert.Contains(SchemaPlanner.Plan(before, after).Steps, s => s is { Kind: SchemaStepKind.Rename, Type: "writer", From: "author" });
        Assert.Empty(ObjectSteps(before, after));
    }
}
