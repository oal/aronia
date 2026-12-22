using System.Text.Json.Nodes;
using Npgsql;
using Aronia.Postgres;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>
/// Drafting a move writes a draft route for every page below it, and publishing one a redirect for each: what runs next is planned with
/// statistics from before them, when every index looks like it leads to one row (#324). The statements over those rows must read them in
/// proportion to the rows even so, which is counted here in the rows their plans went through, whatever the clock says.
/// </summary>
public sealed class StaleStatisticsTests(ITestOutputHelper output)
{
    private const int Pages = 2_000;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Statements_over_what_a_move_wrote_read_it_once_whatever_the_statistics_say()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Postgres' planner and its statistics (SQLite's: ManyPagesTests).");
        await using var host = await Routes.StartAsync();
        var home = Guid.Parse(await Routes.PageAsync(host, "home"));
        await using var connection = new NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(Ct);
        // No statistics but those of the tables without the rows; nothing may come by and take newer ones.
        await ExecuteAsync("""
            SET search_path = aronia;
            ALTER TABLE draft_routes SET (autovacuum_enabled = off);
            ALTER TABLE routes SET (autovacuum_enabled = off);
            """);
        await ExecuteAsync("VACUUM ANALYZE draft_routes");
        await ExecuteAsync("VACUUM ANALYZE routes");
        await ExecuteAsync($"""
            INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by, revision)
                SELECT uuidv7(), 'story', 'main', 'active', e.created_at, e.created_by, n FROM entries e, generate_series(1, {Pages}) n WHERE e.id = '{home}';
            INSERT INTO draft_routes (layer_id, site_id, locale, path, entry_id, kind, created_at, derived_from)
                SELECT l.id, 'main', 'en', '/moved/p-' || e.revision, e.id, 'canonical', e.created_at, '{home}'
                FROM entries e, (SELECT unnest(ARRAY['{Guid.Empty}'::uuid, uuidv7()]) AS id) l WHERE e.type = 'story';
            INSERT INTO routes (site_id, locale, path, entry_id, kind, status, created_at)
                SELECT 'main', 'en', '/was/p-' || e.revision, e.id, 'redirect', 301, e.created_at FROM entries e WHERE e.type = 'story';
            """);
        var pages = (Guid[])(await ScalarAsync("SELECT array_agg(id) FROM entries WHERE type = 'story'"))!;
        var paths = Enumerable.Range(1, Pages).Select(n => $"/was/p-{n}").ToArray();
        var (shared, one) = (Guid.Empty, pages[..1]);

        var tooMany = new List<string>();
        // The second: with the joins an estimate of one row leads to, had they come out a little cheaper.
        foreach (var settings in new[] { "", "SET enable_hashjoin = off; SET enable_mergejoin = off" })
        {
            await ExecuteAsync(settings);
            foreach (var (what, sql, parameters, asked) in new (string, string, object[], int)[]
            {
                ("the derived routes of all pages are deleted", PostgresContentStore.DeleteDerivedDraftRoutesSql, [shared, "main", "en", pages], Pages),
                ("the derived route of one page is deleted", PostgresContentStore.DeleteDerivedDraftRoutesSql, [shared, "main", "en", one], 1),
                ("what a page was projected to is deleted", PostgresContentStore.DeleteProjectedDraftRoutesSql, [shared, one[0], 0L, DBNull.Value], 1),
                ("a page's route in a layer is read", PostgresContentStore.DraftRouteSql, [shared, "main", "en", one[0]], 1),
                ("the routes of all pages are read", PostgresContentStore.EntryDraftRoutesSql, [pages, shared], Pages),
                ("the routes of one page are read", PostgresContentStore.EntryDraftRoutesSql, [one, shared], 1),
                ("the canonical routes of all pages are read", PostgresContentStore.CanonicalDraftRoutesSql, [new[] { shared }, pages], Pages),
                ("the canonical route of one page is read", PostgresContentStore.CanonicalDraftRoutesSql, [new[] { shared }, one], 1),
                ("redirects at the paths of all pages are deleted", PostgresContentStore.DeleteHistoryRedirectsSql, ["main", "en", paths], Pages),
            })
            {
                var (rows, plan) = await RowsAsync(sql, parameters);
                output.WriteLine($"{(settings.Length > 0 ? "nested loops only, " : "")}{what}: {rows} rows");
                // Each row goes through a few nodes of its plan, for two layers; a join the wrong way round goes through them all for each page.
                if (rows is 0 || rows > 20 * asked)
                {
                    tooMany.Add($"{what}: {rows} rows for {asked} pages\n{plan}");
                }
            }
        }
        Assert.True(tooMany.Count == 0, string.Join("\n", tooMany));

        // The rows every node of the plan returned or left out, each time it ran.
        async Task<(double Rows, string Plan)> RowsAsync(string sql, object[] parameters)
        {
            await using var transaction = await connection.BeginTransactionAsync(Ct);
            await using var explain = new NpgsqlCommand("EXPLAIN (ANALYZE, TIMING OFF, FORMAT JSON) " + sql, connection, transaction);
            foreach (var value in parameters)
            {
                explain.Parameters.Add(value is DBNull ? new NpgsqlParameter { Value = value, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Uuid } : new NpgsqlParameter { Value = value });
            }
            var plan = JsonNode.Parse((string)(await explain.ExecuteScalarAsync(Ct))!)![0]!["Plan"]!;
            await transaction.RollbackAsync(Ct);
            return (Rows(plan), plan.ToJsonString(new() { WriteIndented = true }));
        }

        static double Rows(JsonNode node) =>
            ((double)node["Actual Rows"]! + node.AsObject().Where(p => p.Key.StartsWith("Rows Removed by", StringComparison.Ordinal)).Sum(p => (double)p.Value!)) * (double)node["Actual Loops"]!
            + (node["Plans"]?.AsArray().Sum(n => Rows(n!)) ?? 0);

        async Task ExecuteAsync(string sql)
        {
            if (sql.Length > 0)
            {
                await using var command = new NpgsqlCommand(sql, connection);
                await command.ExecuteNonQueryAsync(Ct);
            }
        }

        async Task<object?> ScalarAsync(string sql)
        {
            await using var command = new NpgsqlCommand(sql, connection);
            return await command.ExecuteScalarAsync(Ct);
        }
    }
}
