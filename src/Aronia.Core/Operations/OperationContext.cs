using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Aronia.Events;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Operations;

/// <summary>What a handler gets: the actor, the clock, the transaction's stores, the schema, and the event sink.</summary>
public sealed class OperationContext
{
    private readonly List<EventRecord> _events = [];
    private readonly List<Action> _onCommitted = [];
    private readonly List<Func<CancellationToken, Task>> _onCommittedAsync = [];

    /// <param name="services">The host's services: what it configures goes onto every context here (<see cref="TakeHostServices"/>).</param>
    internal OperationContext(OperationDescriptor operation, Actor actor, bool dryRun, TimeProvider clock, IStorageSession session, SchemaRegistry schema, IChangesetPolicy changesetPolicy,
        IServiceProvider services, bool confirmed = false, SchemaView? view = null)
    {
        Confirmed = confirmed;
        ChangesetPolicy = changesetPolicy;
        Operation = operation;
        Actor = actor;
        DryRun = dryRun;
        Clock = clock;
        Session = session;
        Registry = schema;
        View = view ?? schema.View;
        Schema = View.Schema;
        // Postgres keeps microseconds; truncating here keeps write results equal to later reads.
        var now = clock.GetUtcNow();
        Now = now.AddTicks(-(now.Ticks % 10));
        TakeHostServices(services);
    }

    public OperationDescriptor Operation { get; }

    /// <summary>The executor's policy: it decides grant limits for the entries the operation changes (<see cref="IOperationPolicy.AuthorizeEntries"/>).</summary>
    internal IOperationPolicy Policy { get; init; } = new DefaultOperationPolicy();

    /// <summary>
    /// The permissions grant limits narrow for each entry the operation changes (docs/spec/09-security.md#grant-limits-m21):
    /// those the operation needs (its scope's, the ones it declares and those its input adds) that apply to content, reading
    /// left out. Set by the executor from the call's input; <see cref="LimitPermissionsOf"/> computes them. An operation
    /// that runs others' handlers as its steps (a plan's steps, sync, migrations) runs each through <see cref="StepAsync"/>,
    /// so a step asks what its own operation asks.
    /// </summary>
    public IReadOnlyList<string> LimitPermissions { get; internal set; } = [];

    private static readonly Lazy<Dictionary<Type, OperationDescriptor>> CoreByInput = new(() => CoreOperations.Descriptors.ToDictionary(d => d.InputType));

    /// <summary>
    /// Runs another operation's handler as a step of this one (a plan's delete, a sync's restore, a migration's set): while
    /// it runs, it asks the policy what that operation asks (its scope, its declared permissions and its input's, as a call
    /// does), and grant limits ask what that operation asks where each entry is (<see cref="LimitPermissionsOf"/> of its
    /// descriptor and input), not what the outer operation declared (docs/spec/09-security.md#grant-limits-m21). The step's
    /// result names the entry it wrote and says what happened to it; its view of the entry is empty (<see cref="InStep"/>).
    /// </summary>
    internal ValueTask<TResult> StepAsync<TInput, TResult>(IOperationHandler<TInput, TResult> handler, TInput input, CancellationToken ct)
        where TInput : IOperation<TResult>
    {
        ArgumentNullException.ThrowIfNull(handler);
        return StepAsync(handler, CoreByInput.Value[typeof(TInput)], input, ct);
    }

    /// <summary>
    /// Runs a handler as a step under <paramref name="operation"/>'s descriptor: for a sync's internal carried input that no
    /// client can call, which asks the policy what the public operation with that state asks.
    /// </summary>
    internal async ValueTask<TResult> StepAsync<TInput, TResult>(IOperationHandler<TInput, TResult> handler, OperationDescriptor operation, TInput input, CancellationToken ct)
        where TInput : IOperation<TResult>
    {
        ArgumentNullException.ThrowIfNull(handler);
        ArgumentNullException.ThrowIfNull(operation);
        if (OperationExecutor.AgentRefusal(Actor, operation) is { } denied)
        {
            throw new Problems.ProblemException(denied);
        }
        if (await Policy.AuthorizeAsync(Actor, operation, input, ct).ConfigureAwait(false) is { } refusal)
        {
            throw new Problems.ProblemException(refusal);
        }
        var outer = LimitPermissions;
        var inStep = InStep;
        var startingContent = AppliesStartingContent;
        InStep = true;
        AppliesStartingContent = false;
        LimitPermissions = LimitPermissionsOf(operation, input);
        var done = false;
        try
        {
            var result = await handler.Handle(input, this, ct).ConfigureAwait(false);
            done = true;
            Changed(input, result);
            return result;
        }
        finally
        {
            if (!done)
            {
                // Whatever the step wrote before it failed is read again, should the operation go on.
                PlanEntries?.Clear();
            }
            LimitPermissions = outer;
            InStep = inStep;
            AppliesStartingContent = startingContent;
        }
    }

