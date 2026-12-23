using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

#if ARONIA_CLI
namespace Aronia.Cli.Content;
#else
namespace Aronia.Content;
#endif

/// <summary>A construct the HTML had that rich text can't express, and where: a 1-based line and column of the source (a tab counts as four columns), the name of the element, mark or attribute it was, and the top-level block it ended up in.</summary>
public sealed record HtmlIssue(string Kind, string Name, int Line, int Column, int Block);

/// <summary>What <see cref="Html.ToRichText"/> returns: the document, and the constructs it couldn't express.</summary>
/// <param name="Document">A rich-text document (schema version 1), still to be validated like any other input.</param>
/// <param name="Unsupported">One entry per kind of construct kept as text or dropped, sorted: <c>attribute</c>, <c>comment</c>, <c>disallowed</c>, <c>element</c>, <c>image</c>, <c>nesting</c>, <c>newTab</c>, <c>script</c>, <c>style</c>, <c>unsafeLink</c>.</param>
public sealed record HtmlResult(JsonObject Document, IReadOnlyList<string> Unsupported)
{
    /// <summary>Each unsupported construct with its place in the source (at most <see cref="Html.MaxIssues"/>).</summary>
    public IReadOnlyList<HtmlIssue> Issues { get; init; } = [];
}

/// <summary>The rich-text nodes and marks a field allows, for <see cref="Html.ToRichText"/>: a null list allows every one.</summary>
public sealed record HtmlAllow(IReadOnlyList<string>? Nodes = null, IReadOnlyList<string>? Marks = null)
{
    public bool AllowsNode(string type) => Nodes is null || Nodes.Contains(type);
    public bool AllowsMark(string type) => Marks is null || Marks.Contains(type);
}

/// <summary>HTML that would convert to a document with more nodes than its limit, or larger than <see cref="Html.MaxOutput"/> allows.</summary>
public sealed class HtmlTooLargeException(string message) : Exception(message)
{
    /// <summary>Whether the node limit was passed (rather than the output budget).</summary>
    public bool TooManyNodes { get; init; }
}

/// <summary>
/// HTML into the rich-text AST (docs/spec/07-frontend.md#rich-text, ADR 0007): the subset that maps onto the schema, the same
/// conversion as <c>fromHtml</c> in <c>@aronia-cms/richtext</c>, so <c>{ "$html": "…" }</c> input (06, 08) gives the same
/// document a front end's conversion would. Paragraphs, headings, lists, block quotes, preformatted text, tables, rules,
/// breaks, bold, italic, underline, strike, code, sub- and superscript and links (always external; a safe scheme or relative
/// path, never <c>newTab</c>); script, style and comments give no text, images are skipped, unsupported elements and marks
/// are unwrapped or dropped, and what the field doesn't allow is unwrapped the way pasted HTML in the admin is. Everything
/// dropped or unwrapped is reported. tests/fixtures/richtext/html-input holds the cases both implementations run.
/// </summary>
/// <remarks>
/// Input can't drive the time or the size: the tokenizer reads its input once, the DOM is bounded in depth (64) and in size
/// by the input, conversion walks it without getting past the validator's depth (<c>MaxDepth</c>, 20),
/// and the document may not grow past its node limit (<see cref="DefaultMaxNodes"/> unless the caller passes the host's) or
/// <see cref="MaxOutput"/> (<see cref="HtmlTooLargeException"/>, as soon as either is passed). There are no regexes over the
/// input, and whitespace is one explicit class (<see cref="IsSpace"/>).
/// </remarks>
public static class Html
{
    /// <summary>The longest <c>$html</c> value a write takes, in UTF-16 code units (06).</summary>
    public const int MaxLength = Markdown.MaxLength;

    /// <summary>The most a document may cost (a node 16, a text node its text, a mark 16 plus a link's href and title).</summary>
    public const int MaxOutput = Markdown.MaxOutput;

    /// <summary>The most nodes a converted document may have unless the caller passes another.</summary>
    public const int DefaultMaxNodes = Markdown.DefaultMaxNodes;

    /// <summary>The most issues reported with a place.</summary>
    public const int MaxIssues = Markdown.MaxIssues;

    /// <summary>The deepest element tree parsed; deeper start tags are dropped and reported (<c>nesting</c>).</summary>
    private const int MaxDomDepth = 64;

    /// <summary>The validator's depth limit (<c>MaxDepth</c>); conversion keeps documents within it.</summary>
    private const int MaxDepth = 20;

    /// <summary>HTML's whitespace: space, tab, line feed, form feed, carriage return.</summary>
    private static bool IsSpace(char ch) => ch is ' ' or '\t' or '\n' or '\r' or '\f';

    /// <summary>
    /// Parses HTML into a rich-text document of at most <paramref name="maxNodes"/> nodes. With <paramref name="allow"/>,
    /// nodes and marks it doesn't allow are unwrapped or dropped and reported like anything else rich text can't express.
    /// </summary>
    /// <exception cref="HtmlTooLargeException">The document would have more than <paramref name="maxNodes"/> nodes, or be larger than <see cref="MaxOutput"/>; thrown as soon as it would.</exception>
    public static HtmlResult ToRichText(string html, int maxNodes = DefaultMaxNodes, HtmlAllow? allow = null)
    {
        var normalized = html.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var parser = new Parser(maxNodes, allow);
        var root = parser.Parse(normalized);
        var document = parser.Convert(root);
        return new HtmlResult(document, [.. parser.Unsupported]) { Issues = parser.Issues };
    }

    private abstract class DomNode(int line, int column)
    {
        public int Line { get; } = line;
        public int Column { get; } = column;
    }

    private sealed class DomText(string text, int line, int column) : DomNode(line, column)
    {
        public string Text { get; } = text;
    }

    private sealed class DomElement(string tag, List<(string Name, string Value)> attrs, int line, int column) : DomNode(line, column)
    {
        public string Tag { get; } = tag;
        public List<(string Name, string Value)> Attrs { get; } = attrs;
        public List<DomNode> Children { get; } = [];

        public string? Attr(string name)
        {
            foreach (var (key, value) in Attrs)
            {
                if (key == name)
                {
                    return value;
                }
            }
            return null;
        }
    }

    private sealed class DomOpaque(string kind, string name, int line, int column) : DomNode(line, column)
    {
        public string Kind { get; } = kind;
        public string Name { get; } = name;
    }

    private static readonly HashSet<string> VoidTags = new(StringComparer.Ordinal)
    {
        "area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "param", "source", "track", "wbr",
    };

    private static readonly HashSet<string> RawSkipTags = new(StringComparer.Ordinal)
    {
        "script", "style", "title", "textarea", "xmp", "iframe", "noembed", "noframes", "noscript", "template",
        "svg", "math", "canvas", "audio", "video", "object", "head", "select",
    };

