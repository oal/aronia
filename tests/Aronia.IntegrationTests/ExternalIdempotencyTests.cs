using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Operations;
using Aronia.Plans;
using Aronia.Problems;
using Aronia.Storage;
using Aronia.TestStorage;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>#626: an operation that acts outside Aronia claims its idempotency key before it acts.</summary>
public sealed class ExternalIdempotencyTests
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

    private static async Task<List<Task<Reply>>> WaitForOthersAsync(List<Task<Reply>> calls, int others)
    {
        var done = new List<Task<Reply>>();
        var remaining = new List<Task<Reply>>(calls);
        while (done.Count < others)
        {
            var next = await Task.WhenAny(remaining).WaitAsync(TimeSpan.FromSeconds(15), Ct);
            remaining.Remove(next);
            done.Add(next);
        }
        return done;
    }

    [Fact]
    public async Task Parallel_external_calls_with_one_idempotency_key_send_once()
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
            }
            await release.Task;
            context.Response.StatusCode = 204;
        };
        var started = await StartAsync(receiver);
        await using var host = started.Host;
        using var agent = started.Agent;
        var path = $"webhooks/{started.Webhook}/test";
        var key = $"idem-{Guid.NewGuid():n}";
        var calls = Enumerable.Range(0, 6).Select(_ => host.Authoring.PostJson(path, null, r => r.Headers.Add("Idempotency-Key", key))).ToList();
        try
        {
            await arrived.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
            // The receiver is still answering the first call: the other five are answered while it runs.
            var done = await WaitForOthersAsync(calls, 5);
            Assert.All(done, t =>
            {
                var problem = t.Result.Problem(HttpStatusCode.Conflict, "conflict", "concurrentChange");
                Assert.Contains("still running", (string?)problem["detail"], StringComparison.Ordinal);
                Assert.Contains("retry", (string?)problem["hint"], StringComparison.OrdinalIgnoreCase);
            });
            Assert.Equal(1, Volatile.Read(ref sent));
            Assert.Equal(1, calls.Count(t => !t.IsCompleted));
        }
        finally
        {
            release.TrySetResult();
        }
        var replies = await Task.WhenAll(calls);
        Assert.Equal(1, replies.Count(r => r.Status == HttpStatusCode.OK && r.Header("Aronia-Idempotent-Replay") is null));
        Assert.All(replies.Where(r => r.Status != HttpStatusCode.OK), r => r.Problem(HttpStatusCode.Conflict, "conflict", "concurrentChange"));
        Assert.Equal(1, Volatile.Read(ref sent));
        Assert.Single(receiver.Requests);
        var winner = replies.Single(r => r.Status == HttpStatusCode.OK && r.Header("Aronia-Idempotent-Replay") is null);

        var replay = (await host.Authoring.PostJson(path, null, r => r.Headers.Add("Idempotency-Key", key))).Expect(HttpStatusCode.OK);
        Assert.Equal("true", replay.Header("Aronia-Idempotent-Replay"));
        Assert.Equal((string?)winner.Json["id"], (string?)replay.Json["id"]);
        Assert.Single(receiver.Requests);
    }

    [Fact]
    public async Task A_key_claimed_by_a_call_that_never_acted_needs_a_new_key()
    {
        await using var host = await StartModuleAsync();
        var word = $"crash-key-{Guid.NewGuid():n}";
        const string path = "test-module/announce";
        var body = new JsonObject { ["word"] = word };
        var key = $"crash-{word}";
        var catalog = host.Services.GetRequiredService<OperationCatalog>();
        var operation = catalog.Find("testModule.announce")!;
        var input = new Announce { Word = word };
        var hash = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(operation.Name + "\n" +
            JsonSerializer.Serialize(input, catalog.InputInfo(operation)))));
        var now = host.Clock.GetUtcNow();
        var storage = host.Services.GetRequiredService<IStorage>();
        await using (var session = await storage.BeginAsync(Ct))
        {
            Assert.True(await session.Operations.ClaimIdempotencyAsync(
                new IdempotencyRow(Actor.LocalDeveloperId, key, operation.Name, hash, null, now, now + OperationExecutor.IdempotencyLifetime), Ct));
            await session.CommitAsync(Ct);
        }

        var again = (await host.Authoring.PostJson(path, body.DeepClone(), r => r.Headers.Add("Idempotency-Key", key)))
            .Problem(HttpStatusCode.Conflict, "conflict", "concurrentChange");
        Assert.Contains("still running", (string?)again["detail"], StringComparison.Ordinal);
        Assert.Contains("may already have acted", (string?)again["hint"], StringComparison.Ordinal);
        Assert.Contains("check there", (string?)again["hint"], StringComparison.Ordinal);
        Assert.Equal(0, Announced(word));

        (await host.Authoring.PostJson(path, body.DeepClone(), r => r.Headers.Add("Idempotency-Key", $"fresh-{word}"))).Expect(HttpStatusCode.OK);
        Assert.Equal(1, Announced(word));
    }

    [Fact]
    public async Task A_claimed_key_expires_with_the_key_and_is_pruned()
    {
        await using var host = await StartModuleAsync();
        var word = $"expire-key-{Guid.NewGuid():n}";
        const string path = "test-module/announce";
        var key = $"expire-{word}";
        var catalog = host.Services.GetRequiredService<OperationCatalog>();
        var operation = catalog.Find("testModule.announce")!;
        var input = new Announce { Word = word };
        var hash = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(operation.Name + "\n" +
            JsonSerializer.Serialize(input, catalog.InputInfo(operation)))));
        var now = host.Clock.GetUtcNow();
        var storage = host.Services.GetRequiredService<IStorage>();
        await using (var session = await storage.BeginAsync(Ct))
        {
            Assert.True(await session.Operations.ClaimIdempotencyAsync(
                new IdempotencyRow(Actor.LocalDeveloperId, key, operation.Name, hash, null, now, now + OperationExecutor.IdempotencyLifetime), Ct));
            await session.CommitAsync(Ct);
        }
        Assert.Equal(0, await host.Services.GetRequiredService<RunProcessor>().PruneExpiredAsync(Ct));

        host.Clock.Advance(OperationExecutor.IdempotencyLifetime + TimeSpan.FromMinutes(1));
        Assert.True(await host.Services.GetRequiredService<RunProcessor>().PruneExpiredAsync(Ct) >= 1);
        await using (var read = await storage.BeginReadAsync(Ct))
        {
            Assert.Null(await read.Operations.GetIdempotencyAsync(Actor.LocalDeveloperId, key, host.Clock.GetUtcNow(), Ct));
        }
        (await host.Authoring.PostJson(path, new JsonObject { ["word"] = word }, r => r.Headers.Add("Idempotency-Key", key))).Expect(HttpStatusCode.OK);
        Assert.Equal(1, Announced(word));
    }

    [Fact]
    public async Task A_key_that_fails_after_sending_never_acts_again()
    {
        await using var host = await StartModuleAsync();
        var word = $"fail-key-{Guid.NewGuid():n}";
        const string path = "test-module/announce";
        var body = new JsonObject { ["word"] = word, ["failOnce"] = true };
        var key = $"fail-{word}";
        var failed = (await host.Authoring.PostJson(path, body.DeepClone(), r => r.Headers.Add("Idempotency-Key", key)))
            .Problem(HttpStatusCode.Conflict, "conflict", "concurrentChange");
        Assert.Contains("may already have acted", (string?)failed["detail"], StringComparison.Ordinal);
        Assert.Equal(1, Announced(word));

        var again = (await host.Authoring.PostJson(path, body.DeepClone(), r => r.Headers.Add("Idempotency-Key", key)))
            .Problem(HttpStatusCode.Conflict, "conflict", "concurrentChange");
        Assert.Contains("check there", (string?)again["hint"], StringComparison.Ordinal);
        Assert.Equal(1, Announced(word));

        (await host.Authoring.PostJson(path, body.DeepClone(), r => r.Headers.Add("Idempotency-Key", $"fresh-{word}"))).Expect(HttpStatusCode.OK);
        Assert.Equal(2, Announced(word));
    }

    [Theory]
    [InlineData("runAgain")]
    [InlineData("transient")]
    public async Task A_key_that_fails_transiently_or_asks_again_after_sending_is_not_rerun(string how)
    {
        await using var host = await StartModuleAsync();
        var word = $"{how}-key-{Guid.NewGuid():n}";
        const string path = "test-module/announce";
        var body = how == "runAgain"
            ? new JsonObject { ["word"] = word, ["runAgain"] = 1 }
            : new JsonObject { ["word"] = word, ["transient"] = true };
        var key = $"{how}-{word}";
        var first = await host.Authoring.PostJson(path, body.DeepClone(), r => r.Headers.Add("Idempotency-Key", key));
        if (how == "runAgain")
        {
            first.Problem(HttpStatusCode.BadRequest, "usage", "badInput");
            Assert.Contains("may already have acted", (string?)first.Json["hint"], StringComparison.Ordinal);
        }
        else
        {
            first.Problem(HttpStatusCode.Conflict, "conflict", "concurrentChange");
            Assert.Contains("may already have acted", (string?)first.Json["detail"], StringComparison.Ordinal);
        }
        Assert.Equal(1, Announced(word));

        var again = (await host.Authoring.PostJson(path, body.DeepClone(), r => r.Headers.Add("Idempotency-Key", key)))
            .Problem(HttpStatusCode.Conflict, "conflict", "concurrentChange");
        Assert.Contains("check there", (string?)again["hint"], StringComparison.Ordinal);
        Assert.Equal(1, Announced(word));
    }

    [Fact]
    public async Task An_idempotency_key_with_another_input_is_refused()
    {
        await using var host = await StartModuleAsync();
        const string path = "test-module/announce";
        var key = $"reused-key-{Guid.NewGuid():n}";
        var firstWord = $"first-{Guid.NewGuid():n}";
        var secondWord = $"second-{Guid.NewGuid():n}";
        (await host.Authoring.PostJson(path, new JsonObject { ["word"] = firstWord }, r => r.Headers.Add("Idempotency-Key", key)))
            .Expect(HttpStatusCode.OK);
        Assert.Equal(1, Announced(firstWord));

        (await host.Authoring.PostJson(path, new JsonObject { ["word"] = secondWord }, r => r.Headers.Add("Idempotency-Key", key)))
            .Problem(HttpStatusCode.Conflict, "conflict", "idempotencyKeyReused");
        Assert.Equal(0, Announced(secondWord));
        Assert.Equal(1, Announced(firstWord));
    }

    [Fact]
    public async Task A_dry_run_claims_nothing()
    {
        await using var host = await StartModuleAsync();
        var word = $"dry-key-{Guid.NewGuid():n}";
        const string path = "test-module/announce";
        var body = new JsonObject { ["word"] = word };
        var key = $"dry-{word}";
        (await host.Authoring.PostJson($"{path}?dryRun=true", body.DeepClone(), r => r.Headers.Add("Idempotency-Key", key))).Expect(HttpStatusCode.OK);
        Assert.Equal(0, Announced(word));
        await using (var read = await host.Services.GetRequiredService<IStorage>().BeginReadAsync(Ct))
        {
            Assert.Null(await read.Operations.GetIdempotencyAsync(Actor.LocalDeveloperId, key, host.Clock.GetUtcNow(), Ct));
        }

        (await host.Authoring.PostJson(path, body.DeepClone(), r => r.Headers.Add("Idempotency-Key", key))).Expect(HttpStatusCode.OK);
        Assert.Equal(1, Announced(word));
    }

    [Fact]
    public async Task Parallel_calls_with_a_token_and_different_keys_claim_one_key()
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
            }
            await release.Task;
            context.Response.StatusCode = 204;
        };
        var started = await StartAsync(receiver);
        await using var host = started.Host;
        using var agent = started.Agent;
        var path = $"webhooks/{started.Webhook}/test";
        var token = await DryRunAsync(agent, path);
        var keys = Enumerable.Range(0, 6).Select(i => $"token-keys-{Guid.NewGuid():n}-{i}").ToList();
        var calls = keys.Select(key => agent.PostJson(path, null, r =>
        {
            r.Headers.Add("Aronia-Confirm-Token", token);
            r.Headers.Add("Idempotency-Key", key);
        })).ToList();
        try
        {
            await arrived.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
            var done = await WaitForOthersAsync(calls, 5);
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
        Assert.Equal(1, Volatile.Read(ref sent));
        Assert.Single(receiver.Requests);

        await using var read = await host.Services.GetRequiredService<IStorage>().BeginReadAsync(Ct);
        var rows = new List<IdempotencyRow>();
        foreach (var key in keys)
        {
            if (await read.Operations.GetIdempotencyAsync(Actor.LocalDeveloperId, key, host.Clock.GetUtcNow(), Ct) is { } row)
            {
                rows.Add(row);
            }
        }
        var only = Assert.Single(rows);
        Assert.NotNull(only.ResultJson);
    }

    [Fact]
    public async Task Parallel_calls_with_a_key_and_different_tokens_claim_one_token()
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
            }
            await release.Task;
            context.Response.StatusCode = 204;
        };
        var started = await StartAsync(receiver);
        await using var host = started.Host;
        using var agent = started.Agent;
        var path = $"webhooks/{started.Webhook}/test";
        var tokens = new List<string>();
        for (var i = 0; i < 6; i++)
        {
            tokens.Add(await DryRunAsync(agent, path));
        }
        var key = $"key-tokens-{Guid.NewGuid():n}";
        var calls = tokens.Select(token => agent.PostJson(path, null, r =>
        {
            r.Headers.Add("Aronia-Confirm-Token", token);
            r.Headers.Add("Idempotency-Key", key);
        })).ToList();
        try
        {
            await arrived.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
            var done = await WaitForOthersAsync(calls, 5);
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
        Assert.Equal(1, Volatile.Read(ref sent));
        Assert.Single(receiver.Requests);

        await using var read = await host.Services.GetRequiredService<IStorage>().BeginReadAsync(Ct);
        var used = 0;
        foreach (var token in tokens)
        {
            var row = await read.Operations.GetConfirmTokenAsync(OperationExecutor.HashToken(token), Ct);
            Assert.NotNull(row);
            used += row.UsedAt is null ? 0 : 1;
        }
        Assert.Equal(1, used);
    }

    [Fact]
    public async Task A_key_is_not_claimed_when_its_confirm_token_is_already_used()
    {
        await using var host = await StartModuleAsync();
        var word = $"used-token-{Guid.NewGuid():n}";
        const string path = "test-module/announce";
        var body = new JsonObject { ["word"] = word };
        var token = await DryRunAsync(host.Authoring, path, body);
        var firstKey = $"used-token-first-{Guid.NewGuid():n}";
        var secondKey = $"used-token-second-{Guid.NewGuid():n}";
        (await host.Authoring.PostJson(path, body.DeepClone(), r =>
        {
            r.Headers.Add("Aronia-Confirm-Token", token);
            r.Headers.Add("Idempotency-Key", firstKey);
        })).Expect(HttpStatusCode.OK);
        Assert.Equal(1, Announced(word));

        var repeated = await host.Authoring.PostJson(path, body.DeepClone(), r =>
        {
            r.Headers.Add("Aronia-Confirm-Token", token);
            r.Headers.Add("Idempotency-Key", secondKey);
        });
        repeated.Expect(HttpStatusCode.OK);
        Assert.Equal("true", repeated.Header("Aronia-Repeated"));
        await using (var read = await host.Services.GetRequiredService<IStorage>().BeginReadAsync(Ct))
        {
            Assert.Null(await read.Operations.GetIdempotencyAsync(Actor.LocalDeveloperId, secondKey, host.Clock.GetUtcNow(), Ct));
        }

        var fresh = await DryRunAsync(host.Authoring, path, body);
        (await host.Authoring.PostJson(path, body.DeepClone(), r =>
        {
            r.Headers.Add("Aronia-Confirm-Token", fresh);
            r.Headers.Add("Idempotency-Key", secondKey);
        })).Expect(HttpStatusCode.OK);
        Assert.Equal(2, Announced(word));
    }

    [Fact]
    public async Task A_redelivery_of_an_unknown_delivery_spends_the_key_without_saying_it_may_have_acted()
    {
        await using var host = await Hosts.StartAsync();
        var path = $"webhooks/deliveries/{Guid.NewGuid()}/redeliver";
        var key = $"missing-delivery-{Guid.NewGuid():n}";
        var reply = (await host.Authoring.PostJson(path, null, r => r.Headers.Add("Idempotency-Key", key)))
            .Problem(HttpStatusCode.NotFound, "not_found", "delivery");
        var hint = (string?)reply["hint"];
        Assert.Contains("idempotency key is spent", hint, StringComparison.Ordinal);
        Assert.Contains("new key", hint, StringComparison.Ordinal);
        Assert.DoesNotContain("may already have acted", hint, StringComparison.Ordinal);
        Assert.DoesNotContain("may already have acted", (string?)reply["detail"] ?? "", StringComparison.Ordinal);

        (await host.Authoring.PostJson(path, null, r => r.Headers.Add("Idempotency-Key", key)))
            .Problem(HttpStatusCode.Conflict, "conflict", "concurrentChange");
    }

    [Fact]
    public async Task Testing_an_unknown_webhook_spends_the_key_without_saying_it_may_have_acted()
    {
        await using var host = await Hosts.StartAsync();
        var path = $"webhooks/{Guid.NewGuid()}/test";
        var key = $"missing-webhook-{Guid.NewGuid():n}";
        var reply = (await host.Authoring.PostJson(path, null, r => r.Headers.Add("Idempotency-Key", key)))
            .Problem(HttpStatusCode.NotFound, "not_found", "webhook");
        var hint = (string?)reply["hint"];
        Assert.Contains("idempotency key is spent", hint, StringComparison.Ordinal);
        Assert.Contains("new key", hint, StringComparison.Ordinal);
        Assert.DoesNotContain("may already have acted", hint, StringComparison.Ordinal);
        Assert.DoesNotContain("may already have acted", (string?)reply["detail"] ?? "", StringComparison.Ordinal);

        (await host.Authoring.PostJson(path, null, r => r.Headers.Add("Idempotency-Key", key)))
            .Problem(HttpStatusCode.Conflict, "conflict", "concurrentChange");
    }

    [Fact]
    public async Task A_stale_token_with_a_key_keeps_approval_stale_and_says_the_key_is_spent()
    {
        await using var receiver = await FakeReceiver.StartAsync();
        var started = await StartAsync(receiver);
        await using var host = started.Host;
        var path = $"webhooks/{started.Webhook}/test";
        var token = await DryRunAsync(host.Authoring, path);
        (await host.Authoring.PatchJson($"webhooks/{started.Webhook}", new JsonObject { ["url"] = receiver.Url("renamed") })).Expect(HttpStatusCode.OK);
        var key = $"stale-key-{Guid.NewGuid():n}";
        var reply = (await host.Authoring.PostJson(path, null, r =>
        {
            r.Headers.Add("Aronia-Confirm-Token", token);
            r.Headers.Add("Idempotency-Key", key);
        })).Problem(HttpStatusCode.Conflict, "conflict", "approvalStale");
        var hint = (string?)reply["hint"];
        Assert.Contains("idempotency key is spent", hint, StringComparison.Ordinal);
        Assert.Contains("new key", hint, StringComparison.Ordinal);
        Assert.Contains("confirm token", hint, StringComparison.Ordinal);
        Assert.DoesNotContain("may already have acted", hint, StringComparison.Ordinal);
        Assert.DoesNotContain("may already have acted", (string?)reply["detail"] ?? "", StringComparison.Ordinal);
        Assert.Empty(receiver.Requests);

        (await host.Authoring.PostJson(path, null, r => r.Headers.Add("Idempotency-Key", key)))
            .Problem(HttpStatusCode.Conflict, "conflict", "concurrentChange");
    }

    [Fact]
    public async Task A_missing_webhook_after_a_dry_run_spends_the_key_and_token()
    {
        await using var receiver = await FakeReceiver.StartAsync();
        var started = await StartAsync(receiver);
        await using var host = started.Host;
        var path = $"webhooks/{started.Webhook}/test";
        var token = await DryRunAsync(host.Authoring, path);
        (await host.Authoring.PostJson($"webhooks/{started.Webhook}/delete")).Expect(HttpStatusCode.OK);
        var key = $"deleted-webhook-{Guid.NewGuid():n}";
        var reply = (await host.Authoring.PostJson(path, null, r =>
        {
            r.Headers.Add("Aronia-Confirm-Token", token);
            r.Headers.Add("Idempotency-Key", key);
        })).Problem(HttpStatusCode.NotFound, "not_found", "webhook");
        var hint = (string?)reply["hint"];
        Assert.Contains("idempotency key is spent", hint, StringComparison.Ordinal);
        Assert.Contains("new key", hint, StringComparison.Ordinal);
        Assert.Contains("confirm token", hint, StringComparison.Ordinal);
        Assert.DoesNotContain("may already have acted", hint, StringComparison.Ordinal);
        Assert.DoesNotContain("may already have acted", (string?)reply["detail"] ?? "", StringComparison.Ordinal);
        Assert.Empty(receiver.Requests);

        (await host.Authoring.PostJson(path, null, r => r.Headers.Add("Idempotency-Key", key)))
            .Problem(HttpStatusCode.Conflict, "conflict", "concurrentChange");
    }

    [Fact]
    public async Task Another_actor_with_the_same_key_acts_once_and_gets_its_own_replay()
    {
        await using var receiver = await FakeReceiver.StartAsync();
        var started = await StartAsync(receiver);
        await using var host = started.Host;
        var service = (await host.ExecuteAsync(new Operations.Tokens.CreateToken
        {
            Name = "deploy", Kind = "service", Roles = ["admin"], Scopes = ["admin"],
        })).Secret!;
        using var other = host.CreateAuthoringClient(service);
        var path = $"webhooks/{started.Webhook}/test";
        var key = $"same-key-{Guid.NewGuid():n}";

        var first = (await host.Authoring.PostJson(path, null, r => r.Headers.Add("Idempotency-Key", key))).Expect(HttpStatusCode.OK);
        var firstReplay = (await host.Authoring.PostJson(path, null, r => r.Headers.Add("Idempotency-Key", key))).Expect(HttpStatusCode.OK);
        Assert.Equal("true", firstReplay.Header("Aronia-Idempotent-Replay"));
        Assert.Equal((string?)first.Json["id"], (string?)firstReplay.Json["id"]);

        var second = (await other.PostJson(path, null, r => r.Headers.Add("Idempotency-Key", key))).Expect(HttpStatusCode.OK);
        var secondReplay = (await other.PostJson(path, null, r => r.Headers.Add("Idempotency-Key", key))).Expect(HttpStatusCode.OK);
        Assert.Equal("true", secondReplay.Header("Aronia-Idempotent-Replay"));
        Assert.Equal((string?)second.Json["id"], (string?)secondReplay.Json["id"]);
        Assert.NotEqual((string?)first.Json["id"], (string?)second.Json["id"]);
        Assert.Equal(2, receiver.Requests.Count);
    }

    [Fact]
    public async Task A_cancelled_call_with_only_a_key_leaves_it_spent()
    {
        await using var host = await StartModuleAsync();
        var word = $"cancel-key-{Guid.NewGuid():n}";
        var key = $"cancel-{word}";
        var waiter = AnnounceHandler.Waiters.GetOrAdd(word, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var call = host.Executor.ExecuteAsync(new Announce { Word = word, Wait = true },
            new ExecutionOptions(host.Actor) { IdempotencyKey = key }, cts.Token);
        await waiter.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await call.WaitAsync(TimeSpan.FromSeconds(15), Ct));
        Assert.Equal(0, Announced(word));

        using var retry = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        retry.CancelAfter(TimeSpan.FromSeconds(15));
        var again = await Assert.ThrowsAsync<ProblemException>(() => host.Executor.ExecuteAsync(new Announce { Word = word, Wait = true },
            new ExecutionOptions(host.Actor) { IdempotencyKey = key }, retry.Token)).WaitAsync(TimeSpan.FromSeconds(20), Ct);
        Assert.Equal(("conflict", "concurrentChange"), (again.Problem.Code.WireName(), again.Problem.Reason));
        Assert.Contains("check there", again.Problem.Hint, StringComparison.Ordinal);
        Assert.Equal(0, Announced(word));

        (await host.Authoring.PostJson("test-module/announce", new JsonObject { ["word"] = word },
            r => r.Headers.Add("Idempotency-Key", $"fresh-{word}"))).Expect(HttpStatusCode.OK);
        Assert.Equal(1, Announced(word));
    }

    [Fact]
    public async Task A_non_external_write_with_a_key_opens_no_extra_session()
    {
        var sessions = new StorageCalls();
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
        {
            cms.AddSite<MainSite>().AddSite<DocsSite>();
            cms.Services.AddSingleton<IStorage>(sp => new CountingStorage(TestDb.StorageOf(sp), sessions));
        });
        sessions.Reset();

        (await host.Authoring.PostJson("entries", Entries.Author("Kari"), r => r.Headers.Add("Idempotency-Key", "plain-key"))).Expect(HttpStatusCode.Created);

        // One read for the key's replay, one write for the operation: no claim transaction or statement before it.
        Assert.Equal(1, sessions.Reads);
        Assert.Equal(1, sessions.Writes);

        var replay = await host.Authoring.PostJson("entries", Entries.Author("Kari"), r => r.Headers.Add("Idempotency-Key", "plain-key"));
        replay.Expect(HttpStatusCode.Created);
        Assert.Equal("true", replay.Header("Aronia-Idempotent-Replay"));
        Assert.Equal(2, sessions.Reads);
        Assert.Equal(1, sessions.Writes);
    }
}