    /// <summary>
    /// Whether <c>entries.create</c> applies its type's starting content: true for the operation itself, false while
    /// another operation runs a handler as a step (a plan's create step, sync, a migration), which never fills it in
    /// (docs/spec/03-content-model.md#starting-content).
    /// </summary>
    internal bool AppliesStartingContent { get; set; } = true;

    /// <summary>
    /// What a plan read of its entries up front (<see cref="Plans.PlanEntries"/>), while its steps run; null otherwise. A step
    /// that changed nothing keeps it; one that wrote an entry's drafts forgets that entry; any other change forgets all of it.
    /// </summary>
    internal Plans.PlanEntries? PlanEntries { get; set; }

    private void Changed<TInput, TResult>(TInput input, TResult result)
    {
        switch (PlanEntries, result, input)
        {
            case (null, _, _):
            case (_, global::Aronia.Content.EntryWriteResult { Unchanged: true }, _):
                return;
            case ({ } entries, global::Aronia.Content.EntryWriteResult, Entries.UpdateEntry update):
                // A patch writes the entry's own parts and drafts, nothing of another entry's.
                entries.Forget(update.Entry.Id);
                return;
            case ({ } entries, _, _):
                entries.Clear(created: input is Entries.CreateEntry);
                return;
        }
    }

    /// <summary>
    /// Environment sync applies its page: how deep a page may be isn't asked of its steps, only by the sync's publish, which sets aside the pages it refuses.
    /// The source can have pages past the limit, and a page's steps go through trees that neither environment ever had. No input sets it, and it
    /// ends with the page's steps: anyone else's write into the same changeset is checked.
    /// </summary>
    internal bool DepthCheckedByPublish { get; set; }

    /// <summary>
    /// Environment sync records its own moves: a page may move under a parent the same sync changeset created, which
    /// publishing validates with everything else. Only sync's page steps set it, and it ends with them: a reviewer's
    /// move into the same changeset is still refused. No input sets it.
    /// </summary>
    internal bool MovesUnderCreatedParents { get; set; }

    /// <summary>
    /// Environment sync keeps a reference to an entry deleted here as the source has it. Only sync sets it, no input can, and
    /// publishing judges required references; it ends with the page's steps.
    /// </summary>
    internal bool KeepsDeletedReferences { get; set; }

    /// <summary>
    /// Entries sync creates with no published language: the create keeps the invariant part alone and drafts no variant.
    /// Only sync sets it, no input can, and it ends with the page's steps: anyone else's create drafts the default language.
    /// </summary>
    internal IReadOnlySet<Guid>? CreatedWithoutLanguage { get; set; }

    /// <summary>Whether a publish may carry a time already past (sync's carried time, which the worker takes down next).</summary>
    internal bool AllowsPastPublishUntil { get; set; }

    /// <summary>
    /// Whether another operation's handler is running as a step of this one (<see cref="StepAsync"/>): whoever runs it reads
    /// what it did, never the entry's view, which <see cref="Entries.EntryLoader.BuildViewAsync"/> then leaves empty.
    /// </summary>
    internal bool InStep { get; private set; }

    /// <summary>What everything the operation checks matches <c>[Pattern]</c>s with, so its second tries have one allowance.</summary>
    internal global::Aronia.Content.PatternCheck Patterns { get; } = new();

    /// <summary>Entries whose place grant limits were checked up front (a create, by its parent): their draft writes in this operation aren't asked again.</summary>
    internal HashSet<Guid> LimitChecked { get; } = [];

    /// <summary>
    /// What a plan's steps have drafted in its changeset, while its projection waits for the last step
    /// (<see cref="Entries.DraftProjection.ProjectDeferredAsync"/>); null when each write projects what it wrote.
    /// </summary>
    internal Entries.DeferredProjections? DeferredProjections { get; set; }

