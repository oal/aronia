using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>
/// What a version overlay (M24-B, ADR 0037, docs/perf/m24-overlay.md) costs: a changeset that edited N pages (ARONIA_PERF_OVERLAID,
/// default 1,50,500), published over a site of ARONIA_PERF_OVERLAY_SITE seeded pages (default 20000; none on SQLite, which the seed
/// doesn't write), then the time to make a preview token for each side (which builds and stores the overlay) and the median of
/// reads published, through an ordinary stack (the shared drafts, for reference), before and after. Runs only with ARONIA_PERF=1.
/// </summary>
public sealed class VersionOverlayBenchmark(ITestOutputHelper output)
{
    [Fact]
    public async Task Version_overlay_cost_by_size()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("ARONIA_PERF") == "1", "Set ARONIA_PERF=1 to run the version overlay benchmark (docs/perf/m24-overlay.md).");
        var ct = TestContext.Current.CancellationToken;
        var sizes = (Environment.GetEnvironmentVariable("ARONIA_PERF_OVERLAID") ?? "1,50,500").Split(',').Select(n => int.Parse(n, CultureInfo.InvariantCulture)).ToList();
        var site = SqliteTestStorage.Selected ? 0 : int.TryParse(Environment.GetEnvironmentVariable("ARONIA_PERF_OVERLAY_SITE"), out var s) ? s : 20_000;
        var report = new StringBuilder();
        report.Append(CultureInfo.InvariantCulture, $"{(SqliteTestStorage.Selected ? "SQLite" : "Postgres")}, {site} seeded pages; medians in ms.\n\n");
        report.Append("| overlaid entries | token (build) before | token (build) after | read | published | shared drafts (a stack, for reference) | before | after |\n|---|---|---|---|---|---|---|---|\n");
        foreach (var size in sizes)
        {
            await using var host = await Hosts.StartAsync();
            var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
            if (site > 0)
            {
                await LatencyBenchmark.SeedAsync(host, Guid.Parse(root), site, 100, ct);
                await LatencyBenchmark.ExecuteAsync(host, "ANALYZE", ct);
            }
            var pages = new List<string>();
            for (var i = 0; i < size; i++)
            {
                pages.Add(await Entries.CreateAndPublishAsync(host, Entries.LandingPage($"c-{i}", $"Compared {i}", site: "main", parent: root,
                    extra: new JsonObject { ["readingMinutes"] = i % 60, ["summary"] = $"Before {i}" })));
            }
            host.Clock.Advance(TimeSpan.FromMinutes(5));
            var changeset = await Cs.CreateAsync(host, "Compared");
            foreach (var id in pages)
            {
                (await Cs.PatchAsync(host, id, changeset, new JsonObject { ["heading"] = "Edited", ["summary"] = "After" })).Expect(HttpStatusCode.OK);
            }
            (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
            host.Clock.Advance(TimeSpan.FromMinutes(5));

            async Task<(string Token, double Ms)> TokenAsync(string side)
            {
                // The median of five builds: every token builds the overlay again.
                var times = new List<double>();
                string token = "";
                for (var i = 0; i < 5; i++)
                {
                    var started = Stopwatch.GetTimestamp();
                    token = await VersionOverlayTests.TokenAsync(host, changeset, side, "main");
                    times.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                }
                return (token, times.Order().ElementAt(2));
            }
            var (before, beforeMs) = await TokenAsync("before");
            var (after, afterMs) = await TokenAsync("after");
            // An ordinary preview stack over the same site, with one shared draft: what reading through a preview costs anyway.
            (await Cs.PatchAsync(host, pages[^1], null, new JsonObject { ["summary"] = "Drafted" })).Expect(HttpStatusCode.OK);
            var stack = await PreviewTests.PreviewTokenAsync(host, "main", shared: true);
            async Task<string> MedianAsync(string url, string? bearer)
            {
                var times = new List<double>();
                for (var i = 0; i < 24; i++)
                {
                    var started = Stopwatch.GetTimestamp();
                    (await host.Query.GetJson(url, bearer is null ? null : PreviewTests.With(bearer))).Expect(HttpStatusCode.OK);
                    times.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                }
                return times.Skip(3).Order().ElementAt(10).ToString("F1", CultureInfo.InvariantCulture);
            }
            var reads = new[]
            {
                ("resolve an overlaid page", "sites/main/resolve?path=/c-0&select=heading,summary"),
                ("resolve /", "sites/main/resolve?path=/"),
                ("listing: newest 20", "entries?site=main&type=landingPage&limit=20&select=heading"),
                ("listing: filtered and sorted", "entries?site=main&type=landingPage&where[readingMinutes][gte]=30&sort=readingMinutes&limit=20&select=heading"),
                ("tree: root, depth 1, 50", "sites/main/tree?depth=1&limit=50&select=heading"),
            };
            var first = true;
            foreach (var (name, url) in reads)
            {
                var built = first ? $"{beforeMs:F1} | {afterMs:F1}" : " | ";
                first = false;
                report.Append(CultureInfo.InvariantCulture, $"| {size} | {built} | {name} | {await MedianAsync(url, null)} | {await MedianAsync(url, stack)} | {await MedianAsync(url, before)} | {await MedianAsync(url, after)} |\n");
                if (Environment.GetEnvironmentVariable("ARONIA_PERF_OUT") is { Length: > 0 } progress)
                {
                    await File.WriteAllTextAsync(progress, report.ToString(), ct);
                }
            }
        }
        output.WriteLine(report.ToString());
        if (Environment.GetEnvironmentVariable("ARONIA_PERF_OUT") is { Length: > 0 } file)
        {
            await File.WriteAllTextAsync(file, report.ToString(), ct);
        }
    }
}
