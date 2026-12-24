using System.Net;
using System.Text.Json.Nodes;
using Aronia.Operations;
using Aronia.Operations.Changesets;
using Aronia.Operations.Entries;
using Aronia.Plans;
using Aronia.TestModel;
using Aronia.TestStorage;
using Aronia.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Aronia.IntegrationTests;

/// <summary>
/// Applying a publishing plan into a changeset that already holds entries (issue 564): every entry publishing will lock
/// is locked with the plan's own before the first write (ADR 0022), including entries the changeset holds, their stored
/// subtrees, drafted pages below them and drafted entries under a moved anchor.
/// </summary>
public sealed class PlanPublishChangesetTests
{
    private static readonly Guid Namespace = new("3d9f1a6b-4c2e-4f7a-9b8d-1e5a7c3f9d21");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<AroniaTestHost> StartAsync(Dictionary<string, string?>? extra = null) =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<TestModel.MainSite>().AddSite<TestModel.DocsSite>(), configuration: extra);

    private static JsonObject Plan(string steps, Guid? changeset, bool publish, Guid? ns = null) => new()
    {
        ["version"] = 1,
        ["namespace"] = (ns ?? Namespace).ToString(),
        ["changeset"] = changeset is { } id
            ? new JsonObject { ["title"] = "Open", ["id"] = id.ToString() }
            : new JsonObject { ["title"] = "Plan" },
        ["steps"] = JsonNode.Parse($"[{steps}]"),
        ["publish"] = publish,
    };

    private static JsonObject Author(string key, string name) =>
        new() { ["create"] = "author", ["key"] = key, ["fields"] = new JsonObject { ["name"] = name } };

    private static async Task<JsonNode> ApplyAsync(AroniaTestHost host, JsonObject plan, bool dryRun = false) =>
        (await host.Authoring.PostJson(dryRun ? "plans/apply?dryRun=true" : "plans/apply", new JsonObject { ["plan"] = plan.DeepClone() }))
            .Expect(HttpStatusCode.OK).Json;

    private static Task<long> PublishedVersionsAsync(AroniaTestHost host, Guid entry) =>
        Database.ScalarAsync(host, "SELECT count(*) FROM aronia.versions WHERE entry_id = $1::uuid AND kind = 'published'", entry);

    private static async Task WaitForLockWaitAsync(AroniaTestHost host)
    {
        for (var i = 0; i < 400; i++)
        {
            if (await Database.ScalarAsync(host, "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'") > 0)
            {
                return;
            }
            await Task.Delay(25, Ct);
        }
        throw new TimeoutException("No session started waiting for a lock.");
    }

    [Fact]
    public async Task Applying_a_publishing_plan_into_a_changeset_that_holds_another_entry_publishes_both()
    {
        await using var host = await StartAsync();
        var changeset = Guid.NewGuid();
        var unnamed = DeterministicId.Create(Namespace, "unnamed");
        var named = DeterministicId.Create(Namespace, "named");
        await ApplyAsync(host, Plan(Author("unnamed", "Unnamed").ToJsonString(), changeset, publish: false));
        Assert.Equal(0, await PublishedVersionsAsync(host, unnamed));

        var plan = Plan(Author("named", "Named").ToJsonString(), changeset, publish: true);
        var dry = await ApplyAsync(host, plan, dryRun: true);
        Assert.True((bool)dry["dryRun"]!);
        Assert.Equal(changeset.ToString(), (string?)dry["changeset"]);
        Assert.Equal(0, await PublishedVersionsAsync(host, named));

        var real = await ApplyAsync(host, plan);
        Assert.True((bool)real["published"]!);
        Assert.Equal(changeset.ToString(), (string?)real["changeset"]);
        // The dry run saw what the real call did: the same steps, entries and warnings.
        Assert.Equal(dry["published"]!.ToJsonString(), real["published"]!.ToJsonString());
        Assert.Equal(dry["steps"]!.ToJsonString(), real["steps"]!.ToJsonString());
        Assert.Equal(dry["warnings"]!.ToJsonString(), real["warnings"]!.ToJsonString());

        Assert.True(await PublishedVersionsAsync(host, unnamed) > 0, "the author the changeset already held was not published");
        Assert.True(await PublishedVersionsAsync(host, named) > 0, "the plan's author was not published");
        var view = (await host.Authoring.GetJson($"changesets/{changeset}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("published", (string?)view["state"]);
    }

    [Fact]
    public async Task A_publishing_plan_into_a_changeset_that_holds_another_entry_keeps_the_plans_own_refusals_typed()
    {
        await using var host = await StartAsync();
        var changeset = Guid.NewGuid();
        var unnamed = DeterministicId.Create(Namespace, "unnamed");
        await ApplyAsync(host, Plan(Author("unnamed", "Unnamed").ToJsonString(), changeset, publish: false));

        var broken = new JsonObject { ["set"] = new JsonObject { ["$key"] = "missing" }, ["fields"] = new JsonObject { ["name"] = "Nobody" } };
        var plan = Plan(string.Join(",", Author("named", "Named").ToJsonString(), broken.ToJsonString()), changeset, publish: true);
        var problem = (await host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = plan })).Problem(HttpStatusCode.NotFound, "not_found", "entry");
        Assert.StartsWith("Step 1 (set 'missing')", (string?)problem["detail"], StringComparison.Ordinal);
        Assert.Equal(0, await PublishedVersionsAsync(host, unnamed));
        var view = (await host.Authoring.GetJson($"changesets/{changeset}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("open", (string?)view["state"]);
        Assert.Single(view["entries"]!.AsArray(), e => (string?)e!["id"] == unnamed.ToString());
    }

    [Fact]
    public async Task A_plan_run_in_chunks_publishes_the_entries_its_changeset_already_holds()
    {
        await using var host = await StartAsync(new()
        {
            ["Aronia:Plans:DryRunStepLimit"] = "2",
            ["Aronia:Plans:ChunkSize"] = "1",
        });
        var changeset = Guid.NewGuid();
        var old = DeterministicId.Create(Namespace, "old");
        await ApplyAsync(host, Plan(Author("old", "Old").ToJsonString(), changeset, publish: false));

        var steps = string.Join(",", new[] { ("a", "A"), ("b", "B"), ("c", "C") }.Select(s => Author(s.Item1, s.Item2).ToJsonString()));
        var started = (await host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = Plan(steps, changeset, publish: true) }))
            .Expect(HttpStatusCode.Accepted).Json;
        await host.Services.GetRequiredService<RunProcessor>().RunPendingAsync(Ct);
        var run = (await host.Authoring.GetJson($"runs/{started["run"]!["id"]!}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("succeeded", (string?)run["state"]);
        Assert.True((bool)run["result"]!["published"]!);
        Assert.Equal(changeset.ToString(), (string?)run["result"]!["changeset"]);

        foreach (var key in new[] { "old", "a", "b", "c" })
        {
            Assert.True(await PublishedVersionsAsync(host, DeterministicId.Create(Namespace, key)) > 0, $"the author '{key}' was not published");
        }
    }

    [Fact]
    public async Task Publishing_a_changesets_move_of_a_page_with_children_and_another_changesets_draft_below_it()
    {
        await using var host = await StartAsync();
        var root = Guid.Parse(await Routes.PageAsync(host, "home"));
        var a = Guid.Parse(await Routes.PageAsync(host, "a", root.ToString()));
        var child = Guid.Parse(await Routes.PageAsync(host, "child", a.ToString()));
        var b = Guid.Parse(await Routes.PageAsync(host, "b", root.ToString()));

        // Another changeset has a page drafted under a, which the move re-projects.
        var draftChangeset = (await host.ExecuteAsync(new CreateChangeset { Title = "Draft" })).Id;
        var drafted = Guid.Parse(await Entries.CreateAsync(host, Entries.LandingPage("drafted", "Drafted", site: "main", parent: a.ToString()).With("changeset", draftChangeset)));

        var moveChangeset = (await host.ExecuteAsync(new CreateChangeset { Title = "Move" })).Id;
        (await Routes.MoveAsync(host, a.ToString(), new JsonObject { ["parent"] = b, ["changeset"] = moveChangeset })).Expect(HttpStatusCode.OK);

        var planChangeset = await ApplyAsync(host, Plan(Author("named", "Named").ToJsonString(), moveChangeset, publish: true));
        Assert.True((bool)planChangeset["published"]!);
        Assert.Equal(a.ToString(), await Routes.EntryAtAsync(host, "/b/a"));
        Assert.Equal(child.ToString(), await Routes.EntryAtAsync(host, "/b/a/child"));
        Assert.True(await PublishedVersionsAsync(host, DeterministicId.Create(Namespace, "named")) > 0, "the plan's author was not published");

        var stillDrafted = (await host.Authoring.GetJson($"changesets/{draftChangeset}")).Expect(HttpStatusCode.OK).Json;
        Assert.Contains(stillDrafted["entries"]!.AsArray(), e => (string?)e!["id"] == drafted.ToString());
    }

    [Fact]
    public async Task Applying_a_publishing_plan_into_a_changeset_whose_anchor_it_moves_locks_drafted_anchored_entries()
    {
        await using var host = await StartAsync();
        var category = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "category",
            ["fields"] = new JsonObject { ["name"] = "Bikes", ["slug"] = "bikes" },
        });
        var product = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "product",
            ["site"] = "main",
            ["fields"] = new JsonObject { ["slug"] = "roadster", ["name"] = "Roadster", ["category"] = category },
        });
        var draftChangeset = (await host.ExecuteAsync(new CreateChangeset { Title = "Draft" })).Id;
        var draftProduct = await Entries.CreateAsync(host, new JsonObject
        {
            ["type"] = "product",
            ["site"] = "main",
            ["changeset"] = draftChangeset.ToString(),
            ["fields"] = new JsonObject { ["slug"] = "draft", ["name"] = "Draft", ["category"] = category },
        });

        var anchorChangeset = (await host.ExecuteAsync(new CreateChangeset { Title = "Rename category" })).Id;
        (await Routes.SlugAsync(host, category, "cycles", anchorChangeset.ToString())).Expect(HttpStatusCode.OK);
        var applied = await ApplyAsync(host, Plan(Author("named", "Named").ToJsonString(), anchorChangeset, publish: true));
        Assert.True((bool)applied["published"]!);
        Assert.Equal(product, await Routes.EntryAtAsync(host, "/products/cycles/roadster"));
        Assert.True(await PublishedVersionsAsync(host, DeterministicId.Create(Namespace, "named")) > 0, "the plan's author was not published");

        // The draft product in the other changeset is still there.
        var view = (await host.Authoring.GetJson($"changesets/{draftChangeset}")).Expect(HttpStatusCode.OK).Json;
        Assert.Contains(view["entries"]!.AsArray(), e => (string?)e!["id"] == draftProduct);
    }

    [Fact]
    public async Task A_writer_adding_an_entry_to_the_changeset_while_a_publishing_plan_runs_publishes_both_with_no_deadlock()
    {
        await using var host = await StartAsync();
        var changeset = (await host.ExecuteAsync(new CreateChangeset { Title = "Open" })).Id;
        var writerEntry = DeterministicId.Create(Namespace, "writer");
        var planEntry = DeterministicId.Create(Namespace, "plan");

        // A writer transaction adds its entry to the changeset and keeps its locks until released.
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var catalog = host.Services.GetRequiredService<OperationCatalog>();
        var executor = host.Services.GetRequiredService<OperationExecutor>();
        var createInput = new CreateEntry
        {
            Type = "author",
            Id = writerEntry,
            Fields = new JsonObject { ["name"] = "Concurrent" },
            Changeset = changeset,
        };
        var writer = executor.RunInTransactionAsync(catalog.Get(typeof(CreateEntry)), host.Actor, createInput, async (ctx, token) =>
        {
            await ctx.StepAsync(new CreateEntryHandler(), createInput, token);
            ready.TrySetResult();
            await release.Task.WaitAsync(token);
        }, Ct);
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        var applying = host.Authoring.PostJson("plans/apply", new JsonObject
        {
            ["plan"] = Plan(Author("plan", "Plan").ToJsonString(), changeset, publish: true),
        });
        if (SqliteTestStorage.Selected)
        {
            // SQLite has one writer: the plan waits for the writer's transaction to finish.
            await Task.Delay(TimeSpan.FromMilliseconds(300), Ct);
        }
        else
        {
            await WaitForLockWaitAsync(host);
        }
        Assert.False(applying.IsCompleted, "the plan didn't wait for the writer's transaction");
        release.TrySetResult();
        await writer.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        var applied = (await applying.WaitAsync(TimeSpan.FromSeconds(30), Ct)).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)applied["published"]!);

        Assert.True(await PublishedVersionsAsync(host, writerEntry) > 0, "the concurrent writer's entry was not published");
        Assert.True(await PublishedVersionsAsync(host, planEntry) > 0, "the plan's entry was not published");
        var view = (await host.Authoring.GetJson($"changesets/{changeset}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("published", (string?)view["state"]);
    }
}
