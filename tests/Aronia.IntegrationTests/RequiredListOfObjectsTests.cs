using System.Net;
using System.Text.Json.Nodes;
using Aronia.Schema;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>
/// A required list of plain objects behaves like every other required list: drafts may leave it empty, publishing needs
/// an item, and generated serializers and typed plans write and read it.
/// </summary>
public sealed class RequiredListOfObjectsTests
{
    private const string Hash = "sha256:requiredlinks00000000000000000000";

    /// <summary>The test model with <c>landingPage.links</c> required and without a default.</summary>
    private sealed class RequiredLinksModel : IContentModel
    {
        public static ContentModel Model { get; } = Make();

        private static ContentModel Make()
        {
            var manifest = JsonNode.Parse(TestModel.TestModel.ManifestJson)!.AsObject();
            var links = SchemaPlanTests.Type(manifest, "landingPage")["fields"]!.AsArray().Single(f => (string?)f!["key"] == "links")!;
            links["required"] = true;
            links["default"] = null;
            manifest["hash"] = Hash;
            var model = TestModel.TestModel.Model;
            return new ContentModel(manifest.ToJsonString(), Hash, model.Types, model.Sites);
        }
    }

    private static JsonArray Links(string label) =>
        [new JsonObject { ["fields"] = new JsonObject { ["label"] = label } }];

    [Fact]
    public async Task A_required_list_of_plain_objects_is_checked_on_save_and_publish_and_works_in_typed_plans()
    {
        await using var host = await AroniaTestHost.StartAsync<RequiredLinksModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>());

        var created = (await host.Authoring.PostJson("entries", Entries.LandingPage("home", "Home", site: "main"))).Expect(HttpStatusCode.Created);
        Assert.Contains(created.Json["warnings"]!.AsArray(), w => (string?)w!["code"] == "requiredMissing" && (string?)w["path"] == "/fields/links");
        var id = (string)created.Json["entry"]!["id"]!;
        var missing = (await host.Authoring.PostJson($"entries/{id}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "requiredMissing");
        Assert.Contains(missing["errors"]!.AsArray(), e => (string?)e!["pointer"] == "/fields/links");

        var empty = (await host.Authoring.PatchJson($"entries/{id}", new JsonObject { ["set"] = new JsonObject { ["links"] = new JsonArray() } })).Expect(HttpStatusCode.OK);
        Assert.Contains(empty.Json["warnings"]!.AsArray(), w => (string?)w!["code"] == "requiredMissing" && (string?)w["path"] == "/fields/links");
        (await host.Authoring.PostJson($"entries/{id}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "requiredMissing");

        (await host.Authoring.PatchJson($"entries/{id}", new JsonObject { ["set"] = new JsonObject { ["links"] = Links("Docs") } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        var published = (await host.Query.GetJson("sites/main/resolve?path=/")).Expect(HttpStatusCode.OK);
        Assert.Equal("Docs", (string?)published.Json["entry"]!["fields"]!["links"]![0]!["fields"]!["label"]);

        var plan = host.Plan("Typed required links");
        plan.Create("child", new TestModel.LandingPage
        {
            Heading = "Child",
            PublishedOn = new DateOnly(2027, 3, 1),
            Links = [new TestModel.LinkItem { Label = "Typed" }],
        }, site: "main", parent: Guid.Parse(id), slug: "child");
        plan.Publish();
        var applied = await host.ApplyAsync(plan);
        Assert.True(applied.Published);
        var child = (await host.Query.GetJson("sites/main/resolve?path=/child")).Expect(HttpStatusCode.OK);
        Assert.Equal("Typed", (string?)child.Json["entry"]!["fields"]!["links"]![0]!["fields"]!["label"]);
    }
}
