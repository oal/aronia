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
