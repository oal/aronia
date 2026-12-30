using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Content;
using Aronia.Operations.Runs;
using Aronia.Plans;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// A large plan applied as a run (ADR 0020) that fails after some chunks committed: abandoning its changeset removes
/// everything the run created, and the fixed plan applies again from nothing.
/// </summary>
public sealed class PlanRunAbandonTests
{
    private static readonly Guid Seed = new("0e5d3c1a-7b2f-4c8e-9a6d-1f3b5c7e9a2d");

    private static Task<AroniaTestHost> StartAsync() =>
        Hosts.StartAsync(new Dictionary<string, string?> { ["Aronia:Plans:DryRunStepLimit"] = "3", ["Aronia:Plans:ChunkSize"] = "3" });

    /// <summary>
    /// Authors, pages under the home page placed after each other, and articles that name an author created later in the
    /// plan; the step at <paramref name="broken"/> (when given) has a value of the wrong kind.
    /// </summary>
    private static JsonObject Plan(int? broken, bool publish)
    {
        var steps = new JsonArray();
        for (var i = 0; i < 4; i++)
        {
            // Each article names the author a later step creates.
            steps.Add(new JsonObject
            {
                ["create"] = "article", ["key"] = $"article-{i}", ["site"] = "main", ["parent"] = new JsonObject { ["path"] = "/" }, ["locale"] = "en",
                ["fields"] = new JsonObject
                {
                    ["slug"] = $"article-{i}", ["heading"] = $"Article {i}", ["publishedOn"] = "2027-03-01",
                    ["author"] = new JsonObject { ["$key"] = $"author-{i}" },
                },
            });
        }
        for (var i = 0; i < 4; i++)
        {
            steps.Add(new JsonObject { ["create"] = "author", ["key"] = $"author-{i}", ["fields"] = new JsonObject { ["name"] = $"Author {i}" } });
        }
        for (var i = 0; i < 4; i++)
        {
            var page = new JsonObject
            {
                ["create"] = "landingPage", ["key"] = $"page-{i}", ["site"] = "main", ["parent"] = new JsonObject { ["path"] = "/" },
                ["fields"] = new JsonObject { ["slug"] = $"page-{i}", ["heading"] = $"Page {i}", ["publishedOn"] = "2027-03-01" },
            };
            if (i > 0)
            {
                page["after"] = new JsonObject { ["$key"] = $"page-{i - 1}" };
            }
            steps.Add(page);
        }
        if (broken is { } index)
        {
            steps[index]!["fields"]!["readingMinutes"] = "many";
        }
        return new JsonObject
        {
            ["plan"] = new JsonObject
            {
                ["version"] = 1, ["namespace"] = Seed.ToString(), ["changeset"] = new JsonObject { ["title"] = "Seed" }, ["steps"] = steps, ["publish"] = publish,
            },
        };
    }

