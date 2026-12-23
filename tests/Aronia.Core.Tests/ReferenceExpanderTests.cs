using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Schema;

namespace Aronia.Core.Tests;

/// <summary>What expanding references asks storage for: whole entries only where their fields are returned.</summary>
public sealed class ReferenceExpanderTests
{
    private const string Plain = "\"required\": false, \"nullable\": true, \"localized\": false, \"default\": null, \"constraints\": {}, \"builtIn\": false";

    private static readonly Guid Part = Guid.Parse("0198c0de-0000-7000-8000-000000000001");

    private static readonly Guid Holder = Guid.Parse("0198c0de-0000-7000-8000-000000000002");

    private static readonly Guid Thing = Guid.Parse("0198c0de-0000-7000-8000-000000000003");

    private static ContentSchema Schema() => ContentSchema.Parse($$"""
        { "formatVersion": 1, "hash": "sha256:expander", "sites": [ { "id": "main", "locales": ["en"], "defaultLocale": "en", "urlStrategy": "singleLocale" } ],
          "types": [
            { "key": "thing", "name": "Thing", "kind": "entry", "localized": false, "titleField": null, "fields": [
              { "key": "one", "kind": "ref", "targets": ["thing", "part"], {{Plain}} }, { "key": "other", "kind": "ref", "targets": ["thing"], {{Plain}} },
              { "key": "parts", "kind": "components", "components": ["part"], {{Plain}} } ] },
            { "key": "part", "name": "Part", "kind": "component", "standalone": true, "localized": false, "fields": [
              { "key": "text", "kind": "text", {{Plain}} }, { "key": "inner", "kind": "component", "components": ["part"], {{Plain}} },
              { "key": "more", "kind": "components", "components": ["part"], {{Plain}} },
              { "key": "to", "kind": "ref", "targets": ["part"], {{Plain}} } ] } ] }
        """);

    private static async Task<(JsonObject Values, List<(Guid[] Ids, Guid[] Whole)> Loads)> ExpandAsync(string json, Func<FieldSchema, bool>? whole = null)
    {
        var schema = Schema();
        var values = JsonNode.Parse(json)!.AsObject();
        var loads = new List<(Guid[], Guid[])>();
        await ReferenceExpander.ExpandAsync(schema, schema.FindType("thing")!, values, (ids, all, _) =>
        {
            loads.Add(([.. ids.Order()], [.. all.Order()]));
            return ValueTask.FromResult<IReadOnlyDictionary<Guid, ReferencedEntry>>(ids.ToDictionary(id => id, id =>
            {
                var fields = !all.Contains(id) ? new JsonObject { ["blob"] = null, ["alt"] = null }
                    : id == Holder ? new JsonObject { ["text"] = "holder", ["inner"] = new JsonObject { ["key"] = "i", ["type"] = "part", ["ref"] = Part.ToString() } }
                    : new JsonObject { ["text"] = "part" };
                return new ReferencedEntry(id, id == Thing ? "thing" : "part", "T", null, true, fields) { Whole = all.Contains(id) };
            }));
        }, new ExpandOptions(DropNotLive: true) { Whole = whole }, TestContext.Current.CancellationToken);
        return (values, loads);
    }

    [Fact]
    public async Task A_stub_asks_for_no_whole_entry_and_a_shared_component_does()
    {
        var (values, loads) = await ExpandAsync($$"""{ "one": { "id": "{{Thing}}" }, "parts": [ { "key": "a", "type": "part", "ref": "{{Part}}" } ] }""");
        var load = Assert.Single(loads);
        Assert.Equal([Part, Thing], load.Ids);
        Assert.Equal([Part], load.Whole);
        Assert.Equal("T", (string?)values["one"]!["sys"]!["title"]);
        Assert.Equal("part", (string?)values["parts"]![0]!["fields"]!["text"]);
    }

