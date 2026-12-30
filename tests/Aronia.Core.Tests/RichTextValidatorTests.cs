using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Problems;

namespace Aronia.Core.Tests;

public sealed class RichTextValidatorTests
{
    private const string Valid = """
        { "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [
          { "type": "heading", "attrs": { "level": 2, "id": "intro" }, "content": [ { "type": "text", "text": "Intro" } ] },
          { "type": "paragraph", "content": [
            { "type": "text", "text": "Read " },
            { "type": "text", "text": "the guide", "marks": [ { "type": "bold" }, { "type": "link", "attrs": { "kind": "external", "href": "https://example.com/guide" } } ] },
            { "type": "hardBreak" }
          ] },
          { "type": "bulletList", "content": [ { "type": "listItem", "content": [ { "type": "paragraph" } ] } ] },
          { "type": "orderedList", "attrs": { "start": 3 }, "content": [ { "type": "listItem", "content": [ { "type": "paragraph", "content": [ { "type": "text", "text": "x" } ] } ] } ] },
          { "type": "blockquote", "content": [ { "type": "paragraph" } ] },
          { "type": "codeBlock", "attrs": { "language": "csharp" }, "content": [ { "type": "text", "text": "var x = 1;" } ] },
          { "type": "horizontalRule" },
          { "type": "table", "content": [ { "type": "tableRow", "content": [
            { "type": "tableHeader", "attrs": { "colspan": 1 }, "content": [ { "type": "paragraph" } ] },
            { "type": "tableCell", "content": [ { "type": "paragraph" } ] } ] } ] }
        ] }
        """;

