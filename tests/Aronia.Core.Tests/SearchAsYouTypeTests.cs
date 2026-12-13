using System.Text.Json.Nodes;
using Aronia.Query;

namespace Aronia.Core.Tests;

/// <summary>Search as you type and the sections of snippets (docs/spec/06-api.md#search).</summary>
public sealed class SearchAsYouTypeTests
{
    [Theory]
    [InlineData("searchin", "", "'searchin':* | 'searchi' | 'search' | 'searc' | 'sear'")]
    [InlineData("configuratio", "", "'configuratio':* | 'configurati' | 'configurat' | 'configura' | 'configur' | 'configu'")]
    [InlineData("route", "", "'route':* | 'rout'")]
    [InlineData("ro", "", "'ro':*")]
    [InlineData("shared drafts and chan", "shared drafts and", "'chan':*")]
    [InlineData("\"draft history\" -restore conf", "\"draft history\" -restore", "'conf':*")]
    [InlineData("blåbær", "", "'blåbær':* | 'blåbæ' | 'blåb'")]
    [InlineData("vue orm", "vue", "'orm':*")] // "or" begins the word but isn't it
    public void The_last_word_of_a_query_is_a_prefix_or_a_shortening(string text, string head, string last)
    {
        var split = SearchPrefix.Of(text);
        Assert.NotNull(split);
        Assert.Equal(head, split.Head);
        Assert.Equal(last, split.Last);
        // The prefix for the configuration without stop words: the word as typed.
        Assert.Equal($"'{text[(text.LastIndexOf(' ') + 1)..]}':*", split.Prefix);
    }

    [Theory]
    [InlineData("routes ")] // a finished word
    [InlineData("\"draft hist")] // inside a phrase
    [InlineData("\"draft history\"")] // a finished phrase
    [InlineData("routes -dra")] // an excluded word
    [InlineData("routes or")] // the operator
    [InlineData("react or vu")] // after the operator: AND would undo its OR
    [InlineData("react OR  vu")]
    [InlineData("a")] // too short
    [InlineData("foo-ba")] // not after a space
    [InlineData("c#")] // not a word
    [InlineData("")]
    public void A_query_whose_last_word_isnt_unfinished_has_no_prefix(string text) => Assert.Null(SearchPrefix.Of(text));

    private static readonly SearchField[] Fields = [new("summary", "B", false), new("body", "C", true)];

    private static JsonObject Text(string text) => new() { ["type"] = "text", ["text"] = text };

    private static JsonObject Paragraph(string text) => new() { ["type"] = "paragraph", ["content"] = new JsonArray(Text(text)) };

    private static JsonObject Heading(int level, string text) => new() { ["type"] = "heading", ["attrs"] = new JsonObject { ["level"] = level }, ["content"] = new JsonArray(Text(text)) };

    private static JsonObject Document(string? summary, params JsonNode[] blocks) => new()
    {
        ["sys"] = new JsonObject { ["title"] = "Routes" },
        ["fields"] = new JsonObject
        {
            ["summary"] = summary,
            ["body"] = new JsonObject { ["type"] = "doc", ["content"] = new JsonArray(blocks) },
        },
    };

    /// <summary>A snippet as the Query API returns it: <c>[match]</c> marks a match.</summary>
    private static JsonObject Snippet(string marked)
    {
        var text = new System.Text.StringBuilder();
        var matches = new JsonArray();
        var start = 0;
        foreach (var c in marked)
        {
            if (c == '[')
            {
                start = text.Length;
            }
            else if (c == ']')
            {
                matches.Add((JsonNode)new JsonObject { ["start"] = start, ["end"] = text.Length });
            }
            else
            {
                text.Append(c);
            }
        }
        return new JsonObject { ["text"] = text.ToString(), ["matches"] = matches };
    }

