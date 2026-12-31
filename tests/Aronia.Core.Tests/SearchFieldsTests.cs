using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Query;
using Aronia.Schema;

namespace Aronia.Core.Tests;

/// <summary>What <see cref="QueryEngine.SearchFields"/> collects from components and plain objects, and what stays out.</summary>
public sealed class SearchFieldsTests
{
    private static JsonObject Field(string key, string kind, string? extra = null) =>
        JsonNode.Parse($$"""{ "key": "{{key}}", "kind": "{{kind}}"{{(extra is null ? "" : ", " + extra)}} }""")!.AsObject();

    private static JsonObject Type(string key, string kind, params JsonObject[] fields) => new()
    {
        ["key"] = key, ["name"] = key, ["kind"] = kind, ["fields"] = new JsonArray([.. fields.Select(f => (JsonNode?)f.DeepClone())]),
    };

    private static ContentSchema Schema(string cardFields, params JsonObject[] extraTypes)
    {
        var types = new List<JsonObject>
        {
            Type("article", "page",
                Field("slug", "slug", "\"required\": true, \"builtIn\": true"),
                Field("heading", "text", "\"required\": true"),
                Field("section", "component", "\"components\": [\"card\"], \"nullable\": true"),
                Field("blocks", "components", "\"components\": [\"card\"]"),
                Field("rich", "richText", "\"components\": [\"card\"]"),
                Field("thing", "object", "\"object\": \"Thing\""),
                Field("things", "objects", "\"object\": \"Thing\""),
                Field("personalCard", "component", "\"components\": [\"card\"], \"personalData\": true, \"nullable\": true")),
            Type("card", "component", JsonNode.Parse("[" + cardFields + "]")!.AsArray().Select(n => (JsonObject)n!.DeepClone()).ToArray()),
        };
        types.AddRange(extraTypes);
        var manifest = new JsonObject
        {
            ["formatVersion"] = 1,
            ["hash"] = "sha256:test",
            ["sites"] = new JsonArray(new JsonObject { ["id"] = "main", ["locales"] = new JsonArray("en"), ["defaultLocale"] = "en", ["urlStrategy"] = "singleLocale" }),
            ["types"] = new JsonArray([.. types.Cast<JsonNode>()]),
            ["objects"] = new JsonArray(new JsonObject
            {
                ["name"] = "Thing",
                ["fields"] = new JsonArray(
                    Field("label", "text", "\"searchable\": \"B\""),
                    Field("note", "text", "\"searchable\": \"C\", \"personalData\": true")),
            }),
        };
        return ContentSchema.Parse(manifest.ToJsonString());
    }

    [Fact]
    public void Searchable_fields_inside_components_and_objects_are_rules_keyed_by_type_and_field()
    {
        var withInner = Schema("""
            { "key": "title", "kind": "text", "searchable": "B" },
            { "key": "inner", "kind": "component", "components": ["inner"], "nullable": true },
            { "key": "body", "kind": "richText", "searchable": "C" }
            """, Type("inner", "component", Field("deep", "richText", "\"searchable\": \"D\"")));

        var rules = QueryEngine.SearchFields(withInner);
        var article = rules.EntryType("article")!;
        // Rules follow the type's fields, not the combinations of component types a path could take.
        Assert.Equal(["section", "blocks", "rich", "thing", "things", "personalCard"], article.Rules.Select(r => r.Key));
        Assert.Empty(article.Fields);
        Assert.Equal(SearchChildKind.Component, article.Rules[0].Child!.Kind);
        Assert.Equal(SearchChildKind.Components, article.Rules[1].Child!.Kind);
        Assert.Equal(SearchChildKind.RichText, article.Rules[2].Child!.Kind);
        Assert.Equal(SearchChildKind.Object, article.Rules[3].Child!.Kind);
        Assert.Equal(SearchChildKind.Objects, article.Rules[4].Child!.Kind);
        Assert.Equal(["title", "body"], rules.Components["card"].Fields.Select(f => f.Key));
        Assert.Equal(["B", "C"], rules.Components["card"].Fields.Select(f => f.Weight));
        Assert.True(rules.Components["card"].Fields[1].RichText);
        Assert.Equal(["deep"], rules.Components["inner"].Fields.Select(f => f.Key));
        Assert.Equal(["label", "note"], rules.Objects["Thing"].Fields.Select(f => f.Key));
        Assert.True(rules.Components["card"].HasSearchable);
        Assert.True(rules.HasRichText("article"));

        // Personal data is included by default and left out for a reader that withholds it, at any depth.
        Assert.Contains(rules.Objects["Thing"].Fields, f => f.Key == "note");
        var withheld = QueryEngine.SearchFields(withInner, personal: false);
        Assert.DoesNotContain(withheld.Objects["Thing"].Fields, f => f.Key == "note");
        Assert.DoesNotContain(withheld.EntryType("article")!.Rules, r => r.Key == "personalCard");
    }

