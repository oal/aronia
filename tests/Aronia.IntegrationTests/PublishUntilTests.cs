using System.Diagnostics;
using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Aronia.AspNetCore;
using Aronia.Content;
using Aronia.Hosting;
using Aronia.Operations;
using Aronia.Operations.Tokens;
using Aronia.Operations.Changesets;
using Aronia.Operations.Entries;
using Aronia.Problems;
using Aronia.Storage;
using Aronia.Sync;
using Aronia.Sqlite;
using Aronia.TestStorage;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>
/// Publish from and until a time (issue 828, docs/spec/03-content-model.md#publish-until): end times belong to published
/// entries, are set through the operations, checked against the future timeline, carried by sync, and taken down by a worker.
/// </summary>
public sealed class PublishUntilTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string At(AroniaTestHost host, TimeSpan after) => host.Clock.GetUtcNow().Add(after).ToString("O");

    private static Task<Reply> SetUntilAsync(AroniaTestHost host, string entry, string? until, IReadOnlyList<string>? locales = null, string? changeset = null)
    {
        var body = new JsonObject { ["publishUntil"] = until };
        if (locales is not null)
        {
            body["locales"] = new JsonArray([.. locales.Select(l => (JsonNode)l)]);
        }
        if (changeset is not null)
        {
            body["changeset"] = changeset;
        }
        else
        {
            body["target"] = "shared";
        }
        return host.Authoring.PostJson($"entries/{entry}/publish-until", body);
    }

    private static Task<Reply> PublishUntilAsync(AroniaTestHost host, string entry, string? until)
    {
        var body = new JsonObject();
        if (until is not null)
        {
            body["publishUntil"] = until;
        }
        return host.Authoring.PostJson($"entries/{entry}/publish", body);
    }

    private static Task<int> RunDueAsync(AroniaTestHost host) =>
        host.Services.GetRequiredService<DueWorkPublisher>().RunDueAsync(Ct);

    private static async Task<bool> LiveAsync(AroniaTestHost host, string entry, string site = "main", string locale = "en") =>
        await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.published_documents WHERE entry_id = $1::uuid AND locale = $2", Guid.Parse(entry), locale) > 0;

    private static async Task<DateTimeOffset?> StoredUntilAsync(AroniaTestHost host, string entry, string locale = "")
    {
        var value = await Database.ScalarTextAsync(host, "SELECT publish_until::text FROM aronia.parts WHERE entry_id = $1 AND locale = $2", Guid.Parse(entry), locale);
        return value is null ? null : DateTimeOffset.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static DateTimeOffset Parse(string value) => DateTimeOffset.Parse(value, System.Globalization.CultureInfo.InvariantCulture);

    private static void AssertProblem(Reply reply, string detailPart, params string[] reasons)
    {
        reply.Expect(HttpStatusCode.UnprocessableEntity);
        var json = reply.Json;
        Assert.Equal("validation", (string?)json["code"]);
        Assert.Contains((string?)json["reason"], reasons);
        Assert.True(json.ToJsonString().Contains(detailPart, StringComparison.Ordinal), $"Expected '{detailPart}' in {json.ToJsonString()}");
    }

    private static Task<T> AsSystem<T>(AroniaTestHost host, IOperation<T> operation) =>
        host.Services.GetRequiredService<OperationExecutor>().ExecuteAsync(operation, new ExecutionOptions(Actor.System), Ct);

    private static async Task<(string Author, string Root)> DocsAsync(AroniaTestHost host)
    {
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var root = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Home", author));
        return (author, root);
    }

    // Rule 1.
    [Fact]
    public async Task Rule1_the_time_lives_on_parts_keeps_through_publishes_clears_on_takedown_and_the_language_ends_at_the_earlier_time()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await DocsAsync(host);
        (await host.Authoring.PostJson($"entries/{root}/locales", new JsonObject { ["locale"] = "nb", ["fields"] = new JsonObject { ["heading"] = "Hjem", ["slug"] = "home" } }))
            .Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{root}/publish")).Expect(HttpStatusCode.OK);
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("a", "A", author, parent: root));
        (await host.Authoring.PostJson($"entries/{article}/locales", new JsonObject { ["locale"] = "nb", ["fields"] = new JsonObject { ["heading"] = "A nb", ["slug"] = "a" } }))
            .Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{article}/publish")).Expect(HttpStatusCode.OK);

        var early = At(host, TimeSpan.FromHours(1));
        var late = At(host, TimeSpan.FromHours(2));
        (await SetUntilAsync(host, article, early, ["nb"])).Expect(HttpStatusCode.OK);
        var whole = (await SetUntilAsync(host, article, late)).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(DateTimeOffset.Parse(late), (DateTimeOffset)whole["entry"]!["sys"]!["publishUntil"]!);
        var nb = (await host.Authoring.GetJson($"entries/{article}?locale=nb")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(DateTimeOffset.Parse(early), (DateTimeOffset)nb["sys"]!["publishUntil"]!);
        Assert.Equal(Parse(early), await StoredUntilAsync(host, article, "nb"));
        Assert.Equal(Parse(late), await StoredUntilAsync(host, article, ""));

        // A later publish keeps the time and makes a version; versions never hold it.
        var versions = await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.versions WHERE entry_id = $1::uuid", Guid.Parse(article));
        (await Cs.PatchAsync(host, article, null, new JsonObject { ["summary"] = "Changed" }, "en")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{article}/publish", new JsonObject { ["locales"] = new JsonArray("en") })).Expect(HttpStatusCode.OK);
        Assert.True(await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.versions WHERE entry_id = $1::uuid", Guid.Parse(article)) > versions);
        Assert.Equal(Parse(early), await StoredUntilAsync(host, article, "nb"));
        Assert.Equal(Parse(late), await StoredUntilAsync(host, article, ""));

        host.Clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(1, await RunDueAsync(host));
        Assert.False(await LiveAsync(host, article, "docs", "nb"));
        Assert.True(await LiveAsync(host, article, "docs", "en"));
        Assert.Null(await StoredUntilAsync(host, article, "nb"));

        host.Clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(1, await RunDueAsync(host));
        Assert.False(await LiveAsync(host, article, "docs", "en"));
        Assert.Null(await StoredUntilAsync(host, article, ""));
        Assert.Null(await StoredUntilAsync(host, article, "nb"));
    }

    [Fact]
    public async Task An_unpublish_clears_the_end_time_without_an_entry_publishUntilChanged_event()
    {
        await using var host = await Hosts.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Ending"));

        // Setting a time emits entry.publishUntilChanged; taking the entry down later emits only entry.unpublished.
        (await SetUntilAsync(host, author, At(host, TimeSpan.FromHours(1)))).Expect(HttpStatusCode.OK);
        Assert.Equal(1, await Database.CountEventsAsync(host, "entry.publishUntilChanged"));
        (await host.Authoring.PostJson($"entries/{author}/unpublish")).Expect(HttpStatusCode.OK);
        Assert.Null(await StoredUntilAsync(host, author));
        Assert.Equal(1, await Database.CountEventsAsync(host, "entry.publishUntilChanged"));
        Assert.Equal(1, await Database.CountEventsAsync(host, "entry.unpublished"));

        // A changeset that both unpublishes the entry and records an end time on it publishes it down with no time:
        // only entry.unpublished says so, and no entry.publishUntilChanged follows it.
        var other = await Entries.CreateAndPublishAsync(host, Entries.Author("Both"));
        var changeset = await Cs.CreateAsync(host, "Unpublish and time");
        (await host.Authoring.PostJson($"entries/{other}/unpublish", new JsonObject { ["changeset"] = changeset })).Expect(HttpStatusCode.OK);
        (await SetUntilAsync(host, other, At(host, TimeSpan.FromHours(1)), changeset: changeset)).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
        Assert.Null(await StoredUntilAsync(host, other));
        Assert.Equal(1, await Database.CountEventsAsync(host, "entry.publishUntilChanged"));
        Assert.Equal(2, await Database.CountEventsAsync(host, "entry.unpublished"));
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.parts WHERE entry_id = $1::uuid AND published_version_id IS NOT NULL", Guid.Parse(other)));
    }

    // Rule 2.
    [Fact]
    public async Task Rule2_setting_is_on_publish_and_setPublishUntil_with_a_time_or_null_and_in_a_changeset_is_a_change_of_its_own()
    {
        await using var host = await Hosts.StartAsync();
        var (root, _) = await Cs.PagesAsync(host, "a");
        var fresh = await Entries.CreateAsync(host, Entries.LandingPage("fresh", "Fresh", site: "main", parent: root));
        var until = At(host, TimeSpan.FromHours(1));
        var published = (await PublishUntilAsync(host, fresh, until)).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(DateTimeOffset.Parse(until), (DateTimeOffset)published["entry"]!["sys"]!["publishUntil"]!);
        Assert.Equal(Parse(until), await StoredUntilAsync(host, fresh));
        Assert.True(await LiveAsync(host, fresh));

        // Cancelling with null clears the time, with no version.
        var versions = await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.versions WHERE entry_id = $1::uuid", Guid.Parse(fresh));
        var cleared = (await SetUntilAsync(host, fresh, null)).Expect(HttpStatusCode.OK).Json;
        Assert.Null(cleared["entry"]!["sys"]!["publishUntil"]);
        Assert.Null(await StoredUntilAsync(host, fresh));
        Assert.Equal(versions, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.versions WHERE entry_id = $1::uuid", Guid.Parse(fresh)));

        // In a changeset it is a publishUntil change, shown in the review and applied when it publishes; locales choose variants.
        var cs = await Cs.CreateAsync(host, "Until");
        var later = At(host, TimeSpan.FromHours(3));
        (await SetUntilAsync(host, fresh, later, changeset: cs)).Expect(HttpStatusCode.OK);
        var view = await Cs.GetAsync(host, cs);
        var change = view["entries"]!.AsArray().Single()!["changes"]!.AsArray().Single()!;
        Assert.Equal(("publishUntil", (string?)null), ((string?)change["kind"], (string?)change["locale"]));
        var diff = (await host.Authoring.GetJson($"changesets/{cs}/diff")).Expect(HttpStatusCode.OK).Json;
        var part = diff["entries"]!.AsArray().Single()!["publishUntil"]!["parts"]!.AsArray().Single()!;
        Assert.Null(part["before"]);
        Assert.Equal(DateTimeOffset.Parse(later), (DateTimeOffset)part["after"]!);
        (await host.Authoring.PostJson($"changesets/{cs}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(Parse(later), await StoredUntilAsync(host, fresh));
        Assert.Equal(DateTimeOffset.Parse(later), (DateTimeOffset)(await host.Authoring.GetJson($"entries/{fresh}")).Expect(HttpStatusCode.OK).Json["sys"]!["publishUntil"]!);

        // Clearing in a changeset applies when it publishes.
        var clear = await Cs.CreateAsync(host, "Clear");
        (await SetUntilAsync(host, fresh, null, changeset: clear)).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{clear}/publish")).Expect(HttpStatusCode.OK);
        Assert.Null(await StoredUntilAsync(host, fresh));
    }

    // Rule 3.
    [Fact]
    public async Task Rule3_changing_or_cancelling_changes_published_state_needs_content_publish_makes_no_version_and_needs_approval_where_publish_does()
    {
        await using var host = await Hosts.StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Access:Roles:writer:0"] = "content.read",
            ["Aronia:Access:Roles:writer:1"] = "content.write",
            ["Aronia:Access:Grants:writer@example.com:Roles:0"] = "writer",
        });
        var (root, pages) = await Cs.PagesAsync(host, "a");
        var entry = pages[0];
        var versions = await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.versions WHERE entry_id = $1::uuid", Guid.Parse(entry));
        (await SetUntilAsync(host, entry, At(host, TimeSpan.FromHours(1)))).Expect(HttpStatusCode.OK);
        Assert.Equal(versions, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.versions WHERE entry_id = $1::uuid", Guid.Parse(entry)));
        Assert.Equal(1, await Database.CountEventsAsync(host, "entry.publishUntilChanged"));

        // Needs content:publish in the token's scope.
        using var writeOnly = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync("writer@example.com", "Writer", ["content:read", "content:write"], Ct));
        var body = new JsonObject { ["publishUntil"] = At(host, TimeSpan.FromHours(2)), ["target"] = "shared" };
        (await writeOnly.PostJson($"entries/{entry}/publish-until", body)).Problem(HttpStatusCode.Forbidden, "refused", "missingScope");

        // Where an approval is required, the direct change is refused like a publish.
        await using var approved = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>(),
            configuration: new Dictionary<string, string?> { ["Aronia:Approvals:Required"] = "true" });
        var created = await AsSystem(approved, new CreateEntry
        {
            Type = "landingPage", Site = "main", Target = "shared",
            Fields = new JsonObject { ["slug"] = "direct", ["heading"] = "Direct", ["publishedOn"] = "2027-03-01" },
        });
        await AsSystem(approved, new PublishEntry { Entry = created.Entry.Id });
        var refused = (await SetUntilAsync(approved, created.Entry.Id.ToString(), At(approved, TimeSpan.FromHours(1)))).Problem(HttpStatusCode.Forbidden, "refused", "approvalRequired");
        Assert.NotNull(refused);
        // In a changeset it is recorded, and the approval covers it like any other change.
        var cs = await Cs.CreateAsync(approved, "Approved until");
        (await SetUntilAsync(approved, created.Entry.Id.ToString(), At(approved, TimeSpan.FromHours(1)), changeset: cs)).Expect(HttpStatusCode.OK);
    }

    // Rule 4.
    [Fact]
    public async Task Rule4_the_time_is_part_of_the_state_an_approval_covers_written_only_when_it_is_set()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a");
        var cs = await Cs.CreateAsync(host, "Campaign");
        (await Cs.PatchAsync(host, pages[0], cs, new JsonObject { ["heading"] = "Campaign" })).Expect(HttpStatusCode.OK);
        var before = (string)(await Cs.GetAsync(host, cs))["contentHash"]!;
        var until = At(host, TimeSpan.FromHours(1));
        (await SetUntilAsync(host, pages[0], until)).Expect(HttpStatusCode.OK);
        var withTime = (string)(await Cs.GetAsync(host, cs))["contentHash"]!;
        Assert.NotEqual(before, withTime);
        (await SetUntilAsync(host, pages[0], null)).Expect(HttpStatusCode.OK);
        Assert.Equal(before, (string)(await Cs.GetAsync(host, cs))["contentHash"]!);

        // A change recorded in a changeset also enters its hash.
        var hash = (string)(await Cs.GetAsync(host, cs))["contentHash"]!;
        (await SetUntilAsync(host, pages[0], until, changeset: cs)).Expect(HttpStatusCode.OK);
        Assert.NotEqual(hash, (string)(await Cs.GetAsync(host, cs))["contentHash"]!);
    }

    // Rule 5.
    [Fact]
    public async Task Rule5_both_times_before_the_first_publish_are_one_scheduled_changeset_with_the_drafts_and_the_end_after_publishAt()
    {
        await using var host = await Hosts.StartAsync();
        var cs = await Cs.CreateAsync(host, "From and until");
        var id = await Entries.CreateAsync(host, new JsonObject
        {
            ["type"] = "landingPage", ["site"] = "main", ["changeset"] = cs,
            ["fields"] = new JsonObject { ["slug"] = "coming", ["heading"] = "Coming", ["publishedOn"] = "2027-03-01" },
        });
        // The end must be after publishAt.
        (await SetUntilAsync(host, id, At(host, TimeSpan.FromMinutes(30)), changeset: cs)).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{cs}/schedule", new JsonObject { ["publishAt"] = At(host, TimeSpan.FromHours(1)) }))
            .Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        // Both times and the draft pass validation together in one schedule; one approval covers the hash that includes both.
        (await SetUntilAsync(host, id, At(host, TimeSpan.FromHours(2)), changeset: cs)).Expect(HttpStatusCode.OK);
        var scheduled = (await host.Authoring.PostJson($"changesets/{cs}/schedule", new JsonObject { ["publishAt"] = At(host, TimeSpan.FromHours(1)) }))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Equal("scheduled", (string?)scheduled["changeset"]!["state"]);
        host.Clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(1, await host.Services.GetRequiredService<DueWorkPublisher>().RunDueAsync(Ct));
        Assert.True(await LiveAsync(host, id));
        Assert.NotNull(await StoredUntilAsync(host, id));
        host.Clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(1, await RunDueAsync(host));
        Assert.False(await LiveAsync(host, id));
    }

    // Rule 6.
    [Fact]
    public async Task Rule6_the_end_time_comes_before_a_scheduled_publish_at_the_same_moment_and_a_time_that_would_outlive_one_is_refused()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a");
        var entry = pages[0];
        (await SetUntilAsync(host, entry, At(host, TimeSpan.FromHours(1)))).Expect(HttpStatusCode.OK);
        var cs = await Cs.CreateAsync(host, "Same moment");
        (await Cs.PatchAsync(host, entry, cs, new JsonObject { ["heading"] = "After the end" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{cs}/schedule", new JsonObject { ["publishAt"] = At(host, TimeSpan.FromHours(1)) })).Expect(HttpStatusCode.OK);
        host.Clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(2, await host.Services.GetRequiredService<DueWorkPublisher>().RunDueAsync(Ct));
        // The end went first (clearing the time), then the changeset published the draft.
        Assert.Equal("After the end", await Cs.PublishedHeadingAsync(host, "/a"));
        Assert.Null(await StoredUntilAsync(host, entry));
        Assert.Equal(0, await RunDueAsync(host));

        // Where approval is required, setting a time that would make a scheduled changeset's approval stale is breaksScheduled.
        await using var approvals = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>(),
            configuration: new Dictionary<string, string?> { ["Aronia:Approvals:Required"] = "true" });
        var created = await AsSystem(approvals, new CreateEntry
        {
            Type = "landingPage", Site = "main", Target = "shared",
            Fields = new JsonObject { ["slug"] = "timed", ["heading"] = "Timed", ["publishedOn"] = "2027-03-01" },
        });
        await AsSystem(approvals, new PublishEntry { Entry = created.Entry.Id });
        var held = (string)(await approvals.Authoring.PostJson("changesets", new JsonObject { ["title"] = "Held" })).Expect(HttpStatusCode.Created).Json["id"]!;
        (await Cs.PatchAsync(approvals, created.Entry.Id.ToString(), held, new JsonObject { ["heading"] = "Held change" })).Expect(HttpStatusCode.OK);
        await AsSystem(approvals, new ScheduleChangeset { Changeset = Guid.Parse(held), PublishAt = approvals.Clock.GetUtcNow().AddHours(2) });
        // As a person's scheduled changeset it needs an approval, so its publisher is not Aronia.
        var actorJson = System.Text.Json.JsonSerializer.Serialize(Actor.LocalDeveloper("aronia-testing"), Aronia.Json.AroniaJson.Context.Actor);
        await using (var db = await TestDb.OpenAsync(approvals))
        await using (var command = db.Command("UPDATE aronia.changesets SET scheduled_by = $2::jsonb WHERE id = $1", Guid.Parse(held), actorJson))
        {
            await command.ExecuteNonQueryAsync(Ct);
        }
        var setting = (string)(await approvals.Authoring.PostJson("changesets", new JsonObject { ["title"] = "Set time" })).Expect(HttpStatusCode.Created).Json["id"]!;
        (await SetUntilAsync(approvals, created.Entry.Id.ToString(), At(approvals, TimeSpan.FromMinutes(90)), changeset: setting)).Expect(HttpStatusCode.OK);
        var problem = await Assert.ThrowsAsync<ProblemException>(() => AsSystem(approvals, new PublishChangeset { Changeset = Guid.Parse(setting) }));
        Assert.Equal("breaksScheduled", problem.Problem.Reason);
        Assert.Equal(held, (string?)problem.Problem.Extensions!["changeset"]!["id"]);
        Assert.Equal("approvalStale", (string?)problem.Problem.Extensions!["cause"]!["reason"]);
        // The fix is to change the time: later than the scheduled publish.
        (await SetUntilAsync(approvals, created.Entry.Id.ToString(), At(approvals, TimeSpan.FromHours(3)), changeset: setting)).Expect(HttpStatusCode.OK);
        await AsSystem(approvals, new PublishChangeset { Changeset = Guid.Parse(setting) });
    }

    [Fact]
    public async Task Rule6_an_end_time_in_any_live_language_of_a_held_entry_makes_a_scheduled_changesets_approval_stale()
    {
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>(),
            configuration: new Dictionary<string, string?> { ["Aronia:Approvals:Required"] = "true" });
        var author = (await AsSystem(host, new CreateEntry { Type = "author", Target = "shared", Fields = new JsonObject { ["name"] = "Kari" } })).Entry.Id;
        await AsSystem(host, new PublishEntry { Entry = author });
        async Task<string> BothLocalesAsync(Guid id, string slug)
        {
            (await host.Authoring.PostJson($"entries/{id}/locales", new JsonObject
            {
                ["locale"] = "nb", ["fields"] = new JsonObject { ["heading"] = "Hjem", ["slug"] = slug },
            })).Expect(HttpStatusCode.Created);
            await AsSystem(host, new PublishEntry { Entry = id, Locales = ["nb"] });
            return id.ToString();
        }
        var root = (await AsSystem(host, new CreateEntry
        {
            Type = "article", Site = "docs", Target = "shared",
            Fields = new JsonObject { ["heading"] = "Home", ["slug"] = "home", ["publishedOn"] = "2027-03-01", ["author"] = author.ToString() },
        })).Entry.Id;
        await AsSystem(host, new PublishEntry { Entry = root });
        var rootId = await BothLocalesAsync(root, "home");
        async Task<string> ArticleAsync(string slug)
        {
            var id = (await AsSystem(host, new CreateEntry
            {
                Type = "article", Site = "docs", Target = "shared", Parent = new EntryRef(Guid.Parse(rootId)),
                Fields = new JsonObject { ["heading"] = "One", ["slug"] = slug, ["publishedOn"] = "2027-03-01", ["author"] = author.ToString() },
            })).Entry.Id;
            await AsSystem(host, new PublishEntry { Entry = id });
            return await BothLocalesAsync(id, slug);
        }
        async Task<string> ApprovedDraftAsync(Guid article)
        {
            var cs = await Cs.CreateAsync(host, "Held");
            (await Cs.PatchAsync(host, article.ToString(), cs, new JsonObject { ["heading"] = "Held" }, "en")).Expect(HttpStatusCode.OK);
            (await host.Authoring.PostJson($"changesets/{cs}/request-review")).Expect(HttpStatusCode.OK);
            var hash = (string)(await Cs.GetAsync(host, cs))["contentHash"]!;
            await Database.ExecuteAsync(host,
                "INSERT INTO aronia.changeset_reviews (id, changeset_id, kind, content_hash, actor, method, at) " +
                "SELECT gen_random_uuid(), changeset_id, 'approved', $2, actor, 'passkey', now() FROM aronia.changeset_reviews WHERE changeset_id = $1::uuid AND kind = 'requested'",
                Guid.Parse(cs), hash);
            await Database.ExecuteAsync(host, "UPDATE aronia.changesets SET state = 'approved' WHERE id = $1::uuid", Guid.Parse(cs));
            return cs;
        }

        // Setting nb's end after the changeset holding only en was scheduled breaks its approval.
        var first = (await ArticleAsync("first"));
        var held = await ApprovedDraftAsync(Guid.Parse(first));
        (await host.Authoring.PostJson($"changesets/{held}/schedule", new JsonObject { ["publishAt"] = At(host, TimeSpan.FromHours(2)) })).Expect(HttpStatusCode.OK);
        var setting = await Cs.CreateAsync(host, "End nb");
        (await SetUntilAsync(host, first.ToString(), At(host, TimeSpan.FromMinutes(90)), ["nb"], changeset: setting)).Expect(HttpStatusCode.OK);
        var problem = await Assert.ThrowsAsync<ProblemException>(() => AsSystem(host, new PublishChangeset { Changeset = Guid.Parse(setting) }));
        Assert.Equal("breaksScheduled", problem.Problem.Reason);
        Assert.Equal("approvalStale", (string?)problem.Problem.Extensions!["cause"]!["reason"]);

        // Scheduling after that end time is set is refused too.
        var second = (await ArticleAsync("second"));
        await AsSystem(host, new SetPublishUntil { Entry = Guid.Parse(second), PublishUntil = host.Clock.GetUtcNow().AddMinutes(90), Locales = ["nb"] });
        var late = await ApprovedDraftAsync(Guid.Parse(second));
        (await host.Authoring.PostJson($"changesets/{late}/schedule", new JsonObject { ["publishAt"] = At(host, TimeSpan.FromHours(2)) }))
            .Problem(HttpStatusCode.Conflict, "conflict", "approvalStale");
    }

    // Rule 7.
    [Fact]
    public async Task Rule7_a_time_is_refused_where_the_unpublish_would_be_refused_then_and_content_ending_no_later_does_not_count()
    {
        await using var host = await Hosts.StartAsync();
        var (_, root) = await DocsAsync(host);
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Required"));
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("a", "A", author, parent: root));
        // A required reference (the article's author) blocks the author's end.
        var refused = (await SetUntilAsync(host, author, At(host, TimeSpan.FromHours(1)))).Problem(HttpStatusCode.UnprocessableEntity, "validation", "referenced");
        Assert.Contains(article, (string?)refused["detail"], StringComparison.Ordinal);
        Assert.Equal((article, "en"), ((string?)refused["errors"]![0]!["target"], (string?)refused["errors"]![0]!["locale"]));
        // Content that ends no later does not count.
        (await SetUntilAsync(host, article, At(host, TimeSpan.FromMinutes(30)))).Expect(HttpStatusCode.OK);
        Assert.Equal(Parse(At(host, TimeSpan.FromMinutes(30))), await StoredUntilAsync(host, article));
        (await SetUntilAsync(host, author, At(host, TimeSpan.FromHours(1)))).Expect(HttpStatusCode.OK);
        Assert.NotNull(await StoredUntilAsync(host, author));

        // Only a required reference counts: the article's related page is optional.
        var optionalAuthor = await Entries.CreateAndPublishAsync(host, Entries.Author("Optional"));
        var related = await Entries.CreateAndPublishAsync(host, Entries.Article("rel", "Rel", optionalAuthor, parent: root));
        (await Cs.PatchAsync(host, article, null, new JsonObject { ["related"] = related }, "en")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{article}/publish", new JsonObject { ["locales"] = new JsonArray("en") })).Expect(HttpStatusCode.OK);
        (await SetUntilAsync(host, related, At(host, TimeSpan.FromHours(3)))).Expect(HttpStatusCode.OK);

        // Live pages below a page block its end.
        var (pageRoot, pages) = await Cs.PagesAsync(host, "child");
        var childRefused = (await SetUntilAsync(host, pageRoot, At(host, TimeSpan.FromHours(1)))).Problem(HttpStatusCode.UnprocessableEntity, "validation", "liveChildren");
        Assert.Contains(pages[0], (string?)childRefused["detail"], StringComparison.Ordinal);
        Assert.Equal(pages[0], (string?)childRefused["errors"]![0]!["target"]);
        (await SetUntilAsync(host, pages[0], At(host, TimeSpan.FromMinutes(30)))).Expect(HttpStatusCode.OK);
        (await SetUntilAsync(host, pageRoot, At(host, TimeSpan.FromHours(1)))).Expect(HttpStatusCode.OK);

    }

    /// <summary>The admin asks this before it offers to ask for approval: the approval's refusal alone would hide the other.</summary>
    [Fact]
    public async Task Rule7_a_publish_of_the_time_alone_says_what_is_in_the_way_beside_the_approval_it_needs()
    {
        await using var setup = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(setup);
        var child = await Entries.CreateAndPublishAsync(setup, Entries.Article("child", "Child", author, parent: root));
        await using var host = await setup.RestartAsync(new Dictionary<string, string?> { ["Aronia:Approvals:Required"] = "true" });
        JsonObject Ask() => new()
        {
            ["with"] = new JsonArray(), ["locales"] = new JsonArray(), ["invariant"] = false, ["publishUntil"] = At(host, TimeSpan.FromHours(1)),
        };

        var both = (await host.Authoring.PostJson($"entries/{root}/publish?dryRun=true", Ask())).Problem(HttpStatusCode.Forbidden, "refused", "approvalRequired");
        Assert.Equal([("approvalRequired", null), ("liveChildren", child)], both["errors"]!.AsArray().Select(e => ((string?)e!["code"], (string?)e["target"])));
        var alone = (await host.Authoring.PostJson($"entries/{child}/publish?dryRun=true", Ask())).Problem(HttpStatusCode.Forbidden, "refused", "approvalRequired");
        Assert.Equal("approvalRequired", (string?)alone["errors"]!.AsArray().Single()!["code"]);
    }

    [Fact]
    public async Task Rule7_fallback_languages_are_part_of_whether_a_required_reference_counts_at_its_end()
    {
        await using var host = await Hosts.StartAsync();
        // A Category is live in en and nb, and a Product in the docs site requires it. Ending the nb variant is allowed:
        // the Product's nb document falls back to en, where the Category still lives.
        var category = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "category", ["site"] = "docs", ["locale"] = "en",
            ["fields"] = new JsonObject { ["name"] = "Bikes", ["slug"] = "bikes" },
        });
        (await host.Authoring.PostJson($"entries/{category}/locales", new JsonObject
        {
            ["locale"] = "nb", ["fields"] = new JsonObject { ["name"] = "Sykler", ["slug"] = "sykler" },
        })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{category}/publish")).Expect(HttpStatusCode.OK);
        var product = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "product", ["site"] = "docs",
            ["fields"] = new JsonObject { ["slug"] = "p", ["name"] = "P", ["category"] = category },
        });
        (await SetUntilAsync(host, category, At(host, TimeSpan.FromHours(1)), ["nb"])).Expect(HttpStatusCode.OK);

        // The other way round: an Article live only in nb requires an Author live only in en. nb's chain reaches en, but
        // when en ends nothing remains there: that end is refused.
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Only en"));
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("only-nb", "Only nb", author, locale: "nb"));
        var refused = (await SetUntilAsync(host, author, At(host, TimeSpan.FromHours(2)), ["en"]))
            .Problem(HttpStatusCode.UnprocessableEntity, "validation", "referenced");
        Assert.Contains(article, (string?)refused["detail"], StringComparison.Ordinal);
        Assert.NotNull(product);
    }

    /// <summary>An author and an article requiring it, both live in en and nb in the docs site.</summary>
    private static async Task<(string Author, string Article, string Root)> BilingualRequiredPairAsync(AroniaTestHost host, string? root = null)
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        if (root is null)
        {
            var rootAuthor = await Entries.CreateAndPublishAsync(host, Entries.Author("Root " + suffix));
            root = await Entries.CreateAndPublishAsync(host, Entries.Article("home-" + suffix, "Home", rootAuthor));
            (await host.Authoring.PostJson($"entries/{root}/locales", new JsonObject
            {
                ["locale"] = "nb", ["fields"] = new JsonObject { ["heading"] = "Hjem", ["slug"] = "home-" + suffix },
            })).Expect(HttpStatusCode.Created);
            (await host.Authoring.PostJson($"entries/{root}/publish", new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
        }
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Bilingual " + suffix, "Skriver"));
        (await host.Authoring.PostJson($"entries/{author}/locales", new JsonObject
        {
            ["locale"] = "nb", ["fields"] = new JsonObject { ["bio"] = "Tospråklig" },
        })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{author}/publish", new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
        var article = await Entries.CreateAsync(host, Entries.Article("needs-" + suffix, "Needs", author, parent: root));
        (await host.Authoring.PostJson($"entries/{article}/locales", new JsonObject
        {
            ["locale"] = "nb", ["fields"] = new JsonObject { ["heading"] = "Trenger", ["slug"] = "needs-" + suffix },
        })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{article}/publish")).Expect(HttpStatusCode.OK);
        return (author, article, root);
    }

    private static Task<Reply> UnpublishLocaleAsync(AroniaTestHost host, string entry, string locale, string? changeset = null)
    {
        var body = new JsonObject { ["locales"] = new JsonArray(locale) };
        if (changeset is null)
        {
            body["target"] = "shared";
        }
        else
        {
            body["changeset"] = changeset;
        }
        return host.Authoring.PostJson($"entries/{entry}/unpublish", body);
    }

    [Fact]
    public async Task Unpublishing_the_last_fallback_language_that_keeps_a_required_entry_live_is_refused_with_publishUntilConflict()
    {
        await using var host = await Hosts.StartAsync();
        var (author, article, _) = await BilingualRequiredPairAsync(host);
        var until = At(host, TimeSpan.FromHours(1));
        Assert.True(await LiveAsync(host, author, "docs", "en"));
        Assert.True(await LiveAsync(host, author, "docs", "nb"));
        Assert.True(await LiveAsync(host, article, "docs", "en"));
        Assert.True(await LiveAsync(host, article, "docs", "nb"));

        // End B's English at T, then A's English at T: both accepted, since B's Norwegian still falls back to A's Norwegian.
        (await SetUntilAsync(host, article, until, ["en"])).Expect(HttpStatusCode.OK);
        (await SetUntilAsync(host, author, until, ["en"])).Expect(HttpStatusCode.OK);
        Assert.Equal(Parse(until), await StoredUntilAsync(host, article, "en"));
        Assert.Equal(Parse(until), await StoredUntilAsync(host, author, "en"));

        // Unpublishing A's Norwegian now makes B's Norwegian read A's English, which ends at T while B's Norwegian has no end.
        AssertProblem(await UnpublishLocaleAsync(host, author, "nb"), article, "publishUntilConflict");
        Assert.True(await LiveAsync(host, author, "docs", "nb"));
    }

    [Fact]
    public async Task Unpublishing_the_last_fallback_language_in_a_changeset_is_refused_with_publishUntilConflict()
    {
        await using var host = await Hosts.StartAsync();
        var (author, article, _) = await BilingualRequiredPairAsync(host);
        var until = At(host, TimeSpan.FromHours(1));
        (await SetUntilAsync(host, article, until, ["en"])).Expect(HttpStatusCode.OK);
        (await SetUntilAsync(host, author, until, ["en"])).Expect(HttpStatusCode.OK);

        var changeset = await Cs.CreateAsync(host, "Unpublish A nb");
        (await UnpublishLocaleAsync(host, author, "nb", changeset)).Expect(HttpStatusCode.OK);
        AssertProblem(await host.Authoring.PostJson($"changesets/{changeset}/publish"), article, "publishUntilConflict");
        Assert.True(await LiveAsync(host, author, "docs", "nb"));

        var scheduled = await Cs.CreateAsync(host, "Unpublish A nb later");
        (await UnpublishLocaleAsync(host, author, "nb", scheduled)).Expect(HttpStatusCode.OK);
        AssertProblem(await host.Authoring.PostJson($"changesets/{scheduled}/schedule", new JsonObject { ["publishAt"] = At(host, TimeSpan.FromMinutes(30)) }),
            article, "publishUntilConflict");
    }

    [Fact]
    public async Task Unpublishing_a_language_keeps_its_existing_rules_for_whole_takedowns_and_unreferenced_entries()
    {
        await using var host = await Hosts.StartAsync();
        // Unpublishing a language nothing requires still succeeds and leaves the other language live.
        var free = await Entries.CreateAndPublishAsync(host, Entries.Author("Unreferenced", "Fri"));
        (await host.Authoring.PostJson($"entries/{free}/locales", new JsonObject { ["locale"] = "nb", ["fields"] = new JsonObject { ["bio"] = "Ledig" } }))
            .Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{free}/publish", new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
        (await UnpublishLocaleAsync(host, free, "nb")).Expect(HttpStatusCode.OK);
        Assert.True(await LiveAsync(host, free, "docs", "en"));
        Assert.False(await LiveAsync(host, free, "docs", "nb"));

        // A whole-entry takedown leaves nothing live, so it keeps its existing referenced refusal.
        var (author, article, root) = await BilingualRequiredPairAsync(host);
        var until = At(host, TimeSpan.FromHours(1));
        (await SetUntilAsync(host, article, until, ["en"])).Expect(HttpStatusCode.OK);
        (await SetUntilAsync(host, author, until, ["en"])).Expect(HttpStatusCode.OK);
        AssertProblem(await host.Authoring.PostJson($"entries/{author}/unpublish"), author, "referenced");
        Assert.True(await LiveAsync(host, author, "docs", "en"));
        Assert.True(await LiveAsync(host, author, "docs", "nb"));

        // When the requiring entry ends no later than the remaining language, the language may be unpublished.
        var (other, relies, _) = await BilingualRequiredPairAsync(host, root);
        (await SetUntilAsync(host, relies, until, ["en", "nb"])).Expect(HttpStatusCode.OK);
        (await SetUntilAsync(host, other, until, ["en"])).Expect(HttpStatusCode.OK);
        (await UnpublishLocaleAsync(host, other, "nb")).Expect(HttpStatusCode.OK);
        Assert.True(await LiveAsync(host, other, "docs", "en"));
        Assert.False(await LiveAsync(host, other, "docs", "nb"));
    }

    private static async Task<(AroniaTestHost Host, string TargetId, string ReferrerId)> LinkedNotesUnpublishedInEnAsync()
    {
        var host = await Hosts.StartAsync();
        // Two linked notes: the second requires the first.
        var targetId = Guid.CreateVersion7().ToString();
        (await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "linkedNote", ["id"] = targetId, ["locale"] = "en", ["target"] = "shared",
            ["fields"] = new JsonObject { ["heading"] = "Target" },
        })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PatchJson($"entries/{targetId}", new JsonObject
        {
            ["target"] = "shared", ["set"] = new JsonObject { ["target"] = targetId },
        })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{targetId}/publish")).Expect(HttpStatusCode.OK);

        var referrerId = Guid.CreateVersion7().ToString();
        (await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "linkedNote", ["id"] = referrerId, ["locale"] = "en", ["target"] = "shared",
            ["fields"] = new JsonObject { ["heading"] = "Referrer" },
        })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PatchJson($"entries/{referrerId}", new JsonObject
        {
            ["target"] = "shared", ["set"] = new JsonObject { ["target"] = targetId },
        })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{referrerId}/publish")).Expect(HttpStatusCode.OK);

        // Both stop being live in en: first the referrer, then the target.
        (await UnpublishLocaleAsync(host, referrerId, "en")).Expect(HttpStatusCode.OK);
        (await UnpublishLocaleAsync(host, targetId, "en")).Expect(HttpStatusCode.OK);
        Assert.False(await LiveAsync(host, targetId, "main", "en"));
        Assert.False(await LiveAsync(host, referrerId, "main", "en"));
        return (host, targetId, referrerId);
    }

    [Fact]
    public async Task An_end_time_set_on_an_unpublished_part_does_not_hide_a_new_referrers_required_reference()
    {
        var (host, targetId, referrerId) = await LinkedNotesUnpublishedInEnAsync();
        await using var _ = host;

        // One changeset publishes a new referrer draft and sets an end time on the target's unpublished en part.
        var changeset = await Cs.CreateAsync(host, "End time on an unpublished part");
        (await Cs.PatchAsync(host, referrerId, changeset, new JsonObject { ["heading"] = "Beta" }, "en")).Expect(HttpStatusCode.OK);
        (await SetUntilAsync(host, targetId, At(host, TimeSpan.FromHours(1)), ["en"], changeset: changeset)).Expect(HttpStatusCode.OK);

        // The target wasn't live in en, so the end time takes nothing down at its time; the publish fails because the
        // new referrer's required reference has no live target.
        var problem = (await host.Authoring.PostJson($"changesets/{changeset}/publish"))
            .Problem(HttpStatusCode.UnprocessableEntity, "validation", "requiredRefNotLive");
        Assert.Contains(referrerId, (string?)problem["detail"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_invariant_end_time_on_an_entry_with_no_live_language_does_not_hide_a_new_referrers_required_reference()
    {
        var (host, targetId, referrerId) = await LinkedNotesUnpublishedInEnAsync();
        await using var _ = host;

        // The whole-entry end time is recorded on the invariant part while no language is live.
        var changeset = await Cs.CreateAsync(host, "Whole-entry end time on an unpublished entry");
        (await Cs.PatchAsync(host, referrerId, changeset, new JsonObject { ["heading"] = "Beta" }, "en")).Expect(HttpStatusCode.OK);
        (await SetUntilAsync(host, targetId, At(host, TimeSpan.FromHours(1)), changeset: changeset)).Expect(HttpStatusCode.OK);

        // The target has no live language, so the time takes nothing down at its time; the publish fails because the
        // new referrer's required reference has no live target.
        var problem = (await host.Authoring.PostJson($"changesets/{changeset}/publish"))
            .Problem(HttpStatusCode.UnprocessableEntity, "validation", "requiredRefNotLive");
        Assert.Contains(referrerId, (string?)problem["detail"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Rule7_mounts_in_a_changeset_see_pages_unpublished_and_newly_published_under_them()
    {
        await using var host = await Hosts.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var news = await Routes.PageAsync(host, "news", parent: root);
        var settings = await Routes.SettingsAsync(host, news);
        var story = await Entries.CreateAsync(host, Routes.Story("s"));
        (await host.Authoring.PostJson($"entries/{story}/publish")).Expect(HttpStatusCode.OK);

        // Something mounted on it blocks its end: the mount page, or the settings singleton that makes the mount.
        var mounted = (await SetUntilAsync(host, news, At(host, TimeSpan.FromHours(1)))).Problem(HttpStatusCode.UnprocessableEntity, "validation", "mountInUse");
        Assert.Contains(story, (string?)mounted["detail"], StringComparison.Ordinal);
        var settingsRefused = (await SetUntilAsync(host, settings, At(host, TimeSpan.FromMinutes(15)))).Problem(HttpStatusCode.UnprocessableEntity, "validation", "mountInUse");
        Assert.Contains(story, (string?)settingsRefused["detail"], StringComparison.Ordinal);
        (await SetUntilAsync(host, story, At(host, TimeSpan.FromMinutes(30)))).Expect(HttpStatusCode.OK);

        // A new mount page and a newly published page under it are in the changeset's state: the mount page can't end
        // while the new page is live then. Neither the mount target nor its mounted page is stored yet.
        var newMount = await Cs.CreateAsync(host, "New mount");
        var news2 = await Entries.CreateAsync(host, Entries.LandingPage("news-2", "News 2", site: "main", parent: root).With("changeset", newMount));
        (await Cs.PatchAsync(host, settings, newMount, new JsonObject { ["newsPage"] = news2 })).Expect(HttpStatusCode.OK);
        var newStory = await Entries.CreateAsync(host, Routes.Story("new-story").With("changeset", newMount));
        (await SetUntilAsync(host, news2, At(host, TimeSpan.FromHours(1)), changeset: newMount)).Expect(HttpStatusCode.OK);
        AssertProblem(await host.Authoring.PostJson($"changesets/{newMount}/publish"), newStory, "mountInUse", "publishUntilConflict");

        // Unpublishing the only page mounted under a mount lets the mount page and its settings end sooner in the same
        // changeset: the page isn't live at either end time.
        var remove = await Cs.CreateAsync(host, "Remove story");
        (await host.Authoring.PostJson($"entries/{story}/unpublish", new JsonObject { ["changeset"] = remove })).Expect(HttpStatusCode.OK);
        var newsEnd = At(host, TimeSpan.FromHours(1));
        var settingsEnd = At(host, TimeSpan.FromMinutes(30));
        (await SetUntilAsync(host, news, newsEnd, changeset: remove)).Expect(HttpStatusCode.OK);
        (await SetUntilAsync(host, settings, settingsEnd, changeset: remove)).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{remove}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(Parse(newsEnd), await StoredUntilAsync(host, news));
        Assert.Equal(Parse(settingsEnd), await StoredUntilAsync(host, settings));
        Assert.False(await LiveAsync(host, story));
    }

    [Fact]
    public async Task Rule7_a_mount_target_changed_in_a_changeset_is_what_counts_for_its_end()
    {
        await using var host = await Hosts.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var oldNews = await Routes.PageAsync(host, "old-news", parent: root);
        var newNews = await Routes.PageAsync(host, "new-news", parent: root);
        var settings = await Routes.SettingsAsync(host, oldNews);
        var story = await Entries.CreateAsync(host, Routes.Story("s"));
        (await host.Authoring.PostJson($"entries/{story}/publish")).Expect(HttpStatusCode.OK);
        (await SetUntilAsync(host, story, At(host, TimeSpan.FromHours(2)))).Expect(HttpStatusCode.OK);

        // Pointing the settings at the new page in the changeset makes the new page the mount target there: it can't end
        // while the story is live at its end time, though nothing is stored under it yet.
        var toEnding = await Cs.CreateAsync(host, "Point at ending page");
        (await Cs.PatchAsync(host, settings, toEnding, new JsonObject { ["newsPage"] = newNews })).Expect(HttpStatusCode.OK);
        (await SetUntilAsync(host, newNews, At(host, TimeSpan.FromHours(1)), changeset: toEnding)).Expect(HttpStatusCode.OK);
        AssertProblem(await host.Authoring.PostJson($"changesets/{toEnding}/publish"), story, "mountInUse", "publishUntilConflict");

        // And the old mount page can end: the mount has left it in the changeset's state.
        var toOther = await Cs.CreateAsync(host, "Point elsewhere");
        (await Cs.PatchAsync(host, settings, toOther, new JsonObject { ["newsPage"] = newNews })).Expect(HttpStatusCode.OK);
        var oldEnd = At(host, TimeSpan.FromHours(1));
        (await SetUntilAsync(host, oldNews, oldEnd, changeset: toOther)).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{toOther}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(Parse(oldEnd), await StoredUntilAsync(host, oldNews));
        Assert.True(await LiveAsync(host, story));
    }

    [Fact]
    public async Task Rule7_references_and_children_in_a_changeset_are_judged_by_its_state()
    {
        await using var host = await Hosts.StartAsync();
        var (_, docsRoot) = await DocsAsync(host);
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Ending"));
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("a", "A", author, parent: docsRoot));

        // A reference unpublished in the changeset doesn't count at the end time.
        var unpublishArticle = await Cs.CreateAsync(host, "Unpublish article");
        (await host.Authoring.PostJson($"entries/{article}/unpublish", new JsonObject { ["changeset"] = unpublishArticle })).Expect(HttpStatusCode.OK);
        var authorEnd = At(host, TimeSpan.FromHours(1));
        (await SetUntilAsync(host, author, authorEnd, changeset: unpublishArticle)).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{unpublishArticle}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(Parse(authorEnd), await StoredUntilAsync(host, author));

        // A reference newly published in the changeset counts.
        var freshAuthor = await Entries.CreateAndPublishAsync(host, Entries.Author("Fresh"));
        var newArticleChangeset = await Cs.CreateAsync(host, "New reference");
        var newArticle = await Entries.CreateAsync(host, Entries.Article("new", "New", freshAuthor, parent: docsRoot).With("changeset", newArticleChangeset));
        (await SetUntilAsync(host, freshAuthor, At(host, TimeSpan.FromHours(1)), changeset: newArticleChangeset)).Expect(HttpStatusCode.OK);
        AssertProblem(await host.Authoring.PostJson($"changesets/{newArticleChangeset}/publish"), newArticle, "referenced", "publishUntilConflict");

        // A child unpublished in the changeset doesn't count; one created and published there does.
        var mainRoot = await Routes.PageAsync(host, "home");
        var parent = await Routes.PageAsync(host, "parent", parent: mainRoot);
        var child = await Routes.PageAsync(host, "child", parent: parent);
        var unpublishChild = await Cs.CreateAsync(host, "Unpublish child");
        (await host.Authoring.PostJson($"entries/{child}/unpublish", new JsonObject { ["changeset"] = unpublishChild })).Expect(HttpStatusCode.OK);
        var parentEnd = At(host, TimeSpan.FromHours(1));
        (await SetUntilAsync(host, parent, parentEnd, changeset: unpublishChild)).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{unpublishChild}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(Parse(parentEnd), await StoredUntilAsync(host, parent));

        var newParent = await Routes.PageAsync(host, "new-parent", parent: mainRoot);
        var addChild = await Cs.CreateAsync(host, "Add child");
        var newChild = await Entries.CreateAsync(host, Entries.LandingPage("new-child", "New child", site: "main", parent: newParent).With("changeset", addChild));
        (await SetUntilAsync(host, newParent, At(host, TimeSpan.FromHours(1)), changeset: addChild)).Expect(HttpStatusCode.OK);
        AssertProblem(await host.Authoring.PostJson($"changesets/{addChild}/publish"), newChild, "liveChildren", "publishUntilConflict");
    }

    // Rule 8.
    [Fact]
    public async Task Rule8_a_later_publish_is_refused_when_it_would_make_an_end_time_impossible()
    {
        await using var host = await Hosts.StartAsync();
        var (authorLong, rootLong) = await DocsAsync(host);
        var shorter = await Entries.CreateAndPublishAsync(host, Entries.Author("Short"));
        (await SetUntilAsync(host, shorter, At(host, TimeSpan.FromHours(1)))).Expect(HttpStatusCode.OK);
        var doomed = await Entries.CreateAsync(host, Entries.Article("doomed", "Doomed", shorter, parent: rootLong));
        var refused = (await host.Authoring.PostJson($"entries/{doomed}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "publishUntilConflict");
        Assert.Contains(shorter, (string?)refused["detail"], StringComparison.Ordinal);
        // With an end no later than the author's it publishes, and clearing or extending it later is refused.
        (await SetUntilAsync(host, doomed, At(host, TimeSpan.FromMinutes(30)))).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{doomed}/publish")).Expect(HttpStatusCode.OK);
        (await SetUntilAsync(host, doomed, null)).Problem(HttpStatusCode.UnprocessableEntity, "validation", "publishUntilConflict");
        (await SetUntilAsync(host, doomed, At(host, TimeSpan.FromHours(2)))).Problem(HttpStatusCode.UnprocessableEntity, "validation", "publishUntilConflict");

        // Above and below: a child can't outlive its parent's end.
        var (parent, children) = await Cs.PagesAsync(host, "kid");
        var child = children[0];
        (await SetUntilAsync(host, child, At(host, TimeSpan.FromMinutes(30)))).Expect(HttpStatusCode.OK);
        (await SetUntilAsync(host, parent, At(host, TimeSpan.FromHours(1)))).Expect(HttpStatusCode.OK);
        (await SetUntilAsync(host, child, At(host, TimeSpan.FromHours(2)))).Problem(HttpStatusCode.UnprocessableEntity, "validation", "publishUntilConflict");

    }

    [Fact]
    public async Task Rule8_a_live_referrer_without_an_end_stops_a_publish_of_the_entry_it_requires()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await DocsAsync(host);
        await Database.ExecuteAsync(host, "UPDATE aronia.parts SET publish_until = $1 WHERE entry_id = $2 AND locale = ''",
            Parse(At(host, TimeSpan.FromHours(1))), Guid.Parse(author));
        var cs = await Cs.CreateAsync(host, "Draft the author");
        (await Cs.PatchAsync(host, author, cs, new JsonObject { ["name"] = "Renamed" })).Expect(HttpStatusCode.OK);

        var refused = (await host.Authoring.PostJson($"changesets/{cs}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "publishUntilConflict");
        Assert.Contains(author, (string?)refused["detail"], StringComparison.Ordinal);
        Assert.Contains(root, (string?)refused["detail"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Rule8_a_time_on_a_language_that_is_not_live_is_checked_alike_directly_and_through_a_changeset()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await DocsAsync(host);
        (await host.Authoring.PostJson($"entries/{root}/locales", new JsonObject { ["locale"] = "nb", ["target"] = "shared", ["fields"] = new JsonObject { ["heading"] = "Hjem", ["slug"] = "home" } }))
            .Expect(HttpStatusCode.Created);
        var end = At(host, TimeSpan.FromHours(1));
        // Written past the rules: the author ends while the live English page that requires it has no end.
        await Database.ExecuteAsync(host, "UPDATE aronia.parts SET publish_until = $1 WHERE entry_id = $2 AND locale = ''", Parse(end), Guid.Parse(author));

        AssertProblem(await SetUntilAsync(host, root, end, ["nb"]), author, "publishUntilConflict");
        var cs = await Cs.CreateAsync(host, "End the Norwegian page");
        (await SetUntilAsync(host, root, end, ["nb"], cs)).Expect(HttpStatusCode.OK);
        AssertProblem(await host.Authoring.PostJson($"changesets/{cs}/publish"), author, "publishUntilConflict");

        // A time on the live language too ends the page with its author, so both go through.
        (await SetUntilAsync(host, root, end, ["en"], cs)).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{cs}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(Parse(end), await StoredUntilAsync(host, root, "en"));
        Assert.Equal(Parse(end), await StoredUntilAsync(host, root, "nb"));
    }

    [Fact]
    public async Task Rule8_a_mounted_page_cannot_outlive_the_settings_singleton_that_makes_its_mount()
    {
        await using var host = await Hosts.StartAsync();
        var (root, _) = await Cs.PagesAsync(host, "a");
        var news = await Routes.PageAsync(host, "news", parent: root);
        var settings = await Routes.SettingsAsync(host, news);
        (await SetUntilAsync(host, settings, At(host, TimeSpan.FromHours(1)))).Expect(HttpStatusCode.OK);
        var story = await Entries.CreateAsync(host, Routes.Story("s"));
        // The story has no end, so it would outlive the settings that make its mount.
        var refused = (await host.Authoring.PostJson($"entries/{story}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "publishUntilConflict");
        Assert.Contains(settings, (string?)refused["detail"], StringComparison.Ordinal);
        // An end no later than the settings' publishes.
        (await SetUntilAsync(host, story, At(host, TimeSpan.FromMinutes(30)))).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{story}/publish")).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Rule8_ancestors_and_descendants_in_a_changeset_are_judged_by_its_state()
    {
        await using var host = await Hosts.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var first = await Routes.PageAsync(host, "first", parent: root);
        var second = await Routes.PageAsync(host, "second", parent: root);
        var child = await Routes.PageAsync(host, "child", parent: second);
        (await SetUntilAsync(host, child, At(host, TimeSpan.FromHours(2)))).Expect(HttpStatusCode.OK);
        (await SetUntilAsync(host, first, At(host, TimeSpan.FromHours(1)))).Expect(HttpStatusCode.OK);

        // A page moved under a parent that ends sooner doesn't publish: the move's future parent is what counts.
        var underEnding = await Cs.CreateAsync(host, "Under ending parent");
        (await Routes.MoveAsync(host, child, new JsonObject { ["parent"] = first, ["changeset"] = underEnding })).Expect(HttpStatusCode.OK);
        AssertProblem(await host.Authoring.PostJson($"changesets/{underEnding}/publish"), first, "publishUntilConflict");

        // A page created under an ending parent doesn't publish either, and the parent that ends sees the new child in the
        // changeset when the parent itself is published there.
        var createUnderEnding = await Cs.CreateAsync(host, "Create under ending");
        var kid = await Entries.CreateAsync(host, Entries.LandingPage("kid", "Kid", site: "main", parent: first).With("changeset", createUnderEnding));
        AssertProblem(await host.Authoring.PostJson($"changesets/{createUnderEnding}/publish"), kid, "publishUntilConflict");

        var endingParent = await Routes.PageAsync(host, "ending", parent: root);
        (await SetUntilAsync(host, endingParent, At(host, TimeSpan.FromHours(1)))).Expect(HttpStatusCode.OK);
        var withNewChild = await Cs.CreateAsync(host, "Parent and new child");
        (await Cs.PatchAsync(host, endingParent, withNewChild, new JsonObject { ["heading"] = "Changed" })).Expect(HttpStatusCode.OK);
        var kid2 = await Entries.CreateAsync(host, Entries.LandingPage("kid-2", "Kid 2", site: "main", parent: endingParent).With("changeset", withNewChild));
        AssertProblem(await host.Authoring.PostJson($"changesets/{withNewChild}/publish"), kid2, "publishUntilConflict");

        // A child moved away in the same changeset is no longer a descendant: the parent can take an end time then.
        var left = await Routes.PageAsync(host, "left", parent: root);
        var right = await Routes.PageAsync(host, "right", parent: root);
        var moving = await Routes.PageAsync(host, "moving", parent: left);
        (await SetUntilAsync(host, moving, At(host, TimeSpan.FromHours(2)))).Expect(HttpStatusCode.OK);
        var moveAway = await Cs.CreateAsync(host, "Move away and end");
        (await Routes.MoveAsync(host, moving, new JsonObject { ["parent"] = right, ["changeset"] = moveAway })).Expect(HttpStatusCode.OK);
        var leftEnd = At(host, TimeSpan.FromHours(1));
        (await SetUntilAsync(host, left, leftEnd, changeset: moveAway)).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{moveAway}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(Parse(leftEnd), await StoredUntilAsync(host, left));
        Assert.True(await LiveAsync(host, moving));
    }

    [Fact]
    public async Task Rule8_mounts_and_references_in_a_changeset_are_judged_by_its_state()
    {
        await using var host = await Hosts.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var news = await Routes.PageAsync(host, "news", parent: root);
        var settings = await Routes.SettingsAsync(host, news);
        var story = await Entries.CreateAsync(host, Routes.Story("s"));
        (await host.Authoring.PostJson($"entries/{story}/publish")).Expect(HttpStatusCode.OK);

        // A mounted page can't outlive the mount page either.
        (await SetUntilAsync(host, story, At(host, TimeSpan.FromMinutes(30)))).Expect(HttpStatusCode.OK);
        (await SetUntilAsync(host, news, At(host, TimeSpan.FromHours(1)))).Expect(HttpStatusCode.OK);
        (await SetUntilAsync(host, story, At(host, TimeSpan.FromHours(2)))).Problem(HttpStatusCode.UnprocessableEntity, "validation", "publishUntilConflict");

        // Unpublishing the mounted page and ending the settings in one changeset is fine: at the settings' end time
        // nothing mounted is live there any more.
        var unpublishStory = await Cs.CreateAsync(host, "Unpublish mounted");
        (await host.Authoring.PostJson($"entries/{story}/unpublish", new JsonObject { ["changeset"] = unpublishStory })).Expect(HttpStatusCode.OK);
        var settingsEnd = At(host, TimeSpan.FromHours(1));
        (await SetUntilAsync(host, settings, settingsEnd, changeset: unpublishStory)).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{unpublishStory}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(Parse(settingsEnd), await StoredUntilAsync(host, settings));
        Assert.False(await LiveAsync(host, story));

        // A page newly published under a settings singleton that has an end time can't outlive it.
        var newStoryChangeset = await Cs.CreateAsync(host, "New mounted after end");
        var newStory = await Entries.CreateAsync(host, Routes.Story("after-end").With("changeset", newStoryChangeset));
        AssertProblem(await host.Authoring.PostJson($"changesets/{newStoryChangeset}/publish"), news, "publishUntilConflict");
        Assert.NotNull(newStory);

        // References in a changeset's state: a page unpublished there doesn't keep the author ending, a new one does.
        var (_, docsRoot) = await DocsAsync(host);
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Ending"));
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("a", "A", author, parent: docsRoot));
        var unpublishArticle = await Cs.CreateAsync(host, "Unpublish referencing");
        (await host.Authoring.PostJson($"entries/{article}/unpublish", new JsonObject { ["changeset"] = unpublishArticle })).Expect(HttpStatusCode.OK);
        var authorEnd = At(host, TimeSpan.FromHours(1));
        (await SetUntilAsync(host, author, authorEnd, changeset: unpublishArticle)).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{unpublishArticle}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(Parse(authorEnd), await StoredUntilAsync(host, author));

        var freshAuthor = await Entries.CreateAndPublishAsync(host, Entries.Author("Fresh"));
        var newArticleChangeset = await Cs.CreateAsync(host, "New referencing");
        var newArticle = await Entries.CreateAsync(host, Entries.Article("new", "New", freshAuthor, parent: docsRoot).With("changeset", newArticleChangeset));
        (await SetUntilAsync(host, freshAuthor, At(host, TimeSpan.FromHours(1)), changeset: newArticleChangeset)).Expect(HttpStatusCode.OK);
        AssertProblem(await host.Authoring.PostJson($"changesets/{newArticleChangeset}/publish"), newArticle, "referenced", "publishUntilConflict");
    }

    [Fact]
    public async Task Rule8_a_publish_reads_only_the_times_of_related_entries_and_costs_the_same_with_ten_and_ten_thousand_timed_entries()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "target");
        var target = pages[0];
        // One real published entry's version id, reused to mark dummy invariant parts published without building documents.
        var version = await Database.ScalarTextAsync(host, "SELECT published_version_id::text FROM aronia.parts WHERE entry_id = $1 AND locale = ''", Guid.Parse(target));
        async Task SeedAsync(int from, int to)
        {
            var connection = await TestDb.OpenAsync(host.ConnectionString);
            try
            {
                var tx = await connection.BeginAsync();
                var actor = System.Text.Json.JsonSerializer.Serialize(Actor.System.ToRef(), Aronia.Json.AroniaJson.Context.ActorRef);
                for (var i = from; i < to; i++)
                {
                    var id = Guid.CreateVersion7();
                    await using (var entry = connection.Command(
                        "INSERT INTO aronia.entries (id, type, site_id, lifecycle, created_at, created_by, revision) VALUES ($1, 'landingPage', 'main', 'active', $2, $3::jsonb, 0)",
                        id, host.Clock.GetUtcNow(), actor))
                    {
                        await entry.ExecuteNonQueryAsync(Ct);
                    }
                    await using var part = connection.Command(
                        "INSERT INTO aronia.parts (entry_id, locale, published_version_id, published_at, first_published_at, publish_until, created_at, updated_at) VALUES ($1, '', $2, $3, $3, $4, $3, $3)",
                        id, Guid.Parse(version!), host.Clock.GetUtcNow(), host.Clock.GetUtcNow().AddDays(30));
                    await part.ExecuteNonQueryAsync(Ct);
                }
                await tx.CommitAsync(Ct);
            }
            finally
            {
                await connection.DisposeAsync();
            }
        }
        async Task<long> StatementsAsync()
        {
            if (host.Services.GetRequiredService<IStorage>() is Aronia.Sqlite.SqliteStorage sqlite)
            {
                var before = sqlite.StatementCount;
                (await Cs.PatchAsync(host, target, null, new JsonObject { ["summary"] = "N" + Guid.NewGuid().ToString("N") })).Expect(HttpStatusCode.OK);
                (await host.Authoring.PostJson($"entries/{target}/publish")).Expect(HttpStatusCode.OK);
                return sqlite.StatementCount - before;
            }
            var database = new Npgsql.NpgsqlConnectionStringBuilder(host.ConnectionString).Database;
            long count = 0;
            using var listener = new System.Diagnostics.ActivityListener
            {
                ShouldListenTo = source => source.Name == "Npgsql",
                Sample = (ref System.Diagnostics.ActivityCreationOptions<System.Diagnostics.ActivityContext> _) => System.Diagnostics.ActivitySamplingResult.AllData,
                ActivityStopped = activity =>
                {
                    if ((activity.GetTagItem("db.namespace") ?? activity.GetTagItem("db.name")) is string name && name.Split('|')[0] == database)
                    {
                        Interlocked.Increment(ref count);
                    }
                },
            };
            System.Diagnostics.ActivitySource.AddActivityListener(listener);
            (await Cs.PatchAsync(host, target, null, new JsonObject { ["summary"] = "N" + Guid.NewGuid().ToString("N") })).Expect(HttpStatusCode.OK);
            (await host.Authoring.PostJson($"entries/{target}/publish")).Expect(HttpStatusCode.OK);
            return Interlocked.Read(ref count);
        }

        await SeedAsync(0, 10);
        var small = await StatementsAsync();
        await SeedAsync(10, 10_000);
        var large = await StatementsAsync();
        Assert.Equal(small, large);
    }

    [Fact]
    public async Task A_publish_on_a_site_without_end_times_costs_what_it_did_on_main()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "page");
        var scheduled = await Cs.CreateAsync(host, "Scheduled");
        (await Cs.PatchAsync(host, pages[0], scheduled, new JsonObject { ["heading"] = "Changed" })).Expect(HttpStatusCode.OK);
        await host.ExecuteAsync(new ScheduleChangeset { Changeset = Guid.Parse(scheduled), PublishAt = host.Clock.GetUtcNow().AddHours(1) });
        var author = await Entries.CreateAsync(host, Entries.Author("New"));
        long count = 0;
        if (host.Services.GetRequiredService<IStorage>() is SqliteStorage sqlite)
        {
            var before = sqlite.StatementCount;
            (await host.Authoring.PostJson($"entries/{author}/publish")).Expect(HttpStatusCode.OK);
            count = sqlite.StatementCount - before;
        }
        else
        {
            var database = new Npgsql.NpgsqlConnectionStringBuilder(host.ConnectionString).Database;
            using var listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == "Npgsql",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                ActivityStopped = activity =>
                {
                    if ((activity.GetTagItem("db.namespace") ?? activity.GetTagItem("db.name")) is string name && name.Split('|')[0] == database)
                    {
                        Interlocked.Increment(ref count);
                    }
                },
            };
            ActivitySource.AddActivityListener(listener);
            (await host.Authoring.PostJson($"entries/{author}/publish")).Expect(HttpStatusCode.OK);
            count = Interlocked.Read(ref count);
        }
        // What main did for this publish (a scheduled changeset with a draft, no end times, no approvals): 76 on
        // SQLite and 48 on Postgres. No more than that with end times in the model.
        Assert.True(count <= (host.Services.GetRequiredService<IStorage>() is SqliteStorage ? 76 : 48), $"Expected at most main's statements, got {count}.");
    }

    // Rule 9.
    [Fact]
    public async Task Rule9_the_worker_takes_the_entry_down_as_Aronia_at_its_time_even_after_the_person_who_set_it_is_disabled_and_needs_no_approval()
    {
        await using var host = await Hosts.StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Access:Grants:editor@example.com:Roles:0"] = "editor",
        });
        var (_, pages) = await Cs.PagesAsync(host, "a");
        var entry = pages[0];
        await using (var session = await host.Services.GetRequiredService<IStorage>().BeginAsync(Ct))
        {
            await session.Identity.InsertUserAsync(new UserRow("editor@example.com", "editor@example.com", "Editor", host.Clock.GetUtcNow(), host.Clock.GetUtcNow()), Ct);
            await session.CommitAsync(Ct);
        }
        using var editor = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync("editor@example.com", "Editor",
            ["content:read", "content:write", "content:publish"], Ct));
        var body = new JsonObject { ["publishUntil"] = At(host, TimeSpan.FromHours(1)), ["target"] = "shared" };
        (await editor.PostJson($"entries/{entry}/publish-until", body)).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson("users/editor@example.com/disable")).Expect(HttpStatusCode.OK);
        host.Clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(1, await RunDueAsync(host));
        Assert.False(await LiveAsync(host, entry));
        Assert.Equal(1, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.events WHERE type = 'entry.unpublished' AND entry_id = $1::uuid AND actor->>'id' = 'system' AND actor->>'kind' = 'system'", Guid.Parse(entry)));

        // No approval is needed at its time.
        await using var approvals = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>(),
            configuration: new Dictionary<string, string?> { ["Aronia:Approvals:Required"] = "true" });
        var created = await AsSystem(approvals, new CreateEntry
        {
            Type = "landingPage", Site = "main", Target = "shared",
            Fields = new JsonObject { ["slug"] = "approved", ["heading"] = "Approved", ["publishedOn"] = "2027-03-01" },
        });
        await AsSystem(approvals, new PublishEntry { Entry = created.Entry.Id });
        await AsSystem(approvals, new SetPublishUntil { Entry = created.Entry.Id, PublishUntil = approvals.Clock.GetUtcNow().AddHours(1) });
        approvals.Clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(1, await RunDueAsync(approvals));
        Assert.False(await LiveAsync(approvals, created.Entry.Id.ToString()));
    }

    // Rule 10.
    [Fact]
    public async Task Rule10_a_refusal_at_its_time_keeps_the_entry_live_records_the_problem_emits_once_and_retries_with_backoff()
    {
        await using var host = await Hosts.StartAsync();
        var (_, root) = await DocsAsync(host);
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Ending"));
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("late", "Late", author, parent: root));
        // A refusal the rules couldn't foresee (a schema change making a reference required, kept as published state here).
        await Database.ExecuteAsync(host, "UPDATE aronia.parts SET publish_until = $1 WHERE entry_id = $2 AND locale = ''", host.Clock.GetUtcNow().AddHours(1), Guid.Parse(author));
        host.Clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(1, await RunDueAsync(host));
        Assert.True(await LiveAsync(host, author, "docs", "en"));
        Assert.NotNull(await StoredUntilAsync(host, author));
        var view = (await host.Authoring.GetJson($"entries/{author}?locale=en")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("referenced", (string?)view["sys"]!["publishUntilFailed"]!["reason"]);
        Assert.Equal(article, (string?)view["sys"]!["publishUntilFailed"]!["errors"]![0]!["target"]);
        var found = (await host.Authoring.GetJson("entries?type=author")).Expect(HttpStatusCode.OK).Json;
        Assert.NotNull(found["items"]!.AsArray().Single(i => (string?)i!["id"] == author)!["publishUntilFailed"]);
        Assert.Equal(1, await Database.CountEventsAsync(host, "entry.publishUntilFailed"));

        // Waits with the scheduled publisher's backoff and never emits twice.
        host.Clock.Advance(TimeSpan.FromSeconds(29));
        Assert.Equal(0, await RunDueAsync(host));
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, await RunDueAsync(host));
        Assert.Equal(1, await Database.CountEventsAsync(host, "entry.publishUntilFailed"));
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(1, await RunDueAsync(host));
        Assert.Equal(1, await Database.CountEventsAsync(host, "entry.publishUntilFailed"));

        // Once the refusal is gone the retry takes it down.
        (await host.Authoring.PostJson($"entries/{article}/unpublish")).Expect(HttpStatusCode.OK);
        host.Clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(1, await RunDueAsync(host));
        Assert.False(await LiveAsync(host, author, "docs", "en"));
        Assert.Null(await StoredUntilAsync(host, author));
        Assert.Null((await host.Authoring.GetJson($"entries/{author}?locale=en")).Expect(HttpStatusCode.OK).Json["sys"]!["publishUntilFailed"]);
    }

    [Fact]
    public async Task An_end_time_refused_beside_a_changeset_unpublishing_its_entry_waits_for_the_referrer_and_retries()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await DocsAsync(host);
        var until = At(host, TimeSpan.FromHours(1));
        // Stored directly, as a later deploy can: the author's en variant ends while the root article requires it.
        await Database.ExecuteAsync(host, "UPDATE aronia.parts SET publish_until = $1 WHERE entry_id = $2 AND locale = 'en'", Parse(until), Guid.Parse(author));
        var cs = await Cs.CreateAsync(host, "Unpublish referenced author");
        (await host.Authoring.PostJson($"entries/{author}/unpublish", new JsonObject { ["changeset"] = cs })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{cs}/schedule", new JsonObject { ["publishAt"] = until })).Expect(HttpStatusCode.OK);

        host.Clock.Advance(TimeSpan.FromHours(1));
        // The changeset fails for the reference and the end time records its refusal.
        Assert.Equal(2, await RunDueAsync(host));
        Assert.True(await LiveAsync(host, author, "docs", "en"));
        Assert.Equal(Parse(until), await StoredUntilAsync(host, author, "en"));
        Assert.Equal("failed", (string?)(await Cs.GetAsync(host, cs))["state"]);
        var view = (await host.Authoring.GetJson($"entries/{author}?locale=en")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("referenced", (string?)view["sys"]!["publishUntilFailed"]!["reason"]);

        // Once the article no longer requires the author, the retry takes the author's en variant down.
        (await host.Authoring.PostJson($"entries/{root}/unpublish")).Expect(HttpStatusCode.OK);
        host.Clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(1, await RunDueAsync(host));
        Assert.False(await LiveAsync(host, author, "docs", "en"));
        Assert.Null(await StoredUntilAsync(host, author, "en"));
        Assert.Null((await host.Authoring.GetJson($"entries/{author}?locale=en")).Expect(HttpStatusCode.OK).Json["sys"]!["publishUntilFailed"]);
    }

    [Fact]
    public async Task An_unchanged_draft_in_a_changeset_does_not_keep_up_a_part_that_ends_at_its_moment()
    {
        await using var host = await Hosts.StartAsync();
        var (_, root) = await DocsAsync(host);
        var until = At(host, TimeSpan.FromHours(1));
        (await SetUntilAsync(host, root, until)).Expect(HttpStatusCode.OK);
        var cs = await Cs.CreateAsync(host, "Holds the article unchanged");
        (await host.Authoring.PostJson($"changesets/{cs}/entries", new JsonObject { ["entry"] = root, ["move"] = true })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{cs}/schedule", new JsonObject { ["publishAt"] = until })).Expect(HttpStatusCode.OK);

        host.Clock.Advance(TimeSpan.FromHours(1));
        await RunDueAsync(host);
        Assert.False(await LiveAsync(host, root, "docs", "en"));
        Assert.Null(await StoredUntilAsync(host, root));
        Assert.Equal("published", (string?)(await Cs.GetAsync(host, cs))["state"]);
    }

    [Fact]
    public async Task An_unchanged_draft_in_a_changeset_does_not_clear_an_end_time_refused_at_its_moment()
    {
        await using var host = await Hosts.StartAsync();
        var (author, _) = await DocsAsync(host);
        var until = At(host, TimeSpan.FromHours(1));
        // Stored directly, as a later deploy can: the author's en variant ends while the root article requires it.
        await Database.ExecuteAsync(host, "UPDATE aronia.parts SET publish_until = $1 WHERE entry_id = $2 AND locale = 'en'", Parse(until), Guid.Parse(author));
        var cs = await Cs.CreateAsync(host, "Holds the author unchanged");
        (await host.Authoring.PostJson($"changesets/{cs}/entries", new JsonObject { ["entry"] = author, ["move"] = true })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{cs}/schedule", new JsonObject { ["publishAt"] = until })).Expect(HttpStatusCode.OK);

        host.Clock.Advance(TimeSpan.FromHours(1));
        await RunDueAsync(host);
        Assert.True(await LiveAsync(host, author, "docs", "en"));
        Assert.Equal(Parse(until), await StoredUntilAsync(host, author, "en"));
        var changeset = await Cs.GetAsync(host, cs);
        Assert.Equal("failed", (string?)changeset["state"]);
        Assert.Contains("publishUntilPassed", changeset.ToJsonString(), StringComparison.Ordinal);
        var view = (await host.Authoring.GetJson($"entries/{author}?locale=en")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("referenced", (string?)view["sys"]!["publishUntilFailed"]!["reason"]);
    }

    // Rule 11.
    [Fact]
    public async Task Rule11_a_page_is_not_taken_down_with_its_children_and_each_needs_a_time_of_its_own()
    {
        await using var host = await Hosts.StartAsync();
        var (root, pages) = await Cs.PagesAsync(host, "kid");
        var child = pages[0];
        // The parent can't end while the child has no end of its own.
        (await SetUntilAsync(host, root, At(host, TimeSpan.FromHours(1)))).Problem(HttpStatusCode.UnprocessableEntity, "validation", "liveChildren");
        // Each gets its own time; the child comes down at its time, the parent at its own.
        (await SetUntilAsync(host, child, At(host, TimeSpan.FromHours(1)))).Expect(HttpStatusCode.OK);
        (await SetUntilAsync(host, root, At(host, TimeSpan.FromHours(2)))).Expect(HttpStatusCode.OK);
        host.Clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(1, await RunDueAsync(host));
        Assert.False(await LiveAsync(host, child));
        Assert.True(await LiveAsync(host, root));
        host.Clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(1, await RunDueAsync(host));
        Assert.False(await LiveAsync(host, root));
    }

    // Rule 12.
    [Fact]
    public async Task Rule12_sync_carries_the_time_in_its_hash_only_when_set_and_a_site_only_host_does_nothing()
    {
        var blobs = Directory.CreateTempSubdirectory("aronia-until-sync-").FullName;
        try
        {
            await using var source = await AroniaTestHost.StartAsync<TestModel.TestModel>(
                cms => cms.AddSite<MainSite>().AddSite<DocsSite>().UseFileSystemBlobs(blobs), listen: true);
            var (_, pages) = await Cs.PagesAsync(source, "synced");
            var entry = pages[0];
            var until = At(source, TimeSpan.FromHours(2));
            (await SetUntilAsync(source, entry, until)).Expect(HttpStatusCode.OK);
            await source.WaitForEventsAsync(Ct);
            var changes = await source.ExecuteAsync(new GetSyncChanges { Limit = 500 });
            var item = changes.Items.Single(i => i.Entry == Guid.Parse(entry));
            Assert.Equal(DateTimeOffset.Parse(until), item.PublishUntil);
            var withoutTime = item with { PublishUntil = null };
            Assert.NotEqual(SyncItems.Hash(withoutTime), SyncItems.Hash(item));
            Assert.Equal(SyncItems.Hash(withoutTime), SyncItems.Hash(withoutTime with { PublishUntil = null }));

            var token = (await source.ExecuteAsync(new Operations.Tokens.CreateToken { Name = "sync", Scopes = ["content:read"] })).Secret;
            await using var target = await AroniaTestHost.StartAsync<TestModel.TestModel>(
                cms =>
                {
                    cms.AddSite<MainSite>().AddSite<DocsSite>().UseFileSystemBlobs(blobs);
                    cms.Services.AddSingleton(new RenderedSite("main"));
                },
                configuration: new Dictionary<string, string?>
                {
                    ["Aronia:Sync:Sources:prod:Url"] = source.Address!.ToString(),
                    ["Aronia:Sync:Sources:prod:Token"] = token,
                });
            for (var more = true; more;)
            {
                var step = (await target.Authoring.PostJson("sync/pull", new JsonObject { ["source"] = "prod" })).Expect(HttpStatusCode.OK).Json;
                more = (bool?)step["more"] == true;
            }
            Assert.Equal(Parse(until), await StoredUntilAsync(target, entry));

            // A site-only host writes nothing, even with a due end time.
            await using var site = await target.StartReplicaAsync(new Dictionary<string, string?> { ["Aronia:Roles"] = "site" });
            target.Clock.Advance(TimeSpan.FromHours(2));
            Assert.Equal(0, await site.Services.GetRequiredService<DueWorkPublisher>().RunDueAsync(Ct));
            Assert.True(await LiveAsync(target, entry));
        }
        finally
        {
            try { Directory.Delete(blobs, recursive: true); } catch (IOException) { }
        }
    }

    // Rule 13.
    [Fact]
    public async Task Rule13_restored_mode_takes_entries_down_as_it_publishes_scheduled_changesets()
    {
        var host = await Hosts.StartAsync();
        try
        {
            var (_, pages) = await Cs.PagesAsync(host, "a");
            var entry = pages[0];
            (await SetUntilAsync(host, entry, At(host, TimeSpan.FromHours(1)))).Expect(HttpStatusCode.OK);
            var other = Guid.CreateVersion7();
            await Database.ExecuteAsync(host, "UPDATE aronia.environment SET environment_id = $1, name = 'prod', kind = 'production'", other);
            host = await host.RestartAsync();
            host.Clock.Advance(TimeSpan.FromHours(1));
            Assert.Equal(1, await RunDueAsync(host));
            Assert.False(await LiveAsync(host, entry));
        }
        finally
        {
            await host.DisposeAsync();
        }
    }
    // Due work at a moment: takedowns and a changeset together, in time order.
    [Fact]
    public async Task A_moment_takes_down_and_publishes_a_changeset_together_and_frees_the_address()
    {
        await using var host = await Hosts.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var offer = await Routes.PageAsync(host, "offer", root);
        var until = At(host, TimeSpan.FromHours(1));
        (await SetUntilAsync(host, offer, until)).Expect(HttpStatusCode.OK);
        var cs = await Cs.CreateAsync(host, "Replace offer");
        var replacement = await Entries.CreateAsync(host, Entries.LandingPage("offer", "Replacement", site: "main", parent: root).With("changeset", cs));
        (await host.Authoring.PostJson($"changesets/{cs}/schedule", new JsonObject { ["publishAt"] = until })).Expect(HttpStatusCode.OK);

        host.Clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(2, await RunDueAsync(host));
        Assert.False(await LiveAsync(host, offer));
        Assert.True(await LiveAsync(host, replacement));
        Assert.Equal(replacement, await Routes.EntryAtAsync(host, "/offer"));
        Assert.Equal("published", (string?)(await Cs.GetAsync(host, cs))["state"]);

        // The event names only the changeset's entry, and its cache tags leave out the takedown-only entry.
        await host.WaitForEventsAsync(Ct);
        await using var connection = await TestDb.OpenAsync(host);
        await using var command = connection.Command(connection.Of(
            "SELECT payload::text, to_json(cache_tags)::text FROM aronia.events WHERE type = 'changeset.published' AND changeset_id = $1",
            "SELECT payload, cache_tags FROM events WHERE type = 'changeset.published' AND changeset_id = $1"), Guid.Parse(cs));
        await using var reader = await command.ExecuteReaderAsync(Ct);
        Assert.True(await reader.ReadAsync(Ct), "no changeset.published event");
        var publishedEvent = JsonNode.Parse(reader.GetString(0))!;
        Assert.Equal([replacement], publishedEvent["entries"]!.AsArray().Select(e => (string)e!["entry"]!));
        var tags = JsonAssert.Strings(JsonNode.Parse(reader.GetString(1))!);
        Assert.Contains($"e:{replacement}", tags);
        Assert.DoesNotContain($"e:{offer}", tags);

        // The same when the changeset was due later and the worker was down: moments are processed in order.
        await using var host2 = await Hosts.StartAsync();
        var root2 = await Routes.PageAsync(host2, "home");
        var offer2 = await Routes.PageAsync(host2, "offer", root2);
        (await SetUntilAsync(host2, offer2, At(host2, TimeSpan.FromHours(1)))).Expect(HttpStatusCode.OK);
        var cs2 = await Cs.CreateAsync(host2, "Replace later");
        var replacement2 = await Entries.CreateAsync(host2, Entries.LandingPage("offer", "Later", site: "main", parent: root2).With("changeset", cs2));
        (await host2.Authoring.PostJson($"changesets/{cs2}/schedule", new JsonObject { ["publishAt"] = At(host2, TimeSpan.FromMinutes(90)) })).Expect(HttpStatusCode.OK);
        host2.Clock.Advance(TimeSpan.FromHours(2));
        await RunDueAsync(host2);
        Assert.False(await LiveAsync(host2, offer2));
        Assert.True(await LiveAsync(host2, replacement2));
        Assert.Equal(replacement2, await Routes.EntryAtAsync(host2, "/offer"));
    }

    [Fact]
    public async Task A_moment_takes_down_what_a_changeset_stops_needing_and_publishes_it_together()
    {
        await using var host = await Hosts.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var offer = await Routes.PageAsync(host, "offer", root);
        var settings = await Routes.SettingsAsync(host, offer);
        var story = await Entries.CreateAsync(host, Routes.Story("s"));
        (await host.Authoring.PostJson($"entries/{story}/publish")).Expect(HttpStatusCode.OK);
        var until = At(host, TimeSpan.FromHours(1));
        // What the rules couldn't foresee: a stored end time the mount target needs to stay live for.
        await Database.ExecuteAsync(host, "UPDATE aronia.parts SET publish_until = $1 WHERE entry_id = $2", Parse(until), Guid.Parse(offer));
        var cs = await Cs.CreateAsync(host, "Replace mount page");
        var replacement = await Entries.CreateAsync(host, Entries.LandingPage("offer", "Replacement", site: "main", parent: root).With("changeset", cs));
        (await Cs.PatchAsync(host, settings, cs, new JsonObject { ["newsPage"] = replacement })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{cs}/schedule", new JsonObject { ["publishAt"] = until })).Expect(HttpStatusCode.OK);

        host.Clock.Advance(TimeSpan.FromHours(1));
        await RunDueAsync(host);
        Assert.False(await LiveAsync(host, offer));
        Assert.True(await LiveAsync(host, replacement));
        Assert.True(await LiveAsync(host, story));
        Assert.Equal("published", (string?)(await Cs.GetAsync(host, cs))["state"]);
    }

    [Fact]
    public async Task Languages_ending_together_are_taken_down_apart_and_a_changesets_draft_does_not_leave_a_language_behind()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await DocsAsync(host);
        (await host.Authoring.PostJson($"entries/{root}/locales", new JsonObject { ["locale"] = "nb", ["fields"] = new JsonObject { ["heading"] = "Hjem", ["slug"] = "home" } }))
            .Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{root}/publish")).Expect(HttpStatusCode.OK);
        var tag = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "tag", ["locale"] = "en", ["fields"] = new JsonObject { ["label"] = "new" } });
        var article = await Entries.CreateAsync(host, Entries.Article("offer", "Offer", author, parent: root));
        (await host.Authoring.PostJson($"entries/{article}/locales", new JsonObject { ["locale"] = "nb", ["fields"] = new JsonObject { ["heading"] = "Tilbud", ["slug"] = "offer" } }))
            .Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{article}/publish")).Expect(HttpStatusCode.OK);
        var until = At(host, TimeSpan.FromHours(1));
        (await SetUntilAsync(host, article, until)).Expect(HttpStatusCode.OK);
        var cs = await Cs.CreateAsync(host, "At the end");
        (await Cs.PatchAsync(host, article, cs, new JsonObject { ["tags"] = new JsonArray(tag) })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, article, cs, new JsonObject { ["summary"] = "English at the end" }, "en")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{cs}/schedule", new JsonObject { ["publishAt"] = until })).Expect(HttpStatusCode.OK);

        host.Clock.Advance(TimeSpan.FromHours(1));
        await RunDueAsync(host);
        Assert.True(await LiveAsync(host, article, "docs", "en"));
        Assert.False(await LiveAsync(host, article, "docs", "nb"));
        Assert.Null(await StoredUntilAsync(host, article, "nb"));
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.parts WHERE entry_id = $1::uuid AND locale = 'nb' AND published_version_id IS NOT NULL", Guid.Parse(article)));
        Assert.True(await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events WHERE type = 'entry.unpublished' AND entry_id = $1::uuid AND actor->>'kind' = 'system' AND changeset_id IS NULL", Guid.Parse(article)) > 0);

        // Later publishing English doesn't bring Norwegian back.
        (await Cs.PatchAsync(host, article, null, new JsonObject { ["heading"] = "Later" }, "en")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{article}/publish", new JsonObject { ["locales"] = new JsonArray("en") })).Expect(HttpStatusCode.OK);
        Assert.False(await LiveAsync(host, article, "docs", "nb"));
    }

    [Fact]
    public async Task Only_the_refused_language_stays_live_when_english_and_norwegian_end_together()
    {
        await using var host = await Hosts.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Bilingual"));
        (await host.Authoring.PostJson($"entries/{author}/locales", new JsonObject { ["locale"] = "nb", ["fields"] = new JsonObject { ["bio"] = "Tospråklig" } }))
            .Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{author}/publish")).Expect(HttpStatusCode.OK);
        var (_, docsRoot) = await DocsAsync(host);
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("only-en", "Only en", author, parent: docsRoot, locale: "en"));
        var until = At(host, TimeSpan.FromHours(1));
        // A refusal the rules couldn't foresee: the stored variant times are due while English content still requires it.
        await Database.ExecuteAsync(host, "UPDATE aronia.parts SET publish_until = $1 WHERE entry_id = $2 AND locale IN ('en', 'nb')", Parse(until), Guid.Parse(author));
        host.Clock.Advance(TimeSpan.FromHours(1));
        await RunDueAsync(host);
        Assert.True(await LiveAsync(host, author, "docs", "en"));
        Assert.False(await LiveAsync(host, author, "docs", "nb"));
        Assert.NotNull(await StoredUntilAsync(host, author, "en"));
        Assert.Null(await StoredUntilAsync(host, author, "nb"));
        Assert.Equal(1, await Database.CountEventsAsync(host, "entry.publishUntilFailed"));
        Assert.NotNull(article);
    }

    [Fact]
    public async Task A_section_ending_together_comes_down_in_one_go_with_no_false_failure_events()
    {
        await using var host = await Hosts.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var l1 = await Routes.PageAsync(host, "l1", root);
        var l2 = await Routes.PageAsync(host, "l2", l1);
        var l3 = await Routes.PageAsync(host, "l3", l2);
        var at = At(host, TimeSpan.FromHours(1));
        (await SetUntilAsync(host, l3, at)).Expect(HttpStatusCode.OK);
        (await SetUntilAsync(host, l2, at)).Expect(HttpStatusCode.OK);
        (await SetUntilAsync(host, l1, at)).Expect(HttpStatusCode.OK);
        (await SetUntilAsync(host, root, at)).Expect(HttpStatusCode.OK);
        host.Clock.Advance(TimeSpan.FromHours(1));
        await RunDueAsync(host);
        foreach (var page in new[] { root, l1, l2, l3 })
        {
            Assert.False(await LiveAsync(host, page));
        }
        Assert.Equal(0, await Database.CountEventsAsync(host, "entry.publishUntilFailed"));
    }

    [Fact]
    public async Task A_passed_end_time_is_refused_at_publish_and_reported_by_validate_and_a_scheduled_changeset_uses_its_own_time()
    {
        await using var host = await Hosts.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var entry = await Entries.CreateAsync(host, Entries.LandingPage("passed", "Passed", site: "main", parent: root));
        (await SetUntilAsync(host, entry, At(host, TimeSpan.FromHours(1)))).Expect(HttpStatusCode.OK);
        host.Clock.Advance(TimeSpan.FromHours(2));
        AssertProblem(await host.Authoring.PostJson($"entries/{entry}/publish"), "end time", "publishUntilPassed");

        // An open changeset with a time that has passed is refused at publish and reported in validate.
        await using var second = await Hosts.StartAsync();
        var (_, pages2) = await Cs.PagesAsync(second, "later");
        var secondEntry = pages2[0];
        var open = await Cs.CreateAsync(second, "Passed in changeset");
        var past = At(second, TimeSpan.FromHours(1));
        (await SetUntilAsync(second, secondEntry, past, changeset: open)).Expect(HttpStatusCode.OK);
        second.Clock.Advance(TimeSpan.FromHours(2));
        var validation = (await second.Authoring.PostJson($"changesets/{open}/validate")).Expect(HttpStatusCode.OK).Json;
        Assert.False((bool)validation["valid"]!);
        Assert.Contains("publishUntilPassed", validation.ToJsonString());
        AssertProblem(await second.Authoring.PostJson($"changesets/{open}/publish"), "end time", "publishUntilPassed");

        // A scheduled changeset is judged at its own publishAt, so it still publishes late after downtime; the end then happens.
        await using var third = await Hosts.StartAsync();
        var (_, pages3) = await Cs.PagesAsync(third, "scheduled");
        var scheduledEntry = pages3[0];
        var scheduled = await Cs.CreateAsync(third, "Scheduled late");
        (await SetUntilAsync(third, scheduledEntry, At(third, TimeSpan.FromHours(2)), changeset: scheduled)).Expect(HttpStatusCode.OK);
        var publishAt = At(third, TimeSpan.FromHours(1));
        (await Cs.PatchAsync(third, scheduledEntry, scheduled, new JsonObject { ["heading"] = "Scheduled change" })).Expect(HttpStatusCode.OK);
        (await third.Authoring.PostJson($"changesets/{scheduled}/schedule", new JsonObject { ["publishAt"] = publishAt })).Expect(HttpStatusCode.OK);
        third.Clock.Advance(TimeSpan.FromHours(3));
        await RunDueAsync(third);
        Assert.Equal("published", (string?)(await Cs.GetAsync(third, scheduled))["state"]);
        Assert.False(await LiveAsync(third, scheduledEntry));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_passed_end_time_is_reported_before_a_referrer_refusal_for_a_direct_publish_and_a_changeset(bool changeset)
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await DocsAsync(host);
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("needs-author", "Needs", author, parent: root));
        var cs = changeset ? await Cs.CreateAsync(host, "Passed end time") : null;
        if (changeset)
        {
            // The author's nb variant exists but is not live: the changeset's end time on it reaches rule 7.
            (await host.Authoring.PostJson($"entries/{author}/locales", new JsonObject
            {
                ["locale"] = "nb", ["fields"] = new JsonObject { ["bio"] = "Tospråklig" },
            })).Expect(HttpStatusCode.Created);
            (await host.Authoring.PostJson($"entries/{author}/publish", new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
            (await UnpublishLocaleAsync(host, author, "nb")).Expect(HttpStatusCode.OK);
        }
        // Stored directly, as a later deploy can: the author's en variant ends while the article still requires it.
        await Database.ExecuteAsync(host, "UPDATE aronia.parts SET publish_until = $1 WHERE entry_id = $2 AND locale = 'en'",
            Parse(At(host, TimeSpan.FromMinutes(-1))), Guid.Parse(author));
        if (changeset)
        {
            (await Cs.PatchAsync(host, author, cs!, new JsonObject { ["bio"] = "Changed" })).Expect(HttpStatusCode.OK);
            (await SetUntilAsync(host, author, At(host, TimeSpan.FromHours(2)), ["nb"], changeset: cs)).Expect(HttpStatusCode.OK);
        }

        var versions = await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.versions WHERE entry_id = $1::uuid", Guid.Parse(author));
        var reply = changeset
            ? await host.Authoring.PostJson($"changesets/{cs}/publish")
            : await PublishUntilAsync(host, author, At(host, TimeSpan.FromHours(2)));
        AssertProblem(reply, "end time", "publishUntilPassed");
        Assert.DoesNotContain("referenced", reply.Json.ToJsonString(), StringComparison.Ordinal);
        Assert.Equal(versions, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.versions WHERE entry_id = $1::uuid", Guid.Parse(author)));
        Assert.Null(await StoredUntilAsync(host, author, ""));
        Assert.True(await LiveAsync(host, author, "docs", "en"));
        Assert.True(await LiveAsync(host, article, "docs", "en"));
        if (changeset)
        {
            Assert.Null(await StoredUntilAsync(host, author, "nb"));
            Assert.Equal("open", (string?)(await Cs.GetAsync(host, cs!))["state"]);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_passed_end_time_without_a_referrer_is_still_refused_as_publishUntilPassed(bool changeset)
    {
        await using var host = await Hosts.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Free"));
        // Stored directly, as a later deploy can: the author's en variant has an end time that has passed.
        await Database.ExecuteAsync(host, "UPDATE aronia.parts SET publish_until = $1 WHERE entry_id = $2 AND locale = 'en'",
            Parse(At(host, TimeSpan.FromMinutes(-1))), Guid.Parse(author));
        var cs = changeset ? await Cs.CreateAsync(host, "Passed end time, no referrer") : null;
        if (changeset)
        {
            (await Cs.PatchAsync(host, author, cs!, new JsonObject { ["bio"] = "Changed" })).Expect(HttpStatusCode.OK);
            (await SetUntilAsync(host, author, At(host, TimeSpan.FromHours(2)), changeset: cs)).Expect(HttpStatusCode.OK);
        }

        var versions = await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.versions WHERE entry_id = $1::uuid", Guid.Parse(author));
        var reply = changeset
            ? await host.Authoring.PostJson($"changesets/{cs}/publish")
            : await PublishUntilAsync(host, author, At(host, TimeSpan.FromHours(2)));
        AssertProblem(reply, "end time", "publishUntilPassed");
        Assert.Equal(versions, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.versions WHERE entry_id = $1::uuid", Guid.Parse(author)));
        Assert.Null(await StoredUntilAsync(host, author, ""));
        Assert.True(await LiveAsync(host, author, "docs", "en"));
    }

    private static async Task<long> CountStatementsAsync(AroniaTestHost host, Func<Task> action)
    {
        if (host.Services.GetRequiredService<IStorage>() is SqliteStorage sqlite)
        {
            var before = sqlite.StatementCount;
            await action();
            return sqlite.StatementCount - before;
        }
        var database = new Npgsql.NpgsqlConnectionStringBuilder(host.ConnectionString).Database;
        long count = 0;
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Npgsql",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if ((activity.GetTagItem("db.namespace") ?? activity.GetTagItem("db.name")) is string name && name.Split('|')[0] == database)
                {
                    Interlocked.Increment(ref count);
                }
            },
        };
        ActivitySource.AddActivityListener(listener);
        await action();
        return Interlocked.Read(ref count);
    }

    [Fact]
    public async Task Publishes_without_end_times_cost_no_more_than_on_main()
    {
        await using var host = await Hosts.StartAsync();
        var sqlite = host.Services.GetRequiredService<IStorage>() is SqliteStorage;
        long Main(long sqliteCount, long postgresCount) => sqlite ? sqliteCount : postgresCount;

        // An article with a required reference.
        var (author, root) = await DocsAsync(host);
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("counted", "Counted", author, parent: root));
        (await Cs.PatchAsync(host, article, null, new JsonObject { ["summary"] = "Counting" }, "en")).Expect(HttpStatusCode.OK);
        var articleCount = await CountStatementsAsync(host, async () => (await host.Authoring.PostJson($"entries/{article}/publish", new JsonObject { ["locales"] = new JsonArray("en") })).Expect(HttpStatusCode.OK));
        Assert.True(articleCount <= Main(81, 59), $"article: {articleCount}");

        // A tree page.
        var mainRoot = await Routes.PageAsync(host, "home");
        var page = await Routes.PageAsync(host, "counted", mainRoot);
        (await Cs.PatchAsync(host, page, null, new JsonObject { ["heading"] = "Counting" })).Expect(HttpStatusCode.OK);
        var treeCount = await CountStatementsAsync(host, async () => (await host.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK));
        Assert.True(treeCount <= Main(75, 54), $"tree: {treeCount}");

        // A mounted page.
        var news = await Routes.PageAsync(host, "news", mainRoot);
        await Routes.SettingsAsync(host, news);
        var story = await Entries.CreateAsync(host, Routes.Story("s"));
        (await host.Authoring.PostJson($"entries/{story}/publish")).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, story, null, new JsonObject { ["heading"] = "Counting story" })).Expect(HttpStatusCode.OK);
        var mountedCount = await CountStatementsAsync(host, async () => (await host.Authoring.PostJson($"entries/{story}/publish")).Expect(HttpStatusCode.OK));
        Assert.True(mountedCount <= Main(77, 51), $"mounted: {mountedCount}");

        // A new author, with no references.
        var newAuthor = await Entries.CreateAsync(host, Entries.Author("New"));
        var authorCount = await CountStatementsAsync(host, async () => (await host.Authoring.PostJson($"entries/{newAuthor}/publish")).Expect(HttpStatusCode.OK));
        Assert.True(authorCount <= Main(50, 24), $"author: {authorCount}");
    }

    [Fact]
    public async Task Both_end_times_are_returned_and_entries_find_filters_entries_whose_takedown_failed()
    {
        await using var host = await Hosts.StartAsync();
        var (author0, docsRoot0) = await DocsAsync(host);
        var entry = await Entries.CreateAndPublishAsync(host, Entries.Article("timed", "Timed", author0, parent: docsRoot0));
        var entryUntil = At(host, TimeSpan.FromHours(3));
        var localeUntil = At(host, TimeSpan.FromHours(1));
        (await SetUntilAsync(host, entry, entryUntil)).Expect(HttpStatusCode.OK);
        (await SetUntilAsync(host, entry, localeUntil, ["en"])).Expect(HttpStatusCode.OK);
        var view = (await host.Authoring.GetJson($"entries/{entry}?locale=en")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(DateTimeOffset.Parse(localeUntil), (DateTimeOffset)view["sys"]!["publishUntil"]!);
        Assert.Equal(DateTimeOffset.Parse(entryUntil), (DateTimeOffset)view["sys"]!["publishUntilEntry"]!);
        Assert.Equal(DateTimeOffset.Parse(localeUntil), (DateTimeOffset)view["sys"]!["publishUntilLocale"]!);

        // A failure recorded on the part makes entries.find able to list only failed ones.
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Failed"));
        await Entries.CreateAndPublishAsync(host, Entries.Article("keeps", "Keeps", author, parent: docsRoot0));
        await Database.ExecuteAsync(host, "UPDATE aronia.parts SET publish_until = $1 WHERE entry_id = $2 AND locale = ''",
            host.Clock.GetUtcNow().AddMinutes(-1), Guid.Parse(author));
        await RunDueAsync(host);
        var failed = (await host.Authoring.GetJson("entries?publishUntilFailed=true")).Expect(HttpStatusCode.OK).Json;
        Assert.Contains(failed["items"]!.AsArray(), i => (string?)i!["id"] == author);
        Assert.All(failed["items"]!.AsArray(), i => Assert.NotNull(i!["publishUntilFailed"]));
        var notFailed = (await host.Authoring.GetJson("entries?publishUntilFailed=false&limit=100")).Expect(HttpStatusCode.OK).Json;
        Assert.DoesNotContain(notFailed["items"]!.AsArray(), i => (string?)i!["id"] == author);
    }

    [Fact]
    public async Task Conflict_texts_do_not_end_with_at_a_missing_time()
    {
        await using var host = await Hosts.StartAsync();
        var (_, root) = await DocsAsync(host);
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Shorter"));
        (await SetUntilAsync(host, author, At(host, TimeSpan.FromHours(1)))).Expect(HttpStatusCode.OK);
        var doomed = await Entries.CreateAsync(host, Entries.Article("doomed", "Doomed", author, parent: root));
        var refused = (await host.Authoring.PostJson($"entries/{doomed}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "publishUntilConflict");
        var text = refused.ToJsonString();
        Assert.DoesNotContain("ends at .", text, StringComparison.Ordinal);
        Assert.DoesNotContain("live until ,", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Confirm_token_covers_a_set_end_time_and_ordinary_publish_still_confirms()
    {
        await using var host = await Hosts.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var entry = await Routes.PageAsync(host, "timed", root);
        (await Cs.PatchAsync(host, entry, null, new JsonObject { ["summary"] = "Draft" })).Expect(HttpStatusCode.OK);
        var agent = host.CreateAuthoringClient((await host.ExecuteAsync(new CreateToken
        {
            Name = "Claude", Client = "Claude", Agent = true, Scopes = ["admin"],
        })).Secret);
        using var _ = agent;
        var dry = (await agent.PostJson($"entries/{entry}/publish?dryRun=true")).Expect(HttpStatusCode.OK);
        var token = dry.Header("Aronia-Confirm-Token");
        Assert.NotNull(token);
        (await SetUntilAsync(host, entry, At(host, TimeSpan.FromHours(2)))).Expect(HttpStatusCode.OK);
        (await agent.PostJson($"entries/{entry}/publish", null, r => r.Headers.Add("Aronia-Confirm-Token", token!)))
            .Problem(HttpStatusCode.Conflict, "conflict", "approvalStale");
    }

    [Fact]
    public async Task A_refusal_unblocked_by_a_later_moment_is_not_recorded_as_a_failure()
    {
        await using var host = await Hosts.StartAsync();
        var (_, root) = await DocsAsync(host);
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Blocked"));
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("keeps", "Keeps", author, parent: root));
        var until = At(host, TimeSpan.FromHours(1));
        await Database.ExecuteAsync(host, "UPDATE aronia.parts SET publish_until = $1 WHERE entry_id = $2 AND locale = ''", Parse(until), Guid.Parse(author));
        var cs = await Cs.CreateAsync(host, "Unblock later");
        var later = At(host, TimeSpan.FromHours(1.5));
        (await host.Authoring.PostJson($"entries/{article}/unpublish", new JsonObject { ["changeset"] = cs })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{cs}/schedule", new JsonObject { ["publishAt"] = later })).Expect(HttpStatusCode.OK);

        // The worker was down past both moments: the author is refused at its time, the changeset then unpublishes the
        // article, and the author comes down at the end of the same run without any failure recorded.
        host.Clock.Advance(TimeSpan.FromHours(2));
        await RunDueAsync(host);
        Assert.False(await LiveAsync(host, author, "docs", "en"));
        Assert.Null(await StoredUntilAsync(host, author));
        Assert.Equal(0, await Database.CountEventsAsync(host, "entry.publishUntilFailed"));
        Assert.Null((await host.Authoring.GetJson($"entries/{author}?locale=en")).Expect(HttpStatusCode.OK).Json["sys"]!["publishUntilFailed"]);
    }

    private static async Task FailUpdatesOfPartAsync(AroniaTestHost host, string entryId)
    {
        var id = Guid.Parse(entryId).ToString("D");
        await Database.ExecuteAsync(host, TestDb.Either($"""
            CREATE OR REPLACE FUNCTION aronia.test_fail_parts() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF OLD.entry_id = '{id}'::uuid AND (OLD.published_version_id IS DISTINCT FROM NEW.published_version_id OR OLD.publish_until IS DISTINCT FROM NEW.publish_until) THEN
                    RAISE EXCEPTION 'secret content' USING ERRCODE = '22000';
                END IF;
                RETURN NEW;
            END $$;
            DROP TRIGGER IF EXISTS test_fail_parts ON aronia.parts;
            CREATE TRIGGER test_fail_parts BEFORE UPDATE ON aronia.parts FOR EACH ROW EXECUTE FUNCTION aronia.test_fail_parts();
            """, $"""
            CREATE TRIGGER test_fail_parts BEFORE UPDATE ON parts WHEN OLD.entry_id = '{id}' AND (OLD.published_version_id IS NOT NEW.published_version_id OR OLD.publish_until IS NOT NEW.publish_until)
            BEGIN SELECT RAISE(ABORT, 'secret content'); END;
            """));
    }

    [Theory]
    [InlineData("unpublish")]
    [InlineData("delete")]
    public async Task A_parent_can_be_taken_down_after_its_child_ends(string action)
    {
        await using var host = await Hosts.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var child = await Routes.PageAsync(host, "child", root);
        var childEnd = At(host, TimeSpan.FromHours(1));
        (await SetUntilAsync(host, child, childEnd)).Expect(HttpStatusCode.OK);
        var cs = await Cs.CreateAsync(host, "Parent at or after child end");
        var path = action == "delete" ? "delete" : "unpublish";
        (await host.Authoring.PostJson($"entries/{root}/{path}", new JsonObject { ["changeset"] = cs })).Expect(HttpStatusCode.OK);
        var parentAt = At(host, TimeSpan.FromHours(1.5));
        (await host.Authoring.PostJson($"changesets/{cs}/schedule", new JsonObject { ["publishAt"] = parentAt })).Expect(HttpStatusCode.OK);

        host.Clock.Advance(TimeSpan.FromHours(2));
        await RunDueAsync(host);
        Assert.False(await LiveAsync(host, child));
        Assert.False(await LiveAsync(host, root));
        Assert.Equal("published", (string?)(await Cs.GetAsync(host, cs))["state"]);
    }

    [Fact]
    public async Task An_author_stays_live_while_the_articles_other_language_comes_down_at_the_same_moment()
    {
        await using var host = await Hosts.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Bilingual", "Skriver"));
        (await host.Authoring.PostJson($"entries/{author}/locales", new JsonObject { ["locale"] = "nb", ["fields"] = new JsonObject { ["bio"] = "Tospråklig" } }))
            .Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{author}/publish")).Expect(HttpStatusCode.OK);
        var (_, docsRoot) = await DocsAsync(host);
        (await host.Authoring.PostJson($"entries/{docsRoot}/locales", new JsonObject { ["locale"] = "nb", ["fields"] = new JsonObject { ["heading"] = "Hjem", ["slug"] = "home" } }))
            .Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{docsRoot}/publish")).Expect(HttpStatusCode.OK);
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("bilingual", "Bilingual", author, parent: docsRoot));
        (await host.Authoring.PostJson($"entries/{article}/locales", new JsonObject { ["locale"] = "nb", ["fields"] = new JsonObject { ["heading"] = "Tospråklig", ["slug"] = "bilingual" } }))
            .Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{article}/publish")).Expect(HttpStatusCode.OK);
        Assert.True(await LiveAsync(host, article, "docs", "en"));
        Assert.True(await LiveAsync(host, article, "docs", "nb"));

        var until = At(host, TimeSpan.FromHours(1));
        // Stored directly, as a later deploy can: the author has no required referrer allowed by the rules now.
        await Database.ExecuteAsync(host, "UPDATE aronia.parts SET publish_until = $1 WHERE entry_id = $2 AND locale = ''", Parse(until), Guid.Parse(author));
        await Database.ExecuteAsync(host, "UPDATE aronia.parts SET publish_until = $1 WHERE entry_id = $2 AND locale = 'nb'", Parse(until), Guid.Parse(article));

        host.Clock.Advance(TimeSpan.FromHours(1));
        await RunDueAsync(host);
        Assert.True(await LiveAsync(host, article, "docs", "en"));
        Assert.False(await LiveAsync(host, article, "docs", "nb"));
        Assert.Null(await StoredUntilAsync(host, article, "nb"));
        Assert.True(await LiveAsync(host, author, "docs", "en"));
        Assert.NotNull(await StoredUntilAsync(host, author, ""));
        Assert.Equal(1, await Database.CountEventsAsync(host, "entry.publishUntilFailed"));

        // Thirty hours later it is still not left up by the refused author.
        host.Clock.Advance(TimeSpan.FromHours(30));
        await RunDueAsync(host);
        Assert.False(await LiveAsync(host, article, "docs", "nb"));
        Assert.True(await LiveAsync(host, author, "docs", "en"));
    }

    [Fact]
    public async Task An_unexpected_database_error_on_one_entry_fails_it_with_backoff_and_the_rest_go_on()
    {
        await using var host = await Hosts.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var poisoned = await Routes.PageAsync(host, "poisoned", root);
        var healthy = await Routes.PageAsync(host, "healthy", root);
        var drafted = await Routes.PageAsync(host, "drafted", root);
        var until = At(host, TimeSpan.FromHours(1));
        (await SetUntilAsync(host, poisoned, until)).Expect(HttpStatusCode.OK);
        (await SetUntilAsync(host, healthy, until)).Expect(HttpStatusCode.OK);
        var cs = await Cs.CreateAsync(host, "Due with failures");
        (await Cs.PatchAsync(host, drafted, cs, new JsonObject { ["heading"] = "Drafted at the moment" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{cs}/schedule", new JsonObject { ["publishAt"] = until })).Expect(HttpStatusCode.OK);
        await FailUpdatesOfPartAsync(host, poisoned);

        host.Clock.Advance(TimeSpan.FromHours(1));
        await RunDueAsync(host);
        Assert.False(await LiveAsync(host, healthy));
        Assert.Equal("published", (string?)(await Cs.GetAsync(host, cs))["state"]);
        Assert.True(await LiveAsync(host, poisoned));
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT publish_until_attempts FROM aronia.parts WHERE entry_id = $1 AND locale = ''", Guid.Parse(poisoned)));
        Assert.NotNull(await Database.ScalarTextAsync(host, "SELECT publish_until_retry_at::text FROM aronia.parts WHERE entry_id = $1 AND locale = ''", Guid.Parse(poisoned)));
        Assert.Equal(1, await Database.CountEventsAsync(host, "entry.publishUntilFailed"));
        var failed = (await host.Authoring.GetJson($"entries/{poisoned}?locale=en")).Expect(HttpStatusCode.OK).Json;
        var failure = failed["sys"]!["publishUntilFailed"]!.ToJsonString();
        Assert.DoesNotContain("secret content", failure, StringComparison.Ordinal);

        // After its backoff it tries again, counts another attempt, and still keeps its single event.
        host.Clock.Advance(TimeSpan.FromSeconds(30));
        await RunDueAsync(host);
        Assert.True(await LiveAsync(host, poisoned));
        Assert.Equal(2, await Database.ScalarAsync(host, "SELECT publish_until_attempts FROM aronia.parts WHERE entry_id = $1 AND locale = ''", Guid.Parse(poisoned)));
        Assert.Equal(1, await Database.CountEventsAsync(host, "entry.publishUntilFailed"));
    }

    [Fact]
    public async Task A_changeset_due_with_another_earlier_keeps_the_takedown_it_needs()
    {
        await using var host = await Hosts.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var offer = await Routes.PageAsync(host, "offer", root);
        var settings = await Routes.SettingsAsync(host, offer);
        var story = await Entries.CreateAsync(host, Routes.Story("s"));
        (await host.Authoring.PostJson($"entries/{story}/publish")).Expect(HttpStatusCode.OK);
        var until = At(host, TimeSpan.FromHours(1));
        await Database.ExecuteAsync(host, "UPDATE aronia.parts SET publish_until = $1 WHERE entry_id = $2", Parse(until), Guid.Parse(offer));
        var other = await Entries.CreateAndPublishAsync(host, Entries.Author("Other"));
        var first = await Cs.CreateAsync(host, "First at the moment");
        (await Cs.PatchAsync(host, other, first, new JsonObject { ["bio"] = "First" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{first}/schedule", new JsonObject { ["publishAt"] = until })).Expect(HttpStatusCode.OK);
        var second = await Cs.CreateAsync(host, "Replace mount page");
        var replacement = await Entries.CreateAsync(host, Entries.LandingPage("offer", "Replacement", site: "main", parent: root).With("changeset", second));
        (await Cs.PatchAsync(host, settings, second, new JsonObject { ["newsPage"] = replacement })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{second}/schedule", new JsonObject { ["publishAt"] = until })).Expect(HttpStatusCode.OK);

        host.Clock.Advance(TimeSpan.FromHours(1));
        await RunDueAsync(host);
        Assert.Equal("published", (string?)(await Cs.GetAsync(host, first))["state"]);
        Assert.Equal("published", (string?)(await Cs.GetAsync(host, second))["state"]);
        Assert.False(await LiveAsync(host, offer));
        Assert.True(await LiveAsync(host, replacement));
        Assert.True(await LiveAsync(host, story));
    }

    [Fact]
    public async Task A_changeset_due_with_an_unrelated_refused_takedown_still_takes_down_what_it_frees()
    {
        await using var host = await Hosts.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var offer = await Routes.PageAsync(host, "offer", root);
        var settings = await Routes.SettingsAsync(host, offer);
        var story = await Entries.CreateAsync(host, Routes.Story("s"));
        (await host.Authoring.PostJson($"entries/{story}/publish")).Expect(HttpStatusCode.OK);
        var until = At(host, TimeSpan.FromHours(1));
        await Database.ExecuteAsync(host, "UPDATE aronia.parts SET publish_until = $1 WHERE entry_id = $2", Parse(until), Guid.Parse(offer));
        var (keptAuthor, docsRoot) = await DocsAsync(host);
        var kept = await Entries.CreateAndPublishAsync(host, Entries.Article("kept", "Kept", keptAuthor, parent: docsRoot));
        await Database.ExecuteAsync(host, "UPDATE aronia.parts SET publish_until = $1 WHERE entry_id = $2 AND locale = ''", Parse(until), Guid.Parse(keptAuthor));
        var cs = await Cs.CreateAsync(host, "Replace mount page with refused takedown");
        var replacement = await Entries.CreateAsync(host, Entries.LandingPage("offer", "Replacement", site: "main", parent: root).With("changeset", cs));
        (await Cs.PatchAsync(host, settings, cs, new JsonObject { ["newsPage"] = replacement })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{cs}/schedule", new JsonObject { ["publishAt"] = until })).Expect(HttpStatusCode.OK);

        host.Clock.Advance(TimeSpan.FromHours(1));
        await RunDueAsync(host);
        Assert.Equal("published", (string?)(await Cs.GetAsync(host, cs))["state"]);
        Assert.False(await LiveAsync(host, offer));
        Assert.True(await LiveAsync(host, replacement));
        Assert.True(await LiveAsync(host, story));
        Assert.True(await LiveAsync(host, keptAuthor, "docs", "en"));
        Assert.Equal(1, await Database.CountEventsAsync(host, "entry.publishUntilFailed"));
        Assert.NotNull(kept);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_changeset_at_the_end_time_can_set_a_later_end_time_or_cancel_it_and_wins(bool later)
    {
        await using var host = await Hosts.StartAsync();
        var entry = await Routes.PageAsync(host, "timed");
        var end = At(host, TimeSpan.FromHours(1));
        (await SetUntilAsync(host, entry, end)).Expect(HttpStatusCode.OK);
        var cs = await Cs.CreateAsync(host, "Later will");
        var newEnd = later ? At(host, TimeSpan.FromHours(2)) : null;
        (await SetUntilAsync(host, entry, newEnd, changeset: cs)).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{cs}/schedule", new JsonObject { ["publishAt"] = end })).Expect(HttpStatusCode.OK);

        host.Clock.Advance(TimeSpan.FromHours(1));
        await RunDueAsync(host);
        Assert.Equal("published", (string?)(await Cs.GetAsync(host, cs))["state"]);
        Assert.True(await LiveAsync(host, entry));
        Assert.Equal(newEnd is null ? null : Parse(newEnd), await StoredUntilAsync(host, entry, ""));
    }

    [Fact]
    public async Task Validating_a_failed_changeset_uses_now_for_its_end_time()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a");
        var cs = await Cs.CreateAsync(host, "Failed after end");
        (await Cs.PatchAsync(host, pages[0], cs, new JsonObject { ["heading"] = "Valid draft" })).Expect(HttpStatusCode.OK);
        (await SetUntilAsync(host, pages[0], At(host, TimeSpan.FromHours(2)), changeset: cs)).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{cs}/schedule", new JsonObject { ["publishAt"] = At(host, TimeSpan.FromHours(1)) })).Expect(HttpStatusCode.OK);
        await Database.ExecuteAsync(host, "UPDATE aronia.changesets SET state = 'failed' WHERE id = $1::uuid", Guid.Parse(cs));

        host.Clock.Advance(TimeSpan.FromHours(3));
        var validation = (await host.Authoring.PostJson($"changesets/{cs}/validate")).Expect(HttpStatusCode.OK).Json;
        Assert.False((bool)validation["valid"]!);
        Assert.Contains("publishUntilPassed", validation.ToJsonString());
    }

    [Fact]
    public async Task A_moment_over_the_transaction_bound_joins_the_related_takedown_first()
    {
        await using var host = await Hosts.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var offer = await Routes.PageAsync(host, "offer", root);
        var settings = await Routes.SettingsAsync(host, offer);
        var story = await Entries.CreateAsync(host, Routes.Story("s"));
        (await host.Authoring.PostJson($"entries/{story}/publish")).Expect(HttpStatusCode.OK);
        var until = At(host, TimeSpan.FromHours(1));
        await Database.ExecuteAsync(host, "UPDATE aronia.parts SET publish_until = $1 WHERE entry_id = $2", Parse(until), Guid.Parse(offer));
        var cs = await Cs.CreateAsync(host, "Replace mount page over the bound");
        var replacement = await Entries.CreateAsync(host, Entries.LandingPage("offer", "Replacement", site: "main", parent: root).With("changeset", cs));
        (await Cs.PatchAsync(host, settings, cs, new JsonObject { ["newsPage"] = replacement })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{cs}/schedule", new JsonObject { ["publishAt"] = until })).Expect(HttpStatusCode.OK);
        for (var i = 0; i < 501; i++)
        {
            await Entries.CreateAndPublishAsync(host, Entries.Author($"Dummy {i}"));
        }

        host.Clock.Advance(TimeSpan.FromHours(1));
        await RunDueAsync(host);
        Assert.Equal("published", (string?)(await Cs.GetAsync(host, cs))["state"]);
        Assert.False(await LiveAsync(host, offer));
        Assert.True(await LiveAsync(host, replacement));
        Assert.True(await LiveAsync(host, story));
    }


    private static async Task FailFailureRecordingAsync(AroniaTestHost host, string entryId)
    {
        var id = Guid.Parse(entryId).ToString("D");
        await Database.ExecuteAsync(host, TestDb.Either($"""
            CREATE OR REPLACE FUNCTION aronia.test_fail_failure() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF OLD.entry_id = '{id}'::uuid AND (OLD.publish_until_failure IS DISTINCT FROM NEW.publish_until_failure OR OLD.publish_until_attempts IS DISTINCT FROM NEW.publish_until_attempts) THEN
                    RAISE EXCEPTION 'secret failure' USING ERRCODE = '22000';
                END IF;
                RETURN NEW;
            END $$;
            DROP TRIGGER IF EXISTS test_fail_failure ON aronia.parts;
            CREATE TRIGGER test_fail_failure BEFORE UPDATE ON aronia.parts FOR EACH ROW EXECUTE FUNCTION aronia.test_fail_failure();
            """, $"""
            CREATE TRIGGER test_fail_failure BEFORE UPDATE ON parts WHEN OLD.entry_id = '{id}' AND (OLD.publish_until_failure IS NOT NEW.publish_until_failure OR OLD.publish_until_attempts IS NOT NEW.publish_until_attempts)
            BEGIN SELECT RAISE(ABORT, 'secret failure'); END;
            """));
    }

    private static async Task<AroniaTestHost> FaultyHostAsync(FaultyStorage.Faults faults) =>
        await AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
        {
            cms.AddSite<MainSite>().AddSite<DocsSite>();
            cms.Services.AddSingleton<IStorage>(sp => new FaultyStorage(TestDb.StorageOf(sp), faults));
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_unrelated_changeset_at_the_same_moment_keeps_an_entry_another_changeset_extends(bool otherFirst)
    {
        await using var host = await Hosts.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var extended = await Routes.PageAsync(host, "extended", root);
        var otherPage = await Routes.PageAsync(host, "other", root);
        var end = At(host, TimeSpan.FromHours(1));
        (await SetUntilAsync(host, extended, end)).Expect(HttpStatusCode.OK);
        var first = await Cs.CreateAsync(host, "First");
        var second = await Cs.CreateAsync(host, "Second");
        var (other, extend) = string.CompareOrdinal(first, second) < 0 ? (first, second) : (second, first);
        if (!otherFirst)
        {
            (other, extend) = (extend, other);
        }
        (await Cs.PatchAsync(host, otherPage, other, new JsonObject { ["heading"] = "Edited by other" })).Expect(HttpStatusCode.OK);
        var later = At(host, TimeSpan.FromHours(2));
        (await SetUntilAsync(host, extended, later, changeset: extend)).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{other}/schedule", new JsonObject { ["publishAt"] = end })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{extend}/schedule", new JsonObject { ["publishAt"] = end })).Expect(HttpStatusCode.OK);

        host.Clock.Advance(TimeSpan.FromHours(1));
        await RunDueAsync(host);

        Assert.Equal("published", (string?)(await Cs.GetAsync(host, other))["state"]);
        Assert.Equal("published", (string?)(await Cs.GetAsync(host, extend))["state"]);
        Assert.True(await LiveAsync(host, extended));
        Assert.Equal(Parse(later), await StoredUntilAsync(host, extended));
        Assert.Equal("Edited by other", await Cs.PublishedHeadingAsync(host, "/other"));
    }

    [Fact]
    public async Task A_changeset_after_the_moment_publishes_when_another_changeset_kept_its_entry()
    {
        await using var host = await Hosts.StartAsync();
        var (_, docsRoot) = await DocsAsync(host);
        var otherRoot = await Routes.PageAsync(host, "home");
        var otherPage = await Routes.PageAsync(host, "other", otherRoot);
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kept"));
        var end = At(host, TimeSpan.FromHours(1));
        (await SetUntilAsync(host, author, end)).Expect(HttpStatusCode.OK);
        var articleCs = await Cs.CreateAsync(host, "Later article");
        await Entries.CreateAsync(host, Entries.Article("later", "Later", author, parent: docsRoot).With("changeset", articleCs));
        (await host.Authoring.PostJson($"changesets/{articleCs}/schedule", new JsonObject { ["publishAt"] = At(host, TimeSpan.FromMinutes(90)) }))
            .Problem(HttpStatusCode.UnprocessableEntity, "validation", "requiredRefNotLive");

        var first = await Cs.CreateAsync(host, "First");
        var second = await Cs.CreateAsync(host, "Second");
        var (other, extend) = string.CompareOrdinal(first, second) < 0 ? (first, second) : (second, first);
        (await Cs.PatchAsync(host, otherPage, other, new JsonObject { ["heading"] = "Other at the moment" })).Expect(HttpStatusCode.OK);
        (await SetUntilAsync(host, author, null, changeset: extend)).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{other}/schedule", new JsonObject { ["publishAt"] = end })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{extend}/schedule", new JsonObject { ["publishAt"] = end })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{articleCs}/schedule", new JsonObject { ["publishAt"] = At(host, TimeSpan.FromMinutes(90)) })).Expect(HttpStatusCode.OK);

        host.Clock.Advance(TimeSpan.FromHours(2));
        await RunDueAsync(host);

        Assert.Equal("published", (string?)(await Cs.GetAsync(host, other))["state"]);
        Assert.Equal("published", (string?)(await Cs.GetAsync(host, extend))["state"]);
        Assert.Equal("published", (string?)(await Cs.GetAsync(host, articleCs))["state"]);
        Assert.True(await LiveAsync(host, author, "docs", "en"));
        Assert.Null(await StoredUntilAsync(host, author));
        var article = (string)(await Cs.GetAsync(host, articleCs))["entries"]!.AsArray().Single()!["id"]!;
        Assert.True(await LiveAsync(host, article, "docs", "en"));
    }

    [Fact]
    public async Task A_failing_extend_at_the_moment_takes_the_old_entry_down()
    {
        await using var host = await Hosts.StartAsync();
        var mainRoot = await Routes.PageAsync(host, "home");
        var extended = await Routes.PageAsync(host, "extended", mainRoot);
        var otherPage = await Routes.PageAsync(host, "other", mainRoot);
        var (_, docsRoot) = await DocsAsync(host);
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Gone"));
        var end = At(host, TimeSpan.FromHours(1));
        (await SetUntilAsync(host, extended, end)).Expect(HttpStatusCode.OK);
        var first = await Cs.CreateAsync(host, "Other");
        var second = await Cs.CreateAsync(host, "Failing extend");
        var (other, extend) = string.CompareOrdinal(first, second) < 0 ? (first, second) : (second, first);
        (await Cs.PatchAsync(host, otherPage, other, new JsonObject { ["heading"] = "Other" })).Expect(HttpStatusCode.OK);
        var article = await Entries.CreateAsync(host, Entries.Article("requires-author", "Requires", author, parent: docsRoot).With("changeset", extend));
        (await SetUntilAsync(host, extended, At(host, TimeSpan.FromHours(2)), changeset: extend)).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{other}/schedule", new JsonObject { ["publishAt"] = end })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{extend}/schedule", new JsonObject { ["publishAt"] = end })).Expect(HttpStatusCode.OK);
        // Make the scheduled draft invalid after scheduling, through the database, so the extend fails when due.
        await Database.ExecuteAsync(host, TestDb.Either(
            "UPDATE aronia.drafts SET data = jsonb_set(data, '{heading}', $3::jsonb) WHERE changeset_id = $1::uuid AND entry_id = $2::uuid",
            "UPDATE drafts SET data = json_set(data, '$.heading', json($3)) WHERE changeset_id = $1 AND entry_id = $2"),
            Guid.Parse(extend), Guid.Parse(article),
            JsonValue.Create(new string('x', 200))!.ToJsonString());

        host.Clock.Advance(TimeSpan.FromHours(1));
        await RunDueAsync(host);

        Assert.Equal("published", (string?)(await Cs.GetAsync(host, other))["state"]);
        Assert.Equal("failed", (string?)(await Cs.GetAsync(host, extend))["state"]);
        Assert.False(await LiveAsync(host, extended));
        Assert.Null(await StoredUntilAsync(host, extended));
    }

    [Fact]
    public async Task A_busy_moment_stops_the_run_and_the_next_run_finishes_in_order()
    {
        var faults = new FaultyStorage.Faults();
        await using var host = await FaultyHostAsync(faults);
        var root = await Routes.PageAsync(host, "home");
        var extended = await Routes.PageAsync(host, "extended", root);
        var laterPage = await Routes.PageAsync(host, "later", root);
        var end = At(host, TimeSpan.FromHours(1));
        var later = At(host, TimeSpan.FromHours(3));
        (await SetUntilAsync(host, extended, end)).Expect(HttpStatusCode.OK);
        (await SetUntilAsync(host, laterPage, At(host, TimeSpan.FromHours(1.5)))).Expect(HttpStatusCode.OK);
        var extend = await Cs.CreateAsync(host, "Extend");
        (await SetUntilAsync(host, extended, later, changeset: extend)).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{extend}/schedule", new JsonObject { ["publishAt"] = end })).Expect(HttpStatusCode.OK);

        faults.NextCommit = TestDb.TransientFailure();
        host.Clock.Advance(TimeSpan.FromHours(2));
        await RunDueAsync(host);
        Assert.Null(faults.NextCommit);
        Assert.True(await LiveAsync(host, extended));
        Assert.True(await LiveAsync(host, laterPage));
        Assert.Equal("scheduled", (string?)(await Cs.GetAsync(host, extend))["state"]);

        await RunDueAsync(host);
        Assert.Equal("published", (string?)(await Cs.GetAsync(host, extend))["state"]);
        Assert.True(await LiveAsync(host, extended));
        Assert.Equal(Parse(later), await StoredUntilAsync(host, extended));
        Assert.False(await LiveAsync(host, laterPage));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_fault_in_related_selection_still_publishes_the_changeset_and_keeps_the_entry_live(bool transient)
    {
        var faults = new FaultyStorage.Faults();
        await using var host = await FaultyHostAsync(faults);
        var root = await Routes.PageAsync(host, "home");
        var extended = await Routes.PageAsync(host, "extended", root);
        var end = At(host, TimeSpan.FromHours(1));
        var later = At(host, TimeSpan.FromHours(2));
        (await SetUntilAsync(host, extended, end)).Expect(HttpStatusCode.OK);
        var extend = await Cs.CreateAsync(host, "Extend over the bound");
        (await SetUntilAsync(host, extended, later, changeset: extend)).Expect(HttpStatusCode.OK);
        await MakeAuthorsDueAsync(host, 501, Parse(end));
        (await host.Authoring.PostJson($"changesets/{extend}/schedule", new JsonObject { ["publishAt"] = end })).Expect(HttpStatusCode.OK);
        var extendId = Guid.Parse(extend);
        faults.OnContent = (method, args) =>
        {
            if (method == nameof(IContentStore.GetChangesetAsync) && args?[0] is Guid id && id == extendId)
            {
                faults.OnContent = null;
                return transient ? TestDb.TransientFailure() : new InvalidOperationException("selection failed");
            }
            return null;
        };

        host.Clock.Advance(TimeSpan.FromHours(1));
        var handled = await RunDueAsync(host);
        if (transient)
        {
            Assert.Equal(0, handled);
            Assert.Equal("scheduled", (string?)(await Cs.GetAsync(host, extend))["state"]);
            Assert.True(await LiveAsync(host, extended));
            Assert.True(await RunDueAsync(host) > 0);
        }
        else
        {
            Assert.True(handled > 0);
        }
        Assert.Equal("published", (string?)(await Cs.GetAsync(host, extend))["state"]);
        Assert.True(await LiveAsync(host, extended));
        Assert.Equal(Parse(later), await StoredUntilAsync(host, extended));
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries e JOIN aronia.parts p ON p.entry_id = e.id WHERE e.type = 'author' AND p.published_version_id IS NOT NULL AND p.publish_until IS NOT NULL"));
    }

    [Fact]
    public async Task Scheduling_a_changeset_after_an_end_uses_the_earlier_changeset_that_keeps_the_entry_live()
    {
        await using var host = await Hosts.StartAsync();
        var (_, docsRoot) = await DocsAsync(host);
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Extendable"));
        var end = At(host, TimeSpan.FromHours(1));
        (await SetUntilAsync(host, author, end)).Expect(HttpStatusCode.OK);
        var articleCs = await Cs.CreateAsync(host, "Article after");
        await Entries.CreateAsync(host, Entries.Article("after", "After", author, parent: docsRoot).With("changeset", articleCs));
        var refused = await host.Authoring.PostJson($"changesets/{articleCs}/schedule", new JsonObject { ["publishAt"] = At(host, TimeSpan.FromMinutes(90)) });
        refused.Expect(HttpStatusCode.UnprocessableEntity);

        var extend = await Cs.CreateAsync(host, "Keep author");
        (await SetUntilAsync(host, author, null, changeset: extend)).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{extend}/schedule", new JsonObject { ["publishAt"] = end })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{articleCs}/schedule", new JsonObject { ["publishAt"] = At(host, TimeSpan.FromMinutes(90)) })).Expect(HttpStatusCode.OK);

        host.Clock.Advance(TimeSpan.FromHours(2));
        await RunDueAsync(host);
        Assert.Equal("published", (string?)(await Cs.GetAsync(host, extend))["state"]);
        Assert.Equal("published", (string?)(await Cs.GetAsync(host, articleCs))["state"]);
        Assert.True(await LiveAsync(host, author, "docs", "en"));
        Assert.Null(await StoredUntilAsync(host, author));
        var article = (string)(await Cs.GetAsync(host, articleCs))["entries"]!.AsArray().Single()!["id"]!;
        Assert.True(await LiveAsync(host, article, "docs", "en"));
    }

    [Fact]
    public async Task A_selection_call_limit_keeps_the_last_valid_takedown_plan()
    {
        await using var host = await Hosts.StartAsync();
        var (_, docsRoot) = await DocsAsync(host);
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Still needed"));
        await Entries.CreateAndPublishAsync(host, Entries.Article("needs-author", "Needs", author, parent: docsRoot));
        var ok = await Routes.PageAsync(host, "ok");
        var end = At(host, TimeSpan.FromHours(1));
        (await SetUntilAsync(host, ok, end)).Expect(HttpStatusCode.OK);
        await Database.ExecuteAsync(host, "UPDATE aronia.parts SET publish_until = $1 WHERE entry_id = $2 AND locale = ''", Parse(end), Guid.Parse(author));
        host.Services.GetRequiredService<DueWorkPublisher>().SelectionCallLimit = 2;

        host.Clock.Advance(TimeSpan.FromHours(1));
        await RunDueAsync(host);

        Assert.False(await LiveAsync(host, ok));
        Assert.True(await LiveAsync(host, author, "docs", "en"));
        Assert.NotNull(await StoredUntilAsync(host, author));
        Assert.Equal(1, await Database.CountEventsAsync(host, "entry.publishUntilFailed"));
    }

    [Fact]
    public async Task A_changeset_end_time_on_a_part_that_is_not_live_is_not_stored()
    {
        await using var host = await Hosts.StartAsync();
        var page = await Routes.PageAsync(host, "timed");
        var end = At(host, TimeSpan.FromHours(1));
        (await SetUntilAsync(host, page, end)).Expect(HttpStatusCode.OK);
        var cs = await Cs.CreateAsync(host, "Too late");
        var newEnd = At(host, TimeSpan.FromHours(2));
        (await SetUntilAsync(host, page, newEnd, changeset: cs)).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{cs}/schedule", new JsonObject { ["publishAt"] = At(host, TimeSpan.FromHours(1.5)) })).Expect(HttpStatusCode.OK);

        host.Clock.Advance(TimeSpan.FromHours(1));
        await RunDueAsync(host);
        Assert.False(await LiveAsync(host, page));
        host.Clock.Advance(TimeSpan.FromMinutes(45));
        await RunDueAsync(host);
        Assert.Equal("published", (string?)(await Cs.GetAsync(host, cs))["state"]);
        Assert.False(await LiveAsync(host, page));
        Assert.Null(await StoredUntilAsync(host, page));

        host.Clock.Advance(TimeSpan.FromHours(2));
        (await Cs.PatchAsync(host, page, null, new JsonObject { ["heading"] = "Again" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK);
        Assert.True(await LiveAsync(host, page));
    }

    [Fact]
    public async Task A_changeset_end_time_on_the_invariant_part_of_an_entry_with_no_live_language_is_stored_and_cancelled()
    {
        await using var host = await Hosts.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari", "Bio"));
        (await host.Authoring.PostJson($"entries/{author}/unpublish", new JsonObject { ["locales"] = new JsonArray("en") })).Expect(HttpStatusCode.OK);
        Assert.NotEqual(0, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.parts WHERE entry_id = $1::uuid AND locale = '' AND published_version_id IS NOT NULL", Guid.Parse(author)));
        Assert.Equal(0, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.published_documents WHERE entry_id = $1::uuid", Guid.Parse(author)));

        var cs = await Cs.CreateAsync(host, "End time while no language is live");
        var until = At(host, TimeSpan.FromHours(2));
        (await SetUntilAsync(host, author, until, changeset: cs)).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{cs}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(Parse(until), await StoredUntilAsync(host, author, ""));

        var clear = await Cs.CreateAsync(host, "Clear end time while no language is live");
        (await SetUntilAsync(host, author, null, changeset: clear)).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{clear}/publish")).Expect(HttpStatusCode.OK);
        Assert.Null(await StoredUntilAsync(host, author, ""));
    }

    [Fact]
    public async Task Scheduling_an_extension_of_an_approved_changeset_at_its_old_end_is_allowed()
    {
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>(),
            configuration: new Dictionary<string, string?> { ["Aronia:Approvals:Required"] = "true" });
        var page = (await AsSystem(host, new CreateEntry
        {
            Type = "landingPage", Site = "main", Target = "shared",
            Fields = new JsonObject { ["slug"] = "extended", ["heading"] = "Extended", ["publishedOn"] = "2027-03-01" },
        })).Entry.Id;
        await AsSystem(host, new PublishEntry { Entry = page });
        var end = host.Clock.GetUtcNow().AddHours(1);
        await AsSystem(host, new SetPublishUntil { Entry = page, PublishUntil = end });
        var cs = await Cs.CreateAsync(host, "Approved extension");
        var later = end.AddHours(1);
        (await SetUntilAsync(host, page.ToString(), later.ToString("O"), changeset: cs)).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{cs}/request-review")).Expect(HttpStatusCode.OK);
        var hash = (string)(await Cs.GetAsync(host, cs))["contentHash"]!;
        await Database.ExecuteAsync(host,
            "INSERT INTO aronia.changeset_reviews (id, changeset_id, kind, content_hash, actor, method, at) " +
            "SELECT gen_random_uuid(), changeset_id, 'approved', $2, actor, 'passkey', now() FROM aronia.changeset_reviews WHERE changeset_id = $1::uuid AND kind = 'requested'",
            Guid.Parse(cs), hash);
        await Database.ExecuteAsync(host, "UPDATE aronia.changesets SET state = 'approved' WHERE id = $1::uuid", Guid.Parse(cs));

        (await host.Authoring.PostJson($"changesets/{cs}/schedule", new JsonObject { ["publishAt"] = end.ToString("O") })).Expect(HttpStatusCode.OK);
        host.Clock.Advance(TimeSpan.FromHours(1));
        await RunDueAsync(host);
        Assert.Equal("published", (string?)(await Cs.GetAsync(host, cs))["state"]);
        Assert.True(await LiveAsync(host, page.ToString()));
        Assert.Equal(later, await StoredUntilAsync(host, page.ToString()));
    }

    [Fact]
    public async Task A_failure_record_that_cannot_be_written_does_not_stop_the_others()
    {
        await using var host = await Hosts.StartAsync();
        var (_, docsRoot) = await DocsAsync(host);
        var first = await Entries.CreateAndPublishAsync(host, Entries.Author("Blocked One"));
        var second = await Entries.CreateAndPublishAsync(host, Entries.Author("Blocked Two"));
        await Entries.CreateAndPublishAsync(host, Entries.Article("one", "One", first, parent: docsRoot));
        await Entries.CreateAndPublishAsync(host, Entries.Article("two", "Two", second, parent: docsRoot));
        var end = At(host, TimeSpan.FromHours(1));
        await Database.ExecuteAsync(host, "UPDATE aronia.parts SET publish_until = $1 WHERE entry_id = $2 AND locale = ''", Parse(end), Guid.Parse(first));
        await Database.ExecuteAsync(host, "UPDATE aronia.parts SET publish_until = $1 WHERE entry_id = $2 AND locale = ''", Parse(end), Guid.Parse(second));
        await FailFailureRecordingAsync(host, first);

        host.Clock.Advance(TimeSpan.FromHours(1));
        await RunDueAsync(host);
        Assert.NotNull(await Database.ScalarTextAsync(host, "SELECT publish_until_failure::text FROM aronia.parts WHERE entry_id = $1 AND locale = ''", Guid.Parse(second)));
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT publish_until_attempts FROM aronia.parts WHERE entry_id = $1 AND locale = ''", Guid.Parse(second)));
        Assert.Null(await Database.ScalarTextAsync(host, "SELECT publish_until_failure::text FROM aronia.parts WHERE entry_id = $1 AND locale = ''", Guid.Parse(first)));

        // A second run also returns rather than throwing on the entry that can't be recorded.
        host.Clock.Advance(TimeSpan.FromSeconds(30));
        await RunDueAsync(host);
        Assert.Equal(2, await Database.ScalarAsync(host, "SELECT publish_until_attempts FROM aronia.parts WHERE entry_id = $1 AND locale = ''", Guid.Parse(second)));
    }

    private static async Task MakeAuthorsDueAsync(AroniaTestHost host, int count, DateTimeOffset end)
    {
        for (var i = 0; i < count; i++)
        {
            await Entries.CreateAndPublishAsync(host, Entries.Author($"Due {i}"));
        }
        if (count > 0)
        {
            await Database.ExecuteAsync(host, "UPDATE aronia.parts SET publish_until = $1 WHERE entry_id IN (SELECT id FROM aronia.entries WHERE type = 'author')", end);
        }
    }

    private static async Task CorruptDraftHeadingAsync(AroniaTestHost host, string entry, string changeset)
    {
        await Database.ExecuteAsync(host, TestDb.Either(
            "UPDATE aronia.drafts SET data = jsonb_set(data, '{heading}', $3::jsonb) WHERE changeset_id = $1::uuid AND entry_id = $2::uuid",
            "UPDATE drafts SET data = json_set(data, '$.heading', json($3)) WHERE changeset_id = $1 AND entry_id = $2"),
            Guid.Parse(changeset), Guid.Parse(entry), JsonValue.Create(new string('x', 200))!.ToJsonString());
    }

    private static async Task<string> CreateChangesetWithIdAsync(AroniaTestHost host, string title, Guid id) =>
        (await host.ExecuteAsync(new CreateChangeset { Title = title, Id = id })).Id.ToString();

    private static async Task<(string Move, string Replace, string Extended, string Replacement, DateTimeOffset Later)> CampaignAsync(AroniaTestHost host, int dueCount)
    {
        var root = await Routes.PageAsync(host, "home");
        var oldCampaign = await Routes.PageAsync(host, "campaign", root);
        var elsewhere = await Routes.PageAsync(host, "elsewhere", root);
        var extended = await Routes.PageAsync(host, "extended", root);
        var end = At(host, TimeSpan.FromHours(1));
        var later = At(host, TimeSpan.FromHours(2));
        (await SetUntilAsync(host, extended, end)).Expect(HttpStatusCode.OK);
        var move = await CreateChangesetWithIdAsync(host, "Move campaign away", Guid.Parse("00000000-0000-7000-8000-000000000001"));
        var replace = await CreateChangesetWithIdAsync(host, "New campaign and extend", Guid.Parse("00000000-0000-7000-8000-000000000002"));
        (await Routes.MoveAsync(host, oldCampaign, new JsonObject { ["parent"] = elsewhere, ["changeset"] = move })).Expect(HttpStatusCode.OK);
        var replacementBody = Entries.LandingPage("campaign", "New campaign", site: "main", parent: root);
        replacementBody["changeset"] = replace;
        var replacement = await Entries.CreateAsync(host, replacementBody);
        (await SetUntilAsync(host, extended, later, changeset: replace)).Expect(HttpStatusCode.OK);
        await MakeAuthorsDueAsync(host, dueCount, Parse(end));
        (await host.Authoring.PostJson($"changesets/{move}/schedule", new JsonObject { ["publishAt"] = end })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{replace}/schedule", new JsonObject { ["publishAt"] = end })).Expect(HttpStatusCode.OK);
        return (move, replace, extended, replacement, Parse(later));
    }

    [Theory]
    [InlineData(3)]
    [InlineData(501)]
    public async Task Campaign_case_keeps_the_extended_entry_live_while_the_address_moves(int dueCount)
    {
        await using var host = await Hosts.StartAsync();
        var (move, replace, extended, replacement, later) = await CampaignAsync(host, dueCount);

        host.Clock.Advance(TimeSpan.FromHours(1));
        await RunDueAsync(host);

        Assert.Equal("published", (string?)(await Cs.GetAsync(host, move))["state"]);
        Assert.Equal("published", (string?)(await Cs.GetAsync(host, replace))["state"]);
        Assert.True(await LiveAsync(host, extended));
        Assert.Equal(later, await StoredUntilAsync(host, extended));
        Assert.Equal(replacement, await Routes.EntryAtAsync(host, "/campaign"));
        Assert.Equal(0, await Database.CountEventsAsync(host, "entry.publishUntilFailed"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(501)]
    public async Task An_unexpected_error_in_the_extenders_joint_attempt_leaves_the_entry_live(int dueCount)
    {
        var faults = new FaultyStorage.Faults();
        await using var host = await FaultyHostAsync(faults);
        var root = await Routes.PageAsync(host, "home");
        var extended = await Routes.PageAsync(host, "extended", root);
        var end = At(host, TimeSpan.FromHours(1));
        var later = At(host, TimeSpan.FromHours(2));
        (await SetUntilAsync(host, extended, end)).Expect(HttpStatusCode.OK);
        var extend = await Cs.CreateAsync(host, "Extend");
        (await SetUntilAsync(host, extended, later, changeset: extend)).Expect(HttpStatusCode.OK);
        await MakeAuthorsDueAsync(host, dueCount, Parse(end));
        (await host.Authoring.PostJson($"changesets/{extend}/schedule", new JsonObject { ["publishAt"] = end })).Expect(HttpStatusCode.OK);

        faults.NextCommit = new InvalidOperationException("joint attempt failed");
        host.Clock.Advance(TimeSpan.FromHours(1));
        await RunDueAsync(host);

        Assert.Null(faults.NextCommit);
        Assert.Equal("published", (string?)(await Cs.GetAsync(host, extend))["state"]);
        Assert.True(await LiveAsync(host, extended));
        Assert.Equal(Parse(later), await StoredUntilAsync(host, extended));
        Assert.Equal(0, await Database.CountEventsAsync(host, "entry.publishUntilFailed"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_extender_in_backoff_still_holds_the_entry_until_its_retry(bool succeeds)
    {
        await using var host = await Hosts.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var extended = await Routes.PageAsync(host, "extended", root);
        var end = At(host, TimeSpan.FromHours(1));
        var retry = At(host, TimeSpan.FromHours(2));
        var later = At(host, TimeSpan.FromHours(3));
        (await SetUntilAsync(host, extended, end)).Expect(HttpStatusCode.OK);
        var extend = await Cs.CreateAsync(host, "Extend in backoff");
        (await Cs.PatchAsync(host, extended, extend, new JsonObject { ["heading"] = "Changed" })).Expect(HttpStatusCode.OK);
        (await SetUntilAsync(host, extended, later, changeset: extend)).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{extend}/schedule", new JsonObject { ["publishAt"] = end })).Expect(HttpStatusCode.OK);
        await Database.ExecuteAsync(host, "UPDATE aronia.changesets SET attempts = 1, retry_at = $1 WHERE id = $2", Parse(retry), Guid.Parse(extend));
        if (!succeeds)
        {
            await CorruptDraftHeadingAsync(host, extended, extend);
        }

        host.Clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(0, await RunDueAsync(host));
        Assert.True(await LiveAsync(host, extended));
        Assert.Equal("scheduled", (string?)(await Cs.GetAsync(host, extend))["state"]);

        host.Clock.Advance(TimeSpan.FromHours(1));
        await RunDueAsync(host);
        if (succeeds)
        {
            Assert.Equal("published", (string?)(await Cs.GetAsync(host, extend))["state"]);
            Assert.True(await LiveAsync(host, extended));
            Assert.Equal(Parse(later), await StoredUntilAsync(host, extended));
        }
        else
        {
            Assert.Equal("failed", (string?)(await Cs.GetAsync(host, extend))["state"]);
            Assert.False(await LiveAsync(host, extended));
            Assert.Null(await StoredUntilAsync(host, extended));
            Assert.Equal(0, await Database.CountEventsAsync(host, "entry.publishUntilFailed"));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_extender_due_before_the_end_in_backoff_past_it_still_holds_the_entry(bool succeeds)
    {
        var faults = new FaultyStorage.Faults();
        await using var host = await FaultyHostAsync(faults);
        var root = await Routes.PageAsync(host, "home");
        var extended = await Routes.PageAsync(host, "extended", root);
        var publishAt = At(host, TimeSpan.FromSeconds(3590));
        var end = At(host, TimeSpan.FromHours(1));
        var later = At(host, TimeSpan.FromHours(3));
        (await SetUntilAsync(host, extended, end)).Expect(HttpStatusCode.OK);
        var extend = await Cs.CreateAsync(host, "Extend before the end");
        (await Cs.PatchAsync(host, extended, extend, new JsonObject { ["heading"] = "Changed" })).Expect(HttpStatusCode.OK);
        (await SetUntilAsync(host, extended, later, changeset: extend)).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{extend}/schedule", new JsonObject { ["publishAt"] = publishAt })).Expect(HttpStatusCode.OK);

        faults.NextCommit = new InvalidOperationException("first attempt failed");
        host.Clock.Advance(TimeSpan.FromSeconds(3590));
        await RunDueAsync(host);
        Assert.Null(faults.NextCommit);
        Assert.Equal("scheduled", (string?)(await Cs.GetAsync(host, extend))["state"]);
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT attempts FROM aronia.changesets WHERE id = $1::uuid", Guid.Parse(extend)));
        if (!succeeds)
        {
            await CorruptDraftHeadingAsync(host, extended, extend);
        }

        host.Clock.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(0, await RunDueAsync(host));
        Assert.True(await LiveAsync(host, extended));
        Assert.Equal("scheduled", (string?)(await Cs.GetAsync(host, extend))["state"]);

        host.Clock.Advance(TimeSpan.FromSeconds(30));
        await RunDueAsync(host);
        if (succeeds)
        {
            Assert.Equal("published", (string?)(await Cs.GetAsync(host, extend))["state"]);
            Assert.True(await LiveAsync(host, extended));
            Assert.Equal(Parse(later), await StoredUntilAsync(host, extended));
        }
        else
        {
            Assert.Equal("failed", (string?)(await Cs.GetAsync(host, extend))["state"]);
            Assert.False(await LiveAsync(host, extended));
            Assert.Null(await StoredUntilAsync(host, extended));
            Assert.Equal(0, await Database.CountEventsAsync(host, "entry.publishUntilFailed"));
        }
    }

    [Fact]
    public async Task A_changeset_due_after_the_end_does_not_hold_the_entry()
    {
        await using var host = await Hosts.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var extended = await Routes.PageAsync(host, "extended", root);
        var end = At(host, TimeSpan.FromHours(1));
        var after = At(host, TimeSpan.FromHours(2));
        var later = At(host, TimeSpan.FromHours(3));
        (await SetUntilAsync(host, extended, end)).Expect(HttpStatusCode.OK);
        var cs = await Cs.CreateAsync(host, "After the end");
        (await SetUntilAsync(host, extended, later, changeset: cs)).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{cs}/schedule", new JsonObject { ["publishAt"] = after })).Expect(HttpStatusCode.OK);

        host.Clock.Advance(TimeSpan.FromHours(4));
        await RunDueAsync(host);

        Assert.Equal("published", (string?)(await Cs.GetAsync(host, cs))["state"]);
        Assert.False(await LiveAsync(host, extended));
        Assert.Null(await StoredUntilAsync(host, extended));
        Assert.Equal(0, await Database.CountEventsAsync(host, "entry.publishUntilFailed"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Several_extenders_keep_the_entry_live_when_one_fails(bool failingFirst)
    {
        await using var host = await Hosts.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var extended = await Routes.PageAsync(host, "extended", root);
        var failingPage = await Routes.PageAsync(host, "failing", root);
        var end = At(host, TimeSpan.FromHours(1));
        var goodEnd = At(host, TimeSpan.FromHours(2));
        var badEnd = At(host, TimeSpan.FromHours(3));
        (await SetUntilAsync(host, extended, end)).Expect(HttpStatusCode.OK);
        string bad, good;
        if (failingFirst)
        {
            bad = await Cs.CreateAsync(host, "Failing extend");
            good = await Cs.CreateAsync(host, "Good extend");
        }
        else
        {
            good = await Cs.CreateAsync(host, "Good extend");
            bad = await Cs.CreateAsync(host, "Failing extend");
        }
        (await Cs.PatchAsync(host, failingPage, bad, new JsonObject { ["heading"] = "Temporary" })).Expect(HttpStatusCode.OK);
        (await SetUntilAsync(host, extended, badEnd, changeset: bad)).Expect(HttpStatusCode.OK);
        (await SetUntilAsync(host, extended, goodEnd, changeset: good)).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{bad}/schedule", new JsonObject { ["publishAt"] = end })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{good}/schedule", new JsonObject { ["publishAt"] = end })).Expect(HttpStatusCode.OK);
        await CorruptDraftHeadingAsync(host, failingPage, bad);

        host.Clock.Advance(TimeSpan.FromHours(1));
        await RunDueAsync(host);

        Assert.Equal("failed", (string?)(await Cs.GetAsync(host, bad))["state"]);
        Assert.Equal("published", (string?)(await Cs.GetAsync(host, good))["state"]);
        Assert.True(await LiveAsync(host, extended));
        Assert.Equal(Parse(goodEnd), await StoredUntilAsync(host, extended));
        Assert.Equal(0, await Database.CountEventsAsync(host, "entry.publishUntilFailed"));
    }

    [Fact]
    public async Task Taking_down_a_refused_entry_in_a_batch_still_takes_the_unrelated_one_down()
    {
        await using var host = await Hosts.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var unrelated = await Routes.PageAsync(host, "unrelated", root);
        var (_, docsRoot) = await DocsAsync(host);
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Needed later"));
        var end = At(host, TimeSpan.FromHours(2));
        var scheduled = await Cs.CreateAsync(host, "Needs author later");
        var article = Entries.Article("needs", "Needs", author, parent: docsRoot);
        article["changeset"] = scheduled;
        var articleId = await Entries.CreateAsync(host, article);
        (await SetUntilAsync(host, articleId, At(host, TimeSpan.FromHours(1)), changeset: scheduled)).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{scheduled}/schedule", new JsonObject { ["publishAt"] = At(host, TimeSpan.FromMinutes(30)) })).Expect(HttpStatusCode.OK);
        await Database.ExecuteAsync(host, "UPDATE aronia.parts SET publish_until = $1 WHERE entry_id IN ($2::uuid, $3::uuid) AND locale = ''",
            Parse(end), Guid.Parse(author), Guid.Parse(unrelated));
        await Database.ExecuteAsync(host, "UPDATE aronia.changesets SET attempts = 1, retry_at = $1 WHERE id = $2", Parse(At(host, TimeSpan.FromHours(3))), Guid.Parse(scheduled));

        Assert.True(await LiveAsync(host, author, "docs", "en"), "author setup");
        Assert.Equal("scheduled", (string?)(await Cs.GetAsync(host, scheduled))["state"]);
        Assert.Single((await Cs.GetAsync(host, scheduled))["entries"]!.AsArray());
        host.Clock.Advance(TimeSpan.FromHours(2));
        await RunDueAsync(host);

        Assert.False(await LiveAsync(host, unrelated));
        Assert.True(await LiveAsync(host, author, "docs", "en"));
        Assert.NotNull(await StoredUntilAsync(host, author));
        Assert.Equal(1, await Database.CountEventsAsync(host, "entry.publishUntilFailed"));
        var failure = await Database.ScalarTextAsync(host, "SELECT publish_until_failure::text FROM aronia.parts WHERE entry_id = $1 AND locale = ''", Guid.Parse(author));
        Assert.Contains("breaksScheduled", failure ?? "", StringComparison.Ordinal);
        Assert.DoesNotContain("taken down", failure ?? "", StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_transient_error_in_the_guard_leaves_the_worker_to_try_again()
    {
        var faults = new FaultyStorage.Faults();
        await using var host = await FaultyHostAsync(faults);
        var (_, pages) = await Cs.PagesAsync(host, "a", "b");
        var first = await Cs.CreateAsync(host, "First");
        (await Cs.PatchAsync(host, pages[0], first, new JsonObject { ["heading"] = "First" })).Expect(HttpStatusCode.OK);
        var second = await Cs.CreateAsync(host, "Second");
        (await Cs.PatchAsync(host, pages[1], second, new JsonObject { ["heading"] = "Second" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{first}/schedule", new JsonObject { ["publishAt"] = At(host, TimeSpan.FromHours(1)) })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{second}/schedule", new JsonObject { ["publishAt"] = At(host, TimeSpan.FromHours(2)) })).Expect(HttpStatusCode.OK);
        var secondId = Guid.Parse(second);
        faults.OnContent = (method, args) =>
        {
            if (method == nameof(IContentStore.ListChangesetEntriesAsync) && args?[0] is Guid id && id == secondId)
            {
                faults.OnContent = null;
                return TestDb.TransientFailure();
            }
            return null;
        };

        host.Clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(0, await RunDueAsync(host));
        Assert.Equal("scheduled", (string?)(await Cs.GetAsync(host, first))["state"]);
        Assert.Equal(1, await RunDueAsync(host));
        Assert.Equal("published", (string?)(await Cs.GetAsync(host, first))["state"]);
    }

    [Fact]
    public async Task A_transient_error_in_the_guard_retries_a_persons_publish()
    {
        var faults = new FaultyStorage.Faults();
        await using var host = await FaultyHostAsync(faults);
        var root = await Routes.PageAsync(host, "home");
        var page = await Routes.PageAsync(host, "timed", root);
        var other = await Routes.PageAsync(host, "other", root);
        var scheduled = await Cs.CreateAsync(host, "Scheduled");
        (await Cs.PatchAsync(host, other, scheduled, new JsonObject { ["heading"] = "Later" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{scheduled}/schedule", new JsonObject { ["publishAt"] = At(host, TimeSpan.FromHours(2)) })).Expect(HttpStatusCode.OK);
        var scheduledId = Guid.Parse(scheduled);
        faults.OnContent = (method, args) =>
        {
            if (method == nameof(IContentStore.ListChangesetEntriesAsync) && args?[0] is Guid id && id == scheduledId)
            {
                faults.OnContent = null;
                return TestDb.TransientFailure();
            }
            return null;
        };
        var until = At(host, TimeSpan.FromHours(1));

        (await SetUntilAsync(host, page, until)).Expect(HttpStatusCode.OK);

        Assert.Null(faults.OnContent);
        Assert.Equal(Parse(until), await StoredUntilAsync(host, page));
        Assert.Equal("scheduled", (string?)(await Cs.GetAsync(host, scheduled))["state"]);
    }

    [Fact]
    public async Task An_unexpected_error_before_taking_a_row_down_ends_the_run_and_the_worker_waits_for_its_next_tick()
    {
        var faults = new FaultyStorage.Faults();
        var logs = new CapturingLoggerProvider();
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
        {
            cms.AddSite<MainSite>().AddSite<DocsSite>();
            cms.Services.AddSingleton<IStorage>(sp => new FaultyStorage(TestDb.StorageOf(sp), faults));
            cms.Services.AddSingleton<ILoggerProvider>(logs);
        }, configuration: new Dictionary<string, string?>
        {
            ["Aronia:Roles"] = "web,worker",
            ["Aronia:Worker:ScheduledPublishingInterval"] = "00:00:05",
        });
        var page = await Routes.PageAsync(host, "timed");
        var until = At(host, TimeSpan.FromHours(1));
        (await SetUntilAsync(host, page, until)).Expect(HttpStatusCode.OK);
        faults.OnContent = (method, args) =>
        {
            if (method == nameof(IContentStore.AcquirePublishLockAsync))
            {
                faults.OnContent = null;
                return new InvalidOperationException("lock failed");
            }
            return null;
        };

        host.Clock.Advance(TimeSpan.FromHours(1));
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!logs.Entries.Any(IsRunFailure))
        {
            Assert.True(DateTime.UtcNow < deadline, "The worker didn't log the failed run.");
            await Task.Delay(20, Ct);
        }
        Assert.True(await LiveAsync(host, page));
        await Task.Delay(150, Ct);
        Assert.Single(logs.Entries, IsRunFailure);
        Assert.True(await LiveAsync(host, page));

        host.Clock.Advance(TimeSpan.FromSeconds(5));
        deadline = DateTime.UtcNow.AddSeconds(15);
        while (await LiveAsync(host, page))
        {
            Assert.True(DateTime.UtcNow < deadline, "The worker didn't take the entry down on its next tick.");
            host.Clock.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(20, Ct);
        }

        static bool IsRunFailure((LogLevel Level, string Category, string Message) entry) =>
            entry.Message.Contains("scheduled-publishing loop failed", StringComparison.Ordinal);
    }

}
