using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Content;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>Markdown for rich text (06, 08): <c>{ "$markdown": "…" }</c> is converted in the domain core, so every surface (HTTP, plans, MCP) gets the same document.</summary>
public sealed class MarkdownInputTests
{
    [Fact]
    public async Task A_rich_text_field_takes_markdown_and_reports_what_it_could_not_express()
    {
        await using var host = await Hosts.StartAsync();
        var (root, pages) = await Cs.PagesAsync(host, "a");
        var target = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("target", "Target", site: "main", parent: root));
        var markdown = $"## Intro\n\nHello **world**, see [the target](aronia:{target}) and <b>raw</b>.\n\n- one\n- two";
        var reply = (await host.Authoring.PatchJson($"entries/{pages[0]}", new JsonObject { ["set"] = new JsonObject { ["body"] = new JsonObject { ["$markdown"] = markdown } } }))
            .Expect(HttpStatusCode.OK).Json;
        var warning = Assert.Single(reply["warnings"]!.AsArray(), w => (string?)w!["code"] == "markdownUnsupported")!;
        // The warning points at the block the construct ended up in, and into the Markdown source.
        Assert.Equal("/fields/body/content/1", (string?)warning["path"]);
        Assert.Contains("html, at line 3, column 84", (string?)warning["message"], StringComparison.Ordinal);

        var body = (await host.Authoring.GetJson($"entries/{pages[0]}")).Expect(HttpStatusCode.OK).Json["fields"]!["body"]!;
        Assert.Equal("heading", (string?)body["content"]![0]!["type"]);
        Assert.Equal("bulletList", (string?)body["content"]![2]!["type"]);
        var link = body["content"]![1]!["content"]!.AsArray().First(n => n!["marks"]?[0]?["type"]?.GetValue<string>() == "link")!;
        Assert.Equal("internal", (string?)link["marks"]![0]!["attrs"]!["kind"]);
        Assert.Equal(target, (string?)link["marks"]![0]!["attrs"]!["ref"]!["id"]);
        // The internal link is a reference like any other: where-used finds it.
        var used = (await host.Authoring.GetJson($"entries/{target}/references")).Expect(HttpStatusCode.OK).Json;
        Assert.Contains(pages[0], used.ToJsonString(), StringComparison.Ordinal);

