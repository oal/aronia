using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.AspNetCore;
using Aronia.Identity;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Operations.Changesets;
using Aronia.Operations.Tokens;
using Aronia.Testing;
using Aronia.TestStorage;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>
/// <c>changesets.updateScheduled</c> (issue 828, part 2): a scheduled changeset takes in differing shared drafts of
/// its entries (shared changed fields win, only the changeset's drafted parts by default or named locales), is
/// validated as scheduling validates it and is scheduled again for the same time, in one transaction; where approval
/// is required it goes to review instead.
/// </summary>
public sealed class UpdateScheduledTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string At(AroniaTestHost host, TimeSpan after) => host.Clock.GetUtcNow().Add(after).ToString("O");

    private static void AssertSameTime(string? expected, string? actual) =>
        Assert.Equal(DateTimeOffset.Parse(expected!, System.Globalization.CultureInfo.InvariantCulture),
            DateTimeOffset.Parse(actual!, System.Globalization.CultureInfo.InvariantCulture));

    private static Task<Reply> UpdateAsync(AroniaTestHost host, string changeset, params string[] entries) =>
        UpdateWithAsync(host, changeset, null, entries);

    private static Task<Reply> UpdateLocalesAsync(AroniaTestHost host, string changeset, string[] locales, params string[] entries) =>
        UpdateWithAsync(host, changeset, locales, entries);

    private static Task<Reply> UpdateWithAsync(AroniaTestHost host, string changeset, string[]? locales, params string[] entries)
    {
        if (entries.Length == 0 && locales is null)
        {
            return host.Authoring.PostJson($"changesets/{changeset}/update-scheduled");
        }
        var body = new JsonObject();
        if (entries.Length > 0)
        {
            body["entries"] = new JsonArray([.. entries.Select(e => (JsonNode)e)]);
        }
        if (locales is not null)
        {
            body["locales"] = new JsonArray([.. locales.Select(l => (JsonNode)l)]);
        }
        return host.Authoring.PostJson($"changesets/{changeset}/update-scheduled", body);
    }

    private static async Task<string> ScheduledAsync(AroniaTestHost host, string entry, JsonObject set, TimeSpan at)
    {
        var changeset = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, entry, changeset, set)).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = At(host, at) })).Expect(HttpStatusCode.OK);
        return changeset;
    }

    private static async Task<string> PublishedArticleAsync(AroniaTestHost host)
    {
        var (author, root) = await Entries.DocsRootAsync(host);
        (await host.Authoring.PostJson($"entries/{root}/locales", new JsonObject
        {
            ["locale"] = "nb", ["from"] = "en", ["fields"] = new JsonObject { ["heading"] = "Hjem", ["slug"] = "hjem" },
        })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{root}/publish", new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("article", "Article", author, parent: root));
        (await host.Authoring.PostJson($"entries/{article}/locales", new JsonObject
        {
            ["locale"] = "nb", ["from"] = "en", ["fields"] = new JsonObject { ["heading"] = "Norsk", ["slug"] = "norsk" },
        })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{article}/publish", new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
        return article;
    }

    private static async Task<long> EventsAsync(AroniaTestHost host) =>
        await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events WHERE type <> 'operation.refused'");

    private static async Task<string?> PublishedFieldAsync(AroniaTestHost host, string path, string field)
    {
        var reply = await host.Query.GetJson("sites/main/resolve?path=" + path);
        return reply.Status == HttpStatusCode.OK ? (string?)reply.Json["entry"]!["fields"]![field] : null;
    }

    [Fact]
    public async Task The_typo_case_keeps_the_time_and_publishes_the_new_text()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a");
        var page = pages[0];
        var changeset = await ScheduledAsync(host, page, new JsonObject { ["heading"] = "Campaign" }, TimeSpan.FromHours(1));
        var scheduledAt = (string?)(await Cs.GetAsync(host, changeset))["publishAt"];
        (await Cs.PatchAsync(host, page, null, new JsonObject { ["summary"] = "Typo fixed" })).Expect(HttpStatusCode.OK);
        var before = await EventsAsync(host);

        var result = (await UpdateAsync(host, changeset)).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)result["updated"]!);
        Assert.False((bool)result["approvalRequired"]!);
        Assert.Equal(scheduledAt, (string?)result["changeset"]!["publishAt"]);
        Assert.Equal(DateTimeOffset.Parse(scheduledAt!, System.Globalization.CultureInfo.InvariantCulture), (DateTimeOffset)result["publishAt"]!);
        Assert.Equal("scheduled", (string?)result["changeset"]!["state"]);
        Assert.Equal("Typo fixed", (string?)(await Cs.EntryAsync(host, page, changeset))["fields"]!["summary"]);
        Assert.Equal("Campaign", (string?)(await Cs.EntryAsync(host, page, changeset))["fields"]!["heading"]);
        // The shared draft left; the shared view is back to what is published.
        Assert.Null((await Cs.EntryAsync(host, page))["fields"]!["summary"]);
        var events = await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events WHERE changeset_id = $1 AND type = 'changeset.unscheduled'", Guid.Parse(changeset));
        Assert.Equal(0, events);
        Assert.Equal(2, await Database.CountEventsAsync(host, "changeset.scheduled"));
        Assert.True(await EventsAsync(host) > before);

        host.Clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(1, await host.Services.GetRequiredService<DueWorkPublisher>().RunDueAsync(Ct));
        Assert.Equal("Typo fixed", await PublishedFieldAsync(host, "/a", "summary"));
        Assert.Equal("Campaign", await PublishedFieldAsync(host, "/a", "heading"));
    }

    [Fact]
    public async Task Several_entries_and_languages_enter_together_and_a_named_entry_alone()
    {
        await using var host = await Hosts.StartAsync();
        var (author, docsRoot) = await Entries.DocsRootAsync(host);
        (await host.Authoring.PostJson($"entries/{docsRoot}/locales", new JsonObject
        {
            ["locale"] = "nb", ["from"] = "en", ["fields"] = new JsonObject { ["heading"] = "Hjem", ["slug"] = "hjem" },
        })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{docsRoot}/publish", new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
        var articles = new[]
        {
            await Entries.CreateAndPublishAsync(host, Entries.Article("one", "One", author, parent: docsRoot)),
            await Entries.CreateAndPublishAsync(host, Entries.Article("two", "Two", author, parent: docsRoot)),
        };
        for (var i = 0; i < articles.Length; i++)
        {
            var article = articles[i];
            (await host.Authoring.PostJson($"entries/{article}/locales", new JsonObject { ["locale"] = "nb", ["fields"] = new JsonObject { ["heading"] = "Norsk", ["slug"] = "norsk-" + i } }))
                .Expect(HttpStatusCode.Created);
            (await host.Authoring.PostJson($"entries/{article}/publish")).Expect(HttpStatusCode.OK);
        }
        var changeset = await Cs.CreateAsync(host, "Several");
        foreach (var article in articles)
        {
            (await Cs.PatchAsync(host, article, changeset, new JsonObject { ["heading"] = "Campaign" }, "en")).Expect(HttpStatusCode.OK);
        }
        (await host.Authoring.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = At(host, TimeSpan.FromHours(1)) })).Expect(HttpStatusCode.OK);
        // Newer shared drafts in two entries and two languages.
        foreach (var article in articles)
        {
            (await Cs.PatchAsync(host, article, null, new JsonObject { ["summary"] = "Shared en" }, "en")).Expect(HttpStatusCode.OK);
            (await Cs.PatchAsync(host, article, null, new JsonObject { ["summary"] = "Shared nb" }, "nb")).Expect(HttpStatusCode.OK);
        }

        var partial = (await UpdateAsync(host, changeset, articles[0])).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)partial["updated"]!);
        Assert.Equal("Shared en", (string?)(await Cs.EntryAsync(host, articles[0], changeset, "en"))["fields"]!["summary"]);
        // The changeset has no nb draft, so the shared nb draft is left out with a warning.
        Assert.Null((await Cs.EntryAsync(host, articles[0], changeset, "nb"))["fields"]!["summary"]);
        var leftOut = Assert.Single(partial["warnings"]!.AsArray(), w => (string?)w!["code"] == "localeLeftOut")!;
        Assert.Contains(articles[0], (string?)leftOut["message"], StringComparison.Ordinal);
        Assert.Contains("nb", (string?)leftOut["message"], StringComparison.Ordinal);
        // The other entry keeps what the changeset had and its shared draft remains.
        Assert.Null((await Cs.EntryAsync(host, articles[1], changeset, "en"))["fields"]!["summary"]);
        Assert.Equal("Shared en", (string?)(await Cs.EntryAsync(host, articles[1], null, "en"))["fields"]!["summary"]);
        Assert.Equal("Shared nb", (string?)(await Cs.EntryAsync(host, articles[1], null, "nb"))["fields"]!["summary"]);

        // Naming nb takes in the language the changeset didn't have yet.
        var withNb = (await UpdateLocalesAsync(host, changeset, ["nb"], articles[0])).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)withNb["updated"]!);
        Assert.Equal("Shared nb", (string?)(await Cs.EntryAsync(host, articles[0], changeset, "nb"))["fields"]!["summary"]);
        Assert.Equal(0, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.drafts WHERE entry_id = $1 AND changeset_id IS NULL", Guid.Parse(articles[0])));

        var rest = (await UpdateLocalesAsync(host, changeset, ["en", "nb"], articles[1])).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)rest["updated"]!);
        foreach (var article in articles)
        {
            Assert.Equal("Shared en", (string?)(await Cs.EntryAsync(host, article, changeset, "en"))["fields"]!["summary"]);
            Assert.Equal("Shared nb", (string?)(await Cs.EntryAsync(host, article, changeset, "nb"))["fields"]!["summary"]);
            Assert.Equal(0, await Database.ScalarAsync(host,
                "SELECT count(*) FROM aronia.drafts WHERE entry_id = $1 AND changeset_id IS NULL", Guid.Parse(article)));
        }
        // The other changes of the changeset stay: a recorded unpublish is still there.
        var third = await Entries.CreateAndPublishAsync(host, Entries.Article("three", "Three", author, parent: docsRoot));
        var mixedPage = await Entries.CreateAndPublishAsync(host, Entries.Article("mixed", "Mixed", author, parent: docsRoot));
        var mixed = await Cs.CreateAsync(host, "Mixed");
        (await Cs.PatchAsync(host, mixedPage, mixed, new JsonObject { ["heading"] = "Mixed heading" }, "en")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{third}/unpublish", new JsonObject { ["changeset"] = mixed })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{mixed}/schedule", new JsonObject { ["publishAt"] = At(host, TimeSpan.FromHours(2)) })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, mixedPage, null, new JsonObject { ["summary"] = "Again" }, "en")).Expect(HttpStatusCode.OK);
        var updated = (await UpdateAsync(host, mixed)).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)updated["updated"]!);
        var entry = (await Cs.GetAsync(host, mixed))["entries"]!.AsArray().Single(e => (string?)e!["id"] == third)!;
        Assert.Contains(entry["changes"]!.AsArray(), c => (string?)c!["kind"] == "unpublish");
    }

    [Fact]
    public async Task Nothing_different_says_so_and_changes_nothing()
    {
        await using var host = await Hosts.StartAsync();
        var (root, pages) = await Cs.PagesAsync(host, "a");
        var changeset = await ScheduledAsync(host, pages[0], new JsonObject { ["heading"] = "Campaign" }, TimeSpan.FromHours(1));
        var version = (long)(await Cs.GetAsync(host, changeset))["version"]!;
        var events = await EventsAsync(host);

        var result = (await UpdateAsync(host, changeset)).Expect(HttpStatusCode.OK).Json;
        Assert.False((bool)result["updated"]!);
        Assert.False((bool)result["approvalRequired"]!);
        var warning = result["warnings"]!.AsArray().Single()!;
        Assert.Equal("nothingToTake", (string?)warning["code"]);
        Assert.Equal("No shared draft has changes to take in.", (string?)warning["message"]);
        Assert.Equal("scheduled", (string?)result["changeset"]!["state"]);
        Assert.Equal(version, (long)(await Cs.GetAsync(host, changeset))["version"]!);
        Assert.Equal(events, await EventsAsync(host));

        // A correction put back to the published text leaves the changeset's own change and takes nothing in.
        var putBackPage = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("putback", "Heading putback", site: "main", parent: root));
        var putBack = await ScheduledAsync(host, putBackPage, new JsonObject { ["heading"] = "Withdrawn" }, TimeSpan.FromHours(1));
        (await SharedPatchAsync(host, putBackPage, new JsonObject { ["heading"] = "Heading putback" })).Expect(HttpStatusCode.OK);
        var unchanged = (await UpdateAsync(host, putBack)).Expect(HttpStatusCode.OK).Json;
        Assert.False((bool)unchanged["updated"]!);
        Assert.Contains(unchanged["warnings"]!.AsArray(), w => (string?)w!["code"] == "nothingToTake"
            && (string?)w["message"] == "No shared draft has changes to take in.");
        Assert.Equal("Withdrawn", (string?)(await Cs.EntryAsync(host, putBackPage, putBack))["fields"]!["heading"]);
    }

    [Fact]
    public async Task Shared_draft_wins_names_taken_and_replaced_fields_and_checkpoints_the_replaced_draft()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a");
        var page = pages[0];
        var bucket = TimeSpan.FromMinutes(10).Ticks;
        host.Clock.Advance(TimeSpan.FromTicks(bucket - host.Clock.GetUtcNow().UtcTicks % bucket));
        var changeset = await ScheduledAsync(host, page, new JsonObject { ["heading"] = "Campagin", ["summary"] = "Scheduled summary" }, TimeSpan.FromHours(1));
        (await SharedPatchAsync(host, page, new JsonObject { ["heading"] = "Campaign", ["tagline"] = "Shared tagline" })).Expect(HttpStatusCode.OK);

        var dry = (await host.Authoring.PostJson($"changesets/{changeset}/update-scheduled?dryRun=true")).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)dry["updated"]!);
        Assert.Equal("Campagin", (string?)(await Cs.EntryAsync(host, page, changeset))["fields"]!["heading"]);
        var dryTaken = dry["taken"]!.AsArray().Single()!;
        Assert.Equal(page, (string?)dryTaken["entry"]);
        Assert.Null(dryTaken["locale"]);
        Assert.Equal(new[] { "heading", "tagline" }, dryTaken["fields"]!.AsArray().Select(f => f!.GetValue<string>()).ToArray());
        Assert.Equal(new[] { "heading" }, dryTaken["replaced"]!.AsArray().Select(f => f!.GetValue<string>()).ToArray());

        var result = (await UpdateAsync(host, changeset)).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)result["updated"]!);
        Assert.Equal(dry["taken"]!.ToJsonString(), result["taken"]!.ToJsonString());
        var fields = (await Cs.EntryAsync(host, page, changeset))["fields"]!;
        Assert.Equal("Campaign", (string?)fields["heading"]);
        Assert.Equal("Scheduled summary", (string?)fields["summary"]);
        Assert.Equal("Shared tagline", (string?)fields["tagline"]);
        Assert.Equal("Heading a", (string?)(await Cs.EntryAsync(host, page))["fields"]!["heading"]);

        // A shared value that replaced the changeset's own draft makes a checkpoint at once, in the same autosave bucket.
        var checkpointId = await Database.ScalarTextAsync(host, TestDb.Either(
            "SELECT id::text FROM aronia.versions WHERE entry_id = $1::uuid AND locale = '' AND changeset_id = $2::uuid AND kind = 'checkpoint' AND reason = 'autosave' ORDER BY number DESC LIMIT 1",
            "SELECT id FROM versions WHERE entry_id = $1 AND locale = '' AND changeset_id = $2 AND kind = 'checkpoint' AND reason = 'autosave' ORDER BY number DESC LIMIT 1"),
            Guid.Parse(page), Guid.Parse(changeset));
        Assert.NotNull(checkpointId);
        var saved = JsonNode.Parse((await Database.ScalarTextAsync(host, TestDb.Either(
            "SELECT data::text FROM aronia.versions WHERE id = $1::uuid",
            "SELECT data FROM versions WHERE id = $1"), Guid.Parse(checkpointId!)))!)!;
        Assert.Equal("Campagin", (string?)saved["heading"]);
        Assert.Equal("Scheduled summary", (string?)saved["summary"]);
    }

    [Fact]
    public async Task A_conflict_marker_refuses_with_current_and_yours_without_showing_values()
    {
        await using var host = await Hosts.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "author", ["fields"] = new JsonObject { ["name"] = "Kari", ["email"] = "base@example.com" },
        });
        var changeset = await ScheduledAsync(host, author, new JsonObject { ["email"] = "secret-mine@example.com" }, TimeSpan.FromHours(1));
        (await SharedPatchAsync(host, author, new JsonObject { ["email"] = "secret-shared@example.com" })).Expect(HttpStatusCode.OK);
        const string Marker = """[{"field":"email","theirs":"secret-shared@example.com","mine":"secret-mine@example.com"}]""";
        await Database.ExecuteAsync(host, TestDb.Either(
            "UPDATE aronia.drafts SET conflicts = $1::jsonb WHERE entry_id = $2::uuid AND locale = '' AND changeset_id = $3::uuid",
            "UPDATE drafts SET conflicts = $1 WHERE entry_id = $2 AND locale = '' AND changeset_id = $3"),
            Marker, Guid.Parse(author), Guid.Parse(changeset));

        var withholding = Actor.LocalDeveloper("test") with { WithholdsPersonalData = true };
        var exception = await Assert.ThrowsAsync<Aronia.Problems.ProblemException>(() =>
            host.Executor.ExecuteAsync(new UpdateScheduledChangeset { Changeset = Guid.Parse(changeset) }, new ExecutionOptions(withholding), Ct));
        var json = System.Text.Json.JsonSerializer.Serialize(exception.Problem, Aronia.Json.AroniaJsonContext.Default.Problem);
        Assert.DoesNotContain("secret-mine@example.com", json, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-shared@example.com", json, StringComparison.Ordinal);
        var field = exception.Problem.Extensions!["fields"]!.AsArray().Single()!.AsObject();
        Assert.True(field.ContainsKey("current"));
        Assert.True(field.ContainsKey("yours"));
        Assert.False(field.ContainsKey("shared"));
        Assert.False(field.ContainsKey("changeset"));
        Assert.Null(field["current"]);
        Assert.Null(field["yours"]);

        var created = (await host.Authoring.PostJson("tokens", new JsonObject
        {
            ["name"] = "Readerless", ["scopes"] = new JsonArray("content:write", "content:publish"),
        })).Expect(HttpStatusCode.Created).Json;
        using var readerless = host.CreateAuthoringClient((string)created["secret"]!);
        var reply = await readerless.PostJson($"changesets/{changeset}/update-scheduled");
        Assert.Equal(HttpStatusCode.Conflict, reply.Status);
        var text = reply.Body?.ToJsonString() ?? "";
        Assert.DoesNotContain("secret-mine@example.com", text, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-shared@example.com", text, StringComparison.Ordinal);
        var replyField = reply.Json["fields"]!.AsArray().Single()!.AsObject();
        Assert.True(replyField.ContainsKey("current"));
        Assert.True(replyField.ContainsKey("yours"));
        Assert.Null(replyField["current"]);
        Assert.Null(replyField["yours"]);
    }

    [Fact]
    public async Task A_conflict_only_shared_draft_that_differs_in_no_field_still_refuses()
    {
        await using var host = await Hosts.StartAsync();
        var (_, page) = await Entries.DocsRootAsync(host);
        var first = await Cs.CreateAsync(host, "First");
        var second = await Cs.CreateAsync(host, "Second");

        // The shared draft and the first changeset change the same field; moving the changeset's draft out leaves
        // a conflict marker in the shared draft.
        (await SharedPatchAsync(host, page, new JsonObject { ["heading"] = "A" })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, page, first, new JsonObject { ["heading"] = "B" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{first}/entries/{page}/remove", new JsonObject { ["move"] = true })).Expect(HttpStatusCode.OK);

        // Publishing the second changeset's heading A makes the shared draft's heading equal the view again while
        // leaving its conflict marker.
        (await Cs.PatchAsync(host, page, second, new JsonObject { ["heading"] = "A" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{second}/publish")).Expect(HttpStatusCode.OK);

        // The first changeset still touches the entry through its invariant draft, and is scheduled.
        (await Cs.PatchAsync(host, page, first, new JsonObject { ["publishedOn"] = "2027-03-02" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{first}/schedule", new JsonObject { ["publishAt"] = At(host, TimeSpan.FromHours(1)) })).Expect(HttpStatusCode.OK);

        var problem = (await UpdateWithAsync(host, first, ["en"])).Problem(HttpStatusCode.Conflict, "conflict", "fieldConflict");
        Assert.Contains(page, (string?)problem["detail"], StringComparison.Ordinal);
        Assert.Contains("heading", (string?)problem["detail"], StringComparison.Ordinal);
        Assert.Contains("shared draft has an unresolved conflict", (string?)problem["detail"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_older_shared_draft_that_differs_is_taken_in_too()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a");
        var page = pages[0];
        (await SharedPatchAsync(host, page, new JsonObject { ["heading"] = "Shared first" })).Expect(HttpStatusCode.OK);
        host.Clock.Advance(TimeSpan.FromMinutes(5));
        var changeset = await ScheduledAsync(host, page, new JsonObject { ["heading"] = "Scheduled" }, TimeSpan.FromHours(1));
        var result = (await UpdateAsync(host, changeset)).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)result["updated"]!);
        Assert.Equal("Shared first", (string?)(await Cs.EntryAsync(host, page, changeset))["fields"]!["heading"]);
        Assert.Equal(new[] { "heading" }, result["taken"]!.AsArray().Single()!["fields"]!.AsArray().Select(f => f!.GetValue<string>()).ToArray());
    }

    [Fact]
    public async Task A_refusal_while_taking_in_or_validating_leaves_the_scheduled_changeset_and_events_as_they_were()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a");
        var page = pages[0];

        // The shared draft clears a required field only after the merge: validation refuses it at the scheduled time.
        var changeset = await ScheduledAsync(host, page, new JsonObject { ["summary"] = "Campaign summary" }, TimeSpan.FromHours(1));
        (await Cs.PatchAsync(host, page, null, new JsonObject { ["heading"] = (string?)null })).Expect(HttpStatusCode.OK);
        var events = await EventsAsync(host);
        var detail = (await UpdateAsync(host, changeset)).Problem(HttpStatusCode.UnprocessableEntity, "validation", "requiredMissing");
        Assert.Contains("heading", detail.ToJsonString(), StringComparison.Ordinal);
        Assert.Equal("scheduled", (string?)(await Cs.GetAsync(host, changeset))["state"]);
        Assert.Equal("Heading a", (string?)(await Cs.EntryAsync(host, page, changeset))["fields"]!["heading"]);
        Assert.Null((await Cs.EntryAsync(host, page))["fields"]!["heading"]);
        Assert.Equal(events, await EventsAsync(host));
    }

    private static async Task<(string First, string Later, string Author)> DependentScheduledAsync(AroniaTestHost host)
    {
        var author = await Entries.CreateAsync(host, Entries.Author("Ola"));
        var first = await Cs.CreateAsync(host, "Publish the author");
        (await host.Authoring.PostJson($"changesets/{first}/entries", new JsonObject { ["entry"] = author, ["move"] = true })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{first}/schedule", new JsonObject { ["publishAt"] = At(host, TimeSpan.FromHours(1)) })).Expect(HttpStatusCode.OK);
        var (_, docsRoot) = await Entries.DocsRootAsync(host);
        var later = await Cs.CreateAsync(host, "The author's article");
        var article = Entries.Article("ola-article", "Article", author, parent: docsRoot);
        article["changeset"] = later;
        (await host.Authoring.PostJson("entries", article)).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"changesets/{later}/schedule", new JsonObject { ["publishAt"] = At(host, TimeSpan.FromHours(2)) })).Expect(HttpStatusCode.OK);
        return (first, later, author);
    }

    private static Task<Reply> SharedPatchAsync(AroniaTestHost host, string entry, JsonObject set) =>
        host.Authoring.PatchJson($"entries/{entry}", new JsonObject { ["set"] = set });

    [Fact]
    public async Task A_later_scheduled_changeset_that_depends_on_this_one_does_not_block_an_update_that_stays_scheduled()
    {
        await using var host = await Hosts.StartAsync();
        var (first, later, author) = await DependentScheduledAsync(host);
        (await SharedPatchAsync(host, author, new JsonObject { ["email"] = "ola@example.com" })).Expect(HttpStatusCode.OK);

        var result = (await UpdateAsync(host, first)).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)result["updated"]!);
        Assert.Equal("scheduled", (string?)result["changeset"]!["state"]);
        Assert.Equal("ola@example.com", (string?)(await Cs.EntryAsync(host, author, first))["fields"]!["email"]);
        var scheduled = await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events WHERE changeset_id = $1 AND type = 'changeset.scheduled'", Guid.Parse(first));
        Assert.Equal(2, scheduled);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events WHERE changeset_id = $1 AND type = 'changeset.unscheduled'", Guid.Parse(first)));
        Assert.Equal("scheduled", (string?)(await Cs.GetAsync(host, later))["state"]);

        host.Clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(1, await host.Services.GetRequiredService<DueWorkPublisher>().RunDueAsync(Ct));
        Assert.Equal("published", (string?)(await Cs.GetAsync(host, first))["state"]);
        host.Clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(1, await host.Services.GetRequiredService<DueWorkPublisher>().RunDueAsync(Ct));
        Assert.Equal("published", (string?)(await Cs.GetAsync(host, later))["state"]);
    }

    [Fact]
    public async Task Where_approval_is_required_a_later_dependent_changeset_blocks_the_update_with_a_reason_about_approval()
    {
        await using var setup = await Hosts.StartAsync();
        var (first, later, author) = await DependentScheduledAsync(setup);
        await using var host = await setup.RestartAsync(new Dictionary<string, string?> { ["Aronia:Approvals:Required"] = "true" });
        (await SharedPatchAsync(host, author, new JsonObject { ["email"] = "ola@example.com" })).Expect(HttpStatusCode.OK);
        var events = await EventsAsync(host);

        var broken = (await UpdateAsync(host, first)).Problem(HttpStatusCode.UnprocessableEntity, "validation", "breaksScheduled");
        Assert.Equal(later, (string?)broken["changeset"]!["id"]);
        Assert.Contains("needs approval first", (string?)broken["detail"], StringComparison.Ordinal);
        Assert.Contains(later, (string?)broken["detail"], StringComparison.OrdinalIgnoreCase);
        Assert.Equal("scheduled", (string?)(await Cs.GetAsync(host, first))["state"]);
        Assert.Equal("scheduled", (string?)(await Cs.GetAsync(host, later))["state"]);
        Assert.Equal(events, await EventsAsync(host));
    }

    [Fact]
    public async Task New_content_that_breaks_a_later_scheduled_changeset_is_refused_naming_it()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a");
        var page = pages[0];
        var first = await Cs.CreateAsync(host, "First");
        (await Cs.PatchAsync(host, page, first, new JsonObject { ["summary"] = "First summary" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{first}/schedule", new JsonObject { ["publishAt"] = At(host, TimeSpan.FromHours(1)) })).Expect(HttpStatusCode.OK);
        var later = await Cs.CreateAsync(host, "Later");
        (await Cs.PatchAsync(host, page, later, new JsonObject { ["heading"] = "Later heading" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{later}/schedule", new JsonObject { ["publishAt"] = At(host, TimeSpan.FromHours(2)) })).Expect(HttpStatusCode.OK);
        (await SharedPatchAsync(host, page, new JsonObject { ["heading"] = "Shared heading" })).Expect(HttpStatusCode.OK);
        var events = await EventsAsync(host);

        var broken = (await UpdateAsync(host, first)).Problem(HttpStatusCode.UnprocessableEntity, "validation", "breaksScheduled");
        Assert.Equal(later, (string?)broken["changeset"]!["id"]);
        Assert.Equal("scheduled", (string?)(await Cs.GetAsync(host, first))["state"]);
        Assert.Equal("scheduled", (string?)(await Cs.GetAsync(host, later))["state"]);
        Assert.Equal("First summary", (string?)(await Cs.EntryAsync(host, page, first))["fields"]!["summary"]);
        Assert.Equal(events, await EventsAsync(host));
    }

    [Fact]
    public async Task A_part_the_changeset_unpublishes_is_skipped_with_a_warning_and_named_refuses()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a");
        var page = pages[0];
        var changeset = await Cs.CreateAsync(host, "Take down");
        (await host.Authoring.PostJson($"entries/{page}/unpublish", new JsonObject { ["changeset"] = changeset })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = At(host, TimeSpan.FromHours(1)) })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, page, null, new JsonObject { ["summary"] = "Newer" })).Expect(HttpStatusCode.OK);
        var events = await EventsAsync(host);
        var version = (long)(await Cs.GetAsync(host, changeset))["version"]!;

        // Without entries, the old shared draft is skipped and named in a warning.
        var skipped = (await UpdateAsync(host, changeset)).Expect(HttpStatusCode.OK).Json;
        Assert.False((bool)skipped["updated"]!);
        var warning = skipped["warnings"]!.AsArray().Single(w => (string?)w!["code"] == "takenDownLeftOut")!;
        Assert.Contains(page, (string?)warning["message"], StringComparison.Ordinal);
        Assert.Contains("invariant", (string?)warning["message"], StringComparison.Ordinal);
        Assert.Equal("scheduled", (string?)(await Cs.GetAsync(host, changeset))["state"]);
        Assert.Equal(version, (long)(await Cs.GetAsync(host, changeset))["version"]!);
        Assert.Equal("Newer", (string?)(await Cs.EntryAsync(host, page))["fields"]!["summary"]);
        Assert.Equal(events, await EventsAsync(host));

        // Naming the entry refuses, and names it.
        var problem = (await UpdateAsync(host, changeset, page)).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        Assert.Contains(page, (string?)problem["detail"], StringComparison.Ordinal);
        Assert.Equal("scheduled", (string?)(await Cs.GetAsync(host, changeset))["state"]);
        Assert.Equal("Newer", (string?)(await Cs.EntryAsync(host, page))["fields"]!["summary"]);
    }

    [Fact]
    public async Task A_taken_down_shared_only_entry_is_skipped_unasked_and_refused_when_locales_names_it()
    {
        await using var host = await Hosts.StartAsync();
        var noteId = (string)(await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "note", ["locale"] = "en", ["target"] = "shared",
            ["fields"] = new JsonObject { ["heading"] = "Shared only" },
        })).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
        var changeset = await Cs.CreateAsync(host, "Delete a shared-only note");
        (await host.Authoring.PostJson($"entries/{noteId}/delete", new JsonObject { ["changeset"] = changeset })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = At(host, TimeSpan.FromHours(1)) })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PatchJson($"entries/{noteId}", new JsonObject
        {
            ["target"] = "shared", ["locale"] = "en", ["set"] = new JsonObject { ["heading"] = "Edited" },
        })).Expect(HttpStatusCode.OK);

        // Without locales or entries the taken-down entry's shared draft is skipped with a warning.
        var skipped = (await UpdateAsync(host, changeset)).Expect(HttpStatusCode.OK).Json;
        Assert.False((bool)skipped["updated"]!);
        Assert.Contains(skipped["warnings"]!.AsArray(), w => (string?)w!["code"] == "takenDownLeftOut");

        // Naming its part in locales asks for it, so it refuses even without entries.
        var refused = (await UpdateLocalesAsync(host, changeset, ["en", "nb"])).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        Assert.Contains(noteId, (string?)refused["detail"], StringComparison.Ordinal);
        Assert.Contains("takes the entry", (string?)refused["detail"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Open_failed_published_and_passed_time_changesets_are_refused_with_the_reasons_scheduling_gives()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a");
        var page = pages[0];

        var open = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, page, open, new JsonObject { ["heading"] = "Open" })).Expect(HttpStatusCode.OK);
        var openProblem = (await UpdateAsync(host, open)).Problem(HttpStatusCode.Conflict, "conflict", "changesetNotOpen");
        Assert.Equal("changesets.schedule", SchedulingFix(openProblem));

        var failed = await ScheduledAsync(host, page, new JsonObject { ["heading"] = "Failed" }, TimeSpan.FromHours(1));
        await Database.ExecuteAsync(host, "UPDATE aronia.drafts SET data = jsonb_set(data, '{heading}', to_jsonb(repeat('x', 100))) WHERE changeset_id = $1",
            Guid.Parse(failed));
        host.Clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(1, await host.Services.GetRequiredService<DueWorkPublisher>().RunDueAsync(Ct));
        var failedView = await Cs.GetAsync(host, failed);
        Assert.Equal("failed", (string?)failedView["state"]);
        Assert.NotNull(failedView["publishAt"]);
        Assert.Null(failedView["wantedPublishAt"]);
        (await UpdateAsync(host, failed)).Problem(HttpStatusCode.Conflict, "conflict", "changesetNotOpen");

        var published = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, page, published, new JsonObject { ["heading"] = "Published" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{published}/publish")).Expect(HttpStatusCode.OK);
        (await UpdateAsync(host, published)).Problem(HttpStatusCode.Conflict, "conflict", "changesetNotOpen");

        // A scheduled time that has passed before the worker runs is refused as scheduling a passed time is.
        var passed = await ScheduledAsync(host, page, new JsonObject { ["heading"] = "Passed" }, TimeSpan.FromHours(1));
        host.Clock.Advance(TimeSpan.FromHours(2));
        var passedProblem = (await UpdateAsync(host, passed)).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        Assert.Contains("future", (string?)passedProblem["detail"], StringComparison.Ordinal);
        Assert.Contains("changesets.unschedule", (string?)passedProblem["hint"], StringComparison.Ordinal);
        Assert.Equal("scheduled", (string?)(await Cs.GetAsync(host, passed))["state"]);
        (await host.Authoring.PostJson($"changesets/{passed}/unschedule")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{passed}/publish")).Expect(HttpStatusCode.OK);
    }

    private static string? SchedulingFix(JsonObject problem) => problem["fix"] is JsonObject fix ? (string?)fix["operation"] : null;

    [Fact]
    public async Task Where_approval_is_required_it_takes_the_content_in_requests_a_review_and_keeps_the_time_as_the_wish()
    {
        await using var setup = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(setup, "a");
        var page = pages[0];
        var changeset = await ScheduledAsync(setup, page, new JsonObject { ["heading"] = "Campaign" }, TimeSpan.FromHours(2));
        var scheduledAt = (string?)(await Cs.GetAsync(setup, changeset))["publishAt"];
        await using var target = await setup.RestartAsync(new Dictionary<string, string?> { ["Aronia:Approvals:Required"] = "true" });
        (await Cs.PatchAsync(target, page, null, new JsonObject { ["summary"] = "Newer" })).Expect(HttpStatusCode.OK);
        var before = await Database.CountEventsAsync(target, "changeset.scheduled");

        var result = (await UpdateAsync(target, changeset)).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)result["updated"]!);
        Assert.True((bool)result["approvalRequired"]!);
        Assert.Equal(DateTimeOffset.Parse(scheduledAt!, System.Globalization.CultureInfo.InvariantCulture), (DateTimeOffset)result["publishAt"]!);
        var view = result["changeset"]!;
        Assert.Equal("in_review", (string?)view["state"]);
        Assert.Null(view["publishAt"]);
        AssertSameTime(scheduledAt, (string?)view["wantedPublishAt"]);
        Assert.Equal("Newer", (string?)(await Cs.EntryAsync(target, page, changeset))["fields"]!["summary"]);
        Assert.NotNull(view["review"]!["requested"]);
        var warning = result["warnings"]!.AsArray().Single()!;
        Assert.Equal("approvalRequired", (string?)warning["code"]);
        Assert.Contains(DateTimeOffset.Parse(scheduledAt!, System.Globalization.CultureInfo.InvariantCulture).UtcDateTime.ToString("O"), (string?)warning["message"], StringComparison.Ordinal);
        Assert.Equal(before, await Database.CountEventsAsync(target, "changeset.scheduled"));
        Assert.Equal(1, await Database.ScalarAsync(target, "SELECT count(*) FROM aronia.events WHERE changeset_id = $1 AND type = 'changeset.reviewRequested'", Guid.Parse(changeset)));
        var unscheduled = JsonNode.Parse((await Database.ScalarTextAsync(target, TestDb.Either(
            "SELECT payload::text FROM aronia.events WHERE changeset_id = $1::uuid AND type = 'changeset.unscheduled'",
            "SELECT payload FROM events WHERE changeset_id = $1 AND type = 'changeset.unscheduled'"), Guid.Parse(changeset)))!)!;
        Assert.Null(unscheduled["publishAt"]);
        AssertSameTime(scheduledAt, (string?)unscheduled["wantedPublishAt"]);
        // The shared draft left, and a person can approve the new content.
        Assert.Null((await Cs.EntryAsync(target, page))["fields"]!["summary"]);
    }

    [Fact]
    public async Task An_old_approval_is_dropped_when_the_new_content_needs_approval()
    {
        const string Reviewer = "reviewer@example.com";
        await using var setup = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>().AddIdentity());
        var (_, pages) = await Cs.PagesAsync(setup, "a");
        var page = pages[0];
        await using var host = await setup.RestartAsync(new Dictionary<string, string?> { ["Aronia:Approvals:Required"] = "true" });
        var changeset = await Cs.CreateAsync(host, "Approved scheduled");
        (await Cs.PatchAsync(host, page, changeset, new JsonObject { ["heading"] = "Campaign" })).Expect(HttpStatusCode.OK);
        var hash = (string)(await host.Authoring.PostJson($"changesets/{changeset}/request-review")).Expect(HttpStatusCode.OK).Json["contentHash"]!;
        (await host.Authoring.PostJson("users", new JsonObject { ["email"] = Reviewer, ["roles"] = new JsonArray("editor") })).Expect(HttpStatusCode.Created);
        var access = host.Services.GetRequiredService<AccessOptions>();
        var now = host.Clock.GetUtcNow();
        var session = Guid.CreateVersion7(now);
        await Database.ExecuteAsync(host, """
            INSERT INTO aronia.user_sessions (id, user_id, secret_hash, method, authenticated_at, created_at, expires_at, stepped_up_at, step_up_method)
            VALUES ($1, $2, $3, 'passkey', $4, $4, $5, $4, 'passkey')
            """, session, Reviewer, System.Security.Cryptography.RandomNumberGenerator.GetBytes(32), now, now.AddHours(1));
        await host.Executor.ExecuteAsync(new ApproveChangeset { Changeset = Guid.Parse(changeset), ContentHash = hash },
            new ExecutionOptions(Actor.ForUser(Reviewer, access, ["admin"]).WithGrants([new GrantedRole("editor", GrantLimits.None)], access) with { SessionId = session }), Ct);
        (await host.Authoring.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = At(host, TimeSpan.FromHours(2)) })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, page, null, new JsonObject { ["summary"] = "Newer" })).Expect(HttpStatusCode.OK);

        var result = (await UpdateAsync(host, changeset)).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)result["approvalRequired"]!);
        Assert.Equal("in_review", (string?)result["changeset"]!["state"]);
        Assert.Equal("Newer", (string?)(await Cs.EntryAsync(host, page, changeset))["fields"]!["summary"]);
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events WHERE changeset_id = $1 AND type = 'changeset.approvalDropped'", Guid.Parse(changeset)));
        Assert.Equal(2, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events WHERE changeset_id = $1 AND type = 'changeset.reviewRequested'", Guid.Parse(changeset)));
        Assert.True((bool)result["changeset"]!["review"]!["approvalStale"]!);
    }

    [Fact]
    public async Task A_grant_limited_to_one_site_is_refused_for_another_and_allowed_for_its_own()
    {
        const string Writer = "writer@example.com";
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>(),
            configuration: new Dictionary<string, string?>
            {
                [$"Aronia:Access:Grants:{Writer}:Roles:0"] = "editor",
                [$"Aronia:Access:Grants:{Writer}:Site"] = "main",
            });
        using var writer = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(Writer, "Writer", ["content:read", "content:write", "content:publish"], Ct));
        var (mainRoot, mainPages) = await Cs.PagesAsync(host, "a");
        var (author, docsRoot) = await Entries.DocsRootAsync(host);
        var docsArticle = await Entries.CreateAndPublishAsync(host, Entries.Article("docs", "Docs", author, parent: docsRoot));
        var mainPage = mainPages[0];
        var both = await Cs.CreateAsync(host, "Both sites");
        (await Cs.PatchAsync(host, mainPage, both, new JsonObject { ["heading"] = "Main campaign" })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, docsArticle, both, new JsonObject { ["heading"] = "Docs campaign" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{both}/schedule", new JsonObject { ["publishAt"] = At(host, TimeSpan.FromHours(1)) })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, mainPage, null, new JsonObject { ["summary"] = "Newer main" })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, docsArticle, null, new JsonObject { ["summary"] = "Newer docs" })).Expect(HttpStatusCode.OK);
        var events = await EventsAsync(host);
        var problem = (await writer.PostJson($"changesets/{both}/update-scheduled")).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        Assert.Contains(docsArticle, problem.ToJsonString(), StringComparison.Ordinal);
        Assert.Equal("scheduled", (string?)(await Cs.GetAsync(host, both))["state"]);
        Assert.Null((await Cs.EntryAsync(host, mainPage, both))["fields"]!["summary"]);
        Assert.Equal(events, await EventsAsync(host));

        var allowedPage = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("allowed", "Allowed", site: "main", parent: mainRoot));
        var mainChangeset = await ScheduledAsync(host, allowedPage, new JsonObject { ["heading"] = "Main only" }, TimeSpan.FromHours(1));
        (await Cs.PatchAsync(host, allowedPage, null, new JsonObject { ["summary"] = "Newer main only" })).Expect(HttpStatusCode.OK);
        (await writer.PostJson($"changesets/{mainChangeset}/update-scheduled")).Expect(HttpStatusCode.OK);
        Assert.Equal("Newer main only", (string?)(await Cs.EntryAsync(host, allowedPage, mainChangeset))["fields"]!["summary"]);
    }

    [Fact]
    public async Task An_agent_confirms_it_as_scheduling_does()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a");
        var changeset = await ScheduledAsync(host, pages[0], new JsonObject { ["heading"] = "Campaign" }, TimeSpan.FromHours(1));
        (await Cs.PatchAsync(host, pages[0], null, new JsonObject { ["summary"] = "Newer" })).Expect(HttpStatusCode.OK);
        using var agent = host.CreateAuthoringClient((await host.ExecuteAsync(new CreateToken { Name = "Claude", Client = "Claude", Agent = true, Scopes = ["admin"] })).Secret);
        (await agent.PostJson($"changesets/{changeset}/update-scheduled")).Problem((HttpStatusCode)428, "needs_confirmation", "confirmTokenRequired");
        var dry = (await agent.PostJson($"changesets/{changeset}/update-scheduled?dryRun=true")).Expect(HttpStatusCode.OK);
        var token = dry.Header("Aronia-Confirm-Token");
        Assert.NotNull(token);
        var confirmed = (await agent.PostJson($"changesets/{changeset}/update-scheduled", null, r => r.Headers.Add("Aronia-Confirm-Token", token))).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)confirmed["updated"]!);
        Assert.Equal("scheduled", (string?)confirmed["changeset"]!["state"]);
    }

    [Fact]
    public async Task Blocking_leases_on_the_shared_draft_or_changeset_refuse_and_change_nothing()
    {
        const string Other = "other@example.com";
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>(),
            configuration: new Dictionary<string, string?>
            {
                [$"Aronia:Access:Grants:{Other}:Roles:0"] = "editor",
                ["Aronia:Leases:Blocking"] = "true",
            });
        using var other = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(Other, "Other", ["content:read", "content:write"], Ct));
        var (_, pages) = await Cs.PagesAsync(host, "a");
        var page = pages[0];
        var changeset = await ScheduledAsync(host, page, new JsonObject { ["heading"] = "Campaign" }, TimeSpan.FromHours(1));
        (await Cs.PatchAsync(host, page, null, new JsonObject { ["summary"] = "Newer" })).Expect(HttpStatusCode.OK);
        (await other.PostJson($"entries/{page}/leases", new JsonObject { ["target"] = "shared" })).Expect(HttpStatusCode.OK);
        var events = await EventsAsync(host);
        (await UpdateAsync(host, changeset)).Problem(HttpStatusCode.Forbidden, "refused", "draftLeased");
        Assert.Equal("scheduled", (string?)(await Cs.GetAsync(host, changeset))["state"]);
        Assert.Null((await Cs.EntryAsync(host, page, changeset))["fields"]!["summary"]);
        Assert.Equal("Newer", (string?)(await Cs.EntryAsync(host, page))["fields"]!["summary"]);
        Assert.Equal(events, await EventsAsync(host));
        (await other.PostJson($"entries/{page}/leases/release", new JsonObject { ["target"] = "shared" })).Expect(HttpStatusCode.OK);
        (await UpdateAsync(host, changeset)).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task End_times_hold_after_the_update_before_and_after_the_scheduled_time()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "before", "after");
        var (before, after) = (pages[0], pages[1]);

        // End at the scheduled moment: the end goes first, and the updated changeset publishes the entry live.
        (await host.Authoring.PostJson($"entries/{before}/publish-until", new JsonObject { ["publishUntil"] = At(host, TimeSpan.FromHours(1)) })).Expect(HttpStatusCode.OK);
        var atMoment = await ScheduledAsync(host, before, new JsonObject { ["heading"] = "At moment" }, TimeSpan.FromHours(1));
        (await Cs.PatchAsync(host, before, null, new JsonObject { ["summary"] = "Typo at moment" })).Expect(HttpStatusCode.OK);
        (await UpdateAsync(host, atMoment)).Expect(HttpStatusCode.OK);

        // End after the scheduled moment: the update keeps the entry's end time and the schedule.
        var end = At(host, TimeSpan.FromHours(3));
        (await host.Authoring.PostJson($"entries/{after}/publish-until", new JsonObject { ["publishUntil"] = end })).Expect(HttpStatusCode.OK);
        var later = await ScheduledAsync(host, after, new JsonObject { ["heading"] = "Later" }, TimeSpan.FromHours(1));
        (await Cs.PatchAsync(host, after, null, new JsonObject { ["summary"] = "Typo later" })).Expect(HttpStatusCode.OK);
        (await UpdateAsync(host, later)).Expect(HttpStatusCode.OK);

        host.Clock.Advance(TimeSpan.FromHours(1));
        Assert.True(await host.Services.GetRequiredService<DueWorkPublisher>().RunDueAsync(Ct) >= 1);
        Assert.Equal("Typo at moment", await PublishedFieldAsync(host, "/before", "summary"));
        Assert.Equal("Typo later", await PublishedFieldAsync(host, "/after", "summary"));
        var afterView = (await host.Authoring.GetJson($"entries/{after}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(DateTimeOffset.Parse(end, System.Globalization.CultureInfo.InvariantCulture), (DateTimeOffset)afterView["sys"]!["publishUntil"]!);
    }

    [Fact]
    public async Task A_matched_list_enters_in_every_language_that_has_a_shared_draft()
    {
        await using var host = await Hosts.StartAsync();
        static JsonObject Input(string key, string label) => new()
        {
            ["key"] = key, ["type"] = "formInput", ["fields"] = new JsonObject { ["label"] = label, ["name"] = "inv" },
        };
        var created = (await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "form", ["locale"] = "en", ["target"] = "shared",
            ["fields"] = new JsonObject { ["title"] = "Form", ["inputs"] = new JsonArray(Input("a", "A en")) },
        })).Expect(HttpStatusCode.Created).Json;
        var id = (string)created["entry"]!["id"]!;
        (await host.Authoring.PostJson($"entries/{id}/locales", new JsonObject
        {
            ["locale"] = "nb", ["from"] = "en", ["target"] = "shared",
            ["fields"] = new JsonObject { ["title"] = "Skjema", ["inputs"] = new JsonArray(Input("a", "A nb")) },
        })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        var changeset = await ScheduledAsync(host, id, new JsonObject { ["summary"] = "Scheduled summary" }, TimeSpan.FromHours(1));
        (await host.Authoring.PatchJson($"entries/{id}", new JsonObject
        {
            ["locale"] = "en", ["target"] = "shared", ["set"] = new JsonObject { ["title"] = "Shared form" },
            ["ops"] = new JsonArray(new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("b", "B en") }),
        })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, id, null, new JsonObject { ["inputs[k:b].label"] = "B nb" }, "nb")).Expect(HttpStatusCode.OK);

        var result = (await UpdateLocalesAsync(host, changeset, ["en", "nb"])).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)result["updated"]!);
        foreach (var locale in new[] { "en", "nb" })
        {
            var fields = (await Cs.EntryAsync(host, id, changeset, locale))["fields"]!;
            Assert.Equal(["a", "b"], fields["inputs"]!.AsArray().Select(i => (string)i!["key"]!).ToArray());
            Assert.Equal(locale == "en" ? "B en" : "B nb", (string?)fields["inputs"]!.AsArray().Single(i => (string?)i!["key"] == "b")!["fields"]!["label"]);
        }
        host.Clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(1, await host.Services.GetRequiredService<DueWorkPublisher>().RunDueAsync(Ct));
    }

    [Fact]
    public async Task The_due_worker_beside_the_update_publishes_old_or_new_content_never_half()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a");
        var page = pages[0];
        var changeset = await Cs.CreateAsync(host, "Race");
        (await Cs.PatchAsync(host, page, changeset, new JsonObject { ["heading"] = "Scheduled heading" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = At(host, TimeSpan.FromSeconds(2)) })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, page, null, new JsonObject { ["summary"] = "New summary" })).Expect(HttpStatusCode.OK);

        var storage = host.Services.GetRequiredService<Storage.IStorage>();
        await using var held = await storage.BeginAsync(Ct);
        await held.Content.AcquirePublishLockAsync(Ct);
        Task<Reply> update;
        using (ExecutionContext.SuppressFlow())
        {
            update = Task.Run(() => host.Authoring.PostJson($"changesets/{changeset}/update-scheduled"), Ct);
        }
        await Task.Delay(100, Ct);
        if (!SqliteTestStorage.Selected)
        {
            for (var i = 0; i < 100 && !await TestDb.WaitsForLockAsync(host); i++)
            {
                await Task.Delay(20, Ct);
            }
        }
        host.Clock.Advance(TimeSpan.FromSeconds(2));
        Task<int> worker;
        using (ExecutionContext.SuppressFlow())
        {
            worker = Task.Run(() => host.Services.GetRequiredService<DueWorkPublisher>().RunDueAsync(Ct), Ct);
        }
        await Task.Delay(100, Ct);
        if (!SqliteTestStorage.Selected)
        {
            for (var i = 0; i < 100 && !await TestDb.WaitsForLockAsync(host); i++)
            {
                await Task.Delay(20, Ct);
            }
        }
        await held.RollbackAsync(Ct);
        var reply = await update;
        var handled = await worker;

        var state = (string?)(await Cs.GetAsync(host, changeset))["state"];
        Assert.Equal("published", state);
        Assert.Equal("Scheduled heading", await PublishedFieldAsync(host, "/a", "heading"));
        var summary = await PublishedFieldAsync(host, "/a", "summary");
        if (reply.Status == HttpStatusCode.OK)
        {
            Assert.Equal("New summary", summary);
            Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.drafts WHERE entry_id = $1 AND changeset_id IS NULL", Guid.Parse(page)));
        }
        else
        {
            Assert.Contains((string?)reply.Json["code"], new[] { "conflict", "usage" });
            Assert.Null(summary);
            Assert.Equal("New summary", (string?)(await Cs.EntryAsync(host, page))["fields"]!["summary"]);
            Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.drafts WHERE entry_id = $1 AND changeset_id IS NULL", Guid.Parse(page)));
            Assert.True(handled >= 1);
        }
    }

    [Fact]
    public async Task Shared_draft_fields_this_host_does_not_know_reach_the_changeset()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a");
        var page = pages[0];
        var changeset = await ScheduledAsync(host, page, new JsonObject { ["heading"] = "Campaign" }, TimeSpan.FromHours(1));
        (await SharedPatchAsync(host, page, new JsonObject { ["summary"] = "Newer" })).Expect(HttpStatusCode.OK);
        await Database.ExecuteAsync(host, TestDb.Either(
            """UPDATE aronia.drafts SET data = data || '{"futureField":"old"}'::jsonb, changed_fields = array_append(changed_fields, 'futureField') WHERE entry_id = $1::uuid AND locale = '' AND changeset_id = $2::uuid""",
            """UPDATE drafts SET data = json_set(data, '$.futureField', 'old'), changed_fields = json_insert(changed_fields, '$[#]', 'futureField') WHERE entry_id = $1 AND locale = '' AND changeset_id = $2"""),
            Guid.Parse(page), Guid.Parse(changeset));
        await Database.ExecuteAsync(host, TestDb.Either(
            """UPDATE aronia.drafts SET data = data || '{"futureField":"newer"}'::jsonb, changed_fields = array_append(changed_fields, 'futureField') WHERE entry_id = $1::uuid AND locale = '' AND changeset_id IS NULL""",
            """UPDATE drafts SET data = json_set(data, '$.futureField', 'newer'), changed_fields = json_insert(changed_fields, '$[#]', 'futureField') WHERE entry_id = $1 AND locale = '' AND changeset_id IS NULL"""),
            Guid.Parse(page));

        var result = (await UpdateAsync(host, changeset)).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)result["updated"]!);
        var taken = result["taken"]!.AsArray().Single()!;
        Assert.Contains("futureField", taken["fields"]!.AsArray().Select(f => (string?)f));
        Assert.Contains("futureField", taken["replaced"]!.AsArray().Select(f => (string?)f));
        var data = await Database.ScalarTextAsync(host, TestDb.Either(
            "SELECT data::text FROM aronia.drafts WHERE entry_id = $1::uuid AND locale = '' AND changeset_id = $2::uuid",
            "SELECT data FROM drafts WHERE entry_id = $1 AND locale = '' AND changeset_id = $2"), Guid.Parse(page), Guid.Parse(changeset));
        Assert.Equal("newer", (string?)JsonNode.Parse(data!)?["futureField"]);
        var changed = await Database.ScalarTextAsync(host, TestDb.Either(
            "SELECT array_to_json(changed_fields)::text FROM aronia.drafts WHERE entry_id = $1::uuid AND locale = '' AND changeset_id = $2::uuid",
            "SELECT changed_fields FROM drafts WHERE entry_id = $1 AND locale = '' AND changeset_id = $2"), Guid.Parse(page), Guid.Parse(changeset));
        Assert.Contains("futureField", changed, StringComparison.Ordinal);
        Assert.Equal(0, await Database.ScalarAsync(host, TestDb.Either(
            "SELECT count(*) FROM aronia.drafts WHERE entry_id = $1::uuid AND changeset_id IS NULL",
            "SELECT count(*) FROM drafts WHERE entry_id = $1 AND changeset_id IS NULL"), Guid.Parse(page)));
    }

    [Fact]
    public async Task A_wished_time_is_shown_only_while_the_changeset_is_unsubmitted_and_the_worker_never_publishes_it()
    {
        await using var setup = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(setup, "a");
        var page = pages[0];
        var changeset = await ScheduledAsync(setup, page, new JsonObject { ["heading"] = "Campaign" }, TimeSpan.FromHours(2));
        var scheduledAt = (string?)(await Cs.GetAsync(setup, changeset))["publishAt"];
        await using var host = await setup.RestartAsync(new Dictionary<string, string?> { ["Aronia:Approvals:Required"] = "true" });
        (await SharedPatchAsync(host, page, new JsonObject { ["summary"] = "Newer" })).Expect(HttpStatusCode.OK);

        var result = (await UpdateAsync(host, changeset)).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)result["approvalRequired"]!);
        var view = await Cs.GetAsync(host, changeset);
        Assert.Equal("in_review", (string?)view["state"]);
        Assert.Null(view["publishAt"]);
        AssertSameTime(scheduledAt, (string?)view["wantedPublishAt"]);
        var list = (await host.Authoring.GetJson("changesets?state=in_review&limit=200")).Expect(HttpStatusCode.OK).Json;
        var item = Assert.Single(list["items"]!.AsArray(), i => (string?)i!["id"] == changeset)!;
        Assert.Null(item["publishAt"]);
        AssertSameTime(scheduledAt, (string?)item["wantedPublishAt"]);
        var sorted = (await host.Authoring.GetJson("changesets?sort=publishAt&limit=200")).Expect(HttpStatusCode.OK).Json;
        Assert.DoesNotContain(sorted["items"]!.AsArray(), i => (string?)i!["id"] == changeset);
        var found = (await host.Authoring.GetJson("entries?type=landingPage&status=scheduled&limit=100")).Expect(HttpStatusCode.OK).Json;
        Assert.DoesNotContain(found["items"]!.AsArray(), i => (string?)i!["id"] == page);

        // An edit and a review keep the wish, and the edit's event carries it as the wish rather than as a publish time.
        (await host.Authoring.PatchJson($"changesets/{changeset}", new JsonObject { ["description"] = "Still wanted" })).Expect(HttpStatusCode.OK);
        var updatedEvent = JsonNode.Parse((await Database.ScalarTextAsync(host, TestDb.Either(
            "SELECT payload::text FROM aronia.events WHERE changeset_id = $1::uuid AND type = 'changeset.updated' ORDER BY position DESC LIMIT 1",
            "SELECT payload FROM events WHERE changeset_id = $1 AND type = 'changeset.updated' ORDER BY position DESC LIMIT 1"),
            Guid.Parse(changeset)))!)!;
        Assert.Null(updatedEvent["publishAt"]);
        AssertSameTime(scheduledAt, (string?)updatedEvent["wantedPublishAt"]);
        view = await Cs.GetAsync(host, changeset);
        AssertSameTime(scheduledAt, (string?)view["wantedPublishAt"]);
        Assert.Null(view["publishAt"]);
        view = (await host.Authoring.PostJson($"changesets/{changeset}/request-review")).Expect(HttpStatusCode.OK).Json;
        AssertSameTime(scheduledAt, (string?)view["wantedPublishAt"]);
        Assert.Null(view["publishAt"]);

        // The worker never publishes a wished time.
        host.Clock.Advance(TimeSpan.FromHours(3));
        Assert.Equal(0, await host.Services.GetRequiredService<DueWorkPublisher>().RunDueAsync(Ct));
        view = await Cs.GetAsync(host, changeset);
        Assert.Equal("in_review", (string?)view["state"]);
        AssertSameTime(scheduledAt, (string?)view["wantedPublishAt"]);
        Assert.Equal("Heading a", await PublishedFieldAsync(host, "/a", "heading"));

        // Abandoning clears it.
        var abandoned = (await host.Authoring.PostConfirmed($"changesets/{changeset}/abandon")).Expect(HttpStatusCode.OK).Json;
        Assert.Null(abandoned["publishAt"]);
        Assert.Null(abandoned["wantedPublishAt"]);
        Assert.Null(await Database.ScalarTextAsync(host, TestDb.Either(
            "SELECT publish_at::text FROM aronia.changesets WHERE id = $1::uuid",
            "SELECT publish_at FROM changesets WHERE id = $1"), Guid.Parse(changeset)));
    }

    private static async Task CreateApproverAsync(AroniaTestHost host, string reviewer) =>
        (await host.Authoring.PostJson("users", new JsonObject { ["email"] = reviewer, ["roles"] = new JsonArray("editor") })).Expect(HttpStatusCode.Created);

    private static async Task ApproveAsync(AroniaTestHost host, string changeset, string reviewer)
    {
        var access = host.Services.GetRequiredService<AccessOptions>();
        var now = host.Clock.GetUtcNow();
        var session = Guid.NewGuid();
        await Database.ExecuteAsync(host, """
            INSERT INTO aronia.user_sessions (id, user_id, secret_hash, method, authenticated_at, created_at, expires_at, stepped_up_at, step_up_method)
            VALUES ($1, $2, $3, 'passkey', $4, $4, $5, $4, 'passkey')
            """, session, reviewer, System.Security.Cryptography.RandomNumberGenerator.GetBytes(32), now, now.AddHours(1));
        var hash = (string)(await Cs.GetAsync(host, changeset))["contentHash"]!;
        await host.Executor.ExecuteAsync(new ApproveChangeset { Changeset = Guid.Parse(changeset), ContentHash = hash },
            new ExecutionOptions(Actor.ForUser(reviewer, access, ["admin"]).WithGrants([new GrantedRole("editor", GrantLimits.None)], access) with { SessionId = session }), Ct);
    }

    [Fact]
    public async Task Approving_keeps_the_wish_and_scheduling_publishing_and_unscheduling_clear_it()
    {
        const string Reviewer = "approver@example.com";
        await using var setup = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>().AddIdentity());
        var (_, pages) = await Cs.PagesAsync(setup, "a", "b");
        var first = await ScheduledAsync(setup, pages[0], new JsonObject { ["heading"] = "First" }, TimeSpan.FromHours(2));
        var second = await ScheduledAsync(setup, pages[1], new JsonObject { ["heading"] = "Second" }, TimeSpan.FromHours(3));
        var firstWish = (string?)(await Cs.GetAsync(setup, first))["publishAt"];
        var secondWish = (string?)(await Cs.GetAsync(setup, second))["publishAt"];
        await using var host = await setup.RestartAsync(new Dictionary<string, string?> { ["Aronia:Approvals:Required"] = "true" });
        (await SharedPatchAsync(host, pages[0], new JsonObject { ["summary"] = "First newer" })).Expect(HttpStatusCode.OK);
        (await SharedPatchAsync(host, pages[1], new JsonObject { ["summary"] = "Second newer" })).Expect(HttpStatusCode.OK);
        (await UpdateAsync(host, first)).Expect(HttpStatusCode.OK);
        (await UpdateAsync(host, second)).Expect(HttpStatusCode.OK);
        await CreateApproverAsync(host, Reviewer);

        // Approval keeps the wish, and publishing clears it.
        await ApproveAsync(host, first, Reviewer);
        var approved = await Cs.GetAsync(host, first);
        Assert.Equal("approved", (string?)approved["state"]);
        Assert.Null(approved["publishAt"]);
        AssertSameTime(firstWish, (string?)approved["wantedPublishAt"]);
        var published = (await host.Authoring.PostJson($"changesets/{first}/publish")).Expect(HttpStatusCode.OK).Json["changeset"]!;
        Assert.Equal("published", (string?)published["state"]);
        Assert.Null(published["publishAt"]);
        Assert.Null(published["wantedPublishAt"]);

        // A rejection to open and review again keep it; scheduling replaces it with a real time, and unscheduling by hand clears that.
        var rejected = (await host.Authoring.PostJson($"changesets/{second}/reject", new JsonObject { ["comment"] = "Check again" })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("open", (string?)rejected["state"]);
        AssertSameTime(secondWish, (string?)rejected["wantedPublishAt"]);
        var reviewing = (await host.Authoring.PostJson($"changesets/{second}/request-review")).Expect(HttpStatusCode.OK).Json;
        AssertSameTime(secondWish, (string?)reviewing["wantedPublishAt"]);
        await ApproveAsync(host, second, Reviewer);
        var newAt = At(host, TimeSpan.FromHours(5));
        var scheduled = (await host.Authoring.PostJson($"changesets/{second}/schedule", new JsonObject { ["publishAt"] = newAt })).Expect(HttpStatusCode.OK).Json["changeset"]!;
        Assert.Equal("scheduled", (string?)scheduled["state"]);
        AssertSameTime(newAt, (string?)scheduled["publishAt"]);
        Assert.Null(scheduled["wantedPublishAt"]);
        var open = (await host.Authoring.PostJson($"changesets/{second}/unschedule")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("approved", (string?)open["state"]);
        Assert.Null(open["publishAt"]);
        Assert.Null(open["wantedPublishAt"]);
        Assert.Null(await Database.ScalarTextAsync(host, TestDb.Either(
            "SELECT publish_at::text FROM aronia.changesets WHERE id = $1::uuid",
            "SELECT publish_at FROM changesets WHERE id = $1"), Guid.Parse(second)));
    }

    [Fact]
    public async Task Where_approval_is_required_the_new_content_is_validated_at_its_scheduled_time()
    {
        await using var setup = await Hosts.StartAsync();
        var (_, root) = await Entries.DocsRootAsync(setup);
        var author = await Entries.CreateAsync(setup, Entries.Author("Ola"));
        var first = await Cs.CreateAsync(setup, "Publish the author");
        (await setup.Authoring.PostJson($"changesets/{first}/entries", new JsonObject { ["entry"] = author, ["move"] = true })).Expect(HttpStatusCode.OK);
        var existing = await Entries.CreateAndPublishAsync(setup, Entries.Author("Existing"));
        var article = await Entries.CreateAndPublishAsync(setup, Entries.Article("article", "Article", existing, parent: root));
        var later = await Cs.CreateAsync(setup, "The author's article");
        (await Cs.PatchAsync(setup, article, later, new JsonObject { ["author"] = author })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(setup, article, later, new JsonObject { ["summary"] = "Scheduled summary" }, "en")).Expect(HttpStatusCode.OK);
        (await setup.Authoring.PostJson($"changesets/{first}/schedule", new JsonObject { ["publishAt"] = At(setup, TimeSpan.FromHours(1)) })).Expect(HttpStatusCode.OK);
        (await setup.Authoring.PostJson($"changesets/{later}/schedule", new JsonObject { ["publishAt"] = At(setup, TimeSpan.FromHours(2)) })).Expect(HttpStatusCode.OK);
        await using var host = await setup.RestartAsync(new Dictionary<string, string?> { ["Aronia:Approvals:Required"] = "true" });
        (await SharedPatchAsync(host, article, new JsonObject { ["summary"] = "Newer" })).Expect(HttpStatusCode.OK);

        var result = (await UpdateAsync(host, later)).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)result["approvalRequired"]!);
        Assert.Equal("in_review", (string?)result["changeset"]!["state"]);
        Assert.Equal("Newer", (string?)(await Cs.EntryAsync(host, article, later))["fields"]!["summary"]);
    }

    [Fact]
    public async Task An_agent_confirms_the_approval_branch_too()
    {
        await using var setup = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(setup, "a");
        var changeset = await ScheduledAsync(setup, pages[0], new JsonObject { ["heading"] = "Campaign" }, TimeSpan.FromHours(2));
        await using var host = await setup.RestartAsync(new Dictionary<string, string?> { ["Aronia:Approvals:Required"] = "true" });
        (await SharedPatchAsync(host, pages[0], new JsonObject { ["summary"] = "Newer" })).Expect(HttpStatusCode.OK);
        using var agent = host.CreateAuthoringClient((await host.ExecuteAsync(new CreateToken { Name = "Claude", Client = "Claude", Agent = true, Scopes = ["admin"] })).Secret);
        (await agent.PostJson($"changesets/{changeset}/update-scheduled")).Problem((HttpStatusCode)428, "needs_confirmation", "confirmTokenRequired");
        var dry = (await agent.PostJson($"changesets/{changeset}/update-scheduled?dryRun=true")).Expect(HttpStatusCode.OK);
        var token = dry.Header("Aronia-Confirm-Token");
        Assert.NotNull(token);
        var confirmed = (await agent.PostJson($"changesets/{changeset}/update-scheduled", null, r => r.Headers.Add("Aronia-Confirm-Token", token))).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)confirmed["approvalRequired"]!);
        Assert.Equal("in_review", (string?)confirmed["changeset"]!["state"]);
    }

    [Fact]
    public async Task A_changeset_waiting_for_its_retry_can_be_updated_and_the_worker_publishes_it()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a");
        var page = pages[0];
        var changeset = await ScheduledAsync(host, page, new JsonObject { ["heading"] = "Campaign" }, TimeSpan.FromHours(1));
        var scheduledAt = (string?)(await Cs.GetAsync(host, changeset))["publishAt"];
        (await SharedPatchAsync(host, page, new JsonObject { ["summary"] = "Fixed text" })).Expect(HttpStatusCode.OK);
        host.Clock.Advance(TimeSpan.FromHours(2));
        await Database.ExecuteAsync(host, "UPDATE aronia.changesets SET attempts = 1, retry_at = $1 WHERE id = $2",
            host.Clock.GetUtcNow().AddSeconds(30), Guid.Parse(changeset));

        var result = (await UpdateAsync(host, changeset)).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)result["updated"]!);
        Assert.Equal("scheduled", (string?)result["changeset"]!["state"]);
        AssertSameTime(scheduledAt, (string?)result["changeset"]!["publishAt"]);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT attempts FROM aronia.changesets WHERE id = $1", Guid.Parse(changeset)));
        Assert.True(await host.Services.GetRequiredService<DueWorkPublisher>().RunDueAsync(Ct) >= 1);
        Assert.Equal("published", (string?)(await Cs.GetAsync(host, changeset))["state"]);
        Assert.Equal("Fixed text", await PublishedFieldAsync(host, "/a", "summary"));
    }

    [Fact]
    public async Task The_checkpoint_of_the_discarded_shared_draft_is_saved_as_an_event()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a");
        var page = pages[0];
        var changeset = await ScheduledAsync(host, page, new JsonObject { ["heading"] = "Campaign" }, TimeSpan.FromHours(1));
        (await SharedPatchAsync(host, page, new JsonObject { ["summary"] = "Newer" })).Expect(HttpStatusCode.OK);
        (await UpdateAsync(host, changeset)).Expect(HttpStatusCode.OK);
        var checkpoint = await Database.ScalarTextAsync(host, TestDb.Either(
            "SELECT id::text FROM aronia.versions WHERE entry_id = $1::uuid AND locale = '' AND kind = 'checkpoint' AND reason = 'discard' AND changeset_id IS NULL",
            "SELECT id FROM versions WHERE entry_id = $1 AND locale = '' AND kind = 'checkpoint' AND reason = 'discard' AND changeset_id IS NULL"), Guid.Parse(page));
        Assert.NotNull(checkpoint);
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events WHERE type = 'entry.checkpointSaved' AND entry_id = $1 AND payload ->> 'version' = $2",
            Guid.Parse(page), checkpoint));
    }

    [Fact]
    public async Task An_update_autosaves_the_changeset_draft_it_replaces()
    {
        await using var host = await Hosts.StartAsync();
        var page = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("page", "Before", site: "main"));
        // Start at the beginning of an autosave bucket (10 minutes by default).
        var bucket = TimeSpan.FromMinutes(10).Ticks;
        host.Clock.Advance(TimeSpan.FromTicks(bucket - host.Clock.GetUtcNow().UtcTicks % bucket));
        var changeset = await ScheduledAsync(host, page, new JsonObject { ["heading"] = "Campaign" }, TimeSpan.FromHours(2));
        host.Clock.Advance(TimeSpan.FromMinutes(11));
        (await SharedPatchAsync(host, page, new JsonObject { ["summary"] = "Newer" })).Expect(HttpStatusCode.OK);

        (await UpdateAsync(host, changeset)).Expect(HttpStatusCode.OK);

        var checkpointId = await Database.ScalarTextAsync(host, TestDb.Either(
            "SELECT id::text FROM aronia.versions WHERE entry_id = $1::uuid AND locale = '' AND changeset_id = $2::uuid AND kind = 'checkpoint' AND reason = 'autosave' ORDER BY number DESC LIMIT 1",
            "SELECT id FROM versions WHERE entry_id = $1 AND locale = '' AND changeset_id = $2 AND kind = 'checkpoint' AND reason = 'autosave' ORDER BY number DESC LIMIT 1"),
            Guid.Parse(page), Guid.Parse(changeset));
        Assert.NotNull(checkpointId);
        var saved = JsonNode.Parse((await Database.ScalarTextAsync(host, TestDb.Either(
            "SELECT data::text FROM aronia.versions WHERE id = $1::uuid",
            "SELECT data FROM versions WHERE id = $1"), Guid.Parse(checkpointId!)))!)!;
        Assert.Equal("Campaign", (string?)saved["heading"]);
        Assert.Null(saved["summary"]);
    }

    [Fact]
    public async Task An_update_autosaves_an_unpublished_parts_changeset_draft_with_its_values_and_unknown_fields()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        (await host.Authoring.PostJson($"entries/{root}/locales", new JsonObject
        {
            ["locale"] = "nb", ["from"] = "en", ["fields"] = new JsonObject { ["heading"] = "Hjem", ["slug"] = "hjem" },
        })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{root}/publish", new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("article", "Article", author, parent: root));
        var bucket = TimeSpan.FromMinutes(10).Ticks;
        host.Clock.Advance(TimeSpan.FromTicks(bucket - host.Clock.GetUtcNow().UtcTicks % bucket));
        var changeset = await Cs.CreateAsync(host, "Norwegian draft");
        (await Cs.PatchAsync(host, article, changeset, new JsonObject { ["heading"] = "Norsk", ["slug"] = "norsk" }, "nb")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = At(host, TimeSpan.FromHours(2)) })).Expect(HttpStatusCode.OK);
        await Database.ExecuteAsync(host, TestDb.Either(
            """UPDATE aronia.drafts SET data = data || '{"futureField":"old"}'::jsonb, changed_fields = array_append(changed_fields, 'futureField') WHERE entry_id = $1::uuid AND locale = 'nb' AND changeset_id = $2::uuid""",
            """UPDATE drafts SET data = json_set(data, '$.futureField', 'old'), changed_fields = json_insert(changed_fields, '$[#]', 'futureField') WHERE entry_id = $1 AND locale = 'nb' AND changeset_id = $2"""),
            Guid.Parse(article), Guid.Parse(changeset));
        host.Clock.Advance(TimeSpan.FromMinutes(11));
        (await Cs.PatchAsync(host, article, null, new JsonObject { ["summary"] = "Shared summary" }, "nb")).Expect(HttpStatusCode.OK);

        (await UpdateAsync(host, changeset)).Expect(HttpStatusCode.OK);

        var checkpointId = await Database.ScalarTextAsync(host, TestDb.Either(
            "SELECT id::text FROM aronia.versions WHERE entry_id = $1::uuid AND locale = 'nb' AND changeset_id = $2::uuid AND kind = 'checkpoint' AND reason = 'autosave' ORDER BY number DESC LIMIT 1",
            "SELECT id FROM versions WHERE entry_id = $1 AND locale = 'nb' AND changeset_id = $2 AND kind = 'checkpoint' AND reason = 'autosave' ORDER BY number DESC LIMIT 1"),
            Guid.Parse(article), Guid.Parse(changeset));
        Assert.NotNull(checkpointId);
        var saved = JsonNode.Parse((await Database.ScalarTextAsync(host, TestDb.Either(
            "SELECT data::text FROM aronia.versions WHERE id = $1::uuid",
            "SELECT data FROM versions WHERE id = $1"), Guid.Parse(checkpointId!)))!)!;
        Assert.Equal("Norsk", (string?)saved["heading"]);
        Assert.Equal("norsk", (string?)saved["slug"]);
        Assert.Equal("old", (string?)saved["futureField"]);
        Assert.Null(saved["summary"]);
    }

    [Fact]
    public async Task Finished_changesets_keep_showing_no_time_when_an_older_database_left_one()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a");
        var published = await Cs.CreateAsync(host, "Published");
        (await Cs.PatchAsync(host, pages[0], published, new JsonObject { ["heading"] = "Published" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{published}/publish")).Expect(HttpStatusCode.OK);
        var abandoned = await Cs.CreateAsync(host, "Abandoned");
        (await host.Authoring.PostConfirmed($"changesets/{abandoned}/abandon")).Expect(HttpStatusCode.OK);
        var oldAt = host.Clock.GetUtcNow().AddHours(1);
        foreach (var id in new[] { published, abandoned })
        {
            await Database.ExecuteAsync(host, "UPDATE aronia.changesets SET publish_at = $1 WHERE id = $2", oldAt, Guid.Parse(id));
        }
        var listed = (await host.Authoring.GetJson("changesets?limit=200")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        foreach (var id in new[] { published, abandoned })
        {
            var view = await Cs.GetAsync(host, id);
            Assert.Null(view["publishAt"]);
            Assert.Null(view["wantedPublishAt"]);
            var item = Assert.Single(listed, i => (string?)i!["id"] == id)!;
            Assert.Null(item["publishAt"]);
            Assert.Null(item["wantedPublishAt"]);
        }
    }

    [Fact]
    public async Task Languages_the_changeset_does_not_have_are_left_out_with_a_warning_and_locales_names_them()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        (await host.Authoring.PostJson($"entries/{root}/locales", new JsonObject
        {
            ["locale"] = "nb", ["from"] = "en", ["fields"] = new JsonObject { ["heading"] = "Hjem", ["slug"] = "hjem" },
        })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{root}/publish", new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("article", "Article", author, parent: root));
        (await host.Authoring.PostJson($"entries/{article}/locales", new JsonObject
        {
            ["locale"] = "nb", ["from"] = "en", ["fields"] = new JsonObject { ["heading"] = "Norsk", ["slug"] = "norsk" },
        })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{article}/publish", new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
        var changeset = await Cs.CreateAsync(host, "English only");
        (await Cs.PatchAsync(host, article, changeset, new JsonObject { ["heading"] = "Scheduled en" }, "en")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = At(host, TimeSpan.FromHours(1)) })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, article, null, new JsonObject { ["heading"] = "Shared en" }, "en")).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, article, null, new JsonObject { ["heading"] = "Shared nb" }, "nb")).Expect(HttpStatusCode.OK);
        (await SharedPatchAsync(host, article, new JsonObject { ["publishedOn"] = "2027-03-02" })).Expect(HttpStatusCode.OK);

        var result = (await UpdateAsync(host, changeset)).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)result["updated"]!);
        Assert.Equal("Shared en", (string?)(await Cs.EntryAsync(host, article, changeset, "en"))["fields"]!["heading"]);
        Assert.Equal("Norsk", (string?)(await Cs.EntryAsync(host, article, changeset, "nb"))["fields"]!["heading"]);
        Assert.Equal("2027-03-01", (string?)(await Cs.EntryAsync(host, article, changeset, "en"))["fields"]!["publishedOn"]);
        Assert.Equal("Shared nb", (string?)(await Cs.EntryAsync(host, article, null, "nb"))["fields"]!["heading"]);
        var warnings = result["warnings"]!.AsArray().Select(w => (string?)w!["message"]).ToList();
        Assert.Contains(warnings, m => m!.Contains(article, StringComparison.Ordinal) && m.Contains("nb", StringComparison.Ordinal));
        Assert.Contains(warnings, m => m!.Contains(article, StringComparison.Ordinal) && m.Contains("invariant", StringComparison.Ordinal));

        // Naming the invariant part takes it in; nb is left out and its warning says it publishes with the new
        // invariant fields and its old text.
        var withInvariant = (await UpdateLocalesAsync(host, changeset, ["invariant"])).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)withInvariant["updated"]!);
        Assert.Equal("2027-03-02", (string?)(await Cs.EntryAsync(host, article, changeset, "en"))["fields"]!["publishedOn"]);
        var invariantTaken = withInvariant["taken"]!.AsArray().Single(t => t!["locale"] is null)!;
        Assert.Equal(new[] { "publishedOn" }, invariantTaken["fields"]!.AsArray().Select(f => f!.GetValue<string>()).ToArray());
        var nbWarning = Assert.Single(withInvariant["warnings"]!.AsArray(), w => ((string?)w!["message"])!.Contains(article, StringComparison.Ordinal)
            && ((string?)w!["message"])!.Contains("for 'nb'", StringComparison.Ordinal))!;
        Assert.Contains("invariant", (string?)nbWarning["message"], StringComparison.Ordinal);
        Assert.Contains("old text", (string?)nbWarning["message"], StringComparison.Ordinal);

        // Naming nb takes in that new language.
        var withNb = (await UpdateLocalesAsync(host, changeset, ["nb"])).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)withNb["updated"]!);
        Assert.Equal("Shared nb", (string?)(await Cs.EntryAsync(host, article, changeset, "nb"))["fields"]!["heading"]);
        var nbTaken = withNb["taken"]!.AsArray().Single(t => (string?)t!["locale"] == "nb")!;
        Assert.Equal(new[] { "heading" }, nbTaken["fields"]!.AsArray().Select(f => f!.GetValue<string>()).ToArray());
    }

    [Fact]
    public async Task An_editor_limited_to_one_language_updates_a_changeset_holding_only_that_language_and_the_worker_publishes_it()
    {
        const string Editor = "nb-editor@example.com";
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>(),
            configuration: new Dictionary<string, string?>
            {
                [$"Aronia:Access:Grants:{Editor}:Roles:0"] = "editor",
                [$"Aronia:Access:Grants:{Editor}:Locales:0"] = "nb",
            });
        using var editor = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(Editor, "NB editor",
            ["content:read", "content:write", "content:publish"], Ct));
        var article = await PublishedArticleAsync(host);

        // Changeset holding only nb: the nb-limited editor updates it, with no shared en draft yet.
        var onlyNb = await Cs.CreateAsync(host, "Only nb");
        (await Cs.PatchAsync(host, article, onlyNb, new JsonObject { ["heading"] = "Scheduled nb" }, "nb")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{onlyNb}/schedule", new JsonObject { ["publishAt"] = At(host, TimeSpan.FromHours(1)) })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, article, null, new JsonObject { ["heading"] = "Shared nb" }, "nb")).Expect(HttpStatusCode.OK);
        var first = (await editor.PostJson($"changesets/{onlyNb}/update-scheduled")).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)first["updated"]!);
        Assert.Equal("Shared nb", (string?)(await Cs.EntryAsync(host, article, onlyNb, "nb"))["fields"]!["heading"]);
        host.Clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(1, await host.Services.GetRequiredService<DueWorkPublisher>().RunDueAsync(Ct));
        Assert.Equal("published", (string?)(await Cs.GetAsync(host, onlyNb))["state"]);
        Assert.Equal("Shared nb", (string?)(await Cs.EntryAsync(host, article, null, "nb"))["fields"]!["heading"]);

        // Changeset holding only nb while a shared en draft exists: still allowed, and a warning names en: a
        // language limit narrows what the editor may change, not what they read.
        var withUnseen = await Cs.CreateAsync(host, "Only nb with shared en");
        (await Cs.PatchAsync(host, article, withUnseen, new JsonObject { ["heading"] = "Second scheduled nb" }, "nb")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{withUnseen}/schedule", new JsonObject { ["publishAt"] = At(host, TimeSpan.FromHours(1)) })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, article, null, new JsonObject { ["heading"] = "Unseen shared en" }, "en")).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, article, null, new JsonObject { ["heading"] = "Second shared nb" }, "nb")).Expect(HttpStatusCode.OK);
        var second = (await editor.PostJson($"changesets/{withUnseen}/update-scheduled")).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)second["updated"]!);
        Assert.Equal("Second shared nb", (string?)(await Cs.EntryAsync(host, article, withUnseen, "nb"))["fields"]!["heading"]);
        Assert.Single(second["warnings"]!.AsArray(), w => (string?)w!["code"] == "localeLeftOut" && ((string?)w["message"])!.Contains("'en'", StringComparison.Ordinal));
        // With only en left to take in, the answer still names it instead of saying that nothing differs.
        var onlyEn = (await editor.PostJson($"changesets/{withUnseen}/update-scheduled")).Expect(HttpStatusCode.OK).Json;
        Assert.False((bool)onlyEn["updated"]!);
        Assert.Equal("localeLeftOut", (string?)Assert.Single(onlyEn["warnings"]!.AsArray())!["code"]);
        Assert.Equal("Unseen shared en", (string?)(await Cs.EntryAsync(host, article, null, "en"))["fields"]!["heading"]);
        host.Clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(1, await host.Services.GetRequiredService<DueWorkPublisher>().RunDueAsync(Ct));
        Assert.Equal("published", (string?)(await Cs.GetAsync(host, withUnseen))["state"]);
        Assert.Equal("Second shared nb", (string?)(await Cs.EntryAsync(host, article, null, "nb"))["fields"]!["heading"]);
    }

    [Fact]
    public async Task An_editor_limited_to_one_language_cannot_update_a_changeset_holding_another_language()
    {
        const string Editor = "nb-editor@example.com";
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>(),
            configuration: new Dictionary<string, string?>
            {
                [$"Aronia:Access:Grants:{Editor}:Roles:0"] = "editor",
                [$"Aronia:Access:Grants:{Editor}:Locales:0"] = "nb",
            });
        using var editor = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(Editor, "NB editor",
            ["content:read", "content:write", "content:publish"], Ct));
        var article = await PublishedArticleAsync(host);
        var changeset = await Cs.CreateAsync(host, "Two languages");
        (await Cs.PatchAsync(host, article, changeset, new JsonObject { ["heading"] = "Scheduled en" }, "en")).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, article, changeset, new JsonObject { ["heading"] = "Scheduled nb" }, "nb")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = At(host, TimeSpan.FromHours(1)) })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, article, null, new JsonObject { ["heading"] = "Shared nb" }, "nb")).Expect(HttpStatusCode.OK);

        (await editor.PostJson($"changesets/{changeset}/update-scheduled"))
            .Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        Assert.Equal("Scheduled en", (string?)(await Cs.EntryAsync(host, article, changeset, "en"))["fields"]!["heading"]);
        Assert.Equal("Scheduled nb", (string?)(await Cs.EntryAsync(host, article, changeset, "nb"))["fields"]!["heading"]);
        Assert.Equal("Shared nb", (string?)(await Cs.EntryAsync(host, article, null, "nb"))["fields"]!["heading"]);
    }

    [Fact]
    public async Task A_taken_down_part_is_refused_only_when_locales_names_it_or_the_whole_entry_was_named()
    {
        await using var host = await Hosts.StartAsync();
        var article = await PublishedArticleAsync(host);
        var changeset = await Cs.CreateAsync(host, "en change, nb unpublish");
        (await Cs.PatchAsync(host, article, changeset, new JsonObject { ["heading"] = "Scheduled en" }, "en")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{article}/unpublish", new JsonObject { ["changeset"] = changeset, ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = At(host, TimeSpan.FromHours(1)) })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, article, null, new JsonObject { ["heading"] = "Shared en" }, "en")).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, article, null, new JsonObject { ["heading"] = "Shared nb" }, "nb")).Expect(HttpStatusCode.OK);

        // Naming the entry and en doesn't fail over the unasked-for nb part.
        var ok = (await UpdateLocalesAsync(host, changeset, ["en"], article)).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)ok["updated"]!);
        Assert.Equal("Shared en", (string?)(await Cs.EntryAsync(host, article, changeset, "en"))["fields"]!["heading"]);

        // locales naming the taken-down part refuses, even without entries.
        var namedPart = (await UpdateLocalesAsync(host, changeset, ["nb"])).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        Assert.Contains(article, (string?)namedPart["detail"], StringComparison.Ordinal);
        Assert.Contains("nb", (string?)namedPart["detail"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Locales_on_a_mixed_changeset_need_one_selected_entry_that_can_have_it_and_named_entries_are_strict()
    {
        await using var host = await Hosts.StartAsync();
        var (_, mainPages) = await Cs.PagesAsync(host, "main-page");
        var mainPage = mainPages[0];
        var article = await PublishedArticleAsync(host);
        var changeset = await Cs.CreateAsync(host, "Mixed entries");
        (await Cs.PatchAsync(host, mainPage, changeset, new JsonObject { ["summary"] = "Main scheduled" })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, article, changeset, new JsonObject { ["heading"] = "Scheduled nb" }, "nb")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = At(host, TimeSpan.FromHours(1)) })).Expect(HttpStatusCode.OK);
        (await SharedPatchAsync(host, mainPage, new JsonObject { ["summary"] = "Main shared" })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, article, null, new JsonObject { ["heading"] = "Shared nb" }, "nb")).Expect(HttpStatusCode.OK);

        // nb is possible for the article, so the invariant-only page doesn't make it fail.
        var result = (await UpdateLocalesAsync(host, changeset, ["nb"])).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)result["updated"]!);
        Assert.Equal("Shared nb", (string?)(await Cs.EntryAsync(host, article, changeset, "nb"))["fields"]!["heading"]);
        Assert.Equal("Main scheduled", (string?)(await Cs.EntryAsync(host, mainPage, changeset))["fields"]!["summary"]);
        Assert.Equal("Main shared", (string?)(await Cs.EntryAsync(host, mainPage, null))["fields"]!["summary"]);

        // A language no selected entry can have is refused.
        var none = (await UpdateLocalesAsync(host, changeset, ["de"])).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        Assert.Contains("de", (string?)none["detail"], StringComparison.Ordinal);
        Assert.Contains("invariant", none.ToJsonString(), StringComparison.Ordinal);

        // A named entry is checked strictly: the invariant-only page can't have nb.
        (await UpdateLocalesAsync(host, changeset, ["nb"], mainPage)).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
    }

    [Fact]
    public async Task The_note_about_shared_fields_is_only_on_the_entry_whose_shared_fields_were_taken_in()
    {
        await using var host = await Hosts.StartAsync();
        var first = await PublishedArticleAsync(host);
        var root = (string)(await Cs.EntryAsync(host, first))["sys"]!["parent"]!;
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Ola"));
        var second = await Entries.CreateAndPublishAsync(host, Entries.Article("second", "Second", author, parent: root));
        var third = await Entries.CreateAndPublishAsync(host, Entries.Article("third", "Third", author, parent: root));
        foreach (var (article, slug) in new[] { (second, "andre"), (third, "tredje") })
        {
            (await host.Authoring.PostJson($"entries/{article}/locales", new JsonObject
            {
                ["locale"] = "nb", ["from"] = "en", ["fields"] = new JsonObject { ["heading"] = slug, ["slug"] = slug },
            })).Expect(HttpStatusCode.Created);
        }
        (await host.Authoring.PostJson($"entries/{second}/publish", new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
        // Entries are planned in id order, so the one whose shared fields are taken in goes first.
        if (Guid.Parse(first).CompareTo(Guid.Parse(second)) > 0)
            (first, second) = (second, first);
        var changeset = await Cs.CreateAsync(host, "Two articles");
        foreach (var article in new[] { first, second, third })
            (await Cs.PatchAsync(host, article, changeset, new JsonObject { ["heading"] = "Scheduled" }, "en")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = At(host, TimeSpan.FromHours(1)) })).Expect(HttpStatusCode.OK);
        (await SharedPatchAsync(host, first, new JsonObject { ["publishedOn"] = "2027-03-02" })).Expect(HttpStatusCode.OK);
        foreach (var article in new[] { first, second })
            (await Cs.PatchAsync(host, article, null, new JsonObject { ["heading"] = "Shared nb" }, "nb")).Expect(HttpStatusCode.OK);

        var warnings = (await UpdateLocalesAsync(host, changeset, ["invariant"])).Expect(HttpStatusCode.OK).Json["warnings"]!.AsArray()
            .Where(w => (string?)w!["code"] == "localeLeftOut").Select(w => (string)w!["message"]!).ToList();
        Assert.Contains("old text", Assert.Single(warnings, w => w.Contains(first, StringComparison.Ordinal)), StringComparison.Ordinal);
        Assert.DoesNotContain("old text", Assert.Single(warnings, w => w.Contains(second, StringComparison.Ordinal)), StringComparison.Ordinal);

        // nb of the third article was never published, so nothing of it publishes with its new shared fields.
        (await SharedPatchAsync(host, third, new JsonObject { ["publishedOn"] = "2027-03-03" })).Expect(HttpStatusCode.OK);
        var unpublished = (await UpdateLocalesAsync(host, changeset, ["invariant"], third)).Expect(HttpStatusCode.OK).Json["warnings"]!.AsArray()
            .Where(w => (string?)w!["code"] == "localeLeftOut").Select(w => (string)w!["message"]!).ToList();
        Assert.DoesNotContain("old text", Assert.Single(unpublished), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_caller_who_may_not_read_is_told_that_shared_drafts_were_left_out_without_naming_them()
    {
        await using var host = await Hosts.StartAsync();
        var article = await PublishedArticleAsync(host);
        var changeset = await Cs.CreateAsync(host, "English");
        (await Cs.PatchAsync(host, article, changeset, new JsonObject { ["heading"] = "Scheduled en" }, "en")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = At(host, TimeSpan.FromHours(1)) })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, article, null, new JsonObject { ["heading"] = "Shared en" }, "en")).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, article, null, new JsonObject { ["heading"] = "Shared nb" }, "nb")).Expect(HttpStatusCode.OK);
        var token = await host.ExecuteAsync(new CreateToken { Name = "Writer", Kind = "service", Scopes = ["content:write", "content:publish"], Roles = ["editor"] });
        using var writer = host.CreateAuthoringClient(token.Secret);

        // Once with something taken in, once with only the unreadable draft left.
        foreach (var updated in new[] { true, false })
        {
            var result = (await writer.PostJson($"changesets/{changeset}/update-scheduled")).Expect(HttpStatusCode.OK).Json;
            Assert.Equal(updated, (bool)result["updated"]!);
            var warning = Assert.Single(result["warnings"]!.AsArray())!;
            Assert.Equal("localeLeftOut", (string?)warning["code"]);
            Assert.Equal("Shared drafts you may not read were left out.", (string?)warning["message"]);
        }
    }
}