    private static readonly HashSet<string> BlockTags = new(StringComparer.Ordinal)
    {
        "p", "h1", "h2", "h3", "h4", "h5", "h6", "ul", "ol", "li", "blockquote", "pre", "hr", "table", "thead", "tbody",
        "tfoot", "tr", "td", "th", "caption", "colgroup", "div", "section", "article", "main", "header", "footer", "nav",
        "aside", "figure", "figcaption", "address", "details", "summary", "dialog", "center", "dir", "menu", "dl", "dt",
        "dd", "form", "fieldset", "legend", "hgroup", "html", "body", "col",
    };

    private static readonly HashSet<string> ClosesParagraph = new(StringComparer.Ordinal)
    {
        "address", "article", "aside", "blockquote", "details", "dialog", "dir", "div", "dl", "fieldset", "figcaption",
        "figure", "footer", "form", "h1", "h2", "h3", "h4", "h5", "h6", "header", "hgroup", "hr", "main", "menu", "nav",
        "ol", "p", "pre", "section", "table", "ul",
    };

    private static readonly string[] MarkOrder = ["link", "bold", "italic", "underline", "strike", "code", "subscript", "superscript"];

    private static int MarkIndex(string type)
    {
        var i = Array.IndexOf(MarkOrder, type);
        return i < 0 ? MarkOrder.Length : i;
    }

    private sealed record Mark(string Type, string? Href = null, string? Title = null);

    private sealed class Parser(int maxNodes, HtmlAllow? allow)
    {
        public SortedSet<string> Unsupported { get; } = new(StringComparer.Ordinal);
        public List<HtmlIssue> Issues { get; } = [];

        private long _spent;
        private long _nodes = 1; // the document itself
        private int _topBlock;

        public void Report(string kind, string name, int line, int column)
        {
            Unsupported.Add(kind);
            if (Issues.Count < MaxIssues)
            {
                Issues.Add(new HtmlIssue(kind, name, line, column, _topBlock));
            }
        }

        private void Spend(long units)
        {
            _spent += units;
            if (_spent > MaxOutput)
            {
                throw new HtmlTooLargeException($"The HTML converts to a document larger than rich text allows ({MaxOutput:N0} units: 16 a node, a text node its text, 16 a mark plus a link's target).");
            }
        }

        private void Count(int nodes)
        {
            _nodes += nodes;
            if (_nodes > maxNodes)
            {
                throw new HtmlTooLargeException($"The HTML converts to a document of more than {maxNodes:N0} nodes, the most it may have here.") { TooManyNodes = true };
            }
        }

        private JsonObject NewNode(string type)
        {
            Count(1);
            Spend(16);
            return new JsonObject { ["type"] = type };
        }

        // -------------------------------------------------------------------------------------------------------
        // Tokenizer and tree builder: one pass, a stack for open elements, bounded depth, no regexes.
        // -------------------------------------------------------------------------------------------------------

