using System.CommandLine;
using System.Text;
using System.Text.Json.Nodes;
using Aronia.Cli.Config;
using Aronia.Cli.Docs;
using Aronia.Cli.Output;
using Aronia.Cli.Skill;

namespace Aronia.Cli.Commands;

/// <summary>
/// <c>aronia docs ls|search|read</c> (docs/spec/08-agents.md#skills-and-agent-documentation): the documentation
/// bundled with the CLI, readable without a host, sign-in or aronia.json.
/// </summary>
internal static class DocsCommands
{
    private const int DefaultLimit = 8;

    public static Command Create(CliContext context, Func<CliOutput> output)
    {
        var list = ListCommand(context, output);
        var search = SearchCommand(context, output);
        var read = ReadCommand(context, output);
        return new Command("docs", "The Aronia documentation bundled with this CLI: list, search and read pages offline, without a host or sign-in.")
        {
            list, search, read,
        };
    }

    private static Command ListCommand(CliContext context, Func<CliOutput> output)
    {
        var prefix = new Argument<string?>("prefix")
        {
            Description = "Only pages whose path starts with this (for example topics or ref/js).",
            Arity = ArgumentArity.ZeroOrOne,
        };
        var list = new Command("ls", "List the bundled docs pages: path, title and summary.") { prefix };
        Verb.Local(list, output, (parse, _) =>
        {
            var library = DocLibrary.Embedded;
            var typed = parse.GetValue(prefix);
            if (!DocPaths.TryNormalizePrefix(typed, out var wanted))
            {
                throw new CliProblemException(new CliProblem("usage", "badInput", $"'{typed}' isn't a docs page prefix.",
                    Hint: $"Use a path like topics or ref/js, or leave it out. See {Invocation.Prefix} docs ls."));
            }
            var pages = library.Pages
                .Where(page => wanted.Length == 0 || page.Id.StartsWith(wanted, StringComparison.OrdinalIgnoreCase))
                .ToList();
            var data = new JsonObject
            {
                ["pages"] = new JsonArray([.. pages.Select(page => (JsonNode)new JsonObject
                {
                    ["path"] = page.Id,
                    ["title"] = page.Title,
                    ["summary"] = page.Summary,
                })]),
                ["count"] = pages.Count,
            };
            var text = new StringBuilder();
            foreach (var page in pages)
            {
                text.Append(page.Id).Append("  ").Append(page.Title).Append('\n');
                if (page.Summary.Length > 0)
                {
                    text.Append("  ").Append(page.Summary).Append('\n');
                }
            }
            return Task.FromResult(Exec.Print(output(), data,
                text: pages.Count == 0 ? (wanted.Length == 0 ? "No docs pages." : $"No docs pages start with '{typed}'.") : text.ToString().TrimEnd()));
        });
        return list;
    }

    private static Command SearchCommand(CliContext context, Func<CliOutput> output)
    {
        var words = new Argument<string[]>("words")
        {
            Description = "Words to search for (identifiers such as [WriteMode], Refs<T>, ARN0012 or --storage work too).",
            Arity = ArgumentArity.OneOrMore,
        };
        var limit = new Option<int?>("--limit")
        {
            Description = $"At most this many results ({DefaultLimit} by default).",
            HelpName = "n",
        };
        var search = new Command("search", "Search the bundled docs by section (split at headings, not inside code fences). A section's page title, summary, heading and ancestor headings count toward matching, title and heading matches weigh more than body matches, and pages matching more words rank first.") { words, limit };
        Verb.Local(search, output, (parse, _) =>
        {
            var asked = parse.GetValue(words) ?? [];
            var count = parse.GetValue(limit) ?? DefaultLimit;
            if (count < 1)
            {
                throw new CliProblemException(new CliProblem("usage", "badInput", "--limit must be at least 1.",
                    Hint: $"Pass a positive number, like --limit {DefaultLimit}."));
            }
            var hits = DocSearch.Search(DocLibrary.Embedded, asked, count);
            var query = string.Join(" ", asked);
            var items = new JsonArray();
            foreach (var hit in hits)
            {
                items.Add((JsonNode)new JsonObject
                {
                    ["page"] = hit.Page,
                    ["title"] = hit.Title,
                    ["section"] = hit.Section,
                    ["anchor"] = hit.Anchor,
                    ["snippet"] = hit.Snippet,
                    ["command"] = Invocation.Command($"docs read {hit.Page}#{hit.Anchor}"),
                });
            }
            var data = new JsonObject
            {
                ["query"] = query,
                ["words"] = new JsonArray([.. DocSearch.QueryTerms(asked).Select(term => (JsonNode)term)]),
                ["limit"] = count,
                ["count"] = hits.Count,
                ["items"] = items,
            };
            var text = new StringBuilder();
            for (var i = 0; i < hits.Count; i++)
            {
                var hit = hits[i];
                if (i > 0)
                {
                    text.Append('\n');
                }
                text.Append(hit.Page).Append("  ").Append(hit.Title).Append('\n');
                text.Append("  ").Append(hit.Section).Append("  #").Append(hit.Anchor).Append('\n');
                text.Append("  ").Append(hit.Snippet).Append('\n');
                text.Append("  ").Append(Invocation.Command($"docs read {hit.Page}#{hit.Anchor}")).Append('\n');
            }
            return Task.FromResult(Exec.Print(output(), data,
                text: hits.Count == 0 ? $"No docs match '{query}'." : text.ToString().TrimEnd()));
        });
        return search;
    }

