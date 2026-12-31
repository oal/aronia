using System.Text.Json.Nodes;
using Aronia.Content;

namespace Aronia.Core.Tests;

/// <summary>
/// The text-fold rule behind <c>startsWith</c> and <c>containsText</c>: NFC(simple case fold(NFC(x))).
/// The shared cases are tests/fixtures/text-filter/cases.json, which the integration suite also runs
/// on both storages.
/// </summary>
public sealed class TextFoldTests
{
    private static JsonArray Cases() =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(Program.Root(), "tests", "fixtures", "text-filter", "cases.json")))!["cases"]!.AsArray();

    [Fact]
    public void Fixture_cases_match_after_folding()
    {
        foreach (var item in Cases())
        {
            var text = (string?)item!["text"];
            if (text is null)
            {
                continue;
            }
            var asked = (string)item["asked"]!;
            var folded = TextFold.Of(text);
            var foldedAsked = TextFold.Of(asked);
            Assert.True(folded.Contains(foldedAsked, StringComparison.Ordinal) == (bool)item["contains"]!,
                $"'{text}' contains '{asked}': folded '{folded}' against '{foldedAsked}'.");
            Assert.True(folded.StartsWith(foldedAsked, StringComparison.Ordinal) == (bool)item["starts"]!,
                $"'{text}' starts with '{asked}': folded '{folded}' against '{foldedAsked}'.");
        }
    }

    [Fact]
    public void Folding_is_idempotent()
    {
        foreach (var item in Cases())
        {
            foreach (var value in new[] { (string?)item!["text"], (string?)item["asked"] })
            {
                if (value is null)
                {
                    continue;
                }
                var once = TextFold.Of(value);
                Assert.Equal(once, TextFold.Of(once));
            }
        }
    }

    [Fact]
    public void Composed_and_decomposed_letters_and_reordered_marks_fold_alike()
    {
        Assert.Equal(TextFold.Of("Café"), TextFold.Of("Cafe\u0301"));
        Assert.Equal(TextFold.Of("Å"), TextFold.Of("A\u030A"));
        Assert.Equal(TextFold.Of("e\u0301\u0323"), TextFold.Of("e\u0323\u0301"));
        Assert.Equal(TextFold.Of("Æ"), TextFold.Of("æ"));
        Assert.Equal(TextFold.Of("ΟΔΟΣ"), TextFold.Of("οδος"));
        Assert.Equal(TextFold.Of("ẞ"), TextFold.Of("ß"));
        Assert.NotEqual(TextFold.Of("Cafe"), TextFold.Of("Café"));
        Assert.NotEqual(TextFold.Of("STRASSE"), TextFold.Of("Straße"));
        Assert.NotEqual(TextFold.Of("istanbul"), TextFold.Of("İstanbul"));
    }

    [Fact]
    public void Hangul_decomposes_and_composes_algorithmically()
    {
        Assert.Equal("한글", TextFold.Of("한글"));
        Assert.Equal(TextFold.Of("가"), TextFold.Of("\u1100\u1161"));
        Assert.Equal(TextFold.Of("각"), TextFold.Of("\u1100\u1161\u11A8"));
        Assert.Equal("가", TextFold.Of("\u1100\u1161"));
        Assert.Equal("각", TextFold.Of("\u1100\u1161\u11A8"));
    }

    [Fact]
    public void Lone_surrogates_are_copied_unchanged()
    {
        Assert.Equal("\uD800", TextFold.Of("\uD800"));
        Assert.Equal("a\uDC00b", TextFold.Of("a\uDC00b"));
        Assert.Equal("\uD800æ\uDFFF", TextFold.Of("\uD800Æ\uDFFF"));
        Assert.Equal("café\uD83D", TextFold.Of("CAFÉ\uD83D"));
    }

    [Fact]
    public void Low_characters_take_the_fast_path()
    {
        Assert.Same("hello, world!", TextFold.Of("hello, world!"));
        Assert.Equal("hello, world!", TextFold.Of("Hello, world!"));
        Assert.Equal("æøå", TextFold.Of("ÆØÅ"));
        Assert.Equal("straße", TextFold.Of("STRAßE"));
    }
}