        public DomElement Parse(string input)
        {
            var root = new DomElement("#root", [], 1, 1);
            var stack = new List<DomElement> { root };
            var pos = 0;
            var line = 1;
            var column = 1;
            var length = input.Length;

            void AdvanceTo(int target)
            {
                target = Math.Min(target, length);
                while (pos < target)
                {
                    var ch = input[pos++];
                    if (ch == '\n')
                    {
                        line++;
                        column = 1;
                    }
                    else if (ch == '\t')
                    {
                        column += 4;
                    }
                    else
                    {
                        column++;
                    }
                }
            }

            DomElement Current() => stack[^1];

            void AddText(DomNode node)
            {
                if (node is DomText text && text.Text.Length == 0)
                {
                    return;
                }
                Current().Children.Add(node);
            }

            void CloseForOpen(string tag)
            {
                void CloseNearest(string[] targets, string[] boundaries)
                {
                    for (var i = stack.Count - 1; i >= 1; i--)
                    {
                        var open = stack[i].Tag;
                        if (Array.IndexOf(boundaries, open) >= 0)
                        {
                            return;
                        }
                        if (Array.IndexOf(targets, open) >= 0)
                        {
                            stack.RemoveRange(i, stack.Count - i);
                            return;
                        }
                    }
                }

                if (ClosesParagraph.Contains(tag))
                {
                    CloseNearest(["p"], ["table", "td", "th", "blockquote", "li"]);
                }
                if (tag == "li")
                {
                    CloseNearest(["li"], ["ul", "ol", "table", "td", "th"]);
                }
                if (tag is "dt" or "dd")
                {
                    CloseNearest(["dt", "dd"], ["dl", "table", "td", "th"]);
                }
                if (tag == "tr")
                {
                    CloseNearest(["tr"], ["table", "thead", "tbody", "tfoot"]);
                }
                if (tag is "td" or "th")
                {
                    CloseNearest(["td", "th"], ["tr", "table"]);
                }
                if (tag is "thead" or "tbody" or "tfoot")
                {
                    CloseNearest(["thead", "tbody", "tfoot"], ["table"]);
                }
                if (tag is "option" or "optgroup")
                {
                    CloseNearest(["option"], ["select", "datalist"]);
                }
            }

            void CloseTag(string tag)
            {
                for (var i = stack.Count - 1; i >= 1; i--)
                {
                    if (stack[i].Tag == tag)
                    {
                        stack.RemoveRange(i, stack.Count - i);
                        return;
                    }
                }
            }

            static bool IsTagNameStart(char ch) => char.IsAsciiLetter(ch);
            static bool IsTagNameChar(char ch) => char.IsAsciiLetterOrDigit(ch) || ch is '-' or ':' or '_';

            string DecodeEntities(string raw)
            {
                if (raw.IndexOf('&') < 0)
                {
                    return raw.Replace('\0', '\uFFFD');
                }
                var sb = new StringBuilder(raw.Length);
                for (var i = 0; i < raw.Length;)
                {
                    if (raw[i] == '&' && TryDecodeEntity(raw, i, out var decoded, out var consumed))
                    {
                        sb.Append(decoded);
                        i += consumed;
                    }
                    else
                    {
                        sb.Append(raw[i] == '\0' ? '\uFFFD' : raw[i]);
                        i++;
                    }
                }
                return sb.ToString();
            }

            while (pos < length)
            {
                var lt = input.IndexOf('<', pos);
                if (lt < 0)
                {
                    AddText(new DomText(DecodeEntities(input[pos..]), line, column));
                    AdvanceTo(length);
                    break;
                }
                if (lt > pos)
                {
                    AddText(new DomText(DecodeEntities(input[pos..lt]), line, column));
                    AdvanceTo(lt);
                }

                var startLine = line;
                var startColumn = column;
                var startPos = pos;
                if (pos + 1 >= length)
                {
                    AddText(new DomText("<", startLine, startColumn));
                    AdvanceTo(pos + 1);
                    break;
                }
                var next = input[pos + 1];
                if (next == '!')
                {
                    if (string.CompareOrdinal(input, pos, "<!--", 0, 4) == 0)
                    {
                        var end = input.IndexOf("-->", pos + 4, StringComparison.Ordinal);
                        var stop = end < 0 ? length : end + 3;
                        AddText(new DomOpaque("comment", "", startLine, startColumn));
                        AdvanceTo(stop);
                        continue;
                    }
                    if (string.CompareOrdinal(input, pos, "<![CDATA[", 0, 9) == 0)
                    {
                        var end = input.IndexOf("]]>", pos + 9, StringComparison.Ordinal);
                        AdvanceTo(end < 0 ? length : end + 3);
                        continue;
                    }
                    var close = input.IndexOf('>', pos + 2);
                    AdvanceTo(close < 0 ? length : close + 1);
                    continue;
                }
                if (next == '?')
                {
                    var close = input.IndexOf('>', pos + 2);
                    AdvanceTo(close < 0 ? length : close + 1);
                    continue;
                }
                if (next == '/')
                {
                    AdvanceTo(pos + 2);
                    while (pos < length && IsSpace(input[pos]))
                    {
                        AdvanceTo(pos + 1);
                    }
                    var nameStart = pos;
                    while (pos < length && IsTagNameChar(input[pos]))
                    {
                        AdvanceTo(pos + 1);
                    }
                    var tag = input[nameStart..pos].ToLowerInvariant();
                    var close = input.IndexOf('>', pos);
                    AdvanceTo(close < 0 ? length : close + 1);
                    if (tag.Length > 0)
                    {
                        CloseTag(tag);
                    }
                    continue;
                }
                if (!IsTagNameStart(next))
                {
                    AddText(new DomText("<", startLine, startColumn));
                    AdvanceTo(pos + 1);
                    continue;
                }

                // Open tag.
                AdvanceTo(pos + 1);
                var nameFrom = pos;
                while (pos < length && IsTagNameChar(input[pos]))
                {
                    AdvanceTo(pos + 1);
                }
                var tagName = input[nameFrom..pos].ToLowerInvariant();
                var attrs = new List<(string Name, string Value)>();
                var selfClosing = false;
                var closed = false;
                while (pos < length)
                {
                    while (pos < length && IsSpace(input[pos]))
                    {
                        AdvanceTo(pos + 1);
                    }
                    if (pos >= length)
                    {
                        break;
                    }
                    var ch = input[pos];
                    if (ch == '>')
                    {
                        AdvanceTo(pos + 1);
                        closed = true;
                        break;
                    }
                    if (ch == '/')
                    {
                        if (pos + 1 < length && input[pos + 1] == '>')
                        {
                            AdvanceTo(pos + 2);
                            selfClosing = true;
                            closed = true;
                            break;
                        }
                        AdvanceTo(pos + 1);
                        continue;
                    }
                    var attrFrom = pos;
                    while (pos < length)
                    {
                        var c = input[pos];
                        if (IsSpace(c) || c is '=' or '>' or '/')
                        {
                            break;
                        }
                        AdvanceTo(pos + 1);
                    }
                    var attrName = input[attrFrom..pos].ToLowerInvariant();
                    if (attrName.Length == 0)
                    {
                        AdvanceTo(pos + 1);
                        continue;
                    }
                    while (pos < length && IsSpace(input[pos]))
                    {
                        AdvanceTo(pos + 1);
                    }
                    var attrValue = "";
                    if (pos < length && input[pos] == '=')
                    {
                        AdvanceTo(pos + 1);
                        while (pos < length && IsSpace(input[pos]))
                        {
                            AdvanceTo(pos + 1);
                        }
                        if (pos < length && input[pos] is '"' or '\'')
                        {
                            var quote = input[pos];
                            AdvanceTo(pos + 1);
                            var valueFrom = pos;
                            while (pos < length && input[pos] != quote)
                            {
                                AdvanceTo(pos + 1);
                            }
                            attrValue = DecodeEntities(input[valueFrom..pos]);
                            if (pos < length)
                            {
                                AdvanceTo(pos + 1);
                            }
                        }
                        else
                        {
                            var valueFrom = pos;
                            while (pos < length)
                            {
                                var c = input[pos];
                                if (IsSpace(c) || c == '>')
                                {
                                    break;
                                }
                                AdvanceTo(pos + 1);
                            }
                            attrValue = DecodeEntities(input[valueFrom..pos]);
                        }
                    }
                    if (!attrs.Any(a => a.Name == attrName))
                    {
                        attrs.Add((attrName, attrValue));
                    }
                }
                if (!closed)
                {
                    AddText(new DomText(DecodeEntities(input[startPos..]), startLine, startColumn));
                    AdvanceTo(length);
                    break;
                }

                if (tagName == "plaintext")
                {
                    AddText(new DomOpaque("element", tagName, startLine, startColumn));
                    AdvanceTo(length);
                    break;
                }

                if (RawSkipTags.Contains(tagName))
                {
                    var close = FindRawClose(input, pos, tagName);
                    if (close < 0)
                    {
                        AdvanceTo(length);
                    }
                    else
                    {
                        var gt = input.IndexOf('>', close);
                        AdvanceTo(gt < 0 ? length : gt + 1);
                    }
                    var kind = tagName is "script" or "style" ? tagName : "element";
                    AddText(new DomOpaque(kind, tagName, startLine, startColumn));
                    continue;
                }

                CloseForOpen(tagName);
                if (!VoidTags.Contains(tagName) && stack.Count - 1 >= MaxDomDepth)
                {
                    AddText(new DomOpaque("nesting", tagName, startLine, startColumn));
                    continue;
                }
                var element = new DomElement(tagName, attrs, startLine, startColumn);
                Current().Children.Add(element);
                if (!VoidTags.Contains(tagName) && !selfClosing)
                {
                    stack.Add(element);
                }
            }
            return root;
        }

        private static int FindRawClose(string input, int from, string tag)
        {
            var i = from;
            while (i < input.Length)
            {
                var slash = input.IndexOf("</", i, StringComparison.Ordinal);
                if (slash < 0)
                {
                    return -1;
                }
                var nameStart = slash + 2;
                if (nameStart + tag.Length <= input.Length && string.Compare(input, nameStart, tag, 0, tag.Length, StringComparison.OrdinalIgnoreCase) == 0)
                {
                    var after = nameStart + tag.Length;
                    if (after >= input.Length || input[after] is '>' or '/' || IsSpace(input[after]))
                    {
                        return slash;
                    }
                }
                i = slash + 2;
            }
            return -1;
        }

        // -------------------------------------------------------------------------------------------------------
        // Entities: numeric and a compact table of common named references; unknown ones stay literal.
        // -------------------------------------------------------------------------------------------------------

