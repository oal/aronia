using System.Net;
using System.Text.Json.Nodes;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// A changeset that drafts only a variant of an entry never published has no draft document of it (its shared fields are
/// neither published nor drafted there). Sorting and filtering by title read the title its row shows all the same.
/// </summary>
public sealed class ChangesetTitleSortTests
{
    [Fact]
    public async Task A_variant_drafted_without_its_shared_fields_is_sorted_and_found_by_the_title_shown()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var published = await Entries.CreateAndPublishAsync(host, Entries.Article("middle", "Middle", author, parent: root));
        var drafted = await Entries.CreateAsync(host, Entries.Article("drafted", "Zebra", author, parent: root));
        var changeset = await Cs.CreateAsync(host, "Winter");
        (await Cs.PatchAsync(host, drafted, changeset, new JsonObject { ["heading"] = "Aardvark" }, "en")).Expect(HttpStatusCode.OK);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.draft_documents WHERE layer_id = $1", Guid.Parse(changeset)));

        Assert.Equal([drafted, root, published], await TitlesAsync("sort=title"));
        Assert.Equal([published, root, drafted], await TitlesAsync("sort=-title"));
        Assert.Equal([drafted, root, published], await TitlesAsync("sort=title&locale=en"));
        Assert.Equal([drafted], await TitlesAsync("sort=title&q=aardv"));
        Assert.Equal([drafted], await TitlesAsync("q=aardv"));

        // A page at a time, the cursor carries the same key.
        var first = (await host.Authoring.GetJson($"entries?type=article&changeset={changeset}&sort=title&limit=1")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(drafted, (string?)first["items"]![0]!["id"]);
        Assert.Equal([root, published], await TitlesAsync($"sort=title&cursor={Uri.EscapeDataString((string)first["next"]!)}"));

        async Task<string[]> TitlesAsync(string query) =>
            [.. (await host.Authoring.GetJson($"entries?type=article&changeset={changeset}&{query}")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray().Select(i => (string)i!["id"]!)];
    }
}
