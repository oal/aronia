using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Aronia.Cli.Plans;

/// <summary>
/// Writes JSON as the block-style YAML <see cref="Yaml"/> reads back to the same JSON: mappings and lists by
/// indentation, strings plain when nothing could misread them and double-quoted otherwise, empty collections as
/// <c>{}</c> and <c>[]</c>.
/// </summary>
internal static class YamlWriter
{
    public static string Write(JsonNode? node)
    {
        using var text = new StringWriter(CultureInfo.InvariantCulture);
        Write(text, node);
        return text.ToString();
    }

    /// <summary>As <see cref="Write(JsonNode?)"/>, to a writer as it goes: a site's export is megabytes.</summary>
    public static void Write(TextWriter text, JsonNode? node) => Block(text, node, 0);

    private static void Block(TextWriter text, JsonNode? node, int indent)
    {
        var pad = new string(' ', indent);
        switch (node)
        {
            case JsonObject { Count: > 0 } obj:
                foreach (var (key, value) in obj)
                {
                    text.Write(pad);
                    text.Write(Key(key));
                    text.Write(':');
                    Value(text, value, indent);
                }
                break;
            case JsonArray { Count: > 0 } array:
                foreach (var item in array)
                {
                    text.Write(pad);
                    text.Write('-');
                    if (item is JsonObject { Count: > 0 } itemObject)
                    {
                        // "- key: value" with the rest of the mapping under it.
                        var first = true;
                        foreach (var (key, value) in itemObject)
                        {
                            text.Write(first ? " " : pad + "  ");
                            text.Write(Key(key));
                            text.Write(':');
                            Value(text, value, indent + 2);
                            first = false;
                        }
                    }
                    else
                    {
                        Value(text, item, indent);
                    }
                }
                break;
            default:
                text.Write(pad);
                text.Write(Scalar(node));
                text.Write('\n');
                break;
        }
    }

    private static void Value(TextWriter text, JsonNode? value, int indent)
    {
        if (Flow(value) is { } flow)
        {
            text.Write(' ');
            text.Write(flow);
            text.Write('\n');
        }
        else if (value is JsonObject { Count: > 0 } or JsonArray { Count: > 0 })
        {
            text.Write('\n');
            Block(text, value, indent + 2);
        }
        else if (Text(value) is not { } s)
        {
            text.Write(' ');
            text.Write(Scalar(value));
            text.Write('\n');
        }
        else if (IsLiteral(s))
        {
            // Multi-line text (Markdown, say) as a literal block: "|" keeps one final line break, "|-" none.
            text.Write(s.EndsWith('\n') ? " |\n" : " |-\n");
            var pad = new string(' ', indent + 2);
            foreach (var line in (s.EndsWith('\n') ? s[..^1] : s).Split('\n'))
            {
                text.Write(line.Length == 0 ? "" : pad + line);
                text.Write('\n');
            }
        }
        else
        {
            text.Write(' ');
            text.Write(Scalar(s, flow: false));
            text.Write('\n');
        }
    }

    /// <summary>A string's text, or null for anything else. Each call reads it out of the JSON again.</summary>
    private static string? Text(JsonNode? node) => node is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;

    /// <summary>
    /// Whether a string reads back as itself from a literal block: it has line breaks, starts with neither a space nor a
    /// line break, ends with at most one, has no other control characters, tabs or separators that need escapes, and no
    /// line of only spaces.
    /// </summary>
    private static bool IsLiteral(string s)
    {
        if (!s.Contains('\n', StringComparison.Ordinal) || s[0] is ' ' or '\n' || s.EndsWith("\n\n", StringComparison.Ordinal))
        {
            return false;
        }
        foreach (var c in s)
        {
            if ((c < ' ' && c != '\n') || c is '\u007f' or '\u0085' or '\u2028' or '\u2029' or '\ufeff' || (c >= '\u0080' && c < '\u00a0') || char.IsSurrogate(c))
            {
                return false;
            }
        }
        return !s.Split('\n').Any(line => line.Length > 0 && line.Trim(' ').Length == 0);
    }

    /// <summary>
    /// A short mapping or list of one-line scalars on one line (<c>{ $key: front }</c>, <c>[a, b]</c>), as plans are
    /// written by hand; null for anything longer or nested.
    /// </summary>
    private static string? Flow(JsonNode? value)
    {
        if (value is JsonObject obj)
        {
            return obj.Count is > 0 and <= 3 ? FlowMapping(obj, FlowLimit) : null;
        }
        // Each item takes a character and, but for the first, a comma and a space.
        if (value is not JsonArray { Count: > 0 and <= FlowLimit / 3 } array)
        {
            return null;
        }
        var text = new StringBuilder("[");
        foreach (var item in array)
        {
            if (text.Length > 1)
            {
                text.Append(", ");
            }
            // A list's items may be short mappings too: [{ $key: a }, { $key: b }].
            var left = FlowLimit - 1 - text.Length;
            if ((item is JsonObject { Count: > 0 and <= 3 } mapping ? FlowMapping(mapping, left) : FlowItem(item, left)) is not { } written)
            {
                return null;
            }
            text.Append(written);
        }
        return text.Append(']').ToString();
    }

