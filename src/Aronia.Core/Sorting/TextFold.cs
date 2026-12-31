using System.Buffers;

namespace Aronia.Content;

/// <summary>
/// The text-fold rule for <c>startsWith</c> and <c>containsText</c>: canonical normalization, simple
/// Unicode case folding, and canonical normalization again (<c>NFC(simple case fold(NFC(x)))</c>).
/// Accents stay distinct, composed and decomposed forms of a letter agree, and <c>Æ</c>/<c>æ</c>,
/// <c>ΟΔΟΣ</c>/<c>οδος</c> and <c>ẞ</c>/<c>ß</c> fold together. The data is Unicode 16.0.0, generated
/// into <see cref="FoldTable"/> (Unicode License V3). It uses no globalization or run-time
/// normalization APIs, so every image gives the same text.
/// </summary>
/// <remarks>
/// Simple case folding is one code point to one code point: <c>STRASSE</c> doesn't match <c>Straße</c>
/// and there are no Turkish rules. Core points outside the table, including lone surrogates, are
/// copied unchanged. Hangul syllables decompose and compose algorithmically.
/// </remarks>
internal static class TextFold
{
    private const int SBase = 0xAC00, LBase = 0x1100, VBase = 0x1161, TBase = 0x11A7;
    private const int LCount = 19, VCount = 21, TCount = 28, NCount = VCount * TCount, SCount = LCount * NCount;

    /// <summary>The folded text: <c>NFC(simple case fold(NFC(text)))</c>.</summary>
    public static string Of(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        // Below U+0300 every code point is a starter in NFC, its simple fold is one NFC-stable
        // code point, and the fold is idempotent; so folding each character is the whole rule.
        if (IsLowOnly(text))
        {
            var changed = false;
            foreach (var c in text)
            {
                if (FoldTable.FoldLow[c] != c)
                {
                    changed = true;
                    break;
                }
            }
            if (!changed)
            {
                return text;
            }
            return string.Create(text.Length, text, static (span, source) =>
            {
                for (var i = 0; i < source.Length; i++)
                {
                    span[i] = (char)FoldTable.FoldLow[source[i]];
                }
            });
        }

        var first = ArrayPool<int>.Shared.Rent(text.Length + 8);
        try
        {
            var count = Decode(text, first);
            var max = Math.Max(8, count * FoldTable.MaxDecompLength);
            var normalized = ArrayPool<int>.Shared.Rent(max);
            try
            {
                var firstLength = Normalize(first.AsSpan(0, count), normalized);
                for (var i = 0; i < firstLength; i++)
                {
                    normalized[i] = Fold(normalized[i]);
                }
                var secondMax = Math.Max(8, firstLength * FoldTable.MaxDecompLength);
                var folded = ArrayPool<int>.Shared.Rent(secondMax);
                try
                {
                    var length = Normalize(normalized.AsSpan(0, firstLength), folded);
                    return Encode(folded.AsSpan(0, length));
                }
                finally
                {
                    ArrayPool<int>.Shared.Return(folded);
                }
            }
            finally
            {
                ArrayPool<int>.Shared.Return(normalized);
            }
        }
        finally
        {
            ArrayPool<int>.Shared.Return(first);
        }
    }

    private static bool IsLowOnly(string text)
    {
        foreach (var c in text)
        {
            if (c >= '\u0300')
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>UTF-16 to code points; a lone surrogate becomes its code unit's value, never an error.</summary>
    private static int Decode(string text, int[] destination)
    {
        var count = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                destination[count++] = char.ConvertToUtf32(c, text[i + 1]);
                i++;
            }
            else
            {
                destination[count++] = c;
            }
        }
        return count;
    }

    private static string Encode(ReadOnlySpan<int> codePoints)
    {
        var length = 0;
        foreach (var cp in codePoints)
        {
            length += cp > 0xFFFF ? 2 : 1;
        }
        return string.Create(length, codePoints.ToArray(), static (span, source) =>
        {
            var at = 0;
            foreach (var cp in source)
            {
                if (cp <= 0xFFFF)
                {
                    span[at++] = (char)cp;
                }
                else
                {
                    at += new System.Text.Rune(cp).EncodeToUtf16(span[at..]);
                }
            }
        });
    }

