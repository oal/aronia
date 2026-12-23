using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Plans;
using Aronia.Storage;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>What a plan and its run may ask of the host (docs/spec/08-agents.md#plans, 06's long-running operations).</summary>
public sealed class PlanLimitTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Pages nested in each other, each step's parent made by the step after it; the last is the site's root.</summary>
    private static JsonObject ChildrenFirst(int pages) => Plan([.. Enumerable.Range(0, pages).Select(i => (JsonNode)Page(i, i + 1 < pages ? i + 1 : null))]);

    private static JsonObject Page(int index, int? parent)
    {
        var step = new JsonObject
        {
            ["create"] = "landingPage", ["key"] = $"p{index}", ["site"] = "main",
            ["fields"] = new JsonObject { ["slug"] = $"p{index}", ["heading"] = $"Page {index}", ["publishedOn"] = "2027-03-01" },
        };
        if (parent is { } p)
        {
            step["parent"] = new JsonObject { ["$key"] = $"p{p}" };
        }
        return step;
    }

    private static JsonObject Plan(JsonArray steps) => new()
    {
        ["plan"] = new JsonObject
        {
            ["version"] = 1, ["namespace"] = "8a1d2c3b-4e5f-4a6b-8c7d-9e0f1a2b3c4d", ["changeset"] = new JsonObject { ["title"] = "Pages" }, ["steps"] = steps,
        },
    };

    private static Task<int> WorkAsync(AroniaTestHost host) => host.Services.GetRequiredService<RunProcessor>().RunPendingAsync(Ct);

    [Fact]
    public async Task A_plan_may_list_children_before_their_parents_through_100_later_steps()
    {
        await using var host = await Hosts.StartAsync();
        var applied = (await host.Authoring.PostJson("plans/apply", ChildrenFirst(101))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(101, applied["steps"]!.AsArray().Count(s => (string?)s!["outcome"] == "created"));
    }

    [Theory]
    [InlineData(102)]
    [InlineData(600)] // a run's
    public async Task A_longer_chain_of_later_parents_is_refused_before_anything_is_written(int pages)
    {
        await using var host = await Hosts.StartAsync();
        var problem = (await host.Authoring.PostJson("plans/apply", ChildrenFirst(pages))).Problem(HttpStatusCode.BadRequest, "usage", "tooComplex");
        Assert.Equal("/steps/0", (string?)problem["errors"]![0]!["pointer"]);
        Assert.Contains("'p0'", (string?)problem["detail"]);
        Assert.Empty((await host.Authoring.GetJson("changesets")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray());
        Assert.Empty((await host.Authoring.GetJson("runs")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray());
    }

    [Fact]
    public async Task Parents_before_their_children_may_nest_deeper_than_the_chain_of_later_ones()
    {
        await using var host = await Hosts.StartAsync();
        var steps = new JsonArray([.. Enumerable.Range(0, 150).Select(i => (JsonNode)Page(i, i > 0 ? i - 1 : null))]);
        (await host.Authoring.PostJson("plans/apply", Plan(steps))).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_step_that_fails_far_down_a_chain_is_named_once()
    {
        await using var host = await Hosts.StartAsync();
        var plan = ChildrenFirst(20);
        plan["plan"]!["steps"]![19]!["create"] = "nothing";
        var problem = (await host.Authoring.PostJson("plans/apply", plan)).Problem(HttpStatusCode.BadRequest, "usage", "unknownType");
        Assert.StartsWith("Step 19 (create 'p19'): ", (string?)problem["detail"], StringComparison.Ordinal);
        Assert.DoesNotContain("Step 18", (string?)problem["detail"]);
    }

    [Fact]
    public async Task A_run_no_worker_gets_further_with_fails_and_applying_the_plan_again_resumes_it()
    {
        await using var host = await Hosts.StartAsync(new Dictionary<string, string?> { ["Aronia:Plans:DryRunStepLimit"] = "3", ["Aronia:Plans:ChunkSize"] = "2" });
        var plan = Plan([.. Enumerable.Range(0, 5).Select(i => (JsonNode)new JsonObject { ["create"] = "author", ["key"] = $"a{i}", ["fields"] = new JsonObject { ["name"] = $"Author {i}" } })]);
        var id = (string)(await host.Authoring.PostJson("plans/apply", plan.DeepClone().AsObject())).Expect(HttpStatusCode.Accepted).Json["run"]!["id"]!;

        // Five workers take it up and stop before they get anywhere.
        await StopWorkersAsync(5);
        await WorkAsync(host);
        var failed = (await host.Authoring.GetJson($"runs/{id}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(("failed", "unavailable", "runInterrupted"), ((string?)failed["state"], (string?)failed["problem"]!["code"], (string?)failed["problem"]!["reason"]));

        // By hand it goes on, with as many tries again.
        var resumed = (await host.Authoring.PostJson("plans/apply", plan.DeepClone().AsObject())).Expect(HttpStatusCode.Accepted).Json;
        Assert.Equal(id, (string?)resumed["run"]!["id"]);
        await StopWorkersAsync(4);
        await WorkAsync(host);
        Assert.Equal("succeeded", (string?)(await host.Authoring.GetJson($"runs/{id}")).Expect(HttpStatusCode.OK).Json["state"]);

        async Task StopWorkersAsync(int count)
        {
            for (var i = 0; i < count; i++)
            {
                await using (var session = await host.Services.GetRequiredService<IStorage>().BeginAsync(Ct))
                {
                    Assert.NotNull(await session.Operations.ClaimRunAsync(host.Clock, RunProcessor.Lease, Ct));
                    await session.CommitAsync(Ct);
                }
                host.Clock.Advance(RunProcessor.Lease + TimeSpan.FromSeconds(1));
            }
        }
    }
}
