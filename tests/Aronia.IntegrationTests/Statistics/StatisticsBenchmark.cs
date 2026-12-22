using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Npgsql;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Statistics;
using Aronia.TestStorage;
using Aronia.Testing;
using static Aronia.IntegrationTests.Statistics.Stats;

namespace Aronia.IntegrationTests.Statistics;

/// <summary>
/// The statistics operations on a large site (docs/perf/statistics.md): <c>ARONIA_PERF_ENTRIES</c> published pages (default
/// 100 000) under 100 sections, a tenth of them (another tenth each day) with views every day of the last 180, a hundredth with fetches by
/// each of three AI bots, 2 000 terms and 500 missing addresses a day. Reports p50/p95 of each over HTTP; the bar is 300 ms for
/// <c>statistics.pages</c> and 750 ms for <c>statistics.findings</c>, which is measured once more with 1 500 missing addresses that all
/// lead somewhere by now and rank before the others. Runs only with <c>ARONIA_PERF=1</c>.
/// </summary>
public sealed class StatisticsBenchmark(ITestOutputHelper output)
{
    private const double Bar = 300;

    private const double FindingsBar = 750;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly StringBuilder _report = new();

    [Fact]
    public async Task Reading_statistics_of_many_pages_stays_under_its_bar()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("ARONIA_PERF") == "1", "Set ARONIA_PERF=1 to measure statistics of many pages.");
        Assert.SkipWhen(SqliteTestStorage.Selected, "Seeded with Postgres' own functions: the bar is Postgres'.");
        var count = int.Parse(Environment.GetEnvironmentVariable("ARONIA_PERF_ENTRIES") ?? "100000", CultureInfo.InvariantCulture);
        await using var host = await StartAsync();
        var root = await PageAsync(host, "home");
        var sections = new List<string>();
        for (var i = 0; i < 100; i++)
        {
            sections.Add(await PageAsync(host, $"section-{i}", root));
        }
        var seeding = Stopwatch.GetTimestamp();
        await SeedAsync(host, root, count, DateOnly.FromDateTime(host.Clock.GetUtcNow().UtcDateTime));
        Line($"Seeded {count:N0} pages in {Stopwatch.GetElapsedTime(seeding).TotalSeconds:F0} s: {await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.statistics_views"):N0} rows of views, "
            + $"{await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.statistics_bot_pages"):N0} of fetches");
        Line("");
        Line("| | p50 / p95 (ms) |");
        Line("|---|---|");

        var slow = new List<string>();
        async Task MeasureAsync(string what, Func<Task> call, double? bar = null)
        {
            await call();
            var times = new List<double>();
            for (var run = 0; run < 15; run++)
            {
                var started = Stopwatch.GetTimestamp();
                await call();
                times.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            }
            times.Sort();
            Line($"| {what} | {times[7].ToString("F0", CultureInfo.InvariantCulture)} / {times[14].ToString("F0", CultureInfo.InvariantCulture)} |");
            if (times[7] > bar)
            {
                slow.Add($"{what}: {times[7]:F0} ms, over {bar}");
            }
        }
        Func<Task> Get(string path) => async () => (await host.Authoring.GetJson("statistics/" + path)).Expect(HttpStatusCode.OK);

        await MeasureAsync("`statistics.pages`", Get("pages?site=main"), bar: Bar);
        await MeasureAsync("`statistics.pages`, 7 days", Get("pages?site=main&days=7"), bar: Bar);
        await MeasureAsync("`statistics.pages`, 90 days", Get("pages?site=main&days=90"));
        await MeasureAsync("`statistics.pages`, by fetches", Get("pages?site=main&sort=fetches"), bar: Bar);
        foreach (var filter in new[] { "rising", "falling", "changedSinceAiSearch", "neverFetchedByAiSearch", "notUpdated", "readLess" })
        {
            await MeasureAsync($"`statistics.pages`, `{filter}`", Get($"pages?site=main&filter={filter}"), bar: Bar);
        }
        var cursor = (string)(await ReadAsync(host, "pages", "site=main&limit=100"))["cursor"]!;
        await MeasureAsync("`statistics.pages`, the next page", Get($"pages?site=main&limit=100&cursor={cursor}"), bar: Bar);
        var actor = Limited(host, new GrantLimits { Site = "main", Subtree = Guid.Parse(sections[7]) });
        await MeasureAsync("`statistics.pages`, a grant for one section (2 000 rows gone through)",
            async () => await host.Executor.ExecuteAsync(new GetPageStatistics { Site = "main" }, new ExecutionOptions(actor), Ct), bar: Bar);
        var read = (string)(await ReadAsync(host, "pages", "site=main&limit=1"))["items"]![0]!["entry"]!["id"]!;
        await MeasureAsync("`statistics.entry`", Get($"entries/{read}"));
        await MeasureAsync("`statistics.entry`, 90 days", Get($"entries/{read}?days=90"));
        foreach (var operation in new[] { "findings", "site", "searches", "missing", "bots", "referrers" })
        {
            await MeasureAsync($"`statistics.{operation}`", Get($"{operation}?site=main"), bar: operation == "findings" ? FindingsBar : null);
        }
        // The worst a finding goes through: more addresses than it reads that all lead somewhere by now, asked for more often than those that don't.
        await RedirectAsync(host, 1500);
        foreach (var operation in new[] { "findings", "missing" })
        {
            await MeasureAsync($"`statistics.{operation}`, 1 500 missing addresses that got redirects", Get($"{operation}?site=main"), bar: operation == "findings" ? FindingsBar : null);
        }
        if (Environment.GetEnvironmentVariable("ARONIA_PERF_OUT") is { Length: > 0 } file)
        {
            await File.WriteAllTextAsync(file, _report.ToString(), Ct);
        }
        Assert.True(slow.Count == 0, string.Join("; ", slow));
    }

    /// <summary>Missing addresses people and bots both asked for, each with a redirect left by a page that has moved since.</summary>
    private static async Task RedirectAsync(AroniaTestHost host, int count)
    {
        await using var connection = new NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand($$"""
            SET search_path = aronia;
            INSERT INTO routes (site_id, locale, path, entry_id, kind, status, created_at, source_entry_id)
                SELECT 'main', 'en', '/was/' || entry_id, entry_id, 'redirect', 301, now(), NULL
                FROM (SELECT entry_id FROM routes WHERE kind = 'canonical' AND path LIKE '/p%' ORDER BY entry_id LIMIT {{count}}) AS moved;
            INSERT INTO statistics_missing (site_id, day, locale, path, bot, requests)
                SELECT 'main', d.day, '', r.path, bot, 100
                FROM routes r, (SELECT DISTINCT day FROM statistics_missing) AS d, unnest(ARRAY['', 'GPTBot']) AS bot WHERE r.path LIKE '/was/%';
            """, connection) { CommandTimeout = 1200 };
        await command.ExecuteNonQueryAsync(Ct);
        await using var vacuum = new NpgsqlCommand("VACUUM ANALYZE", connection) { CommandTimeout = 1200 };
        await vacuum.ExecuteNonQueryAsync(Ct);
    }

    private void Line(string text)
    {
        output.WriteLine(text);
        _report.AppendLine(text);
    }

    private static async Task SeedAsync(AroniaTestHost host, string root, int count, DateOnly today)
    {
        var day = $"'{today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}'::date";
        await using var connection = new NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(Ct);
        // n % 10 decides the days a page is read, n % 100 whether bots fetch it; a fifth was published over a year ago.
        await using (var command = new NpgsqlCommand($$"""
            SET search_path = aronia;
            CREATE TEMP TABLE seed_s AS SELECT row_number() OVER (ORDER BY entry_id) - 1 AS n, entry_id AS id, tree_path FROM placements WHERE parent_id = '{{root}}';
            CREATE TEMP TABLE seed AS SELECT g.n, uuidv7() AS id, s.id AS parent, s.tree_path || '/' AS under, 'Page ' || md5(g.n::text) AS title,
                                             {{day}}::timestamptz - CASE WHEN g.n % 5 = 0 THEN interval '400 days' ELSE interval '20 days' END AS at
                                      FROM generate_series(1, {{count}}) AS g(n) JOIN seed_s s ON s.n = g.n % 100;
            INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by, revision)
                SELECT id, 'landingPage', 'main', 'active', at, (SELECT created_by FROM entries WHERE id = '{{root}}'), 1 FROM seed;
            INSERT INTO placements (entry_id, parent_id, sort_key, site_id, tree_path) SELECT id, parent, 'b' || lpad(n::text, 8, '0') || '1', 'main', under || id FROM seed;
            INSERT INTO routes (site_id, locale, path, entry_id, kind, created_at) SELECT 'main', 'en', '/p' || id, id, 'canonical', now() FROM seed;
            INSERT INTO published_documents (site_id, entry_id, locale, type, visibility, doc, schema_hash, published_at, etag, parent_id, sort_key)
                SELECT 'main', id, 'en', 'landingPage', 'public',
                       jsonb_build_object('id', id, 'type', 'landingPage', 'locale', 'en',
                           'sys', jsonb_build_object('site', 'main', 'version', id, 'status', 'published', 'title', title, 'url', '/p' || id, 'createdAt', at, 'updatedAt', at,
                               'publishedAt', at, 'firstPublishedAt', at, 'parent', parent, 'requestedLocale', 'en'),
                           'fields', jsonb_build_object('slug', 'p' || id, 'heading', title, 'summary', repeat(title || ' ', 20))),
                       (SELECT schema_hash FROM published_documents WHERE entry_id = '{{root}}' LIMIT 1), at, md5(id::text), parent, 'b' || lpad(n::text, 8, '0') || '1' FROM seed;
            {{BulkSeeds.PublishedParts("SELECT id FROM seed", root)}}
            INSERT INTO statistics_views (site_id, day, locale, entry_id, views, entrances)
                SELECT 'main', {{day}} - d, 'en', id, 1 + (n * 7 + d) % 40, 1 FROM seed, generate_series(0, 179) AS d WHERE (n / 10 + d / 60) % 10 = 0 OR n % 1000 = 0;
            INSERT INTO statistics_bot_pages (site_id, day, locale, entry_id, bot, fetches)
                SELECT 'main', {{day}} - d, 'en', id, bot, 1 + (n / 100 + d) % 5 FROM seed, generate_series(0, 89) AS d, unnest(ARRAY['GPTBot', 'OAI-SearchBot', 'Claude-User']) AS bot WHERE n % 100 = 0;
            INSERT INTO statistics_bots (site_id, day, bot, fetches) SELECT site_id, day, bot, sum(fetches) FROM statistics_bot_pages GROUP BY 1, 2, 3;
            INSERT INTO statistics_bot_latest (site_id, locale, entry_id, bot, last_fetched)
                SELECT 'main', 'en', id, bot, {{day}}::timestamptz - CASE WHEN n % 3 = 0 THEN interval '30 days' ELSE interval '1 day' END
                FROM seed, unnest(ARRAY['GPTBot', 'OAI-SearchBot', 'Claude-User']) AS bot WHERE n % 2 = 0;
            INSERT INTO statistics_searches (site_id, day, locale, term, searches, without_results, clicks, results)
                SELECT 'main', {{day}} - d, 'en', 'term ' || t, 1 + t % 7, CASE WHEN t % 9 = 0 THEN 1 + t % 7 ELSE 0 END, t % 2, CASE WHEN t % 9 = 0 THEN 0 ELSE 5 END
                FROM generate_series(1, 2000) AS t, generate_series(0, 89) AS d;
            INSERT INTO statistics_search_clicks (site_id, day, locale, term, entry_id, clicks)
                SELECT 'main', {{day}} - d, 'en', 'term ' || (1 + n % 2000), id, 1 FROM seed, generate_series(0, 89) AS d WHERE n % 50 = 1;
            INSERT INTO statistics_missing (site_id, day, locale, path, bot, requests)
                SELECT 'main', {{day}} - d, '', '/gone/' || p, bot, 1 + p % 9 FROM generate_series(1, 500) AS p, generate_series(0, 89) AS d, unnest(ARRAY['', 'GPTBot']) AS bot;
            INSERT INTO statistics_referrers (site_id, day, host, entrances)
                SELECT 'main', {{day}} - d, 'host-' || h || '.example.com', h FROM generate_series(1, 200) AS h, generate_series(0, 89) AS d;
            """, connection) { CommandTimeout = 1200 })
        {
            await command.ExecuteNonQueryAsync(Ct);
        }
        await using var vacuum = new NpgsqlCommand("VACUUM ANALYZE", connection) { CommandTimeout = 1200 };
        await vacuum.ExecuteNonQueryAsync(Ct);
    }
}
