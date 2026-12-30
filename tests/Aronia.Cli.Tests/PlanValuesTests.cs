using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Cli.Content;
using Aronia.Cli.Manifest;
using Aronia.Cli.Plans;

namespace Aronia.Cli.Tests;

/// <summary>What <c>export --into</c> may leave out of a value it writes again: only what applying fills in.</summary>
public sealed class PlanValuesTests
{
    private static readonly SchemaManifest Schema = new()
    {
        FormatVersion = 1,
        Hash = "sha256:0",
        Types =
        [
            new ManifestType
            {
                Key = "card",
                Name = "Card",
                Kind = "component",
                Fields =
                [
                    new ManifestField { Key = "shown", Kind = "boolean", Default = JsonSerializer.SerializeToElement(true) },
                    new ManifestField { Key = "wide", Kind = "boolean" },
                    new ManifestField { Key = "tags", Kind = "list" },
                    new ManifestField { Key = "note", Kind = "text" },
                    new ManifestField { Key = "price", Kind = "decimal" },
                    new ManifestField { Key = "label", Kind = "text", RenamedFrom = ["oldLabel"] },
                    new ManifestField { Key = "body", Kind = "richText" },
                ],
                Computed = [new ManifestField { Key = "oldLabel", Kind = "text" }],
            },
        ],
    };

    [Theory]
    // False isn't the default, true is; an empty list and null are what a missing list and text are filled with.
    [InlineData("""{ "shown": false, "wide": false, "tags": [], "note": null }""", """{ "shown": false, "wide": false }""")]
    [InlineData("""{ "shown": true, "note": "" }""", """{ "note": "" }""")]
    [InlineData("""{ "body": { "type": "doc", "content": [] } }""", """{ "body": { "type": "doc", "content": [] } }""")]
    public void A_nested_value_is_left_out_only_where_applying_fills_in_the_same(string fields, string written)
    {
        var component = new JsonObject { ["type"] = "card", ["key"] = "a", ["fields"] = JsonNode.Parse(fields) };

        var shaped = new PlanValues(Schema).Shape(component, before: null, new ManifestField { Key = "card", Kind = "component" });

        Assert.Equal(JsonNode.Parse(written)!.ToJsonString(), shaped!["fields"]!.ToJsonString());
    }

    [Fact]
    public void A_computed_values_whole_key_is_not_a_renamed_fields_earlier_key()
    {
        var component = new JsonObject { ["type"] = "card", ["key"] = "a", ["fields"] = new JsonObject { ["oldLabel"] = null } };

        var shaped = new PlanValues(Schema).Shape(component, before: null, new ManifestField { Key = "card", Kind = "component" });

        Assert.True(shaped!["fields"]!.AsObject().ContainsKey("oldLabel"));
        Assert.Null(shaped["fields"]!["oldLabel"]);
    }

    private static PlanValueMapper Mapper(string folder = "/plan", string? homeId = null)
    {
        var references = new PlanImages.References(
            new Dictionary<string, IReadOnlyList<JsonObject>>(), new Dictionary<JsonObject, IReadOnlyList<string>>(),
            new Dictionary<JsonObject, string?>(), new Dictionary<string, IReadOnlyList<string>>());
        return new PlanValueMapper(new PlanValueMapper.Context(
            Schema, folder, "plan.yaml", new PlanLinks(_ => Guid.Empty, _ => null), references, new HashSet<JsonNode>(),
            key => key == "home" && homeId is not null ? homeId : key,
            homeId is null ? new Dictionary<string, string>() : new Dictionary<string, string> { [homeId] = "home" }, Connection: null!, new HashSet<string>()));
    }

    /// <summary>What the export writes for a plan's value when the host has <paramref name="stored"/>.</summary>
    private static JsonNode? Exported(string stored, string before, ManifestField field) =>
        Mapper().MapField(JsonNode.Parse(stored), JsonNode.Parse(before), beforePresent: true, field, "/steps/0");

