using System.Net;
using System.Text.Json.Nodes;
using Npgsql;
using Aronia.Testing;
using Aronia.TestStorage;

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

    /// <summary>
    /// A page created (or moved, in the changeset) under a page created there while that page is removed from it: the
    /// removal and the write take the placement lock under it in the changeset, so whoever comes second waits for the first
    /// to commit and sees what it did. A create after a removal finds no parent (not found, rather than a 500 on the drafts'
    /// foreign key), a move after it is refused as a move under a created page always is (rather than recording a move
    /// under a removed page), and a removal after a create is refused.
    /// </summary>
    [Theory]
    [InlineData("create", true)]
    [InlineData("create", false)]
    // A recorded move under a page the changeset created is refused (notAllowedChild) whenever it comes first, so only
    // the move that waited for the removal is a race.
    [InlineData("move", true)]
    public async Task Removing_a_page_and_writing_under_it_at_once_never_leaves_a_page_under_nothing(string write, bool removeFirst)
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Holds a transaction open with a table lock; SQLite has one writer at a time.");
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var other = await Routes.PageAsync(host, "other", root);
        var changeset = await Cs.CreateAsync(host);
        var parent = await Entries.CreateAsync(host, Entries.LandingPage("parent", "Parent", "main", root).With("changeset", changeset));
        var mover = await Entries.CreateAsync(host, Entries.LandingPage("mover", "Mover", "main", other).With("changeset", changeset));

        Task<Reply> RemoveAsync() => host.Authoring.PostJson($"changesets/{changeset}/entries/{parent}/remove", null, r => r.Headers.Add("Idempotency-Key", "remove"));
        Task<Reply> WriteAsync() => write == "create"
            ? host.Authoring.PostJson("entries", Entries.LandingPage("child", "Child", "main", parent).With("changeset", changeset), r => r.Headers.Add("Idempotency-Key", "write"))
            : host.Authoring.PostJson($"entries/{mover}/move", new JsonObject { ["parent"] = parent, ["changeset"] = changeset }, r => r.Headers.Add("Idempotency-Key", "write"));

        Task<Reply> first, second;
        await using (var blocker = new NpgsqlConnection(host.ConnectionString))
        {
            await blocker.OpenAsync(TestContext.Current.CancellationToken);
            await using var transaction = await blocker.BeginTransactionAsync(TestContext.Current.CancellationToken);
            await using (var command = new NpgsqlCommand("LOCK TABLE aronia.idempotency_keys IN SHARE MODE", blocker, transaction))
            {
                await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
            }
            // Each stops where it stores its answer, the last thing it does before it commits.
            first = removeFirst ? RemoveAsync() : WriteAsync();
            await WaitingAsync(host, 1);
            second = removeFirst ? WriteAsync() : RemoveAsync();
            await WaitingAsync(host, 2);
            Assert.True(await TestDb.WaitsForLockAsync(host), "the second waits for the first one's placement lock");
            await transaction.CommitAsync(TestContext.Current.CancellationToken);
        }
        var (removed, written) = removeFirst ? (await first, await second) : (await second, await first);

        if (removeFirst)
        {
            removed.Expect(HttpStatusCode.OK);
            if (write == "create")
            {
                written.Problem(HttpStatusCode.NotFound, "not_found", "entry");
            }
            else
            {
                written.Problem(HttpStatusCode.UnprocessableEntity, "validation", "notAllowedChild");
            }
            (await host.Authoring.GetJson($"entries/{parent}?changeset={changeset}")).Expect(HttpStatusCode.NotFound);
            var moved = (await host.Authoring.GetJson($"entries/{mover}?changeset={changeset}")).Expect(HttpStatusCode.OK).Json;
            Assert.Equal(other, (string?)moved["sys"]!["parent"]);
            Assert.Single((await Cs.GetAsync(host, changeset))["entries"]!.AsArray());
        }
        else
        {
            written.Expect(write == "create" ? HttpStatusCode.Created : HttpStatusCode.OK);
            var child = write == "create" ? (string)written.Json["entry"]!["id"]! : mover;
            var refused = removed.Problem(HttpStatusCode.UnprocessableEntity, "validation", "draftedChildren");
            Assert.Equal([child], JsonAssert.Strings(refused["children"]));
            (await host.Authoring.GetJson($"entries/{parent}?changeset={changeset}")).Expect(HttpStatusCode.OK);
        }
    }

    private static async Task WaitingAsync(AroniaTestHost host, int transactions)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (await Database.ScalarAsync(host, "SELECT count(DISTINCT pid) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'") < transactions)
        {
            Assert.True(DateTime.UtcNow < deadline, $"{transactions} of the host's transactions wait for a lock");
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
    }
}
