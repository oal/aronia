using System.Globalization;
using System.Text;
using Aronia.Query;

namespace Aronia.Sqlite;

/// <summary>
/// A search's text as what to look for, read as Postgres's <c>websearch_to_tsquery</c> reads it: words (all of them),
/// <c>"phrases"</c>, <c>or</c>, and <c>-</c> for what a document must not have; anything else only separates words. Stop words are
/// left out, except inside a phrase. From it come the FTS5 expression, the rank and a snippet.
/// </summary>
internal sealed class SearchTerms
{
    /// <summary>The most places of one word that count in a document's rank, and the last position one has, as in a Postgres search vector.</summary>
    private const int MaxPlaces = 256, LastPosition = 16383;

    /// <summary>One thing looked for: a word or a phrase as the index has it, and whether longer words it begins count.</summary>
    private sealed record Term(string[] Words, bool Begins)
    {
        public string Key { get; } = string.Join(' ', Words) + (Begins ? "*" : "");

        /// <summary>The words as a stored vector has them.</summary>
        public byte[][] Stored { get; } = [.. Words.Select(Encoding.UTF8.GetBytes)];
    }

    /// <summary>One side of an <c>or</c>: every term of <paramref name="All"/> and none of <paramref name="None"/> (both index <see cref="_terms"/>).</summary>
    private sealed record Group(HashSet<int> All, HashSet<int> None);

    private readonly string _config;
    private readonly bool _stopWords;
    private readonly List<Term> _terms = [];
    private readonly List<Group> _groups = [];
    private readonly Term? _beginning;
    private readonly Dictionary<byte[], Asked> _asked = new(StoredWords.Comparer);
    /// <summary>The asked words in a list, for a search with few of them: comparing a word is then cheaper than hashing it.</summary>
    private readonly (byte[] Word, Asked Asked)[]? _few;
    private Dictionary<byte[], int> _begun = new(StoredWords.Comparer);
    private List<Place> _places = [];
    private List<(int Term, int Position)> _begins = [];
    private List<Phrase> _phrases = [];
    private readonly bool[] _present;

    /// <summary>Each word of a text read for a snippet, as this search's configuration turns it into a term; kept across the hits of one search.</summary>
    private readonly Dictionary<string, string> _wordTerms = new(StringComparer.Ordinal);

    /// <summary>The groups each term is in, and whether it must not be there.</summary>
    private readonly List<(int Group, bool Not)>[] _sides;

    /// <param name="config">The locale's text-search configuration.</param>
    /// <param name="text">The text, in web-search syntax.</param>
    /// <param name="beginning">Search as you type: a last word that also finds the words it begins, matched as written.</param>
    /// <param name="stopWords">Keep stop words as ordinary words, so a search of only stop words can match them as written in a title.</param>
    public SearchTerms(string config, string text, string? beginning = null, bool stopWords = false)
    {
        _config = config;
        _stopWords = stopWords;
        _beginning = beginning is null ? null : new Term([beginning.ToLowerInvariant()], true);
        Parse(text);
        var words = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (var t = 0; t < _terms.Count; t++)
        {
            foreach (var word in _terms[t].Words.Distinct(StringComparer.Ordinal).Where(w => !IsStopWord(w)))
            {
                if (!words.TryGetValue(word, out var of))
                {
                    words[word] = of = [];
                }
                of.Add(t);
            }
        }
        foreach (var (word, of) in words)
        {
            _asked[Encoding.UTF8.GetBytes(word)] = new Asked([.. of.Where(t => _terms[t].Words.Length == 1)], [.. of.Where(t => _terms[t].Words.Length > 1)]);
        }
        _few = _asked.Count <= 4 ? [.. _asked.Select(p => (p.Key, p.Value))] : null;
        _present = new bool[_terms.Count];
        _sides = [.. _terms.Select(_ => new List<(int, bool)>())];
        for (var g = 0; g < _groups.Count; g++)
        {
            foreach (var t in _groups[g].All)
            {
                _sides[t].Add((g, false));
            }
            foreach (var t in _groups[g].None)
            {
                _sides[t].Add((g, true));
            }
        }
    }

