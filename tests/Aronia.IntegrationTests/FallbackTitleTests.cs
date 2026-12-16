using System.Text.Json.Nodes;
using Aronia.Testing;
using Aronia.TestStorage;
using Npgsql;

namespace Aronia.IntegrationTests;

/// <summary>
/// Migration 0009 (#79): documents written before entries of a type without <c>[Title]</c> were named by their first
/// text field had no title. The migration names them by the applied manifest as <c>EntryLoader.Title</c> does, never by
/// a field some reader doesn't get, derives their find keys again and has the search documents rebuilt.
/// </summary>
public sealed class FallbackTitleTests
{
    private const string Secret = "fallback-secret-7f3a";

    [Fact]
    public async Task The_migration_names_untitled_documents_by_their_first_text_field_every_reader_gets()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "A Postgres migration from before SQLite storage.");
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var summed = await Entries.CreateAndPublishAsync(host, Entries.Article("summed", "Summed", author, parent: root, extra: new JsonObject
        {
            ["summary"] = "An open summary", ["memberNote"] = $"Members {Secret}",
        }));
        var noted = await Entries.CreateAndPublishAsync(host, Entries.Article("noted", "Noted", author, parent: root, extra: new JsonObject
        {
            ["summary"] = "  ", ["memberNote"] = $"Members {Secret}", ["editorNote"] = $"Editors {Secret}",
        }));
        // A draft of the shared layer, untitled as well.
        (await host.Authoring.PatchJson($"entries/{summed}", new JsonObject { ["set"] = new JsonObject { ["summary"] = "A drafted summary" } })).Expect(System.Net.HttpStatusCode.OK);

        // As a database from before: the applied model's article had no [Title] (and its heading retired, so the summary
        // comes first and the notes, which have a visibility, after it), and no document had a title.
        var manifest = JsonNode.Parse((await Database.ScalarTextAsync(host, "SELECT manifest::text FROM aronia.schema_revisions ORDER BY number DESC LIMIT 1"))!)!.AsObject();
        var article = manifest["types"]!.AsArray().Single(t => (string?)t!["key"] == "article")!.AsObject();
        article["titleField"] = null;
        article["fields"]!.AsArray().Single(f => (string?)f!["key"] == "heading")!["retired"] = true;
        await Database.ExecuteAsync(host, "UPDATE aronia.schema_revisions SET manifest = $1::jsonb WHERE number = (SELECT max(number) FROM aronia.schema_revisions)", manifest.ToJsonString());
        foreach (var table in new[] { "published_documents", "draft_documents" })
        {
            await Database.ExecuteAsync(host, $"UPDATE aronia.{table} SET doc = jsonb_set(doc, '{{sys,title}}', 'null') WHERE type = 'article'");
        }
        await Database.ExecuteAsync(host, "SELECT aronia.refresh_entry_find_keys('{}'::uuid[], ARRAY['article'])");
        await Database.ExecuteAsync(host, "INSERT INTO aronia.system_keys (name, value) VALUES ('search.fts', '\\x00') ON CONFLICT (name) DO NOTHING");
        var etagBefore = await Database.ScalarTextAsync(host, "SELECT etag FROM aronia.published_documents WHERE entry_id = $1::uuid", Guid.Parse(summed));

        await RunMigrationAsync(host);

        Assert.Equal("An open summary", await TitleAsync(host, "published_documents", summed));
        Assert.Equal("A drafted summary", await TitleAsync(host, "draft_documents", summed));
        // Its summary is blank and its notes have a visibility: no title, never a note's text.
        Assert.Null(await TitleAsync(host, "published_documents", noted));
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.published_documents WHERE doc -> 'sys' ->> 'title' LIKE $1", $"%{Secret}%"));
        Assert.NotEqual(etagBefore, await Database.ScalarTextAsync(host, "SELECT etag FROM aronia.published_documents WHERE entry_id = $1::uuid", Guid.Parse(summed)));
        Assert.True(await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entry_find_keys WHERE entry_id = $1::uuid AND title_key IS NOT NULL", Guid.Parse(summed)) > 0);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.system_keys WHERE name = 'search.fts'"));
        // Other types keep their titles.
        Assert.Equal("Kari", await TitleAsync(host, "published_documents", author));
    }

    private static async Task<string?> TitleAsync(AroniaTestHost host, string table, string entry) =>
        await Database.ScalarTextAsync(host, $"SELECT doc -> 'sys' ->> 'title' FROM aronia.{table} WHERE entry_id = $1::uuid LIMIT 1", Guid.Parse(entry));

    private static async Task RunMigrationAsync(AroniaTestHost host)
    {
        var assembly = AppDomain.CurrentDomain.GetAssemblies().Single(a => a.GetName().Name == "Aronia.Postgres");
        await using var stream = assembly.GetManifestResourceStream("Aronia.Postgres.Migrations.0009_fallback_titles.sql")!;
        using var reader = new StreamReader(stream);
        var sql = await reader.ReadToEndAsync();
        await using var connection = new NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var path = new NpgsqlCommand("SET LOCAL search_path TO aronia", connection, transaction))
        {
            await path.ExecuteNonQueryAsync();
        }
        await using (var command = new NpgsqlCommand(sql, connection, transaction))
        {
            await command.ExecuteNonQueryAsync();
        }
        await transaction.CommitAsync();
    }
}
