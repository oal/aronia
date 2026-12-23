using System.Net;
using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// <c>where[ancestor]</c> through a preview stack reads the tree publishing the stack would leave, as <c>parent</c>, trees
/// and breadcrumbs do (docs/spec/06-api.md, stack semantics): pages created in a changeset or the shared drafts, pages
/// moved there with their untouched subtrees, an entry several layers draft (the overlay), and a cycle of moves.
/// </summary>
public sealed class AncestorPreviewTests
{
    [Fact]
    public async Task Ancestor_filters_through_a_preview_stack_see_the_stacks_pages_and_moves()
    {
        await using var host = await Hosts.StartAsync();
        var home = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main"));
        var a = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("a", site: "main", parent: home));
        var b = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("b", site: "main", parent: home));
        var b1 = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("b1", site: "main", parent: b));

        // A changeset with a new subtree (docs, a child, a grandchild) and b1 moved from b to a.
        var changeset = await Cs.CreateAsync(host);
        async Task<string> Draft(string slug, string parent)
        {
            var body = Entries.LandingPage(slug, site: "main", parent: parent);
            body["changeset"] = changeset;
            return await Entries.CreateAsync(host, body);
        }
        var docs = await Draft("docs", home);
        var child = await Draft("child", docs);
        var grandchild = await Draft("grandchild", child);
        (await Routes.MoveAsync(host, b1, new JsonObject { ["parent"] = a, ["changeset"] = changeset })).Expect(HttpStatusCode.OK);

        var token = await PreviewTests.PreviewTokenAsync(host, "main", shared: false, changeset);
        async Task<List<string>> Below(string ancestor, Action<HttpRequestMessage>? configure = null)
        {
            var page = (await host.Query.GetJson($"entries?site=main&where[ancestor]={ancestor}&limit=50", configure)).Expect(HttpStatusCode.OK).Json;
            return [.. page["items"]!.AsArray().Select(i => (string)i!["id"]!).Order(StringComparer.Ordinal)];
        }
        static List<string> Set(params string[] ids) => [.. ids.Order(StringComparer.Ordinal)];

        // parent already reads the stack.
        var children = (await host.Query.GetJson($"entries?site=main&where[parent]={docs}", PreviewTests.With(token))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal([child], children["items"]!.AsArray().Select(i => (string)i!["id"]!));

        Assert.Equal(Set(child, grandchild), await Below(docs, PreviewTests.With(token)));
        Assert.Equal(Set(grandchild), await Below(child, PreviewTests.With(token)));
        Assert.Equal(Set(b1), await Below(a, PreviewTests.With(token)));
        Assert.Empty(await Below(b, PreviewTests.With(token)));
        Assert.Equal(Set(a, b, b1, docs, child, grandchild), await Below(home, PreviewTests.With(token)));

        // Published content is untouched by the changeset...
        Assert.Equal(Set(b1), await Below(b));
        Assert.Empty(await Below(a));
        Assert.Empty(await Below(docs));

        // ...and once it is published, reads as the preview did.
        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(Set(child, grandchild), await Below(docs));
        Assert.Equal(Set(b1), await Below(a));
        Assert.Empty(await Below(b));
        Assert.Equal(Set(a, b, b1, docs, child, grandchild), await Below(home));
    }

    private static async Task<List<string>> BelowAsync(AroniaTestHost host, string ancestor, string? token = null)
    {
        var page = (await host.Query.GetJson($"entries?site=main&where[ancestor]={ancestor}&limit=50",
            token is null ? null : PreviewTests.With(token))).Expect(HttpStatusCode.OK).Json;
        return [.. page["items"]!.AsArray().Select(i => (string)i!["id"]!).Order(StringComparer.Ordinal)];
    }

    private static List<string> Set(params string[] ids) => [.. ids.Order(StringComparer.Ordinal)];

    [Fact]
    public async Task Ancestor_filters_through_shared_drafts_and_a_changeset_follow_a_moved_page_with_untouched_children()
    {
        await using var host = await Hosts.StartAsync();
        var home = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main"));
        var a = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("a", site: "main", parent: home));
        var b = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("b", site: "main", parent: home));
        var b1 = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("b1", site: "main", parent: b));
        var b11 = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("b11", site: "main", parent: b1));

        // b is drafted in both layers (the shared drafts change its heading, the changeset moves it under a), so the stack
        // merges it per request (the overlay); b1 and b11 stay untouched below it. The shared drafts also add a page under b1.
        (await Cs.PatchAsync(host, b, null, new JsonObject { ["heading"] = "Shared heading" })).Expect(HttpStatusCode.OK);
        var fresh = await Entries.CreateAsync(host, Entries.LandingPage("fresh", site: "main", parent: b1));
        var changeset = await Cs.CreateAsync(host);
        (await Routes.MoveAsync(host, b, new JsonObject { ["parent"] = a, ["changeset"] = changeset })).Expect(HttpStatusCode.OK);

        var stack = await PreviewTests.PreviewTokenAsync(host, "main", shared: true, changeset);
        Assert.Equal(Set(b, b1, b11, fresh), await BelowAsync(host, a, stack));
        Assert.Equal(Set(b1, b11, fresh), await BelowAsync(host, b, stack));
        Assert.Equal(Set(b11, fresh), await BelowAsync(host, b1, stack));
        Assert.Equal(Set(a, b, b1, b11, fresh), await BelowAsync(host, home, stack));
        var counted = (await host.Query.GetJson($"entries?site=main&where[ancestor]={a}&limit=1&count=exact", PreviewTests.With(stack))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(4, (long)counted["total"]!);
        Assert.Single(counted["items"]!.AsArray());

        // The shared drafts alone: the page they add, under b where it is published.
        var shared = await PreviewTests.PreviewTokenAsync(host, "main", shared: true);
        Assert.Equal(Set(b1, b11, fresh), await BelowAsync(host, b, shared));
        Assert.Empty(await BelowAsync(host, a, shared));
        // b is drafted there (its heading) and keeps its parent.
        Assert.Equal(Set(a, b, b1, b11, fresh), await BelowAsync(host, home, shared));
    }

    [Fact]
    public async Task Ancestor_filters_and_breadcrumbs_through_a_cycle_of_moves_in_two_changesets_match_nothing_twice()
    {
        await using var host = await Hosts.StartAsync();
        var home = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main"));
        var a = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("a", site: "main", parent: home));
        var b = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("b", site: "main", parent: home));
        var a1 = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("a1", site: "main", parent: a));
        var c = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("c", site: "main", parent: home));

        // Each move is accepted on its own; together they put a and b under each other, in no tree.
        var first = await Cs.CreateAsync(host, "First");
        var second = await Cs.CreateAsync(host, "Second");
        (await Routes.MoveAsync(host, a, new JsonObject { ["parent"] = b, ["changeset"] = first })).Expect(HttpStatusCode.OK);
        (await Routes.MoveAsync(host, b, new JsonObject { ["parent"] = a, ["changeset"] = second })).Expect(HttpStatusCode.OK);
        var token = await PreviewTests.PreviewTokenAsync(host, "main", shared: false, first, second);

        Assert.Empty(await BelowAsync(host, a, token));
        Assert.Empty(await BelowAsync(host, b, token));
        Assert.Equal(Set(c), await BelowAsync(host, home, token));
        // Each layer alone is a tree.
        Assert.Equal(Set(a, a1), await BelowAsync(host, b, await PreviewTests.PreviewTokenAsync(host, "main", shared: false, first)));

        // Breadcrumbs on the cycle list every page once.
        var routes = (await host.Query.GetJson("sites/main/routes?locale=en&limit=50", PreviewTests.With(token))).Expect(HttpStatusCode.OK).Json;
        var path = (string?)routes["items"]!.AsArray().FirstOrDefault(r => (string?)r!["id"] == a1)?["path"];
        Assert.NotNull(path);
        var resolved = (await host.Query.GetJson($"sites/main/resolve?path={Uri.EscapeDataString(path)}", PreviewTests.With(token))).Expect(HttpStatusCode.OK).Json;
        var crumbs = resolved["breadcrumbs"]!.AsArray().Select(x => (string)x!["id"]!).ToList();
        Assert.Equal(crumbs.Distinct().Count(), crumbs.Count);
        Assert.DoesNotContain(a1, crumbs);
    }

    [Fact]
    public async Task Ancestor_filters_through_a_stack_follow_a_lower_layers_move_under_a_higher_layers_edit()
    {
        await using var host = await Hosts.StartAsync();
        var home = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main"));
        var a = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("a", site: "main", parent: home));
        var b = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("b", site: "main", parent: home));
        var b1 = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("b1", site: "main", parent: b));
        var b11 = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("b11", site: "main", parent: b1));

        // The lower changeset moves b under a; the higher one only edits b, and its own projection still has b under
        // home. Only the overlay (publishing in order) puts b under a.
        var lower = await Cs.CreateAsync(host, "Lower");
        var upper = await Cs.CreateAsync(host, "Upper");
        (await Routes.MoveAsync(host, b, new JsonObject { ["parent"] = a, ["changeset"] = lower })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, b, upper, new JsonObject { ["heading"] = "Upper heading" })).Expect(HttpStatusCode.OK);
        var token = await PreviewTests.PreviewTokenAsync(host, "main", shared: false, lower, upper);

        Assert.Equal(Set(b, b1, b11), await BelowAsync(host, a, token));
        Assert.Equal(Set(a, b, b1, b11), await BelowAsync(host, home, token));
        Assert.Equal(Set(b1, b11), await BelowAsync(host, b, token));

        // A count with a cursor: the cursor's parameters come after the walk's.
        var first = (await host.Query.GetJson($"entries?site=main&where[ancestor]={home}&limit=2&count=exact", PreviewTests.With(token))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(4, (long)first["total"]!);
        var cursor = (string)first["next"]!;
        var rest = (await host.Query.GetJson($"entries?site=main&where[ancestor]={home}&limit=2&count=exact&cursor={Uri.EscapeDataString(cursor)}",
            PreviewTests.With(token))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(4, (long)rest["total"]!);
        Assert.Null(rest["next"]);
        Assert.Equal(Set(a, b, b1, b11), Set([.. first["items"]!.AsArray().Concat(rest["items"]!.AsArray()).Select(i => (string)i!["id"]!)]));
    }

    [Theory]
    [InlineData("unpublish")]
    [InlineData("delete")]
    public async Task Ancestor_filters_through_a_stack_drop_a_page_a_layer_takes_down_with_its_subtree_until_a_higher_layer_brings_it_back(string action)
    {
        await using var host = await Hosts.StartAsync();
        var home = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main"));
        var a = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("a", site: "main", parent: home));
        var b = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("b", site: "main", parent: home));
        var b1 = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("b1", site: "main", parent: b));
        var lower = await Cs.CreateAsync(host, "Lower");
        var upper = await Cs.CreateAsync(host, "Upper");
        var takenDown = await host.Authoring.PostJson($"entries/{b}/{action}", new JsonObject { ["changeset"] = lower });
        Assert.Equal(HttpStatusCode.OK, takenDown.Status);
        (await Cs.PatchAsync(host, b, upper, new JsonObject { ["heading"] = "Back" })).Expect(HttpStatusCode.OK);

        // b and its untouched child drop out.
        var down = await PreviewTests.PreviewTokenAsync(host, "main", shared: false, lower);
        Assert.Equal(Set(a), await BelowAsync(host, home, down));
        Assert.Empty(await BelowAsync(host, b, down));
        // The higher layer's draft brings an unpublished b back, as publishing in order would; a deleted one stays
        // deleted (its later draft can't be published).
        var both = await PreviewTests.PreviewTokenAsync(host, "main", shared: false, lower, upper);
        Assert.Equal(action == "unpublish" ? Set(a, b, b1) : Set(a), await BelowAsync(host, home, both));
        Assert.Equal(action == "unpublish" ? Set(b1) : [], await BelowAsync(host, b, both));
    }

    [Fact]
    public async Task Ancestor_filters_through_a_stack_reach_as_deep_as_published_reads()
    {
        await using var host = await Hosts.StartAsync();
        var chain = new List<string> { await Entries.CreateAndPublishAsync(host, Entries.LandingPage("p0", site: "main")) };
        // As deep as a page may be published; the draft is one deeper.
        for (var i = 1; i <= RoutePaths.MaxDepth; i++)
        {
            chain.Add(await Entries.CreateAndPublishAsync(host, Entries.LandingPage($"p{i}", site: "main", parent: chain[^1])));
        }
        var changeset = await Cs.CreateAsync(host);
        var deepest = Entries.LandingPage("deepest", site: "main", parent: chain[^1]);
        deepest["changeset"] = changeset;
        var fresh = await Entries.CreateAsync(host, deepest);
        var token = await PreviewTests.PreviewTokenAsync(host, "main", shared: false, changeset);

        Assert.Equal(Set(chain[^1]), await BelowAsync(host, chain[^2]));
        Assert.Equal(Set(chain[^1], fresh), await BelowAsync(host, chain[^2], token));
        var all = (await host.Query.GetJson($"entries?site=main&where[ancestor]={chain[0]}&limit=1&count=exact", PreviewTests.With(token))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(RoutePaths.MaxDepth + 1, (long)all["total"]!);
    }
}