    /// <summary>The layers whose draft-routes lock a batch projection has already chosen and taken, while it runs.</summary>
    internal HashSet<Guid>? DraftRouteLocksDecided { get; set; }

    /// <summary>
    /// Field permissions (<c>[RequiresPermission]</c>) a patch used that a limited grant gives only somewhere: the next
    /// grant-limit check of the entry asks for them where it is (<see cref="Entries.EntryLimits.Take"/>).
    /// </summary>
    internal HashSet<string> FieldPermissionsWritten { get; } = new(StringComparer.Ordinal);

    /// <summary>The permissions grant limits narrow for one of Aronia's operations, by its input type, without an input.</summary>
    internal static IReadOnlyList<string> LimitPermissionsOf(Type input) => LimitPermissionsOf(CoreByInput.Value[input], null);

    /// <summary>The descriptor of one of Aronia's operations, by its input type.</summary>
    internal static OperationDescriptor DescriptorOf(Type input) => CoreByInput.Value[input];

    /// <summary>The permissions grant limits narrow for an operation and its input (<see cref="LimitPermissions"/>).</summary>
    public static IReadOnlyList<string> LimitPermissionsOf(OperationDescriptor operation, object? input)
    {
        ArgumentNullException.ThrowIfNull(operation);
        return [.. operation.Metadata.RequiredPermissions.Concat(input is IRequiresPermissions r ? r.RequiredPermissions : [])
            .Where(p => Operations.Access.Permissions.Limitable(p) && p is not (Operations.Access.Permissions.ContentRead or Operations.Access.Permissions.AssetsUpload))
            .Distinct(StringComparer.Ordinal)];
    }

    public Actor Actor { get; }

    /// <summary>The operation runs for real and is rolled back at the end.</summary>
    public bool DryRun { get; }

    public TimeProvider Clock { get; }

    /// <summary>The operation's time, read once so every row it writes agrees.</summary>
    public DateTimeOffset Now { get; }

    public IStorageSession Session { get; }

    public IContentStore Content => Session.Content;

    public IPlatformStore Platform => Session.Platform;

    /// <summary>
    /// Takes what the host configures from its services: asset URLs, the asset server, the addresses sites share with the
    /// CMS, history, leases, rich-text limits and the job queue. The constructor does, so every context that runs an
    /// operation's rules has them, and a new path (a background loop) can't leave one out and skip a rule (a page at a
    /// reserved address).
    /// </summary>
    private void TakeHostServices(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        AssetUrls = services.GetService(typeof(Media.IAssetUrls)) as Media.IAssetUrls;
        AssetServer = services.GetService(typeof(Media.AssetServer)) as Media.AssetServer;
        SharedAddresses = services.GetService(typeof(Entries.ISharedAddresses)) as Entries.ISharedAddresses;
        History = services.GetService(typeof(Entries.HistoryOptions)) as Entries.HistoryOptions ?? new();
        Leases = services.GetService(typeof(Entries.LeaseOptions)) as Entries.LeaseOptions ?? new();
        Live = services.GetService(typeof(Live.LiveOptions)) as Live.LiveOptions ?? new();
        RichText = services.GetService(typeof(Content.RichTextOptions)) as Content.RichTextOptions ?? new();
        JobQueue = services.GetService(typeof(Jobs.JobQueue)) as Jobs.JobQueue;
        EventCatalog = services.GetService(typeof(EventCatalog)) as EventCatalog ?? global::Aronia.Events.EventCatalog.Core;
        Validators = services.GetService(typeof(Entries.EntryValidators)) as Entries.EntryValidators ?? Entries.EntryValidators.None;
    }

    /// <summary>The host's event catalog (core types and module-registered ones).</summary>
    public EventCatalog EventCatalog { get; private set; } = global::Aronia.Events.EventCatalog.Core;

    /// <summary>The publish checks registered for content types.</summary>
    internal Entries.EntryValidators Validators { get; private set; } = Entries.EntryValidators.None;

    /// <summary>Builds asset URLs for the stubs authoring reads return (null when the host has none).</summary>
    public Media.IAssetUrls? AssetUrls { get; private set; }

    /// <summary>The host's asset server: what signs restricted assets' URLs in authoring reads (M20-C); null when the host has none.</summary>
    public Media.AssetServer? AssetServer { get; private set; }

