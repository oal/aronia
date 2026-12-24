using System.Net;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Jobs;
using Aronia.Operations;
using Aronia.Operations.Entries;
using Aronia.Storage;
using Aronia.Testing;
using Aronia.TestModel;
using Aronia.TestStorage;
using Aronia.Webhooks;

namespace Aronia.IntegrationTests;

/// <summary>A job that fails on its first attempt (for retries), and one that removes data (for the destructive guard).</summary>
public sealed class FlakyJob : IJob
{
    public static JobDefinition Definition => new("test.flaky", null) { Description = "Fails once, then succeeds.", MaxAttempts = 2 };

    public Task<JsonNode?> RunAsync(JobContext context, CancellationToken cancellationToken) =>
        context.Run.Attempts == 1 ? throw new InvalidOperationException("first attempt fails") : Task.FromResult<JsonNode?>(new JsonObject { ["attempt"] = context.Run.Attempts });
}

/// <summary>Fails with a message Postgres' text doesn't take as it is: a NUL and half a surrogate pair, as one quoting another server's answer can hold.</summary>
public sealed class OddMessageJob : IJob
{
    public static JobDefinition Definition => new("test.oddMessage", null) { MaxAttempts = 1 };

    public Task<JsonNode?> RunAsync(JobContext context, CancellationToken cancellationToken) => throw new InvalidOperationException("answered a\0b\uD83D");
}

public sealed class DestructiveTestJob : IJob
{
    public static JobDefinition Definition => new("test.destructive", null) { Destructive = true };

    public Task<JsonNode?> RunAsync(JobContext context, CancellationToken cancellationToken) => Task.FromResult<JsonNode?>(null);
}

