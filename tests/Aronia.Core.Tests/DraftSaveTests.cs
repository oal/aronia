using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Operations;
using Aronia.Operations.Entries;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Core.Tests;

/// <summary>What a draft write leaves out because its patch can't change it, and that what it leaves out was right to leave.</summary>
public sealed class DraftSaveTests
{
    private static readonly ContentSchema Schema = ContentSchema.Parse("""
        {
          "formatVersion": 1, "hash": "sha256:draft-save",
          "sites": [ { "id": "main", "locales": ["en"], "defaultLocale": "en", "urlStrategy": "localePrefix" } ],
          "types": [
            { "key": "page", "name": "Page", "kind": "entry", "localized": true, "titleField": "heading",
              "fields": [
                { "key": "heading", "kind": "text", "nullable": true, "localized": true, "renamedFrom": ["title"] },
                { "key": "body", "kind": "richText", "localized": true, "default": { "type": "doc", "content": [] } },
                { "key": "sections", "kind": "components", "localized": true, "default": [], "components": ["hero"] },
                { "key": "seo", "kind": "object", "localized": true, "default": { "note": null }, "object": "Seo" },
                { "key": "about", "kind": "object", "localized": true, "default": { "text": null }, "object": "About" },
                { "key": "links", "kind": "refs", "localized": true, "default": [], "targets": ["page"] },
                { "key": "next", "kind": "ref", "nullable": true, "localized": true, "targets": ["page"] },
                { "key": "rank", "kind": "number", "format": "int32", "default": 0 }
              ] },
            { "key": "hero", "name": "Hero", "kind": "component", "standalone": false,
              "fields": [ { "key": "headline", "kind": "text", "nullable": true } ] }
          ],
          "objects": [
            { "name": "Seo", "fields": [ { "key": "note", "kind": "text", "nullable": true } ] },
            { "name": "About", "fields": [ { "key": "text", "kind": "richText", "nullable": true }, { "key": "seo", "kind": "object", "nullable": true, "object": "Seo" } ] }
          ]
        }
        """);

    private static readonly ContentTypeSchema Page = Schema.FindType("page")!;
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private static JsonObject To(Guid id) => new() { ["id"] = id.ToString(), ["type"] = "page" };

    [Theory]
    [InlineData("heading", false, false)]
    [InlineData("seo", false, false)]
    [InlineData("links", false, false)]
    [InlineData("rank", false, false)]
    [InlineData("body", true, false)]
    [InlineData("about", true, false)]
    [InlineData("sections", true, true)]
    public void What_a_field_can_hold_goes_through_the_objects_in_it(string field, bool richText, bool keys)
    {
        Assert.Equal(richText, RichTextBudget.CanHold(Page.FindField(field)!));
        Assert.Equal(keys, ComponentKeys.CanHold(Page.FindField(field)!));
    }

    [Fact]
    public void Only_a_patch_that_can_change_the_rich_text_counts_it()
    {
        var current = Page.CreateDefaults();
        current["body"] = JsonNode.Parse("""{ "type": "doc", "content": [ { "type": "paragraph" }, { "type": "paragraph" }, { "type": "paragraph" } ] }""");
        var normalizer = new ValueNormalizer(Schema) { MaxRichTextNodes = 5 };

        Drafts.Prepare(Page, current, new JsonObject { ["heading"] = "A", ["seo.note"] = "B", ["rank"] = 3 }, null, normalizer);
        Assert.Empty(normalizer.PartBudgets);

        // Another rich text of the part has what the body leaves, beside a text in the same patch.
        JsonObject Text(int paragraphs) => new() { ["type"] = "doc", ["attrs"] = new JsonObject { ["schemaVersion"] = 1 }, ["content"] = new JsonArray([.. Enumerable.Range(0, paragraphs).Select(_ => (JsonNode)new JsonObject { ["type"] = "paragraph" })]) };
        Drafts.Prepare(Page, current, new JsonObject { ["heading"] = "A", ["about.text"] = Text(0) }, null, normalizer);
        Assert.Equal(4, Assert.Single(normalizer.PartBudgets).Value.Had);
        var refused = Assert.Throws<Problems.ProblemException>(() =>
            Drafts.Prepare(Page, current, new JsonObject { ["heading"] = "A", ["about.text"] = Text(3) }, null, new ValueNormalizer(Schema) { MaxRichTextNodes = 5 }));
        Assert.StartsWith("/fields/about/text", refused.Problem.Errors[0].Pointer, StringComparison.Ordinal);
    }

