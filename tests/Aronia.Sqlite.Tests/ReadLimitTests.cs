using System.Diagnostics;
using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Operations.Entries;
using Aronia.Storage;

namespace Aronia.Sqlite.Tests;

/// <summary>A slow read is stopped when its time is up or its caller has left, and nothing else is.</summary>
public sealed class ReadLimitTests
{
    private const string Endless = "WITH n (i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n) SELECT count(*) FROM n";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<SqliteHost> StartAsync() => SqliteHost.StartAsync(settings: [new("Aronia:Query:StatementTimeout", "00:00:00.300")]);

    private static async Task<(HttpStatusCode Status, JsonNode Json)> GetAsync(SqliteHost host, string query, CancellationToken ct)
    {
        using var response = await host.Query.GetAsync(new Uri("/api/query/v1/" + query, UriKind.Relative), ct);
        return (response.StatusCode, JsonNode.Parse(await response.Content.ReadAsStringAsync(ct))!);
    }

    /// <summary>Puts documents that never come to an end in place of the published ones, or the real ones back.</summary>
    private static async Task SlowAsync(SqliteHost host, bool slow)
    {
        await using var session = (SqliteSession)await host.Storage.BeginAsync(Ct);
        await session.BecomeWriterAsync(Ct);
        session.Db.Run(slow
            ? $"ALTER TABLE published_documents RENAME TO real_documents; CREATE VIEW published_documents AS SELECT d.rowid AS rowid, d.* FROM real_documents d WHERE length(d.etag) > ({Endless})"
            : "DROP VIEW published_documents; ALTER TABLE real_documents RENAME TO published_documents");
        await session.CommitAsync(Ct);
    }

