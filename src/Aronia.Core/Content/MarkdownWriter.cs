using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

#if ARONIA_CLI
namespace Aronia.Cli.Content;
#else
namespace Aronia.Content;
#endif

/// <summary>How <see cref="MarkdownWriter.Write"/> writes what has more than one Markdown form.</summary>
public sealed record MarkdownWriteOptions
{
    /// <summary>Internal links as <c>aronia:&lt;id&gt;</c>, which <see cref="Markdown.ToRichText"/> reads back as the same link, instead of their resolved URL.</summary>
    public bool InternalLinksAsRefs { get; init; }

    /// <summary>
    /// With <see cref="InternalLinksAsRefs"/>: the key an entry's id has in a plan, so its links are written
    /// <c>aronia:$key</c>, which <see cref="Markdown.ToRichText"/> given the plan's keys reads back as the same link (null: <c>aronia:&lt;id&gt;</c>).
    /// </summary>
    public Func<string, string?>? KeyOf { get; init; }

    /// <summary>Markdown for a component node (its <c>attrs</c> given); null writes it as a directive when one can say it.</summary>
    public Func<JsonObject, string?>? Component { get; init; }

    /// <summary>Receives each kind of thing Markdown couldn't write and dropped (<c>newTab</c>), once each.</summary>
    public IList<string>? Warnings { get; init; }
}