    /// <summary>What a rich text given whole replaces is counted only when the limit alone doesn't decide, and decides then as it always did.</summary>
    [Fact]
    public void Replaced_rich_text_gives_its_nodes_back()
    {
        static JsonObject Text(int paragraphs) => new() { ["type"] = "doc", ["attrs"] = new JsonObject { ["schemaVersion"] = 1 }, ["content"] = new JsonArray([.. Enumerable.Range(0, paragraphs).Select(_ => (JsonNode)new JsonObject { ["type"] = "paragraph" })]) };
        static JsonObject Markdown(int paragraphs) => new() { ["$markdown"] = string.Join("\n\n", Enumerable.Repeat("#", paragraphs)) };
        static JsonObject Html(int paragraphs) => new() { ["$html"] = string.Concat(Enumerable.Repeat("<h1></h1>", paragraphs)) };
        static string? Refused(JsonObject current, JsonObject set)
        {
            var normalizer = new ValueNormalizer(Schema) { MaxRichTextNodes = 5 };
            return Record.Exception(() => Drafts.Prepare(Page, current, set, null, normalizer)) is { } ex
                ? Assert.IsType<Problems.ProblemException>(ex).Problem.Errors[0] is var error ? $"{error.Pointer} {error.Message}" : null
                : null;
        }

        // The body holds 9 nodes, more than the 5 a part may have now: it may be as large again, and no larger.
        foreach (var make in new Func<int, JsonObject>[] { Text, Markdown, Html })
        {
            var current = Page.CreateDefaults();
            current["body"] = Text(8);
            Assert.Null(Refused(current, new JsonObject { ["body"] = make(4) }));
            Assert.Null(Refused(current, new JsonObject { ["body"] = make(8) }));
            var message = Refused(current, new JsonObject { ["body"] = make(9) });
            Assert.StartsWith("/fields/body", message, StringComparison.Ordinal);
            Assert.Contains("9", message, StringComparison.Ordinal); // what the part had is what it may have

            // Both given: what one leaves is the other's, in the order they are given.
            Assert.Null(Refused(current, new JsonObject { ["body"] = make(4), ["about.text"] = make(3) }));
            Assert.StartsWith("/fields/about/text", Refused(current, new JsonObject { ["body"] = make(4), ["about.text"] = make(4) }), StringComparison.Ordinal);

            // What isn't replaced counts.
            current["body"] = Text(2);
            Assert.Null(Refused(current, new JsonObject { ["about"] = new JsonObject { ["text"] = make(1) } }));
            Assert.StartsWith("/fields/about/text", Refused(current, new JsonObject { ["about"] = new JsonObject { ["text"] = make(2) } }), StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("""{ "a": 1, "b": [ "x", null ] }""", """{ "a": 1, "b": [ "x", null ] }""")]
    [InlineData("""{ "a": 1, "b": 2 }""", """{ "b": 2, "a": 1 }""")]
    [InlineData("""{ "a": "\u00e5" }""", """{ "a": "å" }""")]
    [InlineData("""{ "a": 1.0 }""", """{ "a": 1 }""")]
    [InlineData("""{ "a": null }""", "{}")]
    [InlineData("""[ 1, 2 ]""", """[ 2, 1 ]""")]
    [InlineData("""[]""", "{}")]
    [InlineData("\"a\"", "\"a\"")]
    [InlineData("null", "{}")]
    public void Values_compared_as_they_are_written_are_alike_when_they_are_deeply_equal(string a, string b)
    {
        var (first, second) = (JsonNode.Parse(a), JsonNode.Parse(b));
        var expected = JsonNode.DeepEquals(JsonNode.Parse(a), JsonNode.Parse(b));
        Assert.Equal(expected, Drafts.SameValue(first, second));
        Assert.Equal(expected, Drafts.SameValue(second, first)); // now with nodes made
        var large = new JsonObject { ["text"] = new string('å', 50_000), ["value"] = first?.DeepClone() };
        Assert.Equal(expected, Drafts.SameValue(large, new JsonObject { ["text"] = new string('å', 50_000), ["value"] = second?.DeepClone() }));
    }

    /// <summary>A stored value is compared as it is read, which must say what comparing the nodes says: values alike, in another order, and with one thing changed.</summary>
    [Fact]
    public void A_stored_value_holds_what_it_is_deeply_equal_to()
    {
        string[] scalars = ["null", "true", "false", "0", "-0", "1", "1.0", "1e0", "10", "1e1", "0.1", "9223372036854775807", "9223372036854775808", "\"\"", "\"a\"", "\"1\"", "\"\\u00e5\"", "\"å\"", "\"\\\"<&\\n\"", "\"😀\"", "\"\\ud83d\\ude00\""];
        string[] names = ["a", "b", "\\u0061b", "å", "type", "type2", ""];
        var random = new Random(1201);
        string Value(int depth)
        {
            switch (random.Next(depth > 3 ? 1 : 3))
            {
                case 0:
                    return scalars[random.Next(scalars.Length)];
                case 1:
                    return $"[{string.Join(',', Enumerable.Range(0, random.Next(4)).Select(_ => Value(depth + 1)))}]";
                default:
                    return $"{{{string.Join(',', names.OrderBy(_ => random.Next()).Take(random.Next(5)).Select(n => $"\"{n}\":{Value(depth + 1)}"))}}}";
            }
        }
        static string Turned(JsonNode? node) => node switch
        {
            JsonObject o => $"{{{string.Join(',', o.Reverse().Select(p => $"{JsonValue.Create(p.Key)!.ToJsonString()}:{Turned(p.Value)}"))}}}",
            JsonArray a => $"[{string.Join(',', a.Select(Turned))}]",
            _ => node?.ToJsonString() ?? "null",
        };
        var alike = 0;
        void Same(string a, string b)
        {
            var expected = JsonNode.DeepEquals(JsonNode.Parse(a), JsonNode.Parse(b));
            Assert.True(expected == Drafts.Holds(JsonNode.Parse(a), JsonNode.Parse(b)), $"{a} and {b}");
            // Nodes made in code hold a value of .NET, not the JSON it was read from.
            static JsonNode? Made(JsonNode? node) => node switch
            {
                JsonObject o => new JsonObject(o.Select(p => KeyValuePair.Create(p.Key, Made(p.Value)))),
                JsonArray a => new JsonArray([.. a.Select(Made)]),
                JsonValue v when v.TryGetValue<string>(out var text) => JsonValue.Create(text),
                JsonValue v when v.TryGetValue<bool>(out var flag) => JsonValue.Create(flag),
                JsonValue v when v.TryGetValue<int>(out var number) => JsonValue.Create(number),
                _ => node?.DeepClone(),
            };
            var made = Made(JsonNode.Parse(b));
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(a), made) == Drafts.Holds(JsonNode.Parse(a), made), $"{a} and {b}, made");
            alike += expected ? 1 : 0;
        }
        for (var i = 0; i < 20_000; i++)
        {
            var value = Value(0);
            Same(value, Turned(JsonNode.Parse(value)));
            Same(value, Value(0));
            // One scalar of it is another.
            var (from, to) = (scalars[random.Next(scalars.Length)], scalars[random.Next(scalars.Length)]);
            var at = value.IndexOf(":" + from, StringComparison.Ordinal);
            if (at >= 0 && value[at + 1 + from.Length] is ',' or '}')
            {
                Same(value, $"{value[..(at + 1)]}{to}{value[(at + 1 + from.Length)..]}");
            }
        }
        Assert.True(alike > 20_000);

        // More properties than are looked through: compared as nodes.
        static string Wide(IEnumerable<int> numbers) => $"{{{string.Join(',', numbers.Select(n => $"\"p{n}\":{n}"))}}}";
        foreach (var count in new[] { 63, 64, 65, 200 })
        {
            Same(Wide(Enumerable.Range(0, count)), Wide(Enumerable.Range(0, count).Reverse()));
            Same(Wide(Enumerable.Range(0, count)), Wide(Enumerable.Range(1, count)));
            Same(Wide(Enumerable.Range(0, count)), Wide(Enumerable.Range(0, count - 1)));
        }
    }

    /// <summary>Parts as they can be stored: published or not, drafted or not, with earlier keys, unknown keys and values from before a field was localized.</summary>
    private static IEnumerable<PartState> Parts()
    {
        var random = new Random(1107);
        for (var round = 0; round < 400; round++)
        {
            var schema = random.Next(4) == 0 ? Page.Invariant : Page.Variant;
            var data = Values(random);
            var published = random.Next(4) == 0 ? null
                : new VersionRow(Guid.NewGuid(), Guid.Empty, "en", 1, VersionRow.Published, data, null, Schema.Hash, [], null, Actor.System.ToRef(), Now);
            var draft = Values(random);
            // A draft's changed fields go by their current keys, and may name one it has no value of.
            var changed = draft.Select(p => p.Key).Where(k => k != "title" && random.Next(2) == 0).Concat(random.Next(5) == 0 ? ["next"] : []).Distinct().ToList();
            yield return new PartState(schema, new PartRow(Guid.Empty, "en", published?.Id, null, null, 1, [], Now, Now),
                random.Next(4) == 0 ? null : new DraftRow(Guid.Empty, "en", null, 2, draft, null, changed, [], [], Actor.System.ToRef(), Now), published)
            {
                Fallback = random.Next(3) == 0 ? Values(random) : null,
                DraftFallback = random.Next(3) == 0 ? Values(random) : null,
            };
        }

        static JsonObject Values(Random random)
        {
            var values = new JsonObject();
            foreach (var (key, value) in new (string, Func<JsonNode?>)[]
            {
                ("heading", () => "H" + random.Next(2)), ("title", () => "T" + random.Next(2)), ("rank", () => random.Next(2)), ("future", () => new JsonArray(random.Next(2))),
                ("next", () => null), ("links", () => new JsonArray(To(new Guid(random.Next(3), 0, 0, new byte[8])))),
                ("seo", () => new JsonObject { ["note"] = "N" + random.Next(2) }),
            })
            {
                if (random.Next(2) == 0)
                {
                    values[key] = value();
                }
            }
            return values;
        }
    }

    [Fact]
    public void A_write_carries_what_the_whole_view_would_give_it()
    {
        var carried = 0;
        foreach (var part in Parts())
        {
            var (expected, saved) = (part.CurrentFields, part.CurrentFields);
            part.Schema.CarryInto(expected, part.RawCurrent);
            part.Schema.CarryInto(saved, part.RawCarried);
            Assert.Equal(expected.ToJsonString(), saved.ToJsonString());
            carried += expected.Count > part.Schema.Fields.Count ? 1 : 0;
        }
        Assert.InRange(carried, 50, 390);
    }

    [Fact]
    public void A_drafts_references_are_those_of_its_changed_fields()
    {
        foreach (var part in Parts().Where(p => p.Draft is not null))
        {
            var (data, changed) = (part.Draft!.Data, part.Draft.ChangedFields);
            var expected = ValueWalker.References(Schema, part.Schema, part.Schema.Upgrade(data)).Where(r => changed.Contains(EntryWrites.TopField(r.Path))).Select(r => (r.Path, r.Target));
            Assert.Equal(expected, EntryWrites.DraftReferences(Schema, part.Schema, Guid.Empty, "en", null, data, changed).Select(r => (r.FieldPath, r.ToEntryId)));
            Assert.Equal(expected, EntryWrites.DraftReferences(Schema, part.Schema, Guid.Empty, "en", null, part.Schema.Upgrade(data), changed, upgraded: true).Select(r => (r.FieldPath, r.ToEntryId)));
        }
    }

    [Fact]
    public void A_parts_drafted_changes_are_those_between_its_whole_views()
    {
        var changed = 0;
        foreach (var part in Parts())
        {
            var (fields, before, after) = part.DraftedChanges();
            Assert.Equal(part.Schema.ChangedFields(part.CurrentFields, part.BaseFields), fields);
            Assert.Equal(System.Text.Json.JsonSerializer.Serialize(FieldChanges.Between(part.Schema, part.BaseFields, part.CurrentFields, fields)),
                System.Text.Json.JsonSerializer.Serialize(FieldChanges.Between(part.Schema, before, after, fields)));
            changed += fields.Count;
        }
        Assert.InRange(changed, 100, 2000);
    }

    [Fact]
    public void A_title_read_alone_is_the_whole_views()
    {
        var parts = Parts().ToList();
        var titles = new HashSet<string?>();
        foreach (var (invariant, variant) in parts.Where(p => p.IsInvariant).Zip(parts.Where(p => !p.IsInvariant)))
        {
            var entry = new LoadedEntry(new EntryRow(Guid.Empty, "page", null, "active", Now, Actor.System.ToRef()), Page, invariant,
                new Dictionary<string, PartState> { ["en"] = variant }, null);
            foreach (var locale in new[] { "en", "nb" })
            {
                Assert.Equal(EntryLoader.Title(Page, entry.CurrentFields(locale)), entry.TitleIn(locale));
            }
            titles.Add(entry.TitleIn("en"));
        }
        Assert.Contains("H1", titles);
        Assert.Contains("T1", titles);
        Assert.Contains(null, titles);
    }
}
