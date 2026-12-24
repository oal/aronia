using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Aronia.Content;

namespace Aronia.Core.Tests;

/// <summary>
/// The sort key function (docs/plans/sorting.md, ADR 0040): total order, canonical equivalence, numbers by
/// value, the 120-character cut, worst-input bounds, and the generated table being current.
/// </summary>
public sealed class SortingTests
{
    private static readonly string[] AllLocales = ["nb", "nn", "da", "sv", "fi", "de", "en", "es", "und"];

    [Fact]
    public void Version_is_one_and_constants_describe_the_key()
    {
        Assert.Equal(1, SortKeys.Version);
        Assert.Equal(120, SortKeys.MaxCharacters);
        Assert.InRange(SortKeys.MaxLength, 1, 2300);
    }

    [Theory]
    [InlineData("nb", "nb-NO", true)]
    [InlineData("nb", "nn", true)]
    [InlineData("nb", "no", true)]
    [InlineData("nb", "NB_no", true)]
    [InlineData("nb", "da", false)]
    [InlineData("de", "en", true)]
    [InlineData("de", "es", true)]
    [InlineData("de", "und", true)]
    [InlineData("de", "", true)]
    public void Locale_selects_the_rule(string first, string second, bool same)
    {
        // Case differs in Danish, so compare a text without case distinctions too.
        var text = "aasen";
        Assert.Equal(same, SortKeys.Of(text, first) == SortKeys.Of(text, second));
    }

    [Fact]
    public void Null_and_empty_text_are_the_empty_key()
    {
        Assert.Equal("!!", SortKeys.Of("", "nb"));
        Assert.Equal("!!", SortKeys.Of(null, "nb"));
        Assert.Equal("!!", SortKeys.Of(null, null));
        Assert.True(string.CompareOrdinal(SortKeys.Of("", "nb"), SortKeys.Of("a", "nb")) < 0);
    }

    [Fact]
    public void Keys_are_printable_ascii_without_nul_or_surrogates()
    {
        var random = new Random(497);
        var inputs = new List<string>
        {
            "", " ", "\t\n\r", "\0", "\u0001", "\u007F", "\u0080", "\uFFFF",
            "\uD800", "\uDC00", "\uD800a", "a\uD800", "😀", "日", "אבג", "العربية",
            "\u0301", "a\u0301", "e\u0301\u0323", "Å", "a\u030A", "Æ", "Ø", "Þ", "ß", "Straße",
            "1", "1234567890", "١٢٣", "-1.5", "١٠", "Chapter 2", "Title",
        };
        var alphabet = "abcXYZæøåÆØÅäöüßéèêáàâñç 0123456789-._\u0301\u0308\u0000\uD800\U0001F600";
        for (var i = 0; i < 300; i++)
        {
            var sb = new StringBuilder();
            var length = random.Next(0, 20);
            for (var j = 0; j < length; j++)
            {
                if (random.Next(8) == 0)
                {
                    sb.Append(alphabet[random.Next(alphabet.Length)]);
                }
                else
                {
                    var cp = random.Next(0x20, 0x2000);
                    if (char.IsSurrogate((char)cp))
                    {
                        sb.Append((char)0xD800);
                    }
                    else
                    {
                        sb.Append((char)cp);
                    }
                }
            }
            inputs.Add(sb.ToString());
        }

        foreach (var locale in AllLocales.Append(null))
        {
            foreach (var input in inputs)
            {
                var key = SortKeys.Of(input, locale);
                Assert.InRange(key.Length, 2, SortKeys.MaxLength);
                Assert.DoesNotContain('\0', key);
                foreach (var c in key)
                {
                    Assert.True(c == '!' || c is >= '#' and <= '~' && c is not ('\'' or '\\'), $"Character U+{(int)c:X4} in key of '{input}'.");
                }
            }
        }
    }

    [Theory]
    [MemberData(nameof(DecomposedPairs))]
    public void Composed_and_decomposed_forms_have_the_same_key(string composed, string decomposed)
    {
        foreach (var locale in AllLocales)
        {
            Assert.Equal(SortKeys.Of(composed, locale), SortKeys.Of(decomposed, locale));
        }
    }

