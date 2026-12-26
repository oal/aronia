using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Aronia.Hosting;

namespace Aronia.AspNetCore;

/// <summary>
/// A surface an add-on package maps with <c>MapAronia()</c> (the OAuth endpoints of <c>Aronia.Identity</c>, the remote
/// MCP server of <c>Aronia.Mcp</c>): registered in DI by the package's builder extension (<c>AddIdentity()</c>,
/// <c>AddMcp()</c>), so one <c>MapAronia()</c> maps every surface the host added. Its endpoints get no sign-in and no rate limit
/// unless it adds them (docs/spec/10-platform.md#modules).
/// </summary>
public interface IAroniaEndpoints
{
    void Map(IEndpointRouteBuilder endpoints);
}

/// <summary>
/// What the admin's page learns about the admin assistant (<c>Aronia.Assistant</c>, M22) for its <c>aronia-config</c>:
/// registered by <c>AddAssistant()</c>, so <c>Aronia.Admin</c> needs no reference to it. Null from <see cref="ForAdminAsync"/>
/// while the assistant is off.
/// </summary>
public interface IAdminAssistantInfo
{
    /// <summary>The models' names (the default first) and whether a daily budget applies; null while the assistant is off.</summary>
    ValueTask<AdminAssistantConfig?> ForAdminAsync(CancellationToken cancellationToken);
}

/// <summary>The assistant as the admin's <c>aronia-config</c> carries it (docs/spec/08-agents.md#the-admin-assistant-m22).</summary>
public sealed record AdminAssistantConfig(IReadOnlyList<string> Models, bool Budget);

/// <summary>The addresses of the site a host renders, as opposed to the CMS's: <c>Aronia.Razor</c> adds them.</summary>
internal interface ISiteEndpoints : IAroniaEndpoints;

public static class AroniaHostingExtensions
{
    /// <summary>
    /// Adds Aronia to the host: the domain core, configuration under <c>Aronia</c> (validated at startup), the
    /// startup work (system migrations, then the schema plan), and the HTTP surfaces' services.
    /// </summary>
    public static IHostApplicationBuilder AddAronia(this IHostApplicationBuilder builder, Action<AroniaBuilder> configure)
    {
        var services = builder.Services;
        var environment = builder.Environment;
        var added = services.Count;
        services.AddOptions<AroniaHostOptions>()
            .BindResumable(AroniaHostOptions.Section, static (configuration, options) => configuration.Bind(options))
            .PostConfigure(options => options.EnvironmentKind = ResolveKind(options.Environment, environment))
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<AroniaHostOptions>, AroniaHostOptionsValidator>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<AroniaHostOptions>, SiteOriginsOptionsValidator>());
        services.Replace(ServiceDescriptor.Singleton(typeof(IOptionsFactory<>), typeof(SafeOptionsFactory<>)));
        services.TryAddSingleton<AroniaHostSettings>();
        // Aronia:ForwardedHeaders: the reverse proxies trusted to name the client's address and scheme. The warning about
        // forwarding headers nothing applied runs after that middleware, outside development, whatever rate limits are.
        ForwardedHeadersSetup.Add(services, builder.Configuration);
        services.TryAddSingleton<UnappliedForwardingHeaders>();
        services.AddTransient<Microsoft.AspNetCore.Hosting.IStartupFilter, UnappliedForwardingHeadersStartupFilter>();
        services.AddTransient<Microsoft.AspNetCore.Hosting.IStartupFilter, UnreadableHostNames>();
        // /health/ready says which aronia dev run started the host, when ARONIA_DEV_RUN is set.
        services.AddTransient<Microsoft.AspNetCore.Hosting.IStartupFilter, DevRunHeader>();
        // A path the APIs don't have, or a method a path doesn't take, answers as a problem rather than an empty body.
        services.AddTransient<Microsoft.AspNetCore.Hosting.IStartupFilter, ApiFallbackProblems>();

