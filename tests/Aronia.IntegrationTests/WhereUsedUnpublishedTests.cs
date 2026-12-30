using System.Net;
using System.Text.Json.Nodes;
using Aronia.IntegrationTests.Reading;
using Aronia.Postgres;
using Aronia.Schema;
using Aronia.Sqlite;
using Aronia.Storage;
using Aronia.Testing;
using Aronia.TestStorage;
using Microsoft.Data.Sqlite;
using Npgsql;

namespace Aronia.IntegrationTests;

/// <summary>
/// Where used for an entry whose part is not published: its draft's references over the last published version's, as
/// entries.get shows its values.
/// </summary>
public sealed class WhereUsedUnpublishedTests
{
    private static async Task<JsonArray> ReferencesAsync(AroniaTestHost host, string entry, string query = "") =>
        (await host.Authoring.GetJson($"entries/{entry}/references{query}")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();

    private static JsonObject InternalLink(string target) => JsonNode.Parse($$"""
        { "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [ { "type": "paragraph", "content": [
          { "type": "text", "text": "the guide", "marks": [ { "type": "link", "attrs": { "kind": "internal", "ref": { "id": "{{target}}" } } } ] } ] } ] }
        """)!.AsObject();

    [Fact]
    public async Task Where_used_lists_an_unpublished_entrys_references_until_its_draft_changes_them()
    {
        await using var host = await Hosts.StartAsync();
        var kari = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var ola = await Entries.CreateAndPublishAsync(host, Entries.Author("Ola"));
        var tag = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "tag", ["fields"] = new JsonObject { ["label"] = "Guides" } });
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("guide", "Guide", kari, extra: new JsonObject { ["tags"] = new JsonArray(tag) }));

        (await host.Authoring.PostJson($"entries/{article}/unpublish")).Expect(HttpStatusCode.OK);

        // entries.get still shows the article's author; where used lists it from the last version.
        var got = (await host.Authoring.GetJson($"entries/{article}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(kari, (string?)got["fields"]!["author"]!["id"]);
        var incoming = await ReferencesAsync(host, kari);
        var row = Assert.Single(incoming)!;
        Assert.Equal(article, (string?)row["from"]!["id"]);
        Assert.Equal("author", (string?)row["path"]);
        Assert.False((bool)row["published"]!);
        Assert.False((bool)row["draft"]!);
        Assert.Null(row["changeset"]);
        Assert.Equal("Guide", (string?)row["summary"]!["title"]);
        Assert.Equal("unpublished", (string?)row["summary"]!["status"]);
        var tagRow = Assert.Single(await ReferencesAsync(host, tag))!;
        Assert.Equal("tags", (string?)tagRow["path"]);
        Assert.False((bool)tagRow["published"]!);
        Assert.False((bool)tagRow["draft"]!);
        Assert.Empty(await ReferencesAsync(host, kari, "?published=true"));
        Assert.Empty(await ReferencesAsync(host, tag, "?published=true"));

        // Outgoing references show the same, from the article's own values.
        var outgoing = await ReferencesAsync(host, article, "?direction=out");
        var toKari = Assert.Single(outgoing, r => (string?)r!["to"]!["id"] == kari)!;
        Assert.Equal("author", (string?)toKari["path"]);
        Assert.False((bool)toKari["published"]!);
        Assert.False((bool)toKari["draft"]!);
        Assert.Contains(outgoing, r => (string?)r!["to"]!["id"] == tag && (string?)r["path"] == "tags" && !(bool)r["published"]! && !(bool)r["draft"]!);
        Assert.Empty(await ReferencesAsync(host, article, "?direction=out&published=true"));

        // Editing another field keeps the last version's references.
        (await host.Authoring.PatchJson($"entries/{article}", new JsonObject { ["locale"] = "en", ["set"] = new JsonObject { ["heading"] = "Revised" } })).Expect(HttpStatusCode.OK);
        row = Assert.Single(await ReferencesAsync(host, kari))!;
        Assert.False((bool)row["published"]!);
        Assert.False((bool)row["draft"]!);
        Assert.Equal("Revised", (string?)row["summary"]!["title"]);
        Assert.Single(await ReferencesAsync(host, tag));

        // Changing the author in the draft replaces the last version's author, while tags stay from the last version.
        (await host.Authoring.PatchJson($"entries/{article}", new JsonObject { ["locale"] = "en", ["set"] = new JsonObject { ["author"] = ola } })).Expect(HttpStatusCode.OK);
        Assert.Empty(await ReferencesAsync(host, kari));
        var toOla = Assert.Single(await ReferencesAsync(host, ola))!;
        Assert.Equal(article, (string?)toOla["from"]!["id"]);
        Assert.Equal("author", (string?)toOla["path"]);
        Assert.False((bool)toOla["published"]!);
        Assert.True((bool)toOla["draft"]!);
        tagRow = Assert.Single(await ReferencesAsync(host, tag))!;
        Assert.False((bool)tagRow["published"]!);
        Assert.False((bool)tagRow["draft"]!);
        outgoing = await ReferencesAsync(host, article, "?direction=out");
        Assert.DoesNotContain(outgoing, r => (string?)r!["to"]!["id"] == kari);
        Assert.Contains(outgoing, r => (string?)r!["to"]!["id"] == ola && (bool)r["draft"]! && !(bool)r["published"]!);
        Assert.Contains(outgoing, r => (string?)r!["to"]!["id"] == tag && !(bool)r["draft"]! && !(bool)r["published"]!);

        // Removing the tags in the draft removes them from where used too.
        (await host.Authoring.PatchJson($"entries/{article}", new JsonObject { ["locale"] = "en", ["unset"] = new JsonArray("tags") })).Expect(HttpStatusCode.OK);
        Assert.Empty(await ReferencesAsync(host, tag));

        // Publishing again makes the draft's references published ones.
        (await host.Authoring.PostJson($"entries/{article}/publish")).Expect(HttpStatusCode.OK);
        toOla = Assert.Single(await ReferencesAsync(host, ola))!;
        Assert.True((bool)toOla["published"]!);
        Assert.False((bool)toOla["draft"]!);
        Assert.Empty(await ReferencesAsync(host, tag));
    }

    [Fact]
    public async Task Where_used_keeps_the_unpublished_variants_references_and_drops_deleted_entries_until_restored()
    {
        await using var host = await Hosts.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var tag = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "tag", ["fields"] = new JsonObject { ["label"] = "Guides" } });
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("guide", "Guide", author, extra: new JsonObject { ["body"] = InternalLink(tag) }));
        (await host.Authoring.PostJson($"entries/{article}/locales", new JsonObject
        {
            ["locale"] = "nb",
            ["fields"] = new JsonObject { ["slug"] = "veiledning", ["heading"] = "Veiledning", ["body"] = InternalLink(tag) },
        })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{article}/publish")).Expect(HttpStatusCode.OK);

        // Unpublishing one variant keeps its references, flagged as neither published nor a draft.
        (await host.Authoring.PostJson($"entries/{article}/unpublish", new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
        var incoming = await ReferencesAsync(host, tag);
        Assert.Equal(2, incoming.Count);
        var en = incoming.Single(r => (string?)r!["locale"] == "en")!;
        var nb = incoming.Single(r => (string?)r!["locale"] == "nb")!;
        Assert.True((bool)en["published"]!);
        Assert.False((bool)en["draft"]!);
        Assert.False((bool)nb["published"]!);
        Assert.False((bool)nb["draft"]!);
        Assert.Equal("body", (string?)nb["path"]);
        Assert.Single(await ReferencesAsync(host, tag, "?published=true"));
        Assert.Equal(article, (string?)Assert.Single(await ReferencesAsync(host, author))!["from"]!["id"]);

        // Deleting takes an entry out of both directions; restoring brings its last version's references back.
        (await host.Authoring.PostJson($"entries/{article}/delete", new JsonObject { ["target"] = "shared" })).Expect(HttpStatusCode.OK);
        Assert.Empty(await ReferencesAsync(host, tag));
        Assert.Empty(await ReferencesAsync(host, author));
        (await host.Authoring.GetJson($"entries/{article}/references?direction=out")).Problem(HttpStatusCode.NotFound, "not_found", "entry");
        (await host.Authoring.PostJson($"entries/{article}/restore")).Expect(HttpStatusCode.OK);
        var restored = await ReferencesAsync(host, tag);
        Assert.Equal(2, restored.Count);
        Assert.All(restored, r =>
        {
            Assert.Equal(article, (string?)r!["from"]!["id"]);
            Assert.False((bool)r["published"]!);
            Assert.False((bool)r["draft"]!);
        });
        Assert.False((bool)Assert.Single(await ReferencesAsync(host, author))!["published"]!);
    }

    [Fact]
    public async Task A_changeset_that_unpublishes_an_entry_keeps_its_references_in_where_used()
    {
        await using var host = await Hosts.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("guide", "Guide", author));
        var changeset = await Cs.CreateAsync(host, "Take the guide down");
        (await host.Authoring.PostJson($"entries/{article}/unpublish", new JsonObject { ["changeset"] = changeset })).Expect(HttpStatusCode.OK);
        Assert.True((bool)Assert.Single(await ReferencesAsync(host, author))!["published"]!);

        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
        var row = Assert.Single(await ReferencesAsync(host, author))!;
        Assert.Equal(article, (string?)row["from"]!["id"]);
        Assert.False((bool)row["published"]!);
        Assert.False((bool)row["draft"]!);
    }

    [Fact]
    public async Task Changeset_view_shows_what_entries_get_shows_there()
    {
        await using var host = await Hosts.StartAsync();
        var kari = await Entries.CreateAndPublishAsync(host, Entries.Author("Karin"));
        var ola = await Entries.CreateAndPublishAsync(host, Entries.Author("Olav"));
        var per = await Entries.CreateAndPublishAsync(host, Entries.Author("Per"));
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("guide", "Guide", kari));
        (await host.Authoring.PostJson($"entries/{article}/unpublish")).Expect(HttpStatusCode.OK);
        var c = await Cs.CreateAsync(host, "C");
        var d = await Cs.CreateAsync(host, "D");
        (await Cs.PatchAsync(host, article, d, new JsonObject { ["author"] = per }, "en")).Expect(HttpStatusCode.OK);
        Assert.Single(await ReferencesAsync(host, kari));
        Assert.Empty(await ReferencesAsync(host, per));
        Assert.Single(await ReferencesAsync(host, kari, $"?changeset={c}"));
        Assert.Empty(await ReferencesAsync(host, per, $"?changeset={c}"));
        Assert.Empty(await ReferencesAsync(host, kari, $"?changeset={d}"));
        Assert.Single(await ReferencesAsync(host, per, $"?changeset={d}"));

        // The shared draft's author change isn't the named changeset's view: it still has the last version's author.
        (await Cs.PatchAsync(host, article, c, new JsonObject { ["heading"] = "In C" }, "en")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PatchJson($"entries/{article}", new JsonObject { ["locale"] = "en", ["set"] = new JsonObject { ["author"] = ola } })).Expect(HttpStatusCode.OK);
        var inC = await Cs.EntryAsync(host, article, c, "en");
        Assert.Equal(kari, (string?)inC["fields"]!["author"]!["id"]);
        Assert.Single(await ReferencesAsync(host, kari, $"?changeset={c}"));
    }

    [Fact]
    public async Task A_renamed_field_of_an_unpublished_entry()
    {
        await using var host = await AroniaTestHost.StartAsync<ReadingModel>(cms => cms.AddSite<ReadingSite>());
        async Task<string> CreateAsync(JsonObject body)
        {
            var id = (string)(await host.Authoring.PostJson("entries", body)).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
            (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
            return id;
        }
        var kari = await CreateAsync(new JsonObject { ["type"] = "person", ["locale"] = "en", ["fields"] = new JsonObject { ["name"] = "Karin" } });
        var ola = await CreateAsync(new JsonObject { ["type"] = "person", ["locale"] = "en", ["fields"] = new JsonObject { ["name"] = "Olav" } });
        var source = await CreateAsync(new JsonObject
        {
            ["type"] = "essay", ["site"] = "main", ["locale"] = "en",
            ["fields"] = new JsonObject { ["slug"] = "guide", ["heading"] = "Guide", ["author"] = kari },
        });
        (await host.Authoring.PostJson($"entries/{source}/unpublish")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PatchJson($"entries/{source}", new JsonObject { ["locale"] = "en", ["set"] = new JsonObject { ["author"] = ola } })).Expect(HttpStatusCode.OK);

        // The database as an older model wrote it, before the field was renamed from writer to author.
        await using var db = await TestDb.OpenAsync(host);
        foreach (var table in new[] { "versions", "drafts" })
        {
            await db.ExecuteAsync(db.Of(
                $"UPDATE aronia.{table} SET data = (data - 'author') || jsonb_build_object('writer', data -> 'author') WHERE entry_id = $1::uuid AND data ? 'author'",
                $"UPDATE {table} SET data = json_set(json_remove(data, '$.author'), '$.writer', data -> 'author') WHERE entry_id = $1 AND json_type(data, '$.author') IS NOT NULL"), Guid.Parse(source));
        }
        await db.ExecuteAsync(db.Of(
            "UPDATE aronia.drafts SET changed_fields = array_replace(changed_fields, 'author', 'writer') WHERE entry_id = $1::uuid",
            "UPDATE drafts SET changed_fields = replace(changed_fields, '\"author\"', '\"writer\"') WHERE entry_id = $1"), Guid.Parse(source));
        await db.ExecuteAsync(db.Of(
            "UPDATE aronia.reference_index SET field_path = 'writer' WHERE from_entry_id = $1::uuid AND field_path = 'author'",
            "UPDATE reference_index SET field_path = 'writer' WHERE from_entry_id = $1 AND field_path = 'author'"), Guid.Parse(source));
        var manifest = JsonNode.Parse(ReadingModel.ManifestJson)!.AsObject();
        var field = (JsonObject)manifest["types"]!.AsArray().Single(t => (string?)t!["key"] == "essay")!["fields"]!.AsArray()
            .Single(f => (string?)f!["key"] == "author")!;
        field["key"] = "writer";
        field.Remove("renamedFrom");
        manifest["hash"] = "sha256:older";
        ContentSchema.Parse(manifest.ToJsonString());
        await db.ExecuteAsync(db.Of(
            "UPDATE aronia.schema_revisions SET hash = 'sha256:older', manifest = $1::jsonb",
            "UPDATE schema_revisions SET hash = 'sha256:older', manifest = $1"), manifest.ToJsonString());

        await SchemaPlanTests.ApplyAsync(host);
        // The rename leaves the version's rows under its old key.
        Assert.Equal(1, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.reference_index WHERE from_entry_id = $1 AND NOT draft AND field_path = 'writer'", Guid.Parse(source)));

        // An edit writes the draft under the new key, and the changed field still replaces the last version's reference.
        (await host.Authoring.PatchJson($"entries/{source}", new JsonObject { ["locale"] = "en", ["set"] = new JsonObject { ["heading"] = "Revised" } })).Expect(HttpStatusCode.OK);
        var got = await Cs.EntryAsync(host, source, null, "en");
        Assert.Equal(ola, (string?)got["fields"]!["author"]!["id"]);
        Assert.Empty(await ReferencesAsync(host, kari));
        var row = Assert.Single(await ReferencesAsync(host, ola))!;
        Assert.Equal(source, (string?)row["from"]!["id"]);
        Assert.True((bool)row["draft"]!);
        Assert.False((bool)row["published"]!);
    }

    [Fact]
    public async Task A_new_field_with_a_renamed_fields_old_name_leaves_its_references_alone()
    {
        await using var host = await Hosts.StartAsync();
        var kari = await Entries.CreateAndPublishAsync(host, Entries.Author("Karin"));
        var ola = await Entries.CreateAndPublishAsync(host, Entries.Author("Olav"));
        var tag = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "tag", ["fields"] = new JsonObject { ["label"] = "One" } });
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("guide", "Guide", kari));
        (await host.Authoring.PostJson($"entries/{article}/unpublish")).Expect(HttpStatusCode.OK);

        // Revision 1 called today's author 'tags', revision 2 renamed it, and the code adds a new field 'tags'.
        await using (var db = await TestDb.OpenAsync(host))
        {
            foreach (var table in new[] { "versions", "drafts" })
            {
                var hash = table == "versions" ? ", schema_hash = 'sha256:r1'" : "";
                await db.ExecuteAsync(db.Of(
                    $"UPDATE aronia.{table} SET data = (data - 'tags' - 'author') || jsonb_build_object('tags', data -> 'author'){hash} WHERE entry_id = $1::uuid AND data ? 'author'",
                    $"UPDATE {table} SET data = json_set(json_remove(data, '$.author', '$.tags'), '$.tags', data -> 'author'){hash} WHERE entry_id = $1 AND json_type(data, '$.author') IS NOT NULL"),
                    Guid.Parse(article));
            }
        }
        await Database.ExecuteAsync(host, "UPDATE aronia.reference_index SET field_path = 'tags' WHERE from_entry_id = $1::uuid AND field_path = 'author'", Guid.Parse(article));
        var (history, applied) = (new SchemaHistoryData(), (ContentSchema?)null);
        foreach (var number in new[] { 1, 2 })
        {
            var manifest = JsonNode.Parse(TestModel.TestModel.ManifestJson)!.AsObject();
            var fields = SchemaPlanTests.Type(manifest, "article")["fields"]!.AsArray();
            JsonObject Field(string key) => (JsonObject)fields.Single(f => (string?)f!["key"] == key)!;
            fields.Remove(Field("tags"));
            if (number == 1)
            {
                Field("author")["key"] = "tags";
            }
            else
            {
                Field("author")["renamedFrom"] = new JsonArray("tags");
            }
            manifest["hash"] = $"sha256:r{number}";
            var model = ContentSchema.Parse(manifest.ToJsonString());
            history = SchemaHistory.Fold(history, applied, model, number);
            applied = model;
            await Database.ExecuteAsync(host, number == 1
                ? "UPDATE aronia.schema_revisions SET number = $1, hash = $2, manifest = $3::jsonb, history = $4::jsonb"
                : "INSERT INTO aronia.schema_revisions (id, number, hash, manifest, plan, applied_at, applied_by, history) SELECT gen_random_uuid(), $1, $2, $3::jsonb, plan, applied_at, applied_by, $4::jsonb FROM aronia.schema_revisions WHERE number = 1",
                number, model.Hash, model.Json, new SchemaHistory(history, new Dictionary<string, int>()).Serialize());
        }
        await SchemaPlanTests.ApplyAsync(host);

        async Task SetAsync(string field, JsonNode value) =>
            (await host.Authoring.PatchJson($"entries/{article}", new JsonObject { ["locale"] = "en", ["set"] = new JsonObject { [field] = value } })).Expect(HttpStatusCode.OK);
        await SetAsync("tags", new JsonArray(tag));
        Assert.Equal(kari, (string?)(await Cs.EntryAsync(host, article, null, "en"))["fields"]!["author"]!["id"]);
        Assert.Single(await ReferencesAsync(host, kari));
        Assert.Single(await ReferencesAsync(host, tag));

        (await host.Authoring.PostJson($"entries/{article}/publish")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{article}/unpublish")).Expect(HttpStatusCode.OK);
        await SetAsync("author", ola);
        Assert.Empty(await ReferencesAsync(host, kari));
        Assert.Single(await ReferencesAsync(host, tag));
    }

    [Fact]
    public async Task Plan_of_an_outgoing_page()
    {
        await using var host = await Hosts.StartAsync();
        await using var db = await TestDb.OpenAsync(host);
        if (db.IsSqlite)
        {
            await db.ExecuteAsync("""
                /* sqlite */ CREATE TEMP TABLE g AS WITH RECURSIVE s(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM s WHERE n < 30000)
                    SELECT lower(printf('%08x-0000-7000-8000-000000000001', n)) e, lower(printf('%08x-0000-7000-8000-000000000002', n)) v, n FROM s;
                INSERT INTO entries (id, type, created_at, created_by) SELECT e, 'author', '2027-01-01', '{}' FROM g;
                INSERT INTO parts (entry_id, locale, first_published_at, created_at, updated_at) SELECT e, '', '2027-01-01', '2027-01-01', '2027-01-01' FROM g;
                INSERT INTO versions (id, entry_id, locale, number, kind, data, schema_hash, actor, created_at) SELECT v, e, '', 1, 'published', '{}', 'x', '{}', '2027-01-01' FROM g;
                INSERT INTO reference_index (from_entry_id, from_locale, from_version_id, draft, published, latest, field_path, to_entry_id, kind, required)
                    SELECT e, '', v, 0, 1, 1, 'author', e, 'ref', 1 FROM g;
                """);
        }
        else
        {
            await db.ExecuteAsync("""
                SET search_path TO aronia;
                CREATE TEMP TABLE g AS SELECT gen_random_uuid() e, gen_random_uuid() v, n FROM generate_series(1, 30000) n;
                INSERT INTO entries (id, type, created_at, created_by) SELECT e, 'author', now(), '{}' FROM g;
                INSERT INTO parts (entry_id, locale, first_published_at, created_at, updated_at) SELECT e, '', now(), now(), now() FROM g;
                INSERT INTO versions (id, entry_id, locale, number, kind, data, schema_hash, actor, created_at) SELECT v, e, '', 1, 'published', '{}', 'x', '{}', now() FROM g;
                INSERT INTO reference_index (from_entry_id, from_locale, from_version_id, draft, published, latest, field_path, to_entry_id, kind, required)
                    SELECT g.e, '', g.v, false, true, true, 'author', g.e, 'ref', true FROM g;
                ANALYZE entries; ANALYZE reference_index;
                """);
        }
        var one = Guid.Parse((string)(await db.ScalarAsync(db.Of("SELECT CAST(e AS text) FROM g WHERE n = 500", "SELECT e FROM g WHERE n = 500")))!);
        var query = new ReferencePageQuery(one, Incoming: false, PublishedOnly: false, Changeset: null, Limit: 51);
        List<string> plan;
        if (db.IsSqlite)
        {
            var (sql, parameters) = SqliteContentStore.ReferencePageSql(query);
            await using var session = (SqliteSession)await TestDb.StorageOf(host.Services).BeginReadAsync(TestContext.Current.CancellationToken);
            plan = session.Db.List("EXPLAIN QUERY PLAN " + sql, r => r.GetString(3), parameters);
            // What every publish and unpublish runs for each part.
            var update = session.Db.List("EXPLAIN QUERY PLAN " + SqliteContentStore.SetPublishedReferencesSql, r => r.GetString(3), parameters[..5]);
            Assert.DoesNotContain(update, line => line.StartsWith("SCAN", StringComparison.Ordinal));
        }
        else
        {
            var (sql, parameters) = PostgresContentStore.ReferencePageSql(query);
            await using var connection = new NpgsqlConnection(host.ConnectionString);
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            await using (var searchPath = new NpgsqlCommand("SET search_path TO aronia", connection))
            {
                await searchPath.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
            }
            await using var command = new NpgsqlCommand("EXPLAIN " + sql, connection);
            foreach (var parameter in parameters)
            {
                command.Parameters.Add(parameter);
            }
            await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
            plan = [];
            while (await reader.ReadAsync(TestContext.Current.CancellationToken))
            {
                plan.Add(reader.GetString(0));
            }
        }
        Assert.Contains(plan, line => line.Contains("reference_index_from_latest", StringComparison.Ordinal));
        Assert.DoesNotContain(plan, line => line.Contains("Seq Scan on reference_index", StringComparison.Ordinal));
        Assert.DoesNotContain(plan, line => line.Contains("SCAN ri", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_older_replica_that_publishes_after_the_migration()
    {
        await using var host = await Hosts.StartAsync();
        var kari = await Entries.CreateAndPublishAsync(host, Entries.Author("Karin"));
        var ola = await Entries.CreateAndPublishAsync(host, Entries.Author("Olav"));
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("guide", "Guide", kari));
        var v1 = await Database.ScalarTextAsync(host, "SELECT CAST(published_version_id AS text) FROM aronia.parts WHERE entry_id = $1::uuid AND locale = ''", Guid.Parse(article));
        (await host.Authoring.PatchJson($"entries/{article}", new JsonObject { ["locale"] = "en", ["set"] = new JsonObject { ["author"] = ola } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{article}/publish")).Expect(HttpStatusCode.OK);
        // What the older version's statements leave: they don't know latest, so v1 keeps it and v2 has the default.
        await Database.ExecuteAsync(host, "UPDATE aronia.reference_index SET latest = (from_version_id = $2::uuid) WHERE NOT draft AND from_locale = '' AND from_entry_id = $1::uuid", Guid.Parse(article), v1!);
        Assert.Single(await ReferencesAsync(host, kari));
        // What is published is listed all the same.
        Assert.True((bool)Assert.Single(await ReferencesAsync(host, ola))!["published"]!);
        Assert.Single(await ReferencesAsync(host, ola, "?published=true"));
        Assert.Contains(await ReferencesAsync(host, article, "?direction=out"), r => (string?)r!["to"]!["id"] == ola);

        var tag = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "tag", ["fields"] = new JsonObject { ["label"] = "One" } });
        (await host.Authoring.PatchJson($"entries/{article}", new JsonObject { ["locale"] = "en", ["set"] = new JsonObject { ["tags"] = new JsonArray(tag) } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{article}/publish")).Expect(HttpStatusCode.OK);
        Assert.Empty(await ReferencesAsync(host, kari));
    }
}
