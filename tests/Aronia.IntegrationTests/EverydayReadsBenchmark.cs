using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Aronia.Reading;
using Aronia.Search;
using Aronia.Testing;
using Aronia.TestModel;
using Microsoft.Extensions.DependencyInjection;

namespace Aronia.IntegrationTests;

/// <summary>
/// Everyday Query API reads on an ordinary test-model content set (docs/perf/typed-reads.md): whole and selected listings
/// of small/medium articles, typed and GraphQL projections, a resolved page with an expanded reference, a preview stack,
/// and search with a snippet. Reports median allocated bytes and elapsed time over <c>ARONIA_PERF_RUNS</c> (default 5)
/// runs after two warm-ups. Runs only with <c>ARONIA_PERF=1</c>.
/// </summary>
public sealed class EverydayReadsBenchmark(ITestOutputHelper output)
{
    private static bool Enabled => Environment.GetEnvironmentVariable("ARONIA_PERF") == "1";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Representative_reads_report_allocations_before_and_after_the_storage_cut()
    {
        Assert.SkipUnless(Enabled, "Set ARONIA_PERF=1 to run the everyday reads benchmark (docs/perf/typed-reads.md).");
        var runs = int.TryParse(Environment.GetEnvironmentVariable("ARONIA_PERF_RUNS"), out var r) && r > 0 ? r : 5;
        var count = int.TryParse(Environment.GetEnvironmentVariable("ARONIA_PERF_ENTRIES"), out var n) && n > 0 ? n : 40;
        await using var host = await Hosts.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari Nordmann", "Writes about walks and maps."));
        var root = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Home", author));
        var markdown = string.Join("\n\n", Enumerable.Range(0, 24).Select(i => new string((char)('a' + i % 26), 72)));
        var articles = new List<string>();
        for (var i = 0; i < count; i++)
        {
            var summary = i == 0 ? "zebralookup ordinary summary" : $"Short summary {i} for an ordinary article.";
            articles.Add(await Entries.CreateAndPublishAsync(host, Entries.Article($"bench-{i}", $"Bench article {i}", author, parent: root, extra: new JsonObject
            {
                ["summary"] = summary,
                ["body"] = new JsonObject { ["$markdown"] = i == 0 ? $"## A section\n\nzebralookup {markdown}" : markdown },
            })));
        }
        await host.Services.GetRequiredService<SearchIndexer>().RunAsync(Ct);
        var changeset = await Cs.CreateAsync(host, "Benchmark edits");
        for (var i = 1; i <= Math.Min(8, articles.Count - 1); i++)
        {
            (await Cs.PatchAsync(host, articles[i], changeset, new JsonObject { ["heading"] = $"Bench article {i} edited" })).Expect(System.Net.HttpStatusCode.OK);
        }
        var token = await PreviewTests.PreviewTokenAsync(host, "docs", shared: false, changeset);
        var readers = host.Services.GetRequiredService<SiteReaders>();
        async Task<SiteReader> OpenAsync() => await readers.OpenAsync(new ReadRequest { Site = "docs", Locale = "en" }, cancellationToken: Ct);

        const string selectedList = "entries?site=docs&type=article&limit=50&select=heading,summary";
        var graphql = new JsonObject
        {
            ["query"] = $$"""{ articles(site: "docs", first: 50) { nodes { id heading summary } } }""",
        };
        var reads = new (string Name, Func<Task<object?>> Read)[]
        {
            ("REST listing, whole (`entries?type=article&limit=50`)", async () =>
                (await host.Query.GetJson("entries?site=docs&type=article&limit=50")).Expect(System.Net.HttpStatusCode.OK).Json),
            ("REST listing, select (`select=heading,summary`)", async () =>
                (await host.Query.GetJson(selectedList)).Expect(System.Net.HttpStatusCode.OK).Json),
            ("REST mixed listing, whole (`entries&limit=50`)", async () =>
                (await host.Query.GetJson("entries?site=docs&limit=50")).Expect(System.Net.HttpStatusCode.OK).Json),
            ("REST mixed listing, select (`select=heading,summary`)", async () =>
                (await host.Query.GetJson("entries?site=docs&limit=50&select=heading,summary")).Expect(System.Net.HttpStatusCode.OK).Json),
            ("Typed listing, whole (`Query<Article>().Take(50)`)", async () =>
            {
                var site = await OpenAsync();
                return await site.Query<Article>().Take(50).ToListAsync(Ct);
            }),
            ("Typed listing, select (`Select(a => new { a.Heading, a.Summary })`)", async () =>
            {
                var site = await OpenAsync();
                return await site.Query<Article>().Select(a => new { a.Heading, a.Summary }).Take(50).ToListAsync(Ct);
            }),
            ("GraphQL listing, select (`articles { nodes { heading summary } }`)", async () =>
                (await host.Query.PostJson("graphql", graphql)).Expect(System.Net.HttpStatusCode.OK).Json),
            ("REST resolve, select with expanded `author{name,bio}`", async () =>
                (await host.Query.GetJson("sites/docs/resolve?path=/en/bench-0&select=heading,summary,author{name,bio}")).Expect(System.Net.HttpStatusCode.OK).Json),
            ("REST preview stack listing, select (`select=heading,summary`)", async () =>
                (await host.Query.GetJson(selectedList, PreviewTests.With(token))).Expect(System.Net.HttpStatusCode.OK).Json),
            ("REST search, select + snippet (`q=zebralookup&snippet=true`)", async () =>
                (await host.Query.GetJson("search?site=docs&q=zebralookup&select=heading,summary&snippet=true")).Expect(System.Net.HttpStatusCode.OK).Json),
        };

        var report = new StringBuilder();
        report.AppendLine(CultureInfo.InvariantCulture, $"Everyday reads on {count} articles with {markdown.Length:N0}-char markdown bodies ({runs} runs, median):");
        report.AppendLine();
        report.AppendLine("| Read | Allocated (MB) | Time (ms) |");
        report.AppendLine("|---|---|---|");
        foreach (var (name, read) in reads)
        {
            var (allocated, milliseconds) = await MeasureAsync(read, runs);
            report.AppendLine(CultureInfo.InvariantCulture, $"| {name} | {allocated:F1} | {milliseconds:F1} |");
        }
        output.WriteLine(report.ToString());
        if (Environment.GetEnvironmentVariable("ARONIA_PERF_OUT") is { Length: > 0 } file)
        {
            await File.AppendAllTextAsync(file, report.ToString(), Ct);
        }
    }

    private static async Task<(double AllocatedMb, double Milliseconds)> MeasureAsync(Func<Task<object?>> read, int runs)
    {
        for (var i = 0; i < 2; i++)
        {
            _ = await read();
        }
        var allocations = new List<double>();
        var times = new List<double>();
        for (var i = 0; i < runs; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            var before = GC.GetTotalAllocatedBytes(precise: true);
            var started = Stopwatch.GetTimestamp();
            _ = await read();
            var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
            allocations.Add(allocated / 1048576.0);
            times.Add(elapsed);
        }
        allocations.Sort();
        times.Sort();
        return (allocations[allocations.Count / 2], times[times.Count / 2]);
    }
}