        services.TryAddSingleton<Aronia.Operations.Schema.ISchemaPolicy>(sp =>
            new Aronia.Operations.Schema.SchemaPolicy(sp.GetRequiredService<IOptions<AroniaHostOptions>>().Value.EnvironmentKind == EnvironmentKind.Development));
        services.TryAddSingleton(_ =>
        {
            var approvals = new Aronia.Operations.Changesets.ApprovalOptions();
            builder.Configuration.GetSection("Aronia:Approvals").Bind(approvals);
            return approvals;
        });
        services.TryAddSingleton<Aronia.Operations.Changesets.IApprovalPolicy>(sp => new Aronia.Operations.Changesets.ApprovalPolicy(
            sp.GetRequiredService<Aronia.Operations.Changesets.ApprovalOptions>(),
            sp.GetRequiredService<IOptions<AroniaHostOptions>>().Value.EnvironmentKind == EnvironmentKind.Production ? Aronia.Operations.Changesets.ApprovalPolicy.ProductionClients : []));
        services.TryAddSingleton(sp =>
        {
            var options = sp.GetRequiredService<IOptions<AroniaHostOptions>>().Value;
            var access = options.Access.ForEnvironment(options.EnvironmentKind.ToString().ToLowerInvariant());
            return sp.GetService<Aronia.Operations.Access.MappedRoleRule>() is { } mapped ? access.ForProviders(mapped) : access;
        });
        services.TryAddSingleton(sp => sp.GetRequiredService<IOptions<AroniaHostOptions>>().Value.Plans);
        services.TryAddSingleton(_ => new Aronia.Operations.OperationLimits(name => AroniaHostOptionsValidator.InputSize(builder.Configuration, name)));
        services.TryAddSingleton(sp =>
        {
            var options = sp.GetRequiredService<IOptions<AroniaHostOptions>>().Value;
            var kind = options.EnvironmentKind.ToString().ToLowerInvariant();
            return new Aronia.Operations.HostInfo(kind, options.RoleList) { Name = options.EnvironmentName is { Length: > 0 } environmentName ? environmentName : kind };
        });
        services.TryAddSingleton(_ =>
        {
            // Aronia:Sync (M10-B): the environments this one pulls content from.
            var sync = new Aronia.Sync.SyncOptions();
            builder.Configuration.GetSection("Aronia:Sync").Bind(sync);
            return sync;
        });
        services.TryAddSingleton(_ =>
        {
            var jobs = new Aronia.Jobs.JobOptions();
            builder.Configuration.GetSection("Aronia:Jobs").Bind(jobs);
            return jobs;
        });
        services.TryAddSingleton(_ =>
        {
            // Aronia:EventHandlers (M18-A): the site's own handlers' loop.
            var handlers = new Aronia.Events.EventHandlerOptions();
            builder.Configuration.GetSection("Aronia:EventHandlers").Bind(handlers);
            return handlers;
        });
        services.TryAddSingleton(_ =>
        {
            // Aronia:Storage: what holds for every provider; one's own options are in a section of its own below it.
            var storage = new Aronia.Storage.StorageOptions();
            builder.Configuration.GetSection(Aronia.Storage.StorageOptions.Section).Bind(storage);
            return storage;
        });
        services.TryAddSingleton(_ =>
        {
            var retention = new Aronia.Jobs.RetentionOptions();
            builder.Configuration.GetSection("Aronia:Retention").Bind(retention);
            return retention;
        });
        services.TryAddSingleton(_ =>
        {
            var history = new Aronia.Operations.Entries.HistoryOptions();
            builder.Configuration.GetSection("Aronia:History").Bind(history);
            return history;
        });
        services.TryAddSingleton(_ =>
        {
            var leases = new Aronia.Operations.Entries.LeaseOptions();
            builder.Configuration.GetSection("Aronia:Leases").Bind(leases);
            if (leases.Lifetime <= TimeSpan.Zero || leases.RenewInterval <= TimeSpan.Zero || leases.RenewInterval >= leases.Lifetime)
            {
                throw new InvalidOperationException(
                    $"Aronia:Leases: RenewInterval ({leases.RenewInterval}) must be positive and shorter than Lifetime ({leases.Lifetime}).");
            }
            return leases;
        });
        services.TryAddSingleton(_ =>
        {
            var richText = new Aronia.Content.RichTextOptions();
            builder.Configuration.GetSection("Aronia:RichText").Bind(richText);
            if (richText.MaxNodes < 1)
            {
                throw new InvalidOperationException($"Aronia:RichText:MaxNodes is {richText.MaxNodes}; it must be at least 1.");
            }
            return richText;
        });
        services.AddOptions<Aronia.Media.MediaOptions>()
            .BindResumable("Aronia:Media", static (configuration, options) => configuration.Bind(options))
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<Aronia.Media.MediaOptions>, MediaOptionsValidator>());
        services.TryAddSingleton(sp => sp.GetRequiredService<IOptions<Aronia.Media.MediaOptions>>().Value);
        services.TryAddSingleton(_ =>
        {
            var webhooks = new Aronia.Webhooks.WebhookOptions();
            builder.Configuration.GetSection("Aronia:Webhooks").Bind(webhooks);
            return webhooks;
        });
        try
        {
            services.AddAroniaCore(configure);
        }
        catch (Exception ex) when (SchemaCheckCommand.Requested is not null && ex is not OperationCanceledException)
        {
            // The site's own configuration code failed before the host was built: leave Aronia's services out (their dependencies
            // aren't there) and run the check alone, which reports it as a configuration failure.
            while (services.Count > added)
            {
                services.RemoveAt(services.Count - 1);
            }
            services.AddOptions();
            var requested = SchemaCheckCommand.Requested;
            requested.RecordConfigurationFailure(ex);
            RemoveHostedServices(services);
            requested.Register(services);
            return builder;
        }
        services.TryAddSingleton<IAuthoringAuthenticator, DevelopmentTokenAuthenticator>();
        services.TryAddSingleton<IQueryAccess, TokenQueryAccess>();
        services.TryAddSingleton(sp =>
        {
            // Aronia:Query and Aronia:Cache bind onto one options object.
            var query = new Aronia.Query.QueryOptions();
            builder.Configuration.GetSection("Aronia:Query").Bind(query);
            builder.Configuration.GetSection("Aronia:Cache").Bind(query);
            return query;
        });
        services.TryAddSingleton(sp =>
        {
            var preview = new Aronia.Query.PreviewOptions();
            builder.Configuration.GetSection("Aronia:Preview").Bind(preview);
            return preview;
        });
        services.TryAddSingleton<Aronia.Query.QueryEngine>();
        services.TryAddSingleton<Aronia.Reading.ReadScopes>();
        services.TryAddSingleton<Aronia.Reading.SiteReaders>();
        services.TryAddSingleton(sp =>
        {
            // Aronia:GraphQL: the limits, and per site whether ad-hoc documents run with a read token. Introspection and
            // ad-hoc documents without a token are for development only, where configuration can turn them off too
            // (docs/spec/06-api.md#graphql).
            var graphql = new Aronia.GraphQL.GraphQLOptions();
            var section = builder.Configuration.GetSection("Aronia:GraphQL");
            section.Bind(graphql);
            var development = sp.GetRequiredService<IOptions<AroniaHostOptions>>().Value.EnvironmentKind == EnvironmentKind.Development;
            graphql.AdHoc = development && section.GetValue("AdHoc", true);
            graphql.Introspection = development && section.GetValue("Introspection", true);
            return graphql;
        });
        services.TryAddSingleton(sp => new Aronia.GraphQL.GraphQLExecutor(sp.GetRequiredService<Aronia.Query.QueryEngine>(), sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<Aronia.GraphQL.GraphQLOptions>(), sp.GetRequiredService<Aronia.Storage.IStorage>()));
        // graphql.registerDocuments checks documents with the executor, as a request's are checked.
        services.TryAddSingleton<Aronia.Operations.GraphQL.IGraphQLDocumentChecker>(sp => sp.GetRequiredService<Aronia.GraphQL.GraphQLExecutor>());
        services.TryAddSingleton(sp => new SiteOrigins(sp.GetRequiredService<IOptions<AroniaHostOptions>>(), sp.GetRequiredService<Aronia.Schema.SchemaRegistry>(),
            sp.GetService<RenderedSite>(), sp.GetService<ICmsOrigin>()));
        services.TryAddSingleton<Aronia.Content.IUrlSites>(sp => sp.GetRequiredService<SiteOrigins>());
        services.TryAddSingleton<ICmsOrigin, ConfiguredCmsOrigin>();
        services.TryAddSingleton<HostNames>();
        services.TryAddSingleton<Aronia.Operations.Entries.ISharedAddresses>(sp => sp.GetRequiredService<HostNames>());
        services.TryAddSingleton<IPreviewAdminOrigin, ConfiguredPreviewAdminOrigin>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<MatcherPolicy, HostNamesPolicy>());
        services.AddOptions<Aronia.RateLimits.RateLimitOptions>()
            .BindResumable("Aronia:RateLimits", static (configuration, options) => configuration.Bind(options))
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<Aronia.RateLimits.RateLimitOptions>, RateLimitOptionsValidator>());
        services.TryAddSingleton(sp => new Aronia.RateLimits.RateLimiter(sp.GetRequiredService<IOptions<Aronia.RateLimits.RateLimitOptions>>().Value, sp.GetRequiredService<TimeProvider>(),
            enabledByDefault: sp.GetRequiredService<IOptions<AroniaHostOptions>>().Value.EnvironmentKind != EnvironmentKind.Development));
        // The Data Protection key ring lives in the system schema, so cookies stay valid across restarts and replicas.
        services.AddDataProtection();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPostConfigureOptions<Microsoft.AspNetCore.DataProtection.KeyManagement.KeyManagementOptions>, AroniaKeyRingSetup>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<Aronia.Webhooks.IAroniaStartupTask, DataProtectionWarmup>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<Aronia.Webhooks.IAroniaStartupTask, SiteOriginsWarning>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<Aronia.Webhooks.IAroniaStartupTask, UnencryptedConnectionsWarning>());
        services.TryAddSingleton<StartupReadWarmup>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<Aronia.Webhooks.IAroniaStartupTask, StartupReadWarmup>(sp => sp.GetRequiredService<StartupReadWarmup>()));
        services.TryAddSingleton<PreviewStreamLimits>();
        if (SchemaCheckCommand.Requested is { } check)
        {
            // In place of the host's startup and its loops, and those a module added: starting the host resolves every hosted
            // service before it starts any, so none of them (and nothing they resolve) may be there for a check to report.
            RemoveHostedServices(services);
            check.Register(services);
        }
        else
        {
            services.AddHostedService<AroniaStartupService>();
            services.AddHostedService<SchemaFollowService>();
            services.AddHostedService<ScheduledPublishingService>();
            services.AddHostedService<RunService>();
            services.AddHostedService<SearchIndexService>();
            services.AddHostedService<JobService>();
            services.AddHostedService<EventHandlerService>();
            services.AddHostedService<WebhookService>();
        }
        services.AddHealthChecks().AddCheck<AroniaReadinessCheck>("aronia", tags: ["ready"]);
        return builder;
    }


    private static void RemoveHostedServices(IServiceCollection services)
    {
        foreach (var hosted in services.Where(d => d.ServiceType == typeof(IHostedService)).ToList())
        {
            services.Remove(hosted);
        }
    }

    /// <summary>
    /// Maps every Aronia surface: the Authoring API (<c>/api/authoring/v1</c>), the Query API (<c>/api/query/v1</c>), the health
    /// checks, what the host added (the admin, sign-in, MCP), and the site it renders with the Query API and health checks under
    /// <c>/__aronia</c>. A site-only host gets the site's alone.
    /// </summary>
    public static IEndpointRouteBuilder MapAronia(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        if (SchemaCheckCommand.Requested is not null)
        {
            // The check validates the configuration itself and serves nothing: map nothing and resolve nothing, so chained calls still get this.
            return endpoints;
        }
        AroniaStartupValidation.Validate(endpoints);
        var services = endpoints.ServiceProvider;
        services.GetRequiredService<StartupReadWarmup>().Enable();
        var surfaces = services.GetServices<IAroniaEndpoints>().ToList();
        var siteOnly = services.GetRequiredService<IOptions<AroniaHostOptions>>().Value.SiteOnly;
        if (services.GetService<RenderedSite>() is not null)
        {
            var site = endpoints.MapGroup("").WithMetadata(new SiteSurface());
            foreach (var surface in surfaces.OfType<ISiteEndpoints>())
            {
                surface.Map(site);
            }
            QueryEndpoints.Map(site, RenderedSite.Path);
            MapHealth(site, RenderedSite.Path);
        }
        else if (siteOnly)
        {
            throw new InvalidOperationException("Aronia:Roles is 'site', but this host renders no site: add one with AddRazorSite<App>(), or run the host with 'web,worker'.");
        }
        if (siteOnly)
        {
            return endpoints;
        }
        var cms = endpoints.MapGroup("").WithMetadata(new CmsSurface());
        cms.MapAroniaAuthoring();
        cms.MapAroniaQuery();
        foreach (var surface in surfaces.Where(s => s is not ISiteEndpoints))
        {
            surface.Map(cms);
        }
        MapHealth(endpoints.MapGroup("").WithMetadata(new CmsSurface(Health: true)), "");
        return endpoints;
    }

    /// <summary>Maps the Authoring API on its own, for example to put it on another host name or port.</summary>
    public static RouteGroupBuilder MapAroniaAuthoring(this IEndpointRouteBuilder endpoints)
    {
        AroniaStartupValidation.Validate(endpoints);
        return AuthoringEndpoints.Map(endpoints);
    }

    /// <summary>
    /// <c>/health/live</c> (the process answers) and <c>/health/ready</c> (startup finished, the database answers, the
    /// schema is applied, and no event consumer lags past <c>Aronia:Health:MaxOutboxLag</c>).
    /// </summary>
    public static IEndpointRouteBuilder MapAroniaHealth(this IEndpointRouteBuilder endpoints)
    {
        AroniaStartupValidation.Validate(endpoints);
        MapHealth(endpoints, "");
        return endpoints;
    }

    private static void MapHealth(IEndpointRouteBuilder endpoints, string prefix)
    {
        endpoints.MapHealthChecks(prefix + "/health/live", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions { Predicate = _ => false });
        endpoints.MapHealthChecks(prefix + "/health/ready", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions { Predicate = c => c.Tags.Contains("ready") });
    }

    /// <summary>Maps the Query API on its own.</summary>
    public static RouteGroupBuilder MapAroniaQuery(this IEndpointRouteBuilder endpoints)
    {
        AroniaStartupValidation.Validate(endpoints);
        endpoints.ServiceProvider.GetRequiredService<StartupReadWarmup>().Enable();
        return QueryEndpoints.Map(endpoints);
    }

    internal static EnvironmentKind ResolveKind(string? configured, IHostEnvironment environment)
    {
        if (configured is not null && Enum.TryParse<EnvironmentKind>(configured, ignoreCase: true, out var kind))
        {
            return kind;
        }
        if (environment.IsDevelopment())
        {
            return EnvironmentKind.Development;
        }
        if (environment.IsStaging())
        {
            return EnvironmentKind.Staging;
        }
        return environment.EnvironmentName is "Test" or "Testing" ? EnvironmentKind.Test : EnvironmentKind.Production;
    }
}

