using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Json;
using Aronia.Content;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Operations.Changesets;
using Aronia.Operations.Entries;
using Aronia.Operations.Runs;
using Aronia.Plans;
using Aronia.Problems;
using Aronia.Storage;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// Stored run results and problems, and a failed changeset's stored problem, leave out a changeset the actor doesn't see
/// (docs/spec/09-security.md#changesets-and-sites): the id in a result, and the id, title, owner and time in a problem.
/// </summary>
public sealed class ChangesetRunAnswerTests
{
    private const string Reader = "reader@example.com";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<AroniaTestHost> StartAsync() =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<TestModel.MainSite>().AddSite<TestModel.DocsSite>(),
            configuration: new Dictionary<string, string?>
            {
                ["Aronia:Plans:DryRunStepLimit"] = "1",
                ["Aronia:Plans:ChunkSize"] = "1",
                ["Aronia:Access:Roles:auditor:0"] = "audit.read",
                ["Aronia:Access:Grants:audit:User"] = Reader,
                ["Aronia:Access:Grants:audit:Roles:0"] = "auditor",
                ["Aronia:Access:Grants:mainviewer:User"] = Reader,
                ["Aronia:Access:Grants:mainviewer:Roles:0"] = "viewer",
                ["Aronia:Access:Grants:mainviewer:Site"] = "main",
            });

    private static Actor ReaderActor(AroniaTestHost host)
    {
        var actor = Actor.ForUser(Reader, host.Services.GetRequiredService<AccessOptions>(), ["*"]);
        Assert.True(actor.HasPermission(Permissions.AuditRead));
        Assert.Equal(["main"], actor.ReadableSites);
        return actor;
    }

    private static async Task<(Guid MainPage, Guid DocsPage)> PagesAsync(AroniaTestHost host)
    {
        var main = Guid.Parse(await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main")));
        var docs = Guid.Parse(await Entries.CreateAndPublishAsync(host, Entries.LandingPage("help", "Help", site: "docs")));
        return (main, docs);
    }

    private static PlanDocument Plan(string title, params PlanStep[] steps) => new()
    {
        Version = 1,
        Namespace = Guid.NewGuid(),
        Changeset = new PlanChangeset { Title = title },
        Steps = steps,
    };

    private static PlanDocument PlanInto(Guid changeset, string title, params PlanStep[] steps) => new()
    {
        Version = 1,
        Namespace = Guid.NewGuid(),
        Changeset = new PlanChangeset { Id = changeset, Title = title },
        Steps = steps,
    };

    private static string Raw(RunView view) => JsonSerializer.Serialize(view, AroniaJson.Context.RunView);

    private static string Raw(RunList list) => JsonSerializer.Serialize(list, AroniaJson.Context.RunList);

    private static void AssertHidden(string text, Guid changeset, string title, params Guid[] entries)
    {
        Assert.DoesNotContain(changeset.ToString(), text, StringComparison.Ordinal);
        Assert.DoesNotContain(title, text, StringComparison.Ordinal);
        foreach (var entry in entries)
        {
            Assert.DoesNotContain(entry.ToString(), text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Runs_leave_out_an_unseen_changeset_and_reduce_a_stored_problem_about_one()
    {
        await using var host = await StartAsync();
        var (mainPage, docsPage) = await PagesAsync(host);
        var reader = ReaderActor(host);
        var readerOptions = new ExecutionOptions(reader);

        // A run that changed a docs page: its result names a changeset the reader doesn't see.
        var runs = host.Services.GetRequiredService<RunProcessor>();
        var started = await host.ExecuteAsync(new ApplyPlan
        {
            Plan = Plan("Nightly docs edit",
                new PlanStep { Set = docsPage.ToString(), Fields = new JsonObject { ["heading"] = "Docs later" } },
                new PlanStep { Set = docsPage.ToString(), Fields = new JsonObject { ["summary"] = "Docs summary" } }),
        });
        Assert.NotNull(started.Run);
        await runs.RunPendingAsync(Ct);
        var runId = started.Run!.Id;
        var full = await host.ExecuteAsync(new GetRun { Run = runId });
        Assert.Equal("succeeded", full.State);
        var hiddenChangeset = (string)full.Result!["changeset"]!;
        var hiddenTitle = await Database.ScalarTextAsync(host, "SELECT title FROM aronia.changesets WHERE id = $1", Guid.Parse(hiddenChangeset));
        Assert.Equal("Nightly docs edit", hiddenTitle);

        var read = await host.Executor.ExecuteAsync(new GetRun { Run = runId }, readerOptions, Ct);
        Assert.Null(read.Result!["changeset"]);
        Assert.DoesNotContain(hiddenChangeset, read.Result.ToJsonString(), StringComparison.Ordinal);
        Assert.DoesNotContain("Nightly docs edit", read.Result.ToJsonString(), StringComparison.Ordinal);
        var listed = await host.Executor.ExecuteAsync(new ListRuns { All = true }, readerOptions, Ct);
        var listedRun = Assert.Single(listed.Items, r => r.Id == runId);
        Assert.Null(listedRun.Result!["changeset"]);
        // Whoever sees the changeset gets the result as it was.
        Assert.Equal(hiddenChangeset, (string?)full.Result!["changeset"]);

        // A failed run whose problem names another docs-only changeset (an entry exists only there).
        var blocked = (await host.ExecuteAsync(new CreateChangeset { Title = "Hidden docs work" })).Id;
        var blockedEntry = Guid.CreateVersion7();
        await host.ExecuteAsync(new CreateEntry
        {
            Type = "landingPage", Id = blockedEntry, Site = "docs", Parent = new EntryRef(docsPage), Changeset = blocked,
            Fields = new JsonObject { ["slug"] = "blocked", ["heading"] = "Blocked", ["publishedOn"] = "2027-03-01" },
        });
        var failedStart = await host.ExecuteAsync(new ApplyPlan
        {
            Plan = Plan("Colliding plan",
                new PlanStep
                {
                    Create = "landingPage", Id = blockedEntry, Site = "docs", Parent = new JsonObject { ["id"] = docsPage.ToString() },
                    Fields = new JsonObject { ["slug"] = "blocked", ["heading"] = "Blocked", ["publishedOn"] = "2027-03-01" },
                },
                new PlanStep { Set = mainPage.ToString(), Fields = new JsonObject { ["heading"] = "Main later" } }),
        });
        await runs.RunPendingAsync(Ct);
        var failedId = failedStart.Run!.Id;
        var failedFull = await host.ExecuteAsync(new GetRun { Run = failedId });
        Assert.Equal("failed", failedFull.State);
        Assert.Equal("entryInAnotherChangeset", (string?)failedFull.Problem!["reason"]);
        Assert.Contains(blocked.ToString(), failedFull.Problem!.ToJsonString(), StringComparison.Ordinal);
        Assert.Contains("Hidden docs work", failedFull.Problem!.ToJsonString(), StringComparison.Ordinal);

        var failedRead = await host.Executor.ExecuteAsync(new GetRun { Run = failedId }, readerOptions, Ct);
        Assert.Equal("conflict", (string?)failedRead.Problem!["code"]);
        Assert.Equal("entryInAnotherChangeset", (string?)failedRead.Problem!["reason"]);
        var problemText = failedRead.Problem!.ToJsonString();
        Assert.DoesNotContain(blocked.ToString(), problemText, StringComparison.Ordinal);
        Assert.DoesNotContain("Hidden docs work", problemText, StringComparison.Ordinal);
        Assert.DoesNotContain("owner@example.com", problemText, StringComparison.Ordinal);
        var failedList = await host.Executor.ExecuteAsync(new ListRuns { All = true }, readerOptions, Ct);
        var failedListed = Assert.Single(failedList.Items, r => r.Id == failedId);
        Assert.Equal("entryInAnotherChangeset", (string?)failedListed.Problem!["reason"]);
        Assert.DoesNotContain(blocked.ToString(), failedListed.Problem!.ToJsonString(), StringComparison.Ordinal);
        Assert.DoesNotContain("Hidden docs work", failedListed.Problem!.ToJsonString(), StringComparison.Ordinal);
        // Whoever reads every site still gets the whole problem.
        Assert.Contains(blocked.ToString(), failedFull.Problem!.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_changesets_failure_about_another_unseen_changeset_is_reduced_in_the_same_way()
    {
        await using var host = await StartAsync();
        var (mainPage, docsPage) = await PagesAsync(host);
        var reader = ReaderActor(host);
        var hidden = (await host.ExecuteAsync(new CreateChangeset { Title = "Hidden docs work" })).Id;
        await host.ExecuteAsync(new UpdateEntry { Entry = new EntryRef(docsPage), Changeset = hidden, Set = new JsonObject { ["heading"] = "Hidden change" } });
        var main = (await host.ExecuteAsync(new CreateChangeset { Title = "Main work" })).Id;
        await host.ExecuteAsync(new UpdateEntry { Entry = new EntryRef(mainPage), Changeset = main, Set = new JsonObject { ["heading"] = "Changed" } });

        var publishAt = "2027-06-01T00:00:00.0000000+00:00";
        var problem = Fail.Validation(ValidationReason.BreaksScheduled, "The change would break a scheduled changeset",
            $"The changeset 'Hidden docs work' ({hidden}), scheduled for 2027-06-01 00:00 UTC, would fail when it comes due: required reference missing.",
            "Unschedule that changeset, or make this change in it instead.",
            [new ProblemError($"/scheduled/{hidden}", "requiredRefNotLive", "Hidden detail")],
            extensions: new JsonObject
            {
                ["changeset"] = new JsonObject
                {
                    ["id"] = hidden.ToString(), ["title"] = "Hidden docs work", ["kind"] = "named",
                    ["owner"] = new JsonObject { ["kind"] = "user", ["id"] = "owner@example.com", ["client"] = null }, ["publishAt"] = publishAt,
                },
                ["cause"] = new JsonObject { ["code"] = "validation", ["reason"] = "requiredRefNotLive" },
            }).Problem;
        await using (var session = await host.Services.GetRequiredService<IStorage>().BeginAsync(Ct))
        {
            var row = (await session.Content.LockChangesetAsync(main, exclusive: true, Ct))!;
            await session.Content.UpdateChangesetAsync(row with { State = ChangesetStates.Failed, Failure = TreeCycles.ToStored(problem) }, Ct);
            await session.CommitAsync(Ct);
        }

        var full = await host.ExecuteAsync(new GetChangeset { Changeset = main });
        Assert.Contains(hidden.ToString(), full.Failure!.ToJsonString(), StringComparison.Ordinal);
        Assert.Contains("Hidden docs work", full.Failure!.ToJsonString(), StringComparison.Ordinal);

        var read = await host.Executor.ExecuteAsync(new GetChangeset { Changeset = main }, new ExecutionOptions(reader), Ct);
        var failureText = read.Failure!.ToJsonString();
        Assert.Equal("validation", (string?)read.Failure["code"]);
        Assert.Equal("breaksScheduled", (string?)read.Failure["reason"]);
        Assert.DoesNotContain(hidden.ToString(), failureText, StringComparison.Ordinal);
        Assert.DoesNotContain("Hidden docs work", failureText, StringComparison.Ordinal);
        Assert.DoesNotContain("owner@example.com", failureText, StringComparison.Ordinal);
        Assert.DoesNotContain(publishAt, failureText, StringComparison.Ordinal);
        Assert.DoesNotContain("2027-06-01", failureText, StringComparison.Ordinal);
        Assert.Equal("requiredRefNotLive", (string?)read.Failure["extensions"]!["cause"]!["reason"]);
    }
    [Theory]
    [InlineData("scheduled")]
    [InlineData("abandoned")]
    public async Task A_run_refused_by_its_own_changeset_is_reduced_for_an_audit_reader(string ending)
    {
        await using var host = await StartAsync();
        var (_, docsPage) = await PagesAsync(host);
        var reader = ReaderActor(host);
        var readerOptions = new ExecutionOptions(reader);
        const string title = "Docs run changes";
        var changeset = (await host.ExecuteAsync(new CreateChangeset { Title = title })).Id;
        await host.ExecuteAsync(new UpdateEntry { Entry = new EntryRef(docsPage), Changeset = changeset, Set = new JsonObject { ["heading"] = "Docs draft" } });
        const string key = "docs-run-step";
        var started = await host.ExecuteAsync(new ApplyPlan
        {
            Plan = PlanInto(changeset, title,
                new PlanStep { Set = docsPage.ToString(), Key = key, Fields = new JsonObject { ["heading"] = "Docs planned" } },
                new PlanStep { Set = docsPage.ToString(), Fields = new JsonObject { ["summary"] = "Docs summary" } }),
        });
        Assert.NotNull(started.Run);
        Assert.Equal(changeset, started.Changeset);
        if (ending == "scheduled")
        {
            await host.ExecuteAsync(new ScheduleChangeset { Changeset = changeset, PublishAt = host.Clock.GetUtcNow().AddDays(1) });
        }
        else
        {
            await host.ExecuteConfirmedAsync(new AbandonChangeset { Changeset = changeset });
        }
        await host.Services.GetRequiredService<RunProcessor>().RunPendingAsync(Ct);

        var full = await host.ExecuteAsync(new GetRun { Run = started.Run!.Id });
        Assert.Equal("failed", full.State);
        Assert.Equal(("conflict", "changesetNotOpen"), ((string?)full.Problem!["code"], (string?)full.Problem!["reason"]));
        Assert.Contains(title, Raw(full), StringComparison.Ordinal);
        Assert.Contains(changeset.ToString(), Raw(full), StringComparison.Ordinal);
        Assert.Equal(changeset.ToString(), (string?)full.Problem!["extensions"]!["changeset"]);

        var read = await host.Executor.ExecuteAsync(new GetRun { Run = started.Run!.Id }, readerOptions, Ct);
        Assert.Equal("failed", read.State);
        Assert.Equal(("conflict", "changesetNotOpen"), ((string?)read.Problem!["code"], (string?)read.Problem!["reason"]));
        AssertHidden(Raw(read), changeset, title, docsPage);
        Assert.DoesNotContain(key, Raw(read), StringComparison.Ordinal);
        var listed = await host.Executor.ExecuteAsync(new ListRuns { All = true }, readerOptions, Ct);
        var listedRun = Assert.Single(listed.Items, r => r.Id == started.Run!.Id);
        Assert.Equal("changesetNotOpen", (string?)listedRun.Problem!["reason"]);
        AssertHidden(Raw(listed), changeset, title, docsPage);
        Assert.DoesNotContain(key, Raw(listed), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_runs_unnamed_entries_warning_leaves_out_a_changeset_and_entries_the_actor_does_not_see()
    {
        await using var host = await StartAsync();
        var (_, docsPage) = await PagesAsync(host);
        var reader = ReaderActor(host);
        var readerOptions = new ExecutionOptions(reader);
        const string title = "Docs warning work";
        var changeset = (await host.ExecuteAsync(new CreateChangeset { Title = title })).Id;
        var leftover = Guid.CreateVersion7();
        const string leftoverSlug = "docs-leftover";
        await host.ExecuteAsync(new CreateEntry
        {
            Type = "landingPage", Id = leftover, Site = "docs", Parent = new EntryRef(docsPage), Changeset = changeset,
            Fields = new JsonObject { ["slug"] = leftoverSlug, ["heading"] = "Docs leftover", ["publishedOn"] = "2027-03-01" },
        });
        var started = await host.ExecuteAsync(new ApplyPlan
        {
            Plan = PlanInto(changeset, title,
                new PlanStep { Set = docsPage.ToString(), Fields = new JsonObject { ["heading"] = "Docs planned" } },
                new PlanStep { Set = docsPage.ToString(), Fields = new JsonObject { ["summary"] = "Docs summary" } }),
        });
        Assert.NotNull(started.Run);
        await host.Services.GetRequiredService<RunProcessor>().RunPendingAsync(Ct);

        var full = await host.ExecuteAsync(new GetRun { Run = started.Run!.Id });
        Assert.Equal("succeeded", full.State);
        Assert.Equal(changeset.ToString(), (string?)full.Result!["changeset"]);
        var fullWarning = Assert.Single(full.Result!["warnings"]!.AsArray())!;
        Assert.Equal("unnamedEntries", (string?)fullWarning["code"]);
        Assert.Equal(1, (int?)fullWarning["count"]);
        Assert.Contains(changeset.ToString(), (string)fullWarning["message"]!, StringComparison.Ordinal);
        Assert.Contains(leftover.ToString(), (string)fullWarning["message"]!, StringComparison.Ordinal);
        Assert.Contains(leftover.ToString(), Raw(full), StringComparison.Ordinal);

        var read = await host.Executor.ExecuteAsync(new GetRun { Run = started.Run!.Id }, readerOptions, Ct);
        Assert.Equal("succeeded", read.State);
        Assert.Null(read.Result!["changeset"]);
        var warning = Assert.Single(read.Result!["warnings"]!.AsArray())!;
        Assert.Equal("unnamedEntries", (string?)warning["code"]);
        Assert.Equal(1, (int?)warning["count"]);
        Assert.Null(warning["entries"]);
        AssertHidden(Raw(read), changeset, title, docsPage, leftover);
        Assert.DoesNotContain(leftoverSlug, Raw(read), StringComparison.Ordinal);
        var listed = await host.Executor.ExecuteAsync(new ListRuns { All = true }, readerOptions, Ct);
        var listedRun = Assert.Single(listed.Items, r => r.Id == started.Run!.Id);
        Assert.Null(listedRun.Result!["changeset"]);
        AssertHidden(Raw(listed), changeset, title, docsPage, leftover);
        Assert.DoesNotContain(leftoverSlug, Raw(listed), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failed_plan_run_that_made_its_changeset_itself_reduces_a_problem_that_names_no_changeset()
    {
        await using var host = await StartAsync();
        var (_, docsPage) = await PagesAsync(host);
        var reader = ReaderActor(host);
        var readerOptions = new ExecutionOptions(reader);
        const string title = "Docs self-made run";
        var ns = Guid.NewGuid();
        const string madeKey = "docs-made-step";
        const string key = "docs-secret-step";
        var madeEntry = DeterministicId.Create(ns, madeKey);
        var docsEntry = DeterministicId.Create(ns, key);
        var started = await host.ExecuteAsync(new ApplyPlan
        {
            Plan = new PlanDocument
            {
                Version = 1,
                Namespace = ns,
                Changeset = new PlanChangeset { Title = title },
                Steps =
                [
                    new PlanStep
                    {
                        Create = "landingPage", Key = madeKey, Site = "docs", Parent = new JsonObject { ["id"] = docsPage.ToString() },
                        Fields = new JsonObject { ["slug"] = "docs-made", ["heading"] = "Docs made", ["publishedOn"] = "2027-03-01" },
                    },
                    new PlanStep { Create = "landingPage", Key = key, Mode = "update", Site = "docs" },
                ],
            },
        });
        Assert.NotNull(started.Run);
        var changeset = started.Changeset!.Value;
        await host.Services.GetRequiredService<RunProcessor>().RunPendingAsync(Ct);

        var full = await host.ExecuteAsync(new GetRun { Run = started.Run!.Id });
        Assert.Equal("failed", full.State);
        Assert.Contains(key, Raw(full), StringComparison.Ordinal);
        Assert.Contains(docsEntry.ToString(), Raw(full), StringComparison.Ordinal);

        var read = await host.Executor.ExecuteAsync(new GetRun { Run = started.Run!.Id }, readerOptions, Ct);
        Assert.Equal("failed", read.State);
        AssertHidden(Raw(read), changeset, title, docsPage, madeEntry, docsEntry);
        Assert.DoesNotContain(key, Raw(read), StringComparison.Ordinal);
        Assert.DoesNotContain(madeKey, Raw(read), StringComparison.Ordinal);
        Assert.DoesNotContain("docs-made", Raw(read), StringComparison.Ordinal);
        var listed = await host.Executor.ExecuteAsync(new ListRuns { All = true }, readerOptions, Ct);
        var listedRun = Assert.Single(listed.Items, r => r.Id == started.Run!.Id);
        Assert.Equal("failed", listedRun.State);
        AssertHidden(Raw(listed), changeset, title, docsPage, madeEntry, docsEntry);
        Assert.DoesNotContain(key, Raw(listed), StringComparison.Ordinal);
        Assert.DoesNotContain(madeKey, Raw(listed), StringComparison.Ordinal);
        Assert.DoesNotContain("docs-made", Raw(listed), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Cancelling_a_run_answers_with_the_same_redaction()
    {
        await using var host = await StartAsync();
        var (_, docsPage) = await PagesAsync(host);
        var reader = ReaderActor(host);
        var readerOptions = new ExecutionOptions(reader);
        const string title = "Docs cancelled run";
        var changeset = (await host.ExecuteAsync(new CreateChangeset { Title = title })).Id;
        var leftover = Guid.CreateVersion7();
        await host.ExecuteAsync(new CreateEntry
        {
            Type = "landingPage", Id = leftover, Site = "docs", Parent = new EntryRef(docsPage), Changeset = changeset,
            Fields = new JsonObject { ["slug"] = "docs-cancelled-leftover", ["heading"] = "Docs leftover", ["publishedOn"] = "2027-03-01" },
        });
        var now = host.Clock.GetUtcNow();
        var result = JsonSerializer.SerializeToNode(new PlanApplyResult(null, [], false, false)
        {
            Warnings =
            [
                new WriteWarning("unnamedEntries", null,
                    $"The changeset also holds 1 entry created in this changeset that this plan doesn't name: landingPage ({leftover}). Show the changeset with aronia cs show {changeset}.")
                {
                    Count = 1,
                    Entries = [leftover],
                },
            ],
        }, AroniaJson.Context.PlanApplyResult)!;
        var row = new RunRow(Guid.CreateVersion7(now), "plans.apply", reader, RunStates.Cancelled,
            new JsonObject { ["changeset"] = changeset.ToString() }, [], new JsonObject { ["done"] = 0, ["total"] = 1 },
            result, null, true, 0, null, now, now, now);
        await using (var session = await host.Services.GetRequiredService<IStorage>().BeginAsync(Ct))
        {
            await session.Operations.InsertRunAsync(row, null, Ct);
            await session.CommitAsync(Ct);
        }

        var cancelled = await host.Executor.ExecuteAsync(new CancelRun { Run = row.Id }, readerOptions, Ct);
        Assert.Equal("cancelled", cancelled.State);
        Assert.Null(cancelled.Result!["changeset"]);
        AssertHidden(Raw(cancelled), changeset, title, docsPage, leftover);
        var listed = await host.Executor.ExecuteAsync(new ListRuns(), readerOptions, Ct);
        AssertHidden(Raw(listed), changeset, title, docsPage, leftover);
        var full = await host.ExecuteAsync(new GetRun { Run = row.Id });
        Assert.Contains(leftover.ToString(), Raw(full), StringComparison.Ordinal);
        Assert.Contains(changeset.ToString(), Raw(full), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Every_stored_result_field_of_an_unseen_runs_changeset_keeps_counts_and_loses_ids_and_keys()
    {
        await using var host = await StartAsync();
        var (_, docsPage) = await PagesAsync(host);
        var reader = ReaderActor(host);
        var readerOptions = new ExecutionOptions(reader);
        const string title = "Docs all fields run";
        var changeset = (await host.ExecuteAsync(new CreateChangeset { Title = title })).Id;
        await host.ExecuteAsync(new UpdateEntry { Entry = new EntryRef(docsPage), Changeset = changeset, Set = new JsonObject { ["heading"] = "Docs draft" } });
        var entry = Guid.CreateVersion7();
        const string key = "docs-field-key";
        const string slug = "docs-field-slug";
        var nestedId = Guid.CreateVersion7();
        var result = new JsonObject
        {
            ["changeset"] = changeset.ToString(),
            ["steps"] = new JsonArray(new JsonObject { ["index"] = 0, ["action"] = "create", ["entry"] = entry.ToString(), ["type"] = "author", ["key"] = key, ["title"] = "Docs step title", ["outcome"] = "created" }),
            ["warnings"] = new JsonArray(new JsonObject
            {
                ["code"] = "unnamedEntries", ["path"] = "/steps/0", ["message"] = $"The changeset {changeset} created {entry}",
                ["count"] = 1, ["entries"] = new JsonArray(entry.ToString()),
            }),
            ["skipped"] = new JsonArray(new JsonObject { ["entry"] = entry.ToString(), ["locale"] = "en", ["reason"] = $"{entry} couldn't be read" }),
            ["assets"] = new JsonArray(new JsonObject { ["id"] = entry.ToString(), ["key"] = key, ["slug"] = slug, ["sha256"] = new string('a', 64), ["bytes"] = 42 }),
            ["entries"] = new JsonArray(new JsonObject { ["id"] = entry.ToString(), ["key"] = key, ["slug"] = slug, ["locale"] = "en" }),
            ["run"] = new JsonObject
            {
                ["id"] = nestedId.ToString(), ["operation"] = "plans.apply", ["state"] = "succeeded",
                ["progress"] = new JsonObject { ["done"] = 1, ["total"] = 1 },
                ["result"] = new JsonObject
                {
                    ["changeset"] = changeset.ToString(),
                    ["warnings"] = new JsonArray(new JsonObject { ["code"] = "unnamedEntries", ["message"] = $"{changeset} {entry}", ["count"] = 1, ["entries"] = new JsonArray(entry.ToString()) }),
                },
                ["problem"] = new JsonObject
                {
                    ["code"] = "conflict", ["reason"] = "changesetNotOpen", ["title"] = "Conflict",
                    ["detail"] = $"The changeset '{title}' ({changeset}) is scheduled.",
                    ["extensions"] = new JsonObject { ["changeset"] = changeset.ToString() },
                },
                ["cancelRequested"] = false, ["createdAt"] = "2027-01-01T00:00:00Z", ["updatedAt"] = "2027-01-01T00:00:00Z", ["finishedAt"] = "2027-01-01T00:00:00Z",
            },
            ["published"] = true,
            ["dryRun"] = false,
            ["migration"] = "migration-id",
            ["alreadyApplied"] = false,
        };
        var now = host.Clock.GetUtcNow();
        var row = new RunRow(Guid.CreateVersion7(now), "plans.apply", reader, RunStates.Succeeded,
            new JsonObject { ["changeset"] = changeset.ToString() }, [], new JsonObject { ["done"] = 1, ["total"] = 1 },
            result, null, false, 0, null, now, now, now);
        await using (var session = await host.Services.GetRequiredService<IStorage>().BeginAsync(Ct))
        {
            await session.Operations.InsertRunAsync(row, null, Ct);
            await session.CommitAsync(Ct);
        }

        var read = await host.Executor.ExecuteAsync(new GetRun { Run = row.Id }, readerOptions, Ct);
        var text = Raw(read);
        AssertHidden(text, changeset, title, docsPage, entry);
        Assert.DoesNotContain(key, text, StringComparison.Ordinal);
        Assert.DoesNotContain(slug, text, StringComparison.Ordinal);
        Assert.DoesNotContain("Docs step title", text, StringComparison.Ordinal);
        Assert.Null(read.Result!["changeset"]);
        var step = Assert.Single(read.Result!["steps"]!.AsArray())!;
        Assert.Null(step["entry"]);
        Assert.Null(step["key"]);
        Assert.Null(step["type"]);
        Assert.Null(step["title"]);
        Assert.Equal(("create", "created"), ((string?)step["action"], (string?)step["outcome"]));
        var warning = Assert.Single(read.Result!["warnings"]!.AsArray())!;
        Assert.Equal("unnamedEntries", (string?)warning["code"]);
        Assert.Equal("/steps/0", (string?)warning["path"]);
        Assert.Equal(1, (int?)warning["count"]);
        Assert.Null(warning["entries"]);
        var skipped = Assert.Single(read.Result!["skipped"]!.AsArray())!;
        Assert.Null(skipped["entry"]);
        Assert.Equal("en", (string?)skipped["locale"]);
        var asset = Assert.Single(read.Result!["assets"]!.AsArray())!;
        Assert.Null(asset["id"]);
        Assert.Null(asset["key"]);
        Assert.Null(asset["slug"]);
        Assert.Equal(42, (int?)asset["bytes"]);
        var listedEntry = Assert.Single(read.Result!["entries"]!.AsArray())!;
        Assert.Null(listedEntry["id"]);
        Assert.Null(listedEntry["slug"]);
        Assert.Equal("en", (string?)listedEntry["locale"]);
        Assert.Equal("migration-id", (string?)read.Result!["migration"]);
        Assert.True((bool?)read.Result!["published"]);
        var nested = read.Result!["run"]!;
        Assert.Equal(nestedId.ToString(), (string?)nested["id"]);
        Assert.Null(nested["result"]!["changeset"]);
        Assert.Null(Assert.Single(nested["result"]!["warnings"]!.AsArray())!["entries"]);
        Assert.Equal("changesetNotOpen", (string?)nested["problem"]!["reason"]);
        Assert.DoesNotContain(title, nested["problem"]!.ToJsonString(), StringComparison.Ordinal);
        Assert.DoesNotContain(changeset.ToString(), nested["problem"]!.ToJsonString(), StringComparison.Ordinal);

        var listed = await host.Executor.ExecuteAsync(new ListRuns { All = true }, readerOptions, Ct);
        AssertHidden(Raw(listed), changeset, title, docsPage, entry);
        Assert.DoesNotContain(key, Raw(listed), StringComparison.Ordinal);
        Assert.DoesNotContain(slug, Raw(listed), StringComparison.Ordinal);
        var full = await host.ExecuteAsync(new GetRun { Run = row.Id });
        Assert.Contains(changeset.ToString(), Raw(full), StringComparison.Ordinal);
        Assert.Contains(entry.ToString(), Raw(full), StringComparison.Ordinal);
        Assert.Contains(title, Raw(full), StringComparison.Ordinal);
        Assert.Contains(key, Raw(full), StringComparison.Ordinal);
        Assert.Contains("Docs step title", Raw(full), StringComparison.Ordinal);
        Assert.Equal("author", (string?)Assert.Single(full.Result!["steps"]!.AsArray())!["type"]);
    }

}
