using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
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
    [InlineData("Host=db;Options=--plan-cache-mode=auto", null, true, false)]
    [InlineData("Host=db;Options=-c work_mem=8MB", null, true, true)]
    [InlineData("Host=db", false, false, true)]
    [InlineData("Host=db;Max Auto Prepare=0", true, true, true)]
    [InlineData("Host=db;Multiplexing=true", true, false, true)]
    public void The_option_then_the_connection_string_say_whether_and_how_plans_are_kept(string connectionString, bool? option, bool enabled, bool choosesMode)
    {
        var options = new PostgresStorageOptions { ConnectionString = connectionString, PrepareStatements = option };
        var plans = options.PlansOf(new NpgsqlDataSourceBuilder(connectionString));
        Assert.Equal((enabled, choosesMode), (plans.Enabled, plans.ChoosesMode));
        Assert.False(plans.Keeps("SELECT 1", 0));
        Assert.Equal(enabled, plans.Keeps("SELECT 1", 1));
    }

    [Fact]
    public void A_statement_is_prepared_when_it_was_read_within_the_last_minute()
    {
        var plans = new KeptPlans(enabled: true, choosesMode: true);
        Assert.False(plans.Keeps("a", 0));
        Assert.True(plans.Keeps("a", 59_999));
        Assert.True(plans.Keeps("a", 119_998));
        Assert.False(plans.Keeps("a", 180_000));
        Assert.True(plans.Keeps("a", 180_001));
    }

    [Fact]
    public async Task The_settings_a_plan_is_made_with_end_with_its_statement()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, Skip);
        await using var host = await Hosts.StartAsync();
        // One open connection throughout: closing it would reset its settings.
        await using var connection = new NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(Ct);
        const string Settings = "SELECT current_setting('plan_cache_mode') || ' ' || current_setting('enable_seqscan')";
        var plans = new KeptPlans(enabled: true, choosesMode: true);
        async Task<string> KeptAsync() => (await plans.ReadAsync(connection, Settings + " WHERE $1 = $1", r => r.GetString(0), Ct, new NpgsqlParameter { Value = 1 })).Single();
        async Task<object?> PlainAsync()
        {
            await using var command = new NpgsqlCommand(Settings, connection);
            return await command.ExecuteScalarAsync(Ct);
        }
        Assert.Equal("auto on", await KeptAsync());
        Assert.Equal("force_generic_plan off", await KeptAsync());
        Assert.Equal("auto on", await PlainAsync());
        // Nor do they stay when the statement fails.
        const string Failing = "SELECT 1 / $1";
        await plans.ReadAsync(connection, Failing, r => r.GetInt32(0), Ct, new NpgsqlParameter { Value = 1 });
        await Assert.ThrowsAsync<PostgresException>(async () => await plans.ReadAsync(connection, Failing, r => r.GetInt32(0), Ct, new NpgsqlParameter { Value = 0 }));
        Assert.Equal("auto on", await PlainAsync());
    }

    /// <summary>Reads made together: what is kept is planned as it is alone, and what isn't as if nothing beside it were.</summary>
    [Fact]
    public async Task In_a_batch_only_the_lookups_are_kept_and_a_changed_column_changes_no_answer()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, Skip);
        await using var host = await Hosts.StartAsync();
        await LatencyBenchmark.ExecuteAsync(host, "CREATE TABLE public.kept (id int, name text); INSERT INTO public.kept VALUES (1, 'one'), (2, 'two')", Ct);
        await using var source = NpgsqlDataSource.Create(host.ConnectionString);
        // One open connection throughout: closing it would reset its settings.
        await using var connection = await source.OpenConnectionAsync(Ct);
        var plans = new KeptPlans(enabled: true, choosesMode: true);
        const string Settings = "SELECT current_setting('plan_cache_mode') || ' ' || current_setting('enable_seqscan')";
        const string Lookup = "SELECT name FROM public.kept WHERE id = $1";
        async Task<string> TogetherAsync(string failing = "1")
        {
            var together = new ReadsTogether();
            Task<IReadOnlyList<string>> Add(string sql, int value, bool lookup) =>
                together.AddAsync(sql, r => r.GetString(0), [new NpgsqlParameter { Value = value }], lookup);
            Task<IReadOnlyList<string>>[] answers =
            [
                Add(Lookup, 2, true), Add(Settings + " WHERE $1 = 1", 1, false), Add(Settings + " WHERE $1 = $1", 1, true), Add(Lookup + " OR id = 2 ORDER BY id", 1, false),
                Add(Lookup, 1, true), Add($"SELECT (1 / {failing})::text WHERE $1 = 1", 1, false),
            ];
            await together.SendAsync(source, connection, plans, Ct);
            return string.Join("; ", (await Task.WhenAll(answers)).Select(rows => string.Join(",", rows)));
        }
        async Task<string> PlainAsync(string sql)
        {
            await using var command = new NpgsqlCommand(sql, connection);
            return (string)(await command.ExecuteScalarAsync(Ct))!;
        }
        const string Prepared = "SELECT coalesce(string_agg(statement || ' ' || (generic_plans > 0) || ' ' || custom_plans, '; ' ORDER BY statement), '') FROM pg_prepared_statements WHERE statement NOT LIKE '%set_config%'";
        const string Kept = "two; auto on; force_generic_plan off; one,two; one; 1";

        // The lookup is there twice, so it is kept from the first batch on; the other from the second.
        Assert.Equal(Kept.Replace("force_generic_plan off", "auto on", StringComparison.Ordinal), await TogetherAsync());
        Assert.Equal(Kept, await TogetherAsync());
        Assert.Equal(Kept, await TogetherAsync());
        Assert.Equal("auto on", await PlainAsync(Settings));
        Assert.Equal($"{Settings} WHERE $1 = $1 true 0; {Lookup} true 0", await PlainAsync(Prepared));
        await Assert.ThrowsAsync<PostgresException>(() => TogetherAsync(failing: "($1 - 1)"));
        Assert.Equal("auto on", await PlainAsync(Settings));

        // The column changes under the kept statement, which then fails after the others in the batch have answered.
        await LatencyBenchmark.ExecuteAsync(host, "ALTER TABLE public.kept ALTER COLUMN name TYPE varchar(10)", Ct);
        Assert.Equal(Kept.Replace("force_generic_plan off", "auto on", StringComparison.Ordinal), await TogetherAsync());
        Assert.Equal(Kept, await TogetherAsync());
        Assert.Equal("auto on", await PlainAsync(Settings));
    }

    [Theory]
    [InlineData(false, null, true)]
    [InlineData(true, null, false)]
    [InlineData(true, true, true)]
    public async Task Nothing_is_prepared_behind_a_pooler_unless_the_site_says_so(bool pooler, bool? option, bool prepares)
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, Skip);
        await using var host = await Hosts.StartAsync();
        var through = new NpgsqlDataSourceBuilder(host.ConnectionString);
        var to = through.ConnectionStringBuilder;
        (to.SearchPath, to.MaxPoolSize, to.SslMode, to.GssEncryptionMode) = ("aronia", 1, SslMode.Disable, GssEncryptionMode.Disable);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var relay = RelayAsync(listener, to.Host!, to.Port, ownProcessId: pooler, stop.Token);
        (to.Host, to.Port) = ("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port);
        var plans = new PostgresStorageOptions { ConnectionString = host.ConnectionString, PrepareStatements = option }.PlansOf(through);
        await using (var source = through.Build())
        {
            var store = new PostgresQueryStore(source, source, plans);
            for (var i = 0; i < 3; i++)
            {
                await store.FindRouteAsync("docs", "en", "/nothing", DateTimeOffset.UnixEpoch, Ct);
                await store.GetRoutesAsync(ReadSource.Published, "docs", [Guid.NewGuid()], Ct);
                await store.GetTreePageAsync(new TreeQuery(ReadSource.Published, "docs", "en", null, 1, 10, 100, null, []), Ct);
            }
            await using var command = source.CreateCommand("SELECT count(*) FROM pg_prepared_statements");
            // The route's holders, its redirect, the entry's routes, and the settings they are planned with; the tree's walk and its own setting.
            Assert.Equal(prepares ? 6L : 0L, await command.ExecuteScalarAsync(Ct));
        }
        await stop.CancelAsync();
        await relay.ContinueWith(_ => { }, TaskScheduler.Default);
    }

    /// <summary>Passes connections on to the server, as a pooler does; with <paramref name="ownProcessId"/> it gives the client a process id of its own, as PgBouncer does.</summary>
    private static async Task RelayAsync(TcpListener listener, string host, int port, bool ownProcessId, CancellationToken ct)
    {
        while (true)
        {
            var client = await listener.AcceptTcpClientAsync(ct);
            _ = Task.Run(async () =>
            {
                using var server = new TcpClient();
                using var _ = client;
                await server.ConnectAsync(host, port, ct);
                var (up, down) = (client.GetStream(), server.GetStream());
                var sending = up.CopyToAsync(down, ct);
                // Until the first ReadyForQuery, message by message: a type, a length with itself, the body. BackendKeyData starts with the process id.
                var head = new byte[5];
                do
                {
                    await down.ReadExactlyAsync(head, ct);
                    var body = new byte[BinaryPrimitives.ReadInt32BigEndian(head.AsSpan(1)) - 4];
                    await down.ReadExactlyAsync(body, ct);
                    if (ownProcessId && head[0] == 'K')
                    {
                        BinaryPrimitives.WriteInt32BigEndian(body, 1_234_567_890);
                    }
                    await up.WriteAsync(head, ct);
                    await up.WriteAsync(body, ct);
                }
                while (head[0] != 'Z');
                await Task.WhenAny(sending, down.CopyToAsync(up, ct));
            }, ct);
        }
    }

    [Fact]
    public async Task Lookups_keep_one_plan_until_their_tables_are_analyzed_or_change()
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
                await store.GetRoutesAsync(ReadSource.Published, "main", ids, Ct),
                await store.GetBreadcrumbsAsync(ReadSource.Published, "main", ["en"], ids[0], true, false, Ct),
                await store.GetReferencedAsync(ReadSource.Published, "main", ["en"], ids, null, urls, Ct),
                await store.GetUrlsInLocaleAsync(ReadSource.Published, "main", ids, urls, Ct),
                (await store.GetFeedStatesAsync(ReadSource.Published, "main", ids, ["en"], Ct)).Values.OrderBy(s => s.EntryId).Select(s => new { s.EntryId, s.Type }),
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
        // A read whose text is written after what a request selects is planned each time, and so are documents by id.
        var cut = new DocumentFieldCut(new Dictionary<string, IReadOnlyList<string>?> { ["article"] = ["heading"] });
        for (var i = 0; i < 3; i++)
        {
            await store.GetSingletonAsync(ReadSource.Published, "main", "siteSettings", "siteSettings", ["en"], Ct, cut);
            await store.GetReferencedAsync(ReadSource.Published, "main", ["en"], [root], null, null, Ct, cut);
            await store.GetDocumentsInLocalesAsync(ReadSource.Published, "main", [root], ["en"], Ct);
        }
        Assert.Equal(10, (await PreparedAsync()).Count);

        // Rows read in the tables, by scans and through indexes: a plan can walk a whole index too.
        async Task<(long Scanned, long Fetched)> RowsAsync()
        {
            await using (var flush = source.CreateCommand("SELECT pg_stat_force_next_flush()"))
            {
                await flush.ExecuteNonQueryAsync(Ct);
            }
            await using var command = source.CreateCommand("""
                SELECT (SELECT sum(seq_tup_read)::bigint FROM pg_stat_user_tables WHERE relname = ANY($1)),
                       (SELECT sum(idx_tup_read)::bigint FROM pg_stat_user_indexes WHERE relname = ANY($1))
                """);
            command.Parameters.Add(new NpgsqlParameter { Value = new[] { "entries", "placements", "routes", "published_documents", "parts" } });
            await using var reader = await command.ExecuteReaderAsync(Ct);
            await reader.ReadAsync(Ct);
            return (reader.GetInt64(0), reader.GetInt64(1));
        }
        // Not by a scan either, which is what looks cheapest here and wouldn't once the site has grown.
        var before = await RowsAsync();
        await ReadAsync(page);
        Assert.Equal(before.Scanned, (await RowsAsync()).Scanned);

        // The tables grow a thousandfold. The answers hold at once; the plans, made for a small site, only when Postgres has analyzed the tables
        // (autovacuum does, within about a minute).
        var sections = await LatencyBenchmark.SeedAsync(host, root, 5_000, 10, Ct);
        Assert.Equal(first, await ReadAsync(page));
        await LatencyBenchmark.ExecuteAsync(host, "ANALYZE", Ct);
        Assert.Equal(first, await ReadAsync(page));
        await ReadAsync(sections);
        before = await RowsAsync();
        await ReadAsync(page);
        var after = await RowsAsync();
        Assert.Equal(before.Scanned, after.Scanned);
        Assert.InRange(after.Fetched - before.Fetched, 1, 200);
        Assert.All(await PreparedAsync(), k => Assert.Equal(0, k.Custom));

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
