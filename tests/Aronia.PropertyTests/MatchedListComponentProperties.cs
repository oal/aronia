using CsCheck;

namespace Aronia.PropertyTests;

/// <summary>
/// components.extract and components.inline on an item of a matched list over two languages, a shared draft and a
/// changeset, with a second writer. The model predicts every refusal; both languages share the same shared component
/// reference and keep their own headline, and each layer's languages keep the same item keys in the same order.
/// </summary>
public sealed class MatchedListComponentProperties(ITestOutputHelper output)
{
    private static long Iterations => long.TryParse(Environment.GetEnvironmentVariable("ARONIA_PROPERTY_ITERATIONS"), out var n) ? n : 300;

    [Fact]
    public async Task Extract_and_inline_regressions_cover_other_changesets_unpublished_languages_and_never_published_languages()
    {
        await using var host = await MatchedListComponentRunner.StartHostAsync();
        var runner = new MatchedListComponentRunner(host);
        foreach (var (setup, program) in MatchedListComponentPrograms.Regressions())
        {
            await runner.RunAsync(program, setup);
        }
    }

    [Fact]
    public async Task Extract_and_inline_on_a_matched_list_keep_the_languages_alike_and_the_model_predicts_every_refusal()
    {
        await using var host = await MatchedListComponentRunner.StartHostAsync();
        var runner = new MatchedListComponentRunner(host);
        await runner.RunAsync(MatchedListComponentPrograms.Coverage());
        await MatchedListComponentPrograms.Program().SampleAsync(
            async program => await runner.RunAsync(program),
            seed: Environment.GetEnvironmentVariable("ARONIA_PROPERTY_SEED"),
            iter: Iterations,
            threads: 1,
            print: program => string.Join("\n", program.Select((c, i) => $"{i}: {c}")));
        output.WriteLine($"Matched-list component outcomes: {string.Join(", ", runner.Reasons.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}: {p.Value}"))}");
    }
}
