using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Operations.Entries;
using Aronia.Plans;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// What a plan check allocates goes by the size of the plan, whatever shape it has: names, nesting, keys and problems don't multiply each
/// other. Each shape is checked at a size and at four times that, by the bytes allocated for each byte of the plan.
/// </summary>
[Collection("PlanCheckAllocation")]
public sealed class PlanCheckInputCostTests
{
    private const string Namespace = "4b0d6f2e-8c3a-4e1f-9d7b-2a5c6e8f1b30";

    private static string Repeat(int count, Func<int, string> item) => string.Join(',', Enumerable.Range(0, count).Select(item));

    private static string Name(int length) => new('n', length);

    private static string Keys(int count) => "[" + Repeat(count, i => $$"""{"$key":"x{{i}}"}""") + "]";

    private static string Note(string fields) => $$"""{"create":"note","key":"a","fields":{ {{fields}} } }""";

    private static string Page(string fields) => $$"""{"create":"landingPage","key":"p","site":"main","fields":{"heading":"H","slug":"p","publishedOn":"2027-03-01",{{fields}} } }""";

    private static string Nested(int depth, string name, string inner)
    {
        var text = new StringBuilder();
        for (var i = 0; i < depth; i++)
        {
            text.Append("{\"").Append(name).Append("\":");
        }
        return text.Append(inner).Append('}', depth).ToString();
    }

    private static readonly string Sha = new('a', 64);

