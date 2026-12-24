using System.Globalization;
using System.Numerics;
using System.Text;
using CsCheck;
using Aronia.Content;

namespace Aronia.PropertyTests;

/// <summary>
/// Sort keys (docs/plans/sorting.md, issue #497): total order across languages, numbers by value,
/// prefixes first, ordinal string order equal to UTF-8 byte order, and agreement with ICU where ICU
/// exists, naming its only known differences: number runs (sorted by value here) and mixed-case aA in
/// Norwegian and Danish.
/// </summary>
public sealed class SortingProperties
{
    private static readonly string[] Locales = ["nb", "nn", "no", "da", "sv", "fi", "de", "en", "es", "und"];

    private const string BroadAlphabet = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZæøåÆØÅäöÄÖüÜßéèêÉÈÊáàâÁÀÂñÑçÇ 0123456789-._\u0301\u0308";
    private const string SimpleAlphabet = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZæøåÆØÅäöÄÖüÜßéèêÉÈÊáàâÁÀÂñÑçÇ 0123456789-";
    private const string IcuAlphabet = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZæøåÆØÅäöÄÖüÜßéèêÉÈÊáàâÁÀÂñÑçÇ 0123456789-";

    private static long Iterations => long.TryParse(Environment.GetEnvironmentVariable("ARONIA_PROPERTY_ITERATIONS"), out var n) ? n : 100;
    private static long IcuIterations => long.TryParse(Environment.GetEnvironmentVariable("ARONIA_PROPERTY_ITERATIONS"), out var n) ? n : 300;
    private static string? Seed => Environment.GetEnvironmentVariable("ARONIA_PROPERTY_SEED");

    private static readonly Gen<string?> Locale = Gen.Int[0, Locales.Length - 1].Select(i => (string?)Locales[i]);
    private static readonly Gen<string> BroadWord = Gen.String[Gen.Char[BroadAlphabet], 0, 25];
    private static readonly Gen<string> SimpleWord = Gen.String[Gen.Char[SimpleAlphabet], 0, 30];
    private static readonly Gen<string> Suffix = Gen.String[Gen.Char[BroadAlphabet], 1, 8];
    private static readonly Gen<string> IcuWord = Gen.String[Gen.Char[IcuAlphabet], 0, 8];

    private static int Compare(string a, string? la, string b, string? lb) =>
        Math.Sign(string.CompareOrdinal(SortKeys.Of(a, la), SortKeys.Of(b, lb)));

    private static bool IsAllowedKeyCharacter(char c) => c == '!' || c is >= '#' and <= '~' && c is not ('\'' or '\\');

    [Fact]
    public async Task Keys_are_a_total_order_across_languages()
    {
        await Gen.Select(BroadWord.Array[3], Locale.Array[3], (words, locales) => (words, locales)).SampleAsync(async sample =>
        {
            await Task.CompletedTask;
            var (words, locales) = sample;
            var keys = new string[3];
            for (var i = 0; i < 3; i++)
            {
                keys[i] = SortKeys.Of(words[i], locales[i]);
                Assert.InRange(keys[i].Length, 2, SortKeys.MaxLength);
                Assert.All(keys[i], c => Assert.True(IsAllowedKeyCharacter(c)));
                // The same text and language always gives the same key twice.
                Assert.Equal(keys[i], SortKeys.Of(words[i], locales[i]));
            }
            for (var i = 0; i < 3; i++)
            {
                for (var j = 0; j < 3; j++)
                {
                    var ij = Math.Sign(string.CompareOrdinal(keys[i], keys[j]));
                    var ji = Math.Sign(string.CompareOrdinal(keys[j], keys[i]));
                    Assert.Equal(ij, -ji);
                    Assert.Equal(Compare(words[i], locales[i], words[j], locales[j]), ij);
                }
            }
            for (var i = 0; i < 3; i++)
            {
                for (var j = 0; j < 3; j++)
                {
                    for (var k = 0; k < 3; k++)
                    {
                        if (string.CompareOrdinal(keys[i], keys[j]) <= 0 && string.CompareOrdinal(keys[j], keys[k]) <= 0)
                        {
                            Assert.True(string.CompareOrdinal(keys[i], keys[k]) <= 0, "The ordinal order of keys isn't transitive.");
                        }
                    }
                }
            }
        }, seed: Seed, iter: Iterations, threads: 1,
            print: s => string.Join("\n", s.Item1.Select((w, i) => $"{s.Item2[i]}: {w}")));
    }