    public static TheoryData<string, string> DecomposedPairs()
    {
        var data = new TheoryData<string, string>
        {
            { "é", "e\u0301" }, { "è", "e\u0300" }, { "ê", "e\u0302" }, { "ë", "e\u0308" },
            { "á", "a\u0301" }, { "à", "a\u0300" }, { "ä", "a\u0308" }, { "å", "a\u030A" },
            { "ö", "o\u0308" }, { "ü", "u\u0308" }, { "ñ", "n\u0303" }, { "ç", "c\u0327" },
            { "ý", "y\u0301" }, { "ÿ", "y\u0308" }, { "ß", "ß" },
            { "ά", "α\u0301" }, { "ΐ", "ι\u0308\u0301" }, { "й", "и\u0306" }, { "ё", "е\u0308" },
            { "ǻ", "a\u030A\u0301" }, { "ắ", "a\u0306\u0301" }, { "ấ", "a\u0302\u0301" },
        };
        return data;
    }

    [Fact]
    public void Combining_marks_are_reordered_by_canonical_combining_class()
    {
        // Dot below (CCC 220) precedes acute (CCC 230) in canonical order.
        Assert.Equal(SortKeys.Of("a\u0323\u0301", "nb"), SortKeys.Of("a\u0301\u0323", "nb"));
        Assert.Equal(SortKeys.Of("a\u0323\u0301", "de"), SortKeys.Of("a\u0301\u0323", "de"));
    }

    [Fact]
    public void Numbers_sort_by_value_and_leading_zeros_are_a_deterministic_tie()
    {
        string[] numbers = ["0", "00", "000", "1", "01", "001", "2", "02", "002", "9", "10", "010", "100", "1000"];
        for (var i = 0; i + 1 < numbers.Length; i++)
        {
            Assert.True(string.CompareOrdinal(SortKeys.Of(numbers[i], "nb"), SortKeys.Of(numbers[i + 1], "nb")) < 0,
                $"{numbers[i]} should sort before {numbers[i + 1]}");
        }
        string[] chapters = ["Chapter 1", "Chapter 2", "Chapter 02", "Chapter 10", "Chapter 100"];
        for (var i = 0; i + 1 < chapters.Length; i++)
        {
            Assert.True(string.CompareOrdinal(SortKeys.Of(chapters[i], "nb"), SortKeys.Of(chapters[i + 1], "nb")) < 0,
                $"{chapters[i]} should sort before {chapters[i + 1]}");
        }
        // Any length of digit run: value, not digits, and no integer overflow.
        var bigSmall = new string('9', 299) + "9";
        var bigLarge = "1" + new string('0', 300);
        Assert.True(string.CompareOrdinal(SortKeys.Of(bigSmall, "en"), SortKeys.Of(bigLarge, "en")) < 0);
        var a = "11" + string.Concat(Enumerable.Repeat("7", 250));
        var b = "12" + string.Concat(Enumerable.Repeat("7", 250));
        Assert.True(string.CompareOrdinal(SortKeys.Of(a, "en"), SortKeys.Of(b, "en")) < 0);
        var longer = "1" + string.Concat(Enumerable.Repeat("0", 400));
        Assert.True(string.CompareOrdinal(SortKeys.Of(bigLarge, "en"), SortKeys.Of(longer, "en")) < 0);
        // A decimal separator and a minus sign are punctuation, not part of a number.
        Assert.True(string.CompareOrdinal(SortKeys.Of("1.2", "en"), SortKeys.Of("1.10", "en")) < 0);
        Assert.True(string.CompareOrdinal(SortKeys.Of("-2", "en"), SortKeys.Of("0", "en")) < 0);
        Assert.True(string.CompareOrdinal(SortKeys.Of("1-2", "en"), SortKeys.Of("1.2", "en")) < 0);
        // Other scripts' decimal digits are not number runs: they sort by code point after the known characters.
        Assert.True(string.CompareOrdinal(SortKeys.Of("١٠", "en"), SortKeys.Of("٢", "en")) < 0);
        // Leading zeros only break ties after the text, accents and case around the numbers.
        Assert.True(string.CompareOrdinal(SortKeys.Of("Chapter 02: A", "nb"), SortKeys.Of("Chapter 2: B", "nb")) < 0);
        Assert.True(string.CompareOrdinal(SortKeys.Of("2024-01-04", "nb"), SortKeys.Of("2024-1-05", "nb")) < 0);
        Assert.True(string.CompareOrdinal(SortKeys.Of("01 Alpha", "nb"), SortKeys.Of("1 Beta", "nb")) < 0);
        // Several numbers in one text: the second number decides before any leading-zero tie-break.
        Assert.True(string.CompareOrdinal(SortKeys.Of("02 9", "en"), SortKeys.Of("2 10", "en")) < 0);
        Assert.True(string.CompareOrdinal(SortKeys.Of("2 9", "en"), SortKeys.Of("02 09", "en")) < 0);
        Assert.True(string.CompareOrdinal(SortKeys.Of("2", "en"), SortKeys.Of("02", "en")) < 0);
        Assert.True(string.CompareOrdinal(SortKeys.Of("02", "en"), SortKeys.Of("002", "en")) < 0);
    }