    [Fact]
    public void A_nested_field_inherits_visibility_permission_and_personal_rules_from_above()
    {
        var manifest = JsonNode.Parse("""
            {
              "formatVersion": 1, "hash": "sha256:test",
              "sites": [ { "id": "main", "locales": ["en"], "defaultLocale": "en", "urlStrategy": "singleLocale" } ],
              "types": [
                {
                  "key": "article", "name": "Article", "kind": "page",
                  "fields": [
                    { "key": "slug", "kind": "slug", "required": true, "builtIn": true },
                    { "key": "heading", "kind": "text", "required": true },
                    { "key": "visible", "kind": "component", "components": ["outer"], "nullable": true },
                    { "key": "hidden", "kind": "component", "components": ["outer"], "nullable": true, "visibility": ["members"] },
                    { "key": "gated", "kind": "component", "components": ["outer"], "nullable": true, "requiresPermission": "Admin" },
                    { "key": "personalParent", "kind": "component", "components": ["outer"], "nullable": true, "personalData": true }
                  ]
                },
                {
                  "key": "outer", "name": "Outer", "kind": "component",
                  "fields": [
                    { "key": "shown", "kind": "text", "searchable": "B" },
                    { "key": "nested", "kind": "component", "components": ["inner"], "nullable": true },
                    { "key": "hiddenField", "kind": "text", "searchable": "B", "visibility": ["members"], "nullable": true },
                    { "key": "hiddenBranch", "kind": "component", "components": ["inner"], "nullable": true, "visibility": ["members"] },
                    { "key": "gatedField", "kind": "text", "searchable": "B", "requiresPermission": "Admin" },
                    { "key": "gatedBranch", "kind": "component", "components": ["inner"], "nullable": true, "requiresPermission": "Admin" },
                    { "key": "personalField", "kind": "text", "searchable": "B", "personalData": true },
                    { "key": "personalBranch", "kind": "component", "components": ["inner"], "nullable": true, "personalData": true }
                  ]
                },
                {
                  "key": "inner", "name": "Inner", "kind": "component",
                  "fields": [ { "key": "deep", "kind": "text", "searchable": "C" } ]
                }
              ]
            }
            """)!.AsObject();
        var schema = ContentSchema.Parse(manifest.ToJsonString());
        var rules = QueryEngine.SearchFields(schema);
        var article = rules.EntryType("article")!;
        // A hidden or gated parent takes its branch out; the visible and personal branches remain.
        Assert.Equal(["visible", "personalParent"], article.Rules.Select(r => r.Key));
        var outer = rules.Components["outer"];
        Assert.Equal(["shown", "nested", "personalField", "personalBranch"], outer.Rules.Select(r => r.Key));
        // A hidden, gated or personal field takes its own branch out.
        Assert.Equal(["shown", "personalField"], rules.Components["outer"].Rules.Where(r => r.Field is not null).Select(r => r.Key));
        Assert.Equal(["deep"], rules.Components["inner"].Fields.Select(f => f.Key));

        var withheld = QueryEngine.SearchFields(schema, personal: false);
        Assert.Equal(["visible"], withheld.EntryType("article")!.Rules.Select(r => r.Key));
        Assert.Equal(["shown", "nested"], withheld.Components["outer"].Rules.Select(r => r.Key));
        Assert.DoesNotContain("personalField", withheld.Components["outer"].Fields.Select(f => f.Key));
        Assert.DoesNotContain("personalBranch", withheld.Components["outer"].Rules.Select(r => r.Key));
        Assert.Equal(["deep"], withheld.Components["inner"].Fields.Select(f => f.Key));
    }

