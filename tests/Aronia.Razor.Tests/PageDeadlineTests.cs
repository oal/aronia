using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Content;
using Aronia.Hosting;
using Aronia.Postgres;
using Aronia.Query;
using Aronia.Razor.Tests.Site;
using Aronia.Storage;
using Aronia.Testing;

namespace Aronia.Razor.Tests;

/// <summary>
/// A page view's one time limit (<see cref="RazorSiteOptions.PageTimeout"/>): a database that accepts asks and never
/// answers (a hung socket, a stopped server) ends at the limit with the site's error page, 503, no-store and the
/// protective headers, and nothing is kept for the next request.
/// </summary>
public sealed class PageDeadlineTests
{
    private static Dictionary<string, string?> Production() => new(SiteHost.Public)
    {
        ["Aronia:Environment"] = "test",
        ["Aronia:Authoring:DevelopmentToken"] = null,
        ["Aronia:PageCache:Megabytes"] = "8",
    };

    private static Task<AroniaTestHost> StartAsync(HangSwitch hang, TimeSpan? pageTimeout = null) =>
        SiteHost.StartAsync(
            configure: o => o.PageTimeout = pageTimeout ?? TimeSpan.FromMilliseconds(300),
            configuration: SiteHost.Public,
            more: cms =>
            {
                cms.Services.AddSingleton<IStorage>(sp => new HangingStorage(sp.GetRequiredService<PostgresStorage>(), hang));
            }).SeededAsync();

    [Fact]
    public async Task A_hanging_database_ends_at_the_page_timeout_with_the_error_page_and_nothing_is_kept()
    {
        var hang = new HangSwitch();
        await using var seeded = await StartAsync(hang);
        await using var host = await seeded.RestartAsync(Production());
        await host.Services.GetRequiredService<PageCacheFollower>().FollowAsync(TestContext.Current.CancellationToken);
        hang.Enabled = true;

        var started = Stopwatch.StartNew();
        var reply = await host.GetAsync("/en/jam");
        started.Stop();

        Assert.Equal(HttpStatusCode.ServiceUnavailable, reply.Status);
        Assert.Equal("1", reply.Header("Retry-After"));
        Assert.Equal("no-store", reply.Header("Cache-Control"));
        Assert.Equal("nosniff", reply.Header("X-Content-Type-Options"));
        Assert.Contains("<h1>Something broke</h1>", reply.Text, StringComparison.Ordinal);
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(8), $"the answer took {started.Elapsed}");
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
        await using var seeded = await StartAsync(hang, TimeSpan.FromMilliseconds(300));
        await using var host = await seeded.RestartAsync(Production());
        await host.Services.GetRequiredService<PageCacheFollower>().FollowAsync(TestContext.Current.CancellationToken);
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
        // With no page limit a read is bounded only by the database driver's own timeouts: it starts and is still
        // waiting after a moment, then the test releases it by turning the hang off for new reads.
        var request = host.GetAsync("/en/jam");
        await Task.WhenAny(hang.Started.Task, Task.Delay(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.True(hang.Started.Task.IsCompleted, "the page read from the database");
        hang.Enabled = false;
        hang.Release();
        var reply = await request;
        // The released read answers the page (or an error if the driver dropped it), never PageTimeout's plain 503 with
        // Retry-After from a limit that is off.
        Assert.True(reply.Status is HttpStatusCode.OK or HttpStatusCode.InternalServerError, $"status {reply.Status}");
    }
}

/// <summary>Switches the hanging database on, and releases the reads it held.</summary>
public sealed class HangSwitch
{
    private readonly TaskCompletionSource<RouteMatch?> _route = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<DocumentPage> _documents = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public volatile bool Enabled;

    /// <summary>Completes when a read is held.</summary>
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal Task<RouteMatch?> Route => _route.Task;

    internal Task<DocumentPage> Documents => _documents.Task;

    internal void Release()
    {
        _route.TrySetCanceled();
        _documents.TrySetCanceled();
    }
}

/// <summary>The real storage, with the Query API's read store held on a page's first query while it hangs.</summary>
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
/// Passes every call through, except a page's first queries while the hang is on: those wait for a release that never
/// comes, as a database that accepted the connection and stopped answering does (the cancellation token is ignored).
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
                case nameof(IQueryStore.FindRouteAsync):
                    _hang.Started.TrySetResult();
                    return new ValueTask<RouteMatch?>(_hang.Route);
                case nameof(IQueryStore.QueryDocumentsAsync):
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