/// <summary>
/// Runs Aronia's startup work before the server accepts requests, and before any hosted service starts: the host calls
/// every <see cref="IHostedLifecycleService.StartingAsync"/> first, so ASP.NET Core's own services (Data Protection
/// reads its key ring from <c>data_protection_keys</c> when it starts) find the system schema migrated. A failure stops
/// the host.
/// </summary>
internal sealed class AroniaStartupService(AroniaInitializer initializer) : IHostedLifecycleService
{
    public Task StartingAsync(CancellationToken cancellationToken) => initializer.InitializeAsync(cancellationToken);

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>
/// Looks for another applied content model, on every host whatever its roles (<see cref="Aronia.Hosting.SchemaFollower"/>): another
/// host may apply one while this one runs. A site-only host waits for its database with it; its only other loop is the Razor page cache's, which only reads too. It only
/// reads. A database only this process opens has no other host to follow.
/// </summary>
internal sealed partial class SchemaFollowService(
    Aronia.Hosting.SchemaFollower follower,
    IOptions<AroniaHostOptions> options,
    TimeProvider clock,
    Aronia.Storage.IStorage storage,
    Microsoft.Extensions.Logging.ILogger<SchemaFollowService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!storage.IsShared && !options.Value.SiteOnly)
        {
            return;
        }
        var log = new Aronia.Hosting.LoopLog("The check for another applied content model", logger, storage, clock);
        string? refused = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(follower.Ready ? TimeSpan.FromSeconds(10) : TimeSpan.FromSeconds(2), clock, stoppingToken).ConfigureAwait(false);
                await follower.FollowAsync(stoppingToken).ConfigureAwait(false);
                log.Succeeded();
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Aronia.Hosting.AroniaStartupException ex) when (ex.Message == refused)
            {
                // Said once: what a start is refused for (a database upgraded past this version while this host waited for it)
                // holds until someone acts, and pages answer 503 meanwhile.
            }
            catch (Exception ex)
            {
                refused = (ex as Aronia.Hosting.AroniaStartupException)?.Message;
                log.Failed(ex);
            }
        }
    }
}

