using System.Net;
using System.Text.Json.Nodes;
using Npgsql;
using Aronia.TestStorage;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// The M14-A2 verifier's findings (docs/spec/13-admin.md#content, ADR 0022's lock order): a move's confirm token binds to
/// the routes its dry run listed; creates under one parent take turns choosing a key (the placement lock), and a move
/// beside siblings that share a key anyway re-keys them; a page unplaced by unpublishing its last locale keeps its parent
/// and place; deleting and restoring, and abandoning a changeset, leave the shared tree's order as it was.
/// </summary>
public sealed class M14A2FixTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The children of a page in the shared draft's tree (or a changeset's), every page, paged by <paramref name="limit"/>.</summary>
    private static async Task<List<string>> TreeAsync(AroniaTestHost host, string site, string root, int limit = 200, string? changeset = null)
    {
        var all = new List<string>();
        string? cursor = null;
        var guard = 0;
        do
        {
            var page = (await host.Authoring.GetJson($"sites/{site}/tree?root={root}&depth=1&limit={limit}" +
                (changeset is null ? "" : "&changeset=" + changeset) + (cursor is null ? "" : "&cursor=" + cursor))).Expect(HttpStatusCode.OK).Json;
            all.AddRange(page["items"]!.AsArray().Select(i => (string)i!["id"]!));
            cursor = (string?)page["next"];
        }
        while (cursor is not null && ++guard < 100);
        return [.. all.Where(id => id != root)];
    }

    private static async Task<List<string>> PublishedAsync(AroniaTestHost host, string root)
    {
        var reply = (await host.Query.GetJson($"sites/main/tree?root={root}&depth=1&limit=100")).Expect(HttpStatusCode.OK);
        return [.. reply.Json["items"]!.AsArray().Skip(1).Select(i => (string)i!["id"]!)];
    }

    private static async Task<object?> ScalarAsync(AroniaTestHost host, string sql)
    {
        await using var connection = await TestDb.OpenAsync(host);
        return await connection.ScalarAsync("SET search_path = aronia, public; " + sql);
    }

    /// <summary>How many unplaced pages under the parent share a draft key with another.</summary>
    private static async Task<long> TiedDraftKeysAsync(AroniaTestHost host, string parent) => (long)(await ScalarAsync(host,
        "SELECT count(d.sort_key) - count(DISTINCT d.sort_key) FROM draft_places d " +
        $"WHERE d.parent_id = '{parent}' AND NOT EXISTS (SELECT 1 FROM placements p WHERE p.entry_id = d.entry_id)"))!;

    /// <summary>Gives the pages one shared draft key, as two creates that chose a key at once used to.</summary>
    private static async Task TieAsync(AroniaTestHost host, string key, params string[] pages)
    {
        var ids = string.Join(",", pages.Select(p => $"'{p}'"));
        await ScalarAsync(host, $"UPDATE draft_places SET sort_key = '{key}' WHERE entry_id IN ({ids})");
        // The sites' tree reads the places from the find keys.
        await Database.ExecuteAsync(host, TestDb.Either(
            $"SET search_path = aronia, public; SELECT refresh_entry_find_keys(ARRAY[{ids}]::uuid[], '{{}}')",
            $"UPDATE entry_find_keys SET tree_key = '{key}' WHERE tree_key IS NOT NULL AND entry_id IN ({ids})"));
    }

    private static List<string> Placed(List<string> order, string page, string? before = null, string? after = null)
    {
        var result = order.Where(p => p != page).ToList();
        result.Insert(before is not null ? result.IndexOf(before) : result.IndexOf(after!) + 1, page);
        return result;
    }

    [Fact]
    public async Task Parallel_creates_under_one_parent_get_keys_of_their_own_and_a_move_beside_them_works()
    {
        await using var host = await Hosts.StartAsync();
        var home = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main"));
        var a = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("a", "A", site: "main", parent: home));

        var replies = await Task.WhenAll(Enumerable.Range(0, 12)
            .Select(i => host.Authoring.PostJson("entries", Entries.LandingPage($"c{i}", $"C{i}", site: "main", parent: home))));
        Assert.All(replies, r => r.Expect(HttpStatusCode.Created));
        Assert.Equal(0L, await TiedDraftKeysAsync(host, home));

        // And in a changeset: its creates take turns too.
        var changeset = await Cs.CreateAsync(host, "Many");
        var inChangeset = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(i => host.Authoring.PostJson("entries", Entries.LandingPage($"d{i}", $"D{i}", site: "main", parent: home).Also(x => x["changeset"] = changeset))));
        Assert.All(inChangeset, r => r.Expect(HttpStatusCode.Created));
        Assert.Equal(0L, await ScalarAsync(host,
            $"SELECT count(*) - count(DISTINCT payload ->> 'sortKey') FROM changes WHERE changeset_id = '{changeset}' AND kind = 'create'"));

        var order = await TreeAsync(host, "main", home);
        Assert.Equal(13, order.Count);
        var middle = order[6];
        (await host.Authoring.PostConfirmed($"entries/{a}/move", new JsonObject { ["after"] = middle })).Expect(HttpStatusCode.OK);
        Assert.Equal(Placed(order, a, after: middle), await TreeAsync(host, "main", home));
    }

    [Fact]
    public async Task A_move_beside_siblings_that_share_a_key_re_keys_them_in_the_trees_order()
    {
        await using var host = await Hosts.StartAsync();
        var home = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main"));
        var a = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("a", "A", site: "main", parent: home));
        var u1 = await Entries.CreateAsync(host, Entries.LandingPage("u1", "U1", site: "main", parent: home));
        var u2 = await Entries.CreateAsync(host, Entries.LandingPage("u2", "U2", site: "main", parent: home));
        var u3 = await Entries.CreateAsync(host, Entries.LandingPage("u3", "U3", site: "main", parent: home));
        await TieAsync(host, "zzzz", u1, u2, u3);

        // The tree pages through tied pages as it lists them (key, then id).
        var full = await TreeAsync(host, "main", home);
        Assert.Equal(full, await TreeAsync(host, "main", home, 1));
        Assert.Equal(full, await TreeAsync(host, "main", home, 2));
        var tied = full.Skip(1).ToList();

        // A published page before the middle one of three tied pages: they get keys of their own, in the order shown.
        var dry = await host.Authoring.PostJson($"entries/{a}/move?dryRun=true", new JsonObject { ["before"] = tied[1] });
        dry.Expect(HttpStatusCode.OK);
        (await host.Authoring.PostConfirmed($"entries/{a}/move", new JsonObject { ["before"] = tied[1] })).Expect(HttpStatusCode.OK);
        var afterMove = Placed(full, a, before: tied[1]);
        Assert.Equal(afterMove, await TreeAsync(host, "main", home));
        Assert.Equal(0L, await TiedDraftKeysAsync(host, home));

        // An unplaced page after a tied one.
        await TieAsync(host, "zzzz", u1, u2, u3);
        var again = await TreeAsync(host, "main", home);
        var last = again.Where(p => p != a).ToList();
        (await host.Authoring.PostJson($"entries/{last[^1]}/move", new JsonObject { ["after"] = last[^3] })).Expect(HttpStatusCode.OK);
        Assert.Equal(Placed(again, last[^1], after: last[^3]), await TreeAsync(host, "main", home));

        // Publishing all three leaves no tie among the placed pages.
        var shown = await TreeAsync(host, "main", home);
        foreach (var u in new[] { u3, u1, u2 })
        {
            (await host.Authoring.PostJson($"entries/{u}/publish")).Expect(HttpStatusCode.OK);
        }
        Assert.Equal(shown, await PublishedAsync(host, home));
    }

    [Fact]
    public async Task A_move_in_a_changeset_re_keys_its_own_page_that_shares_a_key_with_a_shared_drafts_page()
    {
        await using var host = await Hosts.StartAsync();
        var home = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main"));
        var a = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("a", "A", site: "main", parent: home));
        var b = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("b", "B", site: "main", parent: home));
        var changeset = await Cs.CreateAsync(host, "Beside");

        // A create after a in the changeset and one after a in the shared draft choose the same key (each layer sees
        // its own pages): the changeset's page shows first.
        var mine = (string)(await host.Authoring.PostJson("entries",
            Entries.LandingPage("mine", "Mine", site: "main", parent: home).Also(x => { x["changeset"] = changeset; x["after"] = a; })))
            .Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
        var shared = await Entries.CreateAsync(host, Entries.LandingPage("shared", "Shared", site: "main", parent: home).Also(x => x["after"] = a));
        Assert.Equal([a, mine, shared, b], await TreeAsync(host, "main", home, changeset: changeset));

        // b goes after the changeset's page: between it and the shared draft's page, which keeps its key.
        (await host.Authoring.PostJson($"entries/{b}/move", new JsonObject { ["after"] = mine, ["changeset"] = changeset })).Expect(HttpStatusCode.OK);
        Assert.Equal([a, mine, b, shared], await TreeAsync(host, "main", home, changeset: changeset));
        Assert.Equal([a, shared, b], await TreeAsync(host, "main", home));
        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal([a, mine, b], await PublishedAsync(host, home));

        // Two shared draft pages that share a key stay a refusal from a changeset (it doesn't write the shared draft).
        var v1 = await Entries.CreateAsync(host, Entries.LandingPage("v1", "V1", site: "main", parent: home));
        var v2 = await Entries.CreateAsync(host, Entries.LandingPage("v2", "V2", site: "main", parent: home));
        await TieAsync(host, "zzzzzz", v1, v2);
        var next = await Cs.CreateAsync(host, "Tied");
        (await host.Authoring.PostJson($"entries/{a}/move", new JsonObject { ["after"] = v1, ["changeset"] = next }))
            .Problem(HttpStatusCode.Conflict, "conflict", "noRoomBetween");
        (await host.Authoring.PostJson($"changesets/{next}/entries", new JsonObject { ["entry"] = v1 })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{next}/entries", new JsonObject { ["entry"] = v2 })).Expect(HttpStatusCode.OK);
        var tree = await TreeAsync(host, "main", home, 1, changeset: next);
        Assert.Equal(tree.Count, tree.Distinct().Count());
        (await host.Authoring.PostJson($"changesets/{next}/publish")).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_moves_confirm_token_goes_stale_when_the_routes_its_dry_run_listed_change()
    {
        await using var host = await Hosts.StartAsync();
        var home = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main"));
        var docs = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("docs", site: "main", parent: home));
        var guides = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("guides", site: "main", parent: home));

        // A child published under the page after the dry run: the move would change two URLs, not the one it showed.
        var move = new JsonObject { ["parent"] = docs };
        var dry = (await host.Authoring.PostJson($"entries/{guides}/move?dryRun=true", move)).Expect(HttpStatusCode.OK);
        Assert.Equal(1, (int)dry.Json["moved"]!["total"]!);
        var token = dry.Header("Aronia-Confirm-Token")!;
        await Entries.CreateAndPublishAsync(host, Entries.LandingPage("intro", site: "main", parent: guides));
        (await host.Authoring.PostJson($"entries/{guides}/move", move, r => r.Headers.Add("Aronia-Confirm-Token", token)))
            .Problem(HttpStatusCode.Conflict, "conflict", "approvalStale");
        Assert.Equal([docs, guides], await PublishedAsync(host, home));

        // The target parent renamed and published after the dry run: the new URLs differ.
        var other = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("other", site: "main", parent: home));
        var move2 = new JsonObject { ["parent"] = other };
        var dry2 = (await host.Authoring.PostJson($"entries/{docs}/move?dryRun=true", move2)).Expect(HttpStatusCode.OK);
        Assert.Contains(dry2.Json["moved"]!["routes"]!.AsArray(), r => (string?)r!["to"] == "/other/docs");
        var token2 = dry2.Header("Aronia-Confirm-Token")!;
        (await host.Authoring.PatchJson($"entries/{other}", new JsonObject { ["set"] = new JsonObject { ["slug"] = "renamed" } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{other}/publish")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{docs}/move", move2, r => r.Headers.Add("Aronia-Confirm-Token", token2)))
            .Problem(HttpStatusCode.Conflict, "conflict", "approvalStale");

        // Nothing changed since the dry run: the token holds.
        var dry3 = (await host.Authoring.PostJson($"entries/{docs}/move?dryRun=true", move2)).Expect(HttpStatusCode.OK);
        var real = (await host.Authoring.PostJson($"entries/{docs}/move", move2, r => r.Headers.Add("Aronia-Confirm-Token", dry3.Header("Aronia-Confirm-Token")!)))
            .Expect(HttpStatusCode.OK);
        Assert.Contains(real.Json["moved"]!["routes"]!.AsArray(), r => (string?)r!["to"] == "/renamed/docs");
    }

    [Fact]
    public async Task Abandoning_deleting_and_restoring_leave_the_shared_trees_order()
    {
        await using var host = await Hosts.StartAsync();
        var home = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main"));
        var a = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("a", "A", site: "main", parent: home));
        var b = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("b", "B", site: "main", parent: home));
        var c = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("c", "C", site: "main", parent: home));
        var u = await Entries.CreateAsync(host, Entries.LandingPage("u", "U", site: "main", parent: home).Also(x => x["after"] = a));
        Assert.Equal([a, u, b, c], await TreeAsync(host, "main", home));

        var cs = await Cs.CreateAsync(host, "Abandon");
        (await host.Authoring.PostJson($"entries/{u}/move", new JsonObject { ["after"] = c, ["changeset"] = cs })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson("entries", Entries.LandingPage("p", "P", site: "main", parent: home).Also(x => { x["changeset"] = cs; x["before"] = a; })))
            .Expect(HttpStatusCode.Created);
        (await host.Authoring.PostConfirmed($"changesets/{cs}/abandon")).Expect(HttpStatusCode.OK);
        Assert.Equal([a, u, b, c], await TreeAsync(host, "main", home));

        (await host.Authoring.PostConfirmed($"entries/{b}/delete")).Expect(HttpStatusCode.OK);
        Assert.Equal([a, u, c], await TreeAsync(host, "main", home));
        (await host.Authoring.PostConfirmed($"entries/{b}/restore")).Expect(HttpStatusCode.OK);
        Assert.Equal([a, u, b, c], await TreeAsync(host, "main", home));

        (await host.Authoring.PostConfirmed($"entries/{u}/delete")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostConfirmed($"entries/{u}/restore")).Expect(HttpStatusCode.OK);
        Assert.Equal([a, u, b, c], await TreeAsync(host, "main", home));

        // The last page deleted, a new one created where it was (it gets the key the deleted one had): restored, the
        // deleted page goes right after it instead of sharing its key.
        var last = await Entries.CreateAsync(host, Entries.LandingPage("last", "Last", site: "main", parent: home));
        (await host.Authoring.PostConfirmed($"entries/{last}/delete")).Expect(HttpStatusCode.OK);
        var newer = await Entries.CreateAsync(host, Entries.LandingPage("newer", "Newer", site: "main", parent: home));
        (await host.Authoring.PostConfirmed($"entries/{last}/restore")).Expect(HttpStatusCode.OK);
        Assert.Equal([a, u, b, c, newer, last], await TreeAsync(host, "main", home));
        Assert.Equal(0L, await TiedDraftKeysAsync(host, home));
    }

    [Fact]
    public async Task A_page_unpublished_in_its_last_locale_keeps_its_parent_and_place()
    {
        await using var host = await Hosts.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari", "Bio"));
        var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("root", site: "docs"));
        var x = await Entries.CreateAndPublishAsync(host, Entries.Article("x", "X", author, parent: root, locale: "en"));
        var y = await Entries.CreateAndPublishAsync(host, Entries.Article("y", "Y", author, parent: root, locale: "en"));
        var z = await Entries.CreateAndPublishAsync(host, Entries.Article("z", "Z", author, parent: root, locale: "en"));
        Assert.Equal([x, y, z], await TreeAsync(host, "docs", root));

        (await host.Authoring.PostConfirmed($"entries/{x}/unpublish", new JsonObject { ["locales"] = new JsonArray("en") })).Expect(HttpStatusCode.OK);
        Assert.Equal([x, y, z], await TreeAsync(host, "docs", root));
        var top = (await host.Authoring.GetJson("sites/docs/tree?depth=0&limit=50")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.Equal([root], top.Select(i => (string)i!["id"]!));

        (await host.Authoring.PostJson($"entries/{x}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal([x, y, z], await TreeAsync(host, "docs", root));
    }
}
