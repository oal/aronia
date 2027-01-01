using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace Aronia.Cli.Docs;

/// <summary>One search result: where it is, how well it ranked and what to run to read it.</summary>
internal sealed record DocSearchHit(string Page, string Title, string Section, string Anchor, string Snippet);

/// <summary>A section of a page, as search indexes it: its context and the body under it.</summary>
internal sealed class DocSection
{
    public required DocPage Page { get; init; }
    public required DocHeading Heading { get; init; }
    public required string Body { get; init; }
    public required IReadOnlyList<string> TitleTokens { get; init; }
    public required IReadOnlyList<string> SummaryTokens { get; init; }
    public required IReadOnlyList<string> HeadingTokens { get; init; }
    public required IReadOnlyList<string> AncestorTokens { get; init; }
    public required IReadOnlyList<string> BodyTokens { get; init; }
    public required IReadOnlyList<string> CodeTokens { get; init; }
    public required bool IsPageTop { get; init; }
    public required bool IsLinkList { get; init; }
    public required bool PageIsLinkList { get; init; }
}

/// <summary>
/// A small in-memory BM25-like search over the docs snapshot's sections. A section's context (page title,
/// summary, its heading and ancestor headings) counts toward which words it matches; body matches rank within
/// that. Identifiers are exact when they match, falling back to their word parts when they match nothing;
/// plurals fold, question words are dropped when something else remains, and pages that are mostly link lists
/// rank below the pages they point to.
/// </summary>
internal static partial class DocSearch
{
    private const double K1 = 1.2;
    private const double B = 0.75;
    private const double TitleWeight = 10.0;
    private const double SummaryWeight = 6.0;
    private const double HeadingWeight = 8.0;
    private const double AncestorWeight = 4.0;
    private const double IdentifierBoost = 2.0;
    private const double ContextBonus = 1.0;
    private const double BodyWeight = 1.5;
    private const double PhraseBonus = 4.0;
    private const double LinkListPagePenalty = 0.2;
    private const double LinkListSectionPenalty = 0.5;
    private const int ResultsPerPage = 2;
    private const int PageLinkListBullets = 4;
    private const int PageLinkListPercent = 8;
    private const int SectionLinkListBullets = 2;
    private const int SectionLinkListPercent = 60;

    private readonly record struct Term(string Key, bool Identifier);

    private sealed record Index(IReadOnlyList<DocSection> Sections, double AverageBodyLength);

    private sealed record Scored(DocSection Section, double Score, int Matched);

    private sealed record PageScored(DocPage Page, IReadOnlyList<Scored> Sections, int Matched, double Score, bool IsLinkList);

    private static readonly ConditionalWeakTable<DocLibrary, Index> Indexes = new();

    private static readonly HashSet<string> QuestionWords = new(StringComparer.Ordinal)
    {
        "a", "about", "all", "an", "and", "any", "are", "as", "at", "be", "been", "being", "but", "by",
        "can", "could", "did", "do", "does", "for", "from", "had", "has", "have", "here", "how", "i", "if",
        "in", "into", "is", "it", "its", "just", "me", "more", "most", "my", "no", "not", "of", "on", "or",
        "our", "over", "should", "so", "some", "than", "that", "the", "their", "them", "then", "there",
        "these", "they", "this", "those", "to", "under", "very", "was", "we", "were", "what", "when",
        "where", "which", "who", "why", "will", "with", "would", "you", "your",
    };

