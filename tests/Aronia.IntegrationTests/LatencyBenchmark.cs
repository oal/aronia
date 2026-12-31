using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Aronia.Search;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>
/// The Query API latency harness (docs/spec/01-vision-scope.md#quality-bars). It seeds a realistic
/// read model (ARONIA_PERF_ENTRIES landing pages, default 100 000, under 100 section pages, with published documents,
/// routes, placements and search documents written directly in SQL), drafts a few pages in the shared drafts, and
/// measures server time in process (the HTTP pipeline, the engine and Postgres; no network, no CDN) for resolve,
/// listings, batch, preview and search, reporting p50/p95/p99. ARONIA_PERF_PADDING makes each document that many bytes larger. Runs only with ARONIA_PERF=1; v0 measures and doesn't gate.
/// </summary>
public sealed class LatencyBenchmark(ITestOutputHelper output)
{
    private static bool Enabled => Environment.GetEnvironmentVariable("ARONIA_PERF") == "1";

    private static int Size => int.TryParse(Environment.GetEnvironmentVariable("ARONIA_PERF_ENTRIES"), out var n) ? n : 100_000;

    private static int Samples => int.TryParse(Environment.GetEnvironmentVariable("ARONIA_PERF_SAMPLES"), out var n) ? n : 1000;

    private static int PaddingBytes => int.TryParse(Environment.GetEnvironmentVariable("ARONIA_PERF_PADDING"), out var n) ? n : 0;

    private const int Sections = 100;

