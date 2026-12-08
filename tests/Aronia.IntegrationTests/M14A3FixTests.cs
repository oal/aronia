using System.Net;
using System.Text.Json.Nodes;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// The M14-A3 verifier's findings (docs/spec/05-storage.md#drafted-places): a page without a placement keeps its place in
/// the shared draft's tree whatever happens to its drafts. Its parent and sort key are its drafted place, a row of its
/// own, so an edit undone, drafts.discard and a changeset publishing an invariant change (which rebases the shared draft
/// away) leave it where it was, and publishing it again puts it back there. Unpublishing the last locale leaves no empty
/// shared draft behind.
/// </summary>
public sealed class M14A3FixTests
{
    private static async Task<List<string>> TreeAsync(AroniaTestHost host, string site, string? root)
    {
        var page = (await host.Authoring.GetJson($"sites/{site}/tree?" + (root is null ? "depth=0" : $"root={root}&depth=1") + "&limit=100")).Expect(HttpStatusCode.OK).Json;
        return [.. page["items"]!.AsArray().Select(i => (string)i!["id"]!).Where(id => id != root)];
    }

    private static async Task<(string Author, string Other, string Root, string[] Articles)> ThreeArticlesAsync(AroniaTestHost host)
    {
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari", "Bio"));
        var other = await Entries.CreateAndPublishAsync(host, Entries.Author("Ola", "Bio2"));
        var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("root", site: "docs"));
        var articles = new string[3];
        for (var i = 0; i < 3; i++)
        {
            articles[i] = await Entries.CreateAndPublishAsync(host, Entries.Article($"a{i}", $"A{i}", author, parent: root, locale: "en"));
        }
        return (author, other, root, articles);
    }

    private static Task<Reply> UnpublishLastLocaleAsync(AroniaTestHost host, string entry) =>
        host.Authoring.PostConfirmed($"entries/{entry}/unpublish", new JsonObject { ["locales"] = new JsonArray("en") });

    [Fact]
    public async Task A_changeset_publishing_an_invariant_change_of_a_page_unplaced_by_its_last_locale_keeps_its_place()
    {
        await using var host = await Hosts.StartAsync();
        var (_, other, root, articles) = await ThreeArticlesAsync(host);
        var (x, y, z) = (articles[0], articles[1], articles[2]);
        (await UnpublishLastLocaleAsync(host, x)).Expect(HttpStatusCode.OK);
        Assert.Equal([x, y, z], await TreeAsync(host, "docs", root));

        var cs = await Cs.CreateAsync(host, "Edit");
        (await Cs.PatchAsync(host, x, cs, new JsonObject { ["author"] = new JsonObject { ["id"] = other } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{cs}/publish")).Expect(HttpStatusCode.OK);

        Assert.DoesNotContain(x, await TreeAsync(host, "docs", null));
        Assert.Equal([x, y, z], await TreeAsync(host, "docs", root));
        (await host.Authoring.PostJson($"entries/{x}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal([x, y, z], await TreeAsync(host, "docs", root));
    }

    [Fact]
    public async Task Discarding_or_undoing_an_invariant_edit_of_a_page_unplaced_by_its_last_locale_keeps_its_place()
    {
        await using var host = await Hosts.StartAsync();
        var (author, other, root, articles) = await ThreeArticlesAsync(host);
        var (x, y, w) = (articles[0], articles[1], articles[2]);
        (await UnpublishLastLocaleAsync(host, x)).Expect(HttpStatusCode.OK);
        (await UnpublishLastLocaleAsync(host, y)).Expect(HttpStatusCode.OK);
        Assert.Equal([x, y, w], await TreeAsync(host, "docs", root));

        // x: an invariant edit, then the shared draft discarded.
        (await host.Authoring.PatchJson($"entries/{x}", new JsonObject { ["set"] = new JsonObject { ["author"] = other } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostConfirmed($"entries/{x}/drafts/discard", new JsonObject())).Expect(HttpStatusCode.OK);
        // y: an invariant edit, then set back (the draft changes nothing again, and goes).
        (await host.Authoring.PatchJson($"entries/{y}", new JsonObject { ["set"] = new JsonObject { ["author"] = other } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PatchJson($"entries/{y}", new JsonObject { ["set"] = new JsonObject { ["author"] = author } })).Expect(HttpStatusCode.OK);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.drafts WHERE entry_id = ANY($1) AND locale = '' AND changeset_id IS NULL",
            new[] { Guid.Parse(x), Guid.Parse(y) }));

        var top = await TreeAsync(host, "docs", null);
        Assert.DoesNotContain(x, top);
        Assert.DoesNotContain(y, top);
        Assert.Equal([x, y, w], await TreeAsync(host, "docs", root));
        (await host.Authoring.PostJson($"entries/{y}/publish")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{x}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal([x, y, w], await TreeAsync(host, "docs", root));
    }

    [Fact]
    public async Task A_never_published_page_keeps_its_place_through_an_edit_undone_and_a_discard()
    {
        await using var host = await Hosts.StartAsync();
        var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("root", site: "docs"));
        var a = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("a", "A", site: "docs", parent: root));
        var draft = await Entries.CreateAsync(host, Entries.LandingPage("d", "D", site: "docs", parent: root).Also(x => x["before"] = a));
        var b = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("b", "B", site: "docs", parent: root));
        Assert.Equal([draft, a, b], await TreeAsync(host, "docs", root));

        (await host.Authoring.PatchJson($"entries/{draft}", new JsonObject { ["set"] = new JsonObject { ["summary"] = "Changed" } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PatchJson($"entries/{draft}", new JsonObject { ["unset"] = new JsonArray("summary") })).Expect(HttpStatusCode.OK);
        Assert.Equal([draft, a, b], await TreeAsync(host, "docs", root));
        (await host.Authoring.PostConfirmed($"entries/{draft}/drafts/discard", new JsonObject())).Expect(HttpStatusCode.OK);
        Assert.Equal([draft, a, b], await TreeAsync(host, "docs", root));
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.draft_places WHERE entry_id = $1 AND parent_id = $2",
            Guid.Parse(draft), Guid.Parse(root)));
    }

    [Fact]
    public async Task Unpublishing_the_last_locale_leaves_no_empty_shared_draft_and_no_changed_status()
    {
        await using var host = await Hosts.StartAsync();
        var (_, _, root, articles) = await ThreeArticlesAsync(host);
        var x = articles[1];
        (await UnpublishLastLocaleAsync(host, x)).Expect(HttpStatusCode.OK);

        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.drafts WHERE entry_id = $1 AND locale = '' AND changeset_id IS NULL", Guid.Parse(x)));
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.draft_places WHERE entry_id = $1 AND parent_id = $2 AND sort_key IS NOT NULL",
            Guid.Parse(x), Guid.Parse(root)));
        var changed = (await host.Authoring.GetJson("entries?type=article&status=changed")).Expect(HttpStatusCode.OK).Json;
        Assert.DoesNotContain(changed["items"]!.AsArray(), i => (string?)i!["id"] == x);
        Assert.Equal(articles, await TreeAsync(host, "docs", root));

        // Published again, the page is placed where it was and its drafted place is spent.
        (await host.Authoring.PostJson($"entries/{x}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(articles, await TreeAsync(host, "docs", root));
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.draft_places WHERE entry_id = $1", Guid.Parse(x)));
    }

    [Fact]
    public async Task A_page_unplaced_in_a_changeset_and_deleted_and_restored_keeps_its_place()
    {
        await using var host = await Hosts.StartAsync();
        var (_, _, root, articles) = await ThreeArticlesAsync(host);
        var x = articles[1];
        var cs = await Cs.CreateAsync(host, "Take down");
        (await host.Authoring.PostJson($"entries/{x}/unpublish", new JsonObject { ["locales"] = new JsonArray("en"), ["changeset"] = cs })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{cs}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(articles, await TreeAsync(host, "docs", root));

        (await host.Authoring.PostConfirmed($"entries/{x}/delete")).Expect(HttpStatusCode.OK);
        Assert.Equal([articles[0], articles[2]], await TreeAsync(host, "docs", root));
        (await host.Authoring.PostConfirmed($"entries/{x}/restore")).Expect(HttpStatusCode.OK);
        Assert.Equal(articles, await TreeAsync(host, "docs", root));
    }
}
