using System.Net;
using System.Text.Json.Nodes;
using Aronia.Search;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// A [Title] field that is blank is no title (#669): clearing a published entry's title gives null on every read,
/// never "" or only spaces.
/// </summary>
public sealed class BlankTitleTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("")]
    [InlineData(" \t\n")]
    public async Task A_cleared_title_is_null_in_entries_get_find_tree_and_search(string blank)
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var id = await Entries.CreateAndPublishAsync(host, Entries.Article("page", "A title", author, parent: root, extra: new JsonObject { ["summary"] = "Findable" }));
        (await Cs.PatchAsync(host, id, null, new JsonObject { ["heading"] = blank }, "en")).Expect(HttpStatusCode.OK);

        var read = await Cs.EntryAsync(host, id);
        Assert.Null(read["sys"]!["title"]);

        var listed = (await host.Authoring.GetJson("entries?type=article&site=docs&limit=50")).Expect(HttpStatusCode.OK)
            .Json["items"]!.AsArray().Single(i => (string?)i!["id"] == id)!;
        Assert.Null(listed["title"]);

        var tree = (await host.Authoring.GetJson("sites/docs/tree?limit=50")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.Null(tree.Single(i => (string?)i!["id"] == id)!["title"]);

        await host.Services.GetRequiredService<SearchIndexer>().RunAsync(Ct);
        var hits = (await host.Authoring.GetJson("entries/search?q=Findable")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.Null(hits.Single(i => (string?)i!["entry"]!["id"] == id)!["entry"]!["title"]);
    }
}
