using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Identity;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Operations.Changesets;
using Aronia.Operations.Tokens;
using Aronia.Plans;
using Aronia.TestStorage;
using Aronia.Testing;
using Aronia.TestModel;
using Microsoft.Extensions.DependencyInjection;

namespace Aronia.IntegrationTests;

/// <summary>
/// A plan applied into an open changeset warns for the entries the changeset holds that no step of the plan names
/// (issue 506): a renamed key leaves its old entry behind, and an old draft or change would be published with the plan.
/// </summary>
public sealed class PlanUnnamedEntriesTests
{
    private const string Editor = "plan-editor@example.com";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Guid Namespace = new("8b4f6a2c-1d3e-4f5a-9b7c-2e4d6f8a0b1c");

    private static Task<AroniaTestHost> StartAsync(Dictionary<string, string?>? extra = null) =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(
            cms => cms.AddSite<MainSite>().AddSite<DocsSite>().AddIdentity(),
            configuration: extra);

    private static JsonObject Plan(string steps, Guid changeset, bool publish = false, Guid? ns = null) => (JsonObject)JsonNode.Parse($$"""
        {
          "version": 1,
          "namespace": "{{ns ?? Namespace}}",
          "changeset": { "title": "Open", "id": "{{changeset}}" },
          "steps": [ {{steps}} ],
          "publish": {{(publish ? "true" : "false")}}
        }
        """)!;

    private static JsonObject Author(string key, string name) =>
        new() { ["create"] = "author", ["key"] = key, ["fields"] = new JsonObject { ["name"] = name } };

    private static async Task<JsonNode> ApplyAsync(AroniaTestHost host, JsonObject plan, bool dryRun = false)
    {
        var body = new JsonObject { ["plan"] = plan.DeepClone() };
        return (await host.Authoring.PostJson(dryRun ? "plans/apply?dryRun=true" : "plans/apply", body)).Expect(HttpStatusCode.OK).Json;
    }