    /// <summary>All sections of a library, one per heading, in page and heading order.</summary>
    public static IReadOnlyList<DocSection> Sections(DocLibrary library)
    {
        var sections = new List<DocSection>();
        foreach (var page in library.Pages)
        {
            var headings = page.Parsed.Headings;
            var pageStats = DocMarkdown.LinkStatsOf(page.Parsed.Lines);
            var pageIsLinkList = pageStats.MostlyLinks(PageLinkListBullets, PageLinkListPercent);
            var titleTokens = IndexTokens(page.Title);
            var summaryTokens = IndexTokens(page.Summary);
            var title = page.Title;
            var ancestors = new List<DocHeading>();
            for (var i = 0; i < headings.Count; i++)
            {
                var heading = headings[i];
                while (ancestors.Count > 0 && ancestors[^1].Level >= heading.Level)
                {
                    ancestors.RemoveAt(ancestors.Count - 1);
                }
                var ancestorText = string.Join(" ", ancestors
                    .Where(ancestor => !(ancestor.Level == 1 && string.Equals(ancestor.Text, title, StringComparison.Ordinal)))
                    .Select(ancestor => ancestor.Text));
                var ancestorTokens = IndexTokens(ancestorText);
                var end = i + 1 < headings.Count ? headings[i + 1].Line : page.Parsed.Lines.Count;
                var bodyLines = page.Parsed.Lines.Skip(heading.Line + 1).Take(Math.Max(0, end - heading.Line - 1)).ToList();
                var body = string.Join("\n", bodyLines);
                var bodyStats = DocMarkdown.LinkStatsOf(bodyLines);
                var (prose, code) = DocMarkdown.SplitFences(bodyLines);
                sections.Add(new DocSection
                {
                    Page = page,
                    Heading = heading,
                    Body = body,
                    TitleTokens = titleTokens,
                    SummaryTokens = summaryTokens,
                    HeadingTokens = IndexTokens(heading.Text),
                    AncestorTokens = ancestorTokens,
                    BodyTokens = IndexTokens(DocMarkdown.LinkLabels(prose)),
                    CodeTokens = IndexTokens(code),
                    IsPageTop = i == 0,
                    IsLinkList = bodyStats.MostlyLinks(SectionLinkListBullets, SectionLinkListPercent),
                    PageIsLinkList = pageIsLinkList,
                });

                ancestors.Add(heading);
            }
        }
        return sections;
    }

    private static Index IndexOf(DocLibrary library) => Indexes.GetValue(library, lib =>
    {
        var sections = Sections(lib);
        var average = sections.Count == 0 ? 1.0 : Math.Max(1.0, sections.Average(section => section.BodyTokens.Count));
        return new Index(sections, average);
    });

    /// <summary>The query's effective terms: question words dropped unless nothing else is left, plurals folded.</summary>
    public static IReadOnlyList<string> QueryTerms(IReadOnlyList<string> words) => Terms(words).Select(term => term.Key).ToList();

    private static IReadOnlyList<Term> Terms(IReadOnlyList<string> words)
    {
        var all = QueryTokens(string.Join(" ", words)).DistinctBy(term => term.Key).ToList();
        var kept = all.Where(term => term.Identifier || !QuestionWords.Contains(term.Key)).ToList();
        return kept.Count > 0 ? kept : all;
    }

    /// <summary>The ranked results for a query, at most <paramref name="limit"/>.</summary>
    public static IReadOnlyList<DocSearchHit> Search(DocLibrary library, IReadOnlyList<string> words, int limit)
    {
        var terms = Terms(words);
        if (terms.Count == 0 || limit <= 0)
        {
            return [];
        }
        var index = IndexOf(library);
        var sections = index.Sections;
        var frequencies = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var term in terms)
        {
            frequencies[term.Key] = DocumentFrequency(sections, term);
        }
        if (terms.Any(term => term.Identifier && frequencies[term.Key] == 0))
        {
            // An identifier that matches nothing falls back to its word parts, including the joined form, so
            // ordinary hyphenated words and configuration sections still find their pages. Exact identifiers stay exact.
            var expanded = new List<Term>();
            foreach (var term in terms)
            {
                if (term.Identifier && frequencies[term.Key] == 0)
                {
                    foreach (var part in FallbackTerms(term.Key))
                    {
                        if (expanded.Any(existing => string.Equals(existing.Key, part, StringComparison.Ordinal)))
                        {
                            continue;
                        }
                        var fallback = new Term(part, false);
                        expanded.Add(fallback);
                        frequencies.TryAdd(part, DocumentFrequency(sections, fallback));
                    }
                    continue;
                }
                if (!expanded.Any(existing => string.Equals(existing.Key, term.Key, StringComparison.Ordinal)))
                {
                    expanded.Add(term);
                }
            }
            terms = expanded;
        }
        var scored = new List<Scored>();
        foreach (var section in sections)
        {
            double score = 0;
            var matched = 0;
            foreach (var term in terms)
            {
                var title = Count(section.TitleTokens, term.Key);
                var summary = Count(section.SummaryTokens, term.Key);
                var heading = Count(section.HeadingTokens, term.Key);
                var ancestor = Count(section.AncestorTokens, term.Key);
                var body = Count(section.BodyTokens, term.Key) + (term.Identifier ? Count(section.CodeTokens, term.Key) : 0);
                if (title + summary + heading + ancestor + body == 0)
                {
                    continue;
                }
                matched++;
                var df = frequencies[term.Key];
                var idf = Math.Log(1.0 + (sections.Count - df + 0.5) / (df + 0.5));
                double termScore = 0;
                var contextFrequency = TitleWeight * title + SummaryWeight * summary + HeadingWeight * heading + AncestorWeight * ancestor;
                if (contextFrequency > 0)
                {
                    // Context is short and deliberate: it scores without being diluted by a long section body.
                    termScore += idf * (ContextBonus + contextFrequency);
                }
                if (body > 0)
                {
                    termScore += idf * BodyWeight * (body * (K1 + 1.0))
                        / (body + K1 * (1.0 - B + B * (section.BodyTokens.Count + (term.Identifier ? section.CodeTokens.Count : 0)) / index.AverageBodyLength));
                }
                if (term.Identifier)
                {
                    termScore *= IdentifierBoost;
                }
                score += termScore;
            }
            if (matched == 0)
            {
                continue;
            }
            if (terms.Count > 1 && PhraseMatches(section, terms))
            {
                score += PhraseBonus;
            }
            if (section.PageIsLinkList)
            {
                score *= LinkListPagePenalty;
            }
            if (section.IsLinkList)
            {
                score *= LinkListSectionPenalty;
            }
            scored.Add(new Scored(section, score, matched));
        }

