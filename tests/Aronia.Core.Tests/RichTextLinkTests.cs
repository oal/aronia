using System.Text.Json.Nodes;
using Aronia.Content;

namespace Aronia.Core.Tests;

/// <summary>The two walks over a rich text's internal links find the same ones.</summary>
public sealed class RichTextLinkTests
{
    private static JsonObject Link(string kind, string id) => new()
    {
        ["type"] = "link",
        ["attrs"] = kind == "internal" ? new JsonObject { ["kind"] = kind, ["ref"] = new JsonObject { ["$id"] = id } } : new JsonObject { ["kind"] = kind, ["href"] = id },
    };

    private static JsonObject Text(string text, params JsonObject[] marks) => new() { ["type"] = "text", ["text"] = text, ["marks"] = new JsonArray([.. marks]) };

    [Fact]
    public void Every_internal_link_is_found_at_any_depth_and_nothing_else()
    {
        var doc = new JsonObject
        {
            ["type"] = "doc",
            ["content"] = new JsonArray(
                new JsonObject { ["type"] = "paragraph", ["content"] = new JsonArray(Text("a", Link("internal", "1")), Text("b", Link("external", "https://example.com"))) },
                new JsonObject
                {
                    ["type"] = "bulletList",
                    ["content"] = new JsonArray(new JsonObject
                    {
                        ["type"] = "listItem",
                        ["content"] = new JsonArray(new JsonObject
                        {
                            ["type"] = "paragraph",
                            ["content"] = new JsonArray(Text("c", new JsonObject { ["type"] = "bold" }, Link("internal", "2")), Text("d", Link("internal", "3"))),
                        }),
                    }),
                },
                new JsonObject { ["type"] = "component", ["attrs"] = new JsonObject { ["componentType"] = "quote" } },
                new JsonObject { ["type"] = "paragraph" }),
        };

        var withPointers = ValueWalker.RichTextLinks(doc, "").ToList();
        var refs = ValueWalker.RichTextLinkRefs(doc);

        Assert.Equal(["1", "2", "3"], withPointers.Select(l => (string?)l.Ref["$id"]));
        Assert.Equal(
            [
                "/content/0/content/0/marks/0/attrs/ref",
                "/content/1/content/0/content/0/content/0/marks/1/attrs/ref",
                "/content/1/content/0/content/0/content/1/marks/0/attrs/ref",
            ],
            withPointers.Select(l => l.Pointer));
        Assert.Equal(withPointers.Select(l => l.Ref).ToHashSet(ReferenceEqualityComparer.Instance), refs.ToHashSet(ReferenceEqualityComparer.Instance));
        Assert.Equal(3, refs.Count);
        Assert.Empty(ValueWalker.RichTextLinkRefs(new JsonObject { ["type"] = "doc" }));
    }

    [Fact]
    public void Links_and_components_are_found_in_a_parsed_document_however_its_text_is_escaped()
    {
        // The words "internal" and "component" decide which blocks are looked into: in other places, or written with escapes, they change nothing.
        var doc = JsonNode.Parse("""
            { "type": "doc", "content": [
              { "type": "paragraph", "content": [ { "type": "text", "text": "internal" }, { "type": "text", "text": "\"internal\" component" } ] },
              { "type": "paragraph", "content": [ { "type": "text", "text": "a", "marks": [ { "type": "link", "attrs": { "kind": "\u0069nternal", "ref": { "$id": "1" } } } ] } ] },
              { "type": "\u0063omponent", "attrs": { "key": "c1", "fields": { "kind": "internal", "ref": { "$id": "not a link" } } } },
              { "content": [ { "type": "component", "attrs": { "key": "nested" } } ], "type": "blockquote" },
              { "attrs": { "key": "c2" }, "type": "component" },
              { "type": "component" },
              "internal", null,
              { "marks": [ { "attrs": { "ref": { "$id": "2" }, "kind": "internal" }, "type": "link" }, { "type": "link", "attrs": { "kind": "internal", "ref": null } } ], "type": "component" }
            ] }
            """)!.AsObject();
        var parts = RichTextParts.Of(doc)!;

        Assert.Equal(["1", "2"], parts.Links.Select(l => (string?)l.Ref["$id"]).Order());
        Assert.Equal(ValueWalker.RichTextLinks(doc, "").Select(l => l.Ref).ToHashSet(ReferenceEqualityComparer.Instance), parts.Links.Select(l => l.Ref).ToHashSet(ReferenceEqualityComparer.Instance));
        Assert.Equal(["c1", "c2"], parts.Components.Select(c => (string?)c["key"]));
        Assert.Equal(ValueWalker.RichTextComponents(doc, "").Select(c => c.Attrs), parts.Components, ReferenceEqualityComparer.Instance);
    }

    [Fact]
    public void Empty_anchor_and_query_parts_never_add_a_separator_to_a_link_url()
    {
        var target = new ReferencedEntry(Guid.Empty, "article", "T", "/en/guide", true, null);
        Assert.Equal("/en/guide", ReferenceExpander.LinkUrl(target, null, null));
        Assert.Equal("/en/guide", ReferenceExpander.LinkUrl(target, "", ""));
        Assert.Equal("/en/guide?tab=all#install", ReferenceExpander.LinkUrl(target, "tab=all", "install"));
        Assert.Null(ReferenceExpander.LinkUrl(target with { Url = null }, "tab=all", "install"));
    }
}
