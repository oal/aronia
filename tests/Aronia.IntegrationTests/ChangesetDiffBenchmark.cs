using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// What <c>changesets.diff</c> allocates for a changeset that changes one field of each of 50 articles with a long text, and one that changes
/// the text itself: the median of five runs after two that aren't counted. Runs only with <c>ARONIA_PERF=1</c>, alone (the count is the
/// process's); <c>ARONIA_PERF_OUT</c> names a file to add the numbers to.
/// </summary>
public sealed class ChangesetDiffBenchmark(ITestOutputHelper output)
{
    private const int Count = 50;

    [Fact]
    public async Task A_diff_of_fifty_articles_reports_what_it_allocates()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("ARONIA_PERF") == "1", "Set ARONIA_PERF=1 to run the changeset diff benchmark.");
        await using var host = await Hosts.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari Nordmann", "Writes about walks and maps."));
        var root = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Home", author));
        static JsonObject Text(char letter) => new() { ["$markdown"] = string.Join("\n\n", Enumerable.Range(0, 100).Select(_ => $"Some **bold {letter}** and " + new string(letter, 80))) };
        var articles = new List<string>();
        for (var i = 0; i < Count; i++)
        {
            articles.Add(await Entries.CreateAndPublishAsync(host, Entries.Article($"diff-{i}", $"Article {i}", author, parent: root, extra: new JsonObject { ["body"] = Text('a') })));
        }
        foreach (var (name, set) in new (string, Func<int, JsonObject>)[]
        {
            ("a heading", i => new JsonObject { ["heading"] = $"Article {i}, edited" }),
            ("the text", _ => new JsonObject { ["body"] = Text('b') }),
        })
        {
            var changeset = await Cs.CreateAsync(host, name);
            for (var i = 0; i < Count; i++)
            {
                (await Cs.PatchAsync(host, articles[i], changeset, set(i))).Expect(HttpStatusCode.OK);
            }
            var runs = new List<(long Allocated, double Milliseconds)>();
            for (var run = 0; run < 7; run++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                var before = GC.GetTotalAllocatedBytes(precise: true);
                var started = Stopwatch.GetTimestamp();
                var diff = (await host.Authoring.GetJson($"changesets/{changeset}/diff?limit={Count}")).Expect(HttpStatusCode.OK).Json;
                runs.Add((GC.GetTotalAllocatedBytes(precise: true) - before, Stopwatch.GetElapsedTime(started).TotalMilliseconds));
                Assert.Equal(Count, diff["entries"]!.AsArray().Count);
            }
            var counted = runs.Skip(2).ToList();
            var line = string.Create(CultureInfo.InvariantCulture,
                $"changesets.diff, {name} of {Count} articles: {counted.Select(r => r.Allocated).Order().ElementAt(2) / 1048576.0:F2} MB, {counted.Select(r => r.Milliseconds).Order().ElementAt(2):F1} ms");
            output.WriteLine(line);
            if (Environment.GetEnvironmentVariable("ARONIA_PERF_OUT") is { Length: > 0 } file)
            {
                await File.AppendAllTextAsync(file, line + "\n", TestContext.Current.CancellationToken);
            }
        }
    }
}
