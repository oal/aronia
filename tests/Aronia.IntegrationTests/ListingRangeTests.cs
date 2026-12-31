using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Aronia.Postgres;
using Aronia.Query;
using Aronia.Storage;
using Aronia.Testing;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>
/// A page of a listing that falls back between locales, or names several types, is merged from the index ranges it is in, and a cursor starts
/// a range (docs/spec/05-storage.md#read-model-query-api): what it reads doesn't grow with the site. Counted in shared buffers, not timed.
/// SQLite's counterpart is in <c>ListingTests</c> in Aronia.Sqlite.Tests.
/// </summary>
public sealed class ListingRangeTests
{
    private const int Pages = 20_000;

    private const int Limit = 20;

    /// <summary>A page of 21 rows takes about 100 blocks; reading the matches takes thousands.</summary>
    private const int Bound = 500;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_page_of_a_merged_listing_reads_what_it_holds()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Postgres' own plan; SQLite's counterpart is in ListingTests.");
        await using var host = await Hosts.StartAsync();
        var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        await LatencyBenchmark.SeedAsync(host, Guid.Parse(root), Pages, 20, Ct);
        await LatencyBenchmark.SeedVariantsAsync(host, Ct);
        await SeedSharedAsync(host);
        await LatencyBenchmark.ExecuteAsync(host, "ANALYZE", Ct);
        var schema = host.Services.GetRequiredService<QueryEngine>().Schema;
        var type = schema.FindType("landingPage")!;

        await using var connection = new NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(Ct);
        await using (var path = new NpgsqlCommand("SET search_path = aronia", connection))
        {
            await path.ExecuteNonQueryAsync(Ct);
        }
        // The cursor a long way down, from the row that is there.
        KeysetPosition deep;
        await using (var row = new NpgsqlCommand(
            "SELECT published_at::text, entry_id FROM published_documents WHERE locale = 'en' AND type = 'landingPage' ORDER BY published_at DESC, entry_id OFFSET 15000 LIMIT 1", connection))
        {
            await using var reader = await row.ExecuteReaderAsync(Ct);
            Assert.True(await reader.ReadAsync(Ct));
            deep = new([reader.GetString(0)], reader.GetGuid(1));
        }

        // A cursor among the shared tags' titles.
        var title = new KeysetPosition(["tag 010000"], Guid.Empty);

