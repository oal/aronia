using System.Buffers;
using System.Text;
using System.Text.Json;
using Aronia.Content;
using Aronia.Reading;

namespace Aronia.Query;

/// <summary>A piece of text one searchable field occurrence contributed, in the order a document is read.</summary>
public sealed record SearchTextPart(string FieldKey, string Weight, bool RichText, bool Nested, string Text, SnippetSection? Section);

/// <summary>A document's searchable text per weight (<c>A</c>–<c>D</c>), without the parts or the snippet text.</summary>
public sealed class SearchWeightedText
{
    private readonly string[] _weights;

    internal SearchWeightedText(string[] weights) => _weights = weights;

    /// <summary>The text indexed at <paramref name="weight"/> (<c>A</c>–<c>D</c>), empty when there is none.</summary>
    public string WeightedText(string weight) => weight switch { "A" => _weights[0], "B" => _weights[1], "C" => _weights[2], "D" => _weights[3], _ => "" };

    /// <summary>The non-empty per-weight texts, in weight order.</summary>
    public IReadOnlyList<(string Weight, string Text)> Weighted
    {
        get
        {
            var list = new List<(string Weight, string Text)>(4);
            for (var i = 0; i < _weights.Length; i++)
            {
                if (_weights[i].Length > 0)
                {
                    list.Add((((char)('A' + i)).ToString(), _weights[i]));
                }
            }
            return list;
        }
    }
}

internal sealed class WeightedTextBuilder
{
    private readonly StringBuilder?[] _weights = new StringBuilder?[4];

    public void Add(string weight, string text)
    {
        if (text.Length == 0 || weight is not [var letter] || letter is < 'A' or > 'D')
        {
            return;
        }
        var at = letter - 'A';
        var builder = _weights[at] ??= new StringBuilder();
        if (builder.Length > 0)
        {
            builder.Append(' ');
        }
        builder.Append(text);
    }

    public SearchWeightedText Build() => new([.. _weights.Select(b => b?.ToString() ?? "")]);
}

/// <summary>
/// Everything one pass over a document gives search: its searchable text per weight, the parts vector search makes
/// paragraphs of, the titles of its searchable references, and the text its snippets are excerpted from with its
/// outline. The title is kept beside the parts.
/// </summary>
public sealed class SearchDocumentText
{
    private readonly SearchWeightedText _weighted;

    public SearchDocumentText(string? title, IReadOnlyList<SearchTextPart> parts, SnippetSource source, IReadOnlyList<SearchReference>? references = null,
        IReadOnlyList<ReferencedTitle>? referencedTitles = null)
    {
        Title = title;
        Parts = parts;
        Source = source;
        References = references ?? [];
        var builder = new WeightedTextBuilder();
        if (title is not null)
        {
            builder.Add("A", title);
        }
        foreach (var part in parts)
        {
            builder.Add(part.Weight, part.Text);
        }
        foreach (var referenced in referencedTitles ?? [])
        {
            builder.Add(referenced.Weight, referenced.Title);
        }
        _weighted = builder.Build();
    }

    /// <summary>The document's title (<c>sys.title</c>), as Postgres's <c>-&gt;&gt;</c> reads it.</summary>
    public string? Title { get; }

    /// <summary>The searchable field occurrences in document order.</summary>
    public IReadOnlyList<SearchTextPart> Parts { get; }

    /// <summary>The references of searchable reference fields, in document order: the targets whose published titles are indexed.</summary>
    public IReadOnlyList<SearchReference> References { get; }

    /// <summary>The text snippets are excerpted from, with its outline.</summary>
    public SnippetSource Source { get; }

    /// <summary>The text indexed at <paramref name="weight"/> (<c>A</c>–<c>D</c>), empty when there is none.</summary>
    public string WeightedText(string weight) => _weighted.WeightedText(weight);

    /// <summary>The non-empty per-weight texts, in weight order.</summary>
    public IReadOnlyList<(string Weight, string Text)> Weighted => _weighted.Weighted;

    /// <summary>The same text with the resolved referenced titles added at their weights (never in <see cref="Parts"/> or <see cref="Source"/>).</summary>
    public SearchDocumentText WithReferencedTitles(IReadOnlyList<ReferencedTitle> titles) =>
        new(Title, Parts, Source, References, titles);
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

    /// <summary>How much of the referenced entries' titles one entry's search text holds, in characters (code points), cut in document order.</summary>
    public const int ReferencedTitlesLimit = 10_000;

