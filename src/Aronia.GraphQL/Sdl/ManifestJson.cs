using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Aronia.GraphQL.Sdl;

/// <summary>
/// A small JSON reader for the schema manifest, so the GraphQL schema writer reads the manifest the same way in the
/// model's source generator (netstandard2.0, no JSON library in the compiler) and in the host: objects are
/// <see cref="Dictionary{TKey, TValue}"/>, arrays <see cref="List{T}"/>, numbers <see cref="double"/>.
/// </summary>
internal static class ManifestJson
{
    public static object? Parse(string text)
    {
        var position = 0;
        var value = Value(text, ref position, 0);
        Space(text, ref position);
        if (position != text.Length)
        {
            throw new FormatException($"Unexpected text at {position} in the manifest.");
        }
        return value;
    }

    private static object? Value(string text, ref int position, int depth)
    {
        if (depth > 64)
        {
            throw new FormatException("The manifest nests too deeply.");
        }
        Space(text, ref position);
        if (position >= text.Length)
        {
            throw new FormatException("The manifest ends early.");
        }
        switch (text[position])
        {
            case '{':
            {
                position++;
                var result = new Dictionary<string, object?>(StringComparer.Ordinal);
                Space(text, ref position);
                if (Peek(text, position) == '}')
                {
                    position++;
                    return result;
                }
                while (true)
                {
                    Space(text, ref position);
                    var key = String(text, ref position);
                    Space(text, ref position);
                    Expect(text, ref position, ':');
                    result[key] = Value(text, ref position, depth + 1);
                    Space(text, ref position);
                    if (Peek(text, position) == ',')
                    {
                        position++;
                        continue;
                    }
                    Expect(text, ref position, '}');
                    return result;
                }
            }
            case '[':
            {
                position++;
                var result = new List<object?>();
                Space(text, ref position);
                if (Peek(text, position) == ']')
                {
                    position++;
                    return result;
                }
                while (true)
                {
                    result.Add(Value(text, ref position, depth + 1));
                    Space(text, ref position);
                    if (Peek(text, position) == ',')
                    {
                        position++;
                        continue;
                    }
                    Expect(text, ref position, ']');
                    return result;
                }
            }
            case '"':
                return String(text, ref position);
            case 't' when string.CompareOrdinal(text, position, "true", 0, 4) == 0:
                position += 4;
                return true;
            case 'f' when string.CompareOrdinal(text, position, "false", 0, 5) == 0:
                position += 5;
                return false;
            case 'n' when string.CompareOrdinal(text, position, "null", 0, 4) == 0:
                position += 4;
                return null;
            default:
            {
                var start = position;
                while (position < text.Length && (char.IsDigit(text[position]) || text[position] is '-' or '+' or '.' or 'e' or 'E'))
                {
                    position++;
                }
                if (position == start)
                {
                    throw new FormatException($"Unexpected '{text[position]}' at {position} in the manifest.");
                }
                return double.Parse(text.Substring(start, position - start), NumberStyles.Float, CultureInfo.InvariantCulture);
            }
        }
    }

    private static string String(string text, ref int position)
    {
        Expect(text, ref position, '"');
        var sb = new StringBuilder();
        while (position < text.Length && text[position] != '"')
        {
            var c = text[position++];
            if (c != '\\')
            {
                sb.Append(c);
                continue;
            }
            var escape = text[position++];
            switch (escape)
            {
                case 'n': sb.Append('\n'); break;
                case 'r': sb.Append('\r'); break;
                case 't': sb.Append('\t'); break;
                case 'b': sb.Append('\b'); break;
                case 'f': sb.Append('\f'); break;
                case 'u':
                    sb.Append((char)int.Parse(text.Substring(position, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                    position += 4;
                    break;
                default: sb.Append(escape); break;
            }
        }
        Expect(text, ref position, '"');
        return sb.ToString();
    }

    private static char Peek(string text, int position) => position < text.Length ? text[position] : '\0';

    private static void Expect(string text, ref int position, char c)
    {
        if (Peek(text, position) != c)
        {
            throw new FormatException($"Expected '{c}' at {position} in the manifest.");
        }
        position++;
    }

    private static void Space(string text, ref int position)
    {
        while (position < text.Length && text[position] is ' ' or '\n' or '\r' or '\t')
        {
            position++;
        }
    }

    // Accessors for the parsed tree.

    public static string? Str(this Dictionary<string, object?> node, string key) => node.TryGetValue(key, out var value) ? value as string : null;

    public static bool Bool(this Dictionary<string, object?> node, string key) => node.TryGetValue(key, out var value) && value is true;

    public static Dictionary<string, object?>? Obj(this Dictionary<string, object?> node, string key) =>
        node.TryGetValue(key, out var value) ? value as Dictionary<string, object?> : null;

    public static List<Dictionary<string, object?>> Objects(this Dictionary<string, object?> node, string key)
    {
        var result = new List<Dictionary<string, object?>>();
        if (node.TryGetValue(key, out var value) && value is List<object?> list)
        {
            foreach (var item in list)
            {
                if (item is Dictionary<string, object?> obj)
                {
                    result.Add(obj);
                }
            }
        }
        return result;
    }

    public static List<string> Strings(this Dictionary<string, object?> node, string key)
    {
        var result = new List<string>();
        if (node.TryGetValue(key, out var value) && value is List<object?> list)
        {
            foreach (var item in list)
            {
                if (item is string s)
                {
                    result.Add(s);
                }
            }
        }
        return result;
    }
}
