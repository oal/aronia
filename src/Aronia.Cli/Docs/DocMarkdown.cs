using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Aronia.Cli.Docs;

/// <summary>A heading in a doc page: its level, display text, website anchor and line.</summary>
internal sealed record DocHeading(int Level, string RawText, string Text, string Anchor, int Line);

/// <summary>A page's lines and headings, parsed once.</summary>
internal sealed class ParsedDoc
{
    public required IReadOnlyList<string> Lines { get; init; }

    public required IReadOnlyList<DocHeading> Headings { get; init; }
}

/// <summary>
/// Markdown helpers for the docs snapshot: fence-aware headings and links, anchors equal to the website's
/// (<c>TextHeadings.Slugify</c>), and front-end variant filtering.
/// </summary>
internal static partial class DocMarkdown
{
    public const string FrontEndAll = "all";
    public const string FrontEndRazor = "razor";
    public const string FrontEndAstro = "astro";
    public const string FrontEndTanStack = "tanstack";

    /// <summary>Parses a page: headings outside code fences, with the website's anchors (duplicates get -2, -3).</summary>
    public static ParsedDoc Parse(string markdown)
    {
        var normalized = markdown.Replace("\r\n", "\n").Replace('\r', '\n');
        IReadOnlyList<string> lines = normalized.Split('\n');
        var headings = new List<DocHeading>();
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        var fence = default(Fence);
        for (var i = 0; i < lines.Count; i++)
        {
            var (depth, content) = SplitQuotes(lines[i]);
            if (fence.Open)
            {
                if (depth == fence.Depth && IsFenceClose(content, fence.Char, fence.Length))
                {
                    fence = default;
                }
                continue;
            }
            if (IsFenceOpen(content, out var ch, out var length))
            {
                fence = new Fence(true, depth, ch, length);
                continue;
            }
            if (depth != 0)
            {
                continue;
            }
            if (Heading().Match(lines[i]) is { Success: true } match)
            {
                var raw = match.Groups[2].Value.Trim();
                var text = PlainInline(raw);
                var baseId = Slugify(text);
                var level = match.Groups[1].Value.Length;
                // The page title is not a heading of the website's rich text, so it doesn't count toward duplicate anchors.
                if (level == 1 && headings.Count == 0)
                {
                    headings.Add(new DocHeading(level, raw, text, baseId, i));
                    continue;
                }
                var count = seen.GetValueOrDefault(baseId);
                seen[baseId] = count + 1;
                var anchor = count == 0 ? baseId : $"{baseId}-{count + 1}";
                headings.Add(new DocHeading(level, raw, text, anchor, i));
            }
        }
        if (headings.Count > 0 && headings[0].Level == 1)
        {
            var contentAnchors = headings.Skip(1).Select(h => h.Anchor).ToHashSet(StringComparer.Ordinal);
            if (contentAnchors.Contains(headings[0].Anchor))
            {
                var fallback = contentAnchors.Contains("top") ? "page-top" : "top";
                headings[0] = headings[0] with { Anchor = fallback };
            }
        }
        return new ParsedDoc { Lines = lines, Headings = headings };
    }

    /// <summary>The page's title: its first level-1 heading, else its first heading.</summary>
    public static string Title(ParsedDoc doc) =>
        (doc.Headings.FirstOrDefault(h => h.Level == 1) ?? doc.Headings.FirstOrDefault())?.Text ?? "";

    /// <summary>The page's summary: the first paragraph after its title.</summary>
    public static string Summary(ParsedDoc doc)
    {
        var titleLine = (doc.Headings.FirstOrDefault(h => h.Level == 1) ?? doc.Headings.FirstOrDefault())?.Line ?? -1;
        var lines = new List<string>();
        var fence = false;
        for (var i = titleLine + 1; i < doc.Lines.Count; i++)
        {
            var line = doc.Lines[i];
            if (string.IsNullOrWhiteSpace(line))
            {
                if (lines.Count > 0)
                {
                    break;
                }
                continue;
            }
            var (depth, content) = SplitQuotes(line);
            if (IsFenceOpen(content, out _, out _))
            {
                fence = !fence;
                continue;
            }
            if (fence || depth > 0 || Heading().IsMatch(line) || content.TrimStart().StartsWith("- ", StringComparison.Ordinal)
                || content.TrimStart().StartsWith("* ", StringComparison.Ordinal) || content.TrimStart().StartsWith("|", StringComparison.Ordinal))
            {
                if (lines.Count > 0)
                {
                    break;
                }
                continue;
            }
            lines.Add(line.Trim());
        }
        return PlainInline(string.Join(" ", lines));
    }

