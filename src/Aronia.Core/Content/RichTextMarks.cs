using System.Text.Json;
using System.Text.Json.Nodes;

#if ARONIA_CLI
namespace Aronia.Cli.Content;
#else
namespace Aronia.Content;
#endif

/// <summary>
/// Removes preview marks (docs/spec/07-frontend.md#stega) from rich text as a write stores it: a text node's text,
/// its string attributes, a link mark's address and title, and text nodes that held only marks. Marks that aren't well
/// formed, and any other character beside them, stay as written.
/// </summary>
internal static class RichTextMarks
{
    /// <summary>Removes the marks in a rich-text document in place, as validation does when the document is stored.</summary>
    public static void Remove(JsonObject doc)
    {
        if (doc["content"] is JsonArray content)
        {
            RemoveFromContent(content);
        }
    }

    /// <summary>A node's or mark's type; null when it isn't a string, which validation refuses.</summary>
    public static string? TypeOf(JsonObject node) =>
        node["type"] is JsonValue type && type.GetValueKind() == JsonValueKind.String ? type.GetValue<string>() : null;

    private static void RemoveFromContent(JsonArray content)
    {
        DropMarkOnlyText(content);
        foreach (var item in content)
        {
            if (item is not JsonObject node)
            {
                continue;
            }
            var type = TypeOf(node);
            if (type == "component")
            {
                // A component's fields are normalised with its type's fields, not as part of this document.
                continue;
            }
            if (type == "text")
            {
                UnmarkText(node);
            }
            if (node["attrs"] is JsonObject attrs)
            {
                Unmark(attrs, "id");
                Unmark(attrs, "language");
            }
            if (node["marks"] is JsonArray marks)
            {
                foreach (var mark in marks)
                {
                    if (mark is not JsonObject markObj || TypeOf(markObj) != "link" || markObj["attrs"] is not JsonObject link)
                    {
                        continue;
                    }
                    if (Unmark(link, "title") && (string?)link["title"] == "")
                    {
                        link.Remove("title");
                    }
                    Unmark(link, "href");
                    UnmarkLinkPart(link, "anchor", '#');
                    UnmarkLinkPart(link, "query", '?');
                }
            }
            if (node["content"] is JsonArray nested)
            {
                RemoveFromContent(nested);
            }
        }
    }

    private static void UnmarkLinkPart(JsonObject attrs, string name, char prefix)
    {
        if (attrs[name] is not JsonValue value || value.GetValueKind() != JsonValueKind.String)
        {
            return;
        }
        var raw = value.GetValue<string>();
        var text = Stega.Unmark(raw).TrimStart(prefix);
        if (text.Length == 0)
        {
            attrs.Remove(name);
        }
        else if (text != raw)
        {
            attrs[name] = text;
        }
    }

    /// <summary>Drops the marks from a text node's text if it has any.</summary>
    public static void UnmarkText(JsonObject node)
    {
        if (node["text"] is JsonValue marked && marked.GetValueKind() == JsonValueKind.String && marked.GetValue<string>() is var raw &&
            raw.Contains(Stega.Delimiter, StringComparison.Ordinal))
        {
            node["text"] = Stega.Unmark(raw);
        }
    }

    /// <summary>
    /// Text nodes that held nothing but stega marks (07) brought along from the preview pane (<c>**Kari**</c> followed by
    /// a mark is a bold text and a text of only the mark) are dropped rather than refused as empty, and the neighbours
    /// they stood between are joined when they carry the same marks. A text node that was empty to begin with is left
    /// for validation to refuse. Free for content without U+2064.
    /// </summary>
    public static void DropMarkOnlyText(JsonArray items)
    {
        for (var i = 0; i < items.Count; i++)
        {
            if (items[i] is not JsonObject node || TypeOf(node) != "text" || node["text"] is not JsonValue value ||
                value.GetValueKind() != JsonValueKind.String || value.GetValue<string>() is not { Length: > 0 } raw ||
                !raw.Contains(Stega.Delimiter, StringComparison.Ordinal) || Stega.Unmark(raw).Length > 0)
            {
                continue;
            }
            items.RemoveAt(i);
            if (i > 0 && i < items.Count && items[i - 1] is JsonObject before && items[i] is JsonObject after && Joinable(before, after))
            {
                // A new node: the CLI knows which plan node each of these came from, and the joined text is neither's.
                var joined = (JsonObject)before.DeepClone();
                joined["text"] = (string?)before["text"] + (string?)after["text"];
                items[i - 1] = joined;
                items.RemoveAt(i);
            }
            i--;
        }
    }

    /// <summary>Two text nodes with the same marks (none, or equal lists), which read as one.</summary>
    private static bool Joinable(JsonObject a, JsonObject b)
    {
        if (TypeOf(a) != "text" || TypeOf(b) != "text" || a["text"] is not JsonValue ta || b["text"] is not JsonValue tb ||
            ta.GetValueKind() != JsonValueKind.String || tb.GetValueKind() != JsonValueKind.String)
        {
            return false;
        }
        var ma = a["marks"] is JsonArray { Count: > 0 } x ? x : null;
        var mb = b["marks"] is JsonArray { Count: > 0 } y ? y : null;
        return (ma is null && mb is null) || (ma is not null && mb is not null && JsonNode.DeepEquals(ma, mb));
    }

    /// <summary>Drops the stega marks (07) a string attribute brought along from the preview pane, as text's are; true when it had any.</summary>
    public static bool Unmark(JsonObject attrs, string name)
    {
        if (attrs[name] is not JsonValue value || value.GetValueKind() != JsonValueKind.String || value.GetValue<string>() is not { } raw ||
            !raw.Contains(Stega.Delimiter, StringComparison.Ordinal))
        {
            return false;
        }
        attrs[name] = Stega.Unmark(raw);
        return true;
    }
}