    [Fact]
    public void A_text_that_is_a_prefix_sorts_first()
    {
        string[] pairs =
        [
            "a", "ab", "a", "a\u0301", "é", "éa", "", "a", "aa", "aaa", "a", "a ", "a", "a-",
            "1", "12", "0", "00", "Chapter 2", "Chapter 2a", "A", "AA", "Å", "Ålesund", "aa", "aaa",
        ];
        for (var i = 0; i < pairs.Length; i += 2)
        {
            foreach (var locale in AllLocales)
            {
                Assert.True(string.CompareOrdinal(SortKeys.Of(pairs[i], locale), SortKeys.Of(pairs[i + 1], locale)) < 0,
                    $"{locale}: '{pairs[i]}' should sort before '{pairs[i + 1]}'");
            }
        }
    }

    [Fact]
    public void Only_the_first_120_characters_count_without_splitting_or_misordering()
    {
        var a120 = new string('a', 120);
        Assert.Equal(SortKeys.Of(a120, "nb"), SortKeys.Of(a120 + "b", "nb"));
        Assert.Equal(SortKeys.Of(a120 + "b", "nb"), SortKeys.Of(a120 + "c", "nb"));
        Assert.NotEqual(SortKeys.Of(a120, "nb"), SortKeys.Of(new string('a', 119) + "b", "nb"));
        // Surrogates are scalars: a 119-letter prefix plus an emoji is complete, and the next character is ignored.
        Assert.Equal(SortKeys.Of(new string('a', 119) + "😀", "nb"), SortKeys.Of(new string('a', 119) + "😀x", "nb"));
        // Composed and decomposed forms cut at the same character.
        Assert.Equal(SortKeys.Of(new string('a', 119) + "é", "nb"), SortKeys.Of(new string('a', 119) + "e\u0301", "nb"));
        // A digit run that starts before the cut keeps its whole value in the comparison, even past it.
        var nine = new string('a', 119) + "9";
        var ten = new string('a', 119) + "10";
        Assert.True(string.CompareOrdinal(SortKeys.Of(nine, "nb"), SortKeys.Of(ten, "nb")) < 0);
        var longNine = new string('a', 119) + new string('9', 500);
        var longTen = new string('a', 119) + "1" + new string('0', 500);
        Assert.True(string.CompareOrdinal(SortKeys.Of(longNine, "nb"), SortKeys.Of(longTen, "nb")) < 0);
        // A number losing all its leading-zero digits at the cut keeps its first significant digit.
        Assert.True(string.CompareOrdinal(
            SortKeys.Of(new string('a', 119) + "0", "nb"),
            SortKeys.Of(new string('a', 119) + "007", "nb")) < 0);
        Assert.True(string.CompareOrdinal(
            SortKeys.Of(new string('a', 119) + "000", "nb"),
            SortKeys.Of(new string('a', 119) + "007", "nb")) < 0);
    }

