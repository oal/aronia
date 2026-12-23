using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Reading;

namespace Aronia.Query;

/// <summary>
/// The text a document's search snippets are excerpted from, and where in the document a snippet comes from
/// (docs/spec/06-api.md#search): the heading above the snippet's first match, so a result can link to the part of the page
/// that matched. The text is the document's <c>[Searchable]</c> fields in order, rich text as its text blocks joined by a
/// space. The search indexer keeps it with the search document, with its outline: which heading each part of it is under.
/// Postgres builds the same text in SQL (<c>SearchSql.SnippetText</c>) for a document whose text isn't kept, as a preview
/// stack's drafts: a change to one is a change to both, and raises <see cref="Version"/>.
/// </summary>
public static class SearchSections
{
    /// <summary>What <c>ts_headline</c> puts between fragments (<c>SearchSql</c>'s <c>FragmentDelimiter</c>).</summary>
    public const string FragmentDelimiter = " … ";

    /// <summary>How much of the text before a match is looked for with it when its whole fragment isn't found.</summary>
    private const int Context = 40;

    /// <summary>How much of a document's searchable text a snippet is excerpted from, in characters (<c>SearchSql.SnippetSourceLength</c>).</summary>
    public const int SourceLength = 20_000;

    /// <summary>How much of a heading's text a section names, in characters; an anchor longer than that is left out (cut, it would lead nowhere).</summary>
    public const int HeadingLength = 1000;

    /// <summary>
    /// How deep a stored document is read: as deep as <see cref="Utf8JsonWriter"/> writes one, so the indexer reads
    /// whatever Aronia wrote. The reader's own default is 64, which components inside each other can pass.
    /// </summary>
    public static readonly JsonDocumentOptions Stored = new() { MaxDepth = 1000 };

    /// <summary>
    /// The version of the text and its outline. It is part of <see cref="Stamp"/>, so what an earlier one made isn't read; a
    /// change needs the search documents built again as well (a migration that forgets <c>search.fts</c>; SQLite's
    /// <c>SearchText.Version</c>), or snippets are worked out from the documents from then on.
    /// </summary>
    private const string Version = "1";

