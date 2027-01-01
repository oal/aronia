using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace Aronia.Cli.Docs;

/// <summary>One search result: where it is, how well it ranked and what to run to read it.</summary>
internal sealed record DocSearchHit(string Page, string Title, string Section, string Anchor, string Snippet, double Score, bool AllWords);

/// <summary>A section of a page, as search indexes it: its heading and the body under it.</summary>
internal sealed class DocSection
{
    public required DocPage Page { get; init; }
    public required int HeadingIndex { get; init; }
    public required DocHeading Heading { get; init; }
    public required string Body { get; init; }
    public required IReadOnlyList<string> TitleTokens { get; init; }
    public required IReadOnlyList<string> HeadingTokens { get; init; }
    public required IReadOnlyList<string> BodyTokens { get; init; }
    public int Length => 4 * TitleTokens.Count + 3 * HeadingTokens.Count + BodyTokens.Count;
}

/// <summary>
/// A small in-memory BM25-like search over the docs snapshot's sections: title and heading matches weigh more than
/// body matches, and sections matching every query word come before sections matching some.
/// </summary>
internal static partial class DocSearch
{
    private const double K1 = 1.2;
    private const double B = 0.75;
    private const double TitleWeight = 4.0;
    private const double HeadingWeight = 3.0;

    private sealed record Index(IReadOnlyList<DocSection> Sections, double AverageLength);

    private static readonly ConditionalWeakTable<DocLibrary, Index> Indexes = new();

    /// <summary>All sections of a library, one per heading, in page and heading order.</summary>
    public static IReadOnlyList<DocSection> Sections(DocLibrary library)
    {
        var sections = new List<DocSection>();
        foreach (var page in library.Pages)
        {
            var headings = page.Parsed.Headings;
            for (var i = 0; i < headings.Count; i++)
            {
                var heading = headings[i];
                var end = i + 1 < headings.Count ? headings[i + 1].Line : page.Parsed.Lines.Count;
                var bodyLines = page.Parsed.Lines.Skip(heading.Line + 1).Take(Math.Max(0, end - heading.Line - 1));
                var body = string.Join("\n", bodyLines);
                sections.Add(new DocSection
                {
                    Page = page,
                    HeadingIndex = i,
                    Heading = heading,
                    Body = body,
                    TitleTokens = Tokens(page.Title),
                    HeadingTokens = Tokens(heading.Text),
                    BodyTokens = Tokens(body),
                });
            }
        }
        return sections;
    }

    private static Index IndexOf(DocLibrary library) => Indexes.GetValue(library, lib =>
    {
        var sections = Sections(lib);
        var average = sections.Count == 0 ? 1.0 : Math.Max(1.0, sections.Average(section => section.Length));
        return new Index(sections, average);
    });

    /// <summary>The query's distinct tokens, in order.</summary>
    public static IReadOnlyList<string> QueryTerms(IReadOnlyList<string> words) =>
        Tokens(string.Join(" ", words)).Distinct(StringComparer.Ordinal).ToList();

    /// <summary>The ranked results for a query, at most <paramref name="limit"/>.</summary>
    public static IReadOnlyList<DocSearchHit> Search(DocLibrary library, IReadOnlyList<string> words, int limit)
    {
        var terms = QueryTerms(words);
        if (terms.Count == 0 || limit <= 0)
        {
            return [];
        }
        var index = IndexOf(library);
        var sections = index.Sections;
        var documentFrequency = terms.ToDictionary(term => term, _ => 0, StringComparer.Ordinal);
        foreach (var section in sections)
        {
            foreach (var term in terms)
            {
                if (Count(section.TitleTokens, term) + Count(section.HeadingTokens, term) + Count(section.BodyTokens, term) > 0)
                {
                    documentFrequency[term]++;
                }
            }
        }
        var scored = new List<(DocSection Section, double Score, bool AllWords)>();
        foreach (var section in sections)
        {
            double score = 0;
            var matched = 0;
            foreach (var term in terms)
            {
                var title = Count(section.TitleTokens, term);
                var heading = Count(section.HeadingTokens, term);
                var body = Count(section.BodyTokens, term);
                if (title + heading + body == 0)
                {
                    continue;
                }
                matched++;
                var frequency = TitleWeight * title + HeadingWeight * heading + body;
                var df = documentFrequency[term];
                var idf = Math.Log(1.0 + (sections.Count - df + 0.5) / (df + 0.5));
                score += idf * (frequency * (K1 + 1.0)) / (frequency + K1 * (1.0 - B + B * section.Length / index.AverageLength));
            }
            if (matched == 0)
            {
                continue;
            }
            scored.Add((section, score, matched == terms.Count));
        }
        return scored
            .OrderByDescending(item => item.AllWords)
            .ThenByDescending(item => item.Score)
            .ThenBy(item => item.Section.Page.Id == "index" ? "" : item.Section.Page.Id, StringComparer.Ordinal)
            .ThenBy(item => item.Section.Heading.Line)
            .Take(limit)
            .Select(item => new DocSearchHit(
                item.Section.Page.Id,
                item.Section.Page.Title,
                item.Section.Heading.Text,
                item.Section.Heading.Anchor,
                Snippet(item.Section, terms),
                Math.Round(item.Score, 4),
                item.AllWords))
            .ToList();
    }

