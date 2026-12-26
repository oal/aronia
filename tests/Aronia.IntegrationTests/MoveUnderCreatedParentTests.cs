using System.Net;
using System.Text.Json.Nodes;

namespace Aronia.IntegrationTests;

/// <summary>
/// A move from elsewhere under a page created in the changeset it is recorded in is refused (<c>notAllowedChild</c>,
/// docs/spec/03-content-model.md#entries), with a reason and a way forward of its own. Another changeset, or no
/// changeset, answers as a parent id that doesn't exist does. A move of a page already under it, which changes only the
/// order, works.
/// </summary>
public sealed class MoveUnderCreatedParentTests
{
    [Theory]
    [InlineData("published")]
    [InlineData("created")]
    public async Task Moving_a_page_under_a_parent_created_in_the_same_changeset_says_so_and_how_to_go_on(string page)
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var existing = await Routes.PageAsync(host, "existing", root);
        var changeset = await Cs.CreateAsync(host);
        var parent = await Entries.CreateAsync(host, Entries.LandingPage("parent", "Parent", "main", root).With("changeset", changeset));
        var moving = page == "created"
            ? await Entries.CreateAsync(host, Entries.LandingPage("moving", "Moving", "main", root).With("changeset", changeset))
            : existing;

        var problem = (await Routes.MoveAsync(host, moving, new JsonObject { ["parent"] = parent, ["changeset"] = changeset }))
            .Problem(HttpStatusCode.UnprocessableEntity, "validation", "notAllowedChild");
        var detail = (string?)problem["detail"];
        Assert.Contains($"The new parent '{parent}'", detail, StringComparison.Ordinal);
        Assert.Contains("created in this changeset", detail, StringComparison.Ordinal);
        Assert.Contains("isn't published yet", detail, StringComparison.Ordinal);
        var hint = (string?)problem["hint"];
        Assert.Contains("Publish it first", hint, StringComparison.Ordinal);
        Assert.Contains("create the page under it in this changeset", hint, StringComparison.Ordinal);
        var error = Assert.Single(problem["errors"]!.AsArray())!;
        Assert.Equal("/parent", (string?)error["pointer"]);
        Assert.Equal("notAllowedChild", (string?)error["code"]);
        Assert.Contains("created in this changeset", (string?)error["message"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_move_that_publishing_the_parent_would_not_help_says_what_is_wrong_with_it()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var changeset = await Cs.CreateAsync(host);
        var parent = await Entries.CreateAsync(host, Entries.LandingPage("parent", "Parent", "main", root).With("changeset", changeset));
        var child = await Entries.CreateAsync(host, Entries.LandingPage("child", "Child", "main", parent).With("changeset", changeset));

        foreach (var below in new[] { parent, child })
        {
            (await Routes.MoveAsync(host, parent, new JsonObject { ["parent"] = below, ["changeset"] = changeset }))
                .Problem(HttpStatusCode.UnprocessableEntity, "validation", "treeCycle");
        }
    }

    [Fact]
    public async Task Moving_a_page_under_a_published_parent_in_a_changeset_still_works()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var parent = await Routes.PageAsync(host, "parent", root);
        var existing = await Routes.PageAsync(host, "existing", root);
        var changeset = await Cs.CreateAsync(host);

        var moved = (await Routes.MoveAsync(host, existing, new JsonObject { ["parent"] = parent, ["changeset"] = changeset }))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Equal(parent, (string?)moved["entry"]!["sys"]!["parent"]);
    }

    [Fact]
    public async Task A_parent_created_in_another_changeset_or_read_without_one_answers_as_a_missing_parent_does()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var existing = await Routes.PageAsync(host, "existing", root);
        var other = await Cs.CreateAsync(host, "Other");
        var mine = await Cs.CreateAsync(host, "Mine");
        var created = await Entries.CreateAsync(host, Entries.LandingPage("parent", "Parent", "main", root).With("changeset", other));
        var missing = Guid.CreateVersion7().ToString();

        var inOther = (await Routes.MoveAsync(host, existing, new JsonObject { ["parent"] = created, ["changeset"] = mine }))
            .Problem(HttpStatusCode.UnprocessableEntity, "validation", "notAllowedChild");
        var missingInOther = (await Routes.MoveAsync(host, existing, new JsonObject { ["parent"] = missing, ["changeset"] = mine }))
            .Problem(HttpStatusCode.UnprocessableEntity, "validation", "notAllowedChild");
        Assert.Equal($"The new parent '{created}' must be an active tree page in the site 'main'.", (string?)inOther["detail"]);
        Assert.Equal((string?)missingInOther["detail"]!.ToString().Replace(missing, created, StringComparison.Ordinal), (string?)inOther["detail"]);
        Assert.Null(inOther["hint"]);
        Assert.Equal((string?)missingInOther["hint"], (string?)inOther["hint"]);
        Assert.Equal((string?)missingInOther["errors"]![0]!["message"], (string?)inOther["errors"]![0]!["message"]);
        Assert.DoesNotContain("changeset", inOther.ToJsonString(), StringComparison.OrdinalIgnoreCase);

