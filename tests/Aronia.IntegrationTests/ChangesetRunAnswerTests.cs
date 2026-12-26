using System.Text.Json.Nodes;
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
}
