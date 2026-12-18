using System.Net;
using System.Text.Json.Nodes;

namespace Aronia.IntegrationTests;

/// <summary>
/// Removing a page a changeset created while pages created there are drafted under it is refused (<c>draftedChildren</c>),
/// naming them, as removing one other drafts there refer to is (<c>referenced</c>); once they go, it goes (#204).
/// </summary>
public sealed class RemoveCreatedParentTests
{
    [Fact]
    public async Task Removing_a_created_page_with_pages_created_under_it_is_refused_until_they_go()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var changeset = await Cs.CreateAsync(host);
        var parent = await Entries.CreateAsync(host, Entries.LandingPage("parent", "Parent", "main", root).With("changeset", changeset));
        var child = await Entries.CreateAsync(host, Entries.LandingPage("child", "Child", "main", parent).With("changeset", changeset));
        var below = await Entries.CreateAsync(host, Entries.LandingPage("below", "Below", "main", child).With("changeset", changeset));

        // The dry run refuses as the call does, naming the page right under it (the one below that goes with the child).
        var dry = (await host.Authoring.PostJson($"changesets/{changeset}/entries/{parent}/remove?dryRun=true"))
            .Problem(HttpStatusCode.UnprocessableEntity, "validation", "draftedChildren");
        var real = (await host.Authoring.PostJson($"changesets/{changeset}/entries/{parent}/remove"))
            .Problem(HttpStatusCode.UnprocessableEntity, "validation", "draftedChildren");
        foreach (var key in (string[])["detail", "hint", "errors", "children"])
        {
            Assert.True(JsonNode.DeepEquals(dry[key], real[key]), $"{key}: {dry[key]?.ToJsonString()} vs {real[key]?.ToJsonString()}");
        }
        Assert.Equal([child], JsonAssert.Strings(real["children"]));
        var error = Assert.Single(real["errors"]!.AsArray())!;
        Assert.Equal("/children/0", (string?)error["pointer"]);
        Assert.Equal("draftedChildren", (string?)error["code"]);
        Assert.Contains(child, (string?)error["message"], StringComparison.Ordinal);
        Assert.Contains(child, (string?)real["detail"], StringComparison.Ordinal);

        // Nothing went: all three are still in the changeset.
        Assert.Equal(3, (await Cs.GetAsync(host, changeset))["entries"]!.AsArray().Count);

        // The same holds one level down.
        (await host.Authoring.PostJson($"changesets/{changeset}/entries/{child}/remove"))
            .Problem(HttpStatusCode.UnprocessableEntity, "validation", "draftedChildren");

        // Removed from the bottom up, each goes.
        foreach (var entry in (string[])[below, child, parent])
        {
            (await host.Authoring.PostJson($"changesets/{changeset}/entries/{entry}/remove?dryRun=true")).Expect(HttpStatusCode.OK);
            (await host.Authoring.PostJson($"changesets/{changeset}/entries/{entry}/remove")).Expect(HttpStatusCode.OK);
            (await host.Authoring.GetJson($"entries/{entry}?changeset={changeset}")).Expect(HttpStatusCode.NotFound);
        }
        JsonAssert.Empty((await Cs.GetAsync(host, changeset))["entries"]);
    }

    [Fact]
    public async Task A_page_created_under_one_moved_elsewhere_in_the_changeset_no_longer_holds_it()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var other = await Routes.PageAsync(host, "other", root);
        var changeset = await Cs.CreateAsync(host);
        var parent = await Entries.CreateAsync(host, Entries.LandingPage("parent", "Parent", "main", root).With("changeset", changeset));
        var child = await Entries.CreateAsync(host, Entries.LandingPage("child", "Child", "main", parent).With("changeset", changeset));
        // An edit in a later autosave bucket keeps a checkpoint of the child under the parent.
        host.Clock.Advance(TimeSpan.FromMinutes(11));
        (await Cs.PatchAsync(host, child, changeset, new JsonObject { ["heading"] = "Child, edited" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/entries/{parent}/remove"))
            .Problem(HttpStatusCode.UnprocessableEntity, "validation", "draftedChildren");

        // Moved elsewhere in the changeset, it isn't under the parent any more, though its draft and checkpoint were written there.
        (await Routes.MoveAsync(host, child, new JsonObject { ["parent"] = other, ["changeset"] = changeset })).Expect(HttpStatusCode.OK);
        Assert.Equal(1L, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.versions WHERE entry_id = $1::uuid AND parent_id = $2::uuid AND kind = 'checkpoint'", child, parent));

        (await host.Authoring.PostJson($"changesets/{changeset}/entries/{parent}/remove")).Expect(HttpStatusCode.OK);
        (await host.Authoring.GetJson($"entries/{parent}?changeset={changeset}")).Expect(HttpStatusCode.NotFound);
        var moved = (await host.Authoring.GetJson($"entries/{child}?changeset={changeset}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(other, (string?)moved["sys"]!["parent"]);
        Assert.Equal("Child, edited", (string?)moved["fields"]!["heading"]);
    }

    [Fact]
    public async Task Abandoning_the_changeset_still_removes_a_created_page_with_pages_under_it()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var changeset = await Cs.CreateAsync(host);
        var parent = await Entries.CreateAsync(host, Entries.LandingPage("parent", "Parent", "main", root).With("changeset", changeset));
        var child = await Entries.CreateAsync(host, Entries.LandingPage("child", "Child", "main", parent).With("changeset", changeset));

        (await host.Authoring.PostConfirmed($"changesets/{changeset}/abandon")).Expect(HttpStatusCode.OK);

        (await host.Authoring.GetJson($"entries/{parent}")).Expect(HttpStatusCode.NotFound);
        (await host.Authoring.GetJson($"entries/{child}")).Expect(HttpStatusCode.NotFound);
    }
}