        var pageScored = scored
            .GroupBy(item => item.Section.Page.Id, StringComparer.Ordinal)
            .Select(group =>
            {
                var page = group.First().Section.Page;
                var ordered = group
                    .OrderByDescending(item => item.Matched)
                    .ThenByDescending(item => item.Score)
                    .ThenBy(item => item.Section.Heading.Line)
                    .ToList();
                if (PageContextMatchesAtLeastHalf(page, terms))
                {
                    var top = ordered.FirstOrDefault(item => item.Section.IsPageTop);
                    if (top is not null && top.Matched == ordered[0].Matched)
                    {
                        ordered.Remove(top);
                        ordered.Insert(0, top);
                    }
                }
                return new PageScored(page, ordered, ordered.Max(item => item.Matched), ordered.Max(item => item.Score), ordered[0].Section.PageIsLinkList);
            })
            .OrderBy(page => page.IsLinkList)
            .ThenByDescending(page => page.Matched)
            .ThenByDescending(page => page.Score)
            .ThenBy(page => page.Page.Id == "index" ? "" : page.Page.Id, StringComparer.Ordinal)
            .ToList();
        if (pageScored.Count == 0)
        {
            return [];
        }

        // One result per page first, then a second, so a weak second section never pushes another page's
        // best result out. At most two per page, unless fewer pages matched than the caller asked for.
        var rounds = pageScored.Count < limit ? pageScored.Max(page => page.Sections.Count) : ResultsPerPage;
        var hits = new List<DocSearchHit>();
        var termKeys = terms.Select(term => term.Key).ToList();
        for (var round = 0; round < rounds && hits.Count < limit; round++)
        {
            foreach (var page in pageScored)
            {
                if (round >= page.Sections.Count)
                {
                    continue;
                }
                var section = page.Sections[round].Section;
                hits.Add(new DocSearchHit(
                    section.Page.Id,
                    section.Page.Title,
                    section.Heading.Text,
                    section.Heading.Anchor,
                    Snippet(section, termKeys)));
                if (hits.Count >= limit)
                {
                    break;
                }
            }
        }
        return hits;
    }

    private static int DocumentFrequency(IReadOnlyList<DocSection> sections, Term term)
    {
        var frequency = 0;
        foreach (var section in sections)
        {
            if (Count(section.TitleTokens, term.Key) + Count(section.SummaryTokens, term.Key)
                + Count(section.HeadingTokens, term.Key) + Count(section.AncestorTokens, term.Key)
                + Count(section.BodyTokens, term.Key) + (term.Identifier ? Count(section.CodeTokens, term.Key) : 0) > 0)
            {
                frequency++;
            }
        }
        return frequency;
    }

    /// <summary>The word parts of an identifier that matched nothing, with question words dropped when others remain.</summary>
    private static IEnumerable<string> FallbackTerms(string key)
    {
        var parts = Word().Matches(key).Select(match => match.Value).Where(part => part.Length > 0).ToList();
        if (parts.Count == 0)
        {
            yield break;
        }
        var ordinary = parts.Where(part => !QuestionWords.Contains(part)).ToList();
        if (ordinary.Count == 0)
        {
            ordinary = parts;
        }
        foreach (var part in ordinary)
        {
            yield return Normalize(part, identifier: false);
        }
        if (parts.Count > 1)
        {
            yield return Normalize(string.Concat(parts), identifier: false);
        }
    }

    private static bool PhraseMatches(DocSection section, IReadOnlyList<Term> terms)
    {
        var sequence = terms.Select(term => term.Key).ToArray();
        return ContainsSequence(section.TitleTokens, sequence)
            || ContainsSequence(section.SummaryTokens, sequence)
            || ContainsSequence(section.HeadingTokens, sequence)
            || ContainsSequence(section.AncestorTokens, sequence)
            || ContainsSequence(section.BodyTokens, sequence);
    }

    private static bool ContainsSequence(IReadOnlyList<string> tokens, IReadOnlyList<string> sequence)
    {
        if (sequence.Count == 0 || tokens.Count < sequence.Count)
        {
            return false;
        }
        for (var i = 0; i <= tokens.Count - sequence.Count; i++)
        {
            var matched = true;
            for (var j = 0; j < sequence.Count; j++)
            {
                if (!string.Equals(tokens[i + j], sequence[j], StringComparison.Ordinal))
                {
                    matched = false;
                    break;
                }
            }
            if (matched)
            {
                return true;
            }
        }
        return false;
    }

    private static bool PageContextMatchesAtLeastHalf(DocPage page, IReadOnlyList<Term> terms)
    {
        if (terms.Count == 0)
        {
            return false;
        }
        var title = IndexTokens(page.Title);
        var summary = IndexTokens(page.Summary);
        var matched = terms.Count(term => Count(title, term.Key) + Count(summary, term.Key) > 0);
        return matched * 2 >= terms.Count;
    }

    /// <summary>
    /// The tokens of a text: compound identifiers kept whole (<c>[WriteMode]</c>, <c>Refs&lt;T&gt;</c>,
    /// <c>--storage</c>, <c>ARN0012</c>) plus their word parts, so identifiers and ordinary words both match.
    /// Simple plurals fold; compound identifiers are never folded.
    /// </summary>
    private static IReadOnlyList<string> IndexTokens(string text)
    {
        var tokens = new List<string>();
        foreach (Match compound in Compound().Matches(text))
        {
            var raw = compound.Value;
            tokens.Add(Normalize(raw, IsIdentifier(raw)));
            if (raw.Length > 0 && IsIdentifier(raw))
            {
                foreach (Match word in Word().Matches(raw))
                {
                    AddWordParts(tokens, word.Value);
                }
            }
        }
        return tokens;
    }

    private static IReadOnlyList<Term> QueryTokens(string text)
    {
        var terms = new List<Term>();
        foreach (Match compound in Compound().Matches(text))
        {
            var raw = compound.Value;
            var identifier = IsIdentifier(raw);
            terms.Add(new Term(Normalize(raw, identifier), identifier));
        }
        return terms;
    }

    private static bool IsIdentifier(string raw)
    {
        if (raw.Any(ch => !char.IsAsciiLetter(ch)))
        {
            return true;
        }
        return raw.Length > 1 && raw.Skip(1).Any(char.IsUpper);
    }

    private static string Normalize(string raw, bool identifier)
    {
        var lower = raw.ToLowerInvariant();
        return identifier ? lower : FoldPlural(lower);
    }

    private static string FoldPlural(string word)
    {
        if (!word.All(char.IsAsciiLetter))
        {
            return word;
        }
        if (word.Length > 3 && word.EndsWith("ies", StringComparison.Ordinal))
        {
            return word[..^3] + "y";
        }
        if (word.Length > 3 && word.EndsWith("sses", StringComparison.Ordinal))
        {
            return word[..^2];
        }
        if (word.Length > 2 && word.EndsWith("s", StringComparison.Ordinal) && !word.EndsWith("ss", StringComparison.Ordinal)
            && !word.EndsWith("is", StringComparison.Ordinal))
        {
            return word[..^1];
        }
        return word;
    }

    private static void AddWordParts(List<string> tokens, string word)
    {
        tokens.Add(FoldPlural(word.ToLowerInvariant()));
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
                    tokens.Add(FoldPlural(word[start..i].ToLowerInvariant()));
                }
                start = i;
            }
        }
        if (start > 0)
        {
            tokens.Add(FoldPlural(word[start..].ToLowerInvariant()));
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
