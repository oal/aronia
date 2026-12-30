using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Hosting;
using Aronia.Testing;
using Aronia.Reading;
using Aronia.Schema;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>
/// A host on an older model beside a database a newer model was applied to (docs/spec/04-schema.md#applying-plans): the test
/// model is the older one, and the newer one is its manifest with fields renamed, applied as a newer host would have, with
/// the content stored the way that host stores it.
/// </summary>
public sealed class OlderHostTests
{
    internal static JsonObject Field(JsonObject manifest, string type, string key) =>
        (JsonObject)SchemaPlanTests.Type(manifest, type)["fields"]!.AsArray().Single(f => (string?)f!["key"] == key)!;

    internal static void Rename(JsonObject manifest, string type, string from, string to)
    {
        var field = Field(manifest, type, from);
        field["key"] = to;
        field["renamedFrom"] = new JsonArray(from);
    }

    /// <summary>Records a newer manifest, and takes it in as a host that starts on the database does.</summary>
    internal static async Task ApplyNewerAsync(AroniaTestHost host, Action<JsonObject> edit)
    {
        var newer = JsonNode.Parse(TestModel.TestModel.ManifestJson)!.AsObject();
        edit(newer);
        newer["hash"] = "sha256:newer";
        await Database.ExecuteAsync(host,
            "INSERT INTO aronia.schema_revisions (id, number, hash, manifest, plan, applied_at, applied_by) SELECT gen_random_uuid(), 2, 'sha256:newer', $1::jsonb, '{}', now(), applied_by FROM aronia.schema_revisions WHERE number = 1",
            newer.ToJsonString());
        Assert.False((bool)(await SchemaPlanTests.ApplyAsync(host))["applied"]!);
    }

    /// <summary>Stores an entry's values under other keys, at any depth: <paramref name="tables"/> of its versions, drafts and documents.</summary>
    private static async Task RekeyAsync(AroniaTestHost host, string entry, string from, string to, params string[] tables)
    {
        foreach (var (table, column) in new[] { ("versions", "data"), ("drafts", "data"), ("published_documents", "doc"), ("draft_documents", "doc") }.Where(t => tables.Length == 0 || tables.Contains(t.Item1)))
        {
            await Database.ExecuteAsync(host, $"UPDATE aronia.{table} SET {column} = replace({column}::text, '\"{from}\":', '\"{to}\":')::jsonb WHERE entry_id = $1::uuid", entry);
        }
    }

    private static Task<Reply> SetAsync(AroniaTestHost host, string entry, string path, JsonNode value) =>
        host.Authoring.PatchJson($"entries/{entry}", new JsonObject { ["set"] = new JsonObject { [path] = value } });

    private static async Task<JsonNode> DraftedAsync(AroniaTestHost host, string entry) =>
        (await host.Authoring.GetJson($"entries/{entry}")).Expect(HttpStatusCode.OK).Json["fields"]!;

