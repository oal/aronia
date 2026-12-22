using System.Net;
using System.Text.Json.Nodes;
using Aronia.Testing;
using Aronia.TestModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Aronia.IntegrationTests;

/// <summary>A webhook header's value is one line of ASCII: another is refused, and one stored before that was checked isn't sent.</summary>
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

    private static string[] HeaderNames(FakeReceiver.Received request) => [.. request.Headers.Keys.Order(StringComparer.Ordinal)];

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

    [Fact]
    public async Task A_stored_value_that_a_header_cant_carry_isnt_sent_and_the_log_names_the_header()
    {
        await using var receiver = await FakeReceiver.StartAsync();
        using var logs = new CapturingLoggerProvider();
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
        {
            cms.AddSite<MainSite>();
            cms.Services.AddSingleton<ILoggerProvider>(logs);
        });
        var id = (string)(await host.Authoring.PostJson("webhooks", Webhook("old", receiver.Url(), "s3cret"))).Expect(HttpStatusCode.Created).Json["webhook"]!["id"]!;
        (await host.Authoring.PostJson($"webhooks/{id}/test")).Expect(HttpStatusCode.OK);
        Assert.True(receiver.Requests.TryDequeue(out var clean));
        var without = HeaderNames(clean).Where(n => n != "x-key");
        Assert.Empty(Warnings());

        // Postgres stores no NUL in JSON.
        foreach (var value in Refused.Where(v => !v.Contains('\0', StringComparison.Ordinal)))
        {
            var stored = new JsonObject { ["X-Other"] = "kept", ["X-Key"] = value }.ToJsonString();
            await Database.ExecuteAsync(host, $"UPDATE aronia.webhooks SET headers = '{stored}'");
            var before = Warnings().Count;
            var delivery = (await host.Authoring.PostJson($"webhooks/{id}/test")).Expect(HttpStatusCode.OK).Json;
            Assert.Equal("succeeded", (string?)delivery["state"]);
            Assert.True(receiver.Requests.TryDequeue(out var sent));
            Assert.Equal(without, HeaderNames(sent));
            Assert.Equal(("kept", clean.Path), (sent.Headers["x-other"], sent.Path));
            Assert.Empty(receiver.Requests);
            var warning = Assert.Single(Warnings().Skip(before));
            Assert.Contains("X-Key", warning, StringComparison.Ordinal);
            Assert.DoesNotContain("s3", warning, StringComparison.Ordinal);
        }

        // It is listed and read, and its other settings change, while the value stays as it is.
        Assert.Contains("X-Key", (await host.Authoring.GetJson("webhooks")).Expect(HttpStatusCode.OK).Json["items"]![0]!["headers"]!.AsArray().Select(h => (string?)h));
        (await host.Authoring.GetJson($"webhooks/{id}")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PatchJson($"webhooks/{id}", new JsonObject { ["url"] = receiver.Url("new") })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PatchJson($"webhooks/{id}", new JsonObject { ["headers"] = new JsonObject { ["X-Key"] = "s3cret" } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"webhooks/{id}/test")).Expect(HttpStatusCode.OK);
        var last = Assert.Single(receiver.Requests);
        Assert.Equal(("/new", "s3cret"), (last.Path, last.Headers["x-key"]));

        List<string> Warnings() => [.. logs.Entries.Where(e => e.Category.EndsWith("WebhookSender", StringComparison.Ordinal)).Select(e => e.Message)];
    }
}
