using System.Globalization;
using System.Text;
using Aronia.Query;

namespace Aronia.Sqlite;

/// <summary>
/// A search's text as what to look for, read as Postgres's <c>websearch_to_tsquery</c> reads it: words (all of them),
/// <c>"phrases"</c>, <c>or</c>, and <c>-</c> for what a document must not have; anything else only separates words. Stop words are
/// left out, except inside a phrase. From it come the FTS5 expression, the rank and a snippet.
/// <para>
/// A language Postgres stems and this doesn't (any but English) has a rule of its own instead: a word of four letters or more
/// also finds the words it begins, so "sykkel" finds "sykkelen". A word in quotes, or after a <c>-</c>, is meant as written.
/// </para>
/// </summary>
internal sealed class SearchTerms
{
    private const int ShortestBeginning = 4;

    /// <summary>The most places of one term that count in a document's rank, as in a Postgres search vector.</summary>
    private const int MaxPlaces = 256;

    /// <summary>One thing looked for: a word or a phrase as the index has it, and whether longer words it begins count.</summary>
    private sealed record Term(string[] Words, bool Begins)
    {
        public string Key { get; } = string.Join(' ', Words) + (Begins ? "*" : "");
    }

    /// <summary>One side of an <c>or</c>: every term of <paramref name="All"/> and none of <paramref name="None"/> (both index <see cref="_terms"/>).</summary>
    private sealed record Group(List<int> All, List<int> None);

    private readonly string _config;
    private readonly List<Term> _terms = [];
    private readonly List<Group> _groups = [];
    private readonly Term? _beginning;

    /// <param name="config">The locale's text-search configuration.</param>
    /// <param name="text">The text, in web-search syntax.</param>
    /// <param name="beginning">Search as you type: a last word that also finds the words it begins, matched as written.</param>
    public SearchTerms(string config, string text, string? beginning = null)
    {
        _config = config;
        _beginning = beginning is null ? null : new Term([beginning.ToLowerInvariant()], true);
        Parse(text);
    }

    /// <summary>Whether nothing was asked for (only stop words or punctuation): that finds nothing.</summary>
    public bool IsEmpty => _groups.Count == 0 && _beginning is null;

    private void Parse(string text)
    {
        var group = new Group([], []);
        var not = false;
        void Operand(string value, bool quoted)
        {
            var words = SearchText.Words(value).Select(w => SearchText.Term(_config, value[w.Start..w.End])).ToArray();
            if (words.Any(w => !SearchText.IsStopWord(_config, w)))
            {
                var begins = !quoted && !not && words is [{ Length: >= ShortestBeginning } word] && _config is not (SearchText.English or SearchText.Simple) && !word.Any(char.IsDigit);
                var term = new Term(words, begins);
                var index = _terms.FindIndex(t => t.Key == term.Key);
                if (index < 0)
                {
                    index = _terms.Count;
                    _terms.Add(term);
                }
                var side = not ? group.None : group.All;
                if (!side.Contains(index))
                {
                    side.Add(index);
                }
            }
            not = false;
        }
        void EndGroup()
        {
            if (group.All.Count + group.None.Count > 0)
            {
                _groups.Add(group);
            }
            group = new Group([], []);
        }
        // Whether an operand came since the start or the last operator: only then is an "or" an operator.
        var operand = false;
        for (var i = 0; i < text.Length;)
        {
            if (operand && IsOr(text, i))
            {
                EndGroup();
                (operand, i) = (false, i + 2);
            }
            else if (text[i] == '"')
            {
                var end = text.IndexOf('"', i + 1) is >= 0 and var at ? at : text.Length;
                Operand(text[(i + 1)..end], quoted: true);
                (operand, i) = (true, Math.Min(end + 1, text.Length));
            }
            else if (text[i] == '-')
            {
                (not, operand, i) = (!not, false, i + 1);
            }
            else if (char.IsWhiteSpace(text[i]) || "!&|()".Contains(text[i], StringComparison.Ordinal))
            {
                i++;
            }
            else
            {
                var end = i;
                while (end < text.Length && !char.IsWhiteSpace(text[end]) && !"!&|()\"".Contains(text[end], StringComparison.Ordinal))
                {
                    end++;
                }
                Operand(text[i..end], quoted: false);
                (operand, i) = (true, end);
            }
        }
        EndGroup();
    }

