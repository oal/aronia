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
    /// <summary>
    /// The version of what chunks are made of. Chunks and their embeddings are dropped and built again when it changes
    /// (<see cref="VectorStore"/>), and it is part of a chunk's text hash.
    /// </summary>
    public const string Version = "2";

    /// <summary>The document's paragraphs: the title first, then its searchable text in document order.</summary>
    /// <param name="document">The published document.</param>
    /// <param name="title">Its title, or null to leave it out.</param>
    /// <param name="rules">What of each type is searched, without what an embedding provider doesn't get.</param>
    /// <param name="type">The document's type.</param>
    public static IReadOnlyList<string> Paragraphs(JsonObject document, string? title, SearchRules rules, string type)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(rules);
        var text = SearchTexts.Collect(document, rules, type);
        var paragraphs = new List<string>();
        if (title?.Trim() is { Length: > 0 } trimmedTitle)
        {
            paragraphs.Add(trimmedTitle);
        }
        foreach (var part in text.Parts)
        {
            if (part.Text.Length == 0)
            {
                continue;
            }
            if (part.RichText)
            {
                if (part.Text.Trim() is { Length: > 0 } block)
                {
                    paragraphs.Add(block);
                }
            }
            else
            {
                foreach (var paragraph in part.Text.Split("\n\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    paragraphs.Add(paragraph);
                }
            }
        }
        return paragraphs;
    }

    /// <summary>Compatibility for top-level searchable fields.</summary>
    public static IReadOnlyList<string> Paragraphs(JsonObject document, string? title, IReadOnlyList<SearchField> fields) =>
        Paragraphs(document, title, SearchRules.Of("document", [.. fields]), "document");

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
