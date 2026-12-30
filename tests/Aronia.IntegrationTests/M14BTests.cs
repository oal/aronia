using System.Net;
using System.Text.Json.Nodes;
using Aronia.Media.NetVips;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>
/// M14-B (docs/spec/13-admin.md#assets): where-used a page at a time in a layer, with the other entry's summary; an
/// asset's file on entries.find's rows; and the M14-A4 verifier's delete warning about unplaced children, in the shared
/// draft and recorded in a changeset, with the count on the deleted page's row.
/// </summary>
public sealed class M14BTests : IDisposable
{
    private readonly string _blobs = Directory.CreateTempSubdirectory("aronia-blobs-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_blobs, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static async Task<JsonArray> UsesAsync(AroniaTestHost host, string entry, string query = "")
    {
        var reply = (await host.Authoring.GetJson($"entries/{entry}/references{query}")).Expect(HttpStatusCode.OK).Json;
        return reply["items"]!.AsArray();
    }

    [Fact]
    public async Task Where_used_pages_through_the_layer_with_draft_titles_and_leaves_out_other_changesets_and_deleted_entries()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var published = new List<string> { root };
        for (var i = 0; i < 2; i++)
        {
            published.Add(await Entries.CreateAndPublishAsync(host, Entries.Article($"a{i}", $"Article {i}", author, parent: root)));
        }
        var drafted = await Entries.CreateAsync(host, Entries.Article("draft", "Only a draft", author, parent: root));
        var deleted = await Entries.CreateAsync(host, Entries.Article("gone", "Gone", author, parent: root));
        (await host.Authoring.PostJson($"entries/{deleted}/delete", new JsonObject { ["target"] = "shared" })).Expect(HttpStatusCode.OK);
        var changeset = await Cs.CreateAsync(host, "Elsewhere");
        var body = Entries.Article("in-changeset", "In a changeset", author, parent: root);
        body["changeset"] = changeset;
        var inChangeset = await Entries.CreateAsync(host, body);

        // The shared drafts' view: the three published articles (published and, for none, a draft) and the draft-only
        // one; neither the deleted article nor the changeset's.
        var all = await UsesAsync(host, author, "?limit=200");
        var from = all.Select(i => (string)i!["from"]!["id"]!).Distinct().ToList();
        Assert.Equal(published.Append(drafted).Order(), from.Order());
        var draftItem = all.Single(i => (string)i!["from"]!["id"]! == drafted)!;
        Assert.Null((string?)draftItem["from"]!["sys"]!["title"]);
        Assert.Equal("Only a draft", (string?)draftItem["summary"]!["title"]);
        Assert.Equal("unpublished", (string?)draftItem["summary"]!["status"]);

        // A page at a time, in a stable order, every row once.
        var paged = new List<string>();
        string? cursor = null;
        do
        {
            var page = (await host.Authoring.GetJson($"entries/{author}/references?limit=2" + (cursor is null ? "" : $"&cursor={cursor}"))).Expect(HttpStatusCode.OK).Json;
            Assert.True(page["items"]!.AsArray().Count <= 2);
            paged.AddRange(page["items"]!.AsArray().Select(i => $"{i!["from"]!["id"]}|{i["draft"]}|{i["path"]}"));
            cursor = (string?)page["next"];
        }
        while (cursor is not null);
        Assert.Equal(all.Select(i => $"{i!["from"]!["id"]}|{i["draft"]}|{i["path"]}"), paged);

        // The changeset's view adds its own drafts.
        var inLayer = await UsesAsync(host, author, $"?changeset={changeset}&limit=200");
        var item = inLayer.Single(i => (string)i!["from"]!["id"]! == inChangeset)!;
        Assert.Equal(changeset, (string?)item["changeset"]);
        Assert.Equal("In a changeset", (string?)item["summary"]!["title"]);

        // Published only: the three live articles.
        Assert.Equal(published.Order(), (await UsesAsync(host, author, "?published=true")).Select(i => (string)i!["from"]!["id"]!).Order());

        (await host.Authoring.GetJson($"entries/{author}/references?cursor=nonsense")).Problem(HttpStatusCode.BadRequest, "usage", "badCursor");
        (await host.Authoring.GetJson($"entries/{author}/references?limit=201")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
    }

    [Fact]
    public async Task Find_rows_of_assets_carry_their_file_and_focal_point()
    {
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>().UseFileSystemBlobs(_blobs).UseNetVips());
        var upload = (await MediaTests.UploadAsync(host, MediaTests.Jpeg(640, 480), "Lake view.jpg")).Expect(HttpStatusCode.Created).Json;
        var sha = (string)upload["blob"]!["sha256"]!;
        var asset = await Entries.CreateAsync(host, new JsonObject
        {
            ["type"] = "image",
            ["fields"] = new JsonObject { ["blob"] = new JsonObject { ["sha256"] = sha, ["focalPoint"] = new JsonObject { ["x"] = 0.25, ["y"] = 0.75 } }, ["alt"] = "A lake at dawn" },
        });
        var found = (await host.Authoring.GetJson("entries?mediaType=image/*&q=lake")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        var row = Assert.Single(found)!;
        Assert.Equal(asset, (string?)row["id"]);
        var file = row["asset"]!;
        Assert.Equal(sha, (string?)file["sha256"]);
        Assert.Equal("image/jpeg", (string?)file["mediaType"]);
        Assert.Equal(640, (int)file["width"]!);
        Assert.Equal(480, (int)file["height"]!);
        Assert.True((long)file["size"]! > 0);
        Assert.Equal(0.25, (double)file["focalPoint"]!["x"]!);
        Assert.Equal(0.75, (double)file["focalPoint"]!["y"]!);

        // Other types have none.
        var author = await Entries.CreateAsync(host, Entries.Author("Kari"));
        var authorRow = (await host.Authoring.GetJson("entries?type=author")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray().Single(i => (string)i!["id"]! == author)!;
        Assert.Null(authorRow["asset"]);
    }

    [Fact]
    public async Task Find_says_whether_an_asset_has_anything_beside_its_file()
    {
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>().UseFileSystemBlobs(_blobs).UseNetVips());
        var upload = (await MediaTests.UploadAsync(host, MediaTests.Jpeg(64, 48), "Hut.jpg")).Expect(HttpStatusCode.Created).Json;
        var asset = await Entries.CreateAsync(host, new JsonObject { ["type"] = "image", ["fields"] = new JsonObject { ["blob"] = new JsonObject { ["sha256"] = (string)upload["blob"]!["sha256"]! } } });
        async Task<bool> DescribedAsync(string query = "") =>
            (bool)Assert.Single((await host.Authoring.GetJson($"entries?type=image&editedBy=me{query}")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray())!["asset"]!["described"]!;
        async Task SetAsync(JsonObject set) =>
            (await host.Authoring.PatchJson($"entries/{asset}", new JsonObject { ["target"] = "shared", ["set"] = set })).Expect(HttpStatusCode.OK);

        Assert.False(await DescribedAsync());
        // A focal point is the file's, and half a description is one.
        await SetAsync(new JsonObject { ["blob"] = new JsonObject { ["sha256"] = (string)upload["blob"]!["sha256"]!, ["focalPoint"] = new JsonObject { ["x"] = 0.25, ["y"] = 0.75 } } });
        Assert.False(await DescribedAsync());
        await SetAsync(new JsonObject { ["alt"] = "A red" });
        Assert.True(await DescribedAsync());

        // Taken off the site, it still says so.
        (await host.Authoring.PostJson($"entries/{asset}/publish", new JsonObject())).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{asset}/unpublish", new JsonObject())).Expect(HttpStatusCode.OK);
        Assert.True(await DescribedAsync("&status=draft"));
    }

    [Fact]
    public async Task Deleting_a_page_warns_about_its_unplaced_children_now_and_in_a_changeset_and_its_deleted_row_counts_them()
    {
        await using var host = await Hosts.StartAsync();
        var home = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        var parent = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("parent", "Parent", site: "main", parent: home));
        var u1 = await Entries.CreateAsync(host, Entries.LandingPage("u1", "U1", site: "main", parent: parent));
        var u2 = await Entries.CreateAsync(host, Entries.LandingPage("u2", "U2", site: "main", parent: parent));
        var lone = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("lone", "Lone", site: "main", parent: home));

        // Recorded in a changeset: the same warning.
        var changeset = await Cs.CreateAsync(host, "Tidy up");
        var recorded = (await host.Authoring.PostJson($"entries/{parent}/delete", new JsonObject { ["changeset"] = changeset })).Expect(HttpStatusCode.OK).Json;
        var inChangeset = Assert.Single(recorded["warnings"]!.AsArray())!;
        Assert.Equal("unplacedChildren", (string?)inChangeset["code"]);
        Assert.Equal(2, (int)inChangeset["count"]!);
        (await host.Authoring.PostConfirmed($"changesets/{changeset}/abandon")).Expect(HttpStatusCode.OK);

        // In the shared draft: the dry run says so, and so does the real call.
        var dry = (await host.Authoring.PostJson($"entries/{parent}/delete?dryRun=true", new JsonObject { ["target"] = "shared" })).Expect(HttpStatusCode.OK).Json;
        var warning = Assert.Single(dry["warnings"]!.AsArray())!;
        Assert.Equal("unplacedChildren", (string?)warning["code"]);
        Assert.Equal(2, (int)warning["count"]!);
        Assert.Equal([u1, u2], JsonAssert.Strings(warning["entries"]));
        Assert.Contains("2 pages under it", (string?)warning["message"], StringComparison.Ordinal);
        var done = (await host.Authoring.PostJson($"entries/{parent}/delete", new JsonObject { ["target"] = "shared" })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("unplacedChildren", (string?)Assert.Single(done["warnings"]!.AsArray())!["code"]);

        // A page without unplaced children deletes without it.
        var plain = (await host.Authoring.PostJson($"entries/{lone}/delete", new JsonObject { ["target"] = "shared" })).Expect(HttpStatusCode.OK).Json;
        Assert.Empty(plain["warnings"]!.AsArray());

        // The deleted filter's rows count the pages a deleted parent hides.
        var rows = (await host.Authoring.GetJson("entries?deleted=true&site=main")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.Equal(2, (int)rows.Single(r => (string)r!["id"]! == parent)!["unplacedChildren"]!);
        Assert.Null(rows.Single(r => (string)r!["id"]! == lone)!["unplacedChildren"]);
    }

    [Fact]
    public async Task An_autosave_checkpoint_of_an_unplaced_page_records_its_drafted_place_not_its_drafts_old_parent()
    {
        await using var host = await Hosts.StartAsync();
        var home = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        var a = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("a", "A", site: "main", parent: home));
        var b = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("b", "B", site: "main", parent: home));
        var page = await Entries.CreateAsync(host, Entries.LandingPage("p", "P", site: "main", parent: a));
        (await host.Authoring.PostJson($"entries/{page}/move", new JsonObject { ["parent"] = b })).Expect(HttpStatusCode.OK);
        host.Clock.Advance(TimeSpan.FromMinutes(15));
        (await host.Authoring.PatchJson($"entries/{page}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "P2" } })).Expect(HttpStatusCode.OK);
        var parent = await Database.ScalarTextAsync(host,
            "SELECT parent_id::text FROM aronia.versions WHERE entry_id = $1::uuid AND kind = 'checkpoint' AND reason = 'autosave' ORDER BY number DESC LIMIT 1", page);
        Assert.Equal(b, parent);
    }
}
