using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Aronia.Postgres;
using Aronia.Query;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>
/// A page of a listing that falls back between locales, or covers several types, is merged from the index ranges it is in, and a cursor starts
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
        var all = schema.Types.Where(t => t.CanBeEntry).Select(t => t.Key).ToList();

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

        foreach (var (what, chain, types, after, sort) in new (string, string[], string[]?, KeysetPosition?, string)[]
        {
            ("falls back", ["nb", "en"], ["landingPage"], null, "-publishedAt"),
            ("falls back, far down", ["nb", "en"], ["landingPage"], deep, "-publishedAt"),
            ("far down", ["en"], ["landingPage"], deep, "-publishedAt"),
            ("over all types", ["en"], null, null, "-publishedAt"),
            ("over all types, falling back, far down", ["nb", "en"], null, deep, "-publishedAt"),
            ("falls back, by title", ["nb", "en"], ["landingPage"], null, "title"),
        })
        {
            var query = new DocumentQuery(ReadSource.Published, "main", chain, types, null, QueryParser.ParseSort(sort, types is null ? [] : [type]), null, Limit)
            {
                After = after,
                StoredTypes = types is null ? all : null,
            };
            var (rows, blocks, plan) = await ReadAsync(connection, query);
            Assert.True(rows == Limit + 1, $"{what}: {rows} rows");
            Assert.True(blocks <= Bound, $"{what}: {blocks} blocks for a page of {Limit}:\n{plan}");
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
