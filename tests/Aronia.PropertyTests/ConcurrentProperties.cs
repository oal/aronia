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
        await Lanes.RunAsync(Math.Max(3, Iterations / 2), programs => RoutePrograms.Rounds.SampleAsync(
            async rounds =>
            {
                await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>());
                await new RouteRunner(host).RunConcurrentAsync(rounds);
            },
            seed: Environment.GetEnvironmentVariable("ARONIA_PROPERTY_SEED"),
            iter: programs,
            threads: 1,
            print: rounds => string.Join("\n", rounds.Select((r, i) => $"{i}: {string.Join(" | ", r.Select(c => c.ToString()))}"))));
    }

    /// <summary>
    /// A changeset renames a page's section for the first time while another publishes headings of a page drafted in
    /// the first: the drafted page's route there follows the new section in both orders (#652).
    /// </summary>
    [Fact]
    public async Task Concurrent_first_section_renames_and_heading_publishes_keep_drafted_routes()
    {
        await Lanes.RunAsync(Math.Max(4, Iterations / 2), programs => RoutePrograms.LayerRace.SampleAsync(
            async race =>
            {
                await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>());
                var (section, renamed, page, publishFirst) = race;
                RouteCommand rename = new DraftInLayer(0, 1, renamed, Rename: true);
                RouteCommand publish = new PublishLayer(1);
                await new RouteRunner(host).RunConcurrentAsync(
                    [publishFirst ? [publish, rename] : [rename, publish]],
                    setup:
                    [
                        new AddPage(0, section),
                        new AddPage(1, page),
                        new DraftInLayer(0, 2, page, Rename: false),
                        new DraftInLayer(1, 2, page, Rename: false),
                    ]);
            },
            seed: Environment.GetEnvironmentVariable("ARONIA_PROPERTY_SEED"),
            iter: programs,
            threads: 1,
            print: race => $"{race.Section} -> {race.Renamed}, page {race.Page}, publish first: {race.PublishFirst}"));
    }
}