        private static readonly Dictionary<string, string> NamedEntities = new(StringComparer.Ordinal)
        {
            ["amp"] = "&", ["AMP"] = "&", ["lt"] = "<", ["LT"] = "<", ["gt"] = ">", ["GT"] = ">", ["quot"] = "\"", ["QUOT"] = "\"",
            ["apos"] = "'", ["nbsp"] = "\u00A0", ["ensp"] = "\u2002", ["emsp"] = "\u2003", ["thinsp"] = "\u2009",
            ["ndash"] = "\u2013", ["mdash"] = "\u2014", ["hellip"] = "\u2026", ["lsquo"] = "\u2018", ["rsquo"] = "\u2019",
            ["sbquo"] = "\u201A", ["ldquo"] = "\u201C", ["rdquo"] = "\u201D", ["bdquo"] = "\u201E", ["middot"] = "\u00B7",
            ["bull"] = "\u2022", ["copy"] = "\u00A9", ["reg"] = "\u00AE", ["trade"] = "\u2122", ["deg"] = "\u00B0",
            ["plusmn"] = "\u00B1", ["times"] = "\u00D7", ["divide"] = "\u00F7", ["frac12"] = "\u00BD", ["frac14"] = "\u00BC",
            ["frac34"] = "\u00BE", ["sup1"] = "\u00B9", ["sup2"] = "\u00B2", ["sup3"] = "\u00B3", ["micro"] = "\u00B5",
            ["pound"] = "\u00A3", ["euro"] = "\u20AC", ["yen"] = "\u00A5", ["cent"] = "\u00A2", ["sect"] = "\u00A7",
            ["para"] = "\u00B6", ["laquo"] = "\u00AB", ["raquo"] = "\u00BB", ["lsaquo"] = "\u2039", ["rsaquo"] = "\u203A",
            ["iexcl"] = "\u00A1", ["iquest"] = "\u00BF", ["shy"] = "\u00AD", ["zwnj"] = "\u200C", ["zwj"] = "\u200D",
            ["lrm"] = "\u200E", ["rlm"] = "\u200F", ["larr"] = "\u2190", ["uarr"] = "\u2191", ["rarr"] = "\u2192", ["darr"] = "\u2193",
            ["harr"] = "\u2194", ["crarr"] = "\u21B5", ["le"] = "\u2264", ["ge"] = "\u2265", ["ne"] = "\u2260", ["asymp"] = "\u2248",
            ["equiv"] = "\u2261", ["infin"] = "\u221E", ["minus"] = "\u2212", ["lowast"] = "\u2217", ["radic"] = "\u221A",
            ["sum"] = "\u2211", ["prod"] = "\u220F", ["part"] = "\u2202", ["nabla"] = "\u2207", ["empty"] = "\u2205",
            ["isin"] = "\u2208", ["notin"] = "\u2209", ["cap"] = "\u2229", ["cup"] = "\u222A", ["int"] = "\u222B",
            ["there4"] = "\u2234", ["sim"] = "\u223C", ["cong"] = "\u2245", ["sub"] = "\u2282", ["sup"] = "\u2283",
            ["nsub"] = "\u2284", ["sube"] = "\u2286", ["supe"] = "\u2287", ["oplus"] = "\u2295", ["otimes"] = "\u2297",
            ["perp"] = "\u22A5", ["sdot"] = "\u22C5", ["alpha"] = "\u03B1", ["beta"] = "\u03B2", ["gamma"] = "\u03B3",
            ["delta"] = "\u03B4", ["epsilon"] = "\u03B5", ["zeta"] = "\u03B6", ["eta"] = "\u03B7", ["theta"] = "\u03B8",
            ["iota"] = "\u03B9", ["kappa"] = "\u03BA", ["lambda"] = "\u03BB", ["mu"] = "\u03BC", ["nu"] = "\u03BD",
            ["xi"] = "\u03BE", ["omicron"] = "\u03BF", ["pi"] = "\u03C0", ["rho"] = "\u03C1", ["sigma"] = "\u03C3",
            ["sigmaf"] = "\u03C2", ["tau"] = "\u03C4", ["upsilon"] = "\u03C5", ["phi"] = "\u03C6", ["chi"] = "\u03C7",
            ["psi"] = "\u03C8", ["omega"] = "\u03C9", ["Alpha"] = "\u0391", ["Beta"] = "\u0392", ["Gamma"] = "\u0393",
            ["Delta"] = "\u0394", ["Epsilon"] = "\u0395", ["Zeta"] = "\u0396", ["Eta"] = "\u0397", ["Theta"] = "\u0398",
            ["Iota"] = "\u0399", ["Kappa"] = "\u039A", ["Lambda"] = "\u039B", ["Mu"] = "\u039C", ["Nu"] = "\u039D",
            ["Xi"] = "\u039E", ["Omicron"] = "\u039F", ["Pi"] = "\u03A0", ["Rho"] = "\u03A1", ["Sigma"] = "\u03A3",
            ["Tau"] = "\u03A4", ["Upsilon"] = "\u03A5", ["Phi"] = "\u03A6", ["Chi"] = "\u03A7", ["Psi"] = "\u03A8",
            ["Omega"] = "\u03A9", ["acirc"] = "\u00E2", ["aacute"] = "\u00E1", ["agrave"] = "\u00E0", ["auml"] = "\u00E4",
            ["aring"] = "\u00E5", ["atilde"] = "\u00E3", ["aelig"] = "\u00E6", ["ccedil"] = "\u00E7", ["eacute"] = "\u00E9",
            ["egrave"] = "\u00E8", ["ecirc"] = "\u00EA", ["euml"] = "\u00EB", ["iacute"] = "\u00ED", ["igrave"] = "\u00EC",
            ["icirc"] = "\u00EE", ["iuml"] = "\u00EF", ["ntilde"] = "\u00F1", ["oacute"] = "\u00F3", ["ograve"] = "\u00F2",
            ["ocirc"] = "\u00F4", ["ouml"] = "\u00F6", ["otilde"] = "\u00F5", ["oslash"] = "\u00F8", ["uacute"] = "\u00FA",
            ["ugrave"] = "\u00F9", ["ucirc"] = "\u00FB", ["uuml"] = "\u00FC", ["yacute"] = "\u00FD", ["yuml"] = "\u00FF",
            ["szlig"] = "\u00DF", ["Acirc"] = "\u00C2", ["Aacute"] = "\u00C1", ["Agrave"] = "\u00C0", ["Auml"] = "\u00C4",
            ["Aring"] = "\u00C5", ["Atilde"] = "\u00C3", ["AElig"] = "\u00C6", ["Ccedil"] = "\u00C7", ["Eacute"] = "\u00C9",
            ["Egrave"] = "\u00C8", ["Ecirc"] = "\u00CA", ["Euml"] = "\u00CB", ["Iacute"] = "\u00CD", ["Igrave"] = "\u00CC",
            ["Icirc"] = "\u00CE", ["Iuml"] = "\u00CF", ["Ntilde"] = "\u00D1", ["Oacute"] = "\u00D3", ["Ograve"] = "\u00D2",
            ["Ocirc"] = "\u00D4", ["Ouml"] = "\u00D6", ["Otilde"] = "\u00D5", ["Oslash"] = "\u00D8", ["Uacute"] = "\u00DA",
            ["Ugrave"] = "\u00D9", ["Ucirc"] = "\u00DB", ["Uuml"] = "\u00DC", ["Yacute"] = "\u00DD",
        };

