using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Json;
using Aronia.Schema;

namespace Aronia.Core.Tests;

/// <summary>Expanding with what is known of a rich text's blocks gives what walking all of it gives, and builds less.</summary>
public sealed class RichTextBlocksTests
{
    private const string Rest = "\"required\": false, \"nullable\": true, \"localized\": false, \"default\": null, \"constraints\": {}, \"builtIn\": false";

    private static readonly ContentSchema Schema = ContentSchema.Parse($$$$"""
        { "formatVersion": 1, "hash": "sha256:blocks", "sites": [ { "id": "main", "locales": ["en"], "defaultLocale": "en", "urlStrategy": "singleLocale" } ],
          "types": [
            { "key": "page", "name": "Page", "kind": "entry", "localized": false, "titleField": null, "fields": [
              { "key": "body", "kind": "richText", "components": ["part"], {{{{Rest}}}} }, { "key": "plain", "kind": "richText", {{{{Rest}}}} },
              { "key": "parts", "kind": "components", "components": ["part"], {{{{Rest}}}} } ] },
            { "key": "part", "name": "Part", "kind": "component", "standalone": true, "localized": false, "fields": [
              { "key": "text", "kind": "richText", "components": ["part"], {{{{Rest}}}} }, { "key": "to", "kind": "ref", "targets": ["page"], {{{{Rest}}}} } ] } ] }
        """);

    // The last digit says what an entry is: 0-4 a live page, 5-6 a live part, 7 a page and 8-9 a part that aren't live.
    private static string Id(int n) => $"0198c0de-0000-7000-8000-00000000000{n}";

    private static string Text(Random random) => random.Next(6) switch
    {
        0 => """{"type":"text","text":"says \"internal\" and \"component\""}""",
        1 => $$$$"""{"type":"text","text":"out","marks":[{"type":"link","attrs":{"kind":"external","href":"https://example.com"}}]}""",
        2 => $$$$"""{"type":"text","text":"in","marks":[{"type":"bold"},{"type":"link","attrs":{"ref":{"id":"{{{{Id(random.Next(5))}}}}"},"kind":"internal","query":"a=1"}}]}""",
        3 => $$$$"""{"type":"text","text":"gone","marks":[{"type":"link","attrs":{"kind": "internal","ref":{"id":"{{{{Id(7)}}}}"}}}]}""",
        _ => """{"type":"text","text":"words"}""",
    };

    private static string Part(Random random, int depth, string type)
    {
        var key = "k" + random.Next(1000);
        return random.Next(3) == 0
            ? $$$$"""{"key":"{{{{key}}}}","{{{{type}}}}":"part","ref":"{{{{Id(random.Next(5, 10) is 7 ? 5 : random.Next(8, 10))}}}}"}"""
            : $$$$"""{"key":"{{{{key}}}}","{{{{type}}}}":"part","fields":{"to":{"id":"{{{{Id(random.Next(8))}}}}"},"text":{{{{(depth > 2 ? "null" : Doc(random, depth + 1))}}}}}}""";
    }

    private static string Block(Random random, int depth, bool components) => random.Next(components ? 6 : 4) switch
    {
        0 => $$$$"""{"type":"bulletList","content":[{"type":"listItem","content":[{"type":"paragraph","content":[{{{{Text(random)}}}},{{{{Text(random)}}}}]}]}]}""",
        1 => """{"type":"horizontalRule"}""",
        < 4 => $$$$"""{"type":"paragraph","content":[{{{{Text(random)}}}},{{{{Text(random)}}}}]}""",
        _ => $$$$"""{"type":"component","attrs":{{{{Part(random, depth, "componentType")}}}}}""",
    };

    private static string Doc(Random random, int depth = 0, bool components = true) => random.Next(12) switch
    {
        0 => """{"type":"doc"}""",
        1 => """{"type":"doc","content":[]}""",
        _ => $$$$"""{"type":"doc","content":[{{{{string.Join(",", Enumerable.Range(0, random.Next(1, 7)).Select(_ => Block(random, depth, components)))}}}}]}""",
    };

