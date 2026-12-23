using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Content;
using Aronia.Hosting;
using Aronia.Jobs;
using Aronia.Operations;
using Aronia.Operations.Entries;

namespace Aronia.Sqlite.Tests;

/// <summary>The storage.backup job's copies, and a host started on one.</summary>
public sealed class BackupTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<JsonNode> BackUpAsync(SqliteHost host)
    {
        var run = await host.RunAsync(new RunJob { Job = "storage.backup" });
        await host.Services.GetRequiredService<JobScheduler>().RunPendingAsync(Ct);
        var done = await host.RunAsync(new GetJobRun { Run = run.Id });
        Assert.Equal(("succeeded", null), (done.State, done.Error));
        return done.Result!;
    }

    private static T Ask<T>(string file, string sql)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return (T)command.ExecuteScalar()!;
    }

    [Fact]
    public async Task A_copy_made_while_others_write_is_whole_and_starts_a_host()
    {
        await using var host = await SqliteHost.StartAsync();
        using var stop = new CancellationTokenSource();
        var written = 0;
        var writer = Task.Run(async () =>
        {
            for (; !stop.IsCancellationRequested; written++)
            {
                await host.PageAsync($"page-{written}");
            }
        }, Ct);
        while (Volatile.Read(ref written) < 5)
        {
            await Task.Delay(5, Ct);
        }
        var before = Volatile.Read(ref written);
        var result = await BackUpAsync(host);
        await stop.CancelAsync();
        await writer;

        var copy = (string)result["path"]!;
        Assert.Equal(Path.Combine(Path.GetDirectoryName(host.Path)!, "backups"), Path.GetDirectoryName(copy));
        Assert.Matches(@"^aronia-\d{8}T\d{6}Z\.db$", Path.GetFileName(copy));
        Assert.Equal(new FileInfo(copy).Length, (long)result["bytes"]!);
        Assert.Equal(1, (int)result["kept"]!);
        Assert.Equal("ok", Ask<string>(copy, "PRAGMA integrity_check"));
        // One file that only this user reads, and nothing half done beside it.
        Assert.Equal([copy], Directory.GetFiles(Path.GetDirectoryName(copy)!));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(copy));
        }

        await using var restored = await SqliteHost.StartAsync(path: copy);
        Assert.Equal("page-0", await restored.HeadingAsync("/page-0"));
        Assert.InRange(await restored.CountAsync("entries WHERE type = 'landingPage'"), before, written + 1);
        await restored.RunAsync(new CreateEntry { Type = "landingPage", Site = "main", Fields = new JsonObject { ["slug"] = "after", ["heading"] = "After" } });
    }

    [Fact]
    public async Task The_newest_copies_are_kept_and_other_files_left_alone()
    {
        var folder = Directory.CreateTempSubdirectory("aronia-sqlite-backups-").FullName;
        try
        {
            await using var host = await SqliteHost.StartAsync(settings:
            [
                new("Aronia:Storage:Sqlite:Backup:Folder", folder),
                new("Aronia:Storage:Sqlite:Backup:Keep", "2"),
            ]);
            var storage = host.Services.GetRequiredService<SqliteStorage>();
            string[] others = ["aronia-20200101T000000Z.db.txt", "aronia-notes.db", "other-20200101T000000Z.db"];
            foreach (var other in others)
            {
                await File.WriteAllTextAsync(Path.Combine(folder, other), "x", Ct);
            }
            var start = new DateTimeOffset(2027, 3, 1, 2, 45, 0, TimeSpan.Zero);
            for (var day = 0; day < 4; day++)
            {
                await storage.BackupAsync(start.AddDays(day), Ct);
            }
            Assert.Equal(["aronia-20270303T024500Z.db", "aronia-20270304T024500Z.db", .. others], Directory.GetFiles(folder).Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal)
                .OrderBy(f => others.Contains(f)));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>They still have whoever was deleted since.</summary>
    [Fact]
    public async Task What_an_upgrade_or_a_restore_left_goes_after_thirty_days()
    {
        await using var host = await SqliteHost.StartAsync();
        var storage = host.Services.GetRequiredService<SqliteStorage>();
        var copies = new UpgradeCopies(host.Path);
        var now = DateTimeOffset.UtcNow;
        string[] left = [copies.PathOf(1, 2), copies.PathOf(2, 3) + ".partial", DatabaseFile.ReplacedLog(host.Path)];
        void Age(int days) => Array.ForEach(left, p => File.SetLastWriteTimeUtc(p, now.UtcDateTime.AddDays(-days)));
        foreach (var path in left)
        {
            await File.WriteAllTextAsync(path, "x", Ct);
        }
        Age(29);
        await storage.BackupAsync(now, Ct);
        Assert.All(left, p => Assert.True(File.Exists(p)));
        Age(31);
        var abandoned = Path.Combine(Path.GetDirectoryName(host.Path)!, "backups", "aronia-20260101T024500Z.db.partial");
        string[] killed = [abandoned, abandoned + "-journal"];
        foreach (var path in killed)
        {
            await File.WriteAllTextAsync(path, "x", Ct);
            File.SetLastWriteTimeUtc(path, now.UtcDateTime.AddDays(-2));
        }
        await storage.BackupAsync(now.AddSeconds(1), Ct);
        Assert.All(left.Concat(killed), p => Assert.False(File.Exists(p)));
    }

    [Fact]
    public async Task A_stopped_backup_leaves_nothing()
    {
        await using var host = await SqliteHost.StartAsync();
        var storage = host.Services.GetRequiredService<SqliteStorage>();
        await using (var read = await host.Storage.BeginReadAsync(Ct))
        {
            await host.Storage.GetStatusAsync(read, Ct);
        }
        using var stopped = new CancellationTokenSource();
        var db = storage.Connections.Connect();
        using (db)
        {
            await stopped.CancelAsync();
            var backups = new Backups(host.Path, Path.Combine(Path.GetDirectoryName(host.Path)!, "backups"), 7);
            Assert.ThrowsAny<Exception>(() => backups.Make(db, DateTimeOffset.UtcNow, stopped.Token));
            Assert.Empty(Directory.GetFiles(Path.Combine(Path.GetDirectoryName(host.Path)!, "backups")));
        }
        await host.PageAsync("after");
    }

    /// <summary>A copy put back by hand beside the log of the database it replaces: SQLite would replay that log into it.</summary>
    [Fact]
    public async Task A_copy_put_back_beside_the_old_log_is_the_copy()
    {
        var folder = Directory.CreateTempSubdirectory("aronia-sqlite-").FullName;
        try
        {
            var database = Path.Combine(folder, "aronia.db");
            await using (var host = await SqliteHost.StartAsync())
            {
                var copy = (string)(await BackUpAsync(host))["path"]!;
                // Pages of every size of change after it, still in the log of a host that was killed.
                for (var i = 0; i < 10; i++)
                {
                    await host.PageAsync($"later-{i}");
                }
                File.Copy(copy, database);
                File.Copy(host.Path + "-wal", database + "-wal");
                File.Copy(host.Path + "-shm", database + "-shm");
            }
            Assert.True(new FileInfo(database + "-wal").Length > 100_000);
            await using (var restored = await SqliteHost.StartAsync(path: database))
            {
                Assert.Equal("home", await restored.HeadingAsync("/"));
                Assert.Null(await restored.HeadingAsync("/later-1"));
                Assert.Equal(1, await restored.CountAsync("entries"));
            }
            Assert.Equal("ok", Ask<string>(database, "PRAGMA integrity_check"));
            // Moved, not deleted: it may be the only trace of those writes.
            Assert.InRange(File.GetLastWriteTimeUtc(database + "-wal-replaced"), DateTime.UtcNow.AddMinutes(-5), DateTime.UtcNow.AddMinutes(1));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task A_copy_opened_in_another_environment_is_restored_until_adopted()
    {
        await using var host = await SqliteHost.StartAsync();
        var copy = (string)(await BackUpAsync(host))["path"]!;
        await using var staging = await SqliteHost.StartAsync(settings: [new("Aronia:Environment", "test"), new("Aronia:EnvironmentName", "staging")], path: copy);
        var environment = staging.Services.GetRequiredService<EnvironmentState>();
        Assert.True(environment.Restored);
        Assert.False(await environment.AllowsOutboundAsync(Ct));
        // Jobs stay off with the rest of the outbound work: a queued one waits.
        var run = await staging.RunAsync(new RunJob { Job = "storage.backup" });
        await staging.Services.GetRequiredService<JobScheduler>().RunPendingAsync(Ct);
        Assert.Equal("queued", (await staging.RunAsync(new GetJobRun { Run = run.Id })).State);
    }

    [Theory]
    [InlineData("development", null, null)]
    [InlineData("development", "12h", "12h")]
    [InlineData("production", null, "45 2 * * *")]
    [InlineData("production", "off", null)]
    [InlineData("test", "0 4 * * 0", "0 4 * * 0")]
    public void The_schedule_is_nightly_where_content_is_real(string environment, string? configured, string? expected) =>
        Assert.Equal(expected, new SqliteBackupOptions { Schedule = configured }.ScheduleIn(environment));

    [Fact]
    public async Task The_job_is_listed_with_its_schedule()
    {
        await using var host = await SqliteHost.StartAsync(settings: [new("Aronia:Storage:Sqlite:Backup:Schedule", "30 1 * * *")]);
        var jobs = await host.RunAsync(new ListJobs());
        var job = Assert.Single(jobs.Items, j => j.Name == "storage.backup");
        Assert.Equal("30 1 * * *", job.Schedule);
        Assert.False(job.Destructive);
    }

    [Fact]
    public async Task Copies_made_while_the_clock_was_ahead_go_before_the_new_ones()
    {
        await using var host = await SqliteHost.StartAsync(settings: [new("Aronia:Storage:Sqlite:Backup:Keep", "2")]);
        var storage = host.Services.GetRequiredService<SqliteStorage>();
        var now = new DateTimeOffset(2027, 3, 1, 2, 45, 0, TimeSpan.Zero);
        await storage.BackupAsync(now.AddYears(9), Ct);
        await storage.BackupAsync(now.AddYears(10), Ct);

        var first = await storage.BackupAsync(now, Ct);
        Assert.True(first.Bytes > 0);
        var second = await storage.BackupAsync(now.AddDays(1), Ct);
        Assert.Equal([first.Path, second.Path], Directory.GetFiles(Path.GetDirectoryName(first.Path)!).Order(StringComparer.Ordinal));
        Assert.Equal("warning", StorageFindings.Backup([("x", now.AddYears(9))], "45 2 * * *", "production", now.AddDays(-30), now).Status);
    }
}
