using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Aronia.Postgres;
using Aronia.Storage;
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
        await ExecuteAsync(connection, """
            SET search_path = aronia;
            ALTER TABLE draft_routes SET (autovacuum_enabled = off);
            ALTER TABLE routes SET (autovacuum_enabled = off);
            """);
        await ExecuteAsync(connection, "VACUUM ANALYZE draft_routes");
        await ExecuteAsync(connection, "VACUUM ANALYZE routes");
        await ExecuteAsync(connection, $"""
            INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by, revision)
                SELECT uuidv7(), 'story', 'main', 'active', e.created_at, e.created_by, n FROM entries e, generate_series(1, {Pages}) n WHERE e.id = '{home}';
            INSERT INTO draft_routes (layer_id, site_id, locale, path, entry_id, kind, created_at, derived_from)
                SELECT l.id, 'main', 'en', '/moved/p-' || e.revision, e.id, 'canonical', e.created_at, '{home}'
                FROM entries e, (SELECT unnest(ARRAY['{Guid.Empty}'::uuid, uuidv7()]) AS id) l WHERE e.type = 'story';
            INSERT INTO routes (site_id, locale, path, entry_id, kind, status, created_at)
                SELECT 'main', 'en', '/was/p-' || e.revision, e.id, 'redirect', 301, e.created_at FROM entries e WHERE e.type = 'story';
            INSERT INTO routes (site_id, locale, path, entry_id, kind, created_at)
                SELECT 'main', 'en', '/moved/p-' || e.revision, e.id, 'canonical', e.created_at FROM entries e WHERE e.type = 'story';
            INSERT INTO routes (site_id, locale, path, entry_id, kind, created_at)
                SELECT 'main', 'en', '/moved/p-' || e.revision, e.id, 'redirect', e.created_at FROM entries e WHERE e.type = 'story';
            INSERT INTO routes (site_id, locale, path, entry_id, kind, created_at)
                SELECT 'canonical', 'nb', '/nb/fallback/p-' || e.revision, e.id, 'fallback', e.created_at FROM entries e WHERE e.type = 'story';
            INSERT INTO routes (site_id, locale, path, entry_id, kind, created_at)
                SELECT 'canonical', 'nb', '/nb/fallback/p-' || e.revision, e.id, 'redirect', e.created_at FROM entries e WHERE e.type = 'story';
            """);
        var pages = (Guid[])(await ScalarAsync(connection, "SELECT array_agg(id) FROM entries WHERE type = 'story'"))!;
        var paths = Enumerable.Range(1, Pages).Select(n => $"/was/p-{n}").ToArray();
        var sites = Enumerable.Repeat("main", Pages).ToArray();
        var locales = Enumerable.Repeat("en", Pages).ToArray();
        var replaces = Enumerable.Repeat(true, Pages).ToArray();
        var leftKinds = Enumerable.Repeat(RouteRow.Canonical, Pages).ToArray();
        var created = Enumerable.Repeat(DateTimeOffset.UnixEpoch, Pages).ToArray();
        var expires = Enumerable.Repeat(DateTimeOffset.UnixEpoch.AddYears(3), Pages).ToArray();
        var anchors = Enumerable.Repeat("", Pages).ToArray();
        NpgsqlParameter Prefixes() => new()
        {
            Value = paths.Select(p => new JsonArray([.. Aronia.Content.RoutePaths.Prefixes(p).Select(x => (JsonNode?)x)]).ToJsonString()).ToArray(),
            NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Jsonb,
        };
        var (shared, one) = (Guid.Empty, pages[..1]);

        var tooMany = new List<string>();
        // The second: with the joins an estimate of one row leads to, had they come out a little cheaper.
        foreach (var settings in new[] { "", "SET enable_hashjoin = off; SET enable_mergejoin = off" })
        {
            await ExecuteAsync(connection, settings);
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
                ("history redirects a publish replaces or a live fallback supersedes are deleted", PostgresContentStore.DeleteHistoryRedirectsForWriteSql,
                    [sites, locales, paths, replaces, Prefixes()], Pages),
                ("history redirects a publish writes are inserted", PostgresContentStore.InsertHistoryRedirectsSql,
                    [sites, locales, paths, pages, leftKinds, created, expires, replaces, anchors, Prefixes()], Pages),
                ("redirects at the paths of the moved pages' canonical routes are deleted", PostgresContentStore.DeleteSupersededRedirectsSql, [pages, "main", "en"], Pages),
                ("redirects at the paths of the moved pages' fallback routes are deleted", PostgresContentStore.DeleteSupersededRedirectsSql, [pages, "canonical", "nb"], Pages),
            })
            {
                var (rows, plan) = await RowsAsync(connection, sql, parameters);
                output.WriteLine($"{(settings.Length > 0 ? "nested loops only, " : "")}{what}: {rows} rows");
                // Each row goes through a few nodes of its plan, for two layers; a join the wrong way round goes through them all for each page.
                if (rows is 0 || rows > 20 * asked)
                {
                    tooMany.Add($"{what}: {rows} rows for {asked} pages\n{plan}");
                }
            }
        }
        Assert.True(tooMany.Count == 0, string.Join("\n", tooMany));
    }

    /// <summary>
    /// Which approved changesets a publish can stale is asked of every kind of edge there is between entries (#337), here each with rows for
    /// thousands of pages that came after the statistics, which say that one entry has most of the rows of its table.
    /// </summary>
    [Fact]
    public async Task The_approved_changesets_a_change_can_stale_are_found_in_proportion_to_what_they_hold()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Postgres' planner and its statistics (SQLite's: ManyPagesTests).");
        await using var host = await Routes.StartAsync();
        var home = Guid.Parse(await Routes.PageAsync(host, "home"));
        await using var connection = new NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(Ct);
        var (one, all, open) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        await ExecuteAsync(connection, $"""
            SET search_path = aronia;
            INSERT INTO changesets (id, title, kind, owner, state, created_at, updated_at)
                SELECT c.id, 'Some', 'named', e.created_by, c.state, e.created_at, e.created_at
                FROM entries e, (VALUES ('{one}'::uuid, 'approved'), ('{all}', 'approved'), ('{open}', 'open')) c(id, state) WHERE e.id = '{home}';
            INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by)
                SELECT uuidv7(), t, 'main', 'active', e.created_at, e.created_by
                FROM entries e, unnest(ARRAY['alone', 'placed', 'draftPlaced', 'drafted', 'moved', 'news', 'settings', 'anchored', 'options']) t WHERE e.id = '{home}';
            INSERT INTO routes (site_id, locale, path, entry_id, kind, created_at, anchor_key)
                SELECT 'main', 'en', '/' || type, id, 'mount', created_at, 'mount:settings.newsPage' FROM entries WHERE type = 'news';
            """);
        await EdgesAsync("alone", open, 200);
        foreach (var table in (string[])["entries", "changesets", "parts", "drafts", "changes", "routes", "draft_routes", "placements", "draft_places"])
        {
            await ExecuteAsync(connection, $"ALTER TABLE {table} SET (autovacuum_enabled = off)");
            await ExecuteAsync(connection, $"VACUUM ANALYZE {table}");
        }
        await ExecuteAsync(connection, $"""
            INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by, revision)
                SELECT uuidv7(), 'story', 'main', 'active', e.created_at, e.created_by, n FROM entries e, generate_series(1, {Pages}) n WHERE e.id = '{home}';
            INSERT INTO placements (entry_id, parent_id, sort_key, site_id, tree_path)
                SELECT s.id, p.id, 'x' || s.revision, 'main', 'x' || s.revision FROM entries s, entries p WHERE s.type = 'story' AND p.type = 'placed';
            INSERT INTO draft_places (entry_id, parent_id, sort_key)
                SELECT s.id, p.id, 'x' || s.revision FROM entries s, entries p WHERE s.type = 'story' AND p.type = 'draftPlaced';
            """);
        await EdgesAsync("story", all, 1);
        await ExecuteAsync(connection, $"""
            INSERT INTO changes (changeset_id, entry_id, kind, created_at, created_by)
                SELECT '{one}', id, 'unpublish', created_at, created_by FROM entries WHERE type = 'story' AND revision = 1
            """);

        Guid[] both = [.. new[] { one, all }.OrderBy(id => id.ToString(), StringComparer.Ordinal)];
        var questions = new List<(string What, Guid[] Asked, Guid[] Expected)>
        {
            ("all pages", await EntriesAsync("story"), both), ("a page with nothing below it", await EntriesAsync("alone"), []),
        };
        foreach (var above in (string[])["placed", "draftPlaced", "drafted", "moved", "news", "settings", "anchored", "options"])
        {
            questions.Add(($"the entry every page has above it, {above}", await EntriesAsync(above), both));
        }
        foreach (var settings in new[] { "", "; SET enable_hashjoin = off; SET enable_mergejoin = off" })
        {
            await ExecuteAsync(connection, PostgresContentStore.IndexLookupsOnly.Replace("SET LOCAL", "SET", StringComparison.Ordinal) + settings);
            foreach (var (what, asked, expected) in questions)
            {
                await using (var session = await host.Services.GetRequiredService<IStorage>().BeginReadAsync(Ct))
                {
                    Assert.Equal(expected, await session.Content.GetApprovedChangesetIdsAffectedByEntriesAsync(asked, Ct));
                }
                var (rows, plan) = await RowsAsync(connection, PostgresContentStore.ApprovedChangesetsAffectedSql, [asked]);
                output.WriteLine($"{(settings.Length > 0 ? "nested loops only, " : "")}{what}: {rows} rows");
                // About 40 for each page: a row of each kind of edge, through the few nodes of its lookup and those that gather them.
                Assert.True(rows > 0 && rows <= 80 * Pages, $"{what}: {rows} rows for {Pages} pages\n{plan}");
            }
        }

        async Task<Guid[]> EntriesAsync(string type) => (Guid[])(await ScalarAsync(connection, $"SELECT array_agg(id) FROM entries WHERE type = '{type}'"))!;

        // For each entry of the type: a draft and a move below other pages, a route below the mount, and a draft route that is a mount and has an anchor.
        async Task EdgesAsync(string type, Guid changeset, int times)
        {
            var from = $"FROM entries e, generate_series(1, {times}) i WHERE e.type = '{type}'";
            await ExecuteAsync(connection, $$"""
                INSERT INTO parts (entry_id, locale, created_at, updated_at) SELECT e.id, 'l' || i, e.created_at, e.created_at {{from}};
                INSERT INTO drafts (entry_id, locale, changeset_id, revision, data, parent_id, changed_fields, bases, updated_by, updated_at)
                    SELECT e.id, 'l' || i, '{{changeset}}', 1, '{}', (SELECT id FROM entries WHERE type = 'drafted'), '{}', '{}', e.created_by, e.created_at {{from}};
                INSERT INTO changes (changeset_id, entry_id, locale, kind, payload, created_at, created_by)
                    SELECT '{{changeset}}', e.id, 'l' || i, 'move', jsonb_build_object('parent', (SELECT id FROM entries WHERE type = 'moved')), e.created_at, e.created_by {{from}};
                INSERT INTO routes (site_id, locale, path, entry_id, kind, created_at, anchor_key, anchor_route_id)
                    SELECT 'main', 'en', e.type || e.revision || '-' || i, e.id, 'fallback', e.created_at, 'mount:settings.newsPage', (SELECT id FROM routes WHERE kind = 'mount') {{from}} AND e.type = 'story';
                INSERT INTO routes (site_id, locale, path, entry_id, kind, created_at) SELECT 'main', 'en', 'was-' || i, e.id, 'redirect', e.created_at {{from}} AND e.type = 'alone';
                INSERT INTO draft_routes (layer_id, site_id, locale, path, entry_id, kind, created_at, anchor_key, anchor_entry_id)
                    SELECT '{{changeset}}', 'main', 'en', e.type || e.revision || '-' || i, e.id, 'mount', e.created_at, 'mount:options.page', (SELECT id FROM entries WHERE type = 'anchored') {{from}};
                """);
        }
    }

    /// <summary>What that statement needs of the planner's settings is for it alone, and it leaves what the transaction wrote.</summary>
    [Fact]
    public async Task Asking_for_the_approved_changesets_leaves_the_transaction_as_it_was()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Postgres' planner has settings; SQLite's has none.");
        await using var host = await Routes.StartAsync();
        var home = Guid.Parse(await Routes.PageAsync(host, "home"));
        await using var connection = new NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(Ct);
        await ExecuteAsync(connection, "SET search_path = aronia; SET enable_seqscan = on; SET jit = on");
        var transaction = await connection.BeginTransactionAsync(Ct);
        await using var session = new PostgresSession(connection, transaction, "aronia");
        await ExecuteAsync(connection, $"UPDATE entries SET revision = 4711 WHERE id = '{home}'; SET LOCAL enable_hashjoin = off");
        Assert.Empty(await session.Content.GetApprovedChangesetIdsAffectedByEntriesAsync([home], Ct));
        Assert.Equal("on on off 4711", await ScalarAsync(connection,
            $"SELECT concat_ws(' ', current_setting('enable_seqscan'), current_setting('jit'), current_setting('enable_hashjoin'), revision) FROM entries WHERE id = '{home}'"));
    }

    /// <summary>The rows every node of the plan returned or left out, each time it ran.</summary>
    private static async Task<(double Rows, string Plan)> RowsAsync(NpgsqlConnection connection, string sql, object[] parameters)
    {
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        await using var explain = new NpgsqlCommand("EXPLAIN (ANALYZE, TIMING OFF, FORMAT JSON) " + sql, connection, transaction);
        foreach (var value in parameters)
        {
            explain.Parameters.Add(value switch
            {
                NpgsqlParameter parameter => parameter,
                DBNull => new NpgsqlParameter { Value = value, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Uuid },
                _ => new NpgsqlParameter { Value = value },
            });
        }
        var plan = JsonNode.Parse((string)(await explain.ExecuteScalarAsync(Ct))!)![0]!["Plan"]!;
        await transaction.RollbackAsync(Ct);
        return (Rows(plan), plan.ToJsonString(new() { WriteIndented = true }));
    }

    private static double Rows(JsonNode node) =>
        ((double)node["Actual Rows"]! + node.AsObject().Where(p => p.Key.StartsWith("Rows Removed by", StringComparison.Ordinal)).Sum(p => (double)p.Value!)) * (double)node["Actual Loops"]!
        + (node["Plans"]?.AsArray().Sum(n => Rows(n!)) ?? 0);

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        if (sql.Length > 0)
        {
            await using var command = new NpgsqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync(Ct);
        }
    }

    private static async Task<object?> ScalarAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync(Ct);
    }
}