    [Fact]
    public async Task Query_api_latency()
    {
        Assert.SkipUnless(Enabled, "Set ARONIA_PERF=1 to run the latency harness.");
        var ct = TestContext.Current.CancellationToken;
        await using var host = await AroniaTestHost.StartAsync<BilingualTestModel>(cms => cms.AddSite<BilingualMainSite>().AddSite<DocsSite>());
        var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        var drafted = new List<string>();
        for (var i = 0; i < 20; i++)
        {
            drafted.Add(await Entries.CreateAndPublishAsync(host, Entries.LandingPage($"real-{i}", $"Real {i}", site: "main", parent: root,
                extra: new JsonObject { ["readingMinutes"] = i * 10, ["summary"] = $"Real page {i}" })));
        }
        var seeded = Stopwatch.StartNew();
        _sections = await SeedAsync(host, Guid.Parse(root), Size, Sections, ct);
        await SeedVariantsAsync(host, ct);
        await host.Services.GetRequiredService<SearchIndexer>().RebuildAsync(ct);
        await ExecuteAsync(host, "ANALYZE", ct);
        var seedTime = seeded.Elapsed;
        foreach (var id in drafted.Take(10))
        {
            (await Cs.PatchAsync(host, id, null, new JsonObject { ["heading"] = "Drafted", ["readingMinutes"] = 5 })).Expect(HttpStatusCode.OK);
        }
        var fresh = await Entries.CreateAsync(host, Entries.LandingPage("fresh", "Fresh", site: "main", parent: root));
        var token = await PreviewTests.PreviewTokenAsync(host, "main", shared: true);
        // A changeset drafting five of the shared drafts' pages too: a stack of both overlaps on them (the per-request overlay).
        var changeset = await Cs.CreateAsync(host, "Overlap");
        foreach (var id in drafted.Take(5))
        {
            (await Cs.PatchAsync(host, id, changeset, new JsonObject { ["summary"] = "From the changeset" })).Expect(HttpStatusCode.OK);
        }
        var stack = await PreviewTests.PreviewTokenAsync(host, "main", shared: true, changeset);

        var random = new Random(42);
        string RealPage(int n) => $"/s{(n % Sections) + 1}/p{n}";
        string AnyPage() { var n = random.Next(1, Size + 1); return RealPage(n); }
        var batch = Uri.EscapeDataString("""{"latest":{"entries":{"limit":10,"select":"heading","site":"main","sort":"-publishedAt","type":"landingPage"}},"page":{"resolve":{"path":"PATH","site":"main"}}}""");

        var scenarios = new (string Name, Func<string> Url, string? Token)[]
        {
            ("resolve (a page, cache miss)", () => $"sites/main/resolve?path={Uri.EscapeDataString(AnyPage())}", null),
            ("resolve with select", () => $"sites/main/resolve?path={Uri.EscapeDataString(AnyPage())}&select=heading,summary", null),
            ("listing: newest 20", () => "entries?site=main&type=landingPage&limit=20&select=heading", null),
            ("listing: offset 0", () => "entries?site=main&type=landingPage&limit=20&offset=0&select=heading", null),
            ("listing: offset 1 000", () => "entries?site=main&type=landingPage&limit=20&offset=1000&select=heading", null),
            ("listing: offset 10 000", () => "entries?site=main&type=landingPage&limit=20&offset=10000&select=heading", null),
            ("listing: filtered and sorted on an indexed field", () => $"entries?site=main&type=landingPage&where[readingMinutes][gte]={random.Next(0, 590)}&sort=readingMinutes&limit=20&select=heading", null),
            ("listing: children of a section", () => $"entries?site=main&type=landingPage&where[parent]={SectionId(random.Next(1, Sections + 1))}&sort=title&limit=20&select=heading", null),
            // nb falls back to en: half the pages have an nb variant, so each listing merges the two locales.
            ("listing in nb: newest 20", () => "entries?site=main&locale=nb&type=landingPage&limit=20", null),
            ("listing in nb: newest 20, selected", () => "entries?site=main&locale=nb&type=landingPage&limit=20&select=heading", null),
            ("listing in nb: offset 0", () => "entries?site=main&locale=nb&type=landingPage&limit=20&offset=0&select=heading", null),
            ("listing in nb: offset 1 000", () => "entries?site=main&locale=nb&type=landingPage&limit=20&offset=1000&select=heading", null),
            ("listing in nb: offset 10 000", () => "entries?site=main&locale=nb&type=landingPage&limit=20&offset=10000&select=heading", null),
            ("listing over all types: newest 20", () => "entries?site=main&limit=20", null),
            ("listing over several types: offset 0", () => "entries?site=main&type=landingPage,article&limit=20&offset=0&select=heading", null),
            ("listing over several types: offset 1 000", () => "entries?site=main&type=landingPage,article&limit=20&offset=1000&select=heading", null),
            ("listing over several types: offset 10 000", () => "entries?site=main&type=landingPage,article&limit=20&offset=10000&select=heading", null),
            // No index gives this order.
            ("listing: recently updated 20", () => "entries?site=main&type=landingPage&sort=-updatedAt&limit=20&select=heading", null),
            ("tree: root, depth 1", () => "sites/main/tree?depth=1&select=heading", null),
            ("batch: resolve + listing", () => "batch?q=" + batch.Replace("PATH", Uri.EscapeDataString(AnyPage()), StringComparison.Ordinal), null),
            ("search: a common and a rare word", () => $"search?site=main&q=page%20{random.Next(1, Size + 1)}&limit=10&select=heading", null),
            ("search: a word every page has", () => "search?site=main&q=page&limit=10&select=heading", null),
            ("search: a word every page has, counted", () => "search?site=main&q=page&limit=10&select=heading&count=exact", null),
            ("search: a word every page has, offset 980", () => "search?site=main&q=page&limit=10&offset=980&select=heading", null),
            ("search: a word every page has, offset 980 counted", () => "search?site=main&q=page&limit=10&offset=980&select=heading&count=exact", null),
            ("search: a word every page has, with type", () => "search?site=main&q=page&limit=10&type=landingPage&select=heading&count=exact", null),
            ("search: a word every page has, with where", () => $"search?site=main&q=page&limit=10&type=landingPage&where[readingMinutes][gte]={random.Next(0, 590)}&select=heading&count=exact", null),
            ("preview search: a word every page has, counted", () => "search?site=main&q=page&limit=10&select=heading&count=exact", token),
            ("preview resolve (a page)", () => $"sites/main/resolve?path={Uri.EscapeDataString(AnyPage())}", token),
            ("preview resolve (a drafted page)", () => $"sites/main/resolve?path=/real-{random.Next(0, 10)}", token),
            ("preview listing: filtered and sorted", () => $"entries?site=main&type=landingPage&where[readingMinutes][gte]={random.Next(0, 590)}&sort=readingMinutes&limit=20&select=heading", token),
            ("preview listing: newest 20", () => "entries?site=main&type=landingPage&limit=20&select=heading", token),
            ("preview listing: offset 0", () => "entries?site=main&type=landingPage&limit=20&offset=0&select=heading", token),
            ("preview listing: offset 1 000", () => "entries?site=main&type=landingPage&limit=20&offset=1000&select=heading", token),
            ("preview listing: offset 10 000", () => "entries?site=main&type=landingPage&limit=20&offset=10000&select=heading", token),
            ("preview listing in nb: newest 20", () => "entries?site=main&locale=nb&type=landingPage&limit=20&select=heading", token),
            ("overlapping stack: resolve (a merged page)", () => $"sites/main/resolve?path=/real-{random.Next(0, 5)}", stack),
            ("overlapping stack: resolve (a page)", () => $"sites/main/resolve?path={Uri.EscapeDataString(AnyPage())}", stack),
            ("overlapping stack: listing filtered and sorted", () => $"entries?site=main&type=landingPage&where[readingMinutes][gte]={random.Next(0, 590)}&sort=readingMinutes&limit=20&select=heading", stack),
        };
        _ = fresh;

        var report = new StringBuilder();
        report.AppendLine(CultureInfo.InvariantCulture, $"Seeded {Size} pages in {seedTime.TotalSeconds:F1} s; {Samples} samples per scenario after 100 warm-up requests; times in ms.");
        report.AppendLine("| Scenario | p50 | p95 | p99 | mean |");
        report.AppendLine("|---|---|---|---|---|");
        foreach (var (name, url, auth) in scenarios)
        {
            for (var i = 0; i < 100; i++)
            {
                await GetAsync(host, url(), auth);
            }
            var times = new List<double>(Samples);
            var budget = Stopwatch.StartNew();
            // At most a minute per scenario: a slow one reports what it measured.
            for (var i = 0; i < Samples && budget.Elapsed < TimeSpan.FromMinutes(1); i++)
            {
                var target = url();
                var watch = Stopwatch.StartNew();
                await GetAsync(host, target, auth);
                times.Add(watch.Elapsed.TotalMilliseconds);
            }
            times.Sort();
            double P(double q) => times[Math.Min(times.Count - 1, (int)Math.Ceiling(q * times.Count) - 1)];
            report.AppendLine(CultureInfo.InvariantCulture, $"| {name} | {P(0.50):F2} | {P(0.95):F2} | {P(0.99):F2} | {times.Average():F2} |{(times.Count < Samples ? $" ({times.Count} samples)" : "")}");
            if (Environment.GetEnvironmentVariable("ARONIA_PERF_OUT") is { Length: > 0 } progress)
            {
                await File.WriteAllTextAsync(progress, report.ToString(), ct);
            }
        }
        output.WriteLine(report.ToString());
        if (Environment.GetEnvironmentVariable("ARONIA_PERF_OUT") is { Length: > 0 } file)
        {
            await File.WriteAllTextAsync(file, report.ToString(), ct);
        }

        string SectionId(int s) => _sections[s - 1].ToString();
    }

