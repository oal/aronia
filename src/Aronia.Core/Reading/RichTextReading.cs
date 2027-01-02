using System.Text.Json.Nodes;
using Aronia.Content;

namespace Aronia.Reading;

/// <summary>Reads a rich text's words.</summary>
public static class RichTextReading
{
    /// <summary>
    /// The text without markup, for an excerpt or a page's description: blocks with a blank line between them, list items and
    /// table rows on lines of their own, cells with a tab between. Embedded components add nothing. It has no stega marks in a
    /// preview, so it can be cut to a length.
    /// </summary>
    /// <remarks><c>toPlainText</c> in <c>@aronia-cms/richtext</c> is the same rule; both run <c>tests/fixtures/richtext/valid</c>.</remarks>
    public static string ToPlainText(this RichText text)
    {
        ArgumentNullException.ThrowIfNull(text);
        // What the read resolved (link targets, shared components' fields) adds no text, and the marks are cleaned: no copy needed.
        return PlainTextOf(text.Rendered);
    }

    /// <summary><see cref="ToPlainText"/> of a stored document.</summary>
    internal static string PlainTextOf(JsonObject document) => Stega.Clean(Blocks(document, "\n\n"));

    private static string Blocks(JsonObject parent, string separator) => string.Join(separator, Children(parent).Select(Block).Where(t => t.Length > 0));

    private static string Block(JsonObject node) => (string?)node["type"] switch
    {
        "paragraph" or "heading" or "codeBlock" => string.Concat(Children(node).Select(n => (string?)n["type"] == "hardBreak" ? "\n" : (string?)n["text"])),
        "bulletList" or "orderedList" => string.Join('\n', Children(node).Select(item => Blocks(item, "\n"))),
        "blockquote" => Blocks(node, "\n\n"),
        "table" => string.Join('\n', Children(node).Select(row => string.Join('\t', Children(row).Select(cell => Blocks(cell, " "))))),
        _ => "",
    };

    private static IEnumerable<JsonObject> Children(JsonObject node) => (node["content"] as JsonArray)?.OfType<JsonObject>() ?? [];
}
