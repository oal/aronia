#pragma warning disable CA1416 // The tests of Unix permissions skip themselves on Windows.
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Aronia.AspNetCore;
using Aronia.Hosting;
using Aronia.Operations;

namespace Aronia.Sqlite.Tests;

/// <summary>The database file and what is beside it: its settings, its log, a full disk, a damaged file, a folder nobody may write.</summary>
public sealed class FileTests : IDisposable
{
    private const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private readonly string _folder = Directory.CreateTempSubdirectory("aronia-sqlite-").FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Database => Path.Combine(_folder, "aronia.db");

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private SqliteStorage Open(Action<SqliteStorageOptions>? configure = null)
    {
        var options = new SqliteStorageOptions { Path = Database, LockTimeout = TimeSpan.Zero };
        configure?.Invoke(options);
        return new SqliteStorage(options);
    }

    private async Task<string> RefusedAsync()
    {
        using var storage = Open();
        return (await Assert.ThrowsAsync<AroniaStartupException>(async () => await storage.MigrateAsync(Ct))).Message;
    }

    [Theory]
    [InlineData(SqliteDurability.Full, 2)]
    [InlineData(SqliteDurability.Normal, 1)]
    public async Task Every_connection_has_the_settings(SqliteDurability durability, long synchronous)
    {
        using var storage = Open(o => o.Durability = durability);
        await storage.MigrateAsync(Ct);
        using var db = storage.Connections.Connect();
        Assert.Equal("wal", db.List("PRAGMA journal_mode", r => r.GetString(0))[0]);
        Assert.Equal(
            [synchronous, 1, 0, 1, 5000, 16 << 20, 1000, SqliteConnections.MappedBytes],
            new[] { "synchronous", "foreign_keys", "trusted_schema", "cell_size_check", "busy_timeout", "journal_size_limit", "wal_autocheckpoint", "mmap_size" }.Select(p => db.Number("PRAGMA " + p)));
    }