    [Fact]
    public async Task A_plan_into_an_open_changeset_warns_for_the_entry_its_renamed_key_no_longer_names()
    {
        await using var host = await StartAsync();
        var changeset = Guid.NewGuid();
        var old = DeterministicId.Create(Namespace, "kari");
        var first = await ApplyAsync(host, Plan(Author("kari", "Kari Nordmann").ToJsonString(), changeset));
        Assert.Empty(first["warnings"]!.AsArray());

        // Renaming the key makes a new id and leaves the old entry's draft in the changeset.
        var renamed = Plan(Author("ola", "Ola Nordmann").ToJsonString(), changeset);
        var dry = await ApplyAsync(host, renamed, dryRun: true);
        var real = await ApplyAsync(host, renamed);
        foreach (var result in new[] { dry, real })
        {
            var warning = Assert.Single(result["warnings"]!.AsArray())!;
            Assert.Equal("unnamedEntries", (string?)warning!["code"]);
            Assert.Null(warning["path"]);
            Assert.Equal(1, (int?)warning["count"]);
            Assert.Equal([old], warning["entries"]!.AsArray().Select(id => Guid.Parse((string)id!)));
            var message = (string)warning["message"]!;
            Assert.Contains("author", message, StringComparison.Ordinal);
            Assert.Contains("Kari Nordmann", message, StringComparison.Ordinal);
            Assert.Contains(old.ToString(), message, StringComparison.Ordinal);
            Assert.Contains("changesets.removeEntry", message, StringComparison.Ordinal);
            // Neutral: nothing recorded says whether a plan or a person wrote the entry.
            Assert.Contains("this plan doesn't name", message, StringComparison.Ordinal);
            Assert.DoesNotContain("earlier apply", message, StringComparison.Ordinal);
        }

        // Nothing was removed or refused: both entries stay in the changeset, and one can be taken out with the existing operation.
        var changesetView = (await host.Authoring.GetJson($"changesets/{changeset}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(2, changesetView["entries"]!.AsArray().Count);
        Assert.Contains(changesetView["entries"]!.AsArray(), e => (string?)e!["id"] == old.ToString());
        (await host.Authoring.PostJson($"changesets/{changeset}/entries/{old}/remove", new JsonObject())).Expect(HttpStatusCode.OK);
        changesetView = (await host.Authoring.GetJson($"changesets/{changeset}")).Expect(HttpStatusCode.OK).Json;
        Assert.DoesNotContain(changesetView["entries"]!.AsArray(), e => (string?)e!["id"] == old.ToString());
    }

    [Fact]
    public async Task A_plan_into_a_new_changeset_has_no_unnamed_entries_warning()
    {
        await using var host = await StartAsync();
        var result = await ApplyAsync(host, Plan(Author("kari", "Kari Nordmann").ToJsonString(), Guid.NewGuid()));
        Assert.Empty(result["warnings"]!.AsArray());
    }

    [Fact]
    public async Task Work_a_person_added_to_the_changeset_is_reported_in_neutral_words_too()
    {
        await using var host = await StartAsync();
        var changeset = Guid.NewGuid();
        await host.ExecuteAsync(new CreateChangeset { Title = "Open", Id = changeset });
        var person = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        (await host.Authoring.PostJson($"changesets/{changeset}/entries", new JsonObject { ["entry"] = person, ["from"] = "published" }))
            .Expect(HttpStatusCode.OK);
        (await host.Authoring.PatchJson($"entries/{person}", new JsonObject
        {
            ["set"] = new JsonObject { ["bio"] = "A person's edit" },
            ["changeset"] = changeset,
        })).Expect(HttpStatusCode.OK);
        await ApplyAsync(host, Plan(Author("kari", "Kari Nordmann").ToJsonString(), changeset));

        // The changeset holds the person's edit and the plan's entry: nothing recorded tells the plan's earlier entries
        // from a person's work, so both are named, without saying a plan left either behind.
        var renamed = await ApplyAsync(host, Plan(Author("ola", "Ola Nordmann").ToJsonString(), changeset));
        var warning = Assert.Single(renamed["warnings"]!.AsArray(), w => (string?)w!["code"] == "unnamedEntries")!;
        Assert.Equal(2, (int?)warning["count"]);
        Assert.Contains("Kari", (string)warning["message"]!, StringComparison.Ordinal);
        Assert.Contains("this plan doesn't name", (string)warning["message"]!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_plan_applied_as_a_run_warns_once_at_its_end_for_the_whole_plan()
    {
        await using var host = await StartAsync(new()
        {
            ["Aronia:Plans:DryRunStepLimit"] = "2",
            ["Aronia:Plans:ChunkSize"] = "1",
        });
        var changeset = Guid.NewGuid();
        var old = DeterministicId.Create(Namespace, "old");
        await ApplyAsync(host, Plan(Author("old", "Old Author").ToJsonString(), changeset));

        var steps = string.Join(",", new[] { ("a", "A"), ("b", "B"), ("c", "C") }.Select(s => Author(s.Item1, s.Item2).ToJsonString()));
        var started = (await host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = Plan(steps, changeset) }))
            .Expect(HttpStatusCode.Accepted).Json;
        await host.Services.GetRequiredService<RunProcessor>().RunPendingAsync(Ct);
        var run = (await host.Authoring.GetJson($"runs/{started["run"]!["id"]}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("succeeded", (string?)run["state"]);
        var warnings = run["result"]!["warnings"]!.AsArray();
        var warning = Assert.Single(warnings, w => (string?)w!["code"] == "unnamedEntries")!;
        Assert.Equal(1, (int?)warning["count"]);
        Assert.Equal([old], warning["entries"]!.AsArray().Select(id => Guid.Parse((string)id!)));
    }

    [Fact]
    public async Task A_run_does_not_report_its_own_keyless_creates_from_earlier_chunks()
    {
        await using var host = await StartAsync(new()
        {
            ["Aronia:Plans:DryRunStepLimit"] = "2",
            ["Aronia:Plans:ChunkSize"] = "1",
        });
        var changeset = Guid.NewGuid();
        var steps = string.Join(",", new[] { "One", "Two", "Three" }.Select(name =>
            new JsonObject { ["create"] = "author", ["fields"] = new JsonObject { ["name"] = name } }.ToJsonString()));
        var started = (await host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = Plan(steps, changeset) }))
            .Expect(HttpStatusCode.Accepted).Json;
        await host.Services.GetRequiredService<RunProcessor>().RunPendingAsync(Ct);
        var run = (await host.Authoring.GetJson($"runs/{started["run"]!["id"]}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("succeeded", (string?)run["state"]);
        Assert.Empty(run["result"]!["warnings"]!.AsArray());
        Assert.Equal(3, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries WHERE type = 'author'"));
    }

    [Fact]
    public async Task A_restricted_actor_is_not_shown_titles_of_entries_it_cannot_read()
    {
        await using var host = await StartAsync(new()
        {
            [$"Aronia:Access:Grants:{Editor}:Roles:0"] = "editor",
            [$"Aronia:Access:Grants:{Editor}:Site"] = "docs",
        });
        var changeset = Guid.NewGuid();
        var steps = string.Join(",",
            new JsonObject
            {
                ["create"] = "landingPage", ["key"] = "main-old", ["site"] = "main",
                ["fields"] = new JsonObject { ["slug"] = "main-old", ["heading"] = "Main secret", ["publishedOn"] = "2027-03-01" },
            }.ToJsonString(),
            new JsonObject
            {
                ["create"] = "landingPage", ["key"] = "docs-old", ["site"] = "docs",
                ["fields"] = new JsonObject { ["slug"] = "docs-old", ["heading"] = "Docs visible", ["publishedOn"] = "2027-03-01" },
            }.ToJsonString());
        await ApplyAsync(host, Plan(steps, changeset));

        var access = host.Services.GetRequiredService<AccessOptions>();
        var editor = Actor.ForUser(Editor, access, ["admin"]);
        var created = await host.Executor.ExecuteAsync(new CreateToken { Name = "Plan editor", Scopes = ["admin"] }, new ExecutionOptions(editor), Ct);
        using var client = host.CreateAuthoringClient(created.Secret!);
        var next = new JsonObject
        {
            ["create"] = "landingPage", ["key"] = "docs-new", ["site"] = "docs",
            ["fields"] = new JsonObject { ["slug"] = "docs-new", ["heading"] = "Docs new", ["publishedOn"] = "2027-03-01" },
        };
        var result = (await client.PostJson("plans/apply", new JsonObject { ["plan"] = Plan(next.ToJsonString(), changeset) })).Expect(HttpStatusCode.OK).Json;
        var warning = Assert.Single(result["warnings"]!.AsArray(), w => (string?)w!["code"] == "unnamedEntries")!;
        Assert.Equal(2, (int?)warning["count"]);
        var message = (string)warning["message"]!;
        Assert.DoesNotContain("Main secret", message, StringComparison.Ordinal);
        Assert.Contains("Docs visible", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_actor_without_content_read_and_a_replay_are_not_shown_titles()
    {
        await using var host = await StartAsync();
        var changeset = Guid.NewGuid();
        var old = DeterministicId.Create(Namespace, "kari");
        await ApplyAsync(host, Plan(Author("kari", "Kari Nordmann").ToJsonString(), changeset));

        var operation = host.Services.GetRequiredService<OperationCatalog>().Get(typeof(ApplyPlan));
        var input = new ApplyPlan { Plan = JsonSerializer.Deserialize<PlanDocument>(Plan(Author("ola", "Ola Nordmann").ToJsonString(), changeset).ToJsonString(), Aronia.Json.AroniaJson.Context.PlanDocument)! };
        var person = Actor.LocalDeveloper("test");
        var first = await host.Executor.RunAsync(operation, input, new ExecutionOptions(person) { IdempotencyKey = "once" }, Ct);
        var firstWarning = Assert.IsType<PlanApplyResult>(first.Result).Warnings.Single(w => w.Code == "unnamedEntries");
        Assert.Contains("Kari Nordmann", firstWarning.Message, StringComparison.Ordinal);

        var writing = person with { Permissions = [.. Permissions.BuiltIn.Where(p => p != Permissions.ContentRead)] };
        var replay = await host.Executor.RunAsync(operation, input, new ExecutionOptions(writing) { IdempotencyKey = "once" }, Ct);
        Assert.True(replay.Replayed);
        var replayWarning = Assert.IsType<PlanApplyResult>(replay.Result).Warnings.Single(w => w.Code == "unnamedEntries");
        Assert.DoesNotContain("Kari Nordmann", replayWarning.Message, StringComparison.Ordinal);
        Assert.Equal(1, replayWarning.Count);
        // A fresh call without content.read sees no title either.
        var fresh = await host.Executor.ExecuteAsync(new ApplyPlan
        {
            Plan = JsonSerializer.Deserialize<PlanDocument>(Plan(Author("per", "Per Nordmann").ToJsonString(), changeset).ToJsonString(), Aronia.Json.AroniaJson.Context.PlanDocument)!,
        }, new ExecutionOptions(writing), Ct);
        var freshWarning = fresh.Warnings.Single(w => w.Code == "unnamedEntries");
        Assert.DoesNotContain("Kari Nordmann", freshWarning.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Per Nordmann", freshWarning.Message, StringComparison.Ordinal);
        Assert.Equal([old, DeterministicId.Create(Namespace, "ola")], freshWarning.Entries);
    }

    [Fact]
    public async Task A_plan_into_a_changeset_costs_the_same_however_many_unnamed_entries_it_holds()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Counts Postgres round trips; what is read and written is decided in the core, for both storages.");
        await using var host = await StartAsync();

        async Task<(long Trips, JsonNode Warning)> TripsAsync(int count)
        {
            var ns = Guid.NewGuid();
            var changeset = Guid.NewGuid();
            var first = string.Join(",", Enumerable.Range(0, count).Select(i => Author($"old-{i}", $"Old {i}").ToJsonString()));
            await ApplyAsync(host, Plan(first, changeset, ns: ns));
            var second = Plan(Author("new", "New").ToJsonString(), changeset, ns: ns);
            JsonNode? applied = null;
            var trips = await DerivedDraftRouteTests.RoundTripsAsync(host, async () =>
                applied = (await host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = second })).Expect(HttpStatusCode.OK).Json);
            return (trips, applied!["warnings"]!.AsArray().Single(w => (string?)w!["code"] == "unnamedEntries")!);
        }

        var (smallTrips, small) = await TripsAsync(1);
        var (bigTrips, big) = await TripsAsync(40);
        Assert.Equal(smallTrips, bigTrips);
        Assert.Equal(1, (int?)small["count"]);
        Assert.Equal(10, big["entries"]!.AsArray().Count);
        Assert.Equal(40, (int?)big["count"]);
        Assert.Contains("and 30 more", (string)big["message"]!, StringComparison.Ordinal);
    }
}