    /// <summary>Where sites share an address with the CMS, so its addresses are refused to pages (null when the host shares none).</summary>
    public Entries.ISharedAddresses? SharedAddresses { get; private set; }

    /// <summary>How draft history is kept: the autosave bucket (<c>Aronia:History</c>).</summary>
    public Entries.HistoryOptions History { get; private set; } = new();

    /// <summary>Presence and the live stream (<c>Aronia:Live</c>).</summary>
    public Live.LiveOptions Live { get; private set; } = new();

    /// <summary>The host's job queue (the executor sets it), which <see cref="Jobs"/> joins to the operation's transaction.</summary>
    internal Jobs.JobQueue? JobQueue { get; private set; }

    /// <summary>What the operation's <see cref="IOperationPreparer"/> did before this transaction opened; null without one.</summary>
    internal object? Prepared { get; init; }

    private Jobs.IJobQueue? _jobs;

    /// <summary>
    /// Queues job runs in the operation's transaction: they are queued when it commits, and not at all when it rolls back
    /// or is a dry run (which rolls back, so it queues nothing).
    /// </summary>
    public Jobs.IJobQueue Jobs => _jobs ??= (JobQueue ?? throw new InvalidOperationException("This operation runs without a job queue."))
        .In(Session, callback => { if (!DryRun) { OnCommitted(callback); } }, Actor.ToRef());

    /// <summary>How edit leases behave (<c>Aronia:Leases</c>).</summary>
    public Entries.LeaseOptions Leases { get; private set; } = new();

    private readonly List<Content.WriteWarning> _warnings = [];

    /// <summary>Warnings the core noted while the operation ran (<c>leasedBy</c>); the executor adds them to a result that carries warnings.</summary>
    internal IReadOnlyList<Content.WriteWarning> Warnings => _warnings;

    /// <summary>Notes a warning for the operation's result (once).</summary>
    internal void Warn(Content.WriteWarning warning)
    {
        if (!_warnings.Contains(warning))
        {
            _warnings.Add(warning);
        }
    }

    /// <summary>The leases this operation's writes checked (<see cref="Entries.EditLeases.CheckWriteAsync"/>).</summary>
    internal Entries.LeaseCache LeaseCache { get; } = new();

    /// <summary>Entries whose whole part this operation writes (a full replacement or a list move), so every claim on the part meets it.</summary>
    internal HashSet<Guid> WholePartWrites { get; } = [];

    /// <summary>
    /// The operation's writes don't meet edit leases (no <c>leasedBy</c>, never <c>draftLeased</c>): environment sync, which
    /// applies another environment's published content into its own changeset (docs/spec/13-admin.md#edit-leases).
    /// </summary>
    internal bool LeasesExempt { get; set; }

    /// <summary>
    /// Matched-list carry is off: environment sync writes every language as the source has it (rule 16).
    /// </summary>
    internal bool MatchedCarryDisabled { get; set; }

    /// <summary>Entries this operation created (no lease can be on them).</summary>
    internal HashSet<Guid> CreatedEntries { get; } = [];

    /// <summary>Limits on rich-text values (<c>Aronia:RichText</c>).</summary>
    public Content.RichTextOptions RichText { get; private set; } = new();

    public SchemaRegistry Registry { get; }

    /// <summary>The host's model beside the applied one as the operation began: it goes by this until it ends.</summary>
    internal SchemaView View { get; }

    /// <summary>The environment policy's changeset rules (where untargeted writes go).</summary>
    public IChangesetPolicy ChangesetPolicy { get; }

    /// <summary>The environment policy's approval rules (when publishing needs a person's approval).</summary>
    public Changesets.IApprovalPolicy Approvals { get; init; } = new Changesets.ApprovalPolicy(new Changesets.ApprovalOptions());

    /// <summary>Roles and grants, for checking a stored actor again (an approver when their approval is counted).</summary>
    public Access.AccessOptions Access { get; init; } = new();

    private readonly Dictionary<Guid, bool> _writtenChangesets = [];

    /// <summary>The changesets this operation wrote to (drafts or structural changes), and whether each was approved when it began.</summary>
    internal IReadOnlyDictionary<Guid, bool> WrittenChangesets => _writtenChangesets;