    /// <summary>The searchable text of a title alone (a synthetic document with no fields).</summary>
    public static SearchWeightedText Title(string? title)
    {
        var weighted = new WeightedTextBuilder();
        if (title is not null)
        {
            weighted.Add("A", title);
        }
        return weighted.Build();
    }

    /// <summary>Reads a stored document once with the entry type's search rules, from the parsed JSON.</summary>
    public static SearchDocumentText Collect(JsonElement document, SearchRules rules, string type)
    {
        ArgumentNullException.ThrowIfNull(rules);
        var title = StringOf(Field(Field(document, "sys"), "title"));
        var root = rules.EntryType(type);
        var parts = new List<SearchTextPart>();
        var references = new List<SearchReference>();
        if (root is { HasSearchable: true } && Field(document, "fields") is { ValueKind: JsonValueKind.Object } fields)
        {
            var walk = new Walk(rules, sections: true, (field, text, richText, nested, section) =>
                parts.Add(new SearchTextPart(field.Key, field.Weight, richText, nested, text, section)), references);
            walk.Set(fields, root, componentDepth: 0, nested: false, context: null);
        }
        return new SearchDocumentText(title, parts, SourceOf(parts, title), references);
    }

    /// <summary>
    /// Reads a document's searchable text per weight only: what indexing a draft searches, without its parts or the
    /// text snippets are excerpted from.
    /// </summary>
    public static SearchWeightedText CollectWeighted(JsonElement document, SearchRules rules, string type) =>
        CollectWeightedWithReferences(document, rules, type).Weighted;

    /// <summary>The weighted text of a document, with the references its searchable reference fields name.</summary>
    public static (SearchWeightedText Weighted, IReadOnlyList<SearchReference> References) CollectWeightedWithReferences(JsonElement document, SearchRules rules, string type)
    {
        ArgumentNullException.ThrowIfNull(rules);
        var title = StringOf(Field(Field(document, "sys"), "title"));
        var root = rules.EntryType(type);
        var weighted = new WeightedTextBuilder();
        var references = new List<SearchReference>();
        if (title is not null)
        {
            weighted.Add("A", title);
        }
        if (root is { HasSearchable: true } && Field(document, "fields") is { ValueKind: JsonValueKind.Object } fields)
        {
            var walk = new Walk(rules, sections: false, (field, text, _, _, _) => weighted.Add(field.Weight, text), references);
            walk.Set(fields, root, componentDepth: 0, nested: false, context: null);
        }
        return (weighted.Build(), references);
    }

    /// <summary>The targets a document's searchable reference fields name, in document order.</summary>
    public static IReadOnlyList<SearchReference> CollectReferences(JsonElement document, SearchRules rules, string type)
    {
        ArgumentNullException.ThrowIfNull(rules);
        var references = new List<SearchReference>();
        var root = rules.EntryType(type);
        if (root is { HasReferences: true } && Field(document, "fields") is { ValueKind: JsonValueKind.Object } fields)
        {
            var walk = new Walk(rules, sections: false, (_, _, _, _, _) => { }, references);
            walk.Set(fields, root, componentDepth: 0, nested: false, context: null);
        }
        return references;
    }

    /// <summary>The weighted text with resolved referenced titles added at their weights.</summary>
    public static SearchWeightedText WithReferencedTitles(SearchWeightedText weighted, IReadOnlyList<ReferencedTitle> titles)
    {
        ArgumentNullException.ThrowIfNull(weighted);
        ArgumentNullException.ThrowIfNull(titles);
        if (titles.Count == 0)
        {
            return weighted;
        }
        var builder = new WeightedTextBuilder();
        foreach (var (weight, text) in weighted.Weighted)
        {
            builder.Add(weight, text);
        }
        foreach (var title in titles)
        {
            builder.Add(title.Weight, title.Title);
        }
        return builder.Build();
    }

    private sealed class Walk(SearchRules rules, bool sections, Action<SearchField, string, bool, bool, SnippetSection?> add, List<SearchReference> references)
    {
        private int _nestedLeft = NestedTextLimit;

