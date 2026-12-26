using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Operations.Tokens;
using Aronia.TestModel;
using Aronia.Testing;
using Aronia.Webhooks;

namespace Aronia.IntegrationTests;

/// <summary>Where a webhook's headers go, and that a delivery starts nothing in the Authoring API (docs/spec/10-platform.md#webhooks).</summary>
public sealed class WebhookAddressTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<string> WebhookAsync(AroniaTestHost host, string url, JsonObject? headers, string events = "entry.published") =>
        (string)(await host.Authoring.PostJson("webhooks", new JsonObject
        {
            ["name"] = "Receiver", ["url"] = url, ["events"] = new JsonArray(events), ["headers"] = headers,
        })).Expect(HttpStatusCode.Created).Json["webhook"]!["id"]!;

    [Fact]
    public async Task Headers_are_given_again_for_a_url_on_another_server()
    {
        await using var receiver = await FakeReceiver.StartAsync();
        await using var host = await Hosts.StartAsync();
        var webhook = await WebhookAsync(host, "http://127.0.0.1:9/hook", new JsonObject { ["X-Api-Key"] = "for the first" });
        Task<Reply> UpdateAsync(JsonObject change) => host.Authoring.PatchJson($"webhooks/{webhook}", change);

        // The same server: a path, another spelling of the host and the default port change nothing about who gets them.
        (await UpdateAsync(new JsonObject { ["url"] = "http://127.0.0.1:9/other?x=1" })).Expect(HttpStatusCode.OK);
        foreach (var elsewhere in new[] { receiver.Url(), "https://127.0.0.1:9/hook", "http://localhost:9/hook" })
        {
            var refused = (await UpdateAsync(new JsonObject { ["url"] = elsewhere })).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
            Assert.Equal("/headers", (string?)refused["errors"]![0]!["pointer"]);
            Assert.Contains("X-Api-Key", (string)refused["detail"]!, StringComparison.Ordinal);
            Assert.DoesNotContain("for the first", refused.ToJsonString(), StringComparison.Ordinal);
        }

        (await UpdateAsync(new JsonObject { ["url"] = receiver.Url(), ["headers"] = new JsonObject { ["X-Api-Key"] = "for the second" } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"webhooks/{webhook}/test")).Expect(HttpStatusCode.OK);
        Assert.True(receiver.Requests.TryDequeue(out var sent));
        Assert.Equal("for the second", sent.Headers["x-api-key"]);

        // None, and then there is nothing to give again.
        (await UpdateAsync(new JsonObject { ["url"] = "http://127.0.0.1:9/hook", ["headers"] = new JsonObject() })).Expect(HttpStatusCode.OK);
        (await UpdateAsync(new JsonObject { ["url"] = receiver.Url() })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"webhooks/{webhook}/test")).Expect(HttpStatusCode.OK);
        Assert.True(receiver.Requests.TryDequeue(out sent));
        Assert.False(sent.Headers.ContainsKey("x-api-key"));
    }

    [Fact]
    public async Task A_delivery_to_the_authoring_api_starts_nothing_and_records_no_refusal()
    {
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>(), listen: true);
        var viewer = await host.ExecuteAsync(new CreateToken { Name = "Viewer", Kind = "service", Scopes = ["content:read", "content:write"], Roles = ["viewer"] });
        var author = await Entries.CreateAsync(host, Entries.Author("Kari"));
        await WebhookAsync(host, new Uri(host.Address!, $"/api/authoring/v1/entries/{author}/publish").ToString(),
            new JsonObject { ["Authorization"] = "Bearer " + viewer.Secret }, "operation.refused");
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        using var client = host.CreateAuthoringClient(viewer.Secret);
        (await client.PostJson("changesets", new JsonObject { ["title"] = "No" })).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        Assert.Equal(1, await Database.CountEventsAsync(host, "operation.refused"));

        await host.WaitForEventsAsync(Ct);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.webhook_deliveries WHERE last_status IS NOT NULL") == 0)
        {
            Assert.True(DateTime.UtcNow < deadline, "the refusal is delivered");
            await host.Services.GetRequiredService<WebhookDispatcher>().RunAsync(Ct);
            await host.Services.GetRequiredService<WebhookSender>().RunAsync(Ct);
            await Task.Delay(50, Ct);
        }
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.webhook_deliveries WHERE last_status = 400"));
        Assert.Equal(1, await Database.CountEventsAsync(host, "operation.refused"));
    }
}