        /// <summary>Decodes one entity starting at <paramref name="at"/> (an <c>&amp;</c>) when it is complete; unknown or incomplete stays literal.</summary>
        private static bool TryDecodeEntity(string text, int at, out string decoded, out int consumed)
        {
            decoded = "";
            consumed = 0;
            var i = at + 1;
            if (i >= text.Length)
            {
                return false;
            }
            if (text[i] == '#')
            {
                i++;
                var hex = false;
                if (i < text.Length && text[i] is 'x' or 'X')
                {
                    hex = true;
                    i++;
                }
                var digits = 0;
                var value = 0;
                while (i < text.Length && digits < 8)
                {
                    var ch = text[i];
                    var d = hex ? (ch is >= '0' and <= '9' ? ch - '0' : ch is >= 'a' and <= 'f' ? ch - 'a' + 10 : ch is >= 'A' and <= 'F' ? ch - 'A' + 10 : -1)
                        : (ch is >= '0' and <= '9' ? ch - '0' : -1);
                    if (d < 0)
                    {
                        break;
                    }
                    if (value <= 0x10FFFF)
                    {
                        value = value * (hex ? 16 : 10) + d;
                    }
                    digits++;
                    i++;
                }
                if (digits == 0 || i >= text.Length || text[i] != ';')
                {
                    return false;
                }
                i++;
                string result;
                if (value == 0 || value > 0x10FFFF || (value >= 0xD800 && value <= 0xDFFF))
                {
                    result = "\uFFFD";
                }
                else if (value is '\r' or '\n' or '\f' or '\t')
                {
                    result = "";
                }
                else
                {
                    result = char.ConvertFromUtf32(value);
                }
                decoded = result;
                consumed = i - at;
                return true;
            }
            var nameFrom = i;
            while (i < text.Length && char.IsAsciiLetterOrDigit(text[i]) && i - nameFrom < 32)
            {
                i++;
            }
            if (i == nameFrom || i >= text.Length || text[i] != ';')
            {
                return false;
            }
            var name = text[nameFrom..i];
            if (!NamedEntities.TryGetValue(name, out var named))
            {
                return false;
            }
            decoded = named;
            consumed = i + 1 - at;
            return true;
        }

        // -------------------------------------------------------------------------------------------------------
        // Conversion to rich text: marks, blocks, node budget and issues.
        // -------------------------------------------------------------------------------------------------------

        private sealed class Flow
        {
            public List<JsonNode> Items { get; } = [];
            public StringBuilder? Text { get; set; }
            public List<Mark> Marks { get; set; } = [];
            public bool HasText { get; set; }
            public bool PendingSpace { get; set; }
            public List<Mark> PendingMarks { get; set; } = [];
            public bool HasContent { get; set; }
        }

        public JsonObject Convert(DomElement root)
        {
            var blocks = new JsonArray();
            var flow = new Flow();
            EmitChildren(root.Children, 2, [], blocks, true, flow);
            FlushFlow(flow, blocks);
            return new JsonObject
            {
                ["type"] = "doc",
                ["attrs"] = new JsonObject { ["schemaVersion"] = 1 },
                ["content"] = blocks,
            };
        }

        private void EmitFlow(List<DomNode> children, int depth, List<Mark> marks, JsonArray blocks)
        {
            var flow = new Flow();
            EmitChildren(children, depth, marks, blocks, false, flow);
            FlushFlow(flow, blocks);
        }

        private void EmitChildren(List<DomNode> nodes, int depth, List<Mark> marks, JsonArray blocks, bool top, Flow flow)
        {
            foreach (var node in nodes)
            {
                if (top)
                {
                    _topBlock = blocks.Count;
                }
                switch (node)
                {
                    case DomText text:
                        AppendInlineText(flow, text.Text, marks);
                        break;
                    case DomOpaque opaque:
                        Report(opaque.Kind, opaque.Name, opaque.Line, opaque.Column);
                        break;
                    case DomElement element:
                        if (BlockTags.Contains(element.Tag))
                        {
                            FlushFlow(flow, blocks);
                            EmitBlock(element, depth, marks, blocks);
                        }
                        else
                        {
                            ProcessInlineElement(element, marks, flow);
                        }
                        break;
                }
            }
        }

        private void ProcessInlineNodes(List<DomNode> nodes, List<Mark> marks, Flow flow)
        {
            foreach (var node in nodes)
            {
                switch (node)
                {
                    case DomText text:
                        AppendInlineText(flow, text.Text, marks);
                        break;
                    case DomOpaque opaque:
                        Report(opaque.Kind, opaque.Name, opaque.Line, opaque.Column);
                        break;
                    case DomElement element:
                        if (BlockTags.Contains(element.Tag))
                        {
                            // Illegal inside a heading or paragraph: its text stays inline.
                            ProcessInlineNodes(element.Children, marks, flow);
                        }
                        else
                        {
                            ProcessInlineElement(element, marks, flow);
                        }
                        break;
                }
            }
        }

        private void CheckAttributes(DomElement element)
        {
            foreach (var (name, _) in element.Attrs)
            {
                if (name.Length > 2 && name.StartsWith("on", StringComparison.Ordinal))
                {
                    Report("attribute", name, element.Line, element.Column);
                }
                else if (name == "style")
                {
                    Report("attribute", name, element.Line, element.Column);
                }
                else if (name == "target" && element.Tag == "a")
                {
                    Report("newTab", name, element.Line, element.Column);
                }
            }
        }

        private void ProcessInlineElement(DomElement element, List<Mark> marks, Flow flow)
        {
            CheckAttributes(element);
            switch (element.Tag)
            {
                case "br":
                    AddBreak(flow, marks, element);
                    return;
                case "img":
                    Report("image", "img", element.Line, element.Column);
                    return;
                case "b":
                case "strong":
                    EnterMark(element, marks, "bold", flow);
                    return;
                case "i":
                case "em":
                    EnterMark(element, marks, "italic", flow);
                    return;
                case "u":
                    EnterMark(element, marks, "underline", flow);
                    return;
                case "s":
                case "strike":
                case "del":
                    EnterMark(element, marks, "strike", flow);
                    return;
                case "sub":
                    EnterMark(element, marks, "subscript", flow);
                    return;
                case "sup":
                    EnterMark(element, marks, "superscript", flow);
                    return;
                case "code":
                case "kbd":
                case "samp":
                    EnterMark(element, marks, "code", flow);
                    return;
                case "a":
                    EnterLink(element, marks, flow);
                    return;
                default:
                    Report("element", element.Tag, element.Line, element.Column);
                    ProcessInlineNodes(element.Children, marks, flow);
                    return;
            }
        }

        private void EnterMark(DomElement element, List<Mark> marks, string type, Flow flow)
        {
            if (allow is not null && !allow.AllowsMark(type))
            {
                Report("disallowed", type, element.Line, element.Column);
                ProcessInlineNodes(element.Children, marks, flow);
                return;
            }
            if (marks.Any(m => m.Type == type))
            {
                ProcessInlineNodes(element.Children, marks, flow);
                return;
            }
            var next = new List<Mark>(marks) { new(type) };
            next.Sort((a, b) => MarkIndex(a.Type).CompareTo(MarkIndex(b.Type)));
            ProcessInlineNodes(element.Children, next, flow);
        }

