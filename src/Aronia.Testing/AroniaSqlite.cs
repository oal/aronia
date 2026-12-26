using System.Collections.Concurrent;
using Aronia.Content;
using Aronia.Hosting;
using Aronia.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Aronia.Testing;

/// <summary>
/// Test databases in SQLite files, for a site with SQLite storage: no server and no container runtime. A template is made per content
/// model by the startup code a host runs, and each test host gets a copy of its file.
/// </summary>
public static class AroniaSqlite
{
    private static readonly ConcurrentDictionary<string, TestDatabase.TemplateEntry> Templates = new();
    private static readonly Lazy<string> Folder = new(() =>
    {
        var folder = Directory.CreateDirectory(Path.Combine(Parent(), $"aronia-test-{Environment.ProcessId}-{Guid.NewGuid():N}")).FullName;
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (IOException)
            {
                // A host nobody disposed still has its file open (Windows).
            }
        };
        return folder;
    });

    /// <summary>
    /// Makes every <see cref="AroniaTestHost"/> of the process run on a SQLite file of its own, except one that names its Postgres server. Call it
    /// once, before the first host starts: a method with <c>[ModuleInitializer]</c> in the test project does.
    /// </summary>
    public static void UseInTests() => TestDatabase.Replacement = CreateDatabaseAsync;

    /// <summary>In memory where the system has a file system there with room: a test's database needn't survive anything.</summary>
    private static string Parent()
    {
        const string memory = "/dev/shm";
        return Directory.Exists(memory) && new DriveInfo(memory).AvailableFreeSpace > 1L << 30 ? memory : Path.GetTempPath();
    }

    private static async Task<TestDatabase> CreateDatabaseAsync(ContentModel model, Action<AroniaBuilder> configure)
    {
        var template = await TestDatabase.GetOrCreateTemplateAsync(Templates, model.ManifestHash, () => CreateTemplateAsync(model, configure)).ConfigureAwait(false);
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
        DeleteTemplate(file);
        try
        {
            var services = new ServiceCollection();
            services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Warning));
            services.AddAroniaCore(cms =>
            {
                cms.UseSqlite(file);
                configure(cms);
            });
            TestDatabase.PrepareTemplate(services);
            await using (var provider = services.BuildServiceProvider())
            {
                await provider.GetRequiredService<AroniaInitializer>().InitializeAsync(CancellationToken.None).ConfigureAwait(false);
            }
            // A template carries no event handler's cursor: each test host gives its own handlers theirs when it starts.
            // Closing the last connection also moves the write-ahead log into the file, which is all a copy takes.
            await using var connection = new SqliteConnection(ConnectionString(file));
            await connection.OpenAsync().ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM consumers WHERE name LIKE 'handler:%'";
            await command.ExecuteNonQueryAsync().ConfigureAwait(false);
            return file;
        }
        catch
        {
            DeleteTemplate(file);
            throw;
        }
    }

    private static void DeleteTemplate(string file)
    {
        foreach (var suffix in (string[])["", "-wal", "-shm", "-lock"])
        {
            File.Delete(file + suffix);
        }
    }
}
