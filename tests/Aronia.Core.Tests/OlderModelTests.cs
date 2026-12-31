using System.Text.Json.Nodes;
using Aronia.Query;
using Aronia.Schema;

namespace Aronia.Core.Tests;

/// <summary>What an older model reads of values a newer one stored (<see cref="ContentSchema.Follow"/>), and who reads them.</summary>
public sealed class OlderModelTests
{
    private const string Cover = "\"kind\": \"enum\", \"enum\": \"Cover\"";

    private const string Covers = "\"kind\": \"list\", \"item\": { " + Cover + " }";

    private const string Text = "\"kind\": \"text\", \"format\": null";

    private static string Field(string key, string rest, string? from = null) =>
        $$"""{ "key": "{{key}}", {{rest}}, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false{{(from is null ? "" : $", \"renamedFrom\": [\"{from}\"]")}} }""";

    /// <summary>The test manifest with an article's <paramref name="fields"/>, a component type's and the members of the enum <c>Cover</c>.</summary>
    private static ContentSchema Model(string hash, string[] fields, string component, string members) => TestSchemas.With(hash,
        ("""{ "key": "summary",""", $$"""{{string.Join(", ", fields)}}, { "key": "summary","""),
        ("""
              ]
            }
          ]
        """, $$"""
              ]
            },
            {{component}}
          ],
          "enums": [ { "name": "Cover", {{members}} } ]
        """));

    private static string Card(string field, string key = "card", string? from = null) =>
        $$"""{ "key": "{{key}}", "name": "Card", "kind": "component", "localized": false, "titleField": null, "route": null, "standalone": false{{(from is null ? "" : $", \"renamedFrom\": [\"{from}\"]")}}, "fields": [ {{field}} ] }""";

    private const string Members = "\"values\": [\"image\", \"video\"]";

    private const string RenamedMembers = "\"values\": [\"photo\", \"video\"], \"renamedFrom\": { \"photo\": [\"image\"] }";

    private static ContentSchema Older(params string[] fields) => Model("sha256:older", fields, Card(Field("strap", Text)), Members);

    private static ContentTypeSchema Read(ContentSchema older, ContentSchema newer) => Followed(older, newer).FindType("article")!;

    /// <summary>The older model as a host goes by it once the newer one is applied.</summary>
    private static ContentSchema Followed(ContentSchema older, ContentSchema newer)
    {
        var history = new SchemaHistory(SchemaHistory.Fold(new SchemaHistoryData(), older, newer, 2), new Dictionary<string, int>());
        var copy = older.With(history);
        newer.AttachHistory(history);
        copy.Follow(newer, SchemaPlanner.Plan(copy, newer));
        return copy;
    }

    [Theory]
    [InlineData(true, Cover, "\"photo\"")]
    [InlineData(false, Cover, "\"photo\"")]
    [InlineData(true, Covers, "[\"photo\"]")]
    [InlineData(false, Covers, "[\"photo\"]")]
    public void Each_field_reads_its_own_value_after_a_member_with_another_fields_key_is_renamed(bool keepsImage, string kind, string stored)
    {
        string[] newer = keepsImage ? [Field("cover", kind), Field("image", Text)] : [Field("cover", kind)];
        var article = Read(Older(Field("cover", kind), Field("image", Text)), Model("sha256:newer", newer, Card(Field("strap", Text)), RenamedMembers));

        Assert.All(article.Fields, f => Assert.Empty(f.NewerKeys));
        var fields = article.Upgrade(JsonNode.Parse($$"""{ "cover": {{stored}} }""")!.AsObject());
        Assert.Null(fields["image"]);
        Assert.Equal(stored, fields["cover"]!.ToJsonString());
    }