    private static async Task<(string Values, string Loads, string Removed)> ExpandAsync(string json, bool find)
    {
        var stored = StoredJson.ParseElement(json);
        var values = JsonObject.Create(stored)!;
        var known = find ? new RichTextBlocks() : null;
        known?.Find(stored, values);
        var loads = new List<string>();
        var removed = new List<string>();
        await ReferenceExpander.ExpandAsync(Schema, Schema.FindType("page")!, values, (ids, whole, _) =>
        {
            loads.Add(string.Join(",", ids.Order()) + "|" + string.Join(",", whole.Order()));
            return ValueTask.FromResult<IReadOnlyDictionary<Guid, ReferencedEntry>>(ids.ToDictionary(id => id, id =>
            {
                var n = id.ToString()[^1] - '0';
                var part = n is 5 or 6 or 8 or 9;
                // A shared part has a rich text of its own, which nothing is known of.
                var fields = part && whole.Contains(id)
                    ? JsonNode.Parse($$$$"""{"to":{"id":"{{{{Id(1)}}}}"},"text":{"type":"doc","content":[{"type":"paragraph","content":[{"type":"text","text":"x","marks":[{"type":"link","attrs":{"kind":"internal","ref":{"id":"{{{{Id(2)}}}}"}}}]}]}]}}""")!.AsObject()
                    : null;
                return new ReferencedEntry(id, part ? "part" : "page", "T" + n, "/p" + n, n < 7, fields) { Whole = whole.Contains(id), Size = 100 };
            }));
        }, new ExpandOptions(DropNotLive: true) { RichText = known, Removed = (_, key) => removed.Add(key) }, TestContext.Current.CancellationToken);
        PublishedReads.AddAliases(Schema.FindType("page")!, values, known);
        return (values.ToJsonString(), string.Join("\n", loads), string.Join(",", removed.Order(StringComparer.Ordinal)));
    }

    [Fact]
    public async Task Expanding_known_blocks_gives_what_walking_every_block_gives()
    {
        var (links, gone) = (0, 0);
        for (var seed = 0; seed < 400; seed++)
        {
            var random = new Random(seed);
            var json = $$$$"""{"body":{{{{Doc(random)}}}},"plain":{{{{Doc(random, components: false)}}}},"parts":[{{{{Part(random, 0, "type")}}}},{{{{Part(random, 0, "type")}}}}]}""";
            var walked = await ExpandAsync(json, find: false);
            Assert.Equal(walked, await ExpandAsync(json, find: true));
            links += walked.Values.Contains("?a=1", StringComparison.Ordinal) ? 1 : 0;
            gone += walked.Removed.Contains("body", StringComparison.Ordinal) ? 1 : 0;
        }
        // The documents hold what this is about.
        Assert.True(links > 50 && gone > 20, $"{links} documents with links and {gone} that lost a component");
    }

    [Fact]
    public void Only_the_blocks_with_a_link_or_a_component_are_known()
    {
        var json = $$$$"""
            {"body":{"type":"doc","content":[
              {"type":"paragraph","content":[{"type":"text","text":"none"}]},
              {"type":"paragraph","content":[{"type":"text","text":"in","marks":[{"type":"link","attrs":{"kind":"internal","ref":{"id":"{{{{Id(1)}}}}"}}}]}]},
              {"type":"component","attrs":{"key":"a","componentType":"part","fields":{}} } ]},
             "plain":{"type":"doc","content":[{"type":"paragraph","content":[{"type":"text","text":"internal component"}]}]},
             "parts":null}
            """;
        var stored = StoredJson.ParseElement(json);
        var values = JsonObject.Create(stored)!;
        var known = new RichTextBlocks();
        known.Find(stored, values);
        var body = values["body"]!.AsObject();
        Assert.Equal([body["content"]![1]!, body["content"]![2]!], known.Of(body)!);
        Assert.Empty(known.Of(values["plain"]!.AsObject())!);
        Assert.Null(known.Of(body.DeepClone().AsObject()));
        Assert.Same(body["content"]![2]!["attrs"], Assert.Single(ValueWalker.RichTextComponents(body, known)));
        // A component that was taken out of the text isn't looked at any more.
        body["content"]!.AsArray().RemoveAt(2);
        Assert.Empty(ValueWalker.RichTextComponents(body, known));
        Assert.Single(ValueWalker.RichTextLinkMarks(body, known));
    }