    [Theory]
    [InlineData("paragraph", true)]
    [InlineData("heading", false)]
    public void Html_stays_only_where_the_field_allows_what_it_gives(string node, bool stays)
    {
        const string before = """{ "$html": "<p>Hello</p>" }""";
        var written = Exported(
            """{ "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [{ "type": "paragraph", "content": [{ "type": "text", "text": "Hello" }] }] }""",
            before, new ManifestField { Key = "body", Kind = "richText", Allow = new ManifestRichTextAllow { Nodes = [node], Marks = [] } });

        Assert.Equal(stays, JsonNode.DeepEquals(JsonNode.Parse(before), written));
    }

    [Theory]
    [InlineData("\"0.5\"", "\"0.50\"", true)]
    [InlineData("\"0.5\"", "0.5", true)]
    [InlineData("\"0.5\"", "5e-1", true)]
    [InlineData("\"0.5\"", "\".5\"", false)]
    [InlineData("\"0.5\"", "\"5e-1\"", false)]
    [InlineData("\"0.5\"", "\"+0.5\"", false)]
    [InlineData("\"0.5\"", "\"00.5\"", false)]
    [InlineData("\"0.5\"", "\" 0.5\"", false)]
    [InlineData("\"1\"", "\"1.00000000000000000000000000001\"", false)]
    [InlineData("\"1\"", "1.00000000000000000000000000001", false)]
    [InlineData("\"0\"", "1e-40", false)]
    [InlineData("\"0\"", "1e-999999999999999999", false)]
    [InlineData("\"0\"", "0e-999999999999999999", true)]
    public void A_decimal_stays_only_where_the_host_accepts_it(string stored, string before, bool stays)
    {
        var written = Exported(stored, before, new ManifestField { Key = "price", Kind = "decimal" });

        Assert.Equal(stays ? JsonNode.Parse(before)!.ToJsonString() : stored, written!.ToJsonString());
    }

    [Theory]
    [InlineData("\"1\"", "\"1.00000000000000000000000000001\"")]
    [InlineData("\"1\"", "1.00000000000000000000000000001")]
    [InlineData("\"0\"", "1e-40")]
    public void A_decimal_in_a_list_stays_only_where_the_host_accepts_it(string stored, string before)
    {
        var storedList = new JsonArray(JsonNode.Parse(stored)).ToJsonString();
        var beforeList = new JsonArray(JsonNode.Parse(before)).ToJsonString();

        var written = Exported(storedList, beforeList, new ManifestField { Key = "prices", Kind = "list", Item = new ManifestItem { Kind = "decimal" } });

        Assert.Equal(storedList, written!.ToJsonString());
    }

    [Theory]
    [InlineData("\"1\"", "\"1.00000000000000000000000000001\"")]
    [InlineData("\"1\"", "1.00000000000000000000000000001")]
    [InlineData("\"0\"", "1e-40")]
    public void A_decimal_in_a_component_in_Markdown_stays_only_where_the_host_accepts_it(string stored, string before)
    {
        var storedDoc = new JsonObject
        {
            ["type"] = "doc",
            ["attrs"] = new JsonObject { ["schemaVersion"] = 1 },
            ["content"] = new JsonArray(new JsonObject
            {
                ["type"] = "component",
                ["attrs"] = new JsonObject
                {
                    ["key"] = "c1",
                    ["componentType"] = "card",
                    ["fields"] = new JsonObject { ["price"] = JsonNode.Parse(stored) },
                },
            }),
        }.ToJsonString();
        var beforeValue = before.StartsWith('"') ? before.Trim('"') : before;
        var markdown = new JsonObject { ["$markdown"] = $":::card{{#c1 price={beforeValue}}}\n:::\n" };

        var written = Exported(storedDoc, markdown.ToJsonString(), RichTextField("price"));

        Assert.True(written is JsonObject { } document && (string?)document["type"] == "doc", written?.ToJsonString());
        var price = written!["content"]![0]!["attrs"]!["fields"]!["price"]!.ToJsonString();
        Assert.Equal(JsonNode.Parse(stored)!.ToJsonString(), price);
        Assert.DoesNotContain(beforeValue, written.ToJsonString(), StringComparison.Ordinal);
    }

    private static readonly string Mark = Stega.Encode("00000000-0000-0000-0000-000000000001:en:body");

