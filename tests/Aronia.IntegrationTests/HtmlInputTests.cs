using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Content;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>HTML for rich text (06, 08): <c>{ "$html": "…" }</c> is converted in the domain core, so every surface (HTTP, plans, MCP, the CLI) gets the same document, and what it couldn't express or the field doesn't allow is warned, never lost silently.</summary>
public sealed class HtmlInputTests
{
    [Fact]
    public async Task A_rich_text_field_takes_html_and_reports_what_it_could_not_express()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a");
        var html = "<h2>Intro</h2>"
            + "<p>Hello <strong>world</strong>, see <a href=\"https://example.org\" target=\"_blank\">the guide</a> and <a href=\"javascript:alert(1)\">bad</a>.</p>"
            + "<img src=\"x.png\" alt=\"Pic\"><script>alert(1)</script><div><span>Wrapped</span></div>";
        var reply = (await host.Authoring.PatchJson($"entries/{pages[0]}", new JsonObject { ["set"] = new JsonObject { ["body"] = new JsonObject { ["$html"] = html } } }))
            .Expect(HttpStatusCode.OK).Json;
        var warnings = reply["warnings"]!.AsArray().Where(w => (string?)w!["code"] == "htmlUnsupported").ToList();
        Assert.Contains(warnings, w => ((string?)w!["message"])!.Contains("newTab target", StringComparison.Ordinal));
        Assert.Contains(warnings, w => ((string?)w!["message"])!.Contains("unsafeLink a", StringComparison.Ordinal));
        Assert.Contains(warnings, w => ((string?)w!["message"])!.Contains("image img", StringComparison.Ordinal));
        Assert.Contains(warnings, w => ((string?)w!["message"])!.Contains("script script", StringComparison.Ordinal));
        Assert.Contains(warnings, w => ((string?)w!["message"])!.Contains("element div", StringComparison.Ordinal));
        Assert.Contains(warnings, w => ((string?)w!["message"])!.Contains("element span", StringComparison.Ordinal));
        Assert.Contains(warnings, w => (string?)w!["path"] == "/fields/body/content/1" && ((string?)w["message"])!.Contains("line 1, column", StringComparison.Ordinal));

        var body = (await host.Authoring.GetJson($"entries/{pages[0]}")).Expect(HttpStatusCode.OK).Json["fields"]!["body"]!;
        Assert.Equal("heading", (string?)body["content"]![0]!["type"]);
        Assert.Equal(2, (int)body["content"]![0]!["attrs"]!["level"]!);
        var paragraph = body["content"]![1]!["content"]!.AsArray();
        Assert.Equal("Hello ", (string?)paragraph[0]!["text"]);
        Assert.Equal("bold", (string?)paragraph[1]!["marks"]![0]!["type"]);
        var link = paragraph.First(n => (string?)n!["text"] == "the guide")!["marks"]![0]!["attrs"]!;
        Assert.Equal("external", (string?)link["kind"]);
        Assert.Equal("https://example.org", (string?)link["href"]);
        Assert.False(link.AsObject().ContainsKey("newTab"));
        Assert.Contains(paragraph, n => ((string?)n!["text"])!.Contains("bad", StringComparison.Ordinal) && n!["marks"] is null);
        Assert.Equal("Wrapped", (string?)body["content"]![2]!["content"]![0]!["text"]);