    private static Command ReadCommand(CliContext context, Func<CliOutput> output)
    {
        var page = new Argument<string>("page")
        {
            Description = "The page: topics/content-model, /docs/topics/content-model, topics/content-model.md or a full https://getaronia.com/docs/... URL, with #anchor for one section and its subsections.",
        };
        var frontend = new Option<string?>("--frontend")
        {
            Description = "Which front-end variants to show: razor, astro, tanstack or all. Default: the project's front end when aronia.json is found, else all.",
            HelpName = "name",
        };
        frontend.AcceptOnlyFromAmong(DocMarkdown.FrontEndRazor, DocMarkdown.FrontEndAstro, DocMarkdown.FrontEndTanStack, DocMarkdown.FrontEndAll);
        var outline = new Option<bool>("--outline")
        {
            Description = "List the headings with their anchors and sizes instead of the page's text, for large pages.",
        };
        var read = new Command("read",
            "Read a bundled docs page, or one section with its subsections. Prints readable Markdown on a terminal or with --text, and one line of JSON when piped (or with --json).")
        {
            page, frontend, outline,
        };
        Verb.Local(read, output, (parse, _) =>
        {
            var library = DocLibrary.Embedded;
            var requested = parse.GetValue(page) ?? "";
            var hash = requested.IndexOf('#');
            var pathPart = hash < 0 ? requested : requested[..hash];
            var anchor = hash < 0 ? null : requested[(hash + 1)..];
            if (string.IsNullOrEmpty(anchor))
            {
                anchor = null;
            }
            if (!DocPaths.TryNormalizePage(pathPart, out var id))
            {
                throw PageNotFound(library, requested, pathPart);
            }
            var doc = library.Find(id) ?? throw PageNotFound(library, requested, id);
            var (chosenFrontEnd, source) = ResolveFrontEnd(context, parse.GetValue(frontend));
            var filtered = !string.Equals(chosenFrontEnd, DocMarkdown.FrontEndAll, StringComparison.Ordinal);

            var headingIndex = -1;
            if (anchor is not null)
            {
                headingIndex = DocMarkdown.FindHeading(doc.Parsed, anchor);
                if (headingIndex < 0)
                {
                    throw AnchorNotFound(doc, anchor);
                }
            }
            var lines = headingIndex >= 0 ? DocMarkdown.SectionLines(doc.Parsed, headingIndex) : doc.Parsed.Lines;
            var filteredLines = DocMarkdown.FilterVariants(lines, chosenFrontEnd, out var removed);

            var data = new JsonObject
            {
                ["page"] = doc.Id,
                ["title"] = doc.Title,
                ["anchor"] = anchor,
                ["frontend"] = chosenFrontEnd,
                ["frontendSource"] = source,
                ["filtered"] = filtered,
                ["removedVariants"] = removed,
            };
            if (filtered)
            {
                output().Warnings.Add($"Showing only {FrontEndName(chosenFrontEnd)} variants ({source switch
                {
                    "option" => "chosen with --frontend",
                    "aronia.json" => "from aronia.json",
                    _ => "default",
                }}); other front ends' variants were left out. Pass --frontend all to see every front end.");
            }

            if (parse.GetValue(outline))
            {
                var outlineItems = Outline(doc, headingIndex, chosenFrontEnd);
                data["outline"] = new JsonArray([.. outlineItems.Select(item => (JsonNode)new JsonObject
                {
                    ["level"] = item.Level,
                    ["heading"] = item.Text,
                    ["anchor"] = item.Anchor,
                    ["size"] = item.Size,
                })]);
                var text = new StringBuilder();
                foreach (var item in outlineItems)
                {
                    text.Append(new string(' ', Math.Max(0, item.Level - 1) * 2))
                        .Append('#', item.Level).Append(' ').Append(item.Text)
                        .Append("  #").Append(item.Anchor)
                        .Append("  (").Append(item.Size).Append(" chars)\n");
                }
                return Task.FromResult(Exec.Print(output(), data, full: true,
                    text: outlineItems.Count == 0 ? "No headings." : text.ToString().TrimEnd()));
            }

            var joined = string.Join("\n", filteredLines).TrimEnd('\n');
            data["markdown"] = joined + "\n";
            return Task.FromResult(Exec.Print(output(), data, full: true, text: joined));
        });
        return read;
    }

    private sealed record OutlineItem(int Level, string Text, string Anchor, int Size);

    private static IReadOnlyList<OutlineItem> Outline(DocPage doc, int headingIndex, string frontEnd)
    {
        var items = new List<OutlineItem>();
        var headings = doc.Parsed.Headings;
        var first = 0;
        var last = headings.Count;
        if (headingIndex >= 0)
        {
            first = headingIndex;
            var end = DocMarkdown.SectionEnd(doc.Parsed, headingIndex);
            last = first + 1;
            while (last < headings.Count && headings[last].Line < end)
            {
                last++;
            }
        }
        for (var i = first; i < last; i++)
        {
            var heading = headings[i];
            var sectionLines = DocMarkdown.SectionLines(doc.Parsed, i);
            var kept = DocMarkdown.FilterVariants(sectionLines, frontEnd, out _);
            items.Add(new OutlineItem(heading.Level, heading.Text, heading.Anchor, string.Join("\n", kept).Length));
        }
        return items;
    }

    private static (string FrontEnd, string Source) ResolveFrontEnd(CliContext context, string? chosen)
    {
        if (!string.IsNullOrEmpty(chosen))
        {
            return (chosen, "option");
        }
        ProjectConfig? config;
        try
        {
            config = ProjectConfig.Find(context);
        }
        catch (CliProblemException)
        {
            config = null;
        }
        if (config is null)
        {
            return (DocMarkdown.FrontEndAll, "default");
        }
        var detected = SkillFrontEnds.Detect(config) switch
        {
            SkillFrontEnd.Razor => DocMarkdown.FrontEndRazor,
            SkillFrontEnd.Astro => DocMarkdown.FrontEndAstro,
            SkillFrontEnd.TanStack => DocMarkdown.FrontEndTanStack,
            _ => DocMarkdown.FrontEndAll,
        };
        return (detected, "aronia.json");
    }

    private static string FrontEndName(string frontEnd) => frontEnd switch
    {
        DocMarkdown.FrontEndRazor => "Razor",
        DocMarkdown.FrontEndAstro => "Astro",
        DocMarkdown.FrontEndTanStack => "TanStack Start",
        _ => "every front end",
    };

    private static CliProblemException PageNotFound(DocLibrary library, string requested, string typed)
    {
        var suggestions = DocPaths.Closest(typed, library.Pages.Select(page => page.Id));
        var hint = suggestions.Count > 0
            ? $"Did you mean {string.Join(" or ", suggestions.Select(s => $"'{s}'"))}? See {Invocation.Prefix} docs ls."
            : $"See {Invocation.Prefix} docs ls for every page.";
        return new CliProblemException(new CliProblem("not_found", "pageNotFound", $"There is no docs page '{requested}'.",
            Hint: hint,
            Details: new JsonObject
            {
                ["suggestions"] = new JsonArray([.. suggestions.Select(suggestion => (JsonNode)suggestion)]),
            }));
    }

    private static CliProblemException AnchorNotFound(DocPage doc, string anchor)
    {
        var suggestions = DocPaths.Closest(anchor, doc.Parsed.Headings.Select(heading => heading.Anchor));
        var hint = suggestions.Count > 0
            ? $"Did you mean '#{suggestions[0]}'? Run {Invocation.Prefix} docs read {doc.Id} --outline to see the headings."
            : $"Run {Invocation.Prefix} docs read {doc.Id} --outline to see the headings.";
        return new CliProblemException(new CliProblem("not_found", "anchorNotFound", $"There is no heading '#{anchor}' in {doc.Id}.",
            Hint: hint,
            Details: new JsonObject
            {
                ["suggestions"] = new JsonArray([.. suggestions.Select(suggestion => (JsonNode)suggestion)]),
            }));
    }
}