    /// <summary>
    /// Notes a write into a changeset: its author is recorded, and an approval the write's edit no longer matches is
    /// dropped, when the operation ends (<see cref="Changesets.ChangesetReviews.FlushWritesAsync"/>).
    /// </summary>
    internal void RecordChangesetWrite(Guid changesetId, bool approved) =>
        _writtenChangesets[changesetId] = approved || _writtenChangesets.GetValueOrDefault(changesetId);

    /// <summary>The model's sites the actor is told of (<see cref="Actor.SeesSite"/>), for a hint that lists them.</summary>
    public string SiteIds => string.Join(", ", Schema.Sites.Where(s => Actor.SeesSite(s.Id)).Select(s => s.Id));

    /// <summary>The sites this host serves that the actor is told of, for a hint that lists them.</summary>
    public string ServedSiteIds => string.Join(", ", Registry.ServedSites.Where(s => Actor.SeesSite(s.Id)).Select(s => s.Id));

    /// <summary>
    /// Entries are loaded whichever sites the actor reads: while something about them is worked out that isn't about the
    /// actor (where an approver's grants must reach). Nothing loaded so is shown.
    /// </summary>
    internal bool ReadsEverySite { get; private set; }

    /// <summary>Sets <see cref="ReadsEverySite"/> until it is disposed.</summary>
    internal IDisposable ReadEverySite()
    {
        var before = ReadsEverySite;
        ReadsEverySite = true;
        return new Restore(() => ReadsEverySite = before);
    }

    private sealed class Restore(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }

    /// <summary>
    /// Changesets a write of this operation locked for sharing (<see cref="Changesets.WriteTargets.ResolveAsync"/>), found
    /// writable and noted (<see cref="RecordChangesetWrite"/>), as it read them: the lock is held to the end of the
    /// transaction, so later writes into one (a plan's steps) neither lock nor read it again. Not an approved changeset,
    /// whose lock each write takes exclusively; and an exclusive lock (<see cref="Changesets.ChangesetRules.LockAsync"/>),
    /// which comes before any change to the row, drops it.
    /// </summary>
    internal Dictionary<Guid, Storage.ChangesetRow> WritableChangesets { get; } = [];

    /// <summary>
    /// Changesets <see cref="Changesets.ChangesetAccess"/> found the actor sees, so a later write of the operation asks no
    /// more. A run's chunk puts its own here: it was allowed into it when the run started.
    /// </summary>
    internal HashSet<Guid> SeenChangesets { get; } = [];

    private readonly HashSet<Guid> _changedChangesets = [];

    /// <summary>The changesets whose content this operation changed without writing to them (a rebase, a schema rewrite).</summary>
    internal IReadOnlyCollection<Guid> ChangedChangesets => _changedChangesets;

    /// <summary>
    /// The entries whose shared publishing state this operation changed (lifecycle, published base versions, visibility,
    /// placement/drafted place, routes, or a parent's routes/visibility): when the operation ends,
    /// <see cref="ChangesetReviews.FlushWritesAsync"/> checks only the approved changesets holding one of them or a tree
    /// descendant and drops approvals whose content hash no longer matches.
    /// </summary>
    internal IReadOnlyCollection<Guid> SharedStateEntries => _sharedStateEntries;

    private readonly HashSet<Guid> _sharedStateEntries = [];

    internal void RecordSharedStateChange(Guid entryId) => _sharedStateEntries.Add(entryId);

    internal void RecordSharedStateChange(IEnumerable<Guid> entryIds) => _sharedStateEntries.UnionWith(entryIds);

    /// <summary>
    /// Notes that a changeset's content changed as a side effect, not as a write into it: another publish rebased its
    /// drafts, or a schema plan rewrote them. Nobody becomes its author, but an approval of the content it had is dropped
    /// when the operation ends (<see cref="Changesets.ChangesetReviews.FlushWritesAsync"/>).
    /// </summary>
    internal void RecordContentChange(Guid changesetId) => _changedChangesets.Add(changesetId);

    /// <summary>
    /// Set by a schema apply that locked every entry it touches up front (before its first write): the publishing
    /// pipeline then doesn't take entry locks of its own, which would come after writes (ADR 0022).
    /// </summary>
    internal bool EntriesLocked { get; set; }

