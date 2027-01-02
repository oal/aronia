using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

#if ARONIA_CLI
namespace Aronia.Cli.Content;
#else
namespace Aronia.Content;
#endif

/// <summary>A construct the Markdown had that rich text can't express, and where: a 1-based line and column of the source (a tab counts as four columns) and the top-level block it ended up in.</summary>
public sealed record MarkdownIssue(string Kind, int Line, int Column, int Block);

/// <summary>An internal link (<c>aronia:&lt;id&gt;</c>, or <c>aronia:$key</c> with the key it was written with) and where it is in the Markdown, so a reference error can point into the source.</summary>
public sealed record MarkdownLink(string Id, int Line, int Column, string? Key = null);

/// <summary>What <see cref="Markdown.ToRichText"/> returns: the document, and the constructs it couldn't express.</summary>
/// <param name="Document">A rich-text document (schema version 1), still to be validated like any other input.</param>
/// <param name="Unsupported">One entry per kind of construct kept as text or dropped, sorted: <c>directive</c>, <c>html</c>, <c>image</c>, <c>keyLink</c>, <c>nesting</c>, <c>tableAlignment</c>, <c>unsafeLink</c>.</param>
public sealed record MarkdownResult(JsonObject Document, IReadOnlyList<string> Unsupported)
{
    /// <summary>Each unsupported construct with its place in the source (at most <see cref="Markdown.MaxIssues"/>).</summary>
    public IReadOnlyList<MarkdownIssue> Issues { get; init; } = [];

    /// <summary>The internal links, in source order.</summary>
    public IReadOnlyList<MarkdownLink> Links { get; init; } = [];
}

/// <summary>Markdown that would convert to a document with more nodes than its limit, or larger than <see cref="Markdown.MaxOutput"/> allows.</summary>
public sealed class MarkdownTooLargeException(string message) : Exception(message)
{
    /// <summary>Whether the node limit was passed (rather than the output budget).</summary>
    public bool TooManyNodes { get; init; }
}

/// <summary>
/// Markdown into the rich-text AST (docs/spec/07-frontend.md#rich-text, ADR 0007): the GFM subset that maps onto the
/// schema, the same parser as <c>fromMarkdown</c> in <c>@aronia-cms/richtext</c>, line for line, so <c>{ "$markdown": "…" }</c>
/// input (06, 08) gives the document a front end's conversion would. ATX headings, paragraphs, hard breaks, bullet and
/// ordered lists (nested), block quotes, fenced code with a language, thematic breaks, pipe tables, bold, italic, strike,
/// inline code, links with titles (<c>aronia:&lt;id&gt;</c> is an internal link), autolinks, and directives for
/// components at the top level (<c>:::callout{#k1 tone=tip}</c> … <c>:::</c>, docs/spec/07-frontend.md#rich-text). Raw
/// HTML, images, unsafe links, table alignment, directives that aren't at the top level or well formed, and containers
/// nested deeper than <see cref="MaxNesting"/> are kept as text or dropped and reported. tests/fixtures/richtext/markdown holds the cases both implementations run.
/// </summary>
/// <remarks>
/// Input can't drive the time or the size: nothing recurses deeper than <see cref="MaxNesting"/>, every inline
/// construct is matched in one pass (brackets on a stack as CommonMark does, link destinations looked up in indexes of
/// the text, emphasis delimiters on a stack with per-kind bottoms, marks applied by one sweep), and the document may
/// not grow past its node limit (<see cref="DefaultMaxNodes"/> unless the caller passes the host's) or
/// <see cref="MaxOutput"/> (<see cref="MarkdownTooLargeException"/>, as soon as either is passed). Whitespace is one explicit class
/// (<see cref="IsSpace"/>) in both implementations. The regexes are linear too, so they have no limit on the clock, which a paused thread would pass.
/// </remarks>
public static partial class Markdown
{
    /// <summary>The URL scheme of an internal link: <c>[the guide](aronia:0195f3a2-…)</c>.</summary>
    public const string InternalLinkScheme = "aronia:";

    /// <summary>
    /// What starts an internal link that names its entry by a plan's key: <c>[routes](aronia:$routes)</c>. Only a
    /// conversion given the keys (a plan's apply, <c>keys</c>) resolves one; anything else keeps its text and reports
    /// <c>keyLink</c>. An anchor may follow the key (<c>aronia:$routes#intro</c>); a query belongs to the <c>aronia:&lt;id&gt;</c> form.
    /// </summary>
    public const string KeyLinkPrefix = "aronia:$";

