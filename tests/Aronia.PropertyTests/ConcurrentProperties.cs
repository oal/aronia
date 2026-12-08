using CsCheck;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.PropertyTests;

/// <summary>
/// Concurrency (docs/spec/03-content-model.md#invariants-summary, ADR 0019): rounds of drafts, changeset writes,
/// publishes, unpublishes, deletes, restores, schedules and the scheduled-publishing worker run at the same time, and
/// Aronia behaves as if they ran in some order (the model agrees with one of the round's orders); rounds of page
/// creations, renames, moves and mount changes keep the routes valid. The invariants hold after every round.
/// <c>ARONIA_PROPERTY_ITERATIONS</c> runs them longer; <c>ARONIA_PROPERTY_SEED</c> replays a failure.
/// </summary>
public sealed class ConcurrentProperties
{
    private static long Iterations => long.TryParse(Environment.GetEnvironmentVariable("ARONIA_PROPERTY_ITERATIONS"), out var n) ? Math.Max(4, n / 3) : 20;

    [Fact]
    public async Task Concurrent_drafts_changesets_publishes_and_scheduled_publishes_are_linearizable()
    {
        await using var host = await ProgramRunner.StartHostAsync();
        var runner = new ProgramRunner(host);
        await Programs.Rounds.SampleAsync(
            async rounds => await runner.RunConcurrentAsync(rounds),
            seed: Environment.GetEnvironmentVariable("ARONIA_PROPERTY_SEED"),
            iter: Iterations,
            threads: 1,
            print: rounds => string.Join("\n", rounds.Select((r, i) => $"{i}: {string.Join(" | ", r.Select(c => c.ToString()))}")));
    }

    [Fact]
    public async Task Concurrent_moves_renames_and_mount_changes_keep_routes_valid()
    {
        await RoutePrograms.Rounds.SampleAsync(
            async rounds =>
            {
                await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>());
                await new RouteRunner(host).RunConcurrentAsync(rounds);
            },
            seed: Environment.GetEnvironmentVariable("ARONIA_PROPERTY_SEED"),
            iter: Math.Max(3, Iterations / 2),
            threads: 1,
            print: rounds => string.Join("\n", rounds.Select((r, i) => $"{i}: {string.Join(" | ", r.Select(c => c.ToString()))}")));
    }
}
