using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Json;
using Aronia.Schema;

namespace Aronia.Core.Tests;

/// <summary>Starting content in the manifest (<c>types[].startingContent</c>, issue 242) and the startup check of it.</summary>
public sealed class StartingContentTests
{
    private const string WithStarting = "sha256:with-starting";

    private const string BaseManifest = """
        {
          "formatVersion": 1,
          "hash": "sha256:start",
          "sites": [ { "id": "main", "locales": ["en"], "defaultLocale": "en", "urlStrategy": "singleLocale" } ],
          "types": [
            {
              "key": "article", "name": "Article", "kind": "entry", "localized": false, "titleField": "heading",
              "fields": [
                { "key": "heading", "kind": "text", "format": null, "required": true, "nullable": false, "localized": false, "default": null, "constraints": { "maxLength": 20 }, "builtIn": false },
                { "key": "summary", "kind": "text", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false },
                { "key": "short", "kind": "text", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": { "maxLength": 5 }, "builtIn": false },
                { "key": "longer", "kind": "text", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": { "minLength": 2 }, "builtIn": false },
                { "key": "score", "kind": "number", "format": "int32", "required": false, "nullable": false, "localized": false, "default": 0, "constraints": { "min": 0, "max": 10 }, "builtIn": false },
                { "key": "amount", "kind": "decimal", "format": null, "required": false, "nullable": false, "localized": false, "default": "0", "constraints": { "min": 0, "max": 10 }, "builtIn": false },
                { "key": "rank", "kind": "enum", "format": null, "required": false, "nullable": false, "localized": false, "default": "low", "constraints": {}, "builtIn": false, "enum": "Level" },
                { "key": "code", "kind": "text", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": { "unique": true }, "builtIn": false },
                { "key": "place", "kind": "geo", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false },
                { "key": "patterned", "kind": "text", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": { "pattern": "^[a-z]+$" }, "builtIn": false },
                { "key": "email", "kind": "text", "format": "email", "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false },
                { "key": "tagline", "kind": "text", "format": null, "required": false, "nullable": false, "localized": false, "default": "Welcome", "constraints": {}, "builtIn": false },
                { "key": "keywords", "kind": "list", "format": null, "required": false, "nullable": false, "localized": false, "default": [], "constraints": { "maxItems": 2 }, "builtIn": false, "item": { "kind": "text", "format": null } },
                { "key": "body", "kind": "richText", "format": null, "required": false, "nullable": false, "localized": false, "default": { "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [] }, "constraints": {}, "builtIn": false, "components": ["hero"], "allow": { "nodes": ["paragraph"], "marks": [] } },
                { "key": "sections", "kind": "components", "format": null, "required": false, "nullable": false, "localized": false, "default": [], "constraints": {}, "builtIn": false, "components": ["hero"] },
                { "key": "allowedHero", "kind": "components", "format": null, "required": false, "nullable": false, "localized": false, "default": [], "constraints": {}, "builtIn": false, "components": ["hero"] },
                { "key": "links", "kind": "objects", "format": null, "required": false, "nullable": false, "localized": false, "default": [], "constraints": {}, "builtIn": false, "object": "LinkItem" },
                { "key": "author", "kind": "ref", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false, "targets": ["author"] }
              ]
            },
            { "key": "author", "name": "Author", "kind": "entry", "localized": false, "titleField": "name", "fields": [
                { "key": "name", "kind": "text", "format": null, "required": true, "nullable": false, "localized": false, "default": null, "constraints": {}, "builtIn": false } ] },
            { "key": "hero", "name": "Hero", "kind": "component", "localized": false, "titleField": "headline", "fields": [
                { "key": "headline", "kind": "text", "format": null, "required": true, "nullable": false, "localized": false, "default": null, "constraints": {}, "builtIn": false } ] },
            { "key": "panel", "name": "Panel", "kind": "entry", "localized": false, "titleField": "key", "singleton": true, "singletonKey": "key", "fields": [
                { "key": "key", "kind": "text", "format": null, "required": true, "nullable": false, "localized": false, "default": null, "constraints": {}, "builtIn": false },
                { "key": "heading", "kind": "text", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false } ] }
          ],
          "objects": [
            { "name": "LinkItem", "fields": [
                { "key": "label", "kind": "text", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false } ] }
          ],
          "enums": [ { "name": "Level", "values": ["low", "high"] } ]
        }
        """;