        // In the shared draft (no changeset), the parent created in a changeset answers the same way.
        var shared = (await Routes.MoveAsync(host, existing, new JsonObject { ["parent"] = created, ["target"] = "shared" }))
            .Problem(HttpStatusCode.UnprocessableEntity, "validation", "notAllowedChild");
        var missingShared = (await Routes.MoveAsync(host, existing, new JsonObject { ["parent"] = missing, ["target"] = "shared" }))
            .Problem(HttpStatusCode.UnprocessableEntity, "validation", "notAllowedChild");
        Assert.Equal($"The new parent '{created}' must be an active tree page in the site 'main'.", (string?)shared["detail"]);
        Assert.Equal((string?)missingShared["detail"]!.ToString().Replace(missing, created, StringComparison.Ordinal), (string?)shared["detail"]);
        Assert.Null(shared["hint"]);
        Assert.Equal((string?)missingShared["hint"], (string?)shared["hint"]);
        Assert.Equal((string?)missingShared["errors"]![0]!["message"], (string?)shared["errors"]![0]!["message"]);
        Assert.DoesNotContain("changeset", shared.ToJsonString(), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("before")]
    [InlineData("after")]
    public async Task Pages_of_a_parent_created_in_the_changeset_are_put_in_another_order_there(string position)
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var changeset = await Cs.CreateAsync(host);
        var parent = await Entries.CreateAsync(host, Entries.LandingPage("parent", "Parent", "main", root).With("changeset", changeset));
        var a = await Entries.CreateAsync(host, Entries.LandingPage("a", "A", "main", parent).With("changeset", changeset));
        var b = await Entries.CreateAsync(host, Entries.LandingPage("b", "B", "main", parent).With("changeset", changeset));
        var c = await Entries.CreateAsync(host, Entries.LandingPage("c", "C", "main", parent).With("changeset", changeset));
        var (moving, target) = position == "before" ? (c, a) : (a, c);
        string[] expected = position == "before" ? [c, a, b] : [b, c, a];
        var body = new JsonObject { [position] = target, ["changeset"] = changeset };

        (await host.Authoring.PostJson($"entries/{moving}/move?dryRun=true", (JsonObject)body.DeepClone())).Expect(HttpStatusCode.OK);
        var moved = (await Routes.MoveAsync(host, moving, (JsonObject)body.DeepClone())).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(parent, (string?)moved["entry"]!["sys"]!["parent"]);
        Assert.Equal(expected, ChildrenAsync(await host.Authoring.GetJson($"sites/main/tree?root={parent}&depth=1&changeset={changeset}")));
        // Naming the parent changes nothing about it: the same move again is already done.
        var again = (await Routes.MoveAsync(host, moving, (JsonObject)body.DeepClone().AsObject().With("parent", parent))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("nothingToMove", (string?)again["warnings"]![0]!["code"]);

        var token = (await host.Authoring.PostJson("preview-tokens", new JsonObject { ["site"] = "main", ["changesets"] = new JsonArray(changeset) }))
            .Expect(HttpStatusCode.Created).Json["secret"]!.ToString();
        Assert.Equal(expected, ChildrenAsync(await host.Query.GetJson($"sites/main/tree?root={parent}&depth=1", PreviewTests.With(token))));

        (await host.Authoring.PostConfirmed($"changesets/{changeset}/publish", new JsonObject())).Expect(HttpStatusCode.OK);
        Assert.Equal(expected, await Routes.ChildrenInOrderAsync(host, parent));
        Assert.Equal(expected, ChildrenAsync(await host.Query.GetJson($"sites/main/tree?root={parent}&depth=1")));
    }

    [Fact]
    public async Task A_page_that_left_a_parent_created_in_the_changeset_cant_be_moved_back_under_it()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var changeset = await Cs.CreateAsync(host);
        var parent = await Entries.CreateAsync(host, Entries.LandingPage("parent", "Parent", "main", root).With("changeset", changeset));
        var child = await Entries.CreateAsync(host, Entries.LandingPage("child", "Child", "main", parent).With("changeset", changeset));
        (await Routes.MoveAsync(host, child, new JsonObject { ["parent"] = root, ["changeset"] = changeset })).Expect(HttpStatusCode.OK);

        var problem = (await Routes.MoveAsync(host, child, new JsonObject { ["parent"] = parent, ["changeset"] = changeset }))
            .Problem(HttpStatusCode.UnprocessableEntity, "validation", "notAllowedChild");
        Assert.Contains("created in this changeset", (string?)problem["detail"], StringComparison.Ordinal);
    }

    private static string[] ChildrenAsync(Reply tree) =>
        [.. tree.Expect(HttpStatusCode.OK).Json["items"]!.AsArray().Where(i => (int)i!["depth"]! == 1).Select(i => (string)i!["id"]!)];
}
