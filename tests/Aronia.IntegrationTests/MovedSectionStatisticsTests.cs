using System.Text.Json.Nodes;
using Npgsql;
using Aronia.Postgres;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>
/// What a publish asks about the pages of a section scheduled to move (#327) reads in proportion to what it asks for, also when the
/// planner's statistics are from before there were any: counted in the rows the plan went through, whatever the clock says.
/// </summary>
public sealed class MovedSectionStatisticsTests(ITestOutputHelper output)
{
    private const int Pages = 2_000;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task What_a_move_looks_up_is_read_in_proportion_whatever_the_statistics_say(bool anotherSiteOnly)
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Postgres' planner and its statistics.");
        await using var host = await Routes.StartAsync();
        var home = await Routes.PageAsync(host, "home");
        await using var connection = new NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(Ct);
        await ExecuteAsync("SET search_path = aronia; ALTER TABLE routes SET (autovacuum_enabled = off)");
        if (anotherSiteOnly)
        {
            // The site doesn't occur in the statistics at all, so each of its indexes looks like it leads to nothing.
            await ExecuteAsync("INSERT INTO routes (site_id, locale, path, entry_id, kind, status, created_at) SELECT 'docs', 'nb', '/nb/was-' || n, r.entry_id, 'redirect', 301, r.created_at FROM routes r, generate_series(1, 20000) n");
            await ExecuteAsync("DELETE FROM routes WHERE site_id = 'main'");
        }
        await ExecuteAsync("VACUUM ANALYZE routes");
        await ExecuteAsync($"""
            INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by, revision)
                SELECT uuidv7(), CASE WHEN n > {Pages} THEN 'story' ELSE 'landingPage' END, 'main', 'active', e.created_at, e.created_by, n FROM entries e, generate_series(1, {2 * Pages}) n WHERE e.id = '{home}';
            INSERT INTO routes (site_id, locale, path, entry_id, kind, anchor_key, created_at) SELECT 'main', 'en', '/news', id, 'mount', 'mount:settings:newsPage', created_at FROM entries WHERE id = '{home}';
            INSERT INTO routes (site_id, locale, path, entry_id, kind, created_at) SELECT 'main', 'en', '/s/p-' || revision, id, 'canonical', created_at FROM entries WHERE type = 'landingPage' AND id <> '{home}';
            INSERT INTO routes (site_id, locale, path, entry_id, kind, anchor_route_id, anchor_key, created_at)
                SELECT 'main', 'en', '2027/p-' || e.revision, e.id, 'canonical', m.id, m.anchor_key, e.created_at FROM entries e, routes m WHERE e.type = 'story' AND m.kind = 'mount';
            """);

        // The second: with the joins an estimate of one row leads to, had they come out a little cheaper.
        foreach (var settings in new[] { "", "SET enable_hashjoin = off; SET enable_mergejoin = off" })
        {
            await ExecuteAsync(settings);
            foreach (var (what, sql, parameters) in new (string, string, object[])[]
            {
                ("the pages below a mount that moves", PostgresContentStore.AnchorCollisionsSql, ["main", "en", "mount:settings:newsPage", DBNull.Value, "/s", 20, "2027/"]),
                ("who holds the paths of pages", PostgresContentStore.RouteHoldersSql, [Every("main"), Every("en"), Numbered("/s/p-{0}"), Numbered("[\"/\",\"/s\"]")]),
            })
            {
                await using var explain = new NpgsqlCommand("EXPLAIN (ANALYZE, TIMING OFF, FORMAT JSON) " + sql, connection);
                foreach (var value in parameters)
                {
                    explain.Parameters.Add(value switch
                    {
                        DBNull => new NpgsqlParameter { Value = value, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Uuid },
                        string[] { Length: > 0 } json when json[0].StartsWith('[') => new NpgsqlParameter { Value = value, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Jsonb },
                        _ => new NpgsqlParameter { Value = value },
                    });
                }
                var plan = JsonNode.Parse((string)(await explain.ExecuteScalarAsync(Ct))!)![0]!["Plan"]!;
                output.WriteLine($"{(settings.Length > 0 ? "nested loops only, " : "")}{what}: {Rows(plan)} rows");
                Assert.True(Rows(plan) < 20 * Pages, $"{what}: {Rows(plan)} rows for {Pages} pages\n{plan.ToJsonString(new() { WriteIndented = true })}");
            }
        }

        static string[] Every(string value) => [.. Enumerable.Repeat(value, Pages)];
        static string[] Numbered(string format) => [.. Enumerable.Range(1, Pages).Select(n => format.Replace("{0}", n.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal))];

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
    }
}
