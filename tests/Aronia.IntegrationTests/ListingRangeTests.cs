using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Aronia.Postgres;
using Aronia.Query;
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
            "SELECT published_at::text, entry_id FROM published_documents WHERE locale = 'en' ORDER BY published_at DESC, entry_id OFFSET 15000 LIMIT 1", connection))
        {
            await using var reader = await row.ExecuteReaderAsync(Ct);
            Assert.True(await reader.ReadAsync(Ct));
            deep = new([reader.GetString(0)], reader.GetGuid(1));
        }

        string[] named = ["landingPage", "note", "tag"];
        foreach (var (what, chain, types, after, sort) in new (string, string[], string[], KeysetPosition?, string)[]
        {
            ("falls back", ["nb", "en"], ["landingPage"], null, "-publishedAt"),
            ("falls back, far down", ["nb", "en"], ["landingPage"], deep, "-publishedAt"),
            ("far down", ["en"], ["landingPage"], deep, "-publishedAt"),
            ("over named types", ["en"], named, null, "-publishedAt"),
            ("over named types, falling back, far down", ["nb", "en"], named, deep, "-publishedAt"),
            ("falls back, by title", ["nb", "en"], ["landingPage"], null, "title"),
        })
        {
            var query = new DocumentQuery(ReadSource.Published, "main", chain, types, null, QueryParser.ParseSort(sort, [type]), null, Limit)
            {
                After = after,
            };
            Assert.NotNull(query.RangeTypes);
            var (rows, blocks, plan) = await ReadAsync(connection, query);
            Assert.True(rows == Limit + 1, $"{what}: {rows} rows");
            Assert.True(blocks <= Bound, $"{what}: {blocks} blocks for a page of {Limit}:\n{plan}");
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
