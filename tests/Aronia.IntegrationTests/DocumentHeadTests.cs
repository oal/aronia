using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Query;
using Aronia.TestStorage;
using Npgsql;

namespace Aronia.IntegrationTests;

/// <summary>
/// A stored document's head on Postgres (docs/spec/05-storage.md#document-heads), which the database derives, and what is read from it
/// alone. SQLite's counterpart is in Aronia.Sqlite.Tests (MigrationTests).
/// </summary>
public sealed class DocumentHeadTests
{
    private const string OnPostgres = "Postgres' own columns; SQLite's counterpart is in Aronia.Sqlite.Tests (MigrationTests).";

    /// <summary>What a head must be, written with functions a generated column can't use.</summary>
    private const string Expected = """
        CASE WHEN jsonb_typeof(doc -> 'fields') = 'object'
             THEN (doc - 'fields') || jsonb_build_object('fields', jsonb_build_object('blob', doc -> 'fields' -> 'blob', 'alt', doc -> 'fields' -> 'alt', 'decorative', doc -> 'fields' -> 'decorative'))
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

    private static NpgsqlDataSource Own(string connectionString) =>
        new NpgsqlDataSourceBuilder(new NpgsqlConnectionStringBuilder(connectionString) { SearchPath = "own", Pooling = false }.ConnectionString).Build();

    /// <summary>The system schema in a schema of its own, with documents of a few kinds and sizes.</summary>
    private static async Task FillAsync(NpgsqlDataSource database, bool lz4 = true)
    {
        await RunAsync(database, "CREATE SCHEMA own");
        const string has = "'lz4' = ANY (enumvals)";
        // The migration that chooses the compression; later ones needn't mention it.
        Assert.Contains(Postgres.Migrator.Migrations, m => m.Sql.Contains(has, StringComparison.Ordinal));
        foreach (var (_, _, sql) in Postgres.Migrator.Migrations)
        {
            await RunAsync(database, lz4 ? sql : sql.Replace(has, "'none' = ANY (enumvals)", StringComparison.Ordinal));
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
                        'fields', CASE n WHEN 1 THEN '{"blob": {"mediaType": "image/png", "width": null}, "alt": "A lake", "decorative": true, "n": 1}'::jsonb WHEN 2 THEN '{"n": 2}'::jsonb
                                  WHEN 4 THEN '{"blob": null, "alt": null}'::jsonb
                                  ELSE jsonb_build_object('n', n, 'body', (SELECT string_agg(md5(n::text || i) || ' the same words', ' ') FROM generate_series(1, 400) i)) END) END,
                   'x', now(), 'tag ' || n
            FROM made;
            INSERT INTO draft_documents (layer_id, site_id, entry_id, locale, type, doc, schema_hash, etag)
            SELECT '00000000-0000-0000-0000-000000000000', site_id, entry_id, locale, type, doc, schema_hash, etag FROM published_documents;
            INSERT INTO draft_documents (layer_id, site_id, entry_id, locale, tombstone, type, doc, schema_hash, etag)
            SELECT '00000000-0000-7000-8000-00000000000a', 'main', id, 'en', true, 'article', '{}', 'x', 'x' FROM made LIMIT 1;
            """);
    }

    private static async Task CheckAsync(NpgsqlDataSource database, string compression)
    {
        foreach (var table in Tables)
        {
            Assert.Equal("0", await TextAsync(database, $"SELECT count(*) FROM {table} WHERE head IS DISTINCT FROM ({Expected})"));
        }
        Assert.Equal($"{compression} 36, {compression} 36", await TextAsync(database, """
            SELECT string_agg(c || ' ' || n, ', ') FROM (
                SELECT 1 AS t, pg_column_compression(doc) AS c, count(*) AS n FROM published_documents GROUP BY 2
                UNION ALL SELECT 2, pg_column_compression(doc), count(*) FROM draft_documents GROUP BY 2) x WHERE c IS NOT NULL
            """));
        Assert.Contains("head", await TextAsync(database, "SELECT indexdef FROM pg_indexes WHERE schemaname = 'own' AND indexname = 'draft_documents_parent'"), StringComparison.Ordinal);

        // A write that leaves the document alone and one that changes it both leave the head right.
        await RunAsync(database, "UPDATE published_documents SET visibility = 'members'; UPDATE published_documents SET doc = jsonb_set(doc, '{sys,title}', '\"New\"') WHERE locale = 'en'");
        Assert.Equal("0", await TextAsync(database, $"SELECT count(*) FROM published_documents WHERE head IS DISTINCT FROM ({Expected}) OR head -> 'sys' ->> 'title' <> 'New'"));
    }

    /// <summary>With LZ4, and on a server built without it, as far as the schema sees.</summary>
    [Theory]
    [InlineData(true, "lz4")]
    [InlineData(false, "pglz")]
    public async Task Every_document_has_its_head_and_is_compressed(bool lz4, string compression)
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, OnPostgres);
        await using var host = await Hosts.StartAsync();
        await using var database = Own(host.ConnectionString);
        await FillAsync(database, lz4);
        await CheckAsync(database, compression);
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
        await using var database = Own(host.ConnectionString);
        await FillAsync(database);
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
        await using var database = Own(host.ConnectionString);
        await FillAsync(database);
        var stub = Postgres.Referenced.Sql.Replace("$6::uuid[] IS NULL OR e.id = ANY($6::uuid[])", "false", StringComparison.Ordinal)
            .Replace("$1::uuid[]", "ARRAY(SELECT id FROM entries)", StringComparison.Ordinal).Replace("$2::text", "'main'", StringComparison.Ordinal).Replace("$2 ", "'main' ", StringComparison.Ordinal)
            .Replace("$3::text[]", "'{en}'::text[]", StringComparison.Ordinal).Replace("$4::text", "NULL::text", StringComparison.Ordinal)
            .Replace("$5::text[]", "NULL::text[]", StringComparison.Ordinal).Replace("$6::uuid[]", "NULL::uuid[]", StringComparison.Ordinal);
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
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{ "sys": { "title": "Title 1", "url": "/1" }, "fields": { "blob": { "mediaType": "image/png", "width": null }, "alt": "A lake", "decorative": true } }"""), asset));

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