/// <summary>M6's platform: declared jobs and their runs, retention, webhooks with signed deliveries, retries, revalidation and SSRF guards.</summary>
public sealed class PlatformTests
{
    private static Task<AroniaTestHost> StartAsync(IReadOnlyDictionary<string, string?>? configuration = null) =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>().AddJob<FlakyJob>().AddJob<OddMessageJob>().AddJob<DestructiveTestJob>(),
            configuration: configuration);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Jobs_are_listed_run_by_hand_retried_and_recorded_and_destructive_ones_need_allow_destructive()
    {
        await using var host = await StartAsync();
        var scheduler = host.Services.GetRequiredService<JobScheduler>();
        var list = (await host.Authoring.GetJson("jobs")).Expect(HttpStatusCode.OK).Json;
        var names = list["items"]!.AsArray().Select(j => (string?)j!["name"]).ToList();
        Assert.Contains("retention.expired", names);
        Assert.Contains("retention.prune", names);
        Assert.False((bool)list["schedulerOn"]!);
        Assert.Equal("30 3 * * *", (string?)list["items"]!.AsArray().Single(j => (string?)j!["name"] == "retention.prune")!["schedule"]);

        (await host.Authoring.PostJson("jobs/test.destructive/run")).Problem(HttpStatusCode.Forbidden, "refused", "destructiveNotAllowed");
        (await host.Authoring.PostJson("jobs/test.destructive/run", new JsonObject { ["allowDestructive"] = true })).Expect(HttpStatusCode.Accepted);
        (await host.Authoring.PostJson("jobs/nope/run")).Problem(HttpStatusCode.NotFound, "not_found", "job");

        var queued = (await host.Authoring.PostJson("jobs/test.flaky/run")).Expect(HttpStatusCode.Accepted).Json;
        Assert.Equal("queued", (string?)queued["state"]);
        Assert.Equal("manual", (string?)queued["trigger"]);
        await scheduler.RunPendingAsync(Ct);
        var run = (await host.Authoring.GetJson($"jobs/runs/{queued["id"]}")).Expect(HttpStatusCode.OK).Json;
        // The first attempt failed and was requeued with backoff.
        Assert.Equal("queued", (string?)run["state"]);
        Assert.Equal("first attempt fails", (string?)run["error"]);
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        await scheduler.RunPendingAsync(Ct);
        run = (await host.Authoring.GetJson($"jobs/runs/{queued["id"]}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("succeeded", (string?)run["state"]);
        Assert.Equal(2, (int)run["attempts"]!);
        Assert.Equal(2, (int)run["result"]!["attempt"]!);
        var detail = (await host.Authoring.GetJson("jobs/test.flaky")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("succeeded", (string?)detail["job"]!["lastRun"]!["state"]);
    }

    [Fact]
    public async Task A_due_schedule_queues_one_run_and_retention_prunes_what_the_table_says()
    {
        await using var host = await StartAsync();
        var scheduler = host.Services.GetRequiredService<JobScheduler>();
        await scheduler.QueueDueAsync(Ct);
        await Entries.CreateAsync(host, Entries.Author("Kari"));
        // A draft event and a webhook delivery from long ago, and a fresh draft event.
        await Database.ExecuteAsync(host, "UPDATE aronia.events SET at = at - interval '100 days' WHERE type = 'entry.draftSaved'");
        var old = await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events WHERE type = 'entry.draftSaved'");
        await Entries.CreateAsync(host, Entries.Author("Ola"));
        var fresh = await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events WHERE type = 'entry.draftSaved'") - old;
        await Database.ExecuteAsync(host, """
            INSERT INTO aronia.webhooks (name, kind, source, url, events, secret, created_at, updated_at) VALUES ('old', 'events', 'api', 'https://hooks.example.com/', '{*}', 'whsec_x', now(), now());
            INSERT INTO aronia.webhook_deliveries (webhook_id, message_id, type, payload, state, next_attempt_at, created_at)
                SELECT id, 'msg_old', 'entry.created', '{}', 'succeeded', now(), now() - interval '40 days' FROM aronia.webhooks WHERE name = 'old';
            """);
        // The day passes: 03:30 UTC comes, so the daily job is due, and so is the five-minute one.
        host.Clock.Advance(TimeSpan.FromDays(1));
        await scheduler.RunDueAsync(Ct);
        await scheduler.RunDueAsync(Ct);
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.job_runs WHERE job = 'retention.prune' AND trigger = 'schedule'"));
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.job_runs WHERE job = 'retention.expired' AND state = 'succeeded'"));
        var prune = (await host.Authoring.GetJson("jobs/retention.prune")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("succeeded", (string?)prune["runs"]![0]!["state"]);
        Assert.Equal(old, (long)prune["runs"]![0]!["result"]!["draftEvents"]!);
        Assert.Equal(1, (int)prune["runs"]![0]!["result"]!["webhookDeliveries"]!);
        Assert.Equal(fresh, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events WHERE type = 'entry.draftSaved'"));
        // Audit events stay.
        Assert.Equal(2, await Database.CountEventsAsync(host, "entry.created"));
        Assert.NotNull(prune["job"]!["nextRunAt"]);
    }

    [Fact]
    public async Task One_run_per_concurrency_key_runs_at_a_time()
    {
        await using var host = await StartAsync();
        var storage = host.Services.GetRequiredService<IStorage>();
        var scheduler = host.Services.GetRequiredService<JobScheduler>();
        var job = scheduler.Find("test.flaky")!;
        await using (var session = await storage.BeginAsync(Ct))
        {
            await scheduler.QueueAsync(session, job, Aronia.Operations.Actor.System.ToRef(), null, Ct);
            await scheduler.QueueAsync(session, job, Aronia.Operations.Actor.System.ToRef(), null, Ct);
            await session.CommitAsync(Ct);
        }
        await using var first = await storage.BeginAsync(Ct);
        Assert.NotNull(await first.Platform.ClaimJobRunAsync(host.Clock, TimeSpan.FromMinutes(1), Ct));
        await first.CommitAsync(Ct);
        await using var second = await storage.BeginAsync(Ct);
        Assert.Null(await second.Platform.ClaimJobRunAsync(host.Clock, TimeSpan.FromMinutes(1), Ct));
        // When the first run's lease runs out (its worker died), a worker takes it over.
        host.Clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal("test.flaky", (await second.Platform.ClaimJobRunAsync(host.Clock, TimeSpan.FromMinutes(1), Ct))?.Job);
        await second.CommitAsync(Ct);
    }

    [Theory]
    [InlineData("0 3 * * *", "2027-03-01T02:59:00Z", "2027-03-01T03:00:00Z")]
    [InlineData("0 3 * * *", "2027-03-01T03:00:00Z", "2027-03-02T03:00:00Z")]
    [InlineData("*/15 * * * *", "2027-03-01T10:07:30Z", "2027-03-01T10:15:00Z")]
    [InlineData("30 4 * * 1", "2027-03-01T05:00:00Z", "2027-03-08T04:30:00Z")]
    [InlineData("0 0 1,15 * *", "2027-03-02T00:00:00Z", "2027-03-15T00:00:00Z")]
    [InlineData("5m", "2027-03-01T10:00:00Z", "2027-03-01T10:05:00Z")]
    public void Schedules_are_cron_or_intervals(string schedule, string after, string next) =>
        Assert.Equal(DateTimeOffset.Parse(next, System.Globalization.CultureInfo.InvariantCulture),
            JobSchedule.Parse(schedule).Next(DateTimeOffset.Parse(after, System.Globalization.CultureInfo.InvariantCulture)));

    [Fact]
    public async Task A_revalidate_webhook_gets_a_signed_payload_with_the_cache_tags_of_each_publish()
    {
        await using var receiver = await FakeReceiver.StartAsync();
        await using var host = await StartAsync();
        var created = (await host.Authoring.PostJson("webhooks", new JsonObject { ["name"] = "front-end", ["url"] = receiver.Url("__aronia/revalidate"), ["kind"] = "revalidate" }))
            .Expect(HttpStatusCode.Created).Json;
        var secret = (string)created["secret"]!;
        Assert.StartsWith("whsec_", secret);
        Assert.Equal("revalidate", (string?)created["webhook"]!["kind"]);
        Assert.Null((await host.Authoring.GetJson("webhooks")).Expect(HttpStatusCode.OK).Json["items"]![0]!["secret"]);

        var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        // A changeset publish is one revalidation (its entry events are left out: the changeset's event has every tag).
        var cs = await Cs.CreateAsync(host);
        var child = (string)(await host.Authoring.PostJson("entries", Entries.LandingPage("news", "News", site: "main", parent: root).Also(b => b["changeset"] = cs)))
            .Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
        (await host.Authoring.PostJson($"changesets/{cs}/publish")).Expect(HttpStatusCode.OK);

        await DeliverAsync(host, () => receiver.Requests.Count >= 2);
        var messages = receiver.Requests.ToList();
        Assert.Equal(2, messages.Count);
        Assert.All(messages, m =>
        {
            Assert.Equal("/__aronia/revalidate", m.Path);
            Assert.True(WebhookSignature.Verify(secret, m.Headers["webhook-id"], m.Headers["webhook-timestamp"], m.Headers["webhook-signature"], m.Body,
                host.Clock.GetUtcNow(), TimeSpan.FromMinutes(5)), "the signature verifies");
            Assert.False(WebhookSignature.Verify(secret, m.Headers["webhook-id"], m.Headers["webhook-timestamp"], m.Headers["webhook-signature"], m.Body + " ",
                host.Clock.GetUtcNow(), TimeSpan.FromMinutes(5)), "a changed body doesn't");
            Assert.Equal("aronia.revalidate", (string?)JsonNode.Parse(m.Body)!["type"]);
        });
        // Deliveries are sent in parallel, so they may arrive in either order.
        var data = messages.Select(m => JsonNode.Parse(m.Body)!["data"]!).ToList();
        var first = data.Single(d => (string?)d["event"]!["type"] == "entry.published");
        Assert.Contains($"e:{root}", JsonAssert.Strings(first["tags"]));
        Assert.Contains("l:main:landingPage:en", JsonAssert.Strings(first["tags"]));
        Assert.Contains("x:main", JsonAssert.Strings(first["tags"]));
        var second = data.Single(d => (string?)d["event"]!["type"] == "changeset.published");
        Assert.Contains($"e:{child}", JsonAssert.Strings(second["tags"]));
        Assert.Contains("l:main:landingPage:en", JsonAssert.Strings(second["tags"]));
        Assert.Contains("x:main", JsonAssert.Strings(second["tags"]));
        var deliveries = (await host.Authoring.GetJson($"webhooks/{created["webhook"]!["id"]}/deliveries")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.All(deliveries, d => Assert.Equal("succeeded", (string?)d!["state"]));
    }

    [Fact]
    public async Task A_sender_with_nothing_due_only_asks_for_what_is()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Counts Postgres round trips; the order is the core's, for both storages.");
        await using var host = await StartAsync();
        var sender = host.Services.GetRequiredService<WebhookSender>();
        await sender.RunAsync(Ct);
        Assert.Equal(1, await DerivedDraftRouteTests.RoundTripsAsync(host, () => sender.RunAsync(Ct)));
    }

    [Fact]
    public async Task Failed_deliveries_back_off_and_retry_redeliver_with_the_same_id_and_a_failing_webhook_is_disabled()
    {
        await using var receiver = await FakeReceiver.StartAsync();
        await using var host = await StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Webhooks:FailureThreshold"] = "3", ["Aronia:Webhooks:MaxAttempts"] = "2", ["Aronia:Webhooks:FailurePeriod"] = "00:00:00",
        });
        var webhook = (string)(await host.Authoring.PostJson("webhooks", new JsonObject
        {
            ["name"] = "search", ["url"] = receiver.Url(), ["events"] = new JsonArray("entry.published"), ["types"] = new JsonArray("landingPage"),
            ["headers"] = new JsonObject { ["X-Api-Key"] = "k-1" },
        })).Expect(HttpStatusCode.Created).Json["webhook"]!["id"]!;
        var sender = host.Services.GetRequiredService<WebhookSender>();
        receiver.Status = 500;
        await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));   // not a landing page: filtered out
        var page = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        await DeliverAsync(host, () => receiver.Requests.Count >= 1);
        Assert.Single(receiver.Requests);
        var failed = (await host.Authoring.GetJson($"webhooks/{webhook}/deliveries?payloads=true")).Expect(HttpStatusCode.OK).Json["items"]![0]!;
        Assert.Equal("pending", (string?)failed["state"]);
        Assert.Equal(500, (int)failed["lastStatus"]!);
        Assert.Equal(page, (string?)failed["payload"]!["data"]!["entryId"]);
        Assert.Equal("k-1", receiver.Requests.First().Headers["x-api-key"]);
        // Not due yet; then due after the backoff: the second (last) attempt fails too, and the delivery is dead.
        await sender.RunAsync(Ct);
        Assert.Single(receiver.Requests);
        host.Clock.Advance(TimeSpan.FromMinutes(2));
        await sender.RunAsync(Ct);
        Assert.Equal(2, receiver.Requests.Count);
        var dead = (await host.Authoring.GetJson($"webhooks/{webhook}/deliveries")).Expect(HttpStatusCode.OK).Json["items"]![0]!;
        Assert.Equal("dead", (string?)dead["state"]);
        // Redelivery: the same message id.
        receiver.Status = 200;
        (await host.Authoring.PostJson($"webhooks/deliveries/{dead["id"]}/redeliver")).Expect(HttpStatusCode.OK);
        await sender.RunAsync(Ct);
        var messages = receiver.Requests.ToList();
        Assert.Equal(3, messages.Count);
        Assert.Equal(messages[0].Headers["webhook-id"], messages[2].Headers["webhook-id"]);
        Assert.Equal("succeeded", (string?)(await host.Authoring.GetJson($"webhooks/{webhook}/deliveries")).Json["items"]![0]!["state"]);

        // Three failures in a row disable the webhook; enabling it again resets the count.
        receiver.Status = 503;
        var test = (await host.Authoring.PostJson($"webhooks/{webhook}/test")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("webhook.test", (string?)test["type"]);
        Assert.Equal(503, (int)test["lastStatus"]!);
        for (var i = 0; i < 3; i++)
        {
            await Entries.CreateAndPublishAsync(host, Entries.LandingPage($"p{i}", $"Page {i}", site: "main", parent: page));
        }
        // Seven requests so far: three deliveries, the test, and the three pages' (under load the event log's horizon can
        // hold the last page back for a round, so wait for all three).
        await DeliverAsync(host, () => receiver.Requests.Count >= 7);
        // The last request arrives before its failure is recorded (and the webhook disabled): wait for the record.
        var disabled = (await host.Authoring.GetJson($"webhooks/{webhook}")).Expect(HttpStatusCode.OK).Json;
        for (var i = 0; i < 100 && (bool)disabled["enabled"]!; i++)
        {
            await Task.Delay(50, Ct);
            disabled = (await host.Authoring.GetJson($"webhooks/{webhook}")).Expect(HttpStatusCode.OK).Json;
        }
        Assert.False((bool)disabled["enabled"]!);
        Assert.Contains("failed attempts in a row", (string?)disabled["disabledReason"], StringComparison.Ordinal);
        var enabled = (await host.Authoring.PatchJson($"webhooks/{webhook}", new JsonObject { ["enabled"] = true })).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)enabled["enabled"]!);
        Assert.Equal(0, (int)enabled["failures"]!);
    }

    [Fact]
    public async Task An_agents_webhook_test_sends_nothing_until_it_is_confirmed()
    {
        await using var receiver = await FakeReceiver.StartAsync();
        await using var host = await StartAsync();
        var webhook = (string)(await host.Authoring.PostJson("webhooks", new JsonObject
        {
            ["name"] = "front-end", ["url"] = receiver.Url(), ["events"] = new JsonArray("entry.*"),
        })).Expect(HttpStatusCode.Created).Json["webhook"]!["id"]!;
        var sent = 0;
        receiver.Respond = context =>
        {
            Interlocked.Increment(ref sent);
            context.Response.StatusCode = 204;
            return Task.CompletedTask;
        };
        var agent = host.CreateAuthoringClient((await host.ExecuteAsync(new Operations.Tokens.CreateToken
        {
            Name = "Claude", Client = "Claude", Agent = true, Scopes = ["admin"],
        })).Secret);
        (await agent.PostJson($"webhooks/{webhook}/test")).Problem((HttpStatusCode)428, "needs_confirmation", "confirmTokenRequired");
        var asked = (await agent.PostJson($"webhooks/{webhook}/test", null, r => r.Headers.Add("Aronia-Dry-Run", "true"))).Expect(HttpStatusCode.OK);
        Assert.Equal(0, sent);
        var test = (await agent.PostJson($"webhooks/{webhook}/test", null, r => r.Headers.Add("Aronia-Confirm-Token", asked.Header("Aronia-Confirm-Token")!))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(("succeeded", 1), ((string?)test["state"], sent));

        var delivery = $"webhooks/deliveries/{(string)test["id"]!}/redeliver";
        (await agent.PostJson(delivery)).Problem((HttpStatusCode)428, "needs_confirmation", "confirmTokenRequired");
        (await host.Authoring.PostJson(delivery)).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_webhook_test_sends_before_its_transaction_so_other_writes_continue_while_the_receiver_answers()
    {
        await using var receiver = await FakeReceiver.StartAsync();
        await using var host = await StartAsync();
        var webhook = (string)(await host.Authoring.PostJson("webhooks", new JsonObject
        {
            ["name"] = "front-end", ["url"] = receiver.Url(), ["events"] = new JsonArray("entry.*"),
        })).Expect(HttpStatusCode.Created).Json["webhook"]!["id"]!;
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        receiver.Respond = async context =>
        {
            arrived.TrySetResult();
            await release.Task;
            context.Response.StatusCode = 204;
        };
        var test = host.Authoring.PostJson($"webhooks/{webhook}/test");
        try
        {
            await arrived.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
            Assert.False(test.IsCompleted);
            // The receiver still hasn't answered: another write commits (on SQLite the one writer is free).
            await Entries.CreateAndPublishAsync(host, Entries.Author("Concurrent")).WaitAsync(TimeSpan.FromSeconds(15), Ct);
            Assert.False(test.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
        }
        var result = (await test.WaitAsync(TimeSpan.FromSeconds(30), Ct)).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("webhook.test", (string?)result["type"]);
        Assert.Equal("succeeded", (string?)result["state"]);
        Assert.Equal(204, (int)result["lastStatus"]!);
    }

    [Theory]
    [InlineData(200, "succeeded", null)]
    [InlineData(500, "dead", "HTTP 500")]
    [InlineData(null, "dead", null)]
    public async Task A_webhook_tests_delivery_is_recorded_with_what_the_test_answered(int? status, string state, string? error)
    {
        await using var receiver = await FakeReceiver.StartAsync();
        receiver.Respond = async context =>
        {
            context.Response.StatusCode = status ?? 200;
            await context.Response.WriteAsync("what it said");
        };
        await using var host = await StartAsync();
        var webhook = (string)(await host.Authoring.PostJson("webhooks", new JsonObject
        {
            ["name"] = "front-end", ["url"] = status is null ? "http://127.0.0.1:9/hook" : receiver.Url(), ["events"] = new JsonArray("entry.published"),
        })).Expect(HttpStatusCode.Created).Json["webhook"]!["id"]!;
        async Task<JsonNode> StoredAsync() =>
            Assert.Single((await host.Authoring.GetJson($"webhooks/{webhook}/deliveries?payloads=true")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray())!;

        var answered = (await host.Authoring.PostJson($"webhooks/{webhook}/test")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal((state, status, status is null ? null : "what it said"), ((string?)answered["state"], (int?)answered["lastStatus"], (string?)answered["lastResponse"]));
        Assert.Equal(state == "succeeded", answered["deliveredAt"] is not null);
        if (status is null)
        {
            Assert.NotEmpty((string)answered["lastError"]!);
        }
        else
        {
            Assert.Equal(error, (string?)answered["lastError"]);
        }
        var stored = await StoredAsync();
        Assert.True(JsonNode.DeepEquals(answered, stored), $"answered {answered}\nstored {stored}");

        // An actor that withholds personal data learns the status, never the receiver's words (an exception's may quote them).
        var shown = Assert.Single((await host.Executor.ExecuteAsync(new ListDeliveries { Webhook = Guid.Parse(webhook) },
            new ExecutionOptions(Actor.LocalDeveloper("test") with { WithholdsPersonalData = true }), Ct)).Items);
        Assert.Equal(status, shown.LastStatus);
        Assert.Equal(status is null ? null : EntryLoader.WithheldText, shown.LastResponse);
        Assert.Equal(status is null ? EntryLoader.WithheldText : error, shown.LastError);

        // Sent again, it is the same message, and the new attempt's outcome replaces the test's.
        (await host.Authoring.PatchJson($"webhooks/{webhook}", new JsonObject { ["url"] = receiver.Url() })).Expect(HttpStatusCode.OK);
        receiver.Respond = context =>
        {
            context.Response.StatusCode = 204;
            return Task.CompletedTask;
        };
        (await host.Authoring.PostJson($"webhooks/deliveries/{answered["id"]}/redeliver")).Expect(HttpStatusCode.OK);
        await host.Services.GetRequiredService<WebhookSender>().RunAsync(Ct);
        var again = await StoredAsync();
        Assert.Equal(("succeeded", 2, 204), ((string?)again["state"], (int)again["attempts"]!, (int?)again["lastStatus"]));
        Assert.Equal(((string?)answered["messageId"], "", null), ((string?)again["messageId"], (string?)again["lastResponse"], (string?)again["lastError"]));
        Assert.NotNull(again["deliveredAt"]);

        // Kept as long as any other delivery.
        var storage = host.Services.GetRequiredService<IStorage>();
        async Task<long> PruneAsync(TimeSpan before)
        {
            await using var session = await storage.BeginAsync(Ct);
            var pruned = await session.Platform.PruneDeliveriesAsync(host.Clock.GetUtcNow() + before, Ct);
            await session.CommitAsync(Ct);
            return pruned;
        }
        Assert.Equal((0, 1), (await PruneAsync(TimeSpan.FromMinutes(-1)), await PruneAsync(TimeSpan.FromMinutes(1))));
    }

    [Fact]
    public async Task A_webhook_is_disabled_only_when_its_failures_in_a_row_also_span_the_failure_period()
    {
        await using var host = await StartAsync();
        var webhook = Guid.Parse((string)(await host.Authoring.PostJson("webhooks", new JsonObject { ["name"] = "front-end", ["url"] = "http://127.0.0.1:9/hook", ["events"] = new JsonArray("entry.published") }))
            .Expect(HttpStatusCode.Created).Json["webhook"]!["id"]!);
        var options = host.Services.GetRequiredService<WebhookOptions>();
        Assert.Equal((20, TimeSpan.FromHours(24)), (options.FailureThreshold, options.FailurePeriod));
        var storage = host.Services.GetRequiredService<IStorage>();
        async Task<bool> RecordAsync(bool success, TimeSpan after)
        {
            host.Clock.Advance(after);
            await using var session = await storage.BeginAsync(Ct);
            var disabled = await session.Platform.RecordWebhookOutcomeAsync(webhook, success, 3, options.FailurePeriod, "failing", host.Clock.GetUtcNow(), Ct);
            await session.CommitAsync(Ct);
            return disabled;
        }

        // A receiver down for a while (a redeploy during a burst of publishing): many failures in a row, still enabled.
        for (var i = 0; i < 10; i++)
        {
            Assert.False(await RecordAsync(false, TimeSpan.FromMinutes(10)));
        }
        // A success ends the run of failures; a new run starts its own period.
        Assert.False(await RecordAsync(true, TimeSpan.FromMinutes(1)));
        for (var i = 0; i < 3; i++)
        {
            Assert.False(await RecordAsync(false, TimeSpan.Zero));
        }
        Assert.False(await RecordAsync(false, TimeSpan.FromHours(23)));
        // Failing for a day, and three or more attempts: disabled.
        Assert.True(await RecordAsync(false, TimeSpan.FromHours(1)));
        Assert.False((bool)(await host.Authoring.GetJson($"webhooks/{webhook}")).Expect(HttpStatusCode.OK).Json["enabled"]!);
        // Enabling it again starts over: the count and the period (a day later, three quick failures don't disable it).
        (await host.Authoring.PatchJson($"webhooks/{webhook}", new JsonObject { ["enabled"] = true })).Expect(HttpStatusCode.OK);
        Assert.False(await RecordAsync(false, TimeSpan.FromHours(30)));
        for (var i = 0; i < 3; i++)
        {
            Assert.False(await RecordAsync(false, TimeSpan.Zero));
        }
    }

    [Fact]
    public async Task Webhooks_from_configuration_are_read_only_and_private_targets_are_refused_outside_development()
    {
        await using var host = await StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Webhooks:AllowPrivateTargets"] = "false",
            ["Aronia:Webhooks:Endpoints:front-end:Url"] = "https://www.example.com/__aronia/revalidate",
            ["Aronia:Webhooks:Endpoints:front-end:Secret"] = "whsec_" + Convert.ToBase64String(new byte[32]),
            ["Aronia:Webhooks:Endpoints:front-end:Kind"] = "revalidate",
        });
        var configured = (await host.Authoring.GetJson("webhooks")).Expect(HttpStatusCode.OK).Json["items"]![0]!;
        Assert.Equal("config", (string?)configured["source"]);
        Assert.Equal("revalidate", (string?)configured["kind"]);
        (await host.Authoring.PatchJson($"webhooks/{configured["id"]}", new JsonObject { ["url"] = "https://other.example.com/" }))
            .Problem(HttpStatusCode.Forbidden, "refused", "configuredInCode");
        (await host.Authoring.PostJson($"webhooks/{configured["id"]}/delete")).Problem(HttpStatusCode.Forbidden, "refused", "configuredInCode");

        foreach (var url in new[] { "http://hooks.example.com/", "https://127.0.0.1/hook", "https://[::1]/hook", "https://10.1.2.3/", "https://169.254.169.254/latest", "ftp://example.com/" })
        {
            (await host.Authoring.PostJson("webhooks", new JsonObject { ["name"] = "x", ["url"] = url, ["events"] = new JsonArray("*") }))
                .Problem(HttpStatusCode.BadRequest, "usage", "unsafeUrl");
        }
        // A name that resolves to loopback is refused when connecting.
        await using var receiver = await FakeReceiver.StartAsync();
        using var guarded = new HttpClient(SafeHttp.CreateHandler(allowPrivate: false, TimeSpan.FromSeconds(2)));
        var refused = await Assert.ThrowsAsync<HttpRequestException>(() => guarded.GetAsync(new Uri($"http://localhost:{receiver.Address.Port}/"), Ct));
        Assert.Contains("private", refused.Message, StringComparison.Ordinal);
        Assert.Empty(receiver.Requests);
    }

    [Fact]
    public async Task A_failed_run_is_recorded_whatever_its_message_holds()
    {
        await using var host = await StartAsync();
        var queued = (await host.Authoring.PostJson("jobs/test.oddMessage/run")).Expect(HttpStatusCode.Accepted).Json;
        await host.Services.GetRequiredService<JobScheduler>().RunPendingAsync(Ct);
        var run = (await host.Authoring.GetJson($"jobs/runs/{queued["id"]}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(("failed", "answered a\uFFFDb\uFFFD"), ((string?)run["state"], (string?)run["error"]));
    }

    [Fact]
    public async Task Health_endpoints_report_live_and_ready()
    {
        await using var host = await StartAsync();
        Assert.Equal(HttpStatusCode.OK, (await host.Query.GetAsync(new Uri("/health/live", UriKind.Relative), Ct)).StatusCode);
        var ready = await host.Query.GetAsync(new Uri("/health/ready", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        Assert.Equal("Healthy", await ready.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task The_preview_handshake_check_tells_an_adapter_what_a_preview_token_shows_and_until_when()
    {
        await using var host = await StartAsync();
        var cs = await Cs.CreateAsync(host);
        var created = (await host.Authoring.PostJson("preview-tokens", new JsonObject { ["site"] = "main", ["changesets"] = new JsonArray(cs), ["shared"] = true }))
            .Expect(HttpStatusCode.Created).Json;
        var token = (string)created["secret"]!;
        var session = (await host.Query.GetJson("preview", r => r.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token))).Expect(HttpStatusCode.OK);
        Assert.Equal("main", (string?)session.Json["site"]);
        Assert.Equal([cs], JsonAssert.Strings(session.Json["changesets"]));
        Assert.True((bool)session.Json["shared"]!);
        Assert.NotNull((string?)session.Json["expiresAt"]);
        // A host without the admin names no admin origin (the overlay then talks to no one).
        Assert.True(session.Json.ContainsKey("adminOrigin"));
        Assert.Null(session.Json["adminOrigin"]);
        Assert.Contains("no-store", session.Header("Cache-Control"), StringComparison.Ordinal);
        (await host.Query.GetJson("preview")).Problem(HttpStatusCode.Unauthorized, "unauthenticated", "missingToken");
        (await host.Query.GetJson("preview", r => r.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "arp_nope_nope_nope")))
            .Problem(HttpStatusCode.Unauthorized, "unauthenticated", "invalidToken");
        host.Clock.Advance(TimeSpan.FromDays(2));
        (await host.Query.GetJson("preview", r => r.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token)))
            .Problem(HttpStatusCode.Unauthorized, "unauthenticated", "tokenExpired");
    }

    /// <summary>Runs the dispatcher and the sender until <paramref name="done"/> (events of other tests' transactions can hold the log back a moment).</summary>
    private static async Task DeliverAsync(AroniaTestHost host, Func<bool> done)
    {
        var dispatcher = host.Services.GetRequiredService<WebhookDispatcher>();
        var sender = host.Services.GetRequiredService<WebhookSender>();
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!done())
        {
            Assert.True(DateTime.UtcNow < deadline, "the webhook deliveries arrive");
            await dispatcher.RunAsync(Ct);
            await sender.RunAsync(Ct);
            if (!done())
            {
                await Task.Delay(100, Ct);
            }
        }
    }
}