    [Fact]
    public void Accepts_the_standard_nodes_and_marks()
    {
        var result = RichTextValidator.Validate("body", JsonNode.Parse(Valid)!);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Valid), result));
    }

    [Fact]
    public void Accepts_the_empty_document() =>
        RichTextValidator.Validate("body", RichText.CreateEmptyDocument());

    [Theory]
    [InlineData("""{ "type": "paragraph" }""", "/fields/body/type")]
    [InlineData("""{ "type": 5, "attrs": { "schemaVersion": 1 }, "content": [] }""", "/fields/body/type")]
    [InlineData("""{ "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [ { "type": 5 } ] }""", "/fields/body/content/0")]
    [InlineData("""{ "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [ { "type": "paragraph", "content": [ { "type": {}, "text": "x" } ] } ] }""", "/fields/body/content/0/content/0")]
    [InlineData("""{ "type": "doc", "content": [] }""", "/fields/body/attrs")]
    [InlineData("""{ "type": "doc", "attrs": { "schemaVersion": 2 }, "content": [] }""", "/fields/body/attrs")]
    [InlineData("""{ "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [ { "type": "html", "text": "<script>" } ] }""", "/fields/body/content/0")]
    [InlineData("""{ "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [ { "type": "text", "text": "loose" } ] }""", "/fields/body/content/0")]
    [InlineData("""{ "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [ { "type": "heading", "content": [] } ] }""", "/fields/body/content/0/attrs")]
    [InlineData("""{ "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [ { "type": "heading", "attrs": { "level": 7 } } ] }""", "/fields/body/content/0/attrs/level")]
    [InlineData("""{ "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [ { "type": "paragraph", "attrs": { "style": "color:red" } } ] }""", "/fields/body/content/0/attrs/style")]
    [InlineData("""{ "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [ { "type": "paragraph", "content": [ { "type": "text", "text": "" } ] } ] }""", "/fields/body/content/0/content/0/text")]
    [InlineData("""{ "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [ { "type": "paragraph", "content": [ { "type": "text", "text": "x", "marks": [ { "type": "highlight" } ] } ] } ] }""", "/fields/body/content/0/content/0/marks/0")]
    [InlineData("""{ "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [ { "type": "paragraph", "content": [ { "type": "text", "text": "x", "marks": [ { "type": "link", "attrs": { "kind": "external", "href": "javascript:alert(1)" } } ] } ] } ] }""", "/fields/body/content/0/content/0/marks/0/attrs/href")]
    [InlineData("""{ "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [ { "type": "paragraph", "content": [ { "type": "text", "text": "x", "marks": [ { "type": "link", "attrs": { "kind": "internal", "ref": { "id": "x" } } } ] } ] } ] }""", "/fields/body/content/0/content/0/marks/0/attrs/ref")]
    [InlineData("""{ "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [ { "type": "bulletList", "content": [] } ] }""", "/fields/body/content/0/content")]
    [InlineData("""{ "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [ { "type": "bulletList", "content": [ { "type": "paragraph" } ] } ] }""", "/fields/body/content/0/content/0")]
    [InlineData("""{ "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [ { "type": "component", "attrs": { "key": "Q81m" } } ] }""", "/fields/body/content/0")]
    [InlineData("""{ "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [ { "type": "codeBlock", "content": [ { "type": "text", "text": "x", "marks": [ { "type": "bold" } ] } ] } ] }""", "/fields/body/content/0/content/0/marks")]
    [InlineData("""{ "$markdown": "## Intro" }""", "/fields/body")]
    public void Rejects_what_the_schema_does_not_allow(string json, string pointer)
    {
        var ex = Assert.Throws<ProblemException>(() => RichTextValidator.Validate("body", JsonNode.Parse(json)!));
        Assert.Equal("fieldInvalid", ex.Problem.Reason);
        Assert.Equal(pointer, ex.Problem.Errors[0].Pointer);
    }

    [Theory]
    [InlineData("https://example.com")]
    [InlineData("mailto:editor@example.com")]
    [InlineData("tel:+4712345678")]
    [InlineData("/en/news")]
    [InlineData("#section")]
    [InlineData("guide/intro")]
    public void Accepts_safe_link_targets(string href)
    {
        var doc = JsonNode.Parse($$"""{ "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [ { "type": "paragraph", "content": [ { "type": "text", "text": "x", "marks": [ { "type": "link", "attrs": { "kind": "external", "href": "{{href}}" } } ] } ] } ] }""")!;
        RichTextValidator.Validate("body", doc);
    }

    [Fact]
    public void Internal_links_normalize_an_anchor_and_a_query_and_drop_the_url()
    {
        var doc = JsonNode.Parse("""{ "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [ { "type": "paragraph", "content": [ { "type": "text", "text": "x", "marks": [ { "type": "link", "attrs": { "kind": "internal", "ref": { "id": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "type": "article", "sys": { "url": "/en/guide" } }, "anchor": "#top", "query": "?tab=all", "url": "/en/guide?tab=all#top" } } ] } ] } ] }""")!;
        var result = RichTextValidator.Validate("body", doc);
        var attrs = result["content"]![0]!["content"]![0]!["marks"]![0]!["attrs"]!;
        Assert.Equal("top", (string?)attrs["anchor"]);
        Assert.Equal("tab=all", (string?)attrs["query"]);
        Assert.False(attrs.AsObject().ContainsKey("url"));
        Assert.Equal("0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", (string?)attrs["ref"]!["id"]);
        Assert.Equal("article", (string?)attrs["ref"]!["type"]);
        Assert.False(attrs["ref"]!.AsObject().ContainsKey("sys"));
    }

    [Fact]
    public void Marks_from_the_preview_are_dropped_from_attributes_as_from_text()
    {
        var mark = Stega.Encode("0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90:en:title");
        JsonObject Link(JsonObject attrs) => new()
        {
            ["type"] = "text", ["text"] = "x" + mark, ["marks"] = new JsonArray(new JsonObject { ["type"] = "link", ["attrs"] = attrs }),
        };
        var doc = new JsonObject
        {
            ["type"] = "doc", ["attrs"] = new JsonObject { ["schemaVersion"] = 1 },
            ["content"] = new JsonArray(
                new JsonObject { ["type"] = "heading", ["attrs"] = new JsonObject { ["level"] = 2, ["id"] = "intro" + mark } },
                new JsonObject { ["type"] = "codeBlock", ["attrs"] = new JsonObject { ["language"] = "cs" + mark } },
                new JsonObject
                {
                    ["type"] = "paragraph",
                    ["content"] = new JsonArray(
                        Link(new JsonObject { ["kind"] = "external", ["href"] = "https://example.com/" + mark, ["title"] = "Title" + mark }),
                        Link(new JsonObject { ["kind"] = "external", ["href"] = "/a", ["title"] = mark }),
                        Link(new JsonObject
                        {
                            ["kind"] = "internal", ["ref"] = "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", ["anchor"] = "top" + mark, ["query"] = mark + "?a=b", ["title"] = "Guide" + mark,
                        })),
                }),
        };
        Assert.Equal("""
            [{"type":"heading","attrs":{"level":2,"id":"intro"}},{"type":"codeBlock","attrs":{"language":"cs"}},{"type":"paragraph","content":[{"type":"text","text":"x","marks":[{"type":"link","attrs":{"kind":"external","href":"https://example.com/","title":"Title"}}]},{"type":"text","text":"x","marks":[{"type":"link","attrs":{"kind":"external","href":"/a"}}]},{"type":"text","text":"x","marks":[{"type":"link","attrs":{"kind":"internal","ref":{"id":"0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90"},"anchor":"top","query":"a=b","title":"Guide"}}]}]}]
            """, RichTextValidator.Validate("body", doc)["content"]!.ToJsonString());
        // An address of nothing but a mark is no address.
        Assert.Throws<ProblemException>(() => RichTextValidator.Validate("body", new JsonObject
        {
            ["type"] = "doc", ["attrs"] = new JsonObject { ["schemaVersion"] = 1 },
            ["content"] = new JsonArray(new JsonObject { ["type"] = "paragraph", ["content"] = new JsonArray(Link(new JsonObject { ["kind"] = "external", ["href"] = mark })) }),
        }));
    }

    [Fact]
    public void A_refused_link_attribute_names_what_is_allowed()
    {
        var doc = JsonNode.Parse("""{ "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [ { "type": "paragraph", "content": [ { "type": "text", "text": "x", "marks": [ { "type": "link", "attrs": { "kind": "internal", "ref": { "id": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90" }, "target": "_blank" } } ] } ] } ] }""")!;
        var ex = Assert.Throws<ProblemException>(() => RichTextValidator.Validate("body", doc));
        Assert.Contains("has the property 'target', which the rich-text schema doesn't allow here (allowed: kind, ref, title, anchor, query, newTab)", (string?)ex.Problem.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void A_links_new_tab_is_kept_when_true_and_false_is_removed()
    {
        var doc = JsonNode.Parse("""
            { "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [ { "type": "paragraph", "content": [
              { "type": "text", "text": "a", "marks": [ { "type": "link", "attrs": { "kind": "external", "href": "https://example.com", "newTab": true } } ] },
              { "type": "text", "text": "b", "marks": [ { "type": "link", "attrs": { "kind": "external", "href": "https://example.com", "newTab": false } } ] },
              { "type": "text", "text": "c", "marks": [ { "type": "link", "attrs": { "kind": "internal", "ref": { "id": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90" }, "newTab": true } } ] },
              { "type": "text", "text": "d", "marks": [ { "type": "link", "attrs": { "kind": "internal", "ref": { "id": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90" }, "newTab": false } } ] }
            ] } ] }
            """)!;
        var result = RichTextValidator.Validate("body", doc);
        Assert.Equal("""
            {"type":"doc","attrs":{"schemaVersion":1},"content":[{"type":"paragraph","content":[{"type":"text","text":"a","marks":[{"type":"link","attrs":{"kind":"external","href":"https://example.com","newTab":true}}]},{"type":"text","text":"b","marks":[{"type":"link","attrs":{"kind":"external","href":"https://example.com"}}]},{"type":"text","text":"c","marks":[{"type":"link","attrs":{"kind":"internal","ref":{"id":"0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90"},"newTab":true}}]},{"type":"text","text":"d","marks":[{"type":"link","attrs":{"kind":"internal","ref":{"id":"0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90"}}}]}]}]}
            """, result.ToJsonString());
    }

    [Theory]
    [InlineData("https://example.com", "\"yes\"")]
    [InlineData("https://example.com", "1")]
    [InlineData("https://example.com", "null")]
    public void A_links_new_tab_must_be_a_boolean(string href, string newTab)
    {
        var doc = JsonNode.Parse($$"""{ "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [ { "type": "paragraph", "content": [ { "type": "text", "text": "x", "marks": [ { "type": "link", "attrs": { "kind": "external", "href": "{{href}}", "newTab": {{newTab}} } } ] } ] } ] }""")!;
        var ex = Assert.Throws<ProblemException>(() => RichTextValidator.Validate("body", doc));
        Assert.Equal("/fields/body/content/0/content/0/marks/0/attrs/newTab", ex.Problem.Errors![0].Pointer);
    }

    [Fact]
    public void The_first_NUL_character_is_refused_where_it_is()
    {
        var doc = JsonNode.Parse("""
            { "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [
              { "type": "paragraph", "content": [ { "type": "text", "text": "a" } ] },
              { "type": "paragraph", "content": [ { "type": "text", "text": "b\u0000" }, { "type": "text", "text": "\u0000", "marks": [ { "type": "bold" } ] } ] } ] }
            """)!;
        var ex = Assert.Throws<ProblemException>(() => RichTextValidator.Validate("body", doc));
        Assert.Contains("NUL", ex.Problem.Detail, StringComparison.Ordinal);
        Assert.Equal("/fields/body/content/1/content/0/text", Assert.Single(ex.Problem.Errors!).Pointer);
    }
}