    /// <summary>Whether nothing was asked for (only stop words or punctuation): that finds nothing.</summary>
    public bool IsEmpty => _groups.Count == 0 && _beginning is null;

    /// <summary>Whether every group of the search has a word to find, and not only words not to have.</summary>
    public bool HasWords => _groups.Count > 0 && _groups.TrueForAll(g => g.All.Count > 0);

    /// <summary>Whether a term is a stop word this search leaves out.</summary>
    private bool IsStopWord(string term) => !_stopWords && SearchText.IsStopWord(_config, term);

    private void Parse(string text)
    {
        var group = new Group([], []);
        var known = new Dictionary<string, int>(StringComparer.Ordinal);
        var not = false;
        void Operand(string value)
        {
            var words = SearchText.Words(value).Select(w => SearchText.Term(_config, value[w.Start..w.End])).ToArray();
            if (words.Any(w => !IsStopWord(w)))
            {
                var term = new Term(words, Begins: false);
                if (!known.TryGetValue(term.Key, out var index))
                {
                    known[term.Key] = index = _terms.Count;
                    _terms.Add(term);
                }
                (not ? group.None : group.All).Add(index);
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
                Operand(text[(i + 1)..end]);
                (operand, i) = (true, Math.Min(end + 1, text.Length));
            }
            else if (text[i] == '-')
            {
                (not, operand, i) = (!not, false, i + 1);
            }
            else if (char.IsWhiteSpace(text[i]) || "!&|():".Contains(text[i], StringComparison.Ordinal))
            {
                i++;
            }
            else
            {
                var end = i;
                while (end < text.Length && !char.IsWhiteSpace(text[end]) && !"!&|():\"".Contains(text[end], StringComparison.Ordinal))
                {
                    end++;
                }
                Operand(text[i..end]);
                (operand, i) = (true, end);
            }
        }
        EndGroup();
    }

    private static bool IsOr(string text, int at) =>
        (at == 0 || !char.IsLetterOrDigit(text[at - 1])) && string.Compare(text, at, "or", 0, 2, StringComparison.OrdinalIgnoreCase) == 0
        && at + 2 < text.Length && text[at + 2] is not ('-' or '_') && !char.IsLetterOrDigit(text[at + 2]) && !string.IsNullOrWhiteSpace(text[(at + 2)..]);

    /// <summary>Whether something is asked not to be there.</summary>
    public bool Excludes => _groups.Exists(g => g.None.Count > 0);