    private static bool IsOr(string text, int at) =>
        (at == 0 || !char.IsLetterOrDigit(text[at - 1])) && string.Compare(text, at, "or", 0, 2, StringComparison.OrdinalIgnoreCase) == 0
        && at + 2 < text.Length && text[at + 2] is not ('-' or '_') && !char.IsLetterOrDigit(text[at + 2]) && !string.IsNullOrWhiteSpace(text[(at + 2)..]);

    /// <summary>
    /// The condition that a search document (its id <paramref name="id"/>) matches, by its FTS5 index. Every word is a quoted
    /// string in the expression, so nothing a visitor writes is FTS5's own syntax.
    /// </summary>
    /// <param name="id">The column with the document's id.</param>
    /// <param name="index">The FTS5 table.</param>
    /// <param name="param">Makes a parameter of a text.</param>
    public string Where(string id, string index, Func<string, string> param)
    {
        // FTS5 has no "not" but after something found: what only must not be there is a condition of its own.
        var found = new List<string>();
        var conditions = new List<string>();
        foreach (var group in _groups.DefaultIfEmpty(new Group([], [])))
        {
            var all = group.All.Select(t => Expression(_terms[t], "tsv")).ToList();
            if (_beginning is not null)
            {
                // Only English has its words as written beside the stems (SqliteQueryStore.IndexSearchDocumentsAsync).
                all.Add(Expression(_beginning, _config == SearchText.English ? "words" : "tsv"));
            }
            var none = string.Join(" OR ", group.None.Select(t => Expression(_terms[t], "tsv")));
            if (all.Count == 0)
            {
                conditions.Add($"{id} NOT IN (SELECT rowid FROM {index} WHERE {index} MATCH {param(none)})");
            }
            else
            {
                found.Add($"(({string.Join(" AND ", all)}){(none.Length == 0 ? "" : $" NOT ({none})")})");
            }
        }
        if (found.Count > 0)
        {
            conditions.Add($"{id} IN (SELECT rowid FROM {index} WHERE {index} MATCH {param(string.Join(" OR ", found))})");
        }
        return "(" + string.Join(" OR ", conditions) + ")";
    }

    private static string Expression(Term term, string column) => $"{column} : \"{string.Join(' ', term.Words)}\"{(term.Begins ? " *" : "")}";

    /// <summary>
    /// How well a document's vectors match, or null when they don't: Postgres's <c>ts_rank_cd</c>, so the order is the same, and
    /// a rank says nothing of the other documents (FTS5's own <c>bm25</c> counts those the reader may not see). Each shortest
    /// stretch of the document that has all of the terms adds to it: more for a title, less the more other words are in it.
    /// </summary>
    /// <param name="vector">The document's words in the locale's configuration.</param>
    /// <param name="written">Its words as written, where they differ; only read for a word being typed.</param>
    public float? Rank(string vector, string? written)
    {
        var rank = 0f;
        if (_groups.Count > 0)
        {
            var places = Find(vector, _terms);
            var present = new bool[_terms.Count];
            foreach (var place in places)
            {
                present[place.Term] = true;
            }
            if (!_groups.Any(g => g.All.TrueForAll(t => present[t]) && !g.None.Exists(t => present[t])))
            {
                return null;
            }
            rank = Covers(places, [.. _groups.Where(g => g.All.Count > 0).Select(g => g.All)]);
        }
        else if (_beginning is null)
        {
            return null;
        }
        if (_beginning is not null)
        {
            var places = Find(written ?? vector, [_beginning]);
            if (places.Count == 0)
            {
                return null;
            }
            rank += Covers(places, [[0]]);
        }
        return rank;
    }

    /// <summary>Where a term is in a document: its first word's position, how many words it has, and the weight there (0 for A).</summary>
    private readonly record struct Place(int Term, int Position, int Length, int Weight);