    [Fact]
    public async Task Only_this_user_can_read_what_is_made()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Files take their folder's rights there.");
        var database = Path.Combine(_folder, "data", "aronia.db");
        using var storage = Open(o => o.Path = database);
        await storage.MigrateAsync(Ct);
        await storage.Connections.WriteAsync(db => { db.Run("CREATE TABLE test_rows (n INTEGER)"); return 0; }, Ct);
        foreach (var file in new[] { "", "-wal", "-shm", "-lock" })
        {
            Assert.Equal(Private, File.GetUnixFileMode(database + file));
        }
        Assert.Equal(Private | UnixFileMode.UserExecute, File.GetUnixFileMode(Path.GetDirectoryName(database)!));
    }

    [Fact]
    public async Task A_database_that_was_there_becomes_this_users_alone()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Files take their folder's rights there.");
        using (var made = Open())
        {
            await made.MigrateAsync(Ct);
        }
        // As a copy put back with cp has it.
        File.SetUnixFileMode(Database, Private | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        using var storage = Open();
        await storage.MigrateAsync(Ct);
        await storage.Connections.WriteAsync(db => { db.Run("CREATE TABLE test_rows (n INTEGER)"); return 0; }, Ct);
        foreach (var file in new[] { "", "-wal", "-shm" })
        {
            Assert.Equal(Private, File.GetUnixFileMode(Database + file));
        }
    }

    /// <summary>SQLite begins its log again only when nobody reads from it. With readers taking over from each other, that is never.</summary>
    [Fact]
    public async Task The_log_is_cut_back_under_constant_reads()
    {
        const int limit = 1 << 20;
        using var storage = Open(o => o.LogLimit = limit);
        await storage.MigrateAsync(Ct);
        await storage.Connections.WriteAsync(db => { db.Run("CREATE TABLE test_rows (n INTEGER, filler BLOB)"); return 0; }, Ct);
        using var stop = new CancellationTokenSource();
        var reads = 0;
        // Each read is a snapshot of some milliseconds, and at any time there are several.
        var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                await using var session = (SqliteSession)await storage.BeginReadAsync(Ct);
                session.Db.Number("SELECT count(*) FROM test_rows");
                await Task.Delay(Random.Shared.Next(1, 8), Ct);
                session.Db.Number("SELECT count(*) FROM test_rows");
                Interlocked.Increment(ref reads);
            }
        }, Ct)).ToList();
        long largest = 0;
        const int writes = 1500;
        for (var i = 0; i < writes; i++)
        {
            await storage.Connections.WriteAsync(db => db.Execute("INSERT INTO test_rows VALUES (1, zeroblob(30000))"), Ct);
            largest = Math.Max(largest, storage.Connections.LogSize);
        }
        await stop.CancelAsync();
        await Task.WhenAll(readers);
        Assert.True(reads > 50, $"{reads} reads");
        // 45 MB written. Some is added before a cut gets its turn.
        Assert.InRange(largest, limit, 10 * limit);
        using var check = storage.Connections.Connect();
        Assert.Equal(writes, check.Number("SELECT count(*) FROM test_rows"));
    }

    [Fact]
    public async Task A_full_disk_is_a_typed_problem_and_the_site_goes_on_when_there_is_room()
    {
        await using var host = await SqliteHost.StartAsync(sqlite: o => o.MaxPages = 600, settings:
        [
            new("Aronia:Access:Grants:kari:User", "kari@example.com"),
            new("Aronia:Access:Grants:kari:Roles:0", "admin"),
        ]);
        var token = await host.Services.IssueUserTokenAsync("kari@example.com", "Tests", ["admin"], cancellationToken: Ct);
        async Task<(HttpStatusCode Status, JsonNode Json)> CreateAsync(string slug, int size)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/api/authoring/v1/entries", UriKind.Relative))
            {
                Content = JsonContent.Create(new JsonObject
                {
                    ["type"] = "landingPage", ["site"] = "main", ["parent"] = host.Home.ToString(),
                    ["fields"] = new JsonObject { ["slug"] = slug, ["heading"] = slug, ["summary"] = new string('x', size) },
                }),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await host.Query.SendAsync(request, Ct);
            return (response.StatusCode, JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!);
        }
        // What fills the disk is something that can be deleted again.
        var storage = host.Services.GetRequiredService<SqliteStorage>();
        await storage.Connections.WriteAsync(db => { db.Run("CREATE TABLE test_rows (filler BLOB)"); return 0; }, Ct);
        var full = await Assert.ThrowsAsync<SqliteException>(async () =>
        {
            for (var i = 0; i < 1000; i++)
            {
                await storage.Connections.WriteAsync(db => db.Execute("INSERT INTO test_rows VALUES (zeroblob(3500))"), Ct);
            }
        });
        Assert.Equal(13, full.SqliteErrorCode);
        Assert.True(host.Storage.IsUnavailable(full));

        var answer = (Status: HttpStatusCode.Created, Json: (JsonNode)new JsonObject());
        var made = 0;
        for (; made < 200; made++)
        {
            answer = await CreateAsync($"page-{made}", 200);
            if (answer.Status != HttpStatusCode.Created)
            {
                break;
            }
        }
        Assert.Equal((HttpStatusCode.ServiceUnavailable, "unavailable", "databaseUnavailable"), (answer.Status, (string?)answer.Json["code"], (string?)answer.Json["reason"]));
        // The site is served meanwhile, and nothing of what failed is there.
        Assert.Equal("home", await host.HeadingAsync("/"));
        Assert.Equal(made + 1, await host.CountAsync("entries"));
        Assert.Equal(0, await host.CountAsync("drafts d LEFT JOIN parts p ON p.entry_id = d.entry_id AND p.locale = d.locale WHERE p.entry_id IS NULL"));

        await storage.Connections.WriteAsync(db => db.Execute("DELETE FROM test_rows"), Ct);
        Assert.Equal(HttpStatusCode.Created, (await CreateAsync("after", 200)).Status);
        using var check = storage.Connections.Connect();
        Assert.Equal("ok", check.List("PRAGMA integrity_check", r => r.GetString(0))[0]);
    }

    /// <summary>SQLite undoes the whole transaction when the disk is full. A session inside another must not go on without it.</summary>
    [Fact]
    public async Task After_a_full_disk_nothing_more_of_the_transaction_is_written()
    {
        using var storage = Open(o => o.MaxPages = 600);
        await storage.MigrateAsync(Ct);
        await storage.Connections.WriteAsync(db => { db.Run("CREATE TABLE test_rows (filler BLOB)"); return 0; }, Ct);
        await using (var outer = (SqliteSession)await storage.BeginAsync(Ct))
        {
            await outer.BecomeWriterAsync(Ct);
            outer.Db.Execute("INSERT INTO test_rows VALUES ('outer')");
            await using (var inner = (SqliteSession)await storage.BeginAsync(Ct))
            {
                await inner.BecomeWriterAsync(Ct);
                Assert.Equal(13, Assert.Throws<SqliteException>(() => inner.Db.Execute("INSERT INTO test_rows VALUES (zeroblob(4000000))")).SqliteErrorCode);
                await Assert.ThrowsAnyAsync<Exception>(async () => await inner.CommitAsync(Ct));
            }
            // As code that had caught the problem would go on.
            await Assert.ThrowsAnyAsync<Exception>(async () => await outer.BecomeWriterAsync(Ct));
            await Assert.ThrowsAnyAsync<Exception>(async () => await outer.CommitAsync(Ct));
        }
        await using (var next = (SqliteSession)await storage.BeginAsync(Ct))
        {
            await next.BecomeWriterAsync(Ct);
            next.Db.Execute("INSERT INTO test_rows VALUES ('next')");
            await next.CommitAsync(Ct);
        }
        using var check = storage.Connections.Connect();
        Assert.Equal(["next"], check.List("SELECT filler FROM test_rows", r => r.GetString(0)));
    }

    /// <summary>A savepoint outside a transaction begins one, which its release would commit.</summary>
    [Fact]
    public async Task A_session_begun_after_the_outer_ones_transaction_was_undone_writes_nothing()
    {
        using var storage = Open(o => o.MaxPages = 600);
        await storage.MigrateAsync(Ct);
        await storage.Connections.WriteAsync(db => { db.Run("CREATE TABLE test_rows (filler BLOB)"); return 0; }, Ct);
        await using (var outer = (SqliteSession)await storage.BeginAsync(Ct))
        {
            await outer.BecomeWriterAsync(Ct);
            Assert.Throws<SqliteException>(() => outer.Write(db => db.Execute("INSERT INTO test_rows VALUES (zeroblob(4000000))")));
            await using var inner = (SqliteSession)await storage.BeginAsync(Ct);
            await Assert.ThrowsAnyAsync<Exception>(async () =>
            {
                await inner.BecomeWriterAsync(Ct);
                inner.Write(db => db.Execute("INSERT INTO test_rows VALUES ('inner')"));
                await inner.CommitAsync(Ct);
            });
        }
        using var check = storage.Connections.Connect();
        Assert.Equal(0, check.Number("SELECT count(*) FROM test_rows"));
        await storage.Connections.WriteAsync(db => db.Execute("INSERT INTO test_rows VALUES ('next')"), Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), Ct);
    }

    [Fact]
    public async Task A_damaged_database_is_refused()
    {
        using (var storage = Open())
        {
            await storage.MigrateAsync(Ct);
        }
        await using (var file = File.Open(Database, FileMode.Open, FileAccess.ReadWrite))
        {
            // The first page after SQLite's header: where the schema's tree begins.
            file.Position = 100;
            file.Write(new byte[3900]);
        }
        var message = await RefusedAsync();
        Assert.Contains("is damaged", message, StringComparison.Ordinal);
        Assert.Contains("put back a backup", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_folder_or_file_that_cant_be_written_is_refused()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows() || Environment.UserName == "root", "Needs a user whom the file system refuses something.");
        File.SetUnixFileMode(_folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            Assert.Contains("mounted read-only", await RefusedAsync(), StringComparison.Ordinal);
        }
        finally
        {
            File.SetUnixFileMode(_folder, Private | UnixFileMode.UserExecute);
        }
        using (var storage = Open())
        {
            await storage.MigrateAsync(Ct);
        }
        File.SetUnixFileMode(Database, UnixFileMode.UserRead);
        Assert.Contains("check who owns the folder", await RefusedAsync(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(8, true)] // read-only
    [InlineData(10, true)] // an error of the disk
    [InlineData(13, true)] // a full disk
    [InlineData(14, true)] // can't be opened
    [InlineData(5, false)] // busy: goes away when tried again
    [InlineData(19, false)] // a broken rule
    public void Only_a_file_that_cant_be_used_counts_as_unavailable(int code, bool unavailable)
    {
        using var storage = Open();
        Assert.Equal(unavailable, storage.IsUnavailable(new InvalidOperationException("Around it", new SqliteException("failed", code))));
        Assert.False(storage.IsUnavailable(new InvalidOperationException("A bug")));
    }

    [Theory]
    [InlineData("")]
    [InlineData(":memory:")]
    [InlineData("Data Source=aronia.db")]
    [InlineData("file:aronia.db?mode=ro")]
    public void A_path_is_a_files(string path) =>
        Assert.Contains("needs the path of a file", Assert.Throws<InvalidOperationException>(() => new SqliteStorage(new SqliteStorageOptions { Path = path })).Message, StringComparison.Ordinal);

    [Fact]
    public async Task The_status_says_what_there_is_to_know_of_the_file()
    {
        await using var host = await SqliteHost.StartAsync();
        var status = (await host.RunAsync(new GetSystemStatus())).Storage!;
        Assert.Equal("sqlite", status.Provider);
        Assert.Equal(["backup", "databaseFile"], status.Findings.Select(f => f.Check));
        Assert.Equal(["info", "ok"], status.Findings.Select(f => f.Status));
        Assert.Contains("write-ahead log", status.Findings[1].Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Backups_that_are_late_or_off_are_warned_of_outside_development()
    {
        var now = new DateTimeOffset(2027, 3, 10, 12, 0, 0, TimeSpan.Zero);
        const string nightly = "45 2 * * *";
        string Of(int? newestDaysAgo, string? schedule, string environment = "production", int madeDaysAgo = 30) =>
            StorageFindings.Backup(newestDaysAgo is { } d ? [("x", now.AddDays(-d))] : [], schedule, environment, now.AddDays(-madeDaysAgo), now).Status;
        Assert.Equal("ok", Of(1, nightly));
        Assert.Equal("warning", Of(3, nightly));
        Assert.Equal("warning", Of(null, nightly));
        Assert.Equal("ok", Of(null, nightly, madeDaysAgo: 0));
        Assert.Equal("warning", Of(0, null));
        Assert.Equal("info", Of(null, null, "development"));

        const long mb = 1_000_000;
        Assert.Equal("ok", StorageFindings.File(100 * mb, 5 * mb, 5000 * mb, 16 << 20).Status);
        Assert.Contains("too little", StorageFindings.File(100 * mb, 5 * mb, 90 * mb, 16 << 20).Message, StringComparison.Ordinal);
        Assert.Contains("kept a read open", StorageFindings.File(100 * mb, 500 * mb, null, 16 << 20).Message, StringComparison.Ordinal);
    }
}
