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
              { "key": "text", "kind": "text", {{Plain}} }, { "key": "inner", "kind": "component", "components": ["part"], {{Plain}} } ] } ] }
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
}
