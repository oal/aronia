using System.Net;
using System.Text.Json.Nodes;
using Aronia.Operations;
using Aronia.Testing;
using Aronia.TestModel;
using Aronia.Webhooks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Aronia.IntegrationTests;

/// <summary>A webhook header's value is one line of ASCII: another is refused, and nothing is sent with one stored before that was checked.</summary>
public sealed class WebhookHeaderValueTests
{
    private static readonly string[] Refused =
        ["s3cret\r\nX-Extra: 1", "s3cret\nX-Extra: 1", "s3cret\r", "s3cret\n", "\ns3cret", "s3\0cret", "s3\u0001cret", "s3\u007fcret", "s3\u0085cret", "s3crét"];

    private static JsonObject Webhook(string name, string url, string value) => new()
    {
        ["name"] = name,
        ["url"] = url,
        ["events"] = new JsonArray("entry.published"),
        ["headers"] = new JsonObject { ["X-Other"] = "kept", ["X-Key"] = value },
    };

    private static void AssertRefused(Reply reply)
    {
        var problem = reply.Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        Assert.Equal("/headers/X-Key", (string?)Assert.Single(problem["errors"]!.AsArray())!["pointer"]);
        Assert.Contains("X-Key", (string?)problem["detail"], StringComparison.Ordinal);
        Assert.DoesNotContain("s3", problem.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_value_that_a_header_cant_carry_is_refused()
    {
        await using var receiver = await FakeReceiver.StartAsync();
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>());
        foreach (var value in Refused)
        {
            AssertRefused(await host.Authoring.PostJson("webhooks", Webhook("one", receiver.Url(), value)));
        }
        var id = (string)(await host.Authoring.PostJson("webhooks", Webhook("one", receiver.Url(), "a\tb ~!"))).Expect(HttpStatusCode.Created).Json["webhook"]!["id"]!;
        foreach (var value in Refused)
        {
            AssertRefused(await host.Authoring.PatchJson($"webhooks/{id}", new JsonObject { ["headers"] = new JsonObject { ["X-Key"] = value } }));
        }
        (await host.Authoring.PostJson($"webhooks/{id}/test")).Expect(HttpStatusCode.OK);
        var sent = Assert.Single(receiver.Requests);
        Assert.Equal(("a\tb ~!", "kept"), (sent.Headers["x-key"], sent.Headers["x-other"]));
    }

    /// <summary>.NET keeps these for a message's content and leaves them out of a request without a word.</summary>
    [Fact]
    public async Task A_name_that_a_request_cant_carry_is_refused()
    {
        await using var receiver = await FakeReceiver.StartAsync();
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>());
        var id = (string)(await host.Authoring.PostJson("webhooks", Webhook("one", receiver.Url(), "s3cret"))).Expect(HttpStatusCode.Created).Json["webhook"]!["id"]!;
        foreach (var name in new[] { "Content-Language", "Allow", "Expires", "Content-Length", "Content-Encoding", "Content-MD5", "Content-Disposition", "Content-Location", "Content-Range", "Last-Modified", "last-modified" })
        {
            var headers = new JsonObject { ["X-Other"] = "kept", [name] = "s3cret" };
            foreach (var reply in new[]
            {
                await host.Authoring.PostJson("webhooks", new JsonObject { ["name"] = "two", ["url"] = receiver.Url(), ["events"] = new JsonArray("entry.published"), ["headers"] = headers.DeepClone() }),
                await host.Authoring.PatchJson($"webhooks/{id}", new JsonObject { ["headers"] = headers.DeepClone() }),
            })
            {
                var problem = reply.Problem(HttpStatusCode.BadRequest, "usage", "badInput");
                Assert.Equal("/headers", (string?)Assert.Single(problem["errors"]!.AsArray())!["pointer"]);
                Assert.StartsWith($"'{name}' can't be a webhook header: ", (string?)problem["detail"], StringComparison.Ordinal);
                Assert.DoesNotContain("s3", problem.ToJsonString(), StringComparison.Ordinal);
            }
        }
        (await host.Authoring.PostJson($"webhooks/{id}/test")).Expect(HttpStatusCode.OK);
        Assert.Equal("s3cret", Assert.Single(receiver.Requests).Headers["x-key"]);
    }

    [Fact]
    public async Task Nothing_is_sent_while_a_stored_value_cant_be_and_the_delivery_names_the_header()
    {
        await using var receiver = await FakeReceiver.StartAsync();
        using var logs = new CapturingLoggerProvider();
        await using var host = await StartAsync(logs);
        // Postgres stores no NUL in JSON.
        var values = Refused.Where(v => !v.Contains('\0', StringComparison.Ordinal)).ToList();
        var id = "";
        for (var i = 0; i < values.Count; i++)
        {
            id = (string)(await host.Authoring.PostJson("webhooks", Webhook($"old-{i}", receiver.Url(), "s3cret"))).Expect(HttpStatusCode.Created).Json["webhook"]!["id"]!;
            await StoreAsync(host, id, new JsonObject { ["X-Other"] = "kept", ["X-Key"] = values[i] });
            var before = Warnings(logs).Count;
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var delivery = (await host.Authoring.PostJson($"webhooks/{id}/test")).Expect(HttpStatusCode.OK).Json;
                Assert.Equal(("dead", null, null), ((string?)delivery["state"], (int?)delivery["lastStatus"], (string?)delivery["lastResponse"]));
                Assert.Equal("Not sent: the webhook's stored value for 'X-Key' has a control character or a character outside ASCII, which a header can't carry. Set the webhook's headers again.",
                    (string?)delivery["lastError"]);
            }
            Assert.Empty(receiver.Requests);
            // One warning, not one per attempt.
            var warning = Assert.Single(Warnings(logs).Skip(before));
            Assert.Contains("X-Key", warning, StringComparison.Ordinal);
            Assert.DoesNotContain("s3", warning, StringComparison.Ordinal);
        }