    /// <summary>
    /// What a kept text was made by: this version, and each type's searchable fields. A reader uses one only with its own stamp,
    /// so a field that isn't searched any more (it was given a visibility, say) isn't excerpted from a text made before.
    /// </summary>
    public static string Stamp(IReadOnlyDictionary<string, IReadOnlyList<SearchField>> fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
        var made = new StringBuilder(Version);
        foreach (var (type, list) in fields.OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            made.Append('\n').Append(type);
            foreach (var field in list)
            {
                made.Append(' ').Append(field.PathSignature()).Append(field.RichText ? "*" : "");
            }
        }
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(made.ToString())))[..16];
    }

    /// <summary>The text of a stored document that its snippets are excerpted from: its title when its searchable fields are empty.</summary>
    /// <param name="documentJson">The stored document, with at least <c>sys</c> and the searchable fields.</param>
    /// <param name="fields">The searchable fields of the document's type, in order.</param>
    public static SnippetSource SourceOf(string documentJson, IReadOnlyList<SearchField> fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
        using var document = JsonDocument.Parse(documentJson, Stored);
        return SourceOf(document.RootElement, fields);
    }

    /// <summary>
    /// The section of the snippet's first match, <c>{ field, index, heading, level, id }</c>: the rich text field's key, the
    /// heading's position among the field's top-level headings (0 first), its text, its level and its <c>attrs.id</c> when
    /// it has one. Null when the snippet has no match, the match is in a field that isn't rich text or above the field's
    /// first heading, or the snippet can't be placed in the text for certain.
    /// </summary>
    /// <param name="source">The text the snippet was excerpted from.</param>
    /// <param name="snippet">The snippet as the Query API returns it (<see cref="SearchSnippets.ToJson"/>).</param>
    /// <param name="tags">
    /// What the text-search parser read as tags in the text, in order (<see cref="DocumentHit.SnippetTags"/>): <c>ts_headline</c>
    /// gives each back as a space.
    /// </param>
    public static JsonObject? Find(SnippetSource source, JsonObject snippet, IReadOnlyList<string> tags)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(snippet);
        ArgumentNullException.ThrowIfNull(tags);
        if (source.Outline.Count == 0 || snippet["matches"] is not JsonArray { Count: > 0 } matches || matches[0] is not JsonObject first || (string?)snippet["text"] is not { } text)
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
        var fragmentStart = start < FragmentDelimiter.Length ? 0 : text.LastIndexOf(FragmentDelimiter, start - 1, StringComparison.Ordinal) is var d and >= 0 ? d + FragmentDelimiter.Length : 0;
        var fragmentEnd = text.IndexOf(FragmentDelimiter, end, StringComparison.Ordinal) is var f and >= 0 ? f : text.Length;
        // The text as ts_headline gives it back (each tag a space), and where each of its characters is in the source.
        var (seen, removed) = AsHeadlined(source.Text, tags);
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
                var at = found + (start - tries[i].From);
                offset = at + removed.Where(r => r.At < at).Sum(r => r.Length);
            }
        }
        if (offset is not { } position || source.Outline.LastOrDefault(m => m.Start <= position)?.Section is not { } under)
        {
            return null;
        }
        var section = new JsonObject { ["field"] = under.Field, ["index"] = under.Index, ["heading"] = under.Heading, ["level"] = under.Level };
        // The anchor a heading is given where it names one (renderers use it before one made from the text).
        if (under.Id is not null)
        {
            section["id"] = under.Id;
        }
        return section;
    }

    /// <inheritdoc cref="SourceOf(string, IReadOnlyList{SearchField})"/>
    /// <remarks>
    /// Read without building the document into nodes: it can be megabytes of rich text. Text blocks are the nodes with a text
    /// node among their children, in the order Postgres' <c>$.**</c> visits them (document order, an object's keys as jsonb orders them).
    /// </remarks>
    private static SnippetSource SourceOf(JsonElement document, IReadOnlyList<SearchField> fields)
    {
        var values = Property(document, "fields") is { ValueKind: JsonValueKind.Object } v ? v : (JsonElement?)null;
        var text = new StringBuilder();
        var outline = new List<SnippetMark>();
        var found = new List<(int Top, string Text)>();
        var any = false;
        // Parts are joined by a space, empty ones too, as concat_ws and string_agg join them.
        void Append(string part)
        {
            if (any)
            {
                text.Append(' ');
            }
            any = true;
            text.Append(part);
        }
        // What follows here is under this heading, or under none.
        void Mark(SnippetSection? section)
        {
            if ((outline.Count == 0 ? null : outline[^1].Section) != section)
            {
                outline.Add(new SnippetMark(text.Length + (any ? 1 : 0), section));
            }
        }
        void Rich(JsonElement? value, string fieldKey, SnippetSection? inherited)
        {
            found.Clear();
            var room = Enough - text.Length;
            Walk(value, -1, depth: 0, found, ref room);
            using var headings = Headings(fieldKey, value).GetEnumerator();
            var more = headings.MoveNext();
            var under = inherited;
            foreach (var (top, block) in found)
            {
                for (; more && headings.Current.Top <= top; more = headings.MoveNext())
                {
                    under = headings.Current.Section;
                }
                Mark(under);
                Append(block);
            }
        }
        foreach (var field in fields)
        {
            if (text.Length >= Enough)
            {
                // The rest is past what is excerpted from.
                break;
            }
            if (!field.Nested)
            {
                var value = values is { } set ? Property(set, field.Key) : null;
                Mark(null);
                if (!field.RichText)
                {
                    if (value is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Object or JsonValueKind.Array) } plain)
                    {
                        Append(Clean(plain.ValueKind == JsonValueKind.String ? plain.GetString()! : JsonText(plain)));
                    }
                    continue;
                }
                Rich(value, field.Key, inherited: null);
                continue;
            }
            if (values is not { } nested)
            {
                continue;
            }
            foreach (var (match, context) in Resolve(nested, field))
            {
                if (!field.RichText)
                {
                    if (match is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Object or JsonValueKind.Array) } plain)
                    {
                        Mark(context);
                        Append(Clean(plain.ValueKind == JsonValueKind.String ? plain.GetString()! : JsonText(plain)));
                    }
                }
                else if (match is { ValueKind: JsonValueKind.Object } doc)
                {
                    Rich(doc, field.Key, context);
                }
            }
        }
        if (text.Length == 0)
        {
            // The title is under no heading.
            outline.Clear();
            text.Append(Clean(StringOf(Property(document, "sys") is { ValueKind: JsonValueKind.Object } sys ? Property(sys, "title") : null) ?? ""));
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
        text.Length = length;
        outline.RemoveAll(m => m.Start >= length);
        return new SnippetSource(text.ToString(), outline);
    }

    /// <summary>
    /// The values a nested search field has in a document's fields, each with the heading it is under when its path goes
    /// through a rich-text component (the nearest heading above that component node, or the one above that).
    /// </summary>
    private static List<(JsonElement? Value, SnippetSection? Context)> Resolve(JsonElement fields, SearchField field)
    {
        var results = new List<(JsonElement?, SnippetSection?)>();
        WalkPath(fields, field.Path!, 0, null, lastKey: null, results);
        return results;

        void WalkPath(JsonElement node, IReadOnlyList<SearchStep> path, int index, SnippetSection? context, string? lastKey, List<(JsonElement?, SnippetSection?)> foundIn)
        {
            var step = path[index];
            var last = index == path.Count - 1;
            switch (step.Kind)
            {
                case SearchStepKind.Key:
                    if (node.ValueKind == JsonValueKind.Object && step.Key is { } key && node.TryGetProperty(key, out var value))
                    {
                        if (last)
                        {
                            foundIn.Add((value, context));
                        }
                        else
                        {
                            WalkPath(value, path, index + 1, context, key, foundIn);
                        }
                    }
                    break;
                case SearchStepKind.Items:
                    if (node.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in node.EnumerateArray())
                        {
                            WalkPath(item, path, index + 1, context, lastKey, foundIn);
                        }
                    }
                    break;
                case SearchStepKind.ObjectFields:
                    if (node.ValueKind == JsonValueKind.Object && Property(node, "fields") is { ValueKind: JsonValueKind.Object } objectFields)
                    {
                        WalkPath(objectFields, path, index + 1, context, lastKey, foundIn);
                    }
                    break;
                case SearchStepKind.Component:
                    if (node.ValueKind == JsonValueKind.Object && !IsShared(node) && StringOf(Property(node, "type")) == step.Key
                        && Property(node, "fields") is { ValueKind: JsonValueKind.Object } componentFields)
                    {
                        WalkPath(componentFields, path, index + 1, context, lastKey, foundIn);
                    }
                    break;
                case SearchStepKind.RichTextComponent:
                    if (node.ValueKind == JsonValueKind.Object && Property(node, "content") is { ValueKind: JsonValueKind.Array } content)
                    {
                        var headings = Headings(lastKey ?? field.Key, node).ToList();
                        var position = -1;
                        foreach (var item in content.EnumerateArray())
                        {
                            position++;
                            if (item.ValueKind != JsonValueKind.Object || StringOf(Property(item, "type")) != "component"
                                || Property(item, "attrs") is not { ValueKind: JsonValueKind.Object } attrs
                                || IsShared(attrs) || StringOf(Property(attrs, "componentType")) != step.Key
                                || Property(attrs, "fields") is not { ValueKind: JsonValueKind.Object } attrsFields)
                            {
                                continue;
                            }
                            var section = context;
                            foreach (var heading in headings)
                            {
                                if (heading.Top <= position)
                                {
                                    section = heading.Section;
                                }
                                else
                                {
                                    break;
                                }
                            }
                            WalkPath(attrsFields, path, index + 1, section, lastKey, foundIn);
                        }
                    }
                    break;
            }
        }
    }

    private static bool IsShared(JsonElement item) =>
        Property(item, "ref") is not null || (Property(item, "sys") is { ValueKind: JsonValueKind.Object } sys && Property(sys, "ref") is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) });

    /// <summary>The top-level headings of a rich text field's document, with where in its <c>content</c> each is.</summary>
    private static IEnumerable<(int Top, SnippetSection Section)> Headings(string field, JsonElement? document)
    {
        if (document is not { ValueKind: JsonValueKind.Object } doc || Property(doc, "content") is not { ValueKind: JsonValueKind.Array } content)
        {
            yield break;
        }
        var (top, index) = (-1, -1);
        foreach (var node in content.EnumerateArray())
        {
            top++;
            if (node.ValueKind != JsonValueKind.Object || StringOf(Property(node, "type")) != "heading")
            {
                continue;
            }
            index++;
            var text = new StringBuilder();
            if (Property(node, "content") is { ValueKind: JsonValueKind.Array } inline)
            {
                foreach (var n in inline.EnumerateArray())
                {
                    if (text.Length > HeadingLength)
                    {
                        break;
                    }
                    if (n.ValueKind == JsonValueKind.Object)
                    {
                        text.Append(StringOf(Property(n, "text")));
                    }
                }
            }
            if (text.Length > HeadingLength)
            {
                text.Length = char.IsHighSurrogate(text[HeadingLength - 1]) ? HeadingLength - 1 : HeadingLength;
            }
            var attrs = Property(node, "attrs") is { ValueKind: JsonValueKind.Object } a ? a : (JsonElement?)null;
            yield return (top, new SnippetSection(field, index, text.ToString(),
                attrs is { } la && Property(la, "level") is { ValueKind: JsonValueKind.Number } level && level.TryGetInt32(out var l) ? l : 1,
                attrs is { } ia && Property(ia, "id") is { ValueKind: JsonValueKind.String } id && id.GetString() is { Length: > 0 and <= HeadingLength } anchor ? anchor : null));
        }
    }

    /// <summary>
    /// How much of the text is built before the rest is left out: <see cref="SourceLength"/> code points are at most twice as
    /// many characters, and what is cut at that length is the same with or without what comes after it.
    /// </summary>
    private const int Enough = 2 * SourceLength + 2;

    /// <summary>
    /// The text with each tag as a space, and how much shorter it is after each of them. The tags are the parser's, in order,
    /// so each is the next place its text is found.
    /// </summary>
    private static (string Text, List<(int At, int Length)> Removed) AsHeadlined(string source, IReadOnlyList<string> tags)
    {
        var removed = new List<(int At, int Length)>();
        if (tags.Count == 0)
        {
            return (source, removed);
        }
        var text = new StringBuilder(source.Length);
        var at = 0;
        foreach (var tag in tags)
        {
            var found = tag.Length == 0 ? -1 : source.IndexOf(tag, at, StringComparison.Ordinal);
            if (found < 0)
            {
                continue;
            }
            text.Append(source, at, found - at);
            removed.Add((text.Length, tag.Length - 1));
            text.Append(' ');
            at = found + tag.Length;
        }
        text.Append(source, at, source.Length - at);
        return (text.ToString(), removed);
    }

    /// <summary>A JSON value as Postgres's <c>-&gt;&gt;</c> reads it: a string as itself, null as null, anything else as its JSON text.</summary>
    private static string? StringOf(JsonElement? node) => node switch
    {
        null => null,
        { ValueKind: JsonValueKind.String } value => value.GetString(),
        { ValueKind: JsonValueKind.Null } => null,
        { } value => JsonText(value),
    };

    /// <summary>A value's JSON text as <see cref="JsonNode.ToJsonString"/> writes it (rare here: a value that should be a string isn't).</summary>
    private static string JsonText(JsonElement value) => JsonNode.Parse(value.GetRawText(), documentOptions: Stored)!.ToJsonString();

    /// <summary>A property of an object, as <see cref="JsonObject"/>'s indexer finds it; null when it has none.</summary>
    private static JsonElement? Property(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) ? value : null;

    /// <summary>Whether a node's children hold a text node.</summary>
    private static bool HasText(JsonElement children)
    {
        foreach (var child in children.EnumerateArray())
        {
            if (IsText(child))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Whether the node is a text node: <c>type</c> the string <c>"text"</c> (what jsonpath's <c>@.type == "text"</c> matches).</summary>
    private static bool IsText(JsonElement node) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.ValueEquals("text");

    /// <summary>The text without the characters storage marks matches with (removed before excerpting).</summary>
    private static string Clean(string value) => value.Replace(SearchSnippets.Start.ToString(), "", StringComparison.Ordinal).Replace(SearchSnippets.Stop.ToString(), "", StringComparison.Ordinal);

    /// <summary>A depth below any top-level node.</summary>
    private const int Deep = 3;

    /// <param name="node">A node of the rich text document.</param>
    /// <param name="top">The top-level node (an index into the document's <c>content</c>) the node is in; -1 for the document.</param>
    /// <param name="depth">0 for the document, 1 for its <c>content</c> array, 2 for a top-level node.</param>
    /// <param name="room">How many more characters are wanted (each block counts one more, for the space after it); the walk stops when none are.</param>
    private static void Walk(JsonElement? node, int top, int depth, List<(int Top, string Text)> found, ref int room)
    {
        if (room <= 0 || node is not { } element)
        {
            return;
        }
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                if (Property(element, "content") is { ValueKind: JsonValueKind.Array } children && HasText(children))
                {
                    StringBuilder? block = null;
                    foreach (var child in children.EnumerateArray())
                    {
                        // A type that isn't a string is never "text" or "hardBreak" (its JSON text isn't either).
                        if (Property(child, "type") is { ValueKind: JsonValueKind.String } type)
                        {
                            if (type.ValueEquals("text"))
                            {
                                if (StringOf(Property(child, "text")) is { } text)
                                {
                                    (block ??= new StringBuilder()).Append(text);
                                }
                            }
                            else if (type.ValueEquals("hardBreak"))
                            {
                                (block ??= new StringBuilder()).Append(' ');
                            }
                        }
                    }
                    if (block is not null)
                    {
                        var cleaned = Clean(block.ToString());
                        found.Add((top, cleaned));
                        room -= cleaned.Length + 1;
                    }
                }
                foreach (var property in InJsonbOrder(element))
                {
                    if (room <= 0)
                    {
                        return;
                    }
                    // Only the document's content array holds the top-level nodes.
                    Walk(property.Value, top, depth == 0 ? (property.NameEquals("content") ? 1 : Deep) : depth + 1, found, ref room);
                }
                break;
            case JsonValueKind.Array:
                var i = 0;
                foreach (var item in element.EnumerateArray())
                {
                    if (room <= 0)
                    {
                        return;
                    }
                    Walk(item, depth == 1 ? i : top, depth + 1, found, ref room);
                    i++;
                }
                break;
        }
    }

    /// <summary>
    /// An object's properties in the order jsonb keeps them (shorter keys first, then by their characters), as Postgres's
    /// <c>$.**</c> visits them. Text from jsonb has them in that order already, so they are sorted only when they aren't.
    /// </summary>
    private static IEnumerable<JsonProperty> InJsonbOrder(JsonElement obj)
    {
        string? previous = null;
        var ordered = true;
        foreach (var property in obj.EnumerateObject())
        {
            var name = property.Name;
            if (previous is not null && JsonbOrder(previous, name) > 0)
            {
                ordered = false;
                break;
            }
            previous = name;
        }
        return ordered ? obj.EnumerateObject() : obj.EnumerateObject().OrderBy(p => Encoding.UTF8.GetByteCount(p.Name)).ThenBy(p => p.Name, StringComparer.Ordinal);
    }

    private static int JsonbOrder(string a, string b) =>
        Encoding.UTF8.GetByteCount(a).CompareTo(Encoding.UTF8.GetByteCount(b)) is var c and not 0 ? c : StringComparer.Ordinal.Compare(a, b);
}

/// <summary>The text a document's search snippets are excerpted from, and its outline (<see cref="SearchSections"/>).</summary>
/// <param name="Text">The first <see cref="SearchSections.SourceLength"/> characters of the document's searchable text.</param>
/// <param name="Outline">Where in the text another heading begins to count, in order; empty when no text is under a heading.</param>
public sealed record SnippetSource(string Text, IReadOnlyList<SnippetMark> Outline)
{
    /// <summary>The outline of a text without headings, as stored.</summary>
    public const string NoOutline = "[]";

    /// <summary>The outline as the search indexer stores it: <c>[[0, field, index, heading, level, id], [812]]</c>, with nothing after the position where there is no heading.</summary>
    public string OutlineJson()
    {
        if (Outline.Count == 0)
        {
            return NoOutline;
        }
        var marks = new JsonArray();
        foreach (var (start, section) in Outline)
        {
            var mark = new JsonArray(start);
            if (section is not null)
            {
                mark.Add((JsonNode)section.Field);
                mark.Add((JsonNode)section.Index);
                mark.Add((JsonNode)section.Heading);
                mark.Add((JsonNode)section.Level);
                if (section.Id is not null)
                {
                    mark.Add((JsonNode)section.Id);
                }
            }
            marks.Add((JsonNode)mark);
        }
        return marks.ToJsonString();
    }

    /// <summary>A stored text with its outline.</summary>
    public static SnippetSource Stored(string text, string outlineJson)
    {
        if (outlineJson == NoOutline)
        {
            return new SnippetSource(text, []);
        }
        using var outline = JsonDocument.Parse(outlineJson);
        return new SnippetSource(text, [.. outline.RootElement.EnumerateArray().Select(m => new SnippetMark(m[0].GetInt32(), m.GetArrayLength() == 1 ? null
            : new SnippetSection(m[1].GetString()!, m[2].GetInt32(), m[3].GetString()!, m[4].GetInt32(), m.GetArrayLength() > 5 ? m[5].GetString() : null)))]);
    }
}

/// <summary>A place in a snippet source from which another heading counts, or none.</summary>
public sealed record SnippetMark(int Start, SnippetSection? Section);
