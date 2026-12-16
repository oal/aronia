using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Aronia.Content;
using Aronia.Hosting;
using Aronia.Sqlite;
using Aronia.Testing;

namespace Aronia.TestStorage;

/// <summary>
/// Databases for tests in SQLite files: a template per content model, made by the startup code a host runs, and a copy of
/// its file per test. With <c>ARONIA_TEST_STORAGE=sqlite</c> every <see cref="AroniaTestHost"/> runs on one, except a host
/// that names its Postgres server.
/// </summary>
public static class SqliteTestStorage
{
    public const string EnvironmentVariable = "ARONIA_TEST_STORAGE";

    private static readonly ConcurrentDictionary<string, Lazy<Task<string>>> Templates = new();
    private static readonly Lazy<string> Folder = new(() =>
    {
        // In memory where the system has a file system there: the test server for Postgres doesn't wait for a disk either.
        var folder = Directory.CreateDirectory(Path.Combine(Directory.Exists("/dev/shm") ? "/dev/shm" : Path.GetTempPath(), $"aronia-test-{Environment.ProcessId}")).FullName;
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Directory.Delete(folder, recursive: true);
        return folder;
    });

    public static bool Selected => string.Equals(Environment.GetEnvironmentVariable(EnvironmentVariable), "sqlite", StringComparison.OrdinalIgnoreCase);

    /// <summary>Makes the process's test hosts use SQLite when the environment says so. Each test assembly calls it as it loads.</summary>
    public static void UseIfSelected()
    {
        if (Selected)
        {
            TestDatabase.Replacement = CreateDatabaseAsync;
        }
    }

    private static async Task<TestDatabase> CreateDatabaseAsync(ContentModel model, Action<AroniaBuilder> configure)
    {
        var template = await Templates.GetOrAdd(model.ManifestHash, _ => new Lazy<Task<string>>(() => CreateTemplateAsync(model, configure))).Value.ConfigureAwait(false);
        var name = "test-" + Guid.NewGuid().ToString("N")[..16];
        var file = Path.Combine(Folder.Value, name + ".db");
        File.Copy(template, file);
        return new TestDatabase(name, ConnectionString(file), cms => cms.UseSqlite(file, o => o.AnyRoles = true), () =>
        {
            foreach (var suffix in (string[])["", "-wal", "-shm", "-lock"])
            {
                File.Delete(file + suffix);
            }
            return Task.CompletedTask;
        });
    }

    private static string ConnectionString(string file) => new SqliteConnectionStringBuilder { DataSource = file, Pooling = false }.ConnectionString;

    private static async Task<string> CreateTemplateAsync(ContentModel model, Action<AroniaBuilder> configure)
    {
        var file = Path.Combine(Folder.Value, $"template-{model.ManifestHash.Replace("sha256:", "", StringComparison.Ordinal)[..16]}.db");
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Warning));
        services.AddAroniaCore(cms =>
        {
            cms.UseSqlite(file);
            configure(cms);
        });
        await using (var provider = services.BuildServiceProvider())
        {
            await provider.GetRequiredService<AroniaInitializer>().InitializeAsync(CancellationToken.None).ConfigureAwait(false);
        }
        // A template carries no event handler's cursor: each test host gives its own handlers theirs when it starts.
        // Closing the last connection also moves the write-ahead log into the file, which is all a copy takes.
        await using var db = await TestDb.OpenAsync(ConnectionString(file)).ConfigureAwait(false);
        await db.ExecuteAsync("DELETE FROM aronia.consumers WHERE name LIKE 'handler:%'").ConfigureAwait(false);
        return file;
    }
}
