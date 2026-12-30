using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using System.Text.Json.Nodes;
using Aronia.Cli.Host;
using Microsoft.Extensions.DependencyInjection;

namespace Aronia.Cli.IntegrationTests;

/// <summary>
/// M5's "a coding agent edits the sample site through the stdio MCP": <c>aronia mcp</c> runs as a process, as Claude Code
/// would start it, against a host listening on loopback; the test speaks MCP to it over stdin and stdout.
/// </summary>
public sealed class McpStdioTests
{
    [Fact]
    public async Task A_coding_agent_finds_updates_previews_and_publishes_an_article_through_aronia_mcp()
    {
        var ct = TestContext.Current.CancellationToken;
        // The host builds preview links from the site's preview address.
        await using var host = await SampleHost.StartAsync(new Dictionary<string, string?> { ["Aronia:Sites:main:PreviewUrl"] = "https://www.example.com/preview?token={token}" }, listen: true);
        var address = host.Address!.ToString().TrimEnd('/');
        using var cli = new CliSession(host, Repo.PathOf("samples"));
        (await cli.RunAsync("login", "--env", address)).Ok();
        (await cli.RunAsync("seed", "--env", address)).Ok();
        File.WriteAllText(Path.Combine(cli.Home, "aronia.json"), new JsonObject
        {
            ["environments"] = new JsonObject { ["local"] = new JsonObject { ["url"] = address } },
            ["model"] = Repo.PathOf("samples", "Example.Model"),
            ["codegen"] = new JsonObject { ["output"] = Path.Combine(cli.Home, "aronia.gen.ts") },
        }.ToJsonString());

        await using var mcp = McpProcess.Start(cli.Home, cli.ConfigDirectory);
        var init = await mcp.RequestAsync("initialize", new JsonObject
        {
            ["protocolVersion"] = "2025-06-18",
            ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject { ["name"] = "test-agent", ["version"] = "1.0" },
        }, ct);
        Assert.Equal("2025-06-18", (string?)init["protocolVersion"]);
        Assert.Equal("aronia", (string?)init["serverInfo"]!["name"]);
        var instructions = (string)init["instructions"]!;
        Assert.Contains("Never work around a refusal", instructions, StringComparison.Ordinal);
        Assert.Contains("an agent: untargeted writes go to your per-client changeset", instructions, StringComparison.Ordinal);
        await mcp.NotifyAsync("notifications/initialized", ct);

        var tools = (await mcp.RequestAsync("tools/list", [], ct))["tools"]!.AsArray();
        JsonNode Tool(string name) => tools.Single(t => (string?)t!["name"] == name)!;
        foreach (var name in new[] { "whoami", "describe_schema", "find_entries", "get_entry", "update_entry", "create_changeset", "publish_changeset", "preview_link", "schema_status", "schema_plan", "codegen", "count_words", "get_history", "get_version", "restore_version", "search", "diff_versions",
            // The statistics module's, since this host has it.
            "list_findings", "entry_statistics", "page_statistics", "site_searches", "missing_pages" })
        {
            Assert.Contains(tools, t => (string?)t!["name"] == name);
        }
        Assert.True((bool)Tool("get_entry")["annotations"]!["readOnlyHint"]!);
        Assert.True((bool)Tool("get_history")["annotations"]!["readOnlyHint"]!);
        Assert.False((bool)Tool("restore_version")["annotations"]!["readOnlyHint"]!);
        Assert.True((bool)Tool("publish_changeset")["annotations"]!["destructiveHint"]!);
        Assert.False((bool)Tool("update_entry")["annotations"]!["readOnlyHint"]!);
        Assert.NotNull(Tool("update_entry")["inputSchema"]!["properties"]!["set"]);
        Assert.NotNull(Tool("publish_changeset")["inputSchema"]!["properties"]!["confirmToken"]);
        // One definition: every tool the catalog declares with [McpTool] is listed with the catalog's title, description and
        // annotations (the remote MCP server builds its tools from the same metadata).
        var executor = host.Services.GetRequiredService<Aronia.Operations.OperationExecutor>();
        Assert.DoesNotContain(tools, t => (string?)t!["name"] == "people_only");
        foreach (var operation in executor.Catalog.Operations.Where(o => o.Metadata.McpTool is not null && !o.Metadata.NoAgents))
        {
            var declared = operation.Metadata.McpTool!;
            var listed = Tool(declared.Name);
            Assert.Equal(Aronia.Operations.McpToolRules.Title(declared), (string?)listed["title"]);
            Assert.Equal(declared.Description ?? operation.Metadata.Summary, (string?)listed["description"]);
            var annotations = Aronia.Operations.McpToolRules.Annotations(operation.Metadata);
            Assert.Equal(annotations.ReadOnlyHint, (bool)listed["annotations"]!["readOnlyHint"]!);
            Assert.Equal(annotations.DestructiveHint, (bool)listed["annotations"]!["destructiveHint"]!);
        }
        // The CLI's copy of which operations are confirmed first is the core's rule, whatever the operation declares.
        foreach (var effect in Enum.GetValues<Aronia.Operations.Effect>())
        {
            foreach (var destructive in new[] { false, true })
            {
                var metadata = executor.Catalog.Operations[0].Metadata with { Effect = effect, Destructive = destructive };
                var copy = new CatalogOperation { Name = "test", Effect = JsonNamingPolicy.CamelCase.ConvertName(effect.ToString()), Destructive = destructive };
                Assert.True(Aronia.Operations.ConfirmationRules.AsksFirst(metadata) == copy.NeedsConfirmation, $"{effect}, destructive: {destructive}");
            }
        }
        Assert.Equal(Aronia.Operations.AgentRules.All, Aronia.Cli.Skill.SkillGenerator.Rules);

        // Orient, find the article, read it.
        Assert.True((bool)(await mcp.CallAsync("whoami", [], ct))["actor"]!["agent"]!);
        var article = (await mcp.CallAsync("describe_schema", new JsonObject { ["type"] = "article" }, ct));
        Assert.Contains(article["fields"]!.AsArray(), f => (string?)f!["key"] == "body");
        var found = await mcp.CallAsync("find_entries", new JsonObject { ["type"] = new JsonArray("article"), ["q"] = "layering" }, ct);
        var id = (string)found["items"]![0]!["id"]!;
        var withFields = await mcp.CallAsync("find_entries", new JsonObject { ["type"] = new JsonArray("article"), ["q"] = "layering", ["select"] = "heading,summary" }, ct);
        Assert.Equal(["heading", "summary"], withFields["items"]![0]!["fields"]!.AsObject().Select(p => p.Key));
        Assert.Equal("Layering for autumn hikes", (string?)withFields["items"]![0]!["fields"]!["heading"]);
        var read = await mcp.CallAsync("get_entry", new JsonObject { ["entry"] = id }, ct);
        Assert.Equal("Layering for autumn hikes", (string?)read["fields"]!["heading"]);

        // What the module counted for it: nothing yet.
        var counted = await mcp.CallAsync("entry_statistics", new JsonObject { ["entry"] = id }, ct);
        Assert.Equal("Layering for autumn hikes", (string?)counted["entry"]!["title"]);
        Assert.Equal(0, (int)counted["views"]!);

        // Update it with Markdown: the change goes to the agent's per-client changeset.
        var updated = await mcp.CallAsync("update_entry", new JsonObject
        {
            ["entry"] = id,
            ["set"] = new JsonObject
            {
                ["summary"] = "Rewritten by a coding agent.",
                ["body"] = new JsonObject { ["$markdown"] = "## Updated\n\nNow edited by an **agent** through MCP." },
            },
        }, ct);
        Assert.Equal("changeset", (string?)updated["target"]!["kind"]);
        var changeset = (string)updated["target"]!["changeset"]!["id"]!;
        // The result names the entry and says what changed; get_entry reads its fields.
        Assert.Null(updated["entry"]!["fields"]);
        Assert.Equal(id, (string?)updated["entry"]!["id"]);
        Assert.Equal("heading", (string?)updated["changes"]!.AsArray().Single(c => (string?)c!["path"] == "body")!["after"]!["content"]![0]!["type"]);
        // HTML works the same way and its warnings come back with the write.
        var htmlUpdate = await mcp.CallAsync("update_entry", new JsonObject
        {
            ["entry"] = id,
            ["set"] = new JsonObject
            {
                ["body"] = new JsonObject { ["$html"] = "<h2>Updated</h2><p>Now edited by an <strong>agent</strong> through MCP.</p><img src=\"x\">" },
            },
        }, ct);
        Assert.Contains(htmlUpdate["warnings"]!.AsArray(), w => (string?)w!["code"] == "htmlUnsupported" && ((string?)w["message"])!.Contains("image img", StringComparison.Ordinal));
        // find_entries returns selected fields, with long rich text shortened as get_entry does.
        await mcp.CallAsync("update_entry", new JsonObject
        {
            ["entry"] = id,
            ["set"] = new JsonObject { ["body"] = new JsonObject { ["$markdown"] = "## Updated\n\n" + new string('x', 3000) } },
        }, ct);
        var listedWithBody = await mcp.CallAsync("find_entries", new JsonObject
        {
            ["type"] = new JsonArray("article"), ["q"] = "layering", ["changeset"] = changeset, ["select"] = "heading,body",
        }, ct);
        Assert.Equal(["heading", "body"], listedWithBody["items"]![0]!["fields"]!.AsObject().Select(p => p.Key));
        Assert.True((bool?)listedWithBody["items"]![0]!["fields"]!["body"]!["$truncated"]);
        // The revision read before is the shared draft's: the refusal's fix is get_entry's input in the changeset.
        JsonObject Again(JsonNode revision) => new() { ["entry"] = id, ["set"] = new JsonObject { ["summary"] = "Rewritten again by a coding agent." }, ["baseRevision"] = revision.DeepClone() };
        var stale = (await mcp.CallAsync("update_entry", Again(read["sys"]!["revision"]!), ct, expectError: true))["error"]!;
        Assert.Equal("entries.get", (string?)stale["fix"]!["operation"]);
        Assert.Equal(changeset, (string?)stale["fix"]!["input"]!["changeset"]);
        var there = await mcp.CallAsync("get_entry", stale["fix"]!["input"]!.DeepClone().AsObject(), ct);
        await mcp.CallAsync("update_entry", Again(there["sys"]!["revision"]!), ct);
        var stillPublished = JsonNode.Parse(await host.Query.GetStringAsync("sites/main/resolve?path=/journal/2026/layering-for-autumn-hikes", ct))!;
        Assert.Equal("Frost in the shade, sun on the summit and rain on the way down. Three layers keep you comfortable through all of it.", (string?)stillPublished["entry"]!["fields"]!["summary"]);

        // The changeset's diff, a page at a time: the first page with its total and next.
        var withDiff = await mcp.CallAsync("get_changeset", new JsonObject { ["changeset"] = changeset, ["diff"] = true }, ct);
        Assert.Equal(1, (int)withDiff["diff"]!["total"]!);
        Assert.Null(withDiff["diff"]!["next"]);
        Assert.Equal(id, (string?)withDiff["diff"]!["entries"]![0]!["entry"]);
        var badCursor = await mcp.CallAsync("get_changeset", new JsonObject { ["changeset"] = changeset, ["diffCursor"] = "nope" }, ct, expectError: true);
        Assert.Contains("badCursor", badCursor.ToJsonString(), StringComparison.Ordinal);

        // An input of the wrong type is a typed usage problem, as from the remote server, and nothing runs.
        foreach (var (tool, name, value) in new (string, string, JsonNode)[]
        {
            ("get_entry", "select", 7), ("get_entry", "select", new JsonArray("heading")), ("get_changeset", "diffCursor", false),
            ("publish_changeset", "confirmToken", new JsonObject()), ("describe_schema", "type", 7), ("preview_link", "site", true),
            ("upload_asset", "path", 7), ("upload_asset", "alt", 7), ("upload_asset", "type", true), ("upload_asset", "locale", new JsonArray()), ("upload_asset", "changeset", 7),
        })
        {
            var arguments = tool switch
            {
                "get_entry" => new JsonObject { ["entry"] = id },
                "get_changeset" or "publish_changeset" => new JsonObject { ["changeset"] = changeset },
                "upload_asset" => new JsonObject { ["path"] = "aronia.json" },
                _ => [],
            };
            arguments[name] = value;
            var bad = (await mcp.CallAsync(tool, arguments, ct, expectError: true))["error"]!;
            Assert.Equal(("usage", "badInput", $"'{name}' is text."), ((string?)bad["code"], (string?)bad["reason"], (string?)bad["message"]));
            Assert.Equal($"Send {name} as a JSON string, or leave it out.", (string?)bad["hint"]);
        }
        foreach (var (tool, name, value, message) in new (string, string, JsonNode, string)[]
        {
            ("codegen", "check", "true", "'check' is true or false."),
            ("preview_link", "shared", "true", "'shared' is true or false."),
            ("preview_link", "changesets", changeset, "'changesets' is a list of changeset ids."),
            ("preview_link", "changesets", new JsonArray(changeset, 7), "'changesets' is a list of changeset ids."),
            ("preview_link", "changesets", new JsonArray((JsonNode?)null), "'changesets' is a list of changeset ids."),
        })
        {
            var bad = (await mcp.CallAsync(tool, new JsonObject { [name] = value }, ct, expectError: true))["error"]!;
            Assert.Equal(("usage", "badInput", message), ((string?)bad["code"], (string?)bad["reason"], (string?)bad["message"]));
        }
        Assert.Equal("upload_asset needs the file's path.", (string?)(await mcp.CallAsync("upload_asset", [], ct, expectError: true))["error"]!["message"]);

        // A preview link for the user.
        var preview = await mcp.CallAsync("preview_link", new JsonObject { ["changesets"] = new JsonArray(changeset), ["site"] = "main" }, ct);
        Assert.StartsWith("https://www.example.com/preview?token=arp_", (string?)preview["url"]);

        // Publishing needs a confirmation: the first call returns the dry run and a token, and nothing changes.
        var asked = await mcp.CallAsync("publish_changeset", new JsonObject { ["changeset"] = changeset }, ct);
        Assert.True((bool)asked["needsConfirmation"]!);
        Assert.NotNull(asked["dryRun"]);
        var token = (string)asked["confirmToken"]!;
        var unchanged = JsonNode.Parse(await host.Query.GetStringAsync("sites/main/resolve?path=/journal/2026/layering-for-autumn-hikes", ct))!;
        Assert.Equal("Frost in the shade, sun on the summit and rain on the way down. Three layers keep you comfortable through all of it.", (string?)unchanged["entry"]!["fields"]!["summary"]);
        // A refusal is a tool error with the server's reason and hint, never a crash.
        var refused = await mcp.CallAsync("publish_changeset", new JsonObject { ["changeset"] = changeset, ["confirmToken"] = "not-a-token" }, ct, expectError: true);
        Assert.Equal("badConfirmToken", (string?)refused["error"]!["reason"]);
        // A flag that isn't a JSON boolean is a typed usage problem, as on HTTP, and nothing runs.
        var mistyped = await mcp.CallAsync("publish_changeset", new JsonObject { ["changeset"] = changeset, ["dryRun"] = "true" }, ct, expectError: true);
        Assert.Equal("badInput", (string?)mistyped["error"]!["reason"]);
        // The user agreed: confirm with the token.
        var published = await mcp.CallAsync("publish_changeset", new JsonObject { ["changeset"] = changeset, ["confirmToken"] = token }, ct);
        Assert.Equal("published", (string?)published["changeset"]?["state"] ?? (string?)published["state"]);
        var live = JsonNode.Parse(await host.Query.GetStringAsync("sites/main/resolve?path=/journal/2026/layering-for-autumn-hikes", ct))!;
        Assert.Equal("Rewritten again by a coding agent.", (string?)live["entry"]!["fields"]!["summary"]);
        Assert.Equal("Updated", (string?)live["entry"]!["fields"]!["body"]!["content"]![0]!["content"]![0]!["text"]);

        // A people-only operation is refused: the stdio server doesn't offer it as a tool at all.
        var notOffered = await mcp.AnswerToAsync("""{"jsonrpc":"2.0","id":9001,"method":"tools/call","params":{"name":"people_only","arguments":{}}}""", ct);
        Assert.Contains("there is no tool", (string?)notOffered["error"]!["message"], StringComparison.OrdinalIgnoreCase);
        // The developer tools and a module's tool.
        Assert.True((bool)(await mcp.CallAsync("schema_status", [], ct))["upToDate"]!);
        Assert.Equal(3, (int)(await mcp.CallAsync("count_words", new JsonObject { ["text"] = "one two three" }, ct))["words"]!);
        var generated = await mcp.CallAsync("codegen", [], ct);
        Assert.True(File.Exists(Path.Combine(cli.Home, "aronia.gen.ts")), generated.ToJsonString());
        Assert.Equal(0, await mcp.CloseAsync(ct));
    }

