using System.Globalization;
using System.Text;

namespace Aronia.Cli.Output;

/// <summary>
/// Text as a terminal may show it (docs/spec/08-agents.md#output-contract): content, a host's messages and a project's
/// files hold whatever someone wrote, so characters a terminal acts on are written out (<c>\u001b</c>) instead of sent.
/// JSON output needs none of this: JSON escapes them.
/// </summary>
internal static class TerminalText
{
    /// <summary>
    /// The text with control characters (other than tabs and line breaks) and the characters that change the direction
    /// of what follows written as <c>\uXXXX</c>.
    /// </summary>
    public static string Safe(string text)
    {
        var first = 0;
        while (first < text.Length && !IsActedOn(text, first))
        {
            first++;
        }
        if (first == text.Length)
        {
            return text;
        }
        var safe = new StringBuilder(text.Length + 16).Append(text, 0, first);
        for (var i = first; i < text.Length; i++)
        {
            if (IsActedOn(text, i))
            {
                safe.Append("\\u").Append(((int)text[i]).ToString("x4", CultureInfo.InvariantCulture));
            }
            else
            {
                safe.Append(text[i]);
            }
        }
        return safe.ToString();
    }

    private static bool IsActedOn(string text, int index) => text[index] switch
    {
        '\t' or '\n' => false,
        // A carriage return alone goes back to the start of the line, and what follows is written over it.
        '\r' => index + 1 >= text.Length || text[index + 1] != '\n',
        // Embeddings, overrides and isolates; not the marks (U+200E, U+200F) and joiners that ordinary text needs.
        >= '\u202a' and <= '\u202e' or >= '\u2066' and <= '\u2069' => true,
        var c => char.IsControl(c),
    };
}