    [Fact]
    public async Task A_field_the_caller_expands_asks_for_its_whole_targets()
    {
        var other = Guid.Parse("0198c0de-0000-7000-8000-000000000004");
        var (_, loads) = await ExpandAsync($$"""{ "one": { "id": "{{Thing}}" }, "other": { "id": "{{other}}" } }""", field => field.Key == "other");
        Assert.Equal([other], Assert.Single(loads).Whole);
    }

    [Fact]
    public async Task An_entry_named_by_a_stub_first_is_loaded_again_for_a_component_that_shares_it()
    {
        // The first round knows the part as a stub only; the holder, loaded in it, has the part as a shared component.
        var (values, loads) = await ExpandAsync($$"""{ "one": { "id": "{{Part}}" }, "parts": [ { "key": "a", "type": "part", "ref": "{{Holder}}" } ] }""");
        Assert.Equal(2, loads.Count);
        Assert.Equal([Holder], loads[0].Whole);
        Assert.Equal([Part], loads[1].Whole);
        var inner = values["parts"]![0]!["fields"]!["inner"]!;
        Assert.Equal("part", (string?)inner["fields"]!["text"]);
        Assert.Equal(Part.ToString(), (string?)inner["sys"]!["ref"]);
    }

    /// <summary>Shared components by number: what storage has of them, so a test can say what the expander did to it.</summary>
    private static Guid Shared(int n) => Guid.Parse($"0198c0de-0000-7000-8000-0000000001{n:00}");

    private static async Task<JsonObject> ExpandAsync(string json, Dictionary<Guid, JsonObject> stored, ExpandOptions? options = null)
    {
        var schema = Schema();
        var values = JsonNode.Parse(json)!.AsObject();
        var before = stored.ToDictionary(e => e.Key, e => e.Value.ToJsonString());
        await ReferenceExpander.ExpandAsync(schema, schema.FindType("thing")!, values, (ids, all, _) =>
            ValueTask.FromResult<IReadOnlyDictionary<Guid, ReferencedEntry>>(ids.ToDictionary(id => id, id => new ReferencedEntry(id, "part", "T", null, true, stored[id]) { Whole = all.Contains(id) })),
            options ?? new ExpandOptions(DropNotLive: true), TestContext.Current.CancellationToken);
        Assert.All(stored, e => Assert.Equal(before[e.Key], e.Value.ToJsonString()));
        return values;
    }

    [Fact]
    public async Task Shared_components_inside_each_others_lists_are_expanded_to_the_depth_components_may_nest()
    {
        // Each holds the next, in a list and beside it: one more than a round each reaches.
        var stored = Enumerable.Range(0, 8).ToDictionary(Shared, n => JsonNode.Parse($$"""
            { "text": "{{n}}", "more": [ { "key": "e", "type": "part", "fields": { "text": "between", "more": [ { "key": "s", "type": "part", "ref": "{{Shared(n + 1)}}" } ] } } ] }
            """)!.AsObject());
        var values = await ExpandAsync($$"""{ "parts": [ { "key": "a", "type": "part", "ref": "{{Shared(0)}}" } ] }""", stored);
        var at = values["parts"]![0]!;
        for (var n = 0; n < 5; n++)
        {
            Assert.Equal(Shared(n).ToString(), (string?)at["sys"]!["ref"]);
            Assert.Equal(n.ToString(System.Globalization.CultureInfo.InvariantCulture), (string?)at["fields"]!["text"]);
            var between = at["fields"]!["more"]![0]!;
            Assert.Equal("""{"ref":null}""", between["sys"]!.ToJsonString());
            at = between["fields"]!["more"]![0]!;
        }
        // Deeper than components nest: left as stored.
        Assert.Equal($$"""{"key":"s","type":"part","ref":"{{Shared(5)}}"}""", at.ToJsonString());
    }

