using System.Net;
using System.Text.Json.Nodes;
using Aronia.Testing;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>The review's findings against the paged tree.</summary>
public sealed class TreeFixTests
{
    private static async Task<List<string>> ChildrenAsync(AroniaTestHost host, string root, string? token = null)
    {
        var reply = (await host.Query.GetJson($"sites/main/tree?root={root}&depth=1&limit=100", token is null ? null : PreviewTests.With(token))).Expect(HttpStatusCode.OK);
        return [.. reply.Json["items"]!.AsArray().Skip(1).Select(i => (string)i!["id"]!)];
    }

    private static Task<long> TiedAsync(AroniaTestHost host) => Database.ScalarAsync(host,
        "SELECT count(*) FROM (SELECT 1 FROM aronia.placements GROUP BY site_id, parent_id, sort_key HAVING count(*) > 1) t");

    private static async Task MoveAsync(AroniaTestHost host, string page, JsonObject body, string? changeset = null)
    {
        if (changeset is not null)
        {
            body["changeset"] = changeset;
        }
        (await (changeset is null ? host.Authoring.PostConfirmed($"entries/{page}/move", body) : host.Authoring.PostJson($"entries/{page}/move", body))).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Two_changesets_placing_pages_after_one_sibling_leave_distinct_keys_in_the_order_they_publish()
    {
        // #21: two changesets that each move a page after the last sibling recorded the same key (Between(b, null)), and
        // after both published the pages tied: a move after the first then landed after the second, and nothing could go
        // between them.
        await using var host = await Hosts.StartAsync();
        var (root, top) = await Cs.PagesAsync(host, "other", "a", "b");
        var (other, a, b) = (top[0], top[1], top[2]);
        var p = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("p", "P", site: "main", parent: other));
        var q = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("q", "Q", site: "main", parent: other));
        var first = await Cs.CreateAsync(host, "First");
        var second = await Cs.CreateAsync(host, "Second");
        await MoveAsync(host, p, new JsonObject { ["parent"] = root, ["after"] = b }, first);
        await MoveAsync(host, q, new JsonObject { ["parent"] = root, ["after"] = b }, second);

        // A preview of both layers places the pages as publishing them in order does.
        var token = await PreviewTests.PreviewTokenAsync(host, "main", shared: false, first, second);
        var preview = await ChildrenAsync(host, root, token);
        Assert.Equal([other, a, b, p, q], preview);