    [Theory]
    [InlineData(Cover, "\"video\"")]
    [InlineData(Covers, "[\"video\"]")]
    [InlineData(Text, "\"A jar\"")]
    public void A_field_of_any_kind_reads_from_the_key_it_was_renamed_to(string kind, string stored)
    {
        // A member is renamed in the same plan, to check that the two are told apart.
        var article = Read(Older(Field("cover", kind), Field("image", Text), Field("other", Cover)),
            Model("sha256:newer", [Field("lead", kind, "cover"), Field("image", Text), Field("other", Cover)], Card(Field("strap", Text)), RenamedMembers));

        Assert.Equal(["lead"], article.FindField("cover")!.NewerKeys);
        Assert.Empty(article.FindField("image")!.NewerKeys);
        var fields = article.Upgrade(JsonNode.Parse($$"""{ "lead": {{stored}} }""")!.AsObject());
        Assert.Equal(stored, fields["cover"]!.ToJsonString());
        Assert.Null(fields["image"]);
    }

    [Fact]
    public void A_newer_key_resolves_through_FindByAlias_and_is_not_unknown()
    {
        var article = Read(Older(Field("cover", Text), Field("image", Text)),
            Model("sha256:newer", [Field("lead", Text, "cover"), Field("image", Text)], Card(Field("strap", Text)), RenamedMembers));

        Assert.Same(article.FindField("cover"), article.FindByAlias("lead"));
        Assert.False(article.IsUnknownKey("lead"));
    }

    [Fact]
    public void A_components_field_reads_from_the_key_it_was_renamed_to()
    {
        var older = Older(Field("card", "\"kind\": \"component\", \"components\": [\"card\"]"));
        var article = Read(older, Model("sha256:newer", [Field("card", "\"kind\": \"component\", \"components\": [\"card\"]")], Card(Field("ribbon", Text, "strap")), Members));

        Assert.Equal("""{"key":"c","type":"card","fields":{"strap":"S"}}""",
            article.FindField("card")!.UpgradeValue(JsonNode.Parse("""{ "key": "c", "type": "card", "fields": { "ribbon": "S" } }"""))!.ToJsonString());
    }

    [Fact]
    public void A_type_renamed_in_the_same_plan_changes_nothing_for_the_others()
    {
        var card = Field("card", "\"kind\": \"component\", \"components\": [\"card\"]");
        var older = Older(Field("cover", Cover), card);
        var followed = Followed(older, Model("sha256:newer", [Field("lead", Cover, "cover"), card.Replace("[\"card\"]", "[\"strip\"]", StringComparison.Ordinal)],
            Card(Field("ribbon", Text, "strap"), "strip", "card"), Members));

        Assert.Equal("\"video\"", followed.FindType("article")!.Upgrade(JsonNode.Parse("""{ "lead": "video" }""")!.AsObject())["cover"]!.ToJsonString());
        // This model has no type 'strip' to read values of.
        Assert.Empty(followed.FindType("card")!.FindField("strap")!.NewerKeys);
    }

    [Fact]
    public void A_later_newer_model_replaces_what_an_earlier_one_renamed()
    {
        var older = Older(Field("cover", Cover), Field("image", Text));
        Read(older, Model("sha256:newer", [Field("lead", Cover, "cover"), Field("image", Text)], Card(Field("strap", Text)), Members));
        // 'lead' is another field now, and 'cover' is gone.
        var article = Read(older, Model("sha256:newest", [Field("lead", Text), Field("image", Text)], Card(Field("strap", Text)), Members));

        Assert.Null(article.Upgrade(JsonNode.Parse("""{ "lead": "Led" }""")!.AsObject())["cover"]);
    }

