using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Content;
using Aronia.Operations;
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
    public async Task A_plan_may_list_children_before_their_parents_as_deep_as_a_tree_goes()
    {
        await using var host = await Hosts.StartAsync();
        const int deepest = RoutePaths.MaxDepth + 1;
        var applied = (await host.Authoring.PostJson("plans/apply", ChildrenFirst(deepest))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(deepest, applied["steps"]!.AsArray().Count(s => (string?)s!["outcome"] == "created"));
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_plan_puts_no_page_deeper_than_a_tree_goes(bool parentsFirst)
    {
        await using var host = await Hosts.StartAsync();
        const int pages = RoutePaths.MaxDepth + 2;
        var plan = parentsFirst ? Plan([.. Enumerable.Range(0, pages).Select(i => (JsonNode)Page(i, i > 0 ? i - 1 : null))]) : ChildrenFirst(pages);
        (await host.Authoring.PostJson("plans/apply", plan)).Problem(HttpStatusCode.UnprocessableEntity, "validation", "treeTooDeep");
        Assert.Empty((await host.Authoring.GetJson("changesets")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray());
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

    private static JsonObject Authors(string prefix) =>
        Plan([.. Enumerable.Range(0, 5).Select(i => (JsonNode)new JsonObject { ["create"] = "author", ["key"] = $"{prefix}{i}", ["fields"] = new JsonObject { ["name"] = $"Author {i}" } })]);

    [Fact]
    public async Task An_actor_has_at_most_five_unfinished_runs()
    {
        await using var host = await Hosts.StartAsync(new Dictionary<string, string?> { ["Aronia:Plans:DryRunStepLimit"] = "3" });
        var runs = new List<string>();
        for (var i = 0; i < 5; i++)
        {
            runs.Add((string)(await host.Authoring.PostJson("plans/apply", Authors($"r{i}-"))).Expect(HttpStatusCode.Accepted).Json["run"]!["id"]!);
        }
        (await host.Authoring.PostJson("plans/apply", Authors("more-"))).Problem(HttpStatusCode.Conflict, "conflict", "tooManyRuns");
        // Nothing is left of the refused one, and a plan whose run waits already still answers with that run.
        Assert.Equal(5, (await host.Authoring.GetJson("changesets")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray().Count);
        Assert.Equal(runs[0], (string?)(await host.Authoring.PostJson("plans/apply", Authors("r0-"))).Expect(HttpStatusCode.Accepted).Json["run"]!["id"]);

        // One that ended makes room, for a new run or for one to go on; there isn't room for both.
        (await host.Authoring.PostJson($"runs/{runs[0]}/cancel")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson("plans/apply", Authors("more-"))).Expect(HttpStatusCode.Accepted);
        (await host.Authoring.PostJson("plans/apply", Authors("r0-"))).Problem(HttpStatusCode.Conflict, "conflict", "tooManyRuns");

        Assert.Equal(5, await WorkAsync(host));
        Assert.Equal(runs[0], (string?)(await host.Authoring.PostJson("plans/apply", Authors("r0-"))).Expect(HttpStatusCode.Accepted).Json["run"]!["id"]);
    }

    [Fact]
    public async Task Actors_take_turns_with_their_runs()
    {
        await using var host = await Hosts.StartAsync();
        var storage = host.Services.GetRequiredService<IStorage>();
        await using (var session = await storage.BeginAsync(Ct))
        {
            // Kari's three were first; Ola's two and Nora's one came after.
            foreach (var (name, i) in new[] { "kari", "kari", "kari", "ola", "ola", "nora" }.Select((n, i) => (n, i)))
            {
                var at = host.Clock.GetUtcNow().AddMinutes(i - 10);
                await session.Operations.InsertRunAsync(new RunRow(Guid.CreateVersion7(at), "example.none", Actor.LocalDeveloper(name) with { Id = name }, RunStates.Queued, [], [], [],
                    null, null, false, 0, null, at, at, null), null, Ct);
            }
            await session.CommitAsync(Ct);
        }

        // Three workers at once: one of each person's, the oldest first.
        var first = new[] { await ClaimAsync(), await ClaimAsync(), await ClaimAsync() };
        Assert.Equal(["kari", "ola", "nora"], first.Select(r => r.Actor.Id));
        // As they end, whoever waited longest since theirs did is next.
        await EndAsync(first[1]);
        await EndAsync(first[0]);
        Assert.Equal("ola", (await ClaimAsync()).Actor.Id);
        Assert.Equal("kari", (await ClaimAsync()).Actor.Id);
        Assert.Equal("kari", (await ClaimAsync()).Actor.Id);

        async Task<RunRow> ClaimAsync()
        {
            await using var session = await storage.BeginAsync(Ct);
            var run = await session.Operations.ClaimRunAsync(host.Clock, RunProcessor.Lease, Ct);
            await session.CommitAsync(Ct);
            return run!;
        }

        async Task EndAsync(RunRow run)
        {
            host.Clock.Advance(TimeSpan.FromSeconds(1));
            await using var session = await storage.BeginAsync(Ct);
            Assert.True(await session.Operations.UpdateOwnedRunAsync(run with { State = RunStates.Succeeded, LeaseUntil = null, FinishedAt = host.Clock.GetUtcNow() }, run.Attempts, Ct));
            await session.CommitAsync(Ct);
        }
    }

    [Fact]
    public async Task Starts_at_the_same_moment_are_counted_one_after_another()
    {
        await using var host = await Hosts.StartAsync(new Dictionary<string, string?> { ["Aronia:Plans:DryRunStepLimit"] = "3" });
        var replies = await Task.WhenAll(Enumerable.Range(0, 30).Select(i => host.Authoring.PostJson("plans/apply", Authors($"s{i}-"))));
        Assert.Equal(5, replies.Count(r => r.Status == HttpStatusCode.Accepted));
        Assert.All(replies.Where(r => r.Status != HttpStatusCode.Accepted), r => r.Problem(HttpStatusCode.Conflict, "conflict", "tooManyRuns"));
        Assert.Equal(5, (await host.Authoring.GetJson("changesets?limit=50")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray().Count);
    }

    [Fact]
    public async Task A_run_that_goes_on_keeps_its_actors_turn()
    {
        await using var host = await Hosts.StartAsync();
        var storage = host.Services.GetRequiredService<IStorage>();
        var start = host.Clock.GetUtcNow().AddMinutes(-10);
        RunRow Run(string actor, int minute, string state) => new(Guid.CreateVersion7(start.AddMinutes(minute)), "example.none", Actor.LocalDeveloper(actor) with { Id = actor }, state, [], [], [],
            null, null, false, 0, null, start.AddMinutes(minute), start.AddMinutes(minute), state == RunStates.Queued ? null : start.AddMinutes(minute));
        await using (var session = await storage.BeginAsync(Ct))
        {
            // Ola's ended first, then Kari's, who has it go on; both have one waiting.
            var failed = Run("kari", 2, RunStates.Failed);
            foreach (var run in new[] { Run("ola", 1, RunStates.Succeeded), failed, Run("ola", 4, RunStates.Queued) })
            {
                await session.Operations.InsertRunAsync(run, null, Ct);
            }
            await session.Operations.UpdateRunAsync(failed with { State = RunStates.Queued, FinishedAt = null }, Ct);
            await session.CommitAsync(Ct);
        }
        await using (var session = await storage.BeginAsync(Ct))
        {
            Assert.Equal("ola", (await session.Operations.ClaimRunAsync(host.Clock, RunProcessor.Lease, Ct))!.Actor.Id);
            Assert.Equal("kari", (await session.Operations.ClaimRunAsync(host.Clock, RunProcessor.Lease, Ct))!.Actor.Id);
        }
    }

    [Fact]
    public async Task Claims_from_before_they_were_counted_dont_count()
    {
        await using var host = await Hosts.StartAsync(new Dictionary<string, string?> { ["Aronia:Plans:DryRunStepLimit"] = "3" });
        var id = (string)(await host.Authoring.PostJson("plans/apply", Authors("old"))).Expect(HttpStatusCode.Accepted).Json["run"]!["id"]!;
        // A long run of an older version: many claims (one per chunk or restart), and a checkpoint that says nothing of them.
        await Database.ExecuteAsync(host, "UPDATE aronia.runs SET attempts = 9");
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.runs WHERE checkpoint ->> 'claims' IS NOT NULL"));
        Assert.Equal(1, await WorkAsync(host));
        Assert.Equal("succeeded", (string?)(await host.Authoring.GetJson($"runs/{id}")).Expect(HttpStatusCode.OK).Json["state"]);
    }

    [Fact]
    public async Task A_runs_plan_is_kept_beside_it_and_goes_with_it()
    {
        await using var host = await Hosts.StartAsync(new Dictionary<string, string?> { ["Aronia:Plans:DryRunStepLimit"] = "3" });
        var id = Guid.Parse((string)(await host.Authoring.PostJson("plans/apply", Authors("a"))).Expect(HttpStatusCode.Accepted).Json["run"]!["id"]!);
        var storage = host.Services.GetRequiredService<IStorage>();
        await using (var session = await storage.BeginAsync(Ct))
        {
            var row = Assert.Single(await session.Operations.ListRunsAsync(null, 10, null, Ct));
            Assert.Equal(["changeset", "createdChangeset", "kind", "migration", "planHash"], row.Input.Select(p => p.Key).Order());
            Assert.Contains("\"Author 4\"", await session.Operations.GetRunPlanAsync(id, Ct), StringComparison.Ordinal);
        }
        await WorkAsync(host);
        await using (var session = await storage.BeginAsync(Ct))
        {
            Assert.Equal(1, await session.Operations.PruneRunsAsync(host.Clock.GetUtcNow().AddDays(1), Ct));
            await session.CommitAsync(Ct);
        }
        await using (var session = await storage.BeginAsync(Ct))
        {
            Assert.Null(await session.Operations.GetRunPlanAsync(id, Ct));
        }
    }
}
