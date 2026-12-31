using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Json;
using Aronia.Reading;

namespace Aronia.Query;

/// <summary>
/// The text a document's search snippets are excerpted from, and its outline: the heading above each part, so a result
/// can link to the part of the page that matched (docs/spec/06-api.md#preview-stacks-batch-and-search). A snippet is excerpted from the first
/// <see cref="SourceLength"/> characters of a document's searchable text, which is built by <see cref="SearchTexts"/> in one
/// pass. The indexer keeps the result with the search document; a document without a kept text is read in process instead.
/// </summary>
public static class SearchSections
{
    /// <summary>What <c>ts_headline</c> puts between fragments (<c>SearchSql</c>'s <c>FragmentDelimiter</c>).</summary>
    public const string FragmentDelimiter = " … ";

    /// <summary>How much of the text before a match is looked for with it when its whole fragment isn't found.</summary>
    private const int Context = 40;

    /// <summary>How much of a document's searchable text a snippet is excerpted from, in characters.</summary>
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
    private const string Version = "2";

    /// <summary>
    /// What a kept text was made by: this version, and each type's searchable fields and how they reach them. A reader uses
    /// one only with its own stamp, so a field that isn't searched any more (it was given a visibility, say) isn't excerpted
    /// from a text made before; and the search indexer rebuilds when the stamp changes.
    /// </summary>
    public static string Stamp(SearchRules rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        return Stamps.GetValue(rules, MakeStamp);
    }

    /// <summary>Rules never change once they are made (<see cref="SearchRules.Build"/> keeps a schema's), so each has its stamp worked out once.</summary>
    private static readonly ConditionalWeakTable<SearchRules, string> Stamps = new();

