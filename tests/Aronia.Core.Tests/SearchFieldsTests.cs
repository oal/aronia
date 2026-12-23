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
    public void Searchable_fields_inside_components_and_objects_are_collected_with_their_paths_and_weights()
    {
        var withInner = Schema("""
            { "key": "title", "kind": "text", "searchable": "B" },
            { "key": "inner", "kind": "component", "components": ["inner"], "nullable": true },
            { "key": "body", "kind": "richText", "searchable": "C" }
            """, Type("inner", "component", Field("deep", "richText", "\"searchable\": \"D\"")));

        var fields = QueryEngine.SearchFields(withInner)["article"];
        Assert.Equal(
            ["title", "deep", "body", "title", "deep", "body", "title", "deep", "body", "label", "note", "label", "note", "title", "deep", "body"],
            fields.Select(f => f.Key));
        Assert.Equal(["B", "D", "C", "B", "D", "C", "B", "D", "C", "B", "C", "B", "C", "B", "D", "C"], fields.Select(f => f.Weight));
        Assert.All(fields, f => Assert.True(f.Nested));
        // Two occurrences of the same field key in different places have different paths and a stamp that tells them apart.
        Assert.NotEqual(fields[0].PathSignature(), fields[3].PathSignature());
        Assert.NotEqual(fields[1].PathSignature(), fields[4].PathSignature());
        Assert.Equal(16, fields.Select(f => f.PathSignature()).Distinct().Count());
        // Nested plain text and rich text are told apart, and nested rich text is flagged.
        Assert.True(fields[2].RichText);
        Assert.False(fields[9].RichText);
        // Personal data is included by default and left out for a reader that withholds it, at any depth.
        Assert.Contains(fields, f => f.Key == "note");
        var withheld = QueryEngine.SearchFields(withInner, personal: false)["article"];
        Assert.DoesNotContain(withheld, f => f.Key == "note");
        // Nothing under a personal-data field is indexed for a reader that withholds it.
        Assert.DoesNotContain(withheld, f => f.PathSignature().StartsWith("k:personalCard/", StringComparison.Ordinal));
    }

    [Fact]
    public void A_nested_field_inherits_visibility_permission_and_personal_rules_from_above()
    {
        var manifest = JsonNode.Parse($$"""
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
        var fields = QueryEngine.SearchFields(schema)["article"];
        // The visible component: its own field, the nested component below it, its personal field, and the personal branch.
        Assert.Equal(["shown", "deep", "personalField", "deep", "shown", "deep", "personalField", "deep"], fields.Select(f => f.Key));
        // A hidden parent takes everything below it out, and a hidden or gated field takes its own branch out.
        Assert.DoesNotContain(fields, f => f.PathSignature().StartsWith("k:hidden/", StringComparison.Ordinal));
        Assert.DoesNotContain(fields, f => f.PathSignature().StartsWith("k:gated/", StringComparison.Ordinal));
        Assert.DoesNotContain(fields, f => f.PathSignature().StartsWith("k:visible/k:outer/c:outer/k:hiddenField", StringComparison.Ordinal));
        Assert.DoesNotContain(fields, f => f.PathSignature().StartsWith("k:visible/k:outer/c:outer/k:hiddenBranch", StringComparison.Ordinal));
        Assert.DoesNotContain(fields, f => f.PathSignature().StartsWith("k:visible/k:outer/c:outer/k:gatedField", StringComparison.Ordinal));
        Assert.DoesNotContain(fields, f => f.PathSignature().StartsWith("k:visible/k:outer/c:outer/k:gatedBranch", StringComparison.Ordinal));

        var withheld = QueryEngine.SearchFields(schema, personal: false)["article"];
        Assert.Equal(["shown", "deep"], withheld.Select(f => f.Key));
        Assert.DoesNotContain(withheld, f => f.PathSignature().StartsWith("k:personalParent/", StringComparison.Ordinal));
        Assert.DoesNotContain(withheld, f => f.PathSignature().Contains("personalField", StringComparison.Ordinal));
        Assert.DoesNotContain(withheld, f => f.PathSignature().Contains("personalBranch", StringComparison.Ordinal));
    }
}
