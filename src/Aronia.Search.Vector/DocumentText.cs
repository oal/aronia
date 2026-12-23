using System.Text;
using System.Text.Json.Nodes;
using Aronia.Query;

namespace Aronia.Search.Vector;

/// <summary>
/// What a published document contributes to vector search: its title and its <c>[Searchable]</c> fields (rich text by
/// its blocks' text), as paragraphs, cut into chunks of about <see cref="VectorSearchOptions.ChunkCharacters"/>: whole
/// paragraphs packed together, a paragraph longer than a chunk cut at word boundaries with
/// <see cref="VectorSearchOptions.ChunkOverlap"/> characters repeated.
/// </summary>
public static class DocumentText
{
    /// <summary>The document's paragraphs: the title first, then each searchable field's text in the model's order.</summary>
    public static IReadOnlyList<string> Paragraphs(JsonObject document, IReadOnlyList<SearchField> fields)
    {
        ArgumentNullException.ThrowIfNull(document);
        var paragraphs = new List<string>();
        if ((string?)document["sys"]?["title"] is { Length: > 0 } title)
        {
            paragraphs.Add(title.Trim());
        }
        var values = document["fields"] as JsonObject;
        foreach (var field in fields)
        {
            // A nested field's occurrences together contribute no more than a snippet's source does.
            var left = field.Nested ? SearchSections.SourceLength : int.MaxValue;
            void Add(string text)
            {
                if (left <= 0 || text.Length == 0)
                {
                    return;
                }
                var taken = SearchTexts.Truncate(text, left);
                left -= taken.Length + 1;
                paragraphs.Add(taken);
            }
            foreach (var value in SearchTexts.Values(values, field))
            {
                if (field.RichText)
                {
                    foreach (var block in SearchTexts.Blocks(value))
                    {
                        Add(block.Trim());
                    }
                }
                else if (value is JsonValue v && v.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text))
                {
                    foreach (var paragraph in text.Split("\n\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        Add(paragraph);
                    }
                }
            }
        }
        return paragraphs;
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
