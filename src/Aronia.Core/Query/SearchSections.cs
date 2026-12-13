using System.Text;
using System.Text.Json.Nodes;

namespace Aronia.Query;

/// <summary>
/// Where in a document a search snippet comes from (docs/spec/06-api.md#search): the heading above the snippet's first
/// match, so a result can link to the part of the page that matched. The snippet is excerpted from the document's
/// searchable text (<c>SearchSql.SnippetText</c>: its <c>[Searchable]</c> fields in order, rich text as its text blocks
/// joined by a space); this builds the same text from the document, finds the snippet's fragment in it, and walks back
/// from the block that holds the match to the last top-level heading of its rich text field.
/// </summary>
public static class SearchSections
{
    /// <summary>What <c>ts_headline</c> puts between fragments (<c>SearchSql</c>'s <c>FragmentDelimiter</c>).</summary>
    public const string FragmentDelimiter = " … ";

    /// <summary>How much of the text before a match is looked for with it when its whole fragment isn't found.</summary>
    private const int Context = 40;

    /// <summary>
    /// The section of the snippet's first match, <c>{ field, index, heading, level }</c>: the rich text field's key, the
    /// heading's position among the field's top-level headings (0 first), its text and its level. Null when the snippet has
    /// no match, the match is in a field that isn't rich text or above the field's first heading, or the snippet can't be
    /// placed in the text.
    /// </summary>
    /// <param name="document">The stored document (<c>fields</c> and <c>sys</c>).</param>
    /// <param name="fields">The searchable fields of the document's type, in order.</param>
    /// <param name="snippet">The snippet as the Query API returns it (<see cref="SearchSnippets.ToJson"/>).</param>
    public static JsonObject? Find(JsonObject document, IReadOnlyList<SearchField> fields, JsonObject snippet)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(fields);
        ArgumentNullException.ThrowIfNull(snippet);
        if (snippet["matches"] is not JsonArray { Count: > 0 } matches || matches[0] is not JsonObject first || (string?)snippet["text"] is not { } text)
        {
            return null;
        }
        var (start, end) = ((int)first["start"]!, (int)first["end"]!);
        if (start < 0 || end > text.Length || end <= start)
        {
            return null;
        }
        var (source, blocks) = Source(document["fields"] as JsonObject, fields);
        if (blocks.Count == 0)
        {
            return null;
        }
        var fragmentStart = start < FragmentDelimiter.Length ? 0 : text.LastIndexOf(FragmentDelimiter, start - 1, StringComparison.Ordinal) is var d and >= 0 ? d + FragmentDelimiter.Length : 0;
        var fragmentEnd = text.IndexOf(FragmentDelimiter, end, StringComparison.Ordinal) is var e and >= 0 ? e : text.Length;
        int? offset = null;
        foreach (var from in new[] { fragmentStart, Math.Max(fragmentStart, start - Context), start }.Distinct())
        {
            var to = from == fragmentStart ? fragmentEnd : end;
            var at = source.IndexOf(text[from..to], StringComparison.Ordinal);
            if (at >= 0)
            {
                offset = at + (start - from);
                break;
            }
        }
        if (offset is not { } position || blocks.FirstOrDefault(b => b.Start <= position && position < b.End) is not { } block)
        {
            return null;
        }
        var content = ((JsonObject)document["fields"]!)[block.Field] is JsonObject doc && doc["content"] is JsonArray top ? top : [];
        var index = -1;
        JsonObject? heading = null;
        for (var i = 0; i <= block.Top && i < content.Count; i++)
        {
            if (content[i] is JsonObject node && (string?)node["type"] == "heading")
            {
                index++;
                heading = node;
            }
        }
        if (heading is null)
        {
            return null;
        }
        return new JsonObject
        {
            ["field"] = block.Field,
            ["index"] = index,
            ["heading"] = string.Concat((heading["content"] as JsonArray ?? []).OfType<JsonObject>().Select(n => (string?)n["text"] ?? "")),
            ["level"] = heading["attrs"]?["level"] is JsonValue level && level.TryGetValue<int>(out var l) ? l : 1,
        };
    }

    /// <summary>A text block of a rich text field in the searchable text: where it is, and which top-level node of the field holds it.</summary>
    private sealed record Block(string Field, int Top, int Start, int End);

    /// <summary>
    /// The searchable text as <c>SearchSql.SnippetText</c> builds it (without the title it falls back to, which has no
    /// sections), and its rich text blocks. Text blocks are the nodes with a text node among their children, in the order
    /// Postgres's <c>$.**</c> visits them (document order, an object's keys as jsonb orders them).
    /// </summary>
    private static (string Text, List<Block> Blocks) Source(JsonObject? values, IReadOnlyList<SearchField> fields)
    {
        var text = new StringBuilder();
        var blocks = new List<Block>();
        foreach (var field in fields)
        {
            var value = values?[field.Key];
            if (!field.RichText)
            {
                if (value is JsonValue plain && plain.GetValueKind() is not System.Text.Json.JsonValueKind.Null)
                {
                    Append(text, plain.GetValueKind() == System.Text.Json.JsonValueKind.String ? plain.GetValue<string>() : plain.ToJsonString());
                }
                continue;
            }
            var found = new List<(int Top, string Text)>();
            Walk(value, -1, depth: 0, found);
            if (found.Count == 0)
            {
                continue;
            }
            if (text.Length > 0)
            {
                text.Append(' ');
            }
            for (var i = 0; i < found.Count; i++)
            {
                if (i > 0)
                {
                    text.Append(' ');
                }
                blocks.Add(new Block(field.Key, found[i].Top, text.Length, text.Length + found[i].Text.Length));
                text.Append(found[i].Text);
            }
        }
        return (text.ToString(), blocks);
    }

    private static void Append(StringBuilder text, string value)
    {
        if (text.Length > 0)
        {
            text.Append(' ');
        }
        text.Append(Clean(value));
    }

    /// <summary>The text without the characters storage marks matches with (removed before excerpting).</summary>
    private static string Clean(string value) => value.Replace(SearchSnippets.Start.ToString(), "", StringComparison.Ordinal).Replace(SearchSnippets.Stop.ToString(), "", StringComparison.Ordinal);

    /// <summary>A depth below any top-level node.</summary>
    private const int Deep = 3;

    /// <param name="node">A node of the rich text document.</param>
    /// <param name="top">The top-level node (an index into the document's <c>content</c>) the node is in; -1 for the document.</param>
    /// <param name="depth">0 for the document, 1 for its <c>content</c> array, 2 for a top-level node.</param>
    private static void Walk(JsonNode? node, int top, int depth, List<(int Top, string Text)> found)
    {
        switch (node)
        {
            case JsonObject obj:
                if (obj["content"] is JsonArray children && children.Any(c => c is JsonObject child && (string?)child["type"] == "text"))
                {
                    var block = new StringBuilder();
                    foreach (var child in children.OfType<JsonObject>())
                    {
                        block.Append((string?)child["type"] switch
                        {
                            "text" => (string?)child["text"],
                            "hardBreak" => " ",
                            _ => null,
                        });
                    }
                    found.Add((top, Clean(block.ToString())));
                }
                foreach (var (key, child) in obj.OrderBy(p => Encoding.UTF8.GetByteCount(p.Key)).ThenBy(p => p.Key, StringComparer.Ordinal))
                {
                    // Only the document's content array holds the top-level nodes.
                    Walk(child, top, depth == 0 ? (key == "content" ? 1 : Deep) : depth + 1, found);
                }
                break;
            case JsonArray array:
                for (var i = 0; i < array.Count; i++)
                {
                    Walk(array[i], depth == 1 ? i : top, depth + 1, found);
                }
                break;
        }
    }
}