    private static JsonObject Body() => Document("How pages get their addresses.",
        Paragraph("Every page has a path."),
        Heading(2, "Anchored routes"),
        Paragraph("A route follows its page when it moves."),
        new JsonObject
        {
            ["type"] = "bulletList",
            ["content"] = new JsonArray(new JsonObject { ["type"] = "listItem", ["content"] = new JsonArray(Paragraph("Moving a parent moves its children.")) }),
        },
        Heading(3, "Redirects"),
        new JsonObject
        {
            ["type"] = "component",
            ["attrs"] = new JsonObject { ["componentType"] = "callout", ["fields"] = new JsonObject { ["text"] = new JsonObject { ["type"] = "doc", ["content"] = new JsonArray(Paragraph("An old path redirects to the new one.")) } } },
        },
        Heading(2, "Anchored routes"),
        Paragraph("The same heading twice."));

    [Fact]
    public void A_snippet_is_placed_under_the_heading_above_its_first_match()
    {
        var section = SearchSections.Find(Body(), Fields, Snippet("Anchored routes A route follows its page when it [moves]. Moving a parent"));
        Assert.NotNull(section);
        Assert.Equal("body", (string?)section["field"]);
        Assert.Equal(0, (int)section["index"]!);
        Assert.Equal("Anchored routes", (string?)section["heading"]);
        Assert.Equal(2, (int)section["level"]!);

        // In a list, in a component, and below a heading whose text comes again: the position tells them apart.
        Assert.Equal(0, (int)SearchSections.Find(Body(), Fields, Snippet("[Moving] a parent moves its children."))!["index"]!);
        Assert.Equal("Redirects", (string?)SearchSections.Find(Body(), Fields, Snippet("An old path [redirects] to the new one."))!["heading"]);
        Assert.Equal(2, (int)SearchSections.Find(Body(), Fields, Snippet("The same [heading] twice."))!["index"]!);

        // The first match counts, in a later fragment too; a match that is a heading is its own section.
        Assert.Equal("Redirects", (string?)SearchSections.Find(Body(), Fields, Snippet("Every page has … old path [redirects] to the [new] one"))!["heading"]);
        Assert.Equal(1, (int)SearchSections.Find(Body(), Fields, Snippet("children. [Redirects] An old path"))!["index"]!);
    }

    [Fact]
    public void A_snippet_without_a_section_has_none()
    {
        // Above the first heading, in a field that isn't rich text, without matches, or not in the text at all.
        Assert.Null(SearchSections.Find(Body(), Fields, Snippet("Every [page] has a path.")));
        Assert.Null(SearchSections.Find(Body(), Fields, Snippet("How [pages] get their addresses.")));
        Assert.Null(SearchSections.Find(Body(), Fields, Snippet("Every page has a path.")));
        Assert.Null(SearchSections.Find(Body(), Fields, Snippet("Nothing [like] this")));
        Assert.Null(SearchSections.Find(Document(null), Fields, Snippet("[Routes]")));
    }

    [Fact]
    public void A_fragment_with_tags_is_placed_as_ts_headline_gives_it_back()
    {
        // ts_headline gives what its parser reads as a tag back as a space: "Wrap <App> to use" is "Wrap   to use".
        var document = Document(null,
            Heading(2, "Install"), Paragraph("Add the package because it is installed."),
            Heading(2, "Usage"), Paragraph("Wrap <App> to use the router; IPage<T> pages use it too."));
        var section = SearchSections.Find(document, Fields, Snippet("Install Add the package because it is installed. Usage Wrap   to [use] the router; IPage  pages [use] it too."));
        Assert.Equal("Usage", (string?)section!["heading"]);

        // A match that can't be placed with its fragment, and is in the text more than once, names no section rather than a wrong one.
        Assert.Null(SearchSections.Find(document, Fields, Snippet("something else entirely to [use]")));
    }

    [Fact]
    public void A_fragment_that_spans_blocks_is_placed_by_its_match()
    {
        // ts_headline joins blocks with a space, so a fragment can start in one block and match in the next.
        var section = SearchSections.Find(Body(), Fields, Snippet("a path. Anchored routes A [route] follows"));
        Assert.Equal("Anchored routes", (string?)section!["heading"]);
    }
}