    private static string Marked(string text) => text + Mark;

    private static ManifestField RichTextField(string? key = null) =>
        new() { Key = key ?? "body", Kind = "richText", Components = ["card"] };

    private static JsonObject TextNode(string text, params JsonObject[] marks)
    {
        var node = new JsonObject { ["type"] = "text", ["text"] = text };
        if (marks.Length > 0)
        {
            node["marks"] = new JsonArray([.. marks]);
        }
        return node;
    }

    private static JsonObject Paragraph(params JsonObject[] content) => new()
    {
        ["type"] = "doc",
        ["attrs"] = new JsonObject { ["schemaVersion"] = 1 },
        ["content"] = new JsonArray(new JsonObject { ["type"] = "paragraph", ["content"] = new JsonArray([.. content]) }),
    };

    private static JsonObject LinkMark(string href, string title) => new()
    {
        ["type"] = "link",
        ["attrs"] = new JsonObject { ["kind"] = "external", ["href"] = href, ["title"] = title },
    };

    public static IEnumerable<object[]> PreviewMarkCases()
    {
        yield return [new JsonObject { ["$markdown"] = $"Hello {Marked("world")}" }.ToJsonString(), Paragraph(TextNode("Hello world")).ToJsonString()];
        yield return [new JsonObject { ["$html"] = $"<p>Hello {Marked("world")}</p>" }.ToJsonString(), Paragraph(TextNode("Hello world")).ToJsonString()];
        yield return
        [
            Paragraph(TextNode($"Hello {Marked("world")}")).ToJsonString(),
            Paragraph(TextNode("Hello world")).ToJsonString(),
        ];
        yield return
        [
            new JsonObject { ["$markdown"] = $"Hello **{Marked("bold")}**" }.ToJsonString(),
            Paragraph(
                TextNode("Hello "),
                TextNode("bold", new JsonObject { ["type"] = "bold" })).ToJsonString(),
        ];
        yield return
        [
            new JsonObject { ["$markdown"] = $"Hello **bold**{Mark}" }.ToJsonString(),
            Paragraph(
                TextNode("Hello "),
                TextNode("bold", new JsonObject { ["type"] = "bold" })).ToJsonString(),
        ];
        yield return
        [
            new JsonObject { ["$markdown"] = $"[text](https://example.org \"title{Mark}\")" }.ToJsonString(),
            Paragraph(TextNode("text", LinkMark("https://example.org", "title"))).ToJsonString(),
        ];
        yield return
        [
            new JsonObject { ["$markdown"] = $":::card{{#c1 note=\"Hello {Marked("note")}\"}}\nHello {Marked("body")}\n:::\n" }.ToJsonString(),
            new JsonObject
            {
                ["type"] = "doc",
                ["attrs"] = new JsonObject { ["schemaVersion"] = 1 },
                ["content"] = new JsonArray(new JsonObject
                {
                    ["type"] = "component",
                    ["attrs"] = new JsonObject
                    {
                        ["key"] = "c1",
                        ["componentType"] = "card",
                        ["fields"] = new JsonObject
                        {
                            ["note"] = "Hello note",
                            ["body"] = Paragraph(TextNode("Hello body")),
                        },
                    },
                }),
            }.ToJsonString(),
        ];
    }

