using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Operations.Entries;
using Aronia.Reading;
using Aronia.Schema;

namespace Aronia.Operations.Comments;

/// <summary>The text comments are about (docs/spec/15-comments.md#what-a-comment-is): a field's plain text, and whether a quote is still in it.</summary>
internal static class CommentText
{
    /// <summary>How much of the text around a quote is compared: an edit further away says nothing about the words.</summary>
    private const int Near = 20;

    /// <summary>What is wrong with a text someone wrote, or null.</summary>
    public static string? Refusal(string text) =>
        string.IsNullOrWhiteSpace(Stega.Clean(text)) ? "can't be empty"
        : text.Contains('\0', StringComparison.Ordinal) ? "can't contain the NUL character (U+0000)"
        : null;

    /// <summary>Whether a field can hold words to quote: text, rich text, or a list of text.</summary>
    public static bool Holds(FieldSchema field) => field.Kind is FieldKind.Text or FieldKind.RichText || (field.Kind == FieldKind.List && field.Item is { Kind: FieldKind.Text });

    /// <summary>
    /// Whether what the anchor names is gone from the entry as loaded: its path leads to nothing, its language has no variant to hold the
    /// field, or the quote isn't in the field's text. An anchor without a path names no text, so none of it can change.
    /// </summary>
    public static bool Changed(LoadedEntry entry, string? locale, string? path, string? quote, string? before, string? after, Func<string?, JsonObject> fields)
    {
        if (path is null)
        {
            return false;
        }
        return Missing(entry, locale, path) || Find(entry.Type, fields(locale), path) is not var (_, value) || (quote is not null && !Contains(PlainText(value), quote, before, after));
    }

    /// <summary>Whether the path's field is a language's own and the entry has never been in that language, as the layer sees it.</summary>
    public static bool Missing(LoadedEntry entry, string? locale, string path) =>
        entry.Type.HasVariants && entry.Variant(locale) is not { Draft: not null } and not { Base: not null }
        && TopField(entry.Type, path) is { } top && entry.Type.Part(invariant: true).FindField(top.Key) is null;

    /// <summary>The entry type's own field a path starts in, by its key now or an earlier one; null when the type has none.</summary>
    public static FieldSchema? TopField(ContentTypeSchema type, string path)
    {
        var end = path.IndexOfAny(['.', '[']);
        return FieldOf(type, end < 0 ? path : path[..end]);
    }

    private static FieldSchema? FieldOf(IFieldSet set, string key) => set.FindField(key) ?? set.Fields.FirstOrDefault(f => f.RenamedFrom.Contains(key));

    /// <summary>
    /// The field an address's path leads to (docs/spec/07-frontend.md#visual-editing) and its value, null when something on the way is gone. Unlike a
    /// patch's path it may go through a component in rich text, which is addressed by its key. A path may end at an item of a list.
    /// </summary>
    public static (FieldSchema Field, JsonNode? Value)? Find(ContentTypeSchema type, JsonObject fields, string path)
    {
        if (!Drafts.TryParse(path, out var segments) || FieldOf(type, segments[0].Field!) is not { } field)
        {
            return null;
        }
        var value = fields[field.Key];
        // An item, or a field's only component: the next segment is a field of it.
        var item = false;
        foreach (var segment in segments.Skip(1))
        {
            if (segment.Key is { } key)
            {
                value = item ? null : field.Kind switch
                {
                    FieldKind.Components or FieldKind.Objects => (value as JsonArray)?.OfType<JsonObject>().FirstOrDefault(i => Text(i["key"]) == key),
                    FieldKind.RichText => Embedded(value, key),
                    _ => null,
                };
                if (value is null)
                {
                    return null;
                }
                item = true;
                continue;
            }
            if (value is not JsonObject holder || (!item && field.Kind is not (FieldKind.Object or FieldKind.Component)))
            {
                return null;
            }
            IFieldSet? set = field.Kind is FieldKind.Object or FieldKind.Objects ? field.Object : (Text(holder["componentType"]) ?? Text(holder["type"])) is { } component ? type.Schema?.FindType(component) : null;
            // A shared component's fields are addressed in its own entry.
            if (set is null || FieldOf(set, segment.Field!) is not { } inner || (field.Kind == FieldKind.Object ? holder : holder["fields"]) is not JsonObject values)
            {
                return null;
            }
            (field, value, item) = (inner, values[inner.Key], false);
        }
        return (field, value);
    }

    /// <summary>The component with the key in a rich text, wherever in its blocks it is.</summary>
    private static JsonObject? Embedded(JsonNode? doc, string key)
    {
        var nodes = new Stack<JsonObject>();
        if (doc is JsonObject root)
        {
            nodes.Push(root);
        }
        while (nodes.TryPop(out var node))
        {
            if (Text(node["type"]) == "component" && node["attrs"] is JsonObject attrs && Text(attrs["key"]) == key)
            {
                return attrs;
            }
            foreach (var child in (node["content"] as JsonArray)?.OfType<JsonObject>() ?? [])
            {
                nodes.Push(child);
            }
        }
        return null;
    }

    private static string? Text(JsonNode? node) => node is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;

    /// <summary>A stored value's words: a text as it is, a rich text without markup, a list of texts on lines of their own; empty for anything else.</summary>
    public static string PlainText(JsonNode? value) => value switch
    {
        JsonObject doc when doc["content"] is JsonArray => RichTextReading.PlainTextOf(doc),
        JsonArray list => string.Join('\n', list.Select(Text).OfType<string>()),
        _ => Text(value) ?? "",
    };

    /// <summary>
    /// Whether the quote is in the text where its surroundings say: an occurrence counts when the text next to it agrees on one side, since an
    /// edit beside the words leaves them as they are. Without surroundings any occurrence does. White space counts as one space, as a page draws it.
    /// </summary>
    public static bool Contains(string text, string quote, string? before, string? after)
    {
        text = Collapse(text);
        quote = Collapse(quote);
        var left = Last(Collapse(before ?? ""));
        var right = First(Collapse(after ?? ""));
        for (var at = text.IndexOf(quote, StringComparison.Ordinal); at >= 0; at = text.IndexOf(quote, at + 1, StringComparison.Ordinal))
        {
            if ((left.Length == 0 && right.Length == 0)
                || (left.Length > 0 && text.AsSpan(0, at).TrimEnd(' ').EndsWith(left, StringComparison.Ordinal))
                || (right.Length > 0 && text.AsSpan(at + quote.Length).TrimStart(' ').StartsWith(right, StringComparison.Ordinal)))
            {
                return true;
            }
        }
        return false;
    }

    private static string Last(string text) => text.Length <= Near ? text : text[^Near..].TrimStart(' ');

    private static string First(string text) => text.Length <= Near ? text : text[..Near].TrimEnd(' ');

    private static string Collapse(string text)
    {
        var result = new StringBuilder(text.Length);
        var space = false;
        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c))
            {
                space = result.Length > 0;
                continue;
            }
            if (space)
            {
                result.Append(' ');
                space = false;
            }
            result.Append(c);
        }
        return result.ToString();
    }
}