    private Guid[] _sections = [];

    private static async Task GetAsync(AroniaTestHost host, string url, string? token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (token is not null)
        {
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        }
        using var response = await host.Query.SendAsync(request);
        if (response.StatusCode != HttpStatusCode.OK)
        {
            throw new InvalidOperationException($"GET {url}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        }
        await response.Content.ReadAsByteArrayAsync();
    }

    /// <summary>
    /// Writes sections /s1…/s{sectionCount} under the root and pages /s{k}/p{n} below them straight into the read model, and
    /// returns the sections' ids in order.
    /// </summary>
    internal static async Task<Guid[]> SeedAsync(AroniaTestHost host, Guid root, int size, int sectionCount, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(ct);
        // Text that doesn't compress, so that Postgres stores the documents out of line, where reading one costs most.
        var padding = PaddingBytes > 0
            ? $" || jsonb_build_object('padding', (SELECT string_agg(md5(p.n || '-' || k), '') FROM generate_series(1, {(PaddingBytes + 31) / 32}) k))"
            : "";
        var sql = $"""
            SET search_path = aronia;
            CREATE TEMP TABLE seed AS
                SELECT n, CASE WHEN n <= {sectionCount} THEN 0 ELSE ((n - {sectionCount}) % {sectionCount}) + 1 END AS section, uuidv7() AS id
                FROM generate_series(1, {sectionCount + size}) AS n;
            CREATE TEMP TABLE seed_pages AS
                SELECT s.n, s.id, s.section, coalesce(sec.id, '{root}'::uuid) AS parent,
                       CASE WHEN s.section = 0 THEN '/s' || s.n ELSE '/s' || s.section || '/p' || (s.n - {sectionCount}) END AS path,
                       CASE WHEN s.section = 0 THEN 'Section ' || s.n ELSE 'Page ' || (s.n - {sectionCount}) END AS title
                FROM seed s LEFT JOIN seed sec ON s.section > 0 AND sec.n = s.section;
            CREATE INDEX ON seed_pages (n);
            INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by, revision)
                SELECT id, 'landingPage', 'main', 'active', now(), (SELECT created_by FROM entries WHERE id = '{root}'), 1 FROM seed_pages;
            INSERT INTO placements (entry_id, parent_id, sort_key, site_id, tree_path)
                SELECT p.id, p.parent, 'b' || lpad(p.n::text, 8, '0'), 'main',
                       (SELECT tree_path FROM placements WHERE entry_id = '{root}') || CASE WHEN p.section = 0 THEN '' ELSE '/' || p.parent END || '/' || p.id
                FROM seed_pages p;
            INSERT INTO routes (site_id, locale, path, entry_id, kind, created_at)
                SELECT 'main', 'en', path, id, 'canonical', now() FROM seed_pages;
            INSERT INTO published_documents (site_id, entry_id, locale, type, visibility, doc, schema_hash, published_at, etag, parent_id, sort_key)
                SELECT 'main', p.id, 'en', 'landingPage', 'public', d.doc, (SELECT schema_hash FROM published_documents WHERE entry_id = '{root}' LIMIT 1),
                       now() - make_interval(secs => p.n), md5(d.doc::text), p.parent, 'b' || lpad(p.n::text, 8, '0')
                FROM seed_pages p, LATERAL (SELECT jsonb_build_object(
                    'id', p.id, 'type', 'landingPage', 'locale', 'en',
                    'sys', jsonb_build_object('site', 'main', 'version', p.id, 'status', 'published', 'title', p.title, 'url', p.path,
                        'createdAt', '2027-01-01T00:00:00Z', 'updatedAt', timestamptz '2027-01-01T00:00:00Z' - make_interval(secs => (p.n::bigint * 7919) % 100003), 'publishedAt', '2027-01-01T00:00:00Z',
                        'firstPublishedAt', '2027-01-01T00:00:00Z', 'parent', p.parent, 'requestedLocale', 'en'),
                    'fields', jsonb_build_object('slug', CASE WHEN p.section = 0 THEN 's' || p.n ELSE 'p' || (p.n - {sectionCount}) END, 'heading', p.title,
                        'summary', CASE WHEN p.n % 7 = 0 THEN NULL ELSE 'A summary of ' || p.title END, 'readingMinutes', p.n % 600,
                        'publishedOn', (date '2026-01-01' + (p.n % 1000))::text, 'status', 'published', 'featured', p.n % 2 = 0)){padding} AS doc) d;
            {BulkSeeds.PublishedParts("SELECT id FROM seed_pages", root.ToString())}
            """;
        await using var command = new NpgsqlCommand(sql, connection) { CommandTimeout = 600 };
        await command.ExecuteNonQueryAsync(ct);
        await using var sections = new NpgsqlCommand($"SELECT id FROM seed WHERE n <= {sectionCount} ORDER BY n", connection);
        var ids = new List<Guid>();
        await using (var reader = await sections.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                ids.Add(reader.GetGuid(0));
            }
        }
        return [.. ids];
    }

    /// <summary>
    /// An nb variant of every other seeded page (its document and route), so that a read in nb, which falls back to en, has both
    /// locales to choose between.
    /// </summary>
    internal static Task SeedVariantsAsync(AroniaTestHost host, CancellationToken ct) => ExecuteAsync(host, """
        SET search_path = aronia;
        INSERT INTO published_documents (site_id, entry_id, locale, type, visibility, doc, schema_hash, published_at, etag, parent_id, sort_key)
            SELECT d.site_id, d.entry_id, 'nb', d.type, d.visibility, v.doc, d.schema_hash, d.published_at, md5(v.doc::text), d.parent_id, d.sort_key
            FROM published_documents d,
            LATERAL (SELECT jsonb_set(jsonb_set(jsonb_set(d.doc, '{locale}', '"nb"'), '{sys,requestedLocale}', '"nb"'),
                '{fields,heading}', to_jsonb('Side ' || (d.doc -> 'fields' ->> 'heading'))) AS doc) v
            WHERE d.locale = 'en' AND d.doc -> 'sys' ->> 'url' ~ '^/s[0-9]+/p[0-9]*[02468]$';
        INSERT INTO routes (site_id, locale, path, entry_id, kind, created_at)
            SELECT site_id, 'nb', doc -> 'sys' ->> 'url', entry_id, 'canonical', now() FROM published_documents WHERE locale = 'nb' AND doc -> 'sys' ->> 'url' ~ '^/s[0-9]+/p[0-9]*[02468]$';
        """, ct);

    internal static async Task ExecuteAsync(AroniaTestHost host, string sql, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand(sql, connection) { CommandTimeout = 600 };
        await command.ExecuteNonQueryAsync(ct);
    }
}

/// <summary>The test model with a Norwegian locale on the main site, which falls back to English.</summary>
internal sealed class BilingualTestModel : IContentModel
{
    private static readonly Lazy<ContentModel> Built = new(() =>
    {
        var manifest = JsonNode.Parse(TestModel.TestModel.Model.ManifestJson)!.AsObject();
        var main = manifest["sites"]!.AsArray().Single(site => (string?)site!["id"] == "main")!;
        main["locales"] = new JsonArray("en", "nb");
        main["urlStrategy"] = "localePrefixExceptDefault";
        var hash = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(manifest.ToJsonString())));
        manifest["hash"] = hash;
        var sites = TestModel.TestModel.Model.Sites.Select(site => site.Id == "main" ? Main : site).ToList();
        return new ContentModel(manifest.ToJsonString(), hash, TestModel.TestModel.Model.Types, sites);
    });

    private static SiteDefinition Main => new("main", ["en", "nb"], UrlStrategy.LocalePrefixExceptDefault,
        new Dictionary<string, IReadOnlyList<string>> { ["en"] = [], ["nb"] = ["en"] });

    public static ContentModel Model => Built.Value;
}

