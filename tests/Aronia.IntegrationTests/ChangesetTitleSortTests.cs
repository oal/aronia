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

    [Fact]
    public async Task Each_drafted_variant_is_matched_and_a_title_the_changeset_didnt_change_is_the_last_published()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        await Entries.CreateAndPublishAsync(host, Entries.Article("middle", "Middle", author, parent: root));
        var changeset = await Cs.CreateAsync(host, "Winter");

        // Two variants drafted: either title finds the entry, in whichever order they were written.
        foreach (var (first, second) in new[] { ("en", "nb"), ("nb", "en") })
        {
            var both = await Entries.CreateAsync(host, Entries.Article($"both-{first}", "Both", author, parent: root));
            (await host.Authoring.PostJson($"entries/{both}/locales", new JsonObject { ["locale"] = "nb", ["from"] = "en" })).Expect(HttpStatusCode.Created);
            foreach (var locale in new[] { first, second })
            {
                (await Cs.PatchAsync(host, both, changeset, new JsonObject { ["heading"] = $"Title {locale} {first}" }, locale)).Expect(HttpStatusCode.OK);
            }
            Assert.Equal([both], await IdsAsync($"type=article&q=title en {first}"));
            Assert.Equal([both], await IdsAsync($"type=article&sort=title&q=title nb {first}"));
        }

        // The changeset drafts the slug only; the heading is published anew after that, then the entry is unpublished.
        var renamed = await Entries.CreateAndPublishAsync(host, Entries.Article("renamed", "Zebra", author, parent: root));
        (await Cs.PatchAsync(host, renamed, changeset, new JsonObject { ["slug"] = "other" }, "en")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PatchJson($"entries/{renamed}?locale=en", new JsonObject { ["set"] = new JsonObject { ["heading"] = "Aardvark" } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{renamed}/publish")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostConfirmed($"entries/{renamed}/unpublish")).Expect(HttpStatusCode.OK);
        Assert.Equal(renamed, (await IdsAsync("type=article&sort=title"))[0]);
        Assert.Empty(await IdsAsync("type=article&q=zebra"));
        Assert.Equal([renamed], await IdsAsync("type=article&q=aardvark"));

        // The title is in the part the changeset doesn't draft (an author's name is shared, its bio isn't).
        var last = await Entries.CreateAndPublishAsync(host, Entries.Author("Zoe"));
        var gone = await Entries.CreateAndPublishAsync(host, Entries.Author("Aaron", "Writes."));
        (await host.Authoring.PostConfirmed($"entries/{gone}/unpublish")).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, gone, changeset, new JsonObject { ["bio"] = "Wrote." }, "en")).Expect(HttpStatusCode.OK);
        var authors = await IdsAsync("type=author&sort=title");
        Assert.Equal((gone, last), (authors[0], authors[^1]));

        async Task<string[]> IdsAsync(string query) =>
            [.. (await host.Authoring.GetJson($"entries?changeset={changeset}&{query}")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray().Select(i => (string)i!["id"]!)];
    }
}
