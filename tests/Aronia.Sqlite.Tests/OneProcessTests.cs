using System.Globalization;
using Microsoft.Data.Sqlite;
using Aronia.Hosting;

namespace Aronia.Sqlite.Tests;

/// <summary>One process has the database at a time, and it is free again however that process ended.</summary>
public sealed class OneProcessTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("aronia-sqlite-").FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Database => Path.Combine(_folder, "aronia.db");

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private SqliteStorage Open(double waitSeconds = 0) => new(new SqliteStorageOptions { Path = Database, LockTimeout = TimeSpan.FromSeconds(waitSeconds) });

    [Fact]
    public async Task A_second_process_is_told_who_has_the_database()
    {
        await using var other = OtherProcess.Start(Database);
        Assert.Equal("ready", await other.ReadAsync(Ct));
        using (var mine = Open())
        {
            var refused = await Assert.ThrowsAsync<AroniaStartupException>(async () => await mine.MigrateAsync(Ct));
            Assert.Contains($"process {other.Id} on {Environment.MachineName}", refused.Message, StringComparison.Ordinal);
            Assert.Contains("one process at a time", refused.Message, StringComparison.Ordinal);
            // Neither does anything else open it.
            await Assert.ThrowsAsync<AroniaStartupException>(async () => await mine.BeginAsync(Ct));
        }
        // A tool that only reads isn't kept out.
        await using (var tool = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ConnectionString))
        {
            await tool.OpenAsync(Ct);
            await using var count = tool.CreateCommand();
            count.CommandText = "SELECT count(*) FROM entries";
            Assert.Equal(0L, await count.ExecuteScalarAsync(Ct));
        }

        await other.KillAsync(Ct);
        using var next = Open();
        await next.MigrateAsync(Ct);
        Assert.True(await next.IsMigratedAsync(Ct));
    }

    [Fact]
    public async Task A_process_that_waits_starts_when_the_one_before_it_has_stopped()
    {
        await using var other = OtherProcess.Start(Database);
        Assert.Equal("ready", await other.ReadAsync(Ct));
        using var mine = Open(waitSeconds: 60);
        var started = mine.MigrateAsync(Ct).AsTask();
        await Task.Delay(700, Ct);
        Assert.False(started.IsCompleted);
        other.Stop();
        await started.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        // It gives up after the time it was given.
        await using var late = OtherProcess.Start(Database, waitSeconds: 1);
        var refusal = await late.ReadAsync(Ct);
        Assert.StartsWith("refused", refusal, StringComparison.Ordinal);
        Assert.Contains($"process {Environment.ProcessId} ", refusal, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Of_processes_that_start_at_once_on_a_new_file_one_gets_it()
    {
        var all = Enumerable.Range(0, 5).Select(_ => OtherProcess.Start(Database)).ToList();
        try
        {
            var said = await Task.WhenAll(all.Select(p => p.ReadAsync(Ct)));
            Assert.Single(said, "ready");
            Assert.Equal(4, said.Count(s => s.StartsWith("refused", StringComparison.Ordinal)));
        }
        finally
        {
            foreach (var process in all)
            {
                await process.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task What_a_killed_process_had_committed_is_there_and_nothing_else_is_harmed()
    {
        using (var first = Open())
        {
            await first.MigrateAsync(Ct);
            await first.Connections.WriteAsync(db => { db.Run("CREATE TABLE test_rows (n INTEGER PRIMARY KEY, filler BLOB)"); return 0; }, Ct);
        }
        var known = 0;
        for (var round = 0; round < 3; round++)
        {
            await using (var other = OtherProcess.Start(Database, waitSeconds: 10, writes: true))
            {
                Assert.Equal("ready", await other.ReadAsync(Ct));
                for (known = 0; known < 200;)
                {
                    known = int.Parse(await other.ReadAsync(Ct), CultureInfo.InvariantCulture);
                }
                await other.KillAsync(Ct);
            }
            using var next = Open();
            await next.MigrateAsync(Ct);
            var db = await next.Connections.RentAsync(Ct);
            // It may have committed one more than it had time to say.
            Assert.True(db.Number("SELECT max(n) FROM test_rows") >= known);
            Assert.Equal(0, db.Number("SELECT max(n) - count(*) FROM test_rows"));
            Assert.Equal("ok", db.List("PRAGMA integrity_check", r => r.GetString(0))[0]);
            db.Execute("DELETE FROM test_rows");
            next.Connections.Return(db);
        }
    }

    [Fact]
    public async Task Hosts_of_one_process_share_the_database_and_the_last_one_gives_it_up()
    {
        var first = Open();
        await first.MigrateAsync(Ct);
        var second = Open();
        await second.MigrateAsync(Ct);
        first.Dispose();
        await using (var other = OtherProcess.Start(Database))
        {
            Assert.StartsWith("refused", await other.ReadAsync(Ct), StringComparison.Ordinal);
        }
        second.Dispose();
        await using (var other = OtherProcess.Start(Database))
        {
            Assert.Equal("ready", await other.ReadAsync(Ct));
        }
    }

    [Fact]
    public async Task A_symbolic_link_is_the_same_database()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Making a link takes rights there.");
        using var first = Open();
        await first.MigrateAsync(Ct);
        var link = Path.Combine(_folder, "link.db");
        File.CreateSymbolicLink(link, Database);
        await using var other = OtherProcess.Start(link);
        Assert.StartsWith("refused", await other.ReadAsync(Ct), StringComparison.Ordinal);
    }
}
