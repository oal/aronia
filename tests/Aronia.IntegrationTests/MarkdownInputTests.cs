using System.Net;
using System.Text.Json.Nodes;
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
