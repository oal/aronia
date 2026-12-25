using System.Net;
using System.Text.Json.Nodes;
using Aronia.Schema;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>
/// The <c>crossSite</c> refusal for a shared entry's required reference (docs/spec/03-content-model.md#entries):
/// its hint names the target's site and keeps "point it to a shared entry" only when the target's type can be shared.
/// </summary>
public sealed class CrossSiteHintTests
{
    /// <summary>The test model with a required reference to a page and one to an author (a type that may be shared) on its author type.</summary>
    private sealed class SharedReferenceModel : IContentModel
    {
        private const string Hash = "sha256:sharedrefs0000000000000000000";

        public static ContentModel Model { get; } = Make();

        private static ContentModel Make()
        {
            var manifest = JsonNode.Parse(TestModel.TestModel.ManifestJson)!.AsObject();
            var fields = SchemaPlanTests.Type(manifest, "author")["fields"]!.AsArray();
            fields.Add(new JsonObject
            {
                ["key"] = "topic", ["kind"] = "ref", ["format"] = null, ["required"] = true, ["nullable"] = false,
                ["localized"] = false, ["default"] = null, ["constraints"] = new JsonObject(), ["builtIn"] = false,
                ["targets"] = new JsonArray("landingPage"),
            });
            fields.Add(new JsonObject
            {
                ["key"] = "mentor", ["kind"] = "ref", ["format"] = null, ["required"] = true, ["nullable"] = false,
                ["localized"] = false, ["default"] = null, ["constraints"] = new JsonObject(), ["builtIn"] = false,
                ["targets"] = new JsonArray("author"),
            });
            manifest["hash"] = Hash;
            var model = TestModel.TestModel.Model;
            return new ContentModel(manifest.ToJsonString(), Hash, model.Types, model.Sites);
        }
    }

    [Fact]
    public async Task A_shared_entry_refusal_names_the_targets_site_and_suggests_a_shared_target_only_when_it_can_be_one()
    {
        await using var host = await AroniaTestHost.StartAsync<SharedReferenceModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>());
        var page = (string)(await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "landingPage", ["site"] = "main",
            ["fields"] = new JsonObject { ["slug"] = "topic", ["heading"] = "Topic", ["publishedOn"] = "2027-03-01" },
        })).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
        var siteAuthor = (string)(await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "author", ["site"] = "main", ["fields"] = new JsonObject { ["name"] = "Site author" },
        })).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;

        // A page always belongs to a site: there is no shared target to suggest, and the site is the one to create in.
        var pageProblem = (await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "author", ["fields"] = new JsonObject { ["name"] = "Quote of a page", ["topic"] = page },
        })).Problem(HttpStatusCode.UnprocessableEntity, "validation", "crossSite");
        Assert.Contains("'topic' is required, so it can't point to", (string?)pageProblem["detail"], StringComparison.Ordinal);
        var pageHint = (string?)pageProblem["hint"];
        Assert.Contains("Create the entry in the site 'main' (set `site`)", pageHint, StringComparison.Ordinal);
        Assert.DoesNotContain("shared entry", pageHint, StringComparison.Ordinal);

        // An author type may be shared, so pointing at a shared author stays a suggestion beside creating in main.
        var entryProblem = (await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "author", ["fields"] = new JsonObject { ["name"] = "Quote of an author", ["mentor"] = siteAuthor },
        })).Problem(HttpStatusCode.UnprocessableEntity, "validation", "crossSite");
        Assert.Contains("'mentor' is required, so it can't point to", (string?)entryProblem["detail"], StringComparison.Ordinal);
        var entryHint = (string?)entryProblem["hint"];
        Assert.Contains("Create the entry in the site 'main' (set `site`)", entryHint, StringComparison.Ordinal);
        Assert.Contains("point it to a shared entry", entryHint, StringComparison.Ordinal);
    }
}