        // HTML that isn't a string, beside other keys, or over the limit is refused with a typed problem.
        var notString = (await host.Authoring.PatchJson($"entries/{pages[0]}", new JsonObject { ["set"] = new JsonObject { ["body"] = new JsonObject { ["$html"] = 5 } } }))
            .Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        Assert.Equal("/fields/body/$html", (string?)notString["errors"]![0]!["pointer"]);
        (await host.Authoring.PatchJson($"entries/{pages[0]}", new JsonObject { ["set"] = new JsonObject { ["body"] = new JsonObject { ["$html"] = "x", ["type"] = "doc" } } }))
            .Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        var tooLong = (await host.Authoring.PatchJson($"entries/{pages[0]}", new JsonObject { ["set"] = new JsonObject { ["body"] = new JsonObject { ["$html"] = new string('a', Html.MaxLength + 1) } } }))
            .Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        Assert.Equal("/fields/body/$html", (string?)tooLong["errors"]![0]!["pointer"]);
        // Converting to more nodes than a part holds is typed at the HTML value too.
        var bomb = string.Concat(Enumerable.Repeat("<br>", 50_000));
        var tooLarge = (await host.Authoring.PatchJson($"entries/{pages[0]}", new JsonObject { ["set"] = new JsonObject { ["body"] = new JsonObject { ["$html"] = bomb } } }))
            .Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        Assert.Equal("/fields/body/$html", (string?)tooLarge["errors"]![0]!["pointer"]);
    }

    [Fact]
    public async Task Html_unwraps_what_a_field_does_not_allow_and_warns_instead_of_refusing()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a");
        var reply = (await host.Authoring.PatchJson($"entries/{pages[0]}",
            new JsonObject { ["set"] = new JsonObject { ["teaser"] = new JsonObject { ["$html"] = "<h2>Head</h2><p><strong>Bold</strong> <u>under</u></p>" } } }))
            .Expect(HttpStatusCode.OK).Json;
        var warnings = reply["warnings"]!.AsArray().Where(w => (string?)w!["code"] == "htmlUnsupported").ToList();
        Assert.Contains(warnings, w => ((string?)w!["message"])!.Contains("disallowed heading", StringComparison.Ordinal));
        Assert.Contains(warnings, w => ((string?)w!["message"])!.Contains("disallowed underline", StringComparison.Ordinal));
        var teaser = reply["entry"]!["fields"]!["teaser"]!;
        Assert.Equal("paragraph", (string?)teaser["content"]![0]!["type"]);
        Assert.Equal("Head", (string?)teaser["content"]![0]!["content"]![0]!["text"]);
        var second = teaser["content"]![1]!["content"]!.AsArray();
        Assert.Equal("Bold", (string?)second[0]!["text"]);
        Assert.Equal("bold", (string?)second[0]!["marks"]![0]!["type"]);
        Assert.Equal(" under", (string?)second[1]!["text"]);
        Assert.Null(second[1]!["marks"]);
    }

    [Fact]
    public async Task Entries_create_takes_html()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a");
        var created = (await host.Authoring.PostJson("entries", Entries.LandingPage("created-html", "Created", site: "main", extra: new JsonObject
        {
            ["body"] = new JsonObject { ["$html"] = "<p>Created <b>bold</b> text</p>" },
        }))).Expect(HttpStatusCode.Created).Json;
        var id = (string)created["entry"]!["id"]!;
        Assert.Equal("Created bold text", (string?)created["entry"]!["fields"]!["body"]!["content"]![0]!["content"]!.AsArray()
            .Aggregate("", (text, node) => text + (string?)node!["text"]));
        Assert.DoesNotContain(created["warnings"]!.AsArray(), w => (string?)w!["code"] == "htmlUnsupported");
    }

    [Fact]
    public async Task A_plan_writes_html_inline_and_refuses_escaping_file_references()
    {
        await using var host = await Hosts.StartAsync();
        await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        JsonObject Plan(string html) => new()
        {
            ["plan"] = JsonNode.Parse($$"""
                { "version": 1, "namespace": "6f1c2a7e-6c2e-4f1a-9a55-0f4f0f6d2b14", "changeset": { "title": "Seed" }, "publish": true,
                  "steps": [ { "create": "landingPage", "key": "about", "site": "main", "parent": { "path": "/" },
                               "fields": { "slug": "about", "heading": "About", "publishedOn": "2027-03-01", "body": { "$html": {{JsonValue.Create(html)!.ToJsonString()}} } } } ] }
                """),
        };
        var html = "<h1>About us</h1><p>We <em>write</em> and <a href=\"https://example.org\">link</a>.</p>";
        (await host.Authoring.PostJson("plans/apply", Plan(html))).Expect(HttpStatusCode.OK);
        var body = (await host.Query.GetJson("sites/main/resolve?path=/about&select=body")).Expect(HttpStatusCode.OK).Json["entry"]!["fields"]!["body"]!;
        Assert.Equal("heading", (string?)body["content"]![0]!["type"]);
        Assert.Equal("About us", (string?)body["content"]![0]!["content"]![0]!["text"]);
        var paragraph = body["content"]![1]!["content"]!.AsArray();
        Assert.Equal("italic", (string?)paragraph.First(n => (string?)n!["text"] == "write")!["marks"]![0]!["type"]);
        var link = paragraph.First(n => (string?)n!["text"] == "link")!["marks"]![0]!["attrs"]!;
        Assert.Equal("external", (string?)link["kind"]);
        Assert.Equal("https://example.org", (string?)link["href"]);
        // Applying it again changes nothing; a plain @word is inline HTML, while a file reference that leaves the plan is refused.
        var again = (await host.Authoring.PostJson("plans/apply", Plan(html))).Expect(HttpStatusCode.OK).Json;
        Assert.All(again["steps"]!.AsArray(), s => Assert.Equal("unchanged", (string?)s!["outcome"]));
        foreach (var escaping in new[] { "@/etc/page.html", "@../page.html", "@texts/../../page.html", "@C:page.html", "@\\server\\page.html" })
        {
            (await host.Authoring.PostJson("plans/apply", Plan(escaping))).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        }
        (await host.Authoring.PostJson("plans/apply", Plan("@word"))).Expect(HttpStatusCode.OK);
        var plain = (await host.Query.GetJson("sites/main/resolve?path=/about&select=body")).Expect(HttpStatusCode.OK).Json["entry"]!["fields"]!["body"]!;
        Assert.Equal("@word", (string?)plain["content"]![0]!["content"]![0]!["text"]);
    }
}