    /// <summary>The key of a key link (<c>aronia:$routes</c> or <c>aronia:$routes#intro</c> is <c>routes</c>; <c>aronia:$</c> is an empty key, which no key resolves), or null when <paramref name="href"/> isn't one.</summary>
    public static string? KeyOfLink(string href)
    {
        if (!href.StartsWith(KeyLinkPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        var rest = href[KeyLinkPrefix.Length..];
        var hash = rest.IndexOf('#');
        return hash < 0 ? rest : rest[..hash];
    }

    private static bool TryNormalizeLinkPart(string? raw, char prefix, out string? part)
    {
        part = null;
        if (raw is null)
        {
            return true;
        }
        var start = 0;
        while (start < raw.Length && raw[start] == prefix)
        {
            start++;
        }
        var text = raw[start..];
        if (!IsSafeLinkPart(text))
        {
            return false;
        }
        if (text.Length > 0)
        {
            part = text;
        }
        return true;
    }

    /// <summary>Whether a link's query or anchor can be written inside a Markdown link destination and a URL unchanged.</summary>
    internal static bool IsSafeLinkPart(string text) => text.All(IsSafeLinkPartChar);

    /// <summary>Whether a character can sit in a link's query or anchor inside a Markdown destination and a URL unchanged.</summary>
    internal static bool IsSafeLinkPartChar(char c) => c is not ('#' or '(' or ')' or '<' or '>') && !char.IsWhiteSpace(c) && !char.IsControl(c);

    /// <summary><c>aronia:&lt;id&gt;?&lt;query&gt;#&lt;anchor&gt;</c>: the id (lowercase), the query and the anchor.</summary>
    private static bool TryParseInternalId(string href, out string id, out string? query, out string? anchor)
    {
        id = "";
        query = null;
        anchor = null;
        if (!href.StartsWith(InternalLinkScheme, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        var rest = href[InternalLinkScheme.Length..];
        var hash = rest.IndexOf('#');
        var beforeHash = hash < 0 ? rest : rest[..hash];
        if (!TryNormalizeLinkPart(hash < 0 ? null : rest[(hash + 1)..], '#', out anchor))
        {
            return false;
        }
        var question = beforeHash.IndexOf('?');
        var baseId = question < 0 ? beforeHash : beforeHash[..question];
        if (!TryNormalizeLinkPart(question < 0 ? null : beforeHash[(question + 1)..], '?', out query) || !Uuid().IsMatch(baseId))
        {
            return false;
        }
        id = baseId.ToLowerInvariant();
        return true;
    }

    /// <summary><c>aronia:$&lt;key&gt;#&lt;anchor&gt;</c>: the key and the anchor.</summary>
    private static bool TryParseKeyLink(string href, out string key, out string? anchor)
    {
        key = "";
        anchor = null;
        if (KeyOfLink(href) is not { } parsed)
        {
            return false;
        }
        var hash = href.IndexOf('#', KeyLinkPrefix.Length);
        if (!TryNormalizeLinkPart(hash < 0 ? null : href[(hash + 1)..], '#', out anchor))
        {
            return false;
        }
        key = parsed;
        return true;
    }

    /// <summary>
    /// Whether a key can be a key link: no whitespace or control characters, and none of <c>#</c> (it starts an anchor),
    /// <c>&lt;</c>, <c>&gt;</c>, <c>\</c>, brackets, parentheses, backticks or <c>|</c> (a table cell's end), so it is written bare and reads back as itself, in a table too.
    /// </summary>
    public static bool IsLinkableKey(string key) => key.Length > 0 && !key.Any(c => IsSpace(c) || char.IsControl(c) || c is '#' or '<' or '>' or '\\' or '(' or ')' or '[' or ']' or '`' or '|');

    /// <summary>The longest <c>$markdown</c> value a write takes, in UTF-16 code units (06).</summary>
    public const int MaxLength = 200_000;

    /// <summary>How deep block quotes and list items nest; deeper markers stay text (<c>nesting</c>). Keeps documents within the validator's depth (<c>RichTextValidator.MaxDepth</c>).</summary>
    public const int MaxNesting = 6;

    /// <summary>The most a document may cost (a node 16, a text node its text, a mark 16 plus a link's href and title).</summary>
    public const int MaxOutput = 4_000_000;

    /// <summary>
    /// The most nodes a converted document may have unless the caller passes another, the document and a directive's
    /// body included: a part's rich-text limit (<c>Aronia:RichText:MaxNodes</c>, 06). A write passes what is left of
    /// its part's budget.
    /// </summary>
    public const int DefaultMaxNodes = 50_000;

    /// <summary>The most issues reported with a place.</summary>
    public const int MaxIssues = 100;

    private const string Punctuation = "!\"#$%&'()*+,-./:;<=>?@[\\]^_`{|}~";

    /// <summary>Whitespace, the same in both implementations: tab to carriage return, space, U+0085, Unicode space separators, and the line and paragraph separators (not U+FEFF).</summary>
    public static bool IsSpace(char ch) => ch is (>= '\t' and <= '\r') or ' ' or '\u0085' or '\u00a0' or '\u1680' or (>= '\u2000' and <= '\u200a')
        or '\u2028' or '\u2029' or '\u202f' or '\u205f' or '\u3000';

    /// <summary>
    /// True for <c>https</c>, <c>http</c>, <c>mailto</c> and <c>tel</c> URLs and for relative paths: the links rich text
    /// keeps (the validator's rule, and <c>isSafeHref</c> in <c>@aronia-cms/richtext</c>). What a browser would read as
    /// something else than it looks like is neither: it takes <c>\</c> for <c>/</c> (so <c>/\host</c> is another host) and
    /// drops tabs and line breaks. tests/fixtures/links/cases.json holds both.
    /// </summary>
    public static bool IsSafeHref(string href)
    {
        // Trimmed as Markdown trims (the same whitespace class in both implementations).
        var start = 0;
        var end = href.Length;
        while (start < end && IsSpace(href[start]))
        {
            start++;
        }
        while (end > start && IsSpace(href[end - 1]))
        {
            end--;
        }
        var trimmed = href[start..end];
        if (trimmed.Length == 0 || trimmed[0] < ' ')
        {
            // Browsers skip control characters before an address.
            return false;
        }
        if (trimmed[0] is '/' or '\\')
        {
            var read = trimmed.AsSpan().IndexOfAny('\t', '\n', '\r') < 0 ? trimmed : string.Concat(trimmed.Where(c => c is not ('\t' or '\n' or '\r')));
            // Protocol-relative (//host/…): https, when a host follows and no \ hides it. @aronia-cms/richtext's isSafeHref is the same rule.
            return read.Length < 2 || read[1] is not ('/' or '\\')
                || (read.StartsWith("//", StringComparison.Ordinal) && read.Length > 2 && read[2] is not ('/' or '\\'));
        }
        if (trimmed[0] is '#' or '?')
        {
            return true;
        }
        var colon = trimmed.IndexOf(':');
        if (colon < 0)
        {
            // A relative path such as "guide/intro".
            return true;
        }
        var scheme = trimmed[..(colon + 1)].ToLowerInvariant();
        return scheme is "https:" or "http:" or "mailto:" or "tel:";
    }

    internal static string Trim(string s)
    {
        var start = 0;
        var end = s.Length;
        while (start < end && IsSpace(s[start]))
        {
            start++;
        }
        while (end > start && IsSpace(s[end - 1]))
        {
            end--;
        }
        return start == 0 && end == s.Length ? s : s[start..end];
    }

    internal static int LeadingSpace(string s)
    {
        var n = 0;
        while (n < s.Length && IsSpace(s[n]))
        {
            n++;
        }
        return n;
    }

    /// <summary>
    /// Parses Markdown into a rich-text document of at most <paramref name="maxNodes"/> nodes. <paramref name="keys"/>
    /// resolves key links (<c>aronia:$routes</c>) to their entries' ids; without it, or when it returns null, a key link
    /// keeps its text and is reported (<c>keyLink</c>).
    /// </summary>
    /// <exception cref="MarkdownTooLargeException">The document would have more than <paramref name="maxNodes"/> nodes, or be larger than <see cref="MaxOutput"/>; thrown as soon as it would.</exception>
    public static MarkdownResult ToRichText(string markdown, int maxNodes = DefaultMaxNodes, Func<string, Guid?>? keys = null)
    {
        var parser = new Parser(maxNodes, keys);
        var raw = markdown.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Replace("\t", "    ", StringComparison.Ordinal).Split('\n');
        var lines = new Line[raw.Length];
        for (var n = 0; n < raw.Length; n++)
        {
            lines[n] = new Line(raw[n], n + 1, 1);
        }
        var content = parser.ParseBlocks(lines, 0);
        var doc = new JsonObject { ["type"] = "doc", ["attrs"] = new JsonObject { ["schemaVersion"] = 1 }, ["content"] = content };
        return new MarkdownResult(doc, [.. parser.Unsupported]) { Issues = parser.Issues, Links = parser.Links };
    }

    /// <summary>A line of the source (after a container's markers were taken off): its text, line number, the column its first character had, and whether it was taken as a lazy continuation.</summary>
    private readonly record struct Line(string Text, int Number, int Column, bool Lazy = false)
    {
        public Line From(int offset) => new(Text[offset..], Number, Column + offset, Lazy);
    }

    // Line matchers, written out so they stay linear and read the same in both implementations.

    [GeneratedRegex(@"\G<([a-zA-Z][a-zA-Z0-9+.-]{1,31}:[^\t-\r \u0085\u00a0\u1680\u2000-\u200a\u2028\u2029\u202f\u205f\u3000<>]*)>")]
    private static partial Regex AutoLink();

    [GeneratedRegex(@"\G<([a-zA-Z0-9.!#$%&'*+/=?^_`{|}~-]+@[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?(?:\.[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?)*)>")]
    private static partial Regex EmailLink();

    [GeneratedRegex(@"\G</?[A-Za-z][A-Za-z0-9-]*(?:[\t-\r \u0085\u00a0\u1680\u2000-\u200a\u2028\u2029\u202f\u205f\u3000][^<>]*)?/?>")]
    private static partial Regex Html();

    [GeneratedRegex(@"^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\z")]
    private static partial Regex Uuid();

    private static bool IsBlank(string line)
    {
        foreach (var ch in line)
        {
            if (ch != ' ')
            {
                return false;
            }
        }
        return true;
    }

    private static int Indentation(string line)
    {
        var n = 0;
        while (n < line.Length && line[n] == ' ')
        {
            n++;
        }
        return n;
    }

    /// <summary>Up to three spaces of indentation.</summary>
    private static int Indent3(string line)
    {
        var p = 0;
        while (p < line.Length && p < 3 && line[p] == ' ')
        {
            p++;
        }
        return p;
    }

    private sealed record FenceMarker(int Indent, string Marker, string Language);

    /// <summary><c>```lang</c> or <c>~~~</c>: up to three spaces, three or more of one fence character, an info string without backticks.</summary>
    private static FenceMarker? FenceOf(string line)
    {
        var p = Indent3(line);
        if (p >= line.Length || line[p] is not ('`' or '~'))
        {
            return null;
        }
        var start = p;
        var ch = line[p];
        while (p < line.Length && line[p] == ch)
        {
            p++;
        }
        if (p - start < 3 || line.IndexOf('`', p) >= 0)
        {
            return null;
        }
        var q = p;
        while (q < line.Length && line[q] == ' ')
        {
            q++;
        }
        var end = q;
        while (end < line.Length && line[end] != ' ')
        {
            end++;
        }
        return new FenceMarker(start, line[start..p], line[q..end]);
    }

    private sealed record HeadingMarker(int Level, string Text, int Offset);

    /// <summary>An ATX heading: up to three spaces, one to six <c>#</c>, then the end or a space; the text without its spaces around.</summary>
    private static HeadingMarker? HeadingOf(string line)
    {
        var p = Indent3(line);
        var start = p;
        while (p < line.Length && line[p] == '#')
        {
            p++;
        }
        var level = p - start;
        if (level is 0 or > 6 || (p < line.Length && line[p] != ' '))
        {
            return null;
        }
        while (p < line.Length && line[p] == ' ')
        {
            p++;
        }
        var end = line.Length;
        while (end > p && line[end - 1] == ' ')
        {
            end--;
        }
        return new HeadingMarker(level, line[p..end], p);
    }

    /// <summary>A heading's text without a closing sequence of <c>#</c> (one that follows a space).</summary>
    private static string WithoutClosingHashes(string text)
    {
        var end = text.Length;
        while (end > 0 && text[end - 1] == '#')
        {
            end--;
        }
        if (end == 0)
        {
            return "";
        }
        if (end == text.Length || text[end - 1] != ' ')
        {
            return text;
        }
        while (end > 0 && text[end - 1] == ' ')
        {
            end--;
        }
        return text[..end];
    }

    /// <summary>A thematic break: up to three spaces, then three or more of one of <c>- * _</c>, spaces between allowed.</summary>
    private static bool IsRule(string line)
    {
        var p = Indent3(line);
        if (p >= line.Length || line[p] is not ('-' or '*' or '_'))
        {
            return false;
        }
        var ch = line[p];
        var count = 0;
        for (; p < line.Length; p++)
        {
            if (line[p] == ch)
            {
                count++;
            }
            else if (line[p] != ' ')
            {
                return false;
            }
        }
        return count >= 3;
    }

    /// <summary>The length of a block quote marker (up to three spaces, <c>&gt;</c>, an optional space), or -1.</summary>
    private static int QuoteMarker(string line)
    {
        var p = Indent3(line);
        if (p >= line.Length || line[p] != '>')
        {
            return -1;
        }
        p++;
        return p < line.Length && line[p] == ' ' ? p + 1 : p;
    }

    /// <summary>A table's delimiter row: <c>| --- | :-: |</c>, outer pipes optional.</summary>
    private static bool IsSeparator(string line)
    {
        var p = Indent3(line);
        if (p < line.Length && line[p] == '|')
        {
            p++;
        }
        while (true)
        {
            while (p < line.Length && line[p] == ' ')
            {
                p++;
            }
            if (p < line.Length && line[p] == ':')
            {
                p++;
            }
            var dashes = p;
            while (p < line.Length && line[p] == '-')
            {
                p++;
            }
            if (p == dashes)
            {
                return false;
            }
            if (p < line.Length && line[p] == ':')
            {
                p++;
            }
            while (p < line.Length && line[p] == ' ')
            {
                p++;
            }
            if (p == line.Length)
            {
                return true;
            }
            if (line[p] != '|')
            {
                return false;
            }
            p++;
            while (p < line.Length && line[p] == ' ')
            {
                p++;
            }
            if (p == line.Length)
            {
                return true;
            }
        }
    }

    private sealed record ListMarker(bool IsOrdered, string Marker, int Start, int ContentIndent, string Rest, int RestOffset);

    private static ListMarker? ListMarkerOf(string line)
    {
        var p = Indent3(line);
        var indent = p;
        if (p < line.Length && line[p] is '-' or '*' or '+')
        {
            var marker = line[p].ToString();
            p++;
            var q = p;
            while (q < line.Length && line[q] == ' ')
            {
                q++;
            }
            var spaces = q - p;
            if ((spaces > 0 || q == line.Length) && !IsRule(line))
            {
                var width = spaces is 0 or > 4 ? 1 : spaces;
                return spaces > 4
                    ? new ListMarker(false, marker, 1, indent + 1 + width, new string(' ', spaces - 1) + line[q..], q - (spaces - 1))
                    : new ListMarker(false, marker, 1, indent + 1 + width, line[q..], q);
            }
            return null;
        }
        var digits = p;
        while (p < line.Length && p - digits < 10 && line[p] is >= '0' and <= '9')
        {
            p++;
        }
        var count = p - digits;
        if (count is 0 or > 9 || p >= line.Length || line[p] is not ('.' or ')'))
        {
            return null;
        }
        var delimiter = line[p].ToString();
        var number = int.Parse(line.AsSpan(digits, count), CultureInfo.InvariantCulture);
        p++;
        var r = p;
        while (r < line.Length && line[r] == ' ')
        {
            r++;
        }
        var gap = r - p;
        if (gap == 0 && r < line.Length)
        {
            return null;
        }
        var w = gap is 0 or > 4 ? 1 : gap;
        return gap > 4
            ? new ListMarker(true, delimiter, number, indent + count + 1 + w, new string(' ', gap - 1) + line[r..], r - (gap - 1))
            : new ListMarker(true, delimiter, number, indent + count + 1 + w, line[r..], r);
    }

    /// <summary>A table row's cells, with where each starts in the line: outer pipes dropped, <c>\|</c> kept as a pipe.</summary>
    private static List<(string Text, int Offset)> Cells(string line)
    {
        var start = LeadingSpace(line);
        var end = line.Length;
        while (end > start && IsSpace(line[end - 1]))
        {
            end--;
        }
        if (start < end && line[start] == '|')
        {
            start++;
        }
        if (end > start && line[end - 1] == '|' && !(end - 2 >= start && line[end - 2] == '\\'))
        {
            end--;
        }
        var cells = new List<(string, int)>();
        var cellStart = start;
        var escaped = false;
        void Add(int cellEnd)
        {
            var text = line[cellStart..cellEnd];
            if (escaped)
            {
                // Every pipe in the cell is an escaped one.
                text = text.Replace("\\|", "|", StringComparison.Ordinal);
                escaped = false;
            }
            cells.Add((Trim(text), cellStart + LeadingSpace(text)));
        }
        for (var i = start; i < end; i++)
        {
            var ch = line[i];
            if (ch == '\\' && i + 1 < end && line[i + 1] == '|')
            {
                escaped = true;
                i++;
            }
            else if (ch == '|')
            {
                Add(i);
                cellStart = i + 1;
            }
        }
        Add(end);
        return cells;
    }

    private static bool IsTableStartLines(Line first, Line second) =>
        !first.Lazy && !second.Lazy
        && first.Text.Contains('|', StringComparison.Ordinal) && second.Text.Contains('-', StringComparison.Ordinal)
        && IsSeparator(second.Text) && Cells(first.Text).Count == Cells(second.Text).Count;

    private static bool IsTableStart(Line[] lines, int i) =>
        i + 1 < lines.Length && IsTableStartLines(lines[i], lines[i + 1]);

    private static bool StartsBlock(string line) => FenceOf(line) is not null || HeadingOf(line) is not null || IsRule(line) || QuoteMarker(line) >= 0;

    /// <summary>Whether a line starts a block that ends a paragraph. A lazy line is paragraph text only, so it never does.</summary>
    private static bool Interrupts(Line line)
    {
        if (line.Lazy)
        {
            return false;
        }
        if (StartsBlock(line.Text))
        {
            return true;
        }
        var list = ListMarkerOf(line.Text);
        return list is not null && Trim(list.Rest).Length > 0 && (!list.IsOrdered || list.Start == 1);
    }

    private enum TrailState
    {
        None,
        Paragraph,
        Fence,
        Table,
        Quote,
        List,
    }

    private sealed class ListFrame(ListMarker first, OpenParagraphTracker item)
    {
        public ListMarker First { get; } = first;

        public int Indent { get; set; } = first.ContentIndent;

        public OpenParagraphTracker Item { get; set; } = item;

        public bool AfterBlank { get; set; }
    }

    /// <summary>
    /// One block sequence at a parse depth, tracking only whether the lines fed so far end in an open paragraph (the state
    /// ParseBlocks reaches): paragraphs, fences, tables and nested quotes and lists. A quote or list item asks it whether a
    /// line without a marker may continue the paragraph, so each line is read once and containers never rescan lines.
    /// A lazy line is paragraph text at every level below the container that took it, so its text never starts a block or
    /// a table.
    /// </summary>
    private sealed class OpenParagraphTracker(int depth)
    {
        private TrailState _state;
        private Line? _paragraphFirst;
        private int _paragraphCount;
        private FenceMarker? _fence;
        private OpenParagraphTracker? _quoteChild;
        private ListFrame? _list;
        private Line? _pending;
        private bool _began;
        private bool _startsWithContainer;

        public bool Open => _state switch
        {
            TrailState.Paragraph => true,
            TrailState.Quote => _quoteChild!.Open,
            TrailState.List => _list!.Item.Open,
            _ => false,
        };

        /// <summary>
        /// Whether a line indented four or more spaces, but less than <paramref name="indent"/>, is read as if it were
        /// indented all the way to this item's content. In an item whose content began with a quote or a list it is lazy
        /// continuation text instead, unless it continues this sequence's quote with its own <c>&gt;</c>.
        /// </summary>
        public bool TakesOwnContent(Line line, int indent)
        {
            if (line.Lazy)
            {
                return false;
            }
            var spaces = Indentation(line.Text);
            if (spaces < 4 || spaces >= indent)
            {
                return false;
            }
            if (_state == TrailState.Quote && QuoteMarker(line.Text[LeadingSpace(line.Text)..]) >= 0)
            {
                return true;
            }
            return _began && !_startsWithContainer;
        }

        private void Begin(bool container)
        {
            if (!_began)
            {
                _began = true;
                _startsWithContainer = container;
            }
        }

        /// <summary>Starts the next item of a list in the tracker.</summary>
        private void NextItem(ListFrame list, ListMarker next, Line line)
        {
            list.Item = new OpenParagraphTracker(depth + 1);
            list.Indent = next.ContentIndent;
            list.AfterBlank = false;
            list.Item.Add(new Line(next.Rest, line.Number, line.Column + next.RestOffset));
        }

        public void Add(Line line)
        {
            if (_pending is { } pending)
            {
                _pending = null;
                if (IsTableStartLines(pending, line))
                {
                    _state = TrailState.Table;
                    return;
                }
                var continuation = pending with { Lazy = true };
                if (_state == TrailState.Quote)
                {
                    _quoteChild!.Add(continuation);
                }
                else
                {
                    _list!.Item.Add(continuation.From(LeadingSpace(continuation.Text)));
                }
            }
            while (true)
            {
                if (_state == TrailState.Fence)
                {
                    if (ClosesFence(line.Text, _fence!))
                    {
                        _state = TrailState.None;
                    }
                    return;
                }
                if (_state == TrailState.Table)
                {
                    if (!line.Lazy && !IsBlank(line.Text) && line.Text.Contains('|', StringComparison.Ordinal))
                    {
                        return;
                    }
                    _state = TrailState.None;
                }
                if (_state == TrailState.Quote)
                {
                    if (!line.Lazy)
                    {
                        var marker = QuoteMarker(line.Text);
                        if (marker >= 0)
                        {
                            _quoteChild!.Add(line.From(marker));
                            return;
                        }
                    }
                    if (_quoteChild!.Open && !IsBlank(line.Text) && (line.Lazy || (!Interrupts(line) && ListMarkerOf(line.Text) is null)))
                    {
                        if (line.Lazy)
                        {
                            _quoteChild!.Add(line);
                            return;
                        }
                        _pending = line;
                        return;
                    }
                    _state = TrailState.None;
                }
                if (_state == TrailState.List)
                {
                    var list = _list!;
                    if (IsBlank(line.Text))
                    {
                        list.Item.Add(new Line("", line.Number, 1));
                        list.AfterBlank = true;
                        return;
                    }
                    if (!line.Lazy && Indentation(line.Text) >= list.Indent)
                    {
                        list.AfterBlank = false;
                        list.Item.Add(line.From(list.Indent));
                        return;
                    }
                    if (list.AfterBlank)
                    {
                        if (line.Lazy)
                        {
                            _state = TrailState.None;
                        }
                        else
                        {
                            var next = ListMarkerOf(line.Text);
                            if (next is not null && next.IsOrdered == list.First.IsOrdered && next.Marker == list.First.Marker)
                            {
                                NextItem(list, next, line);
                                return;
                            }
                            _state = TrailState.None;
                        }
                    }
                    else
                    {
                        if (list.Item.TakesOwnContent(line, list.Indent))
                        {
                            list.Item.Add(line.From(LeadingSpace(line.Text)));
                            return;
                        }
                        if (list.Item.Open && (line.Lazy || (ListMarkerOf(line.Text) is null && !Interrupts(line))))
                        {
                            if (line.Lazy)
                            {
                                list.Item.Add(line.From(LeadingSpace(line.Text)));
                                return;
                            }
                            _pending = line;
                            return;
                        }
                        var next = ListMarkerOf(line.Text);
                        if (next is not null && next.IsOrdered == list.First.IsOrdered && next.Marker == list.First.Marker)
                        {
                            NextItem(list, next, line);
                            return;
                        }
                        _state = TrailState.None;
                    }
                }
                if (_state == TrailState.Paragraph)
                {
                    if (IsBlank(line.Text))
                    {
                        _state = TrailState.None;
                        return;
                    }
                    if (!line.Lazy && _paragraphCount == 1 && _paragraphFirst is { } first && IsTableStartLines(first, line))
                    {
                        _state = TrailState.Table;
                        return;
                    }
                    if (line.Lazy || !Interrupts(line))
                    {
                        _paragraphCount++;
                        return;
                    }
                    _state = TrailState.None;
                }
                if (IsBlank(line.Text))
                {
                    return;
                }
                if (!line.Lazy)
                {
                    var fence = FenceOf(line.Text);
                    if (fence is not null)
                    {
                        Begin(false);
                        _state = TrailState.Fence;
                        _fence = fence;
                        return;
                    }
                    if (HeadingOf(line.Text) is not null || IsRule(line.Text))
                    {
                        Begin(false);
                        _state = TrailState.None;
                        return;
                    }
                    if (depth < MaxNesting)
                    {
                        var marker = QuoteMarker(line.Text);
                        if (marker >= 0)
                        {
                            Begin(true);
                            _state = TrailState.Quote;
                            _quoteChild = new OpenParagraphTracker(depth + 1);
                            _quoteChild.Add(line.From(marker));
                            return;
                        }
                        var list = ListMarkerOf(line.Text);
                        if (list is not null)
                        {
                            Begin(true);
                            _state = TrailState.List;
                            _list = new ListFrame(list, new OpenParagraphTracker(depth + 1));
                            _list.Item.Add(new Line(list.Rest, line.Number, line.Column + list.RestOffset));
                            return;
                        }
                    }
                }
                Begin(false);
                _state = TrailState.Paragraph;
                _paragraphFirst = line;
                _paragraphCount = 1;
                return;
            }
        }
    }

    private sealed record DirectiveMarker(int Colons, string Name, string? Key, JsonObject Fields);

    private static bool IsNameChar(char ch) => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_';

    /// <summary>
    /// A directive's opening line, which starts a component: up to three spaces, three or more colons, the component
    /// type, and optionally attributes in braces (<c>:::callout{#tip1 tone=tip title="Read this"}</c>): <c>#key</c> is
    /// the component's key, <c>name=value</c> a field, its value quoted (<c>"…"</c> or <c>'…'</c>, with <c>\</c> before
    /// the quote or a backslash) or not; an unquoted <c>true</c>, <c>false</c> or number is that value, anything else a
    /// string. <paramref name="malformed"/> is set when the line starts like one (colons and a letter) but isn't.
    /// </summary>
    private static DirectiveMarker? DirectiveOf(string line, out bool malformed)
    {
        malformed = false;
        var p = Indent3(line);
        var start = p;
        while (p < line.Length && line[p] == ':')
        {
            p++;
        }
        var colons = p - start;
        if (colons < 3 || p >= line.Length || !char.IsAsciiLetter(line[p]))
        {
            return null;
        }
        malformed = true;
        var nameStart = p;
        while (p < line.Length && IsNameChar(line[p]))
        {
            p++;
        }
        var name = line[nameStart..p];
        string? key = null;
        var fields = new JsonObject();
        if (p < line.Length && line[p] == '{')
        {
            p++;
            while (true)
            {
                while (p < line.Length && line[p] == ' ')
                {
                    p++;
                }
                if (p >= line.Length)
                {
                    return null;
                }
                if (line[p] == '}')
                {
                    p++;
                    break;
                }
                if (line[p] == '#')
                {
                    var keyStart = ++p;
                    while (p < line.Length && IsNameChar(line[p]))
                    {
                        p++;
                    }
                    if (p == keyStart || key is not null)
                    {
                        return null;
                    }
                    key = line[keyStart..p];
                }
                else
                {
                    if (!char.IsAsciiLetter(line[p]))
                    {
                        return null;
                    }
                    var attrStart = p;
                    while (p < line.Length && IsNameChar(line[p]))
                    {
                        p++;
                    }
                    var attr = line[attrStart..p];
                    if (p + 1 >= line.Length || line[p] != '=' || fields.ContainsKey(attr))
                    {
                        return null;
                    }
                    p++;
                    if (line[p] is '"' or '\'')
                    {
                        var quote = line[p++];
                        var value = new StringBuilder();
                        var closed = false;
                        while (p < line.Length)
                        {
                            var ch = line[p];
                            if (ch == '\\' && p + 1 < line.Length && (line[p + 1] == quote || line[p + 1] == '\\'))
                            {
                                value.Append(line[p + 1]);
                                p += 2;
                                continue;
                            }
                            p++;
                            if (ch == quote)
                            {
                                closed = true;
                                break;
                            }
                            value.Append(ch);
                        }
                        if (!closed)
                        {
                            return null;
                        }
                        fields[attr] = value.ToString();
                    }
                    else
                    {
                        var valueStart = p;
                        while (p < line.Length && line[p] is not (' ' or '}' or '"' or '\'' or '=' or '{'))
                        {
                            p++;
                        }
                        if (p == valueStart)
                        {
                            return null;
                        }
                        fields[attr] = Scalar(line[valueStart..p]);
                    }
                }
                if (p < line.Length && line[p] is not (' ' or '}'))
                {
                    return null;
                }
            }
        }
        while (p < line.Length && line[p] == ' ')
        {
            p++;
        }
        if (p < line.Length)
        {
            return null;
        }
        malformed = false;
        return new DirectiveMarker(colons, name, key, fields);
    }

    /// <summary>An unquoted attribute value: <c>true</c>, <c>false</c>, a number (up to 15 digits before and after the point), or a string.</summary>
    internal static JsonNode Scalar(string text)
    {
        if (text is "true" or "false")
        {
            return text == "true";
        }
        var p = text.Length > 0 && text[0] == '-' ? 1 : 0;
        var digits = p;
        while (p < text.Length && char.IsAsciiDigit(text[p]))
        {
            p++;
        }
        var whole = p - digits;
        if (whole is 0 or > 15 || (whole > 1 && text[digits] == '0'))
        {
            return text;
        }
        if (p == text.Length)
        {
            return long.Parse(text, CultureInfo.InvariantCulture);
        }
        if (text[p] != '.')
        {
            return text;
        }
        var fraction = ++p;
        while (p < text.Length && char.IsAsciiDigit(text[p]))
        {
            p++;
        }
        return p == text.Length && p - fraction is > 0 and <= 15 ? double.Parse(text, CultureInfo.InvariantCulture) : text;
    }

    /// <summary>A directive's closing line: up to three spaces and at least as many colons as it opened with, nothing else.</summary>
    private static bool ClosesDirective(string line, int colons)
    {
        var closing = Trim(line);
        return closing.Length >= colons && Indentation(line) <= 3 && closing.Replace(":", "", StringComparison.Ordinal).Length == 0;
    }

    /// <summary>Whether a line closes a fenced code block opened by <paramref name="fence"/>.</summary>
    private static bool ClosesFence(string line, FenceMarker fence)
    {
        var closing = Trim(line);
        return closing.Length >= fence.Marker.Length && closing == new string(fence.Marker[0], closing.Length) && Indentation(line) <= 3;
    }

    /// <summary>One conversion: what it reported, how many nodes it made and how much of the output budget it used.</summary>
    private sealed class Parser(int maxNodes, Func<string, Guid?>? keys)
    {
        /// <summary>Resolves a key link's key to its entry's id (null: the conversion has no keys, or not this one).</summary>
        public Guid? Resolve(string key) => keys is not null && IsLinkableKey(key) ? keys(key) : null;

        public SortedSet<string> Unsupported { get; } = new(StringComparer.Ordinal);

        public List<MarkdownIssue> Issues { get; } = [];

        public List<MarkdownLink> Links { get; } = [];

        /// <summary>The top-level block being parsed.</summary>
        public int Block { get; set; }

        private long _spent;

        // The document itself is the first node.
        private long _nodes = 1;

        public void Report(string kind, int line, int column)
        {
            Unsupported.Add(kind);
            if (Issues.Count < MaxIssues)
            {
                Issues.Add(new MarkdownIssue(kind, line, column, Block));
            }
        }

        public void Spend(long units)
        {
            _spent += units;
            if (_spent > MaxOutput)
            {
                throw new MarkdownTooLargeException($"The Markdown converts to a document larger than rich text allows ({MaxOutput:N0} units: 16 a node, a text node its text, 16 a mark plus a link's target).");
            }
        }

        /// <summary>Counts nodes against the limit, before they are made.</summary>
        public void Count(int nodes)
        {
            _nodes += nodes;
            if (_nodes > maxNodes)
            {
                throw new MarkdownTooLargeException($"The Markdown converts to a document of more than {maxNodes:N0} nodes, the most it may have here.") { TooManyNodes = true };
            }
        }

        public JsonObject Node(string type)
        {
            Count(1);
            Spend(16);
            return new JsonObject { ["type"] = type };
        }

        public JsonArray ParseBlocks(Line[] lines, int depth)
        {
            var blocks = new JsonArray();
            var i = 0;
            while (i < lines.Length)
            {
                var line = lines[i];
                if (IsBlank(line.Text))
                {
                    i++;
                    continue;
                }
                if (depth == 0)
                {
                    Block = blocks.Count;
                }
                if (!line.Lazy)
                {
                    if (depth == 0 && DirectiveOf(line.Text, out _) is { } directive)
                    {
                        i = ParseDirective(lines, i, directive, blocks);
                        continue;
                    }
                    if (FenceOf(line.Text) is { } fence)
                    {
                        var code = new List<string>();
                        i++;
                        while (i < lines.Length)
                        {
                            var text = lines[i].Text;
                            if (ClosesFence(text, fence))
                            {
                                break;
                            }
                            code.Add(text[Math.Min(fence.Indent, Indentation(text))..]);
                            i++;
                        }
                        i++;
                        var body = string.Join("\n", code);
                        var node = Node("codeBlock");
                        if (fence.Language.Length > 0)
                        {
                            node["attrs"] = new JsonObject { ["language"] = fence.Language };
                        }
                        if (body.Length > 0)
                        {
                            Count(1);
                            Spend(16 + body.Length);
                            node["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = body });
                        }
                        blocks.Add((JsonNode)node);
                        continue;
                    }
                    if (HeadingOf(line.Text) is { } heading)
                    {
                        var text = WithoutClosingHashes(heading.Text);
                        var node = Node("heading");
                        node["attrs"] = new JsonObject { ["level"] = heading.Level };
                        var content = Inline(Trim(text), [(0, line.Number, line.Column + heading.Offset + LeadingSpace(text))]);
                        if (content.Count > 0)
                        {
                            node["content"] = content;
                        }
                        blocks.Add((JsonNode)node);
                        i++;
                        continue;
                    }
                    if (IsRule(line.Text))
                    {
                        blocks.Add((JsonNode)Node("horizontalRule"));
                        i++;
                        continue;
                    }
                    if (depth < MaxNesting && QuoteMarker(line.Text) >= 0)
                    {
                        var quoted = new List<Line>();
                        var open = new OpenParagraphTracker(depth + 1);
                        while (i < lines.Length)
                        {
                            var current = lines[i];
                            var marker = QuoteMarker(current.Text);
                            if (!current.Lazy && marker >= 0)
                            {
                                var part = current.From(marker);
                                quoted.Add(part);
                                open.Add(part);
                                i++;
                                continue;
                            }
                            if (open.Open && !IsBlank(current.Text)
                                && (current.Lazy || (!Interrupts(lines[i]) && !IsTableStart(lines, i)
                                    && ListMarkerOf(current.Text) is null && !(depth == 0 && (DirectiveOf(current.Text, out var malformedQuoteDirective) is not null || malformedQuoteDirective)))))
                            {
                                var part = current.Lazy ? current : current with { Lazy = true };
                                quoted.Add(part);
                                open.Add(part);
                                i++;
                                continue;
                            }
                            break;
                        }
                        var node = Node("blockquote");
                        var content = ParseBlocks([.. quoted], depth + 1);
                        node["content"] = content.Count > 0 ? content : new JsonArray(Node("paragraph"));
                        blocks.Add((JsonNode)node);
                        continue;
                    }
                    var list = ListMarkerOf(line.Text);
                    if (list is not null && depth < MaxNesting)
                    {
                        i = ParseList(lines, i, list, blocks, depth);
                        continue;
                    }
                    if (IsTableStart(lines, i))
                    {
                        i = ParseTable(lines, i, blocks);
                        continue;
                    }
                    if (list is not null || QuoteMarker(line.Text) >= 0)
                    {
                        // A container nested deeper than MaxNesting: its marker stays text.
                        Report("nesting", line.Number, line.Column);
                    }
                    if (DirectiveOf(line.Text, out var malformed) is not null || malformed)
                    {
                        // A directive inside another block (components go at the top level), or one that isn't well formed.
                        Report("directive", line.Number, line.Column);
                    }
                }
                var paragraph = new List<Line> { line };
                i++;
                while (i < lines.Length && !IsBlank(lines[i].Text) && !Interrupts(lines[i])
                    && (lines[i].Lazy || !(depth == 0 && DirectiveOf(lines[i].Text, out _) is not null)))
                {
                    paragraph.Add(lines[i]);
                    i++;
                }
                blocks.Add((JsonNode)ParagraphOf(paragraph));
            }
            return blocks;
        }

        /// <summary>
        /// A directive: a component node (<c>attrs.key</c>, <c>componentType</c>, <c>fields</c>) whose body, the lines up to
        /// the closing colons outside fenced code (or the end), is parsed as Markdown into <c>attrs.body</c>, which a write
        /// puts into the component type's first rich-text field (06).
        /// </summary>
        private int ParseDirective(Line[] lines, int start, DirectiveMarker directive, JsonArray blocks)
        {
            var body = new List<Line>();
            var i = start + 1;
            FenceMarker? fence = null;
            while (i < lines.Length)
            {
                var text = lines[i].Text;
                if (fence is null)
                {
                    if (ClosesDirective(text, directive.Colons))
                    {
                        break;
                    }
                    fence = FenceOf(text);
                }
                else if (ClosesFence(text, fence))
                {
                    fence = null;
                }
                body.Add(lines[i]);
                i++;
            }
            var node = Node("component");
            var attrs = new JsonObject();
            if (directive.Key is not null)
            {
                attrs["key"] = directive.Key;
            }
            attrs["componentType"] = directive.Name;
            attrs["fields"] = directive.Fields;
            var content = ParseBlocks([.. body], 1);
            if (content.Count > 0)
            {
                Count(1);
                Spend(16);
                attrs["body"] = new JsonObject { ["type"] = "doc", ["attrs"] = new JsonObject { ["schemaVersion"] = 1 }, ["content"] = content };
            }
            node["attrs"] = attrs;
            blocks.Add((JsonNode)node);
            return i + 1;
        }

        /// <summary>A paragraph from its lines: a line ending in two spaces or a backslash ends with a hard break, others with a space.</summary>
        private JsonObject ParagraphOf(List<Line> lines)
        {
            if (lines.Count == 1)
            {
                // Most are one line, whose text needs no putting together.
                var lead = LeadingSpace(lines[0].Text);
                var line = lines[0].Text[lead..].TrimEnd(' ');
                return Paragraph(() => Plain(line) ?? Inline(line, [(0, lines[0].Number, lines[0].Column + lead)]));
            }
            var text = new StringBuilder();
            var origin = new List<(int At, int Line, int Column)>();
            for (var n = 0; n < lines.Count; n++)
            {
                var lead = LeadingSpace(lines[n].Text);
                var line = lines[n].Text[lead..];
                origin.Add((text.Length, lines[n].Number, lines[n].Column + lead));
                if (n < lines.Count - 1)
                {
                    if (line.EndsWith("  ", StringComparison.Ordinal))
                    {
                        text.Append(line.TrimEnd(' ')).Append('\n');
                    }
                    else if (line.EndsWith('\\') && !line.EndsWith("\\\\", StringComparison.Ordinal))
                    {
                        text.Append(line, 0, line.Length - 1).Append('\n');
                    }
                    else
                    {
                        text.Append(line.TrimEnd(' ')).Append(' ');
                    }
                }
                else
                {
                    text.Append(line.TrimEnd(' '));
                }
            }
            return Paragraph(() => Inline(text.ToString(), origin));
        }

        private JsonObject Paragraph(Func<JsonArray> inlines)
        {
            var node = Node("paragraph");
            var content = inlines();
            if (content.Count > 0)
            {
                node["content"] = content;
            }
            return node;
        }

        private int ParseList(Line[] lines, int start, ListMarker first, JsonArray blocks, int depth)
        {
            var items = new JsonArray();
            var i = start;
            var marker = first;
            while (marker is not null)
            {
                var head = lines[i];
                var itemLines = new List<Line> { new(marker.Rest, head.Number, head.Column + marker.RestOffset, head.Lazy) };
                var open = new OpenParagraphTracker(depth + 1);
                open.Add(itemLines[0]);
                var indent = marker.ContentIndent;
                i++;
                while (i < lines.Length)
                {
                    var line = lines[i];
                    if (IsBlank(line.Text))
                    {
                        var j = i + 1;
                        while (j < lines.Length && IsBlank(lines[j].Text))
                        {
                            j++;
                        }
                        if (j < lines.Length && !lines[j].Lazy && Indentation(lines[j].Text) >= indent)
                        {
                            for (; i < j; i++)
                            {
                                var blank = new Line("", lines[i].Number, 1);
                                itemLines.Add(blank);
                                open.Add(blank);
                            }
                            continue;
                        }
                        break;
                    }
                    if (!line.Lazy && Indentation(line.Text) >= indent)
                    {
                        var part = line.From(indent);
                        itemLines.Add(part);
                        open.Add(part);
                        i++;
                        continue;
                    }
                    // A line indented four or more spaces, but less than the item's content, is read as if fully indented.
                    if (open.TakesOwnContent(line, indent))
                    {
                        var part = line.From(LeadingSpace(line.Text));
                        itemLines.Add(part);
                        open.Add(part);
                        i++;
                        continue;
                    }
                    // A lazy continuation of the item's last paragraph.
                    if (open.Open && !IsBlank(itemLines[^1].Text)
                        && (line.Lazy || (!Interrupts(line) && !IsTableStart(lines, i) && ListMarkerOf(line.Text) is null
                            && !(depth == 0 && DirectiveOf(line.Text, out _) is not null))))
                    {
                        var part = line.From(LeadingSpace(line.Text));
                        var lazyPart = part.Lazy ? part : part with { Lazy = true };
                        itemLines.Add(lazyPart);
                        open.Add(lazyPart);
                        i++;
                        continue;
                    }
                    break;
                }
                var item = Node("listItem");
                var content = ParseBlocks([.. itemLines], depth + 1);
                item["content"] = content.Count > 0 ? content : new JsonArray(Node("paragraph"));
                items.Add((JsonNode)item);
                var k = i;
                while (k < lines.Length && IsBlank(lines[k].Text))
                {
                    k++;
                }
                var next = k < lines.Length && !lines[k].Lazy && Indentation(lines[k].Text) < indent ? ListMarkerOf(lines[k].Text) : null;
                if (next is not null && next.IsOrdered == first.IsOrdered && next.Marker == first.Marker)
                {
                    i = k;
                    marker = next;
                }
                else
                {
                    marker = null;
                }
            }
            var list = Node(first.IsOrdered ? "orderedList" : "bulletList");
            if (first.IsOrdered && first.Start != 1)
            {
                list["attrs"] = new JsonObject { ["start"] = first.Start };
            }
            list["content"] = items;
            blocks.Add((JsonNode)list);
            return i;
        }

        private int ParseTable(Line[] lines, int start, JsonArray blocks)
        {
            var header = Cells(lines[start].Text);
            if (lines[start + 1].Text.Contains(':', StringComparison.Ordinal))
            {
                Report("tableAlignment", lines[start + 1].Number, lines[start + 1].Column);
            }
            var table = Node("table");
            var rows = new JsonArray(Row(lines[start], header, header.Count, "tableHeader"));
            var i = start + 2;
            while (i < lines.Length && !lines[i].Lazy && !IsBlank(lines[i].Text) && lines[i].Text.Contains('|', StringComparison.Ordinal))
            {
                rows.Add((JsonNode)Row(lines[i], Cells(lines[i].Text), header.Count, "tableCell"));
                i++;
            }
            table["content"] = rows;
            blocks.Add((JsonNode)table);
            return i;
        }

        private JsonObject Row(Line line, List<(string Text, int Offset)> values, int width, string kind)
        {
            var row = Node("tableRow");
            var content = new JsonArray();
            for (var c = 0; c < width; c++)
            {
                var cell = Node(kind);
                var paragraph = Node("paragraph");
                var inlines = c < values.Count ? Plain(values[c].Text) ?? Inline(values[c].Text, [(0, line.Number, line.Column + values[c].Offset)]) : [];
                if (inlines.Count > 0)
                {
                    paragraph["content"] = inlines;
                }
                cell["content"] = new JsonArray(paragraph);
                content.Add((JsonNode)cell);
            }
            row["content"] = content;
            return row;
        }

        /// <summary>What <see cref="Inline"/> makes of a text with nothing in it to parse, which is one node at most; null for any other.</summary>
        private JsonArray? Plain(string text)
        {
            if (text.AsSpan().ContainsAny(InlineStarts))
            {
                return null;
            }
            if (text.Length == 0)
            {
                return [];
            }
            Spend(text.Length);
            var node = Node("text");
            node["text"] = text;
            return new JsonArray(node);
        }

        private JsonArray Inline(string text, List<(int At, int Line, int Column)> origin) => new InlineParser(this, text, origin).Parse();
    }

    // Inlines

    /// <summary>The characters that can start something in a text: whatever is between two of them is text.</summary>
    private static readonly SearchValues<char> InlineStarts = SearchValues.Create("\\\n`![]<*_~");

    private static bool IsPunctuation(char ch) =>
        Punctuation.Contains(ch, StringComparison.Ordinal) || char.GetUnicodeCategory(ch) is UnicodeCategory.ConnectorPunctuation or UnicodeCategory.DashPunctuation
            or UnicodeCategory.OpenPunctuation or UnicodeCategory.ClosePunctuation or UnicodeCategory.InitialQuotePunctuation or UnicodeCategory.FinalQuotePunctuation
            or UnicodeCategory.OtherPunctuation or UnicodeCategory.MathSymbol or UnicodeCategory.CurrencySymbol or UnicodeCategory.ModifierSymbol or UnicodeCategory.OtherSymbol;

    private static bool IsWhitespace(char? ch) => ch is null || IsSpace(ch.Value);

    private abstract class Piece
    {
        private List<JsonObject>? _marks;

        public List<JsonObject> Marks => _marks ??= [];

        public int MarkCount => _marks?.Count ?? 0;
    }

    private sealed class TextPiece(string text) : Piece
    {
        private string _text = text;
        private StringBuilder? _more;

        public void Append(string value) => (_more ??= new StringBuilder(_text)).Append(value);

        public string Text => _more?.ToString() ?? _text;
    }

    private sealed class BreakPiece : Piece;

    private sealed class DelimPiece(char ch, int count, bool canOpen, bool canClose) : Piece
    {
        public char Char { get; } = ch;

        public int Count { get; set; } = count;

        public int Original { get; } = count;

        public bool CanOpen { get; set; } = canOpen;

        public bool CanClose { get; set; } = canClose;
    }

    /// <summary>A <c>[</c> or <c>![</c>: text unless a link or image closes it (then nothing).</summary>
    private sealed class BracketPiece(bool image, int at) : Piece
    {
        public bool Image { get; } = image;

        public int At { get; } = at;

        public bool Matched { get; set; }
    }

    /// <summary>A mark over the pieces strictly between <c>Open</c> and <c>Close</c>; <c>Order</c> is when it matched (inner first).</summary>
    private sealed record Span(int Open, int Close, string Type, JsonObject Mark, int Order);

    private sealed class InlineParser(Parser parser, string text, List<(int At, int Line, int Column)> origin)
    {
        private readonly List<Piece> _pieces = [];
        private readonly List<Span> _spans = [];

        /// <summary>Open brackets (piece indexes), innermost last.</summary>
        private readonly List<int> _brackets = [];

        /// <summary>Openers below these stack heights are inactive: links can't contain links, images can't contain images.</summary>
        private int _linkFloor;
        private int _imageFloor;

        private int _order;

        /// <summary>Text never merges into pieces below this (a closed link's text gets its mark later).</summary>
        private int _textFloor;
        private TextIndex? _index;

        private TextIndex Index => _index ??= new TextIndex(text);

        private (int Line, int Column) Where(int at)
        {
            var lo = 0;
            var hi = origin.Count - 1;
            while (lo < hi)
            {
                var mid = (lo + hi + 1) / 2;
                if (origin[mid].At <= at)
                {
                    lo = mid;
                }
                else
                {
                    hi = mid - 1;
                }
            }
            return (origin[lo].Line, origin[lo].Column + at - origin[lo].At);
        }

        private void Report(string kind, int at)
        {
            var (line, column) = Where(at);
            parser.Report(kind, line, column);
        }

        public JsonArray Parse()
        {
            Scan();
            Emphasis(0, _pieces.Count);
            ApplySpans();
            return Finish();
        }

        private void PushText(string value)
        {
            if (_pieces.Count > _textFloor && _pieces[^1] is TextPiece { MarkCount: 0 } last)
            {
                last.Append(value);
            }
            else
            {
                _pieces.Add(new TextPiece(value));
            }
        }

        private void Scan()
        {
            var i = 0;
            while (i < text.Length)
            {
                var ch = text[i];
                if (ch == '\\' && i + 1 < text.Length && Punctuation.Contains(text[i + 1], StringComparison.Ordinal))
                {
                    PushText(text[i + 1].ToString());
                    i += 2;
                    continue;
                }
                if (ch == '\n')
                {
                    _pieces.Add(new BreakPiece());
                    i++;
                    continue;
                }
                if (ch == '`')
                {
                    var run = Run(i, '`');
                    var close = Index.Backticks(i + run, run);
                    if (close >= 0)
                    {
                        var code = text[(i + run)..close].Replace('\n', ' ');
                        if (code.Length > 2 && code.StartsWith(' ') && code.EndsWith(' ') && Trim(code).Length > 0)
                        {
                            code = code[1..^1];
                        }
                        var piece = new TextPiece(code);
                        piece.Marks.Add(new JsonObject { ["type"] = "code" });
                        _pieces.Add(piece);
                        i = close + run;
                    }
                    else
                    {
                        PushText(new string('`', run));
                        i += run;
                    }
                    continue;
                }
                if (ch == '!' && i + 1 < text.Length && text[i + 1] == '[')
                {
                    _brackets.Add(_pieces.Count);
                    _pieces.Add(new BracketPiece(true, i));
                    i += 2;
                    continue;
                }
                if (ch == '[')
                {
                    _brackets.Add(_pieces.Count);
                    _pieces.Add(new BracketPiece(false, i));
                    i++;
                    continue;
                }
                if (ch == ']')
                {
                    i = CloseBracket(i);
                    continue;
                }
                if (ch == '<')
                {
                    var auto = AutoLink().Match(text, i);
                    var email = auto.Success ? Match.Empty : EmailLink().Match(text, i);
                    if (auto.Success || email.Success)
                    {
                        var target = auto.Success ? auto.Groups[1].Value : "mailto:" + email.Groups[1].Value;
                        var mark = LinkMark(target, "", i);
                        if (mark is null)
                        {
                            Report(KeyOfLink(target) is null ? "unsafeLink" : "keyLink", i);
                        }
                        var piece = new TextPiece(auto.Success ? auto.Groups[1].Value : email.Groups[1].Value);
                        if (mark is not null)
                        {
                            piece.Marks.Add(mark);
                        }
                        _pieces.Add(piece);
                        i += (auto.Success ? auto : email).Length;
                        continue;
                    }
                    if (Html().Match(text, i) is { Success: true } html)
                    {
                        Report("html", i);
                        PushText(html.Value);
                        i += html.Length;
                        continue;
                    }
                }
                if (ch is '*' or '_' or '~')
                {
                    var run = Run(i, ch);
                    char? before = i == 0 ? null : text[i - 1];
                    char? after = i + run >= text.Length ? null : text[i + run];
                    var left = !IsWhitespace(after) && (!IsPunctuation(after!.Value) || IsWhitespace(before) || IsPunctuation(before!.Value));
                    var right = !IsWhitespace(before) && (!IsPunctuation(before!.Value) || IsWhitespace(after) || IsPunctuation(after!.Value));
                    var canOpen = ch == '_' ? left && (!right || IsPunctuation(before!.Value)) : left;
                    var canClose = ch == '_' ? right && (!left || IsPunctuation(after!.Value)) : right;
                    if (ch == '~' && run != 2)
                    {
                        PushText(new string('~', run));
                    }
                    else
                    {
                        _pieces.Add(new DelimPiece(ch, run, canOpen, canClose));
                    }
                    i += run;
                    continue;
                }
                var next = text.AsSpan(i + 1).IndexOfAny(InlineStarts);
                var end = next < 0 ? text.Length : i + 1 + next;
                PushText(text[i..end]);
                i = end;
            }
        }

        private int Run(int at, char ch)
        {
            var run = 1;
            while (at + run < text.Length && text[at + run] == ch)
            {
                run++;
            }
            return run;
        }

        /// <summary>A <c>]</c> at <paramref name="at"/>: closes the innermost open bracket as a link or image when <c>(destination "title")</c> follows. Returns where scanning goes on.</summary>
        private int CloseBracket(int at)
        {
            if (_brackets.Count == 0)
            {
                PushText("]");
                return at + 1;
            }
            var height = _brackets.Count - 1;
            var openIndex = _brackets[height];
            var opener = (BracketPiece)_pieces[openIndex];
            var inactive = opener.Image ? height < _imageFloor : height < _linkFloor;
            var destination = inactive ? null : Destination(at + 1);
            _brackets.RemoveAt(height);
            _linkFloor = Math.Min(_linkFloor, _brackets.Count);
            _imageFloor = Math.Min(_imageFloor, _brackets.Count);
            if (destination is null)
            {
                PushText("]");
                return at + 1;
            }
            var (href, title, end) = destination.Value;
            if (opener.Image)
            {
                // An image is kept as its alt text: the plain text of what it encloses.
                var alt = new StringBuilder();
                for (var k = openIndex + 1; k < _pieces.Count; k++)
                {
                    switch (_pieces[k])
                    {
                        case TextPiece piece:
                            foreach (var c in piece.Text)
                            {
                                if (c is not ('*' or '_' or '~' or '`'))
                                {
                                    alt.Append(c);
                                }
                            }
                            break;
                        case BreakPiece:
                            alt.Append('\n');
                            break;
                        case BracketPiece { Matched: false } bracket:
                            alt.Append(bracket.Image ? "![" : "[");
                            break;
                    }
                }
                _pieces.RemoveRange(openIndex, _pieces.Count - openIndex);
                while (_spans.Count > 0 && _spans[^1].Open > openIndex)
                {
                    _spans.RemoveAt(_spans.Count - 1);
                }
                Report("image", opener.At);
                PushText(alt.ToString());
                _imageFloor = _brackets.Count;
                return end;
            }
            var mark = LinkMark(href, title, opener.At);
            opener.Matched = true;
            Emphasis(openIndex + 1, _pieces.Count);
            if (mark is null)
            {
                Report(KeyOfLink(href) is null ? "unsafeLink" : "keyLink", opener.At);
            }
            else
            {
                for (var k = openIndex + 1; k < _pieces.Count; k++)
                {
                    if (_pieces[k] is DelimPiece delim)
                    {
                        var asText = new TextPiece(new string(delim.Char, delim.Count));
                        if (delim.MarkCount > 0)
                        {
                            asText.Marks.AddRange(delim.Marks);
                        }
                        _pieces[k] = asText;
                    }
                }
                _spans.Add(new Span(openIndex, _pieces.Count, "link", mark, _order++));
            }
            _linkFloor = _brackets.Count;
            _textFloor = _pieces.Count;
            return end;
        }

        /// <summary><c>(href "title")</c> at <paramref name="at"/>: the destination, the title and where it ends; null if there isn't one.</summary>
        private (string Href, string Title, int End)? Destination(int at)
        {
            if (at >= text.Length || text[at] != '(')
            {
                return null;
            }
            var j = at + 1;
            while (j < text.Length && text[j] == ' ')
            {
                j++;
            }
            if (j >= text.Length)
            {
                return null;
            }
            string href;
            if (text[j] == '<')
            {
                var close = Index.Next(Index.Greater, j);
                if (close < 0 || Index.Next(Index.Newlines, j + 1) is var newline && newline >= 0 && newline < close)
                {
                    return null;
                }
                href = text[(j + 1)..close];
                j = close + 1;
            }
            else
            {
                // Up to unescaped whitespace, or the first unescaped ')' that balances the parentheses since j.
                var space = Index.Next(Index.Spaces, j);
                var paren = Index.BalancedClose(j);
                var stop = Math.Min(space < 0 ? text.Length : space, paren < 0 ? text.Length : paren);
                if (stop >= text.Length)
                {
                    return null;
                }
                href = Unescape(text[j..stop]);
                j = stop;
            }
            while (j < text.Length && text[j] == ' ')
            {
                j++;
            }
            var title = "";
            if (j < text.Length && text[j] is '"' or '\'' or '(')
            {
                var close = Index.Next(text[j] switch { '"' => Index.DoubleQuotes, '\'' => Index.SingleQuotes, _ => Index.CloseParens }, j + 1);
                if (close < 0)
                {
                    return null;
                }
                title = Unescape(text[(j + 1)..close]);
                j = close + 1;
                while (j < text.Length && text[j] == ' ')
                {
                    j++;
                }
            }
            if (j >= text.Length || text[j] != ')')
            {
                return null;
            }
            return (href, title, j + 1);
        }

        private JsonObject? LinkMark(string href, string title, int at)
        {
            JsonObject attrs;
            if (TryParseInternalId(href, out var id, out var query, out var anchor))
            {
                attrs = new JsonObject { ["kind"] = "internal", ["ref"] = new JsonObject { ["id"] = id } };
                if (query is not null)
                {
                    attrs["query"] = query;
                }
                if (anchor is not null)
                {
                    attrs["anchor"] = anchor;
                }
                var (line, column) = Where(at);
                parser.Links.Add(new MarkdownLink(id, line, column));
            }
            else if (KeyOfLink(href) is not null)
            {
                // A key link: the entry the plan's key names, or kept as text (keyLink) where nothing resolves it.
                if (!TryParseKeyLink(href, out var key, out var keyAnchor) || parser.Resolve(key) is not { } resolved)
                {
                    return null;
                }
                var keyId = resolved.ToString();
                attrs = new JsonObject { ["kind"] = "internal", ["ref"] = new JsonObject { ["id"] = keyId } };
                if (keyAnchor is not null)
                {
                    attrs["anchor"] = keyAnchor;
                }
                var (line, column) = Where(at);
                parser.Links.Add(new MarkdownLink(keyId, line, column, key));
            }
            else if (IsSafeHref(href))
            {
                attrs = new JsonObject { ["kind"] = "external", ["href"] = href };
            }
            else
            {
                return null;
            }
            if (title.Length > 0)
            {
                attrs["title"] = title;
            }
            return new JsonObject { ["type"] = "link", ["attrs"] = attrs };
        }

        /// <summary>
        /// Matches emphasis delimiters among the pieces in [from, to) (CommonMark's algorithm, simplified): <c>**</c> bold,
        /// <c>*</c>/<c>_</c> italic, <c>~~</c> strike. Openers wait on a stack; a closer searches it down to the bottom
        /// for its kind (below which nothing can match it), and a match deactivates every delimiter between, so each
        /// delimiter is looked at a bounded number of times.
        /// </summary>
        private void Emphasis(int from, int to)
        {
            while (from < to && _pieces[from] is not DelimPiece)
            {
                from++;
            }
            if (from == to)
            {
                return;
            }
            var openers = new List<int>();
            var failed = new List<int>();
            var bottoms = new int[18];
            for (var c = from; c < to; c++)
            {
                if (_pieces[c] is not DelimPiece closer)
                {
                    continue;
                }
                if (closer.CanClose)
                {
                    var key = ("*_~".IndexOf(closer.Char, StringComparison.Ordinal) * 6) + (closer.CanOpen ? 3 : 0) + (closer.Original % 3);
                    while (closer.Count > 0)
                    {
                        var found = -1;
                        for (var s = openers.Count - 1; s >= bottoms[key]; s--)
                        {
                            var opener = (DelimPiece)_pieces[openers[s]];
                            if (opener.Char != closer.Char)
                            {
                                continue;
                            }
                            if ((opener.CanClose || closer.CanOpen) && (opener.Original + closer.Original) % 3 == 0 && !(opener.Original % 3 == 0 && closer.Original % 3 == 0))
                            {
                                continue;
                            }
                            if (closer.Char == '~' && (opener.Count < 2 || closer.Count < 2))
                            {
                                continue;
                            }
                            found = s;
                            break;
                        }
                        if (found < 0)
                        {
                            bottoms[key] = openers.Count;
                            failed.Add(c);
                            break;
                        }
                        var open = (DelimPiece)_pieces[openers[found]];
                        var use = closer.Char == '~' ? 2 : open.Count >= 2 && closer.Count >= 2 ? 2 : 1;
                        var type = closer.Char == '~' ? "strike" : use == 2 ? "bold" : "italic";
                        _spans.Add(new Span(openers[found], c, type, MarkOf(type), _order++));
                        // Delimiters inside the span can't match across it any more: they stay as text.
                        for (var s = openers.Count - 1; s > found; s--)
                        {
                            var inside = (DelimPiece)_pieces[openers[s]];
                            inside.CanOpen = false;
                            inside.CanClose = false;
                        }
                        openers.RemoveRange(found + 1, openers.Count - found - 1);
                        while (failed.Count > 0 && failed[^1] > openers[found])
                        {
                            var inside = (DelimPiece)_pieces[failed[^1]];
                            inside.CanOpen = false;
                            inside.CanClose = false;
                            failed.RemoveAt(failed.Count - 1);
                        }
                        open.Count -= use;
                        closer.Count -= use;
                        if (open.Count == 0)
                        {
                            openers.RemoveAt(found);
                        }
                        for (var b = 0; b < bottoms.Length; b++)
                        {
                            bottoms[b] = Math.Min(bottoms[b], openers.Count);
                        }
                    }
                }
                if (closer.CanOpen && closer.Count > 0)
                {
                    openers.Add(c);
                }
            }
        }

        /// <summary>
        /// Puts the matched marks on the pieces: for each mark type the innermost span covering a piece (found by one
        /// sweep, spans being nested or apart), outermost first, before the piece's own marks (code).
        /// </summary>
        private Dictionary<string, JsonObject>? _emphasisMarks;

        /// <summary>One mark object per emphasis type (pieces share it; <see cref="Finish"/> copies marks into the nodes).</summary>
        private JsonObject MarkOf(string type) =>
            (_emphasisMarks ??= []).TryGetValue(type, out var mark) ? mark : _emphasisMarks[type] = new JsonObject { ["type"] = type };

        private void ApplySpans()
        {
            if (_spans.Count == 0)
            {
                return;
            }
            // The innermost span of each mark type over each piece: bold, italic, strike, link.
            var covering = new Span?[_pieces.Count * 4];
            for (var slot = 0; slot < 4; slot++)
            {
                var type = SpanTypes[slot];
                var sorted = _spans.Where(s => s.Type == type).ToList();
                if (sorted.Count == 0)
                {
                    continue;
                }
                sorted.Sort((a, b) => a.Open != b.Open ? a.Open.CompareTo(b.Open) : a.Close != b.Close ? b.Close.CompareTo(a.Close) : b.Order.CompareTo(a.Order));
                var stack = new List<Span>();
                var next = 0;
                for (var k = 0; k < _pieces.Count; k++)
                {
                    while (stack.Count > 0 && stack[^1].Close <= k)
                    {
                        stack.RemoveAt(stack.Count - 1);
                    }
                    if (stack.Count > 0)
                    {
                        covering[(k * 4) + slot] = stack[^1];
                    }
                    while (next < sorted.Count && sorted[next].Open == k)
                    {
                        stack.Add(sorted[next++]);
                    }
                }
            }
            var chosen = new List<Span>(4);
            for (var k = 0; k < _pieces.Count; k++)
            {
                if (_pieces[k] is BreakPiece)
                {
                    continue;
                }
                var piece = _pieces[k];
                chosen.Clear();
                for (var slot = 0; slot < 4; slot++)
                {
                    if (covering[(k * 4) + slot] is { } span && (piece.MarkCount == 0 || !piece.Marks.Exists(m => (string?)m["type"] == span.Type)))
                    {
                        // Outermost (latest matched) first.
                        var at = 0;
                        while (at < chosen.Count && chosen[at].Order > span.Order)
                        {
                            at++;
                        }
                        chosen.Insert(at, span);
                    }
                }
                if (chosen.Count > 0)
                {
                    piece.Marks.InsertRange(0, chosen.Select(c => c.Mark));
                }
            }
        }

        private static readonly string[] SpanTypes = ["bold", "italic", "strike", "link"];

        private static bool SameMarks(Piece a, Piece b)
        {
            if (a.MarkCount != b.MarkCount)
            {
                return false;
            }
            for (var i = 0; i < a.MarkCount; i++)
            {
                if (!ReferenceEquals(a.Marks[i], b.Marks[i]) && !JsonNode.DeepEquals(a.Marks[i], b.Marks[i]))
                {
                    return false;
                }
            }
            return true;
        }

        private static long Cost(Piece piece)
        {
            long cost = 0;
            for (var i = 0; i < piece.MarkCount; i++)
            {
                var mark = piece.Marks[i];
                cost += 16;
                if (mark["attrs"] is JsonObject attrs)
                {
                    cost += ((string?)attrs["href"])?.Length ?? 36;
                    cost += ((string?)attrs["title"])?.Length ?? 0;
                }
            }
            return cost;
        }

        private JsonArray Finish()
        {
            var output = new JsonArray();
            JsonObject? last = null;
            Piece? lastPiece = null;
            // A node's text is most often one piece's: it is put together only when there are more.
            string? only = null;
            StringBuilder? buffer = null;
            void Flush()
            {
                if (last is not null)
                {
                    last["text"] = only ?? buffer!.ToString();
                    buffer?.Clear();
                    last = null;
                }
            }
            void Append(string text)
            {
                buffer ??= new StringBuilder();
                if (only is not null)
                {
                    buffer.Append(only);
                    only = null;
                }
                buffer.Append(text);
            }
            foreach (var piece in _pieces)
            {
                if (piece is BreakPiece)
                {
                    Flush();
                    output.Add((JsonNode)parser.Node("hardBreak"));
                    continue;
                }
                var text = piece switch
                {
                    DelimPiece d => new string(d.Char, d.Count),
                    BracketPiece b => b.Matched ? "" : b.Image ? "![" : "[",
                    _ => ((TextPiece)piece).Text,
                };
                if (text.Length == 0)
                {
                    continue;
                }
                parser.Spend(text.Length);
                if (last is not null && SameMarks(lastPiece!, piece))
                {
                    Append(text);
                    continue;
                }
                Flush();
                var node = parser.Node("text");
                parser.Spend(Cost(piece));
                if (piece.MarkCount > 0)
                {
                    node["marks"] = new JsonArray([.. piece.Marks.Select(m => (JsonNode)m.DeepClone())]);
                }
                output.Add((JsonNode)node);
                last = node;
                lastPiece = piece;
                only = text;
            }
            Flush();
            return output;
        }
    }

    /// <summary>
    /// Lookups over an inline text, built once when a link destination or code span needs them: unescaped positions of
    /// the characters a destination or title ends at, the parenthesis balance before each position, and backtick runs
    /// by length. A backslash escapes the next character here (as the destination and title rules read it).
    /// </summary>
    private sealed class TextIndex
    {
        // Each is made with its first position: a text has few of them.
        public List<int>? Spaces { get; private set; }

        public List<int>? Greater { get; private set; }

        public List<int>? Newlines { get; private set; }

        public List<int>? DoubleQuotes { get; private set; }

        public List<int>? SingleQuotes { get; private set; }

        public List<int>? CloseParens { get; private set; }

        /// <summary>The unescaped parentheses' positions, and the balance after each.</summary>
        private List<int>? _parens;
        private List<int>? _balances;
        private Dictionary<int, List<int>>? _closeByBalance;
        private Dictionary<int, List<int>>? _runs;

        public TextIndex(string text)
        {
            var escaped = false;
            var balance = 0;
            for (var k = 0; k < text.Length; k++)
            {
                var ch = text[k];
                if (ch == '>')
                {
                    (Greater ??= []).Add(k);
                }
                if (ch == '\n')
                {
                    (Newlines ??= []).Add(k);
                }
                if (ch == '`' && (k == 0 || text[k - 1] != '`'))
                {
                    var run = 1;
                    while (k + run < text.Length && text[k + run] == '`')
                    {
                        run++;
                    }
                    if (!(_runs ??= []).TryGetValue(run, out var list))
                    {
                        _runs[run] = list = [];
                    }
                    list.Add(k);
                }
                if (escaped)
                {
                    escaped = false;
                    continue;
                }
                if (ch == '\\')
                {
                    escaped = true;
                    continue;
                }
                if (IsSpace(ch))
                {
                    (Spaces ??= []).Add(k);
                }
                switch (ch)
                {
                    case '"':
                        (DoubleQuotes ??= []).Add(k);
                        break;
                    case '\'':
                        (SingleQuotes ??= []).Add(k);
                        break;
                    case '(':
                        balance++;
                        Paren(k, balance);
                        break;
                    case ')':
                        (CloseParens ??= []).Add(k);
                        if (!(_closeByBalance ??= []).TryGetValue(balance, out var closes))
                        {
                            _closeByBalance[balance] = closes = [];
                        }
                        closes.Add(k);
                        balance--;
                        Paren(k, balance);
                        break;
                }
            }

            void Paren(int at, int after)
            {
                (_parens ??= []).Add(at);
                (_balances ??= []).Add(after);
            }
        }

        /// <summary>The unescaped <c>(</c> less the <c>)</c> before a position.</summary>
        private int BalanceBefore(int at)
        {
            if (_parens is null)
            {
                return 0;
            }
            var i = _parens.BinarySearch(at);
            i = (i < 0 ? ~i : i) - 1;
            return i < 0 ? 0 : _balances![i];
        }

        /// <summary>The first position in <paramref name="positions"/> at or after <paramref name="from"/>, or -1.</summary>
        public int Next(List<int>? positions, int from)
        {
            if (positions is null)
            {
                return -1;
            }
            var i = positions.BinarySearch(from);
            if (i < 0)
            {
                i = ~i;
            }
            return i < positions.Count ? positions[i] : -1;
        }

        /// <summary>The first unescaped <c>)</c> at or after <paramref name="from"/> with as many <c>(</c> as <c>)</c> between.</summary>
        public int BalancedClose(int from) => _closeByBalance is not null && _closeByBalance.TryGetValue(BalanceBefore(from), out var closes) ? Next(closes, from) : -1;

        /// <summary>The next run of exactly <paramref name="run"/> backticks at or after <paramref name="from"/>, or -1.</summary>
        public int Backticks(int from, int run) => _runs is not null && _runs.TryGetValue(run, out var runs) ? Next(runs, from) : -1;
    }

    /// <summary>Removes backslash escapes of ASCII punctuation.</summary>
    private static string Unescape(string text)
    {
        if (!text.Contains('\\', StringComparison.Ordinal))
        {
            return text;
        }
        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\\' && i + 1 < text.Length && Punctuation.Contains(text[i + 1], StringComparison.Ordinal))
            {
                i++;
            }
            sb.Append(text[i]);
        }
        return sb.ToString();
    }
}