    private static List<Place> Find(string vector, List<Term> terms)
    {
        var first = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var begins = new List<int>();
        for (var t = 0; t < terms.Count; t++)
        {
            if (terms[t].Begins)
            {
                begins.Add(t);
            }
            else if (first.TryGetValue(terms[t].Words[0], out var same))
            {
                same.Add(t);
            }
            else
            {
                first[terms[t].Words[0]] = [t];
            }
        }
        var places = new List<Place>();
        var counts = new int[terms.Count];
        var lookup = first.GetAlternateLookup<ReadOnlySpan<char>>();
        var (position, weight) = (0, 0);
        for (var i = 0; i < vector.Length;)
        {
            if (vector[i] is ' ' or '\n')
            {
                i++;
                continue;
            }
            if (SearchText.Weights.IndexOf(vector[i], StringComparison.Ordinal) is >= 0 and var mark)
            {
                (weight, i) = (mark, i + 1);
                continue;
            }
            var rest = vector.AsSpan(i);
            var length = rest.IndexOf(' ');
            var word = rest[..length];
            if (lookup.TryGetValue(word, out var candidates))
            {
                foreach (var t in candidates)
                {
                    if (counts[t] < MaxPlaces && Follow(rest[length..], terms[t].Words))
                    {
                        counts[t]++;
                        places.Add(new Place(t, position, terms[t].Words.Length, weight));
                    }
                }
            }
            foreach (var t in begins)
            {
                if (counts[t] < MaxPlaces && word.StartsWith(terms[t].Words[0], StringComparison.Ordinal))
                {
                    counts[t]++;
                    places.Add(new Place(t, position, 1, weight));
                }
            }
            position++;
            i += length;
        }
        return places;
    }

    /// <summary>Whether a phrase's other words come next, also on the next line.</summary>
    private static bool Follow(ReadOnlySpan<char> rest, string[] words)
    {
        for (var w = 1; w < words.Length; w++)
        {
            rest = rest.TrimStart(" \n" + SearchText.Weights);
            if (!rest.StartsWith(words[w], StringComparison.Ordinal) || rest[words[w].Length] != ' ')
            {
                return false;
            }
            rest = rest[words[w].Length..];
        }
        return true;
    }

    private static readonly double[] WeightCosts = [1 / 1.0, 1 / 0.4, 1 / 0.2, 1 / 0.1];

    private float Covers(List<Place> places, List<List<int>> groups)
    {
        // One pass with two ends: the far one goes on until a group has all its terms, then the near one as far as it still has.
        var counted = new int[places.Count == 0 ? 0 : places.Max(p => p.Term) + 1];
        bool Satisfied() => groups.Exists(g => g.TrueForAll(t => t < counted.Length && counted[t] > 0));
        var wanted = groups.SelectMany(g => g).ToHashSet();
        places = [.. places.Where(p => wanted.Contains(p.Term))];
        var (rank, near) = (0.0, 0);
        for (var far = 0; far < places.Count; far++)
        {
            counted[places[far].Term]++;
            if (!Satisfied())
            {
                continue;
            }
            for (; ; near++)
            {
                counted[places[near].Term]--;
                if (!Satisfied())
                {
                    break;
                }
            }
            var (words, cost, last) = (0, 0.0, 0);
            for (var i = near; i <= far; i++)
            {
                words += places[i].Length;
                cost += places[i].Length * WeightCosts[places[i].Weight];
                last = Math.Max(last, places[i].Position + places[i].Length - 1);
            }
            var others = last - places[near].Position - (words - 1);
            rank += words / cost / (1 + (others < 0 ? (words - 1) / 2 : others));
            near++;
        }
        return (float)rank;
    }

