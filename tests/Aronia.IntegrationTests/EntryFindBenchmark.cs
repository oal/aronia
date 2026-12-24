using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Aronia.Postgres;
using Aronia.Storage;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>
/// entries.find on one type of many entries (docs/perf/v2.md): the admin's list view, sorted by last edit or title, with a
/// status and without, in a locale and not. Seeds <c>ARONIA_PERF_ENTRIES</c> authors (default 100 000) straight into the
/// tables, writes their sort keys and find keys with the startup rebuild, then reports p50/p95 per page: the statement through
/// the store, and the whole operation over HTTP (the statement, the page's entries and routes, the summaries). Pages are
/// the first one and the next 30 after it (each with the previous page's cursor). Then a changeset's view, with
/// <c>ARONIA_PERF_CHANGESET</c> entries (default 100) changed in it. Runs only with <c>ARONIA_PERF=1</c>.
/// </summary>
public sealed class EntryFindBenchmark(ITestOutputHelper output)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const int Limit = 20;

    private readonly StringBuilder _report = new();

    [Fact]
    public async Task Pages_of_one_type_cost_the_page_not_the_type()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("ARONIA_PERF") == "1", "Set ARONIA_PERF=1 to measure entries.find on many entries.");
        var count = int.Parse(Environment.GetEnvironmentVariable("ARONIA_PERF_ENTRIES") ?? "100000", CultureInfo.InvariantCulture);
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>());
        var template = await Entries.CreateAndPublishAsync(host, Entries.Author("Template"));

        var seeded = Stopwatch.StartNew();
        await SeedAsync(host, template, count);
        Line($"Seeded {count:N0} authors in {seeded.Elapsed.TotalSeconds:F1} s");
        var keyed = Stopwatch.StartNew();
        var storage = host.Services.GetRequiredService<IStorage>();
        await using (var session = await storage.BeginAsync(Ct))
        {
            var schema = host.Services.GetRequiredService<Aronia.Schema.SchemaRegistry>().Schema;
            await session.Content.RebuildSortKeysAsync("benchmark", schema, Ct);
            await session.CommitAsync(Ct);
        }
        Line($"Wrote their sort keys and find keys (the backfill) in {keyed.Elapsed.TotalSeconds:F1} s: {await ScalarAsync(host, "SELECT count(*) FROM entry_find_keys"):N0} rows");
        foreach (var table in new[] { "entries", "parts", "versions", "drafts", "published_documents", "draft_documents", "entry_find_keys" })
        {
            await SqlAsync(host, $"VACUUM ANALYZE aronia.{table}", searchPath: false);
        }

        Line("");
        Line($"| Sort | Status | Locale | Statement p50 / p95 (ms) | Rows read, first page | Operation p50 / p95 (ms) |");
        Line("|---|---|---|---|---|---|");
        foreach (var locale in new string?[] { null, "nb" })
        {
            foreach (var status in new string?[] { null, "draft", "published", "changed" })
            {
                foreach (var sort in new[] { "-updatedAt", "updatedAt", "title", "-title" })
                {
                    var statement = await StatementAsync(host, Query(sort, status, locale));
                    var rows = await RowsReadAsync(host, Query(sort, status, locale));
                    var operation = await OperationAsync(host, $"entries?type=author&limit={Limit}&sort={sort}{(status is null ? "" : "&status=" + status)}{(locale is null ? "" : "&locale=" + locale)}");
                    Line($"| `{sort}` | {status ?? "any"} | {locale ?? "any"} | {Ms(statement)} | {rows:N0} | {Ms(operation)} |");
                }
            }
        }

        // editedBy (Home's "Recently edited"): one person's entries by last edit, an index range on the keys' editor
        // Every twentieth author (spread across the statuses) was last written by the caller, the rest by 49 others.
        var me = (await IdsTextAsync(host, $"SELECT created_by ->> 'id' FROM entries WHERE id = '{template}'"))[0];
        Line("");
        Line($"editedBy=me ({await ScalarAsync(host, $"SELECT count(DISTINCT entry_id) FROM entry_find_keys WHERE editor = '{me}'"):N0} of the authors):");
        Line("");
        Line("| Sort | Status | Statement p50 / p95 (ms) | Rows read, first page | Operation p50 / p95 (ms) |");
        Line("|---|---|---|---|---|");
        foreach (var status in new string?[] { null, "changed", "draft" })
        {
            foreach (var sort in new[] { "-updatedAt", "updatedAt" })
            {
                var query = Query(sort, status, null) with { EditedBy = me };
                var statement = await StatementAsync(host, query);
                var rows = await RowsReadAsync(host, query);
                var operation = await OperationAsync(host, $"entries?type=author&limit={Limit}&sort={sort}&editedBy=me{(status is null ? "" : "&status=" + status)}");
                Line($"| `{sort}` | {status ?? "any"} | {Ms(statement)} | {rows:N0} | {Ms(operation)} |");
            }
        }
        // Without a type, as Home asks.
        var home = await OperationAsync(host, $"entries?editedBy=me&sort=-updatedAt&limit=6");
        Line($"Home's call (`editedBy=me&sort=-updatedAt&limit=6`, every type): {Ms(home)} ms");

        // A changeset's view: the published keys of the entries it doesn't touch, and its own entries walked.
        var changeset = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "View" })).Expect(HttpStatusCode.Created).Json["id"]!;
        var members = int.Parse(Environment.GetEnvironmentVariable("ARONIA_PERF_CHANGESET") ?? "100", CultureInfo.InvariantCulture);
        foreach (var id in await IdsAsync(host, $"SELECT entry_id FROM parts WHERE locale = '' AND published_version_id IS NOT NULL ORDER BY entry_id DESC LIMIT {members}"))
        {
            (await host.Authoring.PatchJson($"entries/{id}", new JsonObject { ["changeset"] = changeset, ["set"] = new JsonObject { ["name"] = "Changed " + id } }))
                .Expect(HttpStatusCode.OK);
        }
        await SqlAsync(host, "VACUUM ANALYZE aronia.drafts", searchPath: false);
        Line("");
        Line($"A changeset's view, with {members} entries changed in it:");
        Line("");
        Line("| Sort | Status | Statement p50 / p95 (ms) | Rows read, first page | Operation p50 / p95 (ms) |");
        Line("|---|---|---|---|---|");
        foreach (var status in new string?[] { null, "changed", "published" })
        {
            foreach (var sort in new[] { "-updatedAt", "updatedAt", "title", "-title" })
            {
                var query = Query(sort, status, null) with { Changeset = Guid.Parse(changeset) };
                var statement = await StatementAsync(host, query);
                var rows = await RowsReadAsync(host, query);
                var operation = await OperationAsync(host, $"entries?type=author&limit={Limit}&sort={sort}&changeset={changeset}{(status is null ? "" : "&status=" + status)}");
                Line($"| `{sort}` | {status ?? "any"} | {Ms(statement)} | {rows:N0} | {Ms(operation)} |");
            }
        }

        if (Environment.GetEnvironmentVariable("ARONIA_PERF_OUT") is { Length: > 0 } file)
        {
            await File.WriteAllTextAsync(file, _report.ToString(), Ct);
        }
    }

    private void Line(string text)
    {
        output.WriteLine(text);
        _report.AppendLine(text);
    }

    private static string Ms((double P50, double P95) t) =>
        $"{t.P50.ToString("F1", CultureInfo.InvariantCulture)} / {t.P95.ToString("F1", CultureInfo.InvariantCulture)}";

    private static EntryFindQuery Query(string sort, string? status, string? locale, EntryFindPosition? after = null) =>
        new(null, Limit + 1)
        {
            Types = ["author"],
            Status = status,
            Locale = locale,
            VariantTypes = ["author"],
            SitesWithLocale = locale is null ? [] : ["docs"],
            Sort = sort.TrimStart('-'),
            Descending = sort.StartsWith('-'),
            TitleLocale = locale,
            DefaultLocales = new Dictionary<string, string> { ["main"] = "en", ["docs"] = "en" },
            SharedDefaultLocale = "en",
            After = after,
        };

    /// <summary>The store's statement: the first page and the 30 after it, each timed (with its round trip); p50 and p95.</summary>
    private static async Task<(double, double)> StatementAsync(AroniaTestHost host, EntryFindQuery first)
    {
        var storage = host.Services.GetRequiredService<IStorage>();
        var times = new List<double>();
        var query = first;
        for (var page = 0; page <= 30; page++)
        {
            await using var session = await storage.BeginReadAsync(Ct);
            var started = Stopwatch.GetTimestamp();
            var rows = await session.Content.FindEntriesAsync(query, Ct);
            times.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            if (rows.Count <= Limit)
            {
                break;
            }
            var last = rows[Limit - 1];
            query = query with { After = new EntryFindPosition(last.LastEditAt, last.TitleKey ?? "", last.Id) };
        }
        // The first page once more, warm.
        for (var run = 0; run < 10; run++)
        {
            await using var session = await storage.BeginReadAsync(Ct);
            var started = Stopwatch.GetTimestamp();
            await session.Content.FindEntriesAsync(first, Ct);
            times.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
        return Percentiles(times);
    }

    /// <summary>The rows the first page's plan read from tables and indexes (EXPLAIN ANALYZE's actual rows of its scans).</summary>
    private static async Task<long> RowsReadAsync(AroniaTestHost host, EntryFindQuery query)
    {
        await using var connection = new NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(Ct);
        await using (var setup = new NpgsqlCommand("SET search_path = aronia; SET jit = off", connection))
        {
            await setup.ExecuteNonQueryAsync(Ct);
        }
        await using var command = new NpgsqlCommand("EXPLAIN (ANALYZE, FORMAT JSON) " + PostgresContentStore.FindSql(query), connection);
        command.Parameters.AddRange(PostgresContentStore.FindParameters(query));
        var plan = JsonNode.Parse((string)(await command.ExecuteScalarAsync(Ct))!)!;
        static long Scanned(JsonNode node)
        {
            var type = (string?)node["Node Type"] ?? "";
            var own = type.Contains("Scan", StringComparison.Ordinal) && !type.Contains("Subquery", StringComparison.Ordinal) && !type.Contains("CTE", StringComparison.Ordinal)
                ? (long)((double)node["Actual Rows"]! * (double)node["Actual Loops"]!) : 0;
            return own + (node["Plans"]?.AsArray().Sum(p => Scanned(p!)) ?? 0);
        }
        return Scanned(plan[0]!["Plan"]!);
    }

    /// <summary>The operation over HTTP: the first page and up to <paramref name="pages"/> after it, then the first again ×10; p50 and p95.</summary>
    private static async Task<(double, double)> OperationAsync(AroniaTestHost host, string path, int pages = 30)
    {
        var times = new List<double>();
        string? cursor = null;
        for (var page = 0; page <= pages; page++)
        {
            var started = Stopwatch.GetTimestamp();
            var body = (await host.Authoring.GetJson(path + (cursor is null ? "" : "&cursor=" + cursor))).Expect(HttpStatusCode.OK).Json;
            times.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            if ((cursor = (string?)body["next"]) is null)
            {
                break;
            }
        }
        for (var run = 0; run < (pages >= 30 ? 10 : 2); run++)
        {
            var started = Stopwatch.GetTimestamp();
            (await host.Authoring.GetJson(path)).Expect(HttpStatusCode.OK);
            times.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
        return Percentiles(times);
    }

    private static (double, double) Percentiles(List<double> times)
    {
        times.Sort();
        return (times[times.Count / 2], times[Math.Min(times.Count - 1, (int)Math.Ceiling(times.Count * 0.95) - 1)]);
    }

    /// <summary>
    /// <paramref name="count"/> shared authors made like <paramref name="template"/>: 60% published, 20% published with a
    /// shared draft that renames them, 20% never published (a shared draft); every fourth with a Norwegian variant. A minute
    /// apart, with published versions and drafts after their creation, documents for what is live and the shared drafts.
    /// </summary>
    private static async Task SeedAsync(AroniaTestHost host, string template, int count)
    {
        const string NameField = "ARRAY['name']";
        const string BioField = "ARRAY['bio']";
        const string EmptyObject = "'{}'::jsonb";
        const string IdPath = "'{id}'";
        static string Doc(string title, string locale) => $$"""
            jsonb_build_object('id', s.id, 'type', 'author', 'locale', {{locale}},
                'sys', jsonb_build_object('version', s.id, 'status', 'published', 'title', {{title}}, 'requestedLocale', {{locale}}),
                'fields', jsonb_build_object('name', {{title}}))
            """;
        await SqlAsync(host, $"""
            CREATE TEMP TABLE seed_facts AS
                SELECT (SELECT created_by FROM entries WHERE id = '{template}') AS actor,
                       (SELECT schema_hash FROM versions WHERE entry_id = '{template}' LIMIT 1) AS hash;
            CREATE TEMP TABLE seed AS
                SELECT n, uuidv7() AS id, n % 10 AS bucket, n % 4 = 0 AS nb, timestamptz '2027-01-01' + make_interval(mins => n) AS at,
                       CASE WHEN (n + n / 10) % 20 = 0 THEN f.actor ELSE jsonb_set(f.actor, {IdPath}, to_jsonb('someone-' || n % 50)) END AS editor
                FROM generate_series(1, {count}) AS n, seed_facts f;
            INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by, revision)
                SELECT s.id, 'author', NULL, 'active', s.at, f.actor, 2 FROM seed s, seed_facts f;
            INSERT INTO parts (entry_id, locale, created_at, updated_at, revision)
                SELECT s.id, l, s.at, s.at, 1 FROM seed s, unnest(CASE WHEN s.nb THEN ARRAY['', 'en', 'nb'] ELSE ARRAY['', 'en'] END) AS l;
            INSERT INTO versions (id, entry_id, locale, number, kind, data, schema_hash, actor, created_at)
                SELECT uuidv7(), p.entry_id, p.locale, 1, 'published',
                       CASE WHEN p.locale = '' THEN jsonb_build_object('name', 'Author ' || s.n) ELSE jsonb_build_object('bio', 'Bio ' || s.n) END,
                       f.hash, s.editor, s.at + interval '1 second'
                FROM parts p JOIN seed s ON s.id = p.entry_id, seed_facts f WHERE s.bucket < 8;
            UPDATE parts p SET published_version_id = v.id, published_at = v.created_at, first_published_at = v.created_at, published_revision = 1
                FROM versions v JOIN seed s ON s.id = v.entry_id WHERE v.entry_id = p.entry_id AND v.locale = p.locale;
            INSERT INTO drafts (entry_id, locale, changeset_id, revision, data, changed_fields, bases, field_revisions, updated_by, updated_at)
                SELECT s.id, '', NULL, 2, jsonb_build_object('name', 'Edited ' || s.n), {NameField}, {EmptyObject}, {EmptyObject}, s.editor, s.at + interval '2 seconds'
                FROM seed s, seed_facts f WHERE s.bucket IN (6, 7);
            INSERT INTO drafts (entry_id, locale, changeset_id, revision, data, changed_fields, bases, field_revisions, updated_by, updated_at)
                SELECT p.entry_id, p.locale, NULL, 1,
                       CASE WHEN p.locale = '' THEN jsonb_build_object('name', 'Author ' || s.n) ELSE jsonb_build_object('bio', 'Bio ' || s.n) END,
                       CASE WHEN p.locale = '' THEN {NameField} ELSE {BioField} END, {EmptyObject}, {EmptyObject}, s.editor, s.at
                FROM parts p JOIN seed s ON s.id = p.entry_id, seed_facts f WHERE s.bucket >= 8;
            INSERT INTO published_documents (site_id, entry_id, locale, type, doc, schema_hash, published_at, etag)
                SELECT NULL, s.id, l, 'author', {Doc("'Author ' || s.n", "l")}, f.hash, s.at, md5(s.id::text || l)
                FROM seed s, seed_facts f, unnest(CASE WHEN s.nb THEN ARRAY['en', 'nb'] ELSE ARRAY['en'] END) AS l WHERE s.bucket < 8;
            INSERT INTO draft_documents (layer_id, site_id, entry_id, locale, type, doc, schema_hash, published_at, etag)
                SELECT '00000000-0000-0000-0000-000000000000', NULL, s.id, l, 'author',
                       {Doc("CASE WHEN s.bucket < 8 THEN 'Edited ' ELSE 'Author ' END || s.n", "l")}, f.hash, s.at, md5(s.id::text || l || 'd')
                FROM seed s, seed_facts f, unnest(CASE WHEN s.nb THEN ARRAY['en', 'nb'] ELSE ARRAY['en'] END) AS l WHERE s.bucket >= 6;
            DROP TABLE seed;
            DROP TABLE seed_facts;
            """);
    }

    private static async Task SqlAsync(AroniaTestHost host, string sql, bool searchPath = true)
    {
        await using var connection = new NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand((searchPath ? "SET search_path = aronia; " : "") + sql, connection) { CommandTimeout = 1800 };
        await command.ExecuteNonQueryAsync(Ct);
    }

    private static async Task<List<Guid>> IdsAsync(AroniaTestHost host, string sql)
    {
        await using var connection = new NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(Ct);
        await using (var setup = new NpgsqlCommand("SET search_path = aronia", connection))
        {
            await setup.ExecuteNonQueryAsync(Ct);
        }
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var ids = new List<Guid>();
        while (await reader.ReadAsync(Ct))
        {
            ids.Add(reader.GetGuid(0));
        }
        return ids;
    }

    private static async Task<List<string>> IdsTextAsync(AroniaTestHost host, string sql)
    {
        await using var connection = new NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand("SET search_path = aronia; " + sql, connection);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var values = new List<string>();
        while (await reader.ReadAsync(Ct))
        {
            values.Add(reader.GetString(0));
        }
        return values;
    }

    private static async Task<long> ScalarAsync(AroniaTestHost host, string sql)
    {
        await using var connection = new NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand("SET search_path = aronia; " + sql, connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync(Ct), CultureInfo.InvariantCulture);
    }
}
