using System;
using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;

namespace Aronia.Content;

/// <summary>
/// What a pattern from a model (<c>[Pattern]</c>) or an input schema means by <c>$</c>: the end of the text, as JSON Schema and
/// JavaScript have it. .NET's <c>$</c> also matches before a final newline, so <c>"main\n"</c> would pass <c>^[a-z]+$</c>.
/// The pattern itself stays as written, in the manifest, the schemas and what a refusal says. Our own patterns use <c>\z</c>.
/// Compiled into <c>Aronia.Generators</c> too (netstandard2.0), which checks placeholders by the same rule.
/// </summary>
internal static class PatternEnd
{
    /// <summary>The patterns come from the model and the operations a host registers, never from a request.</summary>
    private static readonly ConcurrentDictionary<string, string> Strict = new(StringComparer.Ordinal);

    /// <summary>The pattern to match <paramref name="text"/> against. The two ends differ only for a text that ends with a newline.</summary>
    public static string For(string pattern, string text) =>
        text.Length > 0 && text[text.Length - 1] == '\n' ? Strict.GetOrAdd(pattern, Rewrite) : pattern;

    /// <summary>
    /// The pattern with <c>\z</c> for each <c>$</c> that is an anchor (not escaped, not in a character class), or as it is when it
    /// turns on multiline mode, where <c>$</c> is the end of a line on purpose.
    /// </summary>
    private static string Rewrite(string pattern)
    {
        var result = new StringBuilder(pattern.Length + 4);
        // How many character classes are open: one nests in another as a subtraction, [a-z-[aeiou]].
        var classes = 0;
        // Where a - before a [ can start a subtraction: after the class's first character and anything escaped.
        var literalsEnd = 0;
        for (var i = 0; i < pattern.Length; i++)
        {
            var ch = pattern[i];
            if (ch == '\\' && i + 1 < pattern.Length)
            {
                result.Append(ch).Append(pattern[++i]);
                literalsEnd = i + 1;
                continue;
            }
            if (classes == 0 && ch == '(' && TurnsOnMultiline(pattern, i))
            {
                return pattern;
            }
            if (ch == '[' && (classes == 0 || (pattern[i - 1] == '-' && i - 1 >= literalsEnd)))
            {
                classes++;
                result.Append(ch);
                // A ] first in a class is a character of it.
                if (i + 1 < pattern.Length && pattern[i + 1] == '^')
                {
                    result.Append(pattern[++i]);
                }
                if (i + 1 < pattern.Length && pattern[i + 1] == ']')
                {
                    result.Append(pattern[++i]);
                }
                literalsEnd = i + 2;
                continue;
            }
            if (ch == ']' && classes > 0)
            {
                classes--;
            }
            result.Append(ch == '$' && classes == 0 ? "\\z" : ch.ToString());
        }
        var strict = result.ToString();
        try
        {
            _ = new Regex(strict, RegexOptions.CultureInvariant);
            return strict;
        }
        catch (ArgumentException)
        {
            // A class read wrongly ([\c]$], a control character) puts \z inside it, which .NET refuses: such a pattern keeps .NET's own $.
            return pattern;
        }
    }

    /// <summary>Whether a group sets inline options with <c>m</c> on: <c>(?m)</c>, <c>(?im-s:…)</c>.</summary>
    private static bool TurnsOnMultiline(string pattern, int open)
    {
        if (open + 1 >= pattern.Length || pattern[open + 1] != '?')
        {
            return false;
        }
        var multiline = false;
        for (var i = open + 2; i < pattern.Length; i++)
        {
            switch (pattern[i])
            {
                case 'm':
                    multiline = true;
                    break;
                case 'i' or 'n' or 's' or 'x':
                    break;
                case '-' or ')' or ':':
                    return multiline;
                default:
                    return false;
            }
        }
        return false;
    }
}