    /// <summary>What a read expands in a rich text is looked for in the blocks that are known, and no other is read for it.</summary>
    [Fact]
    public void Known_blocks_are_looked_into_and_the_others_left_alone()
    {
        var link = $$$$"""[{"type":"text","text":"in","marks":[{"type":"link","attrs":{"kind":"internal","ref":{"id":"{{{{Id(1)}}}}"}}}]}]""";
        var json = $$$$"""
            {"body":{"type":"doc","content":[
              {"type":"paragraph","content":[{"type":"text","text":"none"}]},
              {"type":"paragraph","content":{{{{link}}}}},
              {"type":"component","attrs":{"key":"a","componentType":"part","fields":{}}} ]}}
            """;
        var stored = StoredJson.ParseElement(json);
        var values = JsonObject.Create(stored)!;
        var body = values["body"]!.AsObject();
        var known = new RichTextBlocks();
        known.Find(stored, values);
        var found = RichTextParts.Of(body, known)!;
        var walked = RichTextParts.Of(body)!;
        Assert.Equal((1, 1), (found.Links.Count, found.Components.Count));
        Assert.Equal(walked.Links, found.Links);
        Assert.Equal(walked.Components, found.Components, ReferenceEqualityComparer.Instance);

        // A link written into a block that is known to have none shows which blocks are looked into.
        body["content"]![0]!["content"] = JsonNode.Parse(link);
        Assert.Single(RichTextParts.Of(body, known)!.Links);
        Assert.Equal(2, RichTextParts.Of(body, new RichTextBlocks())!.Links.Count);
        var plain = new RichTextBlocks();
        plain.AddPlain(body);
        Assert.Null(RichTextParts.Of(body, plain));
    }

    [Theory]
    [InlineData("""{"a":[1,{"kind": "internal"}]}""", false)]
    [InlineData("""{"type":"component"}""", false)]
    [InlineData("""{"text":"an internal component, \"internal\""}""", true)]
    [InlineData("{}", true)]
    public void Nothing_to_expand_is_told_alike_from_bytes_and_text(string json, bool nothing)
    {
        Assert.Equal(nothing, RichTextBlocks.HasNothingToExpand(json));
        Assert.Equal(nothing, RichTextBlocks.HasNothingToExpand(StoredJson.ParseElement(json)));
    }

    [Fact]
    public void A_selection_keeps_its_fields_as_they_are_stored_and_the_other_keys_whole()
    {
        var link = $$$$"""{"type":"doc","content":[{"type":"paragraph"},{"type":"paragraph","content":[{"type":"text","text":"in","marks":[{"type":"link","attrs":{"kind":"internal","ref":{"id":"{{{{Id(1)}}}}"}}}]}]}]}""";
        var kept = new HashSet<string>(["z", "body", "old", "nothing", "count", "missing"], StringComparer.Ordinal);
        foreach (var (json, expected) in new[]
        {
            // The stored order stays, a null and a number too, and an unselected field goes even where it has a link or a selected field's key inside.
            ($$$$"""{"id":"1","sys":{"title":"T","fields":{"a":1}},"fields":{"z":[1,{"a":2}],"a":{"z":1},"body":{{{{link}}}},"other":{{{{link}}}},"old":"o","nothing":null,"count":1.50},"type":"page","links":["x"],"none":null}""",
                $$$$"""{"id":"1","sys":{"title":"T","fields":{"a":1}},"fields":{"z":[1,{"a":2}],"body":{{{{link}}}},"old":"o","nothing":null,"count":1.50},"type":"page","links":["x"],"none":null}"""),
            ("""{"id":"1","fields":{"a":1}}""", """{"id":"1","fields":{}}"""),
            ("""{"id":"1","fields":null}""", """{"id":"1","fields":null}"""),
            ("""{"id":"1"}""", """{"id":"1"}"""),
        })
        {
            var known = new RichTextBlocks();
            var document = Query.DocumentShaper.ReadDocument(StoredJson.ParseElement(json), kept, known, out var plain);
            Assert.Equal(expected, document.ToJsonString());
            Assert.Equal(!json.Contains("internal", StringComparison.Ordinal), plain);
            if (document["fields"]?["body"] is JsonObject body)
            {
                Assert.Same(body["content"]![1], Assert.Single(known.Of(body)!));
            }
            Assert.Equal(json, Query.DocumentShaper.ReadDocument(StoredJson.ParseElement(json), null, new RichTextBlocks(), out _).ToJsonString());
        }
    }