        private void EnterLink(DomElement element, List<Mark> marks, Flow flow)
        {
            if (!(allow?.AllowsMark("link") ?? true))
            {
                Report("disallowed", "link", element.Line, element.Column);
                ProcessInlineNodes(element.Children, marks, flow);
                return;
            }
            if (marks.Any(m => m.Type == "link"))
            {
                ProcessInlineNodes(element.Children, marks, flow);
                return;
            }
            var raw = element.Attr("href");
            var href = raw?.Trim() ?? "";
            if (href.Length == 0 || !Markdown.IsSafeHref(href))
            {
                Report("unsafeLink", "a", element.Line, element.Column);
                ProcessInlineNodes(element.Children, marks, flow);
                return;
            }
            var title = element.Attr("title");
            if (title is { Length: 0 })
            {
                title = null;
            }
            var next = new List<Mark>(marks) { new("link", href, title) };
            next.Sort((a, b) => MarkIndex(a.Type).CompareTo(MarkIndex(b.Type)));
            ProcessInlineNodes(element.Children, next, flow);
        }

        private void AddBreak(Flow flow, List<Mark> marks, DomElement element)
        {
            if (!(allow?.AllowsNode("hardBreak") ?? true))
            {
                Report("disallowed", "hardBreak", element.Line, element.Column);
                if (flow.HasContent && !flow.PendingSpace)
                {
                    flow.PendingSpace = true;
                    flow.PendingMarks = marks;
                }
                return;
            }
            FlushText(flow);
            flow.PendingSpace = false;
            flow.PendingMarks = [];
            Count(1);
            Spend(16);
            flow.Items.Add(new JsonObject { ["type"] = "hardBreak" });
            flow.HasContent = true;
        }

        private void AppendInlineText(Flow flow, string text, List<Mark> marks)
        {
            if (text.Length == 0)
            {
                return;
            }
            var chunk = new StringBuilder(text.Length);
            foreach (var ch in text)
            {
                if (IsSpace(ch))
                {
                    if (chunk.Length > 0)
                    {
                        AppendText(flow, chunk.ToString(), marks);
                        chunk.Clear();
                    }
                    if (flow.HasContent && !flow.PendingSpace)
                    {
                        flow.PendingSpace = true;
                        flow.PendingMarks = marks;
                    }
                }
                else
                {
                    if (flow.PendingSpace)
                    {
                        var marksOfSpace = flow.PendingMarks;
                        flow.PendingSpace = false;
                        flow.PendingMarks = [];
                        AppendText(flow, " ", marksOfSpace);
                    }
                    chunk.Append(ch);
                }
            }
            if (chunk.Length > 0)
            {
                AppendText(flow, chunk.ToString(), marks);
            }
        }

        private void AppendText(Flow flow, string value, List<Mark> marks)
        {
            if (value.Length == 0)
            {
                return;
            }
            if (flow.HasText && SameMarks(flow.Marks, marks))
            {
                Spend(value.Length);
                flow.Text!.Append(value);
                flow.HasContent = true;
                return;
            }
            FlushText(flow);
            Count(1);
            var markCost = 0L;
            foreach (var mark in marks)
            {
                markCost += 16;
                if (mark.Type == "link")
                {
                    markCost += mark.Href?.Length ?? 0;
                    markCost += mark.Title?.Length ?? 0;
                }
            }
            Spend(markCost + value.Length);
            flow.Marks = marks;
            flow.Text = new StringBuilder(value);
            flow.HasText = true;
            flow.HasContent = true;
        }

        private static bool SameMarks(List<Mark> a, List<Mark> b)
        {
            if (a.Count != b.Count)
            {
                return false;
            }
            for (var i = 0; i < a.Count; i++)
            {
                if (a[i] != b[i])
                {
                    return false;
                }
            }
            return true;
        }

        private void FlushText(Flow flow)
        {
            if (!flow.HasText)
            {
                return;
            }
            var node = new JsonObject { ["type"] = "text", ["text"] = flow.Text!.ToString() };
            if (flow.Marks.Count > 0)
            {
                var marks = new JsonArray();
                foreach (var mark in flow.Marks)
                {
                    marks.Add((JsonNode)MarkJson(mark));
                }
                node["marks"] = marks;
            }
            flow.Items.Add(node);
            flow.Text = null;
            flow.Marks = [];
            flow.HasText = false;
        }

        private static JsonObject MarkJson(Mark mark)
        {
            var node = new JsonObject { ["type"] = mark.Type };
            if (mark.Type == "link")
            {
                var attrs = new JsonObject { ["kind"] = "external", ["href"] = mark.Href! };
                if (!string.IsNullOrEmpty(mark.Title))
                {
                    attrs["title"] = mark.Title;
                }
                node["attrs"] = attrs;
            }
            return node;
        }

        private void FlushFlow(Flow flow, JsonArray blocks)
        {
            flow.PendingSpace = false;
            flow.PendingMarks = [];
            FlushText(flow);
            if (flow.Items.Count == 0)
            {
                return;
            }
            var paragraph = NewNode("paragraph");
            paragraph["content"] = new JsonArray([.. flow.Items]);
            blocks.Add((JsonNode)paragraph);
            flow.Items.Clear();
            flow.HasContent = false;
        }

        private JsonObject TextNode(string text, List<Mark> marks)
        {
            Count(1);
            var cost = 16L;
            foreach (var mark in marks)
            {
                cost += 16;
                if (mark.Type == "link")
                {
                    cost += mark.Href?.Length ?? 0;
                    cost += mark.Title?.Length ?? 0;
                }
            }
            Spend(cost + text.Length);
            var node = new JsonObject { ["type"] = "text", ["text"] = text };
            if (marks.Count > 0)
            {
                var array = new JsonArray();
                foreach (var mark in marks)
                {
                    array.Add((JsonNode)MarkJson(mark));
                }
                node["marks"] = array;
            }
            return node;
        }

        private void EmitBlock(DomElement element, int depth, List<Mark> marks, JsonArray blocks)
        {
            CheckAttributes(element);
            switch (element.Tag)
            {
                case "p":
                    EmitParagraph(element, depth, marks, blocks);
                    return;
                case "h1":
                case "h2":
                case "h3":
                case "h4":
                case "h5":
                case "h6":
                    EmitHeading(element, depth, marks, blocks, element.Tag[1] - '0');
                    return;
                case "pre":
                    EmitCodeBlock(element, depth, marks, blocks);
                    return;
                case "blockquote":
                    if ((allow?.AllowsNode("blockquote") ?? true) && depth <= MaxDepth - 2)
                    {
                        var node = NewNode("blockquote");
                        var content = new JsonArray();
                        if (!ConvertContainer(element.Children, depth + 1, marks, content))
                        {
                            content.Add((JsonNode)NewNode("paragraph"));
                        }
                        node["content"] = content;
                        blocks.Add((JsonNode)node);
                    }
                    else
                    {
                        if (!(allow?.AllowsNode("blockquote") ?? true))
                        {
                            Report("disallowed", "blockquote", element.Line, element.Column);
                        }
                        else
                        {
                            Report("nesting", element.Tag, element.Line, element.Column);
                        }
                        EmitFlow(element.Children, depth, marks, blocks);
                    }
                    return;
                case "ul":
                    EmitList(element, depth, marks, blocks, bullet: true);
                    return;
                case "ol":
                    EmitList(element, depth, marks, blocks, bullet: false);
                    return;
                case "table":
                    EmitTable(element, depth, marks, blocks);
                    return;
                case "hr":
                    if (allow?.AllowsNode("horizontalRule") ?? true)
                    {
                        blocks.Add((JsonNode)NewNode("horizontalRule"));
                    }
                    else
                    {
                        Report("disallowed", "horizontalRule", element.Line, element.Column);
                    }
                    return;
                case "html":
                case "body":
                    EmitFlow(element.Children, depth, marks, blocks);
                    return;
                default:
                    Report("element", element.Tag, element.Line, element.Column);
                    EmitFlow(element.Children, depth, marks, blocks);
                    return;
            }
        }

