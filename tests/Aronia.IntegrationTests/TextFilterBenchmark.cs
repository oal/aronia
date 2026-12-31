using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Npgsql;
using Aronia.Testing;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>
/// <c>containsText</c> and <c>startsWith</c> read every entry of the type (no index yet). Seeded at
/// <c>ARONIA_PERF_TEXT_SIZES</c> entries (default 5000,20000,100000) of about 8 KB each on the storage this run uses,
/// through the Query API: filters matching nothing, one entry and every entry; a title sort with and without count;
/// new folded <c>startsWith</c> and the old exact statement. Reports the median of <c>ARONIA_PERF_SAMPLES</c> runs
/// (default 5, after one warm-up), in milliseconds. Runs only with <c>ARONIA_PERF=1</c>.
/// </summary>
public sealed class TextFilterBenchmark(ITestOutputHelper output)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static bool Enabled => Environment.GetEnvironmentVariable("ARONIA_PERF") == "1";

    private static int Samples => int.TryParse(Environment.GetEnvironmentVariable("ARONIA_PERF_SAMPLES"), out var n) && n > 0 ? n : 5;

    /// <summary>About 8 KB of hex (entropy like random), so Postgres keeps the document mostly out of line.</summary>
    private static readonly string Pad = string.Concat(Enumerable.Range(0, 125).Select(i => Convert.ToHexStringLower(SHA256.HashData(BitConverter.GetBytes(i)))));

    [Fact]
    public async Task Text_filters_at_size_on_this_storage()
    {
        Assert.SkipUnless(Enabled, "Set ARONIA_PERF=1 to measure containsText and startsWith.");
        var sizes = (Environment.GetEnvironmentVariable("ARONIA_PERF_TEXT_SIZES") ?? "5000,20000,100000")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(n => int.Parse(n, CultureInfo.InvariantCulture)).ToList();
        var storage = SqliteTestStorage.Selected ? "SQLite" : "Postgres";
        var report = new StringBuilder();
        report.AppendLine(CultureInfo.InvariantCulture, $"Text filters on {storage}, ~8 KB landing pages, median of {Samples} runs (ms):");
        report.AppendLine();
        report.AppendLine("| Entries | containsText none | rare | common | common + count | rare, sort title | rare, sort title + count | startsWith rare (folded) | startsWith common (folded) | startsWith rare (old statement) |");
        report.AppendLine("|---|---|---|---|---|---|---|---|---|---|");
        foreach (var size in sizes)
        {
            await using var host = await Hosts.StartAsync();
            var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
            var seeded = Stopwatch.StartNew();
            await SeedAsync(host, root, size);
            output.WriteLine($"Seeded {size:N0} entries of ~8 KB on {storage} in {seeded.Elapsed.TotalSeconds:F1} s");

            var rare = size / 2;
            string Where(string op, string asked) => $"entries?site=main&type=landingPage&limit=20&select=heading&where[summary][{op}]={Uri.EscapeDataString(asked)}";
            var scenarios = new (string Name, string Url)[]
            {
                ("nothing", Where("containsText", "nosuchword")),
                ("rare", Where("containsText", "rareword")),
                ("common", Where("containsText", "commonword")),
                ("common count", Where("containsText", "commonword") + "&count=exact"),
                ("title", Where("containsText", "rareword") + "&sort=title"),
                ("title count", Where("containsText", "rareword") + "&sort=title&count=exact"),
                ("starts rare", Where("startsWith", $"commonword page {rare}")),
                ("starts common", Where("startsWith", "COMMONWORD")),
            };
            var times = new List<string>();
            foreach (var (name, url) in scenarios)
            {
                times.Add(await MedianEngineAsync(host, url));
                output.WriteLine($"{size} {name}: {times[^1]} ms");
            }
            times.Add(await MedianOldStartsWithAsync(host, $"commonword page {rare}"));
            report.AppendLine($"| {size:N0} | {string.Join(" | ", times)} |");
            if (Environment.GetEnvironmentVariable("ARONIA_PERF_OUT") is { Length: > 0 } progress)
            {
                await File.WriteAllTextAsync(progress, report.ToString(), Ct);
            }
        }
        output.WriteLine(report.ToString());
        if (Environment.GetEnvironmentVariable("ARONIA_PERF_OUT") is { Length: > 0 } file)
        {
            await File.WriteAllTextAsync(file, report.ToString(), Ct);
        }
    }

    private static async Task<string> MedianEngineAsync(AroniaTestHost host, string url)
    {
        (await host.Query.GetJson(url)).Expect(HttpStatusCode.OK);
        var times = new List<double>();
        for (var i = 0; i < Samples; i++)
        {
            var started = Stopwatch.GetTimestamp();
            (await host.Query.GetJson(url)).Expect(HttpStatusCode.OK);
            times.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
        times.Sort();
        return times[times.Count / 2].ToString("F0", CultureInfo.InvariantCulture);
    }

    private static async Task<string> MedianOldStartsWithAsync(AroniaTestHost host, string prefix)
    {
        var times = new List<double>();
        for (var run = 0; run <= Samples; run++)
        {
            var started = Stopwatch.GetTimestamp();
            if (SqliteTestStorage.Selected)
            {
                await using var connection = new SqliteConnection(host.ConnectionString);
                await connection.OpenAsync(Ct);
                await using var command = connection.CreateCommand();
                command.CommandText =
                    "SELECT entry_id FROM published_documents d WHERE d.site_id = 'main' AND d.type = 'landingPage' AND d.locale = 'en' " +
                    "AND substr(d.doc ->> '$.fields.summary', 1, length($1)) = $1 ORDER BY d.published_at DESC, d.entry_id ASC LIMIT 20";
                command.Parameters.AddWithValue("$1", prefix);
                await using var reader = await command.ExecuteReaderAsync(Ct);
                while (await reader.ReadAsync(Ct))
                {
                }
            }
            else
            {
                await using var connection = new NpgsqlConnection(host.ConnectionString);
                await connection.OpenAsync(Ct);
                await using var command = new NpgsqlCommand(
                    """
                    SELECT entry_id FROM aronia.published_documents d
                    WHERE d.site_id = 'main' AND d.type = 'landingPage' AND d.locale = 'en'
                      AND starts_with(d.doc #>> '{fields,summary}', $1)
                    ORDER BY d.published_at DESC, d.entry_id ASC LIMIT 20
                    """, connection);
                command.Parameters.AddWithValue(prefix);
                await using var reader = await command.ExecuteReaderAsync(Ct);
                while (await reader.ReadAsync(Ct))
                {
                }
            }
            if (run > 0)
            {
                times.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            }
        }
        times.Sort();
        return times[times.Count / 2].ToString("F0", CultureInfo.InvariantCulture);
    }

    /// <summary>Writes <paramref name="count"/> landing pages with an ~8 KB summary straight into the read model.</summary>
    private static Task SeedAsync(AroniaTestHost host, string root, int count) =>
        SqliteTestStorage.Selected ? SeedSqliteAsync(host, root, count) : SeedPostgresAsync(host, root, count);

    private static async Task SeedPostgresAsync(AroniaTestHost host, string root, int count)
    {
        var rare = count / 2;
        await using var connection = new NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand($"""
            SET search_path = aronia;
            CREATE TEMP TABLE seed AS
                SELECT n, md5('text-filter-' || n)::uuid AS id, 'b' || lpad(n::text, 8, '0') AS key
                FROM generate_series(1, {count}) AS n;
            CREATE INDEX ON seed (n);
            INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by, revision)
                SELECT id, 'landingPage', 'main', 'active', now(), (SELECT created_by FROM entries WHERE id = '{root}'), 1 FROM seed;
            INSERT INTO published_documents (site_id, entry_id, locale, type, visibility, doc, schema_hash, published_at, etag, parent_id, sort_key, sort_keys)
                SELECT 'main', s.id, 'en', 'landingPage', 'public',
                    jsonb_build_object('id', s.id, 'type', 'landingPage', 'locale', 'en',
                        'sys', jsonb_build_object('site', 'main', 'version', s.id, 'status', 'published', 'title', 'Page ' || s.n, 'url', '/p/' || s.n,
                            'createdAt', '2027-01-01T00:00:00Z', 'updatedAt', '2027-01-01T00:00:00Z', 'publishedAt', '2027-01-01T00:00:00Z',
                            'firstPublishedAt', '2027-01-01T00:00:00Z', 'parent', '{root}'::uuid, 'requestedLocale', 'en'),
                        'fields', jsonb_build_object('slug', 'p' || s.n, 'heading', 'Page ' || s.n,
                            'summary', 'commonword page ' || s.n || CASE WHEN s.n = {rare} THEN ' rareword' ELSE '' END || ' ' || repeat('b', 120),
                            'tagline', @pad)),
                    (SELECT schema_hash FROM published_documents WHERE entry_id = '{root}' LIMIT 1),
                    '2027-01-01T00:00:00Z'::timestamptz, md5(s.id::text), '{root}'::uuid, s.key, jsonb_build_object('sys.title', s.key)
                FROM seed s;
            DROP TABLE seed;
            """, connection) { CommandTimeout = 1200 };
        command.Parameters.AddWithValue("pad", Pad);
        await command.ExecuteNonQueryAsync(Ct);
        foreach (var table in new[] { "published_documents", "entries" })
        {
            await using var analyze = new NpgsqlCommand($"VACUUM ANALYZE aronia.{table}", connection) { CommandTimeout = 1200 };
            await analyze.ExecuteNonQueryAsync(Ct);
        }
    }

    private static async Task SeedSqliteAsync(AroniaTestHost host, string root, int count)
    {
        var rare = count / 2;
        await using var connection = new SqliteConnection(host.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var transaction = connection.BeginTransaction();
        await using (var create = connection.CreateCommand())
        {
            create.Transaction = transaction;
            create.CommandText = "CREATE TEMP TABLE seed (n INTEGER PRIMARY KEY, id TEXT NOT NULL, key TEXT NOT NULL)";
            await create.ExecuteNonQueryAsync(Ct);
        }
        await using (var seed = connection.CreateCommand())
        {
            seed.Transaction = transaction;
            seed.CommandText = "INSERT INTO seed (n, id, key) VALUES ($n, printf('00000000-0000-7000-8000-%012x', $n), printf('b%08d', $n))";
            seed.Parameters.Add(new SqliteParameter("$n", 0));
            for (var n = 1; n <= count; n++)
            {
                seed.Parameters["$n"].Value = n;
                await seed.ExecuteNonQueryAsync(Ct);
            }
        }
        await using (var insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandTimeout = 1200;
            insert.CommandText = $"""
                INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by, revision)
                    SELECT id, 'landingPage', 'main', 'active', '2027-01-01T00:00:00.0000000Z', (SELECT created_by FROM entries WHERE id = '{root}'), 1 FROM seed;
                INSERT INTO published_documents (site_id, entry_id, locale, type, visibility, doc, ref_ids, cache_tags, schema_hash, published_at, etag, parent_id, sort_key, sort_keys)
                    SELECT 'main', s.id, 'en', 'landingPage', 'public',
                        json_object('id', s.id, 'type', 'landingPage', 'locale', 'en',
                            'sys', json_object('site', 'main', 'version', s.id, 'status', 'published', 'title', 'Page ' || s.n, 'url', '/p/' || s.n,
                                'createdAt', '2027-01-01T00:00:00Z', 'updatedAt', '2027-01-01T00:00:00Z', 'publishedAt', '2027-01-01T00:00:00Z',
                                'firstPublishedAt', '2027-01-01T00:00:00Z', 'parent', '{root}', 'requestedLocale', 'en'),
                            'fields', json_object('slug', 'p' || s.n, 'heading', 'Page ' || s.n,
                                'summary', 'commonword page ' || s.n || CASE WHEN s.n = {rare} THEN ' rareword' ELSE '' END || ' ' || replace(hex(zeroblob(60)), '0', 'b'),
                                'tagline', $pad)),
                        '[]', '[]', (SELECT schema_hash FROM published_documents WHERE entry_id = '{root}' LIMIT 1),
                        '2027-01-01T00:00:00.0000000Z', 'etag-' || s.n, '{root}', s.key, json_object('sys.title', s.key)
                    FROM seed s;
                DROP TABLE seed;
                ANALYZE published_documents;
                ANALYZE entries;
                """;
            insert.Parameters.AddWithValue("$pad", Pad);
            await insert.ExecuteNonQueryAsync(Ct);
        }
        await transaction.CommitAsync(Ct);
    }
}
