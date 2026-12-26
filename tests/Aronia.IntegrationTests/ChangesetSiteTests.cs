using System.Net;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Aronia.Postgres;
using Aronia.Content;
using Aronia.Identity;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Operations.Changesets;
using Aronia.Operations.Entries;
using Aronia.Operations.Tokens;
using Aronia.Plans;
using Aronia.Problems;
using Aronia.Storage;
using Aronia.TestStorage;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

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

    private static async Task<AroniaTestHost> StartAsync()
    {
        var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<TestModel.MainSite>().AddSite<TestModel.DocsSite>().AddIdentity(),
            configuration: new Dictionary<string, string?>
            {
                ["Aronia:Access:Roles:authors:0"] = "content.write",
                ["Aronia:Access:Roles:authors:1"] = "content.publish",
                ["Aronia:Access:Roles:approver:0"] = "content.read",
                ["Aronia:Access:Roles:approver:1"] = "content.publish",
                ["Aronia:Access:Roles:approver:2"] = "changesets.approve",
                ["Aronia:Access:Roles:reviewer:0"] = "content.read",
                ["Aronia:Access:Roles:reviewer:1"] = "content.publish",
                ["Aronia:Access:Roles:reviewer:2"] = "changesets.approve",
                [$"Aronia:Access:Grants:{Approver}:Roles:0"] = "approver",
                [$"Aronia:Access:Grants:{Approver}:Site"] = "main",
                [$"Aronia:Access:Grants:{Lead}:Roles:0"] = "editor",
                [$"Aronia:Access:Grants:{Main}:Roles:0"] = "editor",
                [$"Aronia:Access:Grants:{Main}:Site"] = "main",
                [$"Aronia:Access:Grants:{Docs}:Roles:0"] = "editor",
                [$"Aronia:Access:Grants:{Docs}:Site"] = "docs",
            });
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
}
