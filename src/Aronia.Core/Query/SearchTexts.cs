using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Reading;

namespace Aronia.Query;

/// <summary>A piece of text one searchable field occurrence contributed, in the order a document is read.</summary>
public sealed record SearchTextPart(string FieldKey, string Weight, bool RichText, bool Nested, string Text, SnippetSection? Section);

/// <summary>
/// Everything one pass over a document gives search: its searchable text per weight, the parts vector search makes
/// paragraphs of, and the text its snippets are excerpted from with its outline. The title is kept beside the parts.
/// </summary>
public sealed class SearchDocumentText
{
    private readonly IReadOnlyDictionary<string, string> _weighted;

    public SearchDocumentText(string? title, IReadOnlyList<SearchTextPart> parts, SnippetSource source)
    {
        Title = title;
        Parts = parts;
        Source = source;
        var weighted = new Dictionary<string, StringBuilder>(StringComparer.Ordinal);
        void Add(string weight, string text)
        {
            if (text.Length == 0)
            {
                return;
            }
            if (!weighted.TryGetValue(weight, out var builder))
            {
                weighted[weight] = builder = new StringBuilder();
            }
            if (builder.Length > 0)
            {
                builder.Append(' ');
            }
            builder.Append(text);
        }
        if (title is not null)
        {
            Add("A", title);
        }
        foreach (var part in parts)
        {
            Add(part.Weight, part.Text);
        }
        _weighted = weighted.ToDictionary(p => p.Key, p => p.Value.ToString(), StringComparer.Ordinal);
    }

    /// <summary>The document's title (<c>sys.title</c>), as Postgres's <c>-&gt;&gt;</c> reads it.</summary>
    public string? Title { get; }

    /// <summary>The searchable field occurrences in document order.</summary>
    public IReadOnlyList<SearchTextPart> Parts { get; }

    /// <summary>The text snippets are excerpted from, with its outline.</summary>
    public SnippetSource Source { get; }

    /// <summary>The text indexed at <paramref name="weight"/> (<c>A</c>–<c>D</c>), empty when there is none.</summary>
    public string WeightedText(string weight) => _weighted.GetValueOrDefault(weight) ?? "";

    /// <summary>The non-empty per-weight texts, in weight order.</summary>
    public IReadOnlyList<(string Weight, string Text)> Weighted =>
        [.. _weighted.Where(p => p.Value.Length > 0).OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => (p.Key, p.Value))];
}

/// <summary>
/// The one C# definition of what a document's searchable fields say: a single walk of the document, looking up rules
/// by type (or object) and field, emitting plain values and rich-text blocks in document order, with nested component
/// and plain-object text capped per entry. Rich text stops at embedded components: a component's text is searched only
/// through its own <c>[Searchable]</c> fields.
/// </summary>
public static class SearchTexts
{
    /// <summary>How much text nested components and plain objects contribute to one entry's search text, in characters (code points), cut in document order.</summary>
    public const int NestedTextLimit = 100_000;

