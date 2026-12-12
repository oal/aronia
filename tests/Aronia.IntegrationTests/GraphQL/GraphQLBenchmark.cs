using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Aronia.GraphQL;

namespace Aronia.IntegrationTests.GraphQL;

/// <summary>
/// What GraphQL costs on top of REST for the sample ArticlePage query (docs/perf/m9-graphql.md): the same resolve run in
/// process through the query engine with REST's select, and through the GraphQL executor (parse, validate, compile, the
/// engine, projection), plus parse and validate alone and compile alone (no database). Runs only with ARONIA_PERF=1;
/// ARONIA_PERF_SAMPLES sets the samples (default 2000).
/// </summary>
public sealed class GraphQLBenchmark(ITestOutputHelper output)
{
    private static bool Enabled => Environment.GetEnvironmentVariable("ARONIA_PERF") == "1";

    private static int Samples => int.TryParse(Environment.GetEnvironmentVariable("ARONIA_PERF_SAMPLES"), out var n) ? n : 2000;

    [Fact]
    public async Task GraphQL_overhead_over_REST()
    {
        Assert.SkipUnless(Enabled, "Set ARONIA_PERF=1 to run the GraphQL benchmark (docs/perf/m9-graphql.md).");
        var ct = TestContext.Current.CancellationToken;
        await using var host = await SampleContent.StartAsync();
        var gql = new GraphQLHarness(host);
        var executor = gql.Executor;
        var variables = new JsonObject { ["path"] = "/journal/2027/layering-for-autumn-hikes" };
        var request = new GraphQLRequest(GraphQLSpikeTests.ArticlePage, null, variables);
        var now = host.Clock.GetUtcNow();

        async Task<double[]> MeasureAsync(Func<Task> run)
        {
            for (var i = 0; i < Math.Min(200, Samples); i++)
            {
                await run();
            }
            var times = new double[Samples];
            for (var i = 0; i < Samples; i++)
            {
                var watch = Stopwatch.StartNew();
                await run();
                times[i] = watch.Elapsed.TotalMicroseconds;
            }
            Array.Sort(times);
            return times;
        }

        var rest = await MeasureAsync(async () => await gql.Engine.ResolveAsync(gql.Scope(), "/journal/2027/layering-for-autumn-hikes", GraphQLSpikeTests.ArticlePageSelect, now, ct));
        var graphql = await MeasureAsync(async () => await executor.ExecuteAsync(request, _ => ValueTask.FromResult(gql.Scope()), ct));
        var validate = await MeasureAsync(() => { executor.ParseAndValidate(GraphQLSpikeTests.ArticlePage); return Task.CompletedTask; });
        var compile = await MeasureAsync(() => { executor.Compile(request); return Task.CompletedTask; });
        var schemaWatch = Stopwatch.StartNew();
        var schema = GraphQLSchema.From(gql.Engine.Schema);
        var schemaTime = schemaWatch.Elapsed.TotalMilliseconds;

        static string Row(string name, double[] t) => string.Create(CultureInfo.InvariantCulture,
            $"| {name} | {t[t.Length / 2]:0} | {t[(int)(t.Length * 0.95)]:0} | {t[(int)(t.Length * 0.99)]:0} |");
        var report = new StringBuilder()
            .AppendLine(CultureInfo.InvariantCulture, $"{Samples} samples each, in process, µs (p50 | p95 | p99):")
            .AppendLine()
            .AppendLine("| Path | p50 | p95 | p99 |")
            .AppendLine("|---|---|---|---|")
            .AppendLine(Row("REST: engine resolve with select", rest))
            .AppendLine(Row("GraphQL: executor end to end", graphql))
            .AppendLine(Row("GraphQL: parse + validate only", validate))
            .AppendLine(Row("GraphQL: parse + validate + compile", compile))
            .AppendLine()
            .AppendLine(CultureInfo.InvariantCulture, $"Schema generation and SDL parse (once per schema): {schemaTime:0.0} ms; SDL {schema.Sdl.Length} characters.")
            .ToString();
        output.WriteLine(report);
        if (Environment.GetEnvironmentVariable("ARONIA_PERF_OUT") is { Length: > 0 } file)
        {
            await File.WriteAllTextAsync(file, report, ct);
        }
    }
}
