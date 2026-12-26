using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Aronia.Content;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Operations.Changesets;
using Aronia.Operations.Entries;
using Aronia.Operations.Runs;
using Aronia.Plans;
using Aronia.Search;
using Aronia.Storage;
using Aronia.Testing;
using Aronia.TestStorage;
using Aronia.Webhooks;

namespace Aronia.IntegrationTests;

/// <summary>
/// Issue 813: a plan applied as a run over Aronia:Plans:DryRunStepLimit that changes nothing leaves no changeset behind
/// when the run made it, as one applied in a transaction does. A changeset that existed before is kept, and a run
/// restarted or resumed still knows which one it made.
/// </summary>
public sealed class PlanRunEmptyChangesetTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Guid Namespace = new("5c1b9e0a-3f2d-4a7b-8e6c-9d0f1a2b3c4d");

    private static Task<AroniaTestHost> StartAsync() =>
        Hosts.StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Plans:DryRunStepLimit"] = "1",
            ["Aronia:Plans:ChunkSize"] = "1",
        });

    private const string Editor = "editor@example.com";
    private const string Auditor = "auditor@example.com";

    /// <summary>A host of two sites with an editor of one, and someone who reads that one and everyone's runs.</summary>
    private static Task<AroniaTestHost> StartWithSitesAsync() =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<TestModel.MainSite>().AddSite<TestModel.DocsSite>(),
            configuration: new Dictionary<string, string?>
            {
                ["Aronia:Plans:DryRunStepLimit"] = "1",
                ["Aronia:Plans:ChunkSize"] = "1",
                [$"Aronia:Access:Grants:{Editor}:Roles:0"] = "editor",
                [$"Aronia:Access:Grants:{Editor}:Site"] = "main",
                ["Aronia:Access:Roles:auditor:0"] = "audit.read",
                ["Aronia:Access:Grants:audit:User"] = Auditor,
                ["Aronia:Access:Grants:audit:Roles:0"] = "auditor",
                ["Aronia:Access:Grants:viewer:User"] = Auditor,
                ["Aronia:Access:Grants:viewer:Roles:0"] = "viewer",
                ["Aronia:Access:Grants:viewer:Site"] = "main",
            });

    private static JsonObject ApplyBody(Guid author, Guid? changeset = null) => new()
    {
        ["plan"] = new JsonObject
        {
            ["version"] = 1,
            ["namespace"] = Namespace.ToString(),
            ["changeset"] = changeset is { } id
                ? new JsonObject { ["title"] = "Nothing to do", ["id"] = id.ToString() }
                : new JsonObject { ["title"] = "Nothing to do" },
            ["steps"] = new JsonArray(
                new JsonObject { ["set"] = author.ToString(), ["fields"] = new JsonObject { ["name"] = "Kari" } },
                new JsonObject { ["set"] = author.ToString(), ["fields"] = new JsonObject { ["name"] = "Kari" } }),
            ["publish"] = false,
        },
    };

    private static async Task CheckpointAsync(AroniaTestHost host, Guid run, int next, int total)
    {
        var storage = host.Services.GetRequiredService<IStorage>();
        await using var session = await storage.BeginAsync(Ct);
        var row = await session.Operations.GetRunAsync(run, Ct) ?? throw new InvalidOperationException("The run is gone.");
        await session.Operations.UpdateRunAsync(row with
        {
            Checkpoint = new JsonObject { ["next"] = next },
            Progress = new JsonObject { ["done"] = next, ["total"] = total },
        }, Ct);
        await session.CommitAsync(Ct);
    }

    private static async Task<JsonObject> FinishAsync(AroniaTestHost host, string run)
    {
        await host.Services.GetRequiredService<RunProcessor>().RunPendingAsync(Ct);
        return (await host.Authoring.GetJson($"runs/{run}")).Expect(HttpStatusCode.OK).Json;
    }

    private static Task<JsonObject> RunAsync(AroniaTestHost host, JsonObject started) => FinishAsync(host, (string)started["run"]!["id"]!);

    [Fact]
    public async Task A_run_with_nothing_to_apply_deletes_the_changeset_it_made_and_announces_it_abandoned()
    {
        await using var host = await StartAsync();
        var author = (await Entries.CreateAndPublishAsync(host, Entries.Author("Kari")));
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        var webhook = (string)(await host.Authoring.PostJson("webhooks", new JsonObject
        {
            ["name"] = "all-events", ["url"] = "http://127.0.0.1:9/hook", ["events"] = new JsonArray("changeset.*"),
        })).Expect(HttpStatusCode.Created).Json["webhook"]!["id"]!;
        var documents = (string)(await host.Authoring.PostJson("webhooks", new JsonObject
        {
            ["name"] = "author-documents", ["url"] = "http://127.0.0.1:9/hook", ["events"] = new JsonArray("entry.*"),
            ["types"] = new JsonArray("author"), ["include"] = "document",
        })).Expect(HttpStatusCode.Created).Json["webhook"]!["id"]!;
        var body = ApplyBody(Guid.Parse(author));

        var started = (await host.Authoring.PostJson("plans/apply", body.DeepClone(), r => r.Headers.Add("Idempotency-Key", "empty-run")))
            .Expect(HttpStatusCode.Accepted).Json;
        var changeset = Guid.Parse((string)started["changeset"]!);
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events WHERE type = 'changeset.created' AND changeset_id = $1", changeset));
        Assert.Equal("open", await Database.ScalarTextAsync(host, "SELECT payload ->> 'state' FROM aronia.events WHERE type = 'changeset.created' AND changeset_id = $1", changeset));

        var run = await RunAsync(host, started);
        Assert.Equal("succeeded", (string?)run["state"]);
        Assert.Null(run["result"]!["changeset"]);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.changesets WHERE id = $1", changeset));

        // Its consumers learn that the changeset is gone, from an abandoned event with the state it would have.
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events WHERE type = 'changeset.abandoned' AND changeset_id = $1", changeset));
        Assert.Equal("abandoned", await Database.ScalarTextAsync(host, "SELECT payload ->> 'state' FROM aronia.events WHERE type = 'changeset.abandoned' AND changeset_id = $1", changeset));
        Assert.Equal(2, await Database.ScalarAsync(host, "SELECT payload ->> 'version' FROM aronia.events WHERE type = 'changeset.abandoned' AND changeset_id = $1", changeset));

        // The indexer and the webhooks, documents included, go over both events without failing.
        await host.WaitForEventsAsync(Ct);
        Assert.True(await host.Services.GetRequiredService<SearchIndexer>().RunAsync(Ct) > 0);
        await host.Services.GetRequiredService<WebhookDispatcher>().RunAsync(Ct);
        var deliveries = (await host.Authoring.GetJson($"webhooks/{webhook}/deliveries?payloads=true&limit=200")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray()
            .Select(d => (JsonObject)d!).ToList();
        Assert.Equal(["changeset.abandoned", "changeset.created"], deliveries.Select(d => (string?)d["type"]).Order(StringComparer.Ordinal));
        var abandoned = deliveries.Single(d => (string?)d["type"] == "changeset.abandoned");
        Assert.Equal(changeset.ToString(), (string?)abandoned["payload"]!["data"]!["changesetId"]);
        Assert.Equal("abandoned", (string?)abandoned["payload"]!["data"]!["payload"]!["state"]);
        Assert.Empty((await host.Authoring.GetJson($"webhooks/{documents}/deliveries")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray());

        // A repeated call with the same idempotency key repeats its stored answer, which names the changeset it made then.
        var replay = (await host.Authoring.PostJson("plans/apply", body.DeepClone(), r => r.Headers.Add("Idempotency-Key", "empty-run")))
            .Expect(HttpStatusCode.Accepted).Json;
        Assert.Equal(changeset.ToString(), (string?)replay["changeset"]);
        Assert.Equal((string?)started["run"]!["id"], (string?)replay["run"]!["id"]);
        Assert.Null((await host.Authoring.GetJson($"runs/{started["run"]!["id"]}")).Expect(HttpStatusCode.OK).Json["result"]!["changeset"]);

        // Applying it again leaves nothing behind either.
        var second = (await host.Authoring.PostJson("plans/apply", body.DeepClone())).Expect(HttpStatusCode.Accepted).Json;
        Assert.Null((await RunAsync(host, second))["result"]!["changeset"]);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.changesets"));
    }

    [Fact]
    public async Task A_run_into_an_open_changeset_that_existed_before_keeps_it_and_deletes_one_it_named_and_made()
    {
        await using var host = await StartAsync();
        var author = Guid.Parse(await Entries.CreateAndPublishAsync(host, Entries.Author("Kari")));
        var existing = await host.ExecuteAsync(new CreateChangeset { Title = "Existing" });
        var body = ApplyBody(author, existing.Id);
        var started = (await host.Authoring.PostJson("plans/apply", body.DeepClone())).Expect(HttpStatusCode.Accepted).Json;
        var run = await RunAsync(host, started);
        Assert.Equal("succeeded", (string?)run["state"]);
        Assert.Equal(existing.Id.ToString(), (string?)run["result"]!["changeset"]);
        Assert.Equal("open", (string?)(await host.Authoring.GetJson($"changesets/{existing.Id}")).Expect(HttpStatusCode.OK).Json["state"]);

        // Named and absent before: the run made it, so the same run removes it.
        var named = Guid.NewGuid();
        var fresh = (await host.Authoring.PostJson("plans/apply", ApplyBody(author, named))).Expect(HttpStatusCode.Accepted).Json;
        Assert.Equal(named.ToString(), (string?)fresh["changeset"]);
        var made = await RunAsync(host, fresh);
        Assert.Equal("succeeded", (string?)made["state"]);
        Assert.Null(made["result"]!["changeset"]);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.changesets WHERE id = $1", named));
    }

    [Fact]
    public async Task A_run_keeps_its_changeset_when_someone_added_an_entry_before_the_last_chunk()
    {
        await using var host = await StartAsync();
        var author = Guid.Parse(await Entries.CreateAndPublishAsync(host, Entries.Author("Kari")));
        var started = (await host.Authoring.PostJson("plans/apply", ApplyBody(author))).Expect(HttpStatusCode.Accepted).Json;
        var changeset = Guid.Parse((string)started["changeset"]!);
        // One chunk is done: before the last chunk, someone else writes to the run's changeset.
        await CheckpointAsync(host, Guid.Parse((string)started["run"]!["id"]!), next: 1, total: 2);
        var added = (await host.ExecuteAsync(new CreateEntry
        {
            Type = "author", Fields = new JsonObject { ["name"] = "Added by someone" }, Changeset = changeset,
        })).Entry.Id;

        var run = await RunAsync(host, started);
        Assert.Equal("succeeded", (string?)run["state"]);
        Assert.Equal(changeset.ToString(), (string?)run["result"]!["changeset"]);
        var kept = (await host.Authoring.GetJson($"changesets/{changeset}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("open", (string?)kept["state"]);
        Assert.Contains(kept["entries"]!.AsArray(), e => (string?)e!["id"] == added.ToString());
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events WHERE type = 'changeset.created' AND changeset_id = $1", changeset));
    }

    [Fact]
    public async Task A_run_keeps_its_changeset_when_someone_renamed_reviewed_scheduled_or_holds_a_lease_on_it()
    {
        await using var host = await StartAsync();
        var author = Guid.Parse(await Entries.CreateAndPublishAsync(host, Entries.Author("Kari")));

        async Task<string> StartRunAsync(Guid changeset)
        {
            var started = (await host.Authoring.PostJson("plans/apply", ApplyBody(author, changeset))).Expect(HttpStatusCode.Accepted).Json;
            Assert.Equal(changeset.ToString(), (string?)started["changeset"]);
            return (string)started["run"]!["id"]!;
        }

        // Renamed: the row's version moved.
        var renamed = Guid.NewGuid();
        var run = await StartRunAsync(renamed);
        var updated = await host.ExecuteAsync(new UpdateChangeset { Changeset = renamed, Title = "Renamed" });
        Assert.True(updated.Version > 1);
        var done = await FinishAsync(host, run);
        Assert.Equal("succeeded", (string?)done["state"]);
        Assert.Equal(renamed.ToString(), (string?)done["result"]!["changeset"]);
        Assert.Equal("Renamed", (string?)(await host.Authoring.GetJson($"changesets/{renamed}")).Expect(HttpStatusCode.OK).Json["title"]);

        // Sent to review and sent back with a comment: two more versions.
        var reviewed = Guid.NewGuid();
        run = await StartRunAsync(reviewed);
        var requested = await host.ExecuteAsync(new RequestChangesetReview { Changeset = reviewed });
        var rejected = await host.ExecuteAsync(new RejectChangeset { Changeset = reviewed, Comment = "Please change" });
        Assert.True(requested.Version > 1);
        Assert.True(rejected.Version > requested.Version);
        done = await FinishAsync(host, run);
        Assert.Equal("succeeded", (string?)done["state"]);
        Assert.Equal(reviewed.ToString(), (string?)done["result"]!["changeset"]);
        Assert.Equal("open", (string?)(await host.Authoring.GetJson($"changesets/{reviewed}")).Expect(HttpStatusCode.OK).Json["state"]);

        // Scheduled and unscheduled back to open: the row's version moved.
        var scheduled = Guid.NewGuid();
        run = await StartRunAsync(scheduled);
        var set = await host.ExecuteAsync(new ScheduleChangeset { Changeset = scheduled, PublishAt = host.Clock.GetUtcNow().AddHours(1) });
        Assert.True(set.Changeset.Version > 1);
        var reopened = await host.ExecuteAsync(new UnscheduleChangeset { Changeset = scheduled });
        Assert.Equal("open", reopened.State);
        Assert.True(reopened.Version > set.Changeset.Version);
        done = await FinishAsync(host, run);
        Assert.Equal("succeeded", (string?)done["state"]);
        Assert.Equal(scheduled.ToString(), (string?)done["result"]!["changeset"]);
        Assert.Equal("open", (string?)(await host.Authoring.GetJson($"changesets/{scheduled}")).Expect(HttpStatusCode.OK).Json["state"]);

        // A form open: a live edit lease in the changeset's layer.
        var leased = Guid.NewGuid();
        run = await StartRunAsync(leased);
        var lease = await host.ExecuteAsync(new TakeLease { Entry = new EntryRef(author), Changeset = leased });
        Assert.True(lease.Held);
        done = await FinishAsync(host, run);
        Assert.Equal("succeeded", (string?)done["state"]);
        Assert.Equal(leased.ToString(), (string?)done["result"]!["changeset"]);
        Assert.Equal("open", (string?)(await host.Authoring.GetJson($"changesets/{leased}")).Expect(HttpStatusCode.OK).Json["state"]);
    }

    [Fact]
    public async Task A_run_keeps_its_changeset_when_another_unfinished_run_names_it()
    {
        await using var host = await StartAsync();
        var author = Guid.Parse(await Entries.CreateAndPublishAsync(host, Entries.Author("Kari")));
        var changeset = Guid.NewGuid();
        var first = (await host.Authoring.PostJson("plans/apply", ApplyBody(author, changeset))).Expect(HttpStatusCode.Accepted).Json;
        Assert.Equal(changeset.ToString(), (string?)first["changeset"]);
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        var secondBody = ApplyBody(author, changeset);
        secondBody["plan"]!["namespace"] = Guid.NewGuid().ToString();
        var second = (await host.Authoring.PostJson("plans/apply", secondBody)).Expect(HttpStatusCode.Accepted).Json;
        Assert.Equal(changeset.ToString(), (string?)second["changeset"]);

        await host.Services.GetRequiredService<RunProcessor>().RunPendingAsync(Ct);
        var firstRun = (await host.Authoring.GetJson($"runs/{first["run"]!["id"]}")).Expect(HttpStatusCode.OK).Json;
        var secondRun = (await host.Authoring.GetJson($"runs/{second["run"]!["id"]}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("succeeded", (string?)firstRun["state"]);
        Assert.Equal("succeeded", (string?)secondRun["state"]);
        Assert.Equal(changeset.ToString(), (string?)firstRun["result"]!["changeset"]);
        Assert.Equal(changeset.ToString(), (string?)secondRun["result"]!["changeset"]);
        Assert.Equal("open", (string?)(await host.Authoring.GetJson($"changesets/{changeset}")).Expect(HttpStatusCode.OK).Json["state"]);
    }

    [Fact]
    public async Task A_run_keeps_its_changeset_when_another_run_of_it_is_resumed_as_it_ends()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Two transactions at once on Postgres; SQLite has one writer.");
        await using var host = await StartAsync();
        var author = Guid.Parse(await Entries.CreateAndPublishAsync(host, Entries.Author("Kari")));
        var changeset = Guid.NewGuid();
        var first = (await host.Authoring.PostJson("plans/apply", ApplyBody(author, changeset))).Expect(HttpStatusCode.Accepted).Json;
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        var secondBody = ApplyBody(author, changeset);
        secondBody["plan"]!["namespace"] = Guid.NewGuid().ToString();
        var second = (await host.Authoring.PostJson("plans/apply", secondBody)).Expect(HttpStatusCode.Accepted).Json;
        var secondId = Guid.Parse((string)second["run"]!["id"]!);
        (await host.Authoring.PostJson($"runs/{secondId}/cancel")).Expect(HttpStatusCode.OK);

        // The second run is resumed up to its row, which is held, while the first one ends.
        Task<Reply> resuming;
        Task ending;
        await using (var connection = new NpgsqlConnection(host.ConnectionString))
        {
            await connection.OpenAsync(Ct);
            await using var transaction = await connection.BeginTransactionAsync(Ct);
            await using (var hold = new NpgsqlCommand("SELECT 1 FROM aronia.runs WHERE id = $1 FOR UPDATE", connection, transaction) { Parameters = { new() { Value = secondId } } })
            {
                await hold.ExecuteNonQueryAsync(Ct);
            }
            resuming = host.Authoring.PostJson("plans/apply", secondBody);
            await WaitingAsync(host, 1, resuming);
            ending = host.Services.GetRequiredService<RunProcessor>().RunPendingAsync(Ct);
            await WaitingAsync(host, 2, ending);
            await transaction.RollbackAsync(Ct);
        }
        var resumed = (await resuming).Expect(HttpStatusCode.Accepted).Json;
        Assert.Equal(secondId.ToString(), (string?)resumed["run"]!["id"]);
        await ending;

        var run = await FinishAsync(host, secondId.ToString());
        Assert.Equal("succeeded", (string?)run["state"]);
        Assert.Equal(changeset.ToString(), (string?)run["result"]!["changeset"]);
        Assert.Equal("succeeded", (string?)(await host.Authoring.GetJson($"runs/{first["run"]!["id"]}")).Expect(HttpStatusCode.OK).Json["state"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_actor_of_one_site_applies_a_cancelled_plan_afresh_and_reads_their_runs_after_its_changeset_was_deleted(bool publish)
    {
        await using var host = await StartWithSitesAsync();
        var access = host.Services.GetRequiredService<AccessOptions>();
        var own = new ExecutionOptions(Actor.ForUser(Editor, access, ["*"]));
        var audit = new ExecutionOptions(Actor.ForUser(Auditor, access, ["*"]));
        var runs = host.Services.GetRequiredService<RunProcessor>();
        var page = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        var changeset = Guid.NewGuid();
        ApplyPlan Plan() => new()
        {
            Plan = new PlanDocument
            {
                Version = 1,
                Namespace = Guid.NewGuid(),
                Changeset = new PlanChangeset { Id = changeset, Title = "Nothing to do" },
                Publish = publish,
                Steps =
                [
                    new PlanStep { Set = page, Locale = "en", Fields = new JsonObject { ["slug"] = "home" } },
                    new PlanStep { Set = page, Locale = "en", Fields = new JsonObject { ["heading"] = "Home" } },
                ],
            },
        };
        var first = (await host.Executor.ExecuteAsync(Plan(), own, Ct)).Run!;
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        var plan = Plan();
        var second = (await host.Executor.ExecuteAsync(plan, own, Ct)).Run!;
        await host.Executor.ExecuteAsync(new CancelRun { Run = second.Id }, own, Ct);
        await runs.RunPendingAsync(Ct);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.changesets"));

        // Their own run says what it warned of; someone else's, whose sites nobody can tell any more, withholds it.
        await using (var session = await host.Services.GetRequiredService<IStorage>().BeginAsync(Ct))
        {
            var row = (await session.Operations.GetRunAsync(first.Id, Ct))!;
            Assert.Equal("succeeded", row.State);
            var result = (JsonObject)row.Result!.DeepClone();
            result["warnings"] = new JsonArray(new JsonObject { ["code"] = "note", ["path"] = null, ["message"] = "About the page" });
            await session.Operations.UpdateRunAsync(row with { Result = result }, Ct);
            var failed = (await session.Operations.GetRunAsync(second.Id, Ct))!;
            await session.Operations.UpdateRunAsync(failed with
            {
                State = "failed",
                Problem = new JsonObject { ["code"] = "conflict", ["reason"] = "stale", ["title"] = "Stopped", ["detail"] = "About the step", ["errors"] = new JsonArray() },
            }, Ct);
            await session.CommitAsync(Ct);
        }
        foreach (var (reader, shown) in new[] { (own, true), (audit, false) })
        {
            var list = (await host.Executor.ExecuteAsync(new ListRuns { All = !shown }, reader, Ct)).Items;
            foreach (var view in new[] { await host.Executor.ExecuteAsync(new GetRun { Run = first.Id }, reader, Ct), list.Single(r => r.Id == first.Id) })
            {
                Assert.Equal(shown, (string?)view.Result!["warnings"]![0]!["message"] == "About the page");
            }
            foreach (var view in new[] { await host.Executor.ExecuteAsync(new GetRun { Run = second.Id }, reader, Ct), list.Single(r => r.Id == second.Id) })
            {
                Assert.Equal(shown, (string?)view.Problem!["detail"] == "About the step");
            }
        }

        // The stopped plan starts afresh, its dry run included.
        if (publish)
        {
            // Only an agent has one for a plan this long: it gives the token its start is confirmed with.
            await host.Executor.ExecuteAsync(plan, new ExecutionOptions(own.Actor with { Agent = true }) { DryRun = true }, Ct);
        }
        var again = (await host.Executor.ExecuteAsync(plan, own, Ct)).Run!;
        Assert.NotEqual(second.Id, again.Id);
        await runs.RunPendingAsync(Ct);
        Assert.Equal("succeeded", (await host.Executor.ExecuteAsync(new GetRun { Run = again.Id }, own, Ct)).State);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.changesets"));
    }

    [Fact]
    public async Task A_run_keeps_its_changeset_when_a_draft_was_discarded_in_it_so_an_actor_of_one_site_can_restore_it()
    {
        await using var host = await StartWithSitesAsync();
        var own = new ExecutionOptions(Actor.ForUser(Editor, host.Services.GetRequiredService<AccessOptions>(), ["*"]));
        var page = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        var step = new PlanStep { Set = page, Fields = new JsonObject { ["heading"] = "Home" } };
        var started = await host.Executor.ExecuteAsync(new ApplyPlan
        {
            Plan = new PlanDocument { Version = 1, Namespace = Guid.NewGuid(), Changeset = new PlanChangeset { Title = "Nothing to do" }, Steps = [step, step] },
        }, own, Ct);
        var changeset = started.Changeset!.Value;
        var entry = new EntryRef(Guid.Parse(page));
        await host.Executor.ExecuteAsync(new UpdateEntry { Entry = entry, Changeset = changeset, Set = new JsonObject { ["heading"] = "Written meanwhile" } }, own, Ct);
        await host.Executor.ExecuteAsync(new DiscardDraft { Entry = entry, Changeset = changeset }, own, Ct);

        await host.Services.GetRequiredService<RunProcessor>().RunPendingAsync(Ct);
        var run = await host.Executor.ExecuteAsync(new GetRun { Run = started.Run!.Id }, own, Ct);
        Assert.Equal("succeeded", run.State);
        Assert.Equal(changeset.ToString(), (string?)run.Result!["changeset"]);
        var versions = await host.Executor.ExecuteAsync(new ListVersions { Entry = entry, Kind = "checkpoint" }, own, Ct);
        var discarded = Assert.Single(versions.Items);
        await host.Executor.ExecuteAsync(new RestoreVersion { Entry = entry, Version = discarded.Id }, own, Ct);
    }

    /// <summary>Until so many of the host's transactions wait for a lock, or <paramref name="work"/> is done without waiting.</summary>
    private static async Task WaitingAsync(AroniaTestHost host, int transactions, Task work)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!work.IsCompleted
            && await Database.ScalarAsync(host, "SELECT count(DISTINCT pid) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'") < transactions)
        {
            Assert.True(DateTime.UtcNow < deadline, $"{transactions} of the host's transactions wait for a lock");
            await Task.Delay(20, Ct);
        }
    }

    [Theory]
    [InlineData("abandoned")]
    [InlineData("published")]
    public async Task A_run_whose_changeset_was_ended_while_it_ran_names_none(string ending)
    {
        await using var host = await StartAsync();
        var author = Guid.Parse(await Entries.CreateAndPublishAsync(host, Entries.Author("Kari")));
        var started = (await host.Authoring.PostJson("plans/apply", ApplyBody(author))).Expect(HttpStatusCode.Accepted).Json;
        var changeset = Guid.Parse((string)started["changeset"]!);
        await CheckpointAsync(host, Guid.Parse((string)started["run"]!["id"]!), next: 2, total: 2);
        if (ending == "abandoned")
        {
            await host.ExecuteConfirmedAsync(new AbandonChangeset { Changeset = changeset });
        }
        else
        {
            await host.ExecuteAsync(new PublishChangeset { Changeset = changeset });
        }

        var run = await FinishAsync(host, (string)started["run"]!["id"]!);
        Assert.Equal("succeeded", (string?)run["state"]);
        Assert.Null(run["result"]!["changeset"]);
        Assert.Equal(ending, (string?)(await host.Authoring.GetJson($"changesets/{changeset}")).Expect(HttpStatusCode.OK).Json["state"]);
    }

    [Fact]
    public async Task A_run_restarted_between_chunks_still_removes_the_changeset_it_made()
    {
        var host = await StartAsync();
        try
        {
            var author = Guid.Parse(await Entries.CreateAndPublishAsync(host, Entries.Author("Kari")));
            var started = (await host.Authoring.PostJson("plans/apply", ApplyBody(author))).Expect(HttpStatusCode.Accepted).Json;
            var changeset = Guid.Parse((string)started["changeset"]!);
            // The first chunk committed before the host restarted; the next worker runs the last one.
            await CheckpointAsync(host, Guid.Parse((string)started["run"]!["id"]!), next: 1, total: 2);
            host = await host.RestartAsync();

            var run = await RunAsync(host, started);
            Assert.Equal("succeeded", (string?)run["state"]);
            Assert.Null(run["result"]!["changeset"]);
            Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.changesets WHERE id = $1", changeset));
        }
        finally
        {
            await host.DisposeAsync();
        }
    }
}