    /// <summary>Reads a document once with the entry type's search rules.</summary>
    public static SearchDocumentText Collect(JsonObject document, SearchRules rules, string type)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(rules);
        var title = StringOf((document["sys"] as JsonObject)?["title"]);
        var root = rules.EntryType(type);
        var parts = new List<SearchTextPart>();
        if (root is { HasSearchable: true } && document["fields"] is JsonObject fields)
        {
            var walk = new Walk(rules, parts);
            walk.Set(fields, root, componentDepth: 0, nested: false, context: null);
        }
        return new SearchDocumentText(title, parts, SourceOf(parts, title));
    }

    private sealed class Walk(SearchRules rules, List<SearchTextPart> parts)
    {
        private int _nestedLeft = NestedTextLimit;

        public void Set(JsonObject? fields, SearchRuleSet set, int componentDepth, bool nested, SnippetSection? context)
        {
            if (fields is null || !set.HasSearchable)
            {
                return;
            }
            foreach (var rule in set.Rules)
            {
                if (!fields.TryGetPropertyValue(rule.Key, out var value))
                {
                    continue;
                }
                var field = rule.Field;
                var child = rule.Child;
                if (field is { RichText: true })
                {
                    if (value is JsonObject document)
                    {
                        Rich(document, field.Key, field.Weight, field, child, componentDepth, nested, context);
                    }
                    continue;
                }
                if (field is not null)
                {
                    Emit(field, value, richText: false, nested, context);
                }
                if (child is not { } descendants)
                {
                    continue;
                }
                switch (descendants.Kind)
                {
                    case SearchChildKind.Object:
                        if (value is JsonObject obj && rules.Objects.GetValueOrDefault(descendants.Object ?? "") is { HasSearchable: true } target)
                        {
                            Set(obj, target, componentDepth, nested: true, context);
                        }
                        break;
                    case SearchChildKind.Objects:
                        if (value is JsonArray objects && rules.Objects.GetValueOrDefault(descendants.Object ?? "") is { HasSearchable: true } itemTarget)
                        {
                            foreach (var item in objects)
                            {
                                if (item is JsonObject entry && entry["fields"] is JsonObject itemFields)
                                {
                                    Set(itemFields, itemTarget, componentDepth, nested: true, context);
                                }
                            }
                        }
                        break;
                    case SearchChildKind.Component:
                        if (value is JsonObject component)
                        {
                            VisitComponent(component, descendants, componentDepth, nested: true, context);
                        }
                        break;
                    case SearchChildKind.Components:
                        if (value is JsonArray components)
                        {
                            foreach (var item in components)
                            {
                                if (item is JsonObject one)
                                {
                                    VisitComponent(one, descendants, componentDepth, nested: true, context);
                                }
                            }
                        }
                        break;
                    case SearchChildKind.RichText:
                        if (value is JsonObject rich)
                        {
                            Rich(rich, rule.Key, weight: null, field: null, descendants, componentDepth, nested, context);
                        }
                        break;
                }
            }
        }

        private void VisitComponent(JsonObject component, SearchChild child, int componentDepth, bool nested, SnippetSection? context)
        {
            if (componentDepth >= ValueNormalizer.MaxComponentDepth || IsShared(component))
            {
                return;
            }
            if (Text(component["type"]) is not { } typeKey || !child.ComponentSet.Contains(typeKey))
            {
                return;
            }
            if (rules.Components.GetValueOrDefault(typeKey) is not { HasSearchable: true } target)
            {
                return;
            }
            if (component["fields"] is JsonObject fields)
            {
                Set(fields, target, componentDepth + 1, nested, context);
            }
        }

        private void Rich(JsonObject document, string fieldKey, string? weight, SearchField? field, SearchChild? child, int componentDepth, bool nested, SnippetSection? inherited)
        {
            var componentDepthForChildren = componentDepth;
            if (document["content"] is not JsonArray root)
            {
                return;
            }
            var componentTypes = child is { Kind: SearchChildKind.RichText } ? child.ComponentSet : null;
            var current = inherited;
            var headingIndex = -1;

            void Visit(JsonObject node, SnippetSection? under)
            {
                if (Text(node["type"]) == "component")
                {
                    if (componentTypes is null || componentDepthForChildren >= ValueNormalizer.MaxComponentDepth)
                    {
                        return;
                    }
                    if (node["attrs"] is not JsonObject attrs || IsShared(attrs))
                    {
                        return;
                    }
                    if (Text(attrs["componentType"]) is not { } typeKey || !componentTypes.Contains(typeKey))
                    {
                        return;
                    }
                    if (rules.Components.GetValueOrDefault(typeKey) is { HasSearchable: true } target && attrs["fields"] is JsonObject fields)
                    {
                        Set(fields, target, componentDepthForChildren + 1, nested: true, under);
                    }
                    return;
                }
                if (weight is not null && node["content"] is JsonArray content && HasText(content) && BlockOf(content) is { } block)
                {
                    Add(field ?? new SearchField(fieldKey, weight, true), block, richText: true, nested, under);
                }
                if (node["content"] is JsonArray children)
                {
                    foreach (var childNode in children)
                    {
                        if (childNode is JsonObject next)
                        {
                            Visit(next, under);
                        }
                    }
                }
            }

            for (var top = 0; top < root.Count; top++)
            {
                if (root[top] is not JsonObject node)
                {
                    continue;
                }
                if (Text(node["type"]) == "heading")
                {
                    headingIndex++;
                    current = Heading(fieldKey, headingIndex, node);
                }
                Visit(node, current);
            }
        }

        private void Emit(SearchField field, JsonNode? value, bool richText, bool nested, SnippetSection? section)
        {
            if (PlainText(value) is not { } text)
            {
                return;
            }
            Add(field, text, richText, nested, section);
        }

        private void Add(SearchField field, string text, bool richText, bool nested, SnippetSection? section)
        {
            if (nested)
            {
                if (_nestedLeft <= 0)
                {
                    return;
                }
                text = Truncate(text, _nestedLeft);
                _nestedLeft -= CodePoints(text);
            }
            parts.Add(new SearchTextPart(field.Key, field.Weight, richText, nested, text, section));
        }
    }

    private static SnippetSource SourceOf(IReadOnlyList<SearchTextPart> parts, string? title)
    {
        const int Enough = 2 * SearchSections.SourceLength + 2;
        var text = new StringBuilder();
        var outline = new List<SnippetMark>();
        var any = false;
        void Append(string part)
        {
            if (any)
            {
                text.Append(' ');
            }
            any = true;
            text.Append(part);
        }
        void Mark(SnippetSection? section)
        {
            if ((outline.Count == 0 ? null : outline[^1].Section) != section)
            {
                outline.Add(new SnippetMark(text.Length + (any ? 1 : 0), section));
            }
        }
        foreach (var part in parts)
        {
            if (text.Length >= Enough)
            {
                break;
            }
            Mark(part.Section);
            Append(Clean(part.Text));
        }
        if (text.Length == 0)
        {
            outline.Clear();
            text.Append(Clean(title ?? ""));
        }
        var cut = Truncate(text.ToString(), SearchSections.SourceLength);
        text.Clear();
        text.Append(cut);
        outline.RemoveAll(m => m.Start >= cut.Length);
        return new SnippetSource(text.ToString(), outline);
    }

    private static bool HasText(JsonArray children)
    {
        foreach (var child in children)
        {
            if (child is JsonObject c && Text(c["type"]) == "text")
            {
                return true;
            }
        }
        return false;
    }

    private static string? BlockOf(JsonArray children)
    {
        StringBuilder? block = null;
        foreach (var child in children)
        {
            if (child is not JsonObject c)
            {
                continue;
            }
            var type = Text(c["type"]);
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
        return block?.ToString();
    }

    private static SnippetSection Heading(string field, int index, JsonObject node)
    {
        var text = new StringBuilder();
        if (node["content"] is JsonArray inline)
        {
            foreach (var entry in inline)
            {
                if (text.Length > SearchSections.HeadingLength)
                {
                    break;
                }
                if (entry is JsonObject child && StringOf(child["text"]) is { } textPart)
                {
                    text.Append(textPart);
                }
            }
        }
        if (text.Length > SearchSections.HeadingLength)
        {
            text.Length = char.IsHighSurrogate(text[SearchSections.HeadingLength - 1]) ? SearchSections.HeadingLength - 1 : SearchSections.HeadingLength;
        }
        var attrs = node["attrs"] as JsonObject;
        var level = 1;
        if (attrs?["level"] is JsonValue levelValue && levelValue.TryGetValue<int>(out var number))
        {
            level = number;
        }
        string? id = null;
        if (attrs is not null && Text(attrs["id"]) is { Length: > 0 and <= SearchSections.HeadingLength } anchor)
        {
            id = anchor;
        }
        return new SnippetSection(field, index, text.ToString(), level, id);
    }

    private static bool IsShared(JsonObject item) =>
        item.ContainsKey("ref") || (item["sys"] is JsonObject sys && sys["ref"] is JsonValue value && value.GetValueKind() != JsonValueKind.Null);

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.String && value.TryGetValue<string>(out var text) ? text : null;

    /// <summary>A JSON value as Postgres' <c>-&gt;&gt;</c> reads it: a string as itself, null as null, anything else as its JSON text.</summary>
    public static string? StringOf(JsonNode? node) => node switch
    {
        null => null,
        JsonValue value when value.GetValueKind() == JsonValueKind.Null => null,
        JsonValue value when value.GetValueKind() == JsonValueKind.String && value.TryGetValue<string>(out var text) => text,
        _ => node.ToJsonString(),
    };

    /// <summary>The plain-text value a searchable field contributes, or null when it has none (the same rule as a top-level field).</summary>
    public static string? PlainText(JsonNode? value) => value switch
    {
        null => null,
        JsonValue v when v.GetValueKind() == JsonValueKind.String => v.TryGetValue<string>(out var text) ? text : null,
        JsonValue v when v.GetValueKind() == JsonValueKind.Null => null,
        JsonValue => value.ToJsonString(),
        _ => null,
    };

    /// <summary>The first <paramref name="length"/> characters of a text, counted by code point (as Postgres counts them).</summary>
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

    private static int CodePoints(string text)
    {
        var points = 0;
        for (var i = 0; i < text.Length; i++, points++)
        {
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                i++;
            }
        }
        return points;
    }

    /// <summary>The text without the characters storage marks matches with.</summary>
    public static string Clean(string value) =>
        value.Replace(SearchSnippets.Start.ToString(), "", StringComparison.Ordinal).Replace(SearchSnippets.Stop.ToString(), "", StringComparison.Ordinal);
}
