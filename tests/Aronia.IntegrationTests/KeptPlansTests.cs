using System.Net;
using System.Text.Json;
using Npgsql;
using Aronia.Postgres;
using Aronia.Query;
using Aronia.Storage;
using Aronia.Testing;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>
/// Lookups of the Query API whose plan Postgres keeps (docs/spec/02-architecture.md#kept-plans): what turns them off, that one plan serves
/// every value, that a table which grows or changes under them changes no answer, and that nothing else is read that way.
/// </summary>
public sealed class KeptPlansTests
{
    private const string Skip = "Postgres' prepared statements and plans.";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("Host=db", null, true, true)]
    [InlineData("Host=db;Max Auto Prepare=0", null, false, true)]
    [InlineData("Host=db;maxautoprepare=0", null, false, true)]
    [InlineData("Host=db;Max Auto Prepare=50", null, true, true)]
    [InlineData("Host=db;Multiplexing=true", null, false, true)]
    [InlineData("Host=db;Options=-c plan_cache_mode=auto", null, true, false)]
    [InlineData("Host=db;Options=-c work_mem=8MB", null, true, true)]
    [InlineData("Host=db", false, false, true)]
    [InlineData("Host=db;Max Auto Prepare=0", true, true, true)]
    [InlineData("Host=db;Multiplexing=true", true, false, true)]
    public void The_option_then_the_connection_string_say_whether_and_how_plans_are_kept(string connectionString, bool? option, bool enabled, bool choosesMode)
    {
        var options = new PostgresStorageOptions { ConnectionString = connectionString, PrepareStatements = option };
        var plans = options.PlansOf(new NpgsqlConnectionStringBuilder(connectionString));
        Assert.Equal((enabled, choosesMode), (plans.Enabled, plans.ChoosesMode));
        Assert.False(plans.Keeps("SELECT 1", 0));
        Assert.Equal(enabled, plans.Keeps("SELECT 1", 1));
    }

    [Fact]
    public void A_statement_is_prepared_when_it_was_read_within_the_last_minute_and_only_so_many_are()
    {
        var plans = new KeptPlans(enabled: true, choosesMode: true);
        Assert.False(plans.Keeps("a", 0));
        Assert.True(plans.Keeps("a", 59_999));
        Assert.True(plans.Keeps("a", 119_998));
        Assert.False(plans.Keeps("a", 180_000));
        for (var i = 0; i < KeptPlans.MaxStatements * 2; i++)
        {
            plans.Keeps($"b{i}", 180_000);
        }
        Assert.Equal(KeptPlans.MaxStatements - 1, Enumerable.Range(0, KeptPlans.MaxStatements * 2).Count(i => plans.Keeps($"b{i}", 180_001)));
        Assert.True(plans.Keeps("a", 180_001));
    }

    [Fact]
    public async Task Lookups_keep_one_plan_which_follows_the_tables_as_they_grow_and_change()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, Skip);
        await using var host = await Hosts.StartAsync();
        var root = Guid.Parse(await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main")));
        var page = Guid.Parse(await Entries.CreateAndPublishAsync(host, Entries.LandingPage("about", "About", site: "main", parent: root.ToString())));
        // A small site's statistics, which nothing takes again: a scan looks cheapest.
        await LatencyBenchmark.ExecuteAsync(host, """
            ALTER TABLE aronia.entries SET (autovacuum_enabled = off); ALTER TABLE aronia.placements SET (autovacuum_enabled = off);
            ALTER TABLE aronia.routes SET (autovacuum_enabled = off); ALTER TABLE aronia.published_documents SET (autovacuum_enabled = off);
            ANALYZE;
            """, Ct);
        // One connection, so what it has prepared can be looked at.
        await using var source = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(host.ConnectionString) { SearchPath = "aronia", MaxPoolSize = 1 });
        IQueryStore store = new PostgresQueryStore(source, source, new KeptPlans(enabled: true, choosesMode: true));
        async Task<string> ReadAsync(params Guid[] ids)
        {
            var urls = new ReadLocaleUrls("en", ["en"], null);
            return JsonSerializer.Serialize(new object?[]
            {
                await store.FindRouteAsync("main", "en", "/about", DateTimeOffset.UnixEpoch, Ct),
                await store.FindRouteAsync("main", "en", "/nothing", DateTimeOffset.UnixEpoch, Ct),
                await store.FindRedirectsAsync("main", ["en"], "/nothing", DateTimeOffset.UnixEpoch, Ct),
                await store.GetCanonicalRoutesAsync(ReadSource.Published, "main", ids, Ct),
                await store.GetBreadcrumbsAsync(ReadSource.Published, "main", ["en"], ids[0], true, Ct),
                await store.GetReferencedAsync(ReadSource.Published, "main", ["en"], ids, null, urls, Ct),
                await store.GetUrlsInLocaleAsync(ReadSource.Published, "main", ids, urls, Ct),
                (await store.GetFeedStatesAsync(ReadSource.Published, "main", ids, ["en"], Ct)).Values.OrderBy(s => s.EntryId).Select(s => new { s.EntryId, s.Type }),
                await store.GetDocumentsInLocalesAsync(ReadSource.Published, "main", ids, ["en"], Ct),
                await store.GetSingletonAsync(ReadSource.Published, "main", "siteSettings", "siteSettings", ["en"], Ct),
            });
        }
        var first = await ReadAsync(page);
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(first, await ReadAsync(page));
        }
        Assert.Contains("About", first, StringComparison.Ordinal);

        async Task<List<(string Statement, long Generic, long Custom)>> PreparedAsync()
        {
            var prepared = new List<(string, long, long)>();
            await using var command = source.CreateCommand("SELECT statement, generic_plans, custom_plans FROM pg_prepared_statements WHERE statement NOT LIKE '%set_config%'");
            await using var reader = await command.ExecuteReaderAsync(Ct);
            while (await reader.ReadAsync(Ct))
            {
                prepared.Add((reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2)));
            }
            return prepared;
        }
        var kept = await PreparedAsync();
        // The two routes at a path share a statement.
        Assert.Equal(10, kept.Count);
        Assert.All(kept, k => Assert.True(k is { Generic: >= 2, Custom: 0 }, k.Statement));
        async Task<long> ScannedAsync()
        {
            await using (var flush = source.CreateCommand("SELECT pg_stat_force_next_flush()"))
            {
                await flush.ExecuteNonQueryAsync(Ct);
            }
            await using var command = source.CreateCommand("SELECT sum(seq_tup_read)::bigint FROM pg_stat_user_tables WHERE relname IN ('entries', 'placements', 'routes', 'published_documents', 'parts')");
            return (long)(await command.ExecuteScalarAsync(Ct))!;
        }
        // Not by a scan either, which is what looks cheapest here and wouldn't once the site has grown.
        var scanned = await ScannedAsync();
        await ReadAsync(page);
        Assert.Equal(scanned, await ScannedAsync());
        // The settings end with each statement.
        await using (var settings = source.CreateCommand("SELECT current_setting('plan_cache_mode') || ' ' || current_setting('enable_seqscan')"))
        {
            Assert.Equal("auto on", await settings.ExecuteScalarAsync(Ct));
        }

        // The tables grow a thousandfold, and nothing takes new statistics.
        var sections = await LatencyBenchmark.SeedAsync(host, root, 5_000, 10, Ct);
        await ReadAsync(page);
        scanned = await ScannedAsync();
        Assert.Equal(first, await ReadAsync(page));
        await ReadAsync(sections);
        Assert.Equal(scanned, await ScannedAsync());

        // Another session (a migration, a schema plan on another host) changes the type of columns the statements return, and adds one.
        await using var control = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(host.ConnectionString) { SearchPath = "aronia", Pooling = false }.ConnectionString);
        await control.OpenAsync(Ct);
        await using var plain = new NpgsqlCommand("SELECT type FROM entries LIMIT 1", control);
        await plain.PrepareAsync(Ct);
        await plain.ExecuteScalarAsync(Ct);
        await ChangeTypesAsync(host);
        // What a prepared statement does then.
        Assert.Equal(PostgresErrorCodes.FeatureNotSupported, (await Assert.ThrowsAsync<PostgresException>(async () => await plain.ExecuteScalarAsync(Ct))).SqlState);
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(first, await ReadAsync(page));
        }
        // Prepared again, once each. (Npgsql leaves the outdated ones to the connection's end.)
        Assert.Equal(20, (await PreparedAsync()).Count);
    }

    [Fact]
    public async Task Running_hosts_answer_as_before_when_columns_change_under_their_statements()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, Skip);
        await using var host = await Hosts.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari", "Writes."));
        var home = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Home", author));
        await Entries.CreateAndPublishAsync(host, Entries.Article("maps", "Maps", author, parent: home));
        await using var other = await host.StartReplicaAsync();
        string[] urls = ["sites/docs/resolve?path=/en/maps", "sites/docs/resolve?path=/nb/maps", "entries?site=docs&type=article&select=heading,author", "sites/docs/tree?depth=2", "sites/docs/resolve?path=/en/nothing"];
        async Task<string> ReadAsync(AroniaTestHost from)
        {
            var answers = new List<string>();
            foreach (var url in urls)
            {
                var reply = await from.Query.GetJson(url);
                Assert.True(reply.Status is HttpStatusCode.OK or HttpStatusCode.NotFound, $"{url}: {reply.Json}");
                reply.Json.AsObject().Remove("traceId");
                answers.Add(reply.Json.ToJsonString());
            }
            return string.Join('\n', answers);
        }
        var expected = await ReadAsync(host);
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(expected, await ReadAsync(host));
            Assert.Equal(expected, await ReadAsync(other));
        }
        await ChangeTypesAsync(host);
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(expected, await ReadAsync(host));
            Assert.Equal(expected, await ReadAsync(other));
        }
    }

    private static Task ChangeTypesAsync(AroniaTestHost host) => LatencyBenchmark.ExecuteAsync(host, """
        SET search_path = aronia;
        ALTER TABLE entries ALTER COLUMN type TYPE varchar(200);
        ALTER TABLE routes ALTER COLUMN path TYPE varchar(4000), ALTER COLUMN kind TYPE varchar(40);
        ALTER TABLE published_documents ALTER COLUMN type TYPE varchar(200), ALTER COLUMN visibility TYPE varchar(200), ADD COLUMN later text;
        """, Ct);
}