    [Fact]
    public async Task An_entry_shared_twice_is_expanded_in_both_places_and_the_document_read_stays_as_it_was()
    {
        var stored = new Dictionary<Guid, JsonObject>
        {
            [Shared(0)] = JsonNode.Parse($$"""{ "text": "outer", "inner": { "key": "i", "type": "part", "ref": "{{Shared(1)}}" } }""")!.AsObject(),
            [Shared(1)] = JsonNode.Parse("""{ "text": "inner", "more": [ { "key": "m", "type": "part", "fields": { "text": "embedded" } } ] }""")!.AsObject(),
        };
        string Ref(string key, int n) => $$"""{ "key": "{{key}}", "type": "part", "ref": "{{Shared(n)}}" }""";
        var values = await ExpandAsync($$"""{ "parts": [ {{Ref("a", 0)}}, { "key": "b", "type": "part", "fields": { "inner": {{Ref("i", 0)}} } }, {{Ref("c", 1)}}, {{Ref("d", 0)}} ] }""", stored);
        var parts = values["parts"]!.AsArray();
        Assert.Equal(["a", "b", "c", "d"], parts.Select(p => (string?)p!["key"]));
        Assert.Equal(parts[0]!["fields"]!.ToJsonString(), parts[1]!["fields"]!["inner"]!["fields"]!.ToJsonString());
        Assert.Equal(parts[0]!["fields"]!.ToJsonString(), parts[3]!["fields"]!.ToJsonString());
        Assert.Equal(parts[2]!["fields"]!.ToJsonString(), parts[0]!["fields"]!["inner"]!["fields"]!.ToJsonString());
        Assert.Equal("embedded", (string?)parts[2]!["fields"]!["more"]![0]!["fields"]!["text"]);
    }

    [Fact]
    public async Task Embedded_components_are_kept_not_copied_and_walked_once()
    {
        var asked = new List<string>();
        var schema = Schema();
        var values = JsonNode.Parse($$"""
            { "one": { "id": "{{Thing}}" },
              "parts": [ { "key": "a", "type": "part", "fields": { "text": "a", "inner": { "key": "i", "type": "part", "fields": { "text": "i", "more": [ { "key": "m", "type": "part", "fields": { "text": "m" } } ] } } } } ] }
            """)!.AsObject();
        var deepest = values["parts"]![0]!["fields"]!["inner"]!["fields"]!["more"]![0]!["fields"]!;
        await ReferenceExpander.ExpandAsync(schema, schema.FindType("thing")!, values, (ids, _, _) =>
            ValueTask.FromResult<IReadOnlyDictionary<Guid, ReferencedEntry>>(ids.ToDictionary(id => id, id => new ReferencedEntry(id, "thing", "T", null, true, null) { Whole = false })),
            new ExpandOptions(DropNotLive: true) { Whole = field => { asked.Add(field.Key); return false; } }, TestContext.Current.CancellationToken);
        Assert.Same(deepest, values["parts"]![0]!["fields"]!["inner"]!["fields"]!["more"]![0]!["fields"]);
        Assert.Single(asked, "one");
        Assert.Equal("""{"key":"m","type":"part","sys":{"ref":null},"fields":{"text":"m"}}""", values["parts"]![0]!["fields"]!["inner"]!["fields"]!["more"]![0]!.ToJsonString());
    }

    [Fact]
    public async Task References_in_a_circle_end_as_stubs()
    {
        var stored = new Dictionary<Guid, JsonObject>
        {
            [Shared(0)] = JsonNode.Parse($$"""{ "text": "0", "to": { "id": "{{Shared(1)}}" }, "inner": { "key": "i", "type": "part", "ref": "{{Shared(1)}}" } }""")!.AsObject(),
            [Shared(1)] = JsonNode.Parse($$"""{ "text": "1", "to": { "id": "{{Shared(0)}}" } }""")!.AsObject(),
        };
        var values = await ExpandAsync($$"""{ "parts": [ { "key": "a", "type": "part", "ref": "{{Shared(0)}}" } ] }""", stored);
        var outer = values["parts"]![0]!["fields"]!;
        string Stub(int n) => $$$"""{"id":"{{{Shared(n)}}}","type":"part","sys":{"title":"T","url":null,"locale":null}}""";
        Assert.Equal(Stub(1), outer["to"]!.ToJsonString());
        Assert.Equal(Stub(0), outer["inner"]!["fields"]!["to"]!.ToJsonString());
    }
}
