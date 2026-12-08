using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Operations.Changesets;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>Scheduled changesets are future published state: validated against it, protected from content operations, and published when due.</summary>
public sealed class ScheduledChangesetTests
{
    private static string At(AroniaTestHost host, TimeSpan after) => host.Clock.GetUtcNow().Add(after).ToString("O");

    private static Task<Reply> ScheduleAsync(AroniaTestHost host, string changeset, TimeSpan after) =>
        host.Authoring.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = At(host, after) });

    private static async Task<string> ArticleInChangesetAsync(AroniaTestHost host, string changeset, string slug, string author, string root)
    {
        var body = Entries.Article(slug, "Article " + slug, author, parent: root);
        body["changeset"] = changeset;
        return (string)(await host.Authoring.PostJson("entries", body)).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
    }

    [Fact]
    public async Task A_publish_that_would_break_a_scheduled_changeset_is_refused_naming_it()
    {
        await using var host = await Hosts.StartAsync();
        var (_, root) = await Entries.DocsRootAsync(host);
        var guest = await Entries.CreateAndPublishAsync(host, Entries.Author("Guest"));
        var launch = await Cs.CreateAsync(host, "Launch");
        await ArticleInChangesetAsync(host, launch, "launch", guest, root);
        var scheduled = (await ScheduleAsync(host, launch, TimeSpan.FromHours(1))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("scheduled", (string?)scheduled["changeset"]!["state"]);
        Assert.Empty(scheduled["warnings"]!.AsArray());
        Assert.Equal(1, await Database.CountEventsAsync(host, "changeset.scheduled"));

        // Unpublishing the author the scheduled article requires would make the changeset fail when due.
        var problem = (await host.Authoring.PostJson($"entries/{guest}/unpublish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "breaksScheduled");
        Assert.Contains("Launch", (string?)problem["detail"], StringComparison.Ordinal);
        Assert.Equal(launch, (string?)problem["changeset"]!["id"]);
        Assert.Equal("requiredRefNotLive", (string?)problem["cause"]!["reason"]);
        Assert.Equal("changesets.unschedule", (string?)problem["fix"]!["operation"]);
        (await host.Authoring.PostJson($"entries/{guest}/delete")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "breaksScheduled");

        // A scheduled changeset takes no writes until it is unscheduled.
        (await host.Authoring.PostJson("changesets/" + launch + "/entries", new JsonObject { ["entry"] = root })).Problem(HttpStatusCode.Conflict, "conflict", "changesetNotOpen");
        (await host.Authoring.PostJson($"changesets/{launch}/unschedule")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{guest}/unpublish")).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_publish_that_would_put_a_conflict_on_a_scheduled_changeset_is_refused()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a");
        var campaign = await Cs.CreateAsync(host, "Campaign");
        (await Cs.PatchAsync(host, pages[0], campaign, new JsonObject { ["heading"] = "Campaign heading" })).Expect(HttpStatusCode.OK);
        (await ScheduleAsync(host, campaign, TimeSpan.FromDays(1))).Expect(HttpStatusCode.OK);

        (await Cs.PatchAsync(host, pages[0], null, new JsonObject { ["heading"] = "Typo fix" })).Expect(HttpStatusCode.OK);
        var problem = (await host.Authoring.PostJson($"entries/{pages[0]}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "breaksScheduled");
        Assert.Equal("fieldConflict", (string?)problem["cause"]!["reason"]);

        // Other fields publish freely and merge into the scheduled changeset.
        (await Cs.PatchAsync(host, pages[0], null, new JsonObject { ["heading"] = "Heading a", ["summary"] = "Fine" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{pages[0]}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal("Fine", (string?)(await Cs.EntryAsync(host, pages[0], campaign))["fields"]!["summary"]);
    }

    [Fact]
    public async Task Scheduled_changesets_are_validated_against_each_other_in_publish_order()
    {
        await using var host = await Hosts.StartAsync();
        var (_, root) = await Entries.DocsRootAsync(host);
        // An author drafted but not published: the first changeset publishes it, the second relies on it.
        var author = await Entries.CreateAsync(host, Entries.Author("Ola"));
        var first = await Cs.CreateAsync(host, "Publish the author");
        (await host.Authoring.PostJson($"changesets/{first}/entries", new JsonObject { ["entry"] = author, ["from"] = "shared" })).Expect(HttpStatusCode.OK);
        var second = await Cs.CreateAsync(host, "The author's article");
        await ArticleInChangesetAsync(host, second, "ola", author, root);

        // On its own, the second changeset's required reference wouldn't resolve.
        var alone = (await ScheduleAsync(host, second, TimeSpan.FromHours(2))).Problem(HttpStatusCode.UnprocessableEntity, "validation", "requiredRefNotLive");
        Assert.NotNull(alone["detail"]);

        // After the first is scheduled before it, it validates against the state the first produces.
        (await ScheduleAsync(host, first, TimeSpan.FromHours(1))).Expect(HttpStatusCode.OK);
        (await ScheduleAsync(host, second, TimeSpan.FromHours(2))).Expect(HttpStatusCode.OK);

        // Unscheduling the first would break the second.
        (await host.Authoring.PostJson($"changesets/{first}/unschedule")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "breaksScheduled");

        // Scheduling something before them that unpublishes nothing they need is fine; publishing the author directly is too.
        (await host.Authoring.PostJson($"entries/{author}/publish")).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Due_changesets_are_published_by_the_worker_as_the_actor_who_scheduled_them()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a");
        var cs = await Cs.CreateAsync(host, "Tomorrow");
        (await Cs.PatchAsync(host, pages[0], cs, new JsonObject { ["heading"] = "Tomorrow's heading" })).Expect(HttpStatusCode.OK);
        (await ScheduleAsync(host, cs, TimeSpan.FromHours(1))).Expect(HttpStatusCode.OK);

        var publisher = host.Services.GetRequiredService<ScheduledPublisher>();
        Assert.Equal(0, await publisher.RunDueAsync(TestContext.Current.CancellationToken));
        Assert.Equal("Heading a", await Cs.PublishedHeadingAsync(host, "/a"));

        host.Clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(1, await publisher.RunDueAsync(TestContext.Current.CancellationToken));
        Assert.Equal("Tomorrow's heading", await Cs.PublishedHeadingAsync(host, "/a"));
        var view = await Cs.GetAsync(host, cs);
        Assert.Equal("published", (string?)view["state"]);
        Assert.Equal(1, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.events WHERE type = 'changeset.published' AND changeset_id = $1 AND actor->>'id' = 'local-developer'", Guid.Parse(cs)));

        // Idempotent: nothing is left to do.
        Assert.Equal(0, await publisher.RunDueAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task The_worker_loop_publishes_on_time_with_the_hosts_clock()
    {
        await using var host = await Hosts.StartAsync(new Dictionary<string, string?> { ["Aronia:Roles"] = "web,worker" });
        var (_, pages) = await Cs.PagesAsync(host, "a");
        var cs = await Cs.CreateAsync(host, "Loop");
        (await Cs.PatchAsync(host, pages[0], cs, new JsonObject { ["heading"] = "On time" })).Expect(HttpStatusCode.OK);
        (await ScheduleAsync(host, cs, TimeSpan.FromMinutes(30))).Expect(HttpStatusCode.OK);

        // The loop ticks on the fake clock: advancing it past the due time lets the next tick publish.
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while ((string?)(await Cs.GetAsync(host, cs))["state"] != "published")
        {
            Assert.True(DateTime.UtcNow < deadline, "The worker loop didn't publish the due changeset.");
            host.Clock.Advance(TimeSpan.FromMinutes(1));
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
        Assert.Equal("On time", await Cs.PublishedHeadingAsync(host, "/a"));
    }

    [Fact]
    public async Task A_changeset_that_cant_publish_when_due_fails_and_keeps_its_drafts()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a");
        var cs = await Cs.CreateAsync(host, "Doomed");
        (await Cs.PatchAsync(host, pages[0], cs, new JsonObject { ["heading"] = "Fine for now" })).Expect(HttpStatusCode.OK);
        (await ScheduleAsync(host, cs, TimeSpan.FromHours(1))).Expect(HttpStatusCode.OK);

        // Something validation couldn't foresee (here: a value no longer valid, as after a schema change).
        await Database.ExecuteAsync(host,
            "UPDATE aronia.drafts SET data = jsonb_set(data, '{heading}', to_jsonb(repeat('x', 100))) WHERE changeset_id = $1", Guid.Parse(cs));

        host.Clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(1, await host.Services.GetRequiredService<ScheduledPublisher>().RunDueAsync(TestContext.Current.CancellationToken));
        var view = await Cs.GetAsync(host, cs);
        Assert.Equal("failed", (string?)view["state"]);
        Assert.Equal("fieldInvalid", (string?)view["failure"]!["reason"]);
        Assert.Equal(1, await Database.CountEventsAsync(host, "changeset.failed"));
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.drafts WHERE changeset_id = $1", Guid.Parse(cs)));
        Assert.Equal("Heading a", await Cs.PublishedHeadingAsync(host, "/a"));

        // It can be fixed and scheduled again.
        (await host.Authoring.PostJson($"changesets/{cs}/unschedule")).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, pages[0], cs, new JsonObject { ["heading"] = "Fixed" })).Expect(HttpStatusCode.OK);
        (await ScheduleAsync(host, cs, TimeSpan.FromHours(1))).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Scheduling_needs_a_future_time_and_an_open_changeset()
    {
        await using var host = await Hosts.StartAsync();
        var cs = await Cs.CreateAsync(host);
        (await ScheduleAsync(host, cs, TimeSpan.FromHours(-1))).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        (await ScheduleAsync(host, cs, TimeSpan.FromHours(1))).Expect(HttpStatusCode.OK);
        (await ScheduleAsync(host, cs, TimeSpan.FromHours(2))).Problem(HttpStatusCode.Conflict, "conflict", "changesetNotOpen");
        (await host.Authoring.PostJson($"changesets/{cs}/publish")).Problem(HttpStatusCode.Conflict, "conflict", "changesetNotOpen");
        (await host.Authoring.PostJson($"changesets/{cs}/abandon")).Problem(HttpStatusCode.Conflict, "conflict", "changesetNotOpen");
        var open = (await host.Authoring.PostJson($"changesets/{cs}/unschedule")).Expect(HttpStatusCode.OK).Json;
        Assert.Null(open["publishAt"]);
    }
}
