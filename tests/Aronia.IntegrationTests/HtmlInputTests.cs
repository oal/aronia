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
        // HTML has no backslash escape: a literal file-reference-looking path is written as an entity (or inside markup),
        // while a leading backslash stays text.
        (await host.Authoring.PostJson("plans/apply", Plan("&#64;notes.html"))).Expect(HttpStatusCode.OK);
        var entity = (await host.Query.GetJson("sites/main/resolve?path=/about&select=body")).Expect(HttpStatusCode.OK).Json["entry"]!["fields"]!["body"]!;
        Assert.Equal("@notes.html", (string?)entity["content"]![0]!["content"]![0]!["text"]);
        (await host.Authoring.PostJson("plans/apply", Plan("\\@notes.html"))).Expect(HttpStatusCode.OK);
        var backslash = (await host.Query.GetJson("sites/main/resolve?path=/about&select=body")).Expect(HttpStatusCode.OK).Json["entry"]!["fields"]!["body"]!;
        Assert.Equal("\\@notes.html", (string?)backslash["content"]![0]!["content"]![0]!["text"]);
    }

    [Fact]
    public async Task A_plan_forwards_html_and_markdown_conversion_warnings_with_the_step_path()
    {
        await using var host = await Hosts.StartAsync();
        await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        var plan = JsonNode.Parse("""
            {
              "version": 1, "namespace": "6f1c2a7e-6c2e-4f1a-9a55-0f4f0f6d2b15", "changeset": { "title": "Warnings" }, "publish": false,
              "steps": [
                { "create": "landingPage", "key": "warn", "site": "main", "parent": { "path": "/" },
                  "fields": { "slug": "warn", "heading": "Warn", "publishedOn": "2027-03-01",
                              "body": { "$html": "<p>ok <span>lost</span><img src=\"x\"></p>" } } },
                { "set": { "$key": "warn" }, "fields": { "body": { "$markdown": "Raw <b>html</b>." } } }
              ]
            }
            """)!;
        foreach (var (suffix, expectedStatus) in new[] { ("?dryRun=true", System.Net.HttpStatusCode.OK), ("", System.Net.HttpStatusCode.OK) })
        {
            var reply = (await host.Authoring.PostJson("plans/apply" + suffix, new JsonObject { ["plan"] = plan.DeepClone() })).Expect(expectedStatus).Json;
            var warnings = reply["warnings"]!.AsArray();
            Assert.Contains(warnings, w => (string?)w!["code"] == "htmlUnsupported"
                && (string?)w["path"] == "/steps/0/fields/body/content/0"
                && ((string?)w["message"])!.StartsWith("Step 0 (create 'warn'):", StringComparison.Ordinal)
                && ((string?)w["message"])!.Contains("element span", StringComparison.Ordinal));
            Assert.Contains(warnings, w => (string?)w!["code"] == "htmlUnsupported"
                && ((string?)w["message"])!.Contains("image img", StringComparison.Ordinal));
            Assert.Contains(warnings, w => (string?)w!["code"] == "markdownUnsupported"
                && ((string?)w["path"])!.StartsWith("/steps/1/fields/body/", StringComparison.Ordinal)
                && ((string?)w["message"])!.StartsWith("Step 1 (set 'warn'):", StringComparison.Ordinal));
        }

        // Many conversion warnings in one plan are bounded, with the count of the rest.
        var attrs = string.Concat(Enumerable.Range(0, 60).Select(i => $"on{i}=\"x\" "));
        var attrs2 = string.Concat(Enumerable.Range(60, 60).Select(i => $"on{i}=\"x\" "));
        var bounded = new JsonObject
        {
            ["plan"] = JsonNode.Parse("""
                {
                  "version": 1, "namespace": "6f1c2a7e-6c2e-4f1a-9a55-0f4f0f6d2b16", "changeset": { "title": "Many" }, "publish": false,
                  "steps": [
                    { "create": "landingPage", "key": "many", "site": "main", "parent": { "path": "/" },
                      "fields": { "slug": "many", "heading": "Many", "publishedOn": "2027-03-01", "body": { "$html": "" } } },
                    { "set": { "$key": "many" }, "fields": { "body": { "$html": "" } } }
                  ]
                }
                """)!,
        };
        bounded["plan"]!["steps"]![0]!["fields"]!["body"]!["$html"] = $"<p {attrs}>one</p>";
        bounded["plan"]!["steps"]![1]!["fields"]!["body"]!["$html"] = $"<p {attrs2}>two</p>";
        var many = (await host.Authoring.PostJson("plans/apply?dryRun=true", bounded)).Expect(HttpStatusCode.OK).Json["warnings"]!.AsArray();
        Assert.Equal(101, many.Count);
        Assert.All(many.Take(100), w => Assert.Equal("htmlUnsupported", (string?)w!["code"]));
        Assert.Equal("moreWarnings", (string?)many[100]!["code"]);
        Assert.Equal(20, (int)many[100]!["count"]!);
    }

    [Fact]
    public async Task Chunked_plan_runs_keep_html_conversion_warnings()
    {
        await using var host = await Hosts.StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Plans:DryRunStepLimit"] = "1",
            ["Aronia:Plans:ChunkSize"] = "1",
        });
        await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        var plan = JsonNode.Parse("""
            {
              "version": 1, "namespace": "6f1c2a7e-6c2e-4f1a-9a55-0f4f0f6d2b17", "changeset": { "title": "Run" }, "publish": false,
              "steps": [
                { "create": "landingPage", "key": "first", "site": "main", "parent": { "path": "/" },
                  "fields": { "slug": "first", "heading": "First", "publishedOn": "2027-03-01", "body": { "$html": "<p>one <span>x</span></p>" } } },
                { "create": "landingPage", "key": "second", "site": "main", "parent": { "path": "/" },
                  "fields": { "slug": "second", "heading": "Second", "publishedOn": "2027-03-01", "body": { "$html": "<p>two <img src=\"x\"></p>" } } }
              ]
            }
            """)!;
        var run = (await host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = plan })).Expect(HttpStatusCode.Accepted).Json["run"]!;
        await host.Services.GetRequiredService<Aronia.Plans.RunProcessor>().RunPendingAsync(TestContext.Current.CancellationToken);
        var done = (await host.Authoring.GetJson($"runs/{run["id"]}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("succeeded", (string?)done["state"]);
        var warnings = done["result"]!["warnings"]!.AsArray();
        Assert.Contains(warnings, w => (string?)w!["code"] == "htmlUnsupported" && (string?)w["path"] == "/steps/0/fields/body/content/0");
        Assert.Contains(warnings, w => (string?)w!["code"] == "htmlUnsupported" && (string?)w["path"] == "/steps/1/fields/body/content/0");
    }
}
