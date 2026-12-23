using System.Text.Json.Nodes;
using Npgsql;
using NpgsqlTypes;
using Aronia.Postgres;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>
/// The stored type, own visibility and placement parent a schema plan reads for its required-reference rule (#353):
/// one lookup per entry of the chain, not a scan of the site for each page of entries.
/// </summary>
public sealed class VisibilitySourcesTests(ITestOutputHelper output)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_sources_of_placed_pages_are_read_in_proportion_to_the_chain()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Postgres' planner and its statistics (SQLite's: Aronia.Sqlite.Tests.ManyPagesTests).");
        await using var host = await Routes.StartAsync();
        var home = Guid.Parse(await Routes.PageAsync(host, "home"));
        await using var connection = new NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(Ct);
        // 30,000 pages, each below a page five places earlier: the chosen pages sit about six levels deep.
        await ExecuteAsync(connection, $$"""
            SET search_path = aronia;
            INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by, revision)
                SELECT uuidv7(), 'landingPage', 'main', 'active', now(), '{}', n + 100000 FROM generate_series(1, 30000) n;
            INSERT INTO placements (entry_id, parent_id, sort_key, site_id, tree_path)
                SELECT e.id, coalesce(p.id, '{{home}}'::uuid), e.revision::text, 'main', '/x' || e.revision
                FROM entries e
                LEFT JOIN entries p ON e.revision > 100005 AND p.revision = 100000 + (e.revision - 100000) / 5 AND p.type = 'landingPage'
                WHERE e.type = 'landingPage' AND e.revision > 100000;
            """);
        await ExecuteAsync(connection, "ANALYZE entries; ANALYZE placements");
        var ids = (Guid[])(await ScalarAsync(connection,
            "SELECT array_agg(id) FROM (SELECT id FROM entries WHERE type = 'landingPage' AND revision > 120000 ORDER BY revision LIMIT 500) x"))!;

        await using var transaction = await connection.BeginTransactionAsync(Ct);
        await ExecuteAsync(connection, "SET LOCAL jit = off", transaction);
        await using var explain = new NpgsqlCommand("EXPLAIN (ANALYZE, TIMING OFF, FORMAT JSON) " + PostgresContentStore.VisibilitySourcesSql, connection, transaction);
        explain.Parameters.Add(new NpgsqlParameter { Value = ids, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid });
        var plan = JsonNode.Parse((string)(await explain.ExecuteScalarAsync(Ct))!)![0]!["Plan"]!;
        await transaction.RollbackAsync(Ct);

        var rows = Rows(plan);
        output.WriteLine($"{rows} rows read for {ids.Length} entries");
        // About 14 rows per entry when each row is looked up by key; a scan of the tables per level reads hundreds.
        Assert.InRange(rows, ids.Length, 40 * ids.Length);
    }

    /// <summary>The rows every node of the plan returned or left out, each time it ran.</summary>
    private static double Rows(JsonNode node) =>
        ((double)node["Actual Rows"]! + node.AsObject().Where(p => p.Key.StartsWith("Rows Removed by", StringComparison.Ordinal)).Sum(p => (double)p.Value!)) * (double)node["Actual Loops"]!
        + (node["Plans"]?.AsArray().Sum(n => Rows(n!)) ?? 0);

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql, NpgsqlTransaction? transaction = null)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        await command.ExecuteNonQueryAsync(Ct);
    }

    private static async Task<object?> ScalarAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync(Ct);
    }
}
