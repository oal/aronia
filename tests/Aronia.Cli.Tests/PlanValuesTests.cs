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
                    new ManifestField { Key = "link", Kind = "link" },
                    new ManifestField { Key = "links", Kind = "list", Item = new ManifestItem { Kind = "link" } },
                    new ManifestField { Key = "ref", Kind = "ref" },
                    new ManifestField { Key = "refs", Kind = "refs" },
                    new ManifestField { Key = "component", Kind = "component" },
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

    private const string EntryId = "11111111-1111-1111-1111-111111111111";
    private const string AssetId = "22222222-2222-2222-2222-222222222222";

    private static PlanValueMapper Mapper(string folder = "/plan", string? homeId = null, IReadOnlySet<JsonNode>? referenceNodes = null,
        Func<string, string?>? typeOf = null)
    {
        var references = new PlanImages.References(
            new Dictionary<string, IReadOnlyList<JsonObject>>(), new Dictionary<JsonObject, IReadOnlyList<string>>(),
            new Dictionary<JsonObject, string?>(), new Dictionary<string, IReadOnlyList<string>>());
        return new PlanValueMapper(new PlanValueMapper.Context(
            Schema, folder, "plan.yaml", new PlanLinks(_ => Guid.Empty, _ => null), references, referenceNodes ?? new HashSet<JsonNode>(),
            key => key switch
            {
                "home" when homeId is not null => homeId,
                "asset:dot" => AssetId,
                _ => key,
            },
            homeId is null ? new Dictionary<string, string> { [AssetId] = "asset:dot" } : new Dictionary<string, string> { [homeId] = "home", [AssetId] = "asset:dot" },
            Connection: null!, new HashSet<string>(), TypeOf: typeOf));
    }

    private static ManifestField Field(string key) => PlanRules.Current(Schema.Types[0].Fields, key)!;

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

    [Theory]
    // A link field takes url for both kinds and locale for an internal link; the host drops them.
    [InlineData("""{ "kind": "external", "href": "https://example.com/a" }""", """{ "kind": "external", "href": "https://example.com/a", "url": "https://example.com/a" }""", true)]
    [InlineData("""{ "kind": "external", "href": "https://example.com/a" }""", """{ "kind": "external", "href": "https://example.com/a", "locale": "nb" }""", false)]
    [InlineData("""{ "kind": "external", "href": "https://example.com/a" }""", """{ "kind": "external", "href": "https://example.com/a", "locale": null }""", false)]
    [InlineData("""{ "kind": "external", "href": "https://example.com/a" }""", """{ "kind": "external" }""", false)]
    [InlineData("""{ "kind": "internal", "ref": "11111111-1111-1111-1111-111111111111", "anchor": "intro", "query": "tab=2" }""",
        """{ "kind": "internal", "ref": "11111111-1111-1111-1111-111111111111", "anchor": "#intro", "query": "?tab=2", "url": "https://example.com/a#intro", "locale": "nb" }""", true)]
    [InlineData("""{ "kind": "internal", "ref": "11111111-1111-1111-1111-111111111111" }""",
        """{ "kind": "internal", "ref": "11111111-1111-1111-1111-111111111111", "title": "Refused" }""", false)]
    [InlineData("""{ "kind": "external", "href": "mailto:kari@example.com" }""",
        """{ "kind": "external", "href": "mailto:kari@example.com", "url": "mailto:kari@example.com" }""", true)]
    [InlineData("""{ "kind": "external", "href": "#top" }""", """{ "kind": "external", "href": "#top" }""", true)]
    [InlineData("""{ "kind": "external", "href": "https://example.com/a" }""",
        """{ "kind": "external", "href": "javascript:alert(1)" }""", false)]
    [InlineData("""{ "kind": "internal", "ref": "11111111-1111-1111-1111-111111111111" }""",
        """{ "kind": "internal", "ref": "11111111-1111-1111-1111-111111111111", "anchor": null, "query": null }""", true)]
    [InlineData("""{ "kind": "external", "href": "https://example.com/a" }""", """{ "kind": "external", "href": "https://example.com/a", "anchor": null }""", false)]
    [InlineData("""{ "kind": "external", "href": "https://example.com/a" }""", """{ "kind": "external", "href": "https://example.com/a", "anchor": "" }""", false)]
    [InlineData("""{ "kind": "external", "href": "https://example.com/a" }""", """{ "kind": "external", "href": "https://example.com/a", "anchor": "#" }""", false)]
    [InlineData("""{ "kind": "external", "href": "https://example.com/a" }""", """{ "kind": "external", "href": "https://example.com/a", "query": "" }""", false)]
    [InlineData("""{ "kind": "external", "href": "https://example.com/a" }""", """{ "kind": "external", "href": "https://example.com/a", "query": "?" }""", false)]
    [InlineData("""{ "kind": "internal", "ref": "11111111-1111-1111-1111-111111111111" }""",
        """{ "kind": "internal", "ref": "11111111-1111-1111-1111-111111111111", "anchor": "#", "query": "" }""", true)]
    public void A_link_field_plan_value_stays_only_where_apply_takes_it(string stored, string before, bool stays)
    {
        var written = Exported(stored, before, Field("link"));

        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(stays ? before : stored), written), written?.ToJsonString());
    }

    [Theory]
    [InlineData("""[{ "kind": "external", "href": "https://example.com/a" }]""",
        """[{ "kind": "external", "href": "https://example.com/a", "url": "https://example.com/a" }]""",
        """[{ "kind": "external", "href": "https://example.com/a", "url": "https://example.com/a" }]""")]
    [InlineData("""[{ "kind": "external", "href": "https://example.com/a" }]""",
        """[{ "kind": "external", "href": "https://example.com/a", "locale": "nb" }]""",
        """[{ "kind": "external", "href": "https://example.com/a" }]""")]
    [InlineData("""[{ "kind": "internal", "ref": "11111111-1111-1111-1111-111111111111" }]""",
        """[{ "kind": "internal", "ref": { "$key": "home" }, "title": "Refused" }]""",
        """[{ "kind": "internal", "ref": { "$key": "home" } }]""")]
    [InlineData("""[{ "kind": "internal", "ref": "11111111-1111-1111-1111-111111111111" }]""",
        """[{ "kind": "internal", "ref": { "$key": "home" }, "url": "https://example.com/a", "locale": "nb" }]""",
        """[{ "kind": "internal", "ref": { "$key": "home" }, "url": "https://example.com/a", "locale": "nb" }]""")]
    public void A_list_of_links_stays_only_where_apply_takes_it(string stored, string before, string expected)
    {
        var written = Mapper(homeId: EntryId).MapField(JsonNode.Parse(stored), JsonNode.Parse(before), beforePresent: true, Field("links"), "/steps/0");

        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), written), written?.ToJsonString());
    }

    private static string? AuthorType(string id) => id == EntryId ? "author" : null;

    [Fact]
    public void Reference_rules_refuse_any_name_beside_a_key_and_export_keeps_unknown_ones()
    {
        var kept = new JsonObject { ["$key"] = "home", ["note"] = "x" };
        Assert.True(ReferenceRules.Refuses(kept));
        Assert.Null(ReferenceRules.Key(kept));
        Assert.True(ReferenceRules.KeptBesideKey("note"));
        Assert.False(ReferenceRules.KeptBesideKey("type"));
        Assert.False(ReferenceRules.KeptBesideKey("$foo"));
        Assert.True(ReferenceRules.Refuses(new JsonObject { ["$key"] = "home", ["type"] = "author" }));
        Assert.True(ReferenceRules.Refuses(new JsonObject { ["$key"] = "home", ["$foo"] = 1 }));
        Assert.True(ReferenceRules.Refuses(new JsonObject { ["id"] = EntryId, ["$foo"] = 1 }));
        Assert.False(ReferenceRules.Refuses(new JsonObject { ["id"] = EntryId, ["note"] = "x" }));
        Assert.True(ReferenceRules.Refuses(new JsonObject { ["id"] = EntryId, ["type"] = "wrong" }, "author"));
        Assert.False(ReferenceRules.Refuses(new JsonObject { ["id"] = EntryId, ["type"] = "author" }, "author"));
    }

    [Theory]
    [InlineData("""{ "$key": "home" }""", """{ "$key": "home" }""")]
    [InlineData("""{ "$key": "home", "note": "x" }""", """{ "$key": "home", "note": "x" }""")]
    [InlineData("""{ "$key": "home", "type": "author" }""", """{ "$key": "home" }""")]
    [InlineData("""{ "$key": "home", "type": "wrong" }""", """{ "$key": "home" }""")]
    [InlineData("""{ "$key": "home", "id": null }""", """{ "$key": "home" }""")]
    [InlineData("""{ "$key": "home", "$foo": 1 }""", """{ "$key": "home" }""")]
    [InlineData("""{ "id": "11111111-1111-1111-1111-111111111111" }""", """{ "id": "11111111-1111-1111-1111-111111111111" }""")]
    [InlineData("""{ "id": "11111111-1111-1111-1111-111111111111", "type": "author" }""", """{ "id": "11111111-1111-1111-1111-111111111111", "type": "author" }""")]
    [InlineData("""{ "id": "11111111-1111-1111-1111-111111111111", "type": "wrong" }""", """{ "$key": "home" }""")]
    [InlineData("""{ "id": "11111111111111111111111111111111", "type": "wrong" }""", """{ "$key": "home" }""")]
    [InlineData("""{ "id": "11111111-1111-1111-1111-111111111111", "$foo": 1 }""", """{ "$key": "home" }""")]
    [InlineData("""{ "id": "11111111-1111-1111-1111-111111111111", "note": "x" }""", """{ "id": "11111111-1111-1111-1111-111111111111", "note": "x" }""")]
    public void A_reference_plan_value_stays_only_where_apply_takes_it(string before, string expected)
    {
        var stored = JsonValue.Create(EntryId)!;
        var written = Mapper(homeId: EntryId, referenceNodes: new HashSet<JsonNode> { stored }, typeOf: AuthorType)
            .MapField(stored, JsonNode.Parse(before), beforePresent: true, Field("ref"), "/steps/0");

        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), written), written?.ToJsonString());
    }

    [Theory]
    [InlineData("""[{ "$key": "home", "type": "wrong" }]""", """[{ "$key": "home" }]""")]
    [InlineData("""[{ "$key": "home", "note": "x" }]""", """[{ "$key": "home", "note": "x" }]""")]
    [InlineData("""[{ "$key": "home", "id": null }]""", """[{ "$key": "home" }]""")]
    [InlineData("""[{ "id": "11111111-1111-1111-1111-111111111111", "type": "wrong" }]""", """[{ "$key": "home" }]""")]
    [InlineData("""[{ "id": "11111111111111111111111111111111", "type": "wrong" }]""", """[{ "$key": "home" }]""")]
    [InlineData("""[{ "id": "11111111-1111-1111-1111-111111111111", "type": "author" }]""", """[{ "id": "11111111-1111-1111-1111-111111111111", "type": "author" }]""")]
    public void A_reference_in_a_list_plan_value_stays_only_where_apply_takes_it(string before, string expected)
    {
        var stored = JsonValue.Create(EntryId)!;
        var mapper = Mapper(homeId: EntryId, referenceNodes: new HashSet<JsonNode> { stored }, typeOf: AuthorType);
        var written = mapper.MapField(new JsonArray(stored), JsonNode.Parse(before), beforePresent: true, Field("refs"), "/steps/0");

        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), written), written?.ToJsonString());
    }

    [Theory]
    [InlineData("""{ "kind": "internal", "ref": { "id": "11111111-1111-1111-1111-111111111111", "type": "author" } }""",
        """{ "kind": "internal", "ref": { "id": "11111111-1111-1111-1111-111111111111", "type": "author" } }""")]
    [InlineData("""{ "kind": "internal", "ref": { "id": "11111111-1111-1111-1111-111111111111", "type": "wrong" } }""",
        """{ "kind": "internal", "ref": { "$key": "home" } }""")]
    [InlineData("""{ "kind": "internal", "ref": { "id": "11111111111111111111111111111111", "type": "wrong" } }""",
        """{ "kind": "internal", "ref": { "$key": "home" } }""")]
    [InlineData("""{ "kind": "internal", "ref": { "$key": "home", "note": "x" } }""",
        """{ "kind": "internal", "ref": { "$key": "home", "note": "x" } }""")]
    [InlineData("""{ "kind": "internal", "ref": { "$key": "home", "type": "wrong" } }""",
        """{ "kind": "internal", "ref": { "$key": "home" } }""")]
    [InlineData("""{ "kind": "internal", "ref": { "$key": "home", "id": null } }""",
        """{ "kind": "internal", "ref": { "$key": "home" } }""")]
    public void A_links_reference_plan_value_stays_only_where_apply_takes_it(string before, string expected)
    {
        var stored = new JsonObject { ["kind"] = "internal", ["ref"] = EntryId };
        var written = Mapper(homeId: EntryId, typeOf: AuthorType)
            .MapField(stored, JsonNode.Parse(before), beforePresent: true, Field("link"), "/steps/0");

        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), written), written?.ToJsonString());
    }

    [Theory]
    [InlineData("""{ "kind": "internal", "ref": { "id": "11111111-1111-1111-1111-111111111111", "type": "author" } }""", true)]
    [InlineData("""{ "kind": "internal", "ref": { "id": "11111111-1111-1111-1111-111111111111", "type": "wrong" } }""", false)]
    [InlineData("""{ "kind": "internal", "ref": { "id": "11111111111111111111111111111111", "type": "wrong" } }""", false)]
    [InlineData("""{ "kind": "internal", "ref": { "$key": "home", "note": "x" } }""", true)]
    [InlineData("""{ "kind": "internal", "ref": { "$key": "home", "type": "wrong" } }""", false)]
    [InlineData("""{ "kind": "internal", "ref": { "$key": "home", "id": null } }""", false)]
    public void A_rich_text_link_reference_stays_only_where_apply_takes_it(string planAttrs, bool stays)
    {
        var storedAttrs = new JsonObject { ["kind"] = "internal", ["ref"] = EntryId };
        var expectedAttrs = stays
            ? JsonNode.Parse(planAttrs)!.AsObject()
            : new JsonObject { ["kind"] = "internal", ["ref"] = new JsonObject { ["$key"] = "home" } };
        var written = Mapper(homeId: EntryId, typeOf: AuthorType)
            .MapField(LinkDocument(storedAttrs), LinkDocument(JsonNode.Parse(planAttrs)!.AsObject()), beforePresent: true, RichTextField(), "/steps/0");

        Assert.True(JsonNode.DeepEquals(LinkDocument(expectedAttrs), written), written?.ToJsonString());
    }

    [Theory]
    [InlineData("""{ "$key": "home", "note": "x" }""", """{ "$key": "home", "note": "x" }""")]
    [InlineData("""{ "$key": "home", "type": "wrong" }""", """{ "$key": "home" }""")]
    [InlineData("""{ "id": "11111111-1111-1111-1111-111111111111", "type": "wrong" }""", """{ "$key": "home" }""")]
    [InlineData("""{ "id": "11111111111111111111111111111111", "type": "wrong" }""", """{ "$key": "home" }""")]
    [InlineData("""{ "id": "11111111-1111-1111-1111-111111111111", "$foo": 1 }""", """{ "$key": "home" }""")]
    [InlineData("""{ "id": "11111111-1111-1111-1111-111111111111", "type": "author" }""",
        """{ "id": "11111111-1111-1111-1111-111111111111", "type": "author" }""")]
    public void A_reference_in_a_component_plan_value_stays_only_where_apply_takes_it(string planRef, string expectedRef)
    {
        var storedRef = JsonValue.Create(EntryId)!;
        var stored = new JsonObject { ["type"] = "card", ["key"] = "a", ["fields"] = new JsonObject { ["ref"] = storedRef } };
        var plan = new JsonObject { ["type"] = "card", ["key"] = "a", ["fields"] = new JsonObject { ["ref"] = JsonNode.Parse(planRef) } };
        var written = Mapper(homeId: EntryId, referenceNodes: new HashSet<JsonNode> { storedRef }, typeOf: AuthorType)
            .MapField(stored, plan, beforePresent: true, Field("component"), "/steps/0");
        var expected = new JsonObject { ["type"] = "card", ["key"] = "a", ["fields"] = new JsonObject { ["ref"] = JsonNode.Parse(expectedRef) } };

        Assert.True(JsonNode.DeepEquals(expected, written), written?.ToJsonString());
    }

    // Rich text takes no null in a link, though comparing ignores one elsewhere.
    [Theory]
    [InlineData("""{ "kind": "external", "href": "https://example.com/a" }""", """{ "title": null }""", false)]
    [InlineData("""{ "kind": "external", "href": "https://example.com/a" }""", """{ "newTab": null }""", false)]
    [InlineData("""{ "kind": "external", "href": "https://example.com/a" }""", """{ "locale": null }""", false)]
    [InlineData("""{ "kind": "external", "href": "https://example.com/a", "title": "A" }""", """{ "title": null }""", false)]
    [InlineData("""{ "kind": "external", "href": "https://example.com/a", "newTab": true }""", """{ "newTab": null }""", false)]
    [InlineData("""{ "kind": "external", "href": "https://example.com/a" }""", """{ "title": false }""", false)]
    [InlineData("""{ "kind": "external", "href": "https://example.com/a" }""", """{ "newTab": false }""", true)]
    [InlineData("""{ "kind": "internal", "ref": "11111111-1111-1111-1111-111111111111" }""", """{ "title": null }""", false)]
    [InlineData("""{ "kind": "internal", "ref": "11111111-1111-1111-1111-111111111111" }""", """{ "anchor": null }""", false)]
    [InlineData("""{ "kind": "internal", "ref": "11111111-1111-1111-1111-111111111111" }""", """{ "url": null }""", true)]
    [InlineData("""{ "kind": "external", "href": "https://example.com/a" }""", """{ "anchor": "" }""", false)]
    [InlineData("""{ "kind": "external", "href": "https://example.com/a" }""", """{ "anchor": "#" }""", false)]
    [InlineData("""{ "kind": "external", "href": "https://example.com/a" }""", """{ "query": "" }""", false)]
    [InlineData("""{ "kind": "external", "href": "https://example.com/a" }""", """{ "query": "?" }""", false)]
    [InlineData("""{ "kind": "internal", "ref": "11111111-1111-1111-1111-111111111111" }""", """{ "anchor": "#", "query": "" }""", true)]
    public void A_rich_text_link_with_a_null_or_wrong_value_stays_only_where_apply_takes_it(string stored, string change, bool stays)
    {
        var storedAttrs = JsonNode.Parse(stored)!.AsObject();
        var planAttrs = storedAttrs.DeepClone().AsObject();
        foreach (var (name, value) in JsonNode.Parse(change)!.AsObject())
        {
            planAttrs[name] = value?.DeepClone();
        }
        // Mark-only text beside the link makes the comparison copy the text it joins.
        var plan = LinkDocument(planAttrs);
        var joined = LinkDocument(planAttrs);
        joined["content"]![0]!["content"]!.AsArray().Add(new JsonObject { ["type"] = "text", ["text"] = Mark });

        foreach (var before in new[] { plan, joined })
        {
            var written = Mapper(homeId: "33333333-3333-3333-3333-333333333333").MapField(LinkDocument(storedAttrs), before, beforePresent: true, RichTextField(), "/steps/0");
            Assert.True(JsonNode.DeepEquals(stays ? before : LinkDocument(storedAttrs), written), written?.ToJsonString());
        }
    }

    private static JsonObject LinkText(JsonObject attrs) => new()
    {
        ["type"] = "text",
        ["text"] = "Hello",
        ["marks"] = new JsonArray(
            new JsonObject { ["type"] = "underline" },
            new JsonObject { ["type"] = "link", ["attrs"] = attrs.DeepClone() }),
    };

    private static JsonObject LinkDocument(JsonObject attrs) => Paragraph(LinkText(attrs));

    private static JsonObject ComponentLinkDocument(JsonObject attrs, JsonObject? bodyAttrs = null)
    {
        var fields = new JsonObject { ["link"] = attrs.DeepClone() };
        if (bodyAttrs is not null)
        {
            fields["body"] = LinkDocument(bodyAttrs);
        }
        return new JsonObject
        {
            ["type"] = "doc",
            ["attrs"] = new JsonObject { ["schemaVersion"] = 1 },
            ["content"] = new JsonArray(new JsonObject
            {
                ["type"] = "component",
                ["attrs"] = new JsonObject { ["key"] = "c1", ["componentType"] = "card", ["fields"] = fields },
            }),
        };
    }

    // Rich-text links allow url for an internal link only. A mark the host reads is kept as the plan wrote it.
    public static IEnumerable<object[]> RichTextLinkCases()
    {
        yield return [new JsonObject { ["kind"] = "external", ["href"] = "https://example.com/a" },
            new JsonObject { ["kind"] = "external", ["href"] = "https://example.com/a", ["url"] = "https://example.com/a" },
            new JsonObject { ["kind"] = "external", ["href"] = "https://example.com/a" }];
        yield return [new JsonObject { ["kind"] = "external", ["href"] = "https://example.com/a" },
            new JsonObject { ["kind"] = "external", ["href"] = "https://example.com/a", ["locale"] = "nb" },
            new JsonObject { ["kind"] = "external", ["href"] = "https://example.com/a" }];
        yield return [new JsonObject { ["kind"] = "external", ["href"] = "mailto:kari@example.com" },
            new JsonObject { ["kind"] = "external", ["href"] = "mailto:kari@example.com" },
            new JsonObject { ["kind"] = "external", ["href"] = "mailto:kari@example.com" }];
        yield return [new JsonObject { ["kind"] = "external", ["href"] = "#top" },
            new JsonObject { ["kind"] = "external", ["href"] = "#top" },
            new JsonObject { ["kind"] = "external", ["href"] = "#top" }];
        yield return [new JsonObject { ["kind"] = "internal", ["ref"] = EntryId, ["anchor"] = "intro", ["query"] = "tab=2" },
            new JsonObject { ["kind"] = "internal", ["ref"] = new JsonObject { ["$key"] = "home" }, ["anchor"] = "#intro", ["query"] = "?tab=2", ["url"] = "https://example.com/a#intro" },
            new JsonObject { ["kind"] = "internal", ["ref"] = new JsonObject { ["$key"] = "home" }, ["anchor"] = "#intro", ["query"] = "?tab=2", ["url"] = "https://example.com/a#intro" }];
        yield return [new JsonObject { ["kind"] = "internal", ["ref"] = AssetId },
            new JsonObject { ["kind"] = "internal", ["ref"] = new JsonObject { ["$key"] = "asset:dot" }, ["url"] = "https://example.com/dot.png" },
            new JsonObject { ["kind"] = "internal", ["ref"] = new JsonObject { ["$key"] = "asset:dot" }, ["url"] = "https://example.com/dot.png" }];
        yield return [new JsonObject { ["kind"] = "internal", ["ref"] = EntryId },
            new JsonObject { ["kind"] = "internal", ["ref"] = new JsonObject { ["$key"] = "home" }, ["locale"] = "nb" },
            new JsonObject { ["kind"] = "internal", ["ref"] = new JsonObject { ["$key"] = "home" } }];
        yield return [new JsonObject { ["kind"] = "external", ["href"] = "https://example.com/a" },
            new JsonObject { ["kind"] = "external", ["href"] = "javascript:alert(1)" },
            new JsonObject { ["kind"] = "external", ["href"] = "https://example.com/a" }];
    }

    [Theory]
    [MemberData(nameof(RichTextLinkCases))]
    public void A_rich_text_link_stays_only_where_apply_takes_it(JsonObject storedAttrs, JsonObject planAttrs, JsonObject expectedAttrs)
    {
        var mapper = Mapper(homeId: EntryId);
        var written = mapper.MapField(LinkDocument(storedAttrs), LinkDocument(planAttrs), beforePresent: true, RichTextField(), "/steps/0");

        Assert.True(JsonNode.DeepEquals(LinkDocument(expectedAttrs), written), written?.ToJsonString());
    }

    [Theory]
    [MemberData(nameof(RichTextLinkCases))]
    public void A_link_field_in_a_component_in_rich_text_follows_the_link_field_rule(JsonObject storedAttrs, JsonObject planAttrs, JsonObject expectedAttrs)
    {
        // A link field takes url for an external link too, and locale for an internal link, which the rich-text mark rule refuses.
        var expected = (planAttrs["kind"]?.GetValue<string>() == "external" && planAttrs.ContainsKey("url") && !planAttrs.ContainsKey("locale"))
            || (planAttrs["kind"]?.GetValue<string>() == "internal" && planAttrs.ContainsKey("locale") && !planAttrs.ContainsKey("title"))
            ? planAttrs
            : expectedAttrs;
        var mapper = Mapper(homeId: EntryId);
        var written = mapper.MapField(ComponentLinkDocument(storedAttrs), ComponentLinkDocument(planAttrs), beforePresent: true, RichTextField(), "/steps/0");

        Assert.True(JsonNode.DeepEquals(ComponentLinkDocument(expected), written), written?.ToJsonString());
    }

    [Theory]
    [MemberData(nameof(RichTextLinkCases))]
    public void A_rich_text_inside_a_component_in_rich_text_follows_the_rich_text_link_rule(JsonObject storedAttrs, JsonObject planAttrs, JsonObject expectedAttrs)
    {
        var mapper = Mapper(homeId: EntryId);
        var written = mapper.MapField(ComponentLinkDocument(new JsonObject { ["kind"] = "external", ["href"] = "https://example.com/card" }, storedAttrs),
            ComponentLinkDocument(new JsonObject { ["kind"] = "external", ["href"] = "https://example.com/card" }, planAttrs), beforePresent: true, RichTextField(), "/steps/0");

        Assert.True(JsonNode.DeepEquals(ComponentLinkDocument(new JsonObject { ["kind"] = "external", ["href"] = "https://example.com/card" }, expectedAttrs),
            written), written?.ToJsonString());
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
