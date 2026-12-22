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
        Assert.Empty(Copies.List());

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
        await MigrateAsync();
        await MigrateAsync("CREATE TABLE newer (n INTEGER);");
        var message = await RefusedAsync();
        Assert.Contains("newer version of Aronia", message, StringComparison.Ordinal);
        Assert.Contains(Copy, message, StringComparison.Ordinal);
        Assert.Equal(0L, Tool(Database, "SELECT count(*) FROM newer"));

        // Another upgrade's copy isn't one to go back to.
        File.Move(Copy, Copies.PathOf(Migration.All.Count - 1, Migration.All.Count));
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
        var schema = Migration.All.Count;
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
        var finding = Assert.Single((await host.Storage.GetStatusAsync(Ct))!.Findings, f => f.Check == "systemSchema");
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
        var schema = Migration.All.Count;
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

    [Fact]
    public async Task Migration_0004_revokes_legacy_tokens_of_disabled_and_deleted_users_and_voids_their_approvals()
    {
        var target = Migration.All.Single(m => m.Name == "0004_token_creators");
        using (var storage = new SqliteStorage(new SqliteStorageOptions
        {
            Path = Database,
            LockTimeout = TimeSpan.Zero,
            Migrations = [.. Migration.All.Where(m => m.Version < target.Version)],
        }))
        {
            await storage.MigrateAsync(Ct);
        }
        const string disabled = "01990000-0000-7000-8000-000000000001";
        const string disabledChild = "01990000-0000-7000-8000-000000000002";
        const string deleted = "01990000-0000-7000-8000-000000000003";
        const string active = "01990000-0000-7000-8000-000000000004";
        const string rejoined = "01990000-0000-7000-8000-000000000005";
        const string changeset = "01990000-0000-7000-8000-000000000010";
        const string review = "01990000-0000-7000-8000-000000000011";
        Tool(Database, """
            INSERT INTO users (id, email, name, created_at, disabled_at)
                VALUES ('disabled@example.com', 'disabled@example.com', 'Disabled', '2027-01-01T00:00:00.000000Z', '2027-01-02T00:00:00.000000Z');
            INSERT INTO users (id, email, name, created_at)
                VALUES ('active@example.com', 'active@example.com', 'Active', '2027-01-01T00:00:00.000000Z'),
                       ('rejoined@example.com', 'rejoined@example.com', 'Rejoined', '2027-01-01T00:00:00.000000Z');
            INSERT INTO events (id, type, retention, actor, payload, at)
                VALUES ('01990000-0000-7000-8000-000000000012', 'user.disabled', 'audit', '{"kind":"system","id":"system"}', '{"user":"rejoined@example.com"}', '2027-01-02T00:00:00.000000Z');
            """);
        Tool(Database, $$"""
            INSERT INTO api_tokens (id, kind, token_hash, display, name, details, created_at, created_by) VALUES
                ('{{disabled}}', 'service', x'01', 'ars_disabled', 'disabled service', '{}', '2027-01-03T00:00:00.000000Z',
                    '{"kind":"user","id":"disabled@example.com"}'),
                ('{{disabledChild}}', 'read', x'02', 'arr_disabled_child', 'disabled child', '{}', '2027-01-03T00:00:00.000000Z',
                    '{"kind":"service","id":"service:{{disabled}}"}'),
                ('{{deleted}}', 'service', x'03', 'ars_deleted', 'deleted service', '{}', '2027-01-03T00:00:00.000000Z',
                    '{"kind":"user","id":"deleted-user:0123456789abcdef"}'),
                ('{{active}}', 'service', x'04', 'ars_active', 'active service', '{}', '2027-01-03T00:00:00.000000Z',
                    '{"kind":"user","id":"active@example.com"}'),
                ('{{rejoined}}', 'service', x'05', 'ars_rejoined', 'rejoined service', '{}', '2027-01-03T00:00:00.000000Z',
                    '{"kind":"user","id":"rejoined@example.com"}');
            INSERT INTO changesets (id, title, kind, owner, state, content_hash, created_at, updated_at)
                VALUES ('{{changeset}}', 'Approved', 'named', '{}', 'approved', 'sha256:x',
                    '2027-01-03T00:00:00.000000Z', '2027-01-03T00:00:00.000000Z');
            INSERT INTO changeset_reviews (id, changeset_id, kind, content_hash, actor, method, at)
                VALUES ('{{review}}', '{{changeset}}', 'approved', 'sha256:x',
                    '{"kind":"user","id":"disabled@example.com","tokenId":"{{disabled}}"}', 'passkey', '2027-01-03T00:00:00.000000Z');
            """);

        await MigrateAsync();

        Assert.Equal("active service=0;deleted service=1;disabled child=1;disabled service=1;rejoined service=1",
            Tool(Database, "SELECT group_concat(name || '=' || (revoked_at IS NOT NULL), ';') FROM (SELECT name, revoked_at FROM api_tokens ORDER BY name)"));
        Assert.Equal(1L, Tool(Database, "SELECT count(*) FROM changeset_reviews WHERE voided_at IS NOT NULL"));
        Assert.Equal(0L, Tool(Database, "SELECT count(*) FROM changeset_reviews WHERE voided_at IS NULL"));
    }

    [Fact]
    public async Task Migration_0008_gives_the_documents_there_a_head()
    {
        using (var storage = new SqliteStorage(new SqliteStorageOptions
        {
            Path = Database,
            LockTimeout = TimeSpan.Zero,
            Migrations = [.. Migration.All.Where(m => m.Version < 8)],
        }))
        {
            await storage.MigrateAsync(Ct);
        }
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
                        json(CASE n WHEN 1 THEN '{"alt":"A lake","blob":{"mediaType":"image/png","width":null},"n":1}' WHEN 2 THEN '{"n":2}' WHEN 4 THEN '{"alt":null,"blob":null}'
                             ELSE json_object('n', n, 'body', replace(hex(zeroblob(8000)), '00', 'word ')) END)) END,
                   'x', '2027-01-01T00:00:00.000000Z', 'tag ' || n, 'k' || n
            FROM made;
            INSERT INTO draft_documents (layer_id, site_id, entry_id, locale, type, doc, schema_hash, etag)
            SELECT '00000000-0000-0000-0000-000000000000', site_id, entry_id, locale, type, doc, schema_hash, etag FROM published_documents;
            CREATE INDEX "aronia_f_article_n" ON published_documents (site_id, locale, (doc -> 'fields' ->> 'n'), entry_id, visibility) WHERE type = 'article';
            CREATE TABLE before AS SELECT entry_id, doc, etag, sort_key FROM published_documents;
            CREATE VIEW mine AS SELECT p.entry_id, p.doc -> 'sys' ->> 'title' AS title FROM published_documents p LEFT JOIN draft_documents d ON d.entry_id = p.entry_id;
            CREATE TABLE asked (n INTEGER, titles INTEGER);
            CREATE TRIGGER asking AFTER INSERT ON asked WHEN new.titles IS NULL BEGIN UPDATE asked SET titles = (SELECT count(*) FROM published_documents) WHERE n = new.n; END;
            """);

        await MigrateAsync();

        const string expected = "CASE WHEN json_type(doc, '$.fields') = 'object' THEN json_set(doc, '$.fields', json_object('alt', doc -> '$.fields.alt', 'blob', doc -> '$.fields.blob')) ELSE doc END";
        Assert.Equal(expected, DocumentHead.Sql);
        foreach (var table in new[] { "published_documents", "draft_documents", "overlay_documents" })
        {
            Assert.Equal(0L, Tool(Database, $"SELECT count(*) FROM {table} WHERE head IS NOT ({expected})"));
            Assert.Contains($"({DocumentHead.Sql}) STORED", (string)Tool(Database, $"SELECT sql FROM sqlite_schema WHERE name = '{table}'")!, StringComparison.Ordinal);
        }
        Assert.Equal(40L, Tool(Database, "SELECT count(*) FROM before b JOIN published_documents p USING (entry_id, doc, etag, sort_key)"));
        Assert.Equal("""{"alt":"A lake","blob":{"mediaType":"image/png","width":null}}""", Tool(Database, "SELECT head -> 'fields' FROM published_documents WHERE etag = 'tag 1'"));
        Assert.Equal(0L, Tool(Database, "SELECT count(*) FROM published_documents WHERE length(head) > 250"));
        Assert.Equal("ok", Tool(Database, "PRAGMA integrity_check"));
        // The content model's indexes came along, and every index has the planner's numbers.
        Assert.Contains("doc -> 'fields' ->> 'n'", (string)Tool(Database, "SELECT sql FROM sqlite_schema WHERE name = 'aronia_f_article_n'")!, StringComparison.Ordinal);
        Assert.Equal(0L, Tool(Database, """
            SELECT count(*) FROM sqlite_schema WHERE type = 'index' AND tbl_name IN ('published_documents', 'draft_documents', 'overlay_documents')
            AND name NOT IN (SELECT idx FROM sqlite_stat1)
            """));

        // What someone made that reads the tables, a view and another table's trigger, reads the new ones.
        Assert.Equal(40L, Tool(Database, "SELECT count(title) FROM mine"));
        Assert.Equal(40L, Tool(Database, "INSERT INTO asked (n) VALUES (1); SELECT titles FROM asked"));

        // A write that leaves the document alone and one that changes it both leave the head right.
        Tool(Database, "UPDATE published_documents SET visibility = 'members'; UPDATE published_documents SET doc = json_set(doc, '$.sys.title', 'New')");
        Assert.Equal(0L, Tool(Database, $"SELECT count(*) FROM published_documents WHERE head IS NOT ({expected}) OR head -> 'sys' ->> 'title' <> 'New'"));
    }

    /// <summary>Migration 0009: a search over what an older version indexed finds what it did, and the indexer's next pass gives each search document its text.</summary>
    [Fact]
    public async Task Migration_0009_has_the_search_documents_there_built_again()
    {
        Guid page;
        await using (var host = await SqliteHost.StartAsync(path: Database))
        {
            page = (await host.RunAsync(new CreateEntry { Type = "landingPage", Site = "main", Fields = new JsonObject { ["slug"] = "one", ["heading"] = "About giraffes." } })).Entry.Id;
            await host.RunAsync(new PublishEntry { Entry = page });
            await host.Services.GetRequiredService<SearchIndexer>().RunAsync(Ct);
        }
        // The file as the version before left it: without the columns, and with that version's fingerprint.
        Tool(Database, string.Concat(new[] { "text", "outline", "etag", "fields" }.Select(c => $"ALTER TABLE search_documents DROP COLUMN snippet_{c};"))
            + "PRAGMA user_version = 8; UPDATE system_keys SET value = CAST(replace(CAST(value AS TEXT), '4/', '3/') AS BLOB) WHERE name = 'search.fts'");

        await using (var host = await SqliteHost.StartAsync(path: Database))
        {
            Assert.Equal(1L, Tool(Database, "SELECT count(*) FROM search_documents WHERE snippet_text IS NULL"));
            async Task<string?> SnippetAsync() => Assert.Single((await host.Storage.Query.SearchAsync(new SearchQuery(ReadSource.Published, "main", "en", null, "giraffe", null, 10,
                QueryEngine.SearchFields(host.Services.GetRequiredService<QueryEngine>().Schema)) { Snippet = true }, Ct)).Items).Snippet;
            var before = await SnippetAsync();
            Assert.Contains("giraffes", before, StringComparison.Ordinal);
            await host.Services.GetRequiredService<SearchIndexer>().RunAsync(Ct);
            Assert.StartsWith("About giraffes.", (string)Tool(Database, "SELECT snippet_text FROM search_documents s JOIN published_documents d USING (entry_id, locale) WHERE s.snippet_etag = d.etag")!, StringComparison.Ordinal);
            Assert.Equal(before, await SnippetAsync());
        }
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
