using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Testing;
using Aronia.Reading;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>
/// A host on an older model beside a database a newer model was applied to (docs/spec/04-schema.md#applying-plans): the test
/// model is the older one, and the newer one is its manifest with fields renamed, applied as a newer host would have, with
/// the content stored the way that host stores it.
/// </summary>
public sealed class OlderHostTests
{
    private static JsonObject Field(JsonObject manifest, string type, string key) =>
        (JsonObject)SchemaPlanTests.Type(manifest, type)["fields"]!.AsArray().Single(f => (string?)f!["key"] == key)!;

    private static void Rename(JsonObject manifest, string type, string from, string to)
    {
        var field = Field(manifest, type, from);
        field["key"] = to;
        field["renamedFrom"] = new JsonArray(from);
    }

    /// <summary>Records a newer manifest, and takes it in as a host that starts on the database does.</summary>
    private static async Task ApplyNewerAsync(AroniaTestHost host, Action<JsonObject> edit)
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
}
