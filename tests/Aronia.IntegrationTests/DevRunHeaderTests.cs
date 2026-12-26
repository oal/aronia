using System.Net;
using Aronia.AspNetCore;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Aronia.IntegrationTests;

/// <summary>The host's <c>Aronia-Dev-Run</c> header on <c>/health/ready</c>.</summary>
public sealed class DevRunHeaderTests
{
    [Fact]
    public async Task Health_ready_returns_this_runs_dev_run_header_whatever_the_health_status_is()
    {
        var previous = Environment.GetEnvironmentVariable(DevRunHeader.Variable);
        try
        {
            Environment.SetEnvironmentVariable(DevRunHeader.Variable, "dev_test_run");
            await using (var app = await StartAsync())
            {
                using var client = app.GetTestClient();
                var unhealthy = await client.GetAsync("/health/ready", TestContext.Current.CancellationToken);
                Assert.Equal(HttpStatusCode.ServiceUnavailable, unhealthy.StatusCode);
                Assert.Equal(["dev_test_run"], unhealthy.Headers.GetValues(DevRunHeader.Header));

                var healthy = await client.GetAsync("/health/ready?healthy=1", TestContext.Current.CancellationToken);
                Assert.Equal(HttpStatusCode.OK, healthy.StatusCode);
                Assert.Equal(["dev_test_run"], healthy.Headers.GetValues(DevRunHeader.Header));

                var siteReady = await client.GetAsync("/__aronia/health/ready", TestContext.Current.CancellationToken);
                Assert.Equal(HttpStatusCode.ServiceUnavailable, siteReady.StatusCode);
                Assert.Equal(["dev_test_run"], siteReady.Headers.GetValues(DevRunHeader.Header));

                var live = await client.GetAsync("/health/live", TestContext.Current.CancellationToken);
                Assert.Equal(HttpStatusCode.OK, live.StatusCode);
                Assert.False(live.Headers.Contains(DevRunHeader.Header));
            }

            Environment.SetEnvironmentVariable(DevRunHeader.Variable, null);
            await using (var app = await StartAsync())
            {
                using var client = app.GetTestClient();
                var ready = await client.GetAsync("/health/ready", TestContext.Current.CancellationToken);
                Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
                Assert.False(ready.Headers.Contains(DevRunHeader.Header));
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(DevRunHeader.Variable, previous);
        }
    }

    private static async Task<WebApplication> StartAsync()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseTestServer();
        builder.Services.AddTransient<IStartupFilter, DevRunHeader>();
        var app = builder.Build();
        app.MapGet("/health/ready", (HttpContext context) => Results.StatusCode(context.Request.Query.ContainsKey("healthy") ? 200 : 503));
        app.MapGet("/health/live", () => Results.Ok());
        app.MapGet("/__aronia/health/ready", () => Results.StatusCode(503));
        await app.StartAsync(TestContext.Current.CancellationToken);
        return app;
    }
}
