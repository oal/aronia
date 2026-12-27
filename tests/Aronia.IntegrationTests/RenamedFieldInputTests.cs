using System.Net;
using System.Text.Json.Nodes;
using Aronia.TestModel;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// Entry input names a field by an earlier key (<c>RenamedFrom</c>) in every write operation, not only in
/// <c>entries.update</c>: plans, whole-part replacements, restores, conflict resolutions and keyed singletons.
/// </summary>
public sealed class RenamedFieldInputTests
{
    /// <summary>The test model with earlier keys on fields the test's writes and plans name.</summary>
    private sealed class RenamedModel : IContentModel
    {
        private const string Hash = "sha256:renamedinput0000000000000000000000000000000000000000000000000000";

        public static ContentModel Model { get; } = Make();

        private static ContentModel Make()
        {
            var manifest = JsonNode.Parse(TestModel.TestModel.ManifestJson)!.AsObject();
            Rename(manifest, "article", "heading", "title");
            Rename(manifest, "article", "publishedOn", "published");
            Rename(manifest, "article", "sections", "oldSections");
            Rename(manifest, "hero", "headline", "oldHeadline");
            Rename(manifest, "landingPage", "summary", "oldSummary");
            Rename(manifest, "panel", "key", "code");
            manifest["hash"] = Hash;
            var model = TestModel.TestModel.Model;
            return new ContentModel(manifest.ToJsonString(), Hash, model.Types, model.Sites);
        }

        private static void Rename(JsonObject manifest, string type, string field, params string[] from)
        {
            var target = SchemaPlanTests.Type(manifest, type)["fields"]!.AsArray().OfType<JsonObject>()
                .Single(f => (string?)f["key"] == field);
            target["renamedFrom"] = new JsonArray([.. from.Select(k => (JsonNode)k)]);
        }
    }

    private static Task<AroniaTestHost> StartAsync() =>
        AroniaTestHost.StartAsync<RenamedModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>());

    [Fact]
    public async Task Replacing_a_part_and_restoring_a_version_resolve_earlier_field_keys()
    {
        await using var host = await StartAsync();
        var (author, article) = await Entries.DocsRootAsync(host);
        var read = (await host.Authoring.GetJson($"entries/{article}?locale=en")).Expect(HttpStatusCode.OK).Json;
        var revision = (long)read["sys"]!["revision"]!;
        var replaced = (await host.Authoring.PutJson($"entries/{article}/parts/en", new JsonObject
        {
            ["fields"] = new JsonObject { ["slug"] = "home", ["title"] = "Replaced" },
            ["baseRevision"] = revision,
        })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("Replaced", (string?)replaced["entry"]!["fields"]!["heading"]);
        (await host.Authoring.PostJson($"entries/{article}/publish")).Expect(HttpStatusCode.OK);

        var first = (string)(await host.Authoring.GetJson($"entries/{article}/versions?locale=en&kind=published"))
            .Expect(HttpStatusCode.OK).Json["items"]![0]!["id"]!;
        (await host.Authoring.PatchJson($"entries/{article}", new JsonObject
        {
            ["locale"] = "en",
            ["set"] = new JsonObject { ["heading"] = "Second" },
        })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{article}/publish")).Expect(HttpStatusCode.OK);

        var restored = (await host.Authoring.PostJson($"entries/{article}/versions/{first}/restore", new JsonObject
        {
            ["fields"] = new JsonArray("title"),
            ["target"] = "shared",
        })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("Replaced", (string?)restored["entry"]!["fields"]!["heading"]);
    }

    [Fact]
    public async Task Resolving_a_conflict_names_the_field_by_its_earlier_key()
    {
        await using var host = await StartAsync();
        var page = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        var changeset = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "Conflict" }))
            .Expect(HttpStatusCode.Created).Json["id"]!;
        (await host.Authoring.PatchJson($"entries/{page}", new JsonObject
        {
            ["changeset"] = changeset,
            ["set"] = new JsonObject { ["heading"] = "Mine" },
        })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PatchJson($"entries/{page}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "Theirs" } }))
            .Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK);

        var resolved = (await host.Authoring.PostJson($"entries/{page}/conflicts", new JsonObject
        {
            ["changeset"] = changeset,
            ["resolutions"] = new JsonArray(new JsonObject { ["field"] = "title", ["take"] = "mine" }),
        })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("Mine", (string?)resolved["entry"]!["fields"]!["heading"]);
        JsonAssert.Empty(resolved["draft"]!["conflicts"]);
    }

    [Fact]
    public async Task Query_filters_and_sort_use_earlier_field_keys()
    {
        await using var host = await StartAsync();
        await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main", extra: new JsonObject { ["summary"] = "Alpha" }));
        await Entries.CreateAndPublishAsync(host, Entries.LandingPage("other", "Other", site: "main", parent: await Routes.EntryAtAsync(host, "/"),
            extra: new JsonObject { ["summary"] = "Beta" }));

        var filtered = (await host.Query.GetJson("entries?site=main&type=landingPage&where[oldSummary][eq]=Alpha&select=heading"))
            .Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.Equal("Home", (string?)Assert.Single(filtered)!["fields"]!["heading"]);
        var sorted = (await host.Query.GetJson("entries?site=main&type=landingPage&sort=oldSummary&select=heading"))
            .Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.Equal(["Home", "Other"], sorted.Select(i => (string?)i!["fields"]!["heading"]));

        var (_, article) = await Entries.DocsRootAsync(host);
        var selected = (await host.Query.GetJson($"entries/{article}?site=docs&select=heading,seo{{metaTitle}}"))
            .Expect(HttpStatusCode.OK).Json;
        var seo = selected["fields"]!["seo"]!;
        Assert.Equal((string?)seo["title"], (string?)seo["metaTitle"]);
    }

    [Fact]
    public async Task Plans_and_keyed_singletons_resolve_earlier_field_keys()
    {
        await using var host = await StartAsync();
        var (_, article) = await Entries.DocsRootAsync(host);
        var plan = JsonNode.Parse($$"""
            {
              "version": 1, "namespace": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f92",
              "steps": [
                { "set": "{{article}}", "locale": "en", "fields": { "title": "Plan title" } },
                { "create": "panel", "key": "footer", "site": "main", "fields": { "code": "footer", "heading": "Footer" } }
              ],
              "publish": false
            }
            """)!;
        var applied = (await host.Authoring.PostJson("plans/apply?dryRun=true", new JsonObject { ["plan"] = plan.DeepClone() }))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Empty(applied["warnings"]!.AsArray());
        var result = (await host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = plan.DeepClone() }))
            .Expect(HttpStatusCode.OK).Json;
        var changeset = (string)result["changeset"]!;
        var updated = (await host.Authoring.GetJson($"entries/{article}?locale=en&changeset={changeset}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("Plan title", (string?)updated["fields"]!["heading"]);
        var panel = (string)result["steps"]!.AsArray()[1]!["entry"]!;
        var panelFields = (await host.Authoring.GetJson($"entries/{panel}?changeset={changeset}")).Expect(HttpStatusCode.OK).Json["fields"]!;
        Assert.Equal("footer", (string?)panelFields["key"]);
        Assert.Equal("Footer", (string?)panelFields["heading"]);
    }
}
