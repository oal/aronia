using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Search;
using Aronia.Storage;
using Aronia.TestStorage;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// entries.find's <c>q</c> on either storage: a page of 50 among <c>ARONIA_PERF_ENTRIES</c> articles (default 2 000), one in
/// <c>ARONIA_PERF_DRAFTED</c> (default 3) with a shared draft, for words that match much, little and nothing. 500 are made through the API and indexed, and their rows are
/// copied under other ids until there are enough. Each search is timed at the store in turn with the same one of titles alone, in one piece (what
/// <c>q</c> was before), so that what else the machine does slows both. Runs only with <c>ARONIA_PERF=1</c>.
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
        var drafted = int.Parse(Environment.GetEnvironmentVariable("ARONIA_PERF_DRAFTED") ?? "3", CultureInfo.InvariantCulture);
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        await Parallel.ForAsync(0, Made, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = Ct }, async (i, _) =>
        {
            var place = i % 100 == 7 ? "lighthouse" : "harbour";
            var article = Entries.Article($"story-{i}", $"The forgotten story {i} of {place} keepers", author, parent: root);
            article["fields"]!["summary"] = "A common summary" + (i % 100 == 9 ? " by Quincy" : "") + string.Concat(Enumerable.Range(0, 60).Select(w => $" word{(i * 31 + w * w * 7) % 3000}"));
            var id = await Entries.CreateAndPublishAsync(host, article);
            if (i % drafted == 0)
            {
                (await Cs.PatchAsync(host, id, null, new JsonObject { ["heading"] = $"The rewritten story {i} of {place} keepers" }, "en")).Expect(HttpStatusCode.OK);
            }
        });
        await host.Services.GetRequiredService<SearchIndexer>().RebuildAsync(Ct);
        await host.Services.GetRequiredService<SearchIndexer>().RunAsync(Ct);
        await CopyAsync(host, count / Made);
        var changeset = await Cs.CreateAsync(host, "Words");

        var report = new StringBuilder()
            .AppendLine(CultureInfo.InvariantCulture, $"{(SqliteTestStorage.Selected ? "SQLite" : "Postgres")}, {count:N0} articles, one in {drafted} drafted: ms (rows), titles alone → with words")
            .AppendLine("| Search | newest first | last edit | title | last edit, in a changeset |").AppendLine("|---|---|---|---|---|");
        foreach (var (kind, q) in new[]
        {
            ("much, in titles", "story"), ("much, in texts", "common"), ("little, in titles", "lighthouse"), ("little, in texts", "quincy"),
            ("two words", "keepers lighthouse"), ("part of a word", "lighth"), ("none", "zeppelin"),
        })
        {
            var line = new StringBuilder($"| {kind} |");
            foreach (var (sort, layer) in new (string, Guid?)[] { (EntrySorts.CreatedAt, null), (EntrySorts.UpdatedAt, null), (EntrySorts.Title, null), (EntrySorts.UpdatedAt, Guid.Parse(changeset)) })
            {
                line.Append(' ').Append(await TimeAsync(host, q, sort, layer)).Append(" |");
            }
            report.AppendLine(line.ToString());
        }
        output.WriteLine(report.ToString());
        if (Environment.GetEnvironmentVariable("ARONIA_PERF_OUT") is { Length: > 0 } file)
        {
            await File.WriteAllTextAsync(file, report.ToString(), Ct);
        }
    }

    private static async Task<string> TimeAsync(AroniaTestHost host, string q, string sort, Guid? changeset)
    {
        var words = new EntryFindQuery(changeset, 51)
        {
            Types = ["article"],
            VariantTypes = ["article"],
            TitlePatterns = [.. q.Split(' ').OrderByDescending(w => w.Length).Select(w => $"%{w}%")],
            EveryPattern = true,
            Words = (q, ["en", "nb"]),
            Sort = sort,
            Descending = sort != EntrySorts.Title,
            DefaultLocales = new Dictionary<string, string> { ["main"] = "en", ["docs"] = "en" },
            SharedDefaultLocale = "en",
        };
        var queries = new[] { words with { Words = null, TitlePatterns = [$"%{q}%"] }, words };
        var times = new List<double>[] { [], [] };
        var rows = new int[2];
        var storage = host.Services.GetRequiredService<IStorage>();
        for (var run = 0; run < 13; run++)
        {
            for (var i = 0; i < 2; i++)
            {
                await using var session = await storage.BeginReadAsync(Ct);
                var started = Stopwatch.GetTimestamp();
                rows[i] = (await session.Content.FindEntriesAsync(queries[i], Ct)).Count;
                if (run >= 2)
                {
                    times[i].Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                }
            }
        }
        string Median(int i) => string.Create(CultureInfo.InvariantCulture, $"{times[i].Order().ElementAt(times[i].Count / 2):F0} ({Math.Min(rows[i], 50)})");
        return $"{Median(0)} → {Median(1)}";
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
