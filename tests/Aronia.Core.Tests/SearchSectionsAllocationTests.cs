using System.Text;
using System.Text.Json.Nodes;
using Aronia.Query;
using Aronia.Reading;

namespace Aronia.Core.Tests;

/// <summary>Finding a snippet's section does not copy the snippet source text.</summary>
public sealed class SearchSectionsAllocationTests(ITestOutputHelper output)
{
    [Fact]
    public void Finding_a_section_maps_matches_across_tags_as_before()
    {
        var first = new SnippetSection("body", 0, "first", 2, null);
        var second = new SnippetSection("body", 1, "second", 2, null);
        // A match that lands on the space standing for a tag maps to the tag's first character.
        var tagged = new SnippetSource("ab<TAG>cd", [new SnippetMark(0, first), new SnippetMark(3, second)]);
        var found = SearchSections.Find(tagged, new JsonObject { ["text"] = " ", ["matches"] = new JsonArray(new JsonObject { ["start"] = 0, ["end"] = 1 }) }, ["<TAG>"]);
        Assert.Equal("first", (string?)found!["heading"]);

        // Consecutive tags each lose their length, and the word after them maps past both.
        var consecutive = new SnippetSource("x<B><I>yy", [new SnippetMark(0, first), new SnippetMark(7, second)]);
        var after = SearchSections.Find(consecutive, new JsonObject { ["text"] = "yy", ["matches"] = new JsonArray(new JsonObject { ["start"] = 0, ["end"] = 2 }) }, ["<B>", "<I>"]);
        Assert.Equal("second", (string?)after!["heading"]);

        // A tag the parser listed but that isn't in the text is left out.
        var plain = new SnippetSource("ab", [new SnippetMark(0, first)]);
        var skipped = SearchSections.Find(plain, new JsonObject { ["text"] = "ab", ["matches"] = new JsonArray(new JsonObject { ["start"] = 0, ["end"] = 2 }) }, ["<none>"]);
        Assert.Equal("first", (string?)skipped!["heading"]);

        // An empty source has nothing to place.
        var empty = new SnippetSource("", [new SnippetMark(0, first)]);
        Assert.Null(SearchSections.Find(empty, new JsonObject { ["text"] = "a", ["matches"] = new JsonArray(new JsonObject { ["start"] = 0, ["end"] = 1 }) }, ["<B>"]));
    }

    [Fact]
    public void Finding_a_section_allocates_no_copy_of_the_source_text()
    {
        var source = new StringBuilder();
        var headlined = new StringBuilder();
        var tags = new List<string>();
        string[] markup = ["<span class=\"mark\">", "</span>"];
        while (source.Length < 20_000)
        {
            source.Append("text ");
            headlined.Append("text ");
            foreach (var tag in markup)
            {
                tags.Add(tag);
                source.Append(tag);
                headlined.Append(' ');
            }
            source.Append("harbour ");
            headlined.Append("harbour ");
        }
        source.Append("needle");
        headlined.Append("needle");
        var snippetText = "harbour needle";
        var snippet = new JsonObject
        {
            ["text"] = snippetText,
            ["matches"] = new JsonArray(new JsonObject { ["start"] = snippetText.IndexOf("needle", StringComparison.Ordinal), ["end"] = snippetText.Length }),
        };
        var snippetSource = SnippetSource.Stored(source.ToString(), """[[0, "body", 0, "Heading", 2]]""");

        for (var i = 0; i < 5; i++)
        {
            Assert.NotNull(SearchSections.Find(snippetSource, snippet, tags));
        }
        const int Iterations = 50;
        long Measure(IReadOnlyList<string> given)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < Iterations; i++)
            {
                Assert.NotNull(SearchSections.Find(snippetSource, snippet, given));
            }
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }
        output.WriteLine($"no tags: {Measure([])} bytes, 2 tags: {Measure(tags.Take(2).ToArray())} bytes, all tags: {Measure(tags)} bytes over {Iterations} calls");
        var allocated = Measure(tags);
        Assert.True(allocated < 16_000 * Iterations, $"Finding a section allocated {allocated} bytes over {Iterations} calls");
    }
}