    [Theory]
    [MemberData(nameof(PreviewMarkCases))]
    public void A_preview_mark_is_removed_before_rich_text_compares(string before, string stored)
    {
        var written = Exported(stored, before, RichTextField());

        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(before), written), $"{before} became {written?.ToJsonString()}");
    }

    [Fact]
    public void A_preview_mark_in_Markdown_from_a_file_is_removed_before_rich_text_compares()
    {
        var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"aronia-plan-values-{Guid.NewGuid():N}")).FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(folder, "texts"));
            var text = $"Hello {Marked("world")}\n";
            var path = Path.Combine(folder, "texts", "body.md");
            File.WriteAllText(path, text);
            var before = new JsonObject { ["$markdown"] = "@texts/body.md" };
            var mapper = Mapper(folder);

            var written = mapper.MapField(
                Paragraph(TextNode("Hello world")), before, beforePresent: true, RichTextField(), "/steps/0");

            Assert.True(JsonNode.DeepEquals(before, written));
            Assert.Empty(mapper.TextWrites);
            Assert.Equal(text, File.ReadAllText(path));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    public static IEnumerable<object[]> DifferentTextCases()
    {
        yield return [$"Hello there{Mark}"];
        yield return [$"Hello world{Stega.Delimiter}"];
    }

    [Theory]
    [MemberData(nameof(DifferentTextCases))]
    public void A_real_edit_or_an_invalid_mark_still_differs_from_the_host(string markdown)
    {
        var before = new JsonObject { ["$markdown"] = markdown };
        var stored = Paragraph(TextNode("Hello world"));

        var written = Exported(stored.ToJsonString(), before.ToJsonString(), RichTextField());

        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{ "$markdown": "Hello world" }"""), written), written?.ToJsonString());
    }

    /// <summary>
    /// "Hello " and "world" around a text of only a mark are one text on the host. With another edit in the paragraph, the
    /// text is written whole, not as the plan's first half.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Texts_joined_where_a_mark_stood_keep_all_their_text_beside_an_edit(bool inComponent)
    {
        JsonObject Underlined(string text) => TextNode(text, new JsonObject { ["type"] = "underline" });
        JsonObject Bold(string text) => TextNode(text, new JsonObject { ["type"] = "bold" });
        JsonObject In(JsonObject doc) => !inComponent ? doc : new JsonObject
        {
            ["type"] = "card",
            ["key"] = "a",
            ["fields"] = new JsonObject { ["body"] = doc },
        };
        var before = In(Paragraph(TextNode("Hello "), Bold(Mark), TextNode("world"), Underlined("old")));
        var stored = In(Paragraph(TextNode("Hello world"), Underlined("new")));

        var written = Exported(stored.ToJsonString(), before.ToJsonString(),
            inComponent ? new ManifestField { Key = "card", Kind = "component" } : RichTextField());

        Assert.True(JsonNode.DeepEquals(stored, written), written?.ToJsonString());
    }

    [Theory]
    [InlineData("""{ "type": 5, "text": "x" }""")]
    [InlineData("""{ "type": {}, "text": "x" }""")]
    [InlineData("""{ "type": "text", "text": "x", "marks": [{ "type": true, "attrs": {} }] }""")]
    public void A_node_type_that_is_not_text_is_replaced_by_the_hosts_value(string node)
    {
        var stored = Paragraph(TextNode("Hello"));

        var written = Exported(stored.ToJsonString(), Paragraph((JsonObject)JsonNode.Parse(node)!).ToJsonString(), RichTextField());

        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{ "$markdown": "Hello" }"""), written), written?.ToJsonString());
    }

    /// <summary>A joined text's link still names the plan's step by its key, not by the id it has on this host.</summary>
    [Theory]
    [InlineData("Hello world", "new")]
    [InlineData("Hello there", "old")]
    public void A_link_on_texts_joined_where_a_mark_stood_keeps_the_plans_key(string text, string last)
    {
        const string id = "11111111-1111-1111-1111-111111111111";
        JsonObject Link(JsonNode reference) => new()
        {
            ["type"] = "link",
            ["attrs"] = new JsonObject { ["kind"] = "internal", ["ref"] = reference },
        };
        JsonObject Key() => Link(new JsonObject { ["$key"] = "home" });
        JsonObject Underlined(string value) => TextNode(value, new JsonObject { ["type"] = "underline" });
        var before = Paragraph(TextNode("Hello ", Key()), TextNode(Mark, new JsonObject { ["type"] = "bold" }), TextNode("world", Key()), Underlined("old"));
        var stored = Paragraph(TextNode(text, Link(new JsonObject { ["id"] = id })), Underlined(last));

        var written = Mapper(homeId: id).MapField(JsonNode.Parse(stored.ToJsonString()), JsonNode.Parse(before.ToJsonString()), beforePresent: true, RichTextField(), "/steps/0");

        Assert.True(JsonNode.DeepEquals(Paragraph(TextNode(text, Key()), Underlined(last)), written), written?.ToJsonString());
    }
}