/// <summary>
/// The scheduled-publishing worker loop (the <c>worker</c> role): publishes changesets as they come due. It is always
/// on in a worker process and idempotent; many instances can run it, since each due changeset is claimed under the
/// publish lock with <c>FOR UPDATE SKIP LOCKED</c>. The clock is the host's <see cref="TimeProvider"/>.
/// </summary>
internal sealed partial class ScheduledPublishingService(
    Aronia.Operations.Changesets.ScheduledPublisher publisher,
    IOptions<AroniaHostOptions> options,
    TimeProvider clock,
    Aronia.Storage.IStorage storage,
    Microsoft.Extensions.Logging.ILogger<ScheduledPublishingService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var log = new Aronia.Hosting.LoopLog("The scheduled-publishing loop", logger, storage, clock);
        if (!options.Value.RunsWorker)
        {
            return;
        }
        var interval = options.Value.Worker.ScheduledPublishingInterval;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await publisher.RunDueAsync(stoppingToken).ConfigureAwait(false);
                log.Succeeded();
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                log.Failed(ex);
            }
            try
            {
                await Task.Delay(interval, clock, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}

/// <summary>The run loop (the <c>worker</c> role): applies pending runs (large plans, chunk by chunk). Pruning is the <c>retention.expired</c> job.</summary>
internal sealed partial class RunService(
    Aronia.Plans.RunProcessor processor,
    IOptions<AroniaHostOptions> options,
    TimeProvider clock,
    Aronia.Storage.IStorage storage,
    Microsoft.Extensions.Logging.ILogger<RunService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var log = new Aronia.Hosting.LoopLog("The run loop", logger, storage, clock);
        if (!options.Value.RunsWorker)
        {
            return;
        }
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await processor.RunPendingAsync(stoppingToken).ConfigureAwait(false);
                log.Succeeded();
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                log.Failed(ex);
            }
            try
            {
                await Task.Delay(options.Value.Worker.RunInterval, clock, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}

/// <summary>The search indexer loop (the <c>worker</c> role): keeps <c>search_documents</c> current from the event log.</summary>
internal sealed partial class SearchIndexService(
    Aronia.Search.SearchIndexer indexer,
    IOptions<AroniaHostOptions> options,
    TimeProvider clock,
    Aronia.Storage.IWakeSignals signals,
    Aronia.Storage.IStorage storage,
    Microsoft.Extensions.Logging.ILogger<SearchIndexService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var log = new Aronia.Hosting.LoopLog("The search indexer", logger, storage, clock);
        if (!options.Value.RunsWorker)
        {
            return;
        }
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await indexer.RunAsync(stoppingToken).ConfigureAwait(false);
                log.Succeeded();
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                log.Failed(ex);
            }
            if (!await WorkerLoop.WaitAsync(options.Value.Worker.SearchIndexInterval, clock, signals, Aronia.Storage.WakeChannels.Events, null, stoppingToken).ConfigureAwait(false))
            {
                return;
            }
        }
    }
}

