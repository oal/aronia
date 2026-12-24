using System.Text;
using System.Text.Json.Nodes;
using Aronia.Query;

namespace Aronia.Search.Vector;

/// <summary>
/// What a published document contributes to vector search: its title and its <c>[Searchable]</c> fields without personal data (rich text by
/// its blocks' text), as paragraphs, cut into chunks of about <see cref="VectorSearchOptions.ChunkCharacters"/>: whole
/// paragraphs packed together, a paragraph longer than a chunk cut at word boundaries with
/// <see cref="VectorSearchOptions.ChunkOverlap"/> characters repeated.
/// </summary>
public static class DocumentText
{
    private static readonly HashSet<string> Blocks = new(StringComparer.Ordinal)
    {
        "paragraph", "heading", "codeBlock", "blockquote", "listItem", "tableCell", "tableHeader", "callout",
    };

    /// <summary>The document's paragraphs: the title first, then each given field's text in the model's order.</summary>
    /// <param name="document">The published document.</param>
    /// <param name="title">Its title, or null to leave it out.</param>
    /// <param name="fields">The fields whose text is taken.</param>
    public static IReadOnlyList<string> Paragraphs(JsonObject document, string? title, IReadOnlyList<SearchField> fields)
    {
        ArgumentNullException.ThrowIfNull(document);
        var paragraphs = new List<string>();
        if (title is { Length: > 0 })
        {
            paragraphs.Add(title.Trim());
        }
        var values = document["fields"] as JsonObject;
        foreach (var field in fields)
        {
            var value = values?[field.Key];
            if (field.RichText)
            {
                var buffer = new StringBuilder();
                RichText(value, buffer, paragraphs);
                Flush(buffer, paragraphs);
            }
            else if (value is JsonValue v && v.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text))
            {
                paragraphs.AddRange(text.Split("\n\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            }
        }
        return paragraphs;
    }

    private static void RichText(JsonNode? node, StringBuilder buffer, List<string> paragraphs)
    {
        if (node is JsonArray array)
        {
            foreach (var item in array)
            {
                RichText(item, buffer, paragraphs);
            }
            return;
        }
        if (node is not JsonObject obj)
        {
            return;
        }
        var type = (string?)obj["type"];
        if (type == "text")
        {
            buffer.Append((string?)obj["text"]);
            return;
        }
        if (type == "hardBreak")
        {
            buffer.Append(' ');
            return;
        }
        RichText(obj["content"], buffer, paragraphs);
        if (type is not null && Blocks.Contains(type))
        {
            Flush(buffer, paragraphs);
        }
    }

    private static void Flush(StringBuilder buffer, List<string> paragraphs)
    {
        var text = buffer.ToString().Trim();
        if (text.Length > 0)
        {
            paragraphs.Add(text);
        }
        buffer.Clear();
    }

    /// <summary>The paragraphs as chunks of at most <paramref name="size"/> characters (about), at most <paramref name="max"/> of them.</summary>
    public static IReadOnlyList<string> Chunks(IReadOnlyList<string> paragraphs, int size, int overlap, int max)
    {
        var chunks = new List<string>();
        var current = new StringBuilder();
        void Emit()
        {
            if (current.Length > 0)
            {
                chunks.Add(current.ToString());
                current.Clear();
            }
        }
        foreach (var paragraph in paragraphs)
        {
            if (chunks.Count >= max)
            {
                break;
            }
            if (paragraph.Length > size)
            {
                Emit();
                // A long paragraph: windows of about size characters, cut at spaces, each repeating the last overlap of the one before.
                var start = 0;
                while (start < paragraph.Length && chunks.Count < max)
                {
                    var end = Math.Min(paragraph.Length, start + size);
                    if (end < paragraph.Length && paragraph.LastIndexOf(' ', end - 1, end - start) is var space and > 0 && space > start + size / 2)
                    {
                        end = space;
                    }
                    chunks.Add(paragraph[start..end].Trim());
                    if (end >= paragraph.Length)
                    {
                        break;
                    }
                    var next = Math.Max(start + 1, end - overlap);
                    if (next < end && paragraph.IndexOf(' ', next, end - next) is var boundary and >= 0)
                    {
                        next = boundary + 1;
                    }
                    start = next;
                }
                continue;
            }
            if (current.Length > 0 && current.Length + 2 + paragraph.Length > size)
            {
                Emit();
            }
            if (current.Length > 0)
            {
                current.Append("\n\n");
            }
            current.Append(paragraph);
        }
        if (chunks.Count < max)
        {
            Emit();
        }
        return chunks.Count > max ? chunks[..max] : chunks;
    }
}
