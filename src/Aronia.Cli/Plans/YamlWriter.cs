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
        var text = new StringBuilder();
        Block(text, node, 0);
        return text.ToString();
    }

    private static void Block(StringBuilder text, JsonNode? node, int indent)
    {
        var pad = new string(' ', indent);
        switch (node)
        {
            case JsonObject { Count: > 0 } obj:
                foreach (var (key, value) in obj)
                {
                    text.Append(pad).Append(Key(key)).Append(':');
                    Value(text, value, indent);
                }
                break;
            case JsonArray { Count: > 0 } array:
                foreach (var item in array)
                {
                    text.Append(pad).Append('-');
                    if (item is JsonObject { Count: > 0 } itemObject)
                    {
                        // "- key: value" with the rest of the mapping under it.
                        var first = true;
                        foreach (var (key, value) in itemObject)
                        {
                            text.Append(first ? " " : pad + "  ").Append(Key(key)).Append(':');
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
                text.Append(pad).Append(Scalar(node)).Append('\n');
                break;
        }
    }

    private static void Value(StringBuilder text, JsonNode? value, int indent)
    {
        if (Flow(value) is { } flow)
        {
            text.Append(' ').Append(flow).Append('\n');
        }
        else if (value is JsonObject { Count: > 0 } or JsonArray { Count: > 0 })
        {
            text.Append('\n');
            Block(text, value, indent + 2);
        }
        else if (value is JsonValue v && v.GetValueKind() == JsonValueKind.String && v.GetValue<string>() is var s && IsLiteral(s))
        {
            // Multi-line text (Markdown, say) as a literal block: "|" keeps one final line break, "|-" none.
            text.Append(s.EndsWith('\n') ? " |\n" : " |-\n");
            var pad = new string(' ', indent + 2);
            foreach (var line in (s.EndsWith('\n') ? s[..^1] : s).Split('\n'))
            {
                text.Append(line.Length == 0 ? "" : pad + line).Append('\n');
            }
        }
        else
        {
            text.Append(' ').Append(Scalar(value)).Append('\n');
        }
    }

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
        string? Item(JsonNode? node) => node is JsonObject or JsonArray || (node is JsonValue v && v.GetValueKind() == JsonValueKind.String && v.GetValue<string>().Contains('\n', StringComparison.Ordinal))
            ? null
            : Scalar(node, flow: true);
        string? Mapping(JsonNode? node) => node is JsonObject { Count: > 0 and <= 3 } obj && obj.All(p => Item(p.Value) is not null)
            ? "{ " + string.Join(", ", obj.Select(p => $"{Key(p.Key)}: {Item(p.Value)}")) + " }"
            : null;
        // A list's items may be short mappings too: [{ $key: a }, { $key: b }].
        string? flow = value switch
        {
            JsonObject obj => Mapping(obj),
            JsonArray { Count: > 0 } array when array.All(i => (Item(i) ?? Mapping(i)) is not null) => "[" + string.Join(", ", array.Select(i => Item(i) ?? Mapping(i))) + "]",
            _ => null,
        };
        return flow is { Length: <= 60 } ? flow : null;
    }

    private static string Key(string key) => IsPlain(key, flow: true) && !key.Contains(':', StringComparison.Ordinal) && !key.Contains('#', StringComparison.Ordinal) ? key : Quote(key);

    /// <summary>A scalar, plain when it reads back as itself in its context: a block value may hold <c>,[]{}</c> and a <c>#</c> after a non-space, a flow item can't.</summary>
    private static string Scalar(JsonNode? node, bool flow = false) => node switch
    {
        null => "null",
        JsonObject => "{}",
        JsonArray => "[]",
        JsonValue v when v.GetValueKind() == JsonValueKind.String => v.GetValue<string>() is var s && IsPlain(s, flow) ? s : Quote(s),
        JsonValue v when v.GetValueKind() is JsonValueKind.True => "true",
        JsonValue v when v.GetValueKind() is JsonValueKind.False => "false",
        _ => node.ToJsonString(),
    };

    /// <summary>A string that reads back as itself when written plain: no YAML indicator, no number, boolean or null look-alike.</summary>
    private static bool IsPlain(string s, bool flow)
    {
        if (s.Length == 0 || s != s.Trim() || s.Any(c => c < ' ' || c == '"' || c == '\\') || (flow && s.Contains('#', StringComparison.Ordinal)))
        {
            return false;
        }
        if ("-?:,[]{}#&*!|>'\"%@`~".Contains(s[0], StringComparison.Ordinal) || s.Contains(": ", StringComparison.Ordinal) || s.EndsWith(':')
            || s.Contains(" #", StringComparison.Ordinal) || (flow && s.IndexOfAny([',', '[', ']', '{', '}']) >= 0))
        {
            return false;
        }
        if (s is "null" or "Null" or "NULL" or "true" or "True" or "TRUE" or "false" or "False" or "FALSE" or "~"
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