    [Fact]
    public void A_document_with_recursive_containers_is_read_in_one_pass_not_by_path()
    {
        // Twenty leaf types and four container types that can each hold the next (and any leaf): the old path walk
        // built a path for every combination; the rules have one field rule per type and extraction touches each node once.
        var types = new JsonObject[4];
        for (var i = 0; i < 4; i++)
        {
            var components = new JsonArray();
            for (var leaf = 0; leaf < 20; leaf++)
            {
                components.Add("leaf" + leaf);
            }
            for (var next = i; next < 4; next++)
            {
                components.Add("box" + next);
            }
            types[i] = Type("box" + i, "component", Field("value", "component", $"\"components\": {components.ToJsonString()}, \"nullable\": true"));
        }
        var leaves = Enumerable.Range(0, 20).Select(i => Type("leaf" + i, "component", Field("text", "text", "\"searchable\": \"" + (char)('A' + (i % 4)) + "\""))).ToArray();
        var article = Type("article", "page", Field("slug", "slug", "\"required\": true, \"builtIn\": true"), Field("heading", "text", "\"required\": true"),
            Field("box", "component", "\"components\": [\"box0\"], \"nullable\": true"));
        var manifest = new JsonObject
        {
            ["formatVersion"] = 1, ["hash"] = "sha256:test",
            ["sites"] = new JsonArray(new JsonObject { ["id"] = "main", ["locales"] = new JsonArray("en"), ["defaultLocale"] = "en", ["urlStrategy"] = "singleLocale" }),
            ["types"] = new JsonArray([article, .. types, .. leaves]),
        };
        var rules = QueryEngine.SearchFields(ContentSchema.Parse(manifest.ToJsonString()));
        Assert.Single(rules.EntryType("article")!.Rules);
        Assert.Equal(4, rules.Components.Count(k => k.Key.StartsWith("box", StringComparison.Ordinal)));
        Assert.Equal(20, rules.Components.Count(k => k.Key.StartsWith("leaf", StringComparison.Ordinal)));
        // Four component levels (three boxes and a leaf) hold the leaf's text; it is read once.
        JsonObject nested = new() { ["key"] = "l", ["type"] = "leaf7", ["fields"] = new JsonObject { ["text"] = "Needle in the boxes" } };
        for (var i = 2; i >= 0; i--)
        {
            nested = new JsonObject { ["key"] = "b" + i, ["type"] = "box" + i, ["fields"] = new JsonObject { ["value"] = nested } };
        }
        var document = new JsonObject
        {
            ["sys"] = new JsonObject { ["title"] = "Many boxes" },
            ["fields"] = new JsonObject { ["box"] = nested },
        };
        var text = Collect(document, rules, "article");
        Assert.Equal("Needle in the boxes", Assert.Single(text.Parts).Text);
        Assert.Equal("Needle in the boxes", text.WeightedText("D"));
        // A fifth component level is refused by the document rules: the leaf is not read.
        var deep = document.DeepClone().AsObject();
        var holder = deep["fields"]!.AsObject();
        var four = holder["box"]!;
        var five = new JsonObject { ["key"] = "extra", ["type"] = "box0", ["fields"] = new JsonObject { ["value"] = four.DeepClone() } };
        holder["box"] = five;
        Assert.Empty(Collect(deep, rules, "article").Parts);
    }

