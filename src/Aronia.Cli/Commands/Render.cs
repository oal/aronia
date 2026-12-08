using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Aronia.Cli.Commands;

/// <summary>Readable text for API results, and the context economy of JSON output (long rich text as a preview).</summary>
internal static class Render
{
    /// <summary>Rich text whose JSON is longer than this is shortened in JSON output unless <c>--full</c>.</summary>
    public const int TruncateAbove = 2000;

    /// <summary>
    /// A copy with every long rich-text document (<c>{"type":"doc",…}</c>) replaced by
    /// <c>{ "$truncated": true, "length": …, "preview": "…" }</c> (docs/spec/08-agents.md#output-contract).
    /// </summary>
    public static JsonNode? Truncate(JsonNode? node) => node switch
    {
        JsonObject doc when IsRichText(doc) && doc.ToJsonString().Length is var length && length > TruncateAbove => new JsonObject
        {
            ["$truncated"] = true,
            ["length"] = length,
            ["preview"] = Preview(PlainText(doc), 280),
        },
        JsonObject obj => new JsonObject(obj.Select(p => KeyValuePair.Create(p.Key, Truncate(p.Value)))),
        JsonArray array => new JsonArray([.. array.Select(Truncate)]),
        _ => node?.DeepClone(),
    };

    /// <summary>
    /// A changeset's name: its title, or for an agent's changeset (which has none) its client's and owner's, as
    /// <c>Claude's changes for kari@example.com</c> (once, for a service acting for itself). The core's
    /// <c>ChangesetNames.English</c> is the same rule; the admin translates it.
    /// </summary>
    public static string ChangesetName(JsonNode? changeset)
    {
        if ((string?)changeset?["title"] is { Length: > 0 } title)
        {
            return title;
        }
        var owner = changeset?["owner"];
        var client = (string?)owner?["client"] ?? "An agent";
        var who = (string?)owner?["name"] ?? (string?)owner?["id"];
        return (string?)owner?["kind"] == "service" || who is null ? $"{client}'s changes" : $"{client}'s changes for {who}";
    }

    public static bool IsRichText(JsonObject node) => (string?)(node["type"] as JsonValue) == "doc" && node["content"] is JsonArray;

    /// <summary>The text of a rich-text document, blocks on their own lines.</summary>
    public static string PlainText(JsonNode? node)
    {
        var text = new StringBuilder();
        void Walk(JsonNode? n)
        {
            if (n is not JsonObject obj)
            {
                return;
            }
            if ((string?)(obj["type"] as JsonValue) == "text")
            {
                text.Append((string?)obj["text"]);
            }
            if (obj["content"] is JsonArray children)
            {
                foreach (var child in children)
                {
                    Walk(child);
                }
                if ((string?)(obj["type"] as JsonValue) is "paragraph" or "heading" or "listItem" or "blockquote")
                {
                    text.Append('\n');
                }
            }
        }
        Walk(node);
        return text.ToString().Trim();
    }

    private static string Preview(string text, int length) => text.Length <= length ? text : text[..length] + "…";

    /// <summary>A result as indented lines: scalars as <c>key: value</c>, lists of items as one line each, rich text as its text.</summary>
    public static string Text(JsonNode? node, string indent = "")
    {
        var text = new StringBuilder();
        Write(text, node, indent, 0);
        return text.ToString().TrimEnd('\n');
    }

    private static void Write(StringBuilder text, JsonNode? node, string indent, int depth)
    {
        switch (node)
        {
            case null:
                text.Append(indent).Append("(none)\n");
                break;
            case JsonObject doc when IsRichText(doc):
                foreach (var line in PlainText(doc).Split('\n'))
                {
                    text.Append(indent).Append(line).Append('\n');
                }
                break;
            case JsonObject obj:
                foreach (var (key, value) in obj)
                {
                    if (value is JsonObject child && !IsRichText(child) && depth < 4)
                    {
                        if (child.Count == 0)
                        {
                            continue;
                        }
                        text.Append(indent).Append(key).Append(":\n");
                        Write(text, child, indent + "  ", depth + 1);
                    }
                    else if (value is JsonArray array && array.Count > 0 && depth < 4)
                    {
                        text.Append(indent).Append(key).Append(":\n");
                        foreach (var item in array)
                        {
                            text.Append(indent).Append("  - ").Append(Summary(item)).Append('\n');
                        }
                    }
                    else if (value is JsonArray { Count: 0 })
                    {
                        continue;
                    }
                    else
                    {
                        text.Append(indent).Append(key).Append(": ").Append(Scalar(value)).Append('\n');
                    }
                }
                break;
            case JsonArray array:
                foreach (var item in array)
                {
                    text.Append(indent).Append("- ").Append(Summary(item)).Append('\n');
                }
                break;
            default:
                text.Append(indent).Append(Scalar(node)).Append('\n');
                break;
        }
    }

    /// <summary>One line for a list item: its id, type, title and status when it has them, else compact JSON.</summary>
    private static string Summary(JsonNode? item)
    {
        if (item is JsonObject obj)
        {
            var parts = new List<string>();
            foreach (var key in new[] { "id", "name", "key", "type", "kind", "title", "label", "status", "state", "url", "path", "action", "outcome", "entry", "message" })
            {
                var value = obj[key] ?? obj["sys"]?[key];
                if (value is JsonValue v && v.GetValueKind() is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
                {
                    parts.Add(v.ToString());
                }
            }
            if (parts.Count > 0)
            {
                return string.Join("  ", parts);
            }
        }
        if (item is JsonObject doc && IsRichText(doc))
        {
            return Preview(PlainText(doc).Replace('\n', ' '), 80);
        }
        var json = item?.ToJsonString() ?? "null";
        return json.Length > 160 ? json[..160] + "…" : json;
    }

    private static string Scalar(JsonNode? value) => value switch
    {
        null => "(none)",
        JsonValue v when v.GetValueKind() == JsonValueKind.String => v.GetValue<string>(),
        JsonObject o when IsRichText(o) => Preview(PlainText(o).Replace('\n', ' '), 120),
        _ => value.ToJsonString() is var json && json.Length > 200 ? json[..200] + "…" : value.ToJsonString(),
    };
}