        /// <summary>Converts children into in-place blocks (a list item, a cell, a block quote); true when any block was made.</summary>
        private bool ConvertContainer(List<DomNode> children, int depth, List<Mark> marks, JsonArray blocks)
        {
            var flow = new Flow();
            EmitChildren(children, depth, marks, blocks, false, flow);
            FlushFlow(flow, blocks);
            return blocks.Count > 0;
        }

        private void EmitParagraph(DomElement element, int depth, List<Mark> marks, JsonArray blocks)
        {
            var node = NewNode("paragraph");
            var flow = new Flow();
            ProcessInlineNodes(element.Children, marks, flow);
            flow.PendingSpace = false;
            FlushText(flow);
            if (flow.Items.Count > 0)
            {
                node["content"] = new JsonArray([.. flow.Items]);
            }
            blocks.Add((JsonNode)node);
        }

        private void EmitHeading(DomElement element, int depth, List<Mark> marks, JsonArray blocks, int level)
        {
            if ((allow?.AllowsNode("heading") ?? true) && depth <= MaxDepth - 1)
            {
                var node = NewNode("heading");
                var attrs = new JsonObject { ["level"] = level };
                if (element.Attr("id") is { Length: > 0 } id)
                {
                    attrs["id"] = id;
                }
                node["attrs"] = attrs;
                var flow = new Flow();
                ProcessInlineNodes(element.Children, marks, flow);
                flow.PendingSpace = false;
                FlushText(flow);
                if (flow.Items.Count > 0)
                {
                    node["content"] = new JsonArray([.. flow.Items]);
                }
                blocks.Add((JsonNode)node);
            }
            else
            {
                if (!(allow?.AllowsNode("heading") ?? true))
                {
                    Report("disallowed", "heading", element.Line, element.Column);
                }
                else
                {
                    Report("nesting", element.Tag, element.Line, element.Column);
                }
                EmitParagraph(element, depth, marks, blocks);
            }
        }

        private void EmitCodeBlock(DomElement element, int depth, List<Mark> marks, JsonArray blocks)
        {
            var language = LanguageOf(element);
            var text = PreText(element, report: true);
            if (text.StartsWith('\n'))
            {
                text = text[1..];
            }
            if ((allow?.AllowsNode("codeBlock") ?? true) && depth <= MaxDepth - 1)
            {
                var node = NewNode("codeBlock");
                if (language is { Length: > 0 })
                {
                    node["attrs"] = new JsonObject { ["language"] = language };
                }
                if (text.Length > 0)
                {
                    node["content"] = new JsonArray((JsonNode)TextNode(text, []));
                }
                blocks.Add((JsonNode)node);
            }
            else
            {
                if (!(allow?.AllowsNode("codeBlock") ?? true))
                {
                    Report("disallowed", "codeBlock", element.Line, element.Column);
                }
                else
                {
                    Report("nesting", element.Tag, element.Line, element.Column);
                }
                var flow = new Flow();
                var lines = text.Split('\n');
                for (var i = 0; i < lines.Length; i++)
                {
                    if (i > 0)
                    {
                        if (allow?.AllowsNode("hardBreak") ?? true)
                        {
                            Count(1);
                            Spend(16);
                            FlushText(flow);
                            flow.PendingSpace = false;
                            flow.Items.Add(new JsonObject { ["type"] = "hardBreak" });
                            flow.HasContent = true;
                        }
                        else if (flow.HasContent && !flow.PendingSpace)
                        {
                            flow.PendingSpace = true;
                            flow.PendingMarks = marks;
                        }
                    }
                    AppendInlineText(flow, lines[i], marks);
                }
                var paragraph = NewNode("paragraph");
                flow.PendingSpace = false;
                FlushText(flow);
                if (flow.Items.Count > 0)
                {
                    paragraph["content"] = new JsonArray([.. flow.Items]);
                }
                blocks.Add((JsonNode)paragraph);
            }
        }

        private static string? LanguageOf(DomElement pre)
        {
            DomElement? candidate = null;
            foreach (var child in pre.Children)
            {
                if (child is DomElement el)
                {
                    if (el.Tag == "code")
                    {
                        candidate = el;
                    }
                    break;
                }
            }
            candidate ??= pre;
            var cls = candidate.Attr("class");
            if (string.IsNullOrEmpty(cls))
            {
                return null;
            }
            var i = 0;
            while (i < cls.Length)
            {
                while (i < cls.Length && IsSpace(cls[i]))
                {
                    i++;
                }
                var start = i;
                while (i < cls.Length && !IsSpace(cls[i]))
                {
                    i++;
                }
                var token = cls[start..i];
                if (token.StartsWith("language-", StringComparison.Ordinal) && token.Length > "language-".Length)
                {
                    return token["language-".Length..];
                }
            }
            return null;
        }

        private string PreText(DomElement element, bool report)
        {
            var sb = new StringBuilder();
            var codeWrapper = element.Children.OfType<DomElement>().FirstOrDefault(e => e.Tag == "code");
            foreach (var child in element.Children)
            {
                CollectPreText(child, sb, child == codeWrapper, report);
            }
            return sb.ToString();
        }

        private void CollectPreText(DomNode node, StringBuilder sb, bool wrapper, bool report)
        {
            switch (node)
            {
                case DomText text:
                    sb.Append(text.Text);
                    break;
                case DomOpaque opaque:
                    if (report)
                    {
                        Report(opaque.Kind, opaque.Name, opaque.Line, opaque.Column);
                    }
                    break;
                case DomElement element:
                    if (element.Tag == "br")
                    {
                        sb.Append('\n');
                        return;
                    }
                    if (!wrapper && report)
                    {
                        Report("element", element.Tag, element.Line, element.Column);
                    }
                    foreach (var child in element.Children)
                    {
                        CollectPreText(child, sb, false, report);
                    }
                    break;
            }
        }

