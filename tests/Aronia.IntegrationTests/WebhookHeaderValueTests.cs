using System.Net;
using System.Text.Json.Nodes;
using Aronia.Operations;
using Aronia.Testing;
using Aronia.TestModel;
using Aronia.Webhooks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Aronia.IntegrationTests;

/// <summary>A webhook header's value is one line of ASCII: another is refused.</summary>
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

    /// <summary>
    /// No operation stores such a value, but .NET writes a line break in a header as it is, and what follows it would be a header of its
    /// own. So the sender checks too, and the value, which may be a secret, stays out of the delivery, the webhook and the log.
    /// </summary>
    [Fact]
    public async Task A_value_written_past_the_rules_never_goes_out_as_a_header_of_its_own()
    {
        await using var receiver = await FakeReceiver.StartAsync();
        using var logs = new CapturingLoggerProvider();
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
        {
            cms.AddSite<MainSite>();
            cms.Services.AddSingleton<ILoggerProvider>(logs);
        });
        var id = (string)(await host.Authoring.PostJson("webhooks", Webhook("one", receiver.Url(), "s3cret"))).Expect(HttpStatusCode.Created).Json["webhook"]!["id"]!;
        // Postgres stores no NUL in JSON.
        foreach (var value in Refused.Where(v => !v.Contains('\0', StringComparison.Ordinal)))
        {
            var headers = new JsonObject { ["X-Other"] = "kept", ["X-Key"] = value };
            await Database.ExecuteAsync(host, $"UPDATE aronia.webhooks SET headers = '{headers.ToJsonString()}' WHERE id = '{id}'");
            var delivery = (await host.Authoring.PostJson($"webhooks/{id}/test")).Expect(HttpStatusCode.OK).Json;
            Assert.Equal(("dead", null), ((string?)delivery["state"], (int?)delivery["lastStatus"]));
            Assert.StartsWith("Not sent: ", (string?)delivery["lastError"], StringComparison.Ordinal);
        }
        Assert.Empty(receiver.Requests);
        foreach (var path in new[] { "webhooks", $"webhooks/{id}", $"webhooks/{id}/deliveries?payloads=true" })
        {
            Assert.DoesNotContain("s3", (await host.Authoring.GetJson(path)).Expect(HttpStatusCode.OK).Json.ToJsonString(), StringComparison.Ordinal);
        }
        Assert.DoesNotContain(logs.Entries, e => e.Message.Contains("s3", StringComparison.Ordinal));
    }
}
