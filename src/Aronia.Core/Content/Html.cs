using System.Net;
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
    /// <summary>Each unsupported construct with its place in the source (at most <see cref="Html.MaxIssues"/>, the most severe first, then in source order).</summary>
    public IReadOnlyList<HtmlIssue> Issues { get; init; } = [];

    /// <summary>How many further issues were left out of <see cref="Issues"/>.</summary>
    public int OmittedIssues { get; init; }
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
/// HTML into the rich-text AST (docs/spec/07-frontend.md#rich-text, ADR 0007): the subset that maps onto the schema, so
/// <c>{ "$html": "…" }</c> input (06, 08) gives a document. Paragraphs, headings, lists, block quotes, preformatted text,
/// tables, rules, breaks, bold, italic, underline, strike, code, sub- and superscript and links (always external; a safe
/// scheme or relative path, never <c>newTab</c>); script, style, template, title, comments, svg and math give no text,
/// images are skipped, unsupported elements and marks are unwrapped or dropped, and what the field doesn't allow is
/// unwrapped the way pasted HTML in the admin is. Everything dropped or unwrapped is reported.
/// tests/fixtures/richtext/html-input holds the cases.
/// </summary>
/// <remarks>
/// Input can't drive the time or the size: the tokenizer reads its input once, the DOM is bounded in depth (64) and in size
/// by the input, conversion walks it without getting past the validator's depth (<c>MaxDepth</c>, 20), and the document may
/// not grow past its node limit (<see cref="DefaultMaxNodes"/> unless the caller passes the host's) or <see cref="MaxOutput"/>
/// (<see cref="HtmlTooLargeException"/>, as soon as either is passed). There are no regexes over the input, and whitespace is
/// one explicit class (<see cref="IsSpace"/>).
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

    /// <summary>The validator's depth limit (<c>RichTextValidator.MaxDepth</c>); conversion keeps documents within it.</summary>
    private const int MaxDepth = 20;

    /// <summary>The longest element, mark or attribute name an issue keeps.</summary>
    private const int MaxName = 64;

    /// <summary>HTML's whitespace: space, tab, line feed, form feed, carriage return.</summary>
    private static bool IsSpace(char ch) => ch is ' ' or '\t' or '\n' or '\r' or '\f';

    private static readonly HashSet<string> VoidTags = new(StringComparer.Ordinal)
    {
        "area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "param", "source", "track", "wbr",
    };

    /// <summary>Elements whose content gives no text, as the spec says (script, style, template, title, svg, math); a self-closed one ends there.</summary>
    private static readonly HashSet<string> ExcludedTags = new(StringComparer.Ordinal)
    {
        "script", "style", "title", "template", "svg", "math",
    };

    private static readonly HashSet<string> FormattingTags = new(StringComparer.Ordinal)
    {
        "a", "b", "big", "code", "em", "font", "i", "nobr", "s", "small", "strike", "strong", "tt", "u", "del",
    };

    private static readonly HashSet<string> LegacyNoSemicolon = new(StringComparer.Ordinal)
    {
        "nbsp", "amp", "lt", "gt", "quot", "copy", "reg",
    };

    private static readonly HashSet<string> BlockTags = new(StringComparer.Ordinal)
    {
        "p", "h1", "h2", "h3", "h4", "h5", "h6", "ul", "ol", "li", "blockquote", "pre", "hr", "table", "thead", "tbody",
        "tfoot", "tr", "td", "th", "caption", "colgroup", "div", "section", "article", "main", "header", "footer", "nav",
        "aside", "figure", "figcaption", "address", "details", "summary", "dialog", "center", "dir", "menu", "dl", "dt",
        "dd", "form", "fieldset", "legend", "hgroup", "html", "body", "col",
        "noscript", "textarea", "select", "optgroup", "option", "object", "video", "audio", "canvas", "iframe",
        "noembed", "noframes", "xmp", "datalist",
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

    private static string Shorten(string name) =>
        name.Length <= MaxName ? name : name[..(MaxName - 1)] + "…";

    private static int IssuePriority(string kind, string name) => kind switch
    {
        "image" or "script" or "style" or "comment" => 0,
        "element" when name is "svg" or "math" or "title" or "template" => 0,
        "unsafeLink" or "disallowed" => 1,
        "element" or "nesting" => 2,
        "newTab" or "attribute" => 3,
        _ => 2,
    };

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
        return new HtmlResult(document, [.. parser.Unsupported]) { Issues = parser.OrderedIssues, OmittedIssues = parser.OmittedIssues };
    }

    private static bool RelevantAttribute(string name) =>
        name is "href" or "title" or "name" or "id" or "style" or "class" or "start" or "colspan" or "rowspan" or "target"
        || (name.Length > 2 && name.StartsWith("on", StringComparison.Ordinal));

    private static bool TryDecodeEntity(string text, int at, out string decoded, out int consumed, bool attributes = false)
    {
        decoded = "";
        consumed = 0;
        if (at + 1 >= text.Length)
        {
            return false;
        }
        if (text[at + 1] == '#')
        {
            var i = at + 2;
            var hex = false;
            if (i < text.Length && text[i] is 'x' or 'X')
            {
                hex = true;
                i++;
            }
            var digits = 0;
            while (i < text.Length && digits < 8)
            {
                var ch = text[i];
                var d = hex ? (ch is >= '0' and <= '9' ? ch - '0' : ch is >= 'a' and <= 'f' ? ch - 'a' + 10 : ch is >= 'A' and <= 'F' ? ch - 'A' + 10 : -1)
                    : (ch is >= '0' and <= '9' ? ch - '0' : -1);
                if (d < 0)
                {
                    break;
                }
                i++;
                digits++;
            }
            if (digits == 0)
            {
                return false;
            }
            var semi = i < text.Length && text[i] == ';';
            var end = semi ? i + 1 : i;
            var token = text[at..end];
            var value = WebUtility.HtmlDecode(semi ? token : token + ";");
            if (value == token || value == token + ";")
            {
                return false;
            }
            decoded = value.Replace('\0', '\uFFFD');
            consumed = end - at;
            return true;
        }
        var start = at + 1;
        var j = start;
        while (j < text.Length && char.IsAsciiLetterOrDigit(text[j]) && j - start < 32)
        {
            j++;
        }
        if (j == start)
        {
            return false;
        }
        if (j < text.Length && text[j] == ';')
        {
            var token = text[at..(j + 1)];
            var value = attributes
                ? token switch
                {
                    "&colon;" => ":",
                    "&Tab;" => "\t",
                    "&NewLine;" => "\n",
                    _ => WebUtility.HtmlDecode(token),
                }
                : WebUtility.HtmlDecode(token);
            if (value == token)
            {
                return false;
            }
            decoded = value.Replace('\0', '\uFFFD');
            consumed = token.Length;
            return true;
        }
        var run = text[start..j];
        if (!LegacyNoSemicolon.Contains(run) || (j < text.Length && text[j] == '='))
        {
            return false;
        }
        var legacyToken = "&" + run + ";";
        var legacy = WebUtility.HtmlDecode(legacyToken);
        if (legacy == legacyToken)
        {
            return false;
        }
        decoded = legacy.Replace('\0', '\uFFFD');
        consumed = run.Length + 1;
        return true;
    }

    private static string DecodeEntities(string raw, bool attributes = false)
    {
        if (raw.IndexOf('&') < 0)
        {
            return raw.Replace('\0', '\uFFFD');
        }
        var sb = new StringBuilder(raw.Length);
        for (var i = 0; i < raw.Length;)
        {
            if (raw[i] == '&' && TryDecodeEntity(raw, i, out var decoded, out var consumed, attributes))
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

    private sealed record Mark(string Type, string? Href = null, string? Title = null);

    private sealed class Parser(int maxNodes, HtmlAllow? allow)
    {
        public SortedSet<string> Unsupported { get; } = new(StringComparer.Ordinal);
        private readonly List<(HtmlIssue Issue, int Priority, long Seq, (string Kind, string Name) Key)> _issues = [];
        private readonly Dictionary<(string Kind, string Name), int> _issueKeyCounts = [];
        private long _issueSeq;
        private int _issueTotal;
        private long _spent;
        private long _nodes = 1; // the document itself
        private int _topBlock;

        public IReadOnlyList<HtmlIssue> OrderedIssues => [.. _issues.OrderBy(i => i.Seq).Select(i => i.Issue)];
        public int OmittedIssues => _issueTotal - _issues.Count;

        public void Report(string kind, string name, int line, int column)
        {
            Unsupported.Add(kind);
            _issueTotal++;
            var seq = ++_issueSeq;
            var priority = IssuePriority(kind, name ?? "");
            var issue = new HtmlIssue(kind, Shorten(name ?? ""), line, column, _topBlock);
            var key = (kind, name ?? "");
            if (_issues.Count < MaxIssues)
            {
                _issues.Add((issue, priority, seq, key));
                _issueKeyCounts[key] = _issueKeyCounts.GetValueOrDefault(key) + 1;
                return;
            }
            var worst = -1;
            var worstPriority = -1;
            var worstDuplicate = -1;
            var worstSeq = -1L;
            for (var i = 0; i < _issues.Count; i++)
            {
                var (_, p, s, oldKey) = _issues[i];
                if (p <= priority)
                {
                    continue;
                }
                var duplicate = _issueKeyCounts[oldKey] > 1 ? 1 : 0;
                if (p > worstPriority || (p == worstPriority && (duplicate > worstDuplicate || (duplicate == worstDuplicate && s > worstSeq))))
                {
                    worst = i;
                    worstPriority = p;
                    worstDuplicate = duplicate;
                    worstSeq = s;
                }
            }
            if (worst >= 0)
            {
                Replace(worst, issue, priority, seq, key);
                return;
            }
            if (_issueKeyCounts.ContainsKey(key))
            {
                return;
            }
            // Every kind and name gets one slot before a duplicate of another kind and name uses one, when the
            // duplicate is no more severe than the new issue.
            var duplicateIndex = -1;
            var duplicatePriority = -1;
            var duplicateSeq = -1L;
            for (var i = 0; i < _issues.Count; i++)
            {
                var (_, p, s, oldKey) = _issues[i];
                if (_issueKeyCounts[oldKey] <= 1 || p < priority)
                {
                    continue;
                }
                if (p > duplicatePriority || (p == duplicatePriority && s > duplicateSeq))
                {
                    duplicateIndex = i;
                    duplicatePriority = p;
                    duplicateSeq = s;
                }
            }
            if (duplicateIndex >= 0)
            {
                Replace(duplicateIndex, issue, priority, seq, key);
            }
        }

        private void Replace(int index, HtmlIssue issue, int priority, long seq, (string Kind, string Name) key)
        {
            var oldKey = _issues[index].Key;
            var remaining = _issueKeyCounts[oldKey] - 1;
            if (remaining == 0)
            {
                _issueKeyCounts.Remove(oldKey);
            }
            else
            {
                _issueKeyCounts[oldKey] = remaining;
            }
            _issues[index] = (issue, priority, seq, key);
            _issueKeyCounts[key] = _issueKeyCounts.GetValueOrDefault(key) + 1;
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
            var inHead = false;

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

            void AddSourceText(string text, int textLine, int textColumn)
            {
                if (text.Length == 0)
                {
                    return;
                }
                if (stack[^1].Tag == "colgroup" && !text.All(IsSpace))
                {
                    stack.RemoveAt(stack.Count - 1);
                }
                Current().Children.Add(new DomText(text, textLine, textColumn));
            }

            static bool IsTagNameStart(char ch) => char.IsAsciiLetter(ch);
            static bool IsTagNameChar(char ch) => char.IsAsciiLetterOrDigit(ch) || ch is '-' or ':' or '_';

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

                if (tag == "a")
                {
                    // A new link closes an open one, unless a paragraph, list, table or other element opened inside that one:
                    // closing it would tear them apart, so the inner link wins for its own text instead.
                    var top = stack.Count - 1;
                    while (top >= 1 && stack[top].Tag != "a" && FormattingTags.Contains(stack[top].Tag))
                    {
                        top--;
                    }
                    if (top >= 1 && stack[top].Tag == "a")
                    {
                        CloseTag("a");
                    }
                }
                if (tag is "tr" or "thead" or "tbody" or "tfoot" or "colgroup")
                {
                    CloseNearest(["caption"], ["table"]);
                }
                if (tag is not ("col" or "template") && stack[^1].Tag == "colgroup")
                {
                    stack.RemoveAt(stack.Count - 1);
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
                    if (stack[i].Tag != tag)
                    {
                        continue;
                    }
                    var reopen = new List<DomElement>();
                    if (FormattingTags.Contains(tag))
                    {
                        for (var j = i + 1; j < stack.Count; j++)
                        {
                            if (FormattingTags.Contains(stack[j].Tag))
                            {
                                reopen.Add(stack[j]);
                            }
                        }
                    }
                    stack.RemoveRange(i, stack.Count - i);
                    foreach (var old in reopen)
                    {
                        var copy = new DomElement(old.Tag, [.. old.Attrs], old.Line, old.Column);
                        Current().Children.Add(copy);
                        if (stack.Count - 1 < MaxDomDepth)
                        {
                            stack.Add(copy);
                        }
                    }
                    return;
                }
            }

            while (pos < length)
            {
                if (inHead)
                {
                    if (input[pos] != '<')
                    {
                        var lt = input.IndexOf('<', pos);
                        var stop = lt < 0 ? length : lt;
                        var text = DecodeEntities(input[pos..stop]);
                        if (text.All(IsSpace))
                        {
                            AdvanceTo(stop);
                            continue;
                        }
                        inHead = false;
                    }
                    else if (pos + 1 < length && input[pos + 1] == '/')
                    {
                        var p = pos + 2;
                        while (p < length && IsSpace(input[p]))
                        {
                            p++;
                        }
                        var ns = p;
                        while (p < length && IsTagNameChar(input[p]))
                        {
                            p++;
                        }
                        var name = input[ns..p].ToLowerInvariant();
                        var gt = input.IndexOf('>', p);
                        AdvanceTo(gt < 0 ? length : gt + 1);
                        if (name == "head")
                        {
                            inHead = false;
                        }
                        continue;
                    }
                    else if (pos + 1 < length && IsTagNameStart(input[pos + 1]))
                    {
                        var p = pos + 1;
                        while (p < length && IsTagNameChar(input[p]))
                        {
                            p++;
                        }
                        var name = input[(pos + 1)..p].ToLowerInvariant();
                        if (name is not ("head" or "base" or "basefont" or "bgsound" or "link" or "meta" or "title" or "style" or "script" or "template"))
                        {
                            inHead = false;
                        }
                        // The normal open-tag path reads these tags' attributes and skips their content too.
                    }
                    else if ((pos + 4 <= length && string.CompareOrdinal(input, pos, "<!--", 0, 4) == 0) || (pos + 1 < length && input[pos + 1] is '!' or '?'))
                    {
                        // A comment or declaration stays in head; the normal path handles it.
                    }
                    else
                    {
                        inHead = false;
                    }
                }

                var ltPos = input.IndexOf('<', pos);
                if (ltPos < 0)
                {
                    AddSourceText(DecodeEntities(input[pos..]), line, column);
                    AdvanceTo(length);
                    break;
                }
                if (ltPos > pos)
                {
                    AddSourceText(DecodeEntities(input[pos..ltPos]), line, column);
                    AdvanceTo(ltPos);
                }

                var startLine2 = line;
                var startColumn2 = column;
                var startPos = pos;
                if (pos + 1 >= length)
                {
                    AddSourceText("<", startLine2, startColumn2);
                    AdvanceTo(pos + 1);
                    break;
                }
                var next = input[pos + 1];
                if (next == '!')
                {
                    if (pos + 4 <= length && string.CompareOrdinal(input, pos, "<!--", 0, 4) == 0)
                    {
                        var end = input.IndexOf("-->", pos + 4, StringComparison.Ordinal);
                        var stop = end < 0 ? length : end + 3;
                        AddText(new DomOpaque("comment", "", startLine2, startColumn2));
                        AdvanceTo(stop);
                        continue;
                    }
                    if (pos + 9 <= length && string.CompareOrdinal(input, pos, "<![CDATA[", 0, 9) == 0)
                    {
                        var contentStart = pos + 9;
                        var end = input.IndexOf("]]>", contentStart, StringComparison.Ordinal);
                        var contentEnd = end < 0 ? length : end;
                        AddText(new DomText(input[contentStart..contentEnd].Replace('\0', '\uFFFD'), startLine2, startColumn2));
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
                    AddSourceText("<", startLine2, startColumn2);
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
                var seen = new HashSet<string>(StringComparer.Ordinal);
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
                    var relevant = RelevantAttribute(attrName);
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
                            if (relevant)
                            {
                                attrValue = DecodeEntities(input[valueFrom..pos], attributes: true);
                            }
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
                            if (relevant)
                            {
                                attrValue = DecodeEntities(input[valueFrom..pos], attributes: true);
                            }
                        }
                    }
                    if (relevant && seen.Add(attrName))
                    {
                        attrs.Add((attrName, attrValue));
                    }
                }
                if (!closed)
                {
                    AddText(new DomText(DecodeEntities(input[startPos..]), startLine2, startColumn2));
                    AdvanceTo(length);
                    break;
                }

                if (inHead && tagName is "base" or "basefont" or "bgsound" or "link" or "meta")
                {
                    continue;
                }
                // Only svg and math end with />; other start tags ignore the slash and open or consume their content.
                var selfClosed = selfClosing && tagName is "svg" or "math";
                if (tagName == "head")
                {
                    if (!selfClosed)
                    {
                        inHead = true;
                    }
                    continue;
                }
                if (tagName == "plaintext")
                {
                    AddText(new DomOpaque("element", tagName, startLine2, startColumn2));
                    AddText(new DomText(input[pos..].Replace('\0', '\uFFFD'), line, column));
                    AdvanceTo(length);
                    break;
                }
                if (tagName == "textarea" && !selfClosed)
                {
                    var close = FindRawClose(input, pos, tagName);
                    var contentEnd = close < 0 ? length : close;
                    var element = new DomElement(tagName, attrs, startLine2, startColumn2);
                    element.Children.Add(new DomText(DecodeEntities(input[pos..contentEnd]), startLine2, startColumn2));
                    Current().Children.Add(element);
                    if (close < 0)
                    {
                        AdvanceTo(length);
                    }
                    else
                    {
                        var gt = input.IndexOf('>', close);
                        AdvanceTo(gt < 0 ? length : gt + 1);
                    }
                    continue;
                }
                if (ExcludedTags.Contains(tagName))
                {
                    var kind = tagName is "script" or "style" ? tagName : "element";
                    if (!selfClosed)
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
                    }
                    AddText(new DomOpaque(kind, tagName, startLine2, startColumn2));
                    continue;
                }

                CloseForOpen(tagName);
                if (!VoidTags.Contains(tagName) && stack.Count - 1 >= MaxDomDepth)
                {
                    AddText(new DomOpaque("nesting", tagName, startLine2, startColumn2));
                    continue;
                }
                var elementNode = new DomElement(tagName, attrs, startLine2, startColumn2);
                Current().Children.Add(elementNode);
                if (!VoidTags.Contains(tagName))
                {
                    stack.Add(elementNode);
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
        // Conversion to rich text: marks, blocks, node budget and issues.
        // -------------------------------------------------------------------------------------------------------

        private sealed class Flow
        {
            public List<JsonNode> Items { get; } = [];
            public StringBuilder? Text { get; set; }
            public List<Mark> Marks { get; set; } = [];
            public bool HasText { get; set; }
            public bool PendingSpace { get; set; }
            public bool PendingBlockSeparator { get; set; }
            public List<Mark> PendingMarks { get; set; } = [];
            public bool HasContent { get; set; }
        }

        private static bool HasFlowContent(Flow flow) => flow.Items.Count > 0 || flow.HasText;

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

        private void EmitFlow(List<DomNode> children, int depth, List<Mark> marks, JsonArray blocks, bool top)
        {
            var flow = new Flow();
            EmitChildren(children, depth, marks, blocks, top, flow);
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
                            if (top)
                            {
                                _topBlock = blocks.Count;
                            }
                            EmitBlock(element, depth, marks, blocks, top);
                        }
                        else
                        {
                            EmitContainerElement(element, depth, marks, blocks, top, flow);
                        }
                        break;
                }
            }
        }

        private void EmitInlineNodes(List<DomNode> nodes, List<Mark> marks, Flow flow)
        {
            foreach (var node in nodes)
            {
                switch (node)
                {
                    case DomText text:
                        if (flow.PendingBlockSeparator)
                        {
                            if (HasFlowContent(flow))
                            {
                                AddInlineSeparator(flow, marks);
                            }
                            flow.PendingBlockSeparator = false;
                        }
                        AppendInlineText(flow, text.Text, marks);
                        break;
                    case DomOpaque opaque:
                        Report(opaque.Kind, opaque.Name, opaque.Line, opaque.Column);
                        break;
                    case DomElement element:
                        if (BlockTags.Contains(element.Tag))
                        {
                            if (HasFlowContent(flow))
                            {
                                AddInlineSeparator(flow, marks);
                            }
                            flow.PendingBlockSeparator = false;
                            Report("element", element.Tag, element.Line, element.Column);
                            EmitInlineNodes(element.Children, marks, flow);
                            flow.PendingBlockSeparator = true;
                        }
                        else
                        {
                            if (flow.PendingBlockSeparator)
                            {
                                if (HasFlowContent(flow))
                                {
                                    AddInlineSeparator(flow, marks);
                                }
                                flow.PendingBlockSeparator = false;
                            }
                            EmitInlineElement(element, marks, flow);
                        }
                        break;
                }
            }
        }

        private void AddInlineSeparator(Flow flow, List<Mark> marks)
        {
            if (allow?.AllowsNode("hardBreak") ?? true)
            {
                FlushText(flow);
                flow.PendingSpace = false;
                flow.PendingMarks = [];
                Count(1);
                Spend(16);
                flow.Items.Add(new JsonObject { ["type"] = "hardBreak" });
                flow.HasContent = false;
            }
            else if (flow.HasContent && !flow.PendingSpace)
            {
                flow.PendingSpace = true;
                flow.PendingMarks = marks;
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

        private static bool BoldDisabled(DomElement element)
        {
            if (element.Tag is not ("b" or "strong") || element.Attr("style") is not { } style)
            {
                return false;
            }
            foreach (var part in style.Split(';'))
            {
                var colon = part.IndexOf(':');
                if (colon < 0)
                {
                    continue;
                }
                var name = part[..colon].Trim().ToLowerInvariant();
                if (name != "font-weight")
                {
                    continue;
                }
                var value = part[(colon + 1)..].Trim().ToLowerInvariant();
                var bang = value.IndexOf('!');
                if (bang >= 0)
                {
                    value = value[..bang].Trim();
                }
                if (value is "normal" or "400" or "lighter")
                {
                    return true;
                }
            }
            return false;
        }

        private List<Mark> WithMark(List<Mark> marks, string type)
        {
            if (marks.Any(m => m.Type == type))
            {
                return marks;
            }
            var next = new List<Mark>(marks) { new(type) };
            next.Sort((a, b) => MarkIndex(a.Type).CompareTo(MarkIndex(b.Type)));
            return next;
        }

        private void EmitContainerElement(DomElement element, int depth, List<Mark> marks, JsonArray blocks, bool top, Flow flow)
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
                    EnterMarkContainer(element, depth, marks, "bold", blocks, top, flow, BoldDisabled(element));
                    return;
                case "i":
                case "em":
                    EnterMarkContainer(element, depth, marks, "italic", blocks, top, flow);
                    return;
                case "u":
                    EnterMarkContainer(element, depth, marks, "underline", blocks, top, flow);
                    return;
                case "s":
                case "strike":
                case "del":
                    EnterMarkContainer(element, depth, marks, "strike", blocks, top, flow);
                    return;
                case "sub":
                    EnterMarkContainer(element, depth, marks, "subscript", blocks, top, flow);
                    return;
                case "sup":
                    EnterMarkContainer(element, depth, marks, "superscript", blocks, top, flow);
                    return;
                case "code":
                case "kbd":
                case "samp":
                    EnterMarkContainer(element, depth, marks, "code", blocks, top, flow);
                    return;
                case "a":
                    EnterLinkContainer(element, depth, marks, blocks, top, flow);
                    return;
                default:
                    Report("element", element.Tag, element.Line, element.Column);
                    EmitChildren(element.Children, depth, marks, blocks, top, flow);
                    return;
            }
        }

        private void EnterMarkContainer(DomElement element, int depth, List<Mark> marks, string type, JsonArray blocks, bool top, Flow flow, bool disabled = false)
        {
            if (disabled)
            {
                EmitChildren(element.Children, depth, marks, blocks, top, flow);
                return;
            }
            if (allow is not null && !allow.AllowsMark(type))
            {
                Report("disallowed", type, element.Line, element.Column);
                EmitChildren(element.Children, depth, marks, blocks, top, flow);
                return;
            }
            EmitChildren(element.Children, depth, WithMark(marks, type), blocks, top, flow);
        }

        private void EnterLinkContainer(DomElement element, int depth, List<Mark> marks, JsonArray blocks, bool top, Flow flow)
        {
            var raw = element.Attr("href");
            if (raw is null)
            {
                EmitChildren(element.Children, depth, marks, blocks, top, flow);
                return;
            }
            if (allow is not null && !allow.AllowsMark("link"))
            {
                Report("disallowed", "link", element.Line, element.Column);
                EmitChildren(element.Children, depth, marks, blocks, top, flow);
                return;
            }
            var href = raw.Trim();
            if (href.Length == 0 || !Markdown.IsSafeHref(href))
            {
                Report("unsafeLink", "a", element.Line, element.Column);
                EmitChildren(element.Children, depth, marks, blocks, top, flow);
                return;
            }
            var title = element.Attr("title");
            if (title is { Length: 0 })
            {
                title = null;
            }
            var next = new List<Mark>(marks.Where(m => m.Type != "link")) { new("link", href, title) };
            next.Sort((a, b) => MarkIndex(a.Type).CompareTo(MarkIndex(b.Type)));
            EmitChildren(element.Children, depth, next, blocks, top, flow);
        }

        private void EmitInlineElement(DomElement element, List<Mark> marks, Flow flow)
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
                    EnterMarkInline(element, marks, "bold", flow, BoldDisabled(element));
                    return;
                case "i":
                case "em":
                    EnterMarkInline(element, marks, "italic", flow);
                    return;
                case "u":
                    EnterMarkInline(element, marks, "underline", flow);
                    return;
                case "s":
                case "strike":
                case "del":
                    EnterMarkInline(element, marks, "strike", flow);
                    return;
                case "sub":
                    EnterMarkInline(element, marks, "subscript", flow);
                    return;
                case "sup":
                    EnterMarkInline(element, marks, "superscript", flow);
                    return;
                case "code":
                case "kbd":
                case "samp":
                    EnterMarkInline(element, marks, "code", flow);
                    return;
                case "a":
                    EnterLinkInline(element, marks, flow);
                    return;
                default:
                    Report("element", element.Tag, element.Line, element.Column);
                    EmitInlineNodes(element.Children, marks, flow);
                    return;
            }
        }

        private void EnterMarkInline(DomElement element, List<Mark> marks, string type, Flow flow, bool disabled = false)
        {
            if (disabled)
            {
                EmitInlineNodes(element.Children, marks, flow);
                return;
            }
            if (allow is not null && !allow.AllowsMark(type))
            {
                Report("disallowed", type, element.Line, element.Column);
                EmitInlineNodes(element.Children, marks, flow);
                return;
            }
            EmitInlineNodes(element.Children, WithMark(marks, type), flow);
        }

        private void EnterLinkInline(DomElement element, List<Mark> marks, Flow flow)
        {
            var raw = element.Attr("href");
            if (raw is null)
            {
                EmitInlineNodes(element.Children, marks, flow);
                return;
            }
            if (allow is not null && !allow.AllowsMark("link"))
            {
                Report("disallowed", "link", element.Line, element.Column);
                EmitInlineNodes(element.Children, marks, flow);
                return;
            }
            var href = raw.Trim();
            if (href.Length == 0 || !Markdown.IsSafeHref(href))
            {
                Report("unsafeLink", "a", element.Line, element.Column);
                EmitInlineNodes(element.Children, marks, flow);
                return;
            }
            var title = element.Attr("title");
            if (title is { Length: 0 })
            {
                title = null;
            }
            var next = new List<Mark>(marks.Where(m => m.Type != "link")) { new("link", href, title) };
            next.Sort((a, b) => MarkIndex(a.Type).CompareTo(MarkIndex(b.Type)));
            EmitInlineNodes(element.Children, next, flow);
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
            flow.HasContent = false;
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
            flow.PendingBlockSeparator = false;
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

        private void EmitBlock(DomElement element, int depth, List<Mark> marks, JsonArray blocks, bool top)
        {
            CheckAttributes(element);
            switch (element.Tag)
            {
                case "p":
                    EmitParagraph(element, marks, blocks);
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
                        EmitFlow(element.Children, depth, marks, blocks, top);
                    }
                    return;
                case "ul":
                    EmitList(element, depth, marks, blocks, top, bullet: true);
                    return;
                case "ol":
                    EmitList(element, depth, marks, blocks, top, bullet: false);
                    return;
                case "table":
                    EmitTable(element, depth, marks, blocks, top);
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
                    EmitFlow(element.Children, depth, marks, blocks, top);
                    return;
                default:
                    Report("element", element.Tag, element.Line, element.Column);
                    EmitFlow(element.Children, depth, marks, blocks, top);
                    return;
            }
        }

        /// <summary>Converts children into in-place blocks (a list item, a cell, a block quote); true when any block was made.</summary>
        private bool ConvertContainer(List<DomNode> children, int depth, List<Mark> marks, JsonArray blocks)
        {
            var before = blocks.Count;
            var flow = new Flow();
            EmitChildren(children, depth, marks, blocks, false, flow);
            FlushFlow(flow, blocks);
            return blocks.Count > before;
        }

        private void EmitParagraph(DomElement element, List<Mark> marks, JsonArray blocks)
        {
            var node = NewNode("paragraph");
            var flow = new Flow();
            EmitInlineNodes(element.Children, marks, flow);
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
                EmitInlineNodes(element.Children, marks, flow);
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
                EmitParagraph(element, marks, blocks);
            }
        }

        private void EmitCodeBlock(DomElement element, int depth, List<Mark> marks, JsonArray blocks)
        {
            var language = LanguageOf(element);
            var text = PreText(element);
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
                            flow.PendingMarks = [];
                            flow.Items.Add(new JsonObject { ["type"] = "hardBreak" });
                            flow.HasContent = false;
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

        private string PreText(DomElement element)
        {
            var codeWrapper = element.Children.OfType<DomElement>().FirstOrDefault(e => e.Tag == "code");
            var parts = new List<(string Text, bool Block)>();
            foreach (var child in element.Children)
            {
                CollectPreParts(child, child == codeWrapper, parts);
            }
            return JoinPreParts(parts);
        }

        private static string JoinPreParts(List<(string Text, bool Block)> parts)
        {
            var sb = new StringBuilder();
            var previousBlock = false;
            var any = false;
            foreach (var (text, block) in parts)
            {
                if (text.Length == 0)
                {
                    if (block && any)
                    {
                        previousBlock = true;
                    }
                    continue;
                }
                if (any && (previousBlock || block))
                {
                    sb.Append('\n');
                }
                sb.Append(text);
                previousBlock = block;
                any = true;
            }
            return sb.ToString();
        }

        private void CollectPreParts(DomNode node, bool codeWrapper, List<(string Text, bool Block)> parts)
        {
            switch (node)
            {
                case DomText text:
                    parts.Add((text.Text, false));
                    break;
                case DomOpaque opaque:
                    Report(opaque.Kind, opaque.Name, opaque.Line, opaque.Column);
                    break;
                case DomElement element:
                    if (element.Tag == "br")
                    {
                        parts.Add(("\n", false));
                        return;
                    }
                    if (!codeWrapper)
                    {
                        Report("element", element.Tag, element.Line, element.Column);
                    }
                    var inner = new List<(string Text, bool Block)>();
                    foreach (var child in element.Children)
                    {
                        CollectPreParts(child, false, inner);
                    }
                    var textValue = JoinPreParts(inner);
                    var isBlock = !codeWrapper && BlockTags.Contains(element.Tag);
                    if (textValue.Length > 0)
                    {
                        parts.Add((textValue, isBlock || inner.Any(p => p.Block)));
                    }
                    else if (isBlock || inner.Any(p => p.Block))
                    {
                        parts.Add(("", true));
                    }
                    break;
            }
        }

        private static void MoveBlocks(JsonArray source, JsonArray target)
        {
            while (source.Count > 0)
            {
                var moved = source[0]!.DeepClone();
                source.RemoveAt(0);
                target.Add((JsonNode)moved);
            }
        }

        private JsonObject ListItem(DomElement li, int depth, List<Mark> marks)
        {
            CheckAttributes(li);
            var item = NewNode("listItem");
            var content = new JsonArray();
            if (!ConvertContainer(li.Children, depth, marks, content))
            {
                content.Add((JsonNode)NewNode("paragraph"));
            }
            item["content"] = content;
            return item;
        }

        private JsonObject ListItemFrom(JsonArray blocks)
        {
            var item = NewNode("listItem");
            if (blocks.Count == 0)
            {
                blocks.Add((JsonNode)NewNode("paragraph"));
            }
            item["content"] = blocks;
            return item;
        }

        private void EmitList(DomElement element, int depth, List<Mark> marks, JsonArray blocks, bool top, bool bullet)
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
                JsonObject? lastItem = null;
                foreach (var child in element.Children)
                {
                    if (child is DomElement li && li.Tag == "li")
                    {
                        var item = ListItem(li, depth + 2, marks);
                        items.Add((JsonNode)item);
                        lastItem = item;
                    }
                    else if (child is DomText txt && txt.Text.All(IsSpace))
                    {
                        // Whitespace between items.
                    }
                    else if (child is DomOpaque opaque)
                    {
                        Report(opaque.Kind, opaque.Name, opaque.Line, opaque.Column);
                    }
                    else if (child is DomElement nested && nested.Tag is "ul" or "ol")
                    {
                        var temp = new JsonArray();
                        EmitBlock(nested, depth + 2, marks, temp, top: false);
                        if (temp.Count > 0)
                        {
                            if (lastItem is not null)
                            {
                                var content = (JsonArray)lastItem["content"]!;
                                MoveBlocks(temp, content);
                            }
                            else
                            {
                                var item = ListItemFrom(temp);
                                items.Add((JsonNode)item);
                                lastItem = item;
                            }
                        }
                    }
                    else
                    {
                        var temp = new JsonArray();
                        if (child is DomElement el)
                        {
                            if (BlockTags.Contains(el.Tag))
                            {
                                EmitBlock(el, depth + 2, marks, temp, top: false);
                            }
                            else
                            {
                                var flow = new Flow();
                                EmitContainerElement(el, depth + 2, marks, temp, false, flow);
                                FlushFlow(flow, temp);
                            }
                        }
                        else if (child is DomText textNode)
                        {
                            var flow = new Flow();
                            AppendInlineText(flow, textNode.Text, marks);
                            FlushFlow(flow, temp);
                        }
                        if (temp.Count > 0)
                        {
                            var item = ListItemFrom(temp);
                            items.Add((JsonNode)item);
                            lastItem = item;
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
                        CheckAttributes(li);
                        EmitFlow(li.Children, depth, marks, blocks, top);
                    }
                    else
                    {
                        EmitFlow([child], depth, marks, blocks, top);
                    }
                }
            }
        }

        private void EmitTable(DomElement element, int depth, List<Mark> marks, JsonArray blocks, bool top)
        {
            var allowsTable = allow?.AllowsNode("table") ?? true;
            var allowed = allowsTable && depth <= MaxDepth - 4;
            if (!allowed)
            {
                if (!allowsTable)
                {
                    Report("disallowed", "table", element.Line, element.Column);
                }
                else
                {
                    Report("nesting", element.Tag, element.Line, element.Column);
                }
            }
            if (top)
            {
                _topBlock = blocks.Count;
            }
            var rows = new JsonArray();
            ProcessTableChildren(element.Children, depth, marks, blocks, top, rows, allowed);
            if (allowed)
            {
                if (rows.Count == 0)
                {
                    Report("element", element.Tag, element.Line, element.Column);
                    return;
                }
                var table = NewNode("table");
                table["content"] = rows;
                if (top)
                {
                    _topBlock = blocks.Count;
                }
                blocks.Add((JsonNode)table);
            }
        }

        private void ProcessTableChildren(List<DomNode> nodes, int depth, List<Mark> marks, JsonArray blocks, bool top, JsonArray rows, bool allowed)
        {
            foreach (var node in nodes)
            {
                if (node is DomText txt && txt.Text.All(IsSpace))
                {
                    continue;
                }
                if (top)
                {
                    _topBlock = blocks.Count;
                }
                switch (node)
                {
                    case DomText text:
                        EmitFlow([text], depth, marks, blocks, top);
                        break;
                    case DomOpaque opaque:
                        Report(opaque.Kind, opaque.Name, opaque.Line, opaque.Column);
                        break;
                    case DomElement child:
                        if (child.Tag is "thead" or "tbody" or "tfoot")
                        {
                            CheckAttributes(child);
                            ProcessTableChildren(child.Children, depth, marks, blocks, top, rows, allowed);
                        }
                        else if (child.Tag == "caption")
                        {
                            if (top)
                            {
                                _topBlock = blocks.Count;
                            }
                            CheckAttributes(child);
                            Report("element", "caption", child.Line, child.Column);
                            EmitFlow(child.Children, depth, marks, blocks, top);
                        }
                        else if (child.Tag == "tr")
                        {
                            ProcessTableRow(child, depth, marks, blocks, top, rows, allowed);
                        }
                        else if (child.Tag == "colgroup")
                        {
                            CheckAttributes(child);
                            Report("element", child.Tag, child.Line, child.Column);
                            ProcessTableChildren(child.Children, depth, marks, blocks, top, rows, allowed);
                        }
                        else if (child.Tag == "col")
                        {
                            CheckAttributes(child);
                            Report("element", child.Tag, child.Line, child.Column);
                        }
                        else
                        {
                            EmitTableExtra(child, depth, marks, blocks, top);
                        }
                        break;
                }
            }
        }

        private void ProcessTableRow(DomElement row, int depth, List<Mark> marks, JsonArray blocks, bool top, JsonArray rows, bool allowed)
        {
            CheckAttributes(row);
            var cells = new JsonArray();
            var any = false;
            foreach (var child in row.Children)
            {
                if (child is DomText txt && txt.Text.All(IsSpace))
                {
                    continue;
                }
                if (top)
                {
                    _topBlock = blocks.Count;
                }
                if (child is DomElement cell && cell.Tag is "th" or "td")
                {
                    CheckAttributes(cell);
                    any = true;
                    if (allowed)
                    {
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
                        cells.Add((JsonNode)node);
                    }
                    else
                    {
                        EmitFlow(cell.Children, depth, marks, blocks, top);
                    }
                }
                else if (child is DomOpaque opaque)
                {
                    Report(opaque.Kind, opaque.Name, opaque.Line, opaque.Column);
                }
                else if (child is DomElement other)
                {
                    EmitTableExtra(other, depth, marks, blocks, top);
                }
                else if (child is DomText text)
                {
                    EmitFlow([text], depth, marks, blocks, top);
                }
            }
            if (allowed && any)
            {
                var tableRow = NewNode("tableRow");
                tableRow["content"] = cells;
                rows.Add((JsonNode)tableRow);
            }
        }

        private void EmitTableExtra(DomElement child, int depth, List<Mark> marks, JsonArray blocks, bool top)
        {
            if (top)
            {
                _topBlock = blocks.Count;
            }
            if (child.Tag == "p")
            {
                EmitBlock(child, depth, marks, blocks, top);
                return;
            }
            if (child.Tag is "h1" or "h2" or "h3" or "h4" or "h5" or "h6" or "ul" or "ol" or "blockquote" or "pre" or "hr" or "table")
            {
                EmitBlock(child, depth, marks, blocks, top);
                return;
            }
            if (child.Tag == "caption")
            {
                Report("element", "caption", child.Line, child.Column);
                EmitFlow(child.Children, depth, marks, blocks, top);
                return;
            }
            if (BlockTags.Contains(child.Tag))
            {
                Report("element", child.Tag, child.Line, child.Column);
                EmitFlow(child.Children, depth, marks, blocks, top);
                return;
            }
            EmitFlow([child], depth, marks, blocks, top);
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