internal sealed class StorageCalls
{
    private int _reads;
    private int _writes;

    public int Reads => Volatile.Read(ref _reads);

    public int Writes => Volatile.Read(ref _writes);

    public void Read() => Interlocked.Increment(ref _reads);

    public void Write() => Interlocked.Increment(ref _writes);

    public void Reset()
    {
        Volatile.Write(ref _reads, 0);
        Volatile.Write(ref _writes, 0);
    }
}

internal sealed class CountingStorage(IStorage inner, StorageCalls sessions) : IStorage
{
    public IQueryStore Query => inner.Query;

    public Aronia.Events.IEventLog EventLog => inner.EventLog;

    public bool IsShared => inner.IsShared;

    public bool KeepsCallersThread => inner.KeepsCallersThread;

    public ValueTask MigrateAsync(CancellationToken cancellationToken) => inner.MigrateAsync(cancellationToken);

    public ValueTask<bool> IsMigratedAsync(CancellationToken cancellationToken) => inner.IsMigratedAsync(cancellationToken);

    public bool IsDataError(Exception exception) => inner.IsDataError(exception);

    public bool IsTransient(Exception exception) => inner.IsTransient(exception);

    public bool IsUnavailable(Exception exception) => inner.IsUnavailable(exception);

    public bool IsOutOfLocks(Exception exception) => inner.IsOutOfLocks(exception);

    public bool IsEntriesBusy(Exception exception) => inner.IsEntriesBusy(exception);

    public bool IsStatementTimeout(Exception exception) => inner.IsStatementTimeout(exception);

    public ValueTask<IStorageSession> BeginAsync(CancellationToken cancellationToken)
    {
        sessions.Write();
        return inner.BeginAsync(cancellationToken);
    }

    public ValueTask<IStorageSession> BeginAsync(EntriesTurn? turn, CancellationToken cancellationToken)
    {
        sessions.Write();
        return inner.BeginAsync(turn, cancellationToken);
    }

    public ValueTask<IStorageSession> BeginReadAsync(CancellationToken cancellationToken)
    {
        sessions.Read();
        return inner.BeginReadAsync(cancellationToken);
    }

    public ValueTask<IStorageSession> BeginQueryReadAsync(CancellationToken cancellationToken)
    {
        sessions.Read();
        return inner.BeginQueryReadAsync(cancellationToken);
    }
}
