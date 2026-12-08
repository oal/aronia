using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Example.Model;
using Aronia.Content;
using Aronia.Operations.Changesets;
using Aronia.Operations.Entries;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// The publish and startup bars of docs/spec/01-vision-scope.md#quality-bars, measured for v1 (docs/perf/v1.md): a
/// changeset of 500 changes publishing (edits of published pages, and pages created in it), and the sample host's
/// startup to ready (the schema check included) as a process of its own against a database whose schema is current.
/// Runs only with ARONIA_PERF=1; ARONIA_PERF_OUT appends the results to a file.
/// </summary>
public sealed class QualityBarBenchmark(ITestOutputHelper output)
{
    private static bool Enabled => Environment.GetEnvironmentVariable("ARONIA_PERF") == "1";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task ReportAsync(string text)
    {
        output.WriteLine(text);
        if (Environment.GetEnvironmentVariable("ARONIA_PERF_OUT") is { Length: > 0 } file)
        {
            await File.AppendAllTextAsync(file, text + "\n", Ct);
        }
    }

    private static double Median(List<double> values) => values.Order().ElementAt(values.Count / 2);

    /// <summary>How many times each changeset is published (ARONIA_PERF_RUNS, default 5).</summary>
    private static int Runs => int.TryParse(Environment.GetEnvironmentVariable("ARONIA_PERF_RUNS"), out var runs) && runs > 0 ? runs : 5;

    [Fact]
    public async Task A_changeset_of_500_changes_publishes()
    {
        Assert.SkipUnless(Enabled, "Set ARONIA_PERF=1 to run the quality bar benchmarks (docs/perf/v1.md).");
        const int Changes = 500;
        await using var host = await Hosts.StartAsync();
        var root = Guid.Parse(await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main")));
        var pages = new List<Guid>();
        for (var i = 0; i < Changes; i++)
        {
            pages.Add(Guid.Parse(await Entries.CreateAndPublishAsync(host, Entries.LandingPage($"p-{i}", $"Page {i}", site: "main", parent: root.ToString(),
                extra: new JsonObject { ["summary"] = $"Page {i}", ["readingMinutes"] = i % 60 }))));
        }
        var report = new StringBuilder("| changeset (500 changes) | run | publish (ms, executor) |\n|---|---|---|\n");
        var edits = new List<double>();
        var creates = new List<double>();
        for (var run = 1; run <= Runs; run++)
        {
            // 500 edits of published pages (heading and summary), one changeset.
            var edit = await host.ExecuteAsync(new CreateChangeset { Title = $"Edits {run}" });
            foreach (var page in pages)
            {
                await host.ExecuteAsync(new UpdateEntry { Entry = page, Changeset = edit.Id, Set = new JsonObject { ["heading"] = $"Edited {run}", ["summary"] = $"Run {run}" } });
            }
            var started = Stopwatch.GetTimestamp();
            await host.ExecuteAsync(new PublishChangeset { Changeset = edit.Id });
            edits.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            report.Append(CultureInfo.InvariantCulture, $"| 500 edits of published pages | {run} | {edits[^1]:F0} |\n");

            // 500 pages created in a changeset under the root (routes, the tree, documents for each).
            var create = await host.ExecuteAsync(new CreateChangeset { Title = $"Creates {run}" });
            for (var i = 0; i < Changes; i++)
            {
                await host.ExecuteAsync(new CreateEntry
                {
                    Type = "landingPage", Site = "main", Parent = new EntryRef(root), Changeset = create.Id,
                    Fields = new JsonObject { ["slug"] = $"new-{run}-{i}", ["heading"] = $"New {i}", ["summary"] = "Created in a changeset", ["publishedOn"] = "2027-03-01" },
                });
            }
            started = Stopwatch.GetTimestamp();
            await host.ExecuteAsync(new PublishChangeset { Changeset = create.Id });
            creates.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            report.Append(CultureInfo.InvariantCulture, $"| 500 pages created in it | {run} | {creates[^1]:F0} |\n");
        }
        Assert.Equal(Changes, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.published_documents WHERE doc->'fields'->>'heading' = $1", $"Edited {Runs}"));
        report.Append(CultureInfo.InvariantCulture,
            $"\nMedian: edits {Median(edits):F0} ms ({edits.Min():F0}–{edits.Max():F0}), creates {Median(creates):F0} ms ({creates.Min():F0}–{creates.Max():F0}) (bar: under 2000 ms).\n");
        await ReportAsync(report.ToString());
    }

    [Fact]
    public async Task The_sample_host_starts_to_ready()
    {
        Assert.SkipUnless(Enabled, "Set ARONIA_PERF=1 to run the quality bar benchmarks (docs/perf/v1.md).");
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Aronia.slnx")))
        {
            root = root.Parent;
        }
        var dll = Path.Combine(root!.FullName, "samples", "Example.Cms", "bin", "Debug", "net10.0", "Example.Cms.dll");
        Assert.SkipUnless(File.Exists(dll), $"Build the sample host first ({dll}).");
        // A database with the sample's schema applied (the host below finds it current: the typical start).
        await using var host = await AroniaTestHost.StartAsync<ExampleModel>(cms => cms.AddSite<MainSite>());
        var report = new StringBuilder("| start | to /health/ready (ms) |\n|---|---|\n");
        var times = new List<double>();
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        for (var run = 1; run <= 6; run++)
        {
            var port = FreePort();
            var start = new ProcessStartInfo("dotnet", [dll, "--urls", $"http://127.0.0.1:{port}"])
            {
                WorkingDirectory = Path.GetDirectoryName(dll)!,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            start.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
            start.Environment["ConnectionStrings__aronia"] = host.ConnectionString;
            start.Environment["Blobs__Root"] = Path.Combine(Path.GetTempPath(), "aronia-test-blobs");
            start.Environment["Logging__LogLevel__Default"] = "Warning";
            var started = Stopwatch.GetTimestamp();
            using var process = Process.Start(start)!;
            _ = process.StandardOutput.ReadToEndAsync(Ct);
            _ = process.StandardError.ReadToEndAsync(Ct);
            try
            {
                var ready = false;
                while (!ready && Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(60))
                {
                    try
                    {
                        using var response = await http.GetAsync(new Uri($"http://127.0.0.1:{port}/health/ready"), Ct);
                        ready = response.StatusCode == HttpStatusCode.OK;
                    }
                    catch (HttpRequestException)
                    {
                    }
                    catch (TaskCanceledException) when (!Ct.IsCancellationRequested)
                    {
                    }
                    if (!ready)
                    {
                        await Task.Delay(10, Ct);
                    }
                }
                Assert.True(ready, "the sample host didn't become ready within a minute");
                var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                // The first start warms the disk cache and the template database; it is reported, not counted.
                if (run > 1)
                {
                    times.Add(elapsed);
                }
                report.Append(CultureInfo.InvariantCulture, $"| {(run == 1 ? "first (not counted)" : run.ToString(CultureInfo.InvariantCulture))} | {elapsed:F0} |\n");
            }
            finally
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(Ct);
            }
        }
        report.Append(CultureInfo.InvariantCulture, $"\nMedian {Median(times):F0} ms, slowest {times.Max():F0} ms (bar: under 2000 ms).\n");
        await ReportAsync(report.ToString());
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
