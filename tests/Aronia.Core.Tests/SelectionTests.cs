using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Query;
using Aronia.Schema;

namespace Aronia.Core.Tests;

/// <summary>Selections that repeat a part of themselves, and values as they were written.</summary>
public sealed class SelectionTests
{
    private const string Plain = "\"required\": false, \"nullable\": true, \"localized\": false, \"default\": null, \"constraints\": {}, \"builtIn\": false";

    /// <summary>An article over <paramref name="count"/> component types, each of which holds all of them.</summary>
    private static ContentSchema Containers(int count)
    {
        var keys = string.Join(", ", Enumerable.Range(0, count).Select(i => $"\"box{i}\""));
        var items = $$"""{ "key": "items", "kind": "components", "components": [{{keys}}], {{Plain}} }""";
        var types = string.Concat(Enumerable.Range(0, count).Select(i => $$""", { "key": "box{{i}}", "name": "Box{{i}}", "kind": "component", "localized": false, "fields": [{{items}}] }"""));
        return TestSchemas.With("sha256:containers" + count,
            ("{ \"key\": \"summary\"", items + ", { \"key\": \"summary\""),
            ("      ]\n    }\n  ]", "      ]\n    }" + types + "\n  ]"));
    }

    private static Selection Inside(Selection? inner) => new(true, false,
        inner is null ? new Dictionary<string, FieldSelection>() : new Dictionary<string, FieldSelection> { ["items"] = new(inner, inner, []) }, new Dictionary<string, Selection>());

    [Fact]
    public void The_selection_for_a_type_is_computed_once()
    {
        var article = new Selection(true, false, new Dictionary<string, FieldSelection>(), new Dictionary<string, Selection>());
        var selection = new Selection(false, false, new Dictionary<string, FieldSelection>(), new Dictionary<string, Selection>(StringComparer.Ordinal) { ["article"] = article });
        Assert.Same(selection.ForEntryType("article"), selection.ForEntryType("article"));
        Assert.Same(selection.ForEntryType("page"), selection.ForEntryType("page"));
        Assert.NotSame(selection.ForEntryType("article"), selection.ForEntryType("page"));
    }

    [Fact]
    public void A_part_a_selection_repeats_is_checked_once()
    {
        // Forty types nested four deep are two and a half million places, and one hundred and sixty parts.
        var schema = Containers(40);
        var types = schema.Types.Where(t => t.IsComponent).Select(t => t.Key).ToList();
        Selection? level = null;
        for (var depth = 0; depth < 4; depth++)
        {
            var box = Inside(level);
            level = new Selection(true, false, new Dictionary<string, FieldSelection>(), types.ToDictionary(t => t, _ => box));
        }
        var resolved = SelectParser.Check(new Selection(true, false, new Dictionary<string, FieldSelection> { ["items"] = new(level, level, []) }, new Dictionary<string, Selection>()), schema, schema.FindType("article")!, []);

        var seen = new HashSet<Selection>(ReferenceEqualityComparer.Instance);
        void Walk(Selection selection)
        {
            if (seen.Add(selection))
            {
                foreach (var inner in selection.Fields.Values.Select(f => f.Nested).OfType<Selection>().Concat(selection.Fragments.Values))
                {
                    Walk(inner);
                }
            }
        }
        Walk(resolved);
        Assert.InRange(seen.Count, 100, 1000);
        Assert.Equal(0, resolved.Depth);
        Assert.Contains("box39", resolved.Fields["items"].Nested!.Fragments["box0"].Fields["items"].Nested!.Fragments.Keys);
    }

    [Fact]
    public void Collapsing_a_value_gives_what_was_written()
    {
        var id = "0198c0de-0000-7000-8000-000000000001";
        var schema = ContentSchema.Parse($$"""
            { "formatVersion": 1, "hash": "sha256:collapse", "sites": [ { "id": "main", "locales": ["en"], "defaultLocale": "en", "urlStrategy": "singleLocale" } ],
              "types": [
                { "key": "thing", "name": "Thing", "kind": "entry", "localized": false, "titleField": null, "fields": [
                  { "key": "one", "kind": "ref", "targets": ["thing"], {{Plain}} }, { "key": "many", "kind": "refs", "targets": ["thing"], {{Plain}} },
                  { "key": "link", "kind": "link", {{Plain}} }, { "key": "raw", "kind": "json", {{Plain}} },
                  { "key": "parts", "kind": "components", "components": ["part"], {{Plain}} } ] },
                { "key": "part", "name": "Part", "kind": "component", "standalone": true, "localized": false, "fields": [ { "key": "one", "kind": "ref", "targets": ["thing"], {{Plain}} } ] } ] }
            """);
        var stub = $$"""{ "id": "{{id}}", "type": "thing", "sys": { "title": "T", "url": null, "locale": null } }""";
        var values = JsonNode.Parse($$"""
            { "one": {{stub}}, "many": [ {{stub}} ], "link": { "kind": "internal", "ref": {{stub}}, "anchor": "a", "query": null, "url": "/t#a", "locale": "en" },
              "raw": {{stub}},
              "parts": [ { "key": "a", "type": "part", "sys": { "ref": null }, "fields": { "one": {{stub}} } }, { "key": "b", "type": "part", "sys": { "ref": "{{id}}" }, "fields": { "one": {{stub}} } } ] }
            """)!.AsObject();
        ReferenceExpander.Collapse(schema, schema.FindType("thing")!, values);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse($$"""
            { "one": { "id": "{{id}}" }, "many": [ { "id": "{{id}}" } ], "link": { "kind": "internal", "ref": { "id": "{{id}}" }, "anchor": "a", "query": null },
              "raw": {{stub}},
              "parts": [ { "key": "a", "type": "part", "fields": { "one": { "id": "{{id}}" } } }, { "key": "b", "type": "part", "ref": "{{id}}" } ] }
            """), values), values.ToJsonString());
    }
}