        (await host.Authoring.PostJson($"changesets/{first}/publish")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{second}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(preview, await ChildrenAsync(host, root));
        Assert.Equal(0, await TiedAsync(host));
        Assert.Equal(0, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.published_documents d JOIN aronia.placements p USING (entry_id) WHERE d.sort_key IS DISTINCT FROM p.sort_key"));

        // Something goes between them, and a page moved after the first lands right after it.
        await MoveAsync(host, b, new JsonObject { ["after"] = p, ["before"] = q });
        Assert.Equal([other, a, p, b, q], await ChildrenAsync(host, root));
        await MoveAsync(host, a, new JsonObject { ["after"] = p });
        Assert.Equal([other, p, a, b, q], await ChildrenAsync(host, root));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_page_one_changeset_takes_down_and_moves_and_a_later_one_puts_back_is_where_it_moved(bool moveFirst)
    {
        await using var host = await Hosts.StartAsync();
        var (root, top) = await Cs.PagesAsync(host, "other", "a", "b");
        var (other, a, b) = (top[0], top[1], top[2]);
        var p = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("p", "P", site: "main", parent: other));
        var first = await Cs.CreateAsync(host, "First");
        var second = await Cs.CreateAsync(host, "Second");
        async Task Down() => (await host.Authoring.PostJson($"entries/{p}/unpublish", new JsonObject { ["changeset"] = first })).Expect(HttpStatusCode.OK);
        if (!moveFirst)
        {
            await Down();
        }
        await MoveAsync(host, p, new JsonObject { ["parent"] = root, ["after"] = a }, first);
        if (moveFirst)
        {
            await Down();
        }
        (await host.Authoring.PatchJson($"entries/{p}", new JsonObject { ["changeset"] = second, ["set"] = new JsonObject { ["slug"] = "p-again" } })).Expect(HttpStatusCode.OK);

        var token = await PreviewTests.PreviewTokenAsync(host, "main", shared: false, first, second);
        var preview = await ChildrenAsync(host, root, token);
        (await host.Authoring.PostJson($"changesets/{first}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal([other, a, b], await ChildrenAsync(host, root));
        (await host.Authoring.PostJson($"changesets/{second}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal([other, a, p, b], await ChildrenAsync(host, root));
        Assert.Equal([other, a, p, b], preview);
    }

    [Fact]
    public async Task A_page_taken_down_then_moved_while_unplaced_then_put_back_is_where_it_moved()
    {
        await using var host = await Hosts.StartAsync();
        var (root, top) = await Cs.PagesAsync(host, "other", "a", "b");
        var (other, a, b) = (top[0], top[1], top[2]);
        var p = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("p", "P", site: "main", parent: other));
        var down = await Cs.CreateAsync(host, "Down");
        var moved = await Cs.CreateAsync(host, "Moved");
        var back = await Cs.CreateAsync(host, "Back");
        (await host.Authoring.PostJson($"entries/{p}/unpublish", new JsonObject { ["changeset"] = down })).Expect(HttpStatusCode.OK);
        await MoveAsync(host, p, new JsonObject { ["parent"] = root, ["after"] = a }, moved);
        (await host.Authoring.PatchJson($"entries/{p}", new JsonObject { ["changeset"] = back, ["set"] = new JsonObject { ["slug"] = "p-again" } })).Expect(HttpStatusCode.OK);

        var token = await PreviewTests.PreviewTokenAsync(host, "main", shared: false, down, moved, back);
        var preview = await ChildrenAsync(host, root, token);
        (await host.Authoring.PostJson($"changesets/{down}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal([other, a, b], await ChildrenAsync(host, root));
        (await host.Authoring.PostJson($"changesets/{moved}/publish")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{back}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal([other, a, p, b], await ChildrenAsync(host, root));
        Assert.Equal([other, a, p, b], preview);
    }

    [Fact]
    public async Task A_page_a_changeset_takes_down_and_moves_without_a_key_and_a_later_one_puts_back_matches_publishing()
    {
        await using var host = await Hosts.StartAsync();
        var (root, top) = await Cs.PagesAsync(host, "other", "a", "b");
        var (other, a, b) = (top[0], top[1], top[2]);
        var p = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("p", "P", site: "main", parent: other));
        var first = await Cs.CreateAsync(host, "First");
        var second = await Cs.CreateAsync(host, "Second");
        (await host.Authoring.PostJson($"entries/{p}/unpublish", new JsonObject { ["changeset"] = first })).Expect(HttpStatusCode.OK);
        await MoveAsync(host, p, new JsonObject { ["parent"] = root, ["after"] = a }, first);
        (await host.Authoring.PatchJson($"entries/{p}", new JsonObject { ["changeset"] = second, ["set"] = new JsonObject { ["slug"] = "p-again" } })).Expect(HttpStatusCode.OK);
        var payload = JsonNode.Parse((await Database.ScalarTextAsync(host,
            "SELECT payload::text FROM aronia.changes WHERE changeset_id = $1::uuid AND entry_id = $2::uuid AND kind = 'move'", first, p))!)!.AsObject();
        payload["sortKey"] = "";
        await Database.ExecuteAsync(host, "UPDATE aronia.changes SET payload = $1::jsonb WHERE changeset_id = $2::uuid AND entry_id = $3::uuid AND kind = 'move'",
            payload.ToJsonString(), first, p);

        var token = await PreviewTests.PreviewTokenAsync(host, "main", shared: false, first, second);
        var preview = await ChildrenAsync(host, root, token);
        (await host.Authoring.PostJson($"changesets/{first}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal([other, a, b], await ChildrenAsync(host, root));
        (await host.Authoring.PostJson($"changesets/{second}/publish")).Expect(HttpStatusCode.OK);
        var published = await ChildrenAsync(host, root);
        Assert.Equal(published, preview);
    }

    [Fact]
    public async Task A_page_taken_down_then_moved_while_unplaced_without_a_key_then_put_back_matches_publishing()
    {
        await using var host = await Hosts.StartAsync();
        var (root, top) = await Cs.PagesAsync(host, "other", "a", "b");
        var (other, a, b) = (top[0], top[1], top[2]);
        var body = Entries.LandingPage("p", "P", site: "main", parent: root);
        body["after"] = other;
        var p = await Entries.CreateAndPublishAsync(host, body);
        var down = await Cs.CreateAsync(host, "Down");
        var moved = await Cs.CreateAsync(host, "Moved");
        var back = await Cs.CreateAsync(host, "Back");
        (await host.Authoring.PostJson($"entries/{p}/unpublish", new JsonObject { ["changeset"] = down })).Expect(HttpStatusCode.OK);
        await MoveAsync(host, p, new JsonObject { ["parent"] = root, ["after"] = b }, moved);
        (await host.Authoring.PatchJson($"entries/{p}", new JsonObject { ["changeset"] = back, ["set"] = new JsonObject { ["slug"] = "p-again" } })).Expect(HttpStatusCode.OK);
        // The move layer has no document of p: publishing it leaves p unplaced and only updates its drafted place, keeping
        // its key when the move recorded none.
        var payload = JsonNode.Parse((await Database.ScalarTextAsync(host,
            "SELECT payload::text FROM aronia.changes WHERE changeset_id = $1::uuid AND entry_id = $2::uuid AND kind = 'move'", moved, p))!)!.AsObject();
        payload["sortKey"] = "";
        await Database.ExecuteAsync(host, "UPDATE aronia.changes SET payload = $1::jsonb WHERE changeset_id = $2::uuid AND entry_id = $3::uuid AND kind = 'move'",
            payload.ToJsonString(), moved, p);
        await Database.ExecuteAsync(host, "DELETE FROM aronia.draft_documents WHERE layer_id = $1::uuid AND entry_id = $2::uuid", moved, p);

        var token = await PreviewTests.PreviewTokenAsync(host, "main", shared: false, down, moved, back);
        var preview = await ChildrenAsync(host, root, token);
        (await host.Authoring.PostJson($"changesets/{down}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal([other, a, b], await ChildrenAsync(host, root));
        (await host.Authoring.PostJson($"changesets/{moved}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal([other, a, b], await ChildrenAsync(host, root));
        (await host.Authoring.PostJson($"changesets/{back}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal([other, p, a, b], await ChildrenAsync(host, root));
        Assert.Equal([other, p, a, b], preview);
    }

    [Fact]
    public async Task One_publish_moves_several_recorded_keys_past_the_siblings_that_took_them()
    {
        // A changeset records q after b (the key after b's) and r after q (the next step); two shared pages appended under
        // the root take both keys before it publishes. Each page goes right after the sibling holding its key.
        await using var host = await Hosts.StartAsync();
        var (root, top) = await Cs.PagesAsync(host, "other", "b");
        var (other, b) = (top[0], top[1]);
        var q = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("q", "Q", site: "main", parent: other));
        var r = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("r", "R", site: "main", parent: other));
        var changeset = await Cs.CreateAsync(host);
        await MoveAsync(host, q, new JsonObject { ["parent"] = root, ["after"] = b }, changeset);
        await MoveAsync(host, r, new JsonObject { ["parent"] = root, ["after"] = q }, changeset);
        var s1 = (string)(await host.Authoring.PostJson("entries", Entries.LandingPage("s1", "S1", site: "main", parent: root))).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
        var s2 = (string)(await host.Authoring.PostJson("entries", Entries.LandingPage("s2", "S2", site: "main", parent: root))).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;

        // The shared drafts (s1, then s2, at the draft keys they were created with) below the changeset. Published in the
        // opposite order, they still take their draft places.
        var token = await PreviewTests.PreviewTokenAsync(host, "main", shared: true, changeset);
        var preview = await ChildrenAsync(host, root, token);
        foreach (var id in new[] { s2, s1 })
        {
            (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        }
        Assert.Equal([other, b, s1, s2], await ChildrenAsync(host, root));
        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal([other, b, s1, q, s2, r], await ChildrenAsync(host, root));
        Assert.Equal(preview, await ChildrenAsync(host, root));
        Assert.Equal(0, await TiedAsync(host));
    }

    [Fact]
    public async Task Siblings_cant_share_a_sort_key()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "A Postgres constraint (SQLite's twin: TransactionTests.Siblings_swap_sort_keys_and_two_with_one_key_are_refused_at_commit).");
        // The backstop (placements_sibling_key, checked at commit) refuses a tie. (MoveEntryHandler.Neighbours refuses a
        // tied neighbour, should one be left some other way: Aronia.Core.Tests.)
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a", "b", "c");
        await using var connection = new Npgsql.NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using (var tie = new Npgsql.NpgsqlCommand($"UPDATE aronia.placements SET sort_key = (SELECT sort_key FROM aronia.placements WHERE entry_id = '{pages[0]}') WHERE entry_id = '{pages[1]}'", connection))
        {
            var refused = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => tie.ExecuteNonQueryAsync(TestContext.Current.CancellationToken));
            Assert.Equal("placements_sibling_key", refused.ConstraintName);
        }
    }
}
