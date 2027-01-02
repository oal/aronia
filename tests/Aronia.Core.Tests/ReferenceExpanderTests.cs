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

    /// <summary>One as storage writes it is completed in place, and any other is made anew: what is read is the same.</summary>
    [Theory]
    [InlineData("""{ "key": "k", "type": "part", "fields": { "text": "t" } }""", """{"key":"k","type":"part","sys":{"ref":null},"fields":{"text":"t"}}""")]
    [InlineData("""{ "type": "part", "fields": { "text": "t" }, "key": "k" }""", """{"key":"k","type":"part","sys":{"ref":null},"fields":{"text":"t"}}""")]
    [InlineData("""{ "key": "k", "type": "part", "fields": { "text": "t" }, "extra": 1 }""", """{"key":"k","type":"part","sys":{"ref":null},"fields":{"text":"t"}}""")]
    [InlineData("""{ "key": "k", "type": "part", "ref": null }""", """{"key":"k","type":"part","sys":{"ref":null},"fields":{}}""")]
    [InlineData("""{ "key": "k", "type": "part", "fields": null }""", """{"key":"k","type":"part","sys":{"ref":null},"fields":{}}""")]
    [InlineData("""{ "type": "part" }""", """{"key":null,"type":"part","sys":{"ref":null},"fields":{}}""")]
    public async Task An_embedded_component_is_read_in_one_shape(string stored, string read)
    {
        var values = await ExpandAsync($$"""{ "parts": [ {{stored}}, {{stored}} ] }""", new Dictionary<Guid, JsonObject>());
        Assert.Equal($"[{read},{read}]", values["parts"]!.ToJsonString());
        values = await ExpandAsync($$"""{ "parts": [ { "key": "o", "type": "part", "fields": { "inner": {{stored}} } } ] }""", new Dictionary<Guid, JsonObject>());
        Assert.Equal(read, values["parts"]![0]!["fields"]!["inner"]!.ToJsonString());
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

    [Fact]
    public async Task A_target_named_by_a_stub_first_is_loaded_whole_for_a_field_the_caller_expands_in_a_shared_component()
    {
        // The value's own 'one' shows the target as a stub; the shared component, which comes in later, has it in 'to', which the caller expands.
        var schema = Schema();
        var values = JsonNode.Parse($$"""{ "one": { "id": "{{Shared(1)}}" }, "parts": [ { "key": "a", "type": "part", "ref": "{{Shared(0)}}" } ] }""")!.AsObject();
        var whole = new List<Guid>();
        await ReferenceExpander.ExpandAsync(schema, schema.FindType("thing")!, values, (ids, all, _) =>
        {
            whole.AddRange(all);
            return ValueTask.FromResult<IReadOnlyDictionary<Guid, ReferencedEntry>>(ids.ToDictionary(id => id, id =>
                new ReferencedEntry(id, "part", "T", null, true, id == Shared(0) ? new JsonObject { ["to"] = new JsonObject { ["id"] = Shared(1).ToString() } } : []) { Whole = all.Contains(id) }));
        }, new ExpandOptions(DropNotLive: true) { Whole = field => field.Key == "to" }, TestContext.Current.CancellationToken);
        Assert.Equal([Shared(0), Shared(1)], whole);
        Assert.NotNull(values["parts"]![0]!["fields"]!["to"]!["sys"]);
    }

    [Fact]
    public async Task A_shared_component_that_holds_itself_is_expanded_five_levels_deep()
    {
        var stored = new Dictionary<Guid, JsonObject>
        {
            [Shared(0)] = JsonNode.Parse($$"""
                { "text": "0", "to": { "id": "{{Shared(1)}}" },
                  "more": [ { "key": "e", "type": "part", "fields": { "text": "between" } }, { "key": "m", "type": "part", "ref": "{{Shared(1)}}" } ] }
                """)!.AsObject(),
            [Shared(1)] = JsonNode.Parse($$"""{ "text": "1", "inner": { "key": "i", "type": "part", "ref": "{{Shared(0)}}" } }""")!.AsObject(),
        };
        var values = await ExpandAsync($$"""{ "parts": [ { "key": "a", "type": "part", "ref": "{{Shared(0)}}" } ] }""", stored);
        var at = values["parts"]![0]!;
        for (var n = 1; n < ReferenceExpander.MaxDepth; n++)
        {
            at = n % 2 == 1 ? at["fields"]!["more"]![1]! : at["fields"]!["inner"]!;
        }
        // The deepest one's own references and embedded components are as everywhere else; the shared component in it stays as stored.
        Assert.NotNull(at["fields"]!["to"]!["sys"]);
        Assert.Equal("""{"key":"e","type":"part","sys":{"ref":null},"fields":{"text":"between"}}""", at["fields"]!["more"]![0]!.ToJsonString());
        Assert.Equal($$"""{"key":"m","type":"part","ref":"{{Shared(1)}}"}""", at["fields"]!["more"]![1]!.ToJsonString());
    }

    [Fact]
    public async Task At_most_a_thousand_shared_components_are_expanded_in_a_value_the_outer_ones_first()
    {
        // One that holds 60, which hold 60 each: 1 + 60 + the first 939 of the 3 600.
        var stored = Enumerable.Range(0, 3).ToDictionary(Shared, n => new JsonObject
        {
            ["more"] = new JsonArray([.. Enumerable.Range(0, n == 2 ? 0 : 60).Select(k => (JsonNode)new JsonObject { ["key"] = $"k{k}", ["type"] = "part", ["ref"] = Shared(n + 1).ToString() })]),
        });
        var values = await ExpandAsync($$"""{ "parts": [ { "key": "a", "type": "part", "ref": "{{Shared(0)}}" } ] }""", stored);
        var second = values["parts"]![0]!["fields"]!["more"]!.AsArray();
        Assert.All(second, item => Assert.NotNull(item!["fields"]));
        var third = second.SelectMany(item => item!["fields"]!["more"]!.AsArray()).ToList();
        Assert.Equal(3600, third.Count);
        Assert.All(third.Take(939), item => Assert.NotNull(item!["sys"]));
        Assert.All(third.Skip(939), item => Assert.Equal(["key", "type", "ref"], item!.AsObject().Select(p => p.Key)));
    }

    [Fact]
    public async Task A_shared_component_past_the_limit_is_not_loaded_and_each_value_has_a_limit_of_its_own()
    {
        var schema = Schema();
        var ids = Enumerable.Range(0, ReferenceExpander.MaxShared + 5).Select(_ => Guid.NewGuid()).ToList();
        JsonObject Value(IEnumerable<Guid> held) =>
            new() { ["parts"] = new JsonArray([.. held.Select((id, k) => (JsonNode)new JsonObject { ["key"] = $"k{k}", ["type"] = "part", ["ref"] = id.ToString() })]) };
        var (many, one) = (Value(ids), Value(ids.TakeLast(1)));
        var asked = new List<Guid>();
        await ReferenceExpander.ExpandAllAsync(schema, [(schema.FindType("thing")!, many), (schema.FindType("thing")!, one)], (wanted, _, _) =>
        {
            asked.AddRange(wanted);
            return ValueTask.FromResult<IReadOnlyDictionary<Guid, ReferencedEntry>>(wanted.ToDictionary(id => id, id => new ReferencedEntry(id, "part", "T", null, true, [])));
        }, new ExpandOptions(DropNotLive: true), TestContext.Current.CancellationToken);
        Assert.Equal([.. ids.Take(ReferenceExpander.MaxShared), ids[^1]], asked);
        Assert.Equal(ReferenceExpander.MaxShared, many["parts"]!.AsArray().Count(item => item!["sys"] is not null));
        Assert.NotNull(one["parts"]![0]!["sys"]);
    }

    private static ReferenceExpander.Loader Sized(int size) => (ids, _, _) =>
        ValueTask.FromResult<IReadOnlyDictionary<Guid, ReferencedEntry>>(ids.ToDictionary(id => id, id => new ReferencedEntry(id, "part", "T", null, true, new JsonObject { ["text"] = "t" }) { Size = size }));

    private static JsonObject Holds(int count) =>
        new() { ["parts"] = new JsonArray([.. Enumerable.Range(0, count).Select(k => (JsonNode)new JsonObject { ["key"] = $"k{k}", ["type"] = "part", ["ref"] = Shared(k % 3).ToString() })]) };

    [Fact]
    public async Task Shared_components_are_expanded_in_a_value_until_what_they_bring_in_reaches_the_limit()
    {
        var schema = Schema();
        var (many, one) = (Holds(20), Holds(1));
        await ReferenceExpander.ExpandAllAsync(schema, [(schema.FindType("thing")!, many), (schema.FindType("thing")!, one)], Sized((ReferenceExpander.MaxSharedSize / 4) + 1), new ExpandOptions(DropNotLive: true),
            TestContext.Current.CancellationToken);
        // The one that reaches it is the last, and the next value has room of its own.
        Assert.Equal(["k0", "k1", "k2", "k3"], many["parts"]!.AsArray().Where(p => p!["sys"] is not null).Select(p => (string?)p!["key"]));
        Assert.All(many["parts"]!.AsArray().Skip(4), p => Assert.Equal(["key", "type", "ref"], p!.AsObject().Select(f => f.Key)));
        Assert.NotNull(one["parts"]![0]!["sys"]);
        // One larger than the limit is still expanded, alone.
        var large = Holds(2);
        await ReferenceExpander.ExpandAsync(schema, schema.FindType("thing")!, large, Sized(ReferenceExpander.MaxSharedSize * 2), new ExpandOptions(DropNotLive: true), TestContext.Current.CancellationToken);
        Assert.Equal([true, false], large["parts"]!.AsArray().Select(p => p!["sys"] is not null));
    }

    [Fact]
    public async Task What_several_values_bring_in_is_counted_together_and_refused_past_the_budget()
    {
        var schema = Schema();
        async Task<bool> FitsAsync(Aronia.Query.ExpansionBudget? budget, params JsonObject[] values)
        {
            try
            {
                await ReferenceExpander.ExpandAllAsync(schema, [.. values.Select(v => ((IFieldSet)schema.FindType("thing")!, v))], Sized(1000), new ExpandOptions(DropNotLive: true) { Budget = budget },
                    TestContext.Current.CancellationToken);
                return true;
            }
            catch (Aronia.Problems.ProblemException e)
            {
                Assert.Equal("tooComplex", e.Problem.Reason);
                Assert.True(budget!.Exceeded);
                return false;
            }
        }
        Assert.True(await FitsAsync(new(4000), Holds(2), Holds(2)));
        Assert.False(await FitsAsync(new(3999), Holds(2), Holds(2)));
        Assert.True(await FitsAsync(null, Holds(2), Holds(2)));
        // Over several calls too, and stubs count with their texts.
        var budget = new Aronia.Query.ExpansionBudget(2500);
        Assert.True(await FitsAsync(budget, Holds(2)));
        Assert.True(await FitsAsync(budget, new JsonObject { ["one"] = new JsonObject { ["id"] = Thing.ToString() } }));
        Assert.False(await FitsAsync(budget, Holds(1)));
    }

    /// <summary>Through its own fields, an embedded component's or an object's; not a type that only holds one that may.</summary>
    [Fact]
    public void A_type_may_hold_itself_when_its_fields_allow_it_at_any_depth()
    {
        string Type(string key, bool standalone, string fields) =>
            $$"""{ "key": "{{key}}", "name": "{{key}}", "kind": "component", "standalone": {{(standalone ? "true" : "false")}}, "localized": false, "fields": [ {{fields}} ] }""";
        string Holds(string kind, string component) => $$"""{ "key": "f", "kind": "{{kind}}", "components": ["{{component}}"], {{Plain}} }""";
        var schema = ContentSchema.Parse($$"""
            { "formatVersion": 1, "hash": "sha256:self", "sites": [ { "id": "main", "locales": ["en"], "defaultLocale": "en", "urlStrategy": "singleLocale" } ],
              "objects": [ { "name": "Box", "fields": [ {{Holds("component", "boxed")}} ] } ],
              "types": [ {{string.Join(", ",
                Type("own", true, Holds("components", "own")),
                Type("text", true, Holds("richText", "embedded")), Type("embedded", false, Holds("component", "text")),
                Type("boxed", true, $$"""{ "key": "f", "kind": "object", "object": "Box", {{Plain}} }"""),
                Type("holder", true, Holds("components", "own")), Type("leaf", true, $$"""{ "key": "f", "kind": "text", {{Plain}} }"""))}} ] }
            """);
        Assert.Equal(["own", "text", "boxed"], schema.Types.Where(t => t.MayHoldItself).Select(t => t.Key));
    }
}