    [Fact]
    public async Task Publishing_asks_the_user_through_elicitation_and_closing_stdin_with_a_question_open_exits_cleanly()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await SampleHost.StartAsync(listen: true);
        var address = host.Address!.ToString().TrimEnd('/');
        using var cli = new CliSession(host, Repo.PathOf("samples"));
        (await cli.RunAsync("login", "--env", address)).Ok();
        (await cli.RunAsync("seed", "--env", address)).Ok();
        File.WriteAllText(Path.Combine(cli.Home, "aronia.json"), new JsonObject
        {
            ["environments"] = new JsonObject { ["local"] = new JsonObject { ["url"] = address } },
        }.ToJsonString());

        await using var mcp = McpProcess.Start(cli.Home, cli.ConfigDirectory);
        await mcp.RequestAsync("initialize", new JsonObject
        {
            ["protocolVersion"] = "2025-06-18",
            ["capabilities"] = new JsonObject { ["elicitation"] = new JsonObject() },
            ["clientInfo"] = new JsonObject { ["name"] = "test-agent", ["version"] = "1.0" },
        }, ct);
        await mcp.NotifyAsync("notifications/initialized", ct);
        var found = await mcp.CallAsync("find_entries", new JsonObject { ["type"] = new JsonArray("article"), ["q"] = "layering" }, ct);
        var id = (string)found["items"]![0]!["id"]!;
        var updated = await mcp.CallAsync("update_entry", new JsonObject { ["entry"] = id, ["set"] = new JsonObject { ["summary"] = "Confirmed through elicitation." } }, ct);
        var changeset = (string)updated["target"]!["changeset"]!["id"]!;

