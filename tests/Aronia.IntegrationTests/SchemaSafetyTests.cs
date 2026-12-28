using System.Net;
using System.Text.Json.Nodes;
using Aronia.Plans;
using Aronia.Schema;
using Aronia.TestStorage;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>Fills in authors' names (a required field) that published content doesn't have.</summary>
public sealed class BackfillAuthorNames() : ContentMigration<Author>("2027-04-backfill-author-names")
{
    public override void Migrate(Author current, EntryPlan<Author> plan)
    {
        if (string.IsNullOrEmpty(current.Name))
        {
            plan.Set(a => a.Name, "Unknown author");
        }
    }
}

/// <summary>
/// Model changes that must keep content intact (docs/spec/04-schema.md#schema-migrations): each test makes the database
/// believe it applied an older manifest (the test model's, edited), with content stored the way that manifest stored
/// it, then applies the code's manifest and checks nothing was lost, hidden or brought back.
/// </summary>
public sealed class SchemaSafetyTests
{
    private static Task<AroniaTestHost> StartAsync() =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>().AddContentMigration<BackfillAuthorNames>());

    private static async Task PretendAppliedAsync(AroniaTestHost host, Action<JsonObject> edit, string? history = null)
    {
        var manifest = JsonNode.Parse(TestModel.TestModel.ManifestJson)!.AsObject();
        edit(manifest);
        manifest["hash"] = "sha256:older";
        ContentSchema.Parse(manifest.ToJsonString());
        await Database.ExecuteAsync(host, "UPDATE aronia.schema_revisions SET hash = 'sha256:older', manifest = $1::jsonb, history = $2::jsonb",
            manifest.ToJsonString(), history ?? "{}");
    }

    private static JsonObject Type(JsonObject manifest, string key) => (JsonObject)manifest["types"]!.AsArray().Single(t => (string?)t!["key"] == key)!;

    private static JsonObject Field(JsonObject manifest, string type, string key) =>
        (JsonObject)Type(manifest, type)["fields"]!.AsArray().Single(f => (string?)f!["key"] == key)!;

    private static JsonObject Object(JsonObject manifest, string name) => (JsonObject)manifest["objects"]!.AsArray().Single(o => (string?)o!["name"] == name)!;

    private static JsonNode TextField(string key) => JsonNode.Parse(
        $$"""{ "key": "{{key}}", "kind": "text", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false }""")!;

    private static async Task<JsonNode> PlanAsync(AroniaTestHost host) => (await host.Authoring.GetJson("schema/plan")).Expect(HttpStatusCode.OK).Json["plan"]!;

    private static Task<Reply> ApplyAsync(AroniaTestHost host, bool allowDestructive = false) =>
        host.Authoring.PostJson("schema/apply", new JsonObject { ["allowDestructive"] = allowDestructive });

    private static async Task<JsonObject> ViewAsync(AroniaTestHost host, string id, string? locale = "en") =>
        (await host.Authoring.GetJson($"entries/{id}{(locale is null ? "" : "?locale=" + locale)}")).Expect(HttpStatusCode.OK).Json.AsObject();

    /// <summary>Makes an author look as it did while its type had no localized fields: one invariant part holding bio.</summary>
    private static async Task WithoutVariantsAsync(AroniaTestHost host, string author, string? bio)
    {
        if (bio is not null)
        {
            await Database.ExecuteAsync(host, "UPDATE aronia.versions SET data = data || jsonb_build_object('bio', $2::text) WHERE entry_id = $1::uuid AND locale = ''", author, bio);
            await Database.ExecuteAsync(host, "UPDATE aronia.drafts SET data = data || jsonb_build_object('bio', $2::text) WHERE entry_id = $1::uuid AND locale = ''", author, bio);
        }
        foreach (var sql in new[]
        {
            "UPDATE aronia.parts SET published_version_id = NULL WHERE entry_id = $1::uuid AND locale <> ''",
            "DELETE FROM aronia.reference_index WHERE from_entry_id = $1::uuid AND from_locale <> ''",
            "DELETE FROM aronia.drafts WHERE entry_id = $1::uuid AND locale <> ''",
            "DELETE FROM aronia.versions WHERE entry_id = $1::uuid AND locale <> ''",
            "DELETE FROM aronia.parts WHERE entry_id = $1::uuid AND locale <> ''",
        })
        {
            await Database.ExecuteAsync(host, sql, author);
        }
    }

    [Fact]
    public async Task Localizing_the_first_localized_field_of_a_type_gives_its_entries_variants_and_keeps_them_live()
    {
        await using var host = await StartAsync();
        var published = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari", "Writer"));
        await WithoutVariantsAsync(host, published, "Writer");
        var drafted = await Entries.CreateAsync(host, Entries.Author("Ola", "Rider"));
        await WithoutVariantsAsync(host, drafted, "Rider");
        await PretendAppliedAsync(host, m => Field(m, "author", "bio")["localized"] = false);

        var step = (await PlanAsync(host))["steps"]!.AsArray().Single(s => (string?)s!["kind"] == "localize" && s["field"] is null)!;
        Assert.Equal("createVariants", (string?)step["actions"]![0]!["kind"]);
        (await ApplyAsync(host)).Expect(HttpStatusCode.OK);

        // The published entry is live in every locale, with its value, and stays live through the next publish.
        var view = await ViewAsync(host, published);
        Assert.Equal("published", (string?)view["sys"]!["status"]);
        Assert.Equal("Writer", (string?)view["fields"]!["bio"]);
        Assert.Contains("en", JsonAssert.Strings(view["sys"]!["locales"]));
        (await host.Authoring.PatchJson($"entries/{published}", new JsonObject { ["set"] = new JsonObject { ["name"] = "Kari N" } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{published}/publish")).Expect(HttpStatusCode.OK);
        Assert.True(await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.published_documents WHERE entry_id = $1::uuid", published) > 0);
        Assert.Equal(1, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.published_documents WHERE entry_id = $1::uuid AND locale = 'en' AND doc -> 'fields' ->> 'bio' = 'Writer' AND doc -> 'fields' ->> 'name' = 'Kari N'", published));

        // A never-published entry gets variant drafts holding its value, and publishes into every locale.
        Assert.Equal("Rider", (string?)(await ViewAsync(host, drafted))["fields"]!["bio"]);
        (await host.Authoring.PostJson($"entries/{drafted}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(1, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.published_documents WHERE entry_id = $1::uuid AND locale = 'en' AND doc -> 'fields' ->> 'bio' = 'Rider'", drafted));
    }

    [Fact]
    public async Task Localizing_keeps_an_unpublished_invariant_draft_value_in_the_variants()
    {
        await using var host = await StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari", "Writer"));
        await Database.ExecuteAsync(host, "UPDATE aronia.versions SET data = data || '{\"bio\":\"Writer\"}' WHERE entry_id = $1::uuid AND locale = ''", author);
        await Database.ExecuteAsync(host, "UPDATE aronia.versions SET data = data - 'bio' WHERE entry_id = $1::uuid AND locale <> ''", author);
        (await host.Authoring.PatchJson($"entries/{author}", new JsonObject { ["set"] = new JsonObject { ["name"] = "Kari N" } })).Expect(HttpStatusCode.OK);
        // An unpublished edit of the (then invariant) bio in the shared draft.
        await Database.ExecuteAsync(host,
            $"UPDATE aronia.drafts SET data = data || '{{\"bio\":\"Draft bio\"}}', changed_fields = {TestDb.Either("array_append(changed_fields, 'bio')", "json_insert(changed_fields, '$[#]', 'bio')")} WHERE entry_id = $1::uuid AND locale = '' AND changeset_id IS NULL",
            author);
        await PretendAppliedAsync(host, m => Field(m, "author", "bio")["localized"] = false);

        (await ApplyAsync(host)).Expect(HttpStatusCode.OK);
        Assert.Equal("Draft bio", (string?)(await ViewAsync(host, author))["fields"]!["bio"]);
        (await host.Authoring.PostJson($"entries/{author}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(1, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.published_documents WHERE entry_id = $1::uuid AND locale = 'en' AND doc -> 'fields' ->> 'bio' = 'Draft bio'", author));
    }

    [Fact]
    public async Task Removing_RenamedFrom_keeps_reading_values_stored_under_the_earlier_key_and_moves_drafts_and_documents()
    {
        await using var host = await StartAsync();
        var home = await Routes.PageAsync(host, "home");
        (await host.Authoring.PatchJson($"entries/{home}", new JsonObject { ["set"] = new JsonObject { ["summary"] = "Draft summary" } })).Expect(HttpStatusCode.OK);
        // A rename publishedOn <- date was applied earlier; nothing was written since, so everything stores 'date'.
        foreach (var (table, column) in new[] { ("versions", "data"), ("drafts", "data") })
        {
            await Database.ExecuteAsync(host,
                $"UPDATE aronia.{table} SET {column} = ({column} - 'publishedOn') || jsonb_build_object('date', {column} -> 'publishedOn') WHERE entry_id = $1::uuid AND {column} ? 'publishedOn'", home);
        }
        await Database.ExecuteAsync(host,
            "UPDATE aronia.published_documents SET doc = jsonb_set(doc, '{fields}', ((doc -> 'fields') - 'publishedOn') || jsonb_build_object('date', doc -> 'fields' -> 'publishedOn')) WHERE entry_id = $1::uuid", home);
        await PretendAppliedAsync(host, m => Field(m, "landingPage", "publishedOn")["renamedFrom"] = new JsonArray("date"));

        var step = (await PlanAsync(host))["steps"]!.AsArray().Single(s => (string?)s!["field"] == "publishedOn")!;
        Assert.False((bool)step["consumerSafe"]!);
        Assert.Contains(step["actions"]!.AsArray(), a => (string?)a!["kind"] == "rewriteDrafts");
        (await ApplyAsync(host)).Expect(HttpStatusCode.OK);

        // The required field is still there: in the authoring view, the Query API (without the alias), drafts and documents.
        Assert.Equal("2027-03-01", (string?)(await ViewAsync(host, home, null))["fields"]!["publishedOn"]);
        var served = (await Routes.ResolveAsync(host, "/")).Expect(HttpStatusCode.OK).Json["entry"]!["fields"]!.AsObject();
        Assert.Equal("2027-03-01", (string?)served["publishedOn"]);
        Assert.False(served.ContainsKey("date"));
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.drafts WHERE entry_id = $1::uuid AND data ? 'date'", home));
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.published_documents WHERE entry_id = $1::uuid AND doc -> 'fields' ? 'date'", home));
        // Publishing validates the required field against the value read through the history.
        (await host.Authoring.PostJson($"entries/{home}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(1, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.versions WHERE entry_id = $1::uuid AND number = 2 AND data ->> 'publishedOn' = '2027-03-01' AND NOT data ? 'date'", home));
        Assert.Contains("\"date\":\"publishedOn\"", await HistoryAsync(host), StringComparison.Ordinal);
    }

    private static async Task<string> HistoryAsync(AroniaTestHost host)
    {
        return (await Database.ScalarTextAsync(host, "SELECT history::text FROM aronia.schema_revisions ORDER BY number DESC LIMIT 1"))!.Replace(" ", "", StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_pruned_field_is_dropped_on_the_next_publish_and_a_field_added_again_under_its_key_starts_empty()
    {
        await using var host = await StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        await Database.ExecuteAsync(host, "UPDATE aronia.versions SET data = data || '{\"legacy\":\"old\"}' WHERE entry_id = $1::uuid AND locale = ''", author);
        await PretendAppliedAsync(host, m =>
        {
            var legacy = TextField("legacy");
            legacy["retired"] = true;
            Type(m, "author")["fields"]!.AsArray().Add(legacy);
        });
        (await ApplyAsync(host, allowDestructive: true)).Expect(HttpStatusCode.OK);

        (await host.Authoring.PatchJson($"entries/{author}", new JsonObject { ["set"] = new JsonObject { ["name"] = "Kari N" } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{author}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.versions WHERE entry_id = $1::uuid AND number = 2 AND data ? 'legacy'", author));
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.published_documents WHERE entry_id = $1::uuid AND doc::text LIKE '%legacy%'", author));
    }

    [Fact]
    public async Task A_field_added_under_a_pruned_key_doesnt_inherit_the_old_values()
    {
        await using var host = await StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        // 'nickname' was pruned at revision 1, but the published version (written before) still holds its old value.
        await Database.ExecuteAsync(host,
            "UPDATE aronia.versions SET data = data || '{\"nickname\":\"Old nick\"}', schema_hash = 'sha256:older' WHERE entry_id = $1::uuid AND locale = ''", author);
        await PretendAppliedAsync(host, m => Type(m, "author")["fields"]!.AsArray().Remove(Field(m, "author", "nickname")),
            """{ "pruned": { "author": { "nickname": 1 } } }""");

        (await ApplyAsync(host)).Expect(HttpStatusCode.OK);
        Assert.Null((string?)(await ViewAsync(host, author))["fields"]!["nickname"]);
        (await host.Authoring.PatchJson($"entries/{author}", new JsonObject { ["set"] = new JsonObject { ["name"] = "Kari N" } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{author}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.published_documents WHERE entry_id = $1::uuid AND doc -> 'fields' ->> 'nickname' = 'Old nick'", author));
    }

    [Fact]
    public async Task Removing_a_plain_object_field_with_stored_values_is_a_destructive_prune_that_drops_them()
    {
        await using var host = await StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Home", author,
            extra: new JsonObject { ["seo"] = new JsonObject { ["title"] = "T", ["noIndex"] = false } }));
        await Database.ExecuteAsync(host, "UPDATE aronia.versions SET data = jsonb_set(data, '{seo,keywords}', '\"k1\"') WHERE entry_id = $1::uuid AND data ? 'seo'", article);
        await PretendAppliedAsync(host, m => Object(m, "SeoMeta")["fields"]!.AsArray().Add(TextField("keywords")));

        var step = (await PlanAsync(host))["steps"]!.AsArray().Single(s => (string?)s!["object"] == "SeoMeta")!;
        Assert.Equal("prune", (string?)step["kind"]);
        Assert.True((bool)step["destructive"]!);
        (await ApplyAsync(host)).Problem((HttpStatusCode)428, "needs_confirmation", "destructiveSteps");
        (await ApplyAsync(host, allowDestructive: true)).Expect(HttpStatusCode.OK);

        Assert.False((await ViewAsync(host, article))["fields"]!["seo"]!.AsObject().ContainsKey("keywords"));
        (await host.Authoring.PatchJson($"entries/{article}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "Home 2" }, ["locale"] = "en" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{article}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.versions WHERE entry_id = $1::uuid AND number = 2 AND data -> 'seo' ? 'keywords'", article));
    }

    [Fact]
    public async Task Removing_a_component_field_with_embedded_values_is_destructive_and_drops_them()
    {
        await using var host = await StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Home", author,
            extra: new JsonObject { ["sections"] = new JsonArray(new JsonObject { ["type"] = "hero", ["fields"] = new JsonObject { ["headline"] = "H" } }) }));
        await Database.ExecuteAsync(host,
            "UPDATE aronia.versions SET data = jsonb_set(data, '{sections,0,fields,subtitle}', '\"Sub\"') WHERE entry_id = $1::uuid AND data ? 'sections'", article);
        await PretendAppliedAsync(host, m => Type(m, "hero")["fields"]!.AsArray().Add(TextField("subtitle")));

        var step = (await PlanAsync(host))["steps"]!.AsArray().Single(s => (string?)s!["kind"] == "prune" && (string?)s["field"] == "subtitle")!;
        Assert.True((bool)step["destructive"]!);
        Assert.Contains(step["actions"]!.AsArray(), a => (string?)a!["kind"] == "rewriteDrafts" && (string?)a["type"] == "article");
        (await ApplyAsync(host)).Problem((HttpStatusCode)428, "needs_confirmation", "destructiveSteps");
        (await ApplyAsync(host, allowDestructive: true)).Expect(HttpStatusCode.OK);

        (await host.Authoring.PatchJson($"entries/{article}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "Home 2" }, ["locale"] = "en" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{article}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.versions WHERE entry_id = $1::uuid AND number = 2 AND data::text LIKE '%subtitle%'", article));
    }

    [Fact]
    public void A_renamed_component_type_reads_embedded_components_stored_under_the_earlier_key()
    {
        var manifest = JsonNode.Parse(TestModel.TestModel.ManifestJson)!.AsObject();
        Type(manifest, "hero")["renamedFrom"] = new JsonArray("spot");
        manifest["hash"] = "sha256:x";
        var schema = ContentSchema.Parse(manifest.ToJsonString());
        var stored = JsonNode.Parse("""[{ "key": "a", "type": "spot", "fields": { "headline": "H" } }]""");

        var read = schema.FindType("article")!.FindField("sections")!.UpgradeValue(stored);

        Assert.Equal("hero", (string?)read![0]!["type"]);
    }

    [Fact]
    public async Task Embedded_components_under_a_renamed_types_earlier_key_stay_readable_after_the_alias_goes()
    {
        await using var host = await StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Home", author,
            extra: new JsonObject { ["sections"] = new JsonArray(new JsonObject { ["type"] = "hero", ["fields"] = new JsonObject { ["headline"] = "H" } }) }));
        (await host.Authoring.PatchJson($"entries/{article}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "Draft" }, ["locale"] = "en" })).Expect(HttpStatusCode.OK);
        // hero was renamed from spot earlier; embedded instances written before still say "spot".
        foreach (var table in new[] { "versions", "drafts" })
        {
            await Database.ExecuteAsync(host,
                $"UPDATE aronia.{table} SET data = jsonb_set(data, '{{sections,0,type}}', '\"spot\"') WHERE entry_id = $1::uuid AND jsonb_array_length(coalesce(data -> 'sections', '[]')) > 0", article);
        }
        await PretendAppliedAsync(host, m => Type(m, "hero")["renamedFrom"] = new JsonArray("spot"));

        (await ApplyAsync(host)).Expect(HttpStatusCode.OK);
        Assert.Equal("hero", (string?)(await ViewAsync(host, article))["fields"]!["sections"]![0]!["type"]);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.drafts WHERE entry_id = $1::uuid AND data::text LIKE '%spot%'", article));
        (await host.Authoring.PostJson($"entries/{article}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(1, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.published_documents WHERE entry_id = $1::uuid AND locale = 'en' AND doc -> 'fields' -> 'sections' -> 0 ->> 'type' = 'hero'", article));
    }

    [Fact]
    public async Task A_type_rename_moves_its_indexes_and_doesnt_report_its_references_as_narrowed()
    {
        await using var host = await StartAsync();
        await Database.ExecuteAsync(host, "UPDATE aronia.entries SET type = 'label' WHERE type = 'tag'");
        await Database.ExecuteAsync(host, "CREATE INDEX \"aronia_f_label_label\" ON aronia.published_documents ((doc -> 'fields' -> 'label')) WHERE type = 'label'");
        await PretendAppliedAsync(host, m =>
        {
            Field(m, "tag", "label")["filterable"] = true;
            var type = Type(m, "tag");
            type["key"] = "label";
            type.Remove("renamedFrom");
            foreach (var field in m["types"]!.AsArray().OfType<JsonObject>().SelectMany(t => t["fields"]!.AsArray().OfType<JsonObject>()))
            {
                if (field["targets"] is JsonArray targets)
                {
                    for (var i = 0; i < targets.Count; i++)
                    {
                        if ((string?)targets[i] == "tag")
                        {
                            targets[i] = "label";
                        }
                    }
                }
            }
        });

        var plan = await PlanAsync(host);
        var rename = plan["steps"]!.AsArray().Single(s => (string?)s!["kind"] == "rename" && s["field"] is null)!;
        Assert.False((bool)rename["consumerSafe"]!);
        Assert.Contains(rename["actions"]!.AsArray(), a => (string?)a!["kind"] == "dropIndex" && (string?)a["index"] == "aronia_f_label_label");
        Assert.DoesNotContain(plan["steps"]!.AsArray(), s => ((string?)s!["description"] ?? "").Contains("stop accepting", StringComparison.Ordinal));
        (await ApplyAsync(host)).Expect(HttpStatusCode.OK);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM pg_indexes WHERE schemaname = 'aronia' AND indexname LIKE 'aronia_f_label_%'"));
    }

    [Fact]
    public async Task A_missing_field_index_is_planned_and_recreated_while_the_schema_is_up_to_date()
    {
        await using var host = await StartAsync();
        await Database.ExecuteAsync(host, "DROP INDEX aronia.\"aronia_f_article_publishedOn\"");

        var plan = (await host.Authoring.GetJson("schema/plan")).Expect(HttpStatusCode.OK).Json;
        Assert.False((bool)plan["upToDate"]!);
        Assert.Contains(plan["plan"]!["steps"]!.AsArray(), s => (string?)s!["kind"] == "index" && (string?)s["field"] == "publishedOn");
        (await ApplyAsync(host)).Expect(HttpStatusCode.OK);
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM pg_indexes WHERE schemaname = 'aronia' AND indexname = 'aronia_f_article_publishedOn'"));
        Assert.True((bool)(await host.Authoring.GetJson("schema/plan")).Json["upToDate"]!);
    }

    [Fact]
    public async Task Making_a_field_unique_lists_the_published_entries_that_share_a_value()
    {
        await using var host = await StartAsync();
        var first = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var second = await Entries.CreateAndPublishAsync(host, Entries.Author("Ola"));
        await Entries.CreateAndPublishAsync(host, Entries.Author("Per"));
        // Published while 'name' wasn't unique.
        await Database.ExecuteAsync(host, "UPDATE aronia.published_documents SET doc = jsonb_set(doc, '{fields,name}', '\"Kari\"') WHERE entry_id = $1::uuid", second);
        await PretendAppliedAsync(host, m => Field(m, "author", "name")["constraints"]!.AsObject().Remove("unique"));

        var step = (await PlanAsync(host))["steps"]!.AsArray().Single(s => (string?)s!["field"] == "name" && (string?)s["type"] == "author")!;
        Assert.Equal(2, (int)step["affectedCount"]!);
        Assert.Equal(new[] { first, second }.Order(StringComparer.Ordinal), JsonAssert.Strings(step["affected"]).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_content_migration_backfills_a_required_field_published_content_lacks_and_reports_entries_it_cant_read()
    {
        await using var host = await StartAsync();
        var nameless = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var broken = await Entries.CreateAndPublishAsync(host, Entries.Author("Ola"));
        // Published before 'name' was required (it has none), and a value the type can't hold at all.
        await Database.ExecuteAsync(host, "UPDATE aronia.versions SET data = data - 'name' WHERE entry_id = $1::uuid", nameless);
        await Database.ExecuteAsync(host, "UPDATE aronia.versions SET data = data || '{\"portrait\":\"not-a-reference\"}' WHERE entry_id = $1::uuid AND locale = ''", broken);

        var run = (await host.Authoring.PostJson("migrations/2027-04-backfill-author-names/run", new JsonObject { ["publish"] = true })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(nameless, (string?)Assert.Single(run["steps"]!.AsArray())!["entry"]);
        Assert.True((bool)run["published"]!);
        Assert.Equal("Unknown author", (string?)(await ViewAsync(host, nameless))["fields"]!["name"]);
        var skipped = Assert.Single(run["skipped"]!.AsArray())!;
        Assert.Equal(broken, (string?)skipped["entry"]);
        Assert.False(string.IsNullOrEmpty((string?)skipped["reason"]));
    }

    [Fact]
    public async Task A_renamed_field_of_a_plain_object_is_served_under_its_earlier_key_too()
    {
        await using var host = await StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Home", author, extra: new JsonObject { ["seo"] = new JsonObject { ["title"] = "T" } }));

        var seo = (await Routes.ResolveAsync(host, "/en", "docs")).Expect(HttpStatusCode.OK).Json["entry"]!["fields"]!["seo"]!;
        Assert.Equal("T", (string?)seo["title"]);
        Assert.Equal("T", (string?)seo["metaTitle"]);
    }

    [Fact]
    public async Task A_variant_added_after_a_field_was_localized_starts_from_the_invariant_value()
    {
        await using var host = await StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Home", author, extra: new JsonObject { ["summary"] = "Shared summary" }));
        // Before: summary was invariant, so its value lived in the invariant part.
        await Database.ExecuteAsync(host, "UPDATE aronia.versions SET data = data || '{\"summary\":\"Shared summary\"}' WHERE entry_id = $1::uuid AND locale = ''", article);
        await Database.ExecuteAsync(host, "UPDATE aronia.versions SET data = data - 'summary' WHERE entry_id = $1::uuid AND locale <> ''", article);
        await PretendAppliedAsync(host, m => Field(m, "article", "summary")["localized"] = false);
        (await ApplyAsync(host)).Expect(HttpStatusCode.OK);

        var added = (await host.Authoring.PostJson($"entries/{article}/locales", new JsonObject { ["locale"] = "nb" })).Expect(HttpStatusCode.Created).Json;
        Assert.Equal("Shared summary", (string?)added["entry"]!["fields"]!["summary"]);
    }
}