    [Fact]
    public void Weighted_collection_matches_full_collection_with_every_kind_of_child()
    {
        var badge = new SearchRuleSet("badge", [new SearchRule("label", new SearchField("label", "D", false), null)]);
        var callout = new SearchRuleSet("callout", [
            new SearchRule("headline", new SearchField("headline", "C", false), null),
            new SearchRule("body", new SearchField("body", "B", true), new SearchChild("body", SearchChildKind.RichText, ["badge"])),
        ]);
        var inner = new SearchRuleSet("inner", [new SearchRule("note", new SearchField("note", "D", false), null)]);
        var thing = new SearchRuleSet("thing", [
            new SearchRule("label", new SearchField("label", "B", false), null),
            new SearchRule("inner", null, new SearchChild("inner", SearchChildKind.Object, Object: "inner")),
        ]);
        var article = new SearchRuleSet("article", [
            new SearchRule("own", new SearchField("own", "A", false), null),
            new SearchRule("section", null, new SearchChild("section", SearchChildKind.Component, ["callout"])),
            new SearchRule("sections", null, new SearchChild("sections", SearchChildKind.Components, ["callout"])),
            new SearchRule("rich", new SearchField("rich", "C", true), new SearchChild("rich", SearchChildKind.RichText, ["callout"])),
            new SearchRule("thing", null, new SearchChild("thing", SearchChildKind.Object, Object: "thing")),
            new SearchRule("things", null, new SearchChild("things", SearchChildKind.Objects, Object: "thing")),
        ]);
        var rules = new SearchRules(
            new Dictionary<string, SearchRuleSet>(StringComparer.Ordinal) { ["article"] = article },
            new Dictionary<string, SearchRuleSet>(StringComparer.Ordinal) { ["callout"] = callout, ["badge"] = badge },
            new Dictionary<string, SearchRuleSet>(StringComparer.Ordinal) { ["thing"] = thing, ["inner"] = inner });
        var document = JsonNode.Parse("""
            {
              "sys": { "title": "Every child" },
              "fields": {
                "own": "Own words.",
                "section": { "type": "callout", "fields": {
                  "headline": "Section headline",
                  "body": { "type": "doc", "content": [
                    { "type": "paragraph", "content": [{ "type": "text", "text": "Section body" }] },
                    { "type": "component", "attrs": { "componentType": "badge", "fields": { "label": "Badge in section" } } }
                  ] }
                } },
                "sections": [
                  null,
                  { "type": "callout", "fields": { "headline": null, "body": null } },
                  { "type": "callout", "ref": { "id": "shared" }, "fields": { "headline": "Shared must not be read" } },
                  { "type": "callout", "sys": { "ref": { "id": "shared-sys" } }, "fields": { "headline": "Shared sys must not be read" } },
                  { "type": "callout", "fields": { "headline": "Listed headline" } }
                ],
                "rich": { "type": "doc", "content": [
                  { "type": "paragraph", "content": [{ "type": "text", "text": "Outer rich" }] },
                  { "type": "component", "attrs": { "componentType": "callout", "fields": {
                    "headline": "Rich headline",
                    "body": { "type": "doc", "content": [
                      { "type": "paragraph", "content": [{ "type": "text", "text": "Nested rich" }] },
                      { "type": "component", "attrs": { "componentType": "badge", "fields": { "label": "Nested badge" } } }
                    ] }
                  } } },
                  { "type": "component", "attrs": { "componentType": "callout", "ref": { "id": "shared-rich" }, "fields": {
                    "headline": "Shared rich must not be read"
                  } } }
                ] },
                "thing": { "label": "Thing label", "inner": { "note": "Thing inner" } },
                "things": [
                  null,
                  { "fields": { "label": "Listed thing", "inner": null } },
                  { "fields": { "label": null, "inner": { "note": "Listed inner" } } },
                  {},
                  { "fields": { "label": "Listed thing two", "inner": { "note": "Listed inner two" } } }
                ]
              }
            }
            """)!.AsObject();

        var text = Collect(document, rules, "article");
        var weighted = CollectWeighted(document, rules, "article");
        Assert.Equal(text.Weighted, weighted.Weighted);
        Assert.Contains("Every child", text.WeightedText("A"), StringComparison.Ordinal);
        Assert.Contains("Own words.", text.WeightedText("A"), StringComparison.Ordinal);
        Assert.Contains("Section body", text.WeightedText("B"), StringComparison.Ordinal);
        Assert.Contains("Nested rich", text.WeightedText("B"), StringComparison.Ordinal);
        Assert.Contains("Listed thing", text.WeightedText("B"), StringComparison.Ordinal);
        Assert.Contains("Section headline", text.WeightedText("C"), StringComparison.Ordinal);
        Assert.Contains("Outer rich", text.WeightedText("C"), StringComparison.Ordinal);
        Assert.Contains("Rich headline", text.WeightedText("C"), StringComparison.Ordinal);
        Assert.Contains("Listed headline", text.WeightedText("C"), StringComparison.Ordinal);
        Assert.Contains("Badge in section", text.WeightedText("D"), StringComparison.Ordinal);
        Assert.Contains("Nested badge", text.WeightedText("D"), StringComparison.Ordinal);
        Assert.Contains("Thing inner", text.WeightedText("D"), StringComparison.Ordinal);
        Assert.Contains("Listed inner", text.WeightedText("D"), StringComparison.Ordinal);
        Assert.DoesNotContain("Shared", text.WeightedText("A") + text.WeightedText("B") + text.WeightedText("C") + text.WeightedText("D"), StringComparison.Ordinal);
    }