    /// <summary>
    /// Set by a plan, whose steps run in one transaction: a step's placement lock (<see cref="Storage.IContentStore.LockPlacementAsync"/>)
    /// comes when the step needs it, after the steps before it wrote, and a step re-keys no siblings that share a key.
    /// </summary>
    internal bool PlacesInSteps { get; set; }

    /// <summary>
    /// Set while sync takes an entry out of a changeset only to write it again in the same call: no
    /// <c>changeset.entryRemoved</c> event is emitted for the intermediate removal.
    /// </summary>
    internal bool SuppressChangesetEntryRemoved { get; set; }

    /// <summary>Changesets this operation created (an agent's first write): nobody else sees them, so their placements need no lock.</summary>
    internal HashSet<Guid> CreatedChangesets { get; } = [];

    /// <summary>Drafted children a parent's projection has projected again in this operation (each once, so a cycle of moves ends).</summary>
    internal HashSet<(Guid Layer, Guid Entry)> ReprojectedChildren { get; } = [];

    /// <summary>Entries whose drafts wait to be projected again in a layer, while a projection goes on (<see cref="Entries.DraftProjection"/>).</summary>
    internal Queue<(Guid Layer, IReadOnlyCollection<Guid> Entries)>? Reprojecting { get; set; }

    /// <summary>
    /// What draft projection reads and writes through (<see cref="Entries.IDraftProjectionAccess"/>): a batch's cache
    /// while one runs, direct storage otherwise.
    /// </summary>
    internal Entries.IDraftProjectionAccess DraftProjection { get; set; } = Entries.DirectDraftProjectionAccess.Instance;

    /// <summary>The content schema the code declares. A schema apply works with a copy of its own, which it sets here.</summary>
    public ContentSchema Schema { get; internal set; }

    /// <summary>
    /// Set while a schema plan is applied: a published document whose computed values throw is noted here and written without them, so
    /// that the plan is refused once, naming every entry, when it has gone through them all.
    /// </summary>
    internal Schema.UncomputedEntries? Uncomputed { get; set; }

    /// <summary>
    /// The manifest a version written now is stamped with: this model's, or on a host running an older one the applied one's. It carries the newer
    /// model's values, whose keys mean what they do there (<see cref="SchemaHistory.Rekey(ContentTypeSchema, System.Text.Json.Nodes.JsonObject, string)"/>).
    /// </summary>
    internal string VersionHash => View.IsOlder && ReferenceEquals(Schema, View.Schema) ? View.AppliedHash : Schema.Hash;

    internal IReadOnlyList<EventRecord> Events => _events;

    internal IReadOnlyList<Action> CommittedCallbacks => _onCommitted;

    internal IReadOnlyList<Func<CancellationToken, Task>> CommittedAsyncCallbacks => _onCommittedAsync;

    /// <summary>A new UUIDv7 from the operation's clock.</summary>
    public Guid NewId() => Guid.CreateVersion7(Clock.GetUtcNow());

    /// <summary>Records an event with a typed payload; the executor appends it in the operation's transaction.</summary>
    public void Emit<TPayload>(EventType type, Guid? entryId, TPayload payload, JsonTypeInfo<TPayload> payloadInfo, IReadOnlyList<string>? cacheTags = null) =>
        EmitAs(Actor, type, entryId, null, payload, payloadInfo, cacheTags);

    /// <summary>Records an event that belongs to a changeset (its <c>changesetId</c>).</summary>
    public void Emit<TPayload>(EventType type, Guid? entryId, Guid? changesetId, TPayload payload, JsonTypeInfo<TPayload> payloadInfo, IReadOnlyList<string>? cacheTags = null) =>
        EmitAs(Actor, type, entryId, changesetId, payload, payloadInfo, cacheTags);

    /// <summary>Records an event for an actor other than the operation's, as a takedown at an end time is Aronia's own act.</summary>
    internal void EmitAs<TPayload>(Actor actor, EventType type, Guid? entryId, Guid? changesetId, TPayload payload, JsonTypeInfo<TPayload> payloadInfo, IReadOnlyList<string>? cacheTags = null)
    {
        var description = EventCatalog.Require(type);
        _events.Add(new EventRecord(NewId(), description.Name, description.Retention, entryId, changesetId, actor.ToRef(),
            global::Aronia.Events.EventCatalog.PreparePayload(type, payload, payloadInfo), cacheTags ?? [], Now));
    }

