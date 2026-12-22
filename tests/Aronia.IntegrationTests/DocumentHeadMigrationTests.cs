using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Query;
using Aronia.Storage;
using Aronia.TestStorage;
using Npgsql;

namespace Aronia.IntegrationTests;

/// <summary>
/// Migration 0019 on a database with documents in it (docs/spec/05-storage.md#document-heads): each gets its head and is
/// compressed with LZ4, and what the schema plans made stays. SQLite's counterpart is in Aronia.Sqlite.Tests (MigrationTests).
/// </summary>
public sealed class DocumentHeadMigrationTests
{
    private const string OnPostgres = "Postgres' own migration; SQLite's counterpart is in Aronia.Sqlite.Tests (MigrationTests).";

    /// <summary>What a head must be, written with functions a generated column can't use.</summary>
    private const string Expected = """
        CASE WHEN jsonb_typeof(doc -> 'fields') = 'object'
             THEN (doc - 'fields') || jsonb_build_object('fields', jsonb_build_object('blob', doc -> 'fields' -> 'blob', 'alt', doc -> 'fields' -> 'alt'))
             ELSE doc END
        """;

    private static readonly string[] Tables = ["published_documents", "draft_documents", "overlay_documents"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task RunAsync(NpgsqlDataSource database, string sql)
    {
        await using var command = database.CreateCommand(sql);
        await command.ExecuteNonQueryAsync(Ct);
    }

    private static async Task<string> TextAsync(NpgsqlDataSource database, string sql)
    {
        await using var command = database.CreateCommand($"SELECT ({sql})::text");
        return (string)(await command.ExecuteScalarAsync(Ct))!;
    }

    private static NpgsqlDataSource Old(string connectionString, string? options = null) =>
        new NpgsqlDataSourceBuilder(new NpgsqlConnectionStringBuilder(connectionString) { SearchPath = "old", Pooling = false, Options = options }.ConnectionString).Build();

    /// <summary>The system schema as it was before 0019, in a schema of its own, with documents of a few kinds and sizes.</summary>
    private static async Task FillAsync(NpgsqlDataSource database)
    {
        await RunAsync(database, "CREATE SCHEMA old; CREATE TABLE old.system_migrations (version integer PRIMARY KEY, name text NOT NULL, applied_at timestamptz NOT NULL DEFAULT now())");
        foreach (var (version, name, sql) in Postgres.Migrator.Migrations.Where(m => m.Version < 19))
        {
            await RunAsync(database, sql);
            await RunAsync(database, $"INSERT INTO system_migrations (version, name) VALUES ({version}, '{name}')");
        }
        // 1: an asset. 2: no text or file. 3: no fields object. 4: nulls. From 5, long: stored out of line.
        await RunAsync(database, """
            INSERT INTO sites (id, config_hash, updated_at) VALUES ('main', 'x', now());
            INSERT INTO entries (id, type, created_at, created_by)
            SELECT ('00000000-0000-7000-8000-' || lpad(n::text, 12, '0'))::uuid, 'article', now(), '{}' FROM generate_series(1, 40) n;
            CREATE TABLE made AS
            SELECT e.id, row_number() OVER (ORDER BY e.id) AS n FROM entries e;
            INSERT INTO published_documents (site_id, entry_id, locale, type, doc, schema_hash, published_at, etag)
            SELECT 'main', id, 'en', 'article',
                   CASE n WHEN 3 THEN '{"id": "3", "sys": {"title": "None"}}'::jsonb
                   ELSE jsonb_build_object('id', id, 'type', 'article', 'sys', jsonb_build_object('title', 'Title ' || n, 'url', '/' || n, 'parent', CASE WHEN n > 5 THEN n::text END),
                        'fields', CASE n WHEN 1 THEN '{"blob": {"mediaType": "image/png", "width": null}, "alt": "A lake", "n": 1}'::jsonb WHEN 2 THEN '{"n": 2}'::jsonb
                                  WHEN 4 THEN '{"blob": null, "alt": null}'::jsonb
                                  ELSE jsonb_build_object('n', n, 'body', (SELECT string_agg(md5(n::text || i) || ' the same words', ' ') FROM generate_series(1, 400) i)) END) END,
                   'x', now(), 'tag ' || n
            FROM made;
            INSERT INTO draft_documents (layer_id, site_id, entry_id, locale, type, doc, schema_hash, etag)
            SELECT '00000000-0000-0000-0000-000000000000', site_id, entry_id, locale, type, doc, schema_hash, etag FROM published_documents;
            INSERT INTO draft_documents (layer_id, site_id, entry_id, locale, tombstone, type, doc, schema_hash, etag)
            SELECT '00000000-0000-7000-8000-00000000000a', 'main', id, 'en', true, 'article', '{}', 'x', 'x' FROM made LIMIT 1;
            CREATE INDEX "aronia_f_article_n" ON published_documents (site_id, locale, (NULLIF(doc -> 'fields' -> 'n', 'null'::jsonb))) WHERE type = 'article';
            CREATE TABLE before AS SELECT 'published_documents' AS t, layer, entry_id, doc::text AS doc, etag FROM (
                SELECT NULL::uuid AS layer, entry_id, doc, etag FROM published_documents) p
            UNION ALL SELECT 'draft_documents', layer_id, entry_id, doc::text, etag FROM draft_documents;
            """);
    }

    private static async Task CheckAsync(NpgsqlDataSource database, string compression)
    {
        foreach (var table in Tables)
        {
            Assert.Equal("0", await TextAsync(database, $"SELECT count(*) FROM {table} WHERE head IS DISTINCT FROM ({Expected})"));
        }
        // The documents and their etags are what they were.
        Assert.Equal("81 0", await TextAsync(database, """
            SELECT count(*) || ' ' || count(*) FILTER (WHERE b.doc <> coalesce(p.doc, d.doc)::text OR b.etag <> coalesce(p.etag, d.etag)) FROM before b
            LEFT JOIN published_documents p ON b.t = 'published_documents' AND p.entry_id = b.entry_id
            LEFT JOIN draft_documents d ON b.t = 'draft_documents' AND d.entry_id = b.entry_id AND d.layer_id = b.layer
            """));
        Assert.Equal($"{compression} 36, {compression} 36", await TextAsync(database, """
            SELECT string_agg(c || ' ' || n, ', ') FROM (
                SELECT 1 AS t, pg_column_compression(doc) AS c, count(*) AS n FROM published_documents GROUP BY 2
                UNION ALL SELECT 2, pg_column_compression(doc), count(*) FROM draft_documents GROUP BY 2) x WHERE c IS NOT NULL
            """));
        Assert.Contains("(doc -> 'fields'::text) -> 'n'::text", await TextAsync(database, "SELECT indexdef FROM pg_indexes WHERE schemaname = 'old' AND indexname = 'aronia_f_article_n'"), StringComparison.Ordinal);
        Assert.Contains("head", await TextAsync(database, "SELECT indexdef FROM pg_indexes WHERE schemaname = 'old' AND indexname = 'draft_documents_parent'"), StringComparison.Ordinal);

        // A write that leaves the document alone and one that changes it both leave the head right.
        await RunAsync(database, "UPDATE published_documents SET visibility = 'members'; UPDATE published_documents SET doc = jsonb_set(doc, '{sys,title}', '\"New\"') WHERE locale = 'en'");
        Assert.Equal("0", await TextAsync(database, $"SELECT count(*) FROM published_documents WHERE head IS DISTINCT FROM ({Expected}) OR head -> 'sys' ->> 'title' <> 'New'"));
    }

    /// <summary>
    /// How many of the tables were vacuumed (for index-only scans) and analyzed: one written anew is neither, and autovacuum wouldn't come for long.
    /// </summary>
    private const string Vacuumed = "SELECT count(*) FROM pg_stat_user_tables WHERE schemaname = 'old' AND relname IN ('published_documents', 'draft_documents', 'overlay_documents') AND last_vacuum IS NOT NULL AND last_analyze IS NOT NULL";

    /// <summary>
    /// A host of the version before reads documents in a transaction while this one migrates. In a preview's order (published, then
    /// drafts) nobody is ended; in the other the database ends the migration for a deadlock, and it begins again.
    /// </summary>
    [Theory]
    [InlineData("published_documents", "draft_documents", false)]
    [InlineData("draft_documents", "published_documents", true)]
    public async Task A_replica_that_reads_meanwhile_and_the_migration_both_finish(string first, string second, bool deadlock)
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Postgres' table locks; on SQLite one process has the file.");
        await using var host = await Hosts.StartAsync();
        // Who looks for a deadlock first is ended by it: the migration, whenever the reader comes within five seconds.
        await using var database = Old(host.ConnectionString, "-c deadlock_timeout=5s");
        await FillAsync(database);
        await using var replica = Old(host.ConnectionString, "-c deadlock_timeout=60s");
        await using var connection = await replica.OpenConnectionAsync(Ct);
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        async Task ReadAsync(string table)
        {
            await using var read = new NpgsqlCommand($"SELECT count(*) FROM {table}", connection, transaction);
            await read.ExecuteScalarAsync(Ct);
        }
        await ReadAsync(first);
        var migration = Task.Run(() => new Postgres.Migrator(database, "old", new NewerDatabase()).MigrateAsync(Ct), Ct);
        await using var watch = Old(host.ConnectionString);
        while (await TextAsync(watch, "SELECT count(*) FROM pg_locks WHERE NOT granted AND mode = 'AccessExclusiveLock' AND database = (SELECT oid FROM pg_database WHERE datname = current_database())") == "0")
        {
            Assert.False(migration.IsCompleted, "The migration didn't wait for the reader.");
            await Task.Delay(20, Ct);
        }

        await ReadAsync(second);
        await transaction.CommitAsync(Ct);
        await migration;

        await CheckAsync(database, "lz4");
        // One the database ended is one the migration began again after.
        Assert.Equal(deadlock ? "1" : "0", await TextAsync(watch, "SELECT deadlocks FROM pg_stat_database WHERE datname = current_database()"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Documents_there_get_a_head_and_are_compressed_again(bool viewed)
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, OnPostgres);
        await using var host = await Hosts.StartAsync();
        await using var database = Old(host.ConnectionString);
        await FillAsync(database);
        if (viewed)
        {
            // Someone's own view keeps a column's type from being set, which is how the documents are rewritten otherwise.
            await RunAsync(database, "CREATE VIEW mine AS SELECT entry_id, doc FROM published_documents");
        }
        Assert.StartsWith("pglz", await TextAsync(database, "SELECT max(pg_column_compression(doc)) FROM published_documents"), StringComparison.Ordinal);

        await new Postgres.Migrator(database, "old", new NewerDatabase()).MigrateAsync(Ct);

        await CheckAsync(database, "lz4");
        Assert.Equal("3", await TextAsync(database, Vacuumed));
        if (viewed)
        {
            Assert.Equal("40", await TextAsync(database, "SELECT count(*) FROM mine"));
        }
    }

    /// <summary>A server built without LZ4, as far as the migration sees: documents stay as they were, with a head.</summary>
    [Fact]
    public async Task A_server_without_lz4_gets_the_heads_alone()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, OnPostgres);
        await using var host = await Hosts.StartAsync();
        await using var database = Old(host.ConnectionString);
        await FillAsync(database);
        var sql = Postgres.Migrator.Migrations.Single(m => m.Version == 19).Sql;
        Assert.Contains("'lz4' = ANY (enumvals)", sql, StringComparison.Ordinal);
        await RunAsync(database, $"BEGIN; {sql.Replace("'lz4' = ANY (enumvals)", "'none' = ANY (enumvals)", StringComparison.Ordinal)}; COMMIT");
        await CheckAsync(database, "pglz");
    }

    /// <summary>Migration 0020: search documents there stay as they are, without a snippet text, and the indexer is told to build them all again (docs/spec/10-platform.md#search).</summary>
    [Fact]
    public async Task Search_documents_there_are_kept_and_built_again()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, OnPostgres);
        await using var host = await Hosts.StartAsync();
        await using var database = Old(host.ConnectionString);
        await FillAsync(database);
        await RunAsync(database, """
            INSERT INTO search_documents (site_id, entry_id, locale, type, visibility, tsv, words, indexed_at)
            SELECT site_id, entry_id, locale, type, visibility, to_tsvector('simple', 'word'), to_tsvector('simple', 'word'), now() FROM published_documents;
            INSERT INTO system_keys (name, value, created_at) VALUES ('search.fts', 'en=simple', now());
            CREATE VIEW mine AS SELECT * FROM search_documents;
            """);
        // An older replica's read that began before the migration: adding the columns must not write the table anew, which would
        // have it see no rows at all.
        await using var connection = await database.OpenConnectionAsync(Ct);
        await using var reading = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, Ct);
        await using (var begun = new NpgsqlCommand("SELECT count(*) FROM sites", connection, reading))
        {
            await begun.ExecuteScalarAsync(Ct);
        }
        var file = await TextAsync(database, "SELECT pg_relation_filenode('search_documents')");
        foreach (var (version, name, sql) in Postgres.Migrator.Migrations.Where(m => m.Version >= 19 && !m.Name.EndsWith("search_snippets", StringComparison.Ordinal)))
        {
            await RunAsync(database, $"BEGIN; {sql}; COMMIT");
            await RunAsync(database, $"INSERT INTO system_migrations (version, name) VALUES ({version}, '{name}')");
        }
        await new Postgres.Migrator(database, "old", new NewerDatabase()).MigrateAsync(Ct);
        Assert.Equal(file, await TextAsync(database, "SELECT pg_relation_filenode('search_documents')"));
        await using (var rest = new NpgsqlCommand("SELECT count(*) FROM search_documents WHERE tsv @@ 'word' AND entry_id IN (SELECT id FROM entries)", connection, reading))
        {
            Assert.Equal(40L, await rest.ExecuteScalarAsync(Ct));
        }
        await reading.CommitAsync(Ct);
        Assert.Equal("40 40", await TextAsync(database, "SELECT count(*) FILTER (WHERE tsv @@ 'word') || ' ' || count(*) FILTER (WHERE snippet_text IS NULL AND snippet_etag IS NULL) FROM search_documents"));
        Assert.Equal("0", await TextAsync(database, "SELECT count(*) FROM system_keys WHERE name = 'search.fts'"));
        Assert.Equal("40", await TextAsync(database, "SELECT count(*) FROM mine"));
    }

    /// <summary>A host stopped between the migration and its VACUUM leaves that to its next start.</summary>
    [Fact]
    public async Task A_vacuum_that_wasnt_done_is_done_at_the_next_start()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, OnPostgres);
        await using var host = await Hosts.StartAsync();
        await using var database = Old(host.ConnectionString);
        await FillAsync(database);
        await RunAsync(database, $"BEGIN; {Postgres.Migrator.Migrations.Single(m => m.Version == 19).Sql}; COMMIT");
        await RunAsync(database, "INSERT INTO system_migrations (version, name) VALUES (19, '0019_document_heads')");
        Assert.Equal("0", await TextAsync(database, Vacuumed));

        await new Postgres.Migrator(database, "old", new NewerDatabase()).MigrateAsync(Ct);

        Assert.Equal("3", await TextAsync(database, Vacuumed));
        // Once: nothing is pending any more.
        Assert.Equal("true", await TextAsync(database, "SELECT obj_description('document_head(jsonb)'::regprocedure, 'pg_proc') IS NULL"));
    }

    /// <summary>
    /// A listing of <c>sys</c> alone, sorted by title, takes nothing from the documents, which its answer wouldn't show. The plan names
    /// <c>doc</c> for documents without fields, so what counts is the blocks read of where long ones are stored.
    /// </summary>
    [Fact]
    public async Task A_listing_of_sys_by_title_doesnt_open_the_documents()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Postgres' out-of-line storage; SQLite's cut and sort are written over the same head.");
        await using var host = await Hosts.StartAsync();
        await using var database = Old(host.ConnectionString);
        await FillAsync(database);
        await new Postgres.Migrator(database, "old", new NewerDatabase()).MigrateAsync(Ct);
        var article = host.Services.GetRequiredService<QueryEngine>().Schema.FindType("article")!;

        async Task<(int Rows, long Blocks)> ListAsync(params string[] keys)
        {
            var (sql, _, parameters) = Postgres.QuerySql.Compile(new DocumentQuery(ReadSource.Published, "main", ["en"], ["article"], null, QueryParser.ParseSort("title", [article]), ["public"], 50)
            {
                Fields = new DocumentFieldCut(new Dictionary<string, IReadOnlyList<string>?> { ["article"] = keys }),
            });
            await using var connection = await database.OpenConnectionAsync(Ct);
            async Task<long> BlocksAsync()
            {
                await using (var flush = new NpgsqlCommand("SELECT pg_stat_force_next_flush()", connection))
                {
                    await flush.ExecuteNonQueryAsync(Ct);
                }
                await using var read = new NpgsqlCommand("SELECT toast_blks_read + toast_blks_hit FROM pg_statio_user_tables WHERE relid = 'published_documents'::regclass", connection);
                return (long)(await read.ExecuteScalarAsync(Ct))!;
            }
            var before = await BlocksAsync();
            var rows = 0;
            await using (var command = new NpgsqlCommand(sql, connection))
            {
                command.Parameters.AddRange(parameters.ToArray());
                await using var reader = await command.ExecuteReaderAsync(Ct);
                while (await reader.ReadAsync(Ct))
                {
                    rows++;
                }
            }
            return (rows, await BlocksAsync() - before);
        }

        Assert.Equal((40, 0), await ListAsync());
        // A field of theirs does: the count is of the right thing.
        var (_, opened) = await ListAsync("n");
        Assert.True(opened >= 36, $"{opened} blocks");
    }

    /// <summary>A reference's stub comes from the head: its plan never opens the document.</summary>
    [Fact]
    public async Task A_stub_is_read_without_the_document()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Postgres' own plan; SQLite's statement is its own Referenced's, over the same head.");
        await using var host = await Hosts.StartAsync();
        await using var database = Old(host.ConnectionString);
        await FillAsync(database);
        await new Postgres.Migrator(database, "old", new NewerDatabase()).MigrateAsync(Ct);
        var stub = Postgres.Referenced.Sql.Replace("$7::uuid[] IS NULL OR e.id = ANY($7::uuid[])", "false", StringComparison.Ordinal)
            .Replace("$1::uuid[]", "ARRAY(SELECT id FROM entries)", StringComparison.Ordinal).Replace("$2::text", "'main'", StringComparison.Ordinal).Replace("$2 ", "'main' ", StringComparison.Ordinal)
            .Replace("$3::text[]", "'{en}'::text[]", StringComparison.Ordinal).Replace("$4::text", "NULL::text", StringComparison.Ordinal)
            .Replace("$5::text[]", "NULL::text[]", StringComparison.Ordinal).Replace("$6::text[]", "NULL::text[]", StringComparison.Ordinal).Replace("$7::uuid[]", "NULL::uuid[]", StringComparison.Ordinal);
        await using var command = database.CreateCommand(stub);
        var stubs = new List<JsonNode>();
        await using (var reader = await command.ExecuteReaderAsync(Ct))
        {
            while (await reader.ReadAsync(Ct))
            {
                stubs.Add(JsonNode.Parse(reader.GetString(3))!);
            }
        }
        Assert.Equal(40, stubs.Count);
        var asset = stubs.Single(s => (string?)s["fields"]?["alt"] == "A lake");
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{ "sys": { "title": "Title 1", "url": "/1" }, "fields": { "blob": { "mediaType": "image/png", "width": null }, "alt": "A lake" } }"""), asset));

        var plan = new System.Text.StringBuilder();
        await using var explain = database.CreateCommand("EXPLAIN (VERBOSE) " + stub);
        await using (var reader = await explain.ExecuteReaderAsync(Ct))
        {
            while (await reader.ReadAsync(Ct))
            {
                plan.AppendLine(reader.GetString(0));
            }
        }
        Assert.Contains("head", plan.ToString(), StringComparison.Ordinal);
        Assert.DoesNotMatch(@"\bdoc\b\S* ->", plan.ToString());
    }
}