    /// <summary>Plans whose parts grow with <c>n</c>, all of them.</summary>
    private static readonly Dictionary<string, Func<int, string>> Shapes = new(StringComparer.Ordinal)
    {
        // What an ordinary plan of small values costs, to hold the rest against.
        ["ordinary"] = n => Repeat(n / 4, i => $$"""{"create":"note","key":"k{{i}}","locale":"en","fields":{"heading":"Heading {{i}}","summary":"Text"} }"""),
        ["long unknown field over keys"] = n => Note($"\"heading\":\"H\",\"{Name(16 * n)}\":{Keys(n)}"),
        ["long name in a known field over keys"] = n => Note($"\"heading\":{{\"{Name(16 * n)}\":{Keys(n)}}}"),
        ["long name in a JSON field over keys"] = n => Page($"\"extra\":{{\"{Name(16 * n)}\":{Keys(n)}}}"),
        ["long name in a set without a type"] = n => $$"""{"set":{"$key":"none"},"fields":{"{{Name(16 * n)}}":{{Keys(n)}} } }""",
        ["long name over broken assets"] = n => Page($"\"extra\":{{\"{Name(16 * n)}\":[{Repeat(n, _ => """{"$asset":1}""")}]}}"),
        ["long name over assets with problems"] = n => Page($"\"extra\":{{\"{Name(16 * n)}\":[{Repeat(n / 8, i => $$"""{"$asset":"{{i:x64}}","type":"image","nope":1}""")}]}}"),
        ["long name over assets with references"] = n => Page($"\"extra\":{{\"{Name(16 * n)}\":[{Repeat(n / 8, i => $$"""{"$asset":"{{i:x64}}","type":"image","tags":[{"$key":"t{{i}}"}]}""")}]}}"),
        ["deep long names over keys"] = n => Page($"\"extra\":{Nested(40, Name(n / 2), Keys(n))}"),
        ["deep long names over broken assets"] = n => Page($"\"extra\":{Nested(40, Name(n / 2), "[" + Repeat(n, _ => """{"$asset":1}""") + "]")}"),
        ["nested assets"] = n => Page($"\"extra\":{Nested(1, "a", string.Concat(Enumerable.Repeat($"{{\"$asset\":\"{Sha}\",\"type\":\"image\",\"alt\":", 25)) + $"\"{Name(16 * n)}\"" + new string('}', 25))}"),
        ["a slash per character"] = n => Note($"\"heading\":\"H\",\"{new string('/', 16 * n)}\":{Keys(n)}"),
        ["many unknown fields"] = n => Note($"\"heading\":\"H\",{Repeat(n, i => $"\"u{i}\":1")}"),
        ["many list values with problems"] = n => Page($"\"keywords\":[{Repeat(n, _ => "\"\"")}],\"scores\":[{Repeat(n, _ => "99")}]"),
        ["many components with problems"] = n => Note($"\"heading\":\"H\",\"sections\":[{Repeat(n / 4, i => $$"""{"type":"hero","key":"h{{i}}"}""")}]"),
        ["many properties of a target"] = n => $$"""{"set":{"$key":"none",{{Repeat(n, i => $"\"u{i}\":1")}} },"fields":{"heading":"H"} }""",
        ["many steps with problems"] = n => Repeat(n / 4, i => $$"""{"create":"nope","key":"k{{i}}"}"""),
        ["one long key in many problems"] = n => $$"""{"create":"tag","key":"{{Name(16 * n)}}","fields":{"label":"T"} },"""
            + Repeat(n / 16, i => $$"""{"create":"article","site":"main","fields":{"slug":"s{{i}}","heading":"H","publishedOn":"2027-03-01","author":"{{DeterministicId.Create(new Guid(Namespace), Name(16 * n))}}"} }"""),
        ["many key links"] = n => Page($"\"body\":{{\"$markdown\":\"{string.Join(' ', Enumerable.Range(0, n).Select(i => $"[a](aronia:$x{i})"))}\"}}"),
    };

    /// <summary>The most bytes a plan of any shape allocates for each of its own: an ordinary one takes about 350, one of nothing but keys about 1 000.</summary>
    private const int MaxBytesPerByte = 1_500;

    /// <summary>The most characters the places and messages of an answer have together: a hundred problems 40 names deep have 800 000.</summary>
    private const int MaxAnswer = 1_000_000;

    private static PlanDocument Plan(string steps) =>
        JsonSerializer.Deserialize<PlanDocument>($$"""{"version":1,"namespace":"{{Namespace}}","steps":[{{steps}}]}""", Aronia.Json.AroniaJson.Options)!;

    /// <summary>The bytes that running an operation over a plan allocates for each byte of the plan.</summary>
    private static async Task<long> BytesPerByteAsync(string steps, Func<PlanDocument, Task> run)
    {
        var plan = Plan(steps);
        var before = GC.GetTotalAllocatedBytes(precise: true);
        await run(plan);
        return (GC.GetTotalAllocatedBytes(precise: true) - before) / steps.Length;
    }

    /// <summary>Measures at a size and at four times it (after a small run, for what is made once), and says what is wrong with either.</summary>
    private static async Task<string?> GrowthAsync(string name, Func<int, string> shape, Func<PlanDocument, Task> run)
    {
        await run(Plan(shape(100)));
        var small = await BytesPerByteAsync(shape(1_000), run);
        var large = await BytesPerByteAsync(shape(4_000), run);
        return large > MaxBytesPerByte || large > small * 3 / 2 + 50 ? $"{name}: {small} bytes for each byte of the plan, then {large} for four times the plan" : null;
    }

    [Fact]
    [Trait("Timing", "true")]
    public async Task A_check_allocates_by_the_size_of_the_plan_whatever_its_shape()
    {
        await using var host = await Hosts.StartAsync();
        var wrong = new List<string>();
        foreach (var (name, shape) in Shapes)
        {
            var answer = 0;
            var growth = await GrowthAsync(name, shape, async plan =>
            {
                var result = await host.ExecuteAsync(new CheckPlan { Plan = plan });
                answer = result.Problems.Sum(p => p.Path.Length + p.Message.Length) + result.UnresolvedKeys.Sum(k => k.Path.Length + k.Key.Length);
            });
            if (growth is not null)
            {
                wrong.Add(growth);
            }
            if (answer > MaxAnswer)
            {
                wrong.Add($"{name}: an answer of {answer} characters");
            }
        }
        Assert.True(wrong.Count == 0, string.Join('\n', wrong));
    }

    [Fact]
    [Trait("Timing", "true")]
    public async Task Applying_names_a_step_in_its_warnings_at_no_more_than_the_plans_size()
    {
        await using var host = await Hosts.StartAsync();
        foreach (var size in new[] { 100, 1_000, 4_000 })
        {
            await host.ExecuteAsync(new CreateEntry { Type = "note", Id = DeterministicId.Create(new Guid(Namespace), Name(16 * size)), Fields = new JsonObject { ["heading"] = "H" } });
        }
        var growth = await GrowthAsync("long target over many warnings",
            n => $$"""{"set":{"$key":"{{Name(16 * n)}}"},"fields":{"sections":[{{Repeat(n / 4, i => $$"""{"type":"hero","key":"h{{i}}"}""")}}]} }""",
            async plan =>
            {
                var result = await host.ExecuteAsync(new ApplyPlan { Plan = plan }, dryRun: true);
                Assert.NotEmpty(result.Warnings);
                Assert.All(result.Warnings, w => Assert.InRange(w.Message.Length, 1, 1_000));
            });
        Assert.True(growth is null, growth);
    }
}