/// <summary>How the worker loops wait: their interval, a wake channel (<c>LISTEN/NOTIFY</c>), or a local wake-up, whichever comes first.</summary>
internal static class WorkerLoop
{
    /// <summary>Waits; false when the host is stopping.</summary>
    public static async Task<bool> WaitAsync(TimeSpan interval, TimeProvider clock, Aronia.Storage.IWakeSignals signals, string channel, Task? local, CancellationToken stoppingToken,
        IReadOnlyCollection<Task>? also = null)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        try
        {
            var delay = Task.Delay(interval, clock, wait.Token);
            var signal = signals.WaitAsync(channel, wait.Token);
            var waits = new List<Task>(2 + (local is null ? 0 : 1) + (also?.Count ?? 0)) { delay, signal };
            if (local is not null)
            {
                waits.Add(local);
            }
            if (also is not null)
            {
                waits.AddRange(also);
            }
            await Task.WhenAny(waits).ConfigureAwait(false);
        }
        finally
        {
            await wait.CancelAsync().ConfigureAwait(false);
        }
        return !stoppingToken.IsCancellationRequested;
    }
}

/// <summary>
/// The jobs loop (the <c>worker</c> role, with <c>Aronia:Jobs:Enabled</c>): each turn queues due jobs and starts queued
/// runs while slots are free, then waits for a run to end, a wake, or the interval. Stopping cancels the runs and waits
/// for them to unwind. Runs start on the thread pool, so a synchronously blocking job doesn't hold the loop.
/// </summary>
internal sealed partial class JobService(
    Aronia.Jobs.JobScheduler scheduler,
    IOptions<AroniaHostOptions> options,
    TimeProvider clock,
    Aronia.Storage.IWakeSignals signals,
    Aronia.Storage.IStorage storage,
    Microsoft.Extensions.Logging.ILogger<JobService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var log = new Aronia.Hosting.LoopLog("The jobs loop", logger, storage, clock);
        if (!options.Value.RunsWorker || !scheduler.Options.Enabled)
        {
            return;
        }
        var running = new List<Task>();
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var woken = scheduler.Woken;
                try
                {
                    for (var i = running.Count - 1; i >= 0; i--)
                    {
                        if (running[i].IsCompleted)
                        {
                            var done = running[i];
                            running.RemoveAt(i);
                            await done.ConfigureAwait(false);
                        }
                    }
                    await scheduler.QueueDueAsync(stoppingToken).ConfigureAwait(false);
                    while (await scheduler.StartNextAsync(stoppingToken).ConfigureAwait(false) is { } run)
                    {
                        running.Add(run);
                    }
                    log.Succeeded();
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    log.Failed(ex);
                }
                if (!await WorkerLoop.WaitAsync(scheduler.Options.Interval, clock, signals, Aronia.Storage.WakeChannels.Jobs, woken, stoppingToken, running)
                    .ConfigureAwait(false))
                {
                    break;
                }
            }
        }
        finally
        {
            foreach (var run in running)
            {
                try
                {
                    await run.ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    // The host is stopping and the run saw its token.
                }
                catch (Exception ex)
                {
                    log.Failed(ex);
                }
            }
        }
    }
}

