using System.Text.Json;
using System.Text.Json.Nodes;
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

    /// <summary>What the export writes for a plan's value when the host has <paramref name="stored"/>.</summary>
    private static JsonNode? Exported(string stored, string before, ManifestField field)
    {
        var references = new PlanImages.References(
            new Dictionary<string, IReadOnlyList<JsonObject>>(), new Dictionary<JsonObject, IReadOnlyList<string>>(),
            new Dictionary<JsonObject, string?>(), new Dictionary<string, IReadOnlyList<string>>());
        var mapper = new PlanValueMapper(new PlanValueMapper.Context(
            Schema, "/plan", "plan.yaml", new PlanLinks(_ => Guid.Empty, _ => null), references, new HashSet<JsonNode>(),
            key => key, new Dictionary<string, string>(), Connection: null!, new HashSet<string>()));
        return mapper.MapField(JsonNode.Parse(stored), JsonNode.Parse(before), beforePresent: true, field, "/steps/0");
    }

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
    [InlineData("\"0.50\"", true)]
    [InlineData("0.5", true)]
    [InlineData("5e-1", true)]
    [InlineData("\".5\"", false)]
    [InlineData("\"5e-1\"", false)]
    [InlineData("\"+0.5\"", false)]
    [InlineData("\"00.5\"", false)]
    [InlineData("\" 0.5\"", false)]
    public void A_decimal_stays_only_where_the_host_accepts_it(string before, bool stays)
    {
        var written = Exported("\"0.5\"", before, new ManifestField { Key = "price", Kind = "decimal" });

        Assert.Equal(stays ? JsonNode.Parse(before)!.ToJsonString() : "\"0.5\"", written!.ToJsonString());
    }
}