    private static async Task<JsonObject> RunAsync(AroniaTestHost host, JsonObject body)
    {
        var started = (await host.Authoring.PostJson("plans/apply", body)).Expect(HttpStatusCode.Accepted).Json;
        await host.Services.GetRequiredService<RunProcessor>().RunPendingAsync(TestContext.Current.CancellationToken);
        var run = (await host.Authoring.GetJson($"runs/{started["run"]!["id"]}")).Expect(HttpStatusCode.OK).Json;
        run["changeset"] = (string?)started["changeset"];
        return run;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Abandoning_a_failed_runs_changeset_removes_what_it_created_and_the_fixed_plan_applies_again(bool publish)
    {
        await using var host = await StartAsync();
        await Routes.PageAsync(host, "home");
        var before = await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries");

        // The step at index 10 fails, after three chunks committed.
        var failed = await RunAsync(host, Plan(broken: 10, publish));
        Assert.Equal("failed", (string?)failed["state"]);
        var changeset = Guid.Parse((string)failed["changeset"]!);
        Assert.True(await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries WHERE created_in = $1", changeset) > 0);

        var version = (long)(await host.Authoring.GetJson($"changesets/{changeset}")).Expect(HttpStatusCode.OK).Json["version"]!;
        (await host.Authoring.PostConfirmed($"changesets/{changeset}/abandon", new JsonObject { ["version"] = version })).Expect(HttpStatusCode.OK);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries WHERE created_in = $1", changeset));
        Assert.Equal(before, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries"));

        var fixedRun = await RunAsync(host, Plan(broken: null, publish));
        Assert.True("succeeded" == (string?)fixedRun["state"], fixedRun.ToJsonString());
    }

    private static async Task AbandonAsync(AroniaTestHost host, Guid changeset)
    {
        var version = (long)(await host.Authoring.GetJson($"changesets/{changeset}")).Expect(HttpStatusCode.OK).Json["version"]!;
        (await host.Authoring.PostConfirmed($"changesets/{changeset}/abandon", new JsonObject { ["version"] = version })).Expect(HttpStatusCode.OK);
    }

    private static Task<long> CreatedInAsync(AroniaTestHost host, Guid changeset) =>
        Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries WHERE created_in = $1", changeset);

    [Fact]
    public async Task A_changed_plan_applied_while_the_failed_runs_changeset_is_open_replaces_it()
    {
        await using var host = await StartAsync();
        await Routes.PageAsync(host, "home");
        var failed = await RunAsync(host, Plan(broken: 10, publish: false));
        Assert.Equal("failed", (string?)failed["state"]);
        var first = Guid.Parse((string)failed["changeset"]!);
        Assert.True(await CreatedInAsync(host, first) > 0);

        // The fixed plan is another plan: it replaces the untouched changeset of the failed run, so it applies from
        // step 0 in its own changeset, and nothing is left in the abandoned one.
        var fixedRun = await RunAsync(host, Plan(broken: null, publish: false));
        Assert.Equal("succeeded", (string?)fixedRun["state"]);
        var second = Guid.Parse((string)fixedRun["changeset"]!);
        Assert.NotEqual(first, second);
        Assert.Equal("abandoned", await Database.ScalarTextAsync(host, "SELECT state FROM aronia.changesets WHERE id = $1", first));
        Assert.Equal(0, await CreatedInAsync(host, first));
        Assert.Equal(12, await CreatedInAsync(host, second));
        Assert.Equal(0, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.entries e JOIN aronia.changesets c ON c.id = e.created_in WHERE c.state IN ('abandoned', 'published')"));
    }

    [Fact]
    public async Task A_changed_plan_is_refused_when_the_failed_runs_changeset_was_edited_and_leaves_no_empty_changeset()
    {
        await using var host = await StartAsync();
        await Routes.PageAsync(host, "home");
        var failed = await RunAsync(host, Plan(broken: 10, publish: false));
        Assert.Equal("failed", (string?)failed["state"]);
        var first = Guid.Parse((string)failed["changeset"]!);

        // Someone edits the failed run's changeset after it failed, so it is no longer the plan's untouched output.
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        var article = DeterministicId.Create(Seed, "article-0");
        await host.ExecuteAsync(new Aronia.Operations.Entries.UpdateEntry
        {
            Entry = new EntryRef(article),
            Locale = "en",
            Changeset = first,
            Set = new JsonObject { ["heading"] = "Edited by hand" },
        });

        // The fixed plan is refused by that changeset, never as an entry that doesn't exist, and the empty changeset
        // its refused run made is removed.
        var refused = await RunAsync(host, Plan(broken: null, publish: false));
        Assert.Equal("failed", (string?)refused["state"]);
        var problem = refused["problem"]!;
        Assert.Equal("entryInAnotherChangeset", (string?)problem["reason"]);
        Assert.Equal(first.ToString(), (string?)problem["extensions"]!["changeset"]);
        Assert.StartsWith("Step 0 (create 'article-0')", (string?)problem["detail"], StringComparison.Ordinal);
        Assert.Contains($"changeset.id: \"{first}\"", (string?)problem["hint"], StringComparison.Ordinal);
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.changesets"));
        Assert.Equal("open", await Database.ScalarTextAsync(host, "SELECT state FROM aronia.changesets WHERE id = $1", first));

        // Abandoning the first changeset clears the way: the next apply starts a new run.
        await AbandonAsync(host, first);
        Assert.Equal(0, await CreatedInAsync(host, first));
        var again = await RunAsync(host, Plan(broken: null, publish: false));
        Assert.NotEqual((string?)refused["id"], (string?)again["id"]);
        Assert.Equal("succeeded", (string?)again["state"]);
        Assert.Equal(0, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.entries e JOIN aronia.changesets c ON c.id = e.created_in WHERE c.state IN ('abandoned', 'published')"));
    }

    [Fact]
    public async Task Abandoning_removes_entries_created_in_the_changeset_without_a_create_change_and_a_plan_replaces_ones_left_behind()
    {
        await using var host = await StartAsync();
        await Routes.PageAsync(host, "home");
        var before = await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries");

        // Entries the changeset made, whose create changes are gone: abandoning still removes them.
        var failed = await RunAsync(host, Plan(broken: 10, publish: false));
        var first = Guid.Parse((string)failed["changeset"]!);
        await Database.ExecuteAsync(host, "DELETE FROM aronia.changes WHERE changeset_id = $1 AND kind = 'create'", first);
        Assert.True(await CreatedInAsync(host, first) > 0);
        await AbandonAsync(host, first);
        Assert.Equal(0, await CreatedInAsync(host, first));
        Assert.Equal(before, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries"));

        // Entries left behind in a changeset that was abandoned without them (as an earlier version could): the plan's
        // create steps remove them and create the entries afresh.
        var again = await RunAsync(host, Plan(broken: 10, publish: false));
        var second = Guid.Parse((string)again["changeset"]!);
        Assert.True(await CreatedInAsync(host, second) > 0);
        await Database.ExecuteAsync(host, "UPDATE aronia.changesets SET state = 'abandoned' WHERE id = $1", second);
        var fixedRun = await RunAsync(host, Plan(broken: null, publish: true));
        Assert.True("succeeded" == (string?)fixedRun["state"], fixedRun.ToJsonString());
        Assert.Equal(0, await CreatedInAsync(host, second));
        Assert.Equal(before + 12, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries"));
    }

    [Fact]
    public async Task An_entry_left_in_a_finished_changeset_that_other_content_names_is_refused_not_removed()
    {
        await using var host = await StartAsync();
        await Routes.PageAsync(host, "home");
        var failed = await RunAsync(host, Plan(broken: 10, publish: false));
        var changeset = Guid.Parse((string)failed["changeset"]!);
        await Database.ExecuteAsync(host, "UPDATE aronia.changesets SET state = 'abandoned' WHERE id = $1", changeset);
        // As if it had been published once: something outside its own unpublished rows holds it.
        var article = DeterministicId.Create(Seed, "article-0");
        await Database.ExecuteAsync(host, "UPDATE aronia.parts SET first_published_at = now() WHERE entry_id = $1", article);

        var refused = await RunAsync(host, Plan(broken: null, publish: false));
        Assert.Equal("failed", (string?)refused["state"]);
        Assert.Equal("entryExists", (string?)refused["problem"]!["reason"]);
        Assert.Equal(changeset.ToString(), (string?)refused["problem"]!["extensions"]!["changeset"]);
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries WHERE id = $1", article));
    }
}
