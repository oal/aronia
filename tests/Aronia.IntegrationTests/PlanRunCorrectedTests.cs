using System.Net;
using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Operations;
using Aronia.Operations.Changesets;
using Aronia.Operations.Entries;
using Aronia.Operations.Runs;
using Aronia.Plans;
using Aronia.Storage;
using Aronia.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Aronia.IntegrationTests;

/// <summary>
/// Issue 924: a large plan that failed partway can be corrected and applied again. The untouched changeset of the failed
/// (or cancelled) run is replaced, as long as it is only that actor's own plan output; otherwise the plan is refused
/// and the refused run's empty changeset is removed.
/// </summary>
public sealed class PlanRunCorrectedTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Guid Namespace = new("6f1c2a52-5d0e-4c55-9a43-1f0e7a2b9c11");
    private const string Other = "other@example.com";

    private static Task<AroniaTestHost> StartAsync(Dictionary<string, string?>? extra = null)
    {
        var configuration = new Dictionary<string, string?>
        {
            ["Aronia:Plans:DryRunStepLimit"] = "1",
            ["Aronia:Plans:ChunkSize"] = "1",
            [$"Aronia:Access:Grants:{Other}:Roles:0"] = "editor",
        };
        foreach (var (key, value) in extra ?? [])
        {
            configuration[key] = value;
        }
        return Hosts.StartAsync(configuration);
    }

    private static JsonObject Author(string key, string name, JsonObject? extra = null)
    {
        var fields = new JsonObject { ["name"] = name };
        foreach (var (field, value) in extra ?? [])
        {
            fields[field] = value?.DeepClone();
        }
        return new JsonObject { ["create"] = "author", ["key"] = key, ["fields"] = fields };
    }

    private static JsonObject Plan(IEnumerable<JsonObject> steps, bool publish) => new()
    {
        ["plan"] = new JsonObject
        {
            ["version"] = 1,
            ["namespace"] = Namespace.ToString(),
            ["changeset"] = new JsonObject { ["title"] = "Plan" },
            ["steps"] = new JsonArray([.. steps.Select(step => (JsonNode)step.DeepClone())]),
            ["publish"] = publish,
        },
    };

    /// <summary>The issue's plan: two authors, the second with a field the model doesn't have until fixed.</summary>
    private static JsonObject IssuePlan(bool publish, bool corrected) =>
        Plan([
            Author("a0", "Author 0"),
            Author("a1", "Author 1", corrected ? null : new JsonObject { ["noSuchField"] = 1 }),
        ], publish);

    private static async Task<JsonObject> StartAndRunAsync(AroniaTestHost host, JsonObject body)
    {
        var started = (await host.Authoring.PostJson("plans/apply", body)).Expect(HttpStatusCode.Accepted).Json;
        await host.Services.GetRequiredService<RunProcessor>().RunPendingAsync(Ct);
        var run = (await host.Authoring.GetJson($"runs/{started["run"]!["id"]}")).Expect(HttpStatusCode.OK).Json;
        run["changeset"] = (string?)started["changeset"];
        return run;
    }

    private static Task<long> CreatedInAsync(AroniaTestHost host, Guid changeset) =>
        Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries WHERE created_in = $1", changeset);

    private static Task<long> PublishedAsync(AroniaTestHost host, Guid entry) =>
        Database.ScalarAsync(host, "SELECT count(*) FROM aronia.versions WHERE entry_id = $1 AND kind = 'published'", entry);

    private static async Task<JsonObject> CheckAsync(AroniaTestHost host, JsonObject body) =>
        (await host.Authoring.PostJson("plans/check", body)).Expect(HttpStatusCode.OK).Json;

    private static PlanDocument PlanOf(JsonObject body) =>
        System.Text.Json.JsonSerializer.Deserialize<PlanDocument>(body["plan"]!.ToJsonString(), Aronia.Json.AroniaJson.Context.PlanDocument)!;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_issue_reproduced_applies_and_publishes_after_correcting_the_plan(bool publish)
    {
        await using var host = await StartAsync();
        var broken = await StartAndRunAsync(host, IssuePlan(publish, corrected: false));
        Assert.Equal("failed", (string?)broken["state"]);
        Assert.Equal("unknownField", (string?)broken["problem"]!["reason"]);
        Assert.StartsWith("Step 1 (create 'a1')", (string?)broken["problem"]!["detail"], StringComparison.Ordinal);
        var first = Guid.Parse((string)broken["changeset"]!);
        Assert.Equal(1, await CreatedInAsync(host, first));
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.changesets WHERE state = 'open'"));

        var corrected = await StartAndRunAsync(host, IssuePlan(publish, corrected: true));
        Assert.Equal("succeeded", (string?)corrected["state"]);
        var second = Guid.Parse((string)corrected["result"]!["changeset"]!);
        Assert.NotEqual(first, second);
        Assert.Equal("abandoned", await Database.ScalarTextAsync(host, "SELECT state FROM aronia.changesets WHERE id = $1", first));
        Assert.Equal(0, await CreatedInAsync(host, first));
        Assert.Equal(publish, (bool)corrected["result"]!["published"]!);
        var a0 = DeterministicId.Create(Namespace, "a0");
        var a1 = DeterministicId.Create(Namespace, "a1");
        Assert.Equal(publish, await PublishedAsync(host, a0) > 0);
        Assert.Equal(publish, await PublishedAsync(host, a1) > 0);
        Assert.Equal(publish ? "published" : "open",
            await Database.ScalarTextAsync(host, "SELECT state FROM aronia.changesets WHERE id = $1", second));
        if (!publish)
        {
            Assert.Equal(2, await CreatedInAsync(host, second));
        }
    }

    [Fact]
    public async Task A_corrected_plan_that_drops_a_key_does_not_publish_the_dropped_entry()
    {
        await using var host = await StartAsync();
        // The third step fails after the first two chunks wrote a0 and a1.
        var broken = await StartAndRunAsync(host, Plan([
            Author("a0", "Author 0"),
            Author("a1", "Author 1"),
            Author("a2", "Author 2", new JsonObject { ["noSuchField"] = 1 }),
        ], publish: true));
        Assert.Equal("failed", (string?)broken["state"]);
        var first = Guid.Parse((string)broken["changeset"]!);
        Assert.Equal(2, await CreatedInAsync(host, first));

        // The correction removes a1: it must not be published along with the kept steps.
        var corrected = await StartAndRunAsync(host, Plan([Author("a0", "Author 0"), Author("a2", "Author 2")], publish: true));
        Assert.Equal("succeeded", (string?)corrected["state"]);
        Assert.True((bool)corrected["result"]!["published"]!);
        Assert.Equal("abandoned", await Database.ScalarTextAsync(host, "SELECT state FROM aronia.changesets WHERE id = $1", first));
        Assert.Equal(0, await CreatedInAsync(host, first));
        var a0 = DeterministicId.Create(Namespace, "a0");
        var a1 = DeterministicId.Create(Namespace, "a1");
        var a2 = DeterministicId.Create(Namespace, "a2");
        Assert.True(await PublishedAsync(host, a0) > 0);
        Assert.Equal(0, await PublishedAsync(host, a1));
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries WHERE id = $1", a1));
        Assert.True(await PublishedAsync(host, a2) > 0);
    }

    [Fact]
    public async Task A_correction_that_falls_to_the_dry_run_limit_replaces_the_failed_changeset_in_a_dry_run_and_a_real_call()
    {
        await using var host = await StartAsync();
        var broken = await StartAndRunAsync(host, IssuePlan(publish: false, corrected: false));
        Assert.Equal("failed", (string?)broken["state"]);
        var first = Guid.Parse((string)broken["changeset"]!);
        Assert.Equal(1, await CreatedInAsync(host, first));

        // One step: at the limit, so it applies in the operation's transaction, dry run rolled back included.
        var small = Plan([Author("a0", "Author 0")], publish: false);
        var dry = (await host.Authoring.PostJson("plans/apply?dryRun=true", small)).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)dry["dryRun"]!);
        Assert.Equal("open", await Database.ScalarTextAsync(host, "SELECT state FROM aronia.changesets WHERE id = $1", first));
        Assert.Equal(1, await CreatedInAsync(host, first));
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.changesets"));

        var real = (await host.Authoring.PostJson("plans/apply", small)).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("abandoned", await Database.ScalarTextAsync(host, "SELECT state FROM aronia.changesets WHERE id = $1", first));
        Assert.Equal(0, await CreatedInAsync(host, first));
        var second = Guid.Parse((string)real["changeset"]!);
        Assert.Equal("open", await Database.ScalarTextAsync(host, "SELECT state FROM aronia.changesets WHERE id = $1", second));
        Assert.Equal(1, await CreatedInAsync(host, second));
    }

    [Fact]
    public async Task Plan_check_agrees_with_apply_on_a_failed_runs_replaceable_changeset()
    {
        await using var host = await StartAsync();
        var broken = await StartAndRunAsync(host, IssuePlan(publish: false, corrected: false));
        var first = Guid.Parse((string)broken["changeset"]!);
        var corrected = IssuePlan(publish: false, corrected: true);

        var check = await CheckAsync(host, corrected);
        Assert.True((bool)check["valid"]!, check.ToJsonString());
        Assert.Equal(0, (int?)check["problemCount"]);

        var applied = await StartAndRunAsync(host, corrected);
        Assert.Equal("succeeded", (string?)applied["state"]);
        Assert.Equal("abandoned", await Database.ScalarTextAsync(host, "SELECT state FROM aronia.changesets WHERE id = $1", first));
    }

    [Fact]
    public async Task A_cancelled_runs_untouched_changeset_is_replaced_too()
    {
        await using var host = await StartAsync();
        var started = (await host.Authoring.PostJson("plans/apply", IssuePlan(publish: false, corrected: false))).Expect(HttpStatusCode.Accepted).Json;
        var changeset = Guid.Parse((string)started["changeset"]!);
        var runId = Guid.Parse((string)started["run"]!["id"]!);
        // The run wrote a chunk into its changeset, then was cancelled before going on.
        var a0 = DeterministicId.Create(Namespace, "a0");
        await host.ExecuteAsync(new CreateEntry
        {
            Type = "author", Id = a0, Changeset = changeset, Fields = new JsonObject { ["name"] = "Author 0" },
        });
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        (await host.Authoring.PostJson($"runs/{runId}/cancel")).Expect(HttpStatusCode.OK);
        Assert.Equal(1, await CreatedInAsync(host, changeset));

        // A corrected plan replaces the cancelled run's untouched changeset.
        var corrected = await StartAndRunAsync(host, Plan([Author("a0", "Author 0"), Author("a1", "Author 1")], publish: false));
        Assert.Equal("succeeded", (string?)corrected["state"]);
        Assert.NotEqual(changeset, Guid.Parse((string)corrected["result"]!["changeset"]!));
        Assert.Equal("abandoned", await Database.ScalarTextAsync(host, "SELECT state FROM aronia.changesets WHERE id = $1", changeset));
        Assert.Equal(0, await CreatedInAsync(host, changeset));
        Assert.Equal(2, await CreatedInAsync(host, Guid.Parse((string)corrected["result"]!["changeset"]!)));
    }

    private static async Task<JsonObject> FailedAsync(AroniaTestHost host)
    {
        var broken = await StartAndRunAsync(host, IssuePlan(publish: false, corrected: false));
        Assert.Equal("failed", (string?)broken["state"]);
        return broken;
    }

    private static async Task AssertRefusedAsync(AroniaTestHost host, Guid first, string expected)
    {
        var corrected = IssuePlan(publish: false, corrected: true);
        var check = await CheckAsync(host, corrected);
        Assert.False((bool)check["valid"]!, check.ToJsonString());
        Assert.Contains(check["problems"]!.AsArray(), p => (string?)p!["reason"] == "entryInAnotherChangeset");

        var refused = await StartAndRunAsync(host, corrected);
        Assert.Equal("failed", (string?)refused["state"]);
        Assert.Equal("entryInAnotherChangeset", (string?)refused["problem"]!["reason"]);
        Assert.Equal(first.ToString(), (string?)refused["problem"]!["extensions"]!["changeset"]);
        // The refused run's own empty changeset is gone, so only the first remains.
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.changesets"));
        Assert.Equal(expected, await Database.ScalarTextAsync(host, "SELECT state FROM aronia.changesets WHERE id = $1", first));
    }

    [Fact]
    public async Task A_failed_changeset_written_by_another_author_is_not_replaced()
    {
        await using var host = await StartAsync();
        var broken = await FailedAsync(host);
        var first = Guid.Parse((string)broken["changeset"]!);
        await using (var session = await host.Services.GetRequiredService<IStorage>().BeginAsync(Ct))
        {
            await session.Content.RecordAuthorsAsync([new ChangesetAuthorRow(first, ActorKind.User, Other, false, host.Clock.GetUtcNow())], Ct);
            await session.CommitAsync(Ct);
        }
        await AssertRefusedAsync(host, first, "open");
    }

    [Fact]
    public async Task A_failed_changeset_edited_later_by_the_same_actor_is_not_replaced()
    {
        await using var host = await StartAsync();
        var broken = await FailedAsync(host);
        var first = Guid.Parse((string)broken["changeset"]!);
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        await host.ExecuteAsync(new UpdateEntry
        {
            Entry = new EntryRef(DeterministicId.Create(Namespace, "a0")),
            Changeset = first,
            Set = new JsonObject { ["name"] = "Edited after the failure" },
        });
        await AssertRefusedAsync(host, first, "open");
    }

    [Fact]
    public async Task A_failed_changeset_with_a_saved_version_is_not_replaced()
    {
        await using var host = await StartAsync();
        var broken = await FailedAsync(host);
        var first = Guid.Parse((string)broken["changeset"]!);
        var saved = await host.ExecuteAsync(new CheckpointDraft
        {
            Entry = new EntryRef(DeterministicId.Create(Namespace, "a0")),
            Changeset = first,
            Note = "Saved before abandoning",
        });
        Assert.NotEmpty(saved.Versions);
        await AssertRefusedAsync(host, first, "open");
    }

    [Fact]
    public async Task A_failed_changeset_with_a_later_structural_change_is_not_replaced()
    {
        await using var host = await StartAsync();
        var broken = await FailedAsync(host);
        var first = Guid.Parse((string)broken["changeset"]!);
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        await host.ExecuteAsync(new SetEntryVisibility
        {
            Entry = new EntryRef(DeterministicId.Create(Namespace, "a0")),
            Changeset = first,
            Visibility = ["members"],
        });
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.changes WHERE changeset_id = $1 AND kind = 'visibility'", first));
        await AssertRefusedAsync(host, first, "open");
    }

    [Fact]
    public async Task A_renamed_failed_changeset_is_not_replaced()
    {
        await using var host = await StartAsync();
        var broken = await FailedAsync(host);
        var first = Guid.Parse((string)broken["changeset"]!);
        await host.ExecuteAsync(new UpdateChangeset { Changeset = first, Title = "Renamed" });
        await AssertRefusedAsync(host, first, "open");
    }

    [Fact]
    public async Task A_failed_changeset_with_a_live_lease_is_not_replaced()
    {
        await using var host = await StartAsync();
        var broken = await FailedAsync(host);
        var first = Guid.Parse((string)broken["changeset"]!);
        var lease = await host.ExecuteAsync(new TakeLease { Entry = new EntryRef(DeterministicId.Create(Namespace, "a0")), Changeset = first });
        Assert.True(lease.Held);
        await AssertRefusedAsync(host, first, "open");
    }

    [Fact]
    public async Task A_failed_run_of_another_actor_is_not_replaced()
    {
        await using var host = await StartAsync();
        var other = Actor.ForUser(Other, host.Services.GetRequiredService<Aronia.Operations.Access.AccessOptions>(), ["*"]);
        var plan = PlanOf(IssuePlan(publish: false, corrected: false));
        var started = await host.Executor.ExecuteAsync(new ApplyPlan { Plan = plan }, new ExecutionOptions(other), Ct);
        var first = started.Changeset!.Value;
        await host.Services.GetRequiredService<RunProcessor>().RunPendingAsync(Ct);
        var broken = await host.Executor.ExecuteAsync(new GetRun { Run = started.Run!.Id }, new ExecutionOptions(other), Ct);
        Assert.Equal("failed", broken.State);
        Assert.Equal(1, await CreatedInAsync(host, first));
        await AssertRefusedAsync(host, first, "open");
    }

    [Theory]
    [InlineData(RunStates.Queued)]
    [InlineData(RunStates.Running)]
    public async Task A_failed_changeset_named_by_an_unfinished_run_of_another_actor_is_not_replaced(string state)
    {
        await using var host = await StartAsync();
        var broken = await FailedAsync(host);
        var first = Guid.Parse((string)broken["changeset"]!);
        var other = Actor.ForUser(Other, host.Services.GetRequiredService<Aronia.Operations.Access.AccessOptions>(), ["*"]);
        await using (var session = await host.Services.GetRequiredService<IStorage>().BeginAsync(Ct))
        {
            var at = host.Clock.GetUtcNow();
            await session.Operations.InsertRunAsync(new RunRow(Guid.CreateVersion7(), PlanRuns.ApplyOperation, other, state,
                new JsonObject
                {
                    ["kind"] = ChangesetKinds.Named, ["migration"] = null, ["changeset"] = first.ToString(),
                    ["planHash"] = "sha256:other", ["createdChangeset"] = false,
                },
                new JsonObject { ["next"] = 0 }, new JsonObject { ["done"] = 0, ["total"] = 2 }, null, null, false, 0,
                at.AddDays(1), at, at, null), null, Ct);
            await session.CommitAsync(Ct);
        }
        await AssertRefusedAsync(host, first, "open");
    }

    [Fact]
    public async Task A_failure_in_the_first_chunk_removes_the_changeset_it_made_and_emits_one_abandoned_event()
    {
        await using var host = await StartAsync();
        // The first step fails, so no chunk committed anything into the run's changeset.
        var failed = await StartAndRunAsync(host, Plan([
            Author("a0", "Author 0", new JsonObject { ["noSuchField"] = 1 }),
            Author("a1", "Author 1"),
        ], publish: false));
        Assert.Equal("failed", (string?)failed["state"]);
        var first = Guid.Parse((string)failed["changeset"]!);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.changesets WHERE id = $1", first));
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events WHERE type = 'changeset.abandoned' AND changeset_id = $1", first));
        Assert.Equal("abandoned",
            await Database.ScalarTextAsync(host, "SELECT payload ->> 'state' FROM aronia.events WHERE type = 'changeset.abandoned' AND changeset_id = $1", first));
    }
}
