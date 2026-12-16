using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Data.Sqlite;
using Aronia.Content;
using Aronia.Hosting;
using Aronia.Operations.Entries;
using Aronia.Search;

namespace Aronia.Sqlite.Tests;

/// <summary>A database from another version, a database that isn't one, and what is kept in it for the planner.</summary>
public sealed class MigrationTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("aronia-sqlite-").FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Database => Path.Combine(_folder, "aronia.db");

    private string Copy => Migrator.CopyOf(Database);

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private SqliteStorage Open(params string[] later) => new(new SqliteStorageOptions
    {
        Path = Database,
        LockTimeout = TimeSpan.Zero,
        Migrations = [.. Migration.All, .. later.Select((sql, i) => new Migration(Migration.All.Count + i + 1, $"{Migration.All.Count + i + 1:0000}_test", sql))],
    });

    private async Task MigrateAsync(params string[] later)
    {
        using var storage = Open(later);
        await storage.MigrateAsync(Ct);
    }

    private async Task<string> RefusedAsync(params string[] later) => (await Assert.ThrowsAsync<AroniaStartupException>(() => MigrateAsync(later))).Message;

    /// <summary>Runs SQL on a file as a tool would, without this provider.</summary>
    private static object? Tool(string file, string sql)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Pooling = false }.ConnectionString);
        connection.Open();
        SqliteDb.Register(connection);
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    [Fact]
    public async Task Scripts_run_once_in_order_and_the_database_from_before_them_is_kept()
    {
        await MigrateAsync();
        Assert.Equal((long)Migration.All.Count, Tool(Database, "PRAGMA user_version"));
        Assert.False(File.Exists(Copy));

        const string one = "CREATE TABLE one (n INTEGER); INSERT INTO one VALUES (1);";
        const string two = "INSERT INTO one SELECT n + 1 FROM one;";
        await MigrateAsync(one, two);
        await MigrateAsync(one, two);
        Assert.Equal(2L, Tool(Database, "SELECT count(*) FROM one"));
        Assert.Equal((long)Migration.All.Count + 2, Tool(Database, "PRAGMA user_version"));
        Assert.Equal((long)Migration.All.Count, Tool(Copy, "PRAGMA user_version"));
        Assert.Equal(0L, Tool(Copy, "SELECT count(*) FROM sqlite_schema WHERE name = 'one'"));

        // The next upgrade's copy takes its place, and it is a database a host can go back to.
        await MigrateAsync(one, two, "DROP TABLE one;");
        Assert.Equal((long)Migration.All.Count + 2, Tool(Copy, "PRAGMA user_version"));
        File.Copy(Copy, Database, overwrite: true);
        await MigrateAsync(one, two);
        Assert.Equal(2L, Tool(Database, "SELECT count(*) FROM one"));
    }

    [Theory]
    [InlineData("CREATE TABLE half (n INTEGER); INSERT INTO entries (id) VALUES ('x');", "NOT NULL")]
    [InlineData("CREATE TABLE half (n INTEGER); INSERT INTO parts (entry_id, locale, created_at, updated_at) VALUES ('nobody', '', '', '');", "parts")]
    [InlineData("CREATE TABLE half (n INTEGER); SELECT nonsense;", "nonsense")]
    public async Task A_script_that_fails_leaves_the_database_as_it_was(string script, string why)
    {
        await MigrateAsync();
        var message = await RefusedAsync("CREATE TABLE whole (n INTEGER);", script);
        Assert.Contains(why, message, StringComparison.Ordinal);
        Assert.Contains("rolled back", message, StringComparison.Ordinal);
        // The script before it stays: it is in the version's numbers.
        Assert.Equal((long)Migration.All.Count + 1, Tool(Database, "PRAGMA user_version"));
        Assert.Equal("whole", Tool(Database, "SELECT group_concat(name) FROM sqlite_schema WHERE name IN ('half', 'whole')"));
        Assert.Equal("ok", Tool(Database, "PRAGMA integrity_check"));
    }

    [Fact]
    public async Task A_database_a_newer_version_upgraded_is_refused()
    {
        await MigrateAsync("CREATE TABLE newer (n INTEGER);");
        var message = await RefusedAsync();
        Assert.Contains("newer version of Aronia", message, StringComparison.Ordinal);
        Assert.Contains(Copy, message, StringComparison.Ordinal);
        Assert.Equal(0L, Tool(Database, "SELECT count(*) FROM newer"));
    }

    [Fact]
    public async Task A_file_that_isnt_aronias_is_refused_and_left_alone()
    {
        Tool(Database, "CREATE TABLE mine (n INTEGER)");
        Assert.Contains("not one of Aronia's", await RefusedAsync(), StringComparison.Ordinal);
        Assert.Equal(1L, Tool(Database, "SELECT count(*) FROM sqlite_schema"));

        await File.WriteAllTextAsync(Database, "Some notes that were here, longer than a header.", Ct);
        Assert.Contains("isn't a SQLite database", await RefusedAsync(), StringComparison.Ordinal);
        Assert.StartsWith("Some notes", await File.ReadAllTextAsync(Database, Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_planners_statistics_are_this_versions_whatever_was_done_to_the_file()
    {
        // A field index of the content model's, with numbers of its own, beside the schema's.
        string[] index;
        await using (var host = await SqliteHost.StartAsync(path: Database))
        {
            var page = await host.RunAsync(new CreateEntry { Type = "landingPage", Site = "main", Fields = new JsonObject { ["slug"] = "one", ["heading"] = "One" } });
            await host.RunAsync(new PublishEntry { Entry = page.Entry.Id });
            await host.Services.GetRequiredService<SearchIndexer>().RunAsync(Ct);
            index = Rows().Where(r => r.Contains(" aronia_f_", StringComparison.Ordinal)).ToArray();
        }
        Assert.NotEmpty(index);
        var expected = Rows();

        foreach (var sql in new[] { "ANALYZE", "VACUUM", "DELETE FROM sqlite_stat1", "UPDATE sqlite_stat1 SET stat = '1 1' WHERE idx = 'changes_entry'" })
        {
            Tool(Database, sql);
            await MigrateAsync();
            Assert.Equal(expected, Rows());
        }
        // Nor does VACUUM, which may number rows anew, take the search index from its documents.
        Tool(Database, "VACUUM");
        Tool(Database, "INSERT INTO search_index (search_index, rank) VALUES ('integrity-check', 1)");
        Tool(Database, "INSERT INTO draft_search_index (draft_search_index, rank) VALUES ('integrity-check', 1)");

        string[] Rows()
        {
            return ((string)Tool(Database, "SELECT group_concat(tbl || ' ' || idx || ' ' || stat, char(10) ORDER BY tbl, idx) FROM sqlite_stat1")!).Split('\n');
        }
    }
}
