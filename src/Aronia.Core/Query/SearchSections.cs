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

    /// <summary>How much of a document's searchable text a snippet is excerpted from, in characters (<c>SearchSql.SnippetSourceLength</c>).</summary>
    public const int SourceLength = 20_000;

    /// <summary>
    /// The section of the snippet's first match, <c>{ field, index, heading, level, id }</c>: the rich text field's key, the
    /// heading's position among the field's top-level headings (0 first), its text, its level and its <c>attrs.id</c> when
    /// it has one. Null when the snippet has no match, the match is in a field that isn't rich text or above the field's
    /// first heading, or the snippet can't be placed in the text for certain.
    /// </summary>
    /// <param name="document">The stored document (<c>fields</c> and <c>sys</c>).</param>
    /// <param name="fields">The searchable fields of the document's type, in order.</param>
    /// <param name="snippet">The snippet as the Query API returns it (<see cref="SearchSnippets.ToJson"/>).</param>
    /// <param name="tags">
    /// What the text-search parser read as tags in the text, in order (<see cref="DocumentHit.SnippetTags"/>): <c>ts_headline</c>
    /// gives each back as a space.
    /// </param>
    public static JsonObject? Find(JsonObject document, IReadOnlyList<SearchField> fields, JsonObject snippet, IReadOnlyList<string> tags)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(fields);
        ArgumentNullException.ThrowIfNull(snippet);
        ArgumentNullException.ThrowIfNull(tags);
        if (snippet["matches"] is not JsonArray { Count: > 0 } matches || matches[0] is not JsonObject first || (string?)snippet["text"] is not { } text)
        {
            return null;
        }
        if (first["start"] is not JsonValue s || !s.TryGetValue<int>(out var start) || first["end"] is not JsonValue e || !e.TryGetValue<int>(out var end))
        {
            return null;
        }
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
        var fragmentEnd = text.IndexOf(FragmentDelimiter, end, StringComparison.Ordinal) is var f and >= 0 ? f : text.Length;
        // The text as ts_headline gives it back (each tag a space), and where each of its characters is in the source.
        var (seen, at) = AsHeadlined(source, tags);
        int? offset = null;
        // The match with its whole fragment, with some text before it, or alone; the shorter ones only where they are once
        // in the text, since a match found elsewhere would name the wrong section. A whole fragment that is in the text more
        // than once is taken where it is first: ts_headline prefers the earliest of fragments that score the same.
        var tries = new[] { (From: fragmentStart, To: fragmentEnd), (From: Math.Max(fragmentStart, start - Context), To: end), (From: start, To: end) }.Distinct().ToList();
        for (var i = 0; i < tries.Count && offset is null; i++)
        {
            var needle = text[tries[i].From..tries[i].To];
            var found = seen.IndexOf(needle, StringComparison.Ordinal);
            if (found >= 0 && (i == 0 || seen.IndexOf(needle, found + 1, StringComparison.Ordinal) < 0))
            {
                offset = at[found + (start - tries[i].From)];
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
            if (content[i] is JsonObject node && StringOf(node["type"]) == "heading")
            {
                index++;
                heading = node;
            }
        }
        if (heading is null)
        {
            return null;
        }
        var section = new JsonObject
        {
            ["field"] = block.Field,
            ["index"] = index,
            ["heading"] = string.Concat((heading["content"] as JsonArray ?? []).OfType<JsonObject>().Select(n => StringOf(n["text"]) ?? "")),
            ["level"] = heading["attrs"] is JsonObject levelAttrs && levelAttrs["level"] is JsonValue level && level.TryGetValue<int>(out var l) ? l : 1,
        };
        // The anchor a heading is given where it names one (renderers use it before one made from the text).
        if (heading["attrs"] is JsonObject attrs && attrs["id"] is JsonValue id && id.TryGetValue<string>(out var anchor) && anchor.Length > 0)
        {
            section["id"] = anchor;
        }
        return section;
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
        // Only the first SourceLength characters are excerpted from (counted as Postgres counts them, by code point).
        var length = text.Length;
        for (int i = 0, points = 0; i < text.Length; i++, points++)
        {
            if (points == SourceLength)
            {
                length = i;
                break;
            }
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                i++;
            }
        }
        if (length < text.Length)
        {
            text.Length = length;
            blocks = [.. blocks.Where(b => b.Start < length).Select(b => b with { End = Math.Min(b.End, length) })];
        }
        return (text.ToString(), blocks);
    }

    /// <summary>
    /// The text with each tag as a space, and for each of its characters the position it came from. The tags are the
    /// parser's, in order, so each is the next place its text is found.
    /// </summary>
    private static (string Text, int[] Positions) AsHeadlined(string source, IReadOnlyList<string> tags)
    {
        var text = new StringBuilder(source.Length);
        var positions = new List<int>(source.Length);
        var at = 0;
        foreach (var tag in tags)
        {
            var found = tag.Length == 0 ? -1 : source.IndexOf(tag, at, StringComparison.Ordinal);
            if (found < 0)
            {
                continue;
            }
            for (; at < found; at++)
            {
                text.Append(source[at]);
                positions.Add(at);
            }
            text.Append(' ');
            positions.Add(found);
            at = found + tag.Length;
        }
        for (; at < source.Length; at++)
        {
            text.Append(source[at]);
            positions.Add(at);
        }
        return (text.ToString(), [.. positions]);
    }

    /// <summary>A JSON value as Postgres's <c>-&gt;&gt;</c> reads it: a string as itself, null as null, anything else as its JSON text.</summary>
    private static string? StringOf(JsonNode? node) => node switch
    {
        null => null,
        JsonValue value when value.GetValueKind() == System.Text.Json.JsonValueKind.String => value.GetValue<string>(),
        JsonValue value when value.GetValueKind() == System.Text.Json.JsonValueKind.Null => null,
        _ => node.ToJsonString(),
    };

    /// <summary>Whether the node is a text node: <c>type</c> the string <c>"text"</c> (what jsonpath's <c>@.type == "text"</c> matches).</summary>
    private static bool IsText(JsonNode? node) => node is JsonObject obj && obj["type"] is JsonValue type && type.GetValueKind() == System.Text.Json.JsonValueKind.String && type.GetValue<string>() == "text";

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
                if (obj["content"] is JsonArray children && children.Any(IsText))
                {
                    var block = new StringBuilder();
                    foreach (var child in children.OfType<JsonObject>())
                    {
                        block.Append(StringOf(child["type"]) switch
                        {
                            "text" => StringOf(child["text"]),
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
