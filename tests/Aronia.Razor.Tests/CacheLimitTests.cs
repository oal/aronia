using System.Net;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Aronia.Testing;

namespace Aronia.Razor.Tests;

/// <summary>A page or component limits how long its page is cached (docs/spec/07-frontend.md#cache-limits).</summary>
public sealed class CacheLimitTests
{
    private const string Default = "public, max-age=0, s-maxage=31536000, stale-while-revalidate=60";

    private static string Limited(int seconds) => $"public, max-age=0, s-maxage={seconds}, stale-while-revalidate=0";

    private static async Task<AroniaTestHost> StartAsync(Action<RazorSiteOptions>? configure = null, params (string Key, string? Value)[] configuration)
    {
        var settings = new Dictionary<string, string?>(SiteHost.Public);
        foreach (var (key, value) in configuration)
        {
            settings[key] = value;
        }
        return await SiteHost.StartAsync(configure, settings).SeededAsync();
    }

    [Fact]
    public async Task The_shortest_limit_on_the_page_wins_whoever_sets_it_and_in_any_order()
    {
        await using var host = await StartAsync();
        var plain = await host.GetAsync("/en/jam");
        Assert.Equal((Default, null), (plain.Header("Cache-Control"), plain.Header("X-Aronia-Cache-Limit")));

        // The template alone, the layout before it, and the template before its component views.
        var template = await host.GetAsync("/en/jam?limit=600");
        Assert.Equal((Limited(600), "600; set by StoryPage"), (template.Header("Cache-Control"), template.Header("X-Aronia-Cache-Limit")));
        var layoutShorter = await host.GetAsync("/en/jam?layout-limit=60&limit=600");
        Assert.Equal((Limited(60), "60; set by WideLayout.razor"), (layoutShorter.Header("Cache-Control"), layoutShorter.Header("X-Aronia-Cache-Limit")));
        var templateShorter = await host.GetAsync("/en/jam?layout-limit=600&limit=60");
        Assert.Equal((Limited(60), "60; set by StoryPage"), (templateShorter.Header("Cache-Control"), templateShorter.Header("X-Aronia-Cache-Limit")));
        var view = await host.GetAsync("/en?banner-limit=120");
        Assert.Equal((Limited(120), "120; set by BannerView"), (view.Header("Cache-Control"), view.Header("X-Aronia-Cache-Limit")));

        // A limit never lengthens what the site says.
        Assert.Equal(Default, (await host.GetAsync("/en/jam?limit=2000000000")).Header("Cache-Control"));
    }

    [Fact]
    public async Task Zero_and_a_negative_limit_keep_the_page_out_of_caches_and_the_shortest_still_wins()
    {
        await using var host = await StartAsync(null, ("Aronia:PageCache:Megabytes", "8"));
        foreach (var path in new[] { "/en/jam?limit=0", "/en/jam?limit=-30", "/en/jam?layout-limit=600&limit=0", "/en/jam?layout-limit=0&limit=600" })
        {
            var reply = await host.GetAsync(path);
            Assert.Equal((HttpStatusCode.OK, "no-store", null), (reply.Status, reply.Header("Cache-Control"), reply.Header("ETag")));
            Assert.Null(reply.Header("X-Aronia-Cache"));
        }
    }

    [Fact]
    public async Task A_late_limit_fails_the_request_in_development()
    {
        await using var host = await StartAsync();
        // The page's OnStarting callback asks once the headers are written: the request fails (the test server hands the exception on).
        var late = await Assert.ThrowsAnyAsync<Exception>(() => host.GetAsync("/en/jam?late=1"));
        Assert.Contains("after the response headers were written", late.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Private_wins_and_a_limit_never_makes_a_page_shared()
    {
        await using var host = await StartAsync(o => o.VisitorGroups = context =>
            ValueTask.FromResult<IReadOnlyCollection<string>?>(context.Request.Headers["X-Test-Groups"] is { Count: > 0 } groups ? groups.ToString().Split(',') : null));
        Assert.Equal("private, max-age=30", (await host.GetAsync("/en/jam?own-private=1&limit=600")).Header("Cache-Control"));
        Assert.Equal("private, max-age=0", (await host.GetAsync("/en/jam?limit=600", headers: ("X-Test-Groups", "members"))).Header("Cache-Control"));
    }

    [Fact]
    public async Task A_not_found_the_page_ends_in_keeps_the_limit_and_a_not_found_template_can_set_one()
    {
        await using var host = await StartAsync();
        var ended = await host.GetAsync("/en/jam?limit=600&nothing=1");
        Assert.Equal((HttpStatusCode.NotFound, Limited(600)), (ended.Status, ended.Header("Cache-Control")));
        var missing = await host.GetAsync("/en/nowhere?missing-limit=30");
        Assert.Equal((HttpStatusCode.NotFound, Limited(30)), (missing.Status, missing.Header("Cache-Control")));
    }

    [Fact]
    public async Task The_page_cache_keeps_a_limited_page_no_longer_and_says_its_age()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var host = await SiteHost.StartAsync(
            configuration: new Dictionary<string, string?>(SiteHost.Public) { ["Aronia:PageCache:Megabytes"] = "8" },
            more: cms => cms.Services.AddSingleton<TimeProvider>(clock)).SeededAsync();
        var cache = host.Services.GetRequiredService<PageCacheFollower>();
        await cache.FollowAsync(TestContext.Current.CancellationToken);

        var first = await host.GetAsync("/en/jam?limit=30");
        Assert.Equal(("miss", null), (first.Header("X-Aronia-Cache"), first.Header("Age")));
        clock.Advance(TimeSpan.FromSeconds(10));
        var hit = await host.GetAsync("/en/jam?limit=30");
        Assert.Equal(("hit", "10", Limited(30)), (hit.Header("X-Aronia-Cache"), hit.Header("Age"), hit.Header("Cache-Control")));
        clock.Advance(TimeSpan.FromSeconds(20));
        await cache.FollowAsync(TestContext.Current.CancellationToken);
        Assert.Equal("miss", (await host.GetAsync("/en/jam?limit=30")).Header("X-Aronia-Cache"));

        // A page without a limit answers from the cache as before, without an Age.
        await host.GetAsync("/en/jam");
        var plain = await host.GetAsync("/en/jam");
        Assert.Equal(("hit", null), (plain.Header("X-Aronia-Cache"), plain.Header("Age")));
    }
}