        // Markdown that isn't a string, or beside other keys, is refused.
        (await host.Authoring.PatchJson($"entries/{pages[0]}", new JsonObject { ["set"] = new JsonObject { ["body"] = new JsonObject { ["$markdown"] = 5 } } }))
            .Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        (await host.Authoring.PatchJson($"entries/{pages[0]}", new JsonObject { ["set"] = new JsonObject { ["body"] = new JsonObject { ["$markdown"] = "x", ["type"] = "doc" } } }))
            .Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
    }

    [Fact]
    public async Task Directives_without_keys_keep_their_components_keys_when_written_again()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a");
        var markdown = "Intro.\n\n:::hero{headline=First}\n:::\n\n:::hero{#mine headline=Second}\n:::\n\n:::hero{headline=Third}\n:::";
        JsonObject Set(string md) => new() { ["set"] = new JsonObject { ["content"] = new JsonObject { ["$markdown"] = md } } };
        string?[] Keys(JsonNode entry) => [.. entry["fields"]!["content"]!["content"]!.AsArray()
            .Where(n => (string?)n!["type"] == "component").Select(n => (string?)n!["attrs"]!["key"])];

        var first = (await host.Authoring.PatchJson($"entries/{pages[0]}", Set(markdown))).Expect(HttpStatusCode.OK).Json;
        var keys = Keys(first["entry"]!);
        Assert.Equal(3, keys.Distinct().Count());
        Assert.Equal("mine", keys[1]);

        // The same Markdown again changes nothing: each keyless directive keeps the key of the component in its place.
        var again = (await host.Authoring.PatchJson($"entries/{pages[0]}", Set(markdown))).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)again["unchanged"]!);

        // An edited body keeps the keys too; a key the input names elsewhere isn't taken over, and a new place gets a new key.
        var edited = markdown.Replace("headline=Third", "headline=\"Third, edited\"", StringComparison.Ordinal)
            .Replace("{headline=First}", "{#" + keys[2] + " headline=First}", StringComparison.Ordinal) + "\n\n:::hero{headline=Fourth}\n:::";
        var after = Keys((await host.Authoring.PatchJson($"entries/{pages[0]}", Set(edited))).Expect(HttpStatusCode.OK).Json["entry"]!);
        Assert.Equal(keys[2], after[0]);
        Assert.Equal("mine", after[1]);
        Assert.NotEqual(keys[2], after[2]);
        Assert.Equal(4, after.Distinct().Count());
    }

    [Fact]
    public async Task A_plan_writes_inline_markdown_and_refuses_file_references()
    {
        await using var host = await Hosts.StartAsync();
        await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        JsonObject Plan(string markdown) => new()
        {
            ["plan"] = JsonNode.Parse($$"""
                { "version": 1, "namespace": "6f1c2a7e-6c2e-4f1a-9a55-0f4f0f6d2b11", "changeset": { "title": "Seed" }, "publish": true,
                  "steps": [ { "create": "landingPage", "key": "about", "site": "main", "parent": { "path": "/" },
                               "fields": { "slug": "about", "heading": "About", "publishedOn": "2027-03-01", "body": { "$markdown": {{JsonValue.Create(markdown)!.ToJsonString()}} } } } ] }
                """),
        };
        (await host.Authoring.PostJson("plans/apply", Plan("# About us\n\nWe *write*."))).Expect(HttpStatusCode.OK);
        var body = (await host.Query.GetJson("sites/main/resolve?path=/about&select=body")).Expect(HttpStatusCode.OK).Json["entry"]!["fields"]!["body"]!;
        Assert.Equal("About us", (string?)body["content"]![0]!["content"]![0]!["text"]);
        Assert.Equal("italic", (string?)body["content"]![1]!["content"]![1]!["marks"]![0]!["type"]);
        (await host.Authoring.PostJson("plans/apply", Plan("@texts/about.md"))).Problem(HttpStatusCode.BadRequest, "usage", "notSupported");
        // A file reference is relative to the plan's folder and never leaves it: absolute paths, drives and '..' are refused.
        foreach (var escaping in new[] { "@/etc/notes.md", "@../notes.md", "@texts/../../notes.md", "@C:notes.md", "@\\server\\notes.md", "@c:/x/notes.markdown" })
        {
            (await host.Authoring.PostJson("plans/apply", Plan(escaping))).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        }
        // Only "@" and a relative path ending in .md or .markdown names a file; "@word" is Markdown like any other.
        (await host.Authoring.PostJson("plans/apply", Plan("@word"))).Expect(HttpStatusCode.OK);
        body = (await host.Query.GetJson("sites/main/resolve?path=/about&select=body")).Expect(HttpStatusCode.OK).Json["entry"]!["fields"]!["body"]!;
        Assert.Equal("@word", (string?)body["content"]![0]!["content"]![0]!["text"]);
    }

    [Fact]
    public async Task A_plans_markdown_links_to_its_entries_by_key_forward_and_backward_and_nothing_else_resolves_keys()
    {
        await using var host = await Hosts.StartAsync();
        await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        const string ns = "6f1c2a7e-6c2e-4f1a-9a55-0f4f0f6d2b11";
        JsonObject Plan(string aboutBody, string teamBody = "The team.") => new()
        {
            ["plan"] = JsonNode.Parse($$"""
                { "version": 1, "namespace": "{{ns}}", "changeset": { "title": "Seed" }, "publish": true,
                  "steps": [
                    { "create": "landingPage", "key": "about", "site": "main", "parent": { "path": "/" },
                      "fields": { "slug": "about", "heading": "About", "publishedOn": "2027-03-01", "body": { "$markdown": {{JsonValue.Create(aboutBody)!.ToJsonString()}} } } },
                    { "create": "landingPage", "key": "team", "site": "main", "parent": { "path": "/" },
                      "fields": { "slug": "team", "heading": "Team", "publishedOn": "2027-03-01", "body": { "$markdown": {{JsonValue.Create(teamBody)!.ToJsonString()}} } } } ] }
                """),
        };
        var about = Aronia.Plans.DeterministicId.Create(Guid.Parse(ns), "about").ToString();
        var team = Aronia.Plans.DeterministicId.Create(Guid.Parse(ns), "team").ToString();

        // A link to a page a later step creates (forward), and one back to the page before it; `aronia:$x` in code stays code.
        // A key link may carry an anchor; a key no entry has is refused.
        const string aboutMarkdown = "Meet [the team](aronia:$team#members \"Team\"). Write `aronia:$team` for it.";
        const string teamMarkdown = "Back to [about](aronia:$about#intro).";
        (await host.Authoring.PostJson("plans/apply", Plan(aboutMarkdown, teamMarkdown))).Expect(HttpStatusCode.OK);
        var body = (await host.Query.GetJson("sites/main/resolve?path=/about&select=body")).Expect(HttpStatusCode.OK).Json["entry"]!["fields"]!["body"]!;
        var link = body["content"]![0]!["content"]!.AsArray().First(n => n!["marks"]?[0]?["type"]?.GetValue<string>() == "link")!["marks"]![0]!["attrs"]!;
        Assert.Equal("internal", (string?)link["kind"]);
        Assert.Equal(team, (string?)link["ref"]!["id"]);
        Assert.Equal("Team", (string?)link["title"]);
        Assert.Equal("members", (string?)link["anchor"]);
        Assert.Equal("/team#members", (string?)link["url"]);
        Assert.Equal("/team", (string?)link["ref"]!["sys"]!["url"]);
        Assert.Contains("aronia:$team", body.ToJsonString(), StringComparison.Ordinal);
        var teamBody = (await host.Query.GetJson("sites/main/resolve?path=/team&select=body")).Expect(HttpStatusCode.OK).Json["entry"]!["fields"]!["body"]!;
        Assert.Equal("intro", (string?)teamBody["content"]![0]!["content"]!.AsArray().First(n => n!["marks"]?[0]?["type"]?.GetValue<string>() == "link")!["marks"]![0]!["attrs"]!["anchor"]);
        // Key links are references like any other: where-used finds both directions.
        Assert.Contains(about, (await host.Authoring.GetJson($"entries/{team}/references")).Expect(HttpStatusCode.OK).Json.ToJsonString(), StringComparison.Ordinal);
        Assert.Contains(team, (await host.Authoring.GetJson($"entries/{about}/references")).Expect(HttpStatusCode.OK).Json.ToJsonString(), StringComparison.Ordinal);
        // Applying it again changes nothing.
        var again = (await host.Authoring.PostJson("plans/apply", Plan(aboutMarkdown, teamMarkdown))).Expect(HttpStatusCode.OK).Json;
        Assert.All(again["steps"]!.AsArray(), s => Assert.Equal("unchanged", (string?)s!["outcome"]));

        // A key no entry has is refused like a $key to nothing, pointing into the Markdown; a space or malformed anchor isn't a key link.
        var missing = (await host.Authoring.PostJson("plans/apply", Plan("See [x](aronia:$nowhere)."))).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        Assert.Contains("Markdown line 1, column 5, aronia:$nowhere", (string?)missing["detail"], StringComparison.Ordinal);
        Assert.Contains("Step 0", (string?)missing["detail"], StringComparison.Ordinal);
        // Refused before any step runs, but named like a step's own problem: the step, the field and the place in the Markdown.
        // Escaped (aronia:\$, aronia\:) it is the same key link, so it is refused the same way.
        foreach (var unresolvable in new[] { "See [x](<aronia:$the team>).", "See [x](aronia:$).", "See [x](aronia:$team#a#b)." })
        {
            var refused = (await host.Authoring.PostJson("plans/apply", Plan("About.", unresolvable))).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
            Assert.Contains("Step 1 (create 'team')", (string?)refused["detail"], StringComparison.Ordinal);
            Assert.Contains("'body' has a key link at Markdown line 1, column 5 that can't name a key", (string?)refused["detail"], StringComparison.Ordinal);
        }

        // Outside a plan there are no keys: the link keeps its text and is reported (keyLink), not taken for an unsafe link.
        var reply = (await host.Authoring.PatchJson($"entries/{about}", new JsonObject { ["set"] = new JsonObject { ["body"] = new JsonObject { ["$markdown"] = "See [the team](aronia:$team)." } } }))
            .Expect(HttpStatusCode.OK).Json;
        var warning = Assert.Single(reply["warnings"]!.AsArray(), w => (string?)w!["code"] == "markdownUnsupported")!;
        Assert.Contains("keyLink, at line 1, column 5", (string?)warning["message"], StringComparison.Ordinal);
        Assert.Equal("See the team.", (string?)reply["entry"]!["fields"]!["body"]!["content"]![0]!["content"]![0]!["text"]);
    }

    [Fact]
    public async Task A_chunked_plan_run_creates_the_entries_a_chunks_key_links_name_first()
    {
        await using var host = await Hosts.StartAsync(new Dictionary<string, string?> { ["Aronia:Plans:DryRunStepLimit"] = "1", ["Aronia:Plans:ChunkSize"] = "1" });
        await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        const string ns = "6f1c2a7e-6c2e-4f1a-9a55-0f4f0f6d2b12";
        var plan = new JsonObject
        {
            ["plan"] = JsonNode.Parse($$"""
                { "version": 1, "namespace": "{{ns}}", "changeset": { "title": "Seed" }, "publish": false,
                  "steps": [
                    { "create": "landingPage", "key": "first", "site": "main", "parent": { "path": "/" },
                      "fields": { "slug": "first", "heading": "First", "publishedOn": "2027-03-01", "body": { "$markdown": "Next: [last](aronia:$last)." } } },
                    { "create": "landingPage", "key": "middle", "site": "main", "parent": { "path": "/" },
                      "fields": { "slug": "middle", "heading": "Middle", "publishedOn": "2027-03-01", "body": { "$markdown": "Escaped: [last](aronia:\\$last), [last](aronia\\:$last)." } } },
                    { "create": "landingPage", "key": "last", "site": "main", "parent": { "path": "/" }, "fields": { "slug": "last", "heading": "Last", "publishedOn": "2027-03-01" } } ] }
                """),
        };
        var run = (await host.Authoring.PostJson("plans/apply", plan)).Expect(HttpStatusCode.Accepted).Json["run"]!;
        await host.Services.GetRequiredService<Aronia.Plans.RunProcessor>().RunPendingAsync(TestContext.Current.CancellationToken);
        var done = (await host.Authoring.GetJson($"runs/{run["id"]}")).Json;
        Assert.True((string?)done["state"] == "succeeded", done.ToJsonString());
        var last = Aronia.Plans.DeterministicId.Create(Guid.Parse(ns), "last").ToString();
        var middle = (await host.Authoring.GetJson($"entries/{Aronia.Plans.DeterministicId.Create(Guid.Parse(ns), "middle")}?changeset={done["result"]!["changeset"]}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(2, middle["fields"]!["body"]!["content"]![0]!["content"]!.AsArray().Count(n => (string?)n!["marks"]?[0]?["attrs"]?["ref"]?["id"] == last));
    }

    [Fact]
    public async Task Key_links_resolve_in_a_components_rich_text_and_in_a_localized_set_step()
    {
        await using var host = await Hosts.StartAsync();
        const string ns = "6f1c2a7e-6c2e-4f1a-9a55-0f4f0f6d2b13";
        string Id(string key) => Aronia.Plans.DeterministicId.Create(Guid.Parse(ns), key).ToString();
        var plan = new JsonObject
        {
            ["plan"] = JsonNode.Parse($$"""
                { "version": 1, "namespace": "{{ns}}", "changeset": { "title": "Seed" }, "publish": false,
                  "steps": [
                    { "create": "author", "key": "kari", "fields": { "name": "Kari Nordmann" } },
                    { "create": "article", "key": "guide", "site": "docs", "locale": "en",
                      "fields": { "slug": "guide", "heading": "Guide", "publishedOn": "2027-03-01", "author": { "$key": "kari" },
                        "sections": [ { "type": "faq", "key": "faq", "fields": { "items": [
                          { "type": "faqItem", "key": "q1", "fields": { "question": "Where next?", "answer": { "$markdown": "Read [the other](aronia:$other)." } } } ] } } ] } },
                    { "set": { "$key": "guide" }, "locale": "nb", "fields": { "slug": "veiledning", "heading": "Veiledning", "body": { "$markdown": "Les [den andre](aronia:$other)." } } },
                    { "create": "article", "key": "other", "site": "docs", "locale": "en",
                      "fields": { "slug": "other", "heading": "Other", "publishedOn": "2027-03-01", "author": { "$key": "kari" } } } ] }
                """),
        };
        var cs = (string?)(await host.Authoring.PostJson("plans/apply", plan)).Expect(HttpStatusCode.OK).Json["changeset"];
        var en = (await host.Authoring.GetJson($"entries/{Id("guide")}?changeset={cs}")).Expect(HttpStatusCode.OK).Json;
        var answer = en["fields"]!["sections"]![0]!["fields"]!["items"]![0]!["fields"]!["answer"]!;
        Assert.Equal(Id("other"), (string?)answer["content"]![0]!["content"]![1]!["marks"]![0]!["attrs"]!["ref"]!["id"]);
        var nb = (await host.Authoring.GetJson($"entries/{Id("guide")}?locale=nb&changeset={cs}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(Id("other"), (string?)nb["fields"]!["body"]!["content"]![0]!["content"]![1]!["marks"]![0]!["attrs"]!["ref"]!["id"]);
    }

    /// <summary>
    /// Markdown is parsed when its step is reached, and what a plan is refused for is still the first key link in it that can't
    /// name a key: before another problem of an earlier step, and with nothing kept of the steps before.
    /// </summary>
    [Fact]
    public async Task A_key_link_that_cant_name_a_key_is_refused_before_any_other_problem_of_a_step()
    {
        await using var host = await Hosts.StartAsync();
        await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        const string ns = "6f1c2a7e-6c2e-4f1a-9a55-0f4f0f6d2b14";
        static JsonObject Page(string key, string markdown, string publishedOn = "2027-03-01") => new()
        {
            ["create"] = "landingPage", ["key"] = key, ["site"] = "main", ["parent"] = new JsonObject { ["path"] = "/" },
            ["fields"] = new JsonObject { ["slug"] = key, ["heading"] = key, ["publishedOn"] = publishedOn, ["body"] = new JsonObject { ["$markdown"] = markdown } },
        };
        async Task<string> RefusedAsync(params JsonObject[] steps)
        {
            var plan = new JsonObject { ["version"] = 1, ["namespace"] = ns, ["changeset"] = new JsonObject { ["title"] = "Seed" }, ["steps"] = new JsonArray([.. steps]) };
            var details = new List<string>();
            foreach (var dryRun in new[] { true, false })
            {
                var answer = await host.Authoring.PostJson(dryRun ? "plans/apply?dryRun=true" : "plans/apply", new JsonObject { ["plan"] = plan.DeepClone() });
                Assert.InRange((int)answer.Status, 400, 499);
                details.Add((string)answer.Json["detail"]!);
            }
            Assert.Equal(details[0], details[1]);
            foreach (var key in steps.Select(s => (string)s["key"]!))
            {
                (await host.Authoring.GetJson($"entries/{Aronia.Plans.DeterministicId.Create(Guid.Parse(ns), key)}")).Expect(HttpStatusCode.NotFound);
            }
            return details[0];
        }

        const string bad = "See\n\n[x](aronia:$).";
        // The last step's comes before the second one's date, and the first of two before the other.
        Assert.StartsWith("Step 2 (create 'three'): 'body' has a key link at Markdown line 3, column 1 that can't name a key",
            await RefusedAsync(Page("one", "One."), Page("two", "Two.", "never"), Page("three", bad)), StringComparison.Ordinal);
        Assert.StartsWith("Step 1 (create 'two'): 'body' has a key link",
            await RefusedAsync(Page("one", "One."), Page("two", bad), Page("three", bad)), StringComparison.Ordinal);
        // Alone, the other problem is its own step's.
        Assert.StartsWith("Step 1 (create 'two'): ", await RefusedAsync(Page("one", "One."), Page("two", "Two.", "never"), Page("three", "[one](aronia:$one)")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_plan_markdown_over_the_node_budget_points_at_the_markdown()
    {
        await using var host = await Hosts.StartAsync(new Dictionary<string, string?> { ["Aronia:RichText:MaxNodes"] = "201" });
        await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        // The key link makes the plan's key-link scan parse this Markdown, which the write then reuses.
        var markdown = string.Concat(Enumerable.Repeat("#\n", 300)) + "[home](aronia:$home)";
        var plan = new JsonObject
        {
            ["plan"] = JsonNode.Parse($$"""
                { "version": 1, "namespace": "6f1c2a7e-6c2e-4f1a-9a55-0f4f0f6d2b11", "changeset": { "title": "Seed" }, "publish": true,
                  "steps": [ { "create": "landingPage", "key": "about", "site": "main", "parent": { "path": "/" },
                               "fields": { "slug": "about", "heading": "About", "publishedOn": "2027-03-01", "body": { "$markdown": {{JsonValue.Create(markdown)!.ToJsonString()}} } } } ] }
                """),
        };
        var problem = (await host.Authoring.PostJson("plans/apply", plan)).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        Assert.Equal("/fields/body/$markdown", (string?)problem["errors"]![0]!["pointer"]);
    }

    [Fact]
    public async Task Markdown_nesting_size_and_depth_are_bounded_with_typed_problems()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a");
        Task<Reply> Write(JsonNode body) => host.Authoring.PatchJson($"entries/{pages[0]}", new JsonObject { ["set"] = new JsonObject { ["body"] = body } });
        JsonObject Md(string markdown) => new() { ["$markdown"] = markdown };

        // Nesting past the limit stays text with a warning: 100 quotes, a 15-deep list, 20 000 bullets (which once
        // overflowed the stack and killed the host).
        foreach (var markdown in new[] { new string('>', 100) + " a", string.Join("\n", Enumerable.Range(0, 15).Select(i => new string(' ', i * 2) + "- x")), string.Concat(Enumerable.Repeat("- ", 20000)) + "a" })
        {
            var reply = (await Write(Md(markdown))).Expect(HttpStatusCode.OK).Json;
            Assert.Contains(reply["warnings"]!.AsArray(), w => (string?)w!["code"] == "markdownUnsupported" && ((string?)w["message"])!.Contains("nesting", StringComparison.Ordinal));
        }

        // Longer than the limit, or converting to too large a document: typed, at the Markdown.
        var tooLong = (await Write(Md(new string('a', Markdown.MaxLength + 1)))).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        Assert.Equal("/fields/body/$markdown", (string?)tooLong["errors"]![0]!["pointer"]);
        var bomb = "|" + string.Concat(Enumerable.Repeat("a|", 1000)) + "\n" + string.Concat(Enumerable.Repeat("-|", 1000)) + "\n" + string.Concat(Enumerable.Repeat("|\n", 50000));
        (await Write(Md(bomb))).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");

        // A document deeper than the validator's limit: typed, with a pointer to the first node too deep, never a 500.
        JsonNode node = new JsonObject { ["type"] = "paragraph", ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "deep" }) };
        for (var i = 0; i < 25; i++)
        {
            node = new JsonObject { ["type"] = "blockquote", ["content"] = new JsonArray(node) };
        }
        var deep = (await Write(new JsonObject { ["type"] = "doc", ["attrs"] = new JsonObject { ["schemaVersion"] = 1 }, ["content"] = new JsonArray(node) }))
            .Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        Assert.Equal("/fields/body" + string.Concat(Enumerable.Repeat("/content/0", RichTextValidator.MaxDepth)), (string?)deep["errors"]![0]!["pointer"]);

        // A reference error in Markdown names its place in the source.
        var missing = (await Write(Md("Intro\n\nSee [it](aronia:0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90).")))
            .Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        Assert.Contains("Markdown line 3, column 5", missing.ToJsonString(), StringComparison.Ordinal);
    }
}
