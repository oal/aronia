using System.Net;
using Aronia.AspNetCore;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Aronia.IntegrationTests;

/// <summary>Endpoints restricted to a host name (<c>RequireHostName</c>): host and port matching, specificity, default ports, IDN, IPv6 and fall-through.</summary>
public sealed class HostNameEndpointTests
{
    [Fact]
    public async Task A_required_host_name_matches_host_and_port_and_lets_other_hosts_fall_through()
    {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();

        Assert.Equal("idn", await GetAsync(client, "/probe", "xn--mnchen-3ya.example"));
        Assert.Equal("idn", await GetAsync(client, "/probe", "münchen.example"));
        Assert.Equal("idn", await GetAsync(client, "/probe", "münchen.example."));
        Assert.Equal("other:/probe", await GetAsync(client, "/probe", "other.example"));

        Assert.Equal("puny", await GetAsync(client, "/puny", "xn--mnchen-3ya.example"));
        Assert.Equal("puny", await GetAsync(client, "/puny", "xn--mnchen-3ya.example."));
        Assert.Equal("puny", await GetAsync(client, "/puny", "XN--MNCHEN-3YA.EXAMPLE"));
        Assert.Equal("puny", await GetAsync(client, "/puny", "münchen.example"));
        Assert.Equal("other:/puny", await GetAsync(client, "/puny", "other.example"));

        Assert.Equal("v4", await GetAsync(client, "/v4", "127.0.0.1"));
        Assert.Equal("other:/v4", await GetAsync(client, "/v4", "127.0.0.2"));

        Assert.Equal("v6", await GetAsync(client, "/v6", "[::1]:8080"));
        Assert.Equal("other:/v6", await GetAsync(client, "/v6", "[::1]:8081"));
        Assert.Equal("other:/v6", await GetAsync(client, "/v6", "other.example"));

        Assert.Equal("port", await GetAsync(client, "/port", "example.com:8443"));
        Assert.Equal("other:/port", await GetAsync(client, "/port", "example.com"));

        Assert.Equal("any", await GetAsync(client, "/any", "example.com"));
        Assert.Equal("any", await GetAsync(client, "/any", "example.com:1234"));
    }

    [Fact]
    public async Task A_later_require_host_name_replaces_an_earlier_one()
    {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();

        Assert.Equal("second", await GetAsync(client, "/replaced", "second.example"));
        Assert.Equal("other:/replaced", await GetAsync(client, "/replaced", "first.example"));
    }

    [Fact]
    public async Task A_host_name_with_a_port_wins_over_the_same_host_without_one()
    {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();

        Assert.Equal("port", await GetAsync(client, "/specific", "specific.example:8443"));
        Assert.Equal("portless", await GetAsync(client, "/specific", "specific.example"));
        Assert.Equal("portless", await GetAsync(client, "/specific", "specific.example:9999"));

        // With the scheme's default port too: http is 80, https is 443.
        Assert.Equal("port80", await GetAsync(client, "/specific80", "specific80.example", "http"));
        Assert.Equal("portless", await GetAsync(client, "/specific80", "specific80.example", "https"));
        Assert.Equal("port80", await GetAsync(client, "/specific80", "specific80.example:80", "https"));
    }

    [Fact]
    public async Task A_host_name_with_a_port_matches_the_request_schemes_default_port_when_the_host_names_none()
    {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();

        Assert.Equal("default80", await GetAsync(client, "/default80", "default.example", "http"));
        Assert.Equal("other:/default80", await GetAsync(client, "/default80", "default.example", "https"));
        Assert.Equal("default443", await GetAsync(client, "/default443", "default.example", "https"));
        Assert.Equal("other:/default443", await GetAsync(client, "/default443", "default.example", "http"));

        // An explicit Host port wins over the scheme's default, in either direction.
        Assert.Equal("default80", await GetAsync(client, "/default80", "default.example:80", "https"));
        Assert.Equal("other:/default443", await GetAsync(client, "/default443", "default.example:80", "https"));
        Assert.Equal("other:/default80", await GetAsync(client, "/default80", "default.example:443", "http"));
        Assert.Equal("default443", await GetAsync(client, "/default443", "default.example:443", "http"));
        Assert.Equal("other:/port", await GetAsync(client, "/port", "example.com", "https"));
    }

    [Fact]
    public async Task Require_host_name_refuses_a_missing_host_or_a_port_out_of_range()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        await using var app = builder.Build();

        Assert.Throws<ArgumentException>(() => app.MapGet("/", () => "").RequireHostName(" "));
        Assert.Throws<ArgumentOutOfRangeException>(() => app.MapGet("/", () => "").RequireHostName("example.com", 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => app.MapGet("/", () => "").RequireHostName("example.com", 65536));
    }

    private static async Task<WebApplication> StartAsync()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseTestServer();
        builder.Services.AddRouting();
        builder.Services.AddSingleton<MatcherPolicy, HostNamePolicy>();
        var app = builder.Build();
        app.MapGet("/probe", () => "idn").RequireHostName("münchen.example");
        app.MapGet("/puny", () => "puny").RequireHostName("xn--mnchen-3ya.example");
        app.MapGet("/v4", () => "v4").RequireHostName("127.0.0.1");
        app.MapGet("/v6", () => "v6").RequireHostName("[::1]", 8080);
        app.MapGet("/port", () => "port").RequireHostName("example.com", 8443);
        app.MapGet("/any", () => "any").RequireHostName("example.com");
        app.MapGet("/replaced", () => "second").RequireHostName("first.example").RequireHostName("second.example");
        app.MapGet("/specific", () => "portless").RequireHostName("specific.example");
        app.MapGet("/specific", () => "port").RequireHostName("specific.example", 8443);
        app.MapGet("/specific80", () => "portless").RequireHostName("specific80.example");
        app.MapGet("/specific80", () => "port80").RequireHostName("specific80.example", 80);
        app.MapGet("/default80", () => "default80").RequireHostName("default.example", 80);
        app.MapGet("/default443", () => "default443").RequireHostName("default.example", 443);
        app.MapFallback((HttpContext context) => Results.Text($"other:{context.Request.Path}"));
        await app.StartAsync(TestContext.Current.CancellationToken);
        return app;
    }

    private static async Task<string> GetAsync(HttpClient client, string path, string host, string scheme = "http")
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri($"{scheme}://localhost{path}"));
        request.Headers.Host = host;
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{host}{path} answered {(int)response.StatusCode}: {body}");
        return body;
    }
}
