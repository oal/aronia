using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Aronia.Postgres;
using Aronia.Search;
using Aronia.Testing;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>
/// The Query API's connections go from one read to the next without a reset (docs/spec/02-architecture.md#connections-without-a-reset): each read must
/// leave its connection as it found it, however it ends.
/// </summary>
public sealed class ReadConnectionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_queryDataSource")]
    private static extern ref NpgsqlDataSource ReadsOf(PostgresStorage storage);

    /// <summary>All that <c>DISCARD ALL</c> would put back, but prepared statements, which are kept.</summary>
    private const string Left = """
        SELECT coalesce(string_agg(s, '; ' ORDER BY s), '') FROM (
            SELECT name || '=' || setting FROM pg_settings WHERE source = 'session'
            UNION ALL SELECT 'lock ' || locktype FROM pg_locks WHERE pid = pg_backend_pid() AND locktype = 'advisory'
            UNION ALL SELECT 'table ' || relname FROM pg_class WHERE relnamespace = pg_my_temp_schema()
            UNION ALL SELECT 'cursor ' || name FROM pg_cursors WHERE is_holdable
            UNION ALL SELECT 'listens ' || c FROM pg_listening_channels() c
            UNION ALL SELECT 'user ' || current_user WHERE current_user <> session_user) AS t(s)
        """;

    private const string Settings = "SELECT string_agg(name || '=' || setting, E'\n' ORDER BY name) FROM pg_settings";

    [Fact]
    public async Task A_read_leaves_its_connection_as_it_found_it()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Postgres' connection pools and session settings.");
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
        {
            cms.AddSite<TestModel.MainSite>().AddSite<TestModel.DocsSite>();
            // Two for operations and one for reads.
            cms.Services.Select(s => s.ImplementationInstance).OfType<PostgresStorageOptions>().Single().MaxConnections = 3;
        }, configuration: new Dictionary<string, string?> { ["Aronia:Query:StatementTimeout"] = "00:00:01" });
        var storage = host.Services.GetRequiredService<PostgresStorage>();
        var reads = ReadsOf(storage);
        await using var control = new NpgsqlConnection(host.ConnectionString);
        await control.OpenAsync(Ct);

        var (author, root) = await Entries.DocsRootAsync(host);
        var tag = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "tag", ["fields"] = new JsonObject { ["label"] = "Hiking" } });
        var page = await Entries.CreateAndPublishAsync(host, Entries.Article("bikes", "Riding bikes", author, parent: root, extra: new JsonObject { ["tags"] = new JsonArray(tag) }));
        await host.Services.GetRequiredService<SearchIndexer>().RunAsync(Ct);
        // The shared draft and a changeset hold the same entry, so a preview merges them in a session of its own.
        var changeset = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, page, null, new JsonObject { ["heading"] = "Riding old bikes" })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, page, changeset, new JsonObject { ["summary"] = "By bike" })).Expect(HttpStatusCode.OK);
        var preview = await PreviewTests.PreviewTokenAsync(host, "docs", shared: true, changeset);

        async Task<(int Server, string Text)> AskAsync(string sql)
        {
            await using var connection = await reads.OpenConnectionAsync(Ct);
            await using var command = new NpgsqlCommand(sql, connection);
            return (connection.ProcessID, (string)(await command.ExecuteScalarAsync(Ct))!);
        }
        var (server, defaults) = await AskAsync(Settings);
        async Task CheckAsync(string after)
        {
            // Before anything else runs on it: not in a transaction, open or failed.
            await using (var command = new NpgsqlCommand("SELECT state FROM pg_stat_activity WHERE pid = $1", control) { Parameters = { new() { Value = server } } })
            {
                Assert.Equal((after, "idle"), (after, (string?)await command.ExecuteScalarAsync(Ct)));
            }
            Assert.Equal((after, server, ""), (after, (await AskAsync(Left)).Server, (await AskAsync(Left)).Text));
            Assert.Equal(defaults, (await AskAsync(Settings)).Text);
        }

        string[] urls =
        [
            "sites/docs/resolve?path=/en/bikes", "search?site=docs&q=bike&snippet=true", "entries?site=docs&type=article&count=exact&sort=publishedAt",
            "entries?site=docs&where[ancestor]=" + root + "&limit=20",
            "entries?site=docs&where[ancestor]=" + root + "&limit=20&count=exact",
            "search?site=docs&q=bike&prefix=true&snippet=true", "entries/counts?site=docs&type=article&by=tags&locale=en&where[ancestor]=" + root, "sites/docs/tree?depth=3",
        ];
        foreach (var url in urls)
        {
            // From the second time on, a lookup's plan is kept.
            for (var i = 0; i < 3; i++)
            {
                (await host.Query.GetJson(url)).Expect(HttpStatusCode.OK);
                await CheckAsync(url);
            }
            (await host.Query.GetJson(url, PreviewTests.With(preview))).Expect(HttpStatusCode.OK);
            await CheckAsync("preview: " + url);
        }
        Assert.NotEqual("0", (await AskAsync("SELECT count(*)::text FROM pg_prepared_statements")).Text);

        // Reads that end badly: cancelled by the timeout, and given up by the caller.
        await using (var locked = await control.BeginTransactionAsync(Ct))
        {
            await using (var command = new NpgsqlCommand("LOCK TABLE aronia.published_documents, aronia.search_documents IN ACCESS EXCLUSIVE MODE", control, locked))
            {
                await command.ExecuteNonQueryAsync(Ct);
            }
            foreach (var url in urls[..5].Append(urls[^1]))
            {
                (await host.Query.GetJson(url)).Problem(HttpStatusCode.ServiceUnavailable, "unavailable", "queryTimeout");
                await CheckAsync("timed out: " + url);
            }
            using var soon = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            soon.CancelAfter(TimeSpan.FromMilliseconds(200));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await storage.Query.GetDocumentsInLocalesAsync(Aronia.Query.ReadSource.Published, "docs", [Guid.Parse(page)], ["en"], soon.Token));
            await CheckAsync("given up");
        }

        // A session nobody ended, with a setting of its own and a failed statement in it.
        await using (var session = await storage.BeginQueryReadAsync(Ct))
        {
            await session.LimitStatementsAsync(TimeSpan.FromMilliseconds(1), Ct);
        }
        await CheckAsync("a session left open");
        await using (var connection = await reads.OpenConnectionAsync(Ct))
        {
            await connection.BeginTransactionAsync(Ct);
            await using var batch = new NpgsqlBatch(connection) { BatchCommands = { new("SET LOCAL jit = off"), new("CREATE TEMP TABLE leftover (id int) ON COMMIT DROP"), new("SELECT 1 / 0") } };
            await Assert.ThrowsAsync<PostgresException>(async () => await batch.ExecuteNonQueryAsync(Ct));
        }
        await CheckAsync("a failed batch in a transaction left open");

        // And there is no reset, which would have hidden a setting left behind above. Last, as this leaves one.
        await using (var connection = await reads.OpenConnectionAsync(Ct))
        {
            await using var command = new NpgsqlCommand("SET work_mem = '5MB'", connection);
            await command.ExecuteNonQueryAsync(Ct);
        }
        Assert.Equal((server, "work_mem=5120"), await AskAsync(Left));
    }
}
