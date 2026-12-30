using System.Text;
using Aronia.Content;

namespace Aronia.Razor;

/// <summary>
/// Takes stega marks out of a rendered page except in its text and the attributes the overlay reads
/// (docs/spec/07-frontend.md#stega): a mark in the head, another attribute or a script is of no use to the overlay, and
/// in a class name, a URL or a JSON block it breaks something. Done once on the whole page, so no template has to
/// remember it.
/// </summary>
internal static class Markup
{
    private static readonly string[] RawText = ["script", "style", "title", "textarea"];
    private static readonly byte[] StructuredDataRoom = Encoding.UTF8.GetBytes(SiteHead.StructuredData);

    /// <summary>The page with its structured data where <see cref="SiteHead"/> left room for it.</summary>
    public static ReadOnlyMemory<byte> WithStructuredData(ReadOnlyMemory<byte> page, string script)
    {
        var at = page.Span.IndexOf(StructuredDataRoom);
        if (at < 0)
        {
            return page;
        }
        var added = Encoding.UTF8.GetBytes(script);
        var result = new byte[page.Length - StructuredDataRoom.Length + added.Length];
        page.Span[..at].CopyTo(result);
        added.CopyTo(result.AsSpan(at));
        page.Span[(at + StructuredDataRoom.Length)..].CopyTo(result.AsSpan(at + added.Length));
        return result;
    }

    /// <summary>
    /// <see cref="WithStructuredData(ReadOnlyMemory{byte}, string)"/> over the stream a page was rendered into: the
    /// placeholder is replaced in the stream's own buffer when it has room, and only a page that must grow gets a new array.
    /// </summary>
    public static ReadOnlyMemory<byte> WithStructuredData(MemoryStream page, string script)
    {
        var length = (int)page.Length;
        var buffer = page.GetBuffer();
        var at = buffer.AsSpan(0, length).IndexOf(StructuredDataRoom);
        if (at < 0)
        {
            return buffer.AsMemory(0, length);
        }
        var added = Encoding.UTF8.GetBytes(script);
        var newLength = length - StructuredDataRoom.Length + added.Length;
        if (newLength <= buffer.Length)
        {
            // SetLength first: growing a MemoryStream clears the new tail, which would wipe what we move there.
            page.SetLength(newLength);
            buffer.AsSpan(at + StructuredDataRoom.Length, length - (at + StructuredDataRoom.Length)).CopyTo(buffer.AsSpan(at + added.Length));
            added.CopyTo(buffer.AsSpan(at));
            return buffer.AsMemory(0, newLength);
        }
        var result = new byte[newLength];
        buffer.AsSpan(0, at).CopyTo(result);
        added.CopyTo(result.AsSpan(at));
        buffer.AsSpan(at + StructuredDataRoom.Length, length - (at + StructuredDataRoom.Length)).CopyTo(result.AsSpan(at + added.Length));
        return result;
    }

    public static ReadOnlyMemory<byte> WithMarksInTextOnly(ReadOnlyMemory<byte> page)
    {
        var html = Encoding.UTF8.GetString(page.Span);
        return html.Contains(Stega.Delimiter, StringComparison.Ordinal) ? Encoding.UTF8.GetBytes(WithMarksInTextOnly(html)) : page;
    }

    /// <summary>
    /// The page with its marks left in text and in the attributes the overlay reads (<c>alt</c>, <c>title</c>,
    /// <c>aria-label</c>) only. Written twice, on purpose: here and as <c>withMarksInTextOnly</c> in
    /// <c>@aronia-cms/preview</c>'s <c>markup.ts</c>; both run <c>tests/fixtures/stega/markup.json</c>. One pass over the
    /// page: a tag's quoted values may hold a <c>&gt;</c>, and a script's or a style's text is never read as markup.
    /// </summary>
    internal static string WithMarksInTextOnly(string html)
    {
        if (!html.Contains(Stega.Delimiter, StringComparison.Ordinal))
        {
            return html;
        }
        var result = new StringBuilder(html.Length);
        var at = 0;
        // In the head nothing keeps a mark, not even an attribute the overlay reads (a feed link's title).
        var head = false;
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
            if (at + 1 >= html.Length || !(char.IsAsciiLetter(html[at + 1]) || html[at + 1] is '/' or '!' or '?'))
            {
                // A "<" in text that markup of the app's own left as it is.
                result.Append(html[at++]);
                continue;
            }
            if (!char.IsAsciiLetter(html[at + 1]))
            {
                head &= !(html[at + 1] == '/' && Name(html, at + 2).Equals("head", StringComparison.OrdinalIgnoreCase));
                at = Cleaned(TagEnd(html, at));
                continue;
            }
            var name = Name(html, at + 1);
            head = name.Equals("head", StringComparison.OrdinalIgnoreCase) || (head && !name.Equals("body", StringComparison.OrdinalIgnoreCase));
            at = StartTag(at + 1 + name.Length);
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

        // A start tag's attributes, from after its name to after its ">": the values of the ones the overlay reads as
        // they are, the rest cleaned.
        int StartTag(int i)
        {
            var from = at;
            while (i < html.Length && html[i] != '>')
            {
                if (IsSpace(html[i]) || html[i] == '/')
                {
                    i++;
                    continue;
                }
                var nameStart = i++;
                while (i < html.Length && !IsSpace(html[i]) && html[i] is not ('=' or '>' or '/'))
                {
                    i++;
                }
                var attribute = html.AsSpan(nameStart, i - nameStart);
                var j = SkipSpace(i);
                if (j >= html.Length || html[j] != '=')
                {
                    continue;
                }
                j = SkipSpace(j + 1);
                int valueStart, valueEnd;
                if (j < html.Length && html[j] is '"' or '\'')
                {
                    valueStart = j + 1;
                    valueEnd = html.IndexOf(html[j], valueStart) is >= 0 and var q ? q : html.Length;
                    i = Math.Min(valueEnd + 1, html.Length);
                }
                else
                {
                    valueStart = j;
                    valueEnd = j;
                    while (valueEnd < html.Length && !IsSpace(html[valueEnd]) && html[valueEnd] != '>')
                    {
                        valueEnd++;
                    }
                    i = valueEnd;
                }
                if (!head && Overlay(attribute))
                {
                    result.Append(Stega.Clean(html[from..valueStart])).Append(html, valueStart, valueEnd - valueStart);
                    from = valueEnd;
                }
            }
            var end = Math.Min(i + 1, html.Length);
            result.Append(Stega.Clean(html[from..end]));
            return end;
        }

        int SkipSpace(int i)
        {
            while (i < html.Length && IsSpace(html[i]))
            {
                i++;
            }
            return i;
        }
    }

    /// <summary>HTML's whitespace (the TypeScript walk's <c>isSpace</c>).</summary>
    private static bool IsSpace(char c) => c is ' ' or '\t' or '\n' or '\r' or '\f';

    /// <summary>The attributes whose marks the overlay reads (<c>MARKED_ATTRIBUTES</c> in <c>@aronia-cms/preview</c>).</summary>
    private static bool Overlay(ReadOnlySpan<char> attribute) =>
        attribute.Equals("alt", StringComparison.OrdinalIgnoreCase) || attribute.Equals("title", StringComparison.OrdinalIgnoreCase)
        || attribute.Equals("aria-label", StringComparison.OrdinalIgnoreCase);

    private static string Name(string html, int at)
    {
        var end = at;
        while (end < html.Length && (char.IsAsciiLetterOrDigit(html[end]) || html[end] == '-'))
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
