using System.Net.Http.Headers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Aronia.AspNetCore;
using Aronia.Content;
using Aronia.Hosting;
using Aronia.Operations;
using Aronia.Operations.Entries;
using Aronia.Postgres;
using Aronia.Storage;

namespace Aronia.Testing;

/// <summary>
/// An in-memory Aronia host over a database of its own: HTTP clients for the Authoring and Query APIs, the
/// operation executor, and a fake clock.
/// </summary>
public sealed class AroniaTestHost : IAsyncDisposable
{
    /// <summary>The development token the Authoring client sends.</summary>
    public const string DevelopmentToken = "aru_dev_aronia_test_host_token";

    /// <summary>Where the fake clock starts.</summary>
    public static readonly DateTimeOffset DefaultStart = new(2027, 3, 1, 9, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// Arguments for a test's app that read its appsettings files once and don't watch them: each watching app holds an inotify
    /// instance on Linux, of which a user has few, and past the limit no app starts.
    /// </summary>
    internal static readonly string[] WithoutFileWatching = ["--hostBuilder:reloadConfigOnChange=false"];

    private readonly WebApplication _app;
    private RemoteAddressHolder _remote = new();
    private Action<AroniaBuilder> _configure = _ => { };
    private IReadOnlyDictionary<string, string?>? _configuration;
    private bool _ownsDatabase = true;
    private bool _stopped;
    private bool _listen;
    private string? _contentRoot;

    private sealed class RemoteAddressFilter(RemoteAddressHolder remote) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, next) =>
            {
                context.Connection.RemoteIpAddress = remote.Address;
                return next(context);
            });
            next(app);
        };
    }

    private sealed class RemoteAddressHolder
    {
        public System.Net.IPAddress? Address { get; set; } = System.Net.IPAddress.Loopback;
    }

    /// <summary>The remote address requests appear to come from (loopback by default; null for an unknown one).</summary>
    public System.Net.IPAddress? RemoteAddress
    {
        get => _remote.Address;
        set => _remote.Address = value;
    }
    private readonly TestDatabase _database;

    private AroniaTestHost(WebApplication app, TestDatabase database, FakeTimeProvider clock, Uri? address)
    {
        _app = app;
        _database = database;
        Clock = clock;
        Address = address;
        _listen = address is not null;
        Authoring = CreateAuthoringClient();
        Query = Client(app, address, HostNames.QueryBasePathOf(app.Services));
    }

    /// <summary>
    /// The host's real address on loopback when it was started with <c>listen: true</c> (for processes outside the test,
    /// such as the aronia CLI), else null: the in-memory test server serves the clients.
    /// </summary>
    public Uri? Address { get; }

    /// <summary>An HTTP handler that reaches this host: the in-memory test server's, or a socket handler for a listening host.</summary>
    public HttpMessageHandler CreateHandler() => Address is null ? _app.GetTestServer().CreateHandler() : new SocketsHttpHandler();

    /// <summary>The fake clock every timestamp comes from. Advance it to test time-dependent behaviour.</summary>
    public FakeTimeProvider Clock { get; }

    /// <summary>An Authoring API client signed in as the local developer.</summary>
    public HttpClient Authoring { get; }

    /// <summary>An anonymous Query API client.</summary>
    public HttpClient Query { get; }

    public IServiceProvider Services => _app.Services;

    public OperationExecutor Executor => Services.GetRequiredService<OperationExecutor>();

    /// <summary>The actor operations run as through <see cref="ExecuteAsync{TResult}"/>.</summary>
    public Actor Actor { get; } = Actor.LocalDeveloper("aronia-testing");

    public string ConnectionString => _database.ConnectionString;

    /// <summary>
    /// Starts a host for a content model. <paramref name="configure"/> adds the sites (and anything else); it runs
    /// for the template database too, so keep it deterministic. The host runs the <c>web</c> role only, so nothing
    /// happens in the background: run scheduled publishing with <c>ScheduledPublisher.RunDueAsync</c>, or pass
    /// <c>Aronia:Roles = web,worker</c> in <paramref name="configuration"/> to run the worker loop on the fake clock.
    /// </summary>
    /// <param name="listen">Listen on a real loopback port (<see cref="Address"/>) instead of serving in memory, for clients in other processes.</param>
    /// <param name="server">The server to make the database on: the shared one by default, or <see cref="AroniaPostgres.GetVectorAsync"/> for vector search.</param>
    /// <param name="contentRoot">The folder whose appsettings files the host reads (the test's own by default).</param>
    public static async Task<AroniaTestHost> StartAsync<TModel>(Action<AroniaBuilder> configure, DateTimeOffset? start = null,
        IReadOnlyDictionary<string, string?>? configuration = null, bool listen = false, AroniaPostgres? server = null, string? contentRoot = null)
        where TModel : IContentModel
    {
        void Configure(AroniaBuilder cms)
        {
            cms.AddContentModel<TModel>();
            configure(cms);
        }

        var database = server is null && TestDatabase.Replacement is { } create
            ? await create(TModel.Model, Configure).ConfigureAwait(false)
            : await (server ?? await AroniaPostgres.GetSharedAsync().ConfigureAwait(false)).CreateDatabaseAsync(TModel.Model, Configure).ConfigureAwait(false);
        try
        {
            return await BootAsync(database, Configure, new FakeTimeProvider(start ?? DefaultStart), configuration, listen, contentRoot).ConfigureAwait(false);
        }
        catch
        {
            await database.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Stops this host and starts a new one over the same database, clock and configuration, as a deploy would: its
    /// startup runs the system migrations and the schema plan again. The new host owns the database; dispose it (this
    /// one is stopped and needs no disposing, though it may be).
    /// </summary>
    public async Task<AroniaTestHost> RestartAsync()
    {
        _ownsDatabase = false;
        await StopAsync().ConfigureAwait(false);
        try
        {
            return await BootAsync(_database, _configure, Clock, _configuration, _listen, _contentRoot).ConfigureAwait(false);
        }
        catch
        {
            _ownsDatabase = true;
            throw;
        }
    }

    /// <summary>
    /// As <see cref="RestartAsync()"/>, with <paramref name="changes"/> laid over the configuration (a null value clears
    /// a key): the same database opened by another host, such as a development database restored on a staging host.
    /// </summary>
    public async Task<AroniaTestHost> RestartAsync(IReadOnlyDictionary<string, string?> changes)
    {
        var configuration = Over(changes);
        _ownsDatabase = false;
        await StopAsync().ConfigureAwait(false);
        try
        {
            return await BootAsync(_database, _configure, Clock, configuration, _listen, _contentRoot).ConfigureAwait(false);
        }
        catch
        {
            _ownsDatabase = true;
            throw;
        }
    }

    /// <summary>
    /// Starts another host over the same database, clock and configuration while this one keeps running: a second
    /// replica. Its startup runs the system migrations, startup tasks and the schema plan concurrently with whatever
    /// else runs. It doesn't own the database; dispose it before this host.
    /// </summary>
    public Task<AroniaTestHost> StartReplicaAsync() => StartReplicaAsync(new Dictionary<string, string?>());

    /// <summary>
    /// As <see cref="StartReplicaAsync()"/>, with <paramref name="changes"/> laid over the configuration (a null value clears
    /// a key): a site-only host beside this one, say (<c>Aronia:Roles</c> is <c>site</c>).
    /// </summary>
    public async Task<AroniaTestHost> StartReplicaAsync(IReadOnlyDictionary<string, string?> changes)
    {
        var replica = await BootAsync(_database, _configure, Clock, Over(changes), _listen, _contentRoot).ConfigureAwait(false);
        replica._ownsDatabase = false;
        return replica;
    }

    private Dictionary<string, string?> Over(IReadOnlyDictionary<string, string?> changes)
    {
        ArgumentNullException.ThrowIfNull(changes);
        var configuration = new Dictionary<string, string?>(_configuration ?? new Dictionary<string, string?>(), StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in changes)
        {
            configuration[key] = value;
        }
        return configuration;
    }

    private static async Task<AroniaTestHost> BootAsync(TestDatabase database, Action<AroniaBuilder> configure, FakeTimeProvider clock,
        IReadOnlyDictionary<string, string?>? configuration, bool listen = false, string? contentRoot = null)
    {
        var appOptions = contentRoot is null
            ? new WebApplicationOptions { EnvironmentName = "Development", Args = WithoutFileWatching }
            : new WebApplicationOptions { EnvironmentName = "Development", Args = WithoutFileWatching, ContentRootPath = contentRoot };
        var builder = WebApplication.CreateBuilder(appOptions);
        if (listen)
        {
            builder.WebHost.UseKestrel(options => options.Listen(System.Net.IPAddress.Loopback, 0));
        }
        else
        {
            builder.WebHost.UseTestServer();
        }
        builder.Logging.ClearProviders().SetMinimumLevel(LogLevel.Warning);
        if (Environment.GetEnvironmentVariable("ARONIA_TEST_LOG") is { Length: > 0 } logFile)
        {
            // Server-side warnings and errors (the 500s a test sees), appended to a file.
            builder.Logging.AddProvider(new FileLoggerProvider(logFile));
        }
        // Site addresses in the appsettings files a referenced host project copies to the test output may name a site
        // this test doesn't register: drop those after configure has registered the sites. A site named in the test's
        // own configuration argument stays, as a typo there should still be refused.
        var fileSites = new HashSet<string>(StringComparer.Ordinal);
        if (builder.Configuration is IConfigurationBuilder configurationBuilder && builder.Configuration is IConfigurationRoot configurationRoot)
        {
            var sources = configurationBuilder.Sources;
            var providers = configurationRoot.Providers.ToList();
            for (var i = 0; i < sources.Count && i < providers.Count; i++)
            {
                if (sources[i] is Microsoft.Extensions.Configuration.Json.JsonConfigurationSource)
                {
                    foreach (var site in providers[i].GetChildKeys([], "Aronia:Sites"))
                    {
                        if (site.Length > 0)
                        {
                            fileSites.Add(site);
                        }
                    }
                }
            }
        }
        var testSites = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in configuration?.Keys ?? [])
        {
            const string prefix = "Aronia:Sites:";
            if (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                var rest = key[prefix.Length..];
                var colon = rest.IndexOf(':');
                var site = colon < 0 ? rest : rest[..colon];
                if (site.Length > 0)
                {
                    testSites.Add(site);
                }
            }
        }
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Aronia:Environment"] = "development",
            ["Aronia:Authoring:DevelopmentToken"] = DevelopmentToken,
            ["Aronia:Roles"] = "web",
        });
        if (configuration is not null)
        {
            builder.Configuration.AddInMemoryCollection(configuration);
        }
        builder.Services.AddSingleton<TimeProvider>(clock);
        // TestServer leaves the remote address unknown, which isn't loopback: requests come from loopback unless a test
        // says otherwise. First in the pipeline (before Aronia:ForwardedHeaders' middleware, which reads it).
        var remote = new RemoteAddressHolder();
        builder.Services.AddSingleton<IStartupFilter>(new RemoteAddressFilter(remote));
        builder.AddAronia(cms =>
        {
            database.Use(cms);
            configure(cms);
        });
        var registry = builder.Services
            .Where(d => d.ServiceType == typeof(Aronia.Schema.SchemaRegistry) && d.ImplementationInstance is Aronia.Schema.SchemaRegistry)
            .Select(d => (Aronia.Schema.SchemaRegistry)d.ImplementationInstance!)
            .LastOrDefault() ?? throw new InvalidOperationException("AroniaTestHost: Aronia registered no schema registry.");
        builder.Services.PostConfigure<AroniaHostOptions>(hostOptions =>
        {
            foreach (var site in fileSites)
            {
                if (registry.FindServedSite(site) is not null || testSites.Contains(site))
                {
                    continue;
                }
                foreach (var key in hostOptions.Sites.Keys.Where(k => k.Equals(site, StringComparison.OrdinalIgnoreCase)).ToList())
                {
                    hostOptions.Sites.Remove(key);
                }
            }
        });

        var app = builder.Build();
        app.MapAronia();
        await app.StartAsync().ConfigureAwait(false);
        Uri? address = null;
        if (listen)
        {
            var addresses = app.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>().Features
                .Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()!.Addresses;
            address = new Uri(addresses.First());
        }
        return new AroniaTestHost(app, database, clock, address) { _remote = remote, _configure = configure, _configuration = configuration, _contentRoot = contentRoot };
    }

    /// <summary>
    /// A client of one of the host's APIs. Where a site the host renders has a host name of its own, the APIs answer on the
    /// CMS's only, so requests name it.
    /// </summary>
    private static HttpClient Client(WebApplication app, Uri? address, string path)
    {
        var client = address is null ? app.GetTestServer().CreateClient() : new HttpClient();
        client.BaseAddress = new Uri(address ?? app.GetTestServer().BaseAddress, path);
        client.DefaultRequestHeaders.Host = app.Services.GetRequiredService<HostNames>().OwnHost;
        return client;
    }

    /// <summary>A new Authoring API client, with the given bearer token or none.</summary>
    public HttpClient CreateAuthoringClient(string? token = DevelopmentToken)
    {
        var client = Client(_app, Address, "/api/authoring/v1/");
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        return client;
    }

    /// <summary>Runs an operation through the executor as <see cref="Actor"/>.</summary>
    public Task<TResult> ExecuteAsync<TResult>(IOperation<TResult> operation, bool dryRun = false) =>
        Executor.ExecuteAsync(operation, new ExecutionOptions(Actor, dryRun));

    /// <summary>
    /// Runs an operation through the executor as <see cref="Actor"/>, confirmed with the token from its dry run when the
    /// dry run gives one (<c>changesets.abandon</c>, a move of a published page): what a person confirming does.
    /// </summary>
    public async Task<TResult> ExecuteConfirmedAsync<TResult>(IOperation<TResult> operation)
    {
        ArgumentNullException.ThrowIfNull(operation);
        var descriptor = Services.GetRequiredService<OperationCatalog>().Get(operation.GetType());
        var dry = await Executor.RunAsync(descriptor, operation, new ExecutionOptions(Actor, DryRun: true)).ConfigureAwait(false);
        return await Executor.ExecuteAsync(operation, new ExecutionOptions(Actor) { ConfirmToken = dry.ConfirmToken }).ConfigureAwait(false);
    }

    /// <summary>Creates an entry from a typed value in a site, named by its class's generated definition (<c>site: MainSite.Definition</c>), through the executor.</summary>
    public Task<EntryWriteResult> CreateAsync<T>(T value, SiteDefinition site, string? slug = null, Guid? parent = null) where T : class
    {
        ArgumentNullException.ThrowIfNull(site);
        return CreateAsync(value, slug, parent, site.Id);
    }

    /// <summary>
    /// Creates an entry from a typed value, through the executor. A site-scoped entry names its <paramref name="site"/>
    /// by id here; prefer the <see cref="SiteDefinition"/> overload when the code names one site.
    /// </summary>
    public Task<EntryWriteResult> CreateAsync<T>(T value, string? slug = null, Guid? parent = null, string? site = null) where T : class
    {
        var model = Services.GetRequiredService<Schema.SchemaRegistry>().Model;
        var info = model.Find<T>() ?? throw new InvalidOperationException($"'{typeof(T).Name}' isn't in the content model.");
        var fields = info.ToFields(value);
        if (slug is not null)
        {
            fields["slug"] = slug;
        }
        return ExecuteAsync(new CreateEntry { Type = info.Key, Fields = fields, Parent = parent is { } p ? new EntryRef(p) : null, Site = site });
    }

    /// <summary>Publishes an entry's shared draft, through the executor.</summary>
    public Task<EntryWriteResult> PublishAsync(Guid entry) => ExecuteAsync(new PublishEntry { Entry = entry });

    /// <summary>A typed plan over the host's content model (docs/spec/08-agents.md#typed-plans-in-c).</summary>
    public Plans.PlanBuilder Plan(string title, Guid? ns = null) =>
        new(Services.GetRequiredService<Schema.SchemaRegistry>().Model, title, ns);

    /// <summary>Applies a plan through <c>plans.apply</c>: its steps into one changeset, published when the plan says so.</summary>
    public Task<Plans.PlanApplyResult> ApplyAsync(Plans.PlanDocument plan, bool dryRun = false) =>
        ExecuteAsync(new Plans.ApplyPlan { Plan = plan }, dryRun);

    /// <inheritdoc cref="ApplyAsync(Plans.PlanDocument, bool)"/>
    public Task<Plans.PlanApplyResult> ApplyAsync(Plans.PlanBuilder plan, bool dryRun = false) => ApplyAsync(plan.Build(), dryRun);

    /// <summary>
    /// Waits until every event committed so far is readable by the event log's consumers. Consumers read below the oldest
    /// transaction still open on the server (docs/spec/10-platform.md#event-log), and that horizon is cluster-wide: under
    /// a parallel test run another test's open transaction holds this database's new events back for a moment (they are
    /// delayed, never skipped). Call it before running a consumer once and asserting what it did.
    /// </summary>
    public async Task WaitForEventsAsync(CancellationToken cancellationToken = default)
    {
        if (Services.GetRequiredService<IStorage>() is not PostgresStorage)
        {
            // Only Postgres has a horizon: elsewhere consumers read whatever is committed.
            return;
        }
        await using var connection = new Npgsql.NpgsqlConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(60);
        while (true)
        {
            await using var command = new Npgsql.NpgsqlCommand(
                "SELECT EXISTS (SELECT 1 FROM aronia.events WHERE tx_id >= pg_snapshot_xmin(pg_current_snapshot()))", connection);
            if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is false)
            {
                return;
            }
            if (DateTimeOffset.UtcNow > deadline)
            {
                throw new TimeoutException("Aronia: events stayed above the consumers' horizon for 60 s: a transaction on the test server stays open.");
            }
            await Task.Delay(TimeSpan.FromMilliseconds(20), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Runs the site's event handlers (all, or the one named) over every event committed so far, as the worker would
    /// (<see cref="WaitForEventsAsync"/> first), and returns how many events they handled. What they queued runs with
    /// <c>JobScheduler.RunPendingAsync</c>.
    /// </summary>
    public async Task<int> RunEventHandlersAsync(string? handler = null, CancellationToken cancellationToken = default)
    {
        await WaitForEventsAsync(cancellationToken).ConfigureAwait(false);
        var handlers = Services.GetRequiredService<Events.EventHandlers>();
        return handler is null
            ? await handlers.RunAsync(cancellationToken).ConfigureAwait(false)
            : await handlers.RunAsync(handler, cancellationToken).ConfigureAwait(false);
    }

    private async Task StopAsync()
    {
        if (_stopped)
        {
            return;
        }
        _stopped = true;
        Authoring.Dispose();
        Query.Dispose();
        await _app.StopAsync().ConfigureAwait(false);
        await _app.DisposeAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        if (_ownsDatabase)
        {
            await _database.DisposeAsync().ConfigureAwait(false);
        }
    }
}

/// <summary>Appends warnings and errors to a file (<c>ARONIA_TEST_LOG</c>), to see what a test's 500 was.</summary>
internal sealed class FileLoggerProvider(string path) : ILoggerProvider
{
    private static readonly Lock Gate = new();

    /// <summary>UTF-8 that writes half a surrogate pair as U+FFFD: a message can quote one a test sent, and the default encoding throws on it, into the request that logged.</summary>
    private static readonly System.Text.UTF8Encoding Encoding = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    public ILogger CreateLogger(string categoryName) => new FileLogger(path, categoryName);

    public void Dispose()
    {
    }

    private sealed class FileLogger(string path, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }
            lock (Gate)
            {
                File.AppendAllText(path, $"{logLevel} {category} [{System.Diagnostics.Activity.Current?.TraceId}]: {formatter(state, exception)}{Environment.NewLine}{exception}{Environment.NewLine}", Encoding);
            }
        }
    }
}
