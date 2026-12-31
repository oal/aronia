using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Aronia.AspNetCore;
using Aronia.Hosting;
using Aronia.Operations;
using Aronia.Postgres;
using Aronia.RateLimits;
using Aronia.Schema;
using Aronia.Sqlite;
using Aronia.Statistics;
using Aronia.Storage;
using Aronia.TestModel;
using Aronia.TestStorage;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// The startup read warm-up (docs/spec/02-architecture.md#processes-and-roles): one read of the site's root through the query engine
/// before the host reports ready, only where pages or the Query API are served, and never a reason for a start to fail.
/// </summary>
public sealed class StartupReadWarmupTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<TestDatabase> CreateDatabaseAsync(Action<AroniaBuilder>? configure = null)
    {
        void Configure(AroniaBuilder cms)
        {
            cms.AddContentModel<TestModel.TestModel>();
            configure?.Invoke(cms);
        }
        return TestDatabase.Replacement is { } create
            ? await create(TestModel.TestModel.Model, Configure).ConfigureAwait(false)
            : await (await AroniaPostgres.GetSharedAsync().ConfigureAwait(false)).CreateDatabaseAsync(TestModel.TestModel.Model, Configure, Ct).ConfigureAwait(false);
    }

    private static async Task<TestApp> StartAsync(TestDatabase database, Action<AroniaBuilder>? configure = null, IReadOnlyDictionary<string, string?>? configuration = null,
        Action<WebApplication>? map = null, WarmupCounts? counts = null, FakeTimeProvider? clock = null)
    {
        counts ??= new WarmupCounts();
        configure ??= cms => cms.AddSite<MainSite>();
        var logs = new ConcurrentQueue<LogEntry>();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development", Args = AroniaTestHost.WithoutFileWatching });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders().SetMinimumLevel(LogLevel.Warning).AddProvider(new Collecting(logs));
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Aronia:Environment"] = "development",
            ["Aronia:Authoring:DevelopmentToken"] = AroniaTestHost.DevelopmentToken,
            ["Aronia:Roles"] = "web",
        });
        if (configuration is not null)
        {
            builder.Configuration.AddInMemoryCollection(configuration);
        }
        var time = clock ?? new FakeTimeProvider(AroniaTestHost.DefaultStart);
        builder.Services.AddSingleton<TimeProvider>(time);
        builder.AddAronia(cms =>
        {
            database.Use(cms);
            cms.AddContentModel<TestModel.TestModel>();
            configure?.Invoke(cms);
        });
        builder.Services.AddSingleton<IStorage>(sp => new WarmupCountingStorage(TestDb.StorageOf(sp), counts));
        var app = builder.Build();
        (map ?? (a => a.MapAronia()))(app);
        await app.StartAsync(Ct).ConfigureAwait(false);
        return new TestApp(app, counts, logs, time);
    }

    private static async Task AssertNoConnectionHeldAsync(TestApp app, TestDatabase database)
    {
        if (SqliteTestStorage.Selected)
        {
            var storage = (SqliteStorage)TestDb.StorageOf(app.App.Services);
            var options = app.App.Services.GetRequiredService<IOptions<SqliteStorageOptions>>().Value;
            Assert.Equal(options.MaxConnections, storage.Connections.Sessions.CurrentCount);
            Assert.Equal(1, storage.Connections.Writer.CurrentCount);
        }
        else
        {
            await using var db = await TestDb.OpenAsync(database.ConnectionString).ConfigureAwait(false);
            Assert.Equal(0, await db.NumberAsync("SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND state LIKE 'idle in transaction%'").ConfigureAwait(false));
        }
    }

    [Fact]
    public async Task It_reads_only_where_the_site_or_the_query_api_is_served()
    {
        await using var database = await CreateDatabaseAsync(cms => cms.AddSite<MainSite>());
        await using (var authoring = await StartAsync(database, map: app => app.MapAroniaAuthoring()))
        {
            Assert.Equal(0, authoring.Counts.Count(nameof(IQueryStore.FindRouteAsync)));
        }
        await using (var query = await StartAsync(database, map: app => app.MapAroniaQuery()))
        {
            Assert.Equal(1, query.Counts.Count(nameof(IQueryStore.FindRouteAsync)));
        }
        await using (var all = await StartAsync(database))
        {
            Assert.Equal(1, all.Counts.Count(nameof(IQueryStore.FindRouteAsync)));
        }
    }

    [Fact]
    public async Task An_empty_database_with_no_page_is_fine_and_holds_no_connection()
    {
        await using var database = await CreateDatabaseAsync(cms => cms.AddSite<MainSite>());
        await using var app = await StartAsync(database);
        Assert.Equal(1, app.Counts.Count(nameof(IQueryStore.FindRouteAsync)));
        Assert.DoesNotContain(app.Logs, l => l.Category == typeof(StartupReadWarmup).FullName && l.Level >= LogLevel.Warning);
        await AssertNoConnectionHeldAsync(app, database);
    }

    [Fact]
    public async Task A_failing_read_is_logged_once_and_the_host_starts()
    {
        await using var database = await CreateDatabaseAsync(cms => cms.AddSite<MainSite>());
        var counts = new WarmupCounts();
        counts.FailFindRoute(new InvalidOperationException("boom"));
        await using var app = await StartAsync(database, counts: counts);
        Assert.Equal(1, counts.Count(nameof(IQueryStore.FindRouteAsync)));
        var logged = app.Logs.Where(l => l.Category == typeof(StartupReadWarmup).FullName).ToList();
        var entry = Assert.Single(logged);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Contains("boom", entry.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task It_stops_at_its_time_limit()
    {
        await using var database = await CreateDatabaseAsync(cms => cms.AddSite<MainSite>());
        var counts = new WarmupCounts { HangFindRoute = true };
        var clock = new FakeTimeProvider(AroniaTestHost.DefaultStart);
        var starting = StartAsync(database, counts: counts, clock: clock);
        await counts.StartedFindRoute.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        clock.Advance(TimeSpan.FromSeconds(3));
        await using var app = await starting;
        Assert.Equal(1, counts.Count(nameof(IQueryStore.FindRouteAsync)));
        Assert.DoesNotContain(app.Logs, l => l.Category == typeof(StartupReadWarmup).FullName && l.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task It_counts_no_statistics_and_no_rate_limit()
    {
        await using var database = await CreateDatabaseAsync(cms => cms.AddSite<MainSite>().AddStatistics());
        await using var app = await StartAsync(database, configure: cms => cms.AddSite<MainSite>().AddStatistics(), configuration: new Dictionary<string, string?>
        {
            ["Aronia:Statistics:Enabled"] = "true",
            ["Aronia:RateLimits:Enabled"] = "true",
        });
        await app.App.Services.GetRequiredService<StatisticsBuffer>().FlushAsync(Ct);
        await using var db = await TestDb.OpenAsync(database.ConnectionString);
        foreach (var table in new[] { "statistics_views", "statistics_referrers", "statistics_searches", "statistics_search_clicks", "statistics_missing", "statistics_bots", "statistics_bot_pages", "statistics_bot_latest", "statistics_dismissals" })
        {
            Assert.Equal(0, await db.NumberAsync($"SELECT count(*) FROM aronia.{table}"));
        }
        var limiter = app.App.Services.GetRequiredService<RateLimiter>();
        foreach (var kind in Enum.GetValues<RateLimitKind>())
        {
            Assert.Equal((0, 0), limiter.Size(RateLimitPolicies.Query, kind));
        }
    }

    [Fact]
    public async Task A_pending_schema_plan_is_fine()
    {
        var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>());
        try
        {
            var (author, _) = await Entries.DocsRootAsync(host);
            var manifest = JsonNode.Parse(TestModel.TestModel.ManifestJson)!.AsObject();
            var authorType = (JsonObject)manifest["types"]!.AsArray().Single(t => (string?)t!["key"] == "author")!;
            authorType["fields"]!.AsArray().Add(JsonNode.Parse(
                """{ "key": "nickname2", "kind": "text", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false }"""));
            manifest["hash"] = "sha256:older";
            await Database.ExecuteAsync(host, "UPDATE aronia.schema_revisions SET hash = 'sha256:older', manifest = $1::jsonb", manifest.ToJsonString());
            await Database.ExecuteAsync(host, "UPDATE aronia.versions SET data = data || '{\"nickname2\": \"KK\"}'::jsonb WHERE entry_id = $1::uuid", author);
            await Database.ExecuteAsync(host, "UPDATE aronia.published_documents SET doc = jsonb_set(doc, '{fields,nickname2}', '\"KK\"') WHERE entry_id = $1::uuid", author);

            host = await host.RestartAsync();
            Assert.True((bool)(await host.Authoring.GetJson("meta")).Expect(System.Net.HttpStatusCode.OK).Json["schemaPending"]!);
            Assert.Equal(System.Net.HttpStatusCode.OK, (await host.Query.GetJson("sites/docs/resolve?path=/en")).Status);
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    /// <summary>A site-only host answers nothing before its other startup tasks have run, and runs them again when one fails.</summary>
    [Fact]
    public async Task A_site_only_host_serves_after_its_other_tasks_and_warms_last()
    {
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>());
        var registry = host.Services.GetRequiredService<SchemaRegistry>();
        var ran = new List<string>();
        var fails = true;
        using var follower = new SchemaFollower(host.Services.GetRequiredService<IStorage>(), registry, Microsoft.Extensions.Logging.Abstractions.NullLogger<SchemaFollower>.Instance,
            [
                new Last(() => ran.Add($"warm waiting={registry.View.IsWaiting}")),
                new First(() =>
                {
                    ran.Add($"task waiting={registry.View.IsWaiting}");
                    if (fails)
                    {
                        throw new InvalidOperationException("Not yet.");
                    }
                }),
            ], new HostInfo("development", [HostInfo.SiteRole]));
        follower.Begin();
        await Assert.ThrowsAsync<InvalidOperationException>(() => follower.FollowAsync(Ct));
        Assert.False(follower.Ready);
        fails = false;
        Assert.True(await follower.FollowAsync(Ct));
        Assert.True(follower.Ready);
        Assert.Equal(["task waiting=True", "task waiting=True", "warm waiting=False"], ran);
    }

    private class First(Action run) : Aronia.Webhooks.IAroniaStartupTask
    {
        public Task RunAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task RunSiteOnlyAsync(CancellationToken cancellationToken)
        {
            run();
            return Task.CompletedTask;
        }
    }

    private sealed class Last(Action run) : First(run), Aronia.Webhooks.IStartupAfterSchema;

    private sealed class TestApp(WebApplication app, WarmupCounts counts, ConcurrentQueue<LogEntry> logs, FakeTimeProvider clock) : IAsyncDisposable
    {
        public WebApplication App { get; } = app;

        public WarmupCounts Counts { get; } = counts;

        public IReadOnlyList<LogEntry> Logs => [.. logs];

        public FakeTimeProvider Clock { get; } = clock;

        public async ValueTask DisposeAsync()
        {
            await App.StopAsync(Ct).ConfigureAwait(false);
            await App.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed record LogEntry(LogLevel Level, string Category, string Message);

    private sealed class Collecting(ConcurrentQueue<LogEntry> logs) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new Logger(categoryName, logs);

        public void Dispose()
        {
        }

        private sealed class Logger(string category, ConcurrentQueue<LogEntry> logs) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (IsEnabled(logLevel))
                {
                    logs.Enqueue(new LogEntry(logLevel, category, formatter(state, exception)));
                }
            }
        }
    }
}

internal sealed class WarmupCounts
{
    private readonly ConcurrentDictionary<string, int> _queries = new(StringComparer.Ordinal);
    private int _reads;
    private int _writes;
    private Exception? _failFindRoute;

    public TaskCompletionSource StartedFindRoute { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool HangFindRoute { get; set; }

    public int Reads => Volatile.Read(ref _reads);

    public int Writes => Volatile.Read(ref _writes);

    public void Read() => Interlocked.Increment(ref _reads);

    public void Write() => Interlocked.Increment(ref _writes);

    public void Query(string name) => _queries.AddOrUpdate(name, 1, (_, n) => n + 1);

    public int Count(string name) => _queries.GetValueOrDefault(name);

    public void FailFindRoute(Exception exception) => Volatile.Write(ref _failFindRoute, exception);

    public Exception? TakeFailure() => Interlocked.Exchange(ref _failFindRoute, null);
}

internal sealed class WarmupCountingStorage(IStorage inner, WarmupCounts counts) : IStorage
{
    private readonly IQueryStore _query = WarmupCountingQueryStore.Wrap(inner.Query, counts);

    public IQueryStore Query => _query;

    public Aronia.Events.IEventLog EventLog => inner.EventLog;

    public bool IsShared => inner.IsShared;

    public bool KeepsCallersThread => inner.KeepsCallersThread;

    public ValueTask MigrateAsync(CancellationToken cancellationToken) => inner.MigrateAsync(cancellationToken);

    public ValueTask<bool> IsMigratedAsync(CancellationToken cancellationToken) => inner.IsMigratedAsync(cancellationToken);

    public bool IsDataError(Exception exception) => inner.IsDataError(exception);

    public bool IsTransient(Exception exception) => inner.IsTransient(exception);

    public bool IsUnavailable(Exception exception) => inner.IsUnavailable(exception);

    public bool IsOutOfLocks(Exception exception) => inner.IsOutOfLocks(exception);

    public bool IsEntriesBusy(Exception exception) => inner.IsEntriesBusy(exception);

    public bool IsStatementTimeout(Exception exception) => inner.IsStatementTimeout(exception);

    public ValueTask<ConnectionBudget?> GetConnectionBudgetAsync(IStorageSession session, CancellationToken cancellationToken) =>
        inner.GetConnectionBudgetAsync(session, cancellationToken);

    public ValueTask<IStorageSession> BeginAsync(CancellationToken cancellationToken)
    {
        counts.Write();
        return inner.BeginAsync(cancellationToken);
    }

    public ValueTask<IStorageSession> BeginReadAsync(CancellationToken cancellationToken)
    {
        counts.Read();
        return inner.BeginReadAsync(cancellationToken);
    }

    public ValueTask<IStorageSession> BeginQueryReadAsync(CancellationToken cancellationToken)
    {
        counts.Read();
        return inner.BeginQueryReadAsync(cancellationToken);
    }
}

internal class WarmupCountingQueryStore : DispatchProxy
{
    private IQueryStore _inner = null!;
    private WarmupCounts _counts = null!;

    public static IQueryStore Wrap(IQueryStore inner, WarmupCounts counts)
    {
        var proxy = Create<IQueryStore, WarmupCountingQueryStore>();
        var counting = (WarmupCountingQueryStore)proxy;
        counting._inner = inner;
        counting._counts = counts;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        var name = targetMethod!.Name;
        _counts.Query(name);
        if (name == nameof(IQueryStore.FindRouteAsync))
        {
            _counts.StartedFindRoute.TrySetResult();
            if (_counts.TakeFailure() is { } failure)
            {
                throw failure;
            }
            if (_counts.HangFindRoute)
            {
                return HangAsync((CancellationToken)args![4]!);
            }
        }
        try
        {
            return targetMethod.Invoke(_inner, args);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }

    private static async ValueTask<RouteMatch?> HangAsync(CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
        return null;
    }
}
