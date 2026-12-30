using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Search;
using Aronia.TestStorage;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// entries.find's <c>q</c> on either storage: a page of 50 among <c>ARONIA_PERF_ENTRIES</c> articles (default 2 000), a third of them
/// with a shared draft, for words that match much, little and nothing. 500 are made through the API and indexed, and their rows are
/// copied under other ids until there are enough. Reports p50/p95 over HTTP in process. Runs only with <c>ARONIA_PERF=1</c>.
/// </summary>
public sealed class FindByWordsBenchmark(ITestOutputHelper output)
{
    private const int Made = 500;

    private static readonly string[] Tables = ["entries", "versions", "parts", "drafts", "published_documents", "draft_documents", "search_documents", "draft_search_documents", "entry_find_keys"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_page_found_by_words()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("ARONIA_PERF") == "1", "Set ARONIA_PERF=1 to measure entries.find with words.");
        var count = int.Parse(Environment.GetEnvironmentVariable("ARONIA_PERF_ENTRIES") ?? "2000", CultureInfo.InvariantCulture);
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        await Parallel.ForAsync(0, Made, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = Ct }, async (i, _) =>
        {
            var article = Entries.Article($"story-{i}", $"The forgotten story {i} of {(i % 100 == 7 ? "lighthouse" : "harbour")} keepers", author, parent: root);
            article["fields"]!["summary"] = "A common summary" + (i % 100 == 9 ? " by Quincy" : "") + string.Concat(Enumerable.Range(0, 60).Select(w => $" word{(i * 31 + w * w * 7) % 3000}"));
            var id = await Entries.CreateAndPublishAsync(host, article);
            if (i % 3 == 0)
            {
                (await Cs.PatchAsync(host, id, null, new JsonObject { ["heading"] = $"The rewritten story {i} of harbour keepers" }, "en")).Expect(HttpStatusCode.OK);
            }
        });
        await host.Services.GetRequiredService<SearchIndexer>().RebuildAsync(Ct);
        await host.Services.GetRequiredService<SearchIndexer>().RunAsync(Ct);
        await CopyAsync(host, count / Made);
        var changeset = await Cs.CreateAsync(host, "Words");

        var report = new StringBuilder().AppendLine(CultureInfo.InvariantCulture, $"{(SqliteTestStorage.Selected ? "SQLite" : "Postgres")}, {count:N0} articles, p50 / p95 in ms");
        foreach (var (kind, q) in new[]
        {
            ("no q", ""), ("much, in titles", "story"), ("much, in texts", "common"), ("little, in titles", "lighthouse"), ("little, in texts", "quincy"),
            ("two words", "keepers lighthouse"), ("part of a word", "lighth"), ("none", "zeppelin"),
        })
        {
            var line = new StringBuilder($"| {kind} |");
            foreach (var rest in new[] { "", "&sort=-updatedAt", "&sort=title", "&sort=-updatedAt&type=article", $"&sort=-updatedAt&type=article&changeset={changeset}" })
            {
                line.Append(' ').Append(await TimeAsync(host, $"entries?limit=50{(q.Length == 0 ? "" : "&q=" + Uri.EscapeDataString(q))}{rest}")).Append(" |");
            }
            report.AppendLine(line.ToString());
        }
        output.WriteLine(report.ToString());
        if (Environment.GetEnvironmentVariable("ARONIA_PERF_OUT") is { Length: > 0 } file)
        {
            await File.WriteAllTextAsync(file, report.ToString(), Ct);
        }
    }

    private static async Task<string> TimeAsync(AroniaTestHost host, string path)
    {
        var times = new List<double>();
        var found = 0;
        for (var run = 0; run < 14; run++)
        {
            var started = Stopwatch.GetTimestamp();
            var answer = (await host.Authoring.GetJson(path)).Expect(HttpStatusCode.OK);
            if (run >= 2)
            {
                times.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            }
            found = answer.Json["items"]!.AsArray().Count;
        }
        times.Sort();
        return string.Create(CultureInfo.InvariantCulture, $"{times[times.Count / 2]:F0} / {times[^1]:F0} ({found})");
    }

    /// <summary>Copies the rows of every UUID the clock made (they begin with 01) under ids that begin with 02, 03 and so on.</summary>
    private static async Task CopyAsync(AroniaTestHost host, int times)
    {
        await using var db = await TestDb.OpenAsync(host);
        await using (var transaction = await db.BeginAsync())
        {
            if (!db.IsSqlite)
            {
                // Parts and versions refer to each other.
                await db.ExecuteAsync("SET LOCAL session_replication_role = replica");
            }
            foreach (var table in Tables)
            {
                var columns = new List<string>();
                await using (var command = db.Command(db.Of(
                    $"SELECT column_name FROM information_schema.columns WHERE table_schema = 'aronia' AND table_name = '{table}' AND is_generated = 'NEVER'",
                    $"SELECT name FROM pragma_table_xinfo('{table}') WHERE hidden = 0{(table.EndsWith("search_documents", StringComparison.Ordinal) ? " AND name <> 'id'" : "")}")))
                await using (var reader = await command.ExecuteReaderAsync(Ct))
                {
                    while (await reader.ReadAsync(Ct))
                    {
                        columns.Add(reader.GetString(0));
                    }
                }
                string Value(string column, string prefix) => column is not ("id" or "entry_id" or "published_version_id") ? column
                    : db.IsSqlite ? $"'{prefix}' || substr({column}, 3)" : $"overlay({column}::text placing '{prefix}' from 1 for 2)::uuid";
                var key = table is "entries" ? "id" : "entry_id";
                var articles = db.IsSqlite ? "SELECT id FROM entries WHERE type = 'article' AND id LIKE '01%'" : "SELECT id FROM aronia.entries WHERE type = 'article' AND id::text LIKE '01%'";
                for (var copy = 2; copy <= times; copy++)
                {
                    var prefix = copy.ToString("x2", CultureInfo.InvariantCulture);
                    var into = db.IsSqlite ? table : "aronia." + table;
                    var copied = $"INSERT INTO {into} ({string.Join(", ", columns)}) SELECT {string.Join(", ", columns.Select(c => Value(c, prefix)))} FROM {into} WHERE {key} IN ({articles})";
                    await db.ExecuteAsync(db.Of(copied, copied));
                }
            }
            await transaction.CommitAsync(Ct);
        }
        await using var after = await TestDb.OpenAsync(host);
        foreach (var table in after.IsSqlite ? [] : Tables)
        {
            await after.ExecuteAsync($"VACUUM ANALYZE aronia.{table}");
        }
    }
}
