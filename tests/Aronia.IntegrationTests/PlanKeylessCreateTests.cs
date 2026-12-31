using System.Net;
using System.Text.Json.Nodes;
using Aronia.AspNetCore;
using Aronia.Plans;
using Aronia.Testing;
using Aronia.TestModel;
using Microsoft.Extensions.DependencyInjection;

namespace Aronia.IntegrationTests;

/// <summary>
/// A plan's create step without a key makes its entry with a fresh id: that entry must be locked with the others, before
/// the plan's first write (ADR 0022), and not when the step fills it in.
/// </summary>
public sealed class PlanKeylessCreateTests
{
    private static readonly Guid Namespace = new("9a3c1e5f-2b4d-4f6a-8c7e-1d2b3a4c5e6f");
    private const string Editor = "keyless-editor@example.com";

    private static Task<AroniaTestHost> StartAsync(Dictionary<string, string?>? extra = null)
    {
        var settings = new Dictionary<string, string?> { [$"Aronia:Access:Grants:{Editor}:Roles:0"] = "editor" };
        foreach (var (key, value) in extra ?? [])
        {
            settings[key] = value;
        }
        return AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>(), configuration: settings);
    }

    /// <summary>Keyless creates (an author, a page) between keyed steps, and steps after them.</summary>
    private static JsonNode Plan() => JsonNode.Parse($$"""
        {
          "version": 1,
          "namespace": "{{Namespace}}",
          "changeset": { "title": "Keyless" },
          "steps": [
            { "create": "author", "key": "kari", "fields": { "name": "Kari" } },
            { "create": "author", "fields": { "name": "Nobody's key" } },
            { "create": "landingPage", "site": "main", "parent": { "path": "/" },
              "fields": { "slug": "keyless", "heading": "Keyless", "publishedOn": "2027-03-01" } },
            { "create": "author", "key": "ola", "fields": { "name": "Ola" } },
            { "set": { "$key": "kari" }, "fields": { "bio": "Writes" } }
          ]
        }
        """)!;

    private static void Applied(JsonNode result)
    {
        var steps = result["steps"]!.AsArray();
        Assert.Equal(5, steps.Count);
        Assert.All(steps.Take(4), s => Assert.Equal("created", (string?)s!["outcome"]));
    }

    [Fact]
    public async Task The_local_developer_applies_a_plan_with_keyless_creates()
    {
        await using var host = await StartAsync();
        await Routes.PageAsync(host, "home");
        var dry = (await host.Authoring.PostJson("plans/apply?dryRun=true", new JsonObject { ["plan"] = Plan() })).Expect(HttpStatusCode.OK).Json;
        Applied(dry);
        Applied((await host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = Plan() })).Expect(HttpStatusCode.OK).Json);
        Assert.Equal(3, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries WHERE type = 'author'"));
    }

    [Fact]
    public async Task A_user_applies_a_plan_with_keyless_creates()
    {
        await using var host = await StartAsync();
        await Routes.PageAsync(host, "home");
        using var editor = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(Editor, Editor, ["admin"], TestContext.Current.CancellationToken));
        Applied((await editor.PostJson("plans/apply", new JsonObject { ["plan"] = Plan() })).Expect(HttpStatusCode.OK).Json);
    }

    [Fact]
    public async Task A_run_applies_a_plan_with_keyless_creates_in_chunks()
    {
        await using var host = await StartAsync(new() { ["Aronia:Plans:DryRunStepLimit"] = "3", ["Aronia:Plans:ChunkSize"] = "2" });
        await Routes.PageAsync(host, "home");
        var run = (await host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = Plan() })).Expect(HttpStatusCode.Accepted).Json["run"]!;
        Assert.Equal(1, await host.Services.GetRequiredService<RunProcessor>().RunPendingAsync(TestContext.Current.CancellationToken));
        var done = (await host.Authoring.GetJson($"runs/{run["id"]}")).Expect(HttpStatusCode.OK).Json;
        Assert.True((string?)done["state"] == "succeeded", done.ToJsonString());
        Assert.Equal(3, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries WHERE type = 'author'"));
    }

    /// <summary>A publishing plan whose keyless pages are placed with after and before, under a parent the plan makes.</summary>
    private static JsonNode PlacedPlan() => JsonNode.Parse($$"""
        {
          "version": 1,
          "namespace": "{{Namespace}}",
          "changeset": { "title": "Placed" },
          "publish": true,
          "steps": [
            { "create": "landingPage", "key": "docs", "site": "main", "parent": { "path": "/" },
              "fields": { "slug": "docs", "heading": "Docs", "publishedOn": "2027-03-01" } },
            { "create": "landingPage", "key": "first", "site": "main", "parent": { "$key": "docs" },
              "fields": { "slug": "first", "heading": "First", "publishedOn": "2027-03-01" } },
            { "create": "landingPage", "key": "last", "site": "main", "parent": { "$key": "docs" }, "after": { "$key": "first" },
              "fields": { "slug": "last", "heading": "Last", "publishedOn": "2027-03-01" } },
            { "create": "landingPage", "site": "main", "parent": { "$key": "docs" }, "before": { "$key": "last" },
              "fields": { "slug": "middle", "heading": "Middle", "publishedOn": "2027-03-01" } },
            { "create": "landingPage", "site": "main", "parent": { "$key": "docs" }, "before": { "$key": "first" },
              "fields": { "slug": "top", "heading": "Top", "publishedOn": "2027-03-01" } },
            { "create": "author", "fields": { "name": "Nobody's key" } }
          ]
        }
        """)!;

    private static HttpClient Agent(AroniaTestHost host)
    {
        var client = host.CreateAuthoringClient();
        client.DefaultRequestHeaders.Add("Aronia-Agent", "true");
        client.DefaultRequestHeaders.Add("Aronia-Client", "claude");
        return client;
    }

    /// <summary>A step's outcome without the ids a keyless create makes afresh on every call.</summary>
    private static List<string> Outcomes(JsonNode result) =>
        [.. result["steps"]!.AsArray().Select(s => $"{s!["index"]}:{s["action"]}:{s["outcome"]}")];

    [Fact]
    public async Task An_agent_confirms_a_publishing_plan_with_keyless_creates_with_its_dry_runs_token()
    {
        await using var host = await StartAsync();
        await Routes.PageAsync(host, "home");
        using var agent = Agent(host);
        var body = new JsonObject { ["plan"] = PlacedPlan() };
        (await agent.PostJson("plans/apply", body.DeepClone())).Problem((HttpStatusCode)428, "needs_confirmation", "confirmTokenRequired");

        var dry = (await agent.PostJson("plans/apply?dryRun=true", body.DeepClone())).Expect(HttpStatusCode.OK);
        var token = dry.Header("Aronia-Confirm-Token");
        Assert.NotNull(token);
        var real = (await agent.PostJson("plans/apply", body.DeepClone(), r => r.Headers.Add("Aronia-Confirm-Token", token))).Expect(HttpStatusCode.OK).Json;

        // The dry run's steps are the real call's: the same outcomes, and the same entries where a key names them.
        Assert.Equal(Outcomes(dry.Json), Outcomes(real));
        Assert.All(Enumerable.Range(0, 6), i => Assert.Equal("created", (string?)real["steps"]![i]!["outcome"]));
        foreach (var i in new[] { 0, 1, 2 })
        {
            Assert.Equal((string?)dry.Json["steps"]![i]!["entry"], (string?)real["steps"]![i]!["entry"]);
        }
        Assert.True((bool)real["published"]!);
        Assert.Equal(["top", "first", "middle", "last"], await ChildSlugsAsync(host, "/docs"));
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.published_documents WHERE type = 'author'"));
    }

    [Fact]
    public async Task An_agent_confirms_a_publishing_plan_with_a_keyless_create_and_a_set_with_its_dry_runs_token()
    {
        await using var host = await StartAsync();
        var home = await Routes.PageAsync(host, "home");
        using var agent = Agent(host);
        var plan = JsonNode.Parse($$"""
            {
              "version": 1,
              "namespace": "{{Namespace}}",
              "changeset": { "title": "Keyless and set" },
              "publish": true,
              "steps": [
                { "create": "author", "fields": { "name": "Nobody's key" } },
                { "set": "{{home}}", "fields": { "heading": "Home changed" } }
              ]
            }
            """)!;
        var body = new JsonObject { ["plan"] = plan };
        (await agent.PostJson("plans/apply", body.DeepClone())).Problem((HttpStatusCode)428, "needs_confirmation", "confirmTokenRequired");
        var dry = (await agent.PostJson("plans/apply?dryRun=true", body.DeepClone())).Expect(HttpStatusCode.OK);
        var token = dry.Header("Aronia-Confirm-Token");
        Assert.NotNull(token);
        var real = (await agent.PostJson("plans/apply", body.DeepClone(), r => r.Headers.Add("Aronia-Confirm-Token", token))).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)real["published"]!);
        var steps = real["steps"]!.AsArray();
        Assert.Equal(("author", "Nobody's key"), ((string?)steps[0]!["type"], (string?)steps[0]!["title"]));
        Assert.Equal(("landingPage", "Home changed"), ((string?)steps[1]!["type"], (string?)steps[1]!["title"]));
    }

    [Fact]
    public async Task Keyless_pages_are_placed_with_after_and_before()
    {
        await using var host = await StartAsync();
        await Routes.PageAsync(host, "home");
        var applied = (await host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = PlacedPlan() })).Expect(HttpStatusCode.OK).Json;
        Assert.All(applied["steps"]!.AsArray(), s => Assert.Equal("created", (string?)s!["outcome"]));
        Assert.Equal(["top", "first", "middle", "last"], await ChildSlugsAsync(host, "/docs"));
    }

    private static async Task<List<string>> ChildSlugsAsync(AroniaTestHost host, string path)
    {
        var parent = await Routes.EntryAtAsync(host, path);
        var tree = (await host.Query.GetJson($"sites/main/tree?root={parent}&depth=1&select=slug")).Expect(HttpStatusCode.OK).Json;
        return [.. tree["items"]!.AsArray().Skip(1).Select(c => (string)c!["fields"]!["slug"]!)];
    }
}