    /// <summary>Drops the events recorded so far for a changeset that was created and removed again in this operation.</summary>
    internal void DiscardEvents(Guid changesetId) => _events.RemoveAll(e => e.ChangesetId == changesetId);

    /// <summary>Runs after a real (not dry-run) commit, for in-memory state that must follow the database.</summary>
    public void OnCommitted(Action callback) => _onCommitted.Add(callback);

    /// <summary>
    /// Runs after a real (not dry-run) commit, outside its transaction: clean-up that may wait for a blob store or another
    /// external service. The executor awaits it after the commit; a failure is logged and doesn't fail the operation.
    /// </summary>
    public void OnCommitted(Func<CancellationToken, Task> callback) => _onCommittedAsync.Add(callback);

    private readonly SortedDictionary<string, string> _observed = new(StringComparer.Ordinal);

    /// <summary>
    /// Records state the operation read (an entry's revisions, a changeset's version, a schema plan): the first value
    /// per key counts. A confirm token binds to the hash of it, so a real call confirms exactly what its dry run read.
    /// </summary>
    public void Observe(string key, string value)
    {
        if (!_sealed && !_unobserved)
        {
            Record(key, value);
        }
    }

    /// <summary>
    /// <see cref="Observe"/> for what a publish worked out before it writes, which counts after <see cref="SealObservations"/> too: a plan
    /// seals before it publishes what its steps wrote, and where the publish puts it still depends on the state around it. The value
    /// must be the same in a dry run and its real call: no version id, and no other id made in this call without <see cref="ObserveAs"/>.
    /// </summary>
    public void ObservePlanned(string key, string value)
    {
        if (!_unobserved)
        {
            Record(key, value);
        }
    }

    private void Record(string key, string value)
    {
        foreach (var (id, alias) in _aliases)
        {
            key = key.Replace(id, alias, StringComparison.Ordinal);
            value = value.Replace(id, alias, StringComparison.Ordinal);
        }
        _observed.TryAdd(key, value);
    }

    private readonly Dictionary<string, string> _aliases = new(StringComparer.Ordinal);
    private bool _sealed;
    private bool _unobserved;

    /// <summary>
    /// Runs work whose reads aren't part of what a confirm token binds to: checking that a publish breaks no scheduled changeset reads
    /// those changesets, which the answer doesn't show, and one of them may publish or change before the real call checks them again.
    /// </summary>
    internal async ValueTask<T> UnobservedAsync<T>(Func<ValueTask<T>> work)
    {
        var before = _unobserved;
        _unobserved = true;
        try
        {
            return await work().ConfigureAwait(false);
        }
        finally
        {
            _unobserved = before;
        }
    }

    /// <summary>
    /// Stops recording observed state: what the operation reads from here on is what it wrote itself (a plan publishing
    /// the changeset its steps just wrote), which a dry run and its real call can't share (new version ids).
    /// </summary>
    public void SealObservations() => _sealed = true;

    /// <summary>Whether <see cref="SealObservations"/> was called: the operation publishes what it wrote itself.</summary>
    public bool ObservationsSealed => _sealed;

    /// <summary>
    /// Records an id this operation generated (a plan's new changeset) under a stable name in the observed state, so a
    /// real call's state matches its dry run's although the id differs between them.
    /// </summary>
    public void ObserveAs(Guid generated, string alias) => _aliases[generated.ToString()] = alias;

    /// <summary>The hash of the state the operation read (<see cref="Observe"/>).</summary>
    public string StateHash => StateHashOf(_observed);

    /// <summary>The hash of a set of observed states, as <see cref="StateHash"/> makes it.</summary>
    internal static string StateHashOf(IEnumerable<KeyValuePair<string, string>> observed) =>
        "sha256:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(string.Join("\n", observed.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Key + "=" + p.Value)))));

    /// <summary>The real call carries a valid confirm token from a dry run (checked again against the state at the end).</summary>
    public bool Confirmed { get; }

    /// <summary>
    /// Whether the confirmation policy asks this actor to confirm changes to published content. Set by the executor;
    /// a long-running plan that will publish asks for its confirm token when its run starts (the publish happens later,
    /// in the worker, where nobody can confirm).
    /// </summary>
    public bool ConfirmsPublishedChanges { get; internal init; }

