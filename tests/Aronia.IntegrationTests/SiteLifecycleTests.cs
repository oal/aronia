using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Aronia.Hosting;
using Aronia.Identity;
using Aronia.Postgres;
using Aronia.IntegrationTests.Reading;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Operations.Schema;
using Aronia.Problems;
using Aronia.Schema;
using Aronia.Search;
using Aronia.TestStorage;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// Sites coming and going (docs/spec/04-schema.md#schema-migrations and #removing-a-site), and changesets listed by the site
/// they touch (docs/spec/06-api.md#the-operation-catalog).
/// </summary>
public sealed class SiteLifecycleTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task IndexAsync(AroniaTestHost host)
    {
        await host.WaitForEventsAsync(Ct);
        await host.Services.GetRequiredService<SearchIndexer>().RunAsync(Ct);
    }

    /// <summary>
    /// A site whose locale no site had: shared entries without variants are live in every locale of every site, so a
    /// published one gets its documents there (by id, in listings, as a draft for entries.search), as when a site gains a
    /// locale. The reading model's companies are such entries; the database pretends to have applied a model with only the
    /// annex site (en).
    /// </summary>
    [Fact]
    public async Task A_new_site_with_a_new_locale_gives_shared_entries_without_variants_their_documents_there()
    {
        await using var host = await AroniaTestHost.StartAsync<ReadingModel>(cms => cms.AddSite<ReadingSite>().AddSite<AnnexSite>());
        var company = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "company", ["fields"] = new JsonObject { ["name"] = "Acme" } });
        (await host.Authoring.PatchJson($"entries/{company}", new JsonObject { ["set"] = new JsonObject { ["name"] = "Acme Corp" } })).Expect(HttpStatusCode.OK);
        await IndexAsync(host);
        // As an install that had only English stored it: nothing in nb.
        foreach (var table in new[] { "published_documents", "draft_documents", "search_documents", "draft_search_documents", "entry_find_keys" })
        {
            await Database.ExecuteAsync(host, $"DELETE FROM aronia.{table} WHERE locale = 'nb'");
        }
        var manifest = JsonNode.Parse(ReadingModel.ManifestJson)!.AsObject();
        var sites = manifest["sites"]!.AsArray();
        foreach (var site in sites.Where(s => (string?)s!["id"] != "annex").ToList())
        {
            sites.Remove(site);
        }
        manifest["hash"] = "sha256:older";
        await Database.ExecuteAsync(host, "UPDATE aronia.schema_revisions SET hash = 'sha256:older', manifest = $1::jsonb", manifest.ToJsonString());

        var plan = (await host.Authoring.GetJson("schema/plan")).Expect(HttpStatusCode.OK).Json["plan"]!;
        var added = plan["steps"]!.AsArray().Single(s => (string?)s!["kind"] == "addSite" && (string?)s["site"] == "main")!;
        Assert.Contains(added["actions"]!.AsArray(), a => (string?)a!["kind"] == "rebuildDocuments" && (string?)a["type"] == "company");
        // A type with variants gets its documents per variant, from its own parts.
        Assert.DoesNotContain(added["actions"]!.AsArray(), a => (string?)a!["type"] == "person");
        (await host.Authoring.PostJson("schema/apply", new JsonObject())).Expect(HttpStatusCode.OK);

        var read = (await host.Query.GetJson($"entries/{company}?site=main&locale=nb")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("Acme", (string?)read["fields"]!["name"]);
        var listed = (await host.Query.GetJson("entries?site=main&type=company&locale=nb")).Expect(HttpStatusCode.OK).Json;
        Assert.Contains(listed["items"]!.AsArray(), i => (string?)i!["id"] == company);
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.draft_documents WHERE entry_id = $1::uuid AND locale = 'nb'", Guid.Parse(company)));
        await IndexAsync(host);
        var found = (await host.Authoring.GetJson("entries/search?q=Corp&locale=nb")).Expect(HttpStatusCode.OK).Json;
        Assert.Contains(found["items"]!.AsArray(), i => (string?)i!["entry"]!["id"] == company && (string?)i["matchedLocale"] == "nb");
    }

    // Removing a site: the test model without the docs site, as the next deploy's model.

    private static readonly Dictionary<string, string?> Configuration = new()
    {
        ["Aronia:Access:Roles:docsEditor:0"] = "content.write",
        ["Aronia:Access:Roles:mainReader:0"] = "content.read",
    };

    private static void WithoutDocs(bool without) =>
        EditedModel.Use(m =>
        {
            if (without)
            {
                var sites = m["sites"]!.AsArray();
                sites.Remove(sites.Single(s => (string?)s!["id"] == "docs"));
            }
        });

    private static Task<AroniaTestHost> StartAsync()
    {
        WithoutDocs(false);
        return AroniaTestHost.StartAsync<EditedModel>(cms =>
        {
            cms.AddSite<TestModel.MainSite>();
            if (EditedModel.Site("docs") is not null)
            {
                cms.AddSite<TestModel.DocsSite>();
            }
            cms.AddIdentity();
        }, configuration: Configuration);
    }

    private static async Task<AroniaTestHost> DeployAsync(AroniaTestHost host, bool withoutDocs)
    {
        WithoutDocs(withoutDocs);
        return await host.RestartAsync();
    }

    private static JsonNode RemoveStep(JsonNode plan) => plan["steps"]!.AsArray().Single(s => (string?)s!["kind"] == "removeSite")!;

    private static JsonNode RemoveStep(JsonNode plan, string site) =>
        plan["steps"]!.AsArray().Single(s => (string?)s!["kind"] == "removeSite" && (string?)s["site"] == site)!;

    /// <summary>
    /// After a removal: the property suite's storage invariants over every entry left (and the draft search documents, once
    /// indexed), the tree's columns and drafted places, and no document in a locale that no site has.
    /// </summary>
    private static async Task CheckInvariantsAsync(AroniaTestHost host)
    {
        await IndexAsync(host);
        var ids = new List<Guid>();
        await using (var connection = await TestDb.OpenAsync(host.ConnectionString))
        {
            await using (var command = connection.Command("SELECT id FROM aronia.entries"))
            await using (var reader = await command.ExecuteReaderAsync(Ct))
            {
                while (await reader.ReadAsync(Ct))
                {
                    ids.Add(reader.GetGuid(0));
                }
            }
            await using (var command = connection.Command(PropertyTests.Invariants.TreeColumnsSql))
            {
                Assert.Equal(0L, Convert.ToInt64(await command.ExecuteScalarAsync(Ct)));
            }
            await using (var command = connection.Command(PropertyTests.Invariants.DraftPlacesSql))
            await using (var reader = await command.ExecuteReaderAsync(Ct))
            {
                Assert.False(await reader.ReadAsync(Ct), "a drafted place is wrong");
            }
        }
        Assert.NotEmpty(ids);
        await new PropertyTests.Invariants(host.ConnectionString, ids).CheckAsync();
        await PropertyTests.Invariants.CheckDraftSearchAsync(host.ConnectionString, ids);
        foreach (var table in new[] { "published_documents", "draft_documents", "search_documents", "draft_search_documents", "entry_find_keys" })
        {
            Assert.True(0 == await Database.ScalarAsync(host, $"SELECT count(*) FROM aronia.{table} WHERE locale <> '' AND locale NOT IN (SELECT code FROM aronia.locales)"), table);
        }
    }

    private static readonly string[] EntryTables =
    [
        "parts", "versions", "drafts", "draft_places", "draft_leases", "entry_find_keys", "published_documents", "draft_documents", "placements",
        "draft_routes", "changes", "search_documents", "draft_search_documents", "sync_entries", "comments",
    ];

    private static readonly string[] SiteTables = ["entries", "published_documents", "draft_documents", "routes", "draft_routes", "placements", "search_documents",
        "draft_search_documents", "entry_find_keys"];

    [Fact]
    public async Task A_site_is_removed_only_once_nothing_of_it_is_live_and_then_everything_of_it_goes()
    {
        var host = await StartAsync();
        try
        {
            // The docs site: a root article and a child (live), an unpublished draft, a redirect; a shared author they
            // refer to; the main site's home page. An open changeset edits a docs article and the main page; another, scheduled,
            // edits the docs root.
            var (author, root) = await Entries.DocsRootAsync(host);
            var child = await Entries.CreateAndPublishAsync(host, Entries.Article("child", "Child", author, parent: root));
            (await host.Authoring.PatchJson($"entries/{child}", new JsonObject { ["locale"] = "en", ["set"] = new JsonObject { ["slug"] = "moved" } })).Expect(HttpStatusCode.OK);
            (await host.Authoring.PostJson($"entries/{child}/publish")).Expect(HttpStatusCode.OK);
            var draft = await Entries.CreateAsync(host, Entries.Article("draft", "Draft", author, parent: root));
            var redirect = await Entries.CreateAndPublishAsync(host, new JsonObject
            {
                ["type"] = "redirect", ["site"] = "docs",
                ["fields"] = new JsonObject { ["from"] = "/en/old", ["to"] = new JsonObject { ["kind"] = "internal", ["ref"] = root } },
            });
            var home = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main"));
            var open = await Cs.CreateAsync(host, "Both sites");
            (await Cs.PatchAsync(host, child, open, new JsonObject { ["heading"] = "Child, edited" }, locale: "en")).Expect(HttpStatusCode.OK);
            (await Cs.PatchAsync(host, home, open, new JsonObject { ["heading"] = "Home, edited" })).Expect(HttpStatusCode.OK);
            var scheduled = await Cs.CreateAsync(host, "Later");
            (await Cs.PatchAsync(host, root, scheduled, new JsonObject { ["heading"] = "Home, later" }, locale: "en")).Expect(HttpStatusCode.OK);
            (await host.Authoring.PostJson($"changesets/{scheduled}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddDays(1).ToString("O") }))
                .Expect(HttpStatusCode.OK);
            (await host.Authoring.PostJson("comments", new JsonObject { ["entry"] = child, ["body"] = "Too long." })).Expect(HttpStatusCode.Created);
            // Tokens, grants and webhooks.
            var docsToken = (string)(await host.Authoring.PostJson("tokens", new JsonObject { ["kind"] = "read", ["name"] = "Docs front end", ["site"] = "docs" }))
                .Expect(HttpStatusCode.Created).Json["secret"]!;
            var mainToken = (string)(await host.Authoring.PostJson("tokens", new JsonObject { ["kind"] = "read", ["name"] = "Main front end", ["site"] = "main" }))
                .Expect(HttpStatusCode.Created).Json["secret"]!;
            (await host.Authoring.PostJson("users", new JsonObject
            {
                ["email"] = "docs@example.com", ["grants"] = new JsonArray(new JsonObject { ["role"] = "docsEditor", ["site"] = "docs" }),
            })).Expect(HttpStatusCode.Created);
            (await host.Authoring.PostJson("users", new JsonObject
            {
                ["email"] = "main@example.com", ["grants"] = new JsonArray(new JsonObject { ["role"] = "docsEditor", ["site"] = "main" }),
            })).Expect(HttpStatusCode.Created);
            foreach (var (name, filter) in new[] { ("docs-only", new[] { "docs" }), ("both", new[] { "docs", "main" }), ("main-only", new[] { "main" }) })
            {
                (await host.Authoring.PostJson("webhooks", new JsonObject
                {
                    ["name"] = name, ["url"] = "http://127.0.0.1:9/hook", ["events"] = new JsonArray("entry.published"),
                    ["sites"] = new JsonArray([.. filter.Select(s => (JsonNode)s)]),
                })).Expect(HttpStatusCode.Created);
            }
            var docsEntries = new[] { root, child, draft, redirect };

            // Deployed without the site while some of it is live (and scheduled): the plan refuses, so the host doesn't start.
            if (!SqliteTestStorage.Selected)
            {
                WithoutDocs(true);
                var refused = Assert.IsType<ProblemException>((await Assert.ThrowsAsync<AroniaStartupException>(host.StartReplicaAsync)).InnerException);
                Assert.Equal("notSupported", refused.Problem.Reason);
                Assert.Contains("Remove site 'docs'", refused.Problem.Detail, StringComparison.Ordinal);
                Assert.Contains("3 of its entries are live", refused.Problem.Detail, StringComparison.Ordinal);
                Assert.Contains($"changesets scheduled to publish hold its entries ({scheduled})", refused.Problem.Detail, StringComparison.Ordinal);
                WithoutDocs(false);
            }

            // Unpublished and unscheduled (as usual, with the site still deployed), it can go.
            (await host.Authoring.PostJson($"changesets/{scheduled}/unschedule")).Expect(HttpStatusCode.OK);
            foreach (var id in new[] { redirect, child, root })
            {
                (await host.Authoring.PostConfirmed($"entries/{id}/unpublish", new JsonObject())).Expect(HttpStatusCode.OK);
            }
            await IndexAsync(host);
            host = await DeployAsync(host, withoutDocs: true);

            var plan = (await host.Authoring.GetJson("schema/plan")).Expect(HttpStatusCode.OK).Json["plan"]!;
            var step = RemoveStep(plan);
            Assert.True((bool)step["destructive"]!);
            Assert.True((bool)step["supported"]!);
            Assert.Equal(docsEntries.Length, (int)step["affectedCount"]!);
            Assert.Equal(docsEntries.Order(StringComparer.Ordinal), JsonAssert.Strings(step["affected"]).Order(StringComparer.Ordinal));
            var removal = step["removal"]!;
            Assert.Equal(docsEntries.Length, (int)removal["entries"]!);
            Assert.True((int)removal["versions"]! >= 4);
            Assert.Equal(new[] { open, scheduled }.Order(StringComparer.Ordinal), JsonAssert.Strings(removal["changesets"]).Order(StringComparer.Ordinal));
            Assert.Equal(1, (int)removal["tokens"]!);
            Assert.Equal(1, (int)removal["grants"]!);
            Assert.Equal(["both"], JsonAssert.Strings(removal["webhooks"]));
            Assert.Equal(["docs-only"], JsonAssert.Strings(removal["disabledWebhooks"]));
            Assert.Empty(removal["locales"]!.AsArray());
            Assert.StartsWith("Remove site 'docs': 4 entries", (string?)step["description"], StringComparison.Ordinal);

            // It needs allowDestructive; the dry run lists it all and changes nothing.
            (await host.Authoring.PostJson("schema/apply", new JsonObject())).Problem((HttpStatusCode)428, "needs_confirmation", "destructiveSteps");
            var dry = (await host.Authoring.PostJson("schema/apply?dryRun=true", new JsonObject { ["allowDestructive"] = true })).Expect(HttpStatusCode.OK).Json;
            Assert.Equal(docsEntries.Length, (int)RemoveStep(dry["plan"]!)["removal"]!["entries"]!);
            Assert.Equal(docsEntries.Length, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries WHERE site_id = 'docs'"));
            (await host.Authoring.PostJson("schema/apply", new JsonObject { ["allowDestructive"] = true })).Expect(HttpStatusCode.OK);
            Assert.True((bool)(await host.Authoring.GetJson("schema/plan")).Json["upToDate"]!);

            // Nothing of the site is left, and nothing names an entry that is gone.
            foreach (var table in SiteTables)
            {
                Assert.True(0 == await Database.ScalarAsync(host, $"SELECT count(*) FROM aronia.{table} WHERE site_id = 'docs'"), table);
            }
            Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.sites WHERE id = 'docs'"));
            foreach (var table in EntryTables)
            {
                Assert.True(0 == await Database.ScalarAsync(host, $"SELECT count(*) FROM aronia.{table} t WHERE NOT EXISTS (SELECT 1 FROM aronia.entries e WHERE e.id = t.entry_id)"), table);
            }
            Assert.Equal(0, await Database.ScalarAsync(host,
                "SELECT count(*) FROM aronia.reference_index x WHERE NOT EXISTS (SELECT 1 FROM aronia.entries e WHERE e.id = x.to_entry_id)"));
            foreach (var id in docsEntries)
            {
                (await host.Authoring.GetJson($"entries/{id}")).Problem(HttpStatusCode.NotFound, "not_found", "entry");
            }

            // The rest is as it was: the main site, the shared author, the changeset's main page.
            (await host.Query.GetJson($"entries/{home}?site=main")).Expect(HttpStatusCode.OK);
            (await host.Query.GetJson($"entries/{author}?site=main")).Expect(HttpStatusCode.OK);
            var kept = await Cs.GetAsync(host, open);
            Assert.Equal([home], kept["entries"]!.AsArray().Select(e => (string?)e!["id"]));
            Assert.Equal(["main"], JsonAssert.Strings(kept["sites"]));
            Assert.Empty((await Cs.GetAsync(host, scheduled))["entries"]!.AsArray());

            // Its tokens are revoked, its grants gone, and webhooks no longer filter on it.
            Assert.Equal(HttpStatusCode.Unauthorized, (await host.Query.GetJson($"entries/{home}?site=main", r => r.Headers.Authorization = new("Bearer", docsToken))).Status);
            (await host.Query.GetJson($"entries/{home}?site=main", r => r.Headers.Authorization = new("Bearer", mainToken))).Expect(HttpStatusCode.OK);
            Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.grants WHERE site = 'docs'"));
            Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.grants WHERE site = 'main'"));
            var webhooks = (await host.Authoring.GetJson("webhooks")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray().ToDictionary(w => (string)w!["name"]!);
            Assert.False((bool)webhooks["docs-only"]!["enabled"]!);
            Assert.Equal(["docs"], JsonAssert.Strings(webhooks["docs-only"]!["sites"]));
            Assert.True((bool)webhooks["both"]!["enabled"]!);
            Assert.Equal(["main"], JsonAssert.Strings(webhooks["both"]!["sites"]));
            Assert.Equal(["main"], JsonAssert.Strings(webhooks["main-only"]!["sites"]));

            // And the main site goes on: its changeset publishes, a restart finds nothing to do.
            (await host.Authoring.PostJson($"changesets/{open}/publish")).Expect(HttpStatusCode.OK);
            await CheckInvariantsAsync(host);
            host = await DeployAsync(host, withoutDocs: true);
            Assert.True((bool)(await host.Authoring.GetJson("schema/plan")).Json["upToDate"]!);
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    /// <summary>
    /// What stops a removal, on both storages: a host whose model has no docs site runs over a database whose applied model
    /// still has it (as a deploy that couldn't start would see it), so its plan names every reason, and apply refuses.
    /// </summary>
    [Fact]
    public async Task A_removal_is_refused_while_its_entries_are_live_scheduled_or_referred_to()
    {
        var host = await StartAsync();
        try
        {
            var (author, root) = await Entries.DocsRootAsync(host);
            var draft = await Entries.CreateAsync(host, Entries.Article("draft", "Draft", author, parent: root));
            await Entries.CreateAsync(host, new JsonObject
            {
                ["type"] = "hero", ["locale"] = "en",
                ["fields"] = new JsonObject { ["headline"] = "Read on", ["callToAction"] = new JsonObject { ["kind"] = "internal", ["ref"] = draft } },
            });
            var scheduled = await Cs.CreateAsync(host, "Later");
            (await Cs.PatchAsync(host, root, scheduled, new JsonObject { ["heading"] = "Home, later" }, locale: "en")).Expect(HttpStatusCode.OK);
            (await host.Authoring.PostJson($"changesets/{scheduled}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddDays(1).ToString("O") }))
                .Expect(HttpStatusCode.OK);

            var withDocs = JsonNode.Parse(EditedModel.Model.ManifestJson)!.AsObject();
            WithoutDocs(true);
            var withoutDocs = JsonNode.Parse(EditedModel.Model.ManifestJson)!.AsObject();
            withoutDocs["hash"] = "sha256:older";
            await Database.ExecuteAsync(host, "UPDATE aronia.schema_revisions SET hash = 'sha256:older', manifest = $1::jsonb", withoutDocs.ToJsonString());
            host = await host.RestartAsync();
            withDocs["hash"] = "sha256:with-docs";
            await Database.ExecuteAsync(host, "UPDATE aronia.schema_revisions SET hash = 'sha256:with-docs', manifest = $1::jsonb", withDocs.ToJsonString());

            var step = RemoveStep((await host.Authoring.GetJson("schema/plan")).Expect(HttpStatusCode.OK).Json["plan"]!);
            Assert.False((bool)step["supported"]!);
            var detail = (string?)(await host.Authoring.PostJson("schema/apply", new JsonObject { ["allowDestructive"] = true }))
                .Problem(HttpStatusCode.BadRequest, "usage", "notSupported")["detail"];
            Assert.Contains("1 of its entries are live", detail, StringComparison.Ordinal);
            Assert.Contains($"changesets scheduled to publish hold its entries ({scheduled})", detail, StringComparison.Ordinal);
            Assert.Contains("1 entries outside it refer to its entries", detail, StringComparison.Ordinal);
            Assert.Equal(2, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries WHERE site_id = 'docs'"));
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    /// <summary>
    /// An entry outside the site whose draft refers to one of its entries stops the removal: pointed elsewhere, the site goes.
    /// </summary>
    [Fact]
    public async Task A_reference_from_outside_stops_a_removal_until_it_points_elsewhere()
    {
        var host = await StartAsync();
        try
        {
            var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
            var article = await Entries.CreateAsync(host, Entries.Article("home", "Home", author));
            // A shared hero, never published, whose draft links to the docs article (a site's entry may only refer to its
            // own site's and shared ones, so outside references come from shared entries).
            var referrer = await Entries.CreateAsync(host, new JsonObject
            {
                ["type"] = "hero",
                ["locale"] = "en",
                ["fields"] = new JsonObject { ["headline"] = "Read on", ["callToAction"] = new JsonObject { ["kind"] = "internal", ["ref"] = article } },
            });

            if (!SqliteTestStorage.Selected)
            {
                WithoutDocs(true);
                var refused = Assert.IsType<ProblemException>((await Assert.ThrowsAsync<AroniaStartupException>(host.StartReplicaAsync)).InnerException);
                Assert.Contains("1 entries outside it refer to its entries", refused.Problem.Detail, StringComparison.Ordinal);
                WithoutDocs(false);
            }

            // Pointed elsewhere, and the article deleted for good with its site.
            (await host.Authoring.PatchJson($"entries/{referrer}", new JsonObject { ["locale"] = "en", ["unset"] = new JsonArray("callToAction") })).Expect(HttpStatusCode.OK);
            host = await DeployAsync(host, withoutDocs: true);
            Assert.Equal("removeSite", (string?)RemoveStep((await host.Authoring.GetJson("schema/plan")).Json["plan"]!)["kind"]);
            (await host.Authoring.PostJson("schema/apply", new JsonObject { ["allowDestructive"] = true })).Expect(HttpStatusCode.OK);
            (await host.Authoring.GetJson($"entries/{article}")).Problem(HttpStatusCode.NotFound, "not_found", "entry");
            (await host.Authoring.GetJson($"entries/{referrer}")).Expect(HttpStatusCode.OK);
            (await host.Authoring.GetJson($"entries/{author}")).Expect(HttpStatusCode.OK);
            await CheckInvariantsAsync(host);
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    /// <summary>
    /// An entry made in the site after the removal was judged isn't removed unmentioned: the plan is judged again, and says what it removes with that one in it.
    /// </summary>
    [Fact]
    public async Task An_entry_made_in_the_site_after_the_analysis_is_part_of_what_the_removal_says_it_removes()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected,
            "Two writers at once: on SQLite the removal is the only writer from its analysis on, so no entry can come between.");
        var host = await StartAsync();
        AroniaTestHost? older = null;
        try
        {
            var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
            await Entries.CreateAsync(host, Entries.Article("home", "Home", author));
            host = await DeployAsync(host, withoutDocs: true);
            WithoutDocs(false);
            older = await host.StartReplicaAsync();
            WithoutDocs(true);

            // The site's row, held as an entry made in it holds it: the removal is judged, and waits where it deletes.
            await using var connection = new NpgsqlConnection(host.ConnectionString);
            await connection.OpenAsync(Ct);
            await using var transaction = await connection.BeginTransactionAsync(Ct);
            await using (var command = new NpgsqlCommand("SELECT id FROM aronia.sites WHERE id = 'docs' FOR KEY SHARE", connection, transaction))
            {
                await command.ExecuteNonQueryAsync(Ct);
            }
            var apply = host.Authoring.PostJson("schema/apply", new JsonObject { ["allowDestructive"] = true });
            for (var i = 0; i < 200 && await Database.ScalarAsync(host, "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'") == 0; i++)
            {
                await Task.Delay(25, Ct);
            }
            Assert.False(apply.IsCompleted, "the removal didn't wait for the site's row");
            var made = Guid.CreateVersion7();
            await using (var command = new NpgsqlCommand("""
                INSERT INTO aronia.entries SELECT (jsonb_populate_record(e, jsonb_build_object('id', $1::uuid))).* FROM aronia.entries e WHERE site_id = 'docs';
                """, connection, transaction) { Parameters = { new() { Value = made } } })
            {
                await command.ExecuteNonQueryAsync(Ct);
            }
            await transaction.CommitAsync(Ct);

            var step = RemoveStep((await apply).Expect(HttpStatusCode.OK).Json["plan"]!);
            Assert.Equal(2, (int)step["removal"]!["entries"]!);
            Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries WHERE site_id = 'docs'"));
        }
        finally
        {
            if (older is not null)
            {
                await older.DisposeAsync();
            }
            await host.DisposeAsync();
        }
    }

    /// <summary>
    /// The analysis finds nothing outside the site referring to its entries, under the publish lock; a draft write takes
    /// neither that nor the entry it refers to. One that commits after the analysis (here: on a host still on the older model,
    /// while the removal waits for an entry's row) stops the removal with the analysis' own refusal, and nothing is lost.
    /// </summary>
    [Fact]
    public async Task A_reference_made_after_the_analysis_stops_the_removal_where_it_writes()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected,
            "Two writers at once: on SQLite the removal is the only writer from its analysis on, so no reference can come between (HoldSiteEntriesAsync).");
        var host = await StartAsync();
        AroniaTestHost? older = null;
        try
        {
            var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
            var article = await Entries.CreateAsync(host, Entries.Article("home", "Home", author));
            var referrer = await Entries.CreateAsync(host, new JsonObject { ["type"] = "hero", ["locale"] = "en", ["fields"] = new JsonObject { ["headline"] = "Read on" } });
            host = await DeployAsync(host, withoutDocs: true);
            WithoutDocs(false);
            older = await host.StartReplicaAsync();
            WithoutDocs(true);

            // The article's row, held as a reference to it holds it: the removal analyses, finds nothing referring to the site,
            // and waits where it deletes, with every entry of the site locked.
            await using var connection = new NpgsqlConnection(host.ConnectionString);
            await connection.OpenAsync(Ct);
            await using var transaction = await connection.BeginTransactionAsync(Ct);
            await using (var command = new NpgsqlCommand("SELECT id FROM aronia.entries WHERE id = $1 FOR KEY SHARE", connection, transaction) { Parameters = { new() { Value = Guid.Parse(article) } } })
            {
                await command.ExecuteNonQueryAsync(Ct);
            }
            var apply = host.Authoring.PostJson("schema/apply", new JsonObject { ["allowDestructive"] = true });
            for (var i = 0; i < 200 && await Database.ScalarAsync(host, "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'") == 0; i++)
            {
                await Task.Delay(25, Ct);
            }
            Assert.False(apply.IsCompleted, "the removal didn't wait for the article's row");

            // Meanwhile the older host's editor points the shared hero at the article, and that commits.
            (await older.Authoring.PatchJson($"entries/{referrer}", new JsonObject
            {
                ["locale"] = "en", ["set"] = new JsonObject { ["callToAction"] = new JsonObject { ["kind"] = "internal", ["ref"] = article } },
            })).Expect(HttpStatusCode.OK);
            await transaction.CommitAsync(Ct);

            var detail = (string?)(await apply).Problem(HttpStatusCode.BadRequest, "usage", "notSupported")["detail"];
            Assert.Contains("Remove site 'docs': refused, 1 entries outside it refer to its entries", detail, StringComparison.Ordinal);
            Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries WHERE id = $1", Guid.Parse(article)));
            Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.reference_index WHERE from_entry_id = $1 AND to_entry_id = $2",
                Guid.Parse(referrer), Guid.Parse(article)));
            Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.sites WHERE id = 'docs'"));
        }
        finally
        {
            if (older is not null)
            {
                await older.DisposeAsync();
            }
            await host.DisposeAsync();
        }
    }

    /// <summary>
    /// What a person approves (the plan's hash, which a dry run's confirm token binds to as well) is the removal, not its
    /// counts, which change as people work: a token revoked and a checkpoint made meanwhile leave it valid. Expired tokens aren't counted nor touched.
    /// The removal's revokes and grants removed are events, as elsewhere. With every site that has nb removed, nothing is left
    /// in nb (the locale's row included), and the storage invariants hold.
    /// </summary>
    [Fact]
    public async Task A_removal_is_approved_by_what_decides_it_and_tells_what_it_revoked()
    {
        var host = await StartAsync();
        try
        {
            var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
            var article = await Entries.CreateAsync(host, Entries.Article("home", "Home", author));
            await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main"));
            var tokens = new List<string>();
            foreach (var name in new[] { "Docs front end", "Docs staging" })
            {
                tokens.Add((string)(await host.Authoring.PostJson("tokens", new JsonObject { ["kind"] = "read", ["name"] = name, ["site"] = "docs" }))
                    .Expect(HttpStatusCode.Created).Json["token"]!["id"]!);
            }
            var expired = (string)(await host.Authoring.PostJson("preview-tokens", new JsonObject
            {
                ["site"] = "docs", ["shared"] = true, ["expiresAt"] = host.Clock.GetUtcNow().AddHours(1).ToString("O"),
            })).Expect(HttpStatusCode.Created).Json["token"]!["id"]!;
            (await host.Authoring.PostJson("users", new JsonObject
            {
                ["email"] = "docs@example.com",
                ["grants"] = new JsonArray(new JsonObject { ["role"] = "docsEditor", ["site"] = "docs" }, new JsonObject { ["role"] = "docsEditor", ["site"] = "main" }),
            })).Expect(HttpStatusCode.Created);
            host.Clock.Advance(TimeSpan.FromHours(2));

            // Only main is left: docs, and every other site with nb, go.
            EditedModel.Use(m =>
            {
                var sites = m["sites"]!.AsArray();
                foreach (var site in sites.Where(s => (string?)s!["id"] != "main").ToList())
                {
                    sites.Remove(site);
                }
            });
            host = await host.RestartAsync();
            var plan = (await host.Authoring.GetJson("schema/plan")).Expect(HttpStatusCode.OK).Json;
            var step = RemoveStep(plan["plan"]!, "docs");
            Assert.True((bool)step["supported"]!, plan.ToJsonString());
            Assert.Equal(["nb"], JsonAssert.Strings(step["removal"]!["locales"]));
            Assert.Equal(2, (int)step["removal"]!["tokens"]!);
            Assert.Contains("2 tokens revoked", (string?)step["description"], StringComparison.Ordinal);
            var hash = (string)plan["planHash"]!;

            // Meanwhile, on a host still on the older model, a token is revoked and the article's draft checkpointed: the counts
            // change, what was approved doesn't.
            var versions = (int)step["removal"]!["versions"]!;
            WithoutDocs(false);
            await using (var older = await host.StartReplicaAsync())
            {
                (await older.Authoring.PostJson($"tokens/{tokens[1]}/revoke")).Expect(HttpStatusCode.OK);
                (await older.Authoring.PostJson($"entries/{article}/checkpoints", new JsonObject { ["locale"] = "en" })).Expect(HttpStatusCode.Created);
            }
            plan = (await host.Authoring.GetJson("schema/plan")).Expect(HttpStatusCode.OK).Json;
            Assert.Equal(1, (int)RemoveStep(plan["plan"]!, "docs")["removal"]!["tokens"]!);
            Assert.True((int)RemoveStep(plan["plan"]!, "docs")["removal"]!["versions"]! > versions);
            Assert.Equal(hash, (string?)plan["planHash"]);
            (await host.Authoring.PostJson("schema/apply", new JsonObject { ["allowDestructive"] = true, ["plan"] = hash })).Expect(HttpStatusCode.OK);

            // The live token's revoke is an event (the one revoked by hand had its own); the expired one is left as it was.
            Assert.Single(await EventPayloadsAsync(host, "token.revoked", tokens[0]));
            Assert.Single(await EventPayloadsAsync(host, "token.revoked", tokens[1]));
            Assert.Empty(await EventPayloadsAsync(host, "token.revoked", expired));
            Assert.Null(await Database.ScalarTextAsync(host, "SELECT revoked_at::text FROM aronia.api_tokens WHERE id = $1", Guid.Parse(expired)));
            // The grant limited to docs went, as a change of the user's roles: the one limited to main is what is left.
            var changed = (await EventPayloadsAsync(host, "user.rolesChanged", "docs@example.com")).Last();
            Assert.Equal(["docsEditor"], JsonAssert.Strings(changed["roles"]));
            Assert.Equal("main", (string?)Assert.Single(changed["grants"]!.AsArray())!["limits"]!["site"]);

            (await host.Authoring.GetJson($"entries/{article}")).Problem(HttpStatusCode.NotFound, "not_found", "entry");
            Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.published_documents WHERE locale = 'nb'"));
            Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.locales WHERE code = 'nb'"));
            (await host.Query.GetJson($"entries/{author}?site=main")).Expect(HttpStatusCode.OK);
            await CheckInvariantsAsync(host);
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task Creating_a_site_token_racing_site_removal_never_leaves_a_live_token()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Postgres advisory lock concurrency; SQLite has one writer.");
        var host = await StartAsync();
        AroniaTestHost? older = null;
        try
        {
            (await host.Authoring.PostJson("tokens", new JsonObject { ["kind"] = "read", ["name"] = "Initial docs", ["site"] = "docs" }))
                .Expect(HttpStatusCode.Created);
            host = await DeployAsync(host, withoutDocs: true);
            var plan = (await host.Authoring.GetJson("schema/plan")).Expect(HttpStatusCode.OK).Json;
            var hash = (string)plan["planHash"]!;
            // A replica still on the older model, with docs in its schema view, as a rolling deploy has.
            WithoutDocs(false);
            older = await host.StartReplicaAsync();
            WithoutDocs(true);

            // Hold the token lock. The schema apply's removal waits for it; then the token creation starts and waits too,
            // having captured the older schema view that still has docs. Let both run: removal first rejects the creation
            // by the latest manifest, or creation first is revoked by the removal that comes second.
            await using var locker = await TestDb.OpenAsync(host.ConnectionString);
            await using var transaction = await locker.BeginAsync();
            await using (var lockCommand = locker.Command("SELECT pg_advisory_xact_lock($1)", PostgresOperationStore.TokensLockKey("aronia")))
            {
                await lockCommand.ExecuteNonQueryAsync(Ct);
            }
            var applying = host.Authoring.PostJson("schema/apply", new JsonObject { ["allowDestructive"] = true, ["plan"] = hash });
            await WaitForAdvisoryWaitersAsync(host, 1);
            var creating = older.Executor.ExecuteAsync(new Operations.Tokens.CreateToken { Kind = "read", Name = "Racer", Site = "docs" },
                new ExecutionOptions(older.Actor), Ct);
            await WaitForAdvisoryWaitersAsync(host, 2);
            await transaction.CommitAsync(Ct);

            (await applying).Expect(HttpStatusCode.OK);
            try
            {
                var created = await creating;
                Assert.NotNull(created.Secret);
            }
            catch (ProblemException refused)
            {
                Assert.Equal(ProblemCode.NotFound, refused.Problem.Code);
                Assert.Equal("site", refused.Problem.Reason);
            }
            Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.api_tokens WHERE name = 'Racer' AND revoked_at IS NULL"));
        }
        finally
        {
            if (older is not null)
            {
                await older.DisposeAsync();
            }
            WithoutDocs(false);
            await host.DisposeAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_grant_limited_to_a_site_given_as_it_is_removed_is_not_left_behind(bool invited)
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Postgres advisory lock concurrency; SQLite has one writer.");
        const string Late = "late@example.com";
        var host = await StartAsync();
        AroniaTestHost? older = null;
        try
        {
            (await host.Authoring.PostJson("tokens", new JsonObject { ["kind"] = "read", ["name"] = "Initial docs", ["site"] = "docs" })).Expect(HttpStatusCode.Created);
            (await host.Authoring.PostJson("users", new JsonObject { ["email"] = Late })).Expect(HttpStatusCode.Created);
            (await host.Authoring.PostJson("webhooks", new JsonObject { ["name"] = "docs-only", ["url"] = "http://127.0.0.1:9/hook", ["events"] = new JsonArray("entry.published"), ["sites"] = new JsonArray("docs") }))
                .Expect(HttpStatusCode.Created);
            host = await DeployAsync(host, withoutDocs: true);
            var hash = (string)(await host.Authoring.GetJson("schema/plan")).Expect(HttpStatusCode.OK).Json["planHash"]!;
            // A replica still on the older model, which serves the site.
            WithoutDocs(false);
            older = await host.StartReplicaAsync();
            WithoutDocs(true);

            // The removal has deleted the grants it saw, and waits to change a webhook before it commits.
            await using var locker = await TestDb.OpenAsync(host.ConnectionString);
            await using var transaction = await locker.BeginAsync();
            await using (var lockCommand = locker.Command("SELECT id FROM aronia.webhooks WHERE name = 'docs-only' FOR UPDATE"))
            {
                await lockCommand.ExecuteNonQueryAsync(Ct);
            }
            var applying = host.Authoring.PostJson("schema/apply", new JsonObject { ["allowDestructive"] = true, ["plan"] = hash });
            for (var i = 0; i < 1000 && await Database.ScalarAsync(host, "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event = 'transactionid'") == 0; i++)
            {
                await Task.Delay(10, Ct);
            }
            var grants = new JsonArray(new JsonObject { ["role"] = "docsEditor", ["site"] = "docs" });
            var giving = invited
                ? older.Authoring.PostJson("users", new JsonObject { ["email"] = Late, ["grants"] = grants })
                : older.Authoring.PutJson($"users/{Late}/roles", new JsonObject { ["roles"] = new JsonArray(), ["grants"] = grants });
            await Task.WhenAny(giving, WaitForAdvisoryWaitersAsync(host, 1));
            await transaction.CommitAsync(Ct);

            (await applying).Expect(HttpStatusCode.OK);
            (await giving).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
            Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.grants WHERE site = 'docs'"));
        }
        finally
        {
            if (older is not null)
            {
                await older.DisposeAsync();
            }
            WithoutDocs(false);
            await host.DisposeAsync();
        }
    }

    /// <summary>
    /// A site is removed at startup without asking only when nothing is stored for it: a token, a grant or a webhook's filter made for it after that was judged counts too.
    /// </summary>
    [Theory]
    [InlineData("token")]
    [InlineData("grant")]
    [InlineData("webhook")]
    public async Task Whatever_is_made_for_the_site_after_the_analysis_waits_to_be_allowed(string made)
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Two writers at once: on SQLite the removal is the only writer from its analysis on.");
        var host = await StartAsync();
        try
        {
            (await host.Authoring.PostJson("tokens", new JsonObject { ["kind"] = "read", ["name"] = "Main", ["site"] = "main" })).Expect(HttpStatusCode.Created);
            (await host.Authoring.PostJson("users", new JsonObject
            {
                ["email"] = "main@example.com", ["grants"] = new JsonArray(new JsonObject { ["role"] = "docsEditor", ["site"] = "main" }),
            })).Expect(HttpStatusCode.Created);

            // The removal is judged, and waits for the lock of tokens before it writes.
            await using var connection = new NpgsqlConnection(host.ConnectionString);
            await connection.OpenAsync(Ct);
            await using var transaction = await connection.BeginTransactionAsync(Ct);
            await using (var command = new NpgsqlCommand($"SELECT pg_advisory_xact_lock({PostgresOperationStore.TokensLockKey("aronia")})", connection, transaction))
            {
                await command.ExecuteNonQueryAsync(Ct);
            }
            WithoutDocs(true);
            var starting = host.StartReplicaAsync();
            await WaitForAdvisoryWaitersAsync(host, 1);
            if (made == "webhook")
            {
                (await host.Authoring.PostJson("webhooks", new JsonObject { ["name"] = "docs-only", ["url"] = "http://127.0.0.1:9/hook", ["events"] = new JsonArray("entry.published"), ["sites"] = new JsonArray("docs") }))
                    .Expect(HttpStatusCode.Created);
            }
            else
            {
                await using var command = new NpgsqlCommand(made == "token"
                    ? """INSERT INTO aronia.api_tokens SELECT (jsonb_populate_record(t, jsonb_build_object('id', gen_random_uuid(), 'token_hash', '\\x00ff', 'site_id', 'docs', 'name', 'Docs'))).* FROM aronia.api_tokens t WHERE name = 'Main'"""
                    : "UPDATE aronia.grants SET site = 'docs' WHERE site = 'main'", connection, transaction);
                Assert.Equal(1, await command.ExecuteNonQueryAsync(Ct));
            }
            await transaction.CommitAsync(Ct);

            // In development the host runs with the plan waiting.
            await using var newer = await starting;
            Assert.True((bool)RemoveStep((await newer.Authoring.GetJson("schema/plan")).Expect(HttpStatusCode.OK).Json["plan"]!)["destructive"]!);
            Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.sites WHERE id = 'docs'"));
            Assert.Equal(1, await Database.ScalarAsync(host, made switch
            {
                "token" => "SELECT count(*) FROM aronia.api_tokens WHERE site_id = 'docs' AND revoked_at IS NULL",
                "grant" => "SELECT count(*) FROM aronia.grants WHERE site = 'docs'",
                _ => "SELECT count(*) FROM aronia.webhooks WHERE name = 'docs-only' AND enabled",
            }));
        }
        finally
        {
            WithoutDocs(false);
            await host.DisposeAsync();
        }
    }

    private static async Task WaitForAdvisoryWaitersAsync(AroniaTestHost host, int expected)
    {
        var until = DateTime.UtcNow.AddSeconds(10);
        while (await Database.ScalarAsync(host,
            "SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND NOT granted AND database = (SELECT oid FROM pg_database WHERE datname = current_database())") < expected)
        {
            if (DateTime.UtcNow >= until)
            {
                var activity = await Database.ScalarTextAsync(host,
                    "SELECT string_agg(pid || ':' || coalesce(state, '') || ':' || coalesce(wait_event_type, '') || ':' || coalesce(wait_event, '') || ':' || left(query, 160), ' | ') FROM pg_stat_activity WHERE datname = current_database() AND pid <> pg_backend_pid()");
                Assert.Fail($"only some of the {expected} operations waited for the token lock: {activity}");
            }
            await Task.Delay(10, Ct);
        }
    }

    /// <summary>The payloads of the events of a type that name <paramref name="subject"/> (a token's id, a user), oldest first.</summary>
    private static async Task<List<JsonNode>> EventPayloadsAsync(AroniaTestHost host, string type, string subject)
    {
        var payloads = new List<JsonNode>();
        await using var connection = await TestDb.OpenAsync(host.ConnectionString);
        await using var command = connection.Command("SELECT payload::text FROM aronia.events WHERE type = $1 ORDER BY position");
        command.Bind(type);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            var payload = JsonNode.Parse(reader.GetString(0))!;
            if ((string?)payload["token"] == subject || (string?)payload["user"] == subject)
            {
                payloads.Add(payload);
            }
        }
        return payloads;
    }

    [Fact]
    public async Task A_site_with_nothing_stored_is_removed_at_startup_without_asking()
    {
        var host = await StartAsync();
        try
        {
            await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main"));
            host = await DeployAsync(host, withoutDocs: true);
            Assert.True((bool)(await host.Authoring.GetJson("schema/plan")).Json["upToDate"]!);
            Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.sites WHERE id = 'docs'"));
            var applied = (await host.Authoring.GetJson("schema")).Json;
            Assert.True((bool)applied["applied"]!);
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task Changesets_are_listed_by_the_sites_they_touch_and_name_them()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var home = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main"));
        var docs = await Cs.CreateAsync(host, "Docs");
        (await Cs.PatchAsync(host, root, docs, new JsonObject { ["heading"] = "Docs, edited" }, locale: "en")).Expect(HttpStatusCode.OK);
        var both = await Cs.CreateAsync(host, "Both");
        (await Cs.PatchAsync(host, root, both, new JsonObject { ["heading"] = "Docs, again" }, locale: "en")).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, home, both, new JsonObject { ["heading"] = "Main, edited" })).Expect(HttpStatusCode.OK);
        var shared = await Cs.CreateAsync(host, "Shared only");
        (await Cs.PatchAsync(host, author, shared, new JsonObject { ["name"] = "Kari N." })).Expect(HttpStatusCode.OK);

        async Task<List<string?>> ListAsync(string query) =>
            [.. (await host.Authoring.GetJson("changesets?" + query)).Expect(HttpStatusCode.OK).Json["items"]!.AsArray().Select(i => (string?)i!["id"]).Order(StringComparer.Ordinal)];

        Assert.Equal(new[] { docs, both }.Order(StringComparer.Ordinal), await ListAsync("site=docs"));
        Assert.Equal([both], await ListAsync("site=main"));
        Assert.Equal(new[] { docs, both, shared }.Order(StringComparer.Ordinal), await ListAsync("finished=false"));
        var items = (await host.Authoring.GetJson("changesets")).Json["items"]!.AsArray().ToDictionary(i => (string)i!["id"]!);
        Assert.Equal(["docs", "main"], JsonAssert.Strings(items[both]!["sites"]));
        Assert.Equal(["docs"], JsonAssert.Strings(items[docs]!["sites"]));
        Assert.Empty(items[shared]!["sites"]!.AsArray());
        Assert.Equal(["docs", "main"], JsonAssert.Strings((await Cs.GetAsync(host, both))["sites"]));

        // Once published, what it leaves (its versions) still names the site.
        (await host.Authoring.PostJson($"changesets/{docs}/publish")).Expect(HttpStatusCode.OK);
        Assert.Contains(docs, await ListAsync("site=docs&finished=true"));
        Assert.Equal(["docs"], JsonAssert.Strings((await Cs.GetAsync(host, docs))["sites"]));

        (await host.Authoring.GetJson("changesets?site=nowhere")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
    }

    /// <summary>
    /// A checkpoint of a changeset's draft is history, not something the changeset leaves: once the entry is taken out of
    /// the changeset, the checkpoint (which stays) doesn't make it touch the entry's site.
    /// </summary>
    [Fact]
    public async Task A_checkpoint_left_by_an_entry_taken_out_of_a_changeset_does_not_tie_it_to_the_site()
    {
        await using var host = await Hosts.StartAsync();
        var (_, root) = await Entries.DocsRootAsync(host);
        var changeset = await Cs.CreateAsync(host, "Docs, then not");
        (await Cs.PatchAsync(host, root, changeset, new JsonObject { ["heading"] = "Docs, edited" }, locale: "en")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{root}/checkpoints", new JsonObject { ["locale"] = "en", ["changeset"] = changeset })).Expect(HttpStatusCode.Created);
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.versions WHERE changeset_id = $1 AND kind = 'checkpoint'", Guid.Parse(changeset)));

        (await host.Authoring.PostConfirmed($"changesets/{changeset}/entries/{root}/remove", new JsonObject())).Expect(HttpStatusCode.OK);
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.versions WHERE changeset_id = $1 AND kind = 'checkpoint'", Guid.Parse(changeset)));
        var listed = (await host.Authoring.GetJson("changesets?site=docs")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.DoesNotContain(listed, i => (string?)i!["id"] == changeset);
        Assert.Empty((await Cs.GetAsync(host, changeset))["sites"]!.AsArray());
    }

    [Fact]
    public async Task A_removal_counts_unseen_scheduled_changesets_without_naming_them()
    {
        var host = await StartAsync();
        try
        {
            var (author, root) = await Entries.DocsRootAsync(host);
            var secondDocs = await Entries.CreateAndPublishAsync(host, Entries.Article("docs-second", "Docs second", author, parent: root));
            var thirdDocs = await Entries.CreateAndPublishAsync(host, Entries.Article("docs-third", "Docs third", author, parent: root));
            var home = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main"));
            var hidden = await Cs.CreateAsync(host, "Hidden later");
            (await Cs.PatchAsync(host, root, hidden, new JsonObject { ["heading"] = "Docs, hidden" }, locale: "en")).Expect(HttpStatusCode.OK);
            (await host.Authoring.PostJson($"changesets/{hidden}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddDays(1).ToString("O") }))
                .Expect(HttpStatusCode.OK);
            var visible = await Cs.CreateAsync(host, "Visible later");
            (await Cs.PatchAsync(host, secondDocs, visible, new JsonObject { ["heading"] = "Docs, visible" }, locale: "en")).Expect(HttpStatusCode.OK);
            (await Cs.PatchAsync(host, home, visible, new JsonObject { ["heading"] = "Home, visible" })).Expect(HttpStatusCode.OK);
            (await host.Authoring.PostJson($"changesets/{visible}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddDays(2).ToString("O") }))
                .Expect(HttpStatusCode.OK);
            var openHidden = await Cs.CreateAsync(host, "Open docs only");
            (await Cs.PatchAsync(host, thirdDocs, openHidden, new JsonObject { ["heading"] = "Docs, open" }, locale: "en")).Expect(HttpStatusCode.OK);

            var withDocs = JsonNode.Parse(EditedModel.Model.ManifestJson)!.AsObject();
            WithoutDocs(true);
            var withoutDocs = JsonNode.Parse(EditedModel.Model.ManifestJson)!.AsObject();
            withoutDocs["hash"] = "sha256:older";
            await Database.ExecuteAsync(host, "UPDATE aronia.schema_revisions SET hash = 'sha256:older', manifest = $1::jsonb", withoutDocs.ToJsonString());
            host = await host.RestartAsync();
            withDocs["hash"] = "sha256:with-docs";
            await Database.ExecuteAsync(host, "UPDATE aronia.schema_revisions SET hash = 'sha256:with-docs', manifest = $1::jsonb", withDocs.ToJsonString());

            var access = host.Services.GetRequiredService<AccessOptions>();
            var reader = Actor.ForUser("main-reader@example.com", access, ["*"])
                .WithGrants([new GrantedRole("mainReader", new GrantLimits { Site = "main" })], access);
            var result = await host.Executor.ExecuteAsync(new PlanSchema(), new ExecutionOptions(reader), Ct);
            var step = result.Plan.Steps.Single(s => s.Kind == SchemaStepKind.RemoveSite && s.Site == "docs");
            Assert.False(step.Supported);
            Assert.Contains($"changesets scheduled to publish hold its entries ({visible}; 1 more you don't read)", step.Description, StringComparison.Ordinal);
            Assert.DoesNotContain(hidden.ToString(), step.Description, StringComparison.Ordinal);
            Assert.DoesNotContain(openHidden.ToString(), step.Description, StringComparison.Ordinal);
            Assert.DoesNotContain(step.Removal!.Changesets, id => id == Guid.Parse(openHidden) || id == Guid.Parse(hidden) || id == Guid.Parse(visible));
        }
        finally
        {
            WithoutDocs(false);
            await host.DisposeAsync();
        }
    }
}
