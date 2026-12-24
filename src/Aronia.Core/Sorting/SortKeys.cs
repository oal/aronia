using System.Buffers;

namespace Aronia.Content;

/// <summary>
/// The stored sort key for text in a language's alphabet (docs/plans/sorting.md, ADR 0040). The key is
/// ASCII text: <c>!</c> and the characters of <see cref="SortTable.Alphabet"/>. Comparing keys with an
/// ordinal comparison gives the language's order, and agrees with UTF-8 byte order and both databases'
/// C/BINARY text order. The key has three parts separated by <c>!</c>: the letters, then the accents
/// (combining marks and variants), then the case (lower before upper; upper before lower in Danish).
/// Each part is a sequence of weights in ascending ASCII order, so a shorter part sorts before a longer
/// part with the same prefix, also across the separators.
/// </summary>
/// <remarks>
/// <para>
/// Only the first 120 characters count. A character is a base scalar with up to 64 following combining
/// marks, after canonical decomposition; a precomposed letter and its decomposed form give the same key.
/// Up to 300 mark weights are included in all; more are ignored. ASCII digit runs sort by their numeric
/// value (any number of digits): significant digit count, then the digits included in the cut, in the
/// letters part; the number of leading zeros sits at the end of the case part as a tie-break, so numbers
/// of equal value compare equal where the letters, accents and case around them are equal. Only ASCII
/// digits form numbers; other decimal digits, decimal separators and minus signs are ordinary characters
/// in their table order. The key is at most <see cref="MaxLength"/> characters long (2 222 ASCII bytes),
/// so with a 36-character id it is well below Postgres' 2 704-byte index row limit.
/// </para>
/// <para>
/// The table is generated from pinned Unicode 16.0.0 data and carries the canonical decompositions,
/// the six Latin presentation ligatures as their letters, the completely ignorable characters (which
/// emit nothing and do not count) and DUCET weights for Latin, Greek, Cyrillic and common punctuation
/// (the table and its notice are in <c>SortTable.g.cs</c>). Tab and line-break controls (U+0009 to
/// U+000D and U+0085) have their DUCET weights. It uses no globalization or run-time normalization
/// APIs, so the same bytes come from every image, invariant mode and native AOT. Unknown scalars and
/// lone surrogates sort by code point after the known characters. The rules:
/// </para>
/// <list type="bullet">
/// <item><description><b>nb, nn, da</b> (and <c>no</c> as nb): æ, ø, å after z in that order; ä is a
/// variant of æ, ö of ø; <c>aa</c> (any case) is å; ü is a variant of y; þ is after t. Danish puts upper
/// case before lower case.</description></item>
/// <item><description><b>sv</b>: å, ä, ö after z in that order; æ is a variant of ä, ø of ö; ü is a
/// variant of y; þ is after t. <b>fi</b> has the same letters but þ after z.</description></item>
/// <item><description><b>de, en and other locales</b>: the general order: a–z with accented forms as
/// variants of their base (German umlauts with a, o, u; ß as ss), æ as ae, ø as o, å as a with ring.</description></item>
/// <item><description>All languages share the weights of a–z, so keys of different languages compare in
/// one total order.</description></item>
/// </list>
/// </remarks>
public static class SortKeys
{
    /// <summary>Raise this when the key's rules or table change; stored keys with another version must be rebuilt.</summary>
    public const int Version = 1;

    /// <summary>The number of characters that count in a key.</summary>
    public const int MaxCharacters = 120;

    /// <summary>The longest key the function can make, in ASCII characters and bytes.</summary>
    public const int MaxLength = 2222;

    /// <summary>The most combining marks a character can contribute to the key.</summary>
    internal const int MaxMarksPerCharacter = 64;

    /// <summary>The most characters all combining marks can add to a key together.</summary>
    internal const int MaxMarkCharacters = 300;

    private const int RuneSurrogateBase = 0x110000;