    [Fact]
    public void Nested_text_cap_cuts_in_document_order_and_keeps_a_surrogate_pair_whole()
    {
        var leaf = new SearchRuleSet("leaf", [new SearchRule("text", new SearchField("text", "C", false), null)]);
        var article = new SearchRuleSet("article", [
            new SearchRule("own", new SearchField("own", "B", false), null),
            new SearchRule("box", null, new SearchChild("box", SearchChildKind.Components, ["leaf"])),
        ]);
        var rules = new SearchRules(
            new Dictionary<string, SearchRuleSet>(StringComparer.Ordinal) { ["article"] = article },
            new Dictionary<string, SearchRuleSet>(StringComparer.Ordinal) { ["leaf"] = leaf });
        const string before = "Zebracapbefore";
        const string pairMark = "Zebracapemoji";
        var filler = SearchTexts.NestedTextLimit - before.Length - 1 - 1 - pairMark.Length;
        var nested0 = before + " " + new string('a', filler) + "\U0001F992" + pairMark + " Zebracapafter";
        var own = new string('o', SearchTexts.NestedTextLimit + 10) + " Zebraown";
        JsonObject Box(string key, string text) => new() { ["key"] = key, ["type"] = "leaf", ["fields"] = new JsonObject { ["text"] = text } };
        var document = new JsonObject
        {
            ["sys"] = new JsonObject { ["title"] = "Cap" },
            ["fields"] = new JsonObject
            {
                ["own"] = own,
                ["box"] = new JsonArray(Box("a", nested0), Box("b", "Zebracapaftersecond")),
            },
        };
        var text = Collect(document, rules, "article");
        // The entry's own field isn't capped.
        Assert.Equal(own, Assert.Single(text.Parts, p => p.FieldKey == "own").Text);
        // Nested text is cut at the cap in document order; the emoji at the boundary is whole, so the marker after it fits.
        var nested = Assert.Single(text.Parts, p => p.FieldKey == "text");
        Assert.EndsWith("\U0001F992" + pairMark, nested.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("Zebracapafter", nested.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("Zebracapaftersecond", text.Parts.Select(p => p.Text).Aggregate(string.Empty, (a, b) => a + b), StringComparison.Ordinal);
        Assert.DoesNotContain("\uFFFD", nested.Text, StringComparison.Ordinal);
        Assert.Equal(SearchTexts.NestedTextLimit, nested.Text.EnumerateRunes().Count());
        Assert.Equal(text.Weighted, CollectWeighted(document, rules, "article").Weighted);
    }

    private static JsonObject RefField(string key, string target, string? weight = null, string kind = "ref") =>
        JsonNode.Parse($$"""
            { "key": "{{key}}", "kind": "{{kind}}", "required": false, "nullable": {{(kind == "ref" ? "true" : "false")}}, "default": {{(kind == "ref" ? "null" : "[]")}},
              "constraints": {}, "builtIn": false, "targets": ["{{target}}"]{{(weight is null ? "" : $", \"searchable\": \"{weight}\"")}} }
            """)!.AsObject();

    private static ContentSchema ReferenceSchema()
    {
        var manifest = new JsonObject
        {
            ["formatVersion"] = 1,
            ["hash"] = "sha256:test",
            ["sites"] = new JsonArray(new JsonObject
            {
                ["id"] = "main", ["locales"] = new JsonArray("nb", "en"), ["defaultLocale"] = "en", ["urlStrategy"] = "singleLocale",
                ["fallbacks"] = new JsonObject { ["nb"] = new JsonArray("en") },
            }),
            ["types"] = new JsonArray(
                Type("article", "page",
                    Field("slug", "slug", "\"required\": true, \"builtIn\": true"),
                    Field("heading", "text", "\"required\": true"),
                    Field("summary", "text", "\"searchable\": \"B\""),
                    RefField("author", "author", "C"),
                    RefField("tags", "tag", "D", "refs"),
                    RefField("editor", "author"),
                    Field("section", "component", "\"components\": [\"section\"], \"nullable\": true"),
                    Field("thing", "object", "\"object\": \"Thing\"")),
                Type("author", "entry",
                    Field("name", "text", "\"required\": true"),
                    RefField("favourite", "tag", "A")),
                Type("tag", "entry", Field("label", "text", "\"required\": true")),
                Type("image", "asset", Field("alt", "text")),
                Type("section", "component",
                    RefField("writer", "author", "B"),
                    RefField("photo", "image", "A"))),
            ["objects"] = new JsonArray(new JsonObject
            {
                ["name"] = "Thing",
                ["fields"] = new JsonArray(RefField("editor", "author", "A")),
            }),
        };
        return ContentSchema.Parse(manifest.ToJsonString());
    }

    [Fact]
    public void References_are_rules_of_their_own_and_never_parts()
    {
        var schema = ReferenceSchema();
        var rules = QueryEngine.SearchFields(schema);
        var article = rules.EntryType("article")!;
        Assert.True(rules.HasReferences("article"));
        Assert.True(rules.HasAnyReferences);
        Assert.Equal(["summary", "author", "tags", "section", "thing"], article.Rules.Select(r => r.Key));
        Assert.True(article.Rules.Single(r => r.Key == "author").Field!.Reference);
        Assert.True(article.Rules.Single(r => r.Key == "tags").Field!.Reference);
        Assert.False(article.Rules.Single(r => r.Key == "summary").Field!.Reference);
        Assert.Equal(["summary"], rules.RootKeys("article"));
        Assert.Equal(["author", "tags", "section", "thing"], rules.ReferenceRootKeys("article"));
        Assert.Equal(["summary", "author", "tags", "section", "thing"], rules.IndexRootKeys("article"));
        Assert.True(rules.Components["section"].HasReferences);
        Assert.True(rules.Objects["Thing"].HasReferences);

        var without = rules.WithoutReferences;
        Assert.False(without.HasAnyReferences);
        Assert.Equal(["summary", "section", "thing"], without.EntryType("article")!.Rules.Select(r => r.Key));
        Assert.False(without.Components["section"].HasSearchable);
        Assert.Empty(without.Objects["Thing"].Rules);

        var author = Guid.Parse("00000000-0000-7000-8000-000000000001");
        var tag1 = Guid.Parse("00000000-0000-7000-8000-000000000002");
        var tag2 = Guid.Parse("00000000-0000-7000-8000-000000000003");
        var document = new JsonObject
        {
            ["sys"] = new JsonObject { ["title"] = "Own title" },
            ["fields"] = new JsonObject
            {
                ["summary"] = "Own summary",
                ["author"] = new JsonObject { ["id"] = author.ToString(), ["type"] = "author" },
                ["tags"] = new JsonArray(new JsonObject { ["id"] = tag1.ToString(), ["type"] = "tag" }, new JsonObject { ["id"] = tag2.ToString(), ["type"] = "tag" }),
                ["section"] = new JsonObject
                {
                    ["key"] = "s", ["type"] = "section",
                    ["fields"] = new JsonObject { ["writer"] = new JsonObject { ["id"] = author.ToString(), ["type"] = "author" } },
                },
                ["thing"] = new JsonObject { ["editor"] = new JsonObject { ["id"] = tag1.ToString(), ["type"] = "author" } },
            },
        };
        var text = Collect(document, rules, "article");
        Assert.Equal(["summary"], text.Parts.Select(part => part.FieldKey));
        Assert.Equal("Own summary", text.Source.Text);
        Assert.Equal([new SearchReference(author, "C"), new SearchReference(tag1, "D"), new SearchReference(tag2, "D"),
            new SearchReference(author, "B"), new SearchReference(tag1, "A")], text.References);
        Assert.Contains("Own title", text.WeightedText("A"), StringComparison.Ordinal);
        Assert.DoesNotContain("author", text.WeightedText("C"), StringComparison.Ordinal);

        // Resolved titles join the weighted text, never the parts or the snippet source.
        var resolved = new List<ReferencedTitle> { new(author, "C", "Reference title") };
        var withTitles = text.WithReferencedTitles(resolved);
        Assert.Equal("Own summary", withTitles.Source.Text);
        Assert.Equal(["summary"], withTitles.Parts.Select(part => part.FieldKey));
        Assert.Contains("Reference title", withTitles.WeightedText("C"), StringComparison.Ordinal);
        Assert.Equal(text.References, withTitles.References);
    }

    private static ContentSchema NestedReferenceSchema(bool ownText)
    {
        var manifest = new JsonObject
        {
            ["formatVersion"] = 1,
            ["hash"] = "sha256:test",
            ["sites"] = new JsonArray(new JsonObject { ["id"] = "main", ["locales"] = new JsonArray("en"), ["defaultLocale"] = "en", ["urlStrategy"] = "singleLocale" }),
            ["types"] = new JsonArray(
                Type("article", "page",
                    Field("slug", "slug", "\"required\": true, \"builtIn\": true"),
                    Field("heading", "text", "\"required\": true"),
                    ownText ? Field("summary", "text", "\"searchable\": \"B\"") : Field("summary", "text"),
                    Field("thing", "object", "\"object\": \"Thing\"")),
                Type("author", "entry", Field("name", "text", "\"required\": true"))),
            ["objects"] = new JsonArray(new JsonObject
            {
                ["name"] = "Thing",
                ["fields"] = new JsonArray(RefField("editor", "author", "C")),
            }),
        };
        return ContentSchema.Parse(manifest.ToJsonString());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void WithoutReferences_does_not_change_the_rules_it_is_made_from(bool personal, bool ownText)
    {
        var schema = NestedReferenceSchema(ownText);
        var rules = QueryEngine.SearchFields(schema, personal);
        string Snapshot() => $"{rules.HasAnyReferences}|{rules.EntryType("article")!.HasSearchable}|{rules.Components.Count}|{rules.Objects["Thing"].HasSearchable}|"
            + SearchSections.Stamp(rules) + "|" + string.Join(",", rules.IndexRootKeys("article")) + "|" + rules.Objects["Thing"].Rules.Count;
        var before = Snapshot();
        Assert.True(rules.HasAnyReferences);
        Assert.True(rules.EntryType("article")!.HasSearchable);
        Assert.True(rules.Objects["Thing"].HasSearchable);
        var without = rules.WithoutReferences;
        Assert.Equal(before, Snapshot());
        Assert.False(without.HasAnyReferences);
        Assert.False(without.Objects["Thing"].HasSearchable);
        Assert.Equal(ownText, without.EntryType("article")!.HasSearchable);
        Assert.Equal(ownText ? ["summary"] : [], without.IndexRootKeys("article"));
        // Building a second time still agrees, and WithoutReferences of the copy is stable.
        Assert.Equal(before, Snapshot());
        Assert.False(without.WithoutReferences.HasAnyReferences);
    }

    [Fact]
    public void The_stamp_marks_reference_rules_without_changing_text_only_models()
    {
        var schema = ReferenceSchema();
        var rules = QueryEngine.SearchFields(schema);
        var without = rules.WithoutReferences;
        Assert.NotEqual(SearchSections.Stamp(without), SearchSections.Stamp(rules));
        // A model without references keeps its stamp exactly.
        Assert.Equal(SearchSections.Stamp(SearchRules.Of("article", new SearchField("summary", "B", false))),
            SearchSections.Stamp(SearchRules.Of("article", new SearchField("summary", "B", false)).WithoutReferences));
    }

    [Fact]
    public void Referenced_titles_resolve_the_reading_chain_visibility_site_and_assets()
    {
        var schema = ReferenceSchema();
        var rules = QueryEngine.SearchFields(schema);
        var entry = Guid.Parse("00000000-0000-7000-8000-000000000010");
        var author = Guid.Parse("00000000-0000-7000-8000-000000000001");
        var fallbackAuthor = Guid.Parse("00000000-0000-7000-8000-000000000002");
        var restricted = Guid.Parse("00000000-0000-7000-8000-000000000003");
        var shared = Guid.Parse("00000000-0000-7000-8000-000000000004");
        var siteOnly = Guid.Parse("00000000-0000-7000-8000-000000000005");
        var image = Guid.Parse("00000000-0000-7000-8000-000000000006");
        var titles = ReferencedTitles.ByEntry([
            new PublishedTitleRow(author, "main", "nb", "author", "public", "Norsk forfatter"),
            new PublishedTitleRow(author, "main", "en", "author", "public", "English author"),
            new PublishedTitleRow(fallbackAuthor, "main", "en", "author", "public", "Fallback author"),
            new PublishedTitleRow(restricted, "main", "nb", "author", "members", "Members author"),
            new PublishedTitleRow(shared, null, "nb", "author", "public", "Shared author"),
            new PublishedTitleRow(siteOnly, "main", "nb", "author", "public", "Site author"),
            new PublishedTitleRow(image, "main", "nb", "image", "public", "Photo file name"),
        ]);
        IReadOnlyList<SearchReference> References(params (Guid Target, string Weight)[] list) => [.. list.Select(r => new SearchReference(r.Target, r.Weight))];

        // In nb, the referrer reads nb first, then the fallback.
        var resolved = ReferencedTitles.Resolve(entry, References((author, "C"), (fallbackAuthor, "D"), (entry, "A")), "main", "nb", "public", rules, titles);
        Assert.Equal([new ReferencedTitle(author, "C", "Norsk forfatter"), new ReferencedTitle(fallbackAuthor, "D", "Fallback author")], resolved);
        // In en, the same target shows its English title.
        Assert.Equal("English author", Assert.Single(ReferencedTitles.Resolve(entry, References((author, "C")), "main", "en", "public", rules, titles)).Title);

        // A restricted target is indexed for nobody unless the referrer is as restricted; members-only referrer sees it.
        Assert.Empty(ReferencedTitles.Resolve(entry, References((restricted, "C")), "main", "nb", "public", rules, titles));
        Assert.Equal("Members author", Assert.Single(ReferencedTitles.Resolve(entry, References((restricted, "C")), "main", "nb", "members", rules, titles)).Title);
        Assert.Empty(ReferencedTitles.Resolve(entry, References((restricted, "C")), "main", "nb", "signedIn", rules, titles));

        // A shared referrer reaches only shared targets; a site's referrer reaches its own site's and shared ones.
        Assert.Equal("Shared author", Assert.Single(ReferencedTitles.Resolve(entry, References((siteOnly, "C"), (shared, "C")), null, "nb", "public", rules, titles)).Title);
        Assert.Equal(2, ReferencedTitles.Resolve(entry, References((siteOnly, "C"), (shared, "C")), "main", "nb", "public", rules, titles).Count);

        // An asset reached through a broad reference is skipped.
        Assert.Empty(ReferencedTitles.Resolve(entry, References((image, "A")), "main", "nb", "public", rules, titles));

        // One entry per target, at its highest weight, where it was first read.
        var once = ReferencedTitles.Resolve(entry, References((author, "D"), (fallbackAuthor, "C"), (author, "A")), "main", "nb", "public", rules, titles);
        Assert.Equal([new ReferencedTitle(author, "A", "Norsk forfatter"), new ReferencedTitle(fallbackAuthor, "C", "Fallback author")], once);
    }

    [Fact]
    public void Referenced_titles_are_bounded_in_document_order_and_hashed()
    {
        var schema = ReferenceSchema();
        var rules = QueryEngine.SearchFields(schema);
        var entry = Guid.Parse("ffffffff-0000-7000-8000-000000000010");
        var ids = Enumerable.Range(1, ReferencedTitles.TargetLimit + 2).Select(i => Guid.Parse($"00000000-0000-7000-8000-{i:D12}")).ToList();
        var titles = ids.ToDictionary(id => id, id => (IReadOnlyList<PublishedTitleRow>)[new PublishedTitleRow(id, "main", "nb", "author", "public", "Title " + id.ToString()[^4..])]);
        var many = ReferencedTitles.Resolve(entry, [.. ids.Select(id => new SearchReference(id, "B"))], "main", "nb", "public", rules, titles);
        Assert.Equal(ReferencedTitles.TargetLimit, many.Count);
        Assert.Equal(ids[0], many[0].Target);
        Assert.Equal(ids[^3], many[^1].Target);

        // Characters are bounded too, cut on a code point boundary.
        var longId = Guid.Parse("00000000-0000-7000-8000-000000000099");
        var longTitles = new Dictionary<Guid, IReadOnlyList<PublishedTitleRow>>
        {
            [longId] = [new PublishedTitleRow(longId, "main", "nb", "author", "public", new string('a', SearchTexts.ReferencedTitlesLimit - 1) + "\U0001F992tail")],
        };
        var bounded = Assert.Single(ReferencedTitles.Resolve(entry, [new SearchReference(longId, "C")], "main", "nb", "public", rules, longTitles));
        Assert.Equal(new string('a', SearchTexts.ReferencedTitlesLimit - 1) + "\U0001F992", bounded.Title);
        Assert.Equal(SearchTexts.ReferencedTitlesLimit, SearchTexts.CodePoints(bounded.Title));

        // A hash of weights and titles, empty with none, and different when either changes.
        Assert.Equal("", ReferencedTitles.Hash([]));
        var first = ReferencedTitles.Hash([new ReferencedTitle(longId, "C", "Title")]);
        Assert.NotEqual("", first);
        Assert.Equal(first, ReferencedTitles.Hash([new ReferencedTitle(longId, "C", "Title")]));
        Assert.NotEqual(first, ReferencedTitles.Hash([new ReferencedTitle(longId, "D", "Title")]));
        Assert.NotEqual(first, ReferencedTitles.Hash([new ReferencedTitle(longId, "C", "Other")]));
    }

    private static SearchDocumentText Collect(JsonObject document, SearchRules rules, string type)
    {
        using var parsed = JsonDocument.Parse(document.ToJsonString(), SearchSections.Stored);
        return SearchTexts.Collect(parsed.RootElement, rules, type);
    }

    private static SearchWeightedText CollectWeighted(JsonObject document, SearchRules rules, string type)
    {
        using var parsed = JsonDocument.Parse(document.ToJsonString(), SearchSections.Stored);
        return SearchTexts.CollectWeighted(parsed.RootElement, rules, type);
    }
}
