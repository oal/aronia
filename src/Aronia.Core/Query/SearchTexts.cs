using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Aronia.Query;

/// <summary>
/// The C# half of what an entry's <c>[Searchable]</c> fields say: resolves a field's value along its path through
/// components and plain objects, and reads a rich-text document's text blocks in the order Postgres' <c>$.**</c> visits
/// them. Postgres repeats the path expressions in SQL (<c>SearchSql</c>); the suites compare the two.
/// </summary>
public static class SearchTexts
{
    /// <summary>
    /// The values a search field has in <paramref name="fields"/> (a document's <c>fields</c> object), in document order:
    /// one for an entry's own field, each occurrence otherwise; an absent field yields none.
    /// </summary>
    public static IReadOnlyList<JsonNode?> Values(JsonObject? fields, SearchField field)
    {
        ArgumentNullException.ThrowIfNull(field);
        if (fields is null)
        {
            return [];
        }
        if (!field.Nested)
        {
            return fields.TryGetPropertyValue(field.Key, out var value) ? [value] : [];
        }
        var current = new List<JsonNode?> { fields };
        foreach (var step in field.Path!)
        {
            var next = new List<JsonNode?>();
            foreach (var node in current)
            {
                switch (step.Kind)
                {
                    case SearchStepKind.Items when node is JsonArray array:
                        next.AddRange(array);
                        break;
                    case SearchStepKind.Key when node is JsonObject obj:
                        if (step.Key is { } key && obj.TryGetPropertyValue(key, out var value))
                        {
                            next.Add(value);
                        }
                        break;
                    case SearchStepKind.ObjectFields when node is JsonObject obj:
                        if (obj["fields"] is JsonObject objectFields)
                        {
                            next.Add(objectFields);
                        }
                        break;
                    case SearchStepKind.Component when node is JsonObject obj:
                        if (IsComponent(obj, "type", step.Key) && obj["fields"] is JsonObject componentFields)
                        {
                            next.Add(componentFields);
                        }
                        break;
                    case SearchStepKind.RichTextComponent when node is JsonObject doc && doc["content"] is JsonArray content:
                        foreach (var item in content)
                        {
                            if (item is JsonObject component && (string?)component["type"] == "component" && component["attrs"] is JsonObject attrs
                                && IsComponent(attrs, "componentType", step.Key) && attrs["fields"] is JsonObject fieldsOf)
                            {
                                next.Add(fieldsOf);
                            }
                        }
                        break;
                }
            }
            current = next;
            if (current.Count == 0)
            {
                return [];
            }
        }
        return current;
    }

    private static bool IsComponent(JsonObject item, string typeKey, string? type) =>
        type is not null && (string?)item[typeKey] == type && !IsShared(item);

    private static bool IsShared(JsonObject item) =>
        item.ContainsKey("ref") || (item["sys"] is JsonObject sys && sys["ref"] is JsonValue);

    /// <summary>
    /// The text blocks of a rich-text value in jsonb's order (the order Postgres' <c>$.**</c> visits them), including
    /// those inside embedded components' rich text: each block is an object whose <c>content</c> array holds a text node,
    /// its text nodes joined as written and a hard break as a space.
    /// </summary>
    public static IReadOnlyList<string> Blocks(JsonNode? document)
    {
        var blocks = new List<string>();
        Collect(document, blocks);
        return blocks;
    }

    private static void Collect(JsonNode? node, List<string> blocks)
    {
        switch (node)
        {
            case JsonObject obj:
                if (obj["content"] is JsonArray children && children.Any(IsText))
                {
                    StringBuilder? block = null;
                    foreach (var child in children)
                    {
                        if (child is JsonObject c)
                        {
                            var type = (string?)c["type"];
                            if (type == "text")
                            {
                                if (StringOf(c["text"]) is { } text)
                                {
                                    (block ??= new StringBuilder()).Append(text);
                                }
                            }
                            else if (type == "hardBreak")
                            {
                                (block ??= new StringBuilder()).Append(' ');
                            }
                        }
                    }
                    if (block is not null)
                    {
                        blocks.Add(block.ToString());
                    }
                }
                foreach (var property in InJsonbOrder(obj))
                {
                    Collect(property.Value, blocks);
                }
                break;
            case JsonArray array:
                foreach (var item in array)
                {
                    Collect(item, blocks);
                }
                break;
        }
    }

