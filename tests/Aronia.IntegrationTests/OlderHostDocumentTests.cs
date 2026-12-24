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
    private static Task<JsonObject> AppliedAsync(AroniaTestHost host, Action<JsonObject> edit) => AppliedFromAsync(host, Manifest(), edit);

    private static async Task<JsonObject> AppliedFromAsync(AroniaTestHost host, JsonObject source, Action<JsonObject> edit)
    {
        var manifest = (JsonObject)source.DeepClone();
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

    /// <summary>Rewrites a type's stored values and document keys as its plan did when it renamed fields.</summary>
    private static async Task RekeyTypeAsync(AroniaTestHost host, string type, string from, string to)
    {
        foreach (var (table, column) in new[] { ("versions", "data"), ("drafts", "data"), ("published_documents", "doc"), ("draft_documents", "doc") })
        {
            await Database.ExecuteAsync(host,
                $"UPDATE aronia.{table} SET {column} = replace({column}::text, '\"{from}\":', '\"{to}\":')::jsonb WHERE entry_id IN (SELECT id FROM aronia.entries WHERE type = $1)",
                type);
        }
        foreach (var table in new[] { "published_documents", "draft_documents" })
        {
            await Database.ExecuteAsync(host,
                $"UPDATE aronia.{table} SET sort_keys = replace(sort_keys::text, '\"{from}\":', '\"{to}\":')::jsonb WHERE type = $1",
                type);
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
        var draftKeys = await SortKeysAsync(host, "draft_documents", page);
        Assert.Equal(SortKeys.Of("Before", "en"), (string?)draftKeys["lead"]);
        Assert.False(draftKeys.ContainsKey("summary"));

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
        var publishedKeys = await SortKeysAsync(host, "published_documents", page);
        Assert.Equal(SortKeys.Of("Before", "en"), (string?)publishedKeys["lead"]);
        Assert.False(publishedKeys.ContainsKey("summary"));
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

        // The older host goes on reading and finding its own field, and its snippets read the applied document keys.
        var oldRead = await FieldsAsync(host, page);
        Assert.Equal("Before", (string?)oldRead["summary"]);
        Assert.Equal("Tag", (string?)oldRead["tagline"]);
        var oldFound = (await host.Query.GetJson("entries?site=main&type=landingPage&locale=en&where[summary]=Before&sort=summary")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.Equal(page, (string?)Assert.Single(oldFound)!["id"]);
        var oldCounts = (await host.Query.GetJson("entries/counts?site=main&type=landingPage&locale=en&by=status")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.Contains(oldCounts, c => (string?)c!["value"] == "published" && (long?)c["count"] == 1);
        var oldSearched = (await host.Query.GetJson("search?site=main&type=landingPage&locale=en&q=Marmalade&snippet=true&select=sys")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.Contains("Marmalade", (string?)Assert.Single(oldSearched)!["meta"]!["snippet"]!["text"], StringComparison.Ordinal);
        var oldAuthored = (await host.Authoring.GetJson("entries/search?q=Marmalade")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.Contains("Marmalade", (string?)Assert.Single(oldAuthored)!["snippet"]!["text"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Routes_on_an_older_host_read_renamed_reference_and_mount_fields()
    {
        await using var host = await Hosts.StartAsync();
        var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        var news = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("news", "News", site: "main", parent: root));
        var bikes = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "category", ["fields"] = new JsonObject { ["name"] = "Bikes", ["slug"] = "bikes" },
        });
        var product = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "product", ["site"] = "main", ["fields"] = new JsonObject { ["slug"] = "roadster", ["name"] = "Roadster", ["category"] = bikes },
        });
        await Routes.SettingsAsync(host, news);
        var story = await Entries.CreateAndPublishAsync(host, Routes.Story("hello"));
        Assert.Equal(product, await Routes.EntryAtAsync(host, "/products/bikes/roadster"));
        Assert.Equal(story, await Routes.EntryAtAsync(host, "/news/2027/hello"));

        await AppliedAsync(host, m =>
        {
            Rename(m, "category", "slug", "handle");
            Rename(m, "settings", "newsPage", "storiesPage");
        });
        // The plan projected the renamed fields' stored values under the applied keys.
        await RekeyTypeAsync(host, "category", "slug", "handle");
        await RekeyTypeAsync(host, "settings", "newsPage", "storiesPage");

        // An edit of the category gives the layer a draft document in the applied shape: the product's route reads its handle there.
        (await host.Authoring.PatchJson($"entries/{bikes}", new JsonObject { ["set"] = new JsonObject { ["name"] = "Books" } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PatchJson($"entries/{product}", new JsonObject { ["set"] = new JsonObject { ["name"] = "Roadster Two" } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{product}/publish")).Expect(HttpStatusCode.OK);
        // The story's route reads the settings' mount page from its published document under the applied key.
        (await host.Authoring.PatchJson($"entries/{story}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "Story Two" } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{story}/publish")).Expect(HttpStatusCode.OK);

        Assert.Equal(product, await Routes.EntryAtAsync(host, "/products/bikes/roadster"));
        Assert.Equal(story, await Routes.EntryAtAsync(host, "/news/2027/hello"));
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_older_host_refuses_a_duplicate_unique_value_when_the_unique_field_was_renamed(bool projected)
    {
        await using var host = await Hosts.StartAsync();
        var first = await Entries.CreateAndPublishAsync(host, Entries.Author("Ada"));
        var second = await Entries.CreateAsync(host, Entries.Author("Ada"));
        await AppliedAsync(host, m => Rename(m, "author", "name", "fullName"));
        if (projected)
        {
            await RekeyAsync(host, first, "name", "fullName");
            await RekeyAsync(host, second, "name", "fullName");
        }

        // The older host edits another field of the published author and publishes it.
        (await host.Authoring.PatchJson($"entries/{first}", new JsonObject { ["set"] = new JsonObject { ["handle"] = "ada" } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{first}/publish")).Expect(HttpStatusCode.OK);
        var doc = await StoredDocAsync(host, "published_documents", first);
        Assert.Equal("Ada", (string?)doc["fields"]!["fullName"]);

        // The other entry's draft holds the same unique value: the older host must still refuse it.
        (await host.Authoring.PostJson($"entries/{second}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "notUnique");
    }

    [Theory]
    [InlineData("landingPage,folderPage")]
    [InlineData("folderPage,landingPage")]
    public async Task Queries_over_several_types_use_each_types_applied_key(string order)
    {
        EditedModel.Use(m =>
        {
            foreach (var type in new[] { "landingPage", "folderPage" })
            {
                Field(m, type, "heading")["filterable"] = true;
                Field(m, type, "heading")["sortable"] = true;
            }
            RunningHostTests.Fields(m, "folderPage").Add((JsonNode)Field(m, "landingPage", "featured").DeepClone());
        });
        await using var host = await EditedModel.StartAsync();
        var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        var entries = new Dictionary<string, string>();
        async Task AddAsync(string key, string type, string slug, string heading, bool featured)
        {
            var fields = new JsonObject { ["slug"] = slug, ["heading"] = heading, ["featured"] = featured };
            if (type == "landingPage")
            {
                fields["publishedOn"] = "2027-03-01";
            }
            var body = new JsonObject { ["type"] = type, ["site"] = "main", ["parent"] = root, ["fields"] = fields };
            entries[key] = await Entries.CreateAndPublishAsync(host, body);
        }
        await AddAsync("lp1", "landingPage", "alpha", "Alpha", true);
        await AddAsync("fp1", "folderPage", "alpha-folder", "Alpha", true);
        await AddAsync("fp2", "folderPage", "bravo", "Bravo", false);
        await AddAsync("lp2", "landingPage", "charlie", "Charlie", false);
        await AddAsync("fp3", "folderPage", "delta", "Delta", true);
        await AddAsync("lp3", "landingPage", "echo", "Echo", true);
        entries["root"] = root;
        var baseManifest = JsonNode.Parse(EditedModel.Model.ManifestJson)!.AsObject();
        await AppliedFromAsync(host, baseManifest, m =>
        {
            Rename(m, "landingPage", "heading", "headline");
            Rename(m, "landingPage", "featured", "starred");
        });
        // The plan projected landing pages under the applied keys; folder pages keep their own.
        await RekeyTypeAsync(host, "landingPage", "heading", "headline");
        await RekeyTypeAsync(host, "landingPage", "featured", "starred");

        var query = $"entries?site=main&type={order}&locale=en";
        var found = (await host.Query.GetJson($"{query}&where[heading]=Alpha")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.Contains(found, i => (string?)i!["id"] == entries["lp1"]);
        Assert.Contains(found, i => (string?)i!["id"] == entries["fp1"]);
        Assert.Equal(2, found.Count);

        async Task<List<(string Id, string Heading)>> AllAsync(string sort)
        {
            var seen = new List<(string Id, string Heading)>();
            string? cursor = null;
            do
            {
                var page = (await host.Query.GetJson($"{query}&sort={sort}&limit=2" + (cursor is null ? "" : $"&cursor={cursor}"))).Expect(HttpStatusCode.OK).Json;
                foreach (var item in page["items"]!.AsArray())
                {
                    seen.Add(((string)item!["id"]!, (string)item["fields"]!["heading"]!));
                }
                cursor = (string?)page["next"];
            }
            while (cursor is not null);
            return seen;
        }
        foreach (var (sort, descending) in new[] { ("heading", false), ("-heading", true) })
        {
            var all = await AllAsync(sort);
            Assert.Equal(entries.Values.Order(StringComparer.Ordinal), all.Select(i => i.Id).Order(StringComparer.Ordinal));
            var keys = all.Select(i => SortKeys.Of(i.Heading, "en")).ToList();
            for (var i = 1; i < keys.Count; i++)
            {
                Assert.True(descending ? string.CompareOrdinal(keys[i - 1], keys[i]) >= 0 : string.CompareOrdinal(keys[i - 1], keys[i]) <= 0,
                    $"{order} sort {sort} is out of order at {i}: {string.Join(", ", all.Select(i => i.Heading))}");
            }
        }

        var counts = (await host.Query.GetJson($"entries/counts?site=main&type={order}&locale=en&by=featured&where[heading]=Alpha")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.Contains(counts, c => (bool?)c!["value"] == true && (long?)c["count"] == 2);
        var allCounts = (await host.Query.GetJson($"entries/counts?site=main&type={order}&locale=en&by=featured")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.Contains(allCounts, c => (bool?)c!["value"] == true && (long?)c["count"] == 4);
        Assert.Contains(allCounts, c => (bool?)c!["value"] == false && (long?)c["count"] == 3);
    }

}
