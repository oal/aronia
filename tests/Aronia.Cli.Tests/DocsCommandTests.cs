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
        var all = await _cli.RunAsync("docs", "ls");
        var pages = all.Ok().Json["data"]!["pages"]!.AsArray();
        Assert.True(pages.Count >= 100);
        Assert.Equal(pages.Count, (int)all.Json["data"]!["count"]!);
        Assert.Equal("index", (string?)pages[0]!["path"]);
        Assert.Equal("Documentation", (string?)pages[0]!["title"]);
        Assert.False(string.IsNullOrWhiteSpace((string?)pages[0]!["summary"]));
        Assert.All(pages, page =>
        {
            Assert.False(string.IsNullOrWhiteSpace((string?)page!["path"]));
            Assert.False(string.IsNullOrWhiteSpace((string?)page["title"]));
        });
        Assert.DoesNotContain(pages, page => ((string?)page!["path"])!.StartsWith("compare", StringComparison.Ordinal));
        Assert.DoesNotContain(pages, page => ((string?)page!["path"])!.StartsWith("tags", StringComparison.Ordinal));

        var topics = (await _cli.RunAsync("docs", "ls", "topics/content")).Ok();
        var matching = topics.Json["data"]!["pages"]!.AsArray();
        Assert.Contains(matching, page => (string?)page!["path"] == "topics/content-model");
        Assert.All(matching, page => Assert.StartsWith("topics/content", (string?)page!["path"], StringComparison.Ordinal));

        var text = (await _cli.RunAsync("docs", "ls", "tutorial/render", "--text")).Ok().Out;
        Assert.Contains("tutorial/render-it  Render it", text, StringComparison.Ordinal);
        Assert.Contains("Build a typed template", text, StringComparison.Ordinal);

        var none = (await _cli.RunAsync("docs", "ls", "no-such-prefix")).Ok();
        Assert.Empty(none.Json["data"]!["pages"]!.AsArray());
        Assert.Contains("No docs pages start with 'no-such-prefix'.", (await _cli.RunAsync("docs", "ls", "no-such-prefix", "--text")).Ok().Out, StringComparison.Ordinal);

        var bad = await _cli.RunAsync("docs", "ls", "../secrets");
        Assert.Equal(1, bad.ExitCode);
        Assert.Equal("badInput", (string?)bad.Json["error"]!["reason"]);
    }

    [Theory]
    [InlineData("[WriteMode]", "how-to/write-mode")]
    [InlineData("Refs<T>", "topics/content-model")]
    [InlineData("ARN0012", "ref/field-types")]
    [InlineData("--storage", "how-to/sqlite")]
    public async Task Search_finds_identifiers_as_typed(string query, string expectedPage)
    {
        var result = (await _cli.RunAsync("docs", "search", query, "--limit", "5")).Ok();
        var items = result.Json["data"]!["items"]!.AsArray();
        Assert.NotEmpty(items);
        Assert.Contains(items, item => (string?)item!["page"] == expectedPage);
        Assert.All(items, item =>
        {
            Assert.False(string.IsNullOrWhiteSpace((string?)item!["page"]));
            Assert.False(string.IsNullOrWhiteSpace((string?)item["title"]));
            Assert.False(string.IsNullOrWhiteSpace((string?)item["section"]));
            Assert.False(string.IsNullOrWhiteSpace((string?)item["anchor"]));
            Assert.False(string.IsNullOrWhiteSpace((string?)item["snippet"]));
            Assert.Equal($"aronia docs read {item["page"]}#{item["anchor"]}", (string?)item["command"]);
        });
    }

    [Fact]
    public async Task Search_ranks_title_and_heading_matches_first_and_all_words_before_some()
    {
        var library = DocLibrary.Embedded;
        // Every matching section that has all words comes before any section with only some.
        var hits = DocSearch.Search(library, ["changeset", "publish", "dry"], 1000);
        Assert.NotEmpty(hits);
        Assert.Contains(hits, hit => hit.AllWords);
        Assert.Contains(hits, hit => !hit.AllWords);
        var firstPartial = hits.ToList().FindIndex(hit => !hit.AllWords);
        Assert.All(hits.Skip(firstPartial), hit => Assert.False(hit.AllWords));

        // A heading match outranks a passing mention in a body.
        var writeMode = DocSearch.Search(library, ["[WriteMode]"], 8);
        Assert.NotEmpty(writeMode);
        Assert.Equal("how-to/write-mode", writeMode[0].Page);
        Assert.Contains(writeMode, hit => string.Equals(hit.Anchor, "mark-the-type", StringComparison.Ordinal));

        // The command's own output keeps the same order and the default limit.
        var result = (await _cli.RunAsync("docs", "search", "changeset", "publish", "dry")).Ok();
        var items = result.Json["data"]!["items"]!.AsArray();
        Assert.InRange(items.Count, 1, 8);
        Assert.Equal(8, (int)result.Json["data"]!["limit"]!);

        // A page-level title match comes up for its sections.
        var byTitle = DocSearch.Search(library, ["content model"], 5);
        Assert.Contains(byTitle.Take(3), hit => hit.Page == "topics/content-model");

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
        Assert.Equal(4, hits.Count);
        Assert.Equal("body", hits[^1].Page);
        Assert.Contains(hits.Take(3), hit => hit.Page == "heading");
        Assert.Contains(hits.Take(3), hit => hit.Page == "title");
        Assert.DoesNotContain(hits.Take(3), hit => hit.Page == "body");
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
            Assert.Equal("The content model", (string?)data["title"]);
            Assert.Equal("all", (string?)data["frontend"]);
            Assert.False((bool)data["filtered"]!);
            Assert.Equal(expected, (string?)data["markdown"]);
            Assert.True(((string?)data["markdown"])!.Length > 10_000);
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
        var section = (await _cli.RunAsync("docs", "read", "topics/content-model#entries")).Ok();
        var markdown = (string?)section.Json["data"]!["markdown"];
        Assert.StartsWith("## Entries\n", markdown, StringComparison.Ordinal);
        Assert.Contains("### Starting content", markdown, StringComparison.Ordinal);
        Assert.Contains("### Singletons, taxonomies, and plain objects", markdown, StringComparison.Ordinal);
        Assert.Contains("#### Abstract base records", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("## Content types from packages", markdown, StringComparison.Ordinal);
        Assert.Equal("entries", (string?)section.Json["data"]!["anchor"]);

        var outline = (await _cli.RunAsync("docs", "read", "topics/content-model", "--outline")).Ok();
        var items = outline.Json["data"]!["outline"]!.AsArray();
        Assert.True(items.Count > 10);
        var entries = items.Single(item => (string?)item!["anchor"] == "entries")!;
        Assert.Equal(2, (int)entries["level"]!);
        Assert.Equal("Entries", (string?)entries["heading"]);
        Assert.True((int)entries["size"]! > 1000);
        Assert.Contains(items, item => (string?)item!["anchor"] == "abstract-base-records" && (int)item["level"]! == 4);

        var scoped = (await _cli.RunAsync("docs", "read", "topics/content-model#entries", "--outline")).Ok();
        var scopedItems = scoped.Json["data"]!["outline"]!.AsArray();
        Assert.Equal("entries", (string?)scopedItems[0]!["anchor"]);
        Assert.All(scopedItems, item => Assert.True((int)item!["level"]! >= 2));
        Assert.DoesNotContain(scopedItems, item => (string?)item!["anchor"] == "variants");

        var text = (await _cli.RunAsync("docs", "read", "topics/content-model#entries", "--outline", "--text")).Ok().Out;
        Assert.Contains("## Entries  #entries  (", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Read_prints_markdown_on_a_terminal_or_with_text_and_json_when_piped()
    {
        var piped = (await _cli.RunAsync("docs", "read", "tutorial/render-it#register-a-template-per-page-type")).Ok();
        _ = (string?)piped.Json["data"]!["markdown"];

        var text = (await _cli.RunAsync("docs", "read", "tutorial/render-it#register-a-template-per-page-type", "--text")).Ok().Out;
        Assert.StartsWith("## Register a template per page type\n", text, StringComparison.Ordinal);

        var terminal = (await _cli.RunAsync(true, "docs", "read", "tutorial/render-it#register-a-template-per-page-type")).Ok().Out;
        Assert.StartsWith("## Register a template per page type\n", terminal, StringComparison.Ordinal);
        Assert.DoesNotContain("\"ok\":true", terminal, StringComparison.Ordinal);

        var help = (await _cli.RunAsync(true, "docs", "read", "--help")).Ok().Out;
        Assert.Contains("--text", help, StringComparison.Ordinal);
        Assert.Contains("JSON", help, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Read_filters_frontend_variants_by_option_or_project_detection_and_says_so()
    {
        var razor = (await _cli.RunAsync("docs", "read", "tutorial/render-it", "--frontend", "razor")).Ok();
        var razorData = razor.Json["data"]!;
        Assert.Equal(("razor", "option", true), ((string?)razorData["frontend"], (string?)razorData["frontendSource"], (bool?)razorData["filtered"]));
        Assert.True((int)razorData["removedVariants"]! > 0);
        var razorMarkdown = (string?)razorData["markdown"];
        Assert.Contains("> **Razor**", razorMarkdown, StringComparison.Ordinal);
        Assert.DoesNotContain("> **Astro**", razorMarkdown, StringComparison.Ordinal);
        Assert.DoesNotContain("> **TanStack Start**", razorMarkdown, StringComparison.Ordinal);
        Assert.NotEmpty(razor.Json["meta"]!["warnings"]!.AsArray());

        var astro = (await _cli.RunAsync("docs", "read", "tutorial/render-it", "--frontend", "astro")).Ok();
        var astroMarkdown = (string?)astro.Json["data"]!["markdown"];
        Assert.Contains("> **Astro**", astroMarkdown, StringComparison.Ordinal);
        Assert.Contains("> **TanStack Start and Astro**", astroMarkdown, StringComparison.Ordinal);
        Assert.DoesNotContain("> **Razor**", astroMarkdown, StringComparison.Ordinal);

        var all = (await _cli.RunAsync("docs", "read", "tutorial/render-it", "--frontend", "all")).Ok();
        Assert.False((bool)all.Json["data"]!["filtered"]!);
        Assert.Equal(0, (int)all.Json["data"]!["removedVariants"]!);
        Assert.Empty(all.Json["meta"]!["warnings"]!.AsArray());
        Assert.Contains("> **Razor**", (string?)all.Json["data"]!["markdown"], StringComparison.Ordinal);
        Assert.Contains("> **Astro**", (string?)all.Json["data"]!["markdown"], StringComparison.Ordinal);

        // Without aronia.json, every front end is shown.
        var outside = (await _cli.RunAsync("docs", "read", "tutorial/render-it")).Ok();
        Assert.Equal(("all", "default", false), ((string?)outside.Json["data"]!["frontend"], (string?)outside.Json["data"]!["frontendSource"], (bool?)outside.Json["data"]!["filtered"]));

        // With aronia.json and an Astro front end, Astro is kept by default.
        using var project = new CliHarness();
        project.Write("aronia.json", """{ "environments": { "local": { "url": "http://localhost:5180" } } }""");
        project.Write("web/package.json", """{ "dependencies": { "@aronia-cms/astro": "1.0.0" } }""");
        var detected = (await project.RunAsync("docs", "read", "tutorial/render-it")).Ok();
        Assert.Equal(("astro", "aronia.json", true), ((string?)detected.Json["data"]!["frontend"], (string?)detected.Json["data"]!["frontendSource"], (bool?)detected.Json["data"]!["filtered"]));
        var detectedText = (string?)detected.Json["data"]!["markdown"];
        Assert.Contains("> **Astro**", detectedText, StringComparison.Ordinal);
        Assert.DoesNotContain("> **Razor**", detectedText, StringComparison.Ordinal);
        Assert.NotEmpty(detected.Json["meta"]!["warnings"]!.AsArray());

        // --frontend all overrides the project's front end.
        var overridden = (await project.RunAsync("docs", "read", "tutorial/render-it", "--frontend", "all")).Ok();
        Assert.Equal(("all", "option", false), ((string?)overridden.Json["data"]!["frontend"], (string?)overridden.Json["data"]!["frontendSource"], (bool?)overridden.Json["data"]!["filtered"]));
    }

    [Theory]
    [InlineData("topics/content-modle", "pageNotFound", "topics/content-model")]
    [InlineData("nope/nothing", "pageNotFound", "")]
    [InlineData("topics/content-model#varients", "anchorNotFound", "variants")]
    [InlineData("../appsettings.json", "pageNotFound", "")]
    [InlineData("../../etc/passwd", "pageNotFound", "")]
    [InlineData("/docs/../topics/content-model", "pageNotFound", "")]
    [InlineData("topics/../../etc/passwd", "pageNotFound", "")]
    [InlineData("topics/%2e%2e/%2e%2e/x", "pageNotFound", "")]
    [InlineData("topics\\..\\x", "pageNotFound", "")]
    [InlineData("/etc/passwd", "pageNotFound", "")]
    [InlineData("https://getaronia.com/docs/../etc/passwd", "pageNotFound", "")]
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
    public void Every_internal_page_and_anchor_link_in_the_snapshot_resolves()
    {
        var library = DocLibrary.Embedded;
        var problems = new List<string>();
        foreach (var page in library.Pages)
        {
            foreach (var destination in DocMarkdown.LinkDestinations(page.Markdown))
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
}