    private static bool IsText(JsonNode? node) =>
        node is JsonObject obj && obj["type"] is JsonValue type && type.TryGetValue<string>(out var name) && name == "text";

    private static IEnumerable<KeyValuePair<string, JsonNode?>> InJsonbOrder(JsonObject obj)
    {
        string? previous = null;
        var ordered = true;
        foreach (var property in obj)
        {
            if (previous is not null && JsonbOrder(previous, property.Key) > 0)
            {
                ordered = false;
                break;
            }
            previous = property.Key;
        }
        return ordered
            ? obj
            : obj.OrderBy(p => Encoding.UTF8.GetByteCount(p.Key)).ThenBy(p => p.Key, StringComparer.Ordinal);
    }

    private static int JsonbOrder(string a, string b) =>
        Encoding.UTF8.GetByteCount(a).CompareTo(Encoding.UTF8.GetByteCount(b)) is var c and not 0 ? c : StringComparer.Ordinal.Compare(a, b);

    /// <summary>A JSON value as Postgres' <c>-&gt;&gt;</c> reads it: a string as itself, null as null, anything else as its JSON text.</summary>
    public static string? StringOf(JsonNode? node) => node switch
    {
        null => null,
        JsonValue value when value.GetValueKind() == JsonValueKind.String => value.GetValue<string>(),
        _ => node.ToJsonString(),
    };

    /// <summary>The plain-text value a searchable field contributes, or null when it has none (the same rule as a top-level field).</summary>
    public static string? PlainText(JsonNode? value) => value switch
    {
        null => null,
        JsonValue v when v.GetValueKind() == JsonValueKind.String => v.GetValue<string>(),
        JsonValue => value.ToJsonString(),
        _ => null,
    };

    /// <summary>
    /// The text one search field contributes, in the order the C# and SQL definitions give it: a plain field's values
    /// joined by spaces, or a rich-text field's blocks (each document's in order) joined by spaces; null when it has none.
    /// </summary>
    public static string? FieldText(JsonObject? fields, SearchField field, bool clean = false)
    {
        ArgumentNullException.ThrowIfNull(field);
        if (!field.Nested)
        {
            var value = fields?[field.Key];
            if (!field.RichText)
            {
                var text = PlainText(value);
                return clean && text is not null ? Clean(text) : text;
            }
            var blocks = Blocks(value);
            return blocks.Count == 0 ? null : (clean ? string.Join(' ', blocks.Select(Clean)) : string.Join(' ', blocks));
        }
        if (!field.RichText)
        {
            var parts = new List<string>();
            foreach (var value in Values(fields, field))
            {
                if (PlainText(value) is { } text)
                {
                    parts.Add(clean ? Clean(text) : text);
                }
            }
            return parts.Count == 0 ? null : Truncate(string.Join(' ', parts), SearchSections.SourceLength);
        }
        var all = new List<string>();
        foreach (var value in Values(fields, field))
        {
            foreach (var block in Blocks(value))
            {
                all.Add(clean ? Clean(block) : block);
            }
        }
        return all.Count == 0 ? null : Truncate(string.Join(' ', all), SearchSections.SourceLength);
    }

    /// <summary>
    /// The first <paramref name="length"/> characters of a text, counted as Postgres counts them (by code point): a
    /// nested field's occurrences together contribute at most the snippet source limit to the index.
    /// </summary>
    public static string Truncate(string text, int length)
    {
        for (int i = 0, points = 0; i < text.Length; i++, points++)
        {
            if (points == length)
            {
                return text[..i];
            }
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                i++;
            }
        }
        return text;
    }

    /// <summary>The text without the characters storage marks matches with.</summary>
    public static string Clean(string value) =>
        value.Replace(SearchSnippets.Start.ToString(), "", StringComparison.Ordinal).Replace(SearchSnippets.Stop.ToString(), "", StringComparison.Ordinal);
}