/// <summary>The main site of <see cref="BilingualTestModel"/>.</summary>
internal sealed class BilingualMainSite : ISite
{
    public static SiteDefinition Definition => BilingualTestModel.Model.Sites.Single(site => site.Id == "main");
}

/// <summary>
/// How a preview stack's read time grows with its overlap (ADR 0013): N pages drafted in both the
/// shared drafts and a changeset (ARONIA_PERF_OVERLAPS, default 5,100,500), each read with the default overlay limit
/// and (above it) with the limit raised past N. Reports the median of resolve "/" and of a listing. Runs only with
/// ARONIA_PERF=1.
/// </summary>
public sealed class OverlayBenchmark(ITestOutputHelper output)
{
    [Fact]
    public async Task Overlay_latency_by_overlap()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("ARONIA_PERF") == "1", "Set ARONIA_PERF=1 to run the overlay benchmark.");
        var sizes = (Environment.GetEnvironmentVariable("ARONIA_PERF_OVERLAPS") ?? "5,100,500").Split(',').Select(n => int.Parse(n, CultureInfo.InvariantCulture)).ToList();
        var report = new StringBuilder("| overlapping entries | overlay limit | resolve / (median ms) | listing (median ms) |\n|---|---|---|---|\n");
        foreach (var size in sizes)
        {
            foreach (var limit in size > Query.QueryOptions.DefaultOverlayLimit ? new[] { Query.QueryOptions.DefaultOverlayLimit, size } : [Query.QueryOptions.DefaultOverlayLimit])
            {
                await using var host = await Hosts.StartAsync(new Dictionary<string, string?> { ["Aronia:Query:OverlayLimit"] = limit.ToString(CultureInfo.InvariantCulture) });
                var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
                var changeset = await Cs.CreateAsync(host, "Overlap");
                for (var i = 0; i < size; i++)
                {
                    var id = await Entries.CreateAndPublishAsync(host, Entries.LandingPage($"p-{i}", $"Page {i}", site: "main", parent: root));
                    (await Cs.PatchAsync(host, id, null, new JsonObject { ["summary"] = "Shared" })).Expect(HttpStatusCode.OK);
                    (await Cs.PatchAsync(host, id, changeset, new JsonObject { ["heading"] = "From the changeset" })).Expect(HttpStatusCode.OK);
                }
                var token = await PreviewTests.PreviewTokenAsync(host, "main", shared: true, changeset);
                async Task<double> MedianAsync(string url)
                {
                    var times = new List<double>();
                    for (var s = 0; s < 21; s++)
                    {
                        var started = Stopwatch.GetTimestamp();
                        (await host.Query.GetJson(url, PreviewTests.With(token))).Expect(HttpStatusCode.OK);
                        times.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                    }
                    return times.Skip(1).Order().ElementAt(10);
                }
                var resolve = await MedianAsync("sites/main/resolve?path=/");
                var listing = await MedianAsync("entries?site=main&type=landingPage&limit=20&select=heading,summary");
                report.Append(CultureInfo.InvariantCulture, $"| {size} | {limit} | {resolve:F1} | {listing:F1} |\n");
                output.WriteLine($"{size} overlapping, limit {limit}: resolve {resolve:F1} ms, listing {listing:F1} ms");
            }
        }
        output.WriteLine(report.ToString());
        if (Environment.GetEnvironmentVariable("ARONIA_PERF_OUT") is { Length: > 0 } file)
        {
            await File.WriteAllTextAsync(file, report.ToString(), TestContext.Current.CancellationToken);
        }
    }
}

