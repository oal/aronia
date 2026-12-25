using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Content;
using Aronia.Hosting;
using Aronia.Operations;
using Aronia.Query;
using Aronia.Razor.Tests.Site;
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
    private static Dictionary<string, string?> Production() => new(SiteHost.Public)
    {
        ["Aronia:Environment"] = "test",
        ["Aronia:Authoring:DevelopmentToken"] = null,
        ["Aronia:PageCache:Megabytes"] = "8",
    };

    private static Task<AroniaTestHost> StartAsync(HangSwitch hang, TimeSpan? pageTimeout = null, params string[] more) =>
        SiteHost.StartAsync(
            configure: o => o.PageTimeout = pageTimeout ?? TimeSpan.FromMilliseconds(300),
            configuration: SiteHost.Public,
            more: cms =>
            {
                cms.Services.AddSingleton<IStorage>(sp => new HangingStorage(TestDb.StorageOf(sp), hang));
            }).SeededAsync(more);

    /// <summary>A host in the test environment (the error page, not the developer's), seeded, with the page cache following.</summary>
    private static async Task<AroniaTestHost> ProductionAsync(HangSwitch hang, TimeSpan? pageTimeout = null, params string[] more)
    {
        var seeded = await StartAsync(hang, pageTimeout, more);
        var host = await seeded.RestartAsync(Production());
        await host.Services.GetRequiredService<PageCacheFollower>().FollowAsync(TestContext.Current.CancellationToken);
        return host;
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
        var reply = await host.GetAsync("/en/jam");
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
        var both = await Task.WhenAll(
            Task.Run(() => host.GetAsync("/en/jam")),
            Task.Run(() => host.GetAsync("/en/jam")));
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
        var alone = await host.GetAsync("/en/jam");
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
        var reply = await host.GetAsync("/en");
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
        var reply = await host.GetAsync("/en/simple?layout-read");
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
        var reply = await host.GetAsync("/en/featured?component-read");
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
        var reply = await host.GetAsync("/en/find");
        started.Stop();

        await AssertErrorPageAsync(Task.FromResult(reply), started);
        Assert.True(hang.Started.Task.IsCompleted, "the search was reached");
        Assert.Equal(0, host.Services.GetRequiredService<PageCache>().Count);
    }

    [Fact]
    public async Task A_template_that_catches_the_timeout_itself_still_does_not_have_its_page_kept()
    {
        var hang = new HangSwitch { HangRoute = false, HangDocumentsFrom = 1 };
        await using var host = await ProductionAsync(hang);
        hang.Enabled = true;

        var reply = await host.GetAsync("/en?caught");
        Assert.Equal(HttpStatusCode.OK, reply.Status);
        Assert.Contains("<p id=\"caught\">The stories took too long.</p>", reply.Text, StringComparison.Ordinal);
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
        var reply = await site.GetAsync("/en");
        started.Stop();

        await AssertErrorPageAsync(Task.FromResult(reply), started);
        Assert.DoesNotContain("Hjem", reply.Text, StringComparison.Ordinal);
        Assert.True(site.Services.GetRequiredService<HostInfo>().SiteOnly);
        Assert.Equal(0, site.Services.GetRequiredService<PageCache>().Count);
    }

    [Fact]
    public async Task A_lock_held_on_the_SQLite_file_still_answers_the_page_at_the_limit()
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
    private int _documentsSeen;

    public volatile bool Enabled;

    /// <summary>Whether the route lookup is held (the default).</summary>
    public bool HangRoute { get; init; } = true;

    /// <summary>Holds <c>QueryDocumentsAsync</c> from this call on while enabled (1: the first, 2: the second); 0: never.</summary>
    public int HangDocumentsFrom { get; init; }

    /// <summary>Whether a full-text search is held.</summary>
    public bool HangSearch { get; init; }

    /// <summary>Completes when a read is held.</summary>
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal Task<RouteMatch?> Route => _route.Task;

    internal Task<DocumentPage> Documents => _documents.Task;

    internal bool NextDocuments() => HangDocumentsFrom > 0 && Interlocked.Increment(ref _documentsSeen) >= HangDocumentsFrom;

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
                    _hang.Started.TrySetResult();
                    return new ValueTask<RouteMatch?>(_hang.Route);
                case nameof(IQueryStore.QueryDocumentsAsync) when _hang.NextDocuments():
                    _hang.Started.TrySetResult();
                    return new ValueTask<DocumentPage>(_hang.Documents);
                case nameof(IQueryStore.SearchAsync) when _hang.HangSearch:
                    _hang.Started.TrySetResult();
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
