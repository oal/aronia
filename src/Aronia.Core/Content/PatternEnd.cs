using System;
using System.Text.RegularExpressions;

namespace Aronia.Content;

/// <summary>
/// What a pattern from a model (<c>[Pattern]</c>) or an input schema means by <c>$</c>: the end of the text, as JSON Schema and
/// JavaScript have it. .NET's <c>$</c> also matches before a final newline, so <c>"main\n"</c> would pass <c>^[a-z]+$</c>.
/// A text that ends with a newline is therefore matched once more with another after it: that <c>$</c> then matches after the text's
/// own newline and no longer before it. Multiline mode keeps its ends of lines. A pattern without a <c>$</c> is .NET's as it is.
/// Compiled into <c>Aronia.Generators</c> too (netstandard2.0), which checks placeholders by the same rule.
/// </summary>
internal static class PatternEnd
{
    /// <summary>Whether a text matches a pattern to its end.</summary>
    public static bool IsMatch(Regex pattern, string text) => pattern.IsMatch(text) && (Again(pattern.ToString(), text) is not { } again || pattern.IsMatch(again));

    /// <summary>What must match too where <paramref name="text"/> does: the text with another newline, or null when it doesn't end with one or the pattern has no <c>$</c>.</summary>
    public static string? Again(string pattern, string text) => text.EndsWith("\n", StringComparison.Ordinal) && pattern.IndexOf('$') >= 0 ? text + "\n" : null;
}
