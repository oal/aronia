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

    /// <summary>How much text on one side alone tells an occurrence of a quote from the others.</summary>
    private const int Enough = 10;

    /// <summary>What is wrong with a text someone wrote, or null.</summary>
    public static string? Refusal(string text) =>
        string.IsNullOrWhiteSpace(Stega.Clean(text)) ? "can't be empty"
        : Unreadable(text);

    /// <summary>What no store or answer can hold in a text, or null.</summary>
    public static string? Unreadable(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\0')
            {
                return "can't contain the NUL character (U+0000)";
            }
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                i++;
            }
            else if (char.IsSurrogate(text[i]))
            {
                return "can't contain half of a surrogate pair";
            }
        }
        return null;
    }

    /// <summary>Whether a field holds words of its own to compare a quote with: text, rich text, or a list of text.</summary>
    private static bool HasWords(FieldSchema field) => field.Kind is FieldKind.Text or FieldKind.RichText || (field.Kind == FieldKind.List && field.Item is { Kind: FieldKind.Text });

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

    /// <summary>Whether the path leads to a value the actor doesn't get (<c>EntryLoader.Withhold</c>). A field the type no longer has may have been a personal one.</summary>
    public static bool Withheld(Actor actor, ContentTypeSchema? type, string path) =>
        !actor.ReadsContent || (actor.WithholdsPersonalData && (type is null || TopField(type, path) is not { } field || type.IsPersonal(field.Key)));

    private static FieldSchema? FieldOf(IFieldSet set, string key) => set.FindField(key) ?? set.Fields.FirstOrDefault(f => f.RenamedFrom.Contains(key));

    /// <summary>
    /// The field an address's path leads to (docs/spec/07-frontend.md#visual-editing) and its value, null when something on the way is gone. Unlike a
    /// patch's path it may go through a component in rich text, which is addressed by its key. A path may end at an item of a list.
    /// <c>Words</c>: the value as <see cref="Collapse"/> gives it, null when it isn't text: a date, a link, a component. A page shows words for those too.
    /// </summary>
    public static (FieldSchema Field, string? Words)? Find(ContentTypeSchema type, JsonObject fields, string path)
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
        return (field, !item && HasWords(field) ? Collapse(PlainText(value)) : null);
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
    private static string PlainText(JsonNode? value) => value switch
    {
        JsonObject doc when doc["content"] is JsonArray => RichTextReading.PlainTextOf(doc),
        JsonArray list => string.Join('\n', list.Select(Text).OfType<string>()),
        _ => Text(value) ?? "",
    };

    /// <summary>
    /// Whether the quote is still in the text, both as <see cref="Collapse"/> gives them. An occurrence with the text on each side as it was is the
    /// one. So is one with a long enough text on one side, since an edit beside the words leaves them as they are; a short one (" kr.") may follow
    /// another occurrence as well. <paramref name="once"/>: the text had the quote once when it was written, so the only one now is still it.
    /// Without surroundings any occurrence does.
    /// </summary>
    public static bool Holds(string text, string quote, string? before, string? after, bool once)
    {
        quote = Collapse(quote);
        var left = Last(Collapse(before ?? ""));
        var right = First(Collapse(after ?? ""));
        return Beside(text, left, quote, right)
            || (left.Length >= Enough && Beside(text, left, quote, ""))
            || (right.Length >= Enough && Beside(text, "", quote, right))
            || (once && Count(text, quote) == 1);
    }

    /// <summary>In how many places the text has the quote: 0, 1, or 2 for more.</summary>
    public static int Count(string text, string quote)
    {
        quote = Collapse(quote);
        var at = text.IndexOf(quote, StringComparison.Ordinal);
        return at < 0 ? 0 : text.IndexOf(quote, at + 1, StringComparison.Ordinal) < 0 ? 1 : 2;
    }

    /// <summary>Whether the quote is somewhere right between the two, which lost the space next to it with their ends.</summary>
    private static bool Beside(string text, string left, string quote, string right)
    {
        foreach (var start in left.Length == 0 ? [quote] : new[] { left + quote, left + " " + quote })
        {
            if (text.Contains(start + right, StringComparison.Ordinal) || (right.Length > 0 && text.Contains(start + " " + right, StringComparison.Ordinal)))
            {
                return true;
            }
        }
        return false;
    }

    internal static string Last(string text) => text.Length <= Near ? text : text[^(char.IsLowSurrogate(text[^Near]) ? Near - 1 : Near)..].TrimStart(' ');

    internal static string First(string text) => text.Length <= Near ? text : text[..(char.IsHighSurrogate(text[Near - 1]) ? Near - 1 : Near)].TrimEnd(' ');

    /// <summary>White space as one space, as a page draws it, and none at the ends.</summary>
    public static string Collapse(string text)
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