    [Fact]
    public void No_node_is_made_for_a_field_that_is_not_selected()
    {
        const int Unselected = 5000;
        var stored = StoredJson.ParseElement("{\"id\":\"1\",\"fields\":{\"kept\":1," + string.Join(",", Enumerable.Range(0, Unselected).Select(i => $"\"f{i}\":{{\"a\":[1]}}")) + "}}");
        var kept = new HashSet<string>(["kept"], StringComparer.Ordinal);
        var blocks = new RichTextBlocks();
        Query.DocumentShaper.ReadDocument(stored, kept, blocks, out _);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var document = Query.DocumentShaper.ReadDocument(stored, kept, blocks, out _);
        var each = (GC.GetAllocatedBytesForCurrentThread() - before) / (double)Unselected;
        Assert.Equal("""{"id":"1","fields":{"kept":1}}""", document.ToJsonString());
        // Its name is read as a text of some 32 bytes. A node and its place in an object take more than 100.
        Assert.True(each < 50, $"{each:0.0} bytes for each field that isn't selected");
    }

    [Fact]
    public void A_hits_document_is_its_stored_json()
    {
        const string json = """{"id": "1", "sys": {"title": "Blå \u2028 \"x\""}, "fields": {}}""";
        var hit = new Query.DocumentHit(Guid.Empty, "main", "en", "page", "public");
        Assert.Equal("", hit.DocumentJson);
        Assert.Equal(json, (hit with { Document = StoredJson.ParseElement(json) }).DocumentJson);
        Assert.Equal(json, new Query.DocumentHit(Guid.Empty, "main", "en", "page", "public", json).DocumentJson);
        Assert.Equal(JsonValueKind.Undefined, hit.Document.ValueKind);
        // One that is nested too deep to parse is kept as text: the hits beside it are still found.
        var deep = new string('[', 1100) + new string(']', 1100);
        var unread = new Query.DocumentHit(Guid.Empty, "main", "en", "page", "public", System.Text.Encoding.UTF8.GetBytes(deep));
        Assert.Equal((JsonValueKind.Undefined, deep), (unread.Document.ValueKind, unread.DocumentJson));
    }

    [Fact]
    public void A_hits_equality_and_hash_code_do_not_change_when_its_document_is_read()
    {
        const string json = """{"id":"1","sys":{"title":"T"},"fields":{}}""";
        var fromText = new Query.DocumentHit(Guid.Empty, "main", "en", "page", "public", json);
        var fromBytes = new Query.DocumentHit(Guid.Empty, "main", "en", "page", "public", System.Text.Encoding.UTF8.GetBytes(json));
        var before = fromBytes.GetHashCode();
        Assert.Equal(fromText, fromBytes);
        Assert.Equal(fromText.GetHashCode(), fromBytes.GetHashCode());
        Assert.Equal(json, fromBytes.DocumentJson);
        Assert.Equal(before, fromBytes.GetHashCode());
        Assert.Equal(fromText, fromBytes);
        Assert.NotEqual(fromText, new Query.DocumentHit(Guid.Empty, "main", "en", "page", "public", json.Replace("T", "U")));
    }
}
