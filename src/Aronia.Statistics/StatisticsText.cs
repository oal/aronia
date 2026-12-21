using System.Globalization;
using System.Text;
using Aronia.AspNetCore;

namespace Aronia.Statistics;

/// <summary>
/// What is kept of the texts strangers send (docs/plans/statistics.md, item 6), and nothing else: a term, a path or a host,
/// cleaned, or null when it is dropped because it could say who somebody is. The one implementation, held by
/// tests/fixtures/statistics/text.json.
/// </summary>
public static class StatisticsText
{
    /// <summary>The longest term kept.</summary>
    public const int MaxTerm = 100;

    /// <summary>The longest path kept.</summary>
    public const int MaxPath = 512;

    /// <summary>A searched term as it is counted, or null when it isn't.</summary>
    public static string? Term(string? text)
    {
        if (Compose(text) is not { } composed)
        {
            return null;
        }
        var clean = new StringBuilder(composed.Length);
        foreach (var rune in composed.EnumerateRunes())
        {
            // Line breaks, bidirectional marks and characters without a width would let two terms look like one.
            if (Rune.IsWhiteSpace(rune) || IsHidden(rune))
            {
                if (clean.Length > 0 && clean[^1] != ' ')
                {
                    clean.Append(' ');
                }
                continue;
            }
            clean.Append(Rune.ToLowerInvariant(rune));
        }
        var term = clean.ToString().TrimEnd(' ');
        return term.Length is 0 or > MaxTerm || term.Contains('@') || !term.EnumerateRunes().Any(Rune.IsLetterOrDigit) || HasNumber(term) ? null : term;
    }

    /// <summary>A missing address's path as it is counted, or null when it isn't.</summary>
    public static string? Path(string? text)
    {
        if (text is null || !text.StartsWith('/'))
        {
            return null;
        }
        var end = text.AsSpan().IndexOfAny('?', '#');
        if (Compose(Decode(end < 0 ? text : text[..end])) is not { } path)
        {
            return null;
        }
        path = path.TrimEnd('/');
        if (path.Length == 0)
        {
            return "/";
        }
        if (path.Length > MaxPath || path.Contains('@') || path.EnumerateRunes().Any(IsHidden) || Under(path, "/__aronia") || Under(path, "/.well-known"))
        {
            return null;
        }
        var segments = path.Split('/');
        return HasExtension(segments[^1]) || segments.Any(NamesSomebody) ? null : path;
    }

    /// <summary>A referrer's host as it is counted, without its port and a leading <c>www.</c>; empty when it names none.</summary>
    public static string Referrer(string? text) => Host(text) is { } host && host.Contains('.', StringComparison.Ordinal) ? host : "";

    /// <summary>A host name in ASCII and lower case, without its port and a leading <c>www.</c>, or null when it isn't one (an IP address isn't).</summary>
    internal static string? Host(string? text)
    {
        if (SiteOrigins.Parse(text ?? "") is not { Host: var host } || host.Length is 0 or > 253 || Uri.CheckHostName(host) != UriHostNameType.Dns)
        {
            return null;
        }
        return host.StartsWith("www.", StringComparison.Ordinal) && host.IndexOf('.', 4) > 0 ? host[4..] : host;
    }

    /// <summary>The text in NFC, or null when it is none (half a surrogate pair).</summary>
    private static string? Compose(string? text)
    {
        if (text is null)
        {
            return null;
        }
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsSurrogate(text[i]) && !(i + 1 < text.Length && char.IsSurrogatePair(text[i], text[++i])))
            {
                return null;
            }
        }
        return text.Normalize(NormalizationForm.FormC);
    }

    private static bool IsHidden(Rune rune) => Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format
        or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;

    /// <summary>Eight digits in a row, however they are grouped: a phone, account or identity number.</summary>
    private static bool HasNumber(string term)
    {
        var digits = 0;
        foreach (var c in term)
        {
            if (char.IsDigit(c))
            {
                if (++digits == 8)
                {
                    return true;
                }
            }
            else if (c is not (' ' or '.' or '-' or '+' or '(' or ')' or '/'))
            {
                digits = 0;
            }
        }
        return false;
    }

    private static readonly UTF8Encoding Strict = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>Percent-decodes once, as UTF-8; the text as it was when that isn't what it is.</summary>
    private static string Decode(string path)
    {
        if (!path.Contains('%', StringComparison.Ordinal))
        {
            return path;
        }
        try
        {
            var bytes = Strict.GetBytes(path);
            var length = 0;
            for (var i = 0; i < bytes.Length; i++)
            {
                if (bytes[i] != '%')
                {
                    bytes[length++] = bytes[i];
                    continue;
                }
                if (i + 2 >= bytes.Length || !char.IsAsciiHexDigit((char)bytes[i + 1]) || !char.IsAsciiHexDigit((char)bytes[i + 2]))
                {
                    return path;
                }
                bytes[length++] = (byte)((Convert.ToInt32(((char)bytes[i + 1]).ToString(), 16) << 4) | Convert.ToInt32(((char)bytes[i + 2]).ToString(), 16));
                i += 2;
            }
            return Strict.GetString(bytes, 0, length);
        }
        catch (ArgumentException)
        {
            return path;
        }
    }

    private static bool Under(string path, string root) =>
        path.StartsWith(root, StringComparison.OrdinalIgnoreCase) && (path.Length == root.Length || path[root.Length] == '/');

    /// <summary>A file's extension: up to ten letters and digits after the last dot, not digits alone (<c>/v1.2</c> is a page).</summary>
    private static bool HasExtension(string segment)
    {
        var dot = segment.LastIndexOf('.');
        if (dot < 0)
        {
            return false;
        }
        var extension = segment[(dot + 1)..];
        return extension.Length is > 0 and <= 10 && extension.All(char.IsAsciiLetterOrDigit) && extension.Any(char.IsAsciiLetter)
            && !extension.Equals("html", StringComparison.OrdinalIgnoreCase) && !extension.Equals("htm", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A long number, an id or what looks like a token in a link.</summary>
    private static bool NamesSomebody(string segment) =>
        (segment.Length >= 9 && segment.All(char.IsDigit))
        || Guid.TryParse(segment, out _)
        || (segment.Length >= 20 && !segment.Contains('-') && segment.Any(char.IsLetter) && segment.Any(char.IsDigit));
}
