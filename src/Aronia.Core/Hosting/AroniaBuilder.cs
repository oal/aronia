using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Aronia.Operations;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Hosting;

/// <summary>Configures Aronia in a host: the content model, the sites it serves, storage and extensions.</summary>
public sealed class AroniaBuilder
{
    private readonly List<SiteDefinition> _sites = [];
    private ContentModel? _model;

    internal AroniaBuilder(IServiceCollection services, bool deploymentCheck = false)
    {
        Services = services;
        DeploymentCheck = deploymentCheck;
    }

    public IServiceCollection Services { get; }

    internal bool DeploymentCheck { get; }

    /// <summary>Registers the generated content model of a model assembly.</summary>
    public AroniaBuilder AddContentModel<TModel>() where TModel : IContentModel
    {
        if (_model is not null)
        {
            throw new InvalidOperationException("Aronia: a host has one content model; AddContentModel was called twice.");
        }
        _model = TModel.Model;
        return this;
    }

    /// <summary>Serves a site declared in the content model.</summary>
    public AroniaBuilder AddSite<TSite>() where TSite : ISite
    {
        var site = TSite.Definition;
        if (_sites.Any(s => s.Id == site.Id))
        {
            throw new InvalidOperationException($"Aronia: the site '{site.Id}' was added twice.");
        }
        _sites.Add(site);
        return this;
    }

    /// <summary>Registers a content migration, run with <c>migrations.run</c> (docs/spec/04-schema.md#content-migrations).</summary>
    public AroniaBuilder AddContentMigration<TMigration>() where TMigration : Plans.ContentMigration, new()
    {
        var migration = new TMigration();
        if (_migrations.Contains(migration.Id))
        {
            throw new InvalidOperationException($"Aronia: two content migrations have the id '{migration.Id}'.");
        }
        _migrations.Add(migration.Id);
        Services.AddSingleton<Plans.ContentMigration>(migration);
        return this;
    }

    private readonly HashSet<string> _migrations = new(StringComparer.Ordinal);

