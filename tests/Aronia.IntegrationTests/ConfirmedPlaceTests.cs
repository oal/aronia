using System.Net;
using System.Text.Json.Nodes;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// The confirm token binds to where a page is placed (docs/spec/06-api.md#dry-runs): its parent and place, its addresses and its
/// effective visibility once published, none of which changes the page's own revisions.
/// </summary>
public sealed class ConfirmedPlaceTests
{
    private const string Token = "Aronia-Confirm-Token";

    private sealed record Tree(string Home, string Alpha, string Beta);

    private static async Task<Tree> TreeAsync(AroniaTestHost host)
    {
        var home = await Routes.PageAsync(host, "home");
        return new Tree(home, await Routes.PageAsync(host, "alpha", home), await Routes.PageAsync(host, "beta", home));
    }

    private static Task<string> DraftAsync(AroniaTestHost host, string slug, string parent) =>
        Entries.CreateAsync(host, Entries.LandingPage(slug, site: "main", parent: parent));

    private static async Task<string> TokenAsync(AroniaTestHost host, string url) =>
        (await host.Authoring.PostJson(url + "?dryRun=true")).Expect(HttpStatusCode.OK).Header(Token)!;

    private static Task<Reply> ConfirmAsync(AroniaTestHost host, string url, string token) =>
        host.Authoring.PostJson(url, null, r => r.Headers.Add(Token, token));

    private static async Task MoveAsync(AroniaTestHost host, string entry, JsonObject to) => (await Routes.MoveAsync(host, entry, to)).Expect(HttpStatusCode.OK);

    /// <summary>The token of a dry run before <paramref name="change"/> is refused after it, and a new one publishes.</summary>
    private static async Task StaleAfterAsync(AroniaTestHost host, string url, Func<Task> change)
    {
        var token = await TokenAsync(host, url);
        await change();
        (await ConfirmAsync(host, url, token)).Problem(HttpStatusCode.Conflict, "conflict", "approvalStale");
        (await ConfirmAsync(host, url, await TokenAsync(host, url))).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_page_moved_after_the_dry_run_makes_its_token_stale()
    {
        await using var host = await Hosts.StartAsync();
        var tree = await TreeAsync(host);
        var page = await DraftAsync(host, "page", tree.Alpha);
        await StaleAfterAsync(host, $"entries/{page}/publish", () => MoveAsync(host, page, new JsonObject { ["parent"] = tree.Beta }));
        Assert.Equal(page, await Routes.EntryAtAsync(host, "/beta/page"));
    }

    [Fact]
    public async Task A_page_moved_among_its_siblings_makes_its_token_stale_and_a_siblings_move_does_not()
    {
        await using var host = await Hosts.StartAsync();
        var tree = await TreeAsync(host);
        var first = await DraftAsync(host, "first", tree.Alpha);
        var page = await DraftAsync(host, "page", tree.Alpha);
        var other = await DraftAsync(host, "other", tree.Alpha);
        var url = $"entries/{page}/publish";

        var token = await TokenAsync(host, url);
        await MoveAsync(host, first, new JsonObject { ["parent"] = tree.Alpha, ["after"] = other });
        await MoveAsync(host, other, new JsonObject { ["parent"] = tree.Beta });
        await MoveAsync(host, tree.Beta, new JsonObject { ["parent"] = tree.Home, ["before"] = tree.Alpha });
        (await ConfirmAsync(host, url, token)).Expect(HttpStatusCode.OK);

        var last = await DraftAsync(host, "last", tree.Alpha);
        await StaleAfterAsync(host, $"entries/{last}/publish", () => MoveAsync(host, last, new JsonObject { ["parent"] = tree.Alpha, ["before"] = page }));
    }

    [Fact]
    public async Task A_page_above_it_moved_or_renamed_makes_the_token_stale()
    {
        await using var host = await Hosts.StartAsync();
        var tree = await TreeAsync(host);
        var section = await Routes.PageAsync(host, "section", tree.Alpha);
        var page = await DraftAsync(host, "page", section);
        await StaleAfterAsync(host, $"entries/{page}/publish", () => MoveAsync(host, section, new JsonObject { ["parent"] = tree.Beta }));
        Assert.Equal(page, await Routes.EntryAtAsync(host, "/beta/section/page"));

        var next = await DraftAsync(host, "next", section);
        await StaleAfterAsync(host, $"entries/{next}/publish", async () =>
        {
            (await host.Authoring.PatchJson($"entries/{section}", new JsonObject { ["set"] = new JsonObject { ["slug"] = "renamed" } })).Expect(HttpStatusCode.OK);
            (await host.Authoring.PostJson($"entries/{section}/publish")).Expect(HttpStatusCode.OK);
        });
        Assert.Equal(next, await Routes.EntryAtAsync(host, "/beta/renamed/next"));
    }

    [Fact]
    public async Task Another_visibility_above_the_page_makes_the_token_stale()
    {
        await using var host = await Hosts.StartAsync();
        var tree = await TreeAsync(host);
        var section = await Routes.PageAsync(host, "section", tree.Alpha);
        Task SetAsync(string visibility) => VisibilityAsync(host, tree.Alpha, visibility);

        var page = await DraftAsync(host, "page", section);
        await StaleAfterAsync(host, $"entries/{page}/publish", () => SetAsync("members"));
        var next = await DraftAsync(host, "next", section);
        await StaleAfterAsync(host, $"entries/{next}/publish", () => SetAsync("public"));
    }

    [Fact]
    public async Task A_changesets_token_binds_to_where_its_pages_are_placed()
    {
        await using var host = await Hosts.StartAsync();
        var tree = await TreeAsync(host);
        var section = await Routes.PageAsync(host, "section", tree.Alpha);
        async Task<string> ChangesetAsync(string slug)
        {
            var id = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = slug })).Expect(HttpStatusCode.Created).Json["id"]!;
            var page = Entries.LandingPage(slug, site: "main", parent: section);
            page["changeset"] = id;
            var above = await Entries.CreateAsync(host, page);
            var below = Entries.LandingPage("below", site: "main", parent: above);
            below["changeset"] = id;
            await Entries.CreateAsync(host, below);
            return $"changesets/{id}/publish";
        }

        await StaleAfterAsync(host, await ChangesetAsync("one"), () => MoveAsync(host, section, new JsonObject { ["parent"] = tree.Beta }));
        Assert.NotNull(await Routes.EntryAtAsync(host, "/beta/section/one/below"));
        await StaleAfterAsync(host, await ChangesetAsync("two"), () => VisibilityAsync(host, tree.Beta, "members"));

        var url = await ChangesetAsync("three");
        var token = await TokenAsync(host, url);
        await MoveAsync(host, tree.Alpha, new JsonObject { ["parent"] = tree.Home, ["after"] = tree.Beta });
        (await ConfirmAsync(host, url, token)).Expect(HttpStatusCode.OK);
    }

    private static async Task VisibilityAsync(AroniaTestHost host, string entry, string visibility) =>
        (await host.Authoring.PostConfirmed($"entries/{entry}/visibility", new JsonObject { ["visibility"] = new JsonArray(visibility) })).Expect(HttpStatusCode.OK);
}