/// <summary>
/// The event handlers' loop (the <c>worker</c> role, with <c>Aronia:EventHandlers:Enabled</c>; M18-A): runs the site's own
/// handlers over new events, woken by each commit's notification.
/// </summary>
internal sealed partial class EventHandlerService(
    Aronia.Events.EventHandlers handlers,
    IOptions<AroniaHostOptions> options,
    TimeProvider clock,
    Aronia.Storage.IWakeSignals signals,
    Aronia.Storage.IStorage storage,
    Microsoft.Extensions.Logging.ILogger<EventHandlerService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var log = new Aronia.Hosting.LoopLog("The event handlers' loop", logger, storage, clock);
        if (!options.Value.RunsWorker || !handlers.Options.Enabled || handlers.Handlers.Count == 0)
        {
            return;
        }
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await handlers.RunAsync(stoppingToken).ConfigureAwait(false);
                log.Succeeded();
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                log.Failed(ex);
            }
            if (!await WorkerLoop.WaitAsync(handlers.Options.Interval, clock, signals, Aronia.Storage.WakeChannels.Events, null, stoppingToken).ConfigureAwait(false))
            {
                return;
            }
        }
    }
}

/// <summary>The webhook loop (the <c>worker</c> role): turns new events into deliveries, then sends what is due.</summary>
internal sealed partial class WebhookService(
    Aronia.Webhooks.WebhookDispatcher dispatcher,
    Aronia.Webhooks.WebhookSender sender,
    Aronia.Webhooks.WebhookOptions webhooks,
    IOptions<AroniaHostOptions> options,
    TimeProvider clock,
    Aronia.Storage.IWakeSignals signals,
    Aronia.Storage.IStorage storage,
    Microsoft.Extensions.Logging.ILogger<WebhookService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var log = new Aronia.Hosting.LoopLog("The webhook loop", logger, storage, clock);
        if (!options.Value.RunsWorker)
        {
            return;
        }
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await dispatcher.RunAsync(stoppingToken).ConfigureAwait(false);
                await sender.RunAsync(stoppingToken).ConfigureAwait(false);
                log.Succeeded();
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                log.Failed(ex);
            }
            if (!await WorkerLoop.WaitAsync(webhooks.Interval, clock, signals, Aronia.Storage.WakeChannels.Events, null, stoppingToken).ConfigureAwait(false))
            {
                return;
            }
        }
    }
}