    /// <summary>Declares a job (docs/spec/10-platform.md#jobs): the worker's scheduler runs it on its schedule, and <c>jobs.run</c> by hand.</summary>
    public AroniaBuilder AddJob<[System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicConstructors)] TJob>() where TJob : class, Jobs.IJob
    {
        AddJob(Jobs.JobRegistration.For<TJob>());
        Services.TryAddTransient<TJob>();
        return this;
    }

    /// <summary>
    /// Declares a job with typed input (docs/spec/10-platform.md#jobs-with-input-m18-a): queued from code with
    /// <see cref="Jobs.IJobQueue"/>, by hand with <c>jobs.run</c> and input, and on its schedule (without input) if it has one.
    /// </summary>
    public AroniaBuilder AddJob<[System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicConstructors)] TJob, TInput>()
        where TJob : class, Jobs.IJob<TInput> where TInput : class
    {
        AddJob(Jobs.JobRegistration.For<TJob, TInput>());
        Services.TryAddTransient<TJob>();
        return this;
    }

    private void AddJob(Jobs.JobRegistration registration)
    {
        var definition = registration.Definition;
        if (_jobNames.Contains(definition.Name))
        {
            throw new InvalidOperationException($"Aronia: two jobs are named '{definition.Name}'.");
        }
        if (_handlerNames.Contains(definition.Name))
        {
            throw new InvalidOperationException(SharedName(definition.Name));
        }
        _jobNames.Add(definition.Name);
        Services.AddSingleton(registration);
    }

    /// <summary>
    /// Declares an event handler (docs/spec/10-platform.md#event-handlers): the site's own code reacting to events after
    /// they commit, with its own cursor in the event log, run by the worker. What it writes in its context's session (above
    /// all a job it queues) commits with its cursor moving past the event.
    /// </summary>
    public AroniaBuilder AddEventHandler<[System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicConstructors)] THandler>()
        where THandler : class, Events.IEventHandler
    {
        var definition = THandler.Definition;
        Events.EventHandlerDefinition.Validate(definition);
        if (!_handlerNames.Add(definition.Name))
        {
            throw new InvalidOperationException($"Aronia: two event handlers are named '{definition.Name}'.");
        }
        if (_jobNames.Contains(definition.Name))
        {
            throw new InvalidOperationException(SharedName(definition.Name));
        }
        Services.AddSingleton(new Events.EventHandlerRegistration(definition, typeof(THandler)));
        Services.TryAddScoped<THandler>();
        return this;
    }

    // A handler and a job act as system:{name} alike, so one name for both would make them one actor (and the handler's
    // loop guard would skip the job's events as its own).
    private static string SharedName(string name) =>
        $"Aronia: an event handler and a job are both named '{name}'. They act as system:{{name}}, so they need different names.";

    private readonly HashSet<string> _handlerNames = new(StringComparer.Ordinal);

    private readonly HashSet<string> _jobNames = new(StringComparer.Ordinal);

    private readonly List<Events.ModuleEventType> _eventTypes = [];

    /// <summary>
    /// Registers a module's event types (docs/spec/10-platform.md#modules): each has a name, a retention class, and
    /// labels in English and Norwegian. A name follows the webhook event rule and uses no core area; module types carry
    /// no document and are not entry events yet.
    /// </summary>
    public AroniaBuilder AddEventTypes(params Events.ModuleEventType[] eventTypes)
    {
        ArgumentNullException.ThrowIfNull(eventTypes);
        _eventTypes.AddRange(eventTypes);
        return this;
    }

    /// <summary>Keeps blobs in a folder on the local disk (docs/spec/10-platform.md#media): the built-in blob store.</summary>
    public AroniaBuilder UseFileSystemBlobs(string root)
    {
        Services.AddSingleton<Media.IBlobStore>(new Media.FileSystemBlobStore(root, createFolder: !DeploymentCheck));
        return this;
    }

    private readonly List<OperationDescriptor> _operations = [.. CoreOperations.Descriptors];
    private readonly List<System.Text.Json.Serialization.Metadata.IJsonTypeInfoResolver> _json = [];
    private readonly List<Operations.Entries.ValidatorRegistration> _validators = [];

    /// <summary>
    /// Registers a publish check for a content type (docs/spec/04-schema.md#validation): a module or a site adds its
    /// <see cref="IValidator{T}"/> here, and the core runs it in every publish, once for each language published (or once
    /// without a language for a type without variants), after the core's own checks. The validator is resolved from a DI
    /// scope created for the publish validation and gets no database session. Registering the same validator for the same
    /// entry type again does nothing. A class registered for several entry types that match a concrete entry runs once for
    /// that entry, through the registration added first.
    /// </summary>
    public AroniaBuilder AddValidator<TEntry, [System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicConstructors)] TValidator>()
        where TEntry : class
        where TValidator : class, IValidator<TEntry>
    {
        var registration = Operations.Entries.ValidatorRegistration.For<TEntry, TValidator>();
        if (_validators.Any(r => r.EntryType == registration.EntryType && r.ValidatorType == registration.ValidatorType))
        {
            return this;
        }
        Services.TryAddScoped<TValidator>();
        _validators.Add(registration);
        return this;
    }

    /// <summary>
    /// Adds a module's operations (docs/spec/10-platform.md#modules): its generated catalog's descriptors, the method
    /// that registers its handlers, and the source-generated JSON contract of its inputs and results. They appear on
    /// every surface (HTTP, the describe endpoint, OpenAPI) like Aronia's own.
    /// </summary>
    public AroniaBuilder AddOperations(IReadOnlyList<OperationDescriptor> descriptors, Action<IServiceCollection> addHandlers,
        System.Text.Json.Serialization.Metadata.IJsonTypeInfoResolver json)
    {
        ArgumentNullException.ThrowIfNull(addHandlers);
        _operations.AddRange(descriptors);
        _json.Add(json);
        addHandlers(Services);
        return this;
    }

    internal void Build()
    {
        if (_model is null)
        {
            throw new InvalidOperationException("Aronia: no content model. Call AddContentModel<TModel>() with the model class the generator implements.");
        }
        if (_sites.Count == 0)
        {
            throw new InvalidOperationException("Aronia: no site. Call AddSite<TSite>() for each site this host serves.");
        }
        if (!Services.Any(d => d.ServiceType == typeof(IStorage)))
        {
            throw new InvalidOperationException("Aronia: no storage. Call UsePostgres(connectionString) (from Aronia.Postgres), or UseSqlite(path) (from Aronia.Sqlite) for a small site in one process.");
        }

        AddJob<Jobs.ExpiredKeysJob>();
        AddJob<Jobs.RetentionJob>();
        AddJob<Jobs.VersionPruneJob>();
        AddJob<Jobs.RunPruneJob>();
        AddJob<Jobs.VersionOverlayPruneJob>();
        AddJob<Media.BlobCollectJob>();
        AddJob<Media.TransformCleanupJob>();
        AddJob<Media.AvifPregenerateJob>();

        var registry = new SchemaRegistry(_model, [.. _sites]);
        Services.AddSingleton(registry);
        Operations.Entries.EntryValidators.CheckRegistrations(_validators, registry);
        Services.AddSingleton(sp => new Operations.Entries.EntryValidators(_validators, sp,
            sp.GetService(typeof(Microsoft.Extensions.Logging.ILogger<Operations.Entries.EntryValidators>)) as Microsoft.Extensions.Logging.ILogger<Operations.Entries.EntryValidators>
                ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<Operations.Entries.EntryValidators>.Instance,
            sp.GetRequiredService<SchemaRegistry>()));
        Services.AddSingleton(new Events.EventCatalog(_eventTypes));
        Services.AddSingleton(new OperationCatalog(_operations, _json));
        CoreOperations.AddHandlers(Services);
        Services.TryAddSingleton(TimeProvider.System);
        Services.TryAddSingleton<IOperationPolicy, DefaultOperationPolicy>();
        Services.TryAddSingleton<IConfirmationPolicy, DefaultConfirmationPolicy>();
        Services.TryAddSingleton(new Operations.Access.AccessOptions());
        Services.TryAddSingleton(new Plans.PlanOptions());
        Services.TryAddSingleton<Operations.Tokens.TokenAuthenticator>();
        Services.TryAddSingleton(new Operations.Users.UserOptions());
        Services.TryAddSingleton<Operations.Users.UserAccounts>();
        Services.TryAddSingleton<Plans.RunProcessor>();
        Services.TryAddSingleton<IChangesetPolicy, DefaultChangesetPolicy>();
        Services.TryAddSingleton<Operations.Schema.ISchemaPolicy>(new Operations.Schema.SchemaPolicy());
        Services.TryAddSingleton<Operations.Changesets.IApprovalPolicy>(new Operations.Changesets.ApprovalPolicy(new Operations.Changesets.ApprovalOptions()));
        Services.TryAddSingleton<Operations.DueWorkPublisher>();
        Services.TryAddSingleton<Operations.Changesets.ScheduledPublisher>();
        Services.TryAddSingleton<Operations.Entries.PublishUntilPublisher>();
        Services.TryAddSingleton<Search.SearchIndexer>();
        Services.TryAddSingleton(new Jobs.JobOptions());
        Services.TryAddSingleton(new Jobs.RetentionOptions());
        Services.TryAddSingleton(new Operations.Entries.HistoryOptions());
        Services.TryAddSingleton(new Operations.Entries.LeaseOptions());
        Services.TryAddSingleton(new Live.LiveOptions());
        Services.TryAddSingleton(new Content.RichTextOptions());
        Services.TryAddSingleton<Jobs.JobScheduler>();
        Services.TryAddSingleton(sp => new Jobs.JobQueue(sp.GetRequiredService<Jobs.JobScheduler>(), sp.GetRequiredService<IStorage>()));
        Services.TryAddSingleton<Jobs.IJobQueue>(sp => sp.GetRequiredService<Jobs.JobQueue>());
        Services.TryAddSingleton(new Events.EventHandlerOptions());
        Services.TryAddSingleton<Events.EventHandlers>();
        Services.TryAddSingleton(new StorageOptions());
        Services.TryAddSingleton<NewerDatabase>();
        Services.TryAddSingleton<SchemaFollower>();
        Services.TryAddEnumerable(ServiceDescriptor.Singleton<Webhooks.IAroniaStartupTask, Events.EventHandlerStartup>());
        Services.TryAddSingleton<IWakeSignals, NoWakeSignals>();
        Services.TryAddSingleton(new Webhooks.WebhookOptions());
        Services.TryAddSingleton(new Media.MediaOptions());
        Services.TryAddSingleton<Media.IAssetUrls, Media.AssetUrls>();
        Services.TryAddSingleton(sp => new Media.ImageGate(sp.GetRequiredService<Media.MediaOptions>()));
        Services.TryAddSingleton(sp => new Media.BlobUploads(sp.GetRequiredService<Media.MediaOptions>(), sp.GetService<Media.IBlobStore>(), sp.GetService<Media.IImageProcessor>(),
            sp.GetRequiredService<Media.ImageGate>(), sp.GetService<Microsoft.Extensions.Logging.ILogger<Media.BlobUploads>>(), sp.GetRequiredService<IStorage>()));
        Services.TryAddSingleton(sp => new Media.AvifBudget(sp.GetRequiredService<Media.MediaOptions>()));
        Services.TryAddSingleton(sp => new Media.AssetServer(sp.GetRequiredService<IStorage>(), sp.GetRequiredService<SchemaRegistry>(), sp.GetRequiredService<Media.MediaOptions>(),
            sp.GetRequiredService<TimeProvider>(), sp.GetService<Media.IBlobStore>(), sp.GetService<Media.IImageProcessor>(), sp.GetRequiredService<Media.ImageGate>(),
            sp.GetRequiredService<Media.AvifBudget>(), sp.GetService<Jobs.JobScheduler>(), sp.GetService<Media.IBlobFallthrough>(),
            sp.GetService<Microsoft.Extensions.Logging.ILogger<Media.AssetServer>>(), sp.GetService<HostInfo>(), sp.GetService<Media.IThumbnailer>()));
        // Environment sync (M10-B): the sources this environment pulls from, and blob fall-through when it has a blob store.
        Services.TryAddSingleton(new Sync.SyncOptions());
        Services.TryAddSingleton<Sync.ISyncSourceClient, Sync.HttpSyncSourceClient>();
        Services.TryAddEnumerable(ServiceDescriptor.Singleton<IUnencryptedConnections, SyncConnections>());
        Services.TryAddEnumerable(ServiceDescriptor.Singleton<IUnencryptedConnections, WebhookConnections>());
        Services.TryAddSingleton<Media.IBlobFallthrough>(sp => sp.GetService<Media.IBlobStore>() is { } store
            ? new Sync.SyncBlobFallthrough(sp.GetRequiredService<Sync.ISyncSourceClient>(), store, sp.GetRequiredService<Media.MediaOptions>(),
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Sync.SyncBlobFallthrough>>(), sp.GetService<EnvironmentState>(), sp.GetService<Sync.SyncOptions>(),
                sp.GetService<Media.IImageProcessor>(), sp.GetRequiredService<Media.ImageGate>())
            : NoBlobFallthrough.Instance);
        Services.TryAddSingleton<Sync.FetchSyncFilesPreparer>();
        // Each preparer is built when its operation first runs: resolving all of them at the first write would construct
        // the sync clients, uploads and webhooks of operations that may never be called.
        Services.AddSingleton<Operations.IOperationPreparer>(sp =>
            new Operations.LazyOperationPreparer("sync.fetchFiles", () => sp.GetRequiredService<Sync.FetchSyncFilesPreparer>()));
        Services.AddSingleton<Operations.IOperationPreparer>(sp =>
            new Operations.LazyOperationPreparer("sync.pull", () =>
                new Sync.SyncPullPreparer(sp.GetRequiredService<Sync.ISyncSourceClient>(), sp.GetRequiredService<Sync.SyncOptions>(), sp.GetService<EnvironmentState>())));
        Services.TryAddSingleton<Webhooks.WebhookDispatcher>();
        Services.TryAddSingleton<Webhooks.WebhookSender>();
        Services.AddSingleton<Operations.IOperationPreparer>(sp =>
            new Operations.LazyOperationPreparer("uploads.create", () => new Media.UploadPreparer(sp.GetRequiredService<Media.BlobUploads>())));
        Services.AddSingleton<Operations.IOperationPreparer>(sp =>
            new Operations.LazyOperationPreparer("webhooks.test", () =>
                new Webhooks.TestWebhookPreparer(sp.GetRequiredService<Webhooks.WebhookSender>(), sp.GetService<EnvironmentState>())));
        // The database's environment identity first: a restored database is recognised before anything else starts.
        Services.TryAddSingleton<EnvironmentState>();
        Services.AddSingleton<Webhooks.IAroniaStartupTask>(sp => sp.GetRequiredService<EnvironmentState>());
        Services.TryAddEnumerable(ServiceDescriptor.Singleton<Webhooks.IAroniaStartupTask, Webhooks.ConfiguredWebhookSync>());
        Services.TryAddEnumerable(ServiceDescriptor.Singleton<Webhooks.IAroniaStartupTask, Operations.Changesets.ApprovalOptionsCheck>());
        Services.TryAddEnumerable(ServiceDescriptor.Singleton<Webhooks.IAroniaStartupTask, LocalDeveloperSweep>());
        Services.TryAddEnumerable(ServiceDescriptor.Singleton<Webhooks.IAroniaStartupTask, Media.StagedUploadSweep>());
        Services.TryAddEnumerable(ServiceDescriptor.Singleton<Webhooks.IAroniaStartupTask, SortKeysStartup>());
        Services.TryAddSingleton<Query.IStackOverlayBuilder, Operations.Entries.StackOverlayBuilder>();
        Services.TryAddSingleton<OperationExecutor>();
        Services.TryAddSingleton<AroniaInitializer>();
    }
}

public static class AroniaServiceCollectionExtensions
{
    /// <summary>Adds the Aronia domain core. Hosts normally call <c>AddAronia</c> from Aronia.AspNetCore instead.</summary>
    /// <param name="deploymentCheck">True for <c>schema check</c>, which writes nothing and makes no blob folder.</param>
    public static IServiceCollection AddAroniaCore(this IServiceCollection services, Action<AroniaBuilder> configure, bool deploymentCheck = false)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var builder = new AroniaBuilder(services, deploymentCheck);
        configure(builder);
        builder.Build();
        return services;
    }
}

/// <summary>No blob store: nothing to fetch blobs into.</summary>
internal sealed class NoBlobFallthrough : Media.IBlobFallthrough
{
    public static readonly NoBlobFallthrough Instance = new();

    public Task<Media.BlobFetch> FetchAsync(BlobRow blob, CancellationToken cancellationToken) => Task.FromResult(Media.BlobFetch.NotRecorded);
}