        // The error is the core's own text, so an actor that withholds personal data reads it too.
        var shown = (await host.Executor.ExecuteAsync(new ListDeliveries { Webhook = Guid.Parse(id) },
            new ExecutionOptions(Actor.LocalDeveloper("test") with { WithholdsPersonalData = true }), TestContext.Current.CancellationToken)).Items;
        Assert.All(shown, d => Assert.StartsWith("Not sent: the webhook's stored value for 'X-Key' ", d.LastError, StringComparison.Ordinal));

        // It is listed and read, and its other settings change, while the value stays as it is.
        Assert.All((await host.Authoring.GetJson("webhooks")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray(), w => Assert.Contains("X-Key", w!["headers"]!.AsArray().Select(h => (string?)h)));
        (await host.Authoring.GetJson($"webhooks/{id}")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PatchJson($"webhooks/{id}", new JsonObject { ["url"] = receiver.Url("new") })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PatchJson($"webhooks/{id}", new JsonObject { ["headers"] = new JsonObject { ["X-Key"] = "s3cret" } })).Expect(HttpStatusCode.OK);
        Assert.Equal("succeeded", (string?)(await host.Authoring.PostJson($"webhooks/{id}/test")).Expect(HttpStatusCode.OK).Json["state"]);
        var last = Assert.Single(receiver.Requests);
        Assert.Equal(("/new", "s3cret"), (last.Path, last.Headers["x-key"]));
    }

    [Fact]
    public async Task A_stored_name_that_cant_be_sent_is_left_out_and_a_failed_delivery_says_so()
    {
        await using var receiver = await FakeReceiver.StartAsync();
        using var logs = new CapturingLoggerProvider();
        await using var host = await StartAsync(logs);
        var id = (string)(await host.Authoring.PostJson("webhooks", Webhook("old", receiver.Url(), "s3cret"))).Expect(HttpStatusCode.Created).Json["webhook"]!["id"]!;
        await StoreAsync(host, id, new JsonObject { ["X-Key\n"] = "s3cret", ["X-Other"] = "kept", ["Content-Language"] = "s3cret" });

        var sent = (await host.Authoring.PostJson($"webhooks/{id}/test")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(("succeeded", null), ((string?)sent["state"], (string?)sent["lastError"]));
        Assert.True(receiver.Requests.TryDequeue(out var request));
        Assert.Equal("kept", request.Headers["x-other"]);
        Assert.DoesNotContain(request.Headers, h => h.Key is "content-language" or "x-key" || h.Value.Contains("s3", StringComparison.Ordinal));

        receiver.Respond = context =>
        {
            context.Response.StatusCode = 401;
            return Task.CompletedTask;
        };
        const string Error = "HTTP 401 (sent without 'X-Key?', 'Content-Language': a request can't carry a header with that name)";
        Assert.Equal(Error, (string?)(await host.Authoring.PostJson($"webhooks/{id}/test")).Expect(HttpStatusCode.OK).Json["lastError"]);
        var shown = (await host.Executor.ExecuteAsync(new ListDeliveries { Webhook = Guid.Parse(id) },
            new ExecutionOptions(Actor.LocalDeveloper("test") with { WithholdsPersonalData = true }), TestContext.Current.CancellationToken)).Items;
        Assert.Contains(shown, d => d.LastError == Error);

        // One warning for each, whatever the attempts.
        Assert.Equal(2, Warnings(logs).Count);
        Assert.DoesNotContain(Warnings(logs), w => w.Contains("s3", StringComparison.Ordinal));
    }

    private static Task<AroniaTestHost> StartAsync(CapturingLoggerProvider logs) => AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
    {
        cms.AddSite<MainSite>();
        cms.Services.AddSingleton<ILoggerProvider>(logs);
    });

    /// <summary>Headers as an earlier version stored them.</summary>
    private static Task StoreAsync(AroniaTestHost host, string webhook, JsonObject headers) =>
        Database.ExecuteAsync(host, $"UPDATE aronia.webhooks SET headers = '{headers.ToJsonString()}' WHERE id = '{webhook}'");

    private static List<string> Warnings(CapturingLoggerProvider logs) =>
        [.. logs.Entries.Where(e => e.Category.EndsWith("WebhookSender", StringComparison.Ordinal)).Select(e => e.Message)];
}
