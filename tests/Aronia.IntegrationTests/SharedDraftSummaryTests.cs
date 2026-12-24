using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Content;
using Aronia.Media.NetVips;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>
/// M15-A: in a changeset's view, an entry that exists only as a never-published shared draft (the changeset holds no
/// draft of it) is summarised from its shared draft, marked <c>layer: "shared"</c>, in entries.find (its title, file,
/// locales, the title sort and the media-type filter), entries.search, sites.tree and where used; once the changeset
/// holds a draft of it, the summary is the changeset's own.
/// </summary>
public sealed class SharedDraftSummaryTests : IDisposable
{
    private readonly string _blobs = Directory.CreateTempSubdirectory("aronia-blobs-").FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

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

    private Task<AroniaTestHost> StartWithBlobsAsync() =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>().UseFileSystemBlobs(_blobs).UseNetVips());

    private static async Task<string> ImageAsync(AroniaTestHost host, string fileName, int width, string? alt = null)
    {
        var upload = (await MediaTests.UploadAsync(host, MediaTests.Jpeg(width, 48), fileName)).Expect(HttpStatusCode.Created).Json;
        var fields = new JsonObject { ["blob"] = new JsonObject { ["sha256"] = (string)upload["blob"]!["sha256"]! } };
        if (alt is not null)
        {
            fields["alt"] = alt;
        }
        return await Entries.CreateAsync(host, new JsonObject { ["type"] = "image", ["fields"] = fields });
    }

    private static List<string?> Ids(JsonNode page) => [.. page["items"]!.AsArray().Select(i => (string?)i!["id"])];

    private static JsonObject Row(JsonNode page, string id) =>
        (JsonObject)page["items"]!.AsArray().Single(i => (string?)i!["id"] == id)!;

    [Fact]
    public async Task A_changeset_lists_an_entry_that_exists_only_as_a_shared_draft_from_that_draft()
    {
        await using var host = await StartWithBlobsAsync();
        var published = await ImageAsync(host, "published.jpg", 64, "A published lake");
        (await host.Authoring.PostJson($"entries/{published}/publish")).Expect(HttpStatusCode.OK);
        var drafted = await ImageAsync(host, "drafted.jpg", 65, "Birches by the water");
        var untitled = await ImageAsync(host, "untitled-upload.jpg", 66);
        var changeset = await Cs.CreateAsync(host, "Spring");

        var page = (await host.Authoring.GetJson($"entries?type=image&changeset={changeset}&limit=50")).Expect(HttpStatusCode.OK).Json;
        var row = Row(page, drafted);
        Assert.Equal("Birches by the water", (string?)row["title"]);
        Assert.Equal("shared", (string?)row["layer"]);
        Assert.Equal("drafted.jpg", (string?)row["asset"]!["name"]);
        Assert.Equal(["en"], JsonAssert.Strings(row["locales"]));
        Assert.Equal("unpublished", (string?)row["status"]);
        Assert.Equal("untitled-upload.jpg", (string?)Row(page, untitled)["title"]);
        // The published one is the changeset's view of what is published.
        Assert.Null(Row(page, published)["layer"]);
        Assert.Equal("A published lake", (string?)Row(page, published)["title"]);
        // The shared draft's own view marks nothing.
        var shared = (await host.Authoring.GetJson("entries?type=image&limit=50")).Expect(HttpStatusCode.OK).Json;
        Assert.All(shared["items"]!.AsArray(), i => Assert.Null(i!["layer"]));

        // The title sort reads the same titles (the keys' published view falls back too): "a published lake", "birches by
        // the water", "untitled-upload.jpg" (an asset without a title goes by its file).
        var byTitle = (await host.Authoring.GetJson($"entries?type=image&changeset={changeset}&sort=title&limit=50")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal([published, drafted, untitled], Ids(byTitle));
        var descending = (await host.Authoring.GetJson($"entries?type=image&changeset={changeset}&sort=-title&limit=50")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal([untitled, drafted, published], Ids(descending));
        // Paged one at a time, the walk agrees.
        var walked = new List<string?>();
        string? cursor = null;
        do
        {
            var one = (await host.Authoring.GetJson($"entries?type=image&changeset={changeset}&sort=title&limit=1" + (cursor is null ? "" : $"&cursor={cursor}"))).Expect(HttpStatusCode.OK).Json;
            walked.AddRange(one["items"]!.AsArray().Select(i => (string?)i!["id"]));
            cursor = (string?)one["next"];
        }
        while (cursor is not null);
        Assert.Equal([published, drafted, untitled], walked);
        // The media-type filter reads the shared draft's file.
        var images = (await host.Authoring.GetJson($"entries?type=image&changeset={changeset}&mediaType=image/*&limit=50")).Expect(HttpStatusCode.OK).Json;
        Assert.Contains(drafted, Ids(images));
        // A title text finds it (the shared draft documents were always searched by q).
        var found = (await host.Authoring.GetJson($"entries?type=image&changeset={changeset}&q=birches")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("shared", (string?)Row(found, drafted)["layer"]);

        // Full-text search in the changeset's view finds it in its shared draft.
        await host.Services.GetRequiredService<Aronia.Search.SearchIndexer>().RunAsync(Ct);
        var hits = (await host.Authoring.GetJson($"entries/search?q=birches&changeset={changeset}")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        var hit = Assert.Single(hits)!;
        Assert.Equal(drafted, (string?)hit["entry"]!["id"]);
        Assert.Equal("shared", (string?)hit["entry"]!["layer"]);
        Assert.Contains("Birches", (string?)hit["snippet"]!["text"], StringComparison.Ordinal);
        Assert.Equal("untitled-upload.jpg",
            (string?)Assert.Single((await host.Authoring.GetJson($"entries/search?q=untitled-upload.jpg&changeset={changeset}")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray())!["entry"]!["title"]);

        // Added to the changeset, it is the changeset's own: its draft, no marker.
        (await host.Authoring.PostJson($"changesets/{changeset}/entries", new JsonObject { ["entry"] = drafted })).Expect(HttpStatusCode.OK);
        var after = (await host.Authoring.GetJson($"entries?type=image&changeset={changeset}&limit=50")).Expect(HttpStatusCode.OK).Json;
        Assert.Null(Row(after, drafted)["layer"]);
        Assert.Equal("Birches by the water", (string?)Row(after, drafted)["title"]);
        Assert.Equal("drafted.jpg", (string?)Row(after, drafted)["asset"]!["name"]);
    }

    [Fact]
    public async Task A_changeset_that_deletes_a_shared_draft_only_entry_doesnt_show_it_from_the_shared_draft()
    {
        await using var host = await StartWithBlobsAsync();
        var drafted = await ImageAsync(host, "drafted.jpg", 65, "Birches by the water");
        var other = await ImageAsync(host, "other.jpg", 66, "Aspens");
        var changeset = await Cs.CreateAsync(host, "Spring");
        (await host.Authoring.PostJson($"entries/{drafted}/delete", new JsonObject { ["changeset"] = changeset })).Expect(HttpStatusCode.OK);

        // entries.find: the deleted one isn't read from the shared draft (no marker, no title of the shared draft's).
        var page = (await host.Authoring.GetJson($"entries?type=image&changeset={changeset}&limit=50")).Expect(HttpStatusCode.OK).Json;
        if (page["items"]!.AsArray().Any(i => (string?)i!["id"] == drafted))
        {
            var row = Row(page, drafted);
            Assert.Null(row["layer"]);
            Assert.NotEqual("Birches by the water", (string?)row["title"]);
        }
        Assert.Equal("shared", (string?)Row(page, other)["layer"]);
        // The title sort agrees: the deleted one doesn't sort by the shared draft's title.
        var byTitle = (await host.Authoring.GetJson($"entries?type=image&changeset={changeset}&sort=title&limit=50")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(other, Ids(byTitle)[0]);
        var titled = (await host.Authoring.GetJson($"entries?type=image&changeset={changeset}&q=birches")).Expect(HttpStatusCode.OK).Json;
        Assert.All(titled["items"]!.AsArray(), i => Assert.Null(i!["layer"]));

        // entries.search in the changeset's view doesn't find it through its shared draft.
        await host.Services.GetRequiredService<Aronia.Search.SearchIndexer>().RunAsync(Ct);
        var hits = (await host.Authoring.GetJson($"entries/search?q=birches&changeset={changeset}")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.DoesNotContain(hits, h => (string?)h!["entry"]!["id"] == drafted);
        // The shared draft itself still has it.
        var shared = (await host.Authoring.GetJson("entries/search?q=birches")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.Contains(shared, h => (string?)h!["entry"]!["id"] == drafted);
    }

    [Fact]
    public async Task The_tree_and_where_used_in_a_changeset_name_pages_that_exist_only_as_shared_drafts()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var page = await Entries.CreateAsync(host, Entries.Article("draft-only", "Only drafted", author, parent: root));
        var changeset = await Cs.CreateAsync(host, "Spring");

        var tree = (await host.Authoring.GetJson($"sites/docs/tree?changeset={changeset}&depth=2")).Expect(HttpStatusCode.OK).Json;
        var node = tree["items"]!.AsArray().Single(i => (string?)i!["id"] == page)!;
        Assert.Equal("Only drafted", (string?)node["title"]);
        Assert.Equal("shared", (string?)node["layer"]);
        Assert.Equal(root, (string?)node["parent"]);
        var rootNode = tree["items"]!.AsArray().Single(i => (string?)i!["id"] == root)!;
        Assert.Null(rootNode["layer"]);

        // The author's incoming references in the changeset's view include the shared draft's, named from it.
        var used = (await host.Authoring.GetJson($"entries/{author}/references?changeset={changeset}")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        var item = used.Single(i => (string?)i!["from"]!["id"] == page)!;
        Assert.Equal("Only drafted", (string?)item["summary"]!["title"]);
        Assert.Equal("shared", (string?)item["summary"]!["layer"]);
    }

    [Fact]
    public async Task A_never_published_entrys_title_is_keyed_for_changesets_and_found_by_search()
    {
        await using var host = await StartWithBlobsAsync();
        var drafted = await ImageAsync(host, "lake.jpg", 64, "Lake");
        var untitled = await ImageAsync(host, "old-draft.jpg", 65);
        var changeset = await Cs.CreateAsync(host, "Spring");
        await host.Services.GetRequiredService<Aronia.Search.SearchIndexer>().RunAsync(Ct);

        Assert.Equal(SortKeys.Of("Lake", "en"), await Database.ScalarTextAsync(host, "SELECT title_key FROM aronia.entry_find_keys WHERE NOT shared AND locale = '' AND entry_id = $1::uuid", drafted));
        Assert.Equal("old-draft.jpg", await Database.ScalarTextAsync(host, "SELECT doc -> 'sys' ->> 'title' FROM aronia.draft_documents WHERE entry_id = $1::uuid", untitled));
        Assert.Equal(SortKeys.Of("old-draft.jpg", "en"), await Database.ScalarTextAsync(host, "SELECT title_key FROM aronia.entry_find_keys WHERE shared AND locale = '' AND entry_id = $1::uuid", untitled));
        var hit = Assert.Single((await host.Authoring.GetJson("entries/search?q=old-draft.jpg")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray())!;
        Assert.Equal(untitled, (string?)hit["entry"]!["id"]);
        var byTitle = (await host.Authoring.GetJson($"entries?type=image&changeset={changeset}&sort=title")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal([drafted, untitled], Ids(byTitle));
    }
}