        public void Set(JsonElement fields, SearchRuleSet set, int componentDepth, bool nested, SnippetSection? context)
        {
            if (fields.ValueKind != JsonValueKind.Object || !set.HasSearchable)
            {
                return;
            }
            foreach (var rule in set.Rules)
            {
                if (!fields.TryGetProperty(rule.Key, out var value))
                {
                    continue;
                }
                var field = rule.Field;
                var child = rule.Child;
                if (field is { Reference: true })
                {
                    AddReferences(value, field.Weight);
                    continue;
                }
                if (field is { RichText: true })
                {
                    if (value.ValueKind == JsonValueKind.Object)
                    {
                        Rich(value, field.Key, field.Weight, field, child, componentDepth, nested, context);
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
                        if (value.ValueKind == JsonValueKind.Object && rules.Objects.GetValueOrDefault(descendants.Object ?? "") is { HasSearchable: true } target)
                        {
                            Set(value, target, componentDepth, nested: true, context);
                        }
                        break;
                    case SearchChildKind.Objects:
                        if (value.ValueKind == JsonValueKind.Array && rules.Objects.GetValueOrDefault(descendants.Object ?? "") is { HasSearchable: true } itemTarget)
                        {
                            foreach (var item in value.EnumerateArray())
                            {
                                if (item.ValueKind == JsonValueKind.Object && Field(item, "fields") is { ValueKind: JsonValueKind.Object } itemFields)
                                {
                                    Set(itemFields, itemTarget, componentDepth, nested: true, context);
                                }
                            }
                        }
                        break;
                    case SearchChildKind.Component:
                        if (value.ValueKind == JsonValueKind.Object)
                        {
                            VisitComponent(value, descendants, componentDepth, nested: true, context);
                        }
                        break;
                    case SearchChildKind.Components:
                        if (value.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var item in value.EnumerateArray())
                            {
                                if (item.ValueKind == JsonValueKind.Object)
                                {
                                    VisitComponent(item, descendants, componentDepth, nested: true, context);
                                }
                            }
                        }
                        break;
                    case SearchChildKind.RichText:
                        if (value.ValueKind == JsonValueKind.Object)
                        {
                            Rich(value, rule.Key, weight: null, field: null, descendants, componentDepth, nested, context);
                        }
                        break;
                }
            }
        }

        private void VisitComponent(JsonElement component, SearchChild child, int componentDepth, bool nested, SnippetSection? context)
        {
            if (componentDepth >= ValueNormalizer.MaxComponentDepth || IsShared(component))
            {
                return;
            }
            if (Text(Field(component, "type")) is not { } typeKey || !child.ComponentSet.Contains(typeKey))
            {
                return;
            }
            if (rules.Components.GetValueOrDefault(typeKey) is not { HasSearchable: true } target)
            {
                return;
            }
            if (Field(component, "fields") is { ValueKind: JsonValueKind.Object } fields)
            {
                Set(fields, target, componentDepth + 1, nested, context);
            }
        }

        private void Rich(JsonElement document, string fieldKey, string? weight, SearchField? field, SearchChild? child, int componentDepth, bool nested, SnippetSection? inherited)
        {
            var componentDepthForChildren = componentDepth;
            if (Field(document, "content") is not { ValueKind: JsonValueKind.Array } root)
            {
                return;
            }
            var componentTypes = child is { Kind: SearchChildKind.RichText } ? child.ComponentSet : null;
            var current = inherited;
            var headingIndex = -1;

            void Visit(JsonElement node, SnippetSection? under)
            {
                if (node.ValueKind != JsonValueKind.Object)
                {
                    return;
                }
                if (Text(Field(node, "type")) == "component")
                {
                    if (componentTypes is null || componentDepthForChildren >= ValueNormalizer.MaxComponentDepth)
                    {
                        return;
                    }
                    if (Field(node, "attrs") is not { ValueKind: JsonValueKind.Object } attrs || IsShared(attrs))
                    {
                        return;
                    }
                    if (Text(Field(attrs, "componentType")) is not { } typeKey || !componentTypes.Contains(typeKey))
                    {
                        return;
                    }
                    if (rules.Components.GetValueOrDefault(typeKey) is { HasSearchable: true } target && Field(attrs, "fields") is { ValueKind: JsonValueKind.Object } fields)
                    {
                        Set(fields, target, componentDepthForChildren + 1, nested: true, under);
                    }
                    return;
                }
                if (weight is not null && Field(node, "content") is { ValueKind: JsonValueKind.Array } content && HasText(content) && BlockOf(content) is { } block)
                {
                    Add(field ?? new SearchField(fieldKey, weight, true), block, richText: true, nested, under);
                }
                if (Field(node, "content") is { ValueKind: JsonValueKind.Array } children)
                {
                    foreach (var childNode in children.EnumerateArray())
                    {
                        if (childNode.ValueKind == JsonValueKind.Object)
                        {
                            Visit(childNode, under);
                        }
                    }
                }
            }

            foreach (var node in root.EnumerateArray())
            {
                if (node.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }
                if (sections && Text(Field(node, "type")) == "heading")
                {
                    headingIndex++;
                    current = Heading(fieldKey, headingIndex, node);
                }
                Visit(node, current);
            }
        }