    private static ContentSchema Parse(string startingContent, string type = "article", string? nodes = null, string? marks = null)
    {
        var manifest = JsonNode.Parse(BaseManifest)!.AsObject();
        var declared = manifest["types"]!.AsArray().Single(t => (string?)t!["key"] == type)!.AsObject();
        declared["startingContent"] = JsonNode.Parse(startingContent);
        if (nodes is not null)
        {
            var body = declared["fields"]!.AsArray().Single(f => (string?)f!["key"] == "body")!;
            body["allow"] = new JsonObject { ["nodes"] = JsonNode.Parse(nodes), ["marks"] = JsonNode.Parse(marks ?? "[]") };
        }
        return ContentSchema.Parse(manifest.ToJsonString());
    }

    private static ContentSchema Checked(string startingContent, string type = "article", string? nodes = null, string? marks = null, int? maxNodes = null)
    {
        var schema = Parse(startingContent, type, nodes, marks);
        StartingContentCheck.Check(schema, maxNodes is { } limit ? new RichTextOptions { MaxNodes = limit } : null);
        return schema;
    }

    private static string RepositoryRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Aronia.slnx")))
            {
                return dir.FullName;
            }
        }
        throw new InvalidOperationException("Can't find the repository root (Aronia.slnx).");
    }

    [Fact]
    public void Reads_starting_content_from_the_manifest_and_keeps_it_out_of_defaults()
    {
        var schema = TestSchemas.With(WithStarting,
            ("\"titleField\": \"heading\",",
             "\"titleField\": \"heading\",\n\"startingContent\": { \"summary\": \"Start\", \"body\": { \"type\": \"doc\", \"attrs\": { \"schemaVersion\": 1 }, \"content\": [] } },"));
        var type = schema.FindType("article")!;
        Assert.NotNull(type.Manifest.StartingContent);
        Assert.Equal("Start", (string?)type.Manifest.StartingContent!["summary"]);
        // Defaults are what an empty value is everywhere (old versions, replacePart, new locales): starting content isn't one.
        var defaults = type.CreateDefaults();
        Assert.Null(defaults["summary"]);
        Assert.Empty(defaults["body"]!["content"]!.AsArray());
        // An older manifest without the member reads as none.
        Assert.Null(TestSchemas.Schema.FindType("article")!.Manifest.StartingContent);
    }

    [Fact]
    public void Starting_content_changes_the_manifest_hash_and_produces_no_schema_plan_step()
    {
        var schema = TestSchemas.With(WithStarting,
            ("\"titleField\": \"heading\",",
             "\"titleField\": \"heading\",\n\"startingContent\": { \"summary\": \"Start\" },"));
        var plan = SchemaPlanner.Plan(TestSchemas.Schema, schema);
        Assert.Equal(TestSchemas.Schema.Hash, plan.FromHash);
        Assert.Equal(WithStarting, plan.ToHash);
        Assert.Empty(plan.Steps);
        Assert.True(plan.CanApply);
        Assert.True(plan.ConsumerSafe);
    }

    [Fact]
    public void Serializes_and_reads_back_through_the_manifest_document()
    {
        var schema = Parse("""{ "summary": "Start", "body": { "$markdown": "## Heading" } }""", nodes: """["paragraph", "heading"]""");
        var json = System.Text.Json.JsonSerializer.Serialize(schema.Manifest, AroniaJson.Context.ManifestDocument);
        var document = System.Text.Json.JsonSerializer.Deserialize(json, AroniaJson.Context.ManifestDocument)!;
        var type = document.Types.Single(t => t.Key == "article");
        Assert.Equal("Start", (string?)type.StartingContent!["summary"]);
        Assert.Equal("## Heading", (string?)type.StartingContent!["body"]!["$markdown"]);
        // As option (b): the manifest keeps Markdown; the core converts it when it applies it.
        Assert.Equal("## Heading", (string?)schema.FindType("article")!.Manifest.StartingContent!["body"]!["$markdown"]);
    }

    [Fact]
    public void Parsing_a_manifest_does_not_run_the_starting_content_check()
    {
        // A stored/applied manifest may hold starting content this version refuses; only the host's own model is checked, once, at startup.
        var schema = Parse("""{ "short": "123456" }""");
        Assert.NotNull(schema.FindType("article")!.Manifest.StartingContent);
        var error = Assert.Throws<InvalidManifestException>(() => StartingContentCheck.Check(schema));
        Assert.Contains("the maximum is 5", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Refuses_starting_content_the_generator_refuses_with_the_same_rule()
    {
        var path = Path.Combine(RepositoryRoot(), "tests", "fixtures", "starting-content", "cases.json");
        var cases = JsonNode.Parse(File.ReadAllText(path))!["cases"]!.AsArray();
        foreach (var item in cases)
        {
            var fixture = item!.AsObject();
            var field = (string)fixture["field"]!;
            var key = char.ToLowerInvariant(field[0]) + field[1..];
            var starting = new JsonObject { [key] = fixture["json"]?.DeepClone() };
            var error = Assert.Throws<InvalidManifestException>(() => Checked(starting.ToJsonString()));
            Assert.True(error.Message.Contains((string)fixture["error"]!, StringComparison.Ordinal),
                $"{fixture["name"]}: expected '{fixture["error"]}' in '{error.Message}'");
        }
    }

    [Fact]
    public void Refuses_rich_text_markdown_whose_nodes_or_marks_the_field_does_not_allow()
    {
        var heading = Assert.Throws<InvalidManifestException>(() => Checked("""{ "body": { "$markdown": "## Heading" } }"""));
        Assert.Contains("can't contain 'heading' nodes", heading.Message, StringComparison.Ordinal);

        var bold = Assert.Throws<InvalidManifestException>(() => Checked("""{ "body": { "$markdown": "**Bold**" } }"""));
        Assert.Contains("can't contain 'bold' marks", bold.Message, StringComparison.Ordinal);

        // The same document with heading allowed passes, and stays Markdown in the manifest.
        var allowed = Checked("""{ "body": { "$markdown": "## Heading\nText" } }""", nodes: """["paragraph", "heading"]""");
        Assert.Equal("## Heading\nText", (string?)allowed.FindType("article")!.Manifest.StartingContent!["body"]!["$markdown"]);

        // A Markdown internal link is a reference: refused when the manifest loads.
        var link = Assert.Throws<InvalidManifestException>(() =>
            Checked("""{ "body": { "$markdown": "[Guide](aronia:0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90)" } }""", nodes: """["paragraph"]""", marks: """["link"]"""));
        Assert.Contains("references aren't supported", link.Message, StringComparison.Ordinal);

        var tooLong = new string('a', 200_001);
        var longError = Assert.Throws<InvalidManifestException>(() => Checked($$"""{ "body": { "$markdown": "{{tooLong}}" } }""", nodes: """["paragraph", "heading"]"""));
        Assert.Contains("characters of Markdown", longError.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Uses_the_configured_rich_text_limit()
    {
        // The Markdown document's nodes (the document, heading, text, paragraph and text) fit a limit of 5, not 4.
        _ = Checked("""{ "body": { "$markdown": "## Heading\nText" } }""", nodes: """["paragraph", "heading"]""", maxNodes: 5);
        var error = Assert.Throws<InvalidManifestException>(() =>
            Checked("""{ "body": { "$markdown": "## Heading\nText" } }""", nodes: """["paragraph", "heading"]""", maxNodes: 4));
        Assert.Contains("rich text", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Refuses_unknown_retired_slug_singleton_key_and_reference_fields_on_startup()
    {
        Assert.Contains("has no field 'nope'", Assert.Throws<InvalidManifestException>(() => Checked("""{ "nope": "x" }""")).Message, StringComparison.Ordinal);
        Assert.Contains("references, assets and links aren't supported",
            Assert.Throws<InvalidManifestException>(() => Checked("""{ "author": null }""")).Message, StringComparison.Ordinal);
        Assert.Contains("singleton's Key",
            Assert.Throws<InvalidManifestException>(() => Checked("""{ "key": "fixed" }""", type: "panel")).Message, StringComparison.Ordinal);
        var slugSchema = TestSchemas.With("sha256:slug-start",
            ("\"titleField\": \"heading\",", "\"titleField\": \"heading\",\n\"startingContent\": { \"slug\": \"start\" },"));
        var slugError = Assert.Throws<InvalidManifestException>(() => StartingContentCheck.Check(slugSchema));
        Assert.Contains("page's address", slugError.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_decimal_range_bound_beyond_decimal_range_does_not_throw()
    {
        ContentSchema WithBounds(JsonObject constraints)
        {
            var manifest = JsonNode.Parse(BaseManifest)!.AsObject();
            var amount = manifest["types"]![0]!["fields"]!.AsArray().Single(f => (string?)f!["key"] == "amount")!;
            amount["constraints"] = constraints;
            return ContentSchema.Parse(manifest.ToJsonString());
        }
        var field = WithBounds(new JsonObject { ["min"] = -1e300, ["max"] = 1e300 }).FindType("article")!.FindField("amount")!;
        Assert.Empty(FieldValues.CheckField(field, new JsonObject { ["amount"] = "10" }, "/fields"));
        Assert.Empty(FieldValues.CheckField(field, new JsonObject { ["amount"] = "-10" }, "/fields"));
        // A bound past decimal's range still decides: every decimal is above -1e300 and below 1e300.
        var above = WithBounds(new JsonObject { ["min"] = 1e300 }).FindType("article")!.FindField("amount")!;
        Assert.Contains(FieldValues.CheckField(above, new JsonObject { ["amount"] = "10" }, "/fields"), i => i.Message.Contains("the minimum is 1E+300", StringComparison.Ordinal));
        var below = WithBounds(new JsonObject { ["max"] = -1e300 }).FindType("article")!.FindField("amount")!;
        Assert.Contains(FieldValues.CheckField(below, new JsonObject { ["amount"] = "10" }, "/fields"), i => i.Message.Contains("the maximum is -1E+300", StringComparison.Ordinal));
    }

    [Fact]
    public void Component_keys_are_stripped_from_component_lists_object_lists_and_rich_text()
    {
        var schema = Checked("""{ "summary": "Start" }""");
        var type = schema.FindType("article")!;

        var sections = JsonNode.Parse("""[ { "key": "fixed", "type": "hero", "fields": { "headline": "H" } } ]""")!;
        ComponentKeys.Strip(schema, type.FindField("sections")!, sections);
        Assert.Null(sections[0]!["key"]);
        Assert.Equal("H", (string?)sections[0]!["fields"]!["headline"]);

        var links = JsonNode.Parse("""[ { "key": "item", "fields": { "label": "L" } } ]""")!;
        ComponentKeys.Strip(schema, type.FindField("links")!, links);
        Assert.Null(links[0]!["key"]);
        Assert.Equal("L", (string?)links[0]!["fields"]!["label"]);

        var body = JsonNode.Parse("""{ "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [ { "type": "component", "attrs": { "key": "inline", "componentType": "hero", "fields": { "headline": "I" } } } ] }""")!;
        ComponentKeys.Strip(schema, type.FindField("body")!, body);
        Assert.Null(body["content"]![0]!["attrs"]!["key"]);
        Assert.Equal("I", (string?)body["content"]![0]!["attrs"]!["fields"]!["headline"]);
    }
}
