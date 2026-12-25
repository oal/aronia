using System.Net;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Aronia.Hosting;
using Aronia.TestStorage;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Testing;

namespace Aronia.Razor.Tests;

/// <summary>One render of a page for everyone who asks for it at once (docs/spec/07-frontend.md#the-page-cache).</summary>
public sealed class PageCacheRenderTests
{
    private const int Others = 15;

    private static readonly TimeSpan Hang = TimeSpan.FromSeconds(30);

    private sealed record Started(AroniaTestHost Host, RenderGate Gate, PageCache Cache, TaskCompletionSource Release) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            Release.TrySetResult();
            return Host.DisposeAsync();
        }
    }

    /// <summary>A site with two plain pages, the first of whose renders is held until it is released.</summary>
    private static async Task<Started> StartAsync(string heading = "Gated", bool cached = true, Action<RazorSiteOptions>? configure = null, Action<AroniaBuilder>? more = null)
    {
        var gate = new RenderGate();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gate.Hold = (n, context) => n == 1 ? release.Task.WaitAsync(context.RequestAborted) : Task.CompletedTask;
        var configuration = new Dictionary<string, string?>(SiteHost.Public);
        if (cached)
        {
            configuration["Aronia:PageCache:Megabytes"] = "8";
        }
        var host = await SiteHost.StartAsync(configure, configuration, more: cms =>
        {
            cms.Services.AddSingleton(gate);
            more?.Invoke(cms);
        }).SeededAsync(SiteHost.Page("plain", "gated", "home", heading));
        await host.Services.GetRequiredService<PageCacheFollower>().FollowAsync(TestContext.Current.CancellationToken);
        return new Started(host, gate, host.Services.GetRequiredService<PageCache>(), release);
    }

    /// <summary>Waits for something that other requests do, without saying how long they take.</summary>
    private static async Task UntilAsync(Func<bool> done)
    {
        using var stop = new CancellationTokenSource(Hang);
        while (!done())
        {
            stop.Token.ThrowIfCancellationRequested();
            await Task.Yield();
        }
    }

    private static Task<SiteHost.Reply> Get(Started started, params (string, string)[] headers) => Task.Run(() => started.Host.GetAsync("/en/gated", headers: headers));

    /// <summary>The first request, held in its render.</summary>
    private static async Task<Task<SiteHost.Reply>> LeaderAsync(Started started, params (string, string)[] headers)
    {
        var leader = Get(started, headers);
        await UntilAsync(() => started.Gate.Renders == 1);
        return leader;
    }

    private static async Task<Task<SiteHost.Reply>[]> WaitersAsync(Started started, int count = Others)
    {
        var before = started.Cache.Waiting;
        var waiters = Enumerable.Range(0, count).Select(_ => Get(started)).ToArray();
        await UntilAsync(() => started.Cache.Waiting == before + count);
        return waiters;
    }

    /// <summary>
    /// What the renders after the first wait for, until <paramref name="count"/> of them are under way, so none has kept the page before the last
    /// of those who go on alone has looked for it.
    /// </summary>
    private static Func<int, Task> Side(int count)
    {
        var all = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return n =>
        {
            if (n == count + 1)
            {
                all.SetResult();
            }
            return all.Task.WaitAsync(Hang);
        };
    }

    private static void Ended(Started started) => Assert.Equal((0, 0), (started.Cache.Rendering, started.Cache.Waiting));

    [Fact]
    public async Task Those_who_ask_at_once_for_a_page_share_one_render()
    {
        await using var started = await StartAsync();
        var leader = await LeaderAsync(started);
        var waiters = await WaitersAsync(started);
        Assert.Equal(1, started.Gate.Renders);
        started.Release.SetResult();

        var first = await leader;
        var rest = await Task.WhenAll(waiters);
        Assert.Equal(1, started.Gate.Renders);
        Assert.Equal("miss", first.Header("X-Aronia-Cache"));
        foreach (var reply in rest)
        {
            Assert.Equal((HttpStatusCode.OK, "hit", first.Text, first.Header("Cache-Tag"), first.Header("ETag")),
                (reply.Status, reply.Header("X-Aronia-Cache"), reply.Text, reply.Header("Cache-Tag"), reply.Header("ETag")));
        }
        Ended(started);
    }

    [Fact]
    public async Task A_waiter_with_the_page_already_gets_304_and_a_head_does_not_wait()
    {
        await using var started = await StartAsync();
        started.Release.SetResult();
        var etag = (await Get(started)).Header("ETag")!;
        started.Cache.Clear();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        started.Gate.Hold = (n, context) => n == 2 ? release.Task.WaitAsync(context.RequestAborted) : Task.CompletedTask;

        var leader = Get(started);
        await UntilAsync(() => started.Gate.Renders == 2);
        var conditional = Get(started, ("If-None-Match", etag));
        await UntilAsync(() => started.Cache.Waiting == 1);
        var head = await started.Host.GetAsync("/en/gated", HttpMethod.Head);
        Assert.Equal((HttpStatusCode.OK, (string?)null, ""), (head.Status, head.Header("X-Aronia-Cache"), head.Text));
        Assert.Equal(3, started.Gate.Renders);
        release.SetResult();

        await leader;
        var unchanged = await conditional;
        Assert.Equal((HttpStatusCode.NotModified, "hit", ""), (unchanged.Status, unchanged.Header("X-Aronia-Cache"), unchanged.Text));
        Assert.Equal(3, started.Gate.Renders);
        Ended(started);
    }

    [Fact]
    public async Task Members_and_other_hosts_never_wait()
    {
        await using var started = await StartAsync(configure: o => o.VisitorGroups = context =>
            ValueTask.FromResult<IReadOnlyCollection<string>?>(context.Request.Headers["X-Groups"] is [{ } groups] ? groups.Split(',') : null));
        var leader = await LeaderAsync(started);
        var member = await Get(started, ("X-Groups", "members"));
        Assert.Equal((HttpStatusCode.OK, (string?)null, "private, max-age=0"), (member.Status, member.Header("X-Aronia-Cache"), member.Header("Cache-Control")));
        var elsewhere = await started.Host.GetAsync("https://made-up.example.org/en/gated");
        Assert.Null(elsewhere.Header("X-Aronia-Cache"));
        Assert.Equal((3, 0), (started.Gate.Renders, started.Cache.Waiting));
        started.Release.SetResult();
        await leader;
        Ended(started);
    }

    [Fact]
    public async Task With_the_cache_off_each_renders_its_own()
    {
        await using var started = await StartAsync(cached: false);
        var leader = await LeaderAsync(started);
        var other = await Get(started);
        Assert.Equal((2, (string?)null), (started.Gate.Renders, other.Header("X-Aronia-Cache")));
        started.Release.SetResult();
        await leader;
        Ended(started);
    }

    [Fact]
    public async Task Nobody_is_given_a_render_that_began_before_a_publish()
    {
        await using var started = await StartAsync();
        var leader = await LeaderAsync(started);
        var before = await WaitersAsync(started, 3);

        await started.Host.EditAsync("gated", new JsonObject { ["heading"] = "Published" });
        var published = await started.Host.SendAsync($"entries/{SiteHost.Id("gated")}/publish", new JsonObject());
        Assert.True(published.Status == HttpStatusCode.OK, published.Text);
        await started.Host.Services.GetRequiredService<PageCacheFollower>().FollowAsync(TestContext.Current.CancellationToken);
        var after = await WaitersAsync(started, 1);
        started.Release.SetResult();

        Assert.Contains("<h1>Gated</h1>", (await leader).Text, StringComparison.Ordinal);
        foreach (var reply in await Task.WhenAll(before.Concat(after)))
        {
            Assert.Contains("<h1>Published</h1>", reply.Text, StringComparison.Ordinal);
        }
        // The held render's page was stale, so one of the four rendered it again for all of them.
        Assert.Equal(2, started.Gate.Renders);
        Assert.Equal(1, started.Cache.Count);
        Ended(started);
    }

    [Fact]
    public async Task A_request_waits_for_two_renders_at_most_and_then_renders_alone()
    {
        await using var started = await StartAsync();
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var others = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        started.Gate.Hold = (n, _) => (n == 1 ? started.Release : n == 2 ? second : others).Task.WaitAsync(Hang);
        var leader = await LeaderAsync(started);
        var waiters = await WaitersAsync(started, 3);

        // A render that began before a purge keeps nothing, so one of those waiting takes it over.
        started.Cache.Clear();
        started.Release.SetResult();
        await UntilAsync(() => started.Gate.Renders == 2 && started.Cache.Waits == 5);
        started.Cache.Clear();
        second.SetResult();

        // The two left have waited twice: neither waits for the other.
        await UntilAsync(() => started.Gate.Renders == 4 || started.Cache.Waits == 6);
        Assert.Equal((4, 5), (started.Gate.Renders, started.Cache.Waits));
        others.SetResult();
        await Task.WhenAll(waiters.Append(leader));
        Ended(started);
    }

    [Fact]
    public async Task A_response_that_fails_to_start_ends_its_render()
    {
        await using var started = await StartAsync(more: cms => cms.Services.AddSingleton<IStartupFilter>(new FailingStart()));
        var leader = await LeaderAsync(started, ("X-Fail-Start", "1"));
        var waiters = await WaitersAsync(started, 3);
        started.Release.SetResult();

        // The first request fails, however the host says so. Those waiting aren't left with its render, whether one of them takes it over
        // or each renders its own: the clock stands still, so they would wait for ever.
        await Task.WhenAny(leader);
        Assert.All(await Task.WhenAll(waiters).WaitAsync(Hang, TestContext.Current.CancellationToken), r => Assert.Equal(HttpStatusCode.OK, r.Status));
        Ended(started);
    }

    /// <summary>An app's callback that throws as the response starts.</summary>
    private sealed class FailingStart : IStartupFilter
    {
        public Action<Microsoft.AspNetCore.Builder.IApplicationBuilder> Configure(Action<Microsoft.AspNetCore.Builder.IApplicationBuilder> next) => app =>
        {
            Microsoft.AspNetCore.Builder.UseExtensions.Use(app, async (context, rest) =>
            {
                if (context.Request.Headers.ContainsKey("X-Fail-Start"))
                {
                    context.Response.OnStarting(() => throw new InvalidOperationException("The callback failed."));
                }
                await rest(context);
            });
            next(app);
        };
    }

    [Fact]
    public void A_page_kept_since_a_request_looked_for_it_is_taken_instead_of_a_render()
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var cache = new PageCache(new PageCacheOptions { Megabytes = 1 }, clock);
        cache.Followed(clock.GetUtcNow());
        var view = (Aronia.Schema.SchemaView)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Aronia.Schema.SchemaView));
        var key = PageKey.Of("main", new Uri("https://www.example.com/kept"));
        Assert.Null(cache.Find(key, view));
        Assert.True(cache.Keep(key, cache.Begin()!.Value, new KeptPage([1], [], null, [], view, Guid.Empty, "en"), TimeSpan.FromMinutes(1)));

        var (kept, lead, wait) = cache.Turn(key, view);

        Assert.NotNull(kept);
        Assert.Null(lead);
        Assert.Null(wait);
        Assert.Equal(0, cache.Rendering);
    }

    [Fact]
    public async Task A_page_that_is_never_kept_is_waited_for_once()
    {
        // The search index trails publishing, so a page with results is never kept.
        await using var started = await StartAsync("Search");
        var url = "/en/gated";
        var leader = Task.Run(() => started.Host.GetAsync(url));
        await UntilAsync(() => started.Gate.Renders == 1);
        var waiters = Enumerable.Range(0, 4).Select(_ => Task.Run(() => started.Host.GetAsync(url))).ToArray();
        await UntilAsync(() => started.Cache.Waiting == 4);
        started.Release.SetResult();
        await leader;
        Assert.All(await Task.WhenAll(waiters), r => Assert.NotEqual("hit", r.Header("X-Aronia-Cache")));
        Assert.Equal(5, started.Gate.Renders);

        // The next burst renders side by side: every render is under way before any ends.
        var together = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        started.Gate.Hold = (_, context) => together.Task.WaitAsync(context.RequestAborted);
        var burst = Enumerable.Range(0, 4).Select(_ => Task.Run(() => started.Host.GetAsync(url))).ToArray();
        await UntilAsync(() => started.Gate.Renders == 9);
        Assert.Equal((0, 0), (started.Cache.Waiting, started.Cache.Rendering));
        together.SetResult();
        await Task.WhenAll(burst);
    }

    [Fact]
    public async Task An_answer_with_a_cookie_is_its_visitors_alone()
    {
        await using var started = await StartAsync(more: cms => cms.Services.AddSingleton<IStartupFilter>(new Session()));
        var side = Side(3);
        started.Gate.Hold = (n, context) => n == 1 ? started.Release.Task.WaitAsync(context.RequestAborted) : side(n);
        var leader = await LeaderAsync(started, ("X-Session", "1"));
        var waiters = await WaitersAsync(started, 3);
        started.Release.SetResult();

        Assert.Equal("session=1", (await leader).Header("Set-Cookie"));
        Assert.All(await Task.WhenAll(waiters), r => Assert.Equal((HttpStatusCode.OK, (string?)null), (r.Status, r.Header("Set-Cookie"))));
        Assert.Equal(4, started.Gate.Renders);
        Ended(started);
    }

    /// <summary>As a session does: its cookie and no-store come as the response starts.</summary>
    private sealed class Session : IStartupFilter
    {
        public Action<Microsoft.AspNetCore.Builder.IApplicationBuilder> Configure(Action<Microsoft.AspNetCore.Builder.IApplicationBuilder> next) => app =>
        {
            Microsoft.AspNetCore.Builder.UseExtensions.Use(app, async (context, rest) =>
            {
                if (context.Request.Headers.ContainsKey("X-Session"))
                {
                    context.Response.OnStarting(() =>
                    {
                        context.Response.Headers.Append("Set-Cookie", "session=1");
                        context.Response.Headers.CacheControl = "no-cache,no-store";
                        return Task.CompletedTask;
                    });
                }
                await rest(context);
            });
            next(app);
        };
    }

    [Fact]
    public async Task A_failed_render_is_not_shared_and_the_others_render_their_own()
    {
        await using var started = await StartAsync();
        var fail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var side = Side(3);
        started.Gate.Hold = (n, _) => n == 1 ? fail.Task : side(n);
        var leader = await LeaderAsync(started);
        var waiters = await WaitersAsync(started, 3);
        fail.SetException(new InvalidOperationException("The template failed."));

        Assert.Equal(HttpStatusCode.InternalServerError, (await leader).Status);
        Assert.All(await Task.WhenAll(waiters), r => Assert.Equal(HttpStatusCode.OK, r.Status));
        Assert.Equal(4, started.Gate.Renders);
        Ended(started);
    }

    [Fact]
    public async Task A_first_visitor_who_leaves_takes_nobody_along()
    {
        await using var started = await StartAsync();
        // A render that fails as its visitor leaves. (A canceled task in a template Blazor lets pass, and renders on.)
        started.Gate.Hold = async (n, context) =>
        {
            if (n == 1)
            {
                var gone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                await using var registration = context.RequestAborted.Register(() => gone.SetException(new IOException("The visitor left.")));
                await gone.Task;
            }
        };
        using var client = new HttpClient(started.Host.CreateHandler());
        using var leaving = new CancellationTokenSource();
        var leader = Task.Run(() => client.GetAsync("https://www.example.com/en/gated", leaving.Token));
        await UntilAsync(() => started.Gate.Renders == 1);
        var waiters = await WaitersAsync(started);
        await leaving.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => leader);
        var replies = await Task.WhenAll(waiters);
        Assert.All(replies, r => Assert.Equal(HttpStatusCode.OK, r.Status));
        // One of them took the render over, for all of them.
        Assert.Equal(2, started.Gate.Renders);
        Ended(started);
    }

    [Fact]
    public async Task What_a_visitors_leaving_cut_short_is_kept_for_nobody()
    {
        await using var started = await StartAsync();
        // The default hold is canceled as the visitor leaves. Blazor lets that pass, and the page renders on without what came after it.
        using var client = new HttpClient(started.Host.CreateHandler());
        using var leaving = new CancellationTokenSource();
        var leader = Task.Run(() => client.GetAsync("https://www.example.com/en/gated", leaving.Token));
        await UntilAsync(() => started.Gate.Renders == 1);
        var waiters = await WaitersAsync(started);
        await leaving.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => leader);
        Assert.All(await Task.WhenAll(waiters), r => Assert.Contains("All of it", r.Text, StringComparison.Ordinal));
        Assert.Equal(2, started.Gate.Renders);
        Assert.Contains("All of it", (await Get(started)).Text, StringComparison.Ordinal);
        Ended(started);
    }

    [Fact]
    public async Task A_slow_render_is_gone_on_without()
    {
        await using var started = await StartAsync();
        var side = Side(3);
        started.Gate.Hold = (n, context) => n == 1 ? started.Release.Task.WaitAsync(context.RequestAborted) : side(n);
        var leader = await LeaderAsync(started);
        var waiters = await WaitersAsync(started, 3);
        started.Host.Clock.Advance(PageCache.MostWait);
        Assert.All(await Task.WhenAll(waiters), r => Assert.Equal(HttpStatusCode.OK, r.Status));
        Assert.Equal(4, started.Gate.Renders);

        // Someone who comes later doesn't wait for it either, and their render is the one the cache keeps.
        started.Cache.Clear();
        started.Gate.Hold = (_, _) => Task.CompletedTask;
        Assert.Equal("miss", (await Get(started)).Header("X-Aronia-Cache"));
        Assert.Equal("hit", (await Get(started)).Header("X-Aronia-Cache"));
        started.Release.SetResult();
        await leader;
        Ended(started);
    }

    [Fact]
    public async Task A_campaign_link_waits_for_a_render_and_never_leads_one()
    {
        await using var started = await StartAsync();
        var leader = await LeaderAsync(started);
        var campaign = Task.Run(() => started.Host.GetAsync("/en/gated?utm_source=mail"));
        await UntilAsync(() => started.Cache.Waiting == 1);
        started.Release.SetResult();
        await leader;
        Assert.Equal("hit", (await campaign).Header("X-Aronia-Cache"));
        Assert.Equal(1, started.Gate.Renders);

        started.Cache.Clear();
        await started.Host.GetAsync("/en/gated?utm_source=mail");
        Ended(started);
        Assert.Equal(0, started.Cache.Count);
    }

    [Fact]
    public void Nothing_is_left_of_a_render_whatever_addresses_are_asked_for()
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var cache = new PageCache(new PageCacheOptions { Megabytes = 1 }, clock);
        cache.Followed(clock.GetUtcNow());
        var view = (Aronia.Schema.SchemaView)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Aronia.Schema.SchemaView));
        for (var i = 0; i < 100_000; i++)
        {
            var (_, lead, wait) = cache.Turn(PageKey.Of("main", new Uri($"https://www.example.com/{i}")), view);
            Assert.Null(wait);
            if (lead is not null)
            {
                cache.End(lead, again: false);
            }
        }
        Assert.Equal(0, cache.Rendering);
    }
}
