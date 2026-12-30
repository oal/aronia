using Aronia.Query;

namespace Aronia.Sqlite.Tests;

/// <summary>SQLite's search excerpts: the same words and bounds with a shared stem cache across hits.</summary>
public sealed class SearchExcerptTests
{
    private static readonly string[] Texts = Enumerable.Range(0, 8).Select(i =>
    {
        var random = new Random(100 + i);
        var words = "the harbour is where a boat can stop and the river meets the sea".Split(' ');
        var parts = new List<string>();
        var length = 0;
        while (length < 20_000)
        {
            var word = words[random.Next(words.Length)];
            parts.Add(i % 3 == 0 ? word.ToUpperInvariant() : word);
            length += word.Length + 1;
        }
        var joined = string.Join(" ", parts);
        return joined[..Math.Min(joined.Length, 20_000)];
    }).ToArray();

    [Fact]
    public void The_shared_word_cache_keeps_the_same_excerpts_as_fresh_searches()
    {
        const int MaxWords = 30, MinWords = 12;
        var expected = Texts.Select(text => new SearchTerms("english", "harbour", "har").Excerpt(text, MaxWords, MinWords)).ToArray();
        var shared = new SearchTerms("english", "harbour", "har");
        for (var warm = 0; warm < 2; warm++)
        {
            for (var i = 0; i < Texts.Length; i++)
            {
                Assert.Equal(expected[i], shared.Excerpt(Texts[i], MaxWords, MinWords));
            }
        }
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < Texts.Length; i++)
        {
            Assert.Equal(expected[i], shared.Excerpt(Texts[i], MaxWords, MinWords));
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(allocated < 100_000 * Texts.Length, $"8 excerpts allocated {allocated} bytes");
        // The first text is all upper case, and marks keep the text's own case.
        Assert.Contains(SearchSnippets.Start + "HARBOUR" + SearchSnippets.Stop, expected[0], StringComparison.Ordinal);
    }

    [Fact]
    public void A_snippet_marks_case_non_ascii_prefix_forms_and_leaves_stop_words_plain()
    {
        Assert.Equal($"Un {SearchSnippets.Start}café{SearchSnippets.Stop}.",
            new SearchTerms("simple", "café").Excerpt("Un café.", 30, 12));
        Assert.Equal($"Le {SearchSnippets.Start}harbour{SearchSnippets.Stop} de mer.",
            new SearchTerms("english", "har", "har").Excerpt("Le harbour de mer.", 30, 12));
        Assert.Equal($"Le {SearchSnippets.Start}Harbour{SearchSnippets.Stop} de mer.",
            new SearchTerms("english", "HARBOUR").Excerpt("Le Harbour de mer.", 30, 12));
        // A stop word is no term: the opening words come back without marks.
        Assert.Equal("The harbour is here.", new SearchTerms("english", "the").Excerpt("The harbour is here.", 30, 12));
        var longWord = new string('a', 80);
        Assert.Equal($"{SearchSnippets.Start}{longWord}{SearchSnippets.Stop}",
            new SearchTerms("simple", "a", "a").Excerpt(longWord, 30, 12));
    }
}
