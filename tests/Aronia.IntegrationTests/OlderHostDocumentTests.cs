using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Content;
using Aronia.Hosting;
using Aronia.Operations;
using Aronia.Operations.Changesets;
using Aronia.Schema;
using Aronia.Search;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>
/// What a host on an older model writes to the derived documents (docs/spec/04-schema.md#applying-plans,
/// issue #656): while it may still write beside a newer model, the documents, sort keys and search are in the
/// applied model's shape, so a host on that model finds them by the fields' current keys.
/// </summary>
public sealed class OlderHostDocumentTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static JsonObject Manifest() => JsonNode.Parse(TestModel.TestModel.ManifestJson)!.AsObject();

    private static JsonObject Field(JsonObject manifest, string type, string key) =>
        (JsonObject)SchemaPlanTests.Type(manifest, type)["fields"]!.AsArray().Single(f => (string?)f!["key"] == key)!;

    private static void Rename(JsonObject manifest, string type, string from, string to)
    {
        var field = Field(manifest, type, from);
        field["key"] = to;
        field["renamedFrom"] = new JsonArray(from);
    }

    /// <summary>Applies a newer manifest in the database, and makes the host follow it as an older replica does.</summary>
    private static async Task<JsonObject> AppliedAsync(AroniaTestHost host, Action<JsonObject> edit)
    {
        var manifest = Manifest();
        edit(manifest);
        manifest["hash"] = "sha256:newer";
        await Database.ExecuteAsync(host,
            "INSERT INTO aronia.schema_revisions (id, number, hash, manifest, plan, applied_at, applied_by) SELECT gen_random_uuid(), 2, 'sha256:newer', $1::jsonb, '{}', now(), applied_by FROM aronia.schema_revisions WHERE number = 1",
            manifest.ToJsonString());
        await host.Services.GetRequiredService<SchemaFollower>().FollowAsync(Ct);
        var registry = host.Services.GetRequiredService<SchemaRegistry>();
        Assert.True(registry.IsApplied);
        Assert.True(registry.IsOlder);
        return manifest;
    }

    /// <summary>Runs a check as a host on the applied model reads, then puts this older host's view back.</summary>
    private static async Task AsNewerAsync(AroniaTestHost host, JsonObject manifest, Func<Task> check)
    {
        var registry = host.Services.GetRequiredService<SchemaRegistry>();
        var older = registry.View;
        var code = ContentSchema.Parse(manifest.ToJsonString());
        registry.Set(new SchemaView(code) { IsApplied = true, AppliedHash = code.Hash, Latest = code.Hash });
        try
        {
            await check();
        }
        finally
        {
            registry.Set(older);
        }
    }

    private static async Task<JsonObject> StoredDocAsync(AroniaTestHost host, string table, string entry, string locale = "en", Guid? layer = null)
    {
        var json = table == "published_documents"
            ? await Database.ScalarTextAsync(host, $"SELECT doc::text FROM aronia.{table} WHERE entry_id = $1::uuid AND locale = '{locale}'", Guid.Parse(entry))
            : layer is { } layerId
                ? await Database.ScalarTextAsync(host, $"SELECT doc::text FROM aronia.{table} WHERE entry_id = $1::uuid AND locale = '{locale}' AND layer_id = $2::uuid AND NOT tombstone", Guid.Parse(entry), layerId)
                : await Database.ScalarTextAsync(host, $"SELECT doc::text FROM aronia.{table} WHERE entry_id = $1::uuid AND locale = '{locale}' AND layer_id = '00000000-0000-0000-0000-000000000000' AND NOT tombstone", Guid.Parse(entry));
        return JsonNode.Parse(json!)!.AsObject();
    }

    private static async Task<JsonObject> SortKeysAsync(AroniaTestHost host, string table, string entry, string locale = "en")
    {
        var where = table == "published_documents"
            ? $"entry_id = $1::uuid AND locale = '{locale}'"
            : $"entry_id = $1::uuid AND locale = '{locale}' AND layer_id = '00000000-0000-0000-0000-000000000000' AND NOT tombstone";
        var json = await Database.ScalarTextAsync(host, $"SELECT sort_keys::text FROM aronia.{table} WHERE {where}", Guid.Parse(entry));
        return JsonNode.Parse(json!)!.AsObject();
    }

    private static async Task RekeyAsync(AroniaTestHost host, string entry, string from, string to)
    {
        foreach (var (table, column) in new[] { ("versions", "data"), ("drafts", "data"), ("published_documents", "doc"), ("draft_documents", "doc") })
        {
            await Database.ExecuteAsync(host, $"UPDATE aronia.{table} SET {column} = replace({column}::text, '\"{from}\":', '\"{to}\":')::jsonb WHERE entry_id = $1::uuid", Guid.Parse(entry));
        }
    }

    private static async Task<JsonObject> FieldsAsync(AroniaTestHost host, string entry, string? locale = "en", string? changeset = null)
    {
        var query = $"entries/{entry}?locale={locale}" + (changeset is null ? "" : $"&changeset={changeset}");
        return (await host.Authoring.GetJson(query)).Expect(HttpStatusCode.OK).Json["fields"]!.AsObject();
    }

    private static string Word(string text) => new JsonObject { ["$markdown"] = text }.ToJsonString();

    [Fact]
    public async Task Publish_and_autosave_by_an_older_host_store_and_index_by_the_applied_keys()
    {
        await using var host = await Hosts.StartAsync();
        var page = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main",
            extra: new JsonObject { ["summary"] = "Before", ["tagline"] = "Tag", ["status"] = "published", ["body"] = new JsonObject { ["$markdown"] = "Marmalade" } }));
        var manifest = await AppliedAsync(host, m =>
        {
            Rename(m, "landingPage", "summary", "lead");
            Rename(m, "landingPage", "tagline", "strapline");
            Rename(m, "landingPage", "body", "story");
            Rename(m, "landingPage", "status", "state");
        });

        // The newer host's plan projected the stored values under the new keys.
        await RekeyAsync(host, page, "summary", "lead");
        await RekeyAsync(host, page, "tagline", "strapline");
        await RekeyAsync(host, page, "body", "story");
        await RekeyAsync(host, page, "status", "state");

        // An autosave on the older host writes the draft document in the applied model's shape.
        (await host.Authoring.PatchJson($"entries/{page}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "Drafted" } })).Expect(HttpStatusCode.OK);
        var draft = await StoredDocAsync(host, "draft_documents", page);
        var draftFields = draft["fields"]!.AsObject();
        Assert.Equal("Before", (string?)draftFields["lead"]);
        Assert.Equal("Tag", (string?)draftFields["strapline"]);
        Assert.Contains("Marmalade", draftFields["story"]!.ToJsonString(), StringComparison.Ordinal);
        Assert.False(draftFields.ContainsKey("summary") || draftFields.ContainsKey("tagline") || draftFields.ContainsKey("body"));
        Assert.Equal("sha256:newer", (string?)await Database.ScalarTextAsync(host,
            "SELECT schema_hash FROM aronia.draft_documents WHERE entry_id = $1::uuid AND locale = 'en' AND layer_id = '00000000-0000-0000-0000-000000000000'", Guid.Parse(page)));
        Assert.Equal(SortKeys.Of("Before", "en"), (string?)(await SortKeysAsync(host, "draft_documents", page))["lead"]);

        // Authoring search indexes the draft by the applied keys, and the older host still sees its own fields.
        await host.Services.GetRequiredService<SearchIndexer>().RebuildAsync(Ct);
        var authored = await FieldsAsync(host, page);
        Assert.Equal(("Before", "Tag"), ((string?)authored["summary"], (string?)authored["tagline"]));
        Assert.Contains("Marmalade", authored["body"]!.ToJsonString(), StringComparison.Ordinal);
        Assert.DoesNotContain("lead", authored.Select(p => p.Key));
        var olderFound = (await host.Query.GetJson("entries?site=main&type=landingPage&locale=en&where[summary]=Before")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.Equal(page, (string?)Assert.Single(olderFound)!["id"]);

        // Publishing on the older host writes the published document and its sort keys in the applied shape.
        (await host.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK);
        var published = await StoredDocAsync(host, "published_documents", page);
        var fields = published["fields"]!.AsObject();
        Assert.Equal("Before", (string?)fields["lead"]);
        Assert.Equal("Tag", (string?)fields["strapline"]);
        Assert.Contains("Marmalade", fields["story"]!.ToJsonString(), StringComparison.Ordinal);
        Assert.False(fields.ContainsKey("summary") || fields.ContainsKey("tagline") || fields.ContainsKey("body"));
        Assert.Equal("sha256:newer", (string?)await Database.ScalarTextAsync(host,
            "SELECT schema_hash FROM aronia.published_documents WHERE entry_id = $1::uuid AND locale = 'en'", Guid.Parse(page)));
        Assert.Equal(SortKeys.Of("Before", "en"), (string?)(await SortKeysAsync(host, "published_documents", page))["lead"]);
        await host.Services.GetRequiredService<SearchIndexer>().RebuildAsync(Ct);

        // The new host finds it by the applied keys: filters, sorts, search and reads.
        await AsNewerAsync(host, manifest, async () =>
        {
            var listed = (await host.Query.GetJson("entries?site=main&type=landingPage&locale=en&where[lead]=Before&sort=lead")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
            Assert.Equal(page, (string?)Assert.Single(listed)!["id"]);
            var counts = (await host.Query.GetJson("entries/counts?site=main&type=landingPage&locale=en&by=state")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
            Assert.Contains(counts, c => (string?)c!["value"] == "published" && (long?)c["count"] == 1);
            var searched = (await host.Query.GetJson("search?site=main&q=marmalade")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
            Assert.Equal(page, (string?)Assert.Single(searched)!["id"]);
            var administered = (await host.Authoring.GetJson("entries/search?q=marmalade")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
            Assert.Equal(page, (string?)Assert.Single(administered)!["entry"]!["id"]);
            var read = await FieldsAsync(host, page);
            Assert.Equal("Before", (string?)read["lead"]);
            Assert.Equal("Tag", (string?)read["strapline"]);
            Assert.Contains("Marmalade", read["story"]!.ToJsonString(), StringComparison.Ordinal);
        });

        // The older host goes on reading and finding its own field.
        var oldRead = await FieldsAsync(host, page);
        Assert.Equal("Before", (string?)oldRead["summary"]);
        Assert.Equal("Tag", (string?)oldRead["tagline"]);
        var oldFound = (await host.Query.GetJson("entries?site=main&type=landingPage&locale=en&where[summary]=Before&sort=summary")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.Equal(page, (string?)Assert.Single(oldFound)!["id"]);
        var oldCounts = (await host.Query.GetJson("entries/counts?site=main&type=landingPage&locale=en&by=status")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.Contains(oldCounts, c => (string?)c!["value"] == "published" && (long?)c["count"] == 1);
    }

    [Fact]
    public async Task Scheduled_and_changeset_publishes_by_an_older_host_store_by_the_applied_keys()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("first", "First", author, parent: root,
            extra: new JsonObject { ["summary"] = "Before", ["sections"] = new JsonArray(
                new JsonObject { ["type"] = "faq", ["key"] = "f", ["fields"] = new JsonObject { ["items"] = new JsonArray(
                    new JsonObject { ["type"] = "faqItem", ["key"] = "i", ["fields"] = new JsonObject { ["question"] = "Why?", ["answer"] = new JsonObject { ["$markdown"] = "Because." } } }) } }) }));
        var second = await Entries.CreateAndPublishAsync(host, Entries.Article("second", "Second", author, parent: root,
            extra: new JsonObject { ["summary"] = "Second" }));
        var manifest = await AppliedAsync(host, m =>
        {
            Rename(m, "article", "author", "writer");
            Rename(m, "faqItem", "question", "prompt");
        });

        // A changeset publish on the older host: its draft document and published document have the applied keys.
        var changeset = await Cs.CreateAsync(host, "Change");
        (await Cs.PatchAsync(host, article, changeset, new JsonObject { ["heading"] = "Changed" })).Expect(HttpStatusCode.OK);
        var draft = await StoredDocAsync(host, "draft_documents", article, layer: Guid.Parse(changeset));
        Assert.Equal(author, (string?)draft["fields"]!["writer"]!["id"]);
        Assert.Equal("Why?", (string?)draft["fields"]!["sections"]![0]!["fields"]!["items"]![0]!["fields"]!["prompt"]);
        Assert.False(draft["fields"]!.AsObject().ContainsKey("author"));
        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
        var published = await StoredDocAsync(host, "published_documents", article);
        Assert.Equal(author, (string?)published["fields"]!["writer"]!["id"]);
        Assert.Equal("Why?", (string?)published["fields"]!["sections"]![0]!["fields"]!["items"]![0]!["fields"]!["prompt"]);
        Assert.False(published["fields"]!.AsObject().ContainsKey("author"));

        // A scheduled publish on the older host does the same.
        var scheduled = await Cs.CreateAsync(host, "Scheduled");
        (await Cs.PatchAsync(host, second, scheduled, new JsonObject { ["heading"] = "Scheduled" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{scheduled}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddHours(1).ToString("O") })).Expect(HttpStatusCode.OK);
        host.Clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(1, await host.Services.GetRequiredService<ScheduledPublisher>().RunDueAsync(Ct));
        var scheduledDoc = await StoredDocAsync(host, "published_documents", second);
        Assert.Equal(author, (string?)scheduledDoc["fields"]!["writer"]!["id"]);
        Assert.False(scheduledDoc["fields"]!.AsObject().ContainsKey("author"));

        // The new host finds both by the renamed reference field, and reads the nested component field.
        await AsNewerAsync(host, manifest, async () =>
        {
            foreach (var entry in new[] { article, second })
            {
                var listed = (await host.Query.GetJson($"entries?site=docs&type=article&locale=en&where[writer]={author}")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
                Assert.Contains(listed, i => (string?)i!["id"] == entry);
                var fields = await FieldsAsync(host, entry);
                Assert.Equal(author, (string?)fields["writer"]!["id"]);
            }
            var read = await FieldsAsync(host, article);
            Assert.Equal("Why?", (string?)read["sections"]![0]!["fields"]!["items"]![0]!["fields"]!["prompt"]);
        });

        // The older host still reads its own fields.
        var old = await FieldsAsync(host, article);
        Assert.Equal(author, (string?)old["author"]!["id"]);
        Assert.Equal("Why?", (string?)old["sections"]![0]!["fields"]!["items"]![0]!["fields"]!["question"]);
    }

    [Fact]
    public async Task A_move_or_visibility_write_by_an_older_host_projects_documents_by_the_applied_keys()
    {
        await using var host = await Hosts.StartAsync();
        var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main",
            extra: new JsonObject { ["summary"] = "Root" }));
        var child = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("child", "Child", site: "main", parent: root,
            extra: new JsonObject { ["summary"] = "Child" }));
        var other = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("other", "Other", site: "main", parent: root,
            extra: new JsonObject { ["summary"] = "Other" }));
        var drafted = await Entries.CreateAsync(host, Entries.LandingPage("drafted", "Drafted", site: "main", parent: other,
            extra: new JsonObject { ["summary"] = "Drafted" }));
        var manifest = await AppliedAsync(host, m => Rename(m, "landingPage", "summary", "lead"));
        foreach (var entry in new[] { root, child, other, drafted })
        {
            await RekeyAsync(host, entry, "summary", "lead");
        }

        // A move of a page that isn't placed projects its draft document again.
        (await host.Authoring.PostJson($"entries/{drafted}/move", new JsonObject { ["parent"] = root })).Expect(HttpStatusCode.OK);
        var draft = await StoredDocAsync(host, "draft_documents", drafted);
        Assert.Equal("Drafted", (string?)draft["fields"]!["lead"]);
        Assert.False(draft["fields"]!.AsObject().ContainsKey("summary"));

        // A move of a published page and a visibility change publish it again through the pipeline.
        (await host.Authoring.PostConfirmed($"entries/{child}/move", new JsonObject { ["parent"] = root, ["after"] = other })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostConfirmed($"entries/{child}/visibility", new JsonObject { ["visibility"] = new JsonArray("members") })).Expect(HttpStatusCode.OK);
        foreach (var (entry, summary) in new[] { (child, "Child"), (root, "Root") })
        {
            var published = await StoredDocAsync(host, "published_documents", entry);
            Assert.Equal(summary, (string?)published["fields"]!["lead"]);
            Assert.False(published["fields"]!.AsObject().ContainsKey("summary"));
        }

        await AsNewerAsync(host, manifest, async () =>
        {
            var rootFields = await FieldsAsync(host, root);
            Assert.Equal("Root", (string?)rootFields["lead"]);
            var childFields = await FieldsAsync(host, child);
            Assert.Equal("Child", (string?)childFields["lead"]);
            var read = (await host.Query.GetJson($"entries/{root}?site=main&locale=en")).Expect(HttpStatusCode.OK).Json["fields"]!;
            Assert.Equal("Root", (string?)read["lead"]);
            var listed = (await host.Query.GetJson("entries?site=main&type=landingPage&locale=en&where[lead]=Root")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
            Assert.Equal(root, (string?)Assert.Single(listed)!["id"]);
        });
    }

    [Theory]
    [InlineData("object")]
    [InlineData("type")]
    [InlineData("enumMember")]
    public async Task An_older_host_still_refuses_writes_for_changes_it_cannot_run_beside(string change)
    {
        await using var host = await Hosts.StartAsync();
        var page = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main",
            extra: new JsonObject { ["summary"] = "Before", ["links"] = new JsonArray(new JsonObject { ["key"] = "l1", ["fields"] = new JsonObject { ["label"] = "Link" } }) }));
        var manifest = Manifest();
        switch (change)
        {
            case "object":
            {
                var fields = manifest["objects"]!.AsArray().Single(o => (string?)o!["name"] == "LinkItem")!["fields"]!.AsArray();
                var label = fields.OfType<JsonObject>().Single(f => (string?)f["key"] == "label")!;
                label["key"] = "caption";
                label["renamedFrom"] = new JsonArray("label");
                break;
            }
            case "type":
            {
                EditedModel.RenameType(manifest, "landingPage", "homePage");
                break;
            }
            default:
            {
                var status = manifest["enums"]!.AsArray().Single(e => (string?)e!["name"] == "PageStatus")!;
                status["values"] = new JsonArray("open", "inReview", "published");
                ((JsonObject)status["renamedFrom"]!)["open"] = new JsonArray("draft");
                break;
            }
        }
        manifest["hash"] = "sha256:newer";
        await Database.ExecuteAsync(host,
            "INSERT INTO aronia.schema_revisions (id, number, hash, manifest, plan, applied_at, applied_by) SELECT gen_random_uuid(), 2, 'sha256:newer', $1::jsonb, '{}', now(), applied_by FROM aronia.schema_revisions WHERE number = 1",
            manifest.ToJsonString());
        await host.Services.GetRequiredService<SchemaFollower>().FollowAsync(Ct);
        var registry = host.Services.GetRequiredService<SchemaRegistry>();
        Assert.True(registry.IsApplied);
        Assert.True(registry.IsOutdated);

        var refused = await host.Authoring.PatchJson($"entries/{page}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "Changed" } });
        refused.Problem(HttpStatusCode.ServiceUnavailable, "unavailable", "schemaAhead");
        var doc = await StoredDocAsync(host, "published_documents", page);
        Assert.Equal("Before", (string?)doc["fields"]!["summary"]);
    }
}
