using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Data.Sqlite;
using Aronia.Content;
using Aronia.Hosting;
using Aronia.Operations.Entries;
using Aronia.Query;
using Aronia.Search;

namespace Aronia.Sqlite.Tests;

/// <summary>A database from another version, a database that isn't one, and what is kept in it for the planner.</summary>
public sealed class MigrationTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("aronia-sqlite-").FullName;

    private static int Latest => Migration.All[^1].Version;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Database => Path.Combine(_folder, "aronia.db");

    private UpgradeCopies Copies => new(Database);

    /// <summary>The copy there is, when there is one.</summary>
    private string Copy => Assert.Single(Copies.List()).Path;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private SqliteStorage Open(params string[] later) => new(new SqliteStorageOptions
    {
        Path = Database,
        LockTimeout = TimeSpan.Zero,
        Migrations = [.. Migration.All, .. later.Select((sql, i) => new Migration(Latest + i + 1, $"{Latest + i + 1:0000}_test", sql))],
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
        Assert.Equal((long)Latest, Tool(Database, "PRAGMA user_version"));
        Assert.Empty(Copies.List());

        const string one = "CREATE TABLE one (n INTEGER); INSERT INTO one VALUES (1);";
        const string two = "INSERT INTO one SELECT n + 1 FROM one;";
        await MigrateAsync(one, two);
        await MigrateAsync(one, two);
        Assert.Equal(2L, Tool(Database, "SELECT count(*) FROM one"));
        Assert.Equal((long)Latest + 2, Tool(Database, "PRAGMA user_version"));
        Assert.Equal((long)Latest, Tool(Copy, "PRAGMA user_version"));
        Assert.Equal(0L, Tool(Copy, "SELECT count(*) FROM sqlite_schema WHERE name = 'one'"));

        // The next upgrade's copy takes its place, and it is a database a host can go back to.
        await MigrateAsync(one, two, "DROP TABLE one;");
        Assert.Equal((long)Latest + 2, Tool(Copy, "PRAGMA user_version"));
        File.Copy(Copy, Database, overwrite: true);
        await MigrateAsync(one, two);
        Assert.Equal(2L, Tool(Database, "SELECT count(*) FROM one"));
    }

    [Fact]
    public async Task A_script_numbered_before_one_that_has_run_runs_when_it_comes()
    {
        var one = new Migration(Latest + 1, "one", "CREATE TABLE one (n INTEGER);");
        var two = new Migration(Latest + 2, "two", "CREATE TABLE two (n INTEGER);");
        await MigrateWithAsync(two);
        Assert.Equal((long)Latest + 2, Tool(Database, "PRAGMA user_version"));
        await MigrateWithAsync(one, two);
        await MigrateWithAsync(one, two);
        Assert.Equal(2L, Tool(Database, "SELECT count(*) FROM sqlite_schema WHERE name IN ('one', 'two')"));
        Assert.Equal((long)Latest + 2, Tool(Database, "PRAGMA user_version"));
        // From before the scripts were listed: every one up to its version has run.
        Tool(Database, "DROP TABLE system_migrations");
        await MigrateWithAsync(one, two);
        Assert.Equal((long)Latest + 2, Tool(Database, "PRAGMA user_version"));
    }

    private async Task MigrateWithAsync(params Migration[] more)
    {
        using var storage = new SqliteStorage(new SqliteStorageOptions { Path = Database, LockTimeout = TimeSpan.Zero, Migrations = [.. Migration.All, .. more] });
        Assert.False(File.Exists(Database) && await storage.IsMigratedAsync(Ct) && Tool(Database, $"SELECT count(*) FROM sqlite_schema WHERE name = '{more[0].Name}'") is 0L);
        await storage.MigrateAsync(Ct);
        Assert.True(await storage.IsMigratedAsync(Ct));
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
        Assert.Equal((long)Latest + 1, Tool(Database, "PRAGMA user_version"));
        Assert.Equal("whole", Tool(Database, "SELECT group_concat(name) FROM sqlite_schema WHERE name IN ('half', 'whole')"));
        Assert.Equal("ok", Tool(Database, "PRAGMA integrity_check"));
    }

    [Fact]
    public async Task A_database_a_newer_version_upgraded_is_refused()
    {
        await MigrateAsync();
        await MigrateAsync("CREATE TABLE newer (n INTEGER);");
        var message = await RefusedAsync();
        Assert.Contains("newer version of Aronia", message, StringComparison.Ordinal);
        Assert.Contains(Copy, message, StringComparison.Ordinal);
        Assert.Equal(0L, Tool(Database, "SELECT count(*) FROM newer"));

        // Another upgrade's copy isn't one to go back to.
        File.Move(Copy, Copies.PathOf(Latest - 1, Latest));
        message = await RefusedAsync();
        Assert.DoesNotContain("-before-upgrade", message, StringComparison.Ordinal);
        Assert.Contains("a backup", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_host_starts_on_a_database_a_newer_version_upgraded_only_with_the_setting()
    {
        await using (await SqliteHost.StartAsync(path: Database))
        {
        }
        var schema = Latest;
        // The newer version's upgrade has left a copy, and so has one of its own that was cut off.
        Tool(Database, $"PRAGMA user_version = {schema + 2}");
        string[] copies = [Copies.PathOf(schema, schema + 2), Copies.PathOf(schema + 1, schema + 3)];
        foreach (var copy in copies)
        {
            await File.WriteAllTextAsync(copy, "a copy", Ct);
        }
        Tool(Database, "DELETE FROM system_keys");

        var refused = await Assert.ThrowsAsync<AroniaStartupException>(() => SqliteHost.StartAsync(path: Database));
        Assert.Contains($"its schema has version {schema + 2}, and this version knows up to version {schema}.", refused.Message, StringComparison.Ordinal);
        Assert.Contains("Aronia:Storage:AllowNewerDatabase", refused.Message, StringComparison.Ordinal);
        Assert.Equal(0L, Tool(Database, "SELECT count(*) FROM system_keys"));

        await using var host = await SqliteHost.StartAsync(path: Database, settings: [new("Aronia:Storage:AllowNewerDatabase", "true")]);
        await host.RunAsync(new CreateEntry { Type = "landingPage", Site = "main", Fields = new JsonObject { ["slug"] = "one", ["heading"] = "One" } });
        Assert.True(await host.Storage.IsMigratedAsync(Ct));
        await using var read = await host.Storage.BeginReadAsync(Ct);
        var finding = Assert.Single((await host.Storage.GetStatusAsync(read, Ct))!.Findings, f => f.Check == "systemSchema");
        Assert.Equal("warning", finding.Status);
        Assert.Contains($"version {schema + 2}", finding.Message, StringComparison.Ordinal);
        Assert.Equal(schema + 2L, Tool(Database, "PRAGMA user_version"));
        Assert.All(copies, copy => Assert.True(File.Exists(copy)));
    }

    private const string One = "CREATE TABLE one (n INTEGER); INSERT INTO one VALUES (1);", Two = "CREATE TABLE two (n INTEGER);", Fails = "SELECT nonsense;";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_upgrade_started_again_keeps_the_copy_from_before_it_began(bool laterVersion)
    {
        await MigrateAsync();
        var schema = Latest;
        // An upgrade long ago left one too.
        await File.WriteAllTextAsync(Copies.PathOf(1, schema), "older", Ct);
        Tool(Database, "INSERT INTO system_keys (name, value) VALUES ('before', x'01')");

        for (var again = 0; again < 3; again++)
        {
            await RefusedAsync(One, Fails, Two);
            Assert.Equal((long)schema + 1, Tool(Database, "PRAGMA user_version"));
            Tool(Database, "DELETE FROM system_keys WHERE name = 'before'");
            var copy = Copies.OfUnfinished(schema + 1)!.Path;
            Assert.Equal((long)schema, Tool(copy, "PRAGMA user_version"));
            Assert.Equal(1L, Tool(copy, "SELECT count(*) FROM system_keys WHERE name = 'before'"));
        }

        // The same version with its script mended, or the next.
        await (laterVersion ? MigrateAsync(One, Two, "CREATE TABLE three (n INTEGER);") : MigrateAsync(One, "CREATE TABLE mended (n INTEGER);", Two));
        Assert.Equal(Copies.PathOf(schema, schema + 3), Copy);
        Assert.Equal((long)schema, Tool(Copy, "PRAGMA user_version"));
        Assert.Equal(1L, Tool(Copy, "SELECT count(*) FROM system_keys WHERE name = 'before'"));
    }

    [Fact]
    public async Task An_upgrade_that_changed_nothing_before_it_stopped_is_copied_again()
    {
        await MigrateAsync();
        await RefusedAsync(Fails);
        // The version before it goes on being used, and then is upgraded.
        await MigrateAsync();
        Tool(Database, "INSERT INTO system_keys (name, value) VALUES ('since', x'01')");
        await MigrateAsync(One);
        Assert.Equal(1L, Tool(Copy, "SELECT count(*) FROM system_keys WHERE name = 'since'"));
    }

    /// <summary>A copy put back has a rollback journal until it is switched. One left by an upgrade cut off would be taken for the next copy's.</summary>
    [Fact]
    public async Task The_scripts_run_with_a_write_ahead_log_on_a_copy_put_back_too()
    {
        await MigrateAsync();
        await MigrateAsync(One);
        File.Move(Copy, Database, overwrite: true);
        await MigrateAsync("CREATE TABLE seen AS SELECT journal_mode FROM pragma_journal_mode;");
        Assert.Equal("wal", Tool(Database, "SELECT journal_mode FROM seen"));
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

    /// <summary>A database with what the baseline was squashed from is at its number and goes on; one before it is sent through the release that has the rest.</summary>
    [Fact]
    public async Task A_database_from_before_the_baseline_is_refused_and_left_alone()
    {
        await MigrateAsync();
        Tool(Database, $"PRAGMA user_version = {Migration.All[0].Version - 1}");
        var message = await RefusedAsync(One);
        Assert.Contains("Start Aronia 0.1.0-preview.19 on it first", message, StringComparison.Ordinal);
        Assert.Equal(Migration.All[0].Version - 1L, Tool(Database, "PRAGMA user_version"));
        Assert.Equal(0L, Tool(Database, "SELECT count(*) FROM sqlite_schema WHERE name = 'one'"));
        Assert.Empty(Copies.List());
    }

    [Fact]
    public async Task Every_document_has_its_head_and_the_content_models_indexes_outlive_a_script()
    {
        await MigrateAsync();
        // 1: an asset. 2: no text or file. 3: no fields object. 4: nulls. From 5, long: on pages of their own.
        Tool(Database, """
            INSERT INTO sites (id, config_hash, updated_at) VALUES ('main', 'x', '2027-01-01T00:00:00.000000Z');
            CREATE TABLE made AS WITH RECURSIVE s(n) AS (VALUES (1) UNION ALL SELECT n + 1 FROM s WHERE n < 40)
                SELECT n, printf('00000000-0000-7000-8000-%012d', n) AS id FROM s;
            INSERT INTO entries (id, type, created_at, created_by) SELECT id, 'article', '2027-01-01T00:00:00.000000Z', '{}' FROM made;
            INSERT INTO published_documents (site_id, entry_id, locale, type, doc, schema_hash, published_at, etag, sort_key)
            SELECT 'main', id, 'en', 'article',
                   CASE n WHEN 3 THEN '{"id":"3","sys":{"title":"None"}}'
                   ELSE json_object('id', id, 'type', 'article', 'sys', json_object('title', 'Title ' || n, 'url', '/' || n, 'parent', iif(n > 5, 'p', NULL)), 'fields',
                        json(CASE n WHEN 1 THEN '{"alt":"A lake","decorative":true,"blob":{"mediaType":"image/png","width":null},"n":1}' WHEN 2 THEN '{"n":2}' WHEN 4 THEN '{"alt":null,"blob":null}'
                             ELSE json_object('n', n, 'body', replace(hex(zeroblob(8000)), '00', 'word ')) END)) END,
                   'x', '2027-01-01T00:00:00.000000Z', 'tag ' || n, 'k' || n
            FROM made;
            INSERT INTO draft_documents (layer_id, site_id, entry_id, locale, type, doc, schema_hash, etag)
            SELECT '00000000-0000-0000-0000-000000000000', site_id, entry_id, locale, type, doc, schema_hash, etag FROM published_documents;
            CREATE INDEX "aronia_f_article_n" ON published_documents (site_id, locale, (doc -> 'fields' ->> 'n'), entry_id, visibility) WHERE type = 'article';
            """);

        // As a script that makes the table anew takes them away.
        await MigrateAsync("DROP INDEX aronia_f_article_n;");

        const string expected = "CASE WHEN json_type(doc, '$.fields') = 'object' THEN json_set(doc, '$.fields', json_object('alt', doc -> '$.fields.alt', 'decorative', doc -> '$.fields.decorative', 'blob', doc -> '$.fields.blob')) ELSE doc END";
        Assert.Equal(expected, DocumentHead.Sql);
        foreach (var table in new[] { "published_documents", "draft_documents", "overlay_documents" })
        {
            Assert.Equal(0L, Tool(Database, $"SELECT count(*) FROM {table} WHERE head IS NOT ({expected})"));
            Assert.Contains($"({DocumentHead.Sql}) STORED", (string)Tool(Database, $"SELECT sql FROM sqlite_schema WHERE name = '{table}'")!, StringComparison.Ordinal);
        }
        Assert.Equal("""{"alt":"A lake","decorative":true,"blob":{"mediaType":"image/png","width":null}}""", Tool(Database, "SELECT head -> 'fields' FROM published_documents WHERE etag = 'tag 1'"));
        Assert.Equal(0L, Tool(Database, "SELECT count(*) FROM published_documents WHERE length(head) > 250"));
        Assert.Equal("ok", Tool(Database, "PRAGMA integrity_check"));
        // The content model's indexes came along, and every index has the planner's numbers.
        Assert.Contains("doc -> 'fields' ->> 'n'", (string)Tool(Database, "SELECT sql FROM sqlite_schema WHERE name = 'aronia_f_article_n'")!, StringComparison.Ordinal);
        Assert.Equal(0L, Tool(Database, """
            SELECT count(*) FROM sqlite_schema WHERE type = 'index' AND tbl_name IN ('published_documents', 'draft_documents', 'overlay_documents')
            AND name NOT IN (SELECT idx FROM sqlite_stat1)
            """));

        // A write that leaves the document alone and one that changes it both leave the head right.
        Tool(Database, "UPDATE published_documents SET visibility = 'members'; UPDATE published_documents SET doc = json_set(doc, '$.sys.title', 'New')");
        Assert.Equal(0L, Tool(Database, $"SELECT count(*) FROM published_documents WHERE head IS NOT ({expected}) OR head -> 'sys' ->> 'title' <> 'New'"));
    }

    [Fact]
    public async Task An_upgrade_keeps_sort_keys_in_every_document_table()
    {
        var head = Migration.All.Single(m => m.Name.EndsWith("_document_head_decorative", StringComparison.Ordinal));
        using (var old = new SqliteStorage(new SqliteStorageOptions
        {
            Path = Database, LockTimeout = TimeSpan.Zero, Migrations = [.. Migration.All.Where(m => m.Version < head.Version)],
        }))
        {
            await old.MigrateAsync(Ct);
        }
        Tool(Database, """
            INSERT INTO sites (id, config_hash, updated_at) VALUES ('main', 'x', '2027-01-01T00:00:00.000000Z');
            INSERT INTO entries (id, type, created_at, created_by) VALUES ('kept', 'article', '2027-01-01T00:00:00.000000Z', '{}');
            INSERT INTO changesets (id, title, kind, owner, state, created_at, updated_at)
                VALUES ('cs', 'Kept', 'named', '{}', 'open', '2027-01-01T00:00:00.000000Z', '2027-01-01T00:00:00.000000Z');
            INSERT INTO version_overlays (layer_id, changeset_id, side, site_id, schema_hash, built_at, last_used_at)
                VALUES ('layer', 'cs', 'before', 'main', 'x', '2027-01-01T00:00:00.000000Z', '2027-01-01T00:00:00.000000Z');
            INSERT INTO published_documents (site_id, entry_id, locale, type, doc, schema_hash, published_at, etag, sort_keys)
                VALUES ('main', 'kept', 'en', 'article', '{"fields":{}}', 'x', '2027-01-01T00:00:00.000000Z', 't', '{"published":["p"]}');
            INSERT INTO draft_documents (layer_id, site_id, entry_id, locale, type, doc, schema_hash, etag, sort_keys)
                VALUES ('00000000-0000-0000-0000-000000000000', 'main', 'kept', 'en', 'article', '{"fields":{}}', 'x', 't', '{"draft":["d"]}');
            INSERT INTO overlay_documents (layer_id, site_id, entry_id, locale, type, doc, sort_key, sort_keys)
                VALUES ('layer', 'main', 'kept', 'en', 'article', '{"fields":{}}', 'k', '{"overlay":["o"]}');
            """);

        await MigrateAsync();

        foreach (var (table, expected) in new[] { ("published_documents", """{"published":["p"]}"""), ("draft_documents", """{"draft":["d"]}"""), ("overlay_documents", """{"overlay":["o"]}""") })
        {
            Assert.Equal(expected, Tool(Database, $"SELECT sort_keys FROM {table}"));
        }
        Assert.Equal("ok", Tool(Database, "PRAGMA integrity_check"));
    }

    [Fact]
    public async Task The_upgrade_marks_the_last_published_versions_rows_as_latest()
    {
        var latest = Migration.All.Single(m => m.Name.EndsWith("_reference_index_latest", StringComparison.Ordinal));
        using (var old = new SqliteStorage(new SqliteStorageOptions
        {
            Path = Database, LockTimeout = TimeSpan.Zero, Migrations = [.. Migration.All.Where(m => m.Version < latest.Version)],
        }))
        {
            await old.MigrateAsync(Ct);
        }
        Tool(Database, """
            INSERT INTO entries (id, type, created_at, created_by) VALUES
                ('author', 'author', '2027-01-01', '{}'),
                ('published', 'author', '2027-01-01', '{}'),
                ('unpublished', 'author', '2027-01-01', '{}'),
                ('deleted', 'author', '2027-01-01', '{}');
            UPDATE entries SET lifecycle = 'deleted' WHERE id = 'deleted';
            INSERT INTO parts (entry_id, locale, published_version_id, first_published_at, created_at, updated_at) VALUES
                ('published', '', NULL, '2027-01-01', '2027-01-01', '2027-01-01'),
                ('unpublished', '', NULL, '2027-01-01', '2027-01-01', '2027-01-01'),
                ('deleted', '', NULL, '2027-01-01', '2027-01-01', '2027-01-01');
            INSERT INTO versions (id, entry_id, locale, number, kind, data, schema_hash, actor, created_at) VALUES
                ('published-1', 'published', '', 1, 'published', '{}', 'x', '{}', '2027-01-01'),
                ('published-2', 'published', '', 2, 'published', '{}', 'x', '{}', '2027-01-01'),
                ('unpublished-1', 'unpublished', '', 1, 'published', '{}', 'x', '{}', '2027-01-01'),
                ('unpublished-2', 'unpublished', '', 2, 'published', '{}', 'x', '{}', '2027-01-01'),
                ('deleted-1', 'deleted', '', 1, 'published', '{}', 'x', '{}', '2027-01-01');
            UPDATE parts SET published_version_id = 'published-2' WHERE entry_id = 'published';
            INSERT INTO reference_index (from_entry_id, from_locale, from_version_id, draft, published, field_path, to_entry_id, kind, required) VALUES
                ('published', '', 'published-1', 0, 0, 'author', 'author', 'ref', 0),
                ('published', '', 'published-2', 0, 1, 'author', 'author', 'ref', 0),
                ('unpublished', '', 'unpublished-1', 0, 0, 'author', 'author', 'ref', 0),
                ('unpublished', '', 'unpublished-2', 0, 0, 'author', 'author', 'ref', 0),
                ('deleted', '', 'deleted-1', 0, 0, 'author', 'author', 'ref', 0),
                ('published', '', NULL, 1, 0, 'author', 'author', 'ref', 0);
            """);

        await MigrateAsync();

        Assert.Equal("deleted-1,published-2,unpublished-2",
            Tool(Database, "SELECT group_concat(from_version_id, ',' ORDER BY from_version_id) FROM reference_index WHERE latest = 1 AND NOT draft"));
        Assert.Equal("published-1,unpublished-1",
            Tool(Database, "SELECT group_concat(from_version_id, ',' ORDER BY from_version_id) FROM reference_index WHERE latest = 0 AND NOT draft"));
        Assert.Equal(0L, Tool(Database, "SELECT count(*) FROM reference_index WHERE draft = 1 AND latest = 1"));
        Assert.Equal(1L, Tool(Database, "SELECT count(*) FROM sqlite_schema WHERE type = 'index' AND name = 'reference_index_from_latest'"));
        Assert.Equal(1L, Tool(Database, "SELECT count(*) FROM sqlite_stat1 WHERE idx = 'reference_index_from_latest'"));
        Assert.Equal("ok", Tool(Database, "PRAGMA integrity_check"));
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
        Tool(Database, "INSERT INTO search_title_index (search_title_index, rank) VALUES ('integrity-check', 1)");
        Tool(Database, "INSERT INTO draft_search_title_index (draft_search_title_index, rank) VALUES ('integrity-check', 1)");

        string[] Rows()
        {
            return ((string)Tool(Database, "SELECT group_concat(tbl || ' ' || idx || ' ' || stat, char(10) ORDER BY tbl, idx) FROM sqlite_stat1")!).Split('\n');
        }
    }
}
