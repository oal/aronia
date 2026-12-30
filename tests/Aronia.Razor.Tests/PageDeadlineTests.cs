using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Runtime.ExceptionServices;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Aronia.Content;
using Aronia.Hosting;
using Aronia.Operations;
using Aronia.Query;
using Aronia.Razor.Tests.Site;
using Aronia.Reading;
using Aronia.Storage;
using Aronia.Testing;
using Aronia.TestStorage;

namespace Aronia.Razor.Tests;

/// <summary>
/// A page view's one time limit (<see cref="RazorSiteOptions.PageTimeout"/>): a database that accepts asks and never
/// answers (a hung socket, a stopped server) ends at the limit with the site's error page, 503, no-store and the
/// protective headers, and nothing is kept for the next request. A read a template, layout, component or search
/// makes that hangs does the same, never as a cancelled component and never as a half-rendered page.
/// </summary>
public sealed class PageDeadlineTests
{
    private static readonly TimeSpan PageLimit = TimeSpan.FromMilliseconds(300);

    private static Dictionary<string, string?> Production() => new(SiteHost.Public)
    {
        ["Aronia:Environment"] = "test",
        ["Aronia:Authoring:DevelopmentToken"] = null,
        ["Aronia:PageCache:Megabytes"] = "8",
    };

    private static Task<AroniaTestHost> StartAsync(HangSwitch hang, TimeSpan? pageTimeout = null, Action<RazorSiteOptions>? configure = null,
        Action<AroniaBuilder>? services = null, bool listen = false, params string[] more) =>
        SiteHost.StartAsync(
            configure: o =>
            {
                o.PageTimeout = pageTimeout ?? PageLimit;
                configure?.Invoke(o);
            },
            configuration: SiteHost.Public,
            more: cms =>
            {
                cms.Services.AddSingleton<IStorage>(sp => new HangingStorage(TestDb.StorageOf(sp), hang));
                services?.Invoke(cms);
            },
            listen: listen).SeededAsync(more);

    /// <summary>A host in the test environment (the error page, not the developer's), seeded, with the page cache following.</summary>
    private static async Task<AroniaTestHost> ProductionAsync(HangSwitch hang, TimeSpan? pageTimeout = null, Action<RazorSiteOptions>? configure = null,
        Action<AroniaBuilder>? services = null, bool listen = false, params string[] more)
    {
        var seeded = await StartAsync(hang, pageTimeout, configure, services, listen, more);
        var host = await seeded.RestartAsync(Production());
        await host.Services.GetRequiredService<PageCacheFollower>().FollowAsync(TestContext.Current.CancellationToken);
        return host;
    }

    /// <summary>
    /// Sends the request, waits until the read that hangs has been reached (the <paramref name="reached"/>th one), and only
    /// then lets the page's time limit run out on the host's clock. A slow machine can no longer run out of time before
    /// the page gets to the read.
    /// </summary>
    private static async Task<SiteHost.Reply> GetUntilTheLimitAsync(AroniaTestHost host, HangSwitch hang, string path, TimeSpan? limit = null)
    {
        var before = hang.Reached;
        var request = host.GetAsync(path);
        await UntilAsync(() => hang.Reached > before);
        host.Clock.Advance(limit ?? PageLimit);
        return await request;
    }