    [Fact]
    public async Task A_query_api_read_longer_than_the_statement_timeout_is_a_typed_problem()
    {
        await using var host = await StartAsync();
        await SlowAsync(host, true);
        const string list = "entries?site=main&type=landingPage";
        var started = Stopwatch.GetTimestamp();
        var (status, problem) = await GetAsync(host, list, Ct);
        Assert.Equal((HttpStatusCode.ServiceUnavailable, "unavailable", "queryTimeout"), (status, (string?)problem["code"], (string?)problem["reason"]));
        Assert.InRange(Stopwatch.GetElapsedTime(started).TotalSeconds, 0.25, 20);

        var batch = new JsonObject
        {
            ["a"] = new JsonObject { ["entries"] = new JsonObject { ["site"] = "main", ["type"] = "landingPage" } },
            ["b"] = new JsonObject { ["entries"] = new JsonObject { ["site"] = "main", ["type"] = "landingPage", ["limit"] = 1 } },
        };
        var (_, answers) = await GetAsync(host, "batch?q=" + Uri.EscapeDataString(batch.ToJsonString()), Ct);
        Assert.Equal(("queryTimeout", "queryTimeout"), ((string?)answers["a"]?["reason"], (string?)answers["b"]?["reason"]));

        // A writer isn't held up by it, nor stopped with it.
        var reading = GetAsync(host, list, Ct);
        await host.RunAsync(new CreateEntry { Type = "landingPage", Site = "main", Fields = new JsonObject { ["slug"] = "new", ["heading"] = "New" } });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await reading).Status);

        await SlowAsync(host, false);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(host, list, Ct)).Status);
    }

    [Fact]
    public async Task A_request_that_is_given_up_stops_its_read()
    {
        // No time limit: only the caller's leaving ends it.
        await using var host = await SqliteHost.StartAsync(settings: [new("Aronia:Query:StatementTimeout", "00:00:00")]);
        await SlowAsync(host, true);
        using var left = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => GetAsync(host, "entries?site=main&type=landingPage", left.Token));

        // Every connection for reads comes back.
        var connections = host.Services.GetRequiredService<SqliteStorage>().Connections;
        var all = new List<SqliteDb>();
        for (var i = 0; i < new SqliteStorageOptions().MaxConnections; i++)
        {
            all.Add(await connections.RentAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(20), Ct));
        }
        all.ForEach(db => connections.Return(db));
    }

    [Fact]
    public async Task A_limit_ends_with_the_read_it_was_for()
    {
        await using var host = await SqliteHost.StartAsync();
        using var db = host.Services.GetRequiredService<SqliteStorage>().Connections.Connect();
        for (var round = 0; round < 50; round++)
        {
            using (db.Limit(TimeSpan.FromMilliseconds(5), Ct))
            {
                Assert.Equal(9, Assert.Throws<SqliteException>(() => db.Number(Endless)).SqliteErrorCode);
            }
            // The same connection, at once, for much longer than that.
            Assert.Equal(300_000, db.Number("WITH n (i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 300000) SELECT count(*) FROM n"));
        }
        using var gone = new CancellationTokenSource();
        using (db.Limit(null, gone.Token))
        {
            Assert.Equal(1, db.Number("SELECT 1"));
            gone.CancelAfter(50);
            Assert.ThrowsAny<OperationCanceledException>(() => db.Number(Endless));
        }
        Assert.Equal(1, db.Number("SELECT 1"));
    }

    /// <summary>Reading a long text is one step of SQLite's, so the function itself looks whether the time is up.</summary>
    [Fact]
    public async Task A_filter_over_long_texts_is_stopped_between_them()
    {
        await using var host = await StartAsync();
        var text = string.Join(' ', Enumerable.Range(0, 20_000).Select(i => "word" + i));
        await using var session = (SqliteSession)await host.Storage.BeginQueryReadAsync(Ct);
        var started = Stopwatch.GetTimestamp();
        // Minutes, if it went on to the end.
        var stopped = Assert.Throws<SqliteException>(() => session.Read(db => db.List(
            "WITH n (i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 20000) SELECT count(*) FROM n WHERE text_matches($1 || i, 'english', 'absent')", r => r.GetInt64(0), Sql.Text(text)), Ct));
        Assert.True(host.Storage.IsStatementTimeout(stopped));
        Assert.InRange(Stopwatch.GetElapsedTime(started).TotalSeconds, 0.25, 10);
    }

    [Fact]
    public async Task Only_the_query_apis_sessions_have_the_limit_and_a_writers_statements_are_never_stopped()
    {
        await using var host = await StartAsync();
        const string slow = "WITH n (i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < $1) SELECT count(*) FROM n";
        // Long enough on any machine: as many rows as take twice the limit and more.
        var rows = 100_000;
        using (var db = host.Services.GetRequiredService<SqliteStorage>().Connections.Connect())
        {
            for (var took = TimeSpan.Zero; took < TimeSpan.FromMilliseconds(400); rows *= 2)
            {
                var started = Stopwatch.GetTimestamp();
                db.List(slow, r => r.GetInt64(0), Sql.Int(rows));
                took = Stopwatch.GetElapsedTime(started);
            }
        }
        long Count(SqliteSession session, CancellationToken ct) => session.Read(db => db.List(slow, r => r.GetInt64(0), Sql.Int(rows)), ct)[0];

        await using (var session = (SqliteSession)await host.Storage.BeginQueryReadAsync(Ct))
        {
            var stopped = Assert.Throws<SqliteException>(() => Count(session, Ct));
            Assert.True(host.Storage.IsStatementTimeout(stopped));
        }
        await using (var session = (SqliteSession)await host.Storage.BeginReadAsync(Ct))
        {
            Assert.Equal(rows, Count(session, Ct));
        }
        await using (var session = (SqliteSession)await host.Storage.BeginAsync(Ct))
        {
            await session.BecomeWriterAsync(Ct);
            session.Db.Run("CREATE TABLE test_rows (n INTEGER)");
            using var left = new CancellationTokenSource();
            left.CancelAfter(100);
            // The caller has left by the time it ends; what was written before stays in the transaction.
            Assert.Equal(rows, Count(session, left.Token));
            await session.CommitAsync(Ct);
        }
        Assert.Equal(0, await host.CountAsync("test_rows"));
    }

    [Fact]
    public async Task A_caller_that_leaves_while_a_text_is_read_is_no_error_of_the_databases()
    {
        await using var host = await SqliteHost.StartAsync();
        using var db = host.Services.GetRequiredService<SqliteStorage>().Connections.Connect();
        using var gone = new CancellationTokenSource();
        var text = string.Join(' ', Enumerable.Range(0, 20_000).Select(i => "word" + i));
        using (db.Limit(null, gone.Token))
        {
            gone.CancelAfter(100);
            Assert.ThrowsAny<OperationCanceledException>(() => db.List(
                "WITH n (i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 20000) SELECT count(*) FROM n WHERE text_matches($1 || i, 'english', 'absent')", r => r.GetInt64(0), Sql.Text(text)));
        }
    }

    /// <summary>Anyone may ask with filters of any shape, and each is a statement of its own.</summary>
    [Fact]
    public async Task Statements_of_many_shapes_are_not_all_kept()
    {
        await using var host = await SqliteHost.StartAsync();
        using var db = host.Services.GetRequiredService<SqliteStorage>().Connections.Connect();
        db.Number("SELECT " + string.Join(" + ", Enumerable.Repeat("(1)", SqliteDb.MaxKeptEach / 5).Chunk(500).Select(c => "(" + string.Join(" + ", c) + ")")));
        Assert.Equal(0, db.Kept);
        for (var shape = 1; shape < 500; shape++)
        {
            db.Number("SELECT " + string.Join(" + ", Enumerable.Repeat("1", shape)));
            Assert.InRange(db.Kept, 1, SqliteDb.MaxKept);
        }
        // One that is kept is used again and counted once.
        db.Number("SELECT 1");
        var kept = db.Kept;
        db.Number("SELECT 1");
        Assert.Equal(kept, db.Kept);
    }

    [Theory]
    [InlineData("and")]
    [InlineData("or")]
    public async Task A_filter_as_wide_as_the_limit_on_terms_is_answered(string by)
    {
        await using var host = await SqliteHost.StartAsync();
        var where = new JsonObject { [by] = new JsonArray([.. Enumerable.Range(0, 998).Select(_ => (JsonNode)new JsonObject())]) };
        using var body = new StringContent(new JsonObject { ["all"] = new JsonObject { ["entries"] = new JsonObject { ["site"] = "main", ["type"] = "landingPage", ["where"] = where } } }.ToJsonString(),
            System.Text.Encoding.UTF8, "application/json");
        using var response = await host.Query.PostAsync(new Uri("/api/query/v1/batch", UriKind.Relative), body, Ct);
        var answer = JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!;
        Assert.True(answer["all"]?["items"] is JsonArray { Count: 1 }, answer.ToJsonString());
    }
}
