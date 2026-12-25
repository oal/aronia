using Aronia.Schema;
using Microsoft.CodeAnalysis;

namespace Aronia.Generators.Tests;

/// <summary>Starting content (<c>[StartingContent]</c>, issue 242): what reaches the manifest and what ARN0042 refuses.</summary>
public sealed class StartingContentTests
{
    private const string Model = """
        using System;
        using System.Collections.Generic;
        using Aronia;

        namespace Sample.Model;

        public sealed partial class SampleModel : IContentModel;

        [Site("main", "en")]
        public sealed partial class MainSite : ISite;

        public interface ISection : IComponent;

        [Component("hero")]
        public sealed partial record Hero : ISection
        {
            [Title] public required string Headline { get; init; }
            public string? Text { get; init; }
        }

        [Component("quote")]
        public sealed partial record Quote : ISection
        {
            [Title] public required string Text { get; init; }
        }

        [Entry("author")]
        public sealed partial record Author : IEntry
        {
            [Title] public required string Name { get; init; }
        }

        public sealed record Seo
        {
            [MaxLength(5)] public string? Title { get; init; }
            public Ref<Author>? Related { get; init; }
        }

        [Page("article")]
        public sealed partial record Article : IPage<Article>
        {
            [Title, MaxLength(5)] public required string Heading { get; init; }
            public string? Summary { get; init; }
            public int Count { get; init; }
            public bool Featured { get; init; }
            [AllowComponents<Quote>] public RichText Body { get; init; } = RichText.Empty;
            [RichText(Allow = RichTextFeatures.Paragraph)] public RichText Plain { get; init; } = RichText.Empty;
            public RichText<ISection> Content { get; init; } = RichText<ISection>.Empty;
            [MaxItems(5)] public Components<ISection> Sections { get; init; } = [];
            public Seo Seo { get; init; } = new();
            public IReadOnlyList<LinkItem> Links { get; init; } = [];
            public Ref<Author>? Author { get; init; }
            public Link? CallToAction { get; init; }
            [Retired] public string? Old { get; init; }
            [Computed] public int Words => 0;
        }

        public sealed record LinkItem
        {
            [MaxLength(3)] public string? Label { get; init; }
        }
        """;

    private static string WithStarting(string json)
    {
        var attribute = $"[StartingContent(\"\"\"\n{json}\n\"\"\")]";
        return Model.Replace("""[Page("article")]""", """[Page("article")]""" + "\n" + attribute, StringComparison.Ordinal);
    }

    private static GeneratorHarness.Run Run(string json) => GeneratorHarness.RunGenerator(new ModelGenerator(), WithStarting(json));

    private static List<string> Errors(GeneratorHarness.Run run) =>
        [.. run.GeneratorDiagnostics.Where(d => d.Id == "ARN0042").Select(d => d.GetMessage(System.Globalization.CultureInfo.InvariantCulture))];

    private static ContentSchema Manifest(GeneratorHarness.Run run)
    {
        var source = run.Source("aronia.schema.g.cs");
        return ContentSchema.Parse(source[source.IndexOf('{', source.IndexOf("\"\"\"", StringComparison.Ordinal))..(source.LastIndexOf('}', source.LastIndexOf("\"\"\"", StringComparison.Ordinal)) + 1)]);
    }

    [Fact]
    public void Writes_the_declared_starting_content_into_the_manifest()
    {
        const string json = """
            {
              "summary": "A start",
              "body": {
                "type": "doc",
                "attrs": { "schemaVersion": 1 },
                "content": [
                  { "type": "heading", "attrs": { "level": 2 }, "content": [{ "type": "text", "text": "Overview" }] },
                  { "type": "component", "attrs": { "key": "inline", "componentType": "quote", "fields": { "text": "Said" } } }
                ]
              },
              "sections": [ { "key": "fixed", "type": "hero", "fields": { "headline": "Welcome" } } ],
              "seo": { "title": "Short" },
              "links": [ { "key": "item", "fields": { "label": "Go" } } ]
            }
            """;
        const string expected = """
            {
              "summary": "A start",
              "body": {
                "type": "doc",
                "attrs": { "schemaVersion": 1 },
                "content": [
                  { "type": "heading", "attrs": { "level": 2 }, "content": [{ "type": "text", "text": "Overview" }] },
                  { "type": "component", "attrs": { "componentType": "quote", "fields": { "text": "Said" } } }
                ]
              },
              "sections": [ { "type": "hero", "fields": { "headline": "Welcome" } } ],
              "seo": { "title": "Short" },
              "links": [ { "fields": { "label": "Go" } } ]
            }
            """;
        var run = Run(json);
        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);

