using System.Text;
using System.Text.Json.Nodes;
using Aronia.Query;

namespace Aronia.Core.Tests;

/// <summary>Finding a snippet's section does not copy the snippet source text.</summary>
public sealed class SearchSectionsAllocationTests(ITestOutputHelper output)
{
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
