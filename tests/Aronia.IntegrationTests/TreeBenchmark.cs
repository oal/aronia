using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Aronia.Postgres;
using Aronia.Query;
using Aronia.Schema;
using Aronia.Storage;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// The paged tree and the routes listing on the spike's shapes (docs/perf/v1-readiness.md, findings 3 and 19): the walk's
/// statement time (<c>EXPLAIN ANALYZE</c>, JIT off, best of five) and a page's time through the engine (the walk, the
/// documents and shaping, in process; p50 of 15) for pages of 500. Runs only with <c>ARONIA_PERF=1</c>.
/// </summary>
public sealed class TreeBenchmark(ITestOutputHelper output)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static void SkipUnlessEnabled() =>
        Assert.SkipUnless(Environment.GetEnvironmentVariable("ARONIA_PERF") == "1", "Set ARONIA_PERF=1 to measure the tree and the routes listing.");

    private const int Page = 500;

    /// <summary>
    /// <paramref name="parents"/> live pages under <paramref name="root"/>, each with <paramref name="children"/> (live in
    /// en, with canonical routes), straight into the tables; sort keys follow their numbers.
    /// </summary>
    private static async Task SeedGridAsync(AroniaTestHost host, string root, int parents, int children)
    {
        static string Document(string id, string n, string parent) => $"""
            jsonb_build_object('id', {id}, 'type', 'landingPage', 'locale', 'en',
                'sys', jsonb_build_object('site', 'main', 'version', {id}, 'status', 'published', 'title', 'Page ' || {n}, 'url', '/p' || {id},
                    'createdAt', '2027-01-01T00:00:00Z', 'updatedAt', '2027-01-01T00:00:00Z', 'publishedAt', '2027-01-01T00:00:00Z',
                    'firstPublishedAt', '2027-01-01T00:00:00Z', 'parent', {parent}, 'requestedLocale', 'en'),
                'fields', jsonb_build_object('slug', 'p' || {id}, 'heading', 'Page ' || {n}))
            """;
        await SqlAsync(host, $"""
            CREATE TEMP TABLE seed_p AS SELECT n, uuidv7() AS id FROM generate_series(1, {parents}) AS n;
            CREATE TEMP TABLE seed_c AS SELECT c.n, uuidv7() AS id, p.id AS parent, p.n AS pn FROM seed_p p, generate_series(1, {children}) AS c(n);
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
                FROM (SELECT id, n, '{root}'::uuid AS parent, {Document("id", "n", $"'{root}'")} AS doc FROM seed_p
                      UNION ALL SELECT id, n, parent, {Document("id", "pn || '.' || n", "parent")} AS doc FROM seed_c) s;
            {BulkSeeds.PublishedParts("SELECT id FROM seed_p UNION ALL SELECT id FROM seed_c", root)}
            DROP TABLE seed_p;
            DROP TABLE seed_c;
            """);
        await VacuumAsync(host);
    }

    /// <summary>Pages given as (id, parent index, sort key), the first under <paramref name="root"/>; written as <see cref="SeedGridAsync"/> does.</summary>
    private static async Task<Guid[]> SeedPagesAsync(AroniaTestHost host, string root, IReadOnlyList<(int Parent, string Key)> pages)
    {
        var ids = pages.Select(_ => Guid.CreateVersion7()).ToArray();
        var parents = pages.Select(p => p.Parent < 0 ? Guid.Parse(root) : ids[p.Parent]).ToArray();
        var paths = new string[pages.Count];
        await using var connection = new NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(Ct);
        var rootPath = (string)(await new NpgsqlCommand($"SELECT tree_path FROM aronia.placements WHERE entry_id = '{root}'", connection).ExecuteScalarAsync(Ct))!;
        for (var i = 0; i < pages.Count; i++)
        {
            paths[i] = (pages[i].Parent < 0 ? rootPath : paths[pages[i].Parent]) + "/" + ids[i];
        }
        await using var batch = new NpgsqlBatch(connection);
        batch.BatchCommands.Add(new NpgsqlBatchCommand("SET search_path = aronia"));
        var entries = new NpgsqlBatchCommand($"INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by, revision) SELECT id, 'landingPage', 'main', 'active', now(), (SELECT created_by FROM entries WHERE id = '{root}'), 1 FROM unnest($1::uuid[]) AS id");
        entries.Parameters.Add(Sql.UuidArray(ids));
        batch.BatchCommands.Add(entries);
        var placements = new NpgsqlBatchCommand("INSERT INTO placements (entry_id, parent_id, sort_key, site_id, tree_path) SELECT id, parent, key, 'main', path FROM unnest($1::uuid[], $2::uuid[], $3::text[], $4::text[]) AS p(id, parent, key, path)");
        placements.Parameters.AddRange((NpgsqlParameter[])[Sql.UuidArray(ids), Sql.UuidArray(parents), Sql.TextArray(pages.Select(p => p.Key)), Sql.TextArray(paths)]);
        batch.BatchCommands.Add(placements);
        var docs = new NpgsqlBatchCommand($"""
            INSERT INTO published_documents (site_id, entry_id, locale, type, visibility, doc, schema_hash, published_at, etag, parent_id, sort_key)
            SELECT 'main', id, 'en', 'landingPage', 'public',
                   jsonb_build_object('id', id, 'type', 'landingPage', 'locale', 'en',
                       'sys', jsonb_build_object('site', 'main', 'version', id, 'status', 'published', 'title', 'Page', 'url', '/p' || id,
                           'createdAt', '2027-01-01T00:00:00Z', 'updatedAt', '2027-01-01T00:00:00Z', 'publishedAt', '2027-01-01T00:00:00Z',
                           'firstPublishedAt', '2027-01-01T00:00:00Z', 'parent', parent, 'requestedLocale', 'en'),
                       'fields', jsonb_build_object('slug', 'p' || id, 'heading', 'Page')),
                   (SELECT schema_hash FROM published_documents WHERE entry_id = '{root}' LIMIT 1), now(), md5(id::text), parent, key
            FROM unnest($1::uuid[], $2::uuid[], $3::text[]) AS d(id, parent, key)
            """);
        docs.Parameters.AddRange((NpgsqlParameter[])[Sql.UuidArray(ids), Sql.UuidArray(parents), Sql.TextArray(pages.Select(p => p.Key))]);
        batch.BatchCommands.Add(docs);
        var parts = new NpgsqlBatchCommand(BulkSeeds.PublishedParts("SELECT unnest($1::uuid[])", root));
        parts.Parameters.Add(Sql.UuidArray(ids));
        batch.BatchCommands.Add(parts);
        await batch.ExecuteNonQueryAsync(Ct);
        await VacuumAsync(host);
        return ids;
    }

    private static async Task SqlAsync(AroniaTestHost host, string sql)
    {
        await using var connection = new NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand("SET search_path = aronia; " + sql, connection) { CommandTimeout = 1200 };
        await command.ExecuteNonQueryAsync(Ct);
    }

    private static async Task VacuumAsync(AroniaTestHost host)
    {
        await using var connection = new NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(Ct);
        foreach (var table in new[] { "published_documents", "placements", "routes", "entries" })
        {
            await using var command = new NpgsqlCommand($"VACUUM ANALYZE aronia.{table}", connection) { CommandTimeout = 1200 };
            await command.ExecuteNonQueryAsync(Ct);
        }
    }

    private static TreeQuery Query(Guid? root, int depth = QueryEngine.MaxTreeDepth, TreePosition? after = null, int limit = Page) =>
        new(ReadSource.Published, "main", "en", root, depth, limit, QueryOptions.DefaultTreeBudget, [Reader.PublicVisibility], ["landingPage"]) { After = after };

    /// <summary>The walk's positions page by page through the store (the first page's is null).</summary>
    private static async Task<List<TreePosition?>> PositionsAsync(AroniaTestHost host, TreeQuery query, int pages = int.MaxValue)
    {
        var store = host.Services.GetRequiredService<IStorage>().Query;
        var positions = new List<TreePosition?> { null };
        for (var page = await store.GetTreePageAsync(query, Ct); page.Next is { } next && positions.Count < pages; page = await store.GetTreePageAsync(query with { After = next }, Ct))
        {
            positions.Add(next);
        }
        return positions;
    }

    /// <summary>The walk's statement for a query: <c>EXPLAIN ANALYZE</c>'s execution time, best of five, and the iterations it took.</summary>
    private static async Task<(double Ms, int Items)> StatementAsync(AroniaTestHost host, TreeQuery query)
    {
        await using var connection = new NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(Ct);
        await using (var setup = new NpgsqlCommand("SET search_path = aronia; SET jit = off", connection))
        {
            await setup.ExecuteNonQueryAsync(Ct);
        }
        var best = double.MaxValue;
        for (var run = 0; run < 5; run++)
        {
            await using var command = new NpgsqlCommand("EXPLAIN (ANALYZE, TIMING OFF) " + TreeSql.Published, connection) { CommandTimeout = 600 };
            var after = query.After;
            command.Parameters.AddRange((NpgsqlParameter[])[
                Sql.Text(query.SiteId), Sql.Text(query.Locale), query.Visibility is null ? Sql.NullTextArray() : Sql.TextArray(query.Visibility), Sql.Uuid(query.Root),
                Sql.Int(query.Depth), Sql.Int(query.Limit), Sql.Int(query.Budget),
                after is null ? Sql.NullTextArray() : Sql.TextArray(after.Keys), after is null ? Sql.NullUuidArray() : Sql.UuidArray(after.Ids),
                Sql.Bool(after?.Inclusive ?? false), Sql.Text(after?.ScanKey), Sql.Uuid(after?.ScanId)]);
            await using var reader = await command.ExecuteReaderAsync(Ct);
            while (await reader.ReadAsync(Ct))
            {
                var line = reader.GetString(0);
                if (line.StartsWith("Execution Time:", StringComparison.Ordinal))
                {
                    best = Math.Min(best, double.Parse(line.Split(' ')[2], CultureInfo.InvariantCulture));
                }
            }
        }
        var items = (await host.Services.GetRequiredService<IStorage>().Query.GetTreePageAsync(query, Ct)).Items.Count;
        return (best, items);
    }

    private static (QueryEngine Engine, ReadScope Scope) Engine(AroniaTestHost host) =>
        (host.Services.GetRequiredService<QueryEngine>(),
         new ReadScope(ReadSource.Published, host.Services.GetRequiredService<SchemaRegistry>().FindServedSite("main")!, Reader.Anonymous));

    /// <summary>A page through the engine (walk, documents, shaping): p50 of 15 after a warm-up, and the page.</summary>
    private static async Task<(double Ms, JsonObject Body)> EnginePageAsync(AroniaTestHost host, TreeRequest request)
    {
        var (engine, scope) = Engine(host);
        var times = new List<double>();
        JsonObject? body = null;
        for (var run = 0; run < 16; run++)
        {
            var started = Stopwatch.GetTimestamp();
            var result = await engine.TreeAsync(scope with { Cache = new QueryCache() }, request, Ct);
            if (run > 0)
            {
                times.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            }
            body = result.Body ?? throw new InvalidOperationException(result.Problem?.Detail);
        }
        times.Sort();
        return (times[times.Count / 2], body!);
    }

    /// <summary>Every page of the walk through the engine: pages, items, total time and the cursors.</summary>
    private static async Task<(int Pages, int Items, double Seconds, List<string?> Cursors)> WalkAsync(AroniaTestHost host, TreeRequest request)
    {
        var (engine, scope) = Engine(host);
        var cursors = new List<string?> { null };
        var items = 0;
        var started = Stopwatch.GetTimestamp();
        for (string? cursor = null; ;)
        {
            var body = (await engine.TreeAsync(scope with { Cache = new QueryCache() }, request with { Cursor = cursor }, Ct)).Body!;
            items += body["items"]!.AsArray().Count;
            cursor = (string?)body["next"];
            if (cursor is null)
            {
                break;
            }
            cursors.Add(cursor);
        }
        return (cursors.Count, items, Stopwatch.GetElapsedTime(started).TotalSeconds, cursors);
    }

    private void Report(string what, double ms, string? extra = null) =>
        output.WriteLine($"{what}: {ms.ToString("F1", CultureInfo.InvariantCulture)} ms{(extra is null ? "" : " " + extra)}");

    [Fact]
    public async Task A_site_of_100_000_pages()
    {
        SkipUnlessEnabled();
        await using var host = await Hosts.StartAsync();
        var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        var seeded = Stopwatch.StartNew();
        await SeedGridAsync(host, root, 100, 1000);
        output.WriteLine($"Seeded 100 × 1 000 pages in {seeded.Elapsed.TotalSeconds:F1} s");

        // The whole site, page by page through the engine.
        var request = new TreeRequest { Limit = Page, Select = "heading" };
        var walk = await WalkAsync(host, request);
        output.WriteLine($"Whole site: {walk.Items} pages in {walk.Pages} pages of {Page}, {walk.Seconds:F2} s through the engine");
        var positions = await PositionsAsync(host, Query(null));
        foreach (var (name, index) in new[] { ("first", 0), ("middle", positions.Count / 2), ("last", positions.Count - 1) })
        {
            var statement = await StatementAsync(host, Query(null, after: positions[index]));
            var engine = await EnginePageAsync(host, request with { Cursor = walk.Cursors[index] });
            Report($"100k site, {name} page: statement", statement.Ms, $"({statement.Items} items); engine p50 {engine.Ms:F1} ms");
        }
        output.WriteLine($"Cursor: {walk.Cursors[1]!.Length} characters at depth 1 (a section's child)");

        // Expand on click: a section's children (root + depth 1).
        var first = (await EnginePageAsync(host, new TreeRequest { Depth = 1, Limit = 50, Select = "heading" })).Body;
        var sectionId = (string)first["items"]![1]!["id"]!;
        var click = await EnginePageAsync(host, new TreeRequest { Root = Guid.Parse(sectionId), Depth = 1, Limit = 50, Select = "heading" });
        Report("A section's first 50 children (root + depth 1): engine p50", click.Ms);
        var rootDepth1 = await EnginePageAsync(host, new TreeRequest { Depth = 1, Limit = Page, Select = "heading" });
        Report("The root and its 100 sections (depth 1, a page of 500): engine p50", rootDepth1.Ms);

        // The routes listing: pages of 500 by locale and entry id.
        var (engineRef, scope) = Engine(host);
        var routeCursors = new List<string?> { null };
        var routeStarted = Stopwatch.GetTimestamp();
        for (string? cursor = null; ;)
        {
            var body = (await engineRef.RoutesAsync(scope, "en", Page, cursor, Ct)).Body!;
            cursor = (string?)body["next"];
            if (cursor is null)
            {
                break;
            }
            routeCursors.Add(cursor);
        }
        output.WriteLine($"Routes: {routeCursors.Count} pages of {Page} in {Stopwatch.GetElapsedTime(routeStarted).TotalSeconds:F2} s");
        foreach (var (name, index) in new[] { ("first", 0), ("middle", routeCursors.Count / 2), ("last", routeCursors.Count - 1) })
        {
            var times = new List<double>();
            for (var run = 0; run < 16; run++)
            {
                var started = Stopwatch.GetTimestamp();
                await engineRef.RoutesAsync(scope, "en", Page, routeCursors[index], Ct);
                if (run > 0)
                {
                    times.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                }
            }
            times.Sort();
            Report($"Routes, {name} page of {Page} (en): engine p50", times[times.Count / 2]);
            var all = new List<double>();
            for (var run = 0; run < 16; run++)
            {
                var started = Stopwatch.GetTimestamp();
                await engineRef.RoutesAsync(scope, null, Page, null, Ct);
                if (run > 0)
                {
                    all.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                }
            }
            all.Sort();
            if (index == 0)
            {
                Report($"Routes, first page of {Page} (all locales): engine p50", all[all.Count / 2]);
            }
        }

        // A preview stack: a changeset creating 310 pages under the sections (310 tree rows of its own).
        var changeset = await Cs.CreateAsync(host);
        var sections = first["items"]!.AsArray().Skip(1).Select(i => (string)i!["id"]!).ToList();
        for (var i = 0; i < 310; i++)
        {
            var body = Entries.LandingPage($"fresh-{i}", $"Fresh {i}", site: "main", parent: sections[i % sections.Count]);
            body["changeset"] = changeset;
            await Entries.CreateAsync(host, body);
        }
        var token = await PreviewTests.PreviewTokenAsync(host, "main", shared: true, changeset);
        var store = host.Services.GetRequiredService<IStorage>().Query;
        foreach (var (name, source) in new (string, ReadSource)[] { ("published", ReadSource.Published), ("stack", new StackSource([StackSource.SharedLayer, Guid.Parse(changeset)])) })
        {
            foreach (var limit in new[] { 50, Page })
            {
                var times = new List<double>();
                for (var run = 0; run < 16; run++)
                {
                    var started = Stopwatch.GetTimestamp();
                    await store.GetTreePageAsync(Query(null, limit: limit) with { Source = source, Visibility = name == "stack" ? null : [Reader.PublicVisibility] }, Ct);
                    if (run > 0)
                    {
                        times.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                    }
                }
                times.Sort();
                Report($"Store, {name}, first page of {limit} (stack rows, walk, documents): p50", times[times.Count / 2]);
            }
        }
        foreach (var limit in new[] { 50, Page })
        {
            var published = new List<double>();
            for (var run = 0; run < 16; run++)
            {
                var started = Stopwatch.GetTimestamp();
                (await host.Query.GetJson($"sites/main/tree?limit={limit}&select=heading")).Expect(HttpStatusCode.OK);
                if (run > 0)
                {
                    published.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                }
            }
            published.Sort();
            Report($"Published, first page of {limit} over HTTP: p50", published[published.Count / 2]);
            var times = new List<double>();
            for (var run = 0; run < 16; run++)
            {
                var started = Stopwatch.GetTimestamp();
                (await host.Query.GetJson($"sites/main/tree?limit={limit}&select=heading", PreviewTests.With(token))).Expect(HttpStatusCode.OK);
                if (run > 0)
                {
                    times.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                }
            }
            times.Sort();
            Report($"Preview stack with 310 pages of its own, first page of {limit} over HTTP: p50", times[times.Count / 2]);
        }
    }

    /// <summary>
    /// A stack's rows over the 100 × 100 grid (<paramref name="count"/>): every other one a published page it overrides
    /// (same place), the rest pages of its own between published siblings, spread over the sections.
    /// </summary>
    private static async Task<(List<(Guid Id, Guid? Parent, string SortKey, string Visibility)> Rows, List<Guid> Overridden)> StackRowsAsync(AroniaTestHost host, int count)
    {
        var children = new List<(Guid Id, Guid Parent, string Key)>();
        await using var connection = new NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(Ct);
        await using (var command = new NpgsqlCommand(
            "SELECT p.entry_id, p.parent_id, p.sort_key FROM aronia.placements p JOIN aronia.placements s ON s.entry_id = p.parent_id WHERE s.parent_id IS NOT NULL ORDER BY p.entry_id", connection))
        await using (var reader = await command.ExecuteReaderAsync(Ct))
        {
            while (await reader.ReadAsync(Ct))
            {
                children.Add((reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2)));
            }
        }
        var rows = new List<(Guid, Guid?, string, string)>();
        var overridden = new List<Guid>();
        for (var i = 0; i < count; i++)
        {
            var child = children[i * 7919 % children.Count];
            if (i % 2 == 0 && !overridden.Contains(child.Id))
            {
                overridden.Add(child.Id);
                rows.Add((child.Id, child.Parent, child.Key, "public"));
            }
            else
            {
                rows.Add((Guid.CreateVersion7(), child.Parent, child.Key + "V" + i.ToString(CultureInfo.InvariantCulture), "public"));
            }
        }
        return (rows, overridden);
    }

    [Fact]
    public async Task A_preview_stack_of_up_to_5_000_rows_over_10_000_pages()
    {
        // Finding 2 of the paged tree's review: a stack's rows were a CTE without an index, read in full by every window,
        // probe and EXISTS of the walk, and the published side left out the stack's ids with "<> ALL", linear per row.
        SkipUnlessEnabled();
        await using var host = await Hosts.StartAsync();
        var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        await SeedGridAsync(host, root, 100, 100);
        foreach (var count in new[] { 0, 300, 2_000, 5_000 })
        {
            var (rows, overridden) = await StackRowsAsync(host, count);
            await using var connection = new NpgsqlConnection(host.ConnectionString);
            await connection.OpenAsync(Ct);
            await using (var setup = new NpgsqlCommand("SET search_path = aronia; SET jit = off", connection))
            {
                await setup.ExecuteNonQueryAsync(Ct);
            }
            var (load, planning, execution) = (double.MaxValue, double.MaxValue, double.MaxValue);
            var items = 0;
            for (var run = 0; run < 5; run++)
            {
                await using var transaction = await connection.BeginTransactionAsync(Ct);
                var started = Stopwatch.GetTimestamp();
                await TreeSql.LoadStackAsync(connection, transaction, rows, overridden, Ct);
                load = Math.Min(load, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                var query = Query(null);
                await using (var command = new NpgsqlCommand("EXPLAIN (ANALYZE, TIMING OFF) " + TreeSql.Stack, connection, transaction) { CommandTimeout = 600 })
                {
                    command.Parameters.AddRange((NpgsqlParameter[])[
                        Sql.Text(query.SiteId), Sql.Text(query.Locale), Sql.NullTextArray(), Sql.Uuid(null), Sql.Int(query.Depth), Sql.Int(query.Limit), Sql.Int(query.Budget),
                        Sql.NullTextArray(), Sql.NullUuidArray(), Sql.Bool(false), Sql.Text(null), Sql.Uuid(null)]);
                    await using var reader = await command.ExecuteReaderAsync(Ct);
                    while (await reader.ReadAsync(Ct))
                    {
                        var line = reader.GetString(0).Split(' ');
                        if (line[0] == "Planning")
                        {
                            planning = Math.Min(planning, double.Parse(line[2], CultureInfo.InvariantCulture));
                        }
                        else if (line[0] == "Execution")
                        {
                            execution = Math.Min(execution, double.Parse(line[2], CultureInfo.InvariantCulture));
                        }
                    }
                }
                await using (var count500 = new NpgsqlCommand(TreeSql.Stack, connection, transaction))
                {
                    count500.Parameters.AddRange((NpgsqlParameter[])[
                        Sql.Text(query.SiteId), Sql.Text(query.Locale), Sql.NullTextArray(), Sql.Uuid(null), Sql.Int(query.Depth), Sql.Int(query.Limit), Sql.Int(query.Budget),
                        Sql.NullTextArray(), Sql.NullUuidArray(), Sql.Bool(false), Sql.Text(null), Sql.Uuid(null)]);
                    await using var reader = await count500.ExecuteReaderAsync(Ct);
                    items = 0;
                    while (await reader.ReadAsync(Ct))
                    {
                        items += reader.GetString(0) == "item" ? 1 : 0;
                    }
                }
                await transaction.RollbackAsync(Ct);
            }
            Report($"Stack of {count} rows over 10 100 pages, first page of {Page}: statement", execution,
                $"({items} items); planning {planning.ToString("F1", CultureInfo.InvariantCulture)} ms; loading the rows {load.ToString("F1", CultureInfo.InvariantCulture)} ms");
        }
    }

    [Fact]
    public async Task A_wide_and_deep_shape_of_960_000_pages()
    {
        SkipUnlessEnabled();
        await using var host = await Hosts.StartAsync();
        var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        var seeded = Stopwatch.StartNew();
        await SeedGridAsync(host, root, 1200, 800);
        output.WriteLine($"Seeded 1 200 × 800 pages in {seeded.Elapsed.TotalSeconds:F1} s");
        foreach (var depth in new[] { 1, 2, 3 })
        {
            var statement = await StatementAsync(host, Query(null, depth));
            var engine = await EnginePageAsync(host, new TreeRequest { Depth = depth, Limit = Page, Select = "heading" });
            Report($"1 200 × 800, depth {depth}, first page: statement", statement.Ms, $"({statement.Items} items); engine p50 {engine.Ms:F1} ms");
        }
        // A section in the middle and the page after the cut through it.
        var positions = await PositionsAsync(host, Query(null, 2), pages: 900);
        var middle = await StatementAsync(host, Query(null, 2, positions[^1]));
        Report($"1 200 × 800, depth 2, page {positions.Count}: statement", middle.Ms, $"({middle.Items} items)");
        var walk = await WalkAsync(host, new TreeRequest { Depth = 2, Limit = Page, Select = "heading" });
        output.WriteLine($"1 200 × 800, depth 2, whole walk: {walk.Items} pages in {walk.Pages} pages of {Page}, {walk.Seconds:F1} s through the engine");
    }

    [Fact]
    public async Task A_partly_translated_locale_and_the_budgets_worst_case()
    {
        SkipUnlessEnabled();
        // 100 sections of 3 000 children, only the first section's children live in the locale: the walk returns the first
        // section's children, then steps over the other sections (live, no children live).
        await using (var host = await Hosts.StartAsync())
        {
            var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
            await SeedGridAsync(host, root, 100, 3000);
            await SqlAsync(host, "DELETE FROM published_documents WHERE doc -> 'fields' ->> 'heading' LIKE 'Page %.%' AND doc -> 'fields' ->> 'heading' NOT LIKE 'Page 1.%'");
            await VacuumAsync(host);
            var positions = await PositionsAsync(host, Query(null));
            var firstPage = await StatementAsync(host, Query(null));
            Report("Partly translated (100 × 3 000, one section's children live), first page: statement", firstPage.Ms, $"({firstPage.Items} items)");
            // The page after the first section's children: the other 99 sections.
            var after = await StatementAsync(host, Query(null, after: positions[^1]));
            Report($"Partly translated, last page ({positions.Count} pages in all): statement", after.Ms, $"({after.Items} items)");
            var walk = await WalkAsync(host, new TreeRequest { Limit = Page, Select = "heading" });
            output.WriteLine($"Partly translated, whole walk: {walk.Items} pages in {walk.Pages} requests, {walk.Seconds * 1000:F0} ms through the engine");
        }
        // 2 100 sections of 100 children, none of the children live in the locale: every section is stepped over with a
        // probe that finds nothing.
        await using (var host = await Hosts.StartAsync())
        {
            var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
            await SeedGridAsync(host, root, 2100, 100);
            await SqlAsync(host, "DELETE FROM published_documents WHERE doc -> 'fields' ->> 'heading' LIKE 'Page %.%'");
            await VacuumAsync(host);
            var firstPage = await StatementAsync(host, Query(null));
            Report("Budget worst case (2 100 sections, no child live), first page: statement", firstPage.Ms, $"({firstPage.Items} items)");
            var engine = await EnginePageAsync(host, new TreeRequest { Limit = Page, Select = "heading" });
            Report("Budget worst case, first page: engine p50", engine.Ms);
        }
    }

    [Fact]
    public async Task A_deep_tree_and_a_bushy_one()
    {
        SkipUnlessEnabled();
        await using var host = await Hosts.StartAsync();
        var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        // A chain 60 deep, each level with 5 leaves after the chain's next page.
        var pages = new List<(int Parent, string Key)>();
        var previous = -1;
        for (var level = 0; level < 60; level++)
        {
            pages.Add((previous, "a"));
            var chain = pages.Count - 1;
            for (var leaf = 0; leaf < 5; leaf++)
            {
                pages.Add((chain, "b" + leaf));
            }
            previous = chain;
        }
        var ids = await SeedPagesAsync(host, root, pages);
        var chainRoot = ids[0];
        // A page of 41 from the chain's top ends at depth 40; the next page resumes there.
        var first = await EnginePageAsync(host, new TreeRequest { Root = chainRoot, Limit = 41, Select = "heading" });
        var cursor = (string)first.Body["next"]!;
        var positions = await PositionsAsync(host, Query(chainRoot, limit: 41), pages: 2);
        var resumed = await StatementAsync(host, Query(chainRoot, after: positions[1]));
        var engine = await EnginePageAsync(host, new TreeRequest { Root = chainRoot, Limit = Page, Select = "heading", Cursor = cursor });
        Report("Cursor at depth 40, the next page of 500: statement", resumed.Ms, $"({resumed.Items} items); engine p50 {engine.Ms:F1} ms; cursor {cursor.Length} characters");
        var depthLimit = await StatementAsync(host, Query(chainRoot, 64));
        Report("The chain from its top, a page of 500: statement", depthLimit.Ms, $"({depthLimit.Items} items)");

        // A ternary tree 7 levels deep (3 279 pages): a page of 500 descends into a page with children at every step.
        var bushy = new List<(int Parent, string Key)>();
        bushy.Add((-1, "c"));
        var frontier = new List<int> { 0 };
        for (var level = 1; level < 8; level++)
        {
            var next = new List<int>();
            foreach (var parent in frontier)
            {
                for (var k = 0; k < 3; k++)
                {
                    bushy.Add((parent, "k" + k));
                    next.Add(bushy.Count - 1);
                }
            }
            frontier = next;
        }
        var bushyIds = await SeedPagesAsync(host, root, bushy);
        var bushyPage = await StatementAsync(host, Query(bushyIds[0]));
        var bushyEngine = await EnginePageAsync(host, new TreeRequest { Root = bushyIds[0], Limit = Page, Select = "heading" });
        Report($"Ternary tree ({bushy.Count} pages), first page of {Page}: statement", bushyPage.Ms, $"({bushyPage.Items} items); engine p50 {bushyEngine.Ms:F1} ms");
    }
}
