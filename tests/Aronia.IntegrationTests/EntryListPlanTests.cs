using System.Text.Json.Nodes;
using Npgsql;
using Aronia.Postgres;
using Aronia.Storage;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>
/// That a page of <c>entries.find</c> by last edit is read from an index in its order, whatever the types, and not sorted out of
/// every entry. SQLite's counterpart is <c>EntryListTests</c>.
/// </summary>
public sealed class EntryListPlanTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static EntryFindQuery Query(string? site = "main", params string[] types) => new(null, 51)
    {
        Types = types.Length == 0 ? null : types,
        SiteId = site,
        VariantTypes = ["type0", "type1"],
        Sort = EntrySorts.UpdatedAt,
        DefaultLocales = new Dictionary<string, string> { ["main"] = "en" },
        SharedDefaultLocale = "en",
    };

    [Fact]
    public async Task A_page_by_last_edit_reads_the_page_and_not_every_entry()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Postgres' plans; SQLite's are in EntryListTests.");
        await using var host = await Routes.StartAsync();
        var home = await Routes.PageAsync(host, "home");
        await using var connection = new NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(Ct);
        // 20 000 entries of ten types, a third without a site, edited in another order than they were made; two rows each, as published.
        await using (var seed = new NpgsqlCommand($"""
            SET search_path = aronia;
            CREATE TEMP TABLE seed AS SELECT n, uuidv7() AS id, 'type' || n % 10 AS type, CASE WHEN n % 3 < 2 THEN 'main' END AS site,
                timestamptz '2027-01-01' + make_interval(secs => (n::bigint * 7919) % 30000000) AS edited FROM generate_series(1, 20000) n;
            INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by)
                SELECT s.id, s.type, s.site, 'active', s.edited, e.created_by FROM seed s, entries e WHERE e.id = '{home}';
            INSERT INTO entry_find_keys (entry_id, shared, locale, type, site_id, lifecycle, status, edited_at, editor)
                SELECT id, v, l, type, site, 'active', 'published', edited, 'user-' || n % 50 FROM seed, unnest(ARRAY[true, false]) v, unnest(CASE WHEN n % 10 < 2 THEN ARRAY['', 'en'] ELSE ARRAY[''] END) l;
            ANALYZE entries;
            ANALYZE entry_find_keys;
            """, connection))
        {
            await seed.ExecuteNonQueryAsync(Ct);
        }

        var after = new EntryFindPosition(new DateTimeOffset(2027, 6, 1, 0, 0, 0, TimeSpan.Zero), "", Guid.NewGuid());
        foreach (var (name, query) in new[]
        {
            ("the site's", Query()), ("the site's, oldest first", Query() with { Descending = false }), ("the site's, further on", Query() with { After = after }),
            ("every site's", Query(site: null)), ("a limited grant's", Query(site: null) with { ReadableSites = ["main"] }),
            ("a changeset's", Query() with { Changeset = Guid.NewGuid() }), ("some types'", Query("main", "type1", "type2", "type3")),
        })
        {
            var (index, rows, plan) = await KeysReadAsync(connection, query);
            Assert.True(index == "entry_find_keys_view_edited", $"{name}: {plan}");
            // The page's, and those of other sites and types among them.
            Assert.True(rows < 500, $"{name}: {rows} keys read\n{plan}");
        }
        // One type has an index of its own.
        Assert.Equal("entry_find_keys_edited", (await KeysReadAsync(connection, Query("main", "type1"))).Index);
    }

    /// <summary>The index the page's keys are read from, and how many of them, those filtered out included.</summary>
    private static async Task<(string? Index, double Rows, string Plan)> KeysReadAsync(NpgsqlConnection connection, EntryFindQuery query)
    {
        await using var explain = new NpgsqlCommand("EXPLAIN (ANALYZE, BUFFERS, TIMING OFF, FORMAT JSON) " + PostgresContentStore.FindSql(query), connection);
        explain.Parameters.AddRange(PostgresContentStore.FindParameters(query));
        var plan = JsonNode.Parse((string)(await explain.ExecuteScalarAsync(Ct))!)![0]!["Plan"]!;
        var scan = Assert.Single(Nodes(plan), n => (string?)n["Alias"] == "k");
        return ((string?)scan["Index Name"], (double)scan["Actual Loops"]! * ((double)scan["Actual Rows"]! + ((double?)scan["Rows Removed by Filter"] ?? 0)), plan.ToJsonString());

        static IEnumerable<JsonNode> Nodes(JsonNode node) => [node, .. node["Plans"]?.AsArray().SelectMany(p => Nodes(p!)) ?? []];
    }
}
