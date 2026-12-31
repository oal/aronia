using System.Globalization;
using System.Text;
using Aronia.AspNetCore;

namespace Aronia.Statistics;

/// <summary>
/// What is kept of the texts strangers send (docs/spec/09-security.md#statistics), and nothing else: a term, a path or a host,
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
        return term.Length is 0 or > MaxTerm || HasAt(term) || !term.EnumerateRunes().Any(Rune.IsLetterOrDigit) || HasNumber(term, 8, dates: false) ? null : term;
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
        if (path.Length > MaxPath || HasAt(path) || path.EnumerateRunes().Any(IsHidden) || Under(path, "/__aronia") || Under(path, "/.well-known"))
        {
            return null;
        }
        var segments = path.Split('/');
        return IsFile(segments[^1]) || segments.Any(static s => s.StartsWith('.') || NamesSomebody(s)) ? null : path;
    }

    /// <summary>
    /// A counted path as a URL has it, which is how resolve reads one: it is counted decoded, so a <c>%</c>, <c>?</c> or <c>#</c> in it is a
    /// character, but for one that couldn't be decoded, whose <c>%</c> is as it was asked for. A <c>*</c> is encoded, as a redirect from
    /// <c>/a/*</c> is from everything below, and so is white space at the end, which a field loses. The admin's <c>writtenPath</c> is the same.
    /// </summary>
    internal static string Written(string path)
    {
        var written = (Decode(path) == path ? path : path.Replace("%", "%25", StringComparison.Ordinal))
            .Replace("?", "%3F", StringComparison.Ordinal).Replace("#", "%23", StringComparison.Ordinal).Replace("*", "%2A", StringComparison.Ordinal);
        var end = written.TrimEnd().Length;
        return written[..end] + Uri.EscapeDataString(written[end..]);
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

    /// <summary>What an at sign is escaped as, the fullwidth and the small one included.</summary>
    private static readonly string[][] EscapedAts = [["40"], ["EF", "BC", "A0"], ["EF", "B9", "AB"]];

    /// <summary>An at sign, also of another width or still escaped (<c>%40</c>, <c>%2540</c>: escaped more than once): an email address.</summary>
    private static bool HasAt(string text)
    {
        if (text.AsSpan().IndexOfAny('@', '\uff20', '\ufe6b') >= 0)
        {
            return true;
        }
        for (var i = text.IndexOf('%', StringComparison.Ordinal); i >= 0; i = text.IndexOf('%', i + 1))
        {
            foreach (var at in EscapedAts)
            {
                if (StartsEscaped(text.AsSpan(i), at))
                {
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>Whether a text begins with these bytes, each escaped once or more.</summary>
    private static bool StartsEscaped(ReadOnlySpan<char> text, string[] bytes)
    {
        foreach (var hex in bytes)
        {
            if (!text.StartsWith("%", StringComparison.Ordinal))
            {
                return false;
            }
            text = text[1..];
            while (text.StartsWith("25", StringComparison.Ordinal))
            {
                text = text[2..];
            }
            if (!text.StartsWith(hex, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            text = text[2..];
        }
        return true;
    }

    /// <summary>
    /// Enough digits in a row, however they are grouped, for a phone, account or identity number. Two years beside each other
    /// (<c>2026/2027</c>) are none, nor is a date with <paramref name="dates"/> (an address often begins with one; a searched one
    /// may be a birth date), with at most two digits more (<c>2026-05-17-10-ting</c>), nor there a standard and its year
    /// (<c>iso-27001-2022</c>). A <c>+</c> says it is a phone number.
    /// </summary>
    private static bool HasNumber(string text, int least, bool dates)
    {
        var groups = new List<string>();
        var phone = false;
        var start = -1;
        for (var i = 0; i <= text.Length; i++)
        {
            if (i < text.Length && char.IsDigit(text[i]))
            {
                start = start < 0 ? i : start;
                continue;
            }
            if (start >= 0)
            {
                groups.Add(string.Concat(text[start..i].Select(c => (char)('0' + (int)char.GetNumericValue(c)))));
                start = -1;
            }
            if (i < text.Length && (text[i] is ' ' or '.' or '+' or '(' or ')' or '/' or '_' || char.GetUnicodeCategory(text[i]) == UnicodeCategory.DashPunctuation))
            {
                phone |= text[i] == '+';
                continue;
            }
            if (groups.Sum(g => g.Length) is var digits && digits >= least && (phone || digits - Said(groups, dates) > 2))
            {
                return true;
            }
            groups.Clear();
            phone = false;
        }
        return false;
    }

    /// <summary>How many of the digits are two years beside each other, or a date, or a short number with its year.</summary>
    private static int Said(List<string> groups, bool dates)
    {
        if (dates && groups is [{ Length: <= 5 } number, { Length: <= 5 } year] && (IsYear(number) || IsYear(year)))
        {
            return number.Length + year.Length;
        }
        for (var i = 0; i < groups.Count; i++)
        {
            if (i + 1 < groups.Count && IsYear(groups[i]) && IsYear(groups[i + 1])
                || dates && (groups[i] is { Length: 8 } day && IsDate(day[..4], day[4..6], day[6..])
                    || i + 2 < groups.Count && (IsDate(groups[i], groups[i + 1], groups[i + 2]) || IsDate(groups[i + 2], groups[i + 1], groups[i]))))
            {
                return 8;
            }
        }
        return 0;
    }

    private static bool IsYear(string group) => group.Length == 4 && group[..2] is "19" or "20";

    private static bool IsDate(string year, string month, string day) => IsYear(year)
        && DateOnly.TryParseExact($"{year}-{month}-{day}", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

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

    /// <summary>
    /// What a file's name ends in. Not every ending is one: <c>/asp.net</c>, <c>/node.js</c> and <c>/docs/v1.2</c> are pages, and so are
    /// <c>.html</c> and <c>.htm</c>. Only addresses that answered with a page are here at all, so a miss lists a file, and nothing more.
    /// </summary>
    private static readonly HashSet<string> FileExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        // Pictures, sound and film.
        "apng", "avif", "bmp", "cur", "eps", "gif", "heic", "ico", "jfif", "jpeg", "jpg", "png", "psd", "svg", "svgz", "tif", "tiff", "webp",
        "aac", "flac", "m4a", "mid", "mp3", "oga", "ogg", "opus", "wav", "weba", "3gp", "avi", "flv", "m3u8", "m4v", "mkv", "mov", "mp4", "mpeg", "mpg", "ogv", "swf", "vtt", "webm", "wmv",
        // Documents and data.
        "csv", "doc", "docm", "docx", "dot", "dotx", "epub", "ics", "key", "mobi", "numbers", "odp", "ods", "odt", "pages", "pdf", "pps", "ppsx", "ppt", "pptx", "ps", "rtf", "txt", "vcf", "xls",
        "xlsm", "xlsx", "atom", "geojson", "gpx", "json", "json5", "jsonl", "jsonld", "kml", "md", "mdx", "ndjson", "parquet", "rdf", "rss", "toml", "tsv", "wsdl", "xml", "xsd", "xsl", "yaml", "yml",
        // What a page is made of, and what makes one.
        "cjs", "css", "eot", "jsx", "less", "map", "mjs", "otf", "sass", "scss", "ts", "tsx", "ttf", "wasm", "webmanifest", "woff", "woff2",
        "ashx", "asmx", "asp", "aspx", "axd", "bat", "cfm", "cgi", "class", "cmd", "do", "dll", "exe", "jsp", "jspx", "lua", "phar", "php", "php3", "php4", "php5", "php7", "phtml", "pl", "py", "rb", "sh", "shtml", "vbs",
        // What scanners look for.
        "7z", "apk", "bak", "backup", "bin", "bz2", "cab", "cer", "cfg", "conf", "config", "crt", "db", "deb", "dmg", "dump", "env", "gz", "img", "inc", "ini", "iso", "jar", "lock", "log", "msi", "old", "orig",
        "p12", "pem", "pfx", "pkg", "properties", "rar", "rpm", "save", "sql", "sqlite", "sqlite3", "swo", "swp", "tar", "tgz", "tmp", "war", "xz", "zip",
    };

    /// <summary>
    /// The names a site's own scripts go by. <c>.js</c> alone doesn't tell: <c>/node.js</c> and <c>/docs/vue.js</c> are pages about
    /// a library. A name of letters alone that isn't one of these is a page's; any other (<c>index-4f2a9c.js</c>, <c>jquery.min.js</c>) a script's.
    /// </summary>
    private static readonly HashSet<string> ScriptNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "ads", "analytics", "app", "bundle", "chunk", "client", "common", "config", "custom", "env", "functions", "gtag", "gtm", "index", "init", "jquery", "main", "plugins", "polyfills", "runtime", "script", "scripts",
        "settings", "site", "sw", "swiper", "tracking", "vendor", "vendors", "worker",
    };

    private static bool IsFile(string segment)
    {
        var dot = segment.LastIndexOf('.');
        if (dot < 0)
        {
            return false;
        }
        var (name, extension) = (segment[..dot], segment[(dot + 1)..]);
        return extension.Equals("js", StringComparison.OrdinalIgnoreCase) ? !name.All(char.IsLetter) || ScriptNames.Contains(name) : FileExtensions.Contains(extension);
    }

    /// <summary>The fewest characters a token in a link is told from a word by.</summary>
    private const int ShortestToken = 20;

    /// <summary>A long number, an id or what looks like a token in a link.</summary>
    private static bool NamesSomebody(string segment) => HasNumber(segment, 9, dates: true) || Guid.TryParse(segment, out _) || IsToken(segment);

    /// <summary>
    /// Whether a segment looks made up by a machine: letters and digits, 20 or more characters, and either a part without a
    /// separator that long, or, however <c>-</c> and <c>_</c> divide it (base64url has both), a new kind of character in more than a
    /// quarter of its places. Words, years and model numbers (<c>sony-wh-1000xm5-vs-wh-1000xm4</c>) change kind seldom.
    /// </summary>
    private static bool IsToken(string segment)
    {
        if (segment.Length < ShortestToken || !segment.Any(char.IsLetter) || !segment.Any(char.IsDigit))
        {
            return false;
        }
        var (characters, changes) = (0, 0);
        foreach (var part in segment.Split('-', '_', '.', '~', ' '))
        {
            if (part.Length >= ShortestToken && part.Any(char.IsLetter) && part.Any(char.IsDigit))
            {
                return true;
            }
            characters += part.Length;
            for (var i = 1; i < part.Length; i++)
            {
                // A capital and small letters after it are a word's beginning ("MyVeryLongTitle").
                var word = char.IsUpper(part[i - 1]) && char.IsLower(part[i]) && (i == 1 || i + 1 < part.Length && char.IsLower(part[i + 1]));
                changes += !word && Kind(part[i - 1]) != Kind(part[i]) ? 1 : 0;
            }
        }
        return changes * 4 > characters;
    }

    private static int Kind(char c) => char.IsDigit(c) ? 0 : char.IsUpper(c) ? 1 : char.IsLetter(c) ? 2 : 3;
}
