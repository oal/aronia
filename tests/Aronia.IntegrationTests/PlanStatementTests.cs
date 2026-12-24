using System.Diagnostics;
using System.Net;
using System.Text.Json.Nodes;
using Aronia.Sqlite;
using Aronia.Storage;
using Aronia.Testing;
using Aronia.TestModel;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Aronia.IntegrationTests;

/// <summary>
/// A plan's SQL cost (issue 638): what its steps need is read in bulk once for the plan, so an unchanged plan costs the
/// same however many entries it names, and a plan that changes one entry costs only what that entry does.
/// </summary>
public sealed class PlanStatementTests
{
    private static readonly Guid Namespace = new("5c0a4d3e-7b6f-4a91-8e2d-1f3b5c7d9a0e");

    private static Task<AroniaTestHost> StartAsync() =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>());

    private static JsonObject Plan(string prefix, int count, int? changed = null)
    {
        var steps = new JsonArray();
        for (var i = 0; i < count; i++)
        {
            steps.Add(new JsonObject
            {
                ["create"] = "author",
                ["key"] = $"{prefix}-{i}",
                ["fields"] = new JsonObject { ["name"] = i == changed ? $"Changed {prefix}" : $"Author {prefix} {i}" },
            });
        }
        return new JsonObject
        {
            ["version"] = 1,
            ["namespace"] = Namespace.ToString(),
            ["changeset"] = new JsonObject { ["title"] = "Seed" },
            ["publish"] = true,
            ["steps"] = steps,
        };
    }

    private static async Task ApplyAsync(AroniaTestHost host, JsonObject plan) =>
        (await host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = plan.DeepClone() })).Expect(HttpStatusCode.OK);

    private static async Task RunAsync(AroniaTestHost host, string mode, JsonObject plan)
    {
        if (mode == "check")
        {
            (await host.Authoring.PostJson("plans/check", new JsonObject { ["plan"] = plan.DeepClone() })).Expect(HttpStatusCode.OK);
        }
        else
        {
            (await host.Authoring.PostJson(mode == "dry-run" ? "plans/apply?dryRun=true" : "plans/apply", new JsonObject { ["plan"] = plan.DeepClone() }))
                .Expect(HttpStatusCode.OK);
        }
    }

    /// <summary>How many SQL statements the host sent while <paramref name="act"/> ran (a Postgres batch counts once).</summary>
    private static async Task<long> StatementsAsync(AroniaTestHost host, Func<Task> act)
    {
        if (host.Services.GetRequiredService<IStorage>() is SqliteStorage sqlite)
        {
            var before = sqlite.StatementCount;
            await act();
            var ran = sqlite.StatementCount - before;
            Assert.True(ran > 0, "SQLite ran statements");
            return ran;
        }
        var database = new NpgsqlConnectionStringBuilder(host.ConnectionString).Database;
        long count = 0;
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Npgsql",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if ((activity.GetTagItem("db.namespace") ?? activity.GetTagItem("db.name")) is string name && name.Split('|')[0] == database)
                {
                    Interlocked.Increment(ref count);
                }
            },
        };
        ActivitySource.AddActivityListener(listener);
        await act();
        Assert.True(count > 0, "Npgsql names its database in its activities");
        return Interlocked.Read(ref count);
    }

    [Theory]
    [InlineData("apply")]
    [InlineData("dry-run")]
    [InlineData("check")]
    public async Task An_unchanged_plan_costs_the_same_however_many_entries_it_has(string mode)
    {
        await using var host = await StartAsync();
        var small = Plan("small", 20);
        var large = Plan("large", 60);
        await ApplyAsync(host, small);
        await ApplyAsync(host, large);

        var smallCount = await StatementsAsync(host, () => RunAsync(host, mode, small));
        var largeCount = await StatementsAsync(host, () => RunAsync(host, mode, large));
        Assert.Equal(smallCount, largeCount);
    }

    [Theory]
    [InlineData("apply")]
    [InlineData("dry-run")]
    [InlineData("check")]
    public async Task A_plan_that_changes_one_entry_of_sixty_costs_only_what_that_entry_does(string mode)
    {
        await using var host = await StartAsync();
        var small = Plan("small", 20);
        var large = Plan("large", 60);
        await ApplyAsync(host, small);
        await ApplyAsync(host, large);

        var smallUnchanged = await StatementsAsync(host, () => RunAsync(host, mode, small));
        var largeUnchanged = await StatementsAsync(host, () => RunAsync(host, mode, large));
        Assert.Equal(smallUnchanged, largeUnchanged);

        var smallChanged = await StatementsAsync(host, () => RunAsync(host, mode, Plan("small", 20, changed: 0)));
        var largeChanged = await StatementsAsync(host, () => RunAsync(host, mode, Plan("large", 60, changed: 0)));
        Assert.Equal(smallChanged - smallUnchanged, largeChanged - largeUnchanged);
        Assert.Equal(smallChanged, largeChanged);
        if (mode != "check")
        {
            Assert.True(smallChanged > smallUnchanged, "Changing an entry costs statements of its own");
        }
    }
}