    [Fact]
    public async Task A_renamed_enum_field_or_list_of_enums_reads_from_its_new_key_and_is_not_written()
    {
        await using var host = await Hosts.StartAsync();
        var page = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main",
            extra: new JsonObject { ["status"] = "published", ["history"] = new JsonArray("inReview", "published") }));
        await ApplyNewerAsync(host, m =>
        {
            Rename(m, "landingPage", "status", "state");
            Rename(m, "landingPage", "history", "states");
        });
        await RekeyAsync(host, page, "status", "state", "versions", "published_documents");
        await RekeyAsync(host, page, "history", "states", "versions", "published_documents");

        async Task ReadsAsync()
        {
            foreach (var fields in new[] { (await Routes.ResolveAsync(host, "/")).Expect(HttpStatusCode.OK).Json["entry"]!["fields"]!, await DraftedAsync(host, page) })
            {
                Assert.Equal("published", (string?)fields["status"]);
                Assert.Equal(["inReview", "published"], JsonAssert.Strings(fields["history"]));
                Assert.False(fields.AsObject().ContainsKey("state") || fields.AsObject().ContainsKey("states"));
            }
        }
        await ReadsAsync();
        (await SetAsync(host, page, "status", "draft")).Problem(HttpStatusCode.ServiceUnavailable, "unavailable", "schemaAhead");
        (await SetAsync(host, page, "history", new JsonArray("draft"))).Problem(HttpStatusCode.ServiceUnavailable, "unavailable", "schemaAhead");

        // Other fields are written, and the renamed ones keep their values.
        (await SetAsync(host, page, "summary", "Who we are")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK);
        await ReadsAsync();
    }

    [Fact]
    public async Task A_components_renamed_field_reads_from_its_new_key_and_is_not_written()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var page = await Entries.CreateAndPublishAsync(host, Entries.Article("questions", "Questions", author, parent: root, extra: new JsonObject
        {
            ["sections"] = new JsonArray(
                new JsonObject { ["type"] = "hero", ["key"] = "h", ["fields"] = new JsonObject { ["headline"] = "Ask" } },
                new JsonObject
                {
                    ["type"] = "faq", ["key"] = "f",
                    ["fields"] = new JsonObject
                    {
                        ["items"] = new JsonArray(new JsonObject { ["type"] = "faqItem", ["key"] = "i", ["fields"] = new JsonObject { ["question"] = "Why?", ["answer"] = new JsonObject { ["$markdown"] = "Because." } } }),
                    },
                }),
        }));
        await ApplyNewerAsync(host, m =>
        {
            Rename(m, "faqItem", "question", "prompt");
            Rename(m, "hero", "headline", "title");
            SchemaPlanTests.Type(m, "hero")["titleField"] = "title";
        });
        await RekeyAsync(host, page, "question", "prompt", "versions", "published_documents");
        await RekeyAsync(host, page, "headline", "title", "versions", "published_documents");

        async Task ReadsAsync(string question)
        {
            foreach (var fields in new[] { (await Routes.ResolveAsync(host, "/en/questions", "docs")).Expect(HttpStatusCode.OK).Json["entry"]!["fields"]!, await DraftedAsync(host, page) })
            {
                var hero = fields["sections"]![0]!["fields"]!.AsObject();
                Assert.Equal("Ask", (string?)hero["headline"]);
                Assert.False(hero.ContainsKey("title"));
                var item = fields["sections"]![1]!["fields"]!["items"]![0]!["fields"]!.AsObject();
                Assert.Equal(question, (string?)item["question"]);
                Assert.False(item.ContainsKey("prompt"));
            }
        }
        await ReadsAsync("Why?");
        (await SetAsync(host, page, "sections[k:h].headline", "Answer")).Problem(HttpStatusCode.ServiceUnavailable, "unavailable", "schemaAhead");
        (await SetAsync(host, page, "sections[k:f].items[k:i].question", "How?")).Problem(HttpStatusCode.ServiceUnavailable, "unavailable", "schemaAhead");

        // Another field beside them is written, and they keep their values.
        (await SetAsync(host, page, "sections[k:f].items[k:i].answer", new JsonObject { ["$markdown"] = "So." })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK);
        await ReadsAsync("Why?");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_renamed_field_drafted_on_a_newer_host_reads_as_drafted_and_is_kept_by_an_edit_of_another(bool publishedSince)
    {
        await using var host = await Hosts.StartAsync();
        var page = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main", extra: new JsonObject { ["status"] = "inReview" }));
        (await SetAsync(host, page, "status", "published")).Expect(HttpStatusCode.OK);
        await ApplyNewerAsync(host, m => Rename(m, "landingPage", "status", "state"));
        // The draft is the newer host's; the version is from before the rename, or the newer host's too.
        await RekeyAsync(host, page, "status", "state", "drafts");
        await Database.ExecuteAsync(host, "UPDATE aronia.drafts SET changed_fields = ARRAY['state'] WHERE entry_id = $1::uuid", page);
        if (publishedSince)
        {
            await RekeyAsync(host, page, "status", "state", "versions", "published_documents");
        }

        Assert.Equal("published", (string?)(await DraftedAsync(host, page))["status"]);
        var edited = (await SetAsync(host, page, "summary", "Edited here")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(["status", "summary"], JsonAssert.Strings(edited["draft"]!["changedFields"]).Order(StringComparer.Ordinal));
        Assert.Equal("published", (string?)(await DraftedAsync(host, page))["status"]);
        (await host.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal("published", (string?)(await Routes.ResolveAsync(host, "/")).Json["entry"]!["fields"]!["status"]);
    }

    [Fact]
    public async Task A_conflict_on_a_field_drafted_before_its_rename_stays_until_it_is_resolved()
    {
        await using var host = await Hosts.StartAsync();
        var page = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "First", site: "main"));
        var changeset = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, page, changeset, new JsonObject { ["heading"] = "Theirs" })).Expect(HttpStatusCode.OK);
        (await SetAsync(host, page, "heading", "Mine")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
        // The draft as it was stored while heading was title.
        await RekeyAsync(host, page, "heading", "title", "drafts");
        await Database.ExecuteAsync(host, """
            UPDATE aronia.drafts SET changed_fields = ARRAY['title'], conflicts = replace(conflicts::text, '"heading"', '"title"')::jsonb WHERE entry_id = $1::uuid
            """, page);

        var edited = (await SetAsync(host, page, "summary", "Edited")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("heading", (string?)Assert.Single(edited["draft"]!["conflicts"]!.AsArray())!["field"]);
        (await host.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task A_draft_from_before_a_rename_still_reads_over_a_version_published_after_it()
    {
        // The other way round: this host's model has the rename (landingPage.heading was title).
        await using var host = await Hosts.StartAsync();
        var page = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Published", site: "main"));
        (await SetAsync(host, page, "heading", "Drafted")).Expect(HttpStatusCode.OK);
        await RekeyAsync(host, page, "heading", "title", "drafts");
        await Database.ExecuteAsync(host, "UPDATE aronia.drafts SET changed_fields = ARRAY['title'] WHERE entry_id = $1::uuid", page);

        Assert.Equal("Drafted", (string?)(await DraftedAsync(host, page))["heading"]);
        (await SetAsync(host, page, "summary", "Edited")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal("Drafted", (string?)(await Routes.ResolveAsync(host, "/")).Json["entry"]!["fields"]!["heading"]);
    }

    [Fact]
    public async Task A_typed_projection_reads_a_renamed_field_from_its_newer_key()
    {
        await using var host = await Hosts.StartAsync();
        var page = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main",
            extra: new JsonObject { ["summary"] = "Summary", ["status"] = "published" }));
        await ApplyNewerAsync(host, m => Rename(m, "landingPage", "status", "state"));
        await RekeyAsync(host, page, "status", "state", "versions", "published_documents");
        var site = await host.Services.GetRequiredService<SiteReaders>().OpenAsync(new ReadRequest { Site = "main", Locale = "en" }, cancellationToken: TestContext.Current.CancellationToken);
        var typed = await site.Query<LandingPage>().Where("id", Guid.Parse(page))
            .Select(p => new { p.Heading, p.Status, p.Summary }).ToListAsync(TestContext.Current.CancellationToken);
        var rest = (await host.Query.GetJson($"entries/{page}?site=main&select=heading,status,summary")).Expect(HttpStatusCode.OK);
        var item = Assert.Single(typed);
        Assert.Equal((PageStatus.Published, "Summary", "Home"), (item.Value.Status, item.Value.Summary, item.Value.Heading));
        var expected = (JsonObject)rest.Json.DeepClone();
        expected.Remove("meta");
        Assert.Equal(expected.ToJsonString(), item.Document.ToJsonString());
    }

    private static JsonObject Manifest() => JsonNode.Parse(TestModel.TestModel.ManifestJson)!.AsObject();

    private static void RemoveField(JsonObject manifest, string type, string key) =>
        RunningHostTests.Fields(manifest, type).Remove(RunningHostTests.Field(manifest, type, key));

    private static async Task<AroniaTestHost> NewerAsync(AroniaTestHost host, string hash, JsonObject manifest)
    {
        var newer = await RunningHostTests.Versioned.StartManifestAsync(host, hash, manifest);
        (await newer.Authoring.PostJson("schema/apply", new JsonObject { ["allowDestructive"] = true })).Expect(HttpStatusCode.OK);
        Assert.True(newer.Services.GetRequiredService<SchemaRegistry>().IsApplied);
        return newer;
    }

    [Fact]
    public async Task An_added_type_under_an_older_types_earlier_key_is_not_served_as_the_older_type()
    {
        await using var host = await AroniaTestHost.StartAsync<RunningHostTests.Versioned>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>());
        var manifest = Manifest();
        var added = (JsonObject)SchemaPlanTests.Type(manifest, "tag").DeepClone();
        added["key"] = "label";
        added["name"] = "Label";
        added.Remove("renamedFrom");
        foreach (var field in added["fields"]!.AsArray().OfType<JsonObject>().Where(f => (string?)f["key"] == "label"))
        {
            field["visibility"] = new JsonArray("members");
        }
        manifest["types"]!.AsArray().Add((JsonNode)added);
        string entry;
        await using (var newer = await NewerAsync(host, "sha256:label", manifest))
        {
            entry = await Entries.CreateAndPublishAsync(newer, new JsonObject
            {
                ["type"] = "label", ["locale"] = "en", ["fields"] = new JsonObject { ["label"] = "HiddenSecret" },
            });
        }
        await RunningHostTests.FollowAsync(host);
        Assert.True(host.Services.GetRequiredService<SchemaRegistry>().IsOlder);
        var byId = await host.Query.GetJson($"entries/{entry}?site=main&locale=en");
        byId.Expect(HttpStatusCode.NotFound);
        Assert.False(byId.Body!.ToJsonString().Contains("HiddenSecret", StringComparison.Ordinal));
        var list = await host.Query.GetJson("entries?site=main&type=label&locale=en");
        Assert.NotEqual(HttpStatusCode.OK, list.Status);
        Assert.False(list.Body!.ToJsonString().Contains("HiddenSecret", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("visibility")]
    [InlineData("personalData")]
    public async Task A_field_renamed_away_before_its_key_was_added_back_does_not_give_the_renamed_fields_value_to_an_anonymous_read(string rule)
    {
        await using var host = await AroniaTestHost.StartAsync<RunningHostTests.Versioned>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>());
        var renamed = Manifest();
        Rename(renamed, "landingPage", "summary", "lead");
        var lead = Field(renamed, "landingPage", "lead");
        if (rule == "visibility")
        {
            lead["visibility"] = new JsonArray("members");
        }
        else
        {
            lead["personalData"] = true;
        }
        await using (await NewerAsync(host, "sha256:renamed", renamed))
        {
        }
        var addedBack = (JsonObject)renamed.DeepClone();
        var summary = (JsonObject)Field(Manifest(), "landingPage", "summary").DeepClone();
        summary["key"] = "summary";
        summary.Remove("renamedFrom");
        RunningHostTests.Fields(addedBack, "landingPage").Add((JsonNode)summary);
        string entry;
        await using (var newer = await NewerAsync(host, "sha256:added-back", addedBack))
        {
            entry = await Entries.CreateAndPublishAsync(newer, new JsonObject
            {
                ["type"] = "landingPage", ["site"] = "main", ["locale"] = "en",
                ["fields"] = new JsonObject { ["slug"] = "home", ["heading"] = "Home", ["publishedOn"] = "2027-03-01", ["lead"] = "Secret" },
            });
        }
        await RunningHostTests.FollowAsync(host);
        Assert.True(host.Services.GetRequiredService<SchemaRegistry>().IsOlder);
        var reply = await host.Query.GetJson($"entries/{entry}?site=main&locale=en");
        reply.Expect(HttpStatusCode.OK);
        Assert.False(reply.Body!.ToJsonString().Contains("Secret", StringComparison.Ordinal));
        Assert.Null((string?)reply.Json["fields"]!["summary"]);
        var where = await host.Query.GetJson("entries?site=main&type=landingPage&locale=en&where[summary]=Secret");
        if (where.Status == HttpStatusCode.OK)
        {
            Assert.Empty(where.Json["items"]!.AsArray());
        }
        else
        {
            where.Problem(HttpStatusCode.BadRequest, "usage", "fieldHidden");
        }
    }

    [Theory]
    [InlineData("visibility")]
    [InlineData("personalData")]
    public async Task A_plain_objects_field_renamed_away_before_its_key_was_added_back_does_not_read_the_renamed_fields_value(string rule)
    {
        await using var host = await AroniaTestHost.StartAsync<RunningHostTests.Versioned>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>());
        var renamed = Manifest();
        var itemFields = renamed["objects"]!.AsArray().Single(o => (string?)o!["name"] == "LinkItem")!["fields"]!.AsArray();
        var label = itemFields.OfType<JsonObject>().Single(f => (string?)f["key"] == "label")!;
        label["key"] = "caption";
        label["renamedFrom"] = new JsonArray("label");
        if (rule == "visibility")
        {
            label["visibility"] = new JsonArray("members");
        }
        else
        {
            label["personalData"] = true;
        }
        await using (await NewerAsync(host, "sha256:renamed", renamed))
        {
        }
        var addedBack = (JsonObject)renamed.DeepClone();
        var newLabel = (JsonObject)label.DeepClone();
        newLabel["key"] = "label";
        newLabel.Remove("renamedFrom");
        newLabel.Remove("visibility");
        newLabel.Remove("personalData");
        newLabel["required"] = false;
        newLabel["nullable"] = true;
        addedBack["objects"]!.AsArray().Single(o => (string?)o!["name"] == "LinkItem")!["fields"]!.AsArray().Add((JsonNode)newLabel);
        string entry;
        await using (var newer = await NewerAsync(host, "sha256:added-back", addedBack))
        {
            entry = await Entries.CreateAndPublishAsync(newer, new JsonObject
            {
                ["type"] = "landingPage", ["site"] = "main", ["locale"] = "en",
                ["fields"] = new JsonObject
                {
                    ["slug"] = "home", ["heading"] = "Home", ["publishedOn"] = "2027-03-01",
                    ["links"] = new JsonArray(new JsonObject { ["key"] = "l1", ["fields"] = new JsonObject { ["caption"] = "HiddenSecret" } }),
                },
            });
        }
        await RunningHostTests.FollowAsync(host);
        Assert.True(host.Services.GetRequiredService<SchemaRegistry>().IsOlder);
        var reply = await host.Query.GetJson($"entries/{entry}?site=main&locale=en");
        reply.Expect(HttpStatusCode.OK);
        Assert.False(reply.Body!.ToJsonString().Contains("HiddenSecret", StringComparison.Ordinal));
        var nested = reply.Json["fields"]!["links"]![0]!["fields"]!;
        Assert.Null((string?)nested["label"]);
    }

    [Fact]
    public async Task A_host_on_the_model_that_removed_a_field_reads_and_refuses_its_renamed_field_after_the_key_is_reused()
    {
        EditedModel.Use(m => RemoveField(m, "landingPage", "tagline"));
        await using var host = await EditedModel.StartAsync();
        var page = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main",
            extra: new JsonObject { ["summary"] = "Before" }));
        var renamed = Manifest();
        RemoveField(renamed, "landingPage", "tagline");
        Rename(renamed, "landingPage", "summary", "tagline");
        renamed["hash"] = "sha256:newer";
        await Database.ExecuteAsync(host,
            "INSERT INTO aronia.schema_revisions (id, number, hash, manifest, plan, applied_at, applied_by) SELECT gen_random_uuid(), 2, 'sha256:newer', $1::jsonb, '{}', now(), applied_by FROM aronia.schema_revisions WHERE number = 1",
            renamed.ToJsonString());
        await host.Services.GetRequiredService<SchemaFollower>().FollowAsync(TestContext.Current.CancellationToken);
        Assert.True(host.Services.GetRequiredService<SchemaRegistry>().IsOlder);
        await RekeyAsync(host, page, "summary", "tagline");
        Assert.Equal("Before", (string?)(await DraftedAsync(host, page))["summary"]);
        (await SetAsync(host, page, "summary", "Changed")).Problem(HttpStatusCode.ServiceUnavailable, "unavailable", "schemaAhead");
    }

}
