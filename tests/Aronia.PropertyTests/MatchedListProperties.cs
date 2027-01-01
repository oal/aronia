using CsCheck;
using Aronia.Testing;

namespace Aronia.PropertyTests;

/// <summary>
/// Matched lists across writes in the shared drafts and a changeset, three languages (one only in the shared drafts and
/// one taken down in the changeset), a second writer with stale bases, a language-limited actor, leases, component type
/// changes, single components, plain objects, invariant values holding a list, and removal history checks. The model
/// predicts every refusal reason, conflict, warning and lost text. The paths of part 3 (restore, resolve, discard,
/// components.*, changeset publish/add/remove, plans and sync) are kept out of these programs.
/// </summary>
public sealed class MatchedListProperties(ITestOutputHelper output)
{
    internal static long Iterations => long.TryParse(Environment.GetEnvironmentVariable("ARONIA_PROPERTY_ITERATIONS"), out var n) ? n : 300;

    [Fact]
    public async Task Matched_lists_carry_the_same_items_to_every_language_and_layer()
    {
        await using var host = await MatchedListRunner.StartHostAsync(blocking: false);
        var runner = new MatchedListRunner(host, blockingLeases: false, limitedActor: true);
        await runner.RunAsync(MatchedListPrograms.Coverage());
        await MatchedListPrograms.ProgramFor(allowLimited: true).SampleAsync(
            async program => await runner.RunAsync(program),
            seed: Environment.GetEnvironmentVariable("ARONIA_PROPERTY_SEED"),
            iter: Iterations,
            threads: 1,
            print: program => string.Join("\n", program.Select((c, i) => $"{i}: {c}")));
        Print(runner);
        runner.AssertCoverage((int)Math.Min(int.MaxValue, Iterations));
    }

    [Fact]
    public async Task Matched_lists_refuse_writes_when_leases_block()
    {
        await using var host = await MatchedListRunner.StartHostAsync(blocking: true);
        var runner = new MatchedListRunner(host, blockingLeases: true, limitedActor: true);
        await runner.RunAsync(MatchedListPrograms.Coverage());
        await MatchedListPrograms.ProgramFor(allowLimited: true).SampleAsync(
            async program => await runner.RunAsync(program),
            seed: Environment.GetEnvironmentVariable("ARONIA_PROPERTY_SEED"),
            iter: Iterations,
            threads: 1,
            print: program => string.Join("\n", program.Select((c, i) => $"{i}: {c}")));
        Print(runner);
        runner.AssertCoverage((int)Math.Min(int.MaxValue, Iterations));
    }

    [Fact]
    public async Task A_plain_objects_invariant_value_follows_the_writer_and_keeps_other_languages_text()
    {
        await using var host = await MatchedListRunner.StartHostAsync(blocking: false);
        var runner = new MatchedListRunner(host, blockingLeases: false, limitedActor: true);
        // Issue #1003 (seed 5IXmx_HWxd_3), minimized: en sets its changeset detail text, then de enters the changeset
        // setting its detail (invariant value and text); en keeps its text.
        await runner.RunAsync([
            new SetDetail(0, true, MatchedModel.En, 0, "a", "", "Gamma", false),
            new SetDetail(0, true, MatchedModel.De, 0, "a", "Ålesund", "Ålesund", false),
        ]);
    }

    [Fact]
    public async Task The_seed_5IXmx_HWxd_3_program_keeps_the_changeset_languages_texts_apart()
    {
        await using var host = await MatchedListRunner.StartHostAsync(blocking: false);
        var runner = new MatchedListRunner(host, blockingLeases: false, limitedActor: true);
        // The exact program printed for issue #1003 (seed 5IXmx_HWxd_3).
        await runner.RunAsync([
            new InsertInput(0, true, 1, 0, "b", "", "Ålesund"),
            new LeaseCommand(1, false, 0, 0, false),
            new LeaseCommand(1, false, 0, 0, true),
            new MoveOptionCase(0, true, 0, 0, 3, false, false, "", ""),
            new PathWrite(0, false, 1, 0, PathTarget.ChoiceValue, "a", "b", "Gamma", false),
            new MoveOptionCase(1, true, 1, 0, 2, true, false, "", "Alpha"),
            new RemoveInput(1, false, 0, 1, "b"),
            new SetDetail(1, true, 0, 3, "a", "", "Gamma", false),
            new SetDetail(0, true, 2, 0, "a", "Ålesund", "Ålesund", false),
        ]);
    }

    [Fact]
    public async Task An_item_only_the_other_language_has_stays_before_the_next_item_both_have()
    {
        await using var host = await MatchedListRunner.StartHostAsync(blocking: false);
        var runner = new MatchedListRunner(host, blockingLeases: false, limitedActor: true);
        // Issue #1174: en's shared list is [b, c], its changeset list is [d, a, c]; a de write in the changeset
        // carries en's change and keeps de's b before c, where it was.
        await runner.RunAsync([
            new SetWhole(0, false, MatchedModel.En, 0, [new WholeItem("b", "B", "n"), new WholeItem("c", "C", "n")]),
            new SetWhole(0, true, MatchedModel.En, 0, [new WholeItem("d", "D", "n"), new WholeItem("a", "A", "n"), new WholeItem("c", "C", "n")]),
            new PathWrite(0, true, MatchedModel.De, 0, PathTarget.Label, "a", null, "Label", false),
        ]);
    }

    [Fact]
    public async Task Matched_lists_carry_moves_with_changes_inside_swap_and_settle_nested_keys()
    {
        await using var host = await MatchedListRunner.StartHostAsync(blocking: false);
        var runner = new MatchedListRunner(host, blockingLeases: false, limitedActor: true);
        foreach (var program in MatchedListPrograms.BlockerPrograms())
        {
            await runner.RunAsync(program);
        }
    }

    private void Print(MatchedListRunner runner)
    {
        var kinds = string.Join(", ", runner.Kinds.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}: {p.Value}"));
        var reasons = string.Join(", ", runner.Reasons.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}: {p.Value}"));
        var counts = string.Join(", ", runner.Counts.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}: {p.Value}"));
        output.WriteLine($"Matched list command kinds: {kinds}");
        output.WriteLine($"Matched list outcomes: {reasons}");
        output.WriteLine($"Matched list kind/layer/outcome counts: {counts}");
        Console.WriteLine($"Matched list command kinds: {kinds}");
        Console.WriteLine($"Matched list outcomes: {reasons}");
    }
}