    private static string Admitting(string field, params string[] names) =>
        $"{field[..^1]}, \"visibility\": [{string.Join(", ", names.Select(n => $"\"{n}\""))}] }}";

    private static ContentSchema Newer(params string[] fields) => Model("sha256:newer", fields, Card(Field("strap", Text)), Members);

    private static string Admitted(FieldSchema field)
    {
        var readers = new (string Name, Reader Reader)[]
        {
            ("anyone", Reader.Anonymous), ("signedIn", Reader.WithGroups([])), ("members", Reader.WithGroups(["members"])), ("patrons", Reader.WithGroups(["patrons"])),
            ("both", Reader.WithGroups(["members", "patrons"])), ("preview", Reader.Preview),
        };
        return string.Join(" ", readers.Where(r => field.Admits(r.Reader)).Select(r => r.Name));
    }

    [Theory]
    [InlineData("", "", "anyone signedIn members patrons both preview")]
    [InlineData("", "signedIn", "signedIn members patrons both preview")]
    [InlineData("", "patrons", "patrons both preview")]
    [InlineData("", "nobody", "")]
    [InlineData("members", "", "members both preview")]
    [InlineData("members", "signedIn", "members both preview")]
    [InlineData("members", "members,patrons", "members both preview")]
    [InlineData("members", "patrons", "both preview")]
    [InlineData("members", "nobody", "")]
    [InlineData("nobody", "members", "")]
    public void A_field_admits_the_readers_both_models_admit(string own, string applied, string expected)
    {
        static string With(string field, string names) => names.Length == 0 ? field : Admitting(field, names.Split(','));
        foreach (var (key, from) in new[] { ("cover", (string?)null), ("lead", "cover") })
        {
            var article = Read(Older(With(Field("cover", Text), own), Field("image", Text)), Newer(With(Field(key, Text, from), applied), Field("image", Text)));
            Assert.Equal(expected, Admitted(article.FindField("cover")!));
            Assert.Null(article.FindField("image")!.Visibility);
        }
    }

    [Fact]
    public void A_field_follows_every_applied_field_whose_values_it_could_read()
    {
        // Renamed, with the attribute gone again in the model after it: only the key history says what it was.
        var older = Older(Field("cover", Text), Field("image", Text, "picture"));
        var between = Newer(Field("lead", Text, "cover"), Field("image", Text, "picture"));
        var newest = Model("sha256:newest", [Admitting(Field("lead", Text), "members"), Field("image", Text), Admitting(Field("picture", Text), "patrons")], Card(Field("strap", Text)), Members);
        var data = SchemaHistory.Fold(SchemaHistory.Fold(new SchemaHistoryData(), older, between, 2), between, newest, 3);
        var history = new SchemaHistory(data, new Dictionary<string, int>());
        older = older.With(history);
        newest.AttachHistory(history);
        older.Follow(newest, SchemaPlanner.Plan(older, newest));

        Assert.Equal("members both preview", Admitted(older.FindType("article")!.FindField("cover")!));
        // The key it was renamed from is another field's now.
        Assert.Equal("patrons both preview", Admitted(older.FindType("article")!.FindField("image")!));
    }

    [Fact]
    public void A_search_leaves_out_a_field_the_applied_model_narrows()
    {
        static string Searchable(string field) => field[..^1] + ", \"searchable\": \"A\" }";
        var older = Older(Searchable(Field("cover", Text)), Searchable(Field("image", Text)));
        Assert.Equal(["cover", "image"], QueryEngine.SearchFields(older).EntryType("article")!.Fields.Select(f => f.Key));
        var followed = Followed(older, Newer(Admitting(Searchable(Field("cover", Text)), "members"), Searchable(Field("image", Text))));
        Assert.DoesNotContain("cover", QueryEngine.SearchFields(followed).EntryType("article")!.Fields.Select(f => f.Key));
    }

    [Fact]
    public void A_search_leaves_out_a_nested_field_the_applied_model_restricts()
    {
        static string Searchable(string field) => field[..^1] + ", \"searchable\": \"A\" }";
        static string WithRules(string field, string rules) => field[..^1] + ", " + rules + " }";
        var card = Field("card", "\"kind\": \"component\", \"components\": [\"card\"]");
        ContentSchema WithStrap(string hash, string strap) => Model(hash, [card], Card(strap), Members);
        var older = WithStrap("sha256:older", Searchable(Field("strap", Text)));
        Assert.Contains(QueryEngine.SearchFields(older).Components["card"].Fields, f => f.Key == "strap");
        // Visibility from the applied model keeps the nested field, and its branch, out of the search for every reader.
        var hidden = Followed(older, WithStrap("sha256:newer", Admitting(Searchable(Field("strap", Text)), "members")));
        Assert.DoesNotContain(QueryEngine.SearchFields(hidden).Components["card"].Fields, f => f.Key == "strap");
        // A permission from the applied model keeps it out too.
        var gated = Followed(older, WithStrap("sha256:newer", WithRules(Searchable(Field("strap", Text)), Permission("Admin"))));
        Assert.DoesNotContain(QueryEngine.SearchFields(gated).Components["card"].Fields, f => f.Key == "strap");
        // Personal data from the applied model is among the fields, and left out when snippets withhold it.
        var personal = Followed(older, WithStrap("sha256:newer", WithRules(Searchable(Field("strap", Text)), Personal)));
        Assert.Contains(QueryEngine.SearchFields(personal).Components["card"].Fields, f => f.Key == "strap");
        Assert.DoesNotContain(QueryEngine.SearchFields(personal, personal: false).Components["card"].Fields, f => f.Key == "strap");
    }

    [Fact]
    public void Only_the_model_followed_last_counts_and_the_host_keeps_its_own_unchanged()
    {
        var older = Older(Field("cover", Text), Field("image", Text));
        Assert.Equal("members both preview", Admitted(Read(older, Newer(Admitting(Field("lead", Text, "cover"), "members"), Field("image", Text))).FindField("cover")!));
        // 'lead' is a field of its own in the next.
        var article = Read(older, Model("sha256:newest", [Field("cover", Text), Admitting(Field("lead", Text), "patrons"), Admitting(Field("image", Text), "members")], Card(Field("strap", Text)), Members));
        Assert.Null(article.FindField("cover")!.Visibility);
        Assert.Equal("members both preview", Admitted(article.FindField("image")!));

        var own = older.FindType("article")!;
        Assert.All(own.Fields, f => Assert.Null(f.Visibility));
        Assert.All(own.Fields, f => Assert.Empty(f.NewerKeys));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_plan_compares_what_the_models_declare(bool untitled)
    {
        // Without [Title] the title comes from the text fields every reader gets, so those count in a plan too.
        ContentSchema Titled(ContentSchema model) => untitled
            ? ContentSchema.Parse(System.Text.RegularExpressions.Regex.Replace(model.Json, "\"titleField\":\\s*\"heading\"", "\"titleField\":null")) : model;
        var older = Titled(Older(Field("cover", Text)));
        var newer = Titled(Newer(Admitting(Field("cover", Text), "members")));
        Assert.Equal(untitled, newer.FindType("article")!.TitleField is null);
        var steps = SchemaPlanner.Plan(older, newer).Steps.Select(s => s.Description);
        var followed = Followed(older, newer);
        Assert.Equal(steps, SchemaPlanner.Plan(followed, newer).Steps.Select(s => s.Description));
    }

    private static string Ruled(string field, string rules) => rules.Length == 0 ? field : $"{field[..^1]}, {rules} }}";

    private const string Personal = "\"personalData\": true";

    private static string Permission(string name) => $"\"requiresPermission\": \"{name}\"";

    [Theory]
    [InlineData("", "", false, "")]
    [InlineData("", Personal, true, "")]
    [InlineData(Personal, "", true, "")]
    [InlineData(Personal, Personal, true, "")]
    [InlineData("", "\"requiresPermission\": \"Seo\"", false, "Seo")]
    [InlineData("\"requiresPermission\": \"Seo\"", "", false, "Seo")]
    [InlineData("\"requiresPermission\": \"Seo\"", "\"requiresPermission\": \"Seo\"", false, "Seo")]
    [InlineData("\"requiresPermission\": \"Seo\"", "\"requiresPermission\": \"Legal\", \"personalData\": true", true, "Seo Legal")]
    public void A_field_is_personal_data_by_either_model_and_takes_the_permission_of_each(string own, string applied, bool personal, string permissions)
    {
        foreach (var (key, from) in new[] { ("cover", (string?)null), ("lead", "cover") })
        {
            var older = Older(Ruled(Field("cover", Text), own), Field("image", Text));
            var article = Read(older, Newer(Ruled(Field(key, Text, from), applied), Field("image", Text)));
            var cover = article.FindField("cover")!;
            Assert.Equal((personal, permissions), (cover.PersonalData, string.Join(" ", cover.RequiredPermissions)));
            Assert.Equal((false, 0), (article.FindField("image")!.PersonalData, article.FindField("image")!.RequiredPermissions.Count));
            // The model itself is unchanged.
            Assert.Equal((own == Personal, own.StartsWith("\"req", StringComparison.Ordinal) ? 1 : 0),
                (older.FindType("article")!.FindField("cover")!.PersonalData, older.FindType("article")!.FindField("cover")!.RequiredPermissions.Count));
        }
    }

    [Fact]
    public void Personal_data_takes_no_plan_step_and_is_known_under_keys_only_the_applied_model_has()
    {
        var older = Older(Field("cover", Text));
        var same = Newer(Ruled(Field("cover", Text), Personal));
        Assert.Empty(SchemaPlanner.Plan(older, same).Steps);
        Assert.False(SchemaPlanner.Plan(older, same).IsEmpty);

        var article = Read(older, Newer(Field("cover", Text), Ruled(Field("phone", Text), Personal)));
        Assert.Equal((true, true, false), (article.HoldsPersonalData, article.IsPersonal("phone"), article.IsPersonal("cover")));
        Assert.Equal((false, false), (older.FindType("article")!.HoldsPersonalData, older.FindType("article")!.IsPersonal("phone")));
    }

    /// <summary>The test manifest with an article's computed value <c>line</c>, with these rules.</summary>
    private static ContentSchema Computing(string hash, string rules, string kind = "text") => TestSchemas.With(hash, ("""
        "titleField": "heading",
        """.Trim(), $$"""
        "titleField": "heading", "computed": [ { "key": "line", "kind": "{{kind}}", "format": null, "nullable": true{{(rules.Length == 0 ? "" : ", " + rules)}} } ],
        """.Trim()));

    [Theory]
    [InlineData("", Personal)]
    [InlineData(Personal, "")]
    [InlineData("", "\"visibility\": [\"members\"]")]
    [InlineData("\"visibility\": [\"members\"]", "")]
    [InlineData("", "\"requiresPermission\": \"Seo\"")]
    [InlineData("\"requiresPermission\": \"Seo\"", "")]
    public void A_computed_values_rules_are_both_models(string own, string applied)
    {
        var line = Assert.Single(Followed(Computing("sha256:older", own), Computing("sha256:newer", applied)).FindType("article")!.Computed);
        var rule = own + applied;
        Assert.Equal((rule == Personal, rule.Contains("visibility", StringComparison.Ordinal), rule.Contains("requires", StringComparison.Ordinal) ? 1 : 0),
            (line.PersonalData, !line.Admits(Reader.Anonymous), line.RequiredPermissions.Count));
        Assert.Equal(line.PersonalData, Followed(Computing("sha256:older", own), Computing("sha256:newer", applied)).FindType("article")!.IsPersonal("line"));
    }

    [Theory]
    // As for a stored field: narrowing breaks consumers, widening is confirmed, a permission is a safe change, and personal data takes no step.
    [InlineData("", "\"visibility\": [\"members\"]", "AlterField False False PurgeType")]
    [InlineData("\"visibility\": [\"members\"]", "", "AlterField True True PurgeType")]
    [InlineData("", "\"requiresPermission\": \"Seo\"", "AlterField True False ")]
    [InlineData("", Personal, null)]
    public void A_computed_values_rule_is_planned_as_a_fields_and_builds_no_document_again(string was, string now, string? step)
    {
        var plan = SchemaPlanner.Plan(Computing("sha256:older", was), Computing("sha256:newer", now));
        Assert.False(plan.IsEmpty);
        Assert.Equal(step is null ? [] : [step], plan.Steps.Select(s => $"{s.Kind} {s.ConsumerSafe} {s.Destructive} {string.Join(',', s.Actions.Select(a => a.Kind))}"));
        // Its shape does.
        Assert.Contains(SchemaPlanner.Plan(Computing("sha256:older", was), Computing("sha256:newer", now, "boolean")).Steps, s => s.Actions.Any(a => a.Kind != SchemaActionKind.PurgeType));
    }

    [Fact]
    public void A_computed_values_display_metadata_plans_no_step()
    {
        var older = Computing("sha256:older", "");
        var newer = Computing("sha256:newer", "\"label\": \"Line\", \"description\": \"A line.\", \"group\": \"Details\", \"order\": 2, \"hidden\": true");
        Assert.Empty(SchemaPlanner.Plan(older, newer).Steps);
    }

    [Theory]
    [InlineData("", "a-{hash}", "a-{hash}")]
    [InlineData("b-{hash}", "", "b-{hash}")]
    [InlineData("b-{hash}", "a-{hash}", "a-{hash}")]
    public void A_placeholder_is_the_applied_models_where_it_has_one(string own, string applied, string expected)
    {
        static string With(string placeholder) => Personal + (placeholder.Length == 0 ? "" : $", \"personalDataPlaceholder\": \"{placeholder}\"");
        Assert.Equal(expected, Read(Older(Ruled(Field("cover", Text), With(own))), Newer(Ruled(Field("cover", Text), With(applied)))).FindField("cover")!.PersonalDataPlaceholder);
    }

    [Fact]
    public void Fields_of_components_and_of_objects_inside_objects_take_the_permission_of_each_model()
    {
        static ContentSchema Model(string hash, string rules) => TestSchemas.With(hash,
            ("""{ "key": "summary",""", $$"""{{Field("outer", "\"kind\": \"object\", \"object\": \"Outer\"")}}, { "key": "summary","""),
            ("""
                  ]
                }
              ]
            """, $$"""
                  ]
                },
                {{Card(Ruled(Field("strap", Text), rules))}}
              ],
              "objects": [
                { "name": "Outer", "fields": [ {{Field("inner", "\"kind\": \"object\", \"object\": \"Inner\"")}} ] },
                { "name": "Inner", "fields": [ {{Ruled(Field("code", Text), rules)}} ] }
              ]
            """));
        var older = Model("sha256:older", "");
        var newer = Model("sha256:newer", Permission("Seo"));
        // Only the component's field has a step.
        Assert.Equal("card", Assert.Single(SchemaPlanner.Plan(older, newer).Steps).Type);
        var followed = Followed(older, newer);
        Assert.Equal(["Seo"], followed.FindType("card")!.FindField("strap")!.RequiredPermissions);
        Assert.Equal(["Seo"], followed.FindType("article")!.FindField("outer")!.Object!.FindField("inner")!.Object!.FindField("code")!.RequiredPermissions);
    }

    [Theory]
    [InlineData("Outer", "Inner")]
    [InlineData("Wrapper", "Code")]
    [InlineData("Inner", "Outer")]
    public void Object_types_are_matched_through_the_fields_that_hold_them_whatever_their_names(string outer, string inner)
    {
        static ContentSchema Model(string hash, string outer, string inner, string code) => TestSchemas.With(hash,
            ("""{ "key": "summary",""", $$"""{{Field("outer", $"\"kind\": \"object\", \"object\": \"{outer}\"")}}, { "key": "summary","""),
            ("""
                  ]
                }
              ]
            """, $$"""
                  ]
                }
              ],
              "objects": [
                { "name": "{{outer}}", "fields": [ {{Field("inner", $"\"kind\": \"objects\", \"object\": \"{inner}\"")}} ] },
                { "name": "{{inner}}", "fields": [ {{code}} ] }
              ]
            """));
        var followed = Followed(Model("sha256:older", "Outer", "Inner", Field("code", Text)),
            Model("sha256:newer", outer, inner, Ruled(Field("code", Text), Permission("Seo")) + ", " + Field("extra", Text)));
        var found = followed.FindType("article")!.FindField("outer")!.Object!.FindField("inner")!.Object!;
        Assert.Equal(["Seo"], found.FindField("code")!.RequiredPermissions);
        Assert.Equal([inner], found.Applied.Select(o => o.Name));
        Assert.Equal("extra", Aronia.Content.UnknownFields.AppliedFields(found, "extra").Single().Key);
    }

    [Fact]
    public void A_title_comes_from_no_field_the_applied_model_asks_a_permission_for()
    {
        static ContentSchema Untitled(ContentSchema model) =>
            ContentSchema.Parse(System.Text.RegularExpressions.Regex.Replace(model.Json, "\"titleField\":\\s*\"heading\"", "\"titleField\":null"));
        var older = Untitled(Older(Field("cover", Text)));
        var newer = Untitled(Newer(Ruled(Field("cover", Text), Permission("Seo"))));
        var followed = Followed(older, newer);
        Assert.Contains("cover", older.FindType("article")!.TitleFields);
        Assert.Equal(newer.FindType("article")!.TitleFields, followed.FindType("article")!.TitleFields);
        Assert.Equal(SchemaPlanner.Plan(older, newer).Steps.Select(s => s.Description), SchemaPlanner.Plan(followed, newer).Steps.Select(s => s.Description));
    }

    [Theory]
    [InlineData("""{ "first": "image", "covers": ["image", "video"], "strap": "S" }""", "first")]
    [InlineData("""{ "lead": "video", "first": "image", "strap": null }""", "")]
    [InlineData("""{ "lead": "image", "other": 1 }""", "other")]
    public void Taking_the_stored_values_gives_what_copying_them_does(string stored, string left)
    {
        // 'lead' and 'cover' are both read from 'first' where they have no value of their own, so there one value is read by two fields; enum members are renamed.
        var article = Model("sha256:newer", [Field("lead", Cover, "first"), Field("cover", Cover, "first"), Field("covers", Covers), Field("strap", Text)],
            Card(Field("strap", Text)), RenamedMembers).FindType("article")!;

        var copied = article.Upgrade(JsonNode.Parse(stored)!.AsObject());
        var values = JsonNode.Parse(stored)!.AsObject();
        var taken = article.UpgradeTaking(values);

        Assert.Equal(copied.ToJsonString(), taken.ToJsonString());
        Assert.DoesNotContain("\"image\"", taken.ToJsonString(), StringComparison.Ordinal);
        // A value only one field reads is taken; one two fields read, or none, stays.
        Assert.Equal(left.Length == 0 ? [] : [left], values.Select(p => p.Key));

        // Asked for some of the fields, it gives those and leaves the others' values.
        values = JsonNode.Parse(stored)!.AsObject();
        taken = article.UpgradeTaking(values, f => f.Key is "covers" or "strap");
        foreach (var key in copied.Select(p => p.Key).Except(["covers", "strap"]).ToList())
        {
            copied.Remove(key);
        }
        Assert.Equal(copied.ToJsonString(), taken.ToJsonString());
        Assert.Equal(JsonNode.Parse(stored)!.AsObject().Select(p => p.Key).Except(["covers", "strap"]), values.Select(p => p.Key));
    }
}
