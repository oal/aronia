using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Operations;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// End times (docs/spec/03-content-model.md#publish-until) beside entries published together, <c>entries.validate</c>, the history, what
/// changed since a review, one entry taken out of a scheduled changeset, and the address of an entry that came down.
/// </summary>
public sealed class PublishUntilTogetherTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string At(AroniaTestHost host, double hours) => host.Clock.GetUtcNow().AddHours(hours).ToString("O");

    private static DateTimeOffset Time(string value) => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture);

    private static async Task<DateTimeOffset?> UntilAsync(AroniaTestHost host, string entry, string locale = "") =>
        await Database.ScalarTextAsync(host, "SELECT publish_until::text FROM aronia.parts WHERE entry_id = $1 AND locale = $2", Guid.Parse(entry), locale) is { } value ? Time(value) : null;

    private static async Task<bool> IsLiveAsync(AroniaTestHost host, string entry) =>
        await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.published_documents WHERE entry_id = $1", Guid.Parse(entry)) > 0;

    private static async Task SetUntilAsync(AroniaTestHost host, string entry, string? until, string? changeset = null)
    {
        var body = new JsonObject { ["publishUntil"] = until };
        body[changeset is null ? "target" : "changeset"] = changeset ?? "shared";
        (await host.Authoring.PostJson($"entries/{entry}/publish-until", body)).Expect(HttpStatusCode.OK);
    }

    private static Task<Reply> PublishAsync(AroniaTestHost host, string entry, string? until, params string[] with)
    {
        var body = new JsonObject { ["with"] = new JsonArray([.. with.Select(e => (JsonNode)e)]) };
        if (until is not null)
        {
            body["publishUntil"] = until;
        }
        return host.Authoring.PostJson($"entries/{entry}/publish", body);
    }

    private static Task<int> RunDueAsync(AroniaTestHost host) => host.Services.GetRequiredService<DueWorkPublisher>().RunDueAsync(Ct);

    private static List<(string? Entry, string? Code)> Errors(JsonNode problem) =>
        [.. problem["errors"]!.AsArray().Select(e => ((string?)e!["entry"], (string?)e["code"]))];

    [Fact]
    public async Task The_time_of_a_joint_publish_is_the_named_entrys_alone()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a", "b");
        var (a, b) = (pages[0], pages[1]);
        await SetUntilAsync(host, b, At(host, 9));
        var kept = await UntilAsync(host, b);
        foreach (var page in pages)
        {
            (await Cs.PatchAsync(host, page, null, new JsonObject { ["heading"] = "New" })).Expect(HttpStatusCode.OK);
        }

        (await PublishAsync(host, a, At(host, -1), b)).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        var until = At(host, 2);
        var result = (await PublishAsync(host, a, until, b)).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(Time(until), (DateTimeOffset)result["entry"]!["sys"]!["publishUntil"]!);
        Assert.Equal(Time(until), await UntilAsync(host, a));
        Assert.Equal(kept, await UntilAsync(host, b));

        // Only the time is new: no version is made and the answer names none, but it isn't "unchanged".
        var versions = await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.versions");
        var later = At(host, 3);
        var timed = (await PublishAsync(host, a, later, b)).Expect(HttpStatusCode.OK).Json;
        Assert.False((bool)timed["unchanged"]!);
        Assert.Null(timed["published"]);
        Assert.True((bool)timed["with"]![0]!["unchanged"]!);
        Assert.Equal(Time(later), await UntilAsync(host, a));
        Assert.Equal(versions, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.versions"));
    }

    [Fact]
    public async Task A_with_entry_publishes_all_its_pending_parts_and_gets_no_end_time_from_the_first()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        (await host.Authoring.PostJson($"entries/{root}/locales", new JsonObject
        {
            ["locale"] = "nb",
            ["fields"] = new JsonObject { ["heading"] = "Hjem", ["slug"] = "home" },
        })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{root}/publish", new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);

        // Two siblings: the first is published in both languages, the second never published, with drafts in all parts.
        var first = await Entries.CreateAndPublishAsync(host, Entries.Article("first", "First", author, parent: root));
        (await host.Authoring.PostJson($"entries/{first}/locales", new JsonObject
        {
            ["locale"] = "nb",
            ["fields"] = new JsonObject { ["heading"] = "Første", ["slug"] = "first" },
        })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{first}/publish", new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
        var second = await Entries.CreateAsync(host, Entries.Article("second", "Second", author, parent: root));
        (await host.Authoring.PostJson($"entries/{second}/locales", new JsonObject
        {
            ["locale"] = "nb",
            ["fields"] = new JsonObject { ["heading"] = "Andre", ["slug"] = "second" },
        })).Expect(HttpStatusCode.Created);

        var until = At(host, 2);
        (await host.Authoring.PostJson($"entries/{first}/publish", new JsonObject
        {
            ["locales"] = new JsonArray("en"),
            ["with"] = new JsonArray(second),
            ["publishUntil"] = until,
            ["publishUntilLocales"] = new JsonArray("nb"),
        })).Expect(HttpStatusCode.OK);

        Assert.Equal(3, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.parts WHERE entry_id = $1 AND published_version_id IS NOT NULL", Guid.Parse(second)));
        Assert.True(await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.published_documents WHERE entry_id = $1 AND locale = 'nb'", Guid.Parse(second)) > 0);
        Assert.Null(await UntilAsync(host, second));
        Assert.Null(await UntilAsync(host, second, "en"));
        Assert.Null(await UntilAsync(host, second, "nb"));
        Assert.Equal(Time(until), await UntilAsync(host, first, "nb"));
    }

    [Fact]
    public async Task An_end_time_that_stops_a_joint_publish_is_said_about_its_entry_and_nothing_is_published()
    {
        await using var host = await Hosts.StartAsync();
        var (_, root) = await Entries.DocsRootAsync(host);
        var author = await Entries.CreateAsync(host, Entries.Author("Ola"));
        var article = await Entries.CreateAsync(host, Entries.Article("a", "A", author, parent: root));

        // The article needs its author for longer than the author would be published.
        var refused = (await PublishAsync(host, author, At(host, 1), article)).Expect(HttpStatusCode.UnprocessableEntity).Json;
        Assert.All(Errors(refused), e => Assert.Contains(e.Entry, new[] { author, article }));
        Assert.Contains(Errors(refused), e => e.Code is "publishUntilConflict" or "referenced");
        Assert.False(await IsLiveAsync(host, author));
        Assert.Null(await UntilAsync(host, author));
        // The article ending is fine.
        (await PublishAsync(host, article, At(host, 1), author)).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Validating_an_entry_says_what_a_publish_would_about_end_times()
    {
        await using var host = await Hosts.StartAsync();
        var (stays, root) = await Entries.DocsRootAsync(host);
        var ends = await Entries.CreateAndPublishAsync(host, Entries.Author("Ends"));
        await SetUntilAsync(host, ends, At(host, 1));
        async Task<(bool Valid, string? Reason)> ValidateAsync(string entry)
        {
            var found = (await host.Authoring.PostJson($"entries/{entry}/validate")).Expect(HttpStatusCode.OK).Json;
            return ((bool)found["valid"]!, (string?)found["problem"]?["reason"]);
        }

        var article = await Entries.CreateAsync(host, Entries.Article("a", "A", ends, parent: root));
        Assert.Equal((false, "publishUntilConflict"), await ValidateAsync(article));
        (await host.Authoring.PostJson($"entries/{article}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "publishUntilConflict");
        (await Cs.PatchAsync(host, article, null, new JsonObject { ["author"] = stays })).Expect(HttpStatusCode.OK);
        Assert.Equal((true, null), await ValidateAsync(article));

        // Its time has passed, and the worker hasn't taken it down yet.
        (await Cs.PatchAsync(host, ends, null, new JsonObject { ["name"] = "Ended" })).Expect(HttpStatusCode.OK);
        Assert.Equal((true, null), await ValidateAsync(ends));
        host.Clock.Advance(TimeSpan.FromHours(2));
        Assert.Equal((false, "publishUntilPassed"), await ValidateAsync(ends));
        Assert.Equal(1, await RunDueAsync(host));
        Assert.Equal((true, null), await ValidateAsync(ends));
    }

    [Fact]
    public async Task An_end_time_makes_no_row_in_the_history_and_the_rows_stay_when_it_is_reached()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a");
        async Task<string[]> RowsAsync() =>
            [.. (await host.Authoring.GetJson($"entries/{pages[0]}/versions?together=true")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray().Select(i => (string)i!["id"]!)];
        async Task<string[]> EventsAsync() =>
            [.. (await host.Authoring.GetJson($"entries/{pages[0]}/events")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray().Select(i => (string)i!["type"]!)];

        var before = await RowsAsync();
        await SetUntilAsync(host, pages[0], At(host, 1));
        Assert.Equal(before, await RowsAsync());
        Assert.Equal("entry.publishUntilChanged", (await EventsAsync())[0]);
        host.Clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(1, await RunDueAsync(host));
        Assert.Equal(before, await RowsAsync());
        Assert.Equal("entry.unpublished", (await EventsAsync())[0]);
        (await host.Authoring.PostJson($"entries/{pages[0]}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(before, (await RowsAsync())[^before.Length..]);
    }

    [Theory]
    [InlineData("changeset")]
    [InlineData("shared")]
    [InlineData("reached")]
    public async Task An_end_time_changed_or_reached_since_a_review_is_a_change_around_what_was_read(string how)
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a", "b");
        if (how == "reached")
        {
            await SetUntilAsync(host, pages[0], At(host, 1));
        }
        var changeset = await Cs.CreateAsync(host);
        foreach (var page in pages)
        {
            (await Cs.PatchAsync(host, page, changeset, new JsonObject { ["heading"] = "New" })).Expect(HttpStatusCode.OK);
        }
        (await host.Authoring.PostJson($"changesets/{changeset}/request-review")).Expect(HttpStatusCode.OK);
        async Task<JsonNode> DiffAsync() => (await host.Authoring.GetJson($"changesets/{changeset}/diff")).Expect(HttpStatusCode.OK).Json;
        async Task<(bool Read, bool Around, int Parts)> SinceAsync(string entry)
        {
            var since = (await DiffAsync())["entries"]!.AsArray().Single(e => (string?)e!["entry"] == entry)!["since"]!;
            return ((bool)since["read"]!, (bool)since["around"]!, since["parts"]!.AsArray().Count);
        }

        var hash = (string)(await DiffAsync())["contentHash"]!;
        (await host.Authoring.PostJson($"changesets/{changeset}/reject", new JsonObject { ["comment"] = "Again", ["contentHash"] = hash })).Expect(HttpStatusCode.OK);
        Assert.Equal((true, false, 0), await SinceAsync(pages[0]));

        if (how == "reached")
        {
            host.Clock.Advance(TimeSpan.FromHours(1));
            Assert.Equal(1, await RunDueAsync(host));
        }
        else
        {
            await SetUntilAsync(host, pages[0], At(host, 2), how == "changeset" ? changeset : null);
        }
        Assert.Equal((true, true, 0), await SinceAsync(pages[0]));
        Assert.Equal((true, false, 0), await SinceAsync(pages[1]));
    }

    [Fact]
    public async Task Taking_one_entry_out_of_a_scheduled_changeset_leaves_the_others_their_end_times()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "out", "ends", "stays");
        var changeset = await Cs.CreateAsync(host);
        foreach (var page in pages)
        {
            (await Cs.PatchAsync(host, page, changeset, new JsonObject { ["heading"] = "New" })).Expect(HttpStatusCode.OK);
        }
        var (due, end) = (At(host, 1), At(host, 3));
        await SetUntilAsync(host, pages[0], At(host, 2), changeset);
        await SetUntilAsync(host, pages[1], end, changeset);
        var schedule = new JsonObject { ["publishAt"] = due };
        (await host.Authoring.PostJson($"changesets/{changeset}/schedule", schedule)).Expect(HttpStatusCode.OK);

        // What the admin's dialog does (docs/spec/13-admin.md#changesets).
        (await host.Authoring.PostJson($"changesets/{changeset}/unschedule")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostConfirmed($"changesets/{changeset}/entries/{pages[0]}/remove")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/schedule", (JsonObject)schedule.DeepClone())).Expect(HttpStatusCode.OK);

        host.Clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(1, await RunDueAsync(host));
        Assert.Null(await UntilAsync(host, pages[0]));
        Assert.Equal(Time(end), await UntilAsync(host, pages[1]));
        Assert.Null(await UntilAsync(host, pages[2]));
        Assert.Equal("Heading out", await Cs.PublishedHeadingAsync(host, "/out"));
        Assert.Equal("New", await Cs.PublishedHeadingAsync(host, "/ends"));
        host.Clock.Advance(TimeSpan.FromHours(2));
        Assert.Equal(1, await RunDueAsync(host));
        Assert.True(await IsLiveAsync(host, pages[0]));
        Assert.False(await IsLiveAsync(host, pages[1]));
        Assert.True(await IsLiveAsync(host, pages[2]));
    }

    [Fact]
    public async Task An_entry_that_came_down_keeps_its_address_in_the_drafts_and_has_none_on_the_site()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a");
        await SetUntilAsync(host, pages[0], At(host, 1));
        async Task<(string? Address, string? Url)> SysAsync()
        {
            var sys = (await Cs.EntryAsync(host, pages[0]))["sys"]!;
            return ((string?)sys["address"], (string?)sys["url"]);
        }

        Assert.Equal(("/a", "/a"), await SysAsync());
        host.Clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(1, await RunDueAsync(host));
        Assert.Equal(("/a", null), await SysAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await host.Query.GetJson("sites/main/resolve?path=/a")).Status);
    }
}