        private void AddReferences(JsonElement value, string weight)
        {
            if (value.ValueKind == JsonValueKind.Object)
            {
                if (TargetId(value) is { } id)
                {
                    references.Add(new SearchReference(id, weight));
                }
            }
            else if (value.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in value.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object && TargetId(item) is { } id)
                    {
                        references.Add(new SearchReference(id, weight));
                    }
                }
            }
        }

        private static Guid? TargetId(JsonElement reference) =>
            reference.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String && Guid.TryParse(id.GetString(), out var parsed) ? parsed : null;

        private void Emit(SearchField field, JsonElement value, bool richText, bool nested, SnippetSection? section)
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
            add(field, text, richText, nested, section);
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

    private static bool HasText(JsonElement children)
    {
        foreach (var child in children.EnumerateArray())
        {
            if (child.ValueKind == JsonValueKind.Object && Text(Field(child, "type")) == "text")
            {
                return true;
            }
        }
        return false;
    }

    private static string? BlockOf(JsonElement children)
    {
        StringBuilder? block = null;
        foreach (var child in children.EnumerateArray())
        {
            if (child.ValueKind != JsonValueKind.Object)
            {
                continue;
            }
            var type = Text(Field(child, "type"));
            if (type == "text")
            {
                if (StringOf(Field(child, "text")) is { } text)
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

    private static SnippetSection Heading(string field, int index, JsonElement node)
    {
        var text = new StringBuilder();
        if (Field(node, "content") is { ValueKind: JsonValueKind.Array } inline)
        {
            foreach (var entry in inline.EnumerateArray())
            {
                if (text.Length > SearchSections.HeadingLength)
                {
                    break;
                }
                if (entry.ValueKind == JsonValueKind.Object && StringOf(Field(entry, "text")) is { } textPart)
                {
                    text.Append(textPart);
                }
            }
        }
        if (text.Length > SearchSections.HeadingLength)
        {
            text.Length = char.IsHighSurrogate(text[SearchSections.HeadingLength - 1]) ? SearchSections.HeadingLength - 1 : SearchSections.HeadingLength;
        }
        var level = 1;
        if (Field(node, "attrs") is { ValueKind: JsonValueKind.Object } attrs)
        {
            if (attrs.TryGetProperty("level", out var levelValue) && levelValue.ValueKind == JsonValueKind.Number && levelValue.TryGetInt32(out var number))
            {
                level = number;
            }
            if (Text(Field(attrs, "id")) is { Length: > 0 and <= SearchSections.HeadingLength } anchor)
            {
                return new SnippetSection(field, index, text.ToString(), level, anchor);
            }
        }
        return new SnippetSection(field, index, text.ToString(), level, null);
    }

    private static JsonElement Field(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var value) ? value : default;

    private static bool IsShared(JsonElement item) =>
        Field(item, "ref").ValueKind != JsonValueKind.Undefined
        || (Field(item, "sys") is { ValueKind: JsonValueKind.Object } sys && Field(sys, "ref").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null));

    private static string? Text(JsonElement node) => node.ValueKind == JsonValueKind.String ? node.GetString() : null;

    /// <summary>A JSON value as Postgres' <c>-&gt;&gt;</c> reads it: a string as itself, null as null, anything else as its JSON text.</summary>
    public static string? StringOf(JsonElement node) => node.ValueKind switch
    {
        JsonValueKind.Undefined or JsonValueKind.Null => null,
        JsonValueKind.String => node.GetString(),
        _ => Compact(node),
    };

    private static string Compact(JsonElement node)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            node.WriteTo(writer);
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>The plain-text value a searchable field contributes, or null when it has none (the same rule as a top-level field).</summary>
    public static string? PlainText(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Undefined or JsonValueKind.Null => null,
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Object or JsonValueKind.Array => null,
        _ => Compact(value),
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

    internal static int CodePoints(string text)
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
