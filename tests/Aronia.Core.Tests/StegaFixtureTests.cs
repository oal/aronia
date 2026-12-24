using System.Text.Json.Nodes;
using Aronia.Content;

namespace Aronia.Core.Tests;

/// <summary>
/// The shared stega fixtures in tests/fixtures/stega, also run by <c>@aronia-cms/preview</c>'s tests
/// (<c>packages/preview/test/stega.test.ts</c>): the engine marks, reads and cleans what the overlay's codec does
/// (docs/spec/07-frontend.md#stega).
/// </summary>
public sealed class StegaFixtureTests
{
    public static TheoryData<string> EncodeCases() => Names("encode");

    public static TheoryData<string> EncodeBeforeCases() => Names("encodeBefore");

    public static TheoryData<string> DecodeCases() => Names("decode");

    public static TheoryData<string> NestedCases() => Names("nested");

    [Theory]
    [MemberData(nameof(EncodeCases))]
    public void Marks_like_the_overlay(string name)
    {
        var c = Case("encode", name);
        Assert.Equal((string)c["marked"]!, Stega.Mark((string)c["value"]!, (string)c["address"]!));
    }

    [Theory]
    [MemberData(nameof(EncodeBeforeCases))]
    public void Marks_a_block_before_its_text_like_the_overlay(string name)
    {
        var c = Case("encodeBefore", name);
        var value = (string)c["value"]!;
        var marked = Stega.MarkBefore(value, (string)c["address"]!);
        Assert.Equal((string)c["marked"]!, marked);
        if (value.Length > 0 && !value.Contains(Stega.Delimiter, StringComparison.Ordinal))
        {
            Assert.Equal((string)c["address"]!, Stega.Decode(marked));
            Assert.Equal(value, Stega.Clean(marked));
        }
    }

    [Theory]
    [MemberData(nameof(DecodeCases))]
    public void Reads_and_cleans_like_the_overlay(string name) => ReadsAndCleans(Case("decode", name));

    [Theory]
    [MemberData(nameof(NestedCases))]
    public void A_mark_inside_another_is_read_and_cleaned_like_the_overlay_and_none_is_stored(string name)
    {
        var c = Case("nested", name);
        ReadsAndCleans(c);
        var stored = Stega.Unmark((string)c["input"]!);
        Assert.Equal((string)c["unmarked"]!, stored);
        Assert.Null(Stega.Decode(stored));
        Assert.Same(stored, Stega.Unmark(stored));
    }

    private static void ReadsAndCleans(JsonNode c)
    {
        var input = (string)c["input"]!;
        Assert.Equal((string?)c["address"], Stega.Decode(input));
        Assert.Equal((string)c["clean"]!, Stega.Clean(input));
        var expected = c["split"]!.AsArray().Select(s => new Stega.Segment((string)s!["text"]!, (string?)s["address"])).ToList();
        Assert.Equal(expected, Stega.Split(input));
    }

    [Fact]
    public void Unmark_drops_the_marks_that_are_addresses_and_keeps_anything_else()
    {
        foreach (var c in Load()["decode"]!.AsArray())
        {
            var unmarked = Stega.Unmark((string)c!["input"]!);
            Assert.Null(Stega.Decode(unmarked));
            Assert.Equal((string)c["clean"]!, Stega.Clean(unmarked));
        }
        // Junk is text someone may have meant: writes keep it.
        Assert.Equal("a\u2064\u200b\u2064b", Stega.Unmark("a\u2064\u200b\u2064b"));
        Assert.Equal("By Kari on Monday", Stega.Unmark($"By {Stega.Mark("Kari", "e1:en:author")} on {Stega.Mark("Monday", "e1:en:day")}"));
        Assert.Same("plain", Stega.Unmark("plain"));
    }

    [Fact]
    public void Unmark_leaves_no_address_however_marks_are_cut_and_put_inside_each_other()
    {
        var random = new Random(20261223);
        string[] addresses = ["a:b:c", "e1:en:title", "e1:nb:t\u00edtulo", "e2:en:\u540d"];
        for (var round = 0; round < 20_000; round++)
        {
            var value = "";
            for (var step = random.Next(1, 9); step > 0; step--)
            {
                var piece = random.Next(6) switch
                {
                    0 => "\u2064",
                    1 => "\u200b",
                    2 => "x",
                    _ => Stega.Encode(addresses[random.Next(addresses.Length)]),
                };
                value = value.Insert(random.Next(value.Length + 1), piece);
            }
            var stored = Stega.Unmark(value);
            Assert.Null(Stega.Decode(stored));
            Assert.Equal(stored, Stega.Unmark(stored));
            Assert.Equal(value.Count(c => c == 'x'), stored.Count(c => c == 'x'));
            // Every delimiter left opens nothing: the rest from it on holds no address either.
            for (var at = stored.IndexOf('\u2064', StringComparison.Ordinal); at >= 0; at = stored.IndexOf('\u2064', at + 1))
            {
                Assert.Null(Stega.Decode(stored[at..]));
            }
        }
    }

    [Fact]
    [Trait("Timing", "true")]
    public void Reading_cleaning_and_unmarking_take_time_in_step_with_the_length()
    {
        var mark = Stega.Encode("a:b:c");
        var half = mark.Length / 2;
        string Times(string text, int count) => string.Concat(Enumerable.Repeat(text, count));
        string[] inputs =
        [
            // One mark inside the next, tens of thousands deep.
            Times(mark[..half], 50_000) + Times(mark[half..], 50_000),
            // A mark that never ends, whose data grows by a character each time a mark in it is taken out.
            "\u2064" + Times(mark + "\u200c\u200d\u200c\u200c", 50_000),
            // Its first two colons are there, so only its end says that it isn't one.
            Stega.Encode("a:b:c")[..^1] + Times(mark + "\u2060\u200b\u200b\u200b", 50_000),
            Times("\u2064", 1_000_000),
            "\u2064" + Times("\u200c", 1_000_000) + "\u2064",
            Times("\u2064\u200c", 500_000),
        ];
        foreach (var input in inputs)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            Assert.Null(Stega.Decode(Stega.Unmark(input)));
            Assert.DoesNotContain('\u2064', Stega.Clean(input));
            Stega.Split(input);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"{input.Length} characters took {watch.Elapsed}");
        }
    }

    [Fact]
    public void Round_trips_every_address()
    {
        foreach (var c in Load()["encode"]!.AsArray())
        {
            var value = (string)c!["value"]!;
            if (value.Length == 0 || value.Contains(Stega.Delimiter, StringComparison.Ordinal))
            {
                continue;
            }
            var marked = Stega.Mark(value, (string)c["address"]!);
            Assert.Equal((string)c["address"]!, Stega.Decode(marked));
            Assert.Equal(value, Stega.Clean(marked));
            // Trimming keeps the mark: none of its characters is whitespace.
            Assert.EndsWith(Stega.Delimiter.ToString(), marked.Trim(), StringComparison.Ordinal);
        }
    }

    private static TheoryData<string> Names(string group)
    {
        var data = new TheoryData<string>();
        foreach (var item in Load()[group]!.AsArray())
        {
            data.Add((string)item!["name"]!);
        }
        return data;
    }

    private static JsonNode Case(string group, string name) => Load()[group]!.AsArray().Single(c => (string)c!["name"]! == name)!;

    private static JsonNode Load()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Aronia.slnx")))
            {
                return JsonNode.Parse(File.ReadAllText(Path.Combine(dir.FullName, "tests", "fixtures", "stega", "cases.json")))!;
            }
        }
        throw new InvalidOperationException("The repository root (Aronia.slnx) wasn't found.");
    }
}
