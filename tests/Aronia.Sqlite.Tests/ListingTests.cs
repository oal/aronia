using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Content;
using Aronia.Operations;
using Aronia.Operations.Changesets;
using Aronia.Operations.Entries;
using Aronia.Query;
using Aronia.Storage;

namespace Aronia.Sqlite.Tests;

/// <summary>That a listing's page is read from an index and not from the site, and that the statements made for it answer alike.</summary>
public sealed class ListingTests(ITestOutputHelper output)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static DocumentQuery Query(SqliteHost host, string type, string sort, string? where = null, ReadSource? source = null)
    {
        var schema = host.Services.GetRequiredService<QueryEngine>().Schema.FindType(type)!;
        return new(source ?? new PublishedSource(), "main", ["en"], [type], QueryParser.ParseWhere(where is null ? null : JsonNode.Parse(where)!.AsObject(), [schema]),
            QueryParser.ParseSort(sort, [schema]), null, 50) { SiteScopedOnly = type == "landingPage" };
    }

    /// <summary>Writes rows as a site of some size has them, without publishing each.</summary>
    private static async Task WriteAsync(SqliteHost host, params string[] statements)
    {
        await using var session = (SqliteSession)await host.Storage.BeginAsync(Ct);
        await session.BecomeWriterAsync(Ct);
        foreach (var statement in statements)
        {
            session.Db.Execute(statement);
        }
        await session.CommitAsync(Ct);
    }

    private static Task<DocumentPage> ListAsync(SqliteHost host, DocumentQuery query) => host.Storage.Query.QueryDocumentsAsync(query, Ct).AsTask();

    /// <summary>The page's statements as the store runs them, and what each reads: a listing merged from index ranges has one per range.</summary>
    private static async Task<(IReadOnlyList<(string Sql, int Steps)> Statements, int Items, List<string> Plan)> ReadAsync(SqliteHost host, DocumentQuery query)
    {
        await using var session = (SqliteSession)await host.Storage.BeginReadAsync(Ct);
        ManyPagesTests.Steps(session.Db);
        var types = QuerySql.Merges(query) ? query.RangeTypes : null;
        var (page, _, parameters) = QuerySql.Compile(session.Db, query);
        var items = types is null ? session.Db.List(page, r => r.GetString(0), parameters) : QuerySql.ReadRanges(session.Db, query, types, r => r.GetString(0));
        var statements = ManyPagesTests.Steps(session.Db).Where(s => s.Value > 0).Select(s => (s.Key, s.Value)).ToList();
        var plan = statements.SelectMany(s => session.Db.List("EXPLAIN QUERY PLAN " + s.Key, r => r.GetString(3),
            // Which values are bound changes no plan.
            [.. Enumerable.Range(0, 64).Select(_ => Sql.Text("[]"))])).ToList();
        return (statements, items.Count, plan);
    }

    [Theory]
    [InlineData("landingPage", "-publishedAt", null, "published_documents_listing (site_id=? AND type=? AND locale=?)")]
    [InlineData("landingPage", "title", null, "published_documents_title (site_id=? AND type=? AND locale=? AND <expr>>?)")]
    [InlineData("landingPage", "-publishedAt", """{ "parent": "01990000-0000-7000-8000-000000000001" }""", "published_documents_parent (site_id=? AND locale=? AND <expr>=?)")]
    [InlineData("article", "publishedOn", null, "aronia_f_article_publishedOn (site_id=? AND locale=? AND <expr>>?)")]
    [InlineData("article", "-publishedOn", """{ "publishedOn": { "gte": "2027-02-01" } }""", "aronia_f_article_publishedOn (site_id=? AND locale=? AND <expr>>?)")]
    public async Task A_listing_reads_its_index_in_order(string type, string sort, string? where, string index)
    {
        await using var host = await SqliteHost.StartAsync();
        var (_, _, plan) = await ReadAsync(host, Query(host, type, sort, where));

        Assert.Contains(plan, step => step.EndsWith(index, StringComparison.Ordinal));
        // And every other range of the listing the same index; the statement that orders the rows the ranges gave reads them by their rows.
        var name = index[..index.IndexOf(' ', StringComparison.Ordinal)];
        Assert.All(plan.Where(step => step.StartsWith("SEARCH", StringComparison.Ordinal) && !step.Contains("rowid=?", StringComparison.Ordinal)),
            step => Assert.Contains(name, step, StringComparison.Ordinal));
    }

    /// <summary>
    /// A listing is sorted and cut before its documents' fields are cut. SQLite makes a row's result columns before it knows the row
    /// stays among the first ones, so a sort that meets the rows in the opposite order would cut every document (Postgres' counterpart is
    /// <c>ListingCutTests</c>). Counted in the statement's steps: cutting a document takes some for every field, so the order that
    /// meets the newest last costs what the other does, and not that many times every document.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_listing_cuts_the_documents_of_its_page_only(bool fallback)
    {
        const int Pages = 300;
        await using var host = await SqliteHost.StartAsync();
        var fields = "json_object(" + string.Join(", ", Enumerable.Range(0, 100).Select(i => $"'f{i}', i")) + ")";
        var id = "printf('01990000-0000-7000-8000-%012d', i)";
        var numbers = $"WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < {Pages})";
        await WriteAsync(host,
            $"""
            {numbers} INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by, revision)
            SELECT {id}, 'landingPage', 'main', 'active', '2027-01-01T00:00:00.0000000+00:00', (SELECT created_by FROM entries LIMIT 1), 1 FROM n
            """,
            $"""
            {numbers} INSERT INTO published_documents (site_id, entry_id, locale, type, visibility, schema_hash, published_at, etag, doc)
            SELECT 'main', {id}, 'en', 'landingPage', 'public', 'x', printf('2027-01-01T00:00:00.%07d+00:00', i), 'x',
                json_object('sys', json_object('updatedAt', printf('2027-01-01T00:00:00.%07d+00:00', i)), 'fields', {fields}) FROM n
            """);
        var cut = new DocumentFieldCut(new Dictionary<string, IReadOnlyList<string>?> { ["landingPage"] = ["f1"] });
        async Task<(int Steps, int Items)> CutAsync(string sort)
        {
            var (statements, items, _) = await ReadAsync(host, Query(host, "landingPage", sort) with { Chain = fallback ? ["nb", "en"] : ["en"], Limit = 5, Fields = cut });
            return (statements.Sum(x => x.Steps), items);
        }
        var oldest = await CutAsync("updatedAt");
        var newest = await CutAsync("-updatedAt");

        Assert.Equal((6, 6), (oldest.Items, newest.Items));
        Assert.True(newest.Steps < oldest.Steps * 3 / 2, $"{newest.Steps} steps newest first, {oldest.Steps} oldest first, over {Pages} pages");
    }

    /// <summary>
    /// A page of a listing that falls back between locales, or covers several types, is merged from the index ranges it is in, and a cursor
    /// starts a range: what it costs doesn't grow with the site. Postgres' counterpart is <c>ListingRangeTests</c>.
    /// </summary>
    [Theory]
    [InlineData("nb", false)]
    [InlineData("nb", true)]
    [InlineData("en", false)]
    [InlineData("en", true)]
    public async Task A_page_of_a_merged_listing_costs_what_it_holds(string locale, bool deep)
    {
        var small = await MergedStepsAsync(400, locale, deep);
        var large = await MergedStepsAsync(3200, locale, deep);

        Assert.True(large < small * 3 / 2, $"{small} steps over 400 pages, {large} over 3200");
    }

    private static async Task<int> MergedStepsAsync(int pages, string locale, bool deep)
    {
        await using var host = await SqliteHost.StartAsync();
        var id = "printf('01990000-0000-7000-8000-%012d', i)";
        var numbers = $"WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < {pages})";
        var at = "printf('2027-01-01T00:%02d:%02d.000000Z', i / 60, i % 60)";
        await WriteAsync(host,
            $"""
            {numbers} INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by, revision)
            SELECT {id}, 'landingPage', 'main', 'active', '2027-01-01T00:00:00.000000Z', (SELECT created_by FROM entries LIMIT 1), 1 FROM n
            """,
            // Every page in English, every fifth in Norwegian too.
            $"""
            {numbers} INSERT INTO published_documents (site_id, entry_id, locale, type, visibility, schema_hash, published_at, etag, doc)
            SELECT 'main', {id}, l, 'landingPage', 'public', 'x', {at}, 'x', json_object('fields', json_object())
            FROM n, (SELECT 'en' AS l UNION ALL SELECT 'nb') WHERE l = 'en' OR i % 5 = 0
            """);
        var query = Query(host, "landingPage", "-publishedAt") with
        {
            Chain = locale == "nb" ? ["nb", "en"] : ["en"], Types = ["landingPage", "article"], SiteScopedOnly = false, Limit = 20,
        };
        Assert.NotNull(query.RangeTypes);
        if (deep)
        {
            var cursor = pages / 4;
            query = query with { After = new([$"2027-01-01T00:{cursor / 60:D2}:{cursor % 60:D2}.000000Z"], Guid.Parse($"01990000-0000-7000-8000-{cursor:D12}")) };
        }
        var (statements, items, _) = await ReadAsync(host, query);
        Assert.Equal(21, items);
        return statements.Sum(s => s.Steps);
    }

    /// <summary>
    /// A page at an offset reads up to the offset in its ranges, so its cost grows with the offset and not the site's size. With an
    /// offset, one type, one locale and the site's own documents read one statement instead of merged ranges (Postgres keeps both shapes).
    /// </summary>
    [Fact]
    public async Task A_page_at_an_offset_costs_what_the_offset_holds_and_has_the_sqlite_exception()
    {
        var small = await OffsetStepsAsync(400, 100);
        var large = await OffsetStepsAsync(3200, 100);
        var farther = await OffsetStepsAsync(3200, 1000);
        Assert.True(large < small * 3 / 2, $"{small} steps over 400 pages, {large} over 3200 at offset 100");
        Assert.True(farther < large * 12, $"{large} steps at offset 100, {farther} at offset 1000");

        await using var host = await SqliteHost.StartAsync();
        var id = "printf('01990000-0000-7000-8000-%012d', i)";
        const int pages = 120;
        var numbers = $"WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < {pages})";
        await WriteAsync(host,
            $"""
            {numbers} INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by, revision)
            SELECT {id}, 'landingPage', 'main', 'active', '2027-01-01T00:00:00.000000Z', (SELECT created_by FROM entries LIMIT 1), 1 FROM n
            """,
            $"""
            {numbers} INSERT INTO published_documents (site_id, entry_id, locale, type, visibility, schema_hash, published_at, etag, doc)
            SELECT 'main', {id}, 'en', 'landingPage', 'public', 'x', printf('2027-01-01T00:%02d:%02d.000000Z', i / 60, i % 60), 'x', json_object('fields', json_object()) FROM n
            """);
        var query = Query(host, "landingPage", "-publishedAt") with { Offset = 5, Limit = 3 };
        Assert.NotNull(query.RangeTypes);
        Assert.False(QuerySql.Merges(query));
        var (statements, items, _) = await ReadAsync(host, query);
        Assert.Single(statements);
        Assert.Equal(4, items);
        Assert.True(QuerySql.Merges(query with { Offset = 0 }));
    }

    /// <summary>
    /// Measures offset pages on SQLite over 40 000 pages with documents of about 8 KB: <c>ARONIA_PERF=1</c> runs it. One type, a
    /// fallback chain (every other page in nb) and named types, at the default largest offset.
    /// </summary>
    [Fact]
    public async Task Offset_benchmark()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("ARONIA_PERF") == "1", "Set ARONIA_PERF=1 to measure.");
        const int pages = 40_000;
        await using var host = await SqliteHost.StartAsync();
        var id = "printf('01990000-0000-7000-8000-%012x', i)";
        var numbers = $"WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < {pages})";
        var at = "printf('2027-01-01T%02d:%02d:%02d.000000Z', i / 3600, (i / 60) % 60, i % 60)";
        await WriteAsync(host,
            $"""
            {numbers} INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by, revision)
            SELECT {id}, 'landingPage', 'main', 'active', '2027-01-01T00:00:00.000000Z', (SELECT created_by FROM entries LIMIT 1), 1 FROM n
            """,
            $"""
            {numbers} INSERT INTO published_documents (site_id, entry_id, locale, type, visibility, schema_hash, published_at, etag, doc, sort_keys)
            SELECT 'main', {id}, l, 'landingPage', 'public', 'seed', {at}, 'x',
                   json_object('id', {id}, 'type', 'landingPage', 'locale', l,
                               'sys', json_object('site', 'main', 'version', {id}, 'status', 'published', 'title', 'Page ' || i, 'url', '/p' || i,
                                                  'parent', NULL, 'requestedLocale', l, 'createdAt', {at}, 'updatedAt', {at}, 'publishedAt', {at}),
                               'fields', json_object('heading', 'Page ' || i, 'padding', hex(zeroblob(4000)))),
                   json_object('sys.title', 'Page ' || i)
            FROM n, (SELECT 'en' AS l UNION ALL SELECT 'nb') WHERE l = 'en' OR i % 2 = 0
            """);
        async Task MeasureAsync(string name, string url)
        {
            async Task ReadAsync()
            {
                using var response = await host.Query.GetAsync(new Uri("/api/query/v1/" + url, UriKind.Relative), Ct);
                Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
                await response.Content.ReadAsByteArrayAsync(Ct);
            }
            for (var warm = 0; warm < 5; warm++)
            {
                await ReadAsync();
            }
            var times = new List<double>();
            for (var i = 0; i < 50; i++)
            {
                var watch = Stopwatch.StartNew();
                await ReadAsync();
                times.Add(watch.Elapsed.TotalMilliseconds);
            }
            times.Sort();
            output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{name}: p50 {times[25]:F2} ms, p95 {times[47]:F2} ms"));
        }
        foreach (var offset in new[] { 0, 1_000, 10_000 })
        {
            await MeasureAsync($"one type, offset {offset}", $"entries?site=main&type=landingPage&limit=20&offset={offset}&select=heading");
            await MeasureAsync($"fallback chain, offset {offset}", $"entries?site=main&locale=nb&type=landingPage&limit=20&offset={offset}&select=heading");
            await MeasureAsync($"several types, offset {offset}", $"entries?site=main&type=landingPage,article&limit=20&offset={offset}&select=heading");
        }
        await MeasureAsync("by title, offset 10 000", "entries?site=main&type=landingPage&sort=title&limit=20&offset=10000&select=heading");
    }

    private static async Task<int> OffsetStepsAsync(int pages, int offset)
    {
        await using var host = await SqliteHost.StartAsync();
        var id = "printf('01990000-0000-7000-8000-%012d', i)";
        var numbers = $"WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < {pages})";
        await WriteAsync(host,
            $"""
            {numbers} INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by, revision)
            SELECT {id}, 'landingPage', 'main', 'active', '2027-01-01T00:00:00.000000Z', (SELECT created_by FROM entries LIMIT 1), 1 FROM n
            """,
            $"""
            {numbers} INSERT INTO published_documents (site_id, entry_id, locale, type, visibility, schema_hash, published_at, etag, doc)
            SELECT 'main', {id}, 'en', 'landingPage', 'public', 'x', printf('2027-01-01T00:%02d:%02d.000000Z', i / 60, i % 60), 'x', json_object('fields', json_object()) FROM n
            """);
        var query = Query(host, "landingPage", "-publishedAt") with { Types = ["landingPage", "article"], SiteScopedOnly = false, Limit = 20, Offset = offset };
        Assert.NotNull(query.RangeTypes);
        var (statements, items, _) = await ReadAsync(host, query);
        Assert.Equal(21, items);
        return statements.Sum(s => s.Steps);
    }

    [Fact]
    public async Task Pages_drafted_under_a_parent_are_found_through_an_index()
    {
        await using var host = await SqliteHost.StartAsync();
        await using var session = (SqliteSession)await host.Storage.BeginReadAsync(Ct);
        var plan = session.Db.List("EXPLAIN QUERY PLAN " + SqliteContentStore.DraftedChildrenSql, r => r.GetString(3), Sql.UuidArray([host.Home, Guid.NewGuid()]));
        Assert.Contains(plan, step => step.Contains("draft_documents_parent", StringComparison.Ordinal));
        Assert.DoesNotContain(plan, step => step.StartsWith("SCAN draft_documents", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task What_a_stacks_layers_share_is_found_in_those_layers_alone(bool shared)
    {
        await using var host = await SqliteHost.StartAsync();
        await using var session = (SqliteSession)await host.Storage.BeginReadAsync(Ct);
        PreviewStack.Open(session.Db, new StackSource([shared ? StackSource.SharedLayer : Guid.NewGuid(), Guid.NewGuid()]));
        try
        {
            var plan = session.Db.List("EXPLAIN QUERY PLAN " + SqliteQueryStore.StackOverlapSql(shared), r => r.GetString(3), Sql.Text("main"), Sql.TextArray(["settings"]));
            Assert.Contains(plan, step => step.Contains("draft_documents_layer_entry (layer_id=?", StringComparison.Ordinal));
            Assert.Contains(plan, step => step.Contains("drafts_changeset (changeset_id=?", StringComparison.Ordinal));
            Assert.DoesNotContain(plan, step => step.Contains("AUTOMATIC", StringComparison.Ordinal));
        }
        finally
        {
            PreviewStack.Close(session.Db);
        }
    }

    [Fact]
    public async Task The_pages_around_one_in_a_stack_are_found_by_its_id()
    {
        await using var host = await SqliteHost.StartAsync();
        await using var session = (SqliteSession)await host.Storage.BeginReadAsync(Ct);
        PreviewStack.Open(session.Db, new StackSource([StackSource.SharedLayer, Guid.NewGuid()]));
        try
        {
            foreach (var (sql, index) in new[] { (SqliteQueryStore.StackDraftedChildrenSql, "draft_documents_parent"), (SqliteQueryStore.StackParentSql, "draft_documents_") })
            {
                var plan = session.Db.List("EXPLAIN QUERY PLAN " + sql, r => r.GetString(3), Sql.Uuid(host.Home), Sql.Text("main"));
                Assert.Contains(plan, step => step.StartsWith("SEARCH dd USING INDEX " + index, StringComparison.Ordinal));
                Assert.DoesNotContain(plan, step => step.StartsWith("SCAN dd", StringComparison.Ordinal));
            }
        }
        finally
        {
            PreviewStack.Close(session.Db);
        }
    }

    [Fact]
    public async Task An_entrys_routes_in_a_stack_are_found_by_the_entry()
    {
        await using var host = await SqliteHost.StartAsync();
        await using var session = (SqliteSession)await host.Storage.BeginReadAsync(Ct);
        PreviewStack.Open(session.Db, new StackSource([StackSource.SharedLayer, Guid.NewGuid()]));
        try
        {
            var plan = session.Db.List("EXPLAIN QUERY PLAN " + RouteSql.InStackSql, r => r.GetString(3), Sql.Uuid(host.Home), Sql.Text("main"), Sql.Text(null));
            Assert.Contains(plan, step => step.Contains("draft_routes_entry (entry_id=?", StringComparison.Ordinal));
            Assert.DoesNotContain(plan, step => step.StartsWith("SEARCH r USING INDEX draft_routes_path", StringComparison.Ordinal));
        }
        finally
        {
            PreviewStack.Close(session.Db);
        }
    }

    [Fact]
    public async Task An_entrys_routes_are_found_by_the_entry()
    {
        await using var host = await SqliteHost.StartAsync();
        await using var session = (SqliteSession)await host.Storage.BeginReadAsync(Ct);
        var plan = session.Db.List("EXPLAIN QUERY PLAN SELECT path FROM routes r WHERE r.kind = 'canonical' AND r.entry_id = $1 AND r.site_id = $2", r => r.GetString(3),
            Sql.Uuid(host.Home), Sql.Text("main"));
        Assert.Contains("entry_id=?", Assert.Single(plan), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(SqliteContentStore.HoldersSql, "canonical", "routes_anchor_lookup (site_id=? AND locale=? AND path=?", "routes_anchored (anchor_route_id=?")]
    [InlineData(SqliteQueryStore.RedirectSql, "2027-01-01T00:00:00.000000Z", "routes_redirect (site_id=? AND locale=? AND path=?", "routes_prefix_redirect (site_id=? AND locale=? AND path=?")]
    public async Task An_address_is_found_by_its_path_and_the_paths_above_it(string sql, string fourth, params string[] indexes)
    {
        await using var host = await SqliteHost.StartAsync();
        await using var session = (SqliteSession)await host.Storage.BeginReadAsync(Ct);
        var plan = session.Db.List("EXPLAIN QUERY PLAN " + sql, r => r.GetString(3),
            Sql.Text("main"), Sql.Text("en"), Sql.Text("/products/bikes/roadster"), Sql.Text(fourth), Sql.TextArray(RoutePaths.Prefixes("/products/bikes/roadster")));
        Assert.All(indexes, index => Assert.Contains(plan, step => step.Contains(index, StringComparison.Ordinal)));
        Assert.DoesNotContain(plan, step => step.StartsWith("SCAN r", StringComparison.Ordinal) || step.StartsWith("SCAN a", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("publishedOn")]
    [InlineData("-publishedOn")]
    public async Task Pages_of_a_listing_sorted_by_a_field_follow_each_other_over_ties_and_missing_values(string sort)
    {
        await using var host = await SqliteHost.StartAsync();
        await WriteAsync(host,
            "CREATE TEMP TABLE seed AS WITH RECURSIVE s(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM s WHERE n < 40) SELECT n, printf('01990000-0000-7000-8000-%012x', n * 7 % 41) AS id FROM s",
            """INSERT INTO entries (id, type, lifecycle, created_at, created_by) SELECT id, 'article', 'active', '2026-01-01T00:00:00.000000Z', '{"kind":"system","id":"seed","client":null}' FROM seed""",
            // Half are shared and half the site's; some have no date, or null, and the rest share five dates.
            """
            INSERT INTO published_documents (site_id, entry_id, locale, type, doc, schema_hash, published_at, etag)
            SELECT CASE WHEN n % 2 = 0 THEN 'main' END, id, 'en', 'article',
                   CASE n % 7 WHEN 0 THEN '{"fields":{}}' WHEN 1 THEN '{"fields":{"publishedOn":null}}' ELSE json_object('fields', json_object('publishedOn', '2026-01-0' || (1 + n % 5))) END,
                   'seed', '2026-01-01T00:00:00.000000Z', id FROM seed
            """,
            "DROP TABLE seed");
        var query = Query(host, "article", sort);
        var all = (await ListAsync(host, query)).Items;
        string? Date(DocumentHit hit) => (string?)JsonNode.Parse(hit.DocumentJson)!["fields"]!["publishedOn"];
        var expected = all.OrderBy(h => Date(h) is null == (sort[0] != '-')).ThenBy(h => sort[0] == '-' ? -Day(Date(h)) : Day(Date(h))).ThenBy(h => h.EntryId.ToString(), StringComparer.Ordinal);
        Assert.Equal(40, all.Count);
        Assert.Equal(expected.Select(h => h.EntryId), all.Select(h => h.EntryId));

        var paged = new List<Guid>();
        for (KeysetPosition? after = null; ;)
        {
            var hits = (await ListAsync(host, query with { Limit = 3, After = after })).Items;
            paged.AddRange(hits.Take(3).Select(h => h.EntryId));
            if (hits.Count <= 3)
            {
                break;
            }
            after = new(hits[2].SortValues, hits[2].EntryId);
        }
        Assert.Equal(all.Select(h => h.EntryId), paged);
    }

    private static int Day(string? date) => date is null ? 0 : int.Parse(date[^2..], CultureInfo.InvariantCulture);

    [Fact]
    public async Task The_pages_below_one_with_many_are_those_below_one_with_few()
    {
        await using var host = await SqliteHost.StartAsync();
        var (section, other) = (await host.PageAsync("section"), await host.PageAsync("other"));
        var (page, below) = (await host.PageAsync("page", section), await host.PageAsync("unrelated", other));
        // More pages than are listed one by one, in threes: each third below the one before it.
        await WriteAsync(host,
            $"""
            CREATE TEMP TABLE seed AS WITH RECURSIVE s(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM s WHERE n < 1500)
            SELECT n, printf('01990000-0000-7000-8000-%012x', n) AS id, CASE WHEN n % 3 = 1 THEN '{section}' ELSE printf('01990000-0000-7000-8000-%012x', n - 1) END AS parent,
                   CASE WHEN n % 3 = 2 THEN '/' || printf('01990000-0000-7000-8000-%012x', n - 1) WHEN n % 3 = 0 THEN '/' || printf('01990000-0000-7000-8000-%012x', n - 2) || '/' || printf('01990000-0000-7000-8000-%012x', n - 1) ELSE '' END AS above
            FROM s
            """,
            """INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by) SELECT id, 'landingPage', 'main', 'active', '2026-01-01T00:00:00.000000Z', '{"kind":"system","id":"seed","client":null}' FROM seed""",
            $"INSERT INTO placements (entry_id, parent_id, sort_key, site_id, tree_path) SELECT id, parent, printf('b%08d1', n), 'main', (SELECT tree_path FROM placements WHERE entry_id = '{section}') || above || '/' || id FROM seed",
            $"""
            INSERT INTO published_documents (site_id, entry_id, locale, type, doc, schema_hash, published_at, etag, parent_id, sort_key)
            SELECT 'main', id, 'en', 'landingPage', json_object('sys', json_object('parent', parent), 'fields', json_object()), 'seed', '2026-01-01T00:00:00.000000Z', id, parent, printf('b%08d1', n) FROM seed
            """,
            "DROP TABLE seed");
        // In the changeset a page with two below it goes elsewhere, and one from elsewhere comes in.
        var changeset = (await host.RunAsync(new CreateChangeset { Title = "Moves" })).Id;
        await host.RunAsync(new MoveEntry { Entry = page, Parent = new EntryRef(other), Changeset = changeset });
        await host.RunAsync(new MoveEntry { Entry = below, Parent = new EntryRef(page), Changeset = changeset });
        await host.RunAsync(new MoveEntry { Entry = other, Parent = new EntryRef(Guid.Parse("01990000-0000-7000-8000-000000000005")), Changeset = changeset });

        foreach (var (source, count) in new (ReadSource, int)[] { (new PublishedSource(), 1501), (new StackSource([changeset]), 1503) })
        {
            var query = Query(host, "landingPage", "-publishedAt", $$"""{ "ancestor": "{{section}}" }""", source) with { Limit = 5000, Count = true };
            var many = await ListAsync(host, query);
            // The count reads the pages as a list; naming entries doesn't change which are below.
            Assert.Equal(count, many.Total);
            Assert.Equal(count, many.Items.Select(i => i.EntryId).Distinct().Count());
            Assert.Equal(source is StackSource, many.Items.Any(i => i.EntryId == below));
            Assert.Equal(source is StackSource, many.Items.Any(i => i.EntryId == other));
            Assert.DoesNotContain(many.Items, i => i.EntryId == section || i.EntryId == host.Home);
            Assert.Equal(source is StackSource ? 4 : 1, (await ListAsync(host, Query(host, "landingPage", "-publishedAt",
                """{ "ancestor": "01990000-0000-7000-8000-000000000005" }""", source))).Items.Count);
        }
    }
}