    /// <summary>
    /// An excerpt of a text with the words found in it marked (<see cref="SearchSnippets"/>): at most two stretches of it, those with
    /// the most different terms, in the order of the text; its opening words when nothing is found.
    /// </summary>
    public string Excerpt(string text, int maxWords, int minWords)
    {
        var words = SearchText.Words(text).ToList();
        if (words.Count == 0)
        {
            return text;
        }
        var typed = _beginning?.Words[0];
        // The forms of the words the one being typed begins are marked too, as Postgres does.
        var forms = typed is null ? [] : words.Select(w => text[w.Start..w.End]).Where(w => w.ToLowerInvariant().StartsWith(typed, StringComparison.Ordinal))
            .Select(w => SearchText.Term(_config, w)).Where(t => !SearchText.IsStopWord(_config, t)).Take(32).ToHashSet(StringComparer.Ordinal);
        var asked = _groups.SelectMany(g => g.All).Distinct().Select(t => _terms[t]).ToList();
        var whole = asked.Where(t => !t.Begins).SelectMany(t => t.Words).Where(w => !SearchText.IsStopWord(_config, w)).Concat(forms).ToHashSet(StringComparer.Ordinal);
        var begins = asked.Where(t => t.Begins).Select(t => t.Words[0]).ToList();
        // What each word of the text was found as.
        var memo = new Dictionary<string, string?>(StringComparer.Ordinal).GetAlternateLookup<ReadOnlySpan<char>>();
        var found = new List<(int Word, string As)>();
        for (var i = 0; i < words.Count; i++)
        {
            var word = text.AsSpan(words[i].Start, words[i].End - words[i].Start);
            if (!memo.TryGetValue(word, out var match))
            {
                var term = SearchText.Term(_config, word.ToString());
                memo[word] = match = whole.Contains(term) ? term : begins.Find(b => term.StartsWith(b, StringComparison.Ordinal));
            }
            if (match is not null)
            {
                found.Add((i, match));
            }
        }
        var stretches = Stretches(found, words.Count, maxWords, minWords);
        var marks = found.Select(f => f.Word).ToHashSet();
        var excerpt = new StringBuilder();
        foreach (var (from, to) in stretches)
        {
            if (excerpt.Length > 0)
            {
                excerpt.Append(SearchSections.FragmentDelimiter);
            }
            // A whole text keeps what stands before its first word and after its last.
            var at = from == 0 ? 0 : words[from].Start;
            for (var i = from; i <= to; i++)
            {
                excerpt.Append(text, at, words[i].Start - at);
                at = words[i].End;
                var word = text.AsSpan(words[i].Start, at - words[i].Start);
                if (marks.Contains(i))
                {
                    excerpt.Append(SearchSnippets.Start).Append(word).Append(SearchSnippets.Stop);
                }
                else
                {
                    excerpt.Append(word);
                }
            }
            excerpt.Append(text, at, (to == words.Count - 1 ? text.Length : at) - at);
        }
        return excerpt.ToString();
    }

    private static List<(int From, int To)> Stretches(List<(int Word, string As)> found, int words, int maxWords, int minWords)
    {
        if (found.Count == 0)
        {
            return [(0, Math.Min(minWords, words) - 1)];
        }
        var chosen = new List<(int From, int To)>();
        while (chosen.Count < 2)
        {
            // From each match not in a stretch yet, how many different terms are within reach.
            (int First, int Last, int Terms) best = (0, 0, 0);
            for (var i = 0; i < found.Count; i++)
            {
                if (chosen.Exists(c => found[i].Word >= c.From && found[i].Word <= c.To))
                {
                    continue;
                }
                var terms = new HashSet<string>(StringComparer.Ordinal);
                var last = i;
                for (var j = i; j < found.Count && found[j].Word - found[i].Word < maxWords && !chosen.Exists(c => found[j].Word >= c.From && found[j].Word <= c.To); j++)
                {
                    if (terms.Add(found[j].As))
                    {
                        last = j;
                    }
                }
                if (terms.Count > best.Terms)
                {
                    best = (found[i].Word, found[last].Word, terms.Count);
                }
            }
            if (best.Terms == 0)
            {
                break;
            }
            // The words around them, as many on each side, without those of the other stretch.
            var room = maxWords - (best.Last - best.First + 1);
            var from = Math.Max(0, best.First - room / 2);
            var to = Math.Min(words - 1, from + maxWords - 1);
            from = Math.Max(0, Math.Min(from, to - maxWords + 1));
            foreach (var c in chosen)
            {
                (from, to) = c.To < best.First ? (Math.Max(from, c.To + 1), to) : (from, Math.Min(to, c.From - 1));
            }
            chosen.Add((from, to));
        }
        return [.. chosen.Order()];
    }
}