    /// <summary>The longest mapping or list written on one line.</summary>
    private const int FlowLimit = 60;

    /// <summary>A mapping of one-line scalars on one line, or null when it holds something else or is longer than <paramref name="limit"/>.</summary>
    private static string? FlowMapping(JsonObject obj, int limit)
    {
        var text = new StringBuilder("{ ");
        foreach (var (key, value) in obj)
        {
            if (text.Length > 2)
            {
                text.Append(", ");
            }
            // The value first: one that can't be on the line (a list, a paragraph's text) is the usual reason to stop here.
            if (FlowItem(value, limit - 2 - text.Length) is not { } item)
            {
                return null;
            }
            text.Append(Key(key)).Append(": ").Append(item);
        }
        return text.Length + 2 <= limit ? text.Append(" }").ToString() : null;
    }

    /// <summary>A scalar on one line, or null for a collection, text with line breaks or one longer than <paramref name="limit"/>.</summary>
    private static string? FlowItem(JsonNode? node, int limit)
    {
        if (node is JsonObject or JsonArray)
        {
            return null;
        }
        var s = Text(node);
        // Written, a string is never shorter than itself.
        if (s is not null && (s.Length > limit || s.Contains('\n', StringComparison.Ordinal)))
        {
            return null;
        }
        return (s is null ? Scalar(node) : Scalar(s, flow: true)) is var text && text.Length <= limit ? text : null;
    }

    private static string Key(string key) => IsPlain(key, flow: true) && !key.Contains(':', StringComparison.Ordinal) && !key.Contains('#', StringComparison.Ordinal) ? key : Quote(key);

    /// <summary>A string, plain when it reads back as itself in its context: a block value may hold <c>,[]{}</c> and a <c>#</c> after a non-space, a flow item can't.</summary>
    private static string Scalar(string s, bool flow) => IsPlain(s, flow) ? s : Quote(s);

    private static string Scalar(JsonNode? node) => node switch
    {
        null => "null",
        JsonObject => "{}",
        JsonArray => "[]",
        _ when Text(node) is { } s => Scalar(s, flow: false),
        JsonValue v when v.GetValueKind() is JsonValueKind.True => "true",
        JsonValue v when v.GetValueKind() is JsonValueKind.False => "false",
        _ => node.ToJsonString(),
    };

    /// <summary>What a plain string never has: control characters, and the characters a double-quoted one escapes.</summary>
    private static readonly SearchValues<char> NeverPlain = SearchValues.Create([.. Enumerable.Range(0, ' ').Select(c => (char)c), '"', '\\']);

    /// <summary>As <see cref="NeverPlain"/>, with what ends an item of a flow collection or starts a comment.</summary>
    private static readonly SearchValues<char> NeverPlainInFlow = SearchValues.Create([.. Enumerable.Range(0, ' ').Select(c => (char)c), '"', '\\', '#', ',', '[', ']', '{', '}']);

    /// <summary>What a plain string never starts with: YAML's indicators.</summary>
    private static readonly SearchValues<char> Indicators = SearchValues.Create("-?:,[]{}#&*!|>'\"%@`~");

    /// <summary>A string that reads back as itself when written plain: no YAML indicator, no number, boolean or null look-alike.</summary>
    private static bool IsPlain(string s, bool flow)
    {
        // Every string and key of a plan comes through here, a page's text too: whole-string checks are vectorized searches.
        if (s.Length == 0 || char.IsWhiteSpace(s[0]) || char.IsWhiteSpace(s[^1]) || Indicators.Contains(s[0]) || s[^1] == ':'
            || s.AsSpan().ContainsAny(flow ? NeverPlainInFlow : NeverPlain)
            || s.Contains(": ", StringComparison.Ordinal) || s.Contains(" #", StringComparison.Ordinal))
        {
            return false;
        }
        if (s is "null" or "Null" or "NULL" or "true" or "True" or "TRUE" or "false" or "False" or "FALSE"
            || double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out _)
            // Hexadecimal and octal integers, which the reader takes too.
            || s.StartsWith("0x", StringComparison.Ordinal) || s.StartsWith("0o", StringComparison.Ordinal))
        {
            return false;
        }
        return true;
    }

    /// <summary>
    /// A double-quoted string the reader reads back exactly: <c>\"</c> and <c>\\</c>, short escapes for the common
    /// control characters, <c>\uXXXX</c> for the other controls, the Unicode line separators and lone surrogates;
    /// everything else as itself.
    /// </summary>
    private static string Quote(string s)
    {
        var sb = new StringBuilder(s.Length + 2).Append('"');
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\t': sb.Append("\\t"); break;
                case '\r': sb.Append("\\r"); break;
                case '\0': sb.Append("\\0"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                default:
                    var lone = char.IsHighSurrogate(c) ? i + 1 >= s.Length || !char.IsLowSurrogate(s[i + 1])
                        : char.IsLowSurrogate(c) && (i == 0 || !char.IsHighSurrogate(s[i - 1]));
                    if (c < ' ' || c is '\u007f' or '\u0085' or '\u2028' or '\u2029' || (c >= '\u0080' && c < '\u00a0') || lone)
                    {
                        sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        sb.Append(c);
                    }
                    break;
            }
        }
        return sb.Append('"').ToString();
    }
}
