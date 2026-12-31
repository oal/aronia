using System.Net;
using System.Text.Json.Nodes;
using Aronia.Identity;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Operations.Changesets;
using Aronia.Storage;
using Aronia.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Aronia.IntegrationTests;

/// <summary>
/// changesets.list with awaitingMyReview (issue 1098): one call looks at no more than
/// <see cref="ListChangesetsHandler.MostLookedAt"/> changesets, walking the list reaches what lies behind
/// them, full pages still fill, and limited grants see the same changesets as
/// changesets.get's review.approvers.you says.
/// </summary>
public sealed class AwaitingReviewTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Actor Writer = Actor.LocalDeveloper("aronia");

    private static Task<AroniaTestHost> StartAsync() =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<TestModel.MainSite>().AddSite<TestModel.DocsSite>().AddIdentity());

    private static async Task UserAsync(AroniaTestHost host, string id, params GrantedRole[] grants)
    {
        var now = host.Clock.GetUtcNow();
        await using var session = await host.Services.GetRequiredService<IStorage>().BeginAsync(Ct);
        await session.Identity.InsertUserAsync(new UserRow(id, id, id, now, now) { InvitedAt = now }, Ct);
        await session.Identity.SetGrantsAsync(id, "assigned", grants, now, Ct);
        await session.CommitAsync(Ct);
    }

    private static async Task<Actor> ActorAsync(AroniaTestHost host, string user)
    {
        var access = host.Services.GetRequiredService<AccessOptions>();
        await using var read = await host.Services.GetRequiredService<IStorage>().BeginReadAsync(Ct);
        var grants = (await AccessGrants.LoadAsync(read.Identity, access, user, null, Ct)).Grants;
        return Actor.ForUser(user, access, ["*"]).WithGrants(grants, access);
    }

    private static Task<T> AsAsync<T>(AroniaTestHost host, Actor actor, IOperation<T> operation) =>
        host.Executor.ExecuteAsync(operation, new ExecutionOptions(actor), Ct);

    private static Task<ChangesetList> WaitingAsync(AroniaTestHost host, Actor actor, int limit = 10, string? after = null) =>
        AsAsync(host, actor, new ListChangesets { AwaitingMyReview = true, Limit = limit, After = after });

    private static async Task<HashSet<Guid>> WalkWaitingAsync(AroniaTestHost host, Actor actor, int limit = 10)
    {
        var seen = new HashSet<Guid>();
        string? after = null;
        do
        {
            var page = await WaitingAsync(host, actor, limit, after);
            foreach (var item in page.Items)
            {
                Assert.True(seen.Add(item.Id), $"Changeset {item.Id} came twice.");
            }
            after = page.Next;
        } while (after is not null);
        return seen;
    }

    private static async Task InsertChangesetAsync(IStorageSession session, Guid id, string title, DateTimeOffset at)
    {
        await session.Content.InsertChangesetAsync(new ChangesetRow(id, title, null, ChangesetKinds.Named, Writer.ToRef(), null,
            ChangesetStates.InReview, null, null, null, null, 1, at, at, null), Ct);
    }

    private static async Task InsertChangeAsync(IStorageSession session, Guid changeset, Guid entry, string kind, DateTimeOffset at, JsonObject? payload = null) =>
        await session.Content.InsertChangeAsync(new ChangeRow(changeset, entry, null, kind, payload ?? [], at, Writer.ToRef()), Ct);

    private static async Task<List<Guid>> SeedUnpublishesAsync(AroniaTestHost host, Guid entry, int count, DateTimeOffset from)
    {
        var ids = new List<Guid>();
        await using var session = await host.Services.GetRequiredService<IStorage>().BeginAsync(Ct);
        for (var i = 0; i < count; i++)
        {
            var at = from.AddSeconds(i);
            var id = Guid.CreateVersion7(at);
            await InsertChangesetAsync(session, id, "Request " + i, at);
            await InsertChangeAsync(session, id, entry, ChangeKinds.Unpublish, at);
            ids.Add(id);
        }
        await session.CommitAsync(Ct);
        return ids;
    }

    [Fact]
    public async Task One_call_looks_at_no_more_than_200_changesets()
    {
        await using var host = await StartAsync();
        var page = Guid.Parse(await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main")));
        await UserAsync(host, "approver@example.com", new GrantedRole("editor", new GrantLimits { Types = ["author"] }));
        var approver = await ActorAsync(host, "approver@example.com");
        var from = host.Clock.GetUtcNow();

        await SeedUnpublishesAsync(host, page, 210, from);
        ChangesetList? small = null;
        var smallCount = await Database.StatementsAsync(host, async () => small = await WaitingAsync(host, approver));
        Assert.Empty(small!.Items);
        Assert.NotNull(small.Next);

        await SeedUnpublishesAsync(host, page, 210, from.AddHours(1));
        ChangesetList? large = null;
        var largeCount = await Database.StatementsAsync(host, async () => large = await WaitingAsync(host, approver));
        Assert.Empty(large!.Items);
        Assert.NotNull(large.Next);

        Assert.Equal(smallCount, largeCount);
        Assert.Equal(ListChangesetsHandler.MostLookedAt, 200);
    }

    [Fact]
    public async Task Finds_a_covered_changeset_behind_200_uncovered_ones()
    {
        await using var host = await StartAsync();
        var landing = Guid.Parse(await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main")));
        var author = Guid.Parse(await Entries.CreateAndPublishAsync(host, Entries.Author("Kari")));
        await UserAsync(host, "approver@example.com", new GrantedRole("editor", new GrantLimits { Types = ["author"] }));
        var approver = await ActorAsync(host, "approver@example.com");
        var from = host.Clock.GetUtcNow();

        var covered = (await SeedUnpublishesAsync(host, author, 1, from))[0];
        await SeedUnpublishesAsync(host, landing, 205, from.AddSeconds(1));

        var first = await WaitingAsync(host, approver);
        Assert.Empty(first.Items);
        Assert.NotNull(first.Next);
        var second = await WaitingAsync(host, approver, after: first.Next);
        Assert.Equal([covered], second.Items.Select(i => i.Id));
        Assert.Null(second.Next);

        Assert.Equal([covered], await WalkWaitingAsync(host, approver));
    }

    [Fact]
    public async Task Full_pages_still_fill_with_limit_1_and_200()
    {
        await using var host = await StartAsync();
        var author = Guid.Parse(await Entries.CreateAndPublishAsync(host, Entries.Author("Kari")));
        await UserAsync(host, "approver@example.com", new GrantedRole("editor", new GrantLimits { Types = ["author"] }));
        var approver = await ActorAsync(host, "approver@example.com");
        var seeded = await SeedUnpublishesAsync(host, author, 205, host.Clock.GetUtcNow());

        var one = await WaitingAsync(host, approver, limit: 1);
        Assert.Single(one.Items);
        Assert.NotNull(one.Next);

        var many = await WaitingAsync(host, approver, limit: 200);
        Assert.Equal(200, many.Items.Count);
        Assert.NotNull(many.Next);
        Assert.Equal(200, seeded.Count(id => many.Items.Any(item => item.Id == id)));

        var rest = await WaitingAsync(host, approver, limit: 200, after: many.Next);
        Assert.Equal(5, rest.Items.Count);
        Assert.Null(rest.Next);
    }

    private sealed record Corpus(Guid Blog, Guid Empty, Guid Unplaceable, Guid[] Special);

    private static async Task<Corpus> SeedCorpusAsync(AroniaTestHost host)
    {
        var at = host.Clock.GetUtcNow();
        var home = Guid.Parse(await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", "main")));
        var blog = Guid.Parse(await Entries.CreateAndPublishAsync(host, Entries.LandingPage("blog", "Blog", "main", parent: home.ToString())));
        var post = Guid.Parse(await Entries.CreateAndPublishAsync(host, Entries.LandingPage("post", "Post", "main", parent: blog.ToString())));
        var other = Guid.Parse(await Entries.CreateAndPublishAsync(host, Entries.LandingPage("other", "Other", "main", parent: home.ToString())));
        var movePage = Guid.Parse(await Entries.CreateAndPublishAsync(host, Entries.LandingPage("move", "Move", "main", parent: blog.ToString())));
        var deep = Guid.Parse(await Entries.CreateAndPublishAsync(host, Entries.LandingPage("deep", "Deep", "main", parent: blog.ToString())));
        var author = Guid.Parse(await Entries.CreateAndPublishAsync(host, Entries.Author("Kari")));
        var docs = Guid.Parse(await Entries.CreateAndPublishAsync(host, Entries.LandingPage("docs-nb", "Docs NB", "docs").With("locale", "nb")));
        var docsOther = Guid.Parse(await Entries.CreateAndPublishAsync(host, Entries.LandingPage("docs-other", "Docs other", "docs", parent: docs.ToString()).With("locale", "nb")));

        // A page that exists only in an unpublished changeset, created by its own changeset.
        var creation = Guid.Parse(await Cs.CreateAsync(host, "New page"));
        var temp = Guid.Parse((string)(await host.Authoring.PostJson("entries",
            Entries.LandingPage("temp", "Temp", "main", parent: home.ToString()).With("changeset", creation))).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!);
        (await host.Authoring.PostJson($"changesets/{creation}/request-review")).Expect(HttpStatusCode.OK);

        // A draft edit in one locale, covered by a locale-limited approver.
        var localeDraft = Guid.Parse(await Cs.CreateAsync(host, "Docs text"));
        (await Cs.PatchAsync(host, docs.ToString(), localeDraft.ToString(), new JsonObject { ["heading"] = "Docs NB edited" }, "nb")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{localeDraft}/request-review")).Expect(HttpStatusCode.OK);

        // A page the own-only approver created.
        const string Own = "own@example.com";
        await UserAsync(host, Own, new GrantedRole("editor", new GrantLimits { OwnOnly = true }));
        using var ownClient = host.CreateAuthoringClient(await GrantLimitTests.TokenForAsync(host, Own));
        var ownPage = Guid.Parse((string)(await ownClient.PostJson("entries", Entries.LandingPage("mine", "Mine", "main", parent: home.ToString())))
            .Expect(HttpStatusCode.Created).Json["entry"]!["id"]!);
        (await host.Authoring.PostJson($"entries/{ownPage}/publish")).Expect(HttpStatusCode.OK);

        await using var session = await host.Services.GetRequiredService<IStorage>().BeginAsync(Ct);
        async Task<Guid> AddAsync(string title, Func<Guid, Task> change)
        {
            var id = Guid.CreateVersion7(at);
            await InsertChangesetAsync(session, id, title, at);
            await change(id);
            at = at.AddSeconds(1);
            return id;
        }
        var unpublishOther = await AddAsync("Other", id => InsertChangeAsync(session, id, other, ChangeKinds.Unpublish, at));
        var deletePost = await AddAsync("Delete", id => InsertChangeAsync(session, id, post, ChangeKinds.Delete, at));
        var move = await AddAsync("Move", id => InsertChangeAsync(session, id, movePage, ChangeKinds.Move, at, new JsonObject { ["parent"] = other.ToString(), ["sortKey"] = "" }));
        var empty = await AddAsync("Empty", _ => Task.CompletedTask);
        var unplaceable = await AddAsync("Unplaceable", id => InsertChangeAsync(session, id, temp, ChangeKinds.Unpublish, at));
        var unpublishAuthor = await AddAsync("Author", id => InsertChangeAsync(session, id, author, ChangeKinds.Unpublish, at));
        var unpublishDocs = await AddAsync("Docs", id => InsertChangeAsync(session, id, docsOther, ChangeKinds.Unpublish, at));
        var unpublishDeep = await AddAsync("Deep", id => InsertChangeAsync(session, id, deep, ChangeKinds.Unpublish, at));
        var unpublishOwn = await AddAsync("Own", id => InsertChangeAsync(session, id, ownPage, ChangeKinds.Unpublish, at));
        await session.CommitAsync(Ct);

        return new Corpus(blog, empty, unplaceable, [empty, unplaceable]);
    }

    private static async Task AssertMatchesApproversAsync(AroniaTestHost host, Actor approver, Corpus corpus)
    {
        var waiting = await WalkWaitingAsync(host, approver);
        var expected = new HashSet<Guid>();
        string? after = null;
        do
        {
            var page = await AsAsync(host, approver, new ListChangesets { State = ChangesetStates.InReview, Limit = 200, After = after });
            foreach (var item in page.Items)
            {
                var view = await AsAsync(host, approver, new GetChangeset { Changeset = item.Id });
                if (corpus.Special.Contains(item.Id))
                {
                    // Nothing to approve, or can't be placed: not a "yes" or a "no" from approvers, yet it is listed.
                    Assert.Null(view.Review.Approvers);
                    expected.Add(item.Id);
                    continue;
                }
                // Null also when the approver may not work with the changeset at all, so it isn't theirs to approve.
                if (view.Review.Approvers?.You == true)
                {
                    expected.Add(item.Id);
                }
            }
            after = page.Next;
        } while (after is not null);
        Assert.Equal(expected.Order(), waiting.Order());
    }

    [Fact]
    public async Task Limited_grants_list_the_same_changesets_as_changesets_get_says_they_can_approve()
    {
        await using var host = await StartAsync();
        var corpus = await SeedCorpusAsync(host);

        (var type, var subtree, var locale, var site) = ("type@example.com", "subtree@example.com", "locale@example.com", "site@example.com");
        await UserAsync(host, type, new GrantedRole("editor", new GrantLimits { Types = ["author"] }));
        await UserAsync(host, subtree, new GrantedRole("editor", new GrantLimits { Site = "main", Subtree = corpus.Blog }));
        await UserAsync(host, locale, new GrantedRole("editor", new GrantLimits { Locales = ["nb"] }));
        await UserAsync(host, site, new GrantedRole("editor", new GrantLimits { Site = "docs" }));

        foreach (var user in new[] { type, subtree, locale, site, "own@example.com" })
        {
            await AssertMatchesApproversAsync(host, await ActorAsync(host, user), corpus);
        }
    }
}