        // The host declares elicitation: publishing asks the user, and the user's yes publishes.
        var call = await mcp.StartRequestAsync("tools/call", new JsonObject { ["name"] = "publish_changeset", ["arguments"] = new JsonObject { ["changeset"] = changeset } }, ct);
        var question = await mcp.ReadServerRequestAsync("elicitation/create", ct);
        Assert.Contains("changesets.publish", (string?)question["params"]!["message"], StringComparison.Ordinal);
        Assert.Equal("boolean", (string?)question["params"]!["requestedSchema"]!["properties"]!["confirm"]!["type"]);
        await mcp.RespondAsync(question["id"]!, new JsonObject { ["action"] = "accept", ["content"] = new JsonObject { ["confirm"] = true } }, ct);
        var published = await mcp.ReadResponseAsync(call, ct);
        Assert.False((bool)published["isError"]!, published.ToJsonString());
        var live = JsonNode.Parse(await host.Query.GetStringAsync("sites/main/resolve?path=/journal/2026/layering-for-autumn-hikes", ct))!;
        Assert.Equal("Confirmed through elicitation.", (string?)live["entry"]!["fields"]!["summary"]);

        // An answer that can't be read ends the call, not the server, and gets no answer of its own.
        var third = await mcp.CallAsync("update_entry", new JsonObject { ["entry"] = id, ["set"] = new JsonObject { ["summary"] = "Not published." } }, ct);
        var publish = new JsonObject { ["name"] = "publish_changeset", ["arguments"] = new JsonObject { ["changeset"] = (string)third["target"]!["changeset"]!["id"]! } };
        call = await mcp.StartRequestAsync("tools/call", publish.DeepClone().AsObject(), ct);
        question = await mcp.ReadServerRequestAsync("elicitation/create", ct);
        var ended = await mcp.AnswerToAsync($$$"""{"jsonrpc":"2.0","id":{{{question["id"]!.ToJsonString()}}},"result":{"action":"accept","content":{"confirm":true,"note":"\ud800"} } }""", ct);
        Assert.Equal(call, (int?)ended["id"]);
        Assert.True((bool)ended["result"]!["isError"]!, ended.ToJsonString());
        Assert.Contains("/result/content/note", (string)ended["result"]!["content"]![0]!["text"]!, StringComparison.Ordinal);

