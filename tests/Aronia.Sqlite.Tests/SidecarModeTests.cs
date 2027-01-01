#pragma warning disable CA1416 // The tests of Unix permissions skip themselves on Windows.
using System.Runtime.InteropServices;

namespace Aronia.Sqlite.Tests;

/// <summary>The files SQLite keeps beside the database are for its user only, also when SQLite makes them again later.</summary>
public sealed class SidecarModeTests : IDisposable
{
    private const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode Shared = Private | UnixFileMode.GroupRead | UnixFileMode.OtherRead;

    private readonly string _folder = Directory.CreateTempSubdirectory("aronia-sqlite-mode-").FullName;
    private readonly int _umask;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [DllImport("libc")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int umask(int mask);

    public SidecarModeTests()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows has no Unix file modes.");
        // The usual umask, 022, which lets everyone read a new file.
        _umask = umask(0x12);
    }

    public void Dispose()
    {
        if (!OperatingSystem.IsWindows())
        {
            _ = umask(_umask);
        }
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    [Fact]
    public async Task Sidecars_SQLite_makes_again_are_for_this_user_only()
    {
        var database = Path.Combine(_folder, "aronia.db");
        using var storage = new SqliteStorage(new SqliteStorageOptions { Path = database, LockTimeout = TimeSpan.Zero });
        await storage.MigrateAsync(Ct);
        await storage.Connections.WriteAsync(db => { db.Run("CREATE TABLE test_rows (n INTEGER)"); return 0; }, Ct);

        // Closing the last connection makes SQLite remove its log and shared memory. Then the file is as a copy put back
        // over it: readable by everyone, and the next write makes the side files again.
        var only = await storage.Connections.RentAsync(Ct);
        storage.Connections.Return(only, broken: true);
        File.SetUnixFileMode(database, Shared);
        Assert.False(File.Exists(database + "-wal"));
        Assert.False(File.Exists(database + "-shm"));

        await storage.Connections.WriteAsync(db => db.Execute("INSERT INTO test_rows VALUES (1)"), Ct);

        foreach (var file in new[] { database + "-wal", database + "-shm" })
        {
            Assert.Equal(Private, File.GetUnixFileMode(file));
        }
    }
}
