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
        var text = SearchTexts.Collect(document, rules, "article");
        Assert.Equal("Needle in the boxes", Assert.Single(text.Parts).Text);
        Assert.Equal("Needle in the boxes", text.WeightedText("D"));
        // A fifth component level is refused by the document rules: the leaf is not read.
        var deep = document.DeepClone().AsObject();
        var holder = deep["fields"]!.AsObject();
        var four = holder["box"]!;
        var five = new JsonObject { ["key"] = "extra", ["type"] = "box0", ["fields"] = new JsonObject { ["value"] = four.DeepClone() } };
        holder["box"] = five;
        Assert.Empty(SearchTexts.Collect(deep, rules, "article").Parts);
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
        var text = SearchTexts.Collect(document, rules, "article");
        // The entry's own field isn't capped.
        Assert.Equal(own, Assert.Single(text.Parts, p => p.FieldKey == "own").Text);
        // Nested text is cut at the cap in document order; the emoji at the boundary is whole, so the marker after it fits.
        var nested = Assert.Single(text.Parts, p => p.FieldKey == "text");
        Assert.EndsWith("\U0001F992" + pairMark, nested.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("Zebracapafter", nested.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("Zebracapaftersecond", text.Parts.Select(p => p.Text).Aggregate(string.Empty, (a, b) => a + b), StringComparison.Ordinal);
        Assert.DoesNotContain("\uFFFD", nested.Text, StringComparison.Ordinal);
        Assert.Equal(SearchTexts.NestedTextLimit, nested.Text.EnumerateRunes().Count());
    }
}
