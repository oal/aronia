using System.Net;
using System.Text.Json.Nodes;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// <c>where[ancestor]</c> through a preview stack reads the tree publishing the stack would leave, as <c>parent</c>, trees
/// and breadcrumbs do (docs/spec/06-api.md, stack semantics): pages created in a changeset and pages it moves.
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
}