    [Fact]
    public void Completely_ignorable_characters_emit_nothing_and_do_not_count()
    {
        string[] invisible =
        [
            "\u00AD", "\u200B", "\u200C", "\u200D", "\u200E", "\u200F", "\u2060",
            "\uFEFF", "\uFE0F", "\U000E0100", "\u0000", "\u0001", "\u0081", "\u009F",
        ];
        foreach (var hidden in invisible)
        {
            Assert.Equal(SortKeys.Of("ab", "nb"), SortKeys.Of("a" + hidden + "b", "nb"));
            Assert.Equal(SortKeys.Of("ab", "de"), SortKeys.Of(hidden + "a" + hidden + "b" + hidden, "de"));
        }
        Assert.Equal(SortKeys.Of("sofa", "nb"), SortKeys.Of("so\u00ADfa", "nb"));
        Assert.Equal(SortKeys.Of("alta", "nb"), SortKeys.Of("\uFEFFalta", "nb"));
        Assert.Equal(SortKeys.Of("12", "nb"), SortKeys.Of("1\u200B2", "nb"));
        Assert.Equal(SortKeys.Of(new string('b', 120), "nb"), SortKeys.Of(new string('b', 119) + "\u200B" + "b", "nb"));
        // An ignorable between two plain a's stops the Norwegian/Danish aa contraction, as in ICU.
        Assert.NotEqual(SortKeys.Of("aa", "nb"), SortKeys.Of("a\u200Ba", "nb"));
        Assert.True(string.CompareOrdinal(SortKeys.Of("a\u200Ba", "nb"), SortKeys.Of("aa", "nb")) < 0);
        Assert.Equal(SortKeys.Of("aa", "de"), SortKeys.Of("a\u200Ba", "de"));
    }

    [Fact]
    public void Tab_and_line_break_controls_have_their_table_weights()
    {
        string[] ordered =
        [
            "alta\tx", "alta\nx", "alta\u000Bx", "alta\u000Cx", "alta\rx", "alta\u0085x", "alta x", "altax",
        ];
        foreach (var locale in AllLocales)
        {
            for (var i = 0; i + 1 < ordered.Length; i++)
            {
                Assert.True(string.CompareOrdinal(SortKeys.Of(ordered[i], locale), SortKeys.Of(ordered[i + 1], locale)) < 0,
                    $"{locale}: '{ordered[i]}' should sort before '{ordered[i + 1]}'");
            }
        }
        Assert.True(string.CompareOrdinal(SortKeys.Of("alta\tx", "nb"), SortKeys.Of("altaz", "nb")) < 0);
        Assert.True(string.CompareOrdinal(SortKeys.Of("alta\nx", "nb"), SortKeys.Of("altaz", "nb")) < 0);
    }

    [Theory]
    [InlineData("\u2126", "Ω")]
    [InlineData("\u212A", "K")]
    [InlineData("\u212B", "Å")]
    [InlineData("\uFB00", "ff")]
    [InlineData("\uFB01", "fi")]
    [InlineData("\uFB02", "fl")]
    [InlineData("\uFB03", "ffi")]
    [InlineData("\uFB04", "ffl")]
    [InlineData("\uFB05", "st")]
    [InlineData("\uFB06", "st")]
    public void Symbols_and_ligatures_have_the_keys_of_their_letters(string text, string letters)
    {
        foreach (var locale in AllLocales)
        {
            Assert.Equal(SortKeys.Of(letters, locale), SortKeys.Of(text, locale));
        }
    }

    [Fact]
    public void Unknown_scripts_and_surrogates_are_accepted_and_ordered_after_known_characters()
    {
        Assert.True(string.CompareOrdinal(SortKeys.Of("z", "nb"), SortKeys.Of("日", "nb")) < 0);
        Assert.True(string.CompareOrdinal(SortKeys.Of("日", "nb"), SortKeys.Of("😀", "nb")) < 0);
        Assert.True(string.CompareOrdinal(SortKeys.Of("😀", "nb"), SortKeys.Of("\uD800", "nb")) < 0);
        Assert.True(string.CompareOrdinal(SortKeys.Of("\uD800", "nb"), SortKeys.Of("\uDC00", "nb")) < 0);
        Assert.Equal(SortKeys.Of("", "nb"), SortKeys.Of("\0", "nb"));
        Assert.NotEqual(SortKeys.Of("\uD800", "nb"), SortKeys.Of("\uDC00", "nb"));
        Assert.Equal(SortKeys.Of("\uD83D\uDE00", "nb"), SortKeys.Of("😀", "nb"));
    }