    /// <summary>
    /// The tokens of a text: compound identifiers kept whole (<c>[WriteMode]</c>, <c>Refs&lt;T&gt;</c>,
    /// <c>--storage</c>, <c>ARN0012</c>) plus their word parts, so identifiers and ordinary words both match.
    /// </summary>
    public static IReadOnlyList<string> Tokens(string text)
    {
        var tokens = new List<string>();
        foreach (Match compound in Compound().Matches(text))
        {
            var raw = compound.Value;
            tokens.Add(raw.ToLowerInvariant());
            foreach (Match word in Word().Matches(raw))
            {
                AddWord(tokens, word.Value);
            }
        }
        return tokens;
    }

    private static void AddWord(List<string> tokens, string word)
    {
        tokens.Add(word.ToLowerInvariant());
        if (word.Length < 2)
        {
            return;
        }
        var start = 0;
        for (var i = 1; i < word.Length; i++)
        {
            if (!char.IsUpper(word[i]))
            {
                continue;
            }
            var boundary = char.IsLower(word[i - 1])
                || (char.IsUpper(word[i - 1]) && i + 1 < word.Length && char.IsLower(word[i + 1]));
            if (boundary)
            {
                if (i > start)
                {
                    tokens.Add(word[start..i].ToLowerInvariant());
                }
                start = i;
            }
        }
        if (start > 0)
        {
            tokens.Add(word[start..].ToLowerInvariant());
        }
    }

    private static int Count(IReadOnlyList<string> tokens, string term)
    {
        var count = 0;
        for (var i = 0; i < tokens.Count; i++)
        {
            if (string.Equals(tokens[i], term, StringComparison.Ordinal))
            {
                count++;
            }
        }
        return count;
    }

    private static string Snippet(DocSection section, IReadOnlyList<string> terms)
    {
        var plain = DocMarkdown.PlainBlock(section.Body.Split('\n'));
        var at = -1;
        foreach (var term in terms)
        {
            var found = plain.IndexOf(term, StringComparison.OrdinalIgnoreCase);
            if (found >= 0 && (at < 0 || found < at))
            {
                at = found;
            }
        }
        if (at < 0)
        {
            var heading = section.Heading.Text;
            if (heading.Length > 0)
            {
                plain = plain.Length == 0 ? heading : $"{heading}: {plain}";
            }
            if (plain.Length == 0)
            {
                plain = section.Page.Title;
            }
            at = 0;
        }
        const int max = 240;
        if (plain.Length <= max)
        {
            return plain;
        }
        var start = Math.Max(0, at - 80);
        var end = Math.Min(plain.Length, start + max);
        if (end - start < max)
        {
            start = Math.Max(0, end - max);
        }
        if (start > 0)
        {
            var space = plain.IndexOf(' ', start);
            if (space >= 0 && space < at)
            {
                start = space + 1;
            }
        }
        if (end < plain.Length)
        {
            var space = plain.LastIndexOf(' ', end);
            if (space > at)
            {
                end = space;
            }
        }
        var text = plain[start..end].Trim();
        return (start > 0 ? "…" : "") + text + (end < plain.Length ? "…" : "");
    }

    [GeneratedRegex(@"(?:--?|@)?[A-Za-z0-9_]+(?:[._:\/#@$+\-][A-Za-z0-9_]+)*(?:<[A-Za-z0-9_, ]{1,40}>)?")]
    private static partial Regex Compound();

    [GeneratedRegex(@"[A-Za-z0-9_]+")]
    private static partial Regex Word();
}