        string[] named = ["landingPage", "note", "tag"];
        foreach (var (what, chain, types, after, sort, offset) in new (string, string[], string[], KeysetPosition?, string, int)[]
        {
            ("falls back", ["nb", "en"], ["landingPage"], null, "-publishedAt", 0),
            ("falls back, far down", ["nb", "en"], ["landingPage"], deep, "-publishedAt", 0),
            ("far down", ["en"], ["landingPage"], deep, "-publishedAt", 0),
            ("over named types", ["en"], named, null, "-publishedAt", 0),
            ("over named types, falling back, far down", ["nb", "en"], ["landingPage", "tag"], deep, "-publishedAt", 0),
            ("falls back, by title", ["nb", "en"], ["landingPage"], null, "title", 0),
            // An offset reads the rows before the page in each range: bounded by the offset, not the site.
            ("falls back, offset 1 000", ["nb", "en"], ["landingPage"], null, "-publishedAt", 1_000),
            ("falls back, offset 10 000", ["nb", "en"], ["landingPage"], null, "-publishedAt", 10_000),
            ("over named types, offset 10 000", ["en"], named, null, "-publishedAt", 10_000),
            ("over named types, falling back, offset 10 000", ["nb", "en"], ["landingPage", "tag"], null, "-publishedAt", 10_000),
            // Shared documents have no site, which Postgres doesn't see an index's order through on its own.
            ("shared", ["en"], ["tag"], null, "-publishedAt", 0),
            ("shared, oldest first", ["en"], ["tag"], null, "publishedAt", 0),
            ("shared, falling back", ["nb", "en"], ["tag"], null, "-publishedAt", 0),
            ("shared, falling back, far down", ["nb", "en"], ["tag"], deep, "-publishedAt", 0),
            ("shared, falling back, by title", ["nb", "en"], ["tag"], null, "title", 0),
            ("shared, falling back, by title, far down", ["nb", "en"], ["tag"], title, "title", 0),
            ("shared, falling back, by title from the last, far down", ["nb", "en"], ["tag"], title, "-title", 0),
            ("shared, falling back, by title, offset 10 000", ["nb", "en"], ["tag"], null, "title", 10_000),
        })
        {
            var query = new DocumentQuery(ReadSource.Published, "main", chain, types, null, QueryParser.ParseSort(sort, [type]), null, Limit)
            {
                After = after,
                Offset = offset,
            };
            Assert.NotNull(query.RangeTypes);
            var (rows, blocks, plan) = await ReadAsync(connection, query);
            Assert.True(rows == Limit + 1, $"{what}: {rows} rows");
            var bound = Bound + (offset * 8);
            Assert.True(blocks <= bound, $"{what}: {blocks} blocks for a page of {Limit} at offset {offset} (bound {bound}):\n{plan}");
        }
    }

    /// <summary>
    /// A filter is copied into every range, so a merged statement stays small whatever a request asks: the review's was 1.1 MB, for all types in
    /// nb with 50 ancestors. Counted in characters, as the statement is what the planner reads.
    /// </summary>
    [Fact]
    public async Task A_filter_is_never_copied_into_a_large_statement()
    {
        await using var host = await Hosts.StartAsync();
        var schema = host.Services.GetRequiredService<QueryEngine>().Schema;
        var entryTypes = schema.Types.Where(t => t.CanBeEntry).ToList();
        var ancestors = new JsonArray([.. Enumerable.Range(0, 50).Select(i => (JsonNode)new JsonObject
        {
            ["ancestor"] = new JsonObject { ["eq"] = Guid.CreateVersion7().ToString() },
        })]);
        var dates = new JsonArray([.. Enumerable.Range(0, 320).Select(i => (JsonNode)new JsonObject
        {
            ["publishedAt"] = new JsonObject { ["lt"] = $"2000-01-01T00:{i / 60:00}:{i % 60:00}Z" },
        })]);
        string[] chain3 = ["nn", "nb", "en"];
        DocumentQuery Query(int types, string[] chain, JsonArray? or, int terms)
        {
            var queried = entryTypes.Take(types).ToList();
            var where = or is null ? null
                : QueryParser.ParseWhere(new JsonObject { ["or"] = new JsonArray([.. or.Take(terms).Select(t => t!.DeepClone())]) }, queried);
            return new(ReadSource.Published, "main", chain, [.. queried.Select(t => t.Key)], where, QueryParser.ParseSort("-title", queried), null, Limit)
            {
                // A cursor among the sort's values splits every range in three.
                After = new(["b"], Guid.CreateVersion7()),
            };
        }

        // What must be merged, so that the loop below holds something.
        Assert.NotNull(Query(1, ["nb", "en"], null, 0).RangeTypes);
        Assert.NotNull(Query(1, ["nb", "en"], dates, 8).RangeTypes);
        Assert.Null(Query(entryTypes.Count, ["nb", "en"], ancestors, 50).RangeTypes);
        Assert.Null(Query(1, ["nb", "en"], dates, 320).RangeTypes);
        Assert.Null(Query(entryTypes.Count, ["nb", "en"], null, 0).RangeTypes);

        foreach (var types in Enumerable.Range(1, entryTypes.Count))
        {
            foreach (var chain in new[] { ["nb", "en"], chain3 })
            {
                foreach (var (or, terms) in new (JsonArray?, int)[] { (null, 0), (dates, 1), (dates, 8), (dates, 30), (dates, 320), (ancestors, 1), (ancestors, 2), (ancestors, 50) })
                {
                    var query = Query(types, chain, or, terms);
                    if (query.RangeTypes is not null)
                    {
                        var length = QuerySql.Compile(query).Page.Length;
                        Assert.True(length <= 60_000, $"{length} characters for {types} types, {chain.Length} locales and {terms} terms");
                    }
                }
            }
        }
    }

    /// <summary>Each scan is one to plan, which is what a merged page costs a small site: a cursor splits a range only into those that can hold a row.</summary>
    [Theory]
    [InlineData("-publishedAt", 16)]
    [InlineData("title", 28)]
    [InlineData("-title", 20)]
    public async Task A_cursor_splits_a_range_into_few_scans(string sort, int scans)
    {
        await using var host = await Hosts.StartAsync();
        var schema = host.Services.GetRequiredService<QueryEngine>().Schema;
        string[] types = ["note", "tag"];
        var query = new DocumentQuery(ReadSource.Published, "main", ["nb", "en"], types, null,
            QueryParser.ParseSort(sort, [.. types.Select(t => schema.FindType(t)!)]), null, Limit)
        {
            After = new([sort == "-publishedAt" ? "2027-01-01T00:00:00Z" : "b"], Guid.CreateVersion7()),
        };
        Assert.NotNull(query.RangeTypes);

        Assert.Equal(scans, QuerySql.Compile(query).Page.Split("FROM published_documents d ").Length - 1);
    }

    /// <summary>Its estimates are far above what a merged page reads, so Postgres would compile it for longer than it runs.</summary>
    [Fact]
    public async Task A_merged_page_is_read_without_jit()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Postgres' JIT.");
        await using var host = await Hosts.StartAsync();
        var schema = host.Services.GetRequiredService<QueryEngine>().Schema;
        var store = host.Services.GetRequiredService<IStorage>().Query;
        var database = new NpgsqlConnectionStringBuilder(host.ConnectionString).Database;
        var sent = new ConcurrentQueue<string>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Npgsql",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if ((activity.GetTagItem("db.namespace") ?? activity.GetTagItem("db.name")) is string name && name.Split('|')[0] == database
                    && (activity.GetTagItem("db.query.text") ?? activity.GetTagItem("db.statement")) is string text)
                {
                    sent.Enqueue(text);
                }
            },
        };
        ActivitySource.AddActivityListener(listener);
        DocumentQuery Query(string sort) => new(ReadSource.Published, "main", ["en"], ["landingPage", "tag"], null,
            QueryParser.ParseSort(sort, [schema.FindType("landingPage")!, schema.FindType("tag")!]), null, Limit);

        await store.QueryDocumentsAsync(Query("-publishedAt"), Ct);
        await store.QueryDocumentsAsync(Query("-updatedAt"), Ct);

        var pages = sent.Where(text => text.Contains("LIMIT", StringComparison.Ordinal) && text.Contains("published_documents", StringComparison.Ordinal)).ToList();
        Assert.True(pages.Count == 2, string.Join("\n---\n", sent));
        // The setting ends with the batch's own transaction ("true").
        Assert.StartsWith("SELECT set_config('jit', 'off', true)", pages[0], StringComparison.Ordinal);
        Assert.DoesNotContain("jit", pages[1], StringComparison.Ordinal);
    }

    /// <summary>
    /// Two or more <c>ancestor</c> terms raise Postgres' estimate past <c>jit_above_cost</c> (#710), so an ancestor
    /// listing, its count and its preview-stack form all run without JIT, in the same batch as the listing.
    /// </summary>
    [Fact]
    public async Task An_ancestor_listing_is_read_without_jit()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Postgres' JIT.");
        await using var host = await Hosts.StartAsync();
        var schema = host.Services.GetRequiredService<QueryEngine>().Schema;
        var store = host.Services.GetRequiredService<IStorage>().Query;
        var database = new NpgsqlConnectionStringBuilder(host.ConnectionString).Database
            ?? throw new InvalidOperationException("The test connection string names no database.");
        var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        var a = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("a", "A", site: "main", parent: root));
        var b = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("b", "B", site: "main", parent: root));
        var types = schema.Types.Where(t => t.CanBeEntry).ToList();
        var where = QueryParser.ParseWhere(new JsonObject
        {
            ["or"] = new JsonArray(
                new JsonObject { ["ancestor"] = new JsonObject { ["eq"] = a } },
                new JsonObject { ["ancestor"] = new JsonObject { ["eq"] = b } }),
        }, types);
        DocumentQuery Query(ReadSource source, bool count) => new(source, "main", ["en"], null, where,
            QueryParser.ParseSort("-publishedAt", types), null, Limit)
        {
            Count = count,
        };

        var published = Query(ReadSource.Published, false);
        Assert.Null(published.RangeTypes);
        var sent = await PagesSentAsync(database, async () => await store.QueryDocumentsAsync(published, Ct));
        Assert.Single(sent);
        Assert.StartsWith("SELECT set_config('jit', 'off', true)", sent[0], StringComparison.Ordinal);

        // The count beside it runs in the same batch, under the same setting.
        var counted = await PagesSentAsync(database, async () => await store.QueryDocumentsAsync(Query(ReadSource.Published, true), Ct));
        Assert.Single(counted);
        Assert.StartsWith("SELECT set_config('jit', 'off', true)", counted[0], StringComparison.Ordinal);
        Assert.Contains("count(*)", counted[0], StringComparison.Ordinal);

        // A preview stack walks its tree the same way, and gets the same setting.
        var stack = await PagesSentAsync(database, async () => await store.QueryDocumentsAsync(Query(new StackSource([StackSource.SharedLayer]), false), Ct));
        Assert.Single(stack);
        Assert.StartsWith("SELECT set_config('jit', 'off', true)", stack[0], StringComparison.Ordinal);

        // Counts by value already run without JIT; keep it so.
        var counts = await PagesSentAsync(database, async () =>
            await store.CountValuesAsync(new ValueCountQuery(Query(ReadSource.Published, false), schema.FindType("landingPage")!.FindField("featured")!), Ct));
        Assert.Single(counts);
        Assert.Contains("SET LOCAL jit = off", counts[0], StringComparison.Ordinal);
    }

    /// <summary>
    /// A text filter that reads the type's documents runs without JIT in its whole-statement form, as a merged page
    /// already does: the fold's estimate can reach <c>jit_above_cost</c> at size.
    /// </summary>
    [Fact]
    public async Task A_text_filter_listing_is_read_without_jit()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Postgres' JIT.");
        await using var host = await Hosts.StartAsync();
        var schema = host.Services.GetRequiredService<QueryEngine>().Schema;
        var store = host.Services.GetRequiredService<IStorage>().Query;
        var database = new NpgsqlConnectionStringBuilder(host.ConnectionString).Database
            ?? throw new InvalidOperationException("The test connection string names no database.");
        var types = schema.Types.Where(t => t.CanBeEntry).ToList();
        var where = QueryParser.ParseWhere(new JsonObject
        {
            ["summary"] = new JsonObject { ["containsText"] = "hello" },
        }, [schema.FindType("landingPage")!]);
        // Not site-scoped, so the listing is one statement over all matches instead of index ranges.
        var query = new DocumentQuery(ReadSource.Published, "main", ["en"], ["landingPage"], where,
            QueryParser.ParseSort("-publishedAt", types), null, Limit);
        Assert.Null(query.RangeTypes);
        var sent = await PagesSentAsync(database, async () => await store.QueryDocumentsAsync(query, Ct));
        Assert.Single(sent);
        Assert.StartsWith("SELECT set_config('jit', 'off', true)", sent[0], StringComparison.Ordinal);
    }

    private static async Task<List<string>> PagesSentAsync(string database, Func<Task> run)
    {
        var sent = new ConcurrentQueue<string>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Npgsql",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if ((activity.GetTagItem("db.namespace") ?? activity.GetTagItem("db.name")) is string name && name.Split('|')[0] == database
                    && (activity.GetTagItem("db.query.text") ?? activity.GetTagItem("db.statement")) is string text
                    && text.Contains("LIMIT", StringComparison.Ordinal) && text.Contains("published_documents", StringComparison.Ordinal))
                {
                    sent.Enqueue(text);
                }
            },
        };
        ActivitySource.AddActivityListener(listener);
        await run();
        return [.. sent];
    }

    /// <summary>As many shared tags as pages, published over the same time, half of them in nb too.</summary>
    private static Task SeedSharedAsync(AroniaTestHost host) => LatencyBenchmark.ExecuteAsync(host, $$"""
        SET search_path = aronia;
        CREATE TEMP TABLE seed_tags AS SELECT n, uuidv7() AS id FROM generate_series(1, {{Pages}}) n;
        INSERT INTO entries (id, type, lifecycle, created_at, created_by, revision)
            SELECT id, 'tag', 'active', now(), (SELECT created_by FROM entries LIMIT 1), 1 FROM seed_tags;
        INSERT INTO published_documents (entry_id, locale, type, visibility, doc, schema_hash, published_at, etag, sort_keys)
            SELECT id, locale, 'tag', 'public', jsonb_build_object('id', id, 'type', 'tag', 'locale', locale, 'sys', '{}'::jsonb, 'fields', '{}'::jsonb),
                   'seed', now() - make_interval(secs => n), 'x', jsonb_build_object('sys.title', 'tag ' || lpad(n::text, 6, '0'))
            FROM seed_tags, unnest(ARRAY['en', 'nb']) locale WHERE locale = 'en' OR n % 2 = 0;
        """, Ct);

    private static async Task<(long Rows, long Blocks, string Plan)> ReadAsync(NpgsqlConnection connection, DocumentQuery query)
    {
        var (page, _, parameters) = QuerySql.Compile(query);
        await using var explain = new NpgsqlCommand("EXPLAIN (ANALYZE, BUFFERS, TIMING OFF, FORMAT JSON) " + page, connection);
        explain.Parameters.AddRange(parameters.Select(p => p.Clone()).ToArray());
        var plan = (string)(await explain.ExecuteScalarAsync(Ct))!;
        var top = JsonNode.Parse(plan)![0]!["Plan"]!;
        return ((long)(double)top["Actual Rows"]!, (long)top["Shared Hit Blocks"]! + (long)top["Shared Read Blocks"]!, plan);
    }
}