/// <summary>
/// Readiness (docs/spec/10-platform.md#observability): startup finished (system migrations, configured webhooks, the
/// schema plan), the database answers, the schema is applied and this host can work beside it (docs/spec/02-architecture.md#hosts-on-an-older-model),
/// and no event consumer's oldest pending event is older
/// than <c>Aronia:Health:MaxOutboxLag</c> (default 10 minutes); an advisory consumer's lag (one that waits on something
/// outside the host, <see cref="Aronia.Events.AdvisoryConsumer"/>) is reported as degraded, which stays ready.
/// </summary>
internal sealed class AroniaReadinessCheck(Aronia.Hosting.AroniaInitializer initializer, Aronia.Storage.IStorage storage, Aronia.Schema.SchemaRegistry registry,
    TimeProvider clock, IConfiguration configuration, IEnumerable<Aronia.Events.AdvisoryConsumer> advisory, IOptions<AroniaHostOptions> host) : Microsoft.Extensions.Diagnostics.HealthChecks.IHealthCheck
{
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Any failure to reach the database makes the host unready.")]
    public async Task<Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckResult> CheckHealthAsync(Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        if (!initializer.Completed)
        {
            return Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckResult.Unhealthy("Startup hasn't finished (migrations and the schema plan).");
        }
        if (host.Value.SiteOnly)
        {
            return await SiteOnlyAsync(cancellationToken).ConfigureAwait(false);
        }
        var view = registry.View;
        if (!view.CanRead)
        {
            return Unreadable();
        }
        if (!view.IsApplied)
        {
            return Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckResult.Unhealthy("The schema plan isn't applied.");
        }
        if (view.IsOutdated)
        {
            return Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckResult.Unhealthy(
                "The database has applied a newer content model than this host's, with changes it can't safely run beside.");
        }
        try
        {
            var lagLimit = configuration.GetValue<TimeSpan?>("Aronia:Health:MaxOutboxLag") ?? TimeSpan.FromMinutes(10);
            await using var session = await storage.BeginReadAsync(cancellationToken).ConfigureAwait(false);
            var consumers = await session.Events.GetConsumersAsync(1, cancellationToken).ConfigureAwait(false);
            var now = clock.GetUtcNow();
            var lagging = consumers.Where(c => c.OldestPendingAt is { } oldest && now - oldest > lagLimit).Select(c => c.Name).ToList();
            var optional = advisory.Select(a => a.Name).ToHashSet(StringComparer.Ordinal);
            var critical = lagging.Where(n => !optional.Contains(n)).ToList();
            return critical.Count > 0
                ? Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckResult.Unhealthy($"Event consumers lag more than {lagLimit}: {string.Join(", ", critical)}.")
                : lagging.Count > 0
                    ? Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckResult.Degraded($"Event consumers that wait on something outside the host lag more than {lagLimit}: {string.Join(", ", lagging)}.")
                    : Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckResult.Healthy();
        }
        catch (Exception ex)
        {
            return Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckResult.Unhealthy("The database doesn't answer.", ex);
        }
    }

    private static Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckResult Unreadable() =>
        Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckResult.Unhealthy("The database has applied a content model this version of Aronia can't read.");

    /// <summary>A site-only host is ready when the database answers: it waits on no worker, and a model that differs is a deploy under way.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Any failure to reach the database makes the host unready.")]
    private async Task<Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckResult> SiteOnlyAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var session = await storage.BeginReadAsync(cancellationToken).ConfigureAwait(false);
            await session.Schema.GetLatestRevisionAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckResult.Unhealthy("The database doesn't answer.", ex);
        }
        var view = registry.View;
        return view.IsWaiting ? Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckResult.Unhealthy("The host with the CMS hasn't prepared the database for this version yet.")
            : !view.CanRead ? Unreadable()
            : view.IsPending ? Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckResult.Degraded("This host's content model is newer than the one the database has applied.")
            : view.IsOlder ? Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckResult.Degraded("The database has applied a newer content model than this host's.")
            : Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckResult.Healthy();
    }
}
