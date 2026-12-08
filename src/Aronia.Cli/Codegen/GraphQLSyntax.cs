using System.Text;

namespace Aronia.Cli.Codegen;

internal enum GraphQLTokenKind
{
    Name,
    Punctuator,
    String,
    Number,
}

/// <summary>A GraphQL token: its kind, its value (a string's contents unescaped) and where it is in the source.</summary>
internal readonly record struct GraphQLToken(GraphQLTokenKind Kind, string Value, int Start, int End);

/// <summary>
/// GraphQL's lexical grammar (https://spec.graphql.org/October2021/#sec-Language.Source-Text), enough for what codegen
/// reads: the schema the host serves (written from the manifest) and the front end's documents. Whitespace, commas and
/// comments are ignored; strings (block strings too) are unescaped. The CLI reads GraphQL itself so it stays protocol-only.
/// </summary>
internal static class GraphQLLexer
{
    public static List<GraphQLToken> Tokenize(string text)
    {
        var tokens = new List<GraphQLToken>();
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (c is ' ' or '\t' or '\n' or '\r' or ',' or '﻿')
            {
                i++;
            }
            else if (c == '#')
            {
                while (i < text.Length && text[i] is not ('\n' or '\r'))
                {
                    i++;
                }
            }
            else if (c == '.' && i + 2 < text.Length && text[i + 1] == '.' && text[i + 2] == '.')
            {
                tokens.Add(new GraphQLToken(GraphQLTokenKind.Punctuator, "...", i, i + 3));
                i += 3;
            }
            else if (c is '!' or '$' or '&' or '(' or ')' or ':' or '=' or '@' or '[' or ']' or '{' or '|' or '}')
            {
                tokens.Add(new GraphQLToken(GraphQLTokenKind.Punctuator, c.ToString(), i, i + 1));
                i++;
            }
            else if (c == '_' || char.IsAsciiLetter(c))
            {
                var start = i;
                while (i < text.Length && (text[i] == '_' || char.IsAsciiLetterOrDigit(text[i])))
                {
                    i++;
                }
                tokens.Add(new GraphQLToken(GraphQLTokenKind.Name, text[start..i], start, i));
            }
            else if (c == '-' || char.IsAsciiDigit(c))
            {
                var start = i++;
                while (i < text.Length && (char.IsAsciiDigit(text[i]) || text[i] is '.' or 'e' or 'E' or '+' or '-'))
                {
                    i++;
                }
                tokens.Add(new GraphQLToken(GraphQLTokenKind.Number, text[start..i], start, i));
            }
            else if (c == '"')
            {
                var start = i;
                var value = text.AsSpan(i).StartsWith("\"\"\"") ? BlockString(text, ref i) : String(text, ref i);
                tokens.Add(new GraphQLToken(GraphQLTokenKind.String, value, start, i));
            }
            else
            {
                throw new FormatException($"Unexpected character '{c}' at {Position(text, i)}.");
            }
        }
        return tokens;
    }

    /// <summary>"line L, column C" of an offset, for messages.</summary>
    public static string Position(string text, int offset)
    {
        var line = 1;
        var column = 1;
        for (var i = 0; i < offset && i < text.Length; i++)
        {
            if (text[i] == '\n')
            {
                line++;
                column = 1;
            }
            else
            {
                column++;
            }
        }
        return $"line {line}, column {column}";
    }

    private static string String(string text, ref int i)
    {
        var start = i++;
        var value = new StringBuilder();
        while (true)
        {
            if (i >= text.Length || text[i] is '\n' or '\r')
            {
                throw new FormatException($"A string isn't closed ({Position(text, start)}).");
            }
            var c = text[i++];
            if (c == '"')
            {
                return value.ToString();
            }
            if (c != '\\')
            {
                value.Append(c);
                continue;
            }
            if (i >= text.Length)
            {
                throw new FormatException($"A string isn't closed ({Position(text, start)}).");
            }
            var escaped = text[i++];
            switch (escaped)
            {
                case 'n': value.Append('\n'); break;
                case 't': value.Append('\t'); break;
                case 'r': value.Append('\r'); break;
                case 'b': value.Append('\b'); break;
                case 'f': value.Append('\f'); break;
                case 'u' when i + 4 <= text.Length && int.TryParse(text.AsSpan(i, 4), System.Globalization.NumberStyles.HexNumber, null, out var code):
                    value.Append((char)code);
                    i += 4;
                    break;
                default: value.Append(escaped); break;
            }
        }
    }

    private static string BlockString(string text, ref int i)
    {
        var start = i;
        i += 3;
        var raw = new StringBuilder();
        while (true)
        {
            if (i >= text.Length)
            {
                throw new FormatException($"A block string isn't closed ({Position(text, start)}).");
            }
            if (text.AsSpan(i).StartsWith("\\\"\"\""))
            {
                raw.Append("\"\"\"");
                i += 4;
            }
            else if (text.AsSpan(i).StartsWith("\"\"\""))
            {
                i += 3;
                return raw.ToString();
            }
            else
            {
                raw.Append(text[i++]);
            }
        }
    }
}
