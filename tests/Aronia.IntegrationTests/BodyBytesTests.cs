using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.RateLimits;

namespace Aronia.IntegrationTests;

/// <summary>What one actor's request bodies may hold at once, over the Authoring API and MCP together (docs/spec/06-api.md#rate-limits).</summary>
public sealed partial class RemoteMcpTests
{
    private const string AuthoringEntries = "/api/authoring/v1/entries";

    private static async Task HoldsAsync(Setup setup, string actor, long bytes)
    {
        var limiter = setup.Host.Services.GetRequiredService<RateLimiter>();
        for (var i = 0; i < 500 && limiter.BodyBytes(actor) != bytes; i++)
        {
            await Task.Delay(10, Ct);
        }
        Assert.Equal(bytes, limiter.BodyBytes(actor));
    }

    [Fact]
    public async Task No_limit_on_bodies_in_flight_is_zero_and_a_negative_one_is_refused()
    {
        Assert.NotEmpty(new RateLimitOptions { BodyBytesPerActor = -1 }.Problems());
        await using var setup = await StartAsync(extra: new()
        {
            ["Aronia:RateLimits:Enabled"] = "true", ["Aronia:RateLimits:ExemptLoopback"] = "false", ["Aronia:RateLimits:BodyBytesPerActor"] = "0",
        });
        var limiter = setup.Host.Services.GetRequiredService<RateLimiter>();
        Assert.True(limiter.Enabled);
        Assert.True(limiter.TryHoldBody("kari@example.com", long.MaxValue));
        Assert.True(limiter.TryHoldBody("kari@example.com", long.MaxValue));
        (await setup.Host.Authoring.PostJson("entries", Entries.Author("Per" + new string('r', 100)))).Expect(HttpStatusCode.Created);
    }

    [Fact]
    public async Task One_persons_request_bodies_are_counted_as_they_arrive_over_both_apis_until_their_requests_end()
    {
        const string Kari = "kari@example.com";
        await using var setup = await StartAsync(extra: new()
        {
            ["Aronia:RateLimits:Enabled"] = "true", ["Aronia:RateLimits:ExemptLoopback"] = "false", ["Aronia:RateLimits:BodyBytesPerActor"] = "20000",
        });
        var host = setup.Host;
        using var browser = new Browser();
        var mcp = (string)(await SignInAsync(setup, browser)).Tokens["access_token"]!;
        var token = await TokenForAsync(setup, Kari);
        var spaces = Encoding.ASCII.GetBytes(new string(' ', 15_000));
        const string Accept = "application/json, text/event-stream";
        var hello = """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"t","version":"1"}}}""" + new string(' ', 8_000);

        using var gone = await HeldRequest.StartAsync(host, "POST", AuthoringEntries, token, Ct);
        await gone.SendAsync(spaces, Ct);
        await HoldsAsync(setup, Kari, 15_000);

        // Over the other API, as the same person: too much together.
        using (var over = await HeldRequest.StartAsync(host, "POST", "/mcp", mcp, Ct, accept: Accept))
        {
            var (status, text) = await over.FinishAsync(hello, Ct);
            Assert.True(status == HttpStatusCode.TooManyRequests, text);
            Assert.Contains("\"tooManyBytes\"", text, StringComparison.Ordinal);
            Assert.Contains("Retry-After: 1", text, StringComparison.Ordinal);
        }
        await HoldsAsync(setup, Kari, 15_000);
        // What is small enough goes on, and others aren't held back.
        (await host.Authoring.PostJson("entries", Entries.Author("Per" + new string('r', 100)))).Expect(HttpStatusCode.Created);

        // Its client goes away: nothing is held any more, and the same call works.
        gone.Dispose();
        await HoldsAsync(setup, Kari, 0);
        using (var again = await HeldRequest.StartAsync(host, "POST", "/mcp", mcp, Ct, accept: Accept))
        {
            var (status, text) = await again.FinishAsync(hello, Ct);
            Assert.True(status == HttpStatusCode.OK, text);
        }
        await HoldsAsync(setup, Kari, 0);

        // Answered, refused by a rule, or too large by itself: each gives back what it held.
        using (var made = await HeldRequest.StartAsync(host, "POST", AuthoringEntries, token, Ct))
        {
            await made.SendAsync(spaces, Ct);
            Assert.Equal(HttpStatusCode.Created, (await made.FinishAsync(Entries.Author("Ada").ToJsonString(), Ct)).Status);
        }
        using (var large = await HeldRequest.StartAsync(host, "POST", AuthoringEntries, token, Ct))
        {
            await large.SendAsync(spaces, Ct);
            var (status, text) = await large.FinishAsync(new string(' ', 10_000), Ct);
            Assert.True(status == HttpStatusCode.BadRequest, text);
            Assert.Contains("\"tooComplex\"", text, StringComparison.Ordinal);
        }
        await HoldsAsync(setup, Kari, 0);
    }
}
