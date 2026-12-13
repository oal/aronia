using System.Net;
using System.Text.Json.Nodes;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// What the admin reads about visibility (M20-D, docs/spec/13-admin.md#visibility-m20): the tree's effective visibility
/// per page in the view (a changeset that makes a section members-only shows its pages members-only there, and only
/// there), entries.find's own visibility, and changesets.diff's visibility row with the pages it changes and whether it
/// widens.
/// </summary>
public sealed class VisibilityAdminReadsTests
{
    private static JsonObject Node(JsonNode tree, string id) => (JsonObject)tree["items"]!.AsArray().Single(i => (string?)i!["id"] == id)!;

    private static string Text(JsonNode? node) => node?.ToJsonString() ?? "null";

    [Fact]
    public async Task A_section_made_members_only_in_a_changeset_shows_its_pages_restricted_there_and_its_review_counts_the_widening_back()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var section = await Entries.CreateAndPublishAsync(host, Entries.Article("members", "Members", author, parent: root));
        var pages = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            pages.Add(await Entries.CreateAndPublishAsync(host, Entries.Article($"page-{i}", $"Page {i}", author, parent: section)));
        }
        var changeset = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "Members area" })).Expect(HttpStatusCode.Created).Json["id"]!;

        // The dry run names the four pages that narrow; narrowing applies without a confirm token.
        var dry = (await host.Authoring.PostJson($"entries/{section}/visibility?dryRun=true", new JsonObject { ["visibility"] = new JsonArray("members"), ["changeset"] = changeset }))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Equal(4, (int)dry["visibility"]!["count"]!);
        Assert.False((bool)dry["visibility"]!["widens"]!);
        (await host.Authoring.PostJson($"entries/{section}/visibility", new JsonObject { ["visibility"] = new JsonArray("members"), ["changeset"] = changeset })).Expect(HttpStatusCode.OK);

        // The changeset's tree: the section and its pages are members-only, the section's change marked; the shared tree is unchanged.
        var inChangeset = (await host.Authoring.GetJson($"sites/docs/tree?changeset={changeset}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("""[["members"]]""", Text(Node(inChangeset, section)["effectiveVisibility"]));
        Assert.True((bool)Node(inChangeset, section)["visibilityChanged"]!);
        Assert.Equal("""["members"]""", Text(Node(inChangeset, section)["visibility"]));
        foreach (var page in pages)
        {
            Assert.Equal("""[["members"]]""", Text(Node(inChangeset, page)["effectiveVisibility"]));
            Assert.False((bool)Node(inChangeset, page)["visibilityChanged"]!);
        }
        Assert.Equal("[]", Text(Node(inChangeset, root)["effectiveVisibility"]));
        // Below the section (the walk's root has its parent above the page): its pages still inherit.
        var below = (await host.Authoring.GetJson($"sites/docs/tree?changeset={changeset}&root={pages[0]}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("""[["members"]]""", Text(Node(below, pages[0])["effectiveVisibility"]));
        var shared = (await host.Authoring.GetJson("sites/docs/tree")).Expect(HttpStatusCode.OK).Json;
        Assert.All(shared["items"]!.AsArray(), i => Assert.Equal("[]", Text(i!["effectiveVisibility"])));
        Assert.False((bool)Node(shared, section)["visibilityChanged"]!);

        // entries.find: the section's own visibility in the changeset's view, marked as changed there.
        var found = (await host.Authoring.GetJson($"entries?changeset={changeset}&type=article&limit=50")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        var summary = found.Single(i => (string?)i!["id"] == section)!;
        Assert.Equal("""["members"]""", Text(summary["visibility"]));
        Assert.True((bool)summary["visibilityChanged"]!);

        // access.mine: content.visibility is one of a type's permissions, as the admin's hint reads it (the panel is
        // read-only without it).
        var access = (await host.Authoring.GetJson("access")).Expect(HttpStatusCode.OK).Json;
        var articleAccess = access["sites"]!.AsArray().Single(x => (string?)x!["site"] == "docs")!["types"]!.AsArray().Single(x => (string?)x!["type"] == "article")!;
        Assert.Contains("content.visibility", articleAccess["permissions"]!.AsArray().Select(x => (string?)x));

        // entries.get: marked as changed in the changeset's read, not in the shared draft's.
        var read = (await host.Authoring.GetJson($"entries/{section}?changeset={changeset}")).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)read["sys"]!["visibilityChanged"]!);
        var sharedRead = (await host.Authoring.GetJson($"entries/{section}")).Expect(HttpStatusCode.OK).Json;
        Assert.False((bool)sharedRead["sys"]!["visibilityChanged"]!);
        Assert.Null(found.Single(i => (string?)i!["id"] == pages[0])!["visibility"]);

        // The review's row: narrowing four pages.
        var diff = (await host.Authoring.GetJson($"changesets/{changeset}/diff")).Expect(HttpStatusCode.OK).Json;
        var row = diff["entries"]!.AsArray().Single(e => (string?)e!["entry"] == section)!;
        Assert.Contains(row["changes"]!.AsArray(), c => (string?)c!["kind"] == "visibility");
        Assert.Equal("""["public"]""", Text(row["visibility"]!["before"]));
        Assert.Equal("""["members"]""", Text(row["visibility"]!["after"]));
        Assert.False((bool)row["visibility"]!["widens"]!);
        Assert.Equal(4, (int)row["visibility"]!["count"]!);

        // Published, then made public again in another changeset: the review shows it widening four pages.
        (await host.Authoring.PostConfirmed($"changesets/{changeset}/publish", new JsonObject())).Expect(HttpStatusCode.OK);
        var again = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "Open it" })).Expect(HttpStatusCode.Created).Json["id"]!;
        (await host.Authoring.PostConfirmed($"entries/{section}/visibility", new JsonObject { ["visibility"] = new JsonArray("public"), ["changeset"] = again })).Expect(HttpStatusCode.OK);
        var widening = (await host.Authoring.GetJson($"changesets/{again}/diff")).Expect(HttpStatusCode.OK).Json["entries"]!.AsArray().Single(e => (string?)e!["entry"] == section)!;
        Assert.True((bool)widening["visibility"]!["widens"]!);
        Assert.Equal(4, (int)widening["visibility"]!["count"]!);
        Assert.Equal("[]", Text(widening["visibility"]!["pages"]!.AsArray().Single(p => (string?)p!["entry"] == pages[2])!["after"]));
        var openTree = (await host.Authoring.GetJson($"sites/docs/tree?changeset={again}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("[]", Text(Node(openTree, pages[1])["effectiveVisibility"]));
        var liveTree = (await host.Authoring.GetJson("sites/docs/tree")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("""[["members"]]""", Text(Node(liveTree, pages[1])["effectiveVisibility"]));
        Assert.Null(Node(liveTree, pages[1])["visibility"]);
    }
}
