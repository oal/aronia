using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Aronia.Search;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// entries.search and sites.tree at a realistic size: <c>ARONIA_PERF_SECTIONS</c> sections (default
/// 100) of <c>ARONIA_PERF_CHILDREN</c> published pages each (default 1 000), straight into the tables as
/// <see cref="TreeBenchmark"/> seeds them, a tenth of the children with a shared draft that changes the heading, and
/// 1 000 pages made through the Authoring API that exist only as shared drafts (no placement) under one section; then a
/// changeset with 100 edits and 100 new pages. Reports p50/p95 of each request over HTTP in process (the first page,
/// the pages after it with each one's cursor, and the first again warm). Runs only with <c>ARONIA_PERF=1</c>.
/// </summary>
public sealed class AdminReadsBenchmark(ITestOutputHelper output)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly StringBuilder _report = new();

    private static readonly string[] Words = ["garden", "kitchen", "harbour", "meadow", "orchard", "compost", "lantern", "granite"];

    [Fact]
    public async Task Search_and_the_tree_cost_the_page_not_the_site()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("ARONIA_PERF") == "1", "Set ARONIA_PERF=1 to measure entries.search and sites.tree at size.");
        var sections = int.Parse(Environment.GetEnvironmentVariable("ARONIA_PERF_SECTIONS") ?? "100", CultureInfo.InvariantCulture);
        var children = int.Parse(Environment.GetEnvironmentVariable("ARONIA_PERF_CHILDREN") ?? "1000", CultureInfo.InvariantCulture);
        var host = await Hosts.StartAsync();
        try
        {
            host = await MeasureAsync(host, sections, children);
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    private async Task<AroniaTestHost> MeasureAsync(AroniaTestHost host, int sections, int children)
    {
        var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));

        var seeded = Stopwatch.StartNew();
        await SeedAsync(host, root, sections, children);
        Line($"Seeded {sections} × {children:N0} published pages ({sections * children / 10:N0} with a shared draft) in {seeded.Elapsed.TotalSeconds:F1} s");
        var section = (await IdsAsync(host, $"SELECT entry_id FROM placements WHERE parent_id = '{root}' ORDER BY sort_key LIMIT 2"))[1];
        var made = Stopwatch.StartNew();
        for (var i = 0; i < 1000; i++)
        {
            (await host.Authoring.PostJson("entries", Entries.LandingPage($"draft-only-{i}", $"Draft only {i} {Words[i % Words.Length]} sketch", site: "main", parent: section.ToString())))
                .Expect(HttpStatusCode.Created);
        }
        Line($"Made 1 000 pages that exist only as shared drafts under one section through the API in {made.Elapsed.TotalSeconds:F1} s");
        var changeset = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "Spring" })).Expect(HttpStatusCode.Created).Json["id"]!;
        foreach (var id in await IdsAsync(host, $"SELECT entry_id FROM placements WHERE parent_id = '{section}' ORDER BY sort_key LIMIT 100"))
        {
            (await host.Authoring.PatchJson($"entries/{id}", new JsonObject { ["changeset"] = changeset, ["set"] = new JsonObject { ["heading"] = "Changed in spring " + id.ToString()[^6..] } }))
                .Expect(HttpStatusCode.OK);
        }
        for (var i = 0; i < 100; i++)
        {
            var body = Entries.LandingPage($"spring-{i}", $"Spring page {i} blossom", site: "main", parent: section.ToString());
            body["changeset"] = changeset;
            (await host.Authoring.PostJson("entries", body)).Expect(HttpStatusCode.Created);
        }
        var indexed = Stopwatch.StartNew();
        await host.Services.GetRequiredService<SearchIndexer>().RebuildAsync(Ct);
        await host.Services.GetRequiredService<SearchIndexer>().RunAsync(Ct);
        Line($"Indexed (published and draft search documents) in {indexed.Elapsed.TotalSeconds:F1} s: {await ScalarAsync(host, "SELECT count(*) FROM search_documents"):N0} published, "
            + $"{await ScalarAsync(host, "SELECT count(*) FROM draft_search_documents"):N0} draft documents");
        foreach (var table in new[] { "entries", "parts", "drafts", "placements", "published_documents", "draft_documents", "search_documents", "draft_search_documents", "entry_find_keys" })
        {
            await SqlAsync(host, $"VACUUM ANALYZE aronia.{table}", searchPath: false);
        }

        Line("");
        Line("entries.search, 20 a page:");
        Line("");
        Line("| Query | Layer | Matching documents | Pages read | p50 / p95 (ms) |");
        Line("|---|---|---|---|---|");
        foreach (var (q, matching) in new[]
        {
            ("page", "every published page, in the title"),
            ("common", "every published page, in the text; the title of 5"),
            ("giraffe", "one page"),
            ("garden", "an eighth of them"),
            ("quince", $"{sections * children / 1000:N0} pages"),
            ("draftword", "the shared drafts of a tenth"),
            ("sketch", "the 1 000 draft-only pages"),
            ("garden or harbour", "a quarter, either word"),
            ("garden -quince", "an eighth, less a few"),
        })
        {
            var (t, pages) = await TimeAsync(host, $"entries/search?q={Uri.EscapeDataString(q)}&limit=20", 10);
            Line($"| `{q}` | shared drafts | {matching} | {pages} | {Ms(t)} |");
        }
        foreach (var (q, matching) in new[]
        {
            ("page", "every published page"),
            ("blossom", "its 100 new pages"),
            ("spring", "its 200 entries"),
            // M15-B: words in the shared drafts, of published pages (which the changeset reads as published) and of the
            // draft-only pages (which it reads from their shared drafts).
            ("draftword", "the shared drafts of a tenth (read as published)"),
            ("sketch", "the 1 000 draft-only pages, from their shared drafts"),
        })
        {
            var (t, pages) = await TimeAsync(host, $"entries/search?q={q}&limit=20&changeset={changeset}", 10);
            Line($"| `{q}` | a changeset (200 entries) | {matching} | {pages} | {Ms(t)} |");
        }

        Line("");
        Line("sites.tree:");
        Line("");
        Line("| Request | Layer | Pages read | p50 / p95 (ms) |");
        Line("|---|---|---|---|");
        foreach (var (name, path) in new[]
        {
            ("the top level (`depth=0`)", "sites/main/tree?depth=0&limit=50"),
            ("the whole site, 200 a page", "sites/main/tree?limit=200"),
            ("a section's children (`root`, `depth=1`)", $"sites/main/tree?root={section}&depth=1&limit=50"),
        })
        {
            var (t, pages) = await TimeAsync(host, path, 30);
            Line($"| {name} | shared drafts | {pages} | {Ms(t)} |");
            var (c, cpages) = await TimeAsync(host, path + "&changeset=" + changeset, 30);
            Line($"| {name} | a changeset | {cpages} | {Ms(c)} |");
        }

        if (Environment.GetEnvironmentVariable("ARONIA_PERF_OUT") is { Length: > 0 } file)
        {
            await File.WriteAllTextAsync(file, _report.ToString(), Ct);
        }
        return host;
    }

    private void Line(string text)
    {
        output.WriteLine(text);
        _report.AppendLine(text);
    }

    private static string Ms((double P50, double P95) t) =>
        $"{t.P50.ToString("F1", CultureInfo.InvariantCulture)} / {t.P95.ToString("F1", CultureInfo.InvariantCulture)}";

    /// <summary>The first page and up to <paramref name="pages"/> after it (each with the cursor before), then the first ×10, warm; p50 and p95.</summary>
    private static async Task<((double, double) Times, int Pages)> TimeAsync(AroniaTestHost host, string path, int pages)
    {
        var times = new List<double>();
        string? cursor = null;
        var read = 0;
        for (var page = 0; page <= pages; page++)
        {
            var started = Stopwatch.GetTimestamp();
            var body = (await host.Authoring.GetJson(path + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor)))).Expect(HttpStatusCode.OK).Json;
            times.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            read++;
            if ((cursor = (string?)body["next"]) is null)
            {
                break;
            }
        }
        for (var run = 0; run < 10; run++)
        {
            var started = Stopwatch.GetTimestamp();
            (await host.Authoring.GetJson(path)).Expect(HttpStatusCode.OK);
            times.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
        times.Sort();
        return ((times[times.Count / 2], times[Math.Min(times.Count - 1, (int)Math.Ceiling(times.Count * 0.95) - 1)]), read);
    }

    /// <summary>
    /// <paramref name="sections"/> live pages under <paramref name="root"/>, each with <paramref name="children"/>, as
    /// <see cref="TreeBenchmark"/>'s grid, their headings drawn from <see cref="Words"/> (every thousandth with "quince");
    /// every tenth child has a shared draft whose heading adds "draftword", with its draft document. Then their find keys.
    /// </summary>
    private static async Task SeedAsync(AroniaTestHost host, string root, int sections, int children)
    {
        const string EmptyObject = "'{}'::jsonb";
        const string EmptyArray = "'{}'";
        var words = string.Join(", ", Words.Select(w => $"'{w}'"));
        static string Document(string id, string heading, string parent) => $$"""
            jsonb_build_object('id', {{id}}, 'type', 'landingPage', 'locale', 'en',
                'sys', jsonb_build_object('site', 'main', 'version', {{id}}, 'status', 'published', 'title', {{heading}}, 'url', '/p' || {{id}},
                    'createdAt', '2027-01-01T00:00:00Z', 'updatedAt', '2027-01-01T00:00:00Z', 'publishedAt', '2027-01-01T00:00:00Z',
                    'firstPublishedAt', '2027-01-01T00:00:00Z', 'parent', {{parent}}, 'requestedLocale', 'en'),
                'fields', jsonb_build_object('slug', 'p' || {{id}}, 'heading', {{heading}}, 'publishedOn', '2027-01-01',
                    'body', jsonb_build_object('type', 'doc', 'attrs', '{"schemaVersion":1}'::jsonb, 'content', jsonb_build_array(jsonb_build_object('type', 'paragraph', 'content',
                        jsonb_build_array(jsonb_build_object('type', 'text', 'text', 'common' || (SELECT string_agg(' word' || ((hashtext({{id}}::text) & 1023) + w * w * 7) % 5000, '')
                            FROM generate_series(1, 200) w))))))))
            """;
        await SqlAsync(host, $"""
            CREATE TEMP TABLE seed_p AS SELECT n, uuidv7() AS id, 'Section ' || n AS heading FROM generate_series(1, {sections}) AS n;
            CREATE TEMP TABLE seed_c AS
                SELECT c.n, uuidv7() AS id, p.id AS parent, p.n AS pn, (p.n * {children} + c.n) % 10 = 0 AS drafted,
                       'Page ' || p.n || '.' || c.n || ' ' || (ARRAY[{words}])[1 + (p.n * {children} + c.n) % {Words.Length}]
                           || CASE WHEN (p.n * {children} + c.n) % 1000 = 7 THEN ' quince' ELSE '' END
                           || CASE WHEN p.n = 1 AND c.n <= 5 THEN ' common' ELSE '' END || CASE WHEN p.n = 2 AND c.n = 3 THEN ' giraffe' ELSE '' END AS heading
                FROM seed_p p, generate_series(1, {children}) AS c(n);
            INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by, revision)
                SELECT id, 'landingPage', 'main', 'active', now(), (SELECT created_by FROM entries WHERE id = '{root}'), 1 FROM (SELECT id FROM seed_p UNION ALL SELECT id FROM seed_c) s;
            INSERT INTO placements (entry_id, parent_id, sort_key, site_id, tree_path)
                SELECT id, '{root}', 'b' || lpad(n::text, 8, '0') || '1', 'main', (SELECT tree_path FROM placements WHERE entry_id = '{root}') || '/' || id FROM seed_p;
            INSERT INTO placements (entry_id, parent_id, sort_key, site_id, tree_path)
                SELECT id, parent, 'b' || lpad(n::text, 8, '0') || '1', 'main', (SELECT tree_path FROM placements WHERE entry_id = '{root}') || '/' || parent || '/' || id FROM seed_c;
            INSERT INTO routes (site_id, locale, path, entry_id, kind, created_at)
                SELECT 'main', 'en', '/p' || id, id, 'canonical', now() FROM (SELECT id FROM seed_p UNION ALL SELECT id FROM seed_c) s;
            INSERT INTO published_documents (site_id, entry_id, locale, type, visibility, doc, schema_hash, published_at, etag, parent_id, sort_key)
                SELECT 'main', s.id, 'en', 'landingPage', 'public', s.doc, (SELECT schema_hash FROM published_documents WHERE entry_id = '{root}' LIMIT 1), now(), md5(s.id::text),
                       s.parent, 'b' || lpad(s.n::text, 8, '0') || '1'
                FROM (SELECT id, n, '{root}'::uuid AS parent, {Document("id", "heading", $"'{root}'")} AS doc FROM seed_p
                      UNION ALL SELECT id, n, parent, {Document("id", "heading", "parent")} AS doc FROM seed_c) s;
            ANALYZE published_documents;
            {BulkSeeds.PublishedParts("SELECT id FROM seed_p UNION ALL SELECT id FROM seed_c", root)}
            INSERT INTO drafts (entry_id, locale, changeset_id, revision, data, changed_fields, bases, field_revisions, updated_by, updated_at)
                SELECT s.id, '', NULL, 2, jsonb_build_object('slug', 'p' || s.id, 'heading', s.heading || ' draftword', 'publishedOn', '2027-01-01'), ARRAY['heading'],
                       {EmptyObject}, {EmptyObject}, (SELECT created_by FROM entries WHERE id = '{root}'), now()
                FROM seed_c s WHERE s.drafted;
            INSERT INTO draft_documents (layer_id, site_id, entry_id, locale, type, doc, schema_hash, published_at, etag)
                SELECT '00000000-0000-0000-0000-000000000000', 'main', s.id, 'en', 'landingPage', {Document("s.id", "s.heading || ' draftword'", "s.parent")},
                       (SELECT schema_hash FROM published_documents WHERE entry_id = '{root}' LIMIT 1), now(), md5(s.id::text || 'd')
                FROM seed_c s WHERE s.drafted;
            SELECT refresh_entry_find_keys(ARRAY(SELECT id FROM seed_c WHERE drafted), {EmptyArray});
            DROP TABLE seed_p;
            DROP TABLE seed_c;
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
        await using var command = new NpgsqlCommand("SET search_path = aronia; " + sql, connection);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var ids = new List<Guid>();
        while (await reader.ReadAsync(Ct))
        {
            ids.Add(reader.GetGuid(0));
        }
        return ids;
    }

    private static async Task<long> ScalarAsync(AroniaTestHost host, string sql)
    {
        await using var connection = new NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand("SET search_path = aronia; " + sql, connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync(Ct), CultureInfo.InvariantCulture);
    }
}