    /// <summary>The line after the last line of a heading's section, including its subsections.</summary>
    public static int SectionEnd(ParsedDoc doc, int headingIndex)
    {
        var heading = doc.Headings[headingIndex];
        for (var i = headingIndex + 1; i < doc.Headings.Count; i++)
        {
            if (doc.Headings[i].Level <= heading.Level)
            {
                return doc.Headings[i].Line;
            }
        }
        return doc.Lines.Count;
    }

    /// <summary>A section's lines, heading line included, with no trailing blank lines.</summary>
    public static IReadOnlyList<string> SectionLines(ParsedDoc doc, int headingIndex)
    {
        var start = doc.Headings[headingIndex].Line;
        var end = SectionEnd(doc, headingIndex);
        var lines = new List<string>(doc.Lines.Skip(start).Take(end - start));
        while (lines.Count > 0 && lines[^1].Length == 0)
        {
            lines.RemoveAt(lines.Count - 1);
        }
        return lines;
    }

    /// <summary>The heading index whose anchor matches, or -1.</summary>
    public static int FindHeading(ParsedDoc doc, string anchor)
    {
        for (var i = 0; i < doc.Headings.Count; i++)
        {
            if (string.Equals(doc.Headings[i].Anchor, anchor, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }
        return -1;
    }

    /// <summary>
    /// Keeps only the variants for <paramref name="frontend"/> (or every variant when it is <c>all</c>), counting
    /// the variant blocks removed. Variants are the blockquotes that start with <c>**Razor**</c>,
    /// <c>**Astro**</c>, <c>**TanStack Start**</c> or <c>**TanStack Start and Astro**</c>; code fences inside
    /// blockquotes and nested callout blockquotes stay part of their block.
    /// </summary>
    public static IReadOnlyList<string> FilterVariants(IReadOnlyList<string> lines, string frontend, out int removed)
    {
        removed = 0;
        if (string.Equals(frontend, FrontEndAll, StringComparison.Ordinal) || string.IsNullOrEmpty(frontend))
        {
            return lines.ToArray();
        }
        var result = new List<string>(lines.Count);
        var fence = default(Fence);
        var i = 0;
        while (i < lines.Count)
        {
            var (depth, content) = SplitQuotes(lines[i]);
            if (fence.Open)
            {
                result.Add(lines[i]);
                if (depth == fence.Depth && IsFenceClose(content, fence.Char, fence.Length))
                {
                    fence = default;
                }
                i++;
                continue;
            }
            if (depth == 0 && IsFenceOpen(content, out var ch, out var length))
            {
                fence = new Fence(true, depth, ch, length);
                result.Add(lines[i]);
                i++;
                continue;
            }
            if (depth == 0)
            {
                result.Add(lines[i]);
                i++;
                continue;
            }
            var start = i;
            while (i < lines.Count && SplitQuotes(lines[i]).Depth > 0)
            {
                i++;
            }
            var first = SplitQuotes(lines[start]);
            if (first.Depth == 1 && VariantKeys(first.Content) is { } keys)
            {
                if (keys.Contains(frontend, StringComparer.Ordinal))
                {
                    for (var k = start; k < i; k++)
                    {
                        result.Add(lines[k]);
                    }
                }
                else
                {
                    removed++;
                }
            }
            else
            {
                for (var k = start; k < i; k++)
                {
                    result.Add(lines[k]);
                }
            }
        }
        return result;
    }

    /// <summary>The front ends a variant label is for, or null when the line isn't a variant label.</summary>
    public static string[]? VariantKeys(string label) => label.Trim() switch
    {
        "**Razor**" => [FrontEndRazor],
        "**Astro**" => [FrontEndAstro],
        "**TanStack Start**" => [FrontEndTanStack],
        "**TanStack Start and Astro**" => [FrontEndTanStack, FrontEndAstro],
        _ => null,
    };

    /// <summary>A heading's anchor, equal to the website's: lower case letters and digits, runs of other characters as one hyphen.</summary>
    public static string Slugify(string text)
    {
        var slug = new StringBuilder();
        var gap = false;
        foreach (var ch in text.Normalize(NormalizationForm.FormKD)
            .Where(ch => CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
            .Select(char.ToLowerInvariant))
        {
            if (ch is (>= 'a' and <= 'z') or (>= '0' and <= '9'))
            {
                if (gap && slug.Length > 0)
                {
                    slug.Append('-');
                }
                slug.Append(ch);
                gap = false;
            }
            else
            {
                gap = true;
            }
        }
        return slug.Length > 0 ? slug.ToString() : "section";
    }

    /// <summary>Front-matter tags (<c>tags: [a, b]</c>, <c>tags: a, b</c>, or a <c>- tag</c> list), if any.</summary>
    public static IReadOnlyList<string> ParseTags(string markdown)
    {
        var normalized = markdown.Replace("\r\n", "\n");
        if (!normalized.StartsWith("---\n", StringComparison.Ordinal))
        {
            return [];
        }
        var end = normalized.IndexOf("\n---", 4, StringComparison.Ordinal);
        if (end < 0)
        {
            return [];
        }
        var tags = new List<string>();
        var lines = normalized[4..end].Split('\n');
        var inTags = false;
        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("tags:", StringComparison.OrdinalIgnoreCase))
            {
                inTags = true;
                AddTags(tags, trimmed["tags:".Length..]);
            }
            else if (inTags && trimmed.StartsWith("- ", StringComparison.Ordinal))
            {
                AddTags(tags, trimmed[2..]);
            }
            else if (trimmed.Length > 0)
            {
                inTags = false;
            }
        }
        return tags;
    }

    private static void AddTags(List<string> tags, string value)
    {
        var cleaned = value.Trim().TrimStart('[').TrimEnd(']');
        foreach (var part in cleaned.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var tag = part.Trim('"', '\'');
            if (tag.Length > 0)
            {
                tags.Add(tag);
            }
        }
    }

    /// <summary>Markdown with each link replaced by its label, leaving URLs out of the text.</summary>
    public static string LinkLabels(string text) => Link().Replace(text, "$1");

    /// <summary>Splits a block into its prose and its fenced code, so plain-word search can ignore code examples.</summary>
    public static (string Prose, string Code) SplitFences(IEnumerable<string> lines)
    {
        var prose = new List<string>();
        var code = new List<string>();
        var fence = default(Fence);
        foreach (var line in lines)
        {
            var (depth, content) = SplitQuotes(line);
            if (fence.Open)
            {
                if (depth == fence.Depth && IsFenceClose(content, fence.Char, fence.Length))
                {
                    fence = default;
                }
                else
                {
                    code.Add(content);
                }
                continue;
            }
            if (IsFenceOpen(content, out var ch, out var length))
            {
                fence = new Fence(true, depth, ch, length);
                continue;
            }
            prose.Add(line);
        }
        return (string.Join("\n", prose), string.Join("\n", code));
    }

    /// <summary>Inline Markdown as plain text: links as their labels, backticks and emphasis removed.</summary>
    public static string PlainInline(string text)
    {
        var plain = Link().Replace(text, "$1");
        plain = MarkdownEscape().Replace(plain, "$1");
        plain = plain.Replace("`", "", StringComparison.Ordinal);
        plain = plain.Replace("**", "", StringComparison.Ordinal);
        plain = plain.Replace("__", "", StringComparison.Ordinal);
        return plain.Trim();
    }

    /// <summary>A page's or section's lines as one line of readable text for a search snippet.</summary>
    public static string PlainBlock(IEnumerable<string> lines)
    {
        var parts = new List<string>();
        foreach (var line in lines)
        {
            var (_, content) = SplitQuotes(line);
            if (IsFenceOpen(content, out _, out _))
            {
                continue;
            }
            var trimmed = content.TrimStart();
            trimmed = trimmed.TrimStart('#', ' ');
            if (trimmed.StartsWith("- ", StringComparison.Ordinal))
            {
                trimmed = trimmed[2..];
            }
            if (trimmed.Length > 0)
            {
                parts.Add(trimmed);
            }
        }
        return Whitespace().Replace(string.Join(" ", parts), " ").Trim();
    }

    /// <summary>The Markdown link destinations outside fences and code spans.</summary>
    public static IEnumerable<string> LinkDestinations(string markdown)
    {
        var lines = markdown.Replace("\r\n", "\n").Split('\n');
        var fence = default(Fence);
        foreach (var line in lines)
        {
            var (depth, content) = SplitQuotes(line);
            if (fence.Open)
            {
                if (depth == fence.Depth && IsFenceClose(content, fence.Char, fence.Length))
                {
                    fence = default;
                }
                continue;
            }
            if (IsFenceOpen(content, out var ch, out var length))
            {
                fence = new Fence(true, depth, ch, length);
                continue;
            }
            var i = 0;
            while (i < line.Length)
            {
                if (line[i] == '`')
                {
                    var run = 1;
                    while (i + run < line.Length && line[i + run] == '`')
                    {
                        run++;
                    }
                    var marker = new string('`', run);
                    var close = line.IndexOf(marker, i + run, StringComparison.Ordinal);
                    if (close >= 0)
                    {
                        i = close + run;
                        continue;
                    }
                }
                var at = line.IndexOf("](", i, StringComparison.Ordinal);
                if (at < 0)
                {
                    break;
                }
                var end = line.IndexOf(')', at + 2);
                if (end < 0)
                {
                    break;
                }
                yield return line[(at + 2)..end];
                i = end + 1;
            }
        }
    }

    /// <summary>How much of a block's text is link labels, and how many list items are links.</summary>
    public readonly record struct LinkStats(int LinkBullets, int LinkChars, int TextChars)
    {
        public bool MostlyLinks(int minBullets, int linkPercent) =>
            LinkBullets >= minBullets && TextChars > 0 && LinkChars * 100 >= TextChars * linkPercent;
    }

    /// <summary>Counts link-only list items and link-label text outside code fences.</summary>
    public static LinkStats LinkStatsOf(IEnumerable<string> lines)
    {
        var bullets = 0;
        var linkChars = 0;
        var textChars = 0;
        var fence = default(Fence);
        foreach (var line in lines)
        {
            var (depth, content) = SplitQuotes(line);
            if (fence.Open)
            {
                if (depth == fence.Depth && IsFenceClose(content, fence.Char, fence.Length))
                {
                    fence = default;
                }
                continue;
            }
            if (IsFenceOpen(content, out var ch, out var length))
            {
                fence = new Fence(true, depth, ch, length);
                continue;
            }
            var trimmed = content.TrimStart();
            if (LinkBullet().IsMatch(trimmed))
            {
                bullets++;
            }
            foreach (Match link in Link().Matches(content))
            {
                linkChars += link.Groups[1].Value.Count(char.IsLetterOrDigit);
            }
            var plain = Link().Replace(content, "$1");
            textChars += plain.Count(char.IsLetterOrDigit);
        }
        return new LinkStats(bullets, linkChars, textChars);
    }

    private readonly record struct Fence(bool Open, int Depth, char Char, int Length);

    /// <summary>Splits leading blockquote markers (<c>&gt; </c>) from a line, and how many there were.</summary>
    public static (int Depth, string Content) SplitQuotes(string line)
    {
        var i = 0;
        var depth = 0;
        while (i < line.Length)
        {
            var j = i;
            while (j < line.Length && j - i < 3 && line[j] == ' ')
            {
                j++;
            }
            if (j < line.Length && line[j] == '>')
            {
                depth++;
                i = j + 1;
                if (i < line.Length && line[i] == ' ')
                {
                    i++;
                }
            }
            else
            {
                break;
            }
        }
        return (depth, line[i..]);
    }

    private static bool IsFenceOpen(string content, out char ch, out int length)
    {
        ch = '\0';
        length = 0;
        var i = 0;
        while (i < content.Length && i < 3 && content[i] == ' ')
        {
            i++;
        }
        if (i < content.Length && content[i] is '`' or '~')
        {
            var c = content[i];
            var n = 0;
            while (i + n < content.Length && content[i + n] == c)
            {
                n++;
            }
            if (n >= 3)
            {
                ch = c;
                length = n;
                return true;
            }
        }
        return false;
    }

    private static bool IsFenceClose(string content, char ch, int length)
    {
        var i = 0;
        while (i < content.Length && i < 3 && content[i] == ' ')
        {
            i++;
        }
        var n = 0;
        while (i + n < content.Length && content[i + n] == ch)
        {
            n++;
        }
        if (n < length)
        {
            return false;
        }
        for (var k = i + n; k < content.Length; k++)
        {
            if (!char.IsWhiteSpace(content[k]))
            {
                return false;
            }
        }
        return true;
    }

    [GeneratedRegex(@"^ {0,3}(#{1,6})(?:[ \t]+(.*?))?[ \t]*$")]
    private static partial Regex Heading();

    [GeneratedRegex(@"!?\[([^\]]*)\]\([^)]*\)")]
    private static partial Regex Link();

    [GeneratedRegex(@"^(?:[-*+]|\d+\.)\s+\[[^\]]+\]\([^)]*\)")]
    private static partial Regex LinkBullet();

    [GeneratedRegex(@"\\([\\`*_{}\[\]()#+\-.!])")]
    private static partial Regex MarkdownEscape();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