    /// <summary>Set by the publishing pipeline when the operation changes published state.</summary>
    public bool ChangedPublishedState { get; internal set; }

    /// <summary>
    /// While a plan applies: its keys, so Markdown's key links (<c>aronia:$routes</c>) in its <c>$markdown</c> values
    /// resolve to the entries they name (docs/spec/08-agents.md#plans). Null for every other write.
    /// </summary>
    internal Func<string, Guid?>? MarkdownKeys { get; set; }

    /// <summary>
    /// While a plan applies: the Markdown parsed for its key links, so the write doesn't parse each value again
    /// (<see cref="Aronia.Content.ValueNormalizer.ParsedMarkdown"/>). Each result is handed out once.
    /// </summary>
    internal Dictionary<string, Aronia.Content.MarkdownResult>? ParsedMarkdown { get; set; }

    /// <summary>Whether this run asked for confirmation (its dry run then returns a confirm token).</summary>
    public bool ConfirmationRequested { get; private set; }

    /// <summary>
    /// Asks for confirmation: a dry run notes it (and returns a confirm token), a real call without a valid token
    /// stops here with <c>needs_confirmation</c>. The domain core calls it wherever a rule needs a person (or an agent)
    /// to confirm what a dry run showed: destructive schema steps, agents publishing.
    /// </summary>
    public void RequireConfirmation(Problems.NeedsConfirmationReason reason, string title, string detail, string? hint = null, IReadOnlyList<Problems.ProblemError>? errors = null)
    {
        ConfirmationRequested = true;
        if (DryRun || Confirmed)
        {
            return;
        }
        throw Problems.Fail.NeedsConfirmation(reason, title, detail,
            hint ?? ConfirmHint(Operation, Actor), errors);
    }

    /// <summary>How a call that needs confirming is made.</summary>
    internal static string ConfirmHint(OperationDescriptor operation, Actor actor) => ConfirmHint(operation, actor, null);

    /// <summary>
    /// How a call that needs confirming is made: the site's own code is told to use ExecuteConfirmedAsync; other
    /// callers get <paramref name="forCallers"/> or the default dry-run instruction.
    /// </summary>
    internal static string ConfirmHint(OperationDescriptor operation, Actor actor, string? forCallers) =>
        actor.Id.StartsWith(Actor.CodePrefix, StringComparison.Ordinal)
            ? $"Run '{operation.Name}' with ExecuteConfirmedAsync in a job or event handler: it runs the dry run and repeats the call with its confirmToken."
            : forCallers ?? $"Run '{operation.Name}' with dryRun=true, review the result, then repeat the call with its confirmToken (Aronia-Confirm-Token).";
}

/// <summary>How an operation is run: by whom, and whether for real.</summary>
public sealed record ExecutionOptions(Actor Actor, bool DryRun = false)
{
    /// <summary>
    /// The request's idempotency key: a retry with the same key and input returns the stored result (for 24 hours),
    /// the same key with another input is a conflict.
    /// </summary>
    public string? IdempotencyKey { get; init; }

    /// <summary>The confirm token from a dry run of the same call.</summary>
    public string? ConfirmToken { get; init; }

    /// <summary>
    /// For a call that names entries by path: its input as it was sent (<see cref="OperationExecutor.BindAndRunAsync"/>),
    /// which an idempotency key and a used confirm token are compared by instead of the input the paths resolved to.
    /// </summary>
    internal string? SentHash { get; init; }

    /// <summary>
    /// How long this call waits for another operation before it answers busy, instead of <see cref="Storage.StorageOptions.EntriesWait"/>:
    /// for a caller that runs it again, as startup does the schema apply.
    /// </summary>
    internal TimeSpan? LockWait { get; init; }
}

/// <summary>What running an operation gave: the result, and how it came about.</summary>
public sealed record OperationOutcome(object? Result, bool DryRun)
{
    /// <summary>The stored result of an earlier request with the same idempotency key.</summary>
    public bool Replayed { get; init; }

    /// <summary>The first result of a call that already used this confirm token.</summary>
    public bool Repeated { get; init; }

    /// <summary>From a dry run that a real call may need to confirm: the token, valid until <see cref="ConfirmTokenExpires"/>.</summary>
    public string? ConfirmToken { get; init; }

    public DateTimeOffset? ConfirmTokenExpires { get; init; }
}
