using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Query;

namespace Aronia.Sqlite;

/// <summary>
/// What a search reads of a text: its words, and what each is looked up as in a locale's text-search configuration
/// (<c>locales.fts_config</c>, the names Postgres has). The index, the rank, a snippet's marks, a preview stack's drafts and
/// <c>match</c> all read text here, so they agree; FTS5 only keeps which documents have which words.
/// <para>
/// Words are stemmed as on Postgres (<see cref="WordForms"/>). English stop words are marked, so that only a phrase finds them; in
/// other languages they count like any word. A letter with a diacritic is another letter, as on Postgres: "a" doesn't find
/// "å", nor "cafe" "café".
/// </para>
/// </summary>
internal static class SearchText
{
    /// <summary>
    /// What is indexed for a text, with the stemmers it was made with: when either changes, the indexer builds every search
    /// document again. Count the number up for a change here, or to <see cref="SearchSections"/>' text.
    /// </summary>
    public static string Version { get; } = "5/" + WordForms.Version;

    private const string English = "english";
    public const string Simple = "simple";

    /// <summary>What an English stop word ends with in the index: no letter, so no other word's stem is the same.</summary>
    private const char StopMark = '·';

    private static readonly HashSet<string> StopWords = new(
        ("i me my myself we our ours ourselves you your yours yourself yourselves he him his himself she her hers herself it its itself they them their theirs themselves " +
         "what which who whom this that these those am is are was were be been being have has had having do does did doing a an the and but if or because as until while of at " +
         "by for with about against between into through during before after above below to from up down in out on off over under again further then once here there when where " +
         "why how all any both each few more most other some such no nor not only own same so than too very s t can will just don should now").Split(' '), StringComparer.Ordinal);

    /// <summary>The point inside a number in the index, which takes a <c>.</c> for a space.</summary>
    private const char Point = '·';

    /// <summary>The words of a text: its runs of letters and digits, with the marks that combine with them. Digits with points between them (3.14, 1.2.3) are one word.</summary>
    public static IEnumerable<(int Start, int End)> Words(string text)
    {
        var start = -1;
        for (var i = 0; i < text.Length;)
        {
            if (start < 0 && char.IsAsciiDigit(text[i]) && Number(text, i) is > 0 and var number)
            {
                yield return (i, i + number);
                i += number;
                continue;
            }
            int length, read;
            if (char.IsAscii(text[i]))
            {
                // Most text is ASCII: a letter or digit is one char, anything else ends a word.
                (length, read) = (char.IsAsciiLetterOrDigit(text[i]) ? 1 : 0, 1);
            }
            else
            {
                length = Rune.DecodeFromUtf16(text.AsSpan(i), out var rune, out read) == System.Buffers.OperationStatus.Done && IsOfWord(rune) ? read : 0;
            }
            if (length > 0 && start < 0)
            {
                start = i;
            }
            else if (length == 0 && start >= 0)
            {
                yield return (start, i);
                start = -1;
            }
            i += read;
        }
        if (start >= 0)
        {
            yield return (start, text.Length);
        }
    }

    /// <summary>How long a number with a point is that begins here, or 0.</summary>
    private static int Number(string text, int start)
    {
        var (end, at) = (0, start);
        while (at < text.Length && char.IsAsciiDigit(text[at]))
        {
            while (at < text.Length && char.IsAsciiDigit(text[at]))
            {
                at++;
            }
            end = end == 0 ? -at : at;
            if (at == text.Length || text[at] != '.')
            {
                break;
            }
            at++;
        }
        return end > 0 ? end - start : 0;
    }

    private static bool IsOfWord(Rune rune) => Rune.IsLetterOrDigit(rune)
        || Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark;

    public static bool IsStopWord(string config, string term) => config == English && IsMarked(term);

    /// <summary>Whether a term of a document is a stop word.</summary>
    public static bool IsMarked(ReadOnlySpan<char> term) => term[^1] == StopMark;

    /// <summary>What a word is looked up as.</summary>
    public static string Term(string config, string word)
    {
        var lower = word.ToLowerInvariant();
        return config == English && StopWords.Contains(lower) ? lower + StopMark
            : lower.Any(char.IsDigit) ? lower.Replace('.', Point) : WordForms.Stem(config, lower);
    }

    /// <summary>
    /// A document's words as they are indexed (<c>search_documents.tsv</c>; in the simple configuration, its
    /// <c>words</c>): each weight's text on a line of its own, title first, which begins with its weight as a character
    /// the index passes over (<see cref="Weights"/>).
    /// </summary>
    public static string Vector(SearchDocumentText text, string config) => Vector(text.Weighted, config);

    /// <summary>A document's words per weight, without the parts or snippet text (<see cref="SearchTexts.CollectWeighted"/>).</summary>
    public static string Vector(SearchWeightedText text, string config) => Vector(text.Weighted, config);

    private static string Vector(IReadOnlyList<(string Weight, string Text)> weighted, string config)
    {
        var vector = new StringBuilder();
        var terms = new Dictionary<string, string>(StringComparer.Ordinal).GetAlternateLookup<ReadOnlySpan<char>>();
        void Add(string? body, string weight)
        {
            if (body is null)
            {
                return;
            }
            vector.Append(Weights[weight[0] - 'A']);
            foreach (var (start, end) in Words(body))
            {
                var word = body.AsSpan(start, end - start);
                if (!terms.TryGetValue(word, out var term))
                {
                    terms[word] = term = Term(config, word.ToString());
                }
                vector.Append(term).Append(' ');
            }
            vector.Append('\n');
        }
        foreach (var (weight, body) in weighted)
        {
            Add(body, weight);
        }
        return vector.ToString();
    }

    /// <summary>A document read with the schema's rules, as index words in <paramref name="config"/>.</summary>
    public static string Vector(JsonObject document, SearchRules rules, string type, string config)
    {
        using var parsed = JsonDocument.Parse(document.ToJsonString(), SearchSections.Stored);
        return Vector(SearchTexts.Collect(parsed.RootElement, rules, type), config);
    }

    /// <summary>Compatibility for top-level searchable fields: a document read with rules for <paramref name="fields"/>.</summary>
    public static string Vector(JsonObject document, IReadOnlyList<SearchField> fields, string config)
    {
        using var parsed = JsonDocument.Parse(document.ToJsonString(), SearchSections.Stored);
        return Vector(SearchTexts.Collect(parsed.RootElement, SearchRules.Of("document", [.. fields]), "document"), config);
    }

    /// <summary>How a line of a vector begins, by weight (A, B, C, D).</summary>
    public const string Weights = "*+-.";
}
