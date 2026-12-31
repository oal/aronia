using System.Net;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Aronia.Postgres;
using Aronia.Content;
using Aronia.Events;
using Aronia.Identity;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Operations.Changesets;
using Aronia.Operations.Entries;
using Aronia.Operations.Runs;
using Aronia.Operations.Tokens;
using Aronia.Plans;
using Aronia.Problems;
using Aronia.Storage;
using Aronia.Sync;
using Aronia.TestStorage;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>A migration over landing pages, used to test a migration changeset that a limited actor doesn't see.</summary>
public sealed class DocsLandingMigration() : ContentMigration<TestModel.LandingPage>("2027-06-docs-heading")
{
    public override void Migrate(TestModel.LandingPage current, EntryPlan<TestModel.LandingPage> plan)
    {
        if (current.Heading != "Migrated")
        {
            plan.Set(p => p.Heading, "Migrated");
        }
    }
}

/// <summary>
/// Who sees a changeset and who may rename it (docs/spec/09-security.md#changesets-and-sites): for an actor who reads only
/// some sites, a changeset whose entries are all of other sites is not there, in any operation.
/// </summary>
public sealed class ChangesetSiteTests
{
    private const string Lead = "lead@example.com";
    private const string Main = "main@example.com";
    private const string Docs = "docs@example.com";
    private const string Split = "split@example.com";
    private const string Approver = "approver@example.com";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<AroniaTestHost> StartAsync(Dictionary<string, string?>? extra = null)
    {
        var configuration = new Dictionary<string, string?>
        {
            ["Aronia:Access:Roles:authors:0"] = "content.write",
            ["Aronia:Access:Roles:authors:1"] = "content.publish",
            ["Aronia:Access:Roles:approver:0"] = "content.read",
            ["Aronia:Access:Roles:approver:1"] = "content.publish",
            ["Aronia:Access:Roles:approver:2"] = "changesets.approve",
            ["Aronia:Access:Roles:reviewer:0"] = "content.read",
            ["Aronia:Access:Roles:reviewer:1"] = "content.publish",
            ["Aronia:Access:Roles:reviewer:2"] = "changesets.approve",
            ["Aronia:Access:Roles:approverWriter:0"] = "content.write",
            ["Aronia:Access:Roles:approverWriter:1"] = "content.publish",
            ["Aronia:Access:Roles:approverWriter:2"] = "changesets.approve",
            [$"Aronia:Access:Grants:{Approver}:Roles:0"] = "approver",
            [$"Aronia:Access:Grants:{Approver}:Site"] = "main",
            [$"Aronia:Access:Grants:{Lead}:Roles:0"] = "editor",
            [$"Aronia:Access:Grants:{Main}:Roles:0"] = "editor",
            [$"Aronia:Access:Grants:{Main}:Site"] = "main",
            [$"Aronia:Access:Grants:{Docs}:Roles:0"] = "editor",
            [$"Aronia:Access:Grants:{Docs}:Site"] = "docs",
        };
        if (extra is not null)
        {
            foreach (var (key, value) in extra)
            {
                configuration[key] = value;
            }
        }
        var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<TestModel.MainSite>().AddSite<TestModel.DocsSite>().AddIdentity()
            .AddContentMigration<DocsLandingMigration>(), configuration: configuration);
        // Reads both sites, changes content in main alone.
        (await host.Authoring.PostJson("users", new JsonObject
        {
            ["email"] = Split,
            ["grants"] = new JsonArray(new JsonObject { ["role"] = "viewer" }, new JsonObject { ["role"] = "editor", ["site"] = "main" }),
        })).Expect(HttpStatusCode.Created);
        return host;
    }

    private static async Task<Actor> ReviewerActorAsync(AroniaTestHost host, string user)
    {
        var actor = await ActorAsync(host, user);
        var now = host.Clock.GetUtcNow();
        var session = Guid.CreateVersion7(now);
        await Database.ExecuteAsync(host, """
            INSERT INTO aronia.user_sessions (id, user_id, secret_hash, method, authenticated_at, created_at, expires_at, stepped_up_at, step_up_method)
            VALUES ($1, $2, $3, 'passkey', $4, $4, $5, $4, 'passkey')
            """, session, user, RandomNumberGenerator.GetBytes(32), now, now.AddHours(1));
        return actor with { SessionId = session };
    }

    private static async Task<Actor> ActorAsync(AroniaTestHost host, string user)
    {
        var access = host.Services.GetRequiredService<AccessOptions>();
        await using var read = await host.Services.GetRequiredService<IStorage>().BeginReadAsync(Ct);
        var grants = (await AccessGrants.LoadAsync(read.Identity, access, user, null, Ct)).Grants;
        return Actor.ForUser(user, access, ["*"]).WithGrants(grants, access);
    }

    private static Task<T> AsAsync<T>(AroniaTestHost host, Actor actor, IOperation<T> operation, bool dryRun = false) =>
        host.Executor.ExecuteAsync(operation, new ExecutionOptions(actor) { DryRun = dryRun });

    private sealed record Content(Guid Author, Guid MainPage, Guid DocsPage);

    private sealed record Sets(Guid InMain, Guid InDocs, Guid InBoth, Guid OfShared, Guid Empty, Guid AbandonedDocs, Guid PublishedDocs, Guid AbandonedMain)
    {
        public Guid[] SeenByMain => [InMain, InBoth, OfShared, Empty, AbandonedMain];

        public Guid[] All => [InMain, InDocs, InBoth, OfShared, Empty, AbandonedDocs, PublishedDocs, AbandonedMain];
    }

    private static async Task<(Content, Sets)> SeedAsync(AroniaTestHost host)
    {
        var author = Guid.Parse(await Entries.CreateAndPublishAsync(host, Entries.Author("Kari")));
        var main = Guid.Parse(await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main")));
        var docs = Guid.Parse(await Entries.CreateAndPublishAsync(host, Entries.LandingPage("help", site: "docs")));
        var content = new Content(author, main, docs);
        async Task<Guid> ChangesetAsync(string title, params Guid[] entries)
        {
            var created = await host.ExecuteAsync(new CreateChangeset { Title = title });
            foreach (var entry in entries)
            {
                await EditAsync(host, created.Id, entry, "Changed in " + title);
            }
            return created.Id;
        }

        var inMain = await ChangesetAsync("Main work", main);
        var inDocs = await ChangesetAsync("Docs work", docs);
        var both = await ChangesetAsync("Both", main, docs);
        var shared = await ChangesetAsync("Shared work");
        await EditAsync(host, shared, author, "Kari Nordmann", "name");
        var empty = await ChangesetAsync("Nothing yet");
        var abandonedDocs = await ChangesetAsync("Dropped docs", docs);
        var other = Guid.Parse(await Entries.CreateAndPublishAsync(host, Entries.LandingPage("faq", site: "docs", parent: docs.ToString())));
        var publishedDocs = await ChangesetAsync("Shipped docs", other);
        await host.ExecuteAsync(new PublishChangeset { Changeset = publishedDocs });
        var abandonedMain = await ChangesetAsync("Dropped main", main);
        await AbandonAsync(host, abandonedDocs);
        await AbandonAsync(host, abandonedMain);
        return (content, new Sets(inMain, inDocs, both, shared, empty, abandonedDocs, publishedDocs, abandonedMain));
    }

    private static Task EditAsync(AroniaTestHost host, Guid changeset, Guid entry, string text, string field = "heading") => host.ExecuteAsync(new UpdateEntry
    {
        Entry = new EntryRef(entry),
        Changeset = changeset,
        Set = new JsonObject { [field] = text },
    });

    private static async Task AbandonAsync(AroniaTestHost host, Guid changeset) =>
        (await host.Authoring.PostConfirmed($"changesets/{changeset}/abandon")).Expect(HttpStatusCode.OK);

    private static async Task<IReadOnlyList<Guid>> ListAsync(AroniaTestHost host, Actor actor, string? site = null)
    {
        var all = new List<Guid>();
        string? after = null;
        do
        {
            var page = await AsAsync(host, actor, new ListChangesets { Limit = 2, After = after, Site = site });
            // A page is full unless it is the last: what is left out leaves no hole.
            Assert.True(page.Next is null || page.Items.Count == 2);
            all.AddRange(page.Items.Select(i => i.Id));
            after = page.Next;
        }
        while (after is not null);
        return all;
    }

    /// <summary>Every operation that takes a changeset, as a call for one.</summary>
    private static IReadOnlyList<(string Name, Func<AroniaTestHost, Actor, Content, Guid, Task> Call)> Operations =>
    [
        ("get", (h, a, _, id) => AsAsync(h, a, new GetChangeset { Changeset = id })),
        ("diff", (h, a, _, id) => AsAsync(h, a, new DiffChangeset { Changeset = id })),
        ("compare", (h, a, _, id) => AsAsync(h, a, new CompareChangeset { Changeset = id })),
        ("validate", (h, a, _, id) => AsAsync(h, a, new ValidateChangeset { Changeset = id })),
        ("update", (h, a, _, id) => AsAsync(h, a, new UpdateChangeset { Changeset = id, Title = "Mine now" })),
        ("addEntry", (h, a, c, id) => AsAsync(h, a, new AddChangesetEntry { Changeset = id, Entry = new EntryRef(c.MainPage) })),
        ("removeEntry", (h, a, c, id) => AsAsync(h, a, new RemoveChangesetEntry { Changeset = id, Entry = new EntryRef(c.MainPage) })),
        ("requestReview", (h, a, _, id) => AsAsync(h, a, new RequestChangesetReview { Changeset = id })),
        ("approve", (h, a, _, id) => AsAsync(h, a, new ApproveChangeset { Changeset = id, ContentHash = "sha256:00" })),
        ("reject", (h, a, _, id) => AsAsync(h, a, new RejectChangeset { Changeset = id, Comment = "No" })),
        ("publish", (h, a, _, id) => AsAsync(h, a, new PublishChangeset { Changeset = id })),
        ("schedule", (h, a, _, id) => AsAsync(h, a, new ScheduleChangeset { Changeset = id, PublishAt = DateTimeOffset.UtcNow.AddYears(5) })),
        ("unschedule", (h, a, _, id) => AsAsync(h, a, new UnscheduleChangeset { Changeset = id })),
        ("abandon", (h, a, _, id) => AsAsync(h, a, new AbandonChangeset { Changeset = id }, dryRun: true)),
        ("entries.get", (h, a, c, id) => AsAsync(h, a, new GetEntry { Entry = new EntryRef(c.MainPage), Changeset = id })),
        ("entries.find", (h, a, _, id) => AsAsync(h, a, new FindEntries { Changeset = id })),
        ("entries.search", (h, a, _, id) => AsAsync(h, a, new SearchEntries { Q = "hello", Changeset = id })),
        ("sites.tree", (h, a, _, id) => AsAsync(h, a, new GetSiteTree { Site = "main", Changeset = id })),
        ("entries.whereUsed", (h, a, c, id) => AsAsync(h, a, new WhereUsed { Entry = new EntryRef(c.Author), Changeset = id })),
        ("entries.update", (h, a, c, id) => AsAsync(h, a, new UpdateEntry { Entry = new EntryRef(c.MainPage), Changeset = id, Set = new JsonObject { ["heading"] = "Mine" } })),
        ("drafts.lease", (h, a, c, id) => AsAsync(h, a, new TakeLease { Entry = new EntryRef(c.MainPage), Changeset = id })),
        ("previewTokens.create", (h, a, _, id) => AsAsync(h, a, new CreatePreviewToken { Site = "main", Changesets = [id] })),
        ("plans.apply", (h, a, c, id) => AsAsync(h, a, PlanInto(c, id))),
    ];

    private static ApplyPlan PlanInto(Content c, Guid changeset) => new()
    {
        Plan = new PlanDocument { Changeset = new PlanChangeset { Id = changeset, Title = "Plan" }, Steps = [new PlanStep { Set = c.MainPage.ToString(), Fields = new JsonObject { ["heading"] = "Planned" } }] },
    };

    /// <summary>What a call answered, with the id it named and the trace taken out: a problem's JSON, or "succeeded".</summary>
    private static async Task<string> AnswerAsync(Func<Task> call, Guid named)
    {
        try
        {
            await call();
            return "succeeded";
        }
        catch (ProblemException ex)
        {
            var problem = ex.Problem;
            return $"{problem.Code} {problem.Reason} {problem.Title} {problem.Detail} {problem.Hint} {string.Join(';', problem.Errors.Select(e => e.Pointer + " " + e.Message))} {problem.Extensions?.ToJsonString()}"
                .Replace(named.ToString(), "<id>", StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_changeset_of_other_sites_answers_every_operation_as_an_unknown_one()
    {
        await using var host = await StartAsync();
        var (content, sets) = await SeedAsync(host);
        var person = await ActorAsync(host, Main);
        Actor[] actors =
        [
            person,
            person with { Client = "claude-code", Agent = true },
            person with { Client = Actor.AssistantClient, Agent = true, Assistant = true },
            await ActorAsync(host, Approver),
        ];

        foreach (var actor in actors)
        {
            foreach (var hidden in new[] { sets.InDocs, sets.AbandonedDocs, sets.PublishedDocs })
            {
                foreach (var (name, call) in Operations)
                {
                    var unknown = Guid.CreateVersion7();
                    // plans.apply makes a changeset of an id that names none: dry-run that call so the id stays free for
                    // reading as unknown below. What the actor has no permission for at all is refused before any id is looked at.
                    var unknownAnswer = name == "plans.apply"
                        ? await AnswerAsync(() => AsAsync(host, actor, PlanInto(content, unknown), dryRun: true), unknown)
                        : await AnswerAsync(() => call(host, actor, content, unknown), unknown);
                    // For an actor allowed to call plans.apply, the id that names a hidden changeset is answered as an
                    // unknown id is by a read.
                    var expected = name == "plans.apply" && !unknownAnswer.StartsWith("Refused", StringComparison.Ordinal)
                        ? await AnswerAsync(() => AsAsync(host, actor, new GetChangeset { Changeset = unknown }), unknown)
                        : unknownAnswer;
                    var answer = await AnswerAsync(() => call(host, actor, content, hidden), hidden);
                    Assert.True(expected == answer, $"{name} for {actor.Client ?? "a person"}: {answer} is not {expected}");
                    if (!answer.StartsWith("Refused", StringComparison.Ordinal))
                    {
                        Assert.Contains("changeset", answer, StringComparison.Ordinal);
                        Assert.StartsWith("NotFound", answer, StringComparison.Ordinal);
                    }
                }
            }
            var check = await AsAsync(host, actor, new CheckPlan
            {
                Plan = new PlanDocument { Changeset = new PlanChangeset { Id = sets.InDocs, Title = "Plan" }, Steps = [] },
            });
            Assert.Contains(check.Problems, p => p.Path == "/changeset/id");
        }
    }

    [Fact]
    public async Task Lists_leave_it_out_and_everything_else_is_there()
    {
        await using var host = await StartAsync();
        var (_, sets) = await SeedAsync(host);
        var lead = await ActorAsync(host, Lead);
        var main = await ActorAsync(host, Main);

        Assert.Equal(sets.All.Order(), (await ListAsync(host, lead)).Order());
        Assert.Equal(sets.SeenByMain.Order(), (await ListAsync(host, main)).Order());
        Assert.Equal([sets.InBoth], await ListAsync(host, main, site: "docs"));
        foreach (var id in sets.SeenByMain)
        {
            Assert.Equal(id, (await AsAsync(host, main, new GetChangeset { Changeset = id })).Id);
        }
        // Awaiting review, and the states a list reads by review, go by the same rule.
        await host.ExecuteAsync(new RequestChangesetReview { Changeset = sets.InDocs });
        Assert.Empty((await AsAsync(host, main, new ListChangesets { State = ChangesetStates.InReview })).Items);
        Assert.Single((await AsAsync(host, lead, new ListChangesets { State = ChangesetStates.InReview })).Items);
    }

    [Fact]
    public async Task Entries_added_or_removed_change_who_sees_it_and_its_owner_and_authors_always_do()
    {
        await using var host = await StartAsync();
        var (content, sets) = await SeedAsync(host);
        var main = await ActorAsync(host, Main);

        await EditAsync(host, sets.InDocs, content.MainPage, "Joined");
        Assert.Equal(sets.InDocs, (await AsAsync(host, main, new GetChangeset { Changeset = sets.InDocs })).Id);
        await host.ExecuteAsync(new RemoveChangesetEntry { Changeset = sets.InDocs, Entry = new EntryRef(content.MainPage) });
        await Assert.ThrowsAsync<ProblemException>(() => AsAsync(host, main, new GetChangeset { Changeset = sets.InDocs }));

        // Owns: made it, then someone else put only docs content in it.
        var owned = (await AsAsync(host, main, new CreateChangeset { Title = "Mine" })).Id;
        await EditAsync(host, owned, content.DocsPage, "By the lead");
        Assert.Contains(owned, await ListAsync(host, main));
        Assert.Equal("Mine", (await AsAsync(host, main, new GetChangeset { Changeset = owned })).Title);

        // Wrote to it: its own page is taken out again by someone else.
        var written = (await host.ExecuteAsync(new CreateChangeset { Title = "Ours" })).Id;
        await AsAsync(host, main, new UpdateEntry { Entry = new EntryRef(content.MainPage), Changeset = written, Set = new JsonObject { ["heading"] = "Mine" } });
        await EditAsync(host, written, content.DocsPage, "Theirs");
        await host.ExecuteAsync(new RemoveChangesetEntry { Changeset = written, Entry = new EntryRef(content.MainPage) });
        Assert.Contains(written, await ListAsync(host, main));
        Assert.Equal(written, (await AsAsync(host, main, new GetChangeset { Changeset = written })).Id);
    }

    [Fact]
    public async Task Renaming_takes_the_owner_or_the_right_to_change_content_in_one_of_its_sites()
    {
        await using var host = await StartAsync();
        var (content, sets) = await SeedAsync(host);
        var split = await ActorAsync(host, Split);
        var main = await ActorAsync(host, Main);
        var lead = await ActorAsync(host, Lead);

        foreach (var id in new[] { sets.InDocs, sets.OfShared })
        {
            var view = await AsAsync(host, split, new GetChangeset { Changeset = id });
            Assert.False(view.MayRename);
            var refused = await Assert.ThrowsAsync<ProblemException>(() => AsAsync(host, split, new UpdateChangeset { Changeset = id, Title = "Renamed" }));
            Assert.Equal("missingPermission", refused.Problem.Reason);
            Assert.Null((await AsAsync(host, lead, new GetChangeset { Changeset = id })).MayRename);
        }
        // Main alone changes no shared entry, and so renames no changeset of shared entries only.
        Assert.False((await AsAsync(host, main, new GetChangeset { Changeset = sets.OfShared })).MayRename);
        // Any limited grant gets the answer: a types limit with an unlimited read grant isn't site-limited, and gets true or false.
        var access = host.Services.GetRequiredService<AccessOptions>();
        var byType = Actor.ForUser("type-reader@example.com", access, ["*"]).WithGrants(
            [new GrantedRole("viewer", new GrantLimits()), new GrantedRole("editor", new GrantLimits { Types = ["landingPage"] })], access);
        Assert.True((await AsAsync(host, byType, new GetChangeset { Changeset = sets.InDocs })).MayRename);
        foreach (var id in new[] { sets.InMain, sets.InBoth, sets.Empty })
        {
            Assert.True((await AsAsync(host, split, new GetChangeset { Changeset = id })).MayRename);
            Assert.Equal("Renamed", (await AsAsync(host, split, new UpdateChangeset { Changeset = id, Title = "Renamed" })).Title);
        }
        var own = (await AsAsync(host, split, new CreateChangeset { Title = "Mine" })).Id;
        await EditAsync(host, own, (await AsAsync(host, lead, new FindEntries { Site = "docs" })).Items[0].Id, "Docs");
        Assert.Equal("Still mine", (await AsAsync(host, split, new UpdateChangeset { Changeset = own, Title = "Still mine" })).Title);

        // Written to it is seen, but an author who may not write in its sites may not rename it.
        var authored = (await host.ExecuteAsync(new CreateChangeset { Title = "Authored" })).Id;
        await AsAsync(host, main, new UpdateEntry { Entry = new EntryRef(content.MainPage), Changeset = authored, Set = new JsonObject { ["heading"] = "Mine" } });
        await AsAsync(host, lead, new UpdateEntry { Entry = new EntryRef(content.DocsPage), Changeset = authored, Set = new JsonObject { ["heading"] = "Theirs" } });
        await host.ExecuteAsync(new RemoveChangesetEntry { Changeset = authored, Entry = new EntryRef(content.MainPage) });
        Assert.Equal(authored, (await AsAsync(host, main, new GetChangeset { Changeset = authored })).Id);
        Assert.False((await AsAsync(host, main, new GetChangeset { Changeset = authored })).MayRename);
        var authoredRefusal = await Assert.ThrowsAsync<ProblemException>(() => AsAsync(host, main, new UpdateChangeset { Changeset = authored, Title = "Not mine" }));
        Assert.Equal("missingPermission", authoredRefusal.Problem.Reason);
    }

    [Fact]
    public async Task An_empty_changeset_stays_visible_after_it_ends()
    {
        await using var host = await StartAsync();
        var (_, sets) = await SeedAsync(host);
        var main = await ActorAsync(host, Main);
        var docs = await ActorAsync(host, Docs);
        var published = (await AsAsync(host, main, new CreateChangeset { Title = "Empty published" })).Id;
        await AsAsync(host, main, new PublishChangeset { Changeset = published });
        var abandoned = (await AsAsync(host, docs, new CreateChangeset { Title = "Empty abandoned" })).Id;
        await AbandonAsync(host, abandoned);
        foreach (var actor in new[] { main, docs })
        {
            foreach (var id in new[] { published, abandoned })
            {
                Assert.Equal(id, (await AsAsync(host, actor, new GetChangeset { Changeset = id })).Id);
            }
        }
        Assert.Contains(published, await ListAsync(host, main));
        Assert.Contains(abandoned, await ListAsync(host, docs));
    }

    [Fact]
    public async Task An_approver_limited_elsewhere_does_not_see_or_count_it()
    {
        await using var host = await StartAsync();
        var (_, sets) = await SeedAsync(host);
        await AsAsync(host, await ActorAsync(host, Lead), new RequestChangesetReview { Changeset = sets.InDocs });
        const string DocsReviewer = "docs-reviewer@example.com";
        const string MainReviewer = "main-reviewer@example.com";
        foreach (var (email, site) in new[] { (DocsReviewer, "docs"), (MainReviewer, "main") })
        {
            (await host.Authoring.PostJson("users", new JsonObject
            {
                ["email"] = email,
                ["grants"] = new JsonArray(new JsonObject { ["role"] = "reviewer", ["site"] = site }),
            })).Expect(HttpStatusCode.Created);
        }
        var docsReviewer = await ReviewerActorAsync(host, DocsReviewer);
        var mainReviewer = await ReviewerActorAsync(host, MainReviewer);
        var view = await AsAsync(host, docsReviewer, new GetChangeset { Changeset = sets.InDocs });
        var approved = await AsAsync(host, docsReviewer, new ApproveChangeset { Changeset = sets.InDocs, ContentHash = view.ContentHash });
        Assert.Equal("approved", approved.State);

        Assert.Empty((await AsAsync(host, mainReviewer, new ListChangesets { AwaitingMyReview = true })).Items);
        await Assert.ThrowsAsync<ProblemException>(() => AsAsync(host, mainReviewer, new GetChangeset { Changeset = sets.InDocs }));
        await Assert.ThrowsAsync<ProblemException>(() => AsAsync(host, mainReviewer, new ApproveChangeset { Changeset = sets.InDocs, ContentHash = view.ContentHash }));

        // An approver who loses the site's reading loses the approval's count too.
        (await host.Authoring.PutJson($"users/{DocsReviewer}/roles", new JsonObject
        {
            ["roles"] = new JsonArray(),
            ["grants"] = new JsonArray(new JsonObject { ["role"] = "reviewer", ["site"] = "main" }),
        })).Expect(HttpStatusCode.OK);
        var after = await AsAsync(host, await ActorAsync(host, Lead), new GetChangeset { Changeset = sets.InDocs });
        Assert.Equal("in_review", after.State);
        Assert.False(after.Review.Approved);
    }

    [Fact]
    public async Task A_change_that_would_break_an_unseen_scheduled_changeset_is_refused_without_naming_it()
    {
        await using var host = await StartAsync();
        // Changes authors everywhere, and reads and changes main alone otherwise.
        const string Editor = "editor@example.com";
        (await host.Authoring.PostJson("users", new JsonObject
        {
            ["email"] = Editor,
            ["grants"] = new JsonArray(new JsonObject { ["role"] = "authors", ["types"] = new JsonArray("author") }, new JsonObject { ["role"] = "editor", ["site"] = "main" }),
        })).Expect(HttpStatusCode.Created);
        var (_, root) = await Entries.DocsRootAsync(host);
        var author = Guid.Parse(await Entries.CreateAndPublishAsync(host, Entries.Author("Ola")));
        var changeset = (await host.ExecuteAsync(new CreateChangeset { Title = "Secret launch" })).Id;
        await AsAsync(host, await ActorAsync(host, Lead), new CreateEntry
        {
            Type = "article", Site = "docs", Parent = Guid.Parse(root), Changeset = changeset,
            Fields = new JsonObject { ["slug"] = "launch", ["heading"] = "Launch", ["publishedOn"] = "2027-03-01", ["author"] = author.ToString() },
        });
        await host.ExecuteAsync(new ScheduleChangeset { Changeset = changeset, PublishAt = DateTimeOffset.UtcNow.AddYears(1) });
        var editor = await ActorAsync(host, Editor);

        var refused = await Assert.ThrowsAsync<ProblemException>(() => AsAsync(host, editor, new UnpublishEntry { Entry = author }, dryRun: true));

        Assert.Equal("breaksScheduled", refused.Problem.Reason);
        var text = $"{refused.Problem.Detail} {refused.Problem.Hint} {string.Join(';', refused.Problem.Errors.Select(e => e.Pointer + e.Message))} {refused.Problem.Extensions?.ToJsonString()}";
        Assert.DoesNotContain("Secret", text, StringComparison.Ordinal);
        Assert.DoesNotContain(changeset.ToString(), text, StringComparison.Ordinal);
        Assert.Null(refused.Problem.Fix);
        // Whoever reads docs is told which.
        var lead = await ActorAsync(host, Lead);
        var seen = await Assert.ThrowsAsync<ProblemException>(() => AsAsync(host, lead, new UnpublishEntry { Entry = author }, dryRun: true));
        Assert.Contains("Secret launch", seen.Problem.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_filtered_list_on_ten_thousand_changesets_uses_the_listing_index()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Postgres's query plan; SQLite's counterpart is in ChangesetListingTests.");
        await using var host = await StartAsync();
        await Database.ExecuteAsync(host, """
            INSERT INTO aronia.changesets (id, title, kind, owner, state, version, created_at, updated_at)
            SELECT ('01900000-0000-7000-8000-' || lpad(n::text, 12, '0'))::uuid, 'C' || n, 'named',
                   '{"kind":"user","id":"someone","client":null}'::jsonb, 'open', 1, now(), now() - n * interval '1 second'
            FROM generate_series(1, 10000) n;
            INSERT INTO aronia.entries (id, type, site_id, lifecycle, created_at, created_by)
            SELECT ('01910000-0000-7000-8000-' || lpad(n::text, 12, '0'))::uuid, 'note',
                   CASE WHEN n % 2 = 0 THEN 'main' ELSE 'docs' END, 'active', now(), '{"kind":"system","id":"seed"}'::jsonb
            FROM generate_series(1, 10000) n;
            INSERT INTO aronia.changes (changeset_id, entry_id, locale, kind, payload, created_at, created_by)
            SELECT ('01900000-0000-7000-8000-' || lpad(n::text, 12, '0'))::uuid,
                   ('01910000-0000-7000-8000-' || lpad(n::text, 12, '0'))::uuid,
                   NULL, 'visibility', '{}'::jsonb, now(), '{"kind":"system","id":"seed"}'::jsonb
            FROM generate_series(1, 10000) n;
            ANALYZE aronia.changesets; ANALYZE aronia.changes; ANALYZE aronia.entries;
            """);
        var main = await ActorAsync(host, Main);
        var page = await AsAsync(host, main, new ListChangesets { Limit = 50 });
        Assert.Equal(50, page.Items.Count);
        Assert.All(page.Items, item => Assert.Equal(["main"], item.Sites));

        var audience = ChangesetAccess.AudienceOf(main)!;
        var sql = PostgresContentStore.ListChangesetsSql(new ChangesetListFilter { Audience = audience }, byPublishAt: false);
        await using var connection = new NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(Ct);
        await using (var path = new NpgsqlCommand("SET search_path = aronia", connection))
        {
            await path.ExecuteNonQueryAsync(Ct);
        }
        await using var explain = new NpgsqlCommand("EXPLAIN (ANALYZE, BUFFERS, TIMING OFF) " + sql, connection);
        NpgsqlParameter[] parameters =
        [
            Sql.NullTextArray(), Sql.Text(null), Sql.Int(50), Sql.Time(null), Sql.Uuid(null),
            Sql.Text(null), Sql.Text(null), Sql.Text(null), Sql.Text(null), Sql.Text(null), Sql.Text(null),
            Sql.TextArray(audience.Sites), Sql.Text(audience.Kind.ToString().ToLowerInvariant()), Sql.Text(audience.Id),
        ];
        explain.Parameters.AddRange(parameters);
        var lines = new List<string>();
        await using (var reader = await explain.ExecuteReaderAsync(Ct))
        {
            while (await reader.ReadAsync(Ct))
            {
                lines.Add(reader.GetString(0));
            }
        }
        var plan = string.Join("\n", lines);
        Assert.Contains("Index Scan using changesets_listing on changesets c", plan, StringComparison.Ordinal);
        Assert.DoesNotContain("Seq Scan on changesets", plan, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_entrys_history_leaves_out_checkpoints_and_events_of_an_unseen_changeset()
    {
        await using var host = await StartAsync();
        var lead = await ActorAsync(host, Lead);
        var main = await ActorAsync(host, Main);
        var page = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("history", "History", site: "main"));
        var docsPage = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("history-docs", "History docs", site: "docs"));
        var pageId = Guid.Parse(page);

        // A visible shared checkpoint first, so the hidden one is newer in both time and number.
        await AsAsync(host, lead, new UpdateEntry { Entry = new EntryRef(pageId), Set = new JsonObject { ["summary"] = "Shared draft" }, Target = "shared" });
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        var visibleCheckpoint = (await AsAsync(host, lead, new CheckpointDraft { Entry = new EntryRef(pageId), Target = "shared", Note = "Visible note" })).Versions.Single().Id;
        host.Clock.Advance(TimeSpan.FromMinutes(1));

        var changeset = (await AsAsync(host, lead, new CreateChangeset { Title = "Mixed history" })).Id;
        await EditAsync(host, changeset, pageId, "Hidden heading");
        await EditAsync(host, changeset, Guid.Parse(docsPage), "Docs heading");
        var hiddenCheckpoint = (await AsAsync(host, lead, new CheckpointDraft { Entry = new EntryRef(pageId), Changeset = changeset, Note = "Hidden note" })).Versions.Single().Id;
        Assert.Contains(hiddenCheckpoint, (await AsAsync(host, lead, new ListVersions { Entry = new EntryRef(pageId), Limit = 100 })).Items.Select(v => v.Id));

        // The changeset loses its main entry: what is left is docs, so it isn't there for the main reader.
        await AsAsync(host, lead, new RemoveChangesetEntry { Changeset = changeset, Entry = new EntryRef(pageId) });
        await Assert.ThrowsAsync<ProblemException>(() => AsAsync(host, main, new GetChangeset { Changeset = changeset }));

        // SQL filters before the page limit: the latest visible version is returned, not the newer hidden checkpoint.
        var pageOne = await AsAsync(host, main, new ListVersions { Entry = new EntryRef(pageId), Limit = 1 });
        Assert.Equal(visibleCheckpoint, Assert.Single(pageOne.Items).Id);
        var allVersions = await AsAsync(host, main, new ListVersions { Entry = new EntryRef(pageId), Limit = 100 });
        Assert.Contains(allVersions.Items, v => v.Id == visibleCheckpoint);
        Assert.DoesNotContain(allVersions.Items, v => v.Id == hiddenCheckpoint || v.Changeset == changeset);
        var eventsOne = await AsAsync(host, main, new ListEntryEvents { Entry = new EntryRef(pageId), Limit = 1 });
        Assert.Null(Assert.Single(eventsOne.Items).Changeset);
        var allEvents = await AsAsync(host, main, new ListEntryEvents { Entry = new EntryRef(pageId), Limit = 100 });
        Assert.All(allEvents.Items, e => Assert.NotEqual(changeset, e.Changeset));
        Assert.All(allEvents.Items, e => Assert.DoesNotContain("Hidden note", e.Payload.ToJsonString(), StringComparison.Ordinal));

        // A checkpoint named directly answers as an unknown version does, wherever a version is taken.
        var unknown = Guid.CreateVersion7();
        async Task<string> HiddenAsync(Func<Task> call) => await AnswerAsync(call, hiddenCheckpoint);
        async Task<string> UnknownAsync(Func<Task> call) => await AnswerAsync(call, unknown);
        Assert.Equal(await UnknownAsync(() => AsAsync(host, main, new GetVersion { Entry = new EntryRef(pageId), Version = unknown })),
            await HiddenAsync(() => AsAsync(host, main, new GetVersion { Entry = new EntryRef(pageId), Version = hiddenCheckpoint })));
        Assert.Equal(await UnknownAsync(() => AsAsync(host, main, new GetEntry { Entry = new EntryRef(pageId) with { Version = unknown } })),
            await HiddenAsync(() => AsAsync(host, main, new GetEntry { Entry = new EntryRef(pageId) with { Version = hiddenCheckpoint } })));
        Assert.Equal(await UnknownAsync(() => AsAsync(host, main, new RestoreVersion { Entry = new EntryRef(pageId), Version = unknown, Target = "shared" })),
            await HiddenAsync(() => AsAsync(host, main, new RestoreVersion { Entry = new EntryRef(pageId), Version = hiddenCheckpoint, Target = "shared" })));
        Assert.Equal(await UnknownAsync(() => AsAsync(host, main, new DiffEntry { Entry = new EntryRef(pageId), From = unknown.ToString(), To = "published" })),
            await HiddenAsync(() => AsAsync(host, main, new DiffEntry { Entry = new EntryRef(pageId), From = hiddenCheckpoint.ToString(), To = "published" })));

        // A published version is never left out, even when its changeset is one the reader doesn't see.
        var publishedVersion = (await AsAsync(host, lead, new ListVersions { Entry = new EntryRef(pageId), Kind = VersionRow.Published })).Items.Single().Id;
        var mainOnly = (await AsAsync(host, lead, new CreateChangeset { Title = "Main only" })).Id;
        await EditAsync(host, mainOnly, pageId, "Only main");
        await Database.ExecuteAsync(host, "UPDATE aronia.versions SET changeset_id = $1 WHERE id = $2", mainOnly, publishedVersion);
        await using var read = await host.Services.GetRequiredService<IStorage>().BeginReadAsync(Ct);
        var docsOnly = new ChangesetAudience(["docs", ChangesetAudience.Shared], ActorKind.User, Main);
        var raw = await read.Content.ListVersionsAsync(pageId, null, null, null, null, 100, Ct, docsOnly);
        Assert.Contains(raw, v => v.Id == publishedVersion && v.Kind == VersionRow.Published);
    }

    [Fact]
    public async Task Sync_refuses_a_waiting_pending_changeset_it_does_not_see()
    {
        await using var host = await StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Sync:PushFrom:0"] = "development",
            ["Aronia:Sync:Sources:prod:Url"] = "http://127.0.0.1:1",
            ["Aronia:Sync:Sources:prod:Token"] = "test",
        });
        var lead = await ActorAsync(host, Lead);
        var main = await ActorAsync(host, Main);
        var docsPage = Guid.Parse(await Entries.CreateAndPublishAsync(host, Entries.LandingPage("sync-docs", "Sync docs", site: "docs")));
        var hidden = (await AsAsync(host, lead, new CreateChangeset { Title = "Sync pending" })).Id;
        await EditAsync(host, hidden, docsPage, "Synced");
        var environment = Guid.CreateVersion7();
        await Database.ExecuteAsync(host, """
            INSERT INTO aronia.sync_sources (name, direction, source_id, source_name, source_kind, cursor, pending_changeset, caught_up, last_synced_at, last_published_at, updated_at)
            VALUES ('prod', 'pull', NULL, 'prod', 'production', '812.1', $1, false, NULL, NULL, $2)
            """, hidden, host.Clock.GetUtcNow());
        await Database.ExecuteAsync(host, """
            INSERT INTO aronia.sync_sources (name, direction, source_id, source_name, source_kind, cursor, pending_changeset, caught_up, last_synced_at, last_published_at, updated_at)
            VALUES ($3, 'push', $4, 'development', 'development', NULL, $1, false, NULL, NULL, $2)
            """, hidden, host.Clock.GetUtcNow(), "push:" + environment, environment);

        Assert.Null(Assert.Single((await AsAsync(host, main, new ListSyncSources())).Items, i => i.Name == "prod").PendingChangeset);
        Assert.Equal(hidden, Assert.Single((await AsAsync(host, lead, new ListSyncSources())).Items, i => i.Name == "prod").PendingChangeset);

        var page = new SyncChanges(new SyncEnvironment(environment, "development", "development"), "sha256:x", null, [], "812.2", false);
        var refusedPush = await Assert.ThrowsAsync<ProblemException>(() => AsAsync(host, main, new SyncPush { Changes = page }));
        Assert.Equal(("conflict", "syncChangesetWaiting"), (refusedPush.Problem.Code.WireName(), refusedPush.Problem.Reason));
        var refusedPull = await Assert.ThrowsAsync<ProblemException>(() => AsAsync(host, main, new SyncPull { Source = "prod" }));
        Assert.Equal(("conflict", "syncChangesetWaiting"), (refusedPull.Problem.Code.WireName(), refusedPull.Problem.Reason));
        Assert.Equal(2, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.sync_sources WHERE pending_changeset = $1", hidden));
    }

    [Fact]
    public async Task An_applied_migration_in_an_unseen_changeset_is_still_reported_as_applied_without_its_changeset()
    {
        await using var host = await StartAsync();
        var lead = await ActorAsync(host, Lead);
        var main = await ActorAsync(host, Main);
        var docs = await ActorAsync(host, Docs);
        await Entries.CreateAndPublishAsync(host, Entries.LandingPage("migrate", "Before", site: "docs"));
        var applied = await AsAsync(host, lead, new RunContentMigration { Migration = "2027-06-docs-heading", Publish = true });
        Assert.False(applied.AlreadyApplied);
        Assert.NotNull(applied.Changeset);

        var byMain = await AsAsync(host, main, new RunContentMigration { Migration = "2027-06-docs-heading", Publish = true });
        Assert.True(byMain.AlreadyApplied);
        Assert.Null(byMain.Changeset);
        var byDocs = await AsAsync(host, docs, new RunContentMigration { Migration = "2027-06-docs-heading", Publish = true });
        Assert.True(byDocs.AlreadyApplied);
        Assert.Equal(applied.Changeset, byDocs.Changeset);
    }

    [Fact]
    public async Task Approving_needs_reading_every_site_the_changeset_touches()
    {
        await using var host = await StartAsync();
        var (content, sets) = await SeedAsync(host);
        const string Partial = "partial-approver@example.com";
        (await host.Authoring.PostJson("users", new JsonObject
        {
            ["email"] = Partial,
            ["grants"] = new JsonArray(new JsonObject { ["role"] = "viewer", ["site"] = "main" }, new JsonObject { ["role"] = "approverWriter" }),
        })).Expect(HttpStatusCode.Created);
        var partialApprover = await ReviewerActorAsync(host, Partial);
        await AsAsync(host, await ActorAsync(host, Lead), new RequestChangesetReview { Changeset = sets.InBoth });
        var view = await AsAsync(host, partialApprover, new GetChangeset { Changeset = sets.InBoth });
        var refused = await Assert.ThrowsAsync<ProblemException>(() =>
            AsAsync(host, partialApprover, new ApproveChangeset { Changeset = sets.InBoth, ContentHash = view.ContentHash }));
        Assert.Equal("missingPermission", refused.Problem.Reason);
        var text = $"{refused.Problem.Detail} {refused.Problem.Hint} {string.Join(';', refused.Problem.Errors.Select(e => e.Pointer + e.Message))} {refused.Problem.Extensions?.ToJsonString()}";
        Assert.DoesNotContain("docs", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(content.DocsPage.ToString(), text, StringComparison.Ordinal);
        var after = await AsAsync(host, await ActorAsync(host, Lead), new GetChangeset { Changeset = sets.InBoth });
        Assert.Equal(ChangesetStates.InReview, after.State);
        Assert.Empty(after.Review.Approvals);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.changeset_reviews WHERE changeset_id = $1 AND kind = 'approved'", sets.InBoth));
    }

    [Fact]
    public async Task A_changeset_with_an_entry_the_editor_cannot_read_marks_it_and_does_not_wait_for_them()
    {
        await using var host = await StartAsync();
        var (content, sets) = await SeedAsync(host);
        const string Everywhere = "everywhere@example.com";
        (await host.Authoring.PostJson("users", new JsonObject { ["email"] = Everywhere, ["roles"] = new JsonArray("editor") })).Expect(HttpStatusCode.Created);
        const string Half = "half@example.com";
        (await host.Authoring.PostJson("users", new JsonObject
        {
            ["email"] = Half,
            ["grants"] = new JsonArray(new JsonObject { ["role"] = "editor", ["site"] = "main" }),
        })).Expect(HttpStatusCode.Created);
        var lead = await ActorAsync(host, Lead);
        await AsAsync(host, lead, new RequestChangesetReview { Changeset = sets.InBoth });
        await AsAsync(host, lead, new RequestChangesetReview { Changeset = sets.InMain });
        var main = await ReviewerActorAsync(host, Half);

        // Named by its type alone, as before, and now said to be left out rather than empty.
        var view = await AsAsync(host, main, new GetChangeset { Changeset = sets.InBoth });
        Assert.Equal([content.DocsPage], view.Entries.Where(e => e.Unreadable).Select(e => e.Id));
        var hidden = view.Entries.Single(e => e.Unreadable);
        Assert.Equal(("landingPage", null, 0, 0), (hidden.Type, hidden.Title, hidden.Parts.Count, hidden.Changes.Count));
        var diff = await AsAsync(host, main, new DiffChangeset { Changeset = sets.InBoth });
        Assert.Equal([content.DocsPage], diff.Entries.Where(e => e.Unreadable).Select(e => e.Entry));
        var compared = await AsAsync(host, main, new CompareChangeset { Changeset = sets.InBoth });
        Assert.Equal([content.DocsPage], compared.Entries.Where(e => e.Unreadable).Select(e => e.Entry));
        Assert.DoesNotContain((await AsAsync(host, lead, new DiffChangeset { Changeset = sets.InBoth })).Entries, e => e.Unreadable);

        // Who can approve leaves them out, and only what they can approve waits for them. It is still in the list of all.
        Assert.False(view.Review.Approvers!.You);
        Assert.True((await AsAsync(host, main, new GetChangeset { Changeset = sets.InMain })).Review.Approvers!.You);
        Assert.Equal([sets.InMain], (await AsAsync(host, main, new ListChangesets { AwaitingMyReview = true })).Items.Select(i => i.Id));
        Assert.Contains(sets.InBoth, (await AsAsync(host, main, new ListChangesets { State = "in_review" })).Items.Select(i => i.Id));
        var everywhere = await AsAsync(host, await ReviewerActorAsync(host, Everywhere), new ListChangesets { AwaitingMyReview = true });
        Assert.Equal(new[] { sets.InBoth, sets.InMain }.Order(), everywhere.Items.Select(i => i.Id).Order());

        // One left out makes no hole in a page.
        Assert.Equal([sets.InMain], (await AsAsync(host, main, new ListChangesets { AwaitingMyReview = true, Limit = 1 })).Items.Select(i => i.Id));
    }

    [Fact]
    public async Task An_ended_changeset_keeps_the_sites_it_had_in_its_answer_and_the_site_filter()
    {
        await using var host = await StartAsync();
        var (_, sets) = await SeedAsync(host);
        var lead = await ActorAsync(host, Lead);
        Assert.Equal(["docs"], (await AsAsync(host, lead, new GetChangeset { Changeset = sets.AbandonedDocs })).Sites);
        Assert.Equal(["main"], (await AsAsync(host, lead, new GetChangeset { Changeset = sets.AbandonedMain })).Sites);
        Assert.Contains(sets.AbandonedDocs, await ListAsync(host, lead, site: "docs"));
        Assert.DoesNotContain(sets.AbandonedDocs, await ListAsync(host, lead, site: "main"));
        Assert.Contains(sets.AbandonedMain, await ListAsync(host, lead, site: "main"));
        Assert.DoesNotContain(sets.AbandonedMain, await ListAsync(host, lead, site: "docs"));

        // A row without recorded sites stays as it was: nothing to name, and no site filter match.
        await Database.ExecuteAsync(host, "UPDATE aronia.changesets SET closed_sites = NULL WHERE id = $1", sets.AbandonedDocs);
        Assert.Empty((await AsAsync(host, lead, new GetChangeset { Changeset = sets.AbandonedDocs })).Sites);
        Assert.DoesNotContain(sets.AbandonedDocs, await ListAsync(host, lead, site: "docs"));
    }

    [Fact]
    public async Task Resuming_a_plan_run_asks_for_its_changeset_to_be_seen()
    {
        await using var host = await StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Plans:DryRunStepLimit"] = "1",
            ["Aronia:Plans:ChunkSize"] = "1",
        });
        var lead = await ActorAsync(host, Lead);
        var main = await ActorAsync(host, Main);
        var page = Guid.Parse(await Entries.CreateAndPublishAsync(host, Entries.LandingPage("plan-main", "Plan main", site: "main")));
        var docsPage = Guid.Parse(await Entries.CreateAndPublishAsync(host, Entries.LandingPage("plan-docs", "Plan docs", site: "docs")));
        var changeset = (await AsAsync(host, lead, new CreateChangeset { Title = "Run target" })).Id;
        await EditAsync(host, changeset, page, "Main draft");
        await EditAsync(host, changeset, docsPage, "Docs draft");
        PlanDocument Plan() => new()
        {
            Changeset = new PlanChangeset { Id = changeset, Title = "Run plan" },
            Steps =
            [
                new PlanStep { Set = page.ToString(), Fields = new JsonObject { ["heading"] = "Planned 1" } },
                new PlanStep { Set = page.ToString(), Fields = new JsonObject { ["summary"] = "Planned 2" } },
            ],
        };
        var started = await AsAsync(host, main, new ApplyPlan { Plan = Plan() });
        Assert.NotNull(started.Run);
        Assert.Equal("cancelled", (await AsAsync(host, main, new CancelRun { Run = started.Run!.Id })).State);
        // Taking the main entry out leaves docs: the run's changeset is no longer one the main reader sees.
        await AsAsync(host, lead, new RemoveChangesetEntry { Changeset = changeset, Entry = new EntryRef(page) });
        var refused = await Assert.ThrowsAsync<ProblemException>(() => AsAsync(host, main, new ApplyPlan { Plan = Plan() }));
        Assert.Equal("not_found", refused.Problem.Code.WireName());
        Assert.Equal("changeset", refused.Problem.Reason);
    }

    [Fact]
    public async Task An_audit_reader_limited_to_a_site_sees_no_event_of_an_entry_or_changeset_of_another_site()
    {
        const string SiteAuditor = "site-auditor@example.com";
        await using var host = await StartAsync(new Dictionary<string, string?>
        {
            // A platform permission (audit.read) needs a grant without limits; the content grant is limited to main.
            ["Aronia:Access:Roles:auditReader:0"] = "audit.read",
            ["Aronia:Access:Grants:siteAuditorAudit:User"] = SiteAuditor,
            ["Aronia:Access:Grants:siteAuditorAudit:Roles:0"] = "auditReader",
            ["Aronia:Access:Grants:siteAuditorContent:User"] = SiteAuditor,
            ["Aronia:Access:Grants:siteAuditorContent:Roles:0"] = "viewer",
            ["Aronia:Access:Grants:siteAuditorContent:Site"] = "main",
        });
        var (content, sets) = await SeedAsync(host);
        var auditor = await ActorAsync(host, SiteAuditor);

        // Pages are full until the last, and no event names an entry or changeset the reader can't see.
        var all = new List<EventView>();
        string? cursor = null;
        do
        {
            var page = await AsAsync(host, auditor, new ListEvents { Limit = 2, Cursor = cursor });
            Assert.True(page.Next is null || page.Items.Count == 2);
            all.AddRange(page.Items);
            cursor = page.Next;
        }
        while (cursor is not null);
        Assert.NotEmpty(all);
        Assert.DoesNotContain(all, e => e.Entry == content.DocsPage);
        Assert.DoesNotContain(all, e => e.Changeset == sets.InDocs || e.Changeset == sets.AbandonedDocs || e.Changeset == sets.PublishedDocs);
        Assert.Contains(all, e => e.Entry == content.MainPage);
        Assert.Contains(all, e => e.Entry == content.Author);
        Assert.Contains(all, e => e.Changeset == sets.InMain);
        Assert.Contains(all, e => e.Changeset == sets.InBoth);
        Assert.Contains(all, e => e.Changeset == sets.OfShared);
        Assert.Contains(all, e => e.Changeset == sets.Empty);

        // A hidden id gives an empty page, never a 404; a visible one has events.
        var hidden = await AsAsync(host, auditor, new ListEvents { Entry = content.DocsPage });
        Assert.Empty(hidden.Items);
        Assert.Null(hidden.Next);
        var hiddenChangeset = await AsAsync(host, auditor, new ListEvents { Changeset = sets.InDocs });
        Assert.Empty(hiddenChangeset.Items);
        Assert.Null(hiddenChangeset.Next);
        Assert.NotEmpty((await AsAsync(host, auditor, new ListEvents { Entry = content.MainPage, Limit = 100 })).Items);

        // Publishing a changeset that holds entries of both sites: its event is visible, but the docs entry is
        // reduced to its id and type in the payload (docs/spec/09-security.md#audit).
        var mixed = (await host.ExecuteAsync(new CreateChangeset { Title = "Mixed publish" })).Id;
        await EditAsync(host, mixed, content.MainPage, "Mixed main");
        await EditAsync(host, mixed, content.DocsPage, "Mixed docs");
        await host.ExecuteAsync(new PublishChangeset { Changeset = mixed });
        var published = Assert.Single((await AsAsync(host, auditor, new ListEvents { Changeset = mixed, Type = "changeset.published", Limit = 100 })).Items);
        var entries = published.Payload["entries"]!.AsArray();
        var mainEntry = entries.Single(item => (string?)item!["entry"] == content.MainPage.ToString())!.AsObject();
        var docsEntry = entries.Single(item => (string?)item!["entry"] == content.DocsPage.ToString())!.AsObject();
        Assert.NotNull(mainEntry["published"]);
        Assert.NotNull(mainEntry["lifecycle"]);
        Assert.Equal(["entry", "type"], docsEntry.Select(p => p.Key).Order(StringComparer.Ordinal));
        Assert.Equal("landingPage", (string?)docsEntry["type"]);
        Assert.Null(docsEntry["published"]);
        Assert.Null(docsEntry["locales"]);

        // An older changeset.failed event: its detail goes for everyone, and a limited reader loses the places of
        // entries they can't read (and of entries no longer there).
        var missing = Guid.CreateVersion7();
        var failedPayload = new JsonObject
        {
            ["title"] = "Mixed failed",
            ["code"] = "validation",
            ["reason"] = "fieldInvalid",
            ["detail"] = "The value kari@example.com is already taken",
            ["places"] = new JsonArray(
                new JsonObject { ["pointer"] = "/fields/email", ["code"] = "notUnique", ["entry"] = content.MainPage.ToString(), ["locale"] = "en" },
                new JsonObject { ["pointer"] = "/fields/email", ["code"] = "notUnique", ["entry"] = content.DocsPage.ToString(), ["locale"] = "en" },
                new JsonObject { ["pointer"] = "/fields/email", ["code"] = "notUnique", ["entry"] = missing.ToString(), ["locale"] = "en" },
                new JsonObject { ["pointer"] = "/", ["code"] = "invalid", ["entry"] = null, ["locale"] = null }),
        };
        await Database.ExecuteAsync(host, """
            INSERT INTO aronia.events (id, type, retention, entry_id, changeset_id, actor, payload, at)
            VALUES ($1, 'changeset.failed', 'audit', NULL, $2, '{"kind":"user","id":"someone","client":null}', $3::jsonb, $4)
            """, Guid.CreateVersion7(), mixed, failedPayload.ToJsonString(), host.Clock.GetUtcNow());
        var limitedFailed = Assert.Single((await AsAsync(host, auditor, new ListEvents { Changeset = mixed, Type = "changeset.failed", Limit = 100 })).Items);
        Assert.False(limitedFailed.Payload.ContainsKey("detail"));
        var limitedPlaces = limitedFailed.Payload["places"]!.AsArray();
        Assert.Equal(2, limitedPlaces.Count);
        Assert.Contains(limitedPlaces, p => (string?)p!["entry"] == content.MainPage.ToString());
        Assert.Contains(limitedPlaces, p => p!["entry"] is null);
        Assert.DoesNotContain(limitedPlaces, p => (string?)p!["entry"] == content.DocsPage.ToString() || (string?)p!["entry"] == missing.ToString());
        var wholeFailed = Assert.Single((await host.ExecuteAsync(new ListEvents { Changeset = mixed, Type = "changeset.failed", Limit = 100 })).Items);
        Assert.False(wholeFailed.Payload.ContainsKey("detail"));
        Assert.Equal(4, wholeFailed.Payload["places"]!.AsArray().Count);
    }
}
