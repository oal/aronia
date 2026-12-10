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
    public void Reads_and_cleans_like_the_overlay(string name)
    {
        var c = Case("decode", name);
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