    /// <summary>
    /// The condition that a search document (its id <paramref name="id"/>) matches, by its FTS5 index. Every word is a quoted
    /// string in the expression, so nothing a visitor writes is FTS5's own syntax.
    /// </summary>
    /// <param name="id">The column with the document's id.</param>
    /// <param name="index">The FTS5 table.</param>
    /// <param name="param">Makes a parameter of a text.</param>
    /// <param name="column">The column of the index a word is looked for in.</param>
    public string Where(string id, string index, Func<string, string> param, string column = "tsv")
    {
        // FTS5 has no "not" but after something found: what only must not be there is a condition of its own.
        var found = new List<string>();
        var conditions = new List<string>();
        foreach (var group in _groups.DefaultIfEmpty(new Group([], [])))
        {
            var all = group.All.Select(t => Expression(_terms[t], column)).ToList();
            if (_beginning is not null)
            {
                // A language with stems has its words as written beside them (SearchSql.Index).
                all.Add(Expression(_beginning, WordForms.Has(_config) ? "words" : "tsv"));
            }
            var none = string.Join(" OR ", group.None.Select(t => Expression(_terms[t], column)));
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
    /// stretch of the document that has what is asked for adds to it: more for a title, less the more other words are in it.
    /// </summary>
    /// <param name="vector">The document's words in the locale's configuration.</param>
    /// <param name="written">Its words as written, where they differ; only read for a word being typed.</param>
    public float? Rank(string vector, string? written)
    {
        var bytes = Encoding.UTF8.GetBytes(vector);
        return written is null ? Rank(bytes) : Rank(bytes, Encoding.UTF8.GetBytes(written));
    }

    /// <summary>As <see cref="Rank(string, string?)"/>, from UTF-8 as stored, with no separate words as written.</summary>
    public float? Rank(ReadOnlySpan<byte> vector) => Rank(vector, vector);

    /// <summary>
    /// The rank of a title alone, divided by its number of words: Postgres's <c>ts_rank_cd(title_words, query, 2)</c>.
    /// Null when the title doesn't match.
    /// </summary>
    public float? TitleRank(ReadOnlySpan<byte> title)
    {
        if (Rank(title) is not { } rank)
        {
            return null;
        }
        var words = 0;
        var reader = new Reader(title);
        while (reader.Read())
        {
            words++;
        }
        return words == 0 ? 0 : rank / words;
    }

    /// <summary>
    /// As <see cref="Rank(string, string?)"/>, from UTF-8 as stored. <paramref name="written"/> is the words as written where
    /// they differ; a caller with no separate form passes <paramref name="vector"/> or uses the one-argument overload.
    /// </summary>
    public float? Rank(ReadOnlySpan<byte> vector, ReadOnlySpan<byte> written)
    {
        var rank = 0f;
        if (_groups.Count > 0)
        {
            var (places, phrases, present) = Find(vector);
            if (!_groups.Exists(g => g.All.All(t => present[t]) && !g.None.Any(t => present[t])))
            {
                return null;
            }
            rank = new Covers(_groups, _sides, places, phrases).Rank();
        }
        else if (_beginning is null)
        {
            return null;
        }
        if (_beginning is not null)
        {
            if (Begun(written, _beginning.Stored[0]) is not { } begun)
            {
                return null;
            }
            rank += begun;
        }
        return rank;
    }

    /// <summary>Lets go of scratch grown large by one document, for a search kept across many rows (<see cref="SearchSql.Matches"/>).</summary>
    internal void ReleaseLargeScratch()
    {
        const int Max = 256;
        if (_places.Capacity > Max)
        {
            _places = [];
        }
        if (_begins.Capacity > Max)
        {
            _begins = [];
        }
        if (_phrases.Capacity > Max)
        {
            _phrases = [];
        }
        if (_begun.Count > Max)
        {
            _begun = new(StoredWords.Comparer);
        }
    }

    /// <summary>Where a word asked for is: its position, the weight there (0 for A), and which terms are that word alone.</summary>
    private readonly record struct Place(int Position, int Weight, int[] Terms);

    /// <summary>Where a phrase is: the first and the last of its places.</summary>
    private readonly record struct Phrase(int Term, int First, int Last);

    /// <summary>A word asked for, as a document is read: the terms it is, the phrases it is in, and how often it came.</summary>
    private sealed class Asked(int[] alone, int[] phrases)
    {
        public int[] Alone => alone;

        public int[] Phrases => phrases;

        public int Count { get; set; }

        public int Last { get; set; } = -1;
    }

    /// <summary>The words of a vector with their positions and weights.</summary>
    private ref struct Reader(ReadOnlySpan<byte> vector)
    {
        private readonly ReadOnlySpan<byte> _vector = vector;
        private int _at;
        private int _kept = -1;

        public ReadOnlySpan<byte> Word { get; private set; }

        /// <summary>What comes after the word.</summary>
        public readonly ReadOnlySpan<byte> Rest => _vector[_at..];

        public int Position { get; private set; } = -1;

        public int Weight { get; private set; }

        public bool Read()
        {
            while (_at < _vector.Length)
            {
                switch (_vector[_at])
                {
                    case (byte)' ':
                        _at++;
                        continue;
                    case (byte)'\n':
                        // Postgres counts the next text's positions from the last word it kept of this one.
                        Position = _kept;
                        _at++;
                        continue;
                    case (byte)'*':
                        Weight = 0;
                        _at++;
                        continue;
                    case (byte)'+':
                        Weight = 1;
                        _at++;
                        continue;
                    case (byte)'-':
                        Weight = 2;
                        _at++;
                        continue;
                    case (byte)'.':
                        Weight = 3;
                        _at++;
                        continue;
                }
                var length = _vector[_at..].IndexOf((byte)' ');
                if (length < 0)
                {
                    length = _vector.Length - _at;
                }
                Word = _vector.Slice(_at, length);
                _at += length;
                Position++;
                if (!Word.EndsWith("·"u8))
                {
                    _kept = Position;
                }
                return true;
            }
            return false;
        }
    }

    private (List<Place> Places, List<Phrase> Phrases, bool[] Present) Find(ReadOnlySpan<byte> vector)
    {
        foreach (var word in _asked.Values)
        {
            word.Count = 0;
            word.Last = -1;
        }
        var lookup = _asked.GetAlternateLookup<ReadOnlySpan<byte>>();
        var (places, begins, present, phrases) = (_places, _begins, _present, _phrases);
        places.Clear();
        begins.Clear();
        Array.Clear(present);
        phrases.Clear();
        var reader = new Reader(vector);
        while (reader.Read())
        {
            Asked? word = null;
            if (_few is { } few)
            {
                foreach (var (candidate, asked) in few)
                {
                    if (reader.Word.SequenceEqual(candidate))
                    {
                        word = asked;
                        break;
                    }
                }
            }
            else if (lookup.TryGetValue(reader.Word, out var found))
            {
                word = found;
            }
            if (word is null)
            {
                continue;
            }
            var position = Math.Min(reader.Position, LastPosition);
            if (word.Count < MaxPlaces && word.Last != position)
            {
                (word.Count, word.Last) = (word.Count + 1, position);
                places.Add(new Place(position, reader.Weight, word.Alone));
            }
            foreach (var t in word.Alone)
            {
                present[t] = true;
            }
            foreach (var t in word.Phrases)
            {
                // Read from its first word that isn't a stop word; those before it are looked for backwards.
                var words = _terms[t].Stored;
                var first = FirstWord(_terms[t].Words);
                if (reader.Word.SequenceEqual(words[first]) && reader.Position >= first && Follow(reader.Rest, words.AsSpan(first + 1))
                    && (first == 0 || Precede(vector[..(vector.Length - reader.Rest.Length - reader.Word.Length)], words.AsSpan(0, first))))
                {
                    present[t] = true;
                    if (begins.Count < MaxPlaces * _terms.Count)
                    {
                        begins.Add((t, reader.Position));
                    }
                }
            }
        }
        foreach (var (term, position) in begins)
        {
            // A phrase counts where each of its words has a place that counts.
            var words = _terms[term].Words;
            var (start, first, last) = (FirstWord(words), -1, -1);
            for (var w = start; w < words.Length; w++)
            {
                if (IsStopWord(words[w]))
                {
                    continue;
                }
                var at = position + w - start;
                var place = at > LastPosition ? -1 : places.BinarySearch(new Place(at, 0, []), ByPosition);
                if (place < 0)
                {
                    first = -1;
                    break;
                }
                (first, last) = (first < 0 ? place : first, place);
            }
            if (first >= 0)
            {
                phrases.Add(new Phrase(term, first, last));
            }
        }
        return (places, phrases, present);
    }

    private static readonly Comparer<Place> ByPosition = Comparer<Place>.Create((a, b) => a.Position.CompareTo(b.Position));

    private int FirstWord(string[] words) => Array.FindIndex(words, w => !IsStopWord(w));

    /// <summary>Whether a phrase's other words come next, also on the next line.</summary>
    private static bool Follow(ReadOnlySpan<byte> rest, ReadOnlySpan<byte[]> words)
    {
        foreach (var word in words)
        {
            rest = rest.TrimStart(Between);
            if (!rest.StartsWith(word) || rest[word.Length] != ' ')
            {
                return false;
            }
            rest = rest[word.Length..];
        }
        return true;
    }

    /// <summary>Whether a phrase's words end what comes before one of them.</summary>
    private static bool Precede(ReadOnlySpan<byte> before, ReadOnlySpan<byte[]> words)
    {
        for (var w = words.Length - 1; w >= 0; w--)
        {
            before = before.TrimEnd(Between);
            if (!before.EndsWith(words[w]) || !(before.Length == words[w].Length || Between.Contains(before[^(words[w].Length + 1)])))
            {
                return false;
            }
            before = before[..^words[w].Length];
        }
        return true;
    }

    private static ReadOnlySpan<byte> Marks => "*+-."u8;

    private static ReadOnlySpan<byte> Between => " \n*+-."u8;

    /// <summary>The rank of the words a typed one begins: each place is a stretch of its own. Null when there is none.</summary>
    private float? Begun(ReadOnlySpan<byte> vector, byte[] beginning)
    {
        var (rank, found) = (0.0, false);
        _begun.Clear();
        var counts = _begun.GetAlternateLookup<ReadOnlySpan<byte>>();
        if (beginning.Length == 0)
        {
            var all = new Reader(vector);
            while (all.Read())
            {
                found = true;
                var count = counts.TryGetValue(all.Word, out var seen) ? seen : 0;
                if (count < MaxPlaces)
                {
                    counts[all.Word] = count + 1;
                    rank += 1 / Costs[all.Weight];
                }
            }
            return found ? (float)rank : null;
        }
        foreach (var b in beginning)
        {
            // A word holds no separator: a prefix with one is a word no word begins with.
            if (b is (byte)' ' or (byte)'\n' || Marks.Contains(b))
            {
                return null;
            }
        }
        // Find the prefix's bytes where they are, instead of reading every word.
        var scan = 0;
        var weight = 0;
        for (var at = vector.IndexOf(beginning); at >= 0;)
        {
            if (at == 0 || vector[at - 1] is ((byte)' ' or (byte)'\n' or (byte)'*' or (byte)'+' or (byte)'-' or (byte)'.'))
            {
                // The weight is the last mark before the word, as Reader reads it.
                while (scan < at)
                {
                    var b = vector[scan];
                    if (b is (byte)' ' or (byte)'\n')
                    {
                        scan++;
                    }
                    else if (b is (byte)'*' or (byte)'+' or (byte)'-' or (byte)'.')
                    {
                        weight = b switch { (byte)'*' => 0, (byte)'+' => 1, (byte)'-' => 2, _ => 3 };
                        scan++;
                    }
                    else
                    {
                        var space = vector[scan..].IndexOf((byte)' ');
                        scan += space < 0 ? vector.Length - scan : space;
                    }
                }
                found = true;
                var length = vector[at..].IndexOf((byte)' ');
                var word = length < 0 ? vector[at..] : vector.Slice(at, length);
                var count = counts.TryGetValue(word, out var seen) ? seen : 0;
                if (count < MaxPlaces)
                {
                    counts[word] = count + 1;
                    rank += 1 / Costs[weight];
                }
            }
            var next = at + beginning.Length;
            if (next >= vector.Length)
            {
                break;
            }
            var offset = vector[next..].IndexOf(beginning);
            at = offset < 0 ? -1 : next + offset;
        }
        return found ? (float)rank : null;
    }

    /// <summary>What a word costs by its weight: one over Postgres's <c>{0.1, 0.2, 0.4, 1.0}</c>, which are single-precision.</summary>
    private static readonly double[] Costs = [1 / 1.0, 1 / (double)0.4f, 1 / (double)0.2f, 1 / (double)0.1f];

    /// <summary>
    /// The stretches of a document that have what is asked for, as Postgres's <c>calc_rank_cd</c> finds them: on from a place until the query holds for the
    /// words since, then back from there until it holds again; the next begins after the first word of that one. A word that must not be there counts among those words
    /// only, so a side of an <c>or</c> can hold before its excluded word comes.
    /// </summary>
    private sealed class Covers
    {
        private readonly List<Place> _places;
        private readonly List<Group> _groups;
        private readonly List<(int Group, bool Not)>[] _sides;
        private readonly List<(int Term, int Other)>?[]? _begin, _end;
        private readonly (int All, int None)[] _has;
        private readonly bool[] _seen;
        private int _holding;

        public Covers(List<Group> groups, List<(int Group, bool Not)>[] sides, List<Place> places, List<Phrase> phrases)
        {
            (_groups, _sides, _places) = (groups, sides, places);
            (_seen, _has) = (new bool[sides.Length], new (int, int)[groups.Count]);
            if (phrases.Count > 0)
            {
                (_begin, _end) = (new List<(int, int)>?[places.Count], new List<(int, int)>?[places.Count]);
                foreach (var (term, first, last) in phrases)
                {
                    (_begin[first] ??= []).Add((term, last));
                    (_end[last] ??= []).Add((term, first));
                }
            }
        }

        public float Rank()
        {
            var rank = 0.0;
            for (var from = 0; from < _places.Count; from++)
            {
                Clear();
                var end = from;
                while (end < _places.Count && !Holds(end, _end?[end], from, int.MaxValue))
                {
                    end++;
                }
                if (end == _places.Count)
                {
                    break;
                }
                Clear();
                var last = end;
                var begin = end;
                while (begin > from && !Holds(begin, _begin?[begin], 0, last))
                {
                    begin--;
                }
                var cost = 0.0;
                for (var i = begin; i <= end; i++)
                {
                    cost += Costs[_places[i].Weight];
                }
                var others = _places[end].Position - _places[begin].Position - (end - begin);
                rank += (end - begin + 1) / cost / (1 + (others < 0 ? (end - begin) / 2 : others));
                from = begin;
            }
            return (float)rank;
        }

        private void Clear()
        {
            Array.Clear(_seen);
            Array.Clear(_has);
            _holding = _groups.Count(g => g.All.Count == 0);
        }

        /// <summary>Takes a place's terms in, and the phrases that have their other end within reach, and tells whether the query holds now.</summary>
        private bool Holds(int place, List<(int Term, int Other)>? phrases, int least, int most)
        {
            foreach (var term in _places[place].Terms)
            {
                See(term);
            }
            if (phrases is not null)
            {
                foreach (var (term, other) in phrases)
                {
                    if (other >= least && other <= most)
                    {
                        See(term);
                    }
                }
            }
            return _holding > 0;
        }

        private void See(int term)
        {
            if (_seen[term])
            {
                return;
            }
            _seen[term] = true;
            foreach (var (group, not) in _sides[term])
            {
                ref var has = ref _has[group];
                var before = has.All == _groups[group].All.Count && has.None == 0;
                has = not ? (has.All, has.None + 1) : (has.All + 1, has.None);
                var after = has.All == _groups[group].All.Count && has.None == 0;
                _holding += (after ? 1 : 0) - (before ? 1 : 0);
            }
        }
    }

    /// <summary>
    /// An excerpt of a text with the words found in it marked (<see cref="SearchSnippets"/>): at most two stretches of it, those with
    /// the most different terms, in the order of the text; its opening words when nothing is found.
    /// </summary>
    public string Excerpt(string text, int maxWords, int minWords)
    {
        var rented = System.Buffers.ArrayPool<(int Start, int End)>.Shared.Rent(64);
        var count = 0;
        try
        {
            foreach (var word in SearchText.Words(text))
            {
                if (count == rented.Length)
                {
                    var larger = System.Buffers.ArrayPool<(int Start, int End)>.Shared.Rent(rented.Length * 2);
                    Array.Copy(rented, larger, count);
                    System.Buffers.ArrayPool<(int Start, int End)>.Shared.Return(rented);
                    rented = larger;
                }
                rented[count++] = word;
            }
            return count == 0 ? text : Excerpt(text, rented.AsSpan(0, count), maxWords, minWords);
        }
        finally
        {
            System.Buffers.ArrayPool<(int Start, int End)>.Shared.Return(rented);
        }
    }

    private string Excerpt(string text, ReadOnlySpan<(int Start, int End)> words, int maxWords, int minWords)
    {
        var typed = _beginning?.Words[0];
        var known = _wordTerms.GetAlternateLookup<ReadOnlySpan<char>>();
        // The forms of the words the one being typed begins are marked too, as Postgres does.
        var forms = new HashSet<string>(StringComparer.Ordinal);
        if (typed is not null)
        {
            var taken = 0;
            foreach (var w in words)
            {
                var span = text.AsSpan(w.Start, w.End - w.Start);
                if (!StartsWithLower(span, typed))
                {
                    continue;
                }
                if (!known.TryGetValue(span, out var term))
                {
                    var written = span.ToString();
                    term = SearchText.Term(_config, written);
                    _wordTerms[written] = term;
                }
                if (IsStopWord(term))
                {
                    continue;
                }
                forms.Add(term);
                if (++taken == 32)
                {
                    break;
                }
            }
        }
        var asked = _groups.SelectMany(g => g.All).Distinct().Select(t => _terms[t]).ToList();
        var whole = asked.SelectMany(t => t.Words).Where(w => !IsStopWord(w)).Concat(forms).ToHashSet(StringComparer.Ordinal);
        // What each word of the text was found as.
        var found = new List<(int Word, string As)>();
        for (var i = 0; i < words.Length; i++)
        {
            var word = text.AsSpan(words[i].Start, words[i].End - words[i].Start);
            if (!known.TryGetValue(word, out var term))
            {
                var written = word.ToString();
                term = SearchText.Term(_config, written);
                _wordTerms[written] = term;
            }
            if (whole.Contains(term))
            {
                found.Add((i, term));
            }
        }
        var stretches = Stretches(found, words.Length, maxWords, minWords);
        var marks = new HashSet<int>();
        foreach (var f in found)
        {
            marks.Add(f.Word);
        }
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
            excerpt.Append(text, at, (to == words.Length - 1 ? text.Length : at) - at);
        }
        return excerpt.ToString();
    }

    /// <summary>Whether a word, lowered as invariant text, begins with <paramref name="prefix"/>.</summary>
    private static bool StartsWithLower(ReadOnlySpan<char> word, string prefix)
    {
        if (word.Length <= 64)
        {
            Span<char> lower = stackalloc char[256];
            var written = word.ToLowerInvariant(lower);
            return lower[..written].StartsWith(prefix, StringComparison.Ordinal);
        }
        return word.ToString().ToLowerInvariant().StartsWith(prefix, StringComparison.Ordinal);
    }

    private static List<(int From, int To)> Stretches(List<(int Word, string As)> found, int words, int maxWords, int minWords)
    {
        if (found.Count == 0)
        {
            return [(0, Math.Min(minWords, words) - 1)];
        }
        var chosen = new List<(int From, int To)>(2);
        var terms = new HashSet<string>(StringComparer.Ordinal);
        while (chosen.Count < 2)
        {
            // From each match not in a stretch yet, how many different terms are within reach.
            (int First, int Last, int Terms) best = (0, 0, 0);
            for (var i = 0; i < found.Count; i++)
            {
                if (InStretch(chosen, found[i].Word))
                {
                    continue;
                }
                terms.Clear();
                var last = i;
                for (var j = i; j < found.Count && found[j].Word - found[i].Word < maxWords && !InStretch(chosen, found[j].Word); j++)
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
        if (chosen.Count == 2 && chosen[1].From < chosen[0].From)
        {
            (chosen[0], chosen[1]) = (chosen[1], chosen[0]);
        }
        return chosen;
    }

    private static bool InStretch(List<(int From, int To)> chosen, int word)
    {
        foreach (var (from, to) in chosen)
        {
            if (word >= from && word <= to)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Words as UTF-8, looked up by a span of a vector or a title without copying it.</summary>
    private sealed class StoredWords : IEqualityComparer<byte[]>, IAlternateEqualityComparer<ReadOnlySpan<byte>, byte[]>
    {
        public static readonly StoredWords Comparer = new();

        public bool Equals(byte[]? x, byte[]? y) => x is null ? y is null : y is not null && x.AsSpan().SequenceEqual(y);

        public int GetHashCode(byte[] obj) => GetHashCode(obj.AsSpan());

        public bool Equals(ReadOnlySpan<byte> alternate, byte[] other) => alternate.SequenceEqual(other);

        public int GetHashCode(ReadOnlySpan<byte> alternate)
        {
            var hash = new HashCode();
            hash.AddBytes(alternate);
            return hash.ToHashCode();
        }

        public byte[] Create(ReadOnlySpan<byte> alternate) => alternate.ToArray();
    }
}
