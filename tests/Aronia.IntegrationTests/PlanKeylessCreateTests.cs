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
}