    private static string MakeStamp(SearchRules rules)
    {
        var made = new StringBuilder(Version);
        var seen = new Dictionary<SearchRuleSet, int>();
        var ids = 0;
        foreach (var (type, root) in rules.EntryTypes.OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            made.Append('\n').Append(type);
            Write(root);
        }
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(made.ToString())))[..16];

        void Write(SearchRuleSet set)
        {
            if (seen.TryGetValue(set, out var id))
            {
                made.Append(" @").Append(id);
                return;
            }
            seen[set] = ++ids;
            made.Append(" {");
            foreach (var rule in set.Rules)
            {
                if (rule.Field is { } field)
                {
                    made.Append(' ').Append(field.Key).Append(field.RichText ? "*" : field.Reference ? "!" : "");
                }
                if (rule.Child is { } child && rules.Targets(child).Any(t => t.HasSearchable))
                {
                    made.Append(" [").Append(child.Key).Append(':').Append(child.Kind);
                    if (child.Object is not null)
                    {
                        made.Append(' ').Append(child.Object);
                    }
                    if (child.Components is not null)
                    {
                        made.Append(' ').AppendJoin(',', child.Components);
                    }
                    made.Append(']');
                    foreach (var target in rules.Targets(child).Where(t => t.HasSearchable))
                    {
                        Write(target);
                    }
                }
            }
            made.Append(" }");
        }
    }

    /// <summary>Compatibility overload for top-level fields only.</summary>
    public static string Stamp(IReadOnlyDictionary<string, IReadOnlyList<SearchField>> fields) => Stamp(SearchRules.FromFields(fields));

    /// <summary>The text of a stored document that its snippets are excerpted from: its title when its searchable fields are empty.</summary>
    /// <param name="documentJson">The stored document, with at least <c>sys</c> and the searchable fields.</param>
    /// <param name="fields">The search rules of the schema.</param>
    /// <param name="type">The document's entry type.</param>
    public static SnippetSource SourceOf(string documentJson, SearchRules fields, string type)
    {
        ArgumentNullException.ThrowIfNull(fields);
        try
        {
            using var parsed = JsonDocument.Parse(documentJson, Stored);
            return SearchTexts.Collect(parsed.RootElement, fields, type).Source;
        }
        catch (JsonException)
        {
            // Deeper than Aronia writes one: no text rather than a failed search.
            return new SnippetSource("", []);
        }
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
        // The text as ts_headline gives it back (each tag a space). A rented buffer holds it while it is searched, so a
        // hit doesn't allocate a copy of the source text.
        var rented = tags.Count == 0 ? null : ArrayPool<char>.Shared.Rent(source.Text.Length);
        var seen = rented is null ? source.Text.AsSpan() : AsHeadlined(source.Text, tags, rented);
        try
        {
            int? offset = null;
            // The match with its whole fragment, with some text before it, or alone; the shorter ones only where they are once
            // in the text, since a match found elsewhere would name the wrong section. A whole fragment that is in the text more
            // than once is taken where it is first: ts_headline prefers the earliest of fragments that score the same.
            var tries = new[] { (From: fragmentStart, To: fragmentEnd), (From: Math.Max(fragmentStart, start - Context), To: end), (From: start, To: end) }.Distinct().ToList();
            for (var i = 0; i < tries.Count && offset is null; i++)
            {
                var needle = text.AsSpan(tries[i].From, tries[i].To - tries[i].From);
                var found = seen.IndexOf(needle, StringComparison.Ordinal);
                if (found >= 0 && (i == 0 || seen[(found + 1)..].IndexOf(needle, StringComparison.Ordinal) < 0))
                {
                    var at = found + (start - tries[i].From);
                    offset = tags.Count == 0 ? at : SourceIndexAt(source.Text, tags, at);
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
        finally
        {
            if (rented is not null)
            {
                ArrayPool<char>.Shared.Return(rented);
            }
        }
    }

    /// <summary>
    /// Fills <paramref name="into"/> with the text with each tag as a space. The tags are the parser's, in order, so each is
    /// the next place its text is found.
    /// </summary>
    private static ReadOnlySpan<char> AsHeadlined(string source, IReadOnlyList<string> tags, char[] into)
    {
        var at = 0;
        var length = 0;
        foreach (var tag in tags)
        {
            var found = tag.Length == 0 ? -1 : source.IndexOf(tag, at, StringComparison.Ordinal);
            if (found < 0)
            {
                continue;
            }
            source.AsSpan(at, found - at).CopyTo(into.AsSpan(length));
            length += found - at;
            into[length++] = ' ';
            at = found + tag.Length;
        }
        source.AsSpan(at, source.Length - at).CopyTo(into.AsSpan(length));
        length += source.Length - at;
        return into.AsSpan(0, length);
    }

    /// <summary>
    /// Where a position in the text with each tag as one space is in the source: a position inside or after a tag moves by
    /// the characters the tag lost, and the space itself is the tag's first character (as it was counted before).
    /// </summary>
    private static int SourceIndexAt(string source, IReadOnlyList<string> tags, int index)
    {
        var sourceAt = 0;
        var headlinedAt = 0;
        foreach (var tag in tags)
        {
            var found = tag.Length == 0 ? -1 : source.IndexOf(tag, sourceAt, StringComparison.Ordinal);
            if (found < 0)
            {
                continue;
            }
            var kept = found - sourceAt;
            if (index < headlinedAt + kept)
            {
                return sourceAt + (index - headlinedAt);
            }
            headlinedAt += kept;
            if (index == headlinedAt)
            {
                return found;
            }
            headlinedAt++;
            sourceAt = found + tag.Length;
        }
        return sourceAt + (index - headlinedAt);
    }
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
        using var outline = JsonDocument.Parse(outlineJson, StoredJson.Options);
        return new SnippetSource(text, [.. outline.RootElement.EnumerateArray().Select(m => new SnippetMark(m[0].GetInt32(), m.GetArrayLength() == 1 ? null
            : new SnippetSection(m[1].GetString()!, m[2].GetInt32(), m[3].GetString()!, m[4].GetInt32(), m.GetArrayLength() > 5 ? m[5].GetString() : null)))]);
    }
}

/// <summary>A place in a snippet source from which another heading counts, or none.</summary>
public sealed record SnippetMark(int Start, SnippetSection? Section);
