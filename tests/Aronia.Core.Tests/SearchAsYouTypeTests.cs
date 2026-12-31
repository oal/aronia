using System.Text.Json.Nodes;
using Aronia.Query;

namespace Aronia.Core.Tests;

/// <summary>Search as you type and the sections of snippets (docs/spec/06-api.md#as-built-m4-b-preview-stacks-batch-and-search).</summary>
public sealed class SearchAsYouTypeTests
{
    [Theory]
    [InlineData("searchin", "", "searchin")]
    [InlineData("ro", "", "ro")]
    [InlineData("shared drafts and chan", "shared drafts and", "chan")]
    [InlineData("\"draft history\" -restore conf", "\"draft history\" -restore", "conf")]
    [InlineData("blåbær", "", "blåbær")]
    [InlineData("vue orm", "vue", "orm")] // "or" begins the word but isn't it
    public void The_last_word_of_a_query_is_a_prefix(string text, string head, string word)
    {
        var split = SearchPrefix.Of(text);
        Assert.NotNull(split);
        Assert.Equal((head, word, $"'{word}':*"), (split.Head, split.Word, split.Prefix));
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

    private static readonly SearchRules Fields = new(
        new Dictionary<string, SearchRuleSet>(StringComparer.Ordinal)
        {
            ["article"] = new("article", [
                new SearchRule("summary", new SearchField("summary", "B", false), null),
                new SearchRule("body", new SearchField("body", "C", true), new SearchChild("body", SearchChildKind.RichText, ["callout"])),
            ]),
        },
        new Dictionary<string, SearchRuleSet>(StringComparer.Ordinal)
        {
            ["callout"] = new("callout", [new SearchRule("text", new SearchField("text", "C", true), null)]),
        });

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

    /// <summary>The section found from the document, which must be the one found from its text as the index keeps it.</summary>
    private static JsonObject? Section(JsonObject document, SearchRules fields, JsonObject snippet, IReadOnlyList<string> tags)
    {
        var source = SearchSections.SourceOf(document.ToJsonString(), fields, "article");
        var found = SearchSections.Find(source, snippet, tags);
        Assert.Equal(found?.ToJsonString(), SearchSections.Find(SnippetSource.Stored(source.Text, source.OutlineJson()), snippet, tags)?.ToJsonString());
        return found;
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
        var section = Section(Body(), Fields, Snippet("Anchored routes A route follows its page when it [moves]. Moving a parent"), []);
        Assert.NotNull(section);
        Assert.Equal("body", (string?)section["field"]);
        Assert.Equal(0, (int)section["index"]!);
        Assert.Equal("Anchored routes", (string?)section["heading"]);
        Assert.Equal(2, (int)section["level"]!);

        // In a list, in a component, and below a heading whose text comes again: the position tells them apart.
        Assert.Equal(0, (int)Section(Body(), Fields, Snippet("[Moving] a parent moves its children."), [])!["index"]!);
        Assert.Equal("Redirects", (string?)Section(Body(), Fields, Snippet("An old path [redirects] to the new one."), [])!["heading"]);
        Assert.Equal(2, (int)Section(Body(), Fields, Snippet("The same [heading] twice."), [])!["index"]!);

        // The first match counts, in a later fragment too; a match that is a heading is its own section.
        Assert.Equal("Redirects", (string?)Section(Body(), Fields, Snippet("Every page has … old path [redirects] to the [new] one"), [])!["heading"]);
        Assert.Equal(1, (int)Section(Body(), Fields, Snippet("children. [Redirects] An old path"), [])!["index"]!);
    }

    [Fact]
    public void A_snippet_without_a_section_has_none()
    {
        // Above the first heading, in a field that isn't rich text, without matches, or not in the text at all.
        Assert.Null(Section(Body(), Fields, Snippet("Every [page] has a path."), []));
        Assert.Null(Section(Body(), Fields, Snippet("How [pages] get their addresses."), []));
        Assert.Null(Section(Body(), Fields, Snippet("Every page has a path."), []));
        Assert.Null(Section(Body(), Fields, Snippet("Nothing [like] this"), []));
        Assert.Null(Section(Document(null), Fields, Snippet("[Routes]"), []));
    }

    [Fact]
    public void A_fragment_with_tags_is_placed_as_ts_headline_gives_it_back()
    {
        // ts_headline gives what its parser reads as a tag back as a space: "Wrap <App> to use" is "Wrap   to use".
        var document = Document(null,
            Heading(2, "Install"), Paragraph("Add the package because it is installed."),
            Heading(2, "Usage"), Paragraph("Wrap <App> to use the router; IPage<T> pages use it too."));
        string[] tags = ["<App>", "<T>"];
        var section = Section(document, Fields, Snippet("Install Add the package because it is installed. Usage Wrap   to [use] the router; IPage  pages [use] it too."), tags);
        Assert.Equal("Usage", (string?)section!["heading"]);

        // A match that can't be placed with its fragment, and is in the text more than once, names no section rather than a wrong one.
        Assert.Null(Section(document, Fields, Snippet("something else entirely to [use]"), tags));
    }

    [Fact]
    public void Only_what_the_parser_read_as_a_tag_is_a_space()
    {
        // "Func<T, bool>" isn't a tag to Postgres (a comma can't be in one), so ts_headline keeps it and so does the text the
        // snippet is looked for in: the match is placed under its own heading, not under the other "bool".
        var document = Document(null,
            Heading(2, "Filters"), Paragraph("Pass a Func<T, bool> predicate."),
            Heading(2, "Types"), Paragraph("A bool field is a checkbox."));
        var section = Section(document, Fields, Snippet("Filters Pass a Func<T, [bool]> predicate. Types A"), []);
        Assert.Equal("Filters", (string?)section!["heading"]);
    }

    [Fact]
    public void A_heading_with_its_own_anchor_names_it()
    {
        var heading = Heading(2, "Anchored routes");
        ((JsonObject)heading["attrs"]!)["id"] = "anchors";
        var document = Document(null, heading, Paragraph("A route follows its page when it moves."));
        var section = Section(document, Fields, Snippet("A route follows its page when it [moves]."), []);
        Assert.Equal("anchors", (string?)section!["id"]);
        Assert.False(Section(Body(), Fields, Snippet("[Moving] a parent moves its children."), [])!.ContainsKey("id"));
    }

    [Fact]
    public void A_very_long_heading_is_named_by_its_beginning()
    {
        // Cut between characters, never inside one.
        var heading = Heading(2, new string('a', SearchSections.HeadingLength - 1) + "\U0001F992" + new string('b', 100_000));
        ((JsonObject)heading["attrs"]!)["id"] = new string('c', SearchSections.HeadingLength + 1);
        var document = Document("The pages move.", heading);
        var source = SearchSections.SourceOf(document.ToJsonString(), Fields, "article");
        var section = Assert.Single(source.Outline).Section!;
        Assert.Equal(new string('a', SearchSections.HeadingLength - 1), section.Heading);
        Assert.Null(section.Id);
        Assert.InRange(source.OutlineJson().Length, 1, SearchSections.HeadingLength + 100);
    }

    [Fact]
    public void A_title_that_stands_in_for_an_empty_text_is_under_no_heading()
    {
        var document = Document(null, Heading(2, "\uE000\uE001"));
        document["sys"] = new JsonObject { ["title"] = "Moving pages" };
        var source = SearchSections.SourceOf(document.ToJsonString(), Fields, "article");
        Assert.Equal("Moving pages", source.Text);
        Assert.Empty(source.Outline);
        Assert.Null(Section(document, Fields, Snippet("[Moving] pages"), []));
    }

    [Fact]
    public void A_document_is_read_however_deep_it_was_written()
    {
        JsonNode node = Paragraph("Far down.");
        for (var i = 0; i < 400; i++)
        {
            node = new JsonObject { ["type"] = "blockquote", ["content"] = new JsonArray(node) };
        }
        Assert.Equal("Far down.", SearchSections.SourceOf(Document(null, (JsonObject)node).ToJsonString(), Fields, "article").Text);
    }

    [Fact]
    public void A_fragment_that_spans_blocks_is_placed_by_its_match()
    {
        // ts_headline joins blocks with a space, so a fragment can start in one block and match in the next.
        var section = Section(Body(), Fields, Snippet("a path. Anchored routes A [route] follows"), []);
        Assert.Equal("Anchored routes", (string?)section!["heading"]);
    }

    [Fact]
    public void Rich_text_stops_at_embedded_components_and_a_nested_field_uses_the_heading_above_its_component()
    {
        var document = new JsonObject
        {
            ["sys"] = new JsonObject { ["title"] = "Routes" },
            ["fields"] = new JsonObject
            {
                ["body"] = new JsonObject
                {
                    ["type"] = "doc",
                    ["content"] = new JsonArray(
                        Heading(2, "Before"),
                        Paragraph("Outer words."),
                        new JsonObject
                        {
                            ["type"] = "component",
                            ["attrs"] = new JsonObject
                            {
                                ["componentType"] = "callout",
                                ["fields"] = new JsonObject { ["text"] = new JsonObject { ["type"] = "doc", ["content"] = new JsonArray(Paragraph("Inner words.")) } },
                            },
                        }),
                },
            },
        };
        var outerOnly = SearchSections.SourceOf(document.ToJsonString(), SearchRules.Of("article", new SearchField("body", "C", true)), "article");
        Assert.Equal("Before Outer words.", outerOnly.Text);
        // With the component's own field searchable, its text is read where the component sits, under the heading above it.
        var withComponent = SearchSections.SourceOf(document.ToJsonString(), Fields, "article");
        Assert.Equal("Before Outer words. Inner words.", withComponent.Text);
        var section = Section(document, Fields, Snippet("Inner [words]."), []);
        Assert.Equal("Before", (string?)section!["heading"]);
        Assert.Equal("body", (string?)section["field"]);
    }

    [Fact]
    public void Only_the_text_snippets_are_excerpted_from_is_placed()
    {
        // Far more text than SourceLength: a match inside it is placed, one past it isn't (storage never excerpts from there).
        var filler = string.Join(' ', Enumerable.Repeat("lorem ipsum dolor", SearchSections.SourceLength / 10));
        var document = Document(null, Heading(2, "Early"), Paragraph("An early needle."), Paragraph(filler), Heading(2, "Late"), Paragraph("A late haystack."));
        Assert.Equal("Early", (string?)Section(document, Fields, Snippet("An early [needle]."), [])!["heading"]);
        Assert.Null(Section(document, Fields, Snippet("A late [haystack]."), []));
    }

    [Fact]
    public void The_text_has_every_searchable_field_and_its_title_when_they_are_empty()
    {
        JsonObject Of(JsonObject fields) => new() { ["sys"] = new JsonObject { ["title"] = "The title" }, ["fields"] = fields };
        string Text(JsonObject fields) => SearchSections.SourceOf(Of(fields).ToJsonString(), Fields, "article").Text;
        var body = new JsonObject { ["type"] = "doc", ["content"] = new JsonArray(Paragraph("One."), Paragraph("Two.")) };
        Assert.Equal("Summary One. Two.", Text(new JsonObject { ["summary"] = "Summary", ["body"] = body.DeepClone() }));
        // An empty field keeps its space, as Postgres' concat_ws has it; one that isn't there has none.
        Assert.Equal(" One. Two.", Text(new JsonObject { ["summary"] = "", ["body"] = body.DeepClone() }));
        Assert.Equal("One. Two.", Text(new JsonObject { ["summary"] = null, ["body"] = body.DeepClone() }));
        Assert.Equal("The title", Text(new JsonObject { ["summary"] = "" }));
        Assert.Equal("The title", Text([]));
        Assert.Equal(SearchSections.SourceLength, Text(new JsonObject { ["summary"] = new string('a', SearchSections.SourceLength + 5) }).Length);
    }

    [Fact]
    public void A_stamp_changes_with_what_is_searched()
    {
        string Stamp(params SearchField[] fields) => SearchSections.Stamp(SearchRules.Of("article", fields));
        var one = Stamp(new SearchField("summary", "B", false), new SearchField("body", "C", true));
        Assert.Equal(one, Stamp(new SearchField("summary", "A", false), new SearchField("body", "C", true)));
        Assert.NotEqual(one, Stamp(new SearchField("body", "C", true)));
        Assert.NotEqual(one, Stamp(new SearchField("body", "C", true), new SearchField("summary", "B", false)));
    }
}