/// <summary>
/// A rich-text document as Markdown: <c>toMarkdown</c> in <c>@aronia-cms/richtext</c>, line for line, so both write the same
/// text (the shared fixtures in tests/fixtures/richtext check it), and what it writes reads back as the same document
/// through <see cref="Markdown.ToRichText"/>. What Markdown can't express is left out: underline, subscript and
/// superscript marks (their text stays), a link's <c>newTab</c>, heading ids, table cell spans and alignment, components a
/// directive can't say, and links without a URL or with an unsafe one (their text stays). With
/// <see cref="MarkdownWriteOptions.Warnings"/>, each dropped <c>newTab</c> is named there. The CLI compiles this file in
/// (it references no Aronia assembly), so it uses nothing outside <see cref="Markdown"/>.
/// </summary>
public static class MarkdownWriter
{
    /// <summary>Writes <paramref name="doc"/> (a rich-text document) as Markdown.</summary>
    public static string Write(JsonObject doc, MarkdownWriteOptions? options = null)
    {
        options ??= new MarkdownWriteOptions();
        var parts = new List<string>();
        string? previous = null;
        foreach (var node in (doc["content"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var type = (string?)node["type"];
            var text = type == "component"
                ? (node["attrs"] is JsonObject attrs ? options.Component?.Invoke(attrs) ?? Directive(attrs, options) : null) ?? ""
                : Block(node, options, previous == type);
            if (text.Length > 0)
            {
                parts.Add(text);
            }
            previous = type;
        }
        return string.Join("\n\n", parts);
    }

    private static readonly char[] Markup = ['\\', '`', '*', '[', ']', '<', '~'];

    private static bool IsName(string s, bool letterFirst)
    {
        if (s.Length == 0 || (letterFirst && !char.IsAsciiLetter(s[0])))
        {
            return false;
        }
        foreach (var ch in s)
        {
            if (!(char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_'))
            {
                return false;
            }
        }
        return true;
    }

    private static bool IsUnquoted(string s)
    {
        if (s.Length == 0)
        {
            return false;
        }
        foreach (var ch in s)
        {
            if (!(char.IsAsciiLetterOrDigit(ch) || ch is '_' or '.' or ':' or '/' or '+' or '@' or '-'))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>A component as a directive (<c>:::callout{#k1 tone=tip}</c> … <c>:::</c>), or null when Markdown can't say it.</summary>
    private static string? Directive(JsonObject attrs, MarkdownWriteOptions options)
    {
        if (attrs["ref"] is not null || (string?)attrs["componentType"] is not { } componentType || !IsName(componentType, true))
        {
            return null;
        }
        var parts = new List<string>();
        if (attrs["key"] is JsonValue keyValue && keyValue.GetValueKind() == JsonValueKind.String)
        {
            var key = keyValue.GetValue<string>();
            if (!IsName(key, false))
            {
                return null;
            }
            parts.Add("#" + key);
        }
        var body = attrs["body"] as JsonObject;
        var fromField = body is null;
        foreach (var (name, value) in attrs["fields"] as JsonObject ?? [])
        {
            if (value is null)
            {
                continue;
            }
            if (!IsName(name, true))
            {
                return null;
            }
            switch (value.GetValueKind())
            {
                case JsonValueKind.True or JsonValueKind.False:
                    parts.Add($"{name}={(value.GetValueKind() == JsonValueKind.True ? "true" : "false")}");
                    break;
                case JsonValueKind.Number:
                    var number = double.Parse(value.ToJsonString(), CultureInfo.InvariantCulture);
                    var written = number.ToString("R", CultureInfo.InvariantCulture);
                    if (Markdown.Scalar(written) is not JsonValue parsed || parsed.GetValueKind() != JsonValueKind.Number
                        || double.Parse(parsed.ToJsonString(), CultureInfo.InvariantCulture) != number)
                    {
                        return null;
                    }
                    parts.Add($"{name}={written}");
                    break;
                case JsonValueKind.String:
                    var text = value.GetValue<string>();
                    if (text.Contains('\n', StringComparison.Ordinal) || text.Contains('\r', StringComparison.Ordinal))
                    {
                        return null;
                    }
                    parts.Add(IsUnquoted(text) && Markdown.Scalar(text) is JsonValue same && same.GetValueKind() == JsonValueKind.String
                        ? $"{name}={text}"
                        : $"{name}=\"{text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal)}\"");
                    break;
                case JsonValueKind.Object when fromField && body is null && (string?)value["type"] == "doc":
                    body = (JsonObject)value;
                    break;
                default:
                    return null;
            }
        }
        var inner = body is not null ? Write(body, options) : "";
        var colons = 3;
        foreach (var line in inner.Split('\n'))
        {
            var closing = Markdown.Trim(line);
            if (closing.Length >= colons && closing.Replace(":", "", StringComparison.Ordinal).Length == 0)
            {
                colons = closing.Length + 1;
            }
        }
        var fence = new string(':', colons);
        return $"{fence}{componentType}{(parts.Count > 0 ? "{" + string.Join(' ', parts) + "}" : "")}\n{(inner.Length > 0 ? inner + "\n" : "")}{fence}";
    }

    private static string Prefixed(string text, string first, string rest) =>
        string.Join('\n', text.Split('\n').Select((line, i) => i == 0 ? first + line : line.Length == 0 ? "" : rest + line));

    private static string Blocks(JsonArray? nodes, MarkdownWriteOptions options)
    {
        var list = (nodes ?? []).OfType<JsonObject>().ToList();
        var out_ = new StringBuilder();
        for (var i = 0; i < list.Count; i++)
        {
            var type = (string?)list[i]["type"];
            var previous = i > 0 ? (string?)list[i - 1]["type"] : null;
            var text = Block(list[i], options, i > 0 && previous == type);
            if (i > 0)
            {
                // A list right after a paragraph stays tight; everything else is separated by a blank line.
                var tight = type is "bulletList" or "orderedList" && previous == "paragraph";
                out_.Append(tight ? "\n" : "\n\n");
            }
            out_.Append(text);
        }
        return out_.ToString();
    }

    /// <summary>A block as Markdown; <paramref name="alternate"/> marks a list right after another of its kind (it takes the other marker, or the two would read as one).</summary>
    private static string Block(JsonObject node, MarkdownWriteOptions options, bool alternate)
    {
        var content = node["content"] as JsonArray;
        switch ((string?)node["type"])
        {
            case "paragraph":
                return Inline(content, options, false);
            case "heading":
            {
                var text = Inline(content, options, false);
                return new string('#', (int?)node["attrs"]?["level"] ?? 1) + (text.Length > 0 ? " " + text : "");
            }
            case "bulletList":
                return string.Join('\n', (content ?? []).OfType<JsonObject>().Select(item => Prefixed(Blocks(item["content"] as JsonArray, options), alternate ? "* " : "- ", "  ")));
            case "orderedList":
            {
                var start = (int?)node["attrs"]?["start"] ?? 1;
                return string.Join('\n', (content ?? []).OfType<JsonObject>().Select((item, i) =>
                {
                    var marker = $"{(start + i).ToString(CultureInfo.InvariantCulture)}{(alternate ? ")" : ".")} ";
                    return Prefixed(Blocks(item["content"] as JsonArray, options), marker, new string(' ', marker.Length));
                }));
            }
            case "blockquote":
                return string.Join('\n', Blocks(content, options).Split('\n').Select(line => line.Length == 0 ? ">" : "> " + line));
            case "codeBlock":
            {
                var code = string.Concat((content ?? []).OfType<JsonObject>().Select(t => (string?)t["text"] ?? ""));
                var fence = "```";
                while (code.Contains(fence, StringComparison.Ordinal))
                {
                    fence += "`";
                }
                return $"{fence}{(string?)node["attrs"]?["language"] ?? ""}\n{(code.Length > 0 ? code + "\n" : "")}{fence}";
            }
            case "horizontalRule":
                return "---";
            case "table":
            {
                var rows = (content ?? []).OfType<JsonObject>().Select(r => (r["content"] as JsonArray ?? []).OfType<JsonObject>().Select(c => Cell(c, options)).ToList()).ToList();
                var width = rows.Count == 0 ? 0 : rows.Max(r => r.Count);
                string Line(IReadOnlyList<string> cells) => "| " + string.Join(" | ", Enumerable.Range(0, width).Select(c => c < cells.Count ? cells[c] : "")) + " |";
                return string.Join('\n', new[] { Line(rows.Count > 0 ? rows[0] : []), Line([.. Enumerable.Repeat("---", width)]) }.Concat(rows.Skip(1).Select(Line)));
            }
            default:
                return "";
        }
    }

    private static string Cell(JsonObject cell, MarkdownWriteOptions options) =>
        string.Join(' ', (cell["content"] as JsonArray ?? []).OfType<JsonObject>()
            .Select(block => (string?)block["type"] is "paragraph" or "heading" ? Inline(block["content"] as JsonArray, options, true) : "")
            .Where(t => t.Length > 0));

    private static readonly HashSet<string> MarkdownMarks = new(StringComparer.Ordinal) { "bold", "italic", "strike", "code", "link" };

    /// <summary>The marks of a text node that Markdown expresses, outermost first, with <c>code</c> innermost (code spans hold no markup).</summary>
    private static List<JsonObject> Expressible(JsonObject node, MarkdownWriteOptions options)
    {
        var marks = (node["marks"] as JsonArray ?? []).OfType<JsonObject>()
            .Where(m => MarkdownMarks.Contains((string?)m["type"] ?? "") && ((string?)m["type"] != "link" || LinkTarget(m, options) is not null)).ToList();
        return [.. marks.Where(m => (string?)m["type"] != "code"), .. marks.Where(m => (string?)m["type"] == "code")];
    }

    private static string? LinkTarget(JsonObject mark, MarkdownWriteOptions options)
    {
        var attrs = mark["attrs"];
        if ((string?)attrs?["kind"] == "internal")
        {
            // The reference as read ({ id, type, sys }) or as written ({ id }, or the id alone).
            var reference = attrs["ref"];
            var query = attrs["query"] is JsonValue q && q.GetValueKind() == JsonValueKind.String && q.GetValue<string>() is { Length: > 0 } qText ? qText : null;
            var anchor = attrs["anchor"] is JsonValue a && a.GetValueKind() == JsonValueKind.String && a.GetValue<string>() is { Length: > 0 } aText ? aText : null;
            if (options.InternalLinksAsRefs)
            {
                var id = reference is JsonObject r ? (string?)r["id"] : reference is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;
                if (id is null)
                {
                    return null;
                }
                // A query has no key-link form (a plan key may hold '?'), so it stays an id link.
                if (query is null && options.KeyOf?.Invoke(id) is { } key && Markdown.IsLinkableKey(key))
                {
                    return Markdown.KeyLinkPrefix + key + (anchor is not null ? "#" + anchor : "");
                }
                return Markdown.InternalLinkScheme + id + (query is not null ? "?" + query : "") + (anchor is not null ? "#" + anchor : "");
            }
            var url = attrs is JsonObject linkAttrs && linkAttrs.TryGetPropertyValue("url", out var urlNode)
                ? urlNode is JsonValue urlValue && urlValue.GetValueKind() == JsonValueKind.String ? urlValue.GetValue<string>() : null
                : reference is JsonObject read && read["sys"] is JsonObject sys ? (string?)sys["url"] : null;
            return url is not null && Markdown.IsSafeHref(url) ? url : null;
        }
        var href = (string?)attrs?["href"];
        return href is not null && Markdown.IsSafeHref(href) ? href : null;
    }

    private sealed class Token(string kind, JsonObject? mark, string text)
    {
        public string Kind { get; } = kind;

        public JsonObject? Mark { get; } = mark;

        public string Text { get; set; } = text;
    }

    private static bool IsAutoLink(string s)
    {
        if (s.Length < 3 || !char.IsAsciiLetter(s[0]))
        {
            return false;
        }
        var p = 1;
        while (p < s.Length && (char.IsAsciiLetterOrDigit(s[p]) || s[p] is '+' or '.' or '-'))
        {
            p++;
        }
        if (p - 1 is < 1 or > 31 || p >= s.Length || s[p] != ':')
        {
            return false;
        }
        for (p++; p < s.Length; p++)
        {
            if (Markdown.IsSpace(s[p]) || s[p] is '<' or '>')
            {
                return false;
            }
        }
        return true;
    }

    private static string Inline(JsonArray? nodes, MarkdownWriteOptions options, bool inTable)
    {
        var tokens = new List<Token>();
        var open = new List<JsonObject>();
        void CloseTo(int keep)
        {
            while (open.Count > keep)
            {
                var mark = open[^1];
                open.RemoveAt(open.Count - 1);
                tokens.Add(new Token("close", mark, ""));
            }
        }
        // Whitespace at the end of a text node waits: it goes outside the marks that close after it, so "**bold **" never
        // happens (a closing delimiter can't follow whitespace).
        var pending = "";
        void Flush()
        {
            if (pending.Length > 0)
            {
                tokens.Add(new Token("text", null, pending));
            }
            pending = "";
        }
        foreach (var node in (nodes ?? []).OfType<JsonObject>())
        {
            if ((string?)node["type"] == "hardBreak")
            {
                CloseTo(0);
                Flush();
                tokens.Add(new Token("text", null, "\\\n"));
                continue;
            }
            var text = (string?)node["text"] ?? "";
            if (options.Warnings is { } warnings && !warnings.Contains("newTab") &&
                (node["marks"] as JsonArray ?? []).OfType<JsonObject>().Any(m => (string?)m["type"] == "link" && m["attrs"]?["newTab"] is JsonValue flag && flag.GetValueKind() == JsonValueKind.True))
            {
                warnings.Add("newTab");
            }
            var marks = Expressible(node, options);
            var only = marks.Count == 1 && (string?)marks[0]["type"] == "link" ? LinkTarget(marks[0], options) : null;
            if (only is not null && text == only && string.IsNullOrEmpty((string?)marks[0]["attrs"]?["title"]) && IsAutoLink(only))
            {
                // A link whose text is its URL is an autolink.
                CloseTo(0);
                Flush();
                tokens.Add(new Token("text", null, $"<{only}>"));
                continue;
            }
            var keep = 0;
            while (keep < open.Count && keep < marks.Count && open[keep].ToJsonString() == marks[keep].ToJsonString())
            {
                keep++;
            }
            var isCode = marks.Any(m => (string?)m["type"] == "code");
            var lead = isCode ? "" : text[..Markdown.LeadingSpace(text)];
            var trail = isCode || lead.Length == text.Length ? "" : text[(lead.Length + Markdown.Trim(text[lead.Length..]).Length)..];
            var core = text[lead.Length..(text.Length - trail.Length)];
            CloseTo(keep);
            Flush();
            if (lead.Length > 0)
            {
                tokens.Add(new Token("text", null, lead));
            }
            if (core.Length == 0)
            {
                continue;
            }
            foreach (var mark in marks.Skip(keep))
            {
                tokens.Add(new Token("open", mark, ""));
                open.Add(mark);
            }
            tokens.Add(new Token("text", null, isCode ? CodeSpan(core) : Escape(core, inTable)));
            pending = trail;
        }
        CloseTo(0);
        Flush();
        // Delimiters: ** bold, ~~ strike, * italic (or _ beside another *), links as [text](href "title").
        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (token.Kind == "text")
            {
                continue;
            }
            switch ((string?)token.Mark!["type"])
            {
                case "bold":
                    token.Text = "**";
                    break;
                case "strike":
                    token.Text = "~~";
                    break;
                case "link":
                    if (token.Kind == "open")
                    {
                        token.Text = "[";
                    }
                    else
                    {
                        var href = LinkTarget(token.Mark, options)!;
                        var destination = href.IndexOfAny(['(', ')', '<', '>']) >= 0 || href.Any(Markdown.IsSpace) ? $"<{href}>" : href;
                        var title = (string?)token.Mark["attrs"]?["title"] is { Length: > 0 } t
                            ? $" \"{t.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal)}\""
                            : "";
                        token.Text = $"]({destination}{title})";
                    }
                    break;
                case "italic":
                    if (token.Kind == "open")
                    {
                        var before = i > 0 ? tokens[i - 1].Text : "";
                        var close = tokens.FindIndex(i + 1, t => t.Kind == "close" && ReferenceEquals(t.Mark, token.Mark));
                        var after = close >= 0 && close + 1 < tokens.Count ? tokens[close + 1] : null;
                        var star = before.EndsWith('*') || (after is not null && after.Kind != "text" && (string?)after.Mark!["type"] == "bold")
                            || (after?.Text.StartsWith('*') ?? false);
                        token.Text = star ? "_" : "*";
                        if (close >= 0)
                        {
                            tokens[close].Text = token.Text;
                        }
                    }
                    break;
                default:
                    token.Text = "";
                    break;
            }
        }
        return string.Concat(tokens.Select(t => t.Text));
    }

    private static string CodeSpan(string code)
    {
        var fence = "`";
        while (code.Contains(fence, StringComparison.Ordinal))
        {
            fence += "`";
        }
        var pad = code.StartsWith('`') || code.EndsWith('`') || (code.StartsWith(' ') && code.EndsWith(' ') && Markdown.Trim(code).Length > 0) ? " " : "";
        return fence + pad + code + pad + fence;
    }

    private static bool IsLetterOrNumber(char ch) => char.GetUnicodeCategory(ch) is UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter
        or UnicodeCategory.TitlecaseLetter or UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter
        or UnicodeCategory.DecimalDigitNumber or UnicodeCategory.LetterNumber or UnicodeCategory.OtherNumber;

    /// <summary>Escapes text so it reads back as itself: markup characters, and what would start a block at the start of a line.</summary>
    private static string Escape(string text, bool inTable)
    {
        var out_ = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            char? before = i > 0 ? text[i - 1] : null;
            char? after = i + 1 < text.Length ? text[i + 1] : null;
            if (Array.IndexOf(Markup, ch) >= 0 || (ch == '|' && inTable) || (ch == '!' && after == '['))
            {
                out_.Append('\\').Append(ch);
            }
            else if (ch == '_' && !(before is { } b && IsLetterOrNumber(b) && after is { } a && IsLetterOrNumber(a)))
            {
                out_.Append("\\_");
            }
            else
            {
                out_.Append(ch);
            }
        }
        // At the start of a line: what would start a heading, quote, list, rule or directive.
        var result = out_.ToString();
        var lead = Markdown.LeadingSpace(result);
        if (lead < result.Length && result[lead] is '#' or '>' or '+' or '=' or '-')
        {
            result = result[..lead] + "\\" + result[lead..];
        }
        var digits = lead;
        while (digits < result.Length && char.IsAsciiDigit(result[digits]))
        {
            digits++;
        }
        if (digits > lead && digits < result.Length && result[digits] is '.' or ')')
        {
            result = result[..digits] + "\\" + result[digits..];
        }
        lead = Markdown.LeadingSpace(result);
        if (string.CompareOrdinal(result, lead, ":::", 0, 3) == 0)
        {
            result = result[..lead] + "\\" + result[lead..];
        }
        return result;
    }
}