        var manifest = Manifest(run);
        // Component keys are not kept: every entry gets fresh ones at creation.
        Assert.Equal(System.Text.Json.Nodes.JsonNode.Parse(expected)!.ToJsonString(), manifest.FindType("article")!.Manifest.StartingContent!.ToJsonString());
        Assert.Null(manifest.FindType("author")!.Manifest.StartingContent);
        // A model with no starting content keeps its manifest byte for byte (existing snapshots) and reads none.
        Assert.Null(ContentSchema.Parse(TestManifests.WithoutStartingContent).FindType("article")!.Manifest.StartingContent);
        // An older host ignores the member it doesn't know; a newer host on an older manifest has null (asserted above).
    }

    [Theory]
    // JSON shape and keys
    [InlineData("{ not json", "the JSON")]
    [InlineData("""["summary"]""", "must be a JSON object of field values")]
    [InlineData("""{ "nope": "x" }""", "/nope: 'Article' has no field 'nope'")]
    [InlineData("""{ "words": 3 }""", "/words: 'words' is a computed value, not a field")]
    [InlineData("""{ "old": "x" }""", "/old: 'old' is [Retired] and can't have starting content")]
    // Wrong kinds and constraints
    [InlineData("""{ "heading": 3 }""", "/heading: must be a string, for the text field 'Heading'")]
    [InlineData("""{ "heading": "123456" }""", "/heading: is 6 characters; the maximum is 5")]
    [InlineData("""{ "count": "3" }""", "/count: must be a number, for the number field 'Count'")]
    [InlineData("""{ "featured": "yes" }""", "/featured: must be true or false, for the boolean field 'Featured'")]
    [InlineData("""{ "summary": ["a"] }""", "/summary: must be a string, for the text field 'Summary'")]
    // References are out of scope
    [InlineData("""{ "author": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90" }""", "/author: 'Author' is a ref field: references aren't supported in starting content")]
    [InlineData("""{ "callToAction": { "kind": "external", "href": "https://example.com" } }""", "/callToAction: 'CallToAction' is a link field: references aren't supported in starting content")]
    [InlineData("""{ "seo": { "related": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90" } }""", "/seo/related: 'Related' is a ref field: references aren't supported in starting content")]
    [InlineData("""{ "seo": { "title": "123456" } }""", "/seo/title: is 6 characters; the maximum is 5")]
    // Components
    [InlineData("""{ "sections": [ { "type": "article", "fields": {} } ] }""", "/sections/0/type: 'article' isn't allowed here; the field allows: hero, quote")]
    [InlineData("""{ "sections": [ { "type": "hero", "fields": { "text": 4 } } ] }""", "/sections/0/fields/text: must be a string, for the text field 'Text'")]
    [InlineData("""{ "sections": [ { "type": "hero", "ref": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90" } ] }""", "/sections/0: a shared component is a reference")]
    [InlineData("""{ "sections": [ { "type": "hero", "fields": { "headline": "Hi" } }, { "type": "hero", "fields": { "headline": "Hi" } }, { "type": "hero", "fields": { "headline": "Hi" } }, { "type": "hero", "fields": { "headline": "Hi" } }, { "type": "hero", "fields": { "headline": "Hi" } }, { "type": "hero", "fields": { "headline": "Hi" } } ] }""", "/sections: has 6 items; the maximum is 5")]
    [InlineData("""{ "links": [ { "fields": { "label": "Long" } } ] }""", "/links/0/fields/label: is 4 characters; the maximum is 3")]
    // Rich text
    [InlineData("""{ "plain": { "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [ { "type": "heading", "attrs": { "level": 2 }, "content": [{ "type": "text", "text": "Hi" }] } ] } }""", "/plain/content/0: can't contain 'heading' nodes; the field allows paragraph")]
    [InlineData("""{ "plain": { "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [ { "type": "paragraph", "content": [{ "type": "text", "text": "Hi", "marks": [{ "type": "bold" }] }] } ] } }""", "/plain/content/0/content/0/marks/0: can't contain 'bold' marks; the field allows no marks")]
    [InlineData("""{ "body": { "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [ { "type": "component", "attrs": { "componentType": "article", "fields": {} } } ] } }""", "/body/content/0/attrs/componentType: 'article' isn't allowed here")]
    [InlineData("""{ "body": { "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [ { "type": "component", "attrs": { "componentType": "quote", "ref": "x" } } ] } }""", "/body/content/0/attrs: a shared component is a reference")]
    [InlineData("""{ "body": { "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [ { "type": "paragraph", "content": [{ "type": "text", "text": "Hi", "marks": [{ "type": "link", "attrs": { "kind": "internal", "ref": { "id": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90" } } }] }] } ] } }""", "/body/content/0/content/0/marks/0: an internal link is a reference")]
    [InlineData("""{ "body": { "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [ { "type": "unknown" } ] } }""", "/body/content/0: contains the node type 'unknown'")]
    public void Refuses_invalid_starting_content(string json, string expected)
    {
        var run = Run(json);
        var error = Assert.Single(Errors(run));
        Assert.Contains(expected, error, StringComparison.Ordinal);
        // The model is not written when its starting content is invalid.
        Assert.DoesNotContain("aronia.schema.g.cs", run.HintNames);
    }

    [Fact]
    public void Refuses_starting_content_on_an_embedded_component_type()
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), """"
            using Aronia;
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            [Component("badge")]
            [StartingContent("""{ "text": "New" }""")]
            public sealed partial record Badge : IComponent
            {
                public string? Text { get; init; }
            }
            """");
        var error = Assert.Single(Errors(run));
        Assert.Contains("a component type that isn't standalone can't have starting content", error, StringComparison.Ordinal);
    }

    [Fact]
    public void Lets_a_standalone_component_type_declare_starting_content()
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), """"
            using Aronia;
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            [Component("badge", Standalone = true)]
            [StartingContent("""{ "text": "New" }""")]
            public sealed partial record Badge : IComponent
            {
                public string? Text { get; init; }
            }
            """");
        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        Assert.Equal("{\"text\":\"New\"}", Manifest(run).FindType("badge")!.Manifest.StartingContent!.ToJsonString());
    }
}

internal static class TestManifests
{
    public const string WithoutStartingContent = """
        {
          "formatVersion": 1,
          "hash": "sha256:test",
          "sites": [ { "id": "main", "locales": ["en"], "defaultLocale": "en", "urlStrategy": "singleLocale" } ],
          "types": [
            {
              "key": "article", "name": "Article", "kind": "page", "localized": false, "titleField": "heading",
              "route": { "tokens": ["parent", "slug"], "tree": true },
              "fields": [
                { "key": "slug", "kind": "slug", "format": null, "required": true, "nullable": false, "localized": false, "default": null, "constraints": {}, "builtIn": true }
              ]
            }
          ]
        }
        """;
}