    /// <summary>Waits for something other requests do, with a bound that only stops a hang.</summary>
    private static async Task UntilAsync(Func<bool> done)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (!done())
        {
            stop.Token.ThrowIfCancellationRequested();
            await Task.Yield();
        }
    }

    private static async Task AssertErrorPageAsync(Task<SiteHost.Reply> answering, Stopwatch started)
    {
        var reply = await answering;
        started.Stop();
        Assert.Equal(HttpStatusCode.ServiceUnavailable, reply.Status);
        Assert.Equal("1", reply.Header("Retry-After"));
        Assert.Equal("no-store", reply.Header("Cache-Control"));
        Assert.Equal("nosniff", reply.Header("X-Content-Type-Options"));
        Assert.Contains("<h1>Something broke</h1>", reply.Text, StringComparison.Ordinal);
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(8), $"the answer took {started.Elapsed}");
    }

    [Fact]
    public async Task A_hanging_database_ends_at_the_page_timeout_with_the_error_page_and_nothing_is_kept()
    {
        var hang = new HangSwitch();
        await using var host = await ProductionAsync(hang);
        hang.Enabled = true;

        var started = Stopwatch.StartNew();
        var reply = await GetUntilTheLimitAsync(host, hang, "/en/jam");
        started.Stop();

        await AssertErrorPageAsync(Task.FromResult(reply), started);
        Assert.True(hang.Started.Task.IsCompleted, "the page read from the database");
        Assert.Equal(0, host.Services.GetRequiredService<PageCache>().Count);

        // The database answers again: the next request tries again and is served (never a kept error).
        hang.Enabled = false;
        var next = await host.GetAsync("/en/jam");
        Assert.Equal(HttpStatusCode.OK, next.Status);
        Assert.Equal("miss", next.Header("X-Aronia-Cache"));
        Assert.Contains("<h1>Jam</h1>", next.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_page_that_runs_out_of_time_beside_another_lets_both_get_the_error_page_and_the_next_renders()
    {
        var hang = new HangSwitch();
        await using var host = await ProductionAsync(hang);
        hang.Enabled = true;

        var started = Stopwatch.StartNew();
        var cache = host.Services.GetRequiredService<PageCache>();
        var bothRequests = Task.WhenAll(
            Task.Run(() => host.GetAsync("/en/jam")),
            Task.Run(() => host.GetAsync("/en/jam")));
        await UntilAsync(() => hang.Reached >= 1 && cache.Waiting == 1);
        host.Clock.Advance(PageLimit);
        var both = await bothRequests;
        started.Stop();
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(8), $"the answers took {started.Elapsed}");
        foreach (var reply in both)
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, reply.Status);
            Assert.Equal("no-store", reply.Header("Cache-Control"));
            Assert.Contains("<h1>Something broke</h1>", reply.Text, StringComparison.Ordinal);
        }
        Assert.Equal(0, host.Services.GetRequiredService<PageCache>().Count);

        // One more while the database still hangs: rendered alone at its own limit, never served a kept error.
        var alone = await GetUntilTheLimitAsync(host, hang, "/en/jam");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, alone.Status);
        Assert.Null(alone.Header("X-Aronia-Cache"));

        hang.Enabled = false;
        var next = await host.GetAsync("/en/jam");
        Assert.Equal(HttpStatusCode.OK, next.Status);
        Assert.Contains("<h1>Jam</h1>", next.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_read_in_a_template_that_hangs_answers_the_error_page_not_a_half_rendered_page()
    {
        // The route lookup and the page document answer; the template's own listing is what hangs.
        var hang = new HangSwitch { HangRoute = false, HangDocumentsFrom = 1 };
        await using var host = await ProductionAsync(hang);
        hang.Enabled = true;

        var started = Stopwatch.StartNew();
        var reply = await GetUntilTheLimitAsync(host, hang, "/en");
        started.Stop();

        await AssertErrorPageAsync(Task.FromResult(reply), started);
        Assert.DoesNotContain("Hjem", reply.Text, StringComparison.Ordinal);
        Assert.True(hang.Started.Task.IsCompleted, "the template's own read was reached");
        Assert.Equal(0, host.Services.GetRequiredService<PageCache>().Count);

        hang.Enabled = false;
        var next = await host.GetAsync("/en");
        Assert.Equal(HttpStatusCode.OK, next.Status);
        Assert.Contains("<h1>Hjem", next.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_read_in_a_layout_that_hangs_answers_the_error_page()
    {
        var hang = new HangSwitch { HangRoute = false, HangDocumentsFrom = 1 };
        await using var host = await ProductionAsync(hang, more: SiteHost.Page("plain", "simple", "home", "Simple"));
        hang.Enabled = true;

        var started = Stopwatch.StartNew();
        var reply = await GetUntilTheLimitAsync(host, hang, "/en/simple?layout-read");
        started.Stop();

        await AssertErrorPageAsync(Task.FromResult(reply), started);
        Assert.True(hang.Started.Task.IsCompleted, "the layout's own read was reached");
        Assert.Equal(0, host.Services.GetRequiredService<PageCache>().Count);
    }

    [Fact]
    public async Task A_read_in_a_component_view_that_hangs_answers_the_error_page()
    {
        var hang = new HangSwitch { HangRoute = false, HangDocumentsFrom = 1 };
        await using var host = await ProductionAsync(hang,
            more: SiteHost.Page("story", "featured", "home", "Featured", "\"rank\": 9, \"feature\": { \"type\": \"banner\", \"key\": \"f\", \"fields\": { \"text\": \"Promo\" } }"));
        hang.Enabled = true;

        var started = Stopwatch.StartNew();
        var reply = await GetUntilTheLimitAsync(host, hang, "/en/featured?component-read");
        started.Stop();

        await AssertErrorPageAsync(Task.FromResult(reply), started);
        Assert.True(hang.Started.Task.IsCompleted, "the component view's own read was reached");
        Assert.Equal(0, host.Services.GetRequiredService<PageCache>().Count);
    }

    [Fact]
    public async Task A_search_that_hangs_answers_the_error_page()
    {
        // The plain page with the heading "Search" runs the site's search in its template.
        var hang = new HangSwitch { HangRoute = false, HangSearch = true };
        await using var host = await ProductionAsync(hang, more: SiteHost.Page("plain", "find", "home", "Search"));
        hang.Enabled = true;

        var started = Stopwatch.StartNew();
        var reply = await GetUntilTheLimitAsync(host, hang, "/en/find");
        started.Stop();

        await AssertErrorPageAsync(Task.FromResult(reply), started);
        Assert.True(hang.Started.Task.IsCompleted, "the search was reached");
        Assert.Equal(0, host.Services.GetRequiredService<PageCache>().Count);
    }

    [Fact]
    public async Task A_template_that_catches_the_timeout_itself_still_answers_the_503_error_page_and_keeps_nothing()
    {
        var hang = new HangSwitch { HangRoute = false, HangDocumentsFrom = 1 };
        await using var host = await ProductionAsync(hang);
        hang.Enabled = true;

        var started = Stopwatch.StartNew();
        var reply = await GetUntilTheLimitAsync(host, hang, "/en?caught");
        started.Stop();
        await AssertErrorPageAsync(Task.FromResult(reply), started);
        Assert.Equal("no-store", reply.Header("Cache-Control"));
        Assert.Null(reply.Header("X-Aronia-Cache"));
        Assert.Equal(0, host.Services.GetRequiredService<PageCache>().Count);
    }

    [Fact]
    public async Task A_template_read_that_hangs_on_a_site_only_host_answers_the_error_page()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "A site-only host is a second process on the database, which SQLite storage refuses (HostRuleTests.A_site_only_host_is_refused_everywhere).");
        var hang = new HangSwitch { HangRoute = false, HangDocumentsFrom = 1 };
        await using var cms = await ProductionAsync(hang);
        await using var site = await cms.StartReplicaAsync(new Dictionary<string, string?> { ["Aronia:Roles"] = "site" });
        hang.Enabled = true;

        var started = Stopwatch.StartNew();
        var reply = await GetUntilTheLimitAsync(site, hang, "/en");
        started.Stop();

        await AssertErrorPageAsync(Task.FromResult(reply), started);
        Assert.DoesNotContain("Hjem", reply.Text, StringComparison.Ordinal);
        Assert.True(site.Services.GetRequiredService<HostInfo>().SiteOnly);
        Assert.Equal(0, site.Services.GetRequiredService<PageCache>().Count);
    }

    [Fact]
    public async Task A_write_lock_held_on_the_SQLite_file_only_checks_that_the_page_ends()
    {
        Assert.SkipUnless(SqliteTestStorage.Selected, "A file lock held by another connection is the SQLite storage's own case.");
        var hang = new HangSwitch();
        await using var host = await ProductionAsync(hang);
        var path = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder(host.ConnectionString).DataSource;
        await using var writer = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=False;Default Timeout=1");
        await writer.OpenAsync(TestContext.Current.CancellationToken);
        await using (var begin = writer.CreateCommand())
        {
            begin.CommandText = "PRAGMA locking_mode = EXCLUSIVE; BEGIN EXCLUSIVE;";
            await begin.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        var started = Stopwatch.StartNew();
        var reply = await host.GetAsync("/en/jam");
        started.Stop();
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(8), $"the answer took {started.Elapsed}");
        // WAL lets a reader read beside a writer (a 200), and if the exclusive lock blocks it, the page's
        // 300 ms limit answers the error page (503). Either way, never a hang.
        Assert.True(reply.Status is HttpStatusCode.OK or HttpStatusCode.ServiceUnavailable, $"status {reply.Status}");
    }

    [Fact]
    public async Task A_PageTimeout_too_large_for_a_timer_is_capped_and_the_page_still_answers()
    {
        var hang = new HangSwitch();
        await using var host = await ProductionAsync(hang, TimeSpan.FromDays(36500));
        var reply = await host.GetAsync("/en/jam");
        Assert.Equal(HttpStatusCode.OK, reply.Status);
        Assert.Contains("<h1>Jam</h1>", reply.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_read_in_a_template_given_the_page_token_ends_in_the_503_error_page_and_the_next_request_has_the_content()
    {
        for (var raw = 0; raw < 2; raw++)
        {
            var hang = new HangSwitch { HangRoute = false, HangDocumentsFrom = raw == 0 ? 1 : 0 };
            var rendering = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var gate = new RenderGate();
            await using var host = await ProductionAsync(hang, services: cms => cms.Services.AddSingleton(gate),
                more: SiteHost.Page("plain", "simple", "home", "Simple"));
            hang.Enabled = true;

            var started = Stopwatch.StartNew();
            // raw == 0: the template's own query given SiteRequest.CancellationToken. raw == 1: an app's own wait given
            // it, whose OperationCanceledException Blazor ignores and the page finishes rendering after the limit.
            SiteHost.Reply reply;
            if (raw == 0)
            {
                reply = await GetUntilTheLimitAsync(host, hang, "/en/simple?own-token");
            }
            else
            {
                gate.Hold = (_, _) =>
                {
                    rendering.TrySetResult();
                    return Task.CompletedTask;
                };
                var request = host.GetAsync("/en/simple?raw-token");
                await rendering.Task.WaitAsync(TestContext.Current.CancellationToken);
                host.Clock.Advance(PageLimit);
                reply = await request;
            }
            started.Stop();

            await AssertErrorPageAsync(Task.FromResult(reply), started);
            Assert.Equal(0, host.Services.GetRequiredService<PageCache>().Count);

            hang.Enabled = false;
            hang.Release();
            var next = await host.GetAsync("/en/simple");
            Assert.Equal(HttpStatusCode.OK, next.Status);
            Assert.Contains("<h1>Simple</h1>", next.Text, StringComparison.Ordinal);
            Assert.Equal("miss", next.Header("X-Aronia-Cache"));
        }
    }

    [Fact]
    public async Task A_refused_preview_cookie_is_never_public_and_still_reads_as_the_visitor()
    {
        var asked = 0;
        void Visitors(RazorSiteOptions o) => o.VisitorGroups = context =>
        {
            asked++;
            return ValueTask.FromResult<IReadOnlyCollection<string>?>(context.Request.Headers["X-Test-Groups"] is [{ } groups] ? groups.Split(',', StringSplitOptions.RemoveEmptyEntries) : null);
        };
        await using var host = await ProductionAsync(new HangSwitch(), pageTimeout: TimeSpan.FromSeconds(5), configure: Visitors);
        const string Expired = "aronia_preview=arp_expiredexpired12";

        var anonymous = await host.GetAsync("/en/jam", headers: ("Cookie", Expired));
        Assert.Equal((HttpStatusCode.OK, "private, max-age=0", (string?)null), (anonymous.Status, anonymous.Header("Cache-Control"), anonymous.Header("X-Aronia-Cache")));
        Assert.Contains("<h1>Jam</h1>", anonymous.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("Inside: Jam", anonymous.Text, StringComparison.Ordinal);

        asked = 0;
        var member = await host.GetAsync("/en/jam", null, null, ("Cookie", Expired), ("X-Test-Groups", "members"));
        Assert.Equal((HttpStatusCode.OK, "private, max-age=0", (string?)null), (member.Status, member.Header("Cache-Control"), member.Header("X-Aronia-Cache")));
        Assert.Contains("Inside: Jam", member.Text, StringComparison.Ordinal);
        Assert.True(asked > 0, "the visitor hook was asked for a refused preview");
        Assert.Equal(0, host.Services.GetRequiredService<PageCache>().Count);

        // A route that sets a public Cache-Control itself is still never public with a refused preview cookie.
        var publicOne = await host.GetAsync("/en?cache=public,%20max-age=600", headers: ("Cookie", Expired));
        Assert.Equal((HttpStatusCode.OK, "private, max-age=0"), (publicOne.Status, publicOne.Header("Cache-Control")));
        Assert.Equal(0, host.Services.GetRequiredService<PageCache>().Count);
    }

    [Fact]
    public async Task A_visitor_hook_that_throws_in_a_preview_with_a_refused_token_answers_the_500_page()
    {
        void Visitors(RazorSiteOptions o) => o.VisitorGroups = context => throw new InvalidOperationException("sign-in lookup failed");
        await using var host = await ProductionAsync(new HangSwitch(), pageTimeout: TimeSpan.FromSeconds(5), configure: Visitors);
        var reply = await host.GetAsync("/en/jam", headers: ("Cookie", "aronia_preview=arp_expiredexpired12"));
        Assert.Equal((HttpStatusCode.InternalServerError, "no-store", "nosniff"), (reply.Status, reply.Header("Cache-Control"), reply.Header("X-Content-Type-Options")));
        Assert.Equal("frame-ancestors 'self'", reply.Header("Content-Security-Policy"));
        Assert.Contains("Something went wrong", reply.Text, StringComparison.Ordinal);
        Assert.Equal(0, host.Services.GetRequiredService<PageCache>().Count);
    }

    [Fact]
    public async Task A_valid_preview_cookie_is_private_no_store_and_does_not_ask_the_visitor_hook()
    {
        var asked = 0;
        await using var host = await SiteHost.StartAsync(
            configure: o =>
            {
                o.PageTimeout = TimeSpan.FromSeconds(5);
                o.VisitorGroups = context =>
                {
                    asked++;
                    return ValueTask.FromResult<IReadOnlyCollection<string>?>(null);
                };
            },
            configuration: new Dictionary<string, string?>(SiteHost.Public) { ["Aronia:PageCache:Megabytes"] = "8" }).SeededAsync();
        var made = await host.SendAsync("preview-tokens", new System.Text.Json.Nodes.JsonObject { ["site"] = "main", ["shared"] = true });
        Assert.Equal(HttpStatusCode.Created, made.Status);
        var previewToken = (string)made.Json["secret"]!;

        asked = 0;
        var preview = await host.GetAsync("/en/jam", headers: ("Cookie", $"aronia_preview={previewToken}"));
        Assert.Equal((HttpStatusCode.OK, "private, no-store", (string?)null), (preview.Status, preview.Header("Cache-Control"), preview.Header("X-Aronia-Cache")));
        Assert.Contains("Jam", preview.Text, StringComparison.Ordinal);
        Assert.Equal(0, asked);
        Assert.Equal(0, host.Services.GetRequiredService<PageCache>().Count);
        // A route's own public Cache-Control is overridden by a valid preview too.
        var publicOne = await host.GetAsync("/en?cache=public,%20max-age=600", headers: ("Cookie", $"aronia_preview={previewToken}"));
        Assert.Equal((HttpStatusCode.OK, "private, no-store"), (publicOne.Status, publicOne.Header("Cache-Control")));
        Assert.Equal(0, asked);
    }

    [Fact]
    public void A_visitor_who_left_is_not_handled_as_a_failure_at_the_limit_too()
    {
        var timeout = new PageTimeoutException(TimeSpan.FromSeconds(1));
        var present = new DefaultHttpContext();
        var left = new DefaultHttpContext { RequestAborted = new CancellationToken(canceled: true) };
        Assert.True(SitePages.Handles(present, timeout));
        Assert.False(SitePages.Handles(left, timeout));
        Assert.False(SitePages.Handles(left, new OperationCanceledException(left.RequestAborted)));
        Assert.True(SitePages.Handles(present, new InvalidOperationException("failed")));
    }

    [Fact]
    public async Task A_visitor_who_leaves_during_a_hang_is_not_logged_as_a_failed_page()
    {
        foreach (var path in new[] { "/en", "/en/simple?own-token", "/en/simple?raw-token" })
        {
            var logs = new CollectingLogs();
            var hang = new HangSwitch { HangRoute = false, HangDocumentsFrom = path.Contains("raw-token", StringComparison.Ordinal) ? 0 : 1 };
            await using var host = await ProductionAsync(
                hang,
                pageTimeout: TimeSpan.FromSeconds(5),
                services: cms => cms.Services.AddSingleton<ILoggerProvider>(logs),
                listen: true,
                more: SiteHost.Page("plain", "simple", "home", "Simple"));
            hang.Enabled = true;
            using var client = new HttpClient { BaseAddress = host.Address };
            using var leaving = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
            var reply = client.GetAsync(path, leaving.Token);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reply);
            // Let the request's abort reach the site and its render finish.
            await Task.Delay(300, TestContext.Current.CancellationToken);
            Assert.DoesNotContain(logs.Lines, line => line.Contains("failed to render", StringComparison.Ordinal));
            hang.Enabled = false;
            hang.Release();
        }
    }

    private sealed class CollectingLogs : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Lines { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Enqueue(formatter(state, exception));

        public void Dispose()
        {
        }
    }

    [Fact]
    public void A_negative_PageTimeout_is_refused_when_the_site_is_added()
    {
        var services = new ServiceCollection();
        Assert.Throws<ArgumentOutOfRangeException>(() => services.AddAroniaCore(cms =>
        {
            cms.AddContentModel<SiteModel>();
            cms.AddRazorSite<App>(o => o.PageTimeout = TimeSpan.FromSeconds(-1));
        }));
    }

    [Fact]
    public async Task PageTimeout_zero_turns_the_limit_off()
    {
        var hang = new HangSwitch();
        await using var seeded = await StartAsync(hang, TimeSpan.Zero);
        await using var host = await seeded.RestartAsync(Production());
        hang.Enabled = true;
        // With no page limit a read is bounded only by the database driver's own timeouts: it starts and is not
        // answered at a page limit, then the test releases the read by turning the hang off.
        var request = host.GetAsync("/en/jam");
        await Task.WhenAny(hang.Started.Task, Task.Delay(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.True(hang.Started.Task.IsCompleted, "the page read from the database");
        hang.Enabled = false;
        hang.Release();
        var reply = await request;
        // Never the page limit's 503 with Retry-After.
        Assert.True(reply.Status is HttpStatusCode.OK or HttpStatusCode.InternalServerError, $"status {reply.Status}");
    }
}

/// <summary>Switches the hanging database on, says what it hangs, and releases the reads it held.</summary>
public sealed class HangSwitch
{
    private readonly TaskCompletionSource<RouteMatch?> _route = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<DocumentPage> _documents = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _reachedSync = new();
    private int _documentsSeen;
    private int _reached;

    public volatile bool Enabled;

    /// <summary>Whether the route lookup is held (the default).</summary>
    public bool HangRoute { get; init; } = true;

    /// <summary>Holds <c>QueryDocumentsAsync</c> from this call on while enabled (1: the first, 2: the second); 0: never.</summary>
    public int HangDocumentsFrom { get; init; }

    /// <summary>Whether a full-text search is held.</summary>
    public bool HangSearch { get; init; }

    /// <summary>Completes when a read is held.</summary>
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>How many reads have been held.</summary>
    public int Reached
    {
        get
        {
            lock (_reachedSync)
            {
                return _reached;
            }
        }
    }

    internal Task<RouteMatch?> Route => _route.Task;

    internal Task<DocumentPage> Documents => _documents.Task;

    internal bool NextDocuments() => HangDocumentsFrom > 0 && Interlocked.Increment(ref _documentsSeen) >= HangDocumentsFrom;

    internal void Reach()
    {
        lock (_reachedSync)
        {
            _reached++;
        }
        Started.TrySetResult();
    }

    internal void Release()
    {
        _route.TrySetCanceled();
        _documents.TrySetCanceled();
    }
}

/// <summary>The real storage, with a page's queries held while the hang is on.</summary>
internal sealed class HangingStorage(IStorage inner, HangSwitch hang) : IStorage
{
    private readonly IQueryStore _query = HangingQueryStore.Wrap(inner.Query, hang);

    public IQueryStore Query => _query;

    public Aronia.Events.IEventLog EventLog => inner.EventLog;

    public bool IsShared => inner.IsShared;

    public bool KeepsCallersThread => inner.KeepsCallersThread;

    public ValueTask MigrateAsync(CancellationToken cancellationToken) => inner.MigrateAsync(cancellationToken);

    public ValueTask<bool> IsMigratedAsync(CancellationToken cancellationToken) => inner.IsMigratedAsync(cancellationToken);

    public ValueTask<IStorageSession> BeginAsync(CancellationToken cancellationToken) => inner.BeginAsync(cancellationToken);

    public ValueTask<IStorageSession> BeginAsync(EntriesTurn? turn, CancellationToken cancellationToken) => inner.BeginAsync(turn, cancellationToken);

    public ValueTask<EntriesTurn?> WaitForEntriesAsync(Exception busy, TimeSpan wait, CancellationToken cancellationToken) => inner.WaitForEntriesAsync(busy, wait, cancellationToken);

    public ValueTask<IStorageSession> BeginReadAsync(CancellationToken cancellationToken) => inner.BeginReadAsync(cancellationToken);

    public ValueTask<IStorageSession> BeginQueryReadAsync(CancellationToken cancellationToken) => inner.BeginQueryReadAsync(cancellationToken);

    public bool IsStatementTimeout(Exception exception) => inner.IsStatementTimeout(exception);

    public ValueTask<ConnectionBudget?> GetConnectionBudgetAsync(IStorageSession session, CancellationToken cancellationToken) => inner.GetConnectionBudgetAsync(session, cancellationToken);

    public ValueTask<StorageStatus?> GetStatusAsync(IStorageSession session, CancellationToken cancellationToken) => inner.GetStatusAsync(session, cancellationToken);

    public bool IsDataError(Exception exception) => inner.IsDataError(exception);

    public bool IsTransient(Exception exception) => inner.IsTransient(exception);

    public bool IsUnavailable(Exception exception) => inner.IsUnavailable(exception);

    public bool IsOutOfLocks(Exception exception) => inner.IsOutOfLocks(exception);

    public bool IsEntriesBusy(Exception exception) => inner.IsEntriesBusy(exception);
}

/// <summary>
/// Passes every call through, except the queries the hang switch names while it is on: those wait for a release that
/// never comes, as a database that accepted the connection and stopped answering does (the cancellation token is
/// ignored).
/// </summary>
internal class HangingQueryStore : DispatchProxy
{
    private IQueryStore _inner = null!;
    private HangSwitch _hang = null!;

    public static IQueryStore Wrap(IQueryStore inner, HangSwitch hang)
    {
        var proxy = Create<IQueryStore, HangingQueryStore>();
        var self = (HangingQueryStore)proxy;
        self._inner = inner;
        self._hang = hang;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (_hang.Enabled)
        {
            switch (targetMethod!.Name)
            {
                case nameof(IQueryStore.FindRouteAsync) when _hang.HangRoute:
                    _hang.Reach();
                    return new ValueTask<RouteMatch?>(_hang.Route);
                case nameof(IQueryStore.QueryDocumentsAsync) when _hang.NextDocuments():
                    _hang.Reach();
                    return new ValueTask<DocumentPage>(_hang.Documents);
                case nameof(IQueryStore.SearchAsync) when _hang.HangSearch:
                    _hang.Reach();
                    return new ValueTask<DocumentPage>(_hang.Documents);
                default:
                    break;
            }
        }
        try
        {
            return targetMethod!.Invoke(_inner, args);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }
}
