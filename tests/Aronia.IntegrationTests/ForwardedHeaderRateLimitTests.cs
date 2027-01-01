using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Aronia.AspNetCore;
using Aronia.Hosting;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// The rate limiter against forwarding headers (docs/spec/06-api.md#rate-limits, 09's web hardening), outside
/// development where the limits are on: a client that isn't a known proxy can't become another client, or get away from
/// its limit, by sending or rotating <c>X-Forwarded-For</c> or <c>Forwarded</c>; behind a configured proxy each client
/// counts as itself, and what a client prepends to the proxy's chain is ignored.
/// </summary>
public sealed class ForwardedHeaderRateLimitTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly IPAddress Attacker = IPAddress.Parse("203.0.113.7");
    private static readonly IPAddress Victim = IPAddress.Parse("198.51.100.9");
    private static readonly IPAddress Proxy = IPAddress.Parse("10.0.0.10");

    private static Task<AroniaTestHost> StartAsync(string? knownProxies = null, string? knownNetworks = null, ILoggerProvider? logs = null,
        IReadOnlyDictionary<string, string?>? extra = null, Action<AroniaBuilder>? configure = null)
    {
        var configuration = new Dictionary<string, string?>
        {
            ["Aronia:Environment"] = "staging",
            ["Aronia:Authoring:DevelopmentToken"] = null,
            ["Aronia:Identity:Issuer"] = "https://cms.example.com",
            ["Aronia:RateLimits:Query:PerNetwork"] = "3",
            ["Aronia:RateLimits:Authoring:PerNetwork"] = "3",
            // Prefixes far above the networks, so the per-network limit is the one that bites.
            ["Aronia:RateLimits:PrefixFactor"] = "100",
            ["Aronia:ForwardedHeaders:KnownProxies:0"] = knownProxies,
            ["Aronia:ForwardedHeaders:KnownNetworks:0"] = knownNetworks,
        };
        foreach (var (key, value) in extra ?? new Dictionary<string, string?>())
        {
            configuration[key] = value;
        }
        return AroniaTestHost.StartAsync<Example.Model.ExampleModel>(cms =>
        {
            cms.AddSite<Example.Model.MainSite>();
            configure?.Invoke(cms);
            if (logs is not null)
            {
                cms.Services.AddSingleton(logs);
            }
        }, configuration: configuration);
    }

    private static async Task<HttpResponseMessage> GetAsync(HttpClient client, string url, string? forwardedFor = null, string? forwarded = null, string? token = null, string? forwardedProto = null, string? forwardedHost = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (forwardedFor is not null)
        {
            request.Headers.TryAddWithoutValidation("X-Forwarded-For", forwardedFor);
        }
        if (forwarded is not null)
        {
            request.Headers.TryAddWithoutValidation("Forwarded", forwarded);
        }
        if (forwardedProto is not null)
        {
            request.Headers.TryAddWithoutValidation("X-Forwarded-Proto", forwardedProto);
        }
        if (forwardedHost is not null)
        {
            request.Headers.TryAddWithoutValidation("X-Forwarded-Host", forwardedHost);
        }
        if (token is not null)
        {
            request.Headers.Authorization = new("Bearer", token);
        }
        return await client.SendAsync(request, Ct);
    }

    /// <summary>Spoofed headers of every shape a client might try: other addresses, both families, chains, junk.</summary>
    private static readonly (string? ForwardedFor, string? Forwarded)[] Spoofs =
    [
        ("198.51.100.9", null),
        ("192.0.2.1, 192.0.2.2", null),
        (null, "for=192.0.2.3"),
        (null, "for=\"[2001:db8::1]:4711\";proto=https, for=192.0.2.4"),
        ("2001:db8:1::5", "for=unknown"),
        ("not-an-address", "for=_hidden"),
        ("127.0.0.1", "for=127.0.0.1"),
        ("10.0.0.10", null),
    ];

    [Fact]
    public async Task Without_a_known_proxy_rotating_forwarding_headers_neither_escapes_the_limit_nor_spends_anyone_elses()
    {
        await using var host = await StartAsync();
        host.RemoteAddress = Attacker;
        var answered = new List<HttpStatusCode>();
        foreach (var (xff, fwd) in Spoofs)
        {
            answered.Add((await GetAsync(host.Query, "entries?site=main", xff, fwd)).StatusCode);
        }
        // Three allowed, then the attacker's own network is out, whatever the headers say.
        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.OK], answered.Take(3));
        Assert.All(answered.Skip(3), s => Assert.Equal(HttpStatusCode.TooManyRequests, s));
        var refused = await GetAsync(host.Query, "entries?site=main", "192.0.2.99");
        Assert.StartsWith("\"query.network\"", refused.Headers.GetValues("RateLimit-Policy").Single(), StringComparison.Ordinal);

        // The address the attacker named (the victim's) has all its requests.
        host.RemoteAddress = Victim;
        var victim = await GetAsync(host.Query, "entries?site=main");
        Assert.Equal(HttpStatusCode.OK, victim.StatusCode);
        Assert.StartsWith("\"query.network\";r=2;", victim.Headers.GetValues("RateLimit").Single(), StringComparison.Ordinal);

        // The same on the Authoring API with made-up tokens (each one a lookup the network pays for), and the attacker's
        // loopback-looking headers never make it exempt.
        host.RemoteAddress = Attacker;
        var authoring = new List<HttpStatusCode>();
        for (var i = 0; i < 6; i++)
        {
            authoring.Add((await GetAsync(host.Authoring, "meta", forwardedFor: $"127.0.0.{i + 1}", forwarded: "for=::1", token: $"aru_madeup{i}")).StatusCode);
        }
        Assert.Equal([HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized], authoring.Take(3));
        Assert.All(authoring.Skip(3), s => Assert.Equal(HttpStatusCode.TooManyRequests, s));
    }

    [Fact]
    public async Task Outside_development_a_loopback_client_is_counted_and_forwarding_headers_dont_change_that()
    {
        await using var host = await StartAsync();
        host.RemoteAddress = IPAddress.Loopback;
        var answered = new List<HttpStatusCode>();
        for (var i = 0; i < 5; i++)
        {
            answered.Add((await GetAsync(host.Query, "entries?site=main", i % 2 == 0 ? $"192.0.2.{i}" : null)).StatusCode);
        }
        Assert.Equal(3, answered.Count(s => s == HttpStatusCode.OK));
        Assert.Equal(2, answered.Count(s => s == HttpStatusCode.TooManyRequests));
    }

    [Fact]
    public async Task Behind_a_known_proxy_each_client_counts_as_itself_and_a_spoofed_hop_is_ignored()
    {
        await using var host = await StartAsync(knownProxies: Proxy.ToString());

        // Through the proxy, each client has its own count.
        host.RemoteAddress = Proxy;
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await GetAsync(host.Query, "entries?site=main", "192.0.2.10")).StatusCode);
        }
        Assert.Equal(HttpStatusCode.TooManyRequests, (await GetAsync(host.Query, "entries?site=main", "192.0.2.10")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(host.Query, "entries?site=main", "192.0.2.11")).StatusCode);

        // A client that prepends hops of its own to the proxy's chain: the proxy appends the address it saw, and only
        // that one is taken (one known proxy, ForwardLimit 1), so rotating the prepended part changes nothing.
        var chained = new List<HttpStatusCode>();
        for (var i = 0; i < 6; i++)
        {
            chained.Add((await GetAsync(host.Query, "entries?site=main", $"198.51.100.{i + 20}, 192.0.2.30")).StatusCode);
        }
        Assert.Equal(3, chained.Count(s => s == HttpStatusCode.OK));
        Assert.Equal(3, chained.Count(s => s == HttpStatusCode.TooManyRequests));
        // The Forwarded header isn't something ASP.NET's middleware applies: through the proxy it is ignored, and the
        // request counts as the proxy's own network (never as the address it names).
        var viaForwarded = await GetAsync(host.Query, "entries?site=main", forwarded: "for=192.0.2.40");
        Assert.Equal(HttpStatusCode.OK, viaForwarded.StatusCode);

        // A client reaching the host directly (not through the proxy) can't pose as someone behind it.
        host.RemoteAddress = Attacker;
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await GetAsync(host.Query, "entries?site=main", "192.0.2.50")).StatusCode);
        }
        Assert.Equal(HttpStatusCode.TooManyRequests, (await GetAsync(host.Query, "entries?site=main", "192.0.2.51")).StatusCode);
        host.RemoteAddress = Proxy;
        var real = await GetAsync(host.Query, "entries?site=main", "192.0.2.50");
        Assert.Equal(HttpStatusCode.OK, real.StatusCode);
        Assert.StartsWith("\"query.network\";r=2;", real.Headers.GetValues("RateLimit").Single(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_known_network_is_trusted_like_a_known_proxy_and_a_bad_entry_stops_startup()
    {
        // v1 readiness #7: proxy trust was host code (and only a comment in the template); Aronia:ForwardedHeaders
        // configures it, addresses or CIDR networks.
        await using (var host = await StartAsync(knownNetworks: "10.0.0.0/24"))
        {
            host.RemoteAddress = IPAddress.Parse("10.0.0.77");
            for (var i = 0; i < 3; i++)
            {
                Assert.Equal(HttpStatusCode.OK, (await GetAsync(host.Query, "entries?site=main", "192.0.2.10")).StatusCode);
            }
            Assert.Equal(HttpStatusCode.TooManyRequests, (await GetAsync(host.Query, "entries?site=main", "192.0.2.10")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await GetAsync(host.Query, "entries?site=main", "192.0.2.11")).StatusCode);
        }
        var refused = await Assert.ThrowsAsync<Hosting.AroniaStartupException>(() => StartAsync(knownProxies: "proxy.example.com"));
        Assert.Contains("Aronia:ForwardedHeaders:KnownProxies has 'proxy.example.com'", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_unknown_proxy_warning_comes_once_and_a_visitor_cant_fill_the_log_by_sending_the_header()
    {
        var logs = new CapturingLoggerProvider();
        await using var host = await StartAsync(logs: logs);
        host.RemoteAddress = Attacker;
        // Every request carries a header no known proxy sent: the first warns, with the address and the key to set.
        for (var i = 0; i < 12; i++)
        {
            var spoofed = i % 2 == 0 ? $"192.0.2.{i}" : null;
            await GetAsync(host.Query, "entries?site=main", forwardedFor: spoofed, forwarded: spoofed is null ? "for=192.0.2.50" : null);
        }
        var warnings = logs.Entries.Where(e => e.Level == LogLevel.Warning && e.Message.Contains("X-Forwarded-For", StringComparison.Ordinal)).ToList();
        var warning = Assert.Single(warnings).Message;
        Assert.Contains(Attacker.ToString(), warning, StringComparison.Ordinal);
        Assert.Contains("Aronia:ForwardedHeaders:KnownProxies", warning, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_unknown_proxy_warning_is_logged_when_rate_limits_are_disabled()
    {
        var logs = new CapturingLoggerProvider();
        await using var host = await StartAsync(logs: logs, extra: new Dictionary<string, string?>
        {
            ["Aronia:RateLimits:Enabled"] = "false",
        });
        host.RemoteAddress = Attacker;
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await GetAsync(host.Query, "entries?site=main", forwardedFor: $"192.0.2.{i + 1}")).StatusCode);
        }
        var warning = Assert.Single(logs.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("X-Forwarded-For", StringComparison.Ordinal));
        Assert.Contains(Attacker.ToString(), warning.Message, StringComparison.Ordinal);
        Assert.Contains("Aronia:ForwardedHeaders:KnownProxies", warning.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_unknown_proxy_warning_is_logged_on_an_endpoint_without_rate_limits()
    {
        var logs = new CapturingLoggerProvider();
        await using var host = await StartAsync(logs: logs);
        host.RemoteAddress = Attacker;
        // The health endpoints carry no rate-limit policy.
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(host.Query, "/health/live", forwardedFor: "192.0.2.1")).StatusCode);
        var warning = Assert.Single(logs.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("X-Forwarded-For", StringComparison.Ordinal));
        Assert.Contains(Attacker.ToString(), warning.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("X-Forwarded-For")]
    [InlineData("X-Forwarded-Proto")]
    [InlineData("X-Forwarded-Host")]
    [InlineData("Forwarded")]
    public async Task Each_unapplied_forwarding_header_warns_once_and_a_known_proxy_is_silent(string header)
    {
        var logs = new CapturingLoggerProvider();
        await using (var host = await StartAsync(logs: logs,
            extra: header == "X-Forwarded-Host" ? new Dictionary<string, string?> { ["Aronia:ForwardedHeaders:ForwardHost"] = "true" } : null))
        {
            host.RemoteAddress = Attacker;
            for (var i = 0; i < 3; i++)
            {
                var response = header switch
                {
                    "X-Forwarded-For" => await GetAsync(host.Query, "entries?site=main", forwardedFor: $"192.0.2.{i + 1}"),
                    "X-Forwarded-Proto" => await GetAsync(host.Query, "entries?site=main", forwardedProto: "https"),
                    "X-Forwarded-Host" => await GetAsync(host.Query, "entries?site=main", forwardedHost: "www.example.com"),
                    _ => await GetAsync(host.Query, "entries?site=main", forwarded: $"for=192.0.2.{i + 1}"),
                };
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            }
            var warning = Assert.Single(logs.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("X-Forwarded-For", StringComparison.Ordinal));
            Assert.Contains(Attacker.ToString(), warning.Message, StringComparison.Ordinal);
            Assert.Contains(header, warning.Message, StringComparison.Ordinal);
            Assert.Contains("Aronia:ForwardedHeaders:KnownProxies", warning.Message, StringComparison.Ordinal);
        }
        var known = new CapturingLoggerProvider();
        await using (var host = await StartAsync(knownProxies: Proxy.ToString(), logs: known,
            extra: header == "X-Forwarded-Host" ? new Dictionary<string, string?> { ["Aronia:ForwardedHeaders:ForwardHost"] = "true" } : null))
        {
            host.RemoteAddress = Proxy;
            Assert.Equal(HttpStatusCode.OK, (await GetAsync(host.Query, "entries?site=main", forwardedFor: "192.0.2.20", forwardedProto: "https",
                forwardedHost: header == "X-Forwarded-Host" ? "www.example.com" : null)).StatusCode);
            Assert.DoesNotContain(known.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("Forwarded", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task A_known_proxys_X_Forwarded_Host_is_ignored_silently_without_ForwardHost()
    {
        var logs = new CapturingLoggerProvider();
        await using var host = await StartAsync(knownProxies: Proxy.ToString(), logs: logs);
        host.RemoteAddress = Proxy;
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await GetAsync(host.Query, "entries?site=main", forwardedHost: "www.example.com")).StatusCode);
        }
        // The proxy isn't misconfigured: the host simply doesn't apply X-Forwarded-Host unless ForwardHost is on,
        // so no warning is logged.
        Assert.DoesNotContain(logs.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("Forwarded", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_unknown_proxys_X_Forwarded_Host_without_ForwardHost_is_ignored_silently()
    {
        var logs = new CapturingLoggerProvider();
        await using var host = await StartAsync(logs: logs);
        host.RemoteAddress = Attacker;
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await GetAsync(host.Query, "entries?site=main", forwardedHost: "www.example.com")).StatusCode);
        }
        Assert.DoesNotContain(logs.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("Forwarded", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_host_that_applies_forwarded_headers_itself_isnt_warned_and_doesnt_use_up_the_once_warning()
    {
        var logs = new CapturingLoggerProvider();
        await using var host = await StartAsync(logs: logs, configure: cms =>
        {
            cms.Services.Configure<ForwardedHeadersOptions>(options =>
            {
                options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
                options.KnownProxies.Clear();
                options.KnownProxies.Add(Proxy);
            });
            cms.Services.AddSingleton<IStartupFilter>(new SelfForwardedHeadersFilter());
        });
        // The host's own middleware (added through AddAronia's configuration callback) applies and removes the headers.
        host.RemoteAddress = Proxy;
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await GetAsync(host.Query, "entries?site=main", $"192.0.2.{i + 10}", forwardedProto: "https")).StatusCode);
        }
        Assert.DoesNotContain(logs.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("Forwarded", StringComparison.Ordinal));

        // A header from an address the host's middleware doesn't trust still warns once (the latch wasn't consumed above).
        host.RemoteAddress = Attacker;
        for (var i = 0; i < 3; i++)
        {
            await GetAsync(host.Query, "entries?site=main", forwardedFor: $"192.0.2.{i + 20}");
        }
        var warning = Assert.Single(logs.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("X-Forwarded-For", StringComparison.Ordinal));
        Assert.Contains(Attacker.ToString(), warning.Message, StringComparison.Ordinal);
        Assert.Contains("Aronia:ForwardedHeaders:KnownProxies", warning.Message, StringComparison.Ordinal);
    }

    private sealed class SelfForwardedHeadersFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.UseForwardedHeaders();
            next(app);
        };
    }

    [Fact]
    public async Task Development_doesnt_warn_about_unapplied_forwarding_headers()
    {
        var logs = new CapturingLoggerProvider();
        await using var host = await StartAsync(logs: logs, extra: new Dictionary<string, string?>
        {
            ["Aronia:Environment"] = "development",
        });
        host.RemoteAddress = Attacker;
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(host.Query, "entries?site=main", forwardedFor: "192.0.2.1", forwardedProto: "https")).StatusCode);
        Assert.DoesNotContain(logs.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("Forwarded", StringComparison.Ordinal));
    }
}
