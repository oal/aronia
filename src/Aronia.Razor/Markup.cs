using System.Text;
using Aronia.Content;

namespace Aronia.Razor;

/// <summary>
/// Takes stega marks out of a rendered page except in the text of its body (docs/spec/07-frontend.md#stega): a mark in the
/// head, an attribute or a script is of no use to the overlay, and in a class name or a JSON block it breaks something.
/// Done once on the whole page, so no template has to remember it.
/// </summary>
internal static class Markup
{
    private static readonly string[] RawText = ["script", "style", "title", "textarea"];

    public static ReadOnlyMemory<byte> WithMarksInTextOnly(MemoryStream page)
    {
        var html = Encoding.UTF8.GetString(page.GetBuffer().AsSpan(0, (int)page.Length));
        return html.Contains(Stega.Delimiter, StringComparison.Ordinal) ? Encoding.UTF8.GetBytes(WithMarksInTextOnly(html)) : page.GetBuffer().AsMemory(0, (int)page.Length);
    }

    internal static string WithMarksInTextOnly(string html)
    {
        var result = new StringBuilder(html.Length);
        var at = html.IndexOf("<body", StringComparison.OrdinalIgnoreCase);
        if (at < 0)
        {
            return Stega.Clean(html);
        }
        result.Append(Stega.Clean(html[..at]));
        while (at < html.Length)
        {
            var open = html.IndexOf('<', at);
            if (open < 0)
            {
                return result.Append(html, at, html.Length - at).ToString();
            }
            result.Append(html, at, open - at);
            at = open;
            if (html.AsSpan(at).StartsWith("<!--", StringComparison.Ordinal))
            {
                at = Cleaned(html.IndexOf("-->", at + 4, StringComparison.Ordinal) is >= 0 and var end ? end + 3 : html.Length);
                continue;
            }
            if (at + 1 >= html.Length || !(char.IsAsciiLetter(html[at + 1]) || html[at + 1] is '/' or '!'))
            {
                // A "<" in text that markup of the app's own left as it is.
                result.Append(html[at++]);
                continue;
            }
            var name = Name(html, at + 1);
            at = Cleaned(TagEnd(html, at));
            if (RawText.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                at = Cleaned(html.IndexOf("</" + name, at, StringComparison.OrdinalIgnoreCase) is >= 0 and var close ? close : html.Length);
            }
        }
        return result.ToString();

        int Cleaned(int end)
        {
            result.Append(Stega.Clean(html[at..end]));
            return end;
        }
    }

    private static string Name(string html, int at)
    {
        var end = at;
        while (end < html.Length && char.IsAsciiLetterOrDigit(html[end]))
        {
            end++;
        }
        return html[at..end];
    }

    /// <summary>The index after a tag's <c>></c>, which its quoted attribute values may hold too.</summary>
    private static int TagEnd(string html, int at)
    {
        var quote = '\0';
        for (; at < html.Length; at++)
        {
            var c = html[at];
            if (quote != '\0')
            {
                quote = c == quote ? '\0' : quote;
            }
            else if (c is '"' or '\'')
            {
                quote = c;
            }
            else if (c == '>')
            {
                return at + 1;
            }
        }
        return html.Length;
    }
}
