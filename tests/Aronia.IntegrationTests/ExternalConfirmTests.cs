using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Operations;
using Aronia.Problems;
using Aronia.Storage;
using Aronia.Testing;
using Aronia.TestModel;
using Aronia.Webhooks;

namespace Aronia.IntegrationTests;

/// <summary>#586: an operation that acts outside Aronia claims its confirm token and checks the state before it acts.</summary>
public sealed class ExternalConfirmTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(AroniaTestHost Host, HttpClient Agent, string Webhook)> StartAsync(FakeReceiver receiver)
    {
        var host = await Hosts.StartAsync();
        var webhook = (string)(await host.Authoring.PostJson("webhooks", new JsonObject
        {
            ["name"] = "front-end", ["url"] = receiver.Url(), ["events"] = new JsonArray("entry.*"),
        })).Expect(HttpStatusCode.Created).Json["webhook"]!["id"]!;
        var agent = host.CreateAuthoringClient((await host.ExecuteAsync(new Operations.Tokens.CreateToken
        {
            Name = "Claude", Client = "Claude", Agent = true, Scopes = ["admin"],
        })).Secret);
        return (host, agent, webhook);
    }

    private static Task<AroniaTestHost> StartModuleAsync() =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>()
            .AddOperations(TestModuleOperations.Descriptors, TestModuleOperations.AddHandlers, TestModuleJsonContext.Default));

    private static async Task<string> DryRunAsync(HttpClient client, string path, JsonNode? body = null)
    {
        var asked = (await client.PostJson(path, body?.DeepClone(), r => r.Headers.Add("Aronia-Dry-Run", "true"))).Expect(HttpStatusCode.OK);
        return asked.Header("Aronia-Confirm-Token") ?? throw new InvalidOperationException("The dry run gave no confirm token.");
    }

    private static int Announced(string word) => AnnounceHandler.Announced.Count(w => w == word);

    [Fact]
    public async Task Parallel_confirmed_external_calls_send_once_while_the_first_runs()
    {
        await using var receiver = await FakeReceiver.StartAsync();
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = 0;
        receiver.Respond = async context =>
        {
            if (Interlocked.Increment(ref sent) == 1)
            {
                arrived.TrySetResult();
                await release.Task;
            }
            context.Response.StatusCode = 204;
        };
        var started = await StartAsync(receiver);
        await using var host = started.Host;
        using var agent = started.Agent;
        var webhook = started.Webhook;
        var path = $"webhooks/{webhook}/test";
        var token = await DryRunAsync(agent, path);
        var calls = Enumerable.Range(0, 6).Select(_ => agent.PostJson(path, null, r => r.Headers.Add("Aronia-Confirm-Token", token))).ToList();
        try
        {
            await arrived.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
            // The receiver is still answering the first call: the other five are answered while it runs.
            var done = new List<Task<Reply>>();
            var remaining = new List<Task<Reply>>(calls);
            while (done.Count < 5)
            {
                var next = await Task.WhenAny(remaining).WaitAsync(TimeSpan.FromSeconds(15), Ct);
                remaining.Remove(next);
                done.Add(next);
            }
            Assert.All(done, t => t.Result.Problem(HttpStatusCode.Conflict, "conflict", "concurrentChange"));
            Assert.Equal(1, Volatile.Read(ref sent));
            Assert.Equal(1, calls.Count(t => !t.IsCompleted));
        }
        finally
        {
            release.TrySetResult();
        }
        var replies = await Task.WhenAll(calls);
        Assert.Equal(1, replies.Count(r => r.Status == HttpStatusCode.OK && r.Header("Aronia-Repeated") is null));
        Assert.All(replies.Where(r => r.Status != HttpStatusCode.OK), r => r.Problem(HttpStatusCode.Conflict, "conflict", "concurrentChange"));
        Assert.All(replies.Where(r => r.Status == HttpStatusCode.OK), r => Assert.Equal("succeeded", (string?)r.Json["state"]));
        Assert.Equal(1, Volatile.Read(ref sent));
        var deliveries = (await host.Authoring.GetJson($"webhooks/{webhook}/deliveries")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.Single(deliveries);
    }

    [Fact]
    public async Task A_stale_external_confirm_token_sends_nothing()
    {
        await using var receiver = await FakeReceiver.StartAsync();
        var started = await StartAsync(receiver);
        await using var host = started.Host;
        using var agent = started.Agent;
        var webhook = started.Webhook;
        var path = $"webhooks/{webhook}/test";
        var token = await DryRunAsync(agent, path);
        (await host.Authoring.PatchJson($"webhooks/{webhook}", new JsonObject { ["url"] = receiver.Url("renamed") })).Expect(HttpStatusCode.OK);
        (await agent.PostJson(path, null, r => r.Headers.Add("Aronia-Confirm-Token", token)))
            .Problem(HttpStatusCode.Conflict, "conflict", "approvalStale");
        Assert.Empty(receiver.Requests);
        Assert.Empty((await host.Authoring.GetJson($"webhooks/{webhook}/deliveries")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray());
    }

    [Fact]
    public async Task A_call_that_fails_after_its_claim_needs_a_new_dry_run()
    {
        await using var host = await StartModuleAsync();
        var word = $"fail-{Guid.NewGuid():n}";
        const string path = "test-module/announce";
        var body = new JsonObject { ["word"] = word, ["failOnce"] = true };
        var token = await DryRunAsync(host.Authoring, path, body);
        var failed = (await host.Authoring.PostJson(path, body.DeepClone(), r => r.Headers.Add("Aronia-Confirm-Token", token)))
            .Problem(HttpStatusCode.Conflict, "conflict", "concurrentChange");
        Assert.Contains("may already have acted", (string?)failed["detail"], StringComparison.Ordinal);
        Assert.Equal(1, Announced(word));

        // The token was spent by the call that failed: it never acts again.
        var again = (await host.Authoring.PostJson(path, body.DeepClone(), r => r.Headers.Add("Aronia-Confirm-Token", token)))
            .Problem(HttpStatusCode.Conflict, "conflict", "concurrentChange");
        Assert.Contains("check there", (string?)again["hint"], StringComparison.Ordinal);
        Assert.Equal(1, Announced(word));

        // A new dry run's token runs it once.
        var fresh = await DryRunAsync(host.Authoring, path, body);
        (await host.Authoring.PostJson(path, body.DeepClone(), r => r.Headers.Add("Aronia-Confirm-Token", fresh)))
            .Expect(HttpStatusCode.OK);
        Assert.Equal(2, Announced(word));
    }

    [Fact]
    public async Task A_crash_between_the_claim_and_the_action_needs_a_new_dry_run()
    {
        await using var host = await StartModuleAsync();
        var word = $"crash-{Guid.NewGuid():n}";
        const string path = "test-module/announce";
        var body = new JsonObject { ["word"] = word };
        var token = await DryRunAsync(host.Authoring, path, body);
        var storage = host.Services.GetRequiredService<IStorage>();
        await using (var session = await storage.BeginAsync(Ct))
        {
            Assert.True(await session.Operations.ClaimConfirmTokenAsync(OperationExecutor.HashToken(token), host.Clock.GetUtcNow(), null, null, Ct));
            await session.CommitAsync(Ct);
        }
        var again = (await host.Authoring.PostJson(path, body.DeepClone(), r => r.Headers.Add("Aronia-Confirm-Token", token)))
            .Problem(HttpStatusCode.Conflict, "conflict", "concurrentChange");
        Assert.Contains("check there", (string?)again["hint"], StringComparison.Ordinal);
        Assert.Equal(0, Announced(word));

        var fresh = await DryRunAsync(host.Authoring, path, body);
        (await host.Authoring.PostJson(path, body.DeepClone(), r => r.Headers.Add("Aronia-Confirm-Token", fresh)).WaitAsync(TimeSpan.FromSeconds(15), Ct))
            .Expect(HttpStatusCode.OK);
        Assert.Equal(1, Announced(word));
    }

    [Fact]
    public async Task A_cancelled_call_after_its_claim_needs_a_new_dry_run()
    {
        await using var host = await StartModuleAsync();
        var word = $"cancel-{Guid.NewGuid():n}";
        const string path = "test-module/announce";
        var waiting = await DryRunAsync(host.Authoring, path, new JsonObject { ["word"] = word, ["wait"] = true });
        var waiter = AnnounceHandler.Waiters.GetOrAdd(word, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var call = host.Executor.ExecuteAsync(new Announce { Word = word, Wait = true },
            new ExecutionOptions(host.Actor) { ConfirmToken = waiting }, cts.Token);
        await waiter.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await call.WaitAsync(TimeSpan.FromSeconds(15), Ct));
        Assert.Equal(0, Announced(word));

        using var retry = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        retry.CancelAfter(TimeSpan.FromSeconds(15));
        var again = await Assert.ThrowsAsync<ProblemException>(() => host.Executor.ExecuteAsync(new Announce { Word = word, Wait = true },
            new ExecutionOptions(host.Actor) { ConfirmToken = waiting }, retry.Token)).WaitAsync(TimeSpan.FromSeconds(20), Ct);
        Assert.Equal(("conflict", "concurrentChange"), (again.Problem.Code.WireName(), again.Problem.Reason));
        Assert.Contains("check there", again.Problem.Hint, StringComparison.Ordinal);
        Assert.Equal(0, Announced(word));

        var body = new JsonObject { ["word"] = word };
        var fresh = await DryRunAsync(host.Authoring, path, body);
        (await host.Authoring.PostJson(path, body.DeepClone(), r => r.Headers.Add("Aronia-Confirm-Token", fresh)).WaitAsync(TimeSpan.FromSeconds(15), Ct))
            .Expect(HttpStatusCode.OK);
        Assert.Equal(1, Announced(word));
    }

    [Fact]
    public async Task An_external_handler_that_asks_to_run_again_after_sending_is_not_rerun()
    {
        await using var host = await StartModuleAsync();
        var word = $"rerun-{Guid.NewGuid():n}";
        const string path = "test-module/announce";
        var body = new JsonObject { ["word"] = word, ["runAgain"] = 1 };
        var token = await DryRunAsync(host.Authoring, path, body);
        var failed = (await host.Authoring.PostJson(path, body.DeepClone(), r => r.Headers.Add("Aronia-Confirm-Token", token)))
            .Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        Assert.Contains("may already have acted", (string?)failed["hint"], StringComparison.Ordinal);
        Assert.Equal(1, Announced(word));

        var again = (await host.Authoring.PostJson(path, body.DeepClone(), r => r.Headers.Add("Aronia-Confirm-Token", token)))
            .Problem(HttpStatusCode.Conflict, "conflict", "concurrentChange");
        Assert.Contains("check there", (string?)again["hint"], StringComparison.Ordinal);
        Assert.Equal(1, Announced(word));

        var fresh = await DryRunAsync(host.Authoring, path, body);
        (await host.Authoring.PostJson(path, body.DeepClone(), r => r.Headers.Add("Aronia-Confirm-Token", fresh)))
            .Expect(HttpStatusCode.OK);
        Assert.Equal(2, Announced(word));
    }

    [Fact]
    public async Task A_transient_failure_after_sending_is_not_rerun()
    {
        await using var host = await StartModuleAsync();
        var word = $"deadlock-{Guid.NewGuid():n}";
        const string path = "test-module/announce";
        var body = new JsonObject { ["word"] = word, ["transient"] = true };
        var token = await DryRunAsync(host.Authoring, path, body);
        var failed = (await host.Authoring.PostJson(path, body.DeepClone(), r => r.Headers.Add("Aronia-Confirm-Token", token)))
            .Problem(HttpStatusCode.Conflict, "conflict", "concurrentChange");
        Assert.Contains("may already have acted", (string?)failed["detail"], StringComparison.Ordinal);
        Assert.Equal(1, Announced(word));

        var again = (await host.Authoring.PostJson(path, body.DeepClone(), r => r.Headers.Add("Aronia-Confirm-Token", token)))
            .Problem(HttpStatusCode.Conflict, "conflict", "concurrentChange");
        Assert.Contains("check there", (string?)again["hint"], StringComparison.Ordinal);
        Assert.Equal(1, Announced(word));
    }

    [Fact]
    public async Task A_webhook_deleted_while_the_receiver_answers_still_says_the_message_may_have_been_sent()
    {
        await using var receiver = await FakeReceiver.StartAsync();
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        receiver.Respond = async context =>
        {
            arrived.TrySetResult();
            await release.Task;
            context.Response.StatusCode = 204;
        };
        var started = await StartAsync(receiver);
        await using var host = started.Host;
        using var agent = started.Agent;
        var webhook = started.Webhook;
        var path = $"webhooks/{webhook}/test";
        var token = await DryRunAsync(agent, path);
        var call = agent.PostJson(path, null, r => r.Headers.Add("Aronia-Confirm-Token", token));
        try
        {
            await arrived.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
            (await host.Authoring.PostJson($"webhooks/{webhook}/delete")).Expect(HttpStatusCode.OK);
        }
        finally
        {
            release.TrySetResult();
        }
        var failed = (await call.WaitAsync(TimeSpan.FromSeconds(15), Ct)).Problem(HttpStatusCode.NotFound, "not_found", "webhook");
        Assert.Contains("may already have acted", (string?)failed["hint"], StringComparison.Ordinal);
        Assert.Contains("receiver", (string?)failed["hint"], StringComparison.Ordinal);
        Assert.Single(receiver.Requests);

        var again = (await agent.PostJson(path, null, r => r.Headers.Add("Aronia-Confirm-Token", token)))
            .Problem(HttpStatusCode.Conflict, "conflict", "concurrentChange");
        Assert.Contains("check there", (string?)again["hint"], StringComparison.Ordinal);
        Assert.Single(receiver.Requests);
    }

    [Fact]
    public async Task The_webhook_test_preparer_refuses_a_webhook_that_changed_after_the_comparison()
    {
        await using var receiver = await FakeReceiver.StartAsync();
        var started = await StartAsync(receiver);
        await using var host = started.Host;
        using var agent = started.Agent;
        var webhook = started.Webhook;
        var path = $"webhooks/{webhook}/test";
        var token = await DryRunAsync(agent, path);
        var storage = host.Services.GetRequiredService<IStorage>();
        ConfirmTokenRow row;
        await using (var read = await storage.BeginReadAsync(Ct))
        {
            row = (await read.Operations.GetConfirmTokenAsync(OperationExecutor.HashToken(token), Ct))!;
        }
        (await host.Authoring.PatchJson($"webhooks/{webhook}", new JsonObject { ["url"] = receiver.Url("renamed") })).Expect(HttpStatusCode.OK);
        var preparer = new TestWebhookPreparer(host.Services.GetRequiredService<WebhookSender>());
        var stale = await Assert.ThrowsAsync<ProblemException>(async () =>
        {
            _ = await preparer.PrepareAsync(new TestWebhook { Webhook = Guid.Parse(webhook) }, new PreparationContext(host.Actor, false, storage, host.Clock, row.StateHash), Ct);
        });
        Assert.Equal(("conflict", "approvalStale"), (stale.Problem.Code.WireName(), stale.Problem.Reason));
        Assert.Empty(receiver.Requests);
    }

    [Fact]
    public async Task An_idempotency_key_with_a_confirm_token_acts_once()
    {
        await using var receiver = await FakeReceiver.StartAsync();
        var started = await StartAsync(receiver);
        await using var host = started.Host;
        using var agent = started.Agent;
        var webhook = started.Webhook;
        var path = $"webhooks/{webhook}/test";
        var token = await DryRunAsync(agent, path);
        Task<Reply> Call(string? confirm, string? key) => agent.PostJson(path, null, r =>
        {
            if (confirm is not null)
            {
                r.Headers.Add("Aronia-Confirm-Token", confirm);
            }
            if (key is not null)
            {
                r.Headers.Add("Idempotency-Key", key);
            }
        });
        var first = (await Call(token, "idem-webhook-repeat")).Expect(HttpStatusCode.OK);
        Assert.Single(receiver.Requests);
        var replay = (await Call(token, "idem-webhook-repeat")).Expect(HttpStatusCode.OK);
        Assert.Equal("true", replay.Header("Aronia-Idempotent-Replay"));
        Assert.Equal((string?)first.Json["id"], (string?)replay.Json["id"]);
        Assert.Single(receiver.Requests);
        var repeated = (await Call(token, null)).Expect(HttpStatusCode.OK);
        Assert.Equal("true", repeated.Header("Aronia-Repeated"));
        Assert.Equal((string?)first.Json["id"], (string?)repeated.Json["id"]);
        Assert.Single(receiver.Requests);
    }

    [Fact]
    public async Task Parallel_calls_with_one_idempotency_key_and_confirm_token_act_once()
    {
        await using var host = await StartModuleAsync();
        var word = $"idem-{Guid.NewGuid():n}";
        const string path = "test-module/announce";
        var body = new JsonObject { ["word"] = word };
        var token = await DryRunAsync(host.Authoring, path, body);
        var calls = Enumerable.Range(0, 6).Select(_ => host.Authoring.PostJson(path, body.DeepClone(), r =>
        {
            r.Headers.Add("Aronia-Confirm-Token", token);
            r.Headers.Add("Idempotency-Key", $"idem-{word}");
        })).ToList();
        var replies = await Task.WhenAll(calls);
        Assert.All(replies, r => Assert.True(r.Status is HttpStatusCode.OK or HttpStatusCode.Conflict, r.Body?.ToJsonString()));
        Assert.Equal(1, replies.Count(r => r.Status == HttpStatusCode.OK && r.Header("Aronia-Repeated") is null && r.Header("Aronia-Idempotent-Replay") is null));
        Assert.Equal(1, Announced(word));
    }

    [Fact]
    public async Task Parallel_confirmed_redeliveries_queue_once()
    {
        await using var receiver = await FakeReceiver.StartAsync();
        var started = await StartAsync(receiver);
        await using var host = started.Host;
        using var agent = started.Agent;
        var webhook = started.Webhook;
        var test = (await host.Authoring.PostJson($"webhooks/{webhook}/test")).Expect(HttpStatusCode.OK).Json;
        Assert.Single(receiver.Requests);
        var path = $"webhooks/deliveries/{(string)test["id"]!}/redeliver";
        var token = await DryRunAsync(agent, path);
        var calls = Enumerable.Range(0, 6).Select(_ => agent.PostJson(path, null, r => r.Headers.Add("Aronia-Confirm-Token", token))).ToList();
        var replies = await Task.WhenAll(calls);
        Assert.All(replies, r => Assert.True(r.Status is HttpStatusCode.OK or HttpStatusCode.Conflict, r.Body?.ToJsonString()));
        Assert.Equal(1, replies.Count(r => r.Status == HttpStatusCode.OK && r.Header("Aronia-Repeated") is null));
        Assert.Single(receiver.Requests);
        await host.Services.GetRequiredService<WebhookSender>().RunAsync(Ct);
        Assert.Equal(2, receiver.Requests.Count);
    }

    [Fact]
    public async Task A_stale_redeliver_confirm_token_requeues_nothing()
    {
        await using var receiver = await FakeReceiver.StartAsync();
        var started = await StartAsync(receiver);
        await using var host = started.Host;
        using var agent = started.Agent;
        var webhook = started.Webhook;
        var test = (await host.Authoring.PostJson($"webhooks/{webhook}/test")).Expect(HttpStatusCode.OK).Json;
        Assert.Single(receiver.Requests);
        var path = $"webhooks/deliveries/{(string)test["id"]!}/redeliver";
        var token = await DryRunAsync(agent, path);
        (await host.Authoring.PatchJson($"webhooks/{webhook}", new JsonObject { ["url"] = receiver.Url("renamed") })).Expect(HttpStatusCode.OK);
        (await agent.PostJson(path, null, r => r.Headers.Add("Aronia-Confirm-Token", token)))
            .Problem(HttpStatusCode.Conflict, "conflict", "approvalStale");
        await host.Services.GetRequiredService<WebhookSender>().RunAsync(Ct);
        Assert.Single(receiver.Requests);
    }
}
