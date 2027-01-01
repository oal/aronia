using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Aronia.Content;

/// <summary>
/// The top-level blocks of stored rich text values that may hold an internal link or a component, found in the stored bytes. Walking
/// a rich text builds a node for every object in it, and a long text has thousands, so a read walks these blocks only and the others
/// are written out as they were stored. Values are known by the object itself: a copy, and what expanding brings in (a
/// shared component's fields), isn't known, and <see cref="RichTextParts"/> reads each of its blocks.
/// </summary>
internal sealed class RichTextBlocks
{
    private readonly Dictionary<JsonObject, IReadOnlyList<JsonObject>> _blocks = new(ReferenceEqualityComparer.Instance);

    /// <summary>The blocks of a rich text value to walk, none when it has nothing to expand; null when nothing is known of it.</summary>
    public IReadOnlyList<JsonObject>? Of(JsonObject doc) => _blocks.GetValueOrDefault(doc);

    /// <summary>Says that a rich text value holds no internal link and no component.</summary>
    public void AddPlain(JsonObject doc) => _blocks.TryAdd(doc, []);

    /// <summary>
    /// Whether stored JSON has no internal link (<c>"kind": "internal"</c>) and no component (<c>"type": "component"</c>). Both are
    /// JSON strings that System.Text.Json and jsonb write without escapes, so their absence from the bytes is exact; a text
    /// that only mentions the word costs a walk, nothing more.
    /// </summary>
    public static bool HasNothingToExpand(JsonElement stored) => HasNothingToExpand(JsonMarshal.GetRawUtf8Value(stored));

    /// <summary>The same for JSON as bytes, stored or written by System.Text.Json.</summary>
    public static bool HasNothingToExpand(ReadOnlySpan<byte> json) => json.IndexOf("\"internal\""u8) < 0 && json.IndexOf("\"component\""u8) < 0;

    /// <summary>The same for stored JSON as text.</summary>
    public static bool HasNothingToExpand(string stored) =>
        !stored.Contains("\"internal\"", StringComparison.Ordinal) && !stored.Contains("\"component\"", StringComparison.Ordinal);

    /// <summary>Finds the blocks of the rich text values among an entry's own fields; those inside its components and objects stay unknown.</summary>
    /// <param name="stored">The stored fields.</param>
    /// <param name="values">The nodes made of them.</param>
    public void Find(JsonElement stored, JsonObject values)
    {
        foreach (var field in stored.EnumerateObject())
        {
            if (field.Value.ValueKind != JsonValueKind.Object || !field.Value.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array
                || values[field.Name] is not JsonObject doc)
            {
                continue;
            }
            if (HasNothingToExpand(content))
            {
                AddPlain(doc);
                continue;
            }
            if (doc["content"] is not JsonArray nodes || nodes.Count != content.GetArrayLength())
            {
                continue;
            }
            var blocks = new List<JsonObject>();
            var at = 0;
            foreach (var block in content.EnumerateArray())
            {
                if (!HasNothingToExpand(block) && nodes[at] is JsonObject node)
                {
                    blocks.Add(node);
                }
                at++;
            }
            _blocks.TryAdd(doc, blocks);
        }
    }
}