    /// <summary>NFC into <paramref name="destination"/>: decompose, order marks, compose; returns the length.</summary>
    private static int Normalize(ReadOnlySpan<int> source, int[] destination)
    {
        var length = 0;
        foreach (var cp in source)
        {
            if (cp is >= SBase and < SBase + SCount)
            {
                var index = cp - SBase;
                destination[length++] = LBase + index / NCount;
                destination[length++] = VBase + (index % NCount) / TCount;
                if (index % TCount != 0)
                {
                    destination[length++] = TBase + index % TCount;
                }
            }
            else if (FindDecomposition(cp) is { } decomposition)
            {
                for (var i = 0; i < decomposition.Count; i++)
                {
                    destination[length++] = FoldTable.DecompData[decomposition.Offset + i];
                }
            }
            else
            {
                destination[length++] = cp;
            }
        }
        // Canonical ordering: stable insertion of each non-starter after marks of class <= its class.
        for (var i = 1; i < length; i++)
        {
            var cp = destination[i];
            var cls = Ccc(cp);
            if (cls == 0)
            {
                continue;
            }
            var j = i;
            while (j > 0 && Ccc(destination[j - 1]) > cls)
            {
                destination[j] = destination[j - 1];
                j--;
            }
            destination[j] = cp;
        }
        if (length == 0)
        {
            return 0;
        }
        // Canonical composition.
        var starterAt = 0;
        var starter = destination[0];
        var lastClass = 0;
        var write = 1;
        for (var i = 1; i < length; i++)
        {
            var cp = destination[i];
            var cls = Ccc(cp);
            if ((lastClass < cls || lastClass == 0) && TryCompose(starter, cp, out var composed))
            {
                destination[starterAt] = composed;
                starter = composed;
            }
            else
            {
                if (cls == 0)
                {
                    starterAt = write;
                    starter = cp;
                }
                destination[write++] = cp;
                lastClass = cls;
            }
        }
        return write;
    }

    private static int Fold(int cp)
    {
        if (cp is >= 0 and < 0x300)
        {
            return FoldTable.FoldLow[cp];
        }
        ReadOnlySpan<int> cps = FoldTable.FoldCps;
        var lo = 0;
        var hi = cps.Length - 1;
        while (lo <= hi)
        {
            var mid = (lo + hi) >>> 1;
            var at = cps[mid];
            if (at == cp)
            {
                return FoldTable.FoldValues[mid];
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
        return cp;
    }

    private static int Ccc(int cp)
    {
        ReadOnlySpan<int> cps = FoldTable.CccCps;
        var lo = 0;
        var hi = cps.Length - 1;
        while (lo <= hi)
        {
            var mid = (lo + hi) >>> 1;
            var at = cps[mid];
            if (at == cp)
            {
                return FoldTable.CccValues[mid];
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
        return 0;
    }

    private static bool TryCompose(int first, int second, out int composed)
    {
        if (first is >= LBase and < LBase + LCount && second is >= VBase and < VBase + VCount)
        {
            composed = SBase + ((first - LBase) * VCount + (second - VBase)) * TCount;
            return true;
        }
        if (first is >= SBase and < SBase + SCount && (first - SBase) % TCount == 0 && second is > TBase and < TBase + TCount)
        {
            composed = first + (second - TBase);
            return true;
        }
        var key = (ulong)(uint)first * 0x110000UL + (uint)second;
        ReadOnlySpan<ulong> keys = FoldTable.ComposeKeys;
        var lo = 0;
        var hi = keys.Length - 1;
        while (lo <= hi)
        {
            var mid = (lo + hi) >>> 1;
            var at = keys[mid];
            if (at == key)
            {
                composed = FoldTable.ComposeValues[mid];
                return true;
            }
            if (at < key)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        composed = 0;
        return false;
    }

    private static (int Offset, int Count)? FindDecomposition(int cp)
    {
        ReadOnlySpan<int> cps = FoldTable.DecompCps;
        var lo = 0;
        var hi = cps.Length - 1;
        while (lo <= hi)
        {
            var mid = (lo + hi) >>> 1;
            var at = cps[mid];
            if (at == cp)
            {
                return (FoldTable.DecompOffset[mid], FoldTable.DecompLength[mid]);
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
        return null;
    }
}
