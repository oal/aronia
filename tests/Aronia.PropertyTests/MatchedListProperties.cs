using CsCheck;
using Aronia.Testing;

namespace Aronia.PropertyTests;

/// <summary>
/// Matched lists across writes in the shared drafts and a changeset, in two languages, with a second writer: random
/// writes of texts, invariant values, inserts, moves, removes and whole-list sets agree with <see cref="MatchedModel"/>
/// after every step, and each layer's languages keep the same item keys in the same order. The paths of part 3
/// (restore, resolve, discard, components.*, changeset publish/add/remove, plans and sync) are kept out of these
/// programs; the integration tests cover their layers and rule 4's skipped languages.
/// </summary>
public sealed class MatchedListProperties(ITestOutputHelper output)
{
    internal static long Iterations => long.TryParse(Environment.GetEnvironmentVariable("ARONIA_PROPERTY_ITERATIONS"), out var n) ? n : 300;

    [Fact]
    public async Task Matched_lists_carry_the_same_items_to_every_language_and_layer()
    {
        await using var host = await MatchedListRunner.StartHostAsync();
        var runner = new MatchedListRunner(host);
        await MatchedListPrograms.Program.SampleAsync(
            async program => await runner.RunAsync(program),
            seed: Environment.GetEnvironmentVariable("ARONIA_PROPERTY_SEED"),
            iter: Iterations,
            threads: 1,
            print: program => string.Join("\n", program.Select((c, i) => $"{i}: {c}")));
        var counts = string.Join(", ", runner.Counts.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}: {p.Value}"));
        output.WriteLine($"Matched list property steps: {counts}");
        Console.WriteLine($"Matched list property steps: {counts}");
    }
}