        // A cancellation whose reason was cut inside a character still cancels: the call's id is free again once it has ended.
        call = await mcp.StartRequestAsync("tools/call", publish, ct);
        await mcp.ReadServerRequestAsync("elicitation/create", ct);
        await mcp.WriteLineAsync($$$"""{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":{{{call}}},"reason":"\ud83d"} }""", ct);
        for (var i = 0; ; i++)
        {
            var answer = await mcp.AnswerToAsync($$$"""{"jsonrpc":"2.0","id":{{{call}}},"method":"ping"}""", ct);
            if (answer.ContainsKey("result"))
            {
                break;
            }
            Assert.True(i < 100, answer.ToJsonString());
            await Task.Delay(50, ct);
        }

        // A question nobody answers: closing stdin ends the server anyway.
        var second = await mcp.CallAsync("update_entry", new JsonObject { ["entry"] = id, ["set"] = new JsonObject { ["summary"] = "Never published." } }, ct);
        await mcp.StartRequestAsync("tools/call", new JsonObject { ["name"] = "publish_changeset", ["arguments"] = new JsonObject { ["changeset"] = (string)second["target"]!["changeset"]!["id"]! } }, ct);
        await mcp.ReadServerRequestAsync("elicitation/create", ct);
        Assert.Equal(0, await mcp.CloseAsync(ct));
    }

    [Fact]
    public async Task Declining_elicitation_leaves_the_content_unchanged_and_a_later_call_asks_again()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await SampleHost.StartAsync(listen: true);
        var address = host.Address!.ToString().TrimEnd('/');
        using var cli = new CliSession(host, Repo.PathOf("samples"));
        (await cli.RunAsync("login", "--env", address)).Ok();
        (await cli.RunAsync("seed", "--env", address)).Ok();
        File.WriteAllText(Path.Combine(cli.Home, "aronia.json"), new JsonObject
        {
            ["environments"] = new JsonObject { ["local"] = new JsonObject { ["url"] = address } },
        }.ToJsonString());
        await using var mcp = McpProcess.Start(cli.Home, cli.ConfigDirectory);
        await mcp.RequestAsync("initialize", new JsonObject
        {
            ["protocolVersion"] = "2025-06-18",
            ["capabilities"] = new JsonObject { ["elicitation"] = new JsonObject() },
            ["clientInfo"] = new JsonObject { ["name"] = "test-agent", ["version"] = "1.0" },
        }, ct);
        await mcp.NotifyAsync("notifications/initialized", ct);
        var found = await mcp.CallAsync("find_entries", new JsonObject { ["type"] = new JsonArray("article"), ["q"] = "layering" }, ct);
        var id = (string)found["items"]![0]!["id"]!;
        var updated = await mcp.CallAsync("update_entry", new JsonObject { ["entry"] = id, ["set"] = new JsonObject { ["summary"] = "Declined first." } }, ct);
        var changeset = (string)updated["target"]!["changeset"]!["id"]!;

        var call = await mcp.StartRequestAsync("tools/call", new JsonObject { ["name"] = "publish_changeset", ["arguments"] = new JsonObject { ["changeset"] = changeset } }, ct);
        var question = await mcp.ReadServerRequestAsync("elicitation/create", ct);
        await mcp.RespondAsync(question["id"]!, new JsonObject { ["action"] = "decline" }, ct);
        var declined = JsonNode.Parse((string)(await mcp.ReadResponseAsync(call, ct))["content"]![0]!["text"]!)!;
        Assert.True((bool?)declined["declined"]);
        Assert.Equal("Frost in the shade, sun on the summit and rain on the way down. Three layers keep you comfortable through all of it.",
            (string?)(JsonNode.Parse(await host.Query.GetStringAsync("sites/main/resolve?path=/journal/2026/layering-for-autumn-hikes", ct))!["entry"]!["fields"]!["summary"]));

        call = await mcp.StartRequestAsync("tools/call", new JsonObject { ["name"] = "publish_changeset", ["arguments"] = new JsonObject { ["changeset"] = changeset } }, ct);
        question = await mcp.ReadServerRequestAsync("elicitation/create", ct);
        await mcp.RespondAsync(question["id"]!, new JsonObject { ["action"] = "accept", ["content"] = new JsonObject { ["confirm"] = true } }, ct);
        var published = await mcp.ReadResponseAsync(call, ct);
        Assert.False((bool)published["isError"]!, published.ToJsonString());
        Assert.Equal("Declined first.",
            (string?)(JsonNode.Parse(await host.Query.GetStringAsync("sites/main/resolve?path=/journal/2026/layering-for-autumn-hikes", ct))!["entry"]!["fields"]!["summary"]));
        Assert.Equal(0, await mcp.CloseAsync(ct));
    }

    [Fact]
    public async Task A_confirmation_question_ends_with_confirmation_timeout_after_its_deadline()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await SampleHost.StartAsync(listen: true);
        var address = host.Address!.ToString().TrimEnd('/');
        using var cli = new CliSession(host, Repo.PathOf("samples"));
        (await cli.RunAsync("login", "--env", address)).Ok();
        (await cli.RunAsync("seed", "--env", address)).Ok();
        File.WriteAllText(Path.Combine(cli.Home, "aronia.json"), new JsonObject
        {
            ["environments"] = new JsonObject { ["local"] = new JsonObject { ["url"] = address } },
        }.ToJsonString());
        cli.WorkingDirectory = cli.Home;
        await using var mcp = new InProcessMcp(cli, TimeSpan.FromMilliseconds(300));
        await mcp.RequestAsync("initialize", new JsonObject
        {
            ["protocolVersion"] = "2025-06-18",
            ["capabilities"] = new JsonObject { ["elicitation"] = new JsonObject() },
            ["clientInfo"] = new JsonObject { ["name"] = "test-agent", ["version"] = "1.0" },
        }, ct);
        await mcp.NotifyAsync("notifications/initialized", ct);
        var found = await mcp.CallAsync("find_entries", new JsonObject { ["type"] = new JsonArray("article"), ["q"] = "layering" }, ct);
        var id = (string)found["items"]![0]!["id"]!;
        var updated = await mcp.CallAsync("update_entry", new JsonObject { ["entry"] = id, ["set"] = new JsonObject { ["summary"] = "Never answered." } }, ct);
        var changeset = (string)updated["target"]!["changeset"]!["id"]!;

        var call = await mcp.StartRequestAsync("tools/call", new JsonObject { ["name"] = "publish_changeset", ["arguments"] = new JsonObject { ["changeset"] = changeset } }, ct);
        await mcp.ReadServerRequestAsync("elicitation/create", ct);
        var response = await mcp.ReadResponseAsync(call, ct);
        Assert.True((bool)response["isError"]!, response.ToJsonString());
        var error = JsonNode.Parse((string)response["content"]![0]!["text"]!)!["error"]!;
        Assert.Equal("unavailable", (string?)error["code"]);
        Assert.Equal("confirmationTimeout", (string?)error["reason"]);
        Assert.Contains("Nothing changed", (string?)error["message"], StringComparison.Ordinal);
        Assert.Equal("Frost in the shade, sun on the summit and rain on the way down. Three layers keep you comfortable through all of it.",
            (string?)(JsonNode.Parse(await host.Query.GetStringAsync("sites/main/resolve?path=/journal/2026/layering-for-autumn-hikes", ct))!["entry"]!["fields"]!["summary"]));
        Assert.Equal(0, await mcp.CloseAsync(ct));
    }

    [Fact]
    public async Task Request_review_opens_the_approval_page_through_url_elicitation_or_returns_its_url()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await SampleHost.StartAsync(listen: true);
        var address = host.Address!.ToString().TrimEnd('/');
        using var cli = new CliSession(host, Repo.PathOf("samples"));
        (await cli.RunAsync("login", "--env", address)).Ok();
        (await cli.RunAsync("seed", "--env", address)).Ok();
        File.WriteAllText(Path.Combine(cli.Home, "aronia.json"), new JsonObject
        {
            ["environments"] = new JsonObject { ["local"] = new JsonObject { ["url"] = address } },
        }.ToJsonString());

        await using var mcp = McpProcess.Start(cli.Home, cli.ConfigDirectory);
        var init = await mcp.RequestAsync("initialize", new JsonObject
        {
            ["protocolVersion"] = "2025-11-25",
            ["capabilities"] = new JsonObject { ["elicitation"] = new JsonObject { ["form"] = new JsonObject(), ["url"] = new JsonObject() } },
            ["clientInfo"] = new JsonObject { ["name"] = "test-agent", ["version"] = "1.0" },
        }, ct);
        Assert.Contains("can't approve", (string?)init["instructions"], StringComparison.Ordinal);
        await mcp.NotifyAsync("notifications/initialized", ct);
        var found = await mcp.CallAsync("find_entries", new JsonObject { ["type"] = new JsonArray("article"), ["q"] = "layering" }, ct);
        var updated = await mcp.CallAsync("update_entry", new JsonObject { ["entry"] = (string)found["items"]![0]!["id"]!, ["set"] = new JsonObject { ["summary"] = "For review." } }, ct);
        var changeset = (string)updated["target"]!["changeset"]!["id"]!;

        var call = await mcp.StartRequestAsync("tools/call", new JsonObject { ["name"] = "request_review", ["arguments"] = new JsonObject { ["changeset"] = changeset } }, ct);
        var question = await mcp.ReadServerRequestAsync("elicitation/create", ct);
        Assert.Equal("url", (string?)question["params"]!["mode"]);
        Assert.Equal($"{address}/admin/changesets/{changeset}", (string?)question["params"]!["url"]);
        await mcp.RespondAsync(question["id"]!, new JsonObject { ["action"] = "accept" }, ct);
        var reviewed = await mcp.ReadResponseAsync(call, ct);
        Assert.False((bool)reviewed["isError"]!, reviewed.ToJsonString());
        Assert.Null(reviewed["structuredContent"]);
        var result = JsonNode.Parse((string)reviewed["content"]![0]!["text"]!)!;
        Assert.Equal("in_review", (string?)result["state"]);
        Assert.Equal($"{address}/admin/changesets/{changeset}", (string?)result["approvalUrl"]);
        Assert.Equal("accept", (string?)result["approval"]!["action"]);
        Assert.Equal(0, await mcp.CloseAsync(ct));

        // The CLI's own verbs: cs review prints the approval page, cs approve only points at it.
        var review = (await cli.RunAsync("cs", "review", changeset, "--env", address, "--json")).Ok();
        Assert.Contains($"/admin/changesets/{changeset}", review.Out, StringComparison.Ordinal);
        var approve = (await cli.RunAsync("cs", "approve", changeset, "--no-browser", "--env", address, "--json")).Ok();
        Assert.Contains($"{address}/admin/changesets/{changeset}", approve.Out, StringComparison.Ordinal);
        Assert.Contains("\"opened\":false", approve.Out.Replace(" ", "", StringComparison.Ordinal), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_host_that_opens_urls_but_shows_no_forms_gets_the_dry_run_and_its_token()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await SampleHost.StartAsync(listen: true);
        var address = host.Address!.ToString().TrimEnd('/');
        using var cli = new CliSession(host, Repo.PathOf("samples"));
        (await cli.RunAsync("login", "--env", address)).Ok();
        File.WriteAllText(Path.Combine(cli.Home, "aronia.json"), new JsonObject { ["environments"] = new JsonObject { ["local"] = new JsonObject { ["url"] = address } } }.ToJsonString());
        await using var mcp = McpProcess.Start(cli.Home, cli.ConfigDirectory);
        await mcp.RequestAsync("initialize", new JsonObject
        {
            ["protocolVersion"] = "2025-11-25",
            ["capabilities"] = new JsonObject { ["elicitation"] = new JsonObject { ["url"] = new JsonObject() } },
            ["clientInfo"] = new JsonObject { ["name"] = "t", ["version"] = "1" },
        }, ct);
        var created = await mcp.CallAsync("create_entry", new JsonObject { ["type"] = "author", ["fields"] = new JsonObject { ["name"] = "Ada" } }, ct);
        var asked = await mcp.CallAsync("publish_changeset", new JsonObject { ["changeset"] = (string)created["target"]!["changeset"]!["id"]! }, ct);
        Assert.True((bool?)asked["needsConfirmation"], asked.ToJsonString());
        Assert.NotNull(asked["confirmToken"]);
        Assert.Equal(0, await mcp.CloseAsync(ct));
    }

    [Fact]
    public async Task A_host_without_the_statistics_module_has_none_of_its_tools()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await SampleHost.StartAsync(listen: true, module: false);
        var address = host.Address!.ToString().TrimEnd('/');
        using var cli = new CliSession(host, Repo.PathOf("samples"));
        (await cli.RunAsync("login", "--env", address)).Ok();
        File.WriteAllText(Path.Combine(cli.Home, "aronia.json"), new JsonObject { ["environments"] = new JsonObject { ["local"] = new JsonObject { ["url"] = address } } }.ToJsonString());
        await using var mcp = McpProcess.Start(cli.Home, cli.ConfigDirectory);
        await mcp.RequestAsync("initialize", new JsonObject { ["protocolVersion"] = "2025-11-25", ["capabilities"] = new JsonObject(), ["clientInfo"] = new JsonObject { ["name"] = "t", ["version"] = "1" } }, ct);
        var tools = (await mcp.RequestAsync("tools/list", [], ct))["tools"]!.AsArray().Select(t => (string?)t!["name"]).ToList();
        Assert.Contains("find_entries", tools);
        Assert.Empty(tools.Intersect(["list_findings", "entry_statistics", "page_statistics", "site_searches", "missing_pages"]));
        Assert.Equal(0, await mcp.CloseAsync(ct));
    }

    [Fact]
    public async Task Malformed_arguments_are_a_badInput_tool_error()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await SampleHost.StartAsync(listen: true);
        var address = host.Address!.ToString().TrimEnd('/');
        using var cli = new CliSession(host, Repo.PathOf("samples"));
        (await cli.RunAsync("login", "--env", address)).Ok();
        File.WriteAllText(Path.Combine(cli.Home, "aronia.json"), new JsonObject { ["environments"] = new JsonObject { ["local"] = new JsonObject { ["url"] = address } } }.ToJsonString());
        await using var mcp = McpProcess.Start(cli.Home, cli.ConfigDirectory);
        await mcp.RequestAsync("initialize", new JsonObject { ["protocolVersion"] = "2025-11-25", ["capabilities"] = new JsonObject(), ["clientInfo"] = new JsonObject { ["name"] = "t", ["version"] = "1" } }, ct);

        foreach (var (tool, arguments, problem) in new[]
        {
            ("find_entries", """{"q":"\ud800"}""", "The text at '/q' holds half of a surrogate pair."),
            ("create_entry", """{"type":"article","fields":{"heading":"a","heading":"b"}}""", "The object at '/fields' has a property given twice."),
            ("whoami", """{"a":{"\ud800":1}}""", "A property name in the object at '/a' holds half of a surrogate pair."),
            ("describe_schema", """{"type":"article","type":"article"}""", "The object at the top level has a property given twice."),
        })
        {
            var result = await mcp.ReadResponseAsync(await mcp.StartRawCallAsync(tool, arguments, ct), ct);
            var text = (string)result["content"]![0]!["text"]!;
            Assert.True((bool)result["isError"]!, $"{tool} {arguments}: {text}");
            var error = JsonNode.Parse(text)!["error"]!;
            Assert.Equal("usage", (string?)error["code"]);
            Assert.Equal("badInput", (string?)error["reason"]);
            Assert.Equal($"The arguments aren't valid JSON: {problem}", (string?)error["message"]);
        }
        var list = await mcp.ReadResponseAsync(await mcp.StartRawCallAsync("whoami", "[1]", ct), ct);
        Assert.Contains("The arguments must be an object.", (string)list["content"]![0]!["text"]!, StringComparison.Ordinal);
        Assert.Equal(0, await mcp.CloseAsync(ct));
    }

    [Fact]
    public async Task A_malformed_message_is_a_parse_error_and_the_server_goes_on()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await SampleHost.StartAsync(listen: true);
        using var cli = new CliSession(host, Repo.PathOf("samples"));
        var local = new JsonObject { ["url"] = host.Address!.ToString().TrimEnd('/') };
        File.WriteAllText(Path.Combine(cli.Home, "aronia.json"), new JsonObject { ["environments"] = new JsonObject { ["local"] = local } }.ToJsonString());
        await using var mcp = McpProcess.Start(cli.Home, cli.ConfigDirectory);

        foreach (var (line, id) in new (string, int?)[]
        {
            ("""{"jsonrpc":"2.0","id":"\ud800","method":"ping"}""", null),
            ("""{"jsonrpc":"2.0","id":71,"id":72,"method":"ping"}""", null),
            ("""{"jsonrpc":"2.0","id":73,"method":"\ud800"}""", 73),
            ("""{"jsonrpc":"2.0","id":74,"method":"tools/call","params":{"name":"\ud800","arguments":{}}}""", 74),
            ("""{"jsonrpc":"2.0","id":75,"method":"tools/call","params":{"name":"whoami","name":"whoami"}}""", 75),
        })
        {
            var answer = await mcp.AnswerToAsync(line, ct);
            Assert.True((int?)answer["error"]?["code"] == -32700, $"{line}: {answer.ToJsonString()}");
            Assert.Equal(id, (int?)answer["id"]);
        }
        await mcp.RequestAsync("ping", [], ct);
        Assert.Equal(0, await mcp.CloseAsync(ct));
    }

    /// <summary>The aronia CLI's <c>mcp</c> command in process, with a test-chosen confirmation deadline.</summary>
    private sealed class InProcessMcp : IAsyncDisposable
    {
        private readonly Channel<string?> _input = Channel.CreateUnbounded<string?>();
        private readonly StringWriter _output = new();
        private readonly TextWriter _written;
        private readonly Task<int> _run;
        private int _offset;
        private int _id;

        public InProcessMcp(CliSession cli, TimeSpan confirmationTimeout)
        {
            _written = TextWriter.Synchronized(_output);
            var context = cli.CreateContext(_written, TextWriter.Synchronized(new StringWriter()), new ChannelLineReader(_input.Reader), confirmationTimeout);
            _run = AroniaCli.RunAsync(["mcp"], context, TestContext.Current.CancellationToken);
        }

        public async Task<JsonObject> RequestAsync(string method, JsonObject parameters, CancellationToken ct)
        {
            var id = ++_id;
            await WriteAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters }, ct);
            return (await ReadUntilAsync(m => m["method"] is null && (int?)m["id"] == id, ct))["result"]!.AsObject();
        }

        public async Task<int> StartRequestAsync(string method, JsonObject parameters, CancellationToken ct)
        {
            var id = ++_id;
            await WriteAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters }, ct);
            return id;
        }

        public Task<JsonObject> ReadServerRequestAsync(string method, CancellationToken ct) =>
            ReadUntilAsync(m => (string?)m["method"] == method, ct);

        public async Task<JsonObject> ReadResponseAsync(int id, CancellationToken ct) =>
            (await ReadUntilAsync(m => m["method"] is null && (int?)m["id"] == id, ct))["result"]!.AsObject();

        public async Task<JsonObject> CallAsync(string tool, JsonObject arguments, CancellationToken ct, bool expectError = false)
        {
            var result = await RequestAsync("tools/call", new JsonObject { ["name"] = tool, ["arguments"] = arguments }, ct);
            Assert.True((bool)result["isError"]! == expectError, $"{tool}: {result.ToJsonString()}");
            Assert.Null(result["structuredContent"]);
            return JsonNode.Parse((string)result["content"]![0]!["text"]!)!.AsObject();
        }

        public Task NotifyAsync(string method, CancellationToken ct) =>
            WriteAsync(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method }, ct);

        private Task WriteAsync(JsonObject message, CancellationToken ct) =>
            _input.Writer.WriteAsync(message.ToJsonString(), ct).AsTask();

        private async Task<JsonObject> ReadUntilAsync(Func<JsonObject, bool> match, CancellationToken ct)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            while (true)
            {
                string text;
                lock (_written)
                {
                    text = _output.ToString();
                }
                while (_offset < text.Length)
                {
                    var newline = text.IndexOf('\n', _offset);
                    if (newline < 0)
                    {
                        break;
                    }
                    var line = text[_offset..newline].TrimEnd('\r');
                    _offset = newline + 1;
                    if (line.Length == 0)
                    {
                        continue;
                    }
                    var message = JsonNode.Parse(line)!.AsObject();
                    if (match(message))
                    {
                        return message;
                    }
                }
                await Task.Delay(10, timeout.Token);
            }
        }

        public async Task<int> CloseAsync(CancellationToken ct)
        {
            _input.Writer.TryComplete();
            return await _run.WaitAsync(TimeSpan.FromSeconds(30), ct);
        }

        public async ValueTask DisposeAsync()
        {
            _input.Writer.TryComplete();
            try
            {
                await _run.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // The test has ended.
            }
        }
    }

    private sealed class ChannelLineReader(ChannelReader<string?> lines) : TextReader
    {
        public override async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
        {
            try
            {
                return await lines.ReadAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (ChannelClosedException)
            {
                return null;
            }
        }
    }

    /// <summary>The aronia CLI's <c>mcp</c> command as a process, spoken to line by line.</summary>
    private sealed class McpProcess : IAsyncDisposable
    {
        private readonly Process _process;
        private readonly System.Text.StringBuilder _stderr = new();
        private int _id;

        private McpProcess(Process process)
        {
            _process = process;
            process.ErrorDataReceived += (_, e) =>
            {
                lock (_stderr)
                {
                    _stderr.AppendLine(e.Data);
                }
            };
            process.BeginErrorReadLine();
        }

        public static McpProcess Start(string workingDirectory, string configDirectory)
        {
            var start = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = workingDirectory,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "aronia.dll"));
            start.ArgumentList.Add("mcp");
            foreach (var name in start.Environment.Keys.Where(k => k.StartsWith("ARONIA_", StringComparison.Ordinal)).ToList())
            {
                start.Environment.Remove(name);
            }
            start.Environment["ARONIA_CONFIG_DIR"] = configDirectory;
            start.Environment["HOME"] = workingDirectory;
            return new McpProcess(Process.Start(start)!);
        }

        public async Task<JsonObject> RequestAsync(string method, JsonObject parameters, CancellationToken ct)
        {
            var id = ++_id;
            await WriteAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters }, ct);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            while (true)
            {
                var line = await _process.StandardOutput.ReadLineAsync(timeout.Token)
                    ?? throw new InvalidOperationException($"aronia mcp closed its output.\nstderr: {Stderr}");
                var message = JsonNode.Parse(line)!.AsObject();
                if ((int?)message["id"] != id)
                {
                    continue;
                }
                if (message["error"] is { } error)
                {
                    throw new InvalidOperationException($"{method}: {error.ToJsonString()}\nstderr: {Stderr}");
                }
                return message["result"]!.AsObject();
            }
        }

        /// <summary>Sends a request without waiting for its response (the server may ask something first).</summary>
        public async Task<int> StartRequestAsync(string method, JsonObject parameters, CancellationToken ct)
        {
            var id = ++_id;
            await WriteAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters }, ct);
            return id;
        }

        /// <summary>Sends a tool call whose arguments are written as they are, malformed or not.</summary>
        public async Task<int> StartRawCallAsync(string tool, string arguments, CancellationToken ct)
        {
            var id = ++_id;
            await WriteLineAsync($$$"""{"jsonrpc":"2.0","id":{{{id}}},"method":"tools/call","params":{"name":"{{{tool}}}","arguments":{{{arguments}}}}}""", ct);
            return id;
        }

        /// <summary>Sends a line as it is, and reads the next message that is an answer.</summary>
        public async Task<JsonObject> AnswerToAsync(string line, CancellationToken ct)
        {
            await WriteLineAsync(line, ct);
            return await ReadUntilAsync(m => m.ContainsKey("error") || m.ContainsKey("result"), ct);
        }

        /// <summary>Reads lines until the server sends a request with <paramref name="method"/>.</summary>
        public Task<JsonObject> ReadServerRequestAsync(string method, CancellationToken ct) => ReadUntilAsync(m => (string?)m["method"] == method, ct);

        /// <summary>Reads lines until the response to request <paramref name="id"/>.</summary>
        public async Task<JsonObject> ReadResponseAsync(int id, CancellationToken ct) =>
            (await ReadUntilAsync(m => m["method"] is null && (int?)m["id"] == id, ct))["result"]!.AsObject();

        private async Task<JsonObject> ReadUntilAsync(Func<JsonObject, bool> match, CancellationToken ct)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            while (true)
            {
                var line = await _process.StandardOutput.ReadLineAsync(timeout.Token)
                    ?? throw new InvalidOperationException($"aronia mcp closed its output.\nstderr: {Stderr}");
                var message = JsonNode.Parse(line)!.AsObject();
                if (match(message))
                {
                    return message;
                }
            }
        }

        public Task RespondAsync(JsonNode id, JsonObject result, CancellationToken ct) =>
            WriteAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["result"] = result }, ct);

        public async Task<JsonObject> CallAsync(string tool, JsonObject arguments, CancellationToken ct, bool expectError = false)
        {
            var result = await RequestAsync("tools/call", new JsonObject { ["name"] = tool, ["arguments"] = arguments }, ct);
            Assert.True((bool)result["isError"]! == expectError, $"{tool}: {result.ToJsonString()}");
            Assert.Null(result["structuredContent"]);
            return JsonNode.Parse((string)result["content"]![0]!["text"]!)!.AsObject();
        }

        public Task NotifyAsync(string method, CancellationToken ct) => WriteAsync(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method }, ct);

        private Task WriteAsync(JsonObject message, CancellationToken ct) => WriteLineAsync(message.ToJsonString(), ct);

        public async Task WriteLineAsync(string line, CancellationToken ct)
        {
            await _process.StandardInput.WriteLineAsync(line.AsMemory(), ct);
            await _process.StandardInput.FlushAsync(ct);
        }

        public async Task<int> CloseAsync(CancellationToken ct)
        {
            _process.StandardInput.Close();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            await _process.WaitForExitAsync(timeout.Token);
            return _process.ExitCode;
        }

        private string Stderr
        {
            get
            {
                lock (_stderr)
                {
                    return _stderr.ToString();
                }
            }
        }

        public ValueTask DisposeAsync()
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
            }
            _process.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