    [Fact]
    public void Worst_inputs_stay_within_the_longest_key_time_and_allocation_bounds()
    {
        var worstKey = string.Concat(Enumerable.Repeat("\u2057" + new string('\u0301', 3), 120));
        Assert.Equal(SortKeys.MaxLength, SortKeys.Of(worstKey, "nb").Length);
        var inputs = new[]
        {
            worstKey,
            new string('\u2057', 120),
            new string('9', 200_000),
            "e" + new string('\u0301', 100_000),
            new string('\uD800', 200_000),
            string.Concat(Enumerable.Repeat("1a", 60)),
            string.Concat(Enumerable.Repeat("\uFB03", 120)),
            new string('a', 200_000),
            string.Concat(Enumerable.Repeat("😀", 50_000)),
        };
        SortKeys.Of("warm up", "nb");
        foreach (var input in inputs)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            var before = GC.GetAllocatedBytesForCurrentThread();
            var started = Stopwatch.GetTimestamp();
            var key = SortKeys.Of(input, "nb");
            var elapsed = Stopwatch.GetElapsedTime(started);
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.InRange(key.Length, 2, SortKeys.MaxLength);
            Assert.InRange(elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(5));
            Assert.InRange(allocated, 0, 128 * 1024);
        }
    }

    [Fact]
    public void Version_is_tied_to_a_digest_of_all_fixture_keys()
    {
        var fixture = SortingFixtureTests.Fixture();
        Assert.Equal(SortKeys.Version, (int)fixture["version"]!);
        var keys = new List<string>();
        foreach (var list in fixture["lists"]!.AsArray())
        {
            var locale = (string)list!["locale"]!;
            foreach (var word in list["words"]!.AsArray())
            {
                keys.Add(SortKeys.Of((string)word!, locale));
            }
        }
        var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', keys))));
        Assert.True(digest == (string?)fixture["keysSha256"],
            $"The fixture keys changed (digest {digest}). If stored keys exist, raise SortKeys.Version and update the version and keysSha256 beside it in tests/fixtures/sorting/words.json.");
    }

    [Fact]
    public async Task The_Unicode_license_is_packed_in_the_core_package()
    {
        var temp = Directory.CreateTempSubdirectory("aronia-pack-").FullName;
        try
        {
            var dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
            var start = new ProcessStartInfo(dotnet)
            {
                WorkingDirectory = Program.Root(),
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            foreach (var argument in new[]
            {
                "pack", Path.Combine("src", "Aronia.Core", "Aronia.Core.csproj"),
                "--no-restore", "-c", "Release", "--nologo", "-v:q", "-o", temp,
            })
            {
                start.ArgumentList.Add(argument);
            }
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
            var error = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
            await process.WaitForExitAsync(TestContext.Current.CancellationToken);
            Assert.True(process.ExitCode == 0, $"dotnet pack failed:\n{await output}\n{await error}");
            var package = Directory.GetFiles(temp, "Aronia.Core.*.nupkg").Single();
            using var zip = ZipFile.OpenRead(package);
            var entry = zip.Entries.SingleOrDefault(e => e.FullName == "UNICODE-LICENSE.txt" || e.FullName.EndsWith("/UNICODE-LICENSE.txt", StringComparison.Ordinal));
            Assert.NotNull(entry);
            using var reader = new StreamReader(entry!.Open());
            Assert.Equal(File.ReadAllText(Path.Combine(Program.Root(), "src", "Aronia.Core", "Sorting", "UNICODE-LICENSE.txt")), await reader.ReadToEndAsync(TestContext.Current.CancellationToken));
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public async Task The_generated_table_is_current_without_the_network()
    {
        var start = new ProcessStartInfo("node")
        {
            WorkingDirectory = Program.Root(),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.ArgumentList.Add(Path.Combine("scripts", "sorting", "generate.mjs"));
        start.ArgumentList.Add("--check");
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        var error = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        Assert.True(process.ExitCode == 0, $"generate.mjs --check failed:\n{await output}\n{await error}");
    }
}
