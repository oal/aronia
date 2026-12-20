using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Aronia.Reading;
using Aronia.Testing;
using Aronia.TestModel;
using Microsoft.Extensions.DependencyInjection;

namespace Aronia.IntegrationTests;

/// <summary>
/// A typed list of entries with large rich-text bodies (docs/perf/typed-reads.md): <c>ARONIA_PERF_ENTRIES</c> entries
/// (default 66), each with an ~11 KB rich-text body, read whole, projected to a summary with a typed selector, and read
/// through REST with <c>select=summary</c>. Reports median allocated bytes and elapsed time over
/// <c>ARONIA_PERF_RUNS</c> (default 5) runs after two warm-ups. Runs only with <c>ARONIA_PERF=1</c>.
/// </summary>
public sealed class TypedReadBenchmark(ITestOutputHelper output)
{
    private static bool Enabled => Environment.GetEnvironmentVariable("ARONIA_PERF") == "1";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_list_of_large_rich_text_entries_reads_only_what_it_asks_for()
    {
        Assert.SkipUnless(Enabled, "Set ARONIA_PERF=1 to run the typed read benchmark (docs/perf/typed-reads.md).");
        var count = int.TryParse(Environment.GetEnvironmentVariable("ARONIA_PERF_ENTRIES"), out var n) && n > 0 ? n : 66;
        var runs = int.TryParse(Environment.GetEnvironmentVariable("ARONIA_PERF_RUNS"), out var r) && r > 0 ? r : 5;
        await using var host = await Hosts.StartAsync();
        var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        // About 11 KB of rich text in 80 paragraphs (many nodes, as a page's body usually has).
        var markdown = string.Join("\n\n", Enumerable.Range(0, 96).Select(i => new string((char)('a' + i % 26), 55)));
        var firstPage = "";
        for (var i = 0; i < count; i++)
        {
            var id = await Entries.CreateAndPublishAsync(host, Entries.LandingPage($"p-{i}", $"Page {i}", site: "main", parent: root,
                extra: new JsonObject { ["summary"] = $"Summary {i}", ["body"] = new JsonObject { ["$markdown"] = markdown } }));
            if (i == 0)
            {
                firstPage = id;
            }
        }
        var readers = host.Services.GetRequiredService<SiteReaders>();
        async Task<SiteReader> OpenAsync() => await readers.OpenAsync(new ReadRequest { Site = "main", Locale = "en" }, cancellationToken: Ct);

        var whole = await MeasureAsync("whole", async () =>
        {
            var site = await OpenAsync();
            return await site.Query<LandingPage>().Take(500).ToListAsync(Ct);
        }, runs);
        var projected = await MeasureAsync("projected", async () =>
        {
            var site = await OpenAsync();
            return await site.Query<LandingPage>().Select(p => new { p.Summary }).Take(500).ToListAsync(Ct);
        }, runs);
        var rest = await MeasureAsync("rest", async () =>
            (await host.Query.GetJson("entries?site=main&type=landingPage&limit=500&select=summary")).Expect(System.Net.HttpStatusCode.OK), runs);

        var probe = await (await OpenAsync()).Query<LandingPage>().Where("id", Guid.Parse(firstPage)).ToListAsync(Ct);
        var bodyChars = probe[0].Document["fields"]!["body"]!.ToJsonString().Length;
        var report = new StringBuilder();
        report.AppendLine(CultureInfo.InvariantCulture,
            $"Typed reads on {count + 1} entries, {count} with a {bodyChars:N0}-char rich-text body JSON ({runs} runs, median):");
        report.AppendLine();
        report.AppendLine("| Read | Allocated (MB) | Time (ms) |");
        report.AppendLine("|---|---|---|");
        report.AppendLine(CultureInfo.InvariantCulture, $"| `Query<LandingPage>().Take(500)` (every field) | {whole.AllocatedMb:F1} | {whole.Milliseconds:F0} |");
        report.AppendLine(CultureInfo.InvariantCulture, $"| `.Select(p => new {{ p.Summary }}).Take(500)` | {projected.AllocatedMb:F1} | {projected.Milliseconds:F0} |");
        report.AppendLine(CultureInfo.InvariantCulture, $"| REST `select=summary` | {rest.AllocatedMb:F1} | {rest.Milliseconds:F0} |");
        output.WriteLine(report.ToString());
        if (Environment.GetEnvironmentVariable("ARONIA_PERF_OUT") is { Length: > 0 } file)
        {
            await File.AppendAllTextAsync(file, report.ToString(), Ct);
        }
    }

    private static async Task<(double AllocatedMb, double Milliseconds)> MeasureAsync(string name, Func<Task<object?>> read, int runs)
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
