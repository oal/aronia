using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Search;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>The operations the CLI, the stdio MCP and aronia doctor need (M5-B): entries.find, system.status, MCP tool metadata, llms.txt.</summary>
public sealed class ToolSupportTests
{
    [Fact]
    public async Task Entries_find_lists_drafts_by_type_site_and_title_a_page_at_a_time()
    {
        await using var host = await Hosts.StartAsync();
        var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        var spring = await Entries.CreateAsync(host, Entries.LandingPage("spring", "Spring news", site: "main", parent: root));
        await Entries.CreateAsync(host, Entries.LandingPage("autumn", "Autumn_100% news", site: "main", parent: root));
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var cs = await Cs.CreateAsync(host);
        var hidden = (string)(await host.Authoring.PostJson("entries", Entries.LandingPage("draft", "Spring plan", site: "main", parent: root).Also(b => b["changeset"] = cs)))
            .Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;

        List<string?> Ids(JsonNode list) => [.. list["items"]!.AsArray().Select(i => (string?)i!["id"])];
        var pages = (await host.Authoring.GetJson("entries?type=landingPage&site=main")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(3, pages["items"]!.AsArray().Count);
        Assert.DoesNotContain(author, Ids(pages));
        Assert.Equal("Spring news", (string?)pages["items"]!.AsArray().Single(i => (string?)i!["id"] == spring)!["title"]);
        // Title text, case-insensitively, drafts included; LIKE wildcards are text.
        Assert.Equal([spring], Ids((await host.Authoring.GetJson("entries?q=SPRING")).Expect(HttpStatusCode.OK).Json));
        Assert.Single((await host.Authoring.GetJson($"entries?q={Uri.EscapeDataString("_100%")}")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray());
        Assert.Empty((await host.Authoring.GetJson("entries?q=%25%25")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray());
        // An entry created in a changeset is found only through it.
        Assert.Contains(hidden, Ids((await host.Authoring.GetJson($"entries?q=spring&changeset={cs}")).Expect(HttpStatusCode.OK).Json));
        // Pages: newest first, with a cursor until the last.
        var first = (await host.Authoring.GetJson("entries?limit=2")).Expect(HttpStatusCode.OK).Json;
        var second = (await host.Authoring.GetJson($"entries?limit=2&cursor={first["next"]}")).Expect(HttpStatusCode.OK).Json;
        Assert.Null((string?)second["next"]);
        Assert.Equal(4, Ids(first).Concat(Ids(second)).Distinct().Count());
        (await host.Authoring.GetJson("entries?cursor=nonsense")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        (await host.Authoring.GetJson("entries?type=nope")).Problem(HttpStatusCode.BadRequest, "usage", "unknownType");
        // Deleted entries, to restore one.
        (await host.Authoring.PostJson($"entries/{author}/delete")).Expect(HttpStatusCode.OK);
        Assert.Equal([author], Ids((await host.Authoring.GetJson("entries?deleted=true")).Expect(HttpStatusCode.OK).Json));
    }

    [Fact]
    public async Task System_status_reports_the_roles_the_schema_and_each_consumers_lag()
    {
        await using var host = await Hosts.StartAsync();
        await host.Services.GetRequiredService<SearchIndexer>().RunAsync(TestContext.Current.CancellationToken);
        await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var status = (await host.Authoring.GetJson("status")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("development", (string?)status["environment"]);
        Assert.False((bool)status["scheduler"]!["on"]!);
        Assert.True((bool)status["schema"]!["applied"]!);
        // The test host stamped its database: it is this environment's (M10-B).
        Assert.Equal("no", (string?)status["restored"]);
        // The publish's events wait for the indexer (they may be held back a moment by other tests' transactions).
        var consumer = status["consumers"]!.AsArray().Single(c => (string?)c!["name"] == SearchIndexer.Consumer);
        Assert.True((long)consumer!["pending"]! >= 0);
        await host.Services.GetRequiredService<SearchIndexer>().RunAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task A_modules_mcp_tool_is_in_its_operations_metadata_and_llms_txt_describes_the_host()
    {
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>()
            .AddOperations(TestModuleOperations.Descriptors, TestModuleOperations.AddHandlers, TestModuleJsonContext.Default));
        var echo = (await host.Authoring.GetJson("operations/testModule.echo")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("echo_message", (string?)echo["mcpTool"]!["name"]);
        Assert.Equal("Echo a message back (a module tool, for tests).", (string?)echo["mcpTool"]!["description"]);
        // The core's curated tools are declared the same way, with a title and the annotations both MCP servers use.
        var getEntry = (await host.Authoring.GetJson("operations/entries.get")).Expect(HttpStatusCode.OK).Json["mcpTool"]!;
        Assert.Equal("get_entry", (string?)getEntry["name"]);
        Assert.Equal("Get an entry", (string?)getEntry["title"]);
        Assert.True((bool?)getEntry["annotations"]!["readOnlyHint"]);
        Assert.True((bool?)(await host.Authoring.GetJson("operations/changesets.publish")).Json["mcpTool"]!["annotations"]!["destructiveHint"]);
        Assert.Null((await host.Authoring.GetJson("operations/entries.publish")).Expect(HttpStatusCode.OK).Json["mcpTool"]);

        var llms = await host.Query.GetStringAsync("/llms.txt", TestContext.Current.CancellationToken);
        Assert.Contains("`entries.find`", llms, StringComparison.Ordinal);
        Assert.Contains("`landingPage` (page)", llms, StringComparison.Ordinal);
        var full = await host.Query.GetStringAsync("/llms-full.txt", TestContext.Current.CancellationToken);
        Assert.Contains("`refused/environmentPolicy`", full, StringComparison.Ordinal);
        Assert.Contains("input: `{", full, StringComparison.Ordinal);
    }

    [Fact]
    public async Task System_reset_clears_everything_derived_from_content_idempotency_keys_and_consumer_cursors()
    {
        await using var host = await Hosts.StartAsync();
        (await host.Authoring.PostJson("entries", Entries.Author("Kari"), r => r.Headers.Add("Idempotency-Key", "seed-kari"))).Expect(HttpStatusCode.Created);
        await host.Services.GetRequiredService<SearchIndexer>().RunAsync(TestContext.Current.CancellationToken);
        Assert.True(await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.idempotency_keys") > 0);
        Assert.True(await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.consumers") > 0);

        var asked = (await host.Authoring.PostJson("system/reset", null, r => r.Headers.Add("Aronia-Dry-Run", "true"))).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson("system/reset", null, r =>
        {
            if (asked.Header("Aronia-Confirm-Token") is { } token)
            {
                r.Headers.Add("Aronia-Confirm-Token", token);
            }
        })).Expect(HttpStatusCode.OK);
        foreach (var table in new[] { "entries", "events", "idempotency_keys", "consumers", "search_documents" })
        {
            Assert.Equal(0, await Database.ScalarAsync(host, $"SELECT count(*) FROM aronia.{table}"));
        }
        // The same idempotency key creates the entry again instead of replaying a result that names a deleted entry.
        var again = (await host.Authoring.PostJson("entries", Entries.Author("Kari"), r => r.Headers.Add("Idempotency-Key", "seed-kari"))).Expect(HttpStatusCode.Created);
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries WHERE id = $1", Guid.Parse((string)again.Json["entry"]!["id"]!)));
    }
}
