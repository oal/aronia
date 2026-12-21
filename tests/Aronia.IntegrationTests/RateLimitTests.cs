using System.Net;
using System.Text.Json.Nodes;
using Example.Model;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Aronia.AspNetCore;
using Aronia.Mcp;
using Aronia.RateLimits;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// Rate limits (M10-A, docs/spec/06-api.md#rate-limits): per API, a request with a valid token counts against its actor
/// and client, one without against its network (an IPv4 address, an IPv6 /64); a refusal is 429 rate_limited/tooManyRequests
/// with Retry-After, every limited response carries RateLimit-Policy and RateLimit, the limits recover when the window
/// passes, loopback, exempt networks and health endpoints aren't limited, development has none unless configured, and the
/// key table stays bounded however many networks send requests.
/// </summary>
public sealed class RateLimitTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly IPAddress Somewhere = IPAddress.Parse("203.0.113.7");
    private static readonly IPAddress Elsewhere = IPAddress.Parse("198.51.100.9");

    private static Task<AroniaTestHost> StartAsync(Dictionary<string, string?> limits, Action<Hosting.AroniaBuilder>? configure = null)
    {
        var configuration = new Dictionary<string, string?> { ["Aronia:RateLimits:Enabled"] = "true" };
        foreach (var (key, value) in limits)
        {
            configuration["Aronia:RateLimits:" + key] = value;
        }
        return AroniaTestHost.StartAsync<ExampleModel>(cms => (configure ?? (_ => { }))(cms.AddSite<MainSite>()), configuration: configuration);
    }

    private static async Task<HttpResponseMessage> GetAsync(HttpClient client, string url, string? token = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (token is not null)
        {
            request.Headers.Authorization = new("Bearer", token);
        }
        return await client.SendAsync(request, Ct);
    }

    [Fact]
    public async Task Anonymous_requests_are_limited_per_network_and_recover_when_the_window_passes()
    {
        await using var host = await StartAsync(new() { ["Query:PerNetwork"] = "3" });
        host.RemoteAddress = Somewhere;
        for (var i = 0; i < 3; i++)
        {
            var ok = await GetAsync(host.Query, "entries?site=main");
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
            // The network's limit, and its prefix's (an IPv4 /24 here, 16 times as many).
            Assert.Equal("\"query.network\";q=3;w=60, \"query.prefix\";q=48;w=60", ok.Headers.GetValues("RateLimit-Policy").Single());
            Assert.StartsWith($"\"query.network\";r={2 - i};t=", ok.Headers.GetValues("RateLimit").Single(), StringComparison.Ordinal);
        }
        var refused = await GetAsync(host.Query, "entries?site=main");
        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        var problem = JsonNode.Parse(await refused.Content.ReadAsStringAsync(Ct))!;
        Assert.Equal("rate_limited", (string?)problem["code"]);
        Assert.Equal("tooManyRequests", (string?)problem["reason"]);
        var retryAfter = int.Parse(refused.Headers.GetValues("Retry-After").Single(), System.Globalization.CultureInfo.InvariantCulture);
        Assert.InRange(retryAfter, 1, 60);
        Assert.StartsWith("\"query.network\";r=0;", refused.Headers.GetValues("RateLimit").Single(), StringComparison.Ordinal);
        Assert.True(refused.Headers.CacheControl!.NoStore);

        // Another network has its own count; health endpoints, the Authoring API (another API) and loopback aren't held back.
        host.RemoteAddress = Elsewhere;
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(host.Query, "entries?site=main")).StatusCode);
        host.RemoteAddress = Somewhere;
        using var health = new HttpClient(host.CreateHandler()) { BaseAddress = new Uri(host.Query.BaseAddress!, "/") };
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await health.GetAsync("health/live", Ct)).StatusCode);
        }
        host.RemoteAddress = IPAddress.Loopback;
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(host.Query, "entries?site=main")).StatusCode);

        // After the window (Retry-After), the network may send again.
        host.RemoteAddress = Somewhere;
        host.Clock.Advance(TimeSpan.FromSeconds(retryAfter));
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(host.Query, "entries?site=main")).StatusCode);
    }

    [Fact]
    public async Task An_IPv6_network_is_its_64_and_exempt_networks_arent_limited()
    {
        await using var host = await StartAsync(new() { ["Query:PerNetwork"] = "2", ["ExemptNetworks:0"] = "192.0.2.0/24" });
        // Two addresses in one /64 share a count; another /64 has its own.
        host.RemoteAddress = IPAddress.Parse("2001:db8:1:2::1");
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(host.Query, "entries?site=main")).StatusCode);
        host.RemoteAddress = IPAddress.Parse("2001:db8:1:2:ffff::9");
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(host.Query, "entries?site=main")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await GetAsync(host.Query, "entries?site=main")).StatusCode);
        host.RemoteAddress = IPAddress.Parse("2001:db8:1:3::1");
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(host.Query, "entries?site=main")).StatusCode);
        // An IPv4-mapped address is its IPv4 address.
        host.RemoteAddress = IPAddress.Parse("203.0.113.50");
        await GetAsync(host.Query, "entries?site=main");
        await GetAsync(host.Query, "entries?site=main");
        host.RemoteAddress = IPAddress.Parse("::ffff:203.0.113.50");
        Assert.Equal(HttpStatusCode.TooManyRequests, (await GetAsync(host.Query, "entries?site=main")).StatusCode);
        // An exempt network: no limit and no headers.
        host.RemoteAddress = IPAddress.Parse("192.0.2.10");
        for (var i = 0; i < 5; i++)
        {
            var exempt = await GetAsync(host.Query, "entries?site=main");
            Assert.Equal(HttpStatusCode.OK, exempt.StatusCode);
            Assert.False(exempt.Headers.Contains("RateLimit"));
        }
    }

    [Fact]
    public async Task Tokens_count_against_their_actor_and_client_and_made_up_tokens_against_the_network()
    {
        await using var host = await StartAsync(new() { ["Authoring:PerActor"] = "4", ["Authoring:PerClient"] = "6", ["Authoring:PerNetwork"] = "2" });
        var first = (await host.ExecuteAsync(new Operations.Tokens.CreateToken { Name = "One", Scopes = ["admin"], Client = "deploy-bot" })).Secret;
        var second = (await host.ExecuteAsync(new Operations.Tokens.CreateToken { Name = "Two", Scopes = ["admin"], Client = "deploy-bot" })).Secret;
        var other = (await host.ExecuteAsync(new Operations.Tokens.CreateToken { Name = "Three", Scopes = ["admin"] })).Secret;
        host.RemoteAddress = Somewhere;

        // Made-up tokens count against the network (2), and once it has nothing left, a real token not seen yet is refused too.
        Assert.Equal(HttpStatusCode.Unauthorized, (await GetAsync(host.Authoring, "meta", "aru_madeUpTokenNumberOne")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await GetAsync(host.Authoring, "meta", "aru_madeUpTokenNumberTwo")).StatusCode);
        var blocked = await GetAsync(host.Authoring, "meta", "aru_madeUpTokenNumberThree");
        Assert.Equal(HttpStatusCode.TooManyRequests, blocked.StatusCode);
        // A refusal carries the Authoring API's security headers too (09).
        Assert.Equal("default-src 'none'; frame-ancestors 'none'", string.Join("", blocked.Headers.GetValues("Content-Security-Policy")));
        Assert.Equal("nosniff", string.Join("", blocked.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal(HttpStatusCode.TooManyRequests, (await GetAsync(host.Authoring, "meta", first)).StatusCode);

        // From another network: a valid token counts against its actor (the user: both tokens) and its client, not the network.
        host.RemoteAddress = Elsewhere;
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(host.Authoring, "meta", first)).StatusCode);
        var ok = await GetAsync(host.Authoring, "meta", first);
        Assert.Equal("\"authoring.actor\";q=4;w=60, \"authoring.client\";q=6;w=60", ok.Headers.GetValues("RateLimit-Policy").Single());
        Assert.StartsWith("\"authoring.actor\";r=2;", ok.Headers.GetValues("RateLimit").Single(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(host.Authoring, "meta", second)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(host.Authoring, "meta", second)).StatusCode);
        var actorDone = await GetAsync(host.Authoring, "meta", second);
        Assert.Equal(HttpStatusCode.TooManyRequests, actorDone.StatusCode);
        Assert.Contains("authoring.actor", JsonNode.Parse(await actorDone.Content.ReadAsStringAsync(Ct))!["detail"]!.GetValue<string>(), StringComparison.Ordinal);
        // The anonymous network count from here is untouched: made-up tokens still get their answer.
        Assert.Equal(HttpStatusCode.Unauthorized, (await GetAsync(host.Authoring, "meta", "aru_madeUpTokenNumberFour")).StatusCode);

        // The window passes: everyone recovers.
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(host.Authoring, "meta", first)).StatusCode);
        host.RemoteAddress = Somewhere;
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(host.Authoring, "meta", other)).StatusCode);
    }

    [Fact]
    public async Task GraphQL_identity_and_MCP_have_their_own_limits()
    {
        await using var host = await StartAsync(new() { ["GraphQL:PerNetwork"] = "1", ["Identity:PerNetwork"] = "1", ["Mcp:PerNetwork"] = "1" }, c => c.AddMcp());
        host.RemoteAddress = Somewhere;
        // GraphQL is counted apart from the rest of the Query API, and refuses in GraphQL's error shape.
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(host.Query, "graphql?query=" + Uri.EscapeDataString("{ __typename }"))).StatusCode);
        var graphql = await GetAsync(host.Query, "graphql?query=" + Uri.EscapeDataString("{ __typename }"));
        Assert.Equal(HttpStatusCode.TooManyRequests, graphql.StatusCode);
        Assert.Equal("tooManyRequests", (string?)JsonNode.Parse(await graphql.Content.ReadAsStringAsync(Ct))!["errors"]![0]!["extensions"]!["reason"]);
        Assert.StartsWith("\"graphql.network\"", graphql.Headers.GetValues("RateLimit-Policy").Single(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(host.Query, "entries?site=main")).StatusCode);

        // The OAuth and sign-in endpoints.
        using var root = new HttpClient(host.CreateHandler()) { BaseAddress = new Uri(host.Query.BaseAddress!, "/") };
        Assert.Equal(HttpStatusCode.OK, (await root.GetAsync(".well-known/oauth-authorization-server", Ct)).StatusCode);
        var identity = await root.GetAsync(".well-known/oauth-authorization-server", Ct);
        Assert.Equal(HttpStatusCode.TooManyRequests, identity.StatusCode);
        Assert.StartsWith("\"identity.network\"", identity.Headers.GetValues("RateLimit-Policy").Single(), StringComparison.Ordinal);

        // MCP counts before the token is checked: a second request without one is refused, not challenged.
        async Task<HttpResponseMessage> McpAsync()
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "mcp")
            {
                Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"ping"}""", System.Text.Encoding.UTF8, "application/json"),
            };
            request.Headers.Accept.ParseAdd("application/json");
            request.Headers.Accept.ParseAdd("text/event-stream");
            return await root.SendAsync(request, Ct);
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await McpAsync()).StatusCode);
        var mcp = await McpAsync();
        Assert.Equal(HttpStatusCode.TooManyRequests, mcp.StatusCode);
        Assert.StartsWith("\"mcp.network\"", mcp.Headers.GetValues("RateLimit-Policy").Single(), StringComparison.Ordinal);
    }

    /// <summary>A module's endpoint counted against the assistant policy, as <c>Aronia.Assistant</c>'s turn endpoint is (M22-B).</summary>
    private sealed class AssistantLikeEndpoint : IAroniaEndpoints
    {
        public void Map(Microsoft.AspNetCore.Routing.IEndpointRouteBuilder endpoints) =>
            Microsoft.AspNetCore.Builder.EndpointRouteBuilderExtensions.MapPost(endpoints, "/test/assistant/turns", () => Microsoft.AspNetCore.Http.Results.Ok())
                .RequireRateLimit(RateLimitPolicies.Assistant);
    }

    [Fact]
    public async Task The_assistant_policy_counts_turns_per_person_apart_from_the_Authoring_API()
    {
        Assert.Equal(20, new RateLimitOptions().Assistant.PerActor);
        await using var host = await StartAsync(new() { ["Assistant:PerActor"] = "2", ["Assistant:PerNetwork"] = "1" },
            c => c.Services.AddSingleton<IAroniaEndpoints, AssistantLikeEndpoint>());
        var first = (await host.ExecuteAsync(new Operations.Tokens.CreateToken { Name = "One", Scopes = ["admin"], Client = "aronia-admin" })).Secret;
        var second = (await host.ExecuteAsync(new Operations.Tokens.CreateToken { Name = "Two", Scopes = ["admin"] })).Secret;
        host.RemoteAddress = Somewhere;
        using var turns = new HttpClient(host.CreateHandler()) { BaseAddress = new Uri(host.Query.BaseAddress!, "/test/assistant/") };
        async Task<HttpResponseMessage> TurnAsync(string? token)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "turns");
            if (token is not null)
            {
                request.Headers.Authorization = new("Bearer", token);
            }
            return await turns.SendAsync(request, Ct);
        }

        // Per person (the user, whichever of their tokens), and not per client: the policy names no client limit.
        var ok = await TurnAsync(first);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal("\"assistant.actor\";q=2;w=60", ok.Headers.GetValues("RateLimit-Policy").Single());
        Assert.Equal(HttpStatusCode.OK, (await TurnAsync(second)).StatusCode);
        var refused = await TurnAsync(first);
        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        Assert.Contains("assistant.actor", JsonNode.Parse(await refused.Content.ReadAsStringAsync(Ct))!["detail"]!.GetValue<string>(), StringComparison.Ordinal);
        // The Authoring API counts apart.
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(host.Authoring, "meta", first)).StatusCode);
        // Without a token the network counts (one here).
        Assert.Equal(HttpStatusCode.OK, (await TurnAsync(null)).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await TurnAsync(null)).StatusCode);
        // The window passes.
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(HttpStatusCode.OK, (await TurnAsync(first)).StatusCode);
    }

    [Fact]
    public async Task Development_has_no_limits_unless_configured()
    {
        await using var host = await AroniaTestHost.StartAsync<ExampleModel>(cms => cms.AddSite<MainSite>(), configuration: new Dictionary<string, string?>
        {
            ["Aronia:RateLimits:Query:PerNetwork"] = "1",
        });
        host.RemoteAddress = Somewhere;
        for (var i = 0; i < 3; i++)
        {
            var response = await GetAsync(host.Query, "entries?site=main");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.False(response.Headers.Contains("RateLimit-Policy"));
        }
        Assert.False(host.Services.GetRequiredService<RateLimiter>().Enabled);
    }

    [Fact]
    public void The_key_table_stays_bounded_however_many_networks_send_requests()
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(AroniaTestHost.DefaultStart);
        var limiter = new RateLimiter(new RateLimitOptions { MaxKeys = 100, OverflowBuckets = 16, Query = new() { PerNetwork = 3 } }, clock, enabledByDefault: true);
        // The first networks are counted exactly.
        for (var i = 0; i < 3; i++)
        {
            Assert.True(limiter.TryAcquire(RateLimitPolicies.Query, [RateLimitKey.Network("10.0.0.1")]).Allowed);
        }
        Assert.False(limiter.TryAcquire(RateLimitPolicies.Query, [RateLimitKey.Network("10.0.0.1")]).Allowed);
        // A flood of addresses: the table holds MaxKeys exactly and the rest share the overflow counters.
        for (var i = 0; i < 20_000; i++)
        {
            limiter.TryAcquire(RateLimitPolicies.Query, [RateLimitKey.Network($"198.18.{i / 256 % 256}.{i % 256}#{i}")]);
        }
        var (keys, overflow) = limiter.Size(RateLimitPolicies.Query, RateLimitKind.Network);
        Assert.Equal(100, keys);
        Assert.InRange(overflow, 1, 16);
        // The exact key is still limited (it wasn't evicted by the flood within its window).
        Assert.False(limiter.TryAcquire(RateLimitPolicies.Query, [RateLimitKey.Network("10.0.0.1")]).Allowed);
        // A new window sweeps what has passed: a new network is counted exactly again, and the old one recovered.
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.True(limiter.TryAcquire(RateLimitPolicies.Query, [RateLimitKey.Network("10.0.0.2")]).Allowed);
        Assert.True(limiter.TryAcquire(RateLimitPolicies.Query, [RateLimitKey.Network("10.0.0.1")]).Allowed);
        Assert.True(limiter.Size(RateLimitPolicies.Query, RateLimitKind.Network).Keys <= 100);
        // Check never counts.
        for (var i = 0; i < 10; i++)
        {
            Assert.True(limiter.Check(RateLimitPolicies.Query, [RateLimitKey.Network("10.0.0.3")]).Allowed);
        }
    }

    [Fact]
    public async Task Exempt_networks_must_parse()
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var problems = new RateLimitOptions { ExemptNetworks = ["10.0.0.0/33"] }.Problems();
        Assert.Contains(problems, p => p.Contains("ExemptNetworks has '10.0.0.0/33'", StringComparison.Ordinal));
        var refused = await Assert.ThrowsAsync<Hosting.AroniaStartupException>(() => StartAsync(new() { ["ExemptNetworks:0"] = "10.0.0.0/33" }));
        Assert.Contains("Aronia:RateLimits:ExemptNetworks has '10.0.0.0/33'", refused.Message, StringComparison.Ordinal);
        var limiter = new RateLimiter(new RateLimitOptions { ExemptNetworks = ["10.0.0.0/8"], ExemptLoopback = false }, clock, true);
        Assert.True(limiter.IsExempt(IPAddress.Parse("10.1.2.3")));
        Assert.False(limiter.IsExempt(IPAddress.Loopback));
        Assert.Equal("2001:db8:1:2::/64", ClientNetwork.Of(IPAddress.Parse("2001:db8:1:2:3:4:5:6")));
        Assert.Equal("203.0.113.1", ClientNetwork.Of(IPAddress.Parse("::ffff:203.0.113.1")));
    }

    [Fact]
    public async Task The_first_refused_anonymous_Query_API_reader_is_logged_once_with_the_address_and_fix()
    {
        var logs = new CapturingLoggerProvider();
        await using var host = await StartAsync(new() { ["Query:PerNetwork"] = "1" }, cms => cms.Services.AddSingleton<ILoggerProvider>(logs));
        host.RemoteAddress = Somewhere;
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(host.Query, "entries?site=main")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await GetAsync(host.Query, "entries?site=main")).StatusCode);
        var warnings = logs.Entries.Where(e => e.Level == LogLevel.Warning && e.Message.Contains("anonymous Query API request", StringComparison.Ordinal)).ToList();
        var warning = Assert.Single(warnings).Message;
        Assert.Contains(Somewhere.ToString(), warning, StringComparison.Ordinal);
        Assert.Contains("Aronia:RateLimits:ExemptNetworks", warning, StringComparison.Ordinal);
        Assert.Contains("read token", warning, StringComparison.Ordinal);
        // More refusals from the same or another address don't add to the log.
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(host.Query, "entries?site=main")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await GetAsync(host.Query, "entries?site=main")).StatusCode);
        host.RemoteAddress = Elsewhere;
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(host.Query, "entries?site=main")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await GetAsync(host.Query, "entries?site=main")).StatusCode);
        Assert.Single(logs.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("anonymous Query API request", StringComparison.Ordinal));
    }
}