        private void EmitList(DomElement element, int depth, List<Mark> marks, JsonArray blocks, bool bullet)
        {
            var type = bullet ? "bulletList" : "orderedList";
            if ((allow?.AllowsNode(type) ?? true) && depth <= MaxDepth - 3)
            {
                var node = NewNode(type);
                if (!bullet && element.Attr("start") is { } startText && WholeNumber(startText, 0, int.MaxValue) is { } start && start != 1)
                {
                    node["attrs"] = new JsonObject { ["start"] = start };
                }
                var items = new JsonArray();
                foreach (var child in element.Children)
                {
                    if (child is DomElement li && li.Tag == "li")
                    {
                        var item = ListItem(li, depth + 2, marks);
                        items.Add((JsonNode)item);
                    }
                    else if (child is DomText txt && txt.Text.All(IsSpace))
                    {
                        // Whitespace between items.
                    }
                    else
                    {
                        var synthetic = new JsonArray();
                        var flow = new Flow();
                        if (child is DomElement el)
                        {
                            if (BlockTags.Contains(el.Tag))
                            {
                                EmitBlock(el, depth + 2, marks, synthetic);
                            }
                            else
                            {
                                ProcessInlineElement(el, marks, flow);
                            }
                        }
                        else if (child is DomText textNode)
                        {
                            AppendInlineText(flow, textNode.Text, marks);
                        }
                        else if (child is DomOpaque opaque)
                        {
                            Report(opaque.Kind, opaque.Name, opaque.Line, opaque.Column);
                        }
                        FlushFlow(flow, synthetic);
                        foreach (var block in synthetic)
                        {
                            if (block is JsonNode b)
                            {
                                items.Add((JsonNode)WrapListItem(b));
                            }
                        }
                    }
                }
                if (items.Count == 0)
                {
                    Report("element", element.Tag, element.Line, element.Column);
                    return;
                }
                node["content"] = items;
                blocks.Add((JsonNode)node);
            }
            else
            {
                if (!(allow?.AllowsNode(type) ?? true))
                {
                    Report("disallowed", type, element.Line, element.Column);
                }
                else
                {
                    Report("nesting", element.Tag, element.Line, element.Column);
                }
                foreach (var child in element.Children)
                {
                    if (child is DomElement li && li.Tag == "li")
                    {
                        EmitFlow(li.Children, depth, marks, blocks);
                    }
                    else
                    {
                        EmitFlow([child], depth, marks, blocks);
                    }
                }
            }
        }

        private JsonObject ListItem(DomElement li, int depth, List<Mark> marks)
        {
            var item = NewNode("listItem");
            var content = new JsonArray();
            if (!ConvertContainer(li.Children, depth, marks, content))
            {
                content.Add((JsonNode)NewNode("paragraph"));
            }
            item["content"] = content;
            return item;
        }

        private JsonObject WrapListItem(JsonNode block)
        {
            var item = NewNode("listItem");
            item["content"] = new JsonArray(block);
            return item;
        }

        private IEnumerable<DomElement> TableRows(DomElement element)
        {
            foreach (var child in element.Children)
            {
                if (child is not DomElement row)
                {
                    continue;
                }
                if (row.Tag == "tr")
                {
                    yield return row;
                }
                else if (row.Tag is "thead" or "tbody" or "tfoot")
                {
                    foreach (var inner in row.Children)
                    {
                        if (inner is DomElement tr && tr.Tag == "tr")
                        {
                            yield return tr;
                        }
                        else if (inner is DomElement other)
                        {
                            Report("element", other.Tag, other.Line, other.Column);
                        }
                    }
                }
                else if (row.Tag is not ("caption" or "colgroup"))
                {
                    Report("element", row.Tag, row.Line, row.Column);
                }
                else
                {
                    Report("element", row.Tag, row.Line, row.Column);
                }
            }
        }

        private void EmitTable(DomElement element, int depth, List<Mark> marks, JsonArray blocks)
        {
            if ((allow?.AllowsNode("table") ?? true) && depth <= MaxDepth - 4)
            {
                var rows = new JsonArray();
                foreach (var row in TableRows(element))
                {
                    JsonArray? cells = null;
                    foreach (var child in row.Children)
                    {
                        if (child is DomElement cell && cell.Tag is "th" or "td")
                        {
                            cells ??= new JsonArray();
                            var node = NewNode(cell.Tag == "th" ? "tableHeader" : "tableCell");
                            var attrs = new JsonObject();
                            if (cell.Attr("colspan") is { } colspanText && WholeNumber(colspanText, 1, 1000) is { } colspan && colspan != 1)
                            {
                                attrs["colspan"] = colspan;
                            }
                            if (cell.Attr("rowspan") is { } rowspanText && WholeNumber(rowspanText, 1, 1000) is { } rowspan && rowspan != 1)
                            {
                                attrs["rowspan"] = rowspan;
                            }
                            if (attrs.Count > 0)
                            {
                                node["attrs"] = attrs;
                            }
                            var content = new JsonArray();
                            if (!ConvertContainer(cell.Children, depth + 3, marks, content))
                            {
                                content.Add((JsonNode)NewNode("paragraph"));
                            }
                            node["content"] = content;
                            cells!.Add((JsonNode)node);
                        }
                        else if (child is DomText txt && txt.Text.All(IsSpace))
                        {
                            // Whitespace between cells.
                        }
                        else if (child is DomElement el)
                        {
                            Report("element", el.Tag, el.Line, el.Column);
                        }
                    }
                    if (cells is { Count: > 0 })
                    {
                        var tableRow = NewNode("tableRow");
                        tableRow["content"] = cells;
                        rows.Add((JsonNode)tableRow);
                    }
                }
                if (rows.Count == 0)
                {
                    Report("element", element.Tag, element.Line, element.Column);
                    return;
                }
                var table = NewNode("table");
                table["content"] = rows;
                blocks.Add((JsonNode)table);
            }
            else
            {
                if (!(allow?.AllowsNode("table") ?? true))
                {
                    Report("disallowed", "table", element.Line, element.Column);
                }
                else
                {
                    Report("nesting", element.Tag, element.Line, element.Column);
                }
                foreach (var row in TableRowsUnchecked(element))
                {
                    foreach (var child in row.Children)
                    {
                        if (child is DomElement cell && cell.Tag is "th" or "td")
                        {
                            EmitFlow(cell.Children, depth, marks, blocks);
                        }
                    }
                }
            }
        }

        private static IEnumerable<DomElement> TableRowsUnchecked(DomElement element)
        {
            foreach (var child in element.Children)
            {
                if (child is not DomElement row)
                {
                    continue;
                }
                if (row.Tag == "tr")
                {
                    yield return row;
                }
                else if (row.Tag is "thead" or "tbody" or "tfoot")
                {
                    foreach (var inner in row.Children)
                    {
                        if (inner is DomElement tr && tr.Tag == "tr")
                        {
                            yield return tr;
                        }
                    }
                }
            }
        }

        private static int? WholeNumber(string text, int min, int max)
        {
            var trimmed = text.Trim();
            if (trimmed.Length == 0 || trimmed.Length > 10)
            {
                return null;
            }
            foreach (var ch in trimmed)
            {
                if (!char.IsAsciiDigit(ch))
                {
                    return null;
                }
            }
            if (!int.TryParse(trimmed, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var value))
            {
                return null;
            }
            return value >= min && value <= max ? value : null;
        }
    }
}