    private enum Rule : byte
    {
        General = 0,
        Nb = 1,
        Da = 2,
        Sv = 3,
        Fi = 4,
    }

    /// <summary>
    /// Whether <paramref name="text"/> has the form <see cref="Of"/> gives every key: at most
    /// <see cref="MaxLength"/> characters, three parts separated by <c>!</c>, of the alphabet. Used to
    /// refuse a key taken from a cursor before it reaches a query.
    /// </summary>
    public static bool IsKey(string text)
    {
        if (text.Length is < 2 or > MaxLength)
        {
            return false;
        }
        var separators = 0;
        foreach (var c in text)
        {
            if (c == '!')
            {
                separators++;
            }
            else if (c is < '#' or > '~' || c is '\'' or '\\')
            {
                return false;
            }
        }
        return separators == 2;
    }

    /// <summary>
    /// The sort key of <paramref name="text"/> for <paramref name="locale"/>. A null or empty text has
    /// the empty-content key; a null, empty or unrecognised locale uses the general order.
    /// </summary>
    public static string Of(string? text, string? locale)
    {
        var rule = RuleOf(locale);
        var emitter = new Emitter(rule, stackalloc int[MaxMarksPerCharacter], stackalloc int[MaxMarksPerCharacter], stackalloc int[MaxMarksPerCharacter]);
        try
        {
            text ??= "";
            var i = 0;
            while (i < text.Length && !emitter.Stopped)
            {
                if (text[i] is >= '0' and <= '9')
                {
                    emitter.FinishCluster();
                    emitter.FlushPendingA();
                    emitter.Number(text, ref i);
                    continue;
                }
                var cp = Decode(text, ref i);
                if (IsIgnorable(cp))
                {
                    emitter.Ignorable();
                    continue;
                }
                emitter.Raw(cp);
            }
            emitter.FinishCluster();
            emitter.FlushPendingA();
            return emitter.ToKey();
        }
        finally
        {
            emitter.Dispose();
        }
    }

    private static Rule RuleOf(string? locale)
    {
        if (string.IsNullOrEmpty(locale))
        {
            return Rule.General;
        }
        var end = 0;
        while (end < locale.Length && locale[end] is not ('-' or '_'))
        {
            end++;
        }
        Span<char> tag = stackalloc char[Math.Min(end, 8)];
        for (var i = 0; i < tag.Length; i++)
        {
            var c = locale[i];
            if (c is >= 'A' and <= 'Z')
            {
                c = (char)(c + ('a' - 'A'));
            }
            tag[i] = c;
        }
        if (tag.Length == 2)
        {
            return (char)tag[0] switch
            {
                'n' when tag[1] is 'b' or 'n' or 'o' => Rule.Nb,
                'd' when tag[1] == 'a' => Rule.Da,
                's' when tag[1] == 'v' => Rule.Sv,
                'f' when tag[1] == 'i' => Rule.Fi,
                _ => Rule.General,
            };
        }
        return Rule.General;
    }

    private static bool IsIgnorable(int cp)
    {
        if (cp is >= 0x20 and <= 0x7E)
        {
            return false;
        }
        if (cp is >= 0x09 and <= 0x0D or 0x85)
        {
            return false;
        }
        var starts = SortTable.IgnorableStart;
        var ends = SortTable.IgnorableEnd;
        var lo = 0;
        var hi = starts.Length - 1;
        while (lo <= hi)
        {
            var mid = (lo + hi) >>> 1;
            if (cp < starts[mid])
            {
                hi = mid - 1;
            }
            else if (cp > ends[mid])
            {
                lo = mid + 1;
            }
            else
            {
                return true;
            }
        }
        return false;
    }

    private static int Decode(string text, ref int index)
    {
        var c = text[index];
        if (char.IsHighSurrogate(c) && index + 1 < text.Length && char.IsLowSurrogate(text[index + 1]))
        {
            var cp = char.ConvertToUtf32(c, text[index + 1]);
            index += 2;
            return cp;
        }
        if (char.IsSurrogate(c))
        {
            index++;
            return RuneSurrogateBase + c;
        }
        index++;
        return c;
    }

