using System.Text.Json.Nodes;
using Npgsql;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>
/// The find keys a transaction's entries get at commit (refresh_entry_find_keys) are looked up entry by entry, but estimated so high that
/// Postgres would compile the statement for a changeset of 50 pages, which took longer than running it (#452).
/// </summary>
public sealed class FindKeysPlanTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_find_keys_of_many_entries_are_written_without_compiling_the_statement()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Postgres' JIT compilation; SQLite has none.");
        await using var host = await Routes.StartAsync();
        var home = Guid.Parse(await Routes.PageAsync(host, "home"));
        await using var connection = new NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(Ct);
        // auto_explain hands this connection the plans of the statements inside the function. With jit_above_cost at 0 any statement that may
        // be compiled is, so the test doesn't hang on an estimate.
        await ExecuteAsync(connection, $"""
            SET search_path = aronia;
            INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by)
                SELECT uuidv7(), 'story', 'main', 'active', e.created_at, e.created_by FROM entries e, generate_series(1, 5) WHERE e.id = '{home}';
            {BulkSeeds.PublishedParts("SELECT id FROM entries WHERE type = 'story'", home.ToString())}
            ANALYZE;
            LOAD 'auto_explain';
            SET auto_explain.log_min_duration = 0;
            SET auto_explain.log_nested_statements = on;
            SET auto_explain.log_analyze = on;
            SET auto_explain.log_timing = off;
            SET auto_explain.log_format = json;
            SET auto_explain.log_level = notice;
            SET jit = on;
            SET jit_above_cost = 0;
            """);

        var (cost, compiled) = await RefreshAsync();
        Assert.False(compiled, $"compiled, at an estimate of {cost}");

        // What the function's own setting prevents: without it, the same statement is compiled.
        await ExecuteAsync(connection, "ALTER FUNCTION refresh_entry_find_keys(uuid[], text[]) RESET jit");
        (cost, compiled) = await RefreshAsync();
        Assert.True(compiled, $"not compiled, at an estimate of {cost}");

        async Task<(double Cost, bool Compiled)> RefreshAsync()
        {
            var plans = new List<string>();
            void Add(object sender, NpgsqlNoticeEventArgs e) => plans.Add(e.Notice.MessageText);
            connection.Notice += Add;
            await ExecuteAsync(connection, "SELECT refresh_entry_find_keys(ARRAY(SELECT id FROM entries WHERE type = 'story'), '{}')");
            connection.Notice -= Add;
            var insert = Assert.Single(plans, p => p.Contains("\"Operation\": \"Insert\"", StringComparison.Ordinal));
            var plan = JsonNode.Parse(insert[insert.IndexOf('{', StringComparison.Ordinal)..])!;
            return ((double)plan["Plan"]!["Total Cost"]!, plan["JIT"] is not null);
        }
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }
}
