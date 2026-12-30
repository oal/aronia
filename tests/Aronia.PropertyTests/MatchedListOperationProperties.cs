using CsCheck;

namespace Aronia.PropertyTests;

/// <summary>
/// The matched-list part 3 operations (restore, resolve, discard) over two languages, a shared draft and a changeset,
/// with a second writer using an older base. The model predicts every refusal and every language changed; after
/// every step each layer's languages have the same item keys in the same order.
/// </summary>
public sealed class MatchedListOperationProperties(ITestOutputHelper output)
{
    private static long Iterations => long.TryParse(Environment.GetEnvironmentVariable("ARONIA_PROPERTY_ITERATIONS"), out var n) ? n : 300;

    [Fact]
    public async Task Restore_resolve_and_discard_keep_the_languages_alike_and_the_model_predicts_every_refusal()
    {
        await using var host = await MatchedListOperationRunner.StartHostAsync();
        var runner = new MatchedListOperationRunner(host);
        await runner.RunAsync(MatchedListOperationPrograms.Coverage());
        await MatchedListOperationPrograms.Program().SampleAsync(
            async program => await runner.RunAsync(program),
            seed: Environment.GetEnvironmentVariable("ARONIA_PROPERTY_SEED"),
            iter: Iterations,
            threads: 1,
            print: program => string.Join("\n", program.Select((c, i) => $"{i}: {c}")));
        output.WriteLine($"Matched-list operation outcomes: {string.Join(", ", runner.Reasons.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}: {p.Value}"))}");
    }
}
