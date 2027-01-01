using System.Text;
using System.Text.Json.Nodes;
using Aronia.Cli.Docs;

namespace Aronia.Cli.Tests;

/// <summary>
/// <c>aronia docs ls|search|read</c>: the documentation snapshot embedded in the CLI, its ranking, sections, fences,
/// front-end variants, accepted page forms and unknown page/anchor suggestions.
/// </summary>
public sealed class DocsCommandTests : IDisposable
{
    private readonly CliHarness _cli = new();

    public void Dispose() => _cli.Dispose();

    [Fact]
    public async Task Ls_lists_pages_with_path_title_and_summary_and_filters_by_prefix()
    {
        var library = DocLibrary.Embedded;
        var all = await _cli.RunAsync("docs", "ls");
        var data = all.Ok().Json["data"]!;
        var pages = data["pages"]!.AsArray();
        Assert.True(pages.Count >= 100);
        Assert.Equal(library.Pages.Count, pages.Count);
        Assert.Equal(pages.Count, (int)data["count"]!);
        for (var i = 0; i < library.Pages.Count; i++)
        {
            Assert.Equal(library.Pages[i].Id, (string?)pages[i]!["path"]);
            Assert.Equal(library.Pages[i].Title, (string?)pages[i]!["title"]);
            Assert.Equal(library.Pages[i].Summary, (string?)pages[i]!["summary"]);
        }
        Assert.Equal("index", (string?)pages[0]!["path"]);
        Assert.All(pages, page =>
        {
            Assert.False(string.IsNullOrWhiteSpace((string?)page!["path"]));
            Assert.False(string.IsNullOrWhiteSpace((string?)page["title"]));
        });
        Assert.DoesNotContain(pages, page => ((string?)page!["path"])!.StartsWith("compare", StringComparison.Ordinal));
        Assert.DoesNotContain(pages, page => ((string?)page!["path"])!.StartsWith("tags", StringComparison.Ordinal));

        var topics = (await _cli.RunAsync("docs", "ls", "topics/content")).Ok();
        var matching = topics.Json["data"]!["pages"]!.AsArray();
        var expectedTopics = library.Pages.Where(page => page.Id.StartsWith("topics/content", StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.Equal(expectedTopics.Select(page => page.Id), matching.Select(page => (string?)page!["path"]));
        Assert.All(matching, page => Assert.StartsWith("topics/content", (string?)page!["path"], StringComparison.Ordinal));

        var renderPages = library.Pages.Where(page => page.Id.StartsWith("tutorial/render", StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.NotEmpty(renderPages);
        var expectedText = new StringBuilder();
        foreach (var page in renderPages)
        {
            expectedText.Append(page.Id).Append("  ").Append(page.Title).Append('\n');
            if (page.Summary.Length > 0)
            {
                expectedText.Append("  ").Append(page.Summary).Append('\n');
            }
        }
        var text = (await _cli.RunAsync("docs", "ls", "tutorial/render", "--text")).Ok().Out;
        Assert.Equal(expectedText.ToString().TrimEnd(), text.TrimEnd('\n'));

        var none = (await _cli.RunAsync("docs", "ls", "no-such-prefix")).Ok();
        Assert.Empty(none.Json["data"]!["pages"]!.AsArray());
        Assert.Contains("No docs pages start with 'no-such-prefix'.", (await _cli.RunAsync("docs", "ls", "no-such-prefix", "--text")).Ok().Out, StringComparison.Ordinal);

        var bad = await _cli.RunAsync("docs", "ls", "../secrets");
        Assert.Equal(1, bad.ExitCode);
        Assert.Equal("badInput", (string?)bad.Json["error"]!["reason"]);
    }

    [Fact]
    public void Search_finds_identifiers_as_typed()
    {
        var library = DocLibrary.FromPages(
        [
            ("write-mode", "# Mark the type\n\n## Mark the type\n\nUse `[WriteMode]` here.\n"),
            ("content", "# Content\n\n## Fields\n\nUse `Refs<T>`, `--storage` and `ARN0012`.\n"),
        ]);
        foreach (var (query, expectedPage) in new[]
        {
            ("[WriteMode]", "write-mode"),
            ("Refs<T>", "content"),
            ("ARN0012", "content"),
            ("--storage", "content"),
        })
        {
            var hits = DocSearch.Search(library, [query], 5);
            Assert.NotEmpty(hits);
            Assert.Contains(hits, hit => hit.Page == expectedPage);
        }
    }

    [Theory]
    [InlineData("contact form", "how-to/contact-form")]
    [InlineData("define a content type", "tutorial/model-a-content-type")]
    [InlineData("deploy to production docker", "how-to/deploy")]
    [InlineData("navigation menu", "how-to/razor-front-end")]
    [InlineData("image sizes srcset razor", "ref/razor")]
    [InlineData("add a second site", "how-to/add-a-site")]
    [InlineData("backup restore sqlite", "how-to/sqlite")]
    [InlineData("redirect old url", "topics/redirects")]
    [InlineData("custom mcp tool", "how-to/add-an-mcp-tool")]
    [InlineData("cache purge on publish", "how-to/cdn")]
    [InlineData("template for a page type astro", "tutorial/render-it")]
    [InlineData("upload images in seed plan", "ref/plan-format")]
    [InlineData("signed image urls", "how-to/signed-image-urls")]
    [InlineData("translate an entry", "how-to/translate-content")]
    [InlineData("webhook signature retry", "ref/webhook-deliveries")]
    public async Task Search_finds_the_right_page_in_the_top_three(string query, string expectedPage)
    {
        var result = (await _cli.RunAsync("docs", "search", query, "--limit", "5")).Ok();
        var items = result.Json["data"]!["items"]!.AsArray();
        Assert.All(items, item =>
        {
            Assert.False(string.IsNullOrWhiteSpace((string?)item!["page"]));
            Assert.False(string.IsNullOrWhiteSpace((string?)item["title"]));
            Assert.False(string.IsNullOrWhiteSpace((string?)item["section"]));
            Assert.False(string.IsNullOrWhiteSpace((string?)item["anchor"]));
            Assert.False(string.IsNullOrWhiteSpace((string?)item["snippet"]));
            Assert.False(item.AsObject().ContainsKey("score"));
            Assert.Equal($"aronia docs read {item["page"]}#{item["anchor"]}", (string?)item["command"]);
        });
        var pages = items.Select(item => (string?)item!["page"]).ToList();
        Assert.True(pages.Take(3).Contains(expectedPage),
            $"Search '{query}' should rank {expectedPage} in the top 3; got: {string.Join(", ", pages.Take(3))}");
    }

    [Fact]
    public async Task Search_matches_page_context_and_ranks_title_and_heading_matches_first()
    {
        var library = DocLibrary.FromPages(
        [
            ("contact", "# Add a contact form\n\nLet editors build forms.\n\n## Steps\n\nAdd the fields.\n"),
            ("mention", "# Other page\n\n## Notes\n\nMention a contact form in the body.\n"),
        ]);
        var contact = DocSearch.Search(library, ["contact", "form"], 8);
        Assert.NotEmpty(contact);
        Assert.Equal("contact", contact[0].Page);
        Assert.Equal("add-a-contact-form", contact[0].Anchor);

        // The command's output keeps the same order and the default limit.
        var result = (await _cli.RunAsync("docs", "search", "the")).Ok();
        var items = result.Json["data"]!["items"]!.AsArray();
        var expected = DocSearch.Search(DocLibrary.Embedded, ["the"], 8);
        Assert.Equal(8, (int)result.Json["data"]!["limit"]!);
        Assert.Equal(expected.Count, items.Count);
        for (var i = 0; i < expected.Count; i++)
        {
            Assert.Equal(expected[i].Page, (string?)items[i]!["page"]);
            Assert.Equal(expected[i].Anchor, (string?)items[i]!["anchor"]);
        }

        var limited = (await _cli.RunAsync("docs", "search", "the", "--limit", "2")).Ok();
        Assert.Equal(2, limited.Json["data"]!["items"]!.AsArray().Count);
    }

    [Fact]
    public void Search_weighs_title_and_heading_matches_more_than_body_matches()
    {
        var library = DocLibrary.FromPages(
        [
            ("body", "# Other page\n\n## Body section\n\nAlpha appears only in this body.\n"),
            ("heading", "# Heading page\n\n## Alpha\n\nNothing else here.\n"),
            ("title", "# Alpha\n\n## Intro\n\nNothing else here either.\n"),
        ]);
        var hits = DocSearch.Search(library, ["alpha"], 10);
        Assert.Equal(5, hits.Count);
        Assert.Equal("title", hits[0].Page);
        Assert.Equal("heading", hits[1].Page);
        Assert.Equal("body", hits[2].Page);
        Assert.Equal("alpha", hits[0].Anchor);
        Assert.Equal("intro", hits[3].Anchor);
    }

    [Fact]
    public void Search_ignores_question_words_folds_plurals_and_keeps_identifiers_exact()
    {
        var library = DocLibrary.FromPages(
        [
            ("contact", "# Add a contact form\n\nLet editors build forms.\n\n## Steps\n\nAdd the fields.\n"),
            ("plural", "# Image guide\n\n## Sizes\n\nUse widths for a srcset.\n"),
            ("identifier", "# Code\n\n## Fields\n\nUse `Refs<T>` and `--storage`.\n"),
            ("parts", "# Fields\n\n## Notes\n\nRefs and storage are words, and t is a letter.\n"),
        ]);
        Assert.Equal(["add", "contact", "form"], DocSearch.QueryTerms(["how", "do", "i", "add", "a", "contact", "forms"]));
        var contact = DocSearch.Search(library, ["how", "do", "i", "add", "a", "contact", "forms"], 5);
        Assert.Equal("contact", contact[0].Page);
        Assert.Equal("add-a-contact-form", contact[0].Anchor);

        var plural = DocSearch.Search(library, ["images", "sizes"], 5);
        Assert.Equal("plural", plural[0].Page);

        var refs = DocSearch.Search(library, ["Refs<T>"], 5);
        Assert.Equal("identifier", refs[0].Page);
        var storage = DocSearch.Search(library, ["--storage"], 5);
        Assert.Equal("identifier", storage[0].Page);

        // Question words alone still search, rather than returning nothing.
        Assert.NotEmpty(DocSearch.Search(library, ["the"], 5));
    }

    [Fact]
    public void Search_falls_back_to_identifier_word_parts_only_when_the_exact_identifier_matches_nothing()
    {
        var exactLibrary = DocLibrary.FromPages(
        [
            ("exact", "# Exact\n\n## Notes\n\nUse `Aronia:Media` and `rate-limiting`.\n"),
            ("parts", "# Parts\n\n## Notes\n\nSet Aronia media and rate limiting.\n"),
        ]);
        var exactMedia = DocSearch.Search(exactLibrary, ["Aronia:Media"], 5);
        Assert.NotEmpty(exactMedia);
        Assert.Equal("exact", exactMedia[0].Page);
        Assert.DoesNotContain(exactMedia, hit => hit.Page == "parts");
        var exactRate = DocSearch.Search(exactLibrary, ["rate-limiting"], 5);
        Assert.NotEmpty(exactRate);
        Assert.Equal("exact", exactRate[0].Page);
        Assert.DoesNotContain(exactRate, hit => hit.Page == "parts");

        var fallbackLibrary = DocLibrary.FromPages(
        [
            ("rate", "# Login\n\n## Notes\n\nAdd rate limiting here.\n"),
            ("drag", "# Editor\n\n## Notes\n\nSupport drag and drop here.\n"),
            ("mail", "# People\n\n## Notes\n\nSend an email to the editor.\n"),
            ("media", "# Settings\n\n## Notes\n\nSet Aronia media base URLs.\n"),
        ]);
        Assert.Contains(DocSearch.Search(fallbackLibrary, ["rate-limiting"], 5), hit => hit.Page == "rate");
        Assert.Contains(DocSearch.Search(fallbackLibrary, ["drag-and-drop"], 5), hit => hit.Page == "drag");
        Assert.Contains(DocSearch.Search(fallbackLibrary, ["e-mail"], 5), hit => hit.Page == "mail");
        Assert.Contains(DocSearch.Search(fallbackLibrary, ["Aronia:Media"], 5), hit => hit.Page == "media");
    }

    [Fact]
    public void Search_caps_results_per_page_unless_fewer_pages_match_than_the_limit()
    {
        var manyPages = Enumerable.Range(0, 10)
            .Select(i => ($"page-{i}", $"# Page {i}\n\nForm at the top.\n\n## One\n\nform.\n\n## Two\n\nform.\n\n## Three\n\nform.\n"))
            .ToList();
        var many = DocSearch.Search(DocLibrary.FromPages(manyPages), ["form"], 12);
        Assert.Equal(12, many.Count);
        Assert.All(many.GroupBy(hit => hit.Page), group => Assert.True(group.Count() <= 2));

        var one = DocLibrary.FromPages(
        [
            ("one", "# One\n\n## First\n\nAlpha.\n\n## Second\n\nAlpha.\n\n## Third\n\nAlpha.\n"),
        ]);
        var hits = DocSearch.Search(one, ["alpha"], 3);
        Assert.Equal(3, hits.Count);
        Assert.All(hits, hit => Assert.Equal("one", hit.Page));
    }

    [Fact]
    public void Search_ranks_link_list_pages_below_the_pages_they_point_to()
    {
        var library = DocLibrary.FromPages(
        [
            ("index", "# Widgets\n\n## In this section\n\n- [Widget guide](/docs/widget)\n- [Widget reference](/docs/widget-ref)\n- [Widget FAQ](/docs/faq)\n- [Widget changelog](/docs/changelog)\n"),
            ("widget", "# Widget guide\n\n## Install\n\nWidget details.\n"),
            ("widget-ref", "# Widget reference\n\n## Options\n\nWidget options.\n"),
            ("faq", "# Widget FAQ\n\n## Questions\n\nWidget questions.\n"),
            ("changelog", "# Widget changelog\n\n## Changes\n\nWidget changes.\n"),
        ]);
        var hits = DocSearch.Search(library, ["widget"], 5);
        Assert.Equal(5, hits.Count);
        Assert.Equal("index", hits[^1].Page);
        Assert.DoesNotContain(hits.Take(4), hit => hit.Page == "index");
    }

    [Fact]
    public void Search_promotes_the_page_top_only_when_it_matches_as_many_words_as_the_best_section()
    {
        var betterLater = DocLibrary.FromPages(
        [
            ("article", "# Custom page\n\nIntro only.\n\n## Custom 404 page\n\nCustom 404 page details.\n"),
        ]);
        var notPromoted = DocSearch.Search(betterLater, ["custom", "404", "page"], 5);
        Assert.NotEmpty(notPromoted);
        Assert.Equal("custom-404-page", notPromoted[0].Anchor);

        var sameCount = DocLibrary.FromPages(
        [
            ("promoted", "# Alpha\n\n## Intro\n\nAlpha body.\n\n## Alpha\n\nAlpha alpha body.\n"),
        ]);
        var promoted = DocSearch.Search(sameCount, ["alpha", "zzz"], 5);
        Assert.Equal(3, promoted.Count);
        Assert.Equal("top", promoted[0].Anchor);
    }

    [Fact]
    public async Task Search_reports_no_matches_and_rejects_a_bad_limit()
    {
        var none = (await _cli.RunAsync("docs", "search", "zzzzqqqqxxxx", "--text")).Ok();
        Assert.Contains("No docs match 'zzzzqqqqxxxx'.", none.Out, StringComparison.Ordinal);

        var bad = await _cli.RunAsync("docs", "search", "write", "--limit", "0");
        Assert.Equal(1, bad.ExitCode);
        Assert.Equal("badInput", (string?)bad.Json["error"]!["reason"]);

        var missing = await _cli.RunAsync("docs", "search");
        Assert.Equal(1, missing.ExitCode);
        Assert.Equal("usage", (string?)missing.Json["error"]!["code"]);
    }

    [Fact]
    public void Sections_split_at_headings_not_inside_fences_and_duplicates_get_numbered_anchors()
    {
        const string markdown = """
            # Example

            Intro.

            ## First section

            Body.

            ```sh
            # Not a heading
            ## Also not a heading
            dotnet aronia docs
            ```

            ## Filtering (`where`)

            Text.

            ## Filtering (`where`)

            More.
            """;
        var parsed = DocMarkdown.Parse(markdown);
        Assert.Equal(["example", "first-section", "filtering-where", "filtering-where-2"], parsed.Headings.Select(h => h.Anchor));
        Assert.DoesNotContain(parsed.Headings, h => h.Text.Contains("Not a heading", StringComparison.Ordinal));
        var first = DocMarkdown.SectionLines(parsed, 1);
        Assert.Contains("## Also not a heading", first);
        var sections = DocSearch.Sections(DocLibrary.FromPages([("example", markdown)]));
        Assert.Equal(4, sections.Count);
        Assert.Contains("Not a heading", sections[1].Body);
    }

    [Fact]
    public void Variants_are_blockquotes_that_survive_nested_code_and_callouts_and_filter_by_frontend()
    {
        const string markdown = """
            # Page

            > **Note: not a variant**
            >
            > A callout outside variants.

            > **TanStack Start**
            >
            > ```tsx
            > // > **Astro** in code is not a variant
            > export default 1;
            > ```
            >
            > > **Note: a callout inside a variant**
            > >
            > > Nested blockquote.

            > **Astro**
            >
            > Astro text.

            > **TanStack Start and Astro**
            >
            > Shared headless text.

            > **Razor**
            >
            > Razor text.

            ```md
            > **Razor**
            > Not a variant: it is a code fence.
            ```
            """;
        var lines = markdown.Split('\n');

        var razor = DocMarkdown.FilterVariants(lines, DocMarkdown.FrontEndRazor, out var removedRazor);
        var razorText = string.Join("\n", razor);
        Assert.Equal(3, removedRazor);
        Assert.Contains("> **Razor**\n>\n> Razor text.", razorText, StringComparison.Ordinal);
        Assert.Contains("**Note: not a variant**", razorText, StringComparison.Ordinal);
        Assert.DoesNotContain("> **TanStack Start**\n>\n> ```tsx", razorText, StringComparison.Ordinal);
        Assert.DoesNotContain("> **Astro**\n>\n> Astro text.", razorText, StringComparison.Ordinal);
        Assert.DoesNotContain("> **TanStack Start and Astro**", razorText, StringComparison.Ordinal);
        Assert.Contains("Not a variant: it is a code fence.", razorText, StringComparison.Ordinal);

        var astro = DocMarkdown.FilterVariants(lines, DocMarkdown.FrontEndAstro, out var removedAstro);
        var astroText = string.Join("\n", astro);
        Assert.Equal(2, removedAstro);
        Assert.Contains("> **Astro**\n>\n> Astro text.", astroText, StringComparison.Ordinal);
        Assert.Contains("> **TanStack Start and Astro**", astroText, StringComparison.Ordinal);
        Assert.DoesNotContain("> **TanStack Start**\n>\n> ```tsx", astroText, StringComparison.Ordinal);
        Assert.DoesNotContain("> **Razor**\n>\n> Razor text.", astroText, StringComparison.Ordinal);

        var tanstack = string.Join("\n", DocMarkdown.FilterVariants(lines, DocMarkdown.FrontEndTanStack, out var removedTanStack));
        Assert.Equal(2, removedTanStack);
        Assert.Contains("> **TanStack Start**\n>\n> ```tsx", tanstack, StringComparison.Ordinal);
        Assert.Contains("> > **Note: a callout inside a variant**", tanstack, StringComparison.Ordinal);
        Assert.Contains("> **TanStack Start and Astro**", tanstack, StringComparison.Ordinal);
        Assert.DoesNotContain("> **Razor**\n>\n> Razor text.", tanstack, StringComparison.Ordinal);
        Assert.DoesNotContain("> **Astro**\n>\n> Astro text.", tanstack, StringComparison.Ordinal);

        var all = DocMarkdown.FilterVariants(lines, DocMarkdown.FrontEndAll, out var removedAll);
        Assert.Equal(0, removedAll);
        Assert.Equal(lines, all);
    }

    [Fact]
    public async Task Read_accepts_every_page_form_and_returns_whole_json_without_truncation()
    {
        var doc = DocLibrary.Embedded.Find("topics/content-model")!;
        var file = File.ReadAllText(Repo.PathOf("src", "Aronia.Cli", "Docs", "pages", "topics", "content-model.md"));
        var expected = file.Replace("\r\n", "\n");
        foreach (var argument in new[]
        {
            "topics/content-model", "topics/content-model.md", "/docs/topics/content-model",
            "/docs/topics/content-model.md", "https://getaronia.com/docs/topics/content-model",
            "https://getaronia.com/docs/topics/content-model.md",
        })
        {
            var result = (await _cli.RunAsync("docs", "read", argument)).Ok();
            var data = result.Json["data"]!;
            Assert.Equal("topics/content-model", (string?)data["page"]);
            Assert.Equal(doc.Title, (string?)data["title"]);
            Assert.Equal("all", (string?)data["frontend"]);
            Assert.False((bool)data["filtered"]!);
            Assert.Equal(expected, (string?)data["markdown"]);
            Assert.True(((string?)data["markdown"])!.Length > 0);
        }

        var indexFile = File.ReadAllText(Repo.PathOf("src", "Aronia.Cli", "Docs", "pages", "index.md")).Replace("\r\n", "\n");
        foreach (var argument in new[] { "index", "/docs", "/docs/", "/docs.md", "https://getaronia.com/docs", "https://getaronia.com/docs.md" })
        {
            var data = (await _cli.RunAsync("docs", "read", argument)).Ok().Json["data"]!;
            Assert.Equal("index", (string?)data["page"]);
            Assert.Equal(indexFile, (string?)data["markdown"]);
        }
    }

    [Fact]
    public async Task Read_returns_one_section_with_its_subsections_and_an_outline_with_sizes()
    {
        var page = DocLibrary.Embedded.Pages.First(p => p.Parsed.Headings.Count > 3);
        var headings = page.Parsed.Headings;
        var index = -1;
        for (var i = 0; i < headings.Count; i++)
        {
            var heading = headings[i];
            if (heading.Level < 2)
            {
                continue;
            }
            var end = DocMarkdown.SectionEnd(page.Parsed, i);
            var hasSubsection = headings.Skip(i + 1).Any(h => h.Line < end && h.Level > heading.Level);
            var hasLaterSibling = headings.Skip(i + 1).Any(h => h.Level <= heading.Level);
            if (hasSubsection && hasLaterSibling)
            {
                index = i;
                break;
            }
        }
        Assert.True(index >= 0, "The snapshot should have a section with a subsection and a later sibling.");
        var chosen = headings[index];
        var endLine = DocMarkdown.SectionEnd(page.Parsed, index);
        var subsection = headings.Skip(index + 1).First(h => h.Line < endLine && h.Level > chosen.Level);
        var laterSibling = headings.Skip(index + 1).First(h => h.Level <= chosen.Level);

        var section = (await _cli.RunAsync("docs", "read", $"{page.Id}#{chosen.Anchor}")).Ok();
        var markdown = (string?)section.Json["data"]!["markdown"];
        Assert.Equal(chosen.Anchor, (string?)section.Json["data"]!["anchor"]);
        var expectedLines = DocMarkdown.FilterVariants(DocMarkdown.SectionLines(page.Parsed, index), DocMarkdown.FrontEndAll, out _);
        Assert.Equal(string.Join("\n", expectedLines) + "\n", markdown);
        Assert.StartsWith($"{new string('#', chosen.Level)} {chosen.Text}\n", markdown, StringComparison.Ordinal);
        Assert.Contains($"{new string('#', subsection.Level)} {subsection.Text}", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain($"{new string('#', laterSibling.Level)} {laterSibling.Text}", markdown, StringComparison.Ordinal);

        var outline = (await _cli.RunAsync("docs", "read", page.Id, "--outline")).Ok();
        var items = outline.Json["data"]!["outline"]!.AsArray();
        Assert.Equal(headings.Count, items.Count);
        for (var i = 0; i < headings.Count; i++)
        {
            Assert.Equal(headings[i].Level, (int)items[i]!["level"]!);
            Assert.Equal(headings[i].Text, (string?)items[i]!["heading"]);
            Assert.Equal(headings[i].Anchor, (string?)items[i]!["anchor"]);
            Assert.True((int)items[i]!["size"]! >= 0);
        }
        var chosenItem = items.First(item => (string?)item!["anchor"] == chosen.Anchor)!;
        Assert.Equal(chosen.Level, (int)chosenItem["level"]!);
        Assert.Equal(chosen.Text, (string?)chosenItem["heading"]);
        Assert.True((int)chosenItem["size"]! > 0);

        var scoped = (await _cli.RunAsync("docs", "read", $"{page.Id}#{chosen.Anchor}", "--outline")).Ok();
        var scopedItems = scoped.Json["data"]!["outline"]!.AsArray();
        Assert.Equal(chosen.Anchor, (string?)scopedItems[0]!["anchor"]);
        Assert.All(scopedItems, item => Assert.True((int)item!["level"]! >= chosen.Level));
        Assert.DoesNotContain(scopedItems, item => (string?)item!["anchor"] == laterSibling.Anchor);

        var text = (await _cli.RunAsync("docs", "read", $"{page.Id}#{chosen.Anchor}", "--outline", "--text")).Ok().Out;
        Assert.Contains($"{new string('#', chosen.Level)} {chosen.Text}  #{chosen.Anchor}  (", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Read_prints_markdown_on_a_terminal_or_with_text_and_json_when_piped()
    {
        var page = DocLibrary.Embedded.Pages.First(p => p.Parsed.Headings.Count > 1);
        var headingIndex = 1;
        var heading = page.Parsed.Headings[headingIndex];
        var expected = string.Join("\n", DocMarkdown.FilterVariants(DocMarkdown.SectionLines(page.Parsed, headingIndex), DocMarkdown.FrontEndAll, out _)).TrimEnd('\n');
        var argument = $"{page.Id}#{heading.Anchor}";

        var piped = (await _cli.RunAsync("docs", "read", argument)).Ok();
        Assert.Equal(expected + "\n", (string?)piped.Json["data"]!["markdown"]);

        var text = (await _cli.RunAsync("docs", "read", argument, "--text")).Ok().Out;
        Assert.Equal(expected, text.TrimEnd('\n'));

        var terminal = (await _cli.RunAsync(true, "docs", "read", argument)).Ok().Out;
        Assert.Equal(expected, terminal.TrimEnd('\n'));
        Assert.DoesNotContain("\"ok\":true", terminal, StringComparison.Ordinal);

        var help = (await _cli.RunAsync(true, "docs", "read", "--help")).Ok().Out;
        Assert.Contains("--text", help, StringComparison.Ordinal);
        Assert.Contains("JSON", help, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Read_filters_frontend_variants_by_option_or_project_detection_and_says_so()
    {
        var page = DocLibrary.Embedded.Pages.First(p =>
        {
            DocMarkdown.FilterVariants(p.Parsed.Lines, DocMarkdown.FrontEndRazor, out var razor);
            DocMarkdown.FilterVariants(p.Parsed.Lines, DocMarkdown.FrontEndAstro, out var astro);
            return razor > 0 && astro > 0;
        });

        var razor = (await _cli.RunAsync("docs", "read", page.Id, "--frontend", "razor")).Ok();
        var razorData = razor.Json["data"]!;
        Assert.Equal(("razor", "option", true), ((string?)razorData["frontend"], (string?)razorData["frontendSource"], (bool?)razorData["filtered"]));
        Assert.True((int)razorData["removedVariants"]! > 0);
        var expectedRazor = string.Join("\n", DocMarkdown.FilterVariants(page.Parsed.Lines, DocMarkdown.FrontEndRazor, out _)).TrimEnd('\n');
        Assert.Equal(expectedRazor + "\n", (string?)razorData["markdown"]);
        Assert.NotEmpty(razor.Json["meta"]!["warnings"]!.AsArray());

        var astro = (await _cli.RunAsync("docs", "read", page.Id, "--frontend", "astro")).Ok();
        var astroData = astro.Json["data"]!;
        var expectedAstro = string.Join("\n", DocMarkdown.FilterVariants(page.Parsed.Lines, DocMarkdown.FrontEndAstro, out _)).TrimEnd('\n');
        Assert.Equal(expectedAstro + "\n", (string?)astroData["markdown"]);
        Assert.True((int)astroData["removedVariants"]! > 0);
        Assert.True((bool)astroData["filtered"]!);
        Assert.NotEmpty(astro.Json["meta"]!["warnings"]!.AsArray());

        var all = (await _cli.RunAsync("docs", "read", page.Id, "--frontend", "all")).Ok();
        Assert.False((bool)all.Json["data"]!["filtered"]!);
        Assert.Equal(0, (int)all.Json["data"]!["removedVariants"]!);
        Assert.Empty(all.Json["meta"]!["warnings"]!.AsArray());
        Assert.Equal(string.Join("\n", page.Parsed.Lines).TrimEnd('\n') + "\n", (string?)all.Json["data"]!["markdown"]);

        // Without aronia.json, every front end is shown.
        var outside = (await _cli.RunAsync("docs", "read", page.Id)).Ok();
        Assert.Equal(("all", "default", false), ((string?)outside.Json["data"]!["frontend"], (string?)outside.Json["data"]!["frontendSource"], (bool?)outside.Json["data"]!["filtered"]));

        // With aronia.json and an Astro front end, Astro is kept by default.
        using var project = new CliHarness();
        project.Write("aronia.json", """{ "environments": { "local": { "url": "http://localhost:5180" } } }""");
        project.Write("web/package.json", """{ "dependencies": { "@aronia-cms/astro": "1.0.0" } }""");
        var detected = (await project.RunAsync("docs", "read", page.Id)).Ok();
        Assert.Equal(("astro", "aronia.json", true), ((string?)detected.Json["data"]!["frontend"], (string?)detected.Json["data"]!["frontendSource"], (bool?)detected.Json["data"]!["filtered"]));
        Assert.Equal(expectedAstro + "\n", (string?)detected.Json["data"]!["markdown"]);
        Assert.NotEmpty(detected.Json["meta"]!["warnings"]!.AsArray());

        // --frontend all overrides the project's front end.
        var overridden = (await project.RunAsync("docs", "read", page.Id, "--frontend", "all")).Ok();
        Assert.Equal(("all", "option", false), ((string?)overridden.Json["data"]!["frontend"], (string?)overridden.Json["data"]!["frontendSource"], (bool?)overridden.Json["data"]!["filtered"]));
    }

    [Fact]
    public async Task Read_does_not_mark_or_warn_when_filtering_removes_nothing()
    {
        var page = DocLibrary.Embedded.Pages.First(p =>
        {
            var kept = DocMarkdown.FilterVariants(p.Parsed.Lines, DocMarkdown.FrontEndRazor, out var removed);
            return removed == 0 && kept.Count == p.Parsed.Lines.Count;
        });
        var result = (await _cli.RunAsync("docs", "read", page.Id, "--frontend", "razor")).Ok();
        var data = result.Json["data"]!;
        Assert.Equal("razor", (string?)data["frontend"]);
        Assert.Equal(0, (int)data["removedVariants"]!);
        Assert.False((bool)data["filtered"]!);
        Assert.Empty(result.Json["meta"]!["warnings"]!.AsArray());
    }

    [Theory]
    [InlineData("topics/content-modle", "pageNotFound", "topics/content-model")]
    [InlineData("nope/nothing", "pageNotFound", "")]
    [InlineData("../appsettings.json", "pageNotFound", "")]
    [InlineData("../../etc/passwd", "pageNotFound", "")]
    [InlineData("/docs/../topics/content-model", "pageNotFound", "")]
    [InlineData("topics/../../etc/passwd", "pageNotFound", "")]
    [InlineData("topics/%2e%2e/%2e%2e/x", "pageNotFound", "")]
    [InlineData("topics\\..\\x", "pageNotFound", "")]
    [InlineData("/etc/passwd", "pageNotFound", "")]
    [InlineData("https://getaronia.com/docs/../etc/passwd", "pageNotFound", "")]
    [InlineData("https://example.com/docs/topics/content-model", "pageNotFound", "")]
    public async Task Unknown_pages_and_anchors_exit_2_with_close_suggestions(string argument, string reason, string suggestion)
    {
        var result = await _cli.RunAsync("docs", "read", argument);
        Assert.Equal(2, result.ExitCode);
        Assert.Equal("not_found", (string?)result.Json["error"]!["code"]);
        Assert.Equal(reason, (string?)result.Json["error"]!["reason"]);
        if (suggestion.Length > 0)
        {
            Assert.Contains(suggestion, (string?)result.Json["error"]!["hint"], StringComparison.Ordinal);
            Assert.Contains(suggestion, result.Json["error"]!["details"]!["suggestions"]!.AsArray().Select(s => (string?)s));
        }
        Assert.DoesNotContain("passwd:root", result.Out, StringComparison.Ordinal);
        Assert.DoesNotContain("exception", result.Out, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Unknown_anchor_suggests_the_close_heading()
    {
        var page = DocLibrary.Embedded.Pages.First(p => p.Parsed.Headings.Any(h => h.Anchor.Length >= 6));
        var heading = page.Parsed.Headings.First(h => h.Anchor.Length >= 6);
        var result = await _cli.RunAsync("docs", "read", $"{page.Id}#{heading.Anchor}x");
        Assert.Equal(2, result.ExitCode);
        Assert.Equal("anchorNotFound", (string?)result.Json["error"]!["reason"]);
        Assert.Contains(heading.Anchor, (string?)result.Json["error"]!["hint"], StringComparison.Ordinal);
        Assert.Contains(heading.Anchor, result.Json["error"]!["details"]!["suggestions"]!.AsArray().Select(s => (string?)s));
    }

    [Fact]
    public void Paths_keep_page_name_case_and_accept_only_getaronia_urls()
    {
        Assert.True(DocPaths.TryNormalizePage("Foo/Bar", out var id));
        Assert.Equal("Foo/Bar", id);
        Assert.True(DocPaths.TryNormalizePage("/docs/Foo/Bar.md", out id));
        Assert.Equal("Foo/Bar", id);
        Assert.True(DocPaths.TryNormalizePage("https://getaronia.com/docs/Foo/Bar", out id));
        Assert.Equal("Foo/Bar", id);
        Assert.True(DocPaths.TryNormalizePage("http://getaronia.com/docs/Foo/Bar.md", out id));
        Assert.Equal("Foo/Bar", id);
        Assert.True(DocPaths.TryNormalizePrefix("Foo", out var prefix));
        Assert.Equal("Foo", prefix);
        Assert.True(DocPaths.TryNormalizePrefix("https://getaronia.com/docs/Foo", out prefix));
        Assert.Equal("Foo", prefix);
        Assert.False(DocPaths.TryNormalizePage("https://example.com/docs/Foo/Bar", out _));
        Assert.False(DocPaths.TryNormalizePrefix("https://example.com/docs/Foo", out _));

        var library = DocLibrary.FromPages([("Foo/Bar", "# Foo\n\nBody.\n")]);
        Assert.NotNull(library.Find("Foo/Bar"));
        Assert.Null(library.Find("foo/bar"));
    }

    [Fact]
    public async Task Suggestions_compare_the_last_path_segment()
    {
        var suggestions = DocPaths.Closest("content-model", ["topics/content-model", "ref/other"]);
        Assert.Contains("topics/content-model", suggestions);
        var result = await _cli.RunAsync("docs", "read", "content-model");
        Assert.Equal(2, result.ExitCode);
        Assert.Contains("topics/content-model", (string?)result.Json["error"]!["hint"], StringComparison.Ordinal);
    }

    [Fact]
    public void Every_internal_page_and_anchor_link_in_the_snapshot_resolves()
    {
        var library = DocLibrary.Embedded;
        var problems = new List<string>();
        foreach (var page in library.Pages)
        {
            foreach (var destination in LinkDestinations(page.Markdown))
            {
                string path;
                string? anchor = null;
                var hash = destination.IndexOf('#');
                var withoutAnchor = hash < 0 ? destination : destination[..hash];
                if (hash >= 0)
                {
                    anchor = destination[(hash + 1)..];
                }
                bool internalLink;
                if (withoutAnchor.StartsWith("/docs", StringComparison.Ordinal) && !withoutAnchor.StartsWith("//", StringComparison.Ordinal))
                {
                    path = withoutAnchor;
                    internalLink = true;
                }
                else if (Uri.TryCreate(withoutAnchor, UriKind.Absolute, out var uri) && uri.Host.Equals("getaronia.com", StringComparison.OrdinalIgnoreCase)
                    && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
                {
                    path = uri.AbsolutePath;
                    internalLink = path.StartsWith("/docs", StringComparison.Ordinal);
                }
                else
                {
                    continue;
                }
                if (!internalLink)
                {
                    continue;
                }
                if (path.StartsWith("/docs/compare", StringComparison.Ordinal) || path.StartsWith("/docs/tags", StringComparison.Ordinal))
                {
                    // Left out of the snapshot; these links stay absolute.
                    if (destination.StartsWith('/'))
                    {
                        problems.Add($"{page.Id}: link {destination} should be absolute (its page isn't in the snapshot)");
                    }
                    continue;
                }
                if (!DocPaths.TryNormalizePage(path, out var id))
                {
                    problems.Add($"{page.Id}: cannot normalize link {destination}");
                    continue;
                }
                if (library.Find(id) is not { } target)
                {
                    problems.Add($"{page.Id}: link {destination} names missing page {id}");
                    continue;
                }
                if (!string.IsNullOrEmpty(anchor) && DocMarkdown.FindHeading(target.Parsed, anchor) < 0)
                {
                    problems.Add($"{page.Id}: link {destination} names missing anchor #{anchor} in {id}");
                }
            }
        }
        Assert.True(problems.Count == 0, string.Join('\n', problems));
    }

    [Fact]
    public void Snapshot_has_the_index_topic_pages_and_no_compare_or_tag_pages()
    {
        var library = DocLibrary.Embedded;
        Assert.NotNull(library.Find("index"));
        Assert.NotNull(library.Find("topics/content-model"));
        Assert.NotNull(library.Find("tutorial/render-it"));
        Assert.NotNull(library.Find("ref/cli"));
        Assert.DoesNotContain(library.Pages, page => page.Id.StartsWith("compare", StringComparison.Ordinal));
        Assert.DoesNotContain(library.Pages, page => page.Id.StartsWith("tags", StringComparison.Ordinal));
        Assert.Contains("Aronia.Cli.Docs.pages/topics/content-model.md", typeof(DocLibrary).Assembly.GetManifestResourceNames());
        Assert.Contains("Aronia.Cli.Docs.pages/index.md", typeof(DocLibrary).Assembly.GetManifestResourceNames());
        Assert.True(File.Exists(Repo.PathOf("src", "Aronia.Cli", "Docs", "LICENSE.md")));
        Assert.Contains("CC BY-SA 4.0", File.ReadAllText(Repo.PathOf("src", "Aronia.Cli", "Docs", "LICENSE.md")), StringComparison.Ordinal);
    }

    /// <summary>The Markdown link destinations outside fences and code spans.</summary>
    private static IEnumerable<string> LinkDestinations(string markdown)
    {
        var lines = markdown.Replace("\r\n", "\n").Split('\n');
        var fence = default((bool Open, int Depth, char Char, int Length));
        foreach (var line in lines)
        {
            var (depth, content) = DocMarkdown.SplitQuotes(line);
            if (fence.Open)
            {
                if (depth == fence.Depth && IsFenceClose(content, fence.Char, fence.Length))
                {
                    fence = default;
                }
                continue;
            }
            if (IsFenceOpen(content, out var ch, out var length))
            {
                fence = (true, depth, ch, length);
                continue;
            }
            var i = 0;
            while (i < line.Length)
            {
                if (line[i] == '`')
                {
                    var run = 1;
                    while (i + run < line.Length && line[i + run] == '`')
                    {
                        run++;
                    }
                    var marker = new string('`', run);
                    var close = line.IndexOf(marker, i + run, StringComparison.Ordinal);
                    if (close >= 0)
                    {
                        i = close + run;
                        continue;
                    }
                }
                var at = line.IndexOf("](", i, StringComparison.Ordinal);
                if (at < 0)
                {
                    break;
                }
                var end = line.IndexOf(')', at + 2);
                if (end < 0)
                {
                    break;
                }
                yield return line[(at + 2)..end];
                i = end + 1;
            }
        }
    }

    private static bool IsFenceOpen(string content, out char ch, out int length)
    {
        ch = '\0';
        length = 0;
        var i = 0;
        while (i < content.Length && i < 3 && content[i] == ' ')
        {
            i++;
        }
        if (i < content.Length && content[i] is '`' or '~')
        {
            var c = content[i];
            var n = 0;
            while (i + n < content.Length && content[i + n] == c)
            {
                n++;
            }
            if (n >= 3)
            {
                ch = c;
                length = n;
                return true;
            }
        }
        return false;
    }

    private static bool IsFenceClose(string content, char ch, int length)
    {
        var i = 0;
        while (i < content.Length && i < 3 && content[i] == ' ')
        {
            i++;
        }
        var n = 0;
        while (i + n < content.Length && content[i + n] == ch)
        {
            n++;
        }
        if (n < length)
        {
            return false;
        }
        for (var k = i + n; k < content.Length; k++)
        {
            if (!char.IsWhiteSpace(content[k]))
            {
                return false;
            }
        }
        return true;
    }
}