/// <summary>
/// <c>where[ancestor]</c> published and through a preview stack (shared drafts and a changeset that creates a page with a
/// child under a section and moves a page there), over the latency harness's tree (home, 100 sections, pages; depth 3)
/// at ARONIA_PERF_ANCESTOR_SIZES pages (default 20000,100000), then again with a big shared drafts layer. Reports medians.
/// Runs only with ARONIA_PERF=1.
/// </summary>
public sealed class AncestorBenchmark(ITestOutputHelper output)
{
    [Fact]
    public async Task Ancestor_latency_published_and_in_preview()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("ARONIA_PERF") == "1", "Set ARONIA_PERF=1 to run the ancestor benchmark.");
        var ct = TestContext.Current.CancellationToken;
        var sizes = (Environment.GetEnvironmentVariable("ARONIA_PERF_ANCESTOR_SIZES") ?? "20000,100000").Split(',').Select(n => int.Parse(n, CultureInfo.InvariantCulture)).ToList();
        var report = new StringBuilder("| pages | stack | read | published (median ms) | preview (median ms) |\n|---|---|---|---|---|\n");
        foreach (var size in sizes)
        {
            await using var host = await Hosts.StartAsync();
            var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
            var sections = await LatencyBenchmark.SeedAsync(host, Guid.Parse(root), size, 100, ct);
            await LatencyBenchmark.ExecuteAsync(host, "ANALYZE", ct);
            var section = sections[0].ToString();
            var changeset = await Cs.CreateAsync(host, "Docs");
            var fresh = Entries.LandingPage("fresh", "Fresh", site: "main", parent: section);
            fresh["changeset"] = changeset;
            var page = await Entries.CreateAsync(host, fresh);
            var child = Entries.LandingPage("fresh-child", "Fresh child", site: "main", parent: page);
            child["changeset"] = changeset;
            await Entries.CreateAsync(host, child);
            var moved = (string)(await host.Query.GetJson($"entries?site=main&where[parent]={sections[1]}&limit=1")).Expect(HttpStatusCode.OK).Json["items"]![0]!["id"]!;
            (await Routes.MoveAsync(host, moved, new JsonObject { ["parent"] = section, ["changeset"] = changeset })).Expect(HttpStatusCode.OK);
            var shared = await Entries.CreateAsync(host, Entries.LandingPage("shared", "Shared", site: "main", parent: section));
            _ = shared;
            var token = await PreviewTests.PreviewTokenAsync(host, "main", shared: true, changeset);
            // The median, or the problem's reason (a query timeout) when a read fails.
            async Task<string> MedianAsync(string url, string? bearer)
            {
                var times = new List<double>();
                for (var s = 0; s < 24; s++)
                {
                    var started = Stopwatch.GetTimestamp();
                    var reply = await host.Query.GetJson(url, bearer is null ? null : PreviewTests.With(bearer));
                    if (reply.Status != HttpStatusCode.OK)
                    {
                        return $"{(int)reply.Status} {(string?)reply.Json["reason"]}";
                    }
                    times.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                }
                return times.Skip(3).Order().ElementAt(10).ToString("F1", CultureInfo.InvariantCulture);
            }
            var reads = new[]
            {
                ("ancestor=section, limit 20", $"entries?site=main&where[ancestor]={section}&limit=20&select=heading"),
                ("ancestor=section, count=exact", $"entries?site=main&where[ancestor]={section}&limit=20&count=exact&select=heading"),
                ("ancestor=home, count=exact", $"entries?site=main&where[ancestor]={root}&limit=20&count=exact&select=heading"),
            };
            async Task MeasureAsync(string stackName)
            {
                foreach (var (name, url) in reads)
                {
                    var published = await MedianAsync(url, null);
                    var preview = await MedianAsync(url, token);
                    report.Append(CultureInfo.InvariantCulture, $"| {size} | {stackName} | {name} | {published} | {preview} |\n");
                    if (Environment.GetEnvironmentVariable("ARONIA_PERF_OUT") is { Length: > 0 } progress)
                    {
                        await File.WriteAllTextAsync(progress, report.ToString(), ct);
                    }
                }
            }
            await MeasureAsync("small");

            // A big shared drafts layer: ARONIA_PERF_ANCESTOR_DRAFTS (default 2000) drafts, half seeded pages edited in
            // place, a quarter new pages under the sections, a quarter products (site pages outside the tree).
            var drafts = int.TryParse(Environment.GetEnvironmentVariable("ARONIA_PERF_ANCESTOR_DRAFTS"), out var d) ? d : 2000;
            var edited = new List<Guid>();
            await using (var connection = new NpgsqlConnection(host.ConnectionString))
            {
                await connection.OpenAsync(ct);
                await using var command = new NpgsqlCommand($"SELECT entry_id FROM aronia.placements WHERE parent_id = ANY($1) ORDER BY entry_id LIMIT {drafts / 2}", connection);
                command.Parameters.Add(new NpgsqlParameter { Value = sections });
                await using var reader = await command.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    edited.Add(reader.GetGuid(0));
                }
            }
            foreach (var id in edited)
            {
                (await Cs.PatchAsync(host, id.ToString(), null, new JsonObject { ["heading"] = "Drafted" })).Expect(HttpStatusCode.OK);
            }
            for (var i = 0; i < drafts / 4; i++)
            {
                await Entries.CreateAsync(host, Entries.LandingPage($"draft-{i}", $"Draft {i}", site: "main", parent: sections[i % sections.Length].ToString()));
            }
            var category = await Entries.CreateAndPublishAsync(host, new JsonObject
            {
                ["type"] = "category", ["fields"] = new JsonObject { ["name"] = "Things", ["slug"] = "things" },
            });
            for (var i = 0; i < drafts / 4; i++)
            {
                await Entries.CreateAsync(host, new JsonObject
                {
                    ["type"] = "product", ["site"] = "main",
                    ["fields"] = new JsonObject { ["name"] = $"Product {i}", ["slug"] = $"product-{i}", ["category"] = category },
                });
            }
            await LatencyBenchmark.ExecuteAsync(host, "ANALYZE", ct);
            token = await PreviewTests.PreviewTokenAsync(host, "main", shared: true, changeset);
            await MeasureAsync($"{drafts} shared drafts");
        }
        output.WriteLine(report.ToString());
        if (Environment.GetEnvironmentVariable("ARONIA_PERF_OUT") is { Length: > 0 } file)
        {
            await File.WriteAllTextAsync(file, report.ToString(), ct);
        }
    }
}
