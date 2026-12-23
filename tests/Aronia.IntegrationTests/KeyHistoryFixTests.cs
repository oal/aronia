using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Schema;
using Aronia.Storage;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>
/// The key history keeps old values where they belong when keys are renamed, pruned and added again, in nested values
/// too; schema actions keep the reference index and cache tags right; stale draft projections never win.
/// </summary>
public sealed class KeyHistoryFixTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static JsonObject Manifest(Action<JsonObject> edit, string hash)
    {
        var manifest = JsonNode.Parse(TestModel.TestModel.ManifestJson)!.AsObject();
        edit(manifest);
        manifest["hash"] = hash;
        ContentSchema.Parse(manifest.ToJsonString());
        return manifest;
    }

    private static JsonObject Type(JsonObject manifest, string key) => (JsonObject)manifest["types"]!.AsArray().Single(t => (string?)t!["key"] == key)!;

    private static JsonObject Field(JsonObject manifest, string type, string key) =>
        (JsonObject)Type(manifest, type)["fields"]!.AsArray().Single(f => (string?)f!["key"] == key)!;

    private static JsonObject Object(JsonObject manifest, string name) => (JsonObject)manifest["objects"]!.AsArray().Single(o => (string?)o!["name"] == name)!;

    /// <summary>Makes the database believe it applied a chain of manifests, one revision each, with the history folded from them.</summary>
    private static async Task ChainAsync(AroniaTestHost host, params JsonObject[] manifests)
    {
        var (history, applied) = (new SchemaHistoryData(), (ContentSchema?)null);
        for (var i = 0; i < manifests.Length; i++)
        {
            var model = ContentSchema.Parse(manifests[i].ToJsonString());
            history = SchemaHistory.Fold(history, applied, model, i + 1);
            applied = model;
            await Database.ExecuteAsync(host, i == 0
                ? "UPDATE aronia.schema_revisions SET number = $1, hash = $2, manifest = $3::jsonb, history = $4::jsonb"
                : "INSERT INTO aronia.schema_revisions (id, number, hash, manifest, plan, applied_at, applied_by, history) " +
                    "SELECT gen_random_uuid(), $1, $2, $3::jsonb, plan, applied_at, applied_by, $4::jsonb FROM aronia.schema_revisions WHERE number = 1",
                i + 1, model.Hash, model.Json, new SchemaHistory(history, new Dictionary<string, int>()).Serialize());
        }
    }

    private static Task<Reply> ApplyAsync(AroniaTestHost host, bool allowDestructive = false) =>
        host.Authoring.PostJson("schema/apply", new JsonObject { ["allowDestructive"] = allowDestructive });

    [Fact]
    public async Task A_field_renamed_then_pruned_then_added_again_doesnt_read_values_under_its_earliest_key()
    {
        await using var host = await Hosts.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        // Revision 1 called the field 'alias', revision 2 renamed it to 'nickname', revision 3 pruned it; the code adds it again.
        await Database.ExecuteAsync(host,
            "UPDATE aronia.versions SET data = (data - 'nickname') || '{\"alias\":\"Old nick\"}', schema_hash = 'sha256:r1' WHERE entry_id = $1::uuid AND locale = ''", author);
        var r1 = Manifest(m => Field(m, "author", "nickname")["key"] = "alias", "sha256:r1");
        var r2 = Manifest(m => Field(m, "author", "nickname")["renamedFrom"] = new JsonArray("alias"), "sha256:r2");
        var r3 = Manifest(m => Type(m, "author")["fields"]!.AsArray().Remove(Field(m, "author", "nickname")), "sha256:r3");
        await ChainAsync(host, r1, r2, r3);

        await ApplyWithConfirmationAsync(host);

        var view = (await host.Authoring.GetJson($"entries/{author}")).Expect(HttpStatusCode.OK).Json;
        Assert.Null((string?)view["fields"]!["nickname"]);
        Assert.False(view["fields"]!.AsObject().ContainsKey("alias"));
        // A new publish doesn't carry the earliest key's value forward either.
        (await host.Authoring.PatchJson($"entries/{author}", new JsonObject { ["set"] = new JsonObject { ["name"] = "Kari N" } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{author}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.versions WHERE entry_id = $1::uuid AND number = 2 AND data ? 'alias'", author));
    }

    [Fact]
    public async Task A_plain_object_field_added_again_after_a_prune_doesnt_read_old_values()
    {
        await using var host = await Hosts.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Home", author,
            extra: new JsonObject { ["seo"] = new JsonObject { ["title"] = "T", ["noIndex"] = true } }));
        // noIndex was pruned from SeoMeta at revision 1; the version was written before, under r0.
        var r0 = Manifest(_ => { }, "sha256:r0");
        var r1 = Manifest(m => Object(m, "SeoMeta")["fields"]!.AsArray().Remove(
            Object(m, "SeoMeta")["fields"]!.AsArray().Single(f => (string?)f!["key"] == "noIndex")), "sha256:r1");
        await Database.ExecuteAsync(host, "UPDATE aronia.versions SET schema_hash = 'sha256:r0' WHERE entry_id = $1::uuid", article);
        await ChainAsync(host, r0, r1);

        (await ApplyAsync(host)).Expect(HttpStatusCode.OK);

        var view = (await host.Authoring.GetJson($"entries/{article}?locale=en")).Expect(HttpStatusCode.OK).Json;
        Assert.NotEqual(true, (bool?)view["fields"]!["seo"]!["noIndex"]);
        Assert.Equal("T", (string?)view["fields"]!["seo"]!["title"]);
    }

    [Fact]
    public async Task A_component_field_added_again_after_a_prune_doesnt_read_old_embedded_values()
    {
        await using var host = await Hosts.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Home", author,
            extra: new JsonObject { ["sections"] = new JsonArray(new JsonObject { ["type"] = "hero", ["fields"] = new JsonObject { ["headline"] = "H" } }) }));
        await Database.ExecuteAsync(host,
            "UPDATE aronia.versions SET data = jsonb_set(data, '{sections,0,fields,callToAction}', '{\"kind\":\"external\",\"href\":\"https://old.example.com\"}'), " +
            "schema_hash = 'sha256:r0' WHERE entry_id = $1::uuid AND data ? 'sections'", article);
        var r0 = Manifest(_ => { }, "sha256:r0");
        var r1 = Manifest(m => Type(m, "hero")["fields"]!.AsArray().Remove(Field(m, "hero", "callToAction")), "sha256:r1");
        await ChainAsync(host, r0, r1);

        (await ApplyAsync(host)).Expect(HttpStatusCode.OK);

        var view = (await host.Authoring.GetJson($"entries/{article}?locale=en")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("H", (string?)view["fields"]!["sections"]![0]!["fields"]!["headline"]);
        Assert.Null(view["fields"]!["sections"]![0]!["fields"]!["callToAction"]);
    }

    [Fact]
    public async Task A_nested_prune_of_a_reference_field_removes_its_rows_from_the_reference_index_and_names_the_entries_in_the_event()
    {
        await using var host = await Hosts.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var other = await Entries.CreateAndPublishAsync(host, Entries.Author("Ola"));
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Home", author,
            extra: new JsonObject { ["sections"] = new JsonArray(new JsonObject { ["key"] = "h1", ["type"] = "hero", ["fields"] = new JsonObject { ["headline"] = "H" } }) }));
        (await host.Authoring.PatchJson($"entries/{article}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "Draft" }, ["locale"] = "en" })).Expect(HttpStatusCode.OK);
        // The applied manifest's hero had a 'person' reference; the code removed it. Stored values and index rows still hold it.
        foreach (var table in new[] { "versions", "drafts" })
        {
            await Database.ExecuteAsync(host,
                $"UPDATE aronia.{table} SET data = jsonb_set(data, '{{sections,0,fields,person}}', jsonb_build_object('id', $2::text)) WHERE entry_id = $1::uuid AND data ? 'sections'",
                article, other);
        }
        await Database.ExecuteAsync(host,
            "INSERT INTO aronia.reference_index (from_entry_id, from_locale, from_version_id, from_changeset_id, draft, published, field_path, to_entry_id, kind, required) " +
            "SELECT v.entry_id, v.locale, v.id, NULL, false, true, 'sections[k:h1].person', $2::uuid, 'ref', false FROM aronia.versions v JOIN aronia.parts p ON p.published_version_id = v.id " +
            "WHERE v.entry_id = $1::uuid AND v.data ? 'sections'", article, other);
        await PretendHeroHadPersonAsync(host);
        Assert.True(await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.reference_index WHERE to_entry_id = $1::uuid", other) > 0);

        await ApplyWithConfirmationAsync(host);

        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.reference_index WHERE to_entry_id = $1::uuid", other));
        var tags = await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.events WHERE type = 'schema.applied' AND $1 = ANY(cache_tags)", $"e:{article}");
        Assert.Equal(1, tags);
        // The draft still has the entry's own changes, and the article's author is still indexed.
        Assert.True(await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.reference_index WHERE to_entry_id = $1::uuid", author) > 0);
    }

    [Fact]
    public async Task A_schema_plan_that_rewrites_an_approved_changesets_drafts_drops_its_approval()
    {
        await using var host = await Hosts.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var other = await Entries.CreateAndPublishAsync(host, Entries.Author("Ola"));
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Home", author,
            extra: new JsonObject { ["sections"] = new JsonArray(new JsonObject { ["key"] = "h1", ["type"] = "hero", ["fields"] = new JsonObject { ["headline"] = "H" } }) }));
        var changeset = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "New hero" })).Expect(HttpStatusCode.Created).Json["id"]!;
        (await host.Authoring.PatchJson($"entries/{article}", new JsonObject
        {
            ["changeset"] = changeset, ["locale"] = "en",
            ["set"] = new JsonObject { ["sections"] = new JsonArray(new JsonObject { ["key"] = "h1", ["type"] = "hero", ["fields"] = new JsonObject { ["headline"] = "New" } }) },
        })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/request-review")).Expect(HttpStatusCode.OK);
        // The changeset's draft holds a value of the hero's 'person' field the code removed (stored the old way), and is
        // approved as it is (an approval row like a person's, for this hash).
        await Database.ExecuteAsync(host,
            "UPDATE aronia.drafts SET data = jsonb_set(data, '{sections,0,fields,person}', jsonb_build_object('id', $2::text)) WHERE changeset_id = $1::uuid AND data ? 'sections'",
            changeset, other);
        var hash = (string)(await host.Authoring.GetJson($"changesets/{changeset}")).Expect(HttpStatusCode.OK).Json["contentHash"]!;
        await Database.ExecuteAsync(host,
            "INSERT INTO aronia.changeset_reviews (id, changeset_id, kind, content_hash, actor, method, at) " +
            "SELECT gen_random_uuid(), changeset_id, 'approved', $2, actor, 'passkey', now() FROM aronia.changeset_reviews WHERE changeset_id = $1::uuid AND kind = 'requested'",
            changeset, hash);
        await Database.ExecuteAsync(host, "UPDATE aronia.changesets SET state = 'approved' WHERE id = $1::uuid", changeset);
        Assert.True((bool)(await host.Authoring.GetJson($"changesets/{changeset}")).Json["review"]!["approved"]!);
        await PretendHeroHadPersonAsync(host);

        await ApplyWithConfirmationAsync(host);

        // The prune rewrote the draft, so its content hash changed: the approval is dropped, nobody became an author.
        var view = (await host.Authoring.GetJson($"changesets/{changeset}")).Expect(HttpStatusCode.OK).Json;
        Assert.NotEqual(hash, (string?)view["contentHash"]);
        Assert.Equal("in_review", (string?)view["state"]);
        Assert.False((bool)view["review"]!["approved"]!);
        Assert.Equal("dropped", (string?)view["review"]!["history"]!.AsArray().Last()!["kind"]);
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events WHERE type = 'changeset.approvalDropped' AND changeset_id = $1::uuid", changeset));
    }

    private static async Task PretendHeroHadPersonAsync(AroniaTestHost host)
    {
        var older = Manifest(m => Type(m, "hero")["fields"]!.AsArray().Add(JsonNode.Parse(
            """{ "key": "person", "kind": "ref", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false, "targets": ["author"] }""")),
            "sha256:older");
        await Database.ExecuteAsync(host, "UPDATE aronia.schema_revisions SET hash = 'sha256:older', manifest = $1::jsonb, history = '{}'::jsonb", older.ToJsonString());
    }

    /// <summary>A destructive apply: the dry run hands out a confirm token, and the real call carries it.</summary>
    private static async Task ApplyWithConfirmationAsync(AroniaTestHost host)
    {
        var refused = await ApplyAsync(host, allowDestructive: true);
        if (refused.Status == HttpStatusCode.OK)
        {
            return;
        }
        refused.Problem((HttpStatusCode)428, "needs_confirmation", "destructiveSteps");
        var dry = (await host.Authoring.PostJson("schema/apply?dryRun=true", new JsonObject { ["allowDestructive"] = true })).Expect(HttpStatusCode.OK);
        var token = dry.Header("Aronia-Confirm-Token") ?? throw new InvalidOperationException("The dry run returned no confirm token.");
        (await host.Authoring.PostJson("schema/apply", new JsonObject { ["allowDestructive"] = true },
            r => r.Headers.Add("Aronia-Confirm-Token", token))).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_stale_draft_projection_doesnt_replace_a_newer_one()
    {
        await using var host = await Hosts.StartAsync();
        var id = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main"));
        var first = (await host.Authoring.PatchJson($"entries/{id}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "First" } })).Expect(HttpStatusCode.OK);
        var stale = (long)first.Json["draft"]!["revision"]!;
        (await host.Authoring.PatchJson($"entries/{id}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "Second" } })).Expect(HttpStatusCode.OK);
        var entry = Guid.Parse(id);
        var layer = Guid.Empty; // the shared drafts' layer

        // A projection made from the first draft (another transaction that read it before the second write committed).
        var storage = host.Services.GetRequiredService<IStorage>();
        await using (var session = await storage.BeginAsync(Ct))
        {
            var doc = new JsonObject { ["id"] = id, ["type"] = "landingPage", ["fields"] = new JsonObject { ["heading"] = "First" } };
            await session.Content.ReplaceDraftDocumentsAsync(layer, entry,
                [new DraftDocumentRow(layer, "main", entry, "en", false, "landingPage", doc.ToJsonString(), [], [$"e:{id}"], "sha256:x", null)], [], null, stale, Ct);
            await session.CommitAsync(Ct);
        }

        Assert.Equal(1, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.draft_documents WHERE entry_id = $1::uuid AND doc -> 'fields' ->> 'heading' = 'Second'", id));
        Assert.Equal(0, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.draft_documents WHERE entry_id = $1::uuid AND doc -> 'fields' ->> 'heading' = 'First'", id));
    }
}
