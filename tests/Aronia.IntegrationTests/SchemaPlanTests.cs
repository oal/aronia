using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Hosting;
using Aronia.Operations.Schema;
using Aronia.Schema;
using Aronia.TestStorage;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>
/// Schema plans step by step (docs/spec/04-schema.md#schema-migrations): each test makes the database believe it applied
/// an older manifest (the test model's, edited), with content stored the way that manifest stored it, then plans and
/// applies the step to the code's manifest.
/// </summary>
public sealed class SchemaPlanTests
{
    internal static Task<AroniaTestHost> StartAsync(ISchemaPolicy? policy = null) =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
        {
            cms.AddSite<MainSite>().AddSite<DocsSite>();
            if (policy is not null)
            {
                cms.Services.AddSingleton(policy);
            }
        });

    /// <summary>The test model's manifest, edited into the one the database pretends to have applied.</summary>
    internal static async Task PretendAppliedAsync(AroniaTestHost host, Action<JsonObject> edit)
    {
        var manifest = JsonNode.Parse(TestModel.TestModel.ManifestJson)!.AsObject();
        edit(manifest);
        manifest["hash"] = "sha256:older";
        ContentSchema.Parse(manifest.ToJsonString());
        await Database.ExecuteAsync(host, "UPDATE aronia.schema_revisions SET hash = 'sha256:older', manifest = $1::jsonb", manifest.ToJsonString());
    }

    internal static JsonObject Type(JsonObject manifest, string key) => (JsonObject)manifest["types"]!.AsArray().Single(t => (string?)t!["key"] == key)!;

    private static JsonObject Field(JsonObject manifest, string type, string key) =>
        (JsonObject)Type(manifest, type)["fields"]!.AsArray().Single(f => (string?)f!["key"] == key)!;

    /// <summary>Stores a field's values under another key in every version, draft and document of a type (as an older manifest wrote them).</summary>
    private static async Task MoveStoredKeyAsync(AroniaTestHost host, string type, string from, string to)
    {
        await Database.ExecuteAsync(host,
            "UPDATE aronia.versions v SET data = (v.data - $2) || jsonb_build_object($3::text, v.data -> $2) FROM aronia.entries e WHERE e.id = v.entry_id AND e.type = $1 AND v.data ? $2",
            type, from, to);
        await Database.ExecuteAsync(host,
            "UPDATE aronia.drafts d SET data = (d.data - $2) || jsonb_build_object($3::text, d.data -> $2) FROM aronia.entries e WHERE e.id = d.entry_id AND e.type = $1 AND d.data ? $2",
            type, from, to);
        await Database.ExecuteAsync(host,
            "UPDATE aronia.published_documents SET doc = jsonb_set(doc, '{fields}', ((doc -> 'fields') - $2) || jsonb_build_object($3::text, doc -> 'fields' -> $2)) WHERE type = $1",
            type, from, to);
    }

    private static async Task<JsonNode> PlanAsync(AroniaTestHost host) => (await host.Authoring.GetJson("schema/plan")).Expect(HttpStatusCode.OK).Json["plan"]!;

    private static JsonNode Step(JsonNode plan, string kind, string? field = null) =>
        plan["steps"]!.AsArray().Single(s => (string?)s!["kind"] == kind && (field is null || (string?)s["field"] == field))!;

    internal static async Task<JsonNode> ApplyAsync(AroniaTestHost host, bool allowDestructive = false) =>
        (await host.Authoring.PostJson("schema/apply", new JsonObject { ["allowDestructive"] = allowDestructive })).Expect(HttpStatusCode.OK).Json;

    [Fact]
    public async Task A_renamed_field_is_read_through_its_earlier_key_and_served_under_it_as_a_deprecated_alias()
    {
        await using var host = await StartAsync();
        var home = await Routes.PageAsync(host, "home");
        await MoveStoredKeyAsync(host, "landingPage", "heading", "title");
        await PretendAppliedAsync(host, m =>
        {
            var heading = Field(m, "landingPage", "heading");
            heading["key"] = "title";
            heading.Remove("renamedFrom");
            Type(m, "landingPage")["titleField"] = "title";
        });

        var step = Step(await PlanAsync(host), "rename", "heading");
        Assert.Equal("title", (string?)step["from"]);
        Assert.True((bool)step["consumerSafe"]!);
        Assert.True((bool)step["expandCompatible"]!);
        Assert.Contains(step["actions"]!.AsArray(), a => (string?)a!["kind"] == "rebuildDocuments" && (string?)a["type"] == "landingPage");
        await ApplyAsync(host);

        var fields = (await Routes.ResolveAsync(host, "/")).Expect(HttpStatusCode.OK).Json["entry"]!["fields"]!;
        Assert.Equal("Heading home", (string?)fields["heading"]);
        Assert.Equal("Heading home", (string?)fields["title"]);
        // The documents are projected again under the current key, which filters, sorts and the field's index read
        // (DocumentSql): a document published before the rename isn't missed.
        Assert.Equal(1, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.published_documents WHERE entry_id = $1::uuid AND doc -> 'fields' ->> 'heading' = 'Heading home' AND NOT doc -> 'fields' ? 'title'", home));
        Assert.Equal(0, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.draft_documents WHERE entry_id = $1::uuid AND doc -> 'fields' ? 'title'", home));

        // Input may still name the earlier key; the value is written under the current one.
        (await host.Authoring.PatchJson($"entries/{home}", new JsonObject { ["set"] = new JsonObject { ["title"] = "Welcome home" } })).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(host, home);
        fields = (await Routes.ResolveAsync(host, "/")).Json["entry"]!["fields"]!;
        Assert.Equal("Welcome home", (string?)fields["heading"]);
        Assert.Equal("Welcome home", (string?)fields["title"]);
        Assert.Equal(0, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.versions WHERE entry_id = $1::uuid AND number = 2 AND data ? 'title'", home));
    }

    [Fact]
    public async Task A_renamed_enum_member_is_found_under_its_new_key_in_documents_published_before_the_rename()
    {
        await using var host = await StartAsync();
        var home = await Routes.PageAsync(host, "home");
        async Task<string> PublishedAsync(string slug, int minutes) => await Entries.CreateAndPublishAsync(host, Entries.LandingPage(slug, slug, site: "main", parent: home,
            extra: new JsonObject { ["status"] = "published", ["history"] = new JsonArray("draft", "published"), ["readingMinutes"] = minutes }));
        var before = await PublishedAsync("before", 1);
        var drafted = await PublishedAsync("drafted", 2);
        var after = await PublishedAsync("after", 3);
        var changeset = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, drafted, changeset, new JsonObject { ["summary"] = "Drafted" })).Expect(HttpStatusCode.OK);
        // Two pages as they were stored before 'live' became 'published'.
        foreach (var page in new[] { before, drafted })
        {
            foreach (var table in new[] { "versions", "drafts" })
            {
                await Database.ExecuteAsync(host,
                    $"UPDATE aronia.{table} SET data = jsonb_set(jsonb_set(data, '{{status}}', '\"live\"'), '{{history}}', '[\"draft\", \"live\"]') WHERE entry_id = $1::uuid", page);
            }
            foreach (var table in new[] { "published_documents", "draft_documents" })
            {
                await Database.ExecuteAsync(host,
                    $"UPDATE aronia.{table} SET doc = jsonb_set(jsonb_set(doc, '{{fields,status}}', '\"live\"'), '{{fields,history}}', '[\"draft\", \"live\"]') WHERE entry_id = $1::uuid", page);
            }
        }
        await PretendAppliedAsync(host, m =>
        {
            var status = (JsonObject)m["enums"]!.AsArray().Single(e => (string?)e!["name"] == "PageStatus")!;
            status["values"] = new JsonArray("draft", "inReview", "live");
            status.Remove("renamedFrom");
        });

        var plan = await PlanAsync(host);
        var step = Step(plan, "rename", "status");
        Assert.Equal("live", (string?)step["from"]);
        // There is no alias for a member: a front end that compares or filters on 'live' must move, and an older host doesn't know 'published'.
        Assert.False((bool)step["consumerSafe"]!);
        Assert.False((bool)step["expandCompatible"]!);
        Assert.True((bool)plan["canApply"]!);
        // The list of the same enum is renamed too; the type's documents are projected again once.
        Assert.Equal("live", (string?)Step(plan, "rename", "history")["from"]);
        Assert.Equal("landingPage", (string?)Assert.Single(plan["steps"]!.AsArray().SelectMany(s => s!["actions"]!.AsArray()), a => (string?)a!["kind"] == "rebuildDocuments")!["type"]);
        await ApplyAsync(host);

        const string Pages = "site=main&type=landingPage";
        static List<string> Ids(JsonObject list) => [.. list["items"]!.AsArray().Select(i => (string)i!["id"]!)];
        var token = await PreviewTests.PreviewTokenAsync(host, "main", shared: false, changeset);
        foreach (var reader in new[] { null, PreviewTests.With(token) })
        {
            async Task<JsonObject> GetAsync(string path) => (await host.Query.GetJson(path, reader)).Expect(HttpStatusCode.OK).Json;
            var found = await GetAsync($"entries?{Pages}&where[status]=published&sort=readingMinutes&count=exact");
            Assert.Equal([before, drafted, after], Ids(found));
            Assert.Equal(3, (int)found["total"]!);
            Assert.All(found["items"]!.AsArray(), i => Assert.Equal("published", (string?)i!["fields"]!["status"]));
            // One value to sort by, so the second sort field decides.
            Assert.Equal([home, after, drafted, before], Ids(await GetAsync($"entries?{Pages}&sort=status,-readingMinutes")));
            Assert.Equal("""[{"value":"published","count":3},{"value":"draft","count":1}]""", (await GetAsync($"entries/counts?{Pages}&by=status"))["items"]!.ToJsonString());
        }

        foreach (var table in new[] { "published_documents", "draft_documents" })
        {
            Assert.Equal(0, await Database.ScalarAsync(host, $"SELECT count(*) FROM aronia.{table} WHERE CAST(doc -> 'fields' AS text) LIKE '%\"live\"%'"));
        }
        // Answers cached before the apply are purged: the pages, and the type's listings and counts, which name no page.
        foreach (var tag in new[] { $"e:{before}", "l:main:landingPage:en" })
        {
            Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events WHERE type = 'schema.applied' AND $1 = ANY(cache_tags)", tag));
        }
        // Versions are never rewritten: the published one reads through the key history.
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.versions WHERE entry_id = $1::uuid AND data ->> 'status' = 'live'", before));
    }

    [Fact]
    public async Task A_retired_field_is_served_read_only_and_pruning_it_needs_an_approval()
    {
        await using var host = await StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        await Database.ExecuteAsync(host, "UPDATE aronia.versions SET data = data || '{\"nickname\":\"KK\"}' WHERE entry_id = $1::uuid AND locale = ''", author);
        await PretendAppliedAsync(host, m => Field(m, "author", "nickname").Remove("retired"));

        var retire = Step(await PlanAsync(host), "retire", "nickname");
        Assert.True((bool)retire["consumerSafe"]!);
        Assert.False((bool)retire["destructive"]!);
        await ApplyAsync(host);

        Assert.Equal("KK", (string?)(await host.Authoring.GetJson($"entries/{author}")).Expect(HttpStatusCode.OK).Json["fields"]!["nickname"]);
        (await host.Authoring.PatchJson($"entries/{author}", new JsonObject { ["set"] = new JsonObject { ["nickname"] = "K" } }))
            .Problem(HttpStatusCode.BadRequest, "usage", "readOnlyField");
        // Writing back what was read is fine.
        (await host.Authoring.PatchJson($"entries/{author}", new JsonObject { ["set"] = new JsonObject { ["nickname"] = "KK", ["name"] = "Kari N" } })).Expect(HttpStatusCode.OK);

        // Later the property is removed: the plan prunes it, which removes data.
        await PretendAppliedAsync(host, m => Type(m, "author")["fields"]!.AsArray().Add(JsonNode.Parse(
            """{ "key": "legacy", "kind": "text", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false, "retired": true }""")));
        await Database.ExecuteAsync(host, "UPDATE aronia.drafts SET data = data || '{\"legacy\":\"old\"}' WHERE entry_id = $1::uuid AND locale = ''", author);
        var prune = Step(await PlanAsync(host), "prune", "legacy");
        Assert.True((bool)prune["destructive"]!);
        Assert.False((bool)prune["consumerSafe"]!);
        (await host.Authoring.PostJson("schema/apply", new JsonObject())).Problem((HttpStatusCode)428, "needs_confirmation", "destructiveSteps");

        await ApplyAsync(host, allowDestructive: true);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.drafts WHERE entry_id = $1::uuid AND data ? 'legacy'", author));
        Assert.True((await PlanAsync(host))["steps"]!.AsArray().Count == 0);
    }

    [Fact]
    public async Task A_retired_list_of_objects_is_served_read_only()
    {
        await using var host = await StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        await Database.ExecuteAsync(host,
            """UPDATE aronia.versions SET data = data || '{"links":[{"key":"blog","fields":{"label":"Blog","target":{"kind":"external","href":"https://example.com/blog"}}}]}' WHERE entry_id = $1::uuid AND locale = ''""",
            author);
        await PretendAppliedAsync(host, m => Field(m, "author", "links").Remove("retired"));

        var retire = Step(await PlanAsync(host), "retire", "links");
        Assert.True((bool)retire["consumerSafe"]!);
        Assert.False((bool)retire["destructive"]!);
        await ApplyAsync(host);

        var read = (await host.Authoring.GetJson($"entries/{author}")).Expect(HttpStatusCode.OK).Json["fields"]!["links"]!;
        Assert.Equal("Blog", (string?)read[0]!["fields"]!["label"]);
        var changed = read.DeepClone();
        changed[0]!["fields"]!["label"] = "Journal";
        (await host.Authoring.PatchJson($"entries/{author}", new JsonObject { ["set"] = new JsonObject { ["links"] = changed } }))
            .Problem(HttpStatusCode.BadRequest, "usage", "readOnlyField");
        (await host.Authoring.PatchJson($"entries/{author}", new JsonObject { ["set"] = new JsonObject { ["links"] = new JsonArray() } }))
            .Problem(HttpStatusCode.BadRequest, "usage", "readOnlyField");
        // Writing back what was read is fine.
        (await host.Authoring.PatchJson($"entries/{author}", new JsonObject { ["set"] = new JsonObject { ["links"] = read.DeepClone(), ["name"] = "Kari N" } }))
            .Expect(HttpStatusCode.OK);

        // Still served (marked deprecated in GraphQL), after publishing the edit too.
        await Routes.PublishAsync(host, author);
        var served = (await host.Query.GetJson($"entries/{author}?site=main")).Expect(HttpStatusCode.OK).Json["fields"]!;
        Assert.Equal("Kari N", (string?)served["name"]);
        Assert.Equal("blog", (string?)served["links"]![0]!["key"]);
        Assert.Equal("Blog", (string?)served["links"]![0]!["fields"]!["label"]);
    }

    [Fact]
    public async Task A_removed_field_with_no_stored_values_is_pruned_without_asking()
    {
        await using var host = await StartAsync();
        await PretendAppliedAsync(host, m => Type(m, "author")["fields"]!.AsArray().Add(JsonNode.Parse(
            """{ "key": "legacy", "kind": "text", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false }""")));
        var prune = Step(await PlanAsync(host), "prune", "legacy");
        Assert.False((bool)prune["destructive"]!);
        await ApplyAsync(host);
    }

    /// <summary>A person approves the plan: the local developer in a session on the host's pages that stepped up just now (what the approval page does).</summary>
    private static async Task ApproveAsPersonAsync(AroniaTestHost host, string planHash) =>
        await host.Executor.ExecuteAsync(new ApproveSchemaPlan { PlanHash = planHash },
            new Operations.ExecutionOptions(await SteppedUpPersonAsync(host)), TestContext.Current.CancellationToken);

    /// <summary>The local developer in a session that stepped up just now, who may approve.</summary>
    internal static async Task<Operations.Actor> SteppedUpPersonAsync(AroniaTestHost host)
    {
        var now = host.Clock.GetUtcNow();
        var session = Guid.CreateVersion7(now);
        await Database.ExecuteAsync(host, "INSERT INTO aronia.users (id, name, created_at) VALUES ('local-developer', 'Local developer', $1) ON CONFLICT DO NOTHING", now);
        await Database.ExecuteAsync(host, """
            INSERT INTO aronia.user_sessions (id, user_id, secret_hash, method, authenticated_at, created_at, expires_at, stepped_up_at, step_up_method)
            VALUES ($1, 'local-developer', $2, 'passkey', $3, $3, $4, $3, 'passkey')
            """, session, System.Security.Cryptography.RandomNumberGenerator.GetBytes(32), now, now.AddHours(1));
        return Operations.Actor.LocalDeveloper("aronia-admin") with { SessionId = session };
    }

    private static Task PretendLegacyFieldsAsync(AroniaTestHost host, params string[] fields) =>
        PretendAppliedAsync(host, m =>
        {
            foreach (var field in fields)
            {
                Type(m, "author")["fields"]!.AsArray().Add(JsonNode.Parse(
                    $$"""{ "key": "{{field}}", "kind": "text", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false, "retired": true }"""));
            }
        });

    [Fact]
    public async Task Outside_development_destructive_steps_apply_only_as_a_plan_a_person_approved()
    {
        await using var host = await StartAsync(new SchemaPolicy(development: false));
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        await Database.ExecuteAsync(host, "UPDATE aronia.versions SET data = data || '{\"legacy\":\"old\"}' WHERE entry_id = $1::uuid", author);
        await PretendLegacyFieldsAsync(host, "legacy");

        // Startup never guesses: the plan waits for an approved apply, and writes are refused until then.
        await host.Services.GetRequiredService<AroniaInitializer>().InitializeAsync(CancellationToken.None);
        (await host.Authoring.PostJson("schema/apply", new JsonObject())).Problem((HttpStatusCode)428, "needs_confirmation", "destructiveSteps");
        var refused = (await host.Authoring.PostJson("schema/apply", new JsonObject { ["allowDestructive"] = true })).Problem(HttpStatusCode.Forbidden, "refused", "approvalRequired");
        Assert.Contains("author.legacy", (string?)refused["detail"], StringComparison.Ordinal);
        var planHash = (string)refused["planHash"]!;
        var plan = (await host.Authoring.GetJson("schema/plan")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(planHash, (string?)plan["planHash"]);
        Assert.False((bool)plan["approved"]!);

        // A token can't approve it; a person who stepped up in a session on the host's pages can.
        (await host.Authoring.PostJson("schema/plan/approve", new JsonObject { ["planHash"] = planHash })).Problem(HttpStatusCode.Forbidden, "refused", "personRequired");
        await ApproveAsPersonAsync(host, planHash);
        Assert.True((bool)(await host.Authoring.GetJson("schema/plan")).Json["approved"]!);

        // Naming another plan is refused; the approved one applies.
        (await host.Authoring.PostJson("schema/apply", new JsonObject { ["allowDestructive"] = true, ["plan"] = "sha256:other" })).Problem(HttpStatusCode.Conflict, "conflict", "approvalStale");
        (await host.Authoring.PostJson("schema/apply", new JsonObject { ["allowDestructive"] = true, ["plan"] = planHash })).Expect(HttpStatusCode.OK);
        Assert.True((bool)(await host.Authoring.GetJson("schema/plan")).Json["upToDate"]!);
    }

    [Fact]
    public async Task An_approved_plan_goes_stale_when_the_plan_changes()
    {
        await using var host = await StartAsync(new SchemaPolicy(development: false));
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        await Database.ExecuteAsync(host, "UPDATE aronia.versions SET data = data || '{\"legacy\":\"old\"}' WHERE entry_id = $1::uuid", author);
        await PretendLegacyFieldsAsync(host, "legacy");
        var planHash = (string)(await host.Authoring.GetJson("schema/plan")).Expect(HttpStatusCode.OK).Json["planHash"]!;
        await ApproveAsPersonAsync(host, planHash);

        // The applied schema had another retired field too: the plan is another one now, and the approval doesn't cover it.
        await PretendLegacyFieldsAsync(host, "legacy", "older");
        Assert.NotEqual(planHash, (string?)(await host.Authoring.GetJson("schema/plan")).Json["planHash"]);
        (await host.Authoring.PostJson("schema/apply", new JsonObject { ["allowDestructive"] = true })).Problem(HttpStatusCode.Conflict, "conflict", "approvalStale");
    }

    [Fact]
    public async Task In_development_a_destructive_plan_waits_for_an_explicit_apply_instead_of_stopping_startup()
    {
        await using var host = await StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        await Database.ExecuteAsync(host, "UPDATE aronia.versions SET data = data || '{\"legacy\":\"old\"}' WHERE entry_id = $1::uuid", author);
        await PretendAppliedAsync(host, m => Type(m, "author")["fields"]!.AsArray().Add(JsonNode.Parse(
            """{ "key": "legacy", "kind": "text", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false }""")));

        // Startup doesn't stop: the plan waits for an explicit apply, which needs a running host.
        await host.Services.GetRequiredService<AroniaInitializer>().InitializeAsync(CancellationToken.None);
        Assert.False((bool)(await host.Authoring.GetJson("schema/plan")).Json["upToDate"]!);

        await ApplyAsync(host, allowDestructive: true);
        Assert.True((bool)(await host.Authoring.GetJson("schema/plan")).Json["upToDate"]!);
    }

    [Fact]
    public async Task A_localized_field_reads_the_invariant_value_until_a_variant_sets_its_own()
    {
        await using var host = await StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari", "Writer"));
        // Before the field was localized its value lived in the invariant part.
        await Database.ExecuteAsync(host, "UPDATE aronia.versions SET data = data || '{\"bio\":\"Writer\"}' WHERE entry_id = $1::uuid AND locale = ''", author);
        await Database.ExecuteAsync(host, "UPDATE aronia.versions SET data = data - 'bio' WHERE entry_id = $1::uuid AND locale <> ''", author);
        await PretendAppliedAsync(host, m => Field(m, "author", "bio")["localized"] = false);

        var localize = Step(await PlanAsync(host), "localize", "bio");
        Assert.True((bool)localize["consumerSafe"]!);
        await ApplyAsync(host);

        Assert.Equal("Writer", (string?)(await host.Authoring.GetJson($"entries/{author}?locale=en")).Json["fields"]!["bio"]);
        // Publishing the invariant part keeps the value the variants fall back to.
        (await host.Authoring.PatchJson($"entries/{author}", new JsonObject { ["set"] = new JsonObject { ["name"] = "Kari N" } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{author}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal("Writer", (string?)(await host.Authoring.GetJson($"entries/{author}?locale=en")).Json["fields"]!["bio"]);

        (await host.Authoring.PatchJson($"entries/{author}", new JsonObject { ["set"] = new JsonObject { ["bio"] = "Author" }, ["locale"] = "en" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{author}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal("Author", (string?)(await host.Authoring.GetJson($"entries/{author}?locale=en")).Json["fields"]!["bio"]);
    }

    [Fact]
    public async Task Filterable_and_sortable_fields_get_expression_indexes_named_after_the_field()
    {
        await using var host = await StartAsync();
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM pg_indexes WHERE schemaname = 'aronia' AND indexname = 'aronia_f_article_publishedOn'"));
        await Database.ExecuteAsync(host, "DROP INDEX aronia.\"aronia_f_article_publishedOn\"; DROP INDEX aronia.\"aronia_f_article_tags\"");
        await Database.ExecuteAsync(host, "CREATE INDEX \"aronia_f_author_name\" ON aronia.published_documents ((doc -> 'fields' -> 'name')) WHERE type = 'author'");
        await PretendAppliedAsync(host, m =>
        {
            Field(m, "article", "publishedOn").Remove("filterable");
            Field(m, "article", "publishedOn").Remove("sortable");
            Field(m, "article", "tags").Remove("filterable");
            Field(m, "author", "name")["filterable"] = true;
        });

        var plan = await PlanAsync(host);
        Assert.True((bool)Step(plan, "index", "publishedOn")["consumerSafe"]!);
        Assert.False((bool)Step(plan, "index", "name")["consumerSafe"]!);
        await ApplyAsync(host);

        Assert.Equal(1, await Database.ScalarAsync(host, TestDb.Either(
            "SELECT count(*) FROM pg_indexes WHERE schemaname = 'aronia' AND indexname = 'aronia_f_article_publishedOn' AND indexdef LIKE '%btree (site_id, locale, %publishedOn%'",
            "SELECT count(*) FROM sqlite_master WHERE type = 'index' AND name = 'aronia_f_article_publishedOn' AND sql LIKE '%(site_id, locale, %publishedOn%'")));
        // SQLite has no index on what a list holds; the type's index on site and locale keeps the plan's step done.
        Assert.Equal(1, await Database.ScalarAsync(host, TestDb.Either(
            "SELECT count(*) FROM pg_indexes WHERE schemaname = 'aronia' AND indexname = 'aronia_f_article_tags' AND indexdef LIKE '%USING gin%'",
            "SELECT count(*) FROM sqlite_master WHERE type = 'index' AND name = 'aronia_f_article_tags'")));
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM pg_indexes WHERE schemaname = 'aronia' AND indexname = 'aronia_f_author_name'"));
    }

    [Fact]
    public async Task A_route_pattern_change_recomputes_the_types_routes_and_keeps_the_old_paths_as_redirects()
    {
        await using var host = await StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var news = await Routes.PageAsync(host, "news", root);
        await Routes.SettingsAsync(host, news);
        var story = await Entries.CreateAndPublishAsync(host, Routes.Story("hello"));
        var bikes = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "category", ["fields"] = new JsonObject { ["name"] = "Bikes", ["slug"] = "bikes" } });
        var product = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "product", ["site"] = "main", ["fields"] = new JsonObject { ["slug"] = "roadster", ["name"] = "Roadster", ["category"] = bikes },
        });
        // Under the older patterns stories had no year and products lived under /shop.
        await Database.ExecuteAsync(host, "UPDATE aronia.routes SET path = 'hello' WHERE entry_id = $1::uuid AND kind = 'canonical'", story);
        await Database.ExecuteAsync(host, "UPDATE aronia.routes SET path = '/shop/bikes' WHERE kind = 'anchor' AND anchor_entry_id = $1::uuid", bikes);
        Assert.Equal(story, await Routes.EntryAtAsync(host, "/news/hello"));
        await PretendAppliedAsync(host, m =>
        {
            Type(m, "story")["route"]!["tokens"] = new JsonArray("mount:settings:newsPage", "slug");
            Type(m, "product")["route"]!["tokens"] = new JsonArray("literal:shop", "ref:category:slug", "slug");
        });

        var plan = await PlanAsync(host);
        Assert.True((bool)plan["steps"]!.AsArray().First(s => (string?)s!["kind"] == "route" && (string?)s["type"] == "story")!["consumerSafe"]!);
        var applied = await ApplyAsync(host);

        Assert.Equal(story, await Routes.EntryAtAsync(host, "/news/2027/hello"));
        Assert.Equal(("/news/2027/hello", 301), await Routes.RedirectAsync(host, "/news/hello"));
        Assert.Equal(product, await Routes.EntryAtAsync(host, "/products/bikes/roadster"));
        Assert.Equal(("/products/bikes/roadster", 301), await Routes.RedirectAsync(host, "/shop/bikes/roadster"));
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events WHERE type = 'entry.moved' AND entry_id = $1::uuid", story));
        Assert.Equal(1, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.events WHERE type = 'schema.applied' AND (payload ->> 'revision')::int = $1 AND cardinality(cache_tags) > 0", (int)applied["revision"]!));
    }

    [Fact]
    public async Task Tightening_a_constraint_or_requiring_a_field_reports_the_published_entries_it_affects()
    {
        await using var host = await StartAsync();
        var long1 = await Routes.PageAsync(host, "home");
        await Routes.PageAsync(host, "short", long1);
        await Database.ExecuteAsync(host, "UPDATE aronia.versions SET data = jsonb_set(data, '{heading}', to_jsonb(repeat('x', 100))) WHERE entry_id = $1::uuid", long1);
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        await Database.ExecuteAsync(host, "UPDATE aronia.versions SET data = jsonb_set(data, '{name}', 'null') WHERE entry_id = $1::uuid", author);
        await PretendAppliedAsync(host, m =>
        {
            Field(m, "landingPage", "heading")["constraints"] = new JsonObject { ["maxLength"] = 200 };
            Field(m, "author", "name")["required"] = false;
            Field(m, "author", "name")["nullable"] = true;
        });

        var plan = await PlanAsync(host);
        var tightened = Step(plan, "alterField", "heading");
        Assert.Equal(1, (int)tightened["affectedCount"]!);
        Assert.Equal(long1, (string?)tightened["affected"]![0]);
        var require = Step(plan, "require", "name");
        Assert.False((bool)require["consumerSafe"]!);
        Assert.Equal(author, (string?)require["affected"]![0]);
        // Reported, not refused: the values stay until they are published again.
        await ApplyAsync(host);
    }

    [Fact]
    public async Task Making_a_type_a_singleton_is_refused_while_a_site_has_several()
    {
        await using var host = await StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var first = await Routes.SettingsAsync(host, root);
        var second = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "settings", ["site"] = "docs", ["fields"] = new JsonObject() });
        await Database.ExecuteAsync(host, "UPDATE aronia.entries SET singleton_key = NULL WHERE type = 'settings'");
        await Database.ExecuteAsync(host, "UPDATE aronia.entries SET site_id = 'main' WHERE id = $1::uuid", second);
        await PretendAppliedAsync(host, m => Type(m, "settings").Remove("singleton"));

        var step = Step(await PlanAsync(host), "alterType", null);
        Assert.False((bool)step["supported"]!);
        Assert.Equal(2, (int)step["affectedCount"]!);
        (await host.Authoring.PostJson("schema/apply", new JsonObject())).Problem(HttpStatusCode.BadRequest, "usage", "notSupported");

        await Database.ExecuteAsync(host, "UPDATE aronia.entries SET site_id = 'docs' WHERE id = $1::uuid", second);
        await ApplyAsync(host);
        Assert.Equal(first, (string?)(await host.Authoring.GetJson("singletons/settings?site=main")).Expect(HttpStatusCode.OK).Json["id"]);
    }

    [Fact]
    public async Task A_renamed_type_moves_its_entries_to_the_new_key_and_accepts_the_old_one()
    {
        await using var host = await StartAsync();
        var tag = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "tag", ["fields"] = new JsonObject { ["label"] = "Bikes" } });
        await Database.ExecuteAsync(host, "UPDATE aronia.entries SET type = 'label' WHERE type = 'tag'");
        await Database.ExecuteAsync(host, "UPDATE aronia.published_documents SET type = 'label', doc = jsonb_set(doc, '{type}', '\"label\"') WHERE type = 'tag'");
        await PretendAppliedAsync(host, m =>
        {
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

        var step = Step(await PlanAsync(host), "rename", null);
        Assert.Equal("label", (string?)step["from"]);
        await ApplyAsync(host);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries WHERE type = 'label'"));
        Assert.Equal("tag", (string?)(await host.Authoring.GetJson($"entries/{tag}")).Expect(HttpStatusCode.OK).Json["type"]);
        var created = (await host.Authoring.PostJson("entries", new JsonObject { ["type"] = "label", ["fields"] = new JsonObject { ["label"] = "Cars" } })).Expect(HttpStatusCode.Created);
        Assert.Equal("tag", (string?)created.Json["entry"]!["type"]);
    }

    [Fact]
    public async Task Kind_changes_and_unlocalizing_need_a_content_migration()
    {
        await using var host = await StartAsync();
        await PretendAppliedAsync(host, m =>
        {
            Field(m, "author", "name")["kind"] = "slug";
            Field(m, "article", "publishedOn")["localized"] = true;
        });
        var plan = await PlanAsync(host);
        Assert.Equal(1, plan["steps"]!.AsArray().Count(s => (string?)s!["kind"] == "unsupported" && (string?)s["field"] == "name"));
        Assert.Equal(1, plan["steps"]!.AsArray().Count(s => (string?)s!["kind"] == "unsupported" && (string?)s["field"] == "publishedOn"));
        Assert.False((bool)plan["canApply"]!);
        (await host.Authoring.PostJson("schema/apply", new JsonObject())).Problem(HttpStatusCode.BadRequest, "usage", "notSupported");
    }

    [Fact]
    public async Task Changing_only_a_computed_values_display_metadata_projects_no_documents_again()
    {
        await using var host = await StartAsync();
        await PretendAppliedAsync(host, m =>
        {
            var words = (JsonObject)Type(m, "landingPage")["computed"]!.AsArray().Single(c => (string?)c!["key"] == "words")!;
            words["label"] = "Words";
            words["description"] = "Counted when the entry is published.";
            words["group"] = "Details";
            words["order"] = 3;
            words["hidden"] = true;
        });

        var plan = await PlanAsync(host);
        Assert.Empty(plan["steps"]!.AsArray());
        Assert.True((bool)plan["canApply"]!);
    }

    [Fact]
    public async Task An_older_replica_runs_beside_a_field_rename_reading_the_new_key_and_refusing_to_write_it()
    {
        await using var host = await StartAsync();
        await Routes.PageAsync(host, "home");
        var page = await Routes.PageAsync(host, "about", (string?)(await Routes.ResolveAsync(host, "/")).Json["entry"]!["id"]);
        await MoveStoredKeyAsync(host, "landingPage", "heading", "headline");
        // A newer replica applied a manifest that renames heading to headline.
        var newer = JsonNode.Parse(TestModel.TestModel.ManifestJson)!.AsObject();
        var heading = Field(newer, "landingPage", "heading");
        heading["key"] = "headline";
        heading["renamedFrom"] = new JsonArray("title", "heading");
        Type(newer, "landingPage")["titleField"] = "headline";
        newer["hash"] = "sha256:newer";
        await Database.ExecuteAsync(host,
            "INSERT INTO aronia.schema_revisions (id, number, hash, manifest, plan, applied_at, applied_by) SELECT gen_random_uuid(), 2, 'sha256:newer', $1::jsonb, '{}', now(), applied_by FROM aronia.schema_revisions WHERE number = 1",
            newer.ToJsonString());

        var result = await ApplyAsync(host);
        Assert.False((bool)result["applied"]!);
        Assert.Equal("Heading about", (string?)(await Routes.ResolveAsync(host, "/about")).Expect(HttpStatusCode.OK).Json["entry"]!["fields"]!["heading"]);
        (await host.Authoring.PatchJson($"entries/{page}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "About us" } }))
            .Problem(HttpStatusCode.ServiceUnavailable, "unavailable", "schemaAhead");
        (await host.Authoring.PatchJson($"entries/{page}", new JsonObject { ["set"] = new JsonObject { ["summary"] = "Who we are" } })).Expect(HttpStatusCode.OK);
    }
}