    private static int Find(int cp)
    {
        if (cp is < 0 or > 0xFFFF)
        {
            return -1;
        }
        ReadOnlySpan<ushort> cps = SortTable.Cps;
        var lo = 0;
        var hi = cps.Length - 1;
        while (lo <= hi)
        {
            var mid = (lo + hi) >>> 1;
            var at = cps[mid];
            if (at == cp)
            {
                return mid;
            }
            if (at < cp)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        return -1;
    }

    private ref struct Emitter
    {
        private readonly Rule _rule;
        private readonly Span<int> _markCps;
        private readonly Span<int> _markIndexes;
        private readonly Span<int> _markCcc;
        private KeyBuffers _key;
        private int _baseCp;
        private int _baseIndex;
        private bool _hasCluster;
        private int _markCount;
        private int _characters;
        private int _markCharactersUsed;
        private bool _marksFull;
        private bool _hasPendingA;
        private bool _pendingUpper;

        public Emitter(Rule rule, Span<int> markCps, Span<int> markIndexes, Span<int> markCcc)
        {
            _rule = rule;
            _markCps = markCps;
            _markIndexes = markIndexes;
            _markCcc = markCcc;
            _key = new KeyBuffers();
        }

        public bool Stopped { get; private set; }

        public void Dispose() => _key.Dispose();

        public string ToKey() => _key.ToKey();

        private bool IsNordic => _rule is Rule.Nb or Rule.Da or Rule.Sv or Rule.Fi;

        public void Raw(int cp)
        {
            var index = Find(cp);
            if (index >= 0)
            {
                var length = SortTable.NfdLength[index];
                if (length > 0)
                {
                    var offset = SortTable.NfdOffset[index];
                    for (var i = 0; i < length; i++)
                    {
                        Scalar(SortTable.NfdData[offset + i]);
                    }
                    return;
                }
            }
            Scalar(cp);
        }

        private void Scalar(int cp)
        {
            if (Stopped || IsIgnorable(cp))
            {
                return;
            }
            var index = Find(cp);
            var ccc = index >= 0 ? SortTable.Ccc[index] : 0;
            if (ccc > 0 && _hasCluster)
            {
                InsertMark(cp, index, ccc);
                return;
            }
            FinishCluster();
            if (_characters >= MaxCharacters)
            {
                Stopped = true;
                return;
            }
            _hasCluster = true;
            _baseCp = cp;
            _baseIndex = index;
            _markCount = 0;
            _characters++;
        }

        public void Ignorable()
        {
            // An ignorable between two plain a's keeps them from contracting to aa; marks around
            // it still attach to their base.
            if (_hasCluster && _baseCp is 'a' or 'A' && _markCount == 0)
            {
                FinishCluster();
                FlushPendingA();
            }
        }

        private void InsertMark(int cp, int index, int ccc)
        {
            var pos = 0;
            while (pos < _markCount && _markCcc[pos] <= ccc)
            {
                pos++;
            }
            if (pos >= MaxMarksPerCharacter)
            {
                return;
            }
            var count = _markCount;
            if (count == MaxMarksPerCharacter)
            {
                count--;
            }
            else
            {
                _markCount++;
            }
            for (var i = count; i > pos; i--)
            {
                _markCps[i] = _markCps[i - 1];
                _markIndexes[i] = _markIndexes[i - 1];
                _markCcc[i] = _markCcc[i - 1];
            }
            _markCps[pos] = cp;
            _markIndexes[pos] = index;
            _markCcc[pos] = ccc;
        }

        public void FinishCluster()
        {
            if (!_hasCluster)
            {
                return;
            }
            _hasCluster = false;
            var baseCp = _baseCp;
            var baseIndex = _baseIndex;
            var count = _markCount;
            _markCount = 0;
            AcceptCluster(baseCp, baseIndex, _markCps[..count], _markIndexes[..count]);
        }

        private void AcceptCluster(int baseCp, int baseIndex, ReadOnlySpan<int> markCps, ReadOnlySpan<int> markIndexes)
        {
            if (_rule is Rule.Nb or Rule.Da)
            {
                if (_hasPendingA)
                {
                    var canContract = baseCp == 'a' || baseCp == 'A' && (_pendingUpper || markCps.Length == 0);
                    if (canContract)
                    {
                        _hasPendingA = false;
                        EmitContraction(_pendingUpper, baseCp == 'A', markCps, markIndexes);
                        return;
                    }
                    FlushPendingA();
                    EmitCluster(baseCp, baseIndex, markCps, markIndexes);
                    return;
                }
                if (baseCp is 'a' or 'A' && markCps.Length == 0)
                {
                    _hasPendingA = true;
                    _pendingUpper = baseCp == 'A';
                    return;
                }
            }
            FlushPendingA();
            EmitCluster(baseCp, baseIndex, markCps, markIndexes);
        }

        public void FlushPendingA()
        {
            if (!_hasPendingA)
            {
                return;
            }
            _hasPendingA = false;
            EmitCluster(_pendingUpper ? 'A' : 'a', Find(_pendingUpper ? 'A' : 'a'), [], []);
        }

        private void EmitContraction(bool firstUpper, bool secondUpper, ReadOnlySpan<int> markCps, ReadOnlySpan<int> markIndexes)
        {
            AppendOverrideBase(SortTable.PrimaryNbA, firstUpper);
            if (_rule == Rule.Nb)
            {
                _key.AppendSecondary(SortTable.Alphabet[SortTable.SecondaryVariant]);
            }
            AppendCase(secondUpper);
            EmitMarks(markCps, markIndexes, consumedRing: false, consumedDiaeresis: false);
        }

        private void AppendOverrideBase(int primary, bool upper)
        {
            AppendPrimary(primary);
            _key.AppendSecondary(SortTable.Alphabet[0]);
            AppendCase(upper);
        }

        private void AppendCase(bool upper)
        {
            var rank = upper ? SortTable.TertiaryUpper : SortTable.TertiaryLower;
            if (_rule == Rule.Da)
            {
                rank = SortTable.TertiaryCount - 1 - rank;
            }
            _key.AppendTertiary(SortTable.Alphabet[rank]);
        }

        private void EmitCluster(int baseCp, int baseIndex, ReadOnlySpan<int> markCps, ReadOnlySpan<int> markIndexes)
        {
            var overridden = false;
            var consumeRing = false;
            var consumeDiaeresis = false;
            if (_rule is not Rule.General)
            {
                var isRing = false;
                var isDiaeresis = false;
                for (var i = 0; i < markCps.Length; i++)
                {
                    isRing |= markCps[i] == 0x030A;
                    isDiaeresis |= markCps[i] == 0x0308;
                }
                switch (baseCp)
                {
                    case 'a' or 'A' when IsNordic:
                        if (isRing)
                        {
                            AppendOverrideBase(_rule is Rule.Nb or Rule.Da ? SortTable.PrimaryNbA : SortTable.PrimarySvA, baseCp == 'A');
                            consumeRing = true;
                            overridden = true;
                        }
                        else if (isDiaeresis)
                        {
                            AppendOverrideBase(_rule is Rule.Nb or Rule.Da ? SortTable.PrimaryNbAe : SortTable.PrimarySvAe, baseCp == 'A');
                            consumeDiaeresis = _rule is Rule.Sv or Rule.Fi;
                            overridden = true;
                        }
                        break;
                    case 'o' or 'O' when IsNordic && isDiaeresis:
                        AppendOverrideBase(_rule is Rule.Nb or Rule.Da ? SortTable.PrimaryNbO : SortTable.PrimarySvO, baseCp == 'O');
                        consumeDiaeresis = _rule is Rule.Sv or Rule.Fi;
                        overridden = true;
                        break;
                    case 'u' or 'U' when IsNordic && isDiaeresis:
                        AppendOverrideBase(SortTable.PrimaryY, baseCp == 'U');
                        overridden = true;
                        break;
                    case '\u00E6' or '\u00C6' when IsNordic:
                        AppendOverrideBase(_rule is Rule.Nb or Rule.Da ? SortTable.PrimaryNbAe : SortTable.PrimarySvAe, baseCp == '\u00C6');
                        if (_rule is Rule.Sv or Rule.Fi)
                        {
                            _key.AppendSecondary(SortTable.Alphabet[SortTable.SecondaryVariant]);
                        }
                        overridden = true;
                        break;
                    case '\u00F8' or '\u00D8' when IsNordic:
                        AppendOverrideBase(_rule is Rule.Nb or Rule.Da ? SortTable.PrimaryNbO : SortTable.PrimarySvO, baseCp == '\u00D8');
                        if (_rule is Rule.Sv or Rule.Fi)
                        {
                            _key.AppendSecondary(SortTable.Alphabet[SortTable.SecondaryVariant]);
                        }
                        overridden = true;
                        break;
                    case '\u00FE' or '\u00DE' when _rule is Rule.Nb or Rule.Da or Rule.Sv:
                        AppendOverrideBase(SortTable.PrimaryNordicThorn, baseCp == '\u00DE');
                        overridden = true;
                        break;
                }
            }
            if (!overridden)
            {
                if (baseIndex < 0 || SortTable.CeLength[baseIndex] == 0)
                {
                    EmitUnknown(baseCp);
                }
                else
                {
                    EmitC(tableIndex: baseIndex, isMark: false);
                }
            }
            EmitMarks(markCps, markIndexes, consumeRing, consumeDiaeresis);
        }

        private void EmitMarks(ReadOnlySpan<int> markCps, ReadOnlySpan<int> markIndexes, bool consumedRing, bool consumedDiaeresis)
        {
            for (var i = 0; i < markCps.Length; i++)
            {
                var cp = markCps[i];
                if (consumedRing && cp == 0x030A || consumedDiaeresis && cp == 0x0308)
                {
                    continue;
                }
                var index = markIndexes[i];
                if (index < 0 || SortTable.CeLength[index] == 0)
                {
                    continue;
                }
                EmitC(tableIndex: index, isMark: true);
            }
        }

        private void EmitC(int tableIndex, bool isMark)
        {
            if (isMark && _marksFull)
            {
                return;
            }
            var offset = SortTable.CeOffset[tableIndex];
            var length = SortTable.CeLength[tableIndex];
            if (isMark)
            {
                var cost = 0;
                for (var i = 0; i < length; i++)
                {
                    cost += CeCost(SortTable.CeData[offset + i]);
                }
                if (_markCharactersUsed + cost > MaxMarkCharacters)
                {
                    _marksFull = true;
                    return;
                }
                _markCharactersUsed += cost;
            }
            for (var i = 0; i < length; i++)
            {
                var ce = SortTable.CeData[offset + i];
                var p = (int)(ce & 0xFFF);
                var s = (int)((ce >> 12) & 0x3F);
                var t = (int)((ce >> 18) & 0x1F);
                if (p != 0)
                {
                    AppendPrimary(p);
                }
                if (s != 0)
                {
                    _key.AppendSecondary(SortTable.Alphabet[s - 1]);
                }
                if (p != 0 && t != 0)
                {
                    var rank = t - 1;
                    if (_rule == Rule.Da)
                    {
                        rank = SortTable.TertiaryCount - 1 - rank;
                    }
                    _key.AppendTertiary(SortTable.Alphabet[rank]);
                }
            }
        }

        private static int CeCost(uint ce)
        {
            var p = (int)(ce & 0xFFF);
            var s = (int)((ce >> 12) & 0x3F);
            var t = (int)((ce >> 18) & 0x1F);
            var cost = s != 0 ? 1 : 0;
            if (p != 0)
            {
                cost += SortTable.PrimarySecond[p] == 0 ? 1 : 2;
                if (t != 0)
                {
                    cost++;
                }
            }
            return cost;
        }

        private void AppendPrimary(int rank)
        {
            _key.AppendPrimary((char)SortTable.PrimaryFirst[rank]);
            var second = SortTable.PrimarySecond[rank];
            if (second != 0)
            {
                _key.AppendPrimary((char)second);
            }
        }

        public void EmitUnknown(int cp)
        {
            AppendPrimary(SortTable.PrimaryUnknownStart);
            Span<char> buffer = stackalloc char[4];
            var value = cp;
            for (var i = 3; i >= 0; i--)
            {
                buffer[i] = SortTable.Alphabet[value % SortTable.Alphabet.Length];
                value /= SortTable.Alphabet.Length;
            }
            _key.AppendPrimary(buffer);
        }

        public void Number(string text, ref int index)
        {
            if (_characters >= MaxCharacters)
            {
                Stopped = true;
                return;
            }
            var remaining = MaxCharacters - _characters;
            Span<char> digits = stackalloc char[MaxCharacters];
            var digitCount = 0;
            var leadingZeros = 0;
            var allZeroSoFar = true;
            var firstNonZero = '\0';
            var j = index;
            while (j < text.Length)
            {
                var c = text[j];
                if (c is >= '0' and <= '9')
                {
                    if (digitCount < remaining)
                    {
                        digits[digitCount] = c;
                    }
                    if (allZeroSoFar)
                    {
                        if (c == '0')
                        {
                            leadingZeros++;
                        }
                        else
                        {
                            allZeroSoFar = false;
                            firstNonZero = c;
                        }
                    }
                    digitCount++;
                    j++;
                }
                else
                {
                    var probe = j;
                    var cp = Decode(text, ref probe);
                    if (!IsIgnorable(cp))
                    {
                        break;
                    }
                    j = probe;
                }
            }
            index = j;
            var includedRaw = Math.Min(digitCount, remaining);
            _characters += includedRaw;
            int significant;
            int extraZeros;
            int includedDigits;
            var digitStart = 0;
            if (allZeroSoFar)
            {
                significant = 1;
                extraZeros = digitCount - 1;
                includedDigits = 1;
                digits[0] = '0';
            }
            else
            {
                significant = digitCount - leadingZeros;
                extraZeros = leadingZeros;
                var fromDigits = Math.Max(0, includedRaw - leadingZeros);
                if (fromDigits > 0)
                {
                    includedDigits = Math.Min(significant, fromDigits);
                    digitStart = leadingZeros;
                }
                else
                {
                    // The cut fell inside leading zeros: keep the first significant digit so
                    // "007" after 119 characters does not sort before "0".
                    includedDigits = 1;
                    digits[0] = firstNonZero;
                }
            }
            AppendPrimary(SortTable.PrimaryNumStart);
            Span<char> field = stackalloc char[5];
            EncodeBase(significant, field);
            _key.AppendPrimary(field);
            for (var k = 0; k < includedDigits; k++)
            {
                _key.AppendPrimary(digits[digitStart + k]);
            }
            _key.AppendPrimary(SortTable.Alphabet[0]);
            EncodeBase(extraZeros, field);
            _key.AppendTail(field);
        }

        private static void EncodeBase(int valueToEncode, Span<char> buffer)
        {
            var value = valueToEncode;
            for (var i = buffer.Length - 1; i >= 0; i--)
            {
                buffer[i] = SortTable.Alphabet[value % SortTable.Alphabet.Length];
                value /= SortTable.Alphabet.Length;
            }
        }
    }

    private ref struct KeyBuffers
    {
        private char[]? _primary;
        private char[]? _secondary;
        private char[]? _tertiary;
        private char[]? _tail;
        private int _primaryLength;
        private int _secondaryLength;
        private int _tertiaryLength;
        private int _tailLength;

        public KeyBuffers()
        {
            _primary = ArrayPool<char>.Shared.Rent(256);
            _secondary = ArrayPool<char>.Shared.Rent(128);
            _tertiary = ArrayPool<char>.Shared.Rent(128);
            _tail = ArrayPool<char>.Shared.Rent(64);
        }

        public void Dispose()
        {
            if (_primary is not null)
            {
                ArrayPool<char>.Shared.Return(_primary);
                ArrayPool<char>.Shared.Return(_secondary!);
                ArrayPool<char>.Shared.Return(_tertiary!);
                ArrayPool<char>.Shared.Return(_tail!);
                _primary = null;
                _secondary = null;
                _tertiary = null;
                _tail = null;
            }
        }

        public void AppendPrimary(char c)
        {
            if (_primaryLength == _primary!.Length)
            {
                Grow(ref _primary, ref _primaryLength);
            }
            _primary[_primaryLength++] = c;
        }

        public void AppendPrimary(scoped ReadOnlySpan<char> chars)
        {
            if (_primaryLength + chars.Length > _primary!.Length)
            {
                var grown = ArrayPool<char>.Shared.Rent(Math.Max(_primary.Length * 2, _primaryLength + chars.Length));
                _primary.AsSpan(0, _primaryLength).CopyTo(grown);
                ArrayPool<char>.Shared.Return(_primary);
                _primary = grown;
            }
            chars.CopyTo(_primary.AsSpan(_primaryLength));
            _primaryLength += chars.Length;
        }

        public void AppendSecondary(char c)
        {
            if (_secondaryLength == _secondary!.Length)
            {
                Grow(ref _secondary, ref _secondaryLength);
            }
            _secondary[_secondaryLength++] = c;
        }

        public void AppendTertiary(char c)
        {
            if (_tertiaryLength == _tertiary!.Length)
            {
                Grow(ref _tertiary, ref _tertiaryLength);
            }
            _tertiary[_tertiaryLength++] = c;
        }

        public void AppendTail(scoped ReadOnlySpan<char> chars)
        {
            if (_tailLength + chars.Length > _tail!.Length)
            {
                var grown = ArrayPool<char>.Shared.Rent(Math.Max(_tail.Length * 2, _tailLength + chars.Length));
                _tail.AsSpan(0, _tailLength).CopyTo(grown);
                ArrayPool<char>.Shared.Return(_tail);
                _tail = grown;
            }
            chars.CopyTo(_tail.AsSpan(_tailLength));
            _tailLength += chars.Length;
        }

        private static void Grow(ref char[] buffer, ref int length)
        {
            var grown = ArrayPool<char>.Shared.Rent(buffer.Length * 2);
            buffer.AsSpan(0, length).CopyTo(grown);
            ArrayPool<char>.Shared.Return(buffer);
            buffer = grown;
        }

        public string ToKey()
        {
            var total = _primaryLength + 1 + _secondaryLength + 1 + _tertiaryLength + _tailLength;
            var final = ArrayPool<char>.Shared.Rent(total);
            try
            {
                var at = 0;
                _primary!.AsSpan(0, _primaryLength).CopyTo(final.AsSpan(at));
                at += _primaryLength;
                final[at++] = '!';
                _secondary!.AsSpan(0, _secondaryLength).CopyTo(final.AsSpan(at));
                at += _secondaryLength;
                final[at++] = '!';
                _tertiary!.AsSpan(0, _tertiaryLength).CopyTo(final.AsSpan(at));
                at += _tertiaryLength;
                _tail!.AsSpan(0, _tailLength).CopyTo(final.AsSpan(at));
                return new string(final.AsSpan(0, total));
            }
            finally
            {
                ArrayPool<char>.Shared.Return(final);
            }
        }
    }
}