    [Fact]
    public async Task Numbers_sort_by_value_with_leading_zeros_as_a_tie_break()
    {
        var number = Gen.Select(Gen.Int[0, 12], Gen.String[Gen.Char["0123456789"], 1, 80], (zeros, digits) => new string('0', zeros) + digits);
        var pair = Gen.Select(number, number, (a, b) => (a, b));
        await pair.SampleAsync(async sample =>
        {
            await Task.CompletedTask;
            var (a, b) = sample;
            var pa = "Chapter " + a;
            var pb = "Chapter " + b;
            var keyA = SortKeys.Of(pa, "nb");
            var keyB = SortKeys.Of(pb, "nb");
            var valueA = BigInteger.Parse(a, CultureInfo.InvariantCulture);
            var valueB = BigInteger.Parse(b, CultureInfo.InvariantCulture);
            var expected = valueA.CompareTo(valueB);
            if (expected == 0)
            {
                var extraA = a.All(c => c == '0') ? a.Length - 1 : a.Length - a.TrimStart('0').Length;
                var extraB = b.All(c => c == '0') ? b.Length - 1 : b.Length - b.TrimStart('0').Length;
                expected = extraA.CompareTo(extraB);
                if (expected == 0)
                {
                    Assert.Equal(keyA, keyB);
                }
            }
            if (expected != 0)
            {
                Assert.Equal(expected < 0, string.CompareOrdinal(keyA, keyB) < 0);
            }
        }, seed: Seed, iter: Iterations, threads: 1, print: s => $"{s.Item1} vs {s.Item2}");
    }

    [Fact]
    public async Task A_prefix_sorts_first_across_languages()
    {
        await Gen.Select(SimpleWord, Suffix, Locale, (word, suffix, locale) => (word, suffix, locale)).SampleAsync(async sample =>
        {
            await Task.CompletedTask;
            var (word, suffix, locale) = sample;
            var first = SortKeys.Of(word, locale);
            var second = SortKeys.Of(word + suffix, locale);
            Assert.True(string.CompareOrdinal(first, second) < 0, $"'{locale}': '{word}' should sort before '{word}{suffix}'.");
        }, seed: Seed, iter: Iterations, threads: 1, print: s => $"{s.Item3}: '{s.Item1}' + '{s.Item2}'");
    }

    [Fact]
    public async Task Ordinal_string_order_of_keys_equals_utf8_byte_order()
    {
        await Gen.Select(BroadWord, Locale, BroadWord, Locale, (a, la, b, lb) => (a, la, b, lb)).SampleAsync(async sample =>
        {
            await Task.CompletedTask;
            var (a, la, b, lb) = sample;
            var ka = SortKeys.Of(a, la);
            var kb = SortKeys.Of(b, lb);
            var ordinal = Math.Sign(string.CompareOrdinal(ka, kb));
            var utf8 = Math.Sign(Encoding.UTF8.GetBytes(ka).AsSpan().SequenceCompareTo(Encoding.UTF8.GetBytes(kb)));
            Assert.Equal(ordinal, utf8);
            Assert.All(ka, c => Assert.True(IsAllowedKeyCharacter(c)));
            Assert.All(kb, c => Assert.True(IsAllowedKeyCharacter(c)));
        }, seed: Seed, iter: Iterations, threads: 1, print: s => $"{s.Item2}: {s.Item1} vs {s.Item4}: {s.Item3}");
    }

    private static bool IcuAvailable()
    {
        if (Environment.GetEnvironmentVariable("DOTNET_SYSTEM_GLOBALIZATION_INVARIANT") is "1" or "true")
        {
            return false;
        }
        try
        {
            return CultureInfo.GetCultureInfo("nb").CompareInfo.Version.FullVersion > 0;
        }
        catch (CultureNotFoundException)
        {
            return false;
        }
    }

    private static bool ContainsAsciiDigit(string text) => text.Any(c => c is >= '0' and <= '9');

    private static bool IsKnownIcuDifference(string locale, string a, string b, int mine, int icu)
    {
        if (mine == icu)
        {
            return false;
        }
        // Number runs: this key orders digits by value; ICU's default collation compares them as characters.
        if (ContainsAsciiDigit(a) && ContainsAsciiDigit(b))
        {
            return true;
        }
        // Norwegian and Danish contract aa as a single letter; ICU doesn't contract mixed-case aA.
        return locale is "nb" or "nn" or "no" or "da" &&
            (a.Contains("aA", StringComparison.Ordinal) || b.Contains("aA", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Keys_agree_with_ICU_except_numbers_and_mixed_case_aA()
    {
        Assert.SkipUnless(IcuAvailable(), "ICU collation isn't available in this process.");
        string[] locales = ["nb", "nn", "da", "sv", "fi", "de", "en"];
        await Gen.Select(IcuWord, IcuWord, Gen.Int[0, locales.Length - 1], (a, b, i) => (a, b, locales[i])).SampleAsync(async sample =>
        {
            await Task.CompletedTask;
            var (a, b, locale) = sample;
            var mine = Compare(a, locale, b, locale);
            var icu = Math.Sign(CultureInfo.GetCultureInfo(locale).CompareInfo.Compare(a, b));
            if (mine != icu)
            {
                Assert.True(IsKnownIcuDifference(locale, a, b, mine, icu),
                    $"ICU {locale} differs on '{a}' vs '{b}': ours {mine}, ICU {icu}.");
            }
        }, seed: Seed, iter: IcuIterations, threads: 1, print: s => $"{s.Item3}: '{s.Item1}' vs '{s.Item2}'");
    }
}
