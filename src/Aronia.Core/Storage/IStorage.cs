using Aronia.Events;
using Aronia.Schema;

namespace Aronia.Storage;

/// <summary>Another process has the database, where storage is for one at a time (<see cref="IStorage.InspectAsync"/>).</summary>
public sealed class StorageHeldException(string message) : Exception(message);

/// <summary>Storage couldn't be checked without writing or reading it safely (<see cref="IStorage.InspectAsync"/>).</summary>
/// <param name="message">Why, and what to do about it.</param>
/// <param name="reason">The report's reason when nothing else was found: <c>checkIncomplete</c> or <c>databaseUnreachable</c>.</param>
public sealed class StorageUncheckedException(string message, string reason = "checkIncomplete") : Exception(message)
{
    public string Reason { get; } = reason;
}

/// <summary>A database's system schema beside this build's (<see cref="IStorage.InspectAsync"/>). A newer one is refused unless allowed.</summary>
public enum SystemSchemaState
{
    /// <summary>Aronia has made nothing in it: startup makes everything.</summary>
    Empty,

    /// <summary>It lacks migrations that startup applies.</summary>
    Older,

    Current,

    /// <summary>It has migrations this build doesn't know, and <see cref="StorageOptions.AllowNewerDatabase"/> lets startup run on it.</summary>
    Newer,
}

/// <summary>What <see cref="IStorage.InspectAsync"/> found: the database's system schema (null when there is no database yet), and warnings about how startup would take the files.</summary>
public sealed record StorageInspection(SystemSchemaState? Database)
{
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

/// <summary>The storage provider (Aronia.Postgres). The domain core talks to storage only through these interfaces.</summary>
public interface IStorage
{
    /// <summary>
    /// Applies the system schema's migrations, under a lock so that many replicas can start at once. Asks <see cref="NewerDatabase"/>
    /// about a database a newer version has upgraded, under that lock and before it writes anything.
    /// </summary>
    ValueTask MigrateAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Whether the database has every system migration this build knows, without applying any. For a host that is starting: it
    /// asks <see cref="NewerDatabase"/> as <see cref="MigrateAsync"/> does.
    /// </summary>
    ValueTask<bool> IsMigratedAsync(CancellationToken cancellationToken);

    /// <summary>
    /// For what reads a database that no host of this process has started on (<c>schema check</c>): says how its system schema compares with this
    /// build's, and makes <see cref="BeginReadAsync"/> work without writing anything, not a file beside the database's and not a lock that stays.
    /// Refuses as startup would (<see cref="NewerDatabase"/>). Null database: there is no database, so nothing to read.
    /// </summary>
    async ValueTask<StorageInspection> InspectAsync(CancellationToken cancellationToken) =>
        new(await IsMigratedAsync(cancellationToken).ConfigureAwait(false) ? SystemSchemaState.Current : SystemSchemaState.Older);

    /// <summary>
    /// After reading through <see cref="InspectAsync"/>: a storage that read without locking verifies nothing changed underneath it.
    /// Throws <see cref="StorageUncheckedException"/> when it did.
    /// </summary>
    ValueTask ConfirmInspectionAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

    /// <summary>Whether the exception is the database refusing the user's sign-in, as opposed to a schema or query failure.</summary>
    bool IsSignInRefused(Exception exception) => false;

    /// <summary>
    /// Whether the storage works in the caller's thread, so that its calls return only when they are done. Site code that uses it then may not return to
    /// whoever watches its deadline before it has finished: that one starts it on a thread of its own.
    /// </summary>
    bool KeepsCallersThread => false;

    /// <summary>Whether hosts in other processes may work on the same database, so that one of them can apply a content model while this one runs.</summary>
    bool IsShared => true;

    /// <summary>Opens a transaction. Everything an operation writes goes through one session.</summary>
    ValueTask<IStorageSession> BeginAsync(CancellationToken cancellationToken);

    /// <summary>
    /// <see cref="BeginAsync(CancellationToken)"/> for an operation that <see cref="WaitForEntriesAsync"/> gave a turn: its first
    /// entry locks wait for every entry's lock first (ADR 0022's <i>Many entries</i>). The session gives the turn back.
    /// </summary>
    ValueTask<IStorageSession> BeginAsync(EntriesTurn? turn, CancellationToken cancellationToken)
    {
        turn?.Dispose();
        return BeginAsync(cancellationToken);
    }

    /// <summary>
    /// After <see cref="IsEntriesBusy"/>: waits, without a connection and for at most <paramref name="wait"/>, until the
    /// operation may run again, in turn with the process's other operations that wait for every entry's lock. Null: run it
    /// again after a short pause (or, if <paramref name="wait"/> passed, give up).
    /// </summary>
    ValueTask<EntriesTurn?> WaitForEntriesAsync(Exception busy, TimeSpan wait, CancellationToken cancellationToken) => default;

    /// <summary>
    /// Opens a read-only transaction over one consistent snapshot (REPEATABLE READ), so a read made of several
    /// statements never mixes states from before and after a concurrent commit.
    /// </summary>
    ValueTask<IStorageSession> BeginReadAsync(CancellationToken cancellationToken);

    /// <summary>
    /// <see cref="BeginReadAsync"/> on the Query API's connections (their pool and <c>statement_timeout</c>), for reads
    /// the Query API makes through the content store (the preview overlay). <see cref="IsStatementTimeout"/> tells its
    /// timeouts apart.
    /// </summary>
    ValueTask<IStorageSession> BeginQueryReadAsync(CancellationToken cancellationToken) => BeginReadAsync(cancellationToken);

    /// <summary>Whether an exception is a statement cancelled by the Query API's <c>statement_timeout</c>.</summary>
    bool IsStatementTimeout(Exception exception) => false;

    /// <summary>The most connections this process opens beside what the server takes, read by <paramref name="session"/> (null where storage keeps no pools).</summary>
    ValueTask<ConnectionBudget?> GetConnectionBudgetAsync(IStorageSession session, CancellationToken cancellationToken) => ValueTask.FromResult<ConnectionBudget?>(null);

    /// <summary>
    /// What the provider has to say about the health of its own database, for <c>system.status</c> and <c>aronia doctor</c>:
    /// null where the operator watches the database server itself. A provider with a pool of connections reads with <paramref name="session"/>.
    /// </summary>
    ValueTask<StorageStatus?> GetStatusAsync(IStorageSession session, CancellationToken cancellationToken) => ValueTask.FromResult<StorageStatus?>(null);

    /// <summary>The read model for the Query API, read outside the executor.</summary>
    IQueryStore Query { get; }

    /// <summary>The event log as consumers read it.</summary>
    IEventLog EventLog { get; }

    /// <summary>
    /// Whether an exception is the database refusing the data itself (a constraint, a malformed value), which retrying
    /// can't fix, as opposed to a transient failure (a lost connection, a deadlock, a serialization failure, a timeout).
    /// </summary>
    bool IsDataError(Exception exception);

    /// <summary>Whether an exception is a deadlock, a serialization failure or a lock wait the database timed out, which running the transaction again can fix.</summary>
    bool IsTransient(Exception exception);

    /// <summary>
    /// Whether an exception is the database being out of reach: a connection refused or lost, or the server shutting
    /// down or not yet accepting connections. The request or transaction failed whole; the same call works once the
    /// database is back (surfaces answer <c>unavailable</c>/<c>databaseUnavailable</c>).
    /// </summary>
    bool IsUnavailable(Exception exception) => false;

    /// <summary>
    /// Whether an exception is the database having no room for another lock (Postgres' <c>max_locks_per_transaction</c>). The
    /// transaction failed whole; surfaces answer <c>unavailable</c>/<c>lockTableFull</c> (<see cref="Problems.Fail.LockTableFull"/>).
    /// </summary>
    bool IsOutOfLocks(Exception exception) => false;

    /// <summary>
    /// Whether an exception is a transaction given up because another one writes very many entries and holds every entry's
    /// lock (ADR 0022's <i>Many entries</i>). Nothing was written; the operation runs again once it can, without holding a
    /// connection meanwhile.
    /// </summary>
    bool IsEntriesBusy(Exception exception) => false;

    /// <summary>
    /// Whether the database gave up waiting for a lock outside the places that name what was held (<see cref="Problems.Fail.WriteBusy"/>):
    /// nothing was written, and running it again at once would only wait again.
    /// </summary>
    bool IsLockTimeout(Exception exception) => false;

    /// <summary>
    /// Whether a wait for something another transaction holds ran out: nothing was written, so a loop tries again later. What
    /// queues for every entry's lock asks <see cref="IsEntriesBusy"/> before this.
    /// </summary>
    bool IsBusy(Exception exception) => Problems.Fail.IsBusy(exception) || IsLockTimeout(exception) || IsEntriesBusy(exception);
}

/// <summary>One transaction. Disposing a session that wasn't committed rolls it back.</summary>
public interface IStorageSession : IAsyncDisposable
{
    IContentStore Content { get; }

    ISchemaStore Schema { get; }

    IEventStore Events { get; }

    /// <summary>Tokens, idempotency keys, confirm tokens and runs.</summary>
    IOperationStore Operations { get; }

    /// <summary>Blobs, the transform cache, jobs, webhooks and their deliveries, and retention.</summary>
    IPlatformStore Platform { get; }

    /// <summary>Users, OAuth clients' metadata, authorizations, codes and refresh tokens.</summary>
    IIdentityStore Identity { get; }

    /// <summary>The statistics module's totals: its tables are there only on a host with the module.</summary>
    IStatisticsStore Statistics { get; }

    /// <summary>The forms package's submissions: its tables are there only on a host with the package.</summary>
    IFormsStore Forms => throw new NotSupportedException("This storage session has no forms package.");

    /// <summary>What a stack's overlay is built from, read by this session: only <see cref="IStorage.BeginQueryReadAsync"/>'s has it.</summary>
    IStackReads StackReads => throw new NotSupportedException("Only a session of BeginQueryReadAsync reads preview stacks.");

    ValueTask CommitAsync(CancellationToken cancellationToken);

    ValueTask RollbackAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Limits how long any one statement of this transaction may run, server side (an event handler's timeout: a
    /// statement stuck in a lock wait or a sleep is cancelled by the database, not left holding the transaction).
    /// </summary>
    ValueTask LimitStatementsAsync(TimeSpan timeout, CancellationToken cancellationToken) => ValueTask.CompletedTask;

    /// <summary>
    /// Makes this session give up a wait for another writer after <paramref name="wait"/> (<see cref="StorageOptions.EntriesWait"/>
    /// when null), with <see cref="Problems.Fail.WriteBusy"/>: for an operation's session, whose caller is waiting. Postgres bounds
    /// every session's waits already, so there only a <paramref name="wait"/> of its own changes anything; on SQLite a loop's
    /// session waits as long as it takes.
    /// </summary>
    void LimitLockWaits(TimeSpan? wait = null)
    {
    }

    /// <summary>
    /// Ends the session's connection server side when it can't be rolled back (a statement still runs on it): the
    /// transaction and its locks go with it, and are gone when this returns. Disposing afterwards is still safe.
    /// </summary>
    ValueTask AbortAsync() => ValueTask.CompletedTask;
}

/// <summary>The stored sites (those the model no longer has too, without an <see cref="SiteRow.Ordinal"/>), locales and types whose pages sit in a site's tree.</summary>
public sealed record StoredSites(IReadOnlyList<SiteRow> Sites, IReadOnlyList<string> Locales, IReadOnlyList<string> TreeTypes);

public interface ISchemaStore
{
    /// <summary>Serialises schema changes across replicas for the rest of the transaction.</summary>
    /// <param name="waits">
    /// Called when another session has the lock, before waiting for it. The wait has no limit of its own: a plan takes as long as there is content
    /// to write.
    /// </param>
    ValueTask AcquireSchemaLockAsync(Action? waits, CancellationToken cancellationToken);

    ValueTask<SchemaRevisionRow?> GetLatestRevisionAsync(CancellationToken cancellationToken);

    ValueTask<bool> HasRevisionAsync(string hash, CancellationToken cancellationToken);

    /// <summary>The manifest hash and number of every applied revision, in order.</summary>
    ValueTask<IReadOnlyList<(string Hash, int Number)>> GetRevisionsAsync(CancellationToken cancellationToken);

    ValueTask InsertRevisionAsync(SchemaRevisionRow revision, CancellationToken cancellationToken);

    ValueTask UpsertSitesAsync(IReadOnlyList<SiteRow> sites, CancellationToken cancellationToken);

    /// <summary>
    /// Makes <c>tree_types</c> the content types whose pages sit in a site's tree, and writes the find keys of the entries of
    /// types that joined or left (their <c>tree_parent</c>).
    /// </summary>
    ValueTask SyncTreeTypesAsync(IReadOnlyList<string> types, CancellationToken cancellationToken);

    /// <summary>
    /// Adds locales the sites use to <c>locales</c>, each with the text-search configuration of its language when Postgres
    /// has one (<c>simple</c> otherwise). A locale already there keeps its configuration (an operator may have changed it).
    /// </summary>
    ValueTask UpsertLocalesAsync(IReadOnlyList<string> locales, CancellationToken cancellationToken);

    /// <summary>
    /// What <see cref="UpsertSitesAsync"/>, <see cref="UpsertLocalesAsync"/> and <see cref="SyncTreeTypesAsync"/> have stored, in one
    /// statement that only reads: whoever finds the model's there needn't write it again.
    /// </summary>
    ValueTask<StoredSites> GetStoredSitesAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Creates a field's index on the published documents: its value's (<c>btree</c> on site, locale and value, or
    /// <c>gin</c> on the value), or with <paramref name="sortKey"/> its sort key's in <c>sort_keys</c> (btree on site,
    /// locale, the key's bytes and the entry id).
    /// </summary>
    ValueTask CreateFieldIndexAsync(string name, string type, string field, string method, bool sortKey, CancellationToken cancellationToken);

    ValueTask DropFieldIndexAsync(string name, CancellationToken cancellationToken);

    /// <summary>The names of the field indexes schema plans created (<c>aronia_f_…</c> and <c>aronia_s_…</c>).</summary>
    ValueTask<IReadOnlyList<string>> GetFieldIndexesAsync(CancellationToken cancellationToken);

    /// <summary>Records a content migration as applied, with the migration changeset it wrote.</summary>
    ValueTask RecordContentMigrationAsync(string id, Guid changesetId, DateTimeOffset at, Operations.ActorRef by, CancellationToken cancellationToken);

    /// <summary>The changeset a content migration wrote, when it has been applied.</summary>
    ValueTask<Guid?> GetContentMigrationAsync(string id, CancellationToken cancellationToken);

    /// <summary>Records a person's approval of a schema plan (by its hash); a later approval of the same hash replaces it.</summary>
    ValueTask PutSchemaApprovalAsync(SchemaApprovalRow approval, CancellationToken cancellationToken);

    ValueTask<SchemaApprovalRow?> GetSchemaApprovalAsync(string planHash, CancellationToken cancellationToken);

    /// <summary>The approvals of plans from <paramref name="fromHash"/> (the applied manifest's hash, null before the first), newest first.</summary>
    ValueTask<IReadOnlyList<SchemaApprovalRow>> GetSchemaApprovalsFromAsync(string? fromHash, CancellationToken cancellationToken);

    /// <summary>Stores trusted GraphQL documents that aren't stored yet (content-addressed: a known id is left as it is); returns the ids it added.</summary>
    ValueTask<IReadOnlyList<string>> AddGraphQLDocumentsAsync(IReadOnlyList<GraphQLDocumentRow> documents, CancellationToken cancellationToken);

    /// <summary>The trusted GraphQL documents with these ids (those that exist).</summary>
    ValueTask<IReadOnlyList<GraphQLDocumentRow>> GetGraphQLDocumentsAsync(IReadOnlyCollection<string> ids, CancellationToken cancellationToken);

    /// <summary>Trusted GraphQL documents, newest first (then by id), after <paramref name="after"/>.</summary>
    ValueTask<IReadOnlyList<GraphQLDocumentRow>> ListGraphQLDocumentsAsync(int limit, (DateTimeOffset RegisteredAt, string Id)? after, CancellationToken cancellationToken);
}

public interface IContentStore
{
    /// <summary>The global publish lock (ADR 0019): every change to published state takes it before validating.</summary>
    ValueTask AcquirePublishLockAsync(CancellationToken cancellationToken);

    /// <summary>
    /// From here on, writes whose result isn't read are held back and sent together, in order, before the session's next
    /// read or other statement (of any store), at <see cref="FlushWritesAsync"/>, or at commit. What every statement
    /// sees is unchanged; only round trips are saved. The publishing pipeline defers its writes (docs/perf/v1.md). With
    /// <paramref name="defer"/> false it stops deferring without sending them yet (they go before the next statement).
    /// </summary>
    void DeferWrites(bool defer = true);

    /// <summary>Sends the writes held back and stops deferring.</summary>
    ValueTask FlushWritesAsync(CancellationToken cancellationToken);

    ValueTask<EntryRow?> GetEntryAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The rows of the entries that exist, in one query.</summary>
    ValueTask<IReadOnlyList<EntryRow>> GetEntriesAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);

    /// <summary>
    /// What loading an entry reads (its row, parts, drafts in every layer, published and last published versions,
    /// placement and open changes), for many entries in a fixed number of statements: the preview overlay loads its
    /// entries with it. Missing ids are left out. With <paramref name="onlyKeys"/>, <c>Data</c> has only the values under those top-level keys
    /// (<c>EntryLoader.SummaryInputsAsync</c>). With <paramref name="only"/>, the drafts are those of the layers one read looks at.
    /// </summary>
    ValueTask<IReadOnlyDictionary<Guid, EntryInputs>> GetEntryInputsAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken, IReadOnlyCollection<string>? onlyKeys = null,
        DraftsOf? only = null);

    /// <summary>
    /// How much stored JSON <see cref="GetEntryInputsAsync"/> reads of these entries for one layer (<see cref="DraftsOf"/>), in
    /// stored characters: the shared drafts and those of <paramref name="changeset"/>, with their bases and conflict markers, and
    /// each part's published version, or its last published one when it is not published now. One statement on each store.
    /// Missing ids are left out. With <paramref name="onlyKeys"/>, of the values only those under these top-level keys count, as that method reads them.
    /// </summary>
    ValueTask<IReadOnlyDictionary<Guid, long>> GetEntrySizesAsync(IReadOnlyCollection<Guid> ids, Guid? changeset, CancellationToken cancellationToken, IReadOnlyCollection<string>? onlyKeys = null);

    /// <summary>
    /// What publishing reads about the entries it writes (<see cref="PublishInputs"/>), in one round trip: checkpoints and
    /// layer publish numbers are the layer's (<paramref name="layer"/>, null for the shared drafts), placements those of
    /// the entries, of <paramref name="placements"/> and of every page above those by its parent, and the sibling keys <paramref name="siblings"/> ask about among the placements of
    /// entries other than <paramref name="ids"/>. The checkpoints are locked against versions.prune (FOR KEY SHARE), as
    /// <see cref="GetLatestCheckpointAsync"/> locks one.
    /// </summary>
    ValueTask<PublishInputs> GetPublishInputsAsync(IReadOnlyCollection<Guid> ids, Guid? layer, IReadOnlyCollection<Guid> placements,
        IReadOnlyCollection<Aronia.Content.SiblingProbe> siblings, CancellationToken cancellationToken);

    /// <summary>The canonical and fallback routes of many entries (full paths), each entry's ordered as <see cref="GetEntryRoutesAsync(Guid, CancellationToken)"/> orders them.</summary>
    ValueTask<ILookup<Guid, RouteRow>> GetEntryRoutesAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);

    /// <summary><see cref="FindRouteHoldersAsync(string, string, string, CancellationToken)"/> for many full paths at once, in the order given.</summary>
    ValueTask<IReadOnlyList<IReadOnlyList<RouteRow>>> FindRouteHoldersAsync(IReadOnlyList<(string SiteId, string Locale, string Path)> paths, CancellationToken cancellationToken);

    /// <summary>The reference-prefix anchors keyed by any of these entries, each entry's ordered as <see cref="GetAnchorsOfEntryAsync"/> orders them.</summary>
    ValueTask<ILookup<Guid, RouteRow>> GetAnchorsOfEntriesAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);

    /// <summary>Removes the redirects from route history at any of these paths (<see cref="DeleteHistoryRedirectsAsync(string, string, string, CancellationToken)"/> for many).</summary>
    ValueTask DeleteHistoryRedirectsAsync(IReadOnlyList<(string SiteId, string Locale, string Path)> paths, CancellationToken cancellationToken);

    /// <summary>
    /// Writes the publish's route-history redirects, one row per path, after every route and anchor is written: each is
    /// the page served there before the publish (canonical over fallback, then the oldest fallback entry), none where a
    /// canonical or fallback route is live at the path now (including below an anchor), and a row from an earlier prefix
    /// (<see cref="RouteHistoryRow.Replaces"/> false) only fills a path with no history redirect there and not covered by
    /// a prefix redirect. Manual redirects (<c>source_entry_id</c>) are never touched.
    /// </summary>
    ValueTask WriteHistoryRedirectsAsync(IReadOnlyList<RouteHistoryRow> redirects, CancellationToken cancellationToken);

    /// <summary>Writes a placement whose stored row the caller knows (<paramref name="stored"/>, null when it has none), so nothing is read first.</summary>
    ValueTask UpsertPlacementAsync(PlacementRow placement, PlacementRow? stored, CancellationToken cancellationToken);

    /// <summary>Counts an entry's revision up by one without reading it back (the caller knows the value it had).</summary>
    ValueTask BumpRevisionAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>
    /// Locks an entry for the rest of the transaction, then reads it. Every write to an entry's parts takes this lock,
    /// so writers of one entry are serialised. The lock assigns no transaction id, and it must be taken before the
    /// transaction's first write (taking it later throws): a transaction then gets its id after every writer of the
    /// entry it waited for, so consumers read the entry's events in write order (ADR 0022).
    /// </summary>
    ValueTask<EntryRow?> LockEntryAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>
    /// Takes <see cref="LockEntryAsync"/>'s lock on many entries in one statement, in the order given (callers sort
    /// the ids, so every caller locks in the same order). Like it, call it before the transaction's first write. Over a
    /// number of entries the provider decides, one lock that covers every entry stands for theirs.
    /// </summary>
    ValueTask LockEntriesAsync(IReadOnlyList<Guid> sortedIds, CancellationToken cancellationToken);

    /// <summary>
    /// Takes the placement lock of a parent's children in a site and layer (a changeset, or null for the shared draft):
    /// advisory, exclusive, held to the end of the transaction, re-entrant. Whoever chooses a sort key there (a create,
    /// a move, a restore) holds it from reading the siblings' keys to writing its own, so two never choose one key
    /// (ADR 0022's lock order: after the entry locks, before the first write unless <paramref name="beforeWrites"/> is
    /// false, as for a plan's later steps).
    /// </summary>
    ValueTask LockPlacementAsync(string siteId, Guid? layer, Guid? parentId, bool beforeWrites, CancellationToken cancellationToken);

    /// <summary>Issues the entry's next revision number.</summary>
    ValueTask<long> NextRevisionAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The entries with these ids that exist, deleted or not.</summary>
    ValueTask<IReadOnlyDictionary<Guid, EntryHead>> GetEntryHeadsAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);

    /// <summary>
    /// Each of these active entries that exists, with its type and the locale variants it has: a published variant, a
    /// shared draft, or a draft in <paramref name="layer"/> (shared drafts only when null). Deleted entries are left out.
    /// </summary>
    ValueTask<IReadOnlyDictionary<Guid, EntryVariantsRow>> GetEntryVariantsAsync(IReadOnlyCollection<Guid> ids, Guid? layer, CancellationToken cancellationToken);

    ValueTask InsertEntryAsync(EntryRow entry, CancellationToken cancellationToken);

    ValueTask SetLifecycleAsync(Guid id, string lifecycle, CancellationToken cancellationToken);

    /// <summary>Sets the time an entry that was never published records as its first publish's (<see cref="EntryRow.OriginalPublishedAt"/>).</summary>
    ValueTask SetOriginalPublishedAtAsync(Guid id, DateTimeOffset? at, CancellationToken cancellationToken);

    /// <summary>Sets the entry's own visibility as the shared draft has it (<see cref="EntryRow.Visibility"/>).</summary>
    ValueTask SetEntryVisibilityAsync(Guid id, string visibility, CancellationToken cancellationToken);

    /// <summary>
    /// Sets entries' effective visibility (<see cref="EntryRow.EffectiveVisibility"/>), and with it their published and
    /// search documents' <c>visibility</c>. A write whose result nothing reads.
    /// </summary>
    ValueTask SetEffectiveVisibilityAsync(IReadOnlyCollection<(Guid Entry, string Visibility)> entries, CancellationToken cancellationToken);

    /// <summary>
    /// The placed descendants of the given tree pages (not the pages themselves), parents before children: what their
    /// effective visibility is computed from (<see cref="VisibilityTreeRow"/>).
    /// </summary>
    ValueTask<IReadOnlyList<VisibilityTreeRow>> GetVisibilityTreeAsync(IReadOnlyCollection<Guid> roots, CancellationToken cancellationToken);

    /// <summary>The stored effective visibility of each entry that exists (<see cref="EntryRow.EffectiveVisibility"/>).</summary>
    ValueTask<IReadOnlyDictionary<Guid, string>> GetEffectiveVisibilitiesAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);

    /// <summary>
    /// These entries and their placed ancestors, with each one's stored type, own visibility (<see cref="EntryRow.Visibility"/>)
    /// and placement parent: what its effective visibility is computed from when a schema plan is judged as it will leave
    /// them (a plan may change a type's minimum or rename a visibility group).
    /// </summary>
    ValueTask<IReadOnlyList<(Guid Entry, string Type, string Visibility, Guid? ParentId)>> GetVisibilitySourcesAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);

    /// <summary>Sets (or clears, for a deleted keyed singleton) the key a singleton holds within its site.</summary>
    ValueTask SetSingletonKeyAsync(Guid id, string? key, CancellationToken cancellationToken);

    /// <summary>All of an entry's parts: the invariant part first, then its variants by locale.</summary>
    ValueTask<IReadOnlyList<PartRow>> GetPartsAsync(Guid entryId, CancellationToken cancellationToken);

    /// <summary>The parts of these entries that have an end time, read by entry id (one statement).</summary>
    ValueTask<IReadOnlyList<PartUntilRow>> GetPublishUntilAsync(IReadOnlyCollection<Guid> entryIds, CancellationToken cancellationToken);

    /// <summary>Every published part whose end time is due at <paramref name="now"/>, its retry wait run out, ordered by end time, entry and locale.</summary>
    ValueTask<IReadOnlyList<PartUntilRow>> GetDuePublishUntilAsync(DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Whether any published part is due to be taken down at its end time at <paramref name="now"/> (an unlocked check).</summary>
    ValueTask<bool> HasDuePublishUntilAsync(DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>All of an entry's shared drafts.</summary>
    ValueTask<IReadOnlyList<DraftRow>> GetSharedDraftsAsync(Guid entryId, CancellationToken cancellationToken);

    /// <summary>All of an entry's drafts: the shared ones and every changeset's.</summary>
    /// <param name="forUpdate">
    /// To write them back without the entry's lock (an entry made while a schema plan writes): one being written is waited for and read as
    /// it was left, and nobody writes them until the transaction ends.
    /// </param>
    ValueTask<IReadOnlyList<DraftRow>> GetDraftsAsync(Guid entryId, CancellationToken cancellationToken, bool forUpdate = false);

    /// <summary>
    /// The live edit leases on these entries (docs/spec/13-admin.md#field-claims), in every layer: unexpired at
    /// <paramref name="now"/>, on the shared draft or a changeset that can still be written to. One read for any number of entries.
    /// </summary>
    ValueTask<IReadOnlyList<LeaseRow>> GetLeasesAsync(IReadOnlyCollection<Guid> entryIds, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Whether any lease is unexpired at <paramref name="now"/> (a write checks leases only when one is: an index probe).</summary>
    ValueTask<bool> AnyLeaseAsync(DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Whether the changeset's layer has any lease unexpired at <paramref name="now"/>.</summary>
    ValueTask<bool> AnyLeaseInChangesetAsync(Guid changesetId, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Whether any version names the changeset: a draft discarded in it is kept as a checkpoint, which an actor of some sites reaches only while they see the changeset.</summary>
    ValueTask<bool> AnyVersionOfChangesetAsync(Guid changesetId, CancellationToken cancellationToken);

    /// <summary>
    /// Every lease row of an entry in a layer, expired or not, after serializing takes on that entry and layer for the
    /// rest of the transaction: leases with different keys (a whole-part lease and a field claim) can exclude each other,
    /// so the unique key alone is not enough to decide who wins.
    /// </summary>
    ValueTask<IReadOnlyList<LeaseRow>> LockLeasesAsync(Guid entryId, Guid? changesetId, CancellationToken cancellationToken);

    /// <summary>Inserts a lease row unless that part and field have one in the layer already (a concurrent take): false then.</summary>
    ValueTask<bool> InsertLeaseAsync(LeaseRow lease, CancellationToken cancellationToken);

    /// <summary>Replaces a lease row in a layer (its holder, session, takeover and times).</summary>
    ValueTask UpdateLeaseAsync(LeaseRow lease, CancellationToken cancellationToken);

    /// <summary>Removes a lease row of a part and field in a layer.</summary>
    ValueTask DeleteLeaseAsync(Guid entryId, string locale, Guid? changesetId, string field, CancellationToken cancellationToken);

    /// <summary>
    /// Records someone at an entry (a person's form or an agent's write), replacing their row's times.
    /// <paramref name="now"/> is the comparing time; returns true when the holder was new or had lapsed.
    /// </summary>
    ValueTask<bool> ReportPresenceAsync(PresenceRow presence, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Removes a holder's presence row; returns whether one was live at <paramref name="now"/>.</summary>
    ValueTask<bool> LeavePresenceAsync(Guid entryId, string locale, Guid? changesetId, string holder, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>
    /// Live presence rows at <paramref name="now"/> (not filtered by who may see them: the core does that), optionally
    /// for one entry and one changeset, in a stable order, skipping <paramref name="offset"/> and taking at most
    /// <paramref name="limit"/>.
    /// </summary>
    ValueTask<IReadOnlyList<PresenceRow>> GetPresenceAsync(DateTimeOffset now, Guid? entryId, Guid? changesetId, int offset, int limit, CancellationToken cancellationToken);

    /// <summary>The live leases and presence now, as keys only, for the live follower to notice what came or went.</summary>
    ValueTask<IReadOnlyList<LiveHold>> GetLiveHoldsAsync(DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>A page of comments after <paramref name="after"/>, an entry's together and oldest first.</summary>
    ValueTask<IReadOnlyList<CommentRow>> ListCommentsAsync(CommentFilter filter, CommentPosition? after, int limit, CancellationToken cancellationToken);

    ValueTask<int> CountCommentsAsync(CommentFilter filter, CancellationToken cancellationToken);

    /// <summary>The replies of these comments, each comment's oldest first.</summary>
    ValueTask<IReadOnlyList<CommentReplyRow>> GetCommentRepliesAsync(IReadOnlyCollection<Guid> commentIds, CancellationToken cancellationToken);

    /// <summary>How many characters the replies of each of these comments have in all. One without replies is left out.</summary>
    ValueTask<IReadOnlyDictionary<Guid, long>> GetCommentReplySizesAsync(IReadOnlyCollection<Guid> commentIds, CancellationToken cancellationToken);

    /// <summary>A comment, its row locked until the transaction ends with <paramref name="lockRow"/>. A comment's lock comes after every other.</summary>
    ValueTask<CommentRow?> GetCommentAsync(Guid id, bool lockRow, CancellationToken cancellationToken);

    /// <summary>Counts an entry's open comments, after whoever else is adding to them (before any lock on a comment).</summary>
    ValueTask<int> CountOpenCommentsForUpdateAsync(Guid entryId, CancellationToken cancellationToken);

    /// <summary>Adds a comment. Not found when its entry was purged meanwhile.</summary>
    ValueTask InsertCommentAsync(CommentRow comment, CancellationToken cancellationToken);

    /// <summary>Writes what can change of a comment: where it is fixed, and who resolved it.</summary>
    ValueTask UpdateCommentAsync(CommentRow comment, CancellationToken cancellationToken);

    /// <summary>Removes a comment and its replies.</summary>
    ValueTask DeleteCommentAsync(Guid id, CancellationToken cancellationToken);

    ValueTask InsertCommentReplyAsync(CommentReplyRow reply, CancellationToken cancellationToken);

    ValueTask DeleteCommentReplyAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Resolves the open comments fixed in a changeset, which keep naming it, and returns them.</summary>
    ValueTask<IReadOnlyList<CommentChange>> ResolveCommentsFixedInAsync(Guid changesetId, Operations.ActorRef by, DateTimeOffset at, CancellationToken cancellationToken);

    /// <summary>Takes the changeset away from the open comments fixed in it, and returns them.</summary>
    ValueTask<IReadOnlyList<CommentChange>> ReleaseCommentsFixedInAsync(Guid changesetId, CancellationToken cancellationToken);

    /// <summary>Every draft in a changeset, by entry and locale. <c>Data</c> has only the fields it changes (<c>ChangedFields</c>).</summary>
    ValueTask<IReadOnlyList<DraftRow>> GetChangesetDraftsAsync(Guid changesetId, CancellationToken cancellationToken);

    /// <summary>The entry and locale of each draft in a changeset for these entries only, without its data.</summary>
    ValueTask<IReadOnlyList<(Guid EntryId, string Locale)>> GetChangesetDraftPartsAsync(Guid changesetId, IReadOnlyCollection<Guid> entryIds, CancellationToken cancellationToken);

    ValueTask<IReadOnlyList<VersionRow>> GetVersionsAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);

    /// <summary>
    /// The last published version of each of an entry's parts in <paramref name="locales"/>, whether or not it is still
    /// published: what the drafts of an unpublished part are based on.
    /// </summary>
    /// <summary>The part's newest published version created at or before <paramref name="at"/>, if any.</summary>
    ValueTask<VersionRow?> GetVersionAsOfAsync(Guid entryId, string locale, DateTimeOffset at, CancellationToken cancellationToken);

    ValueTask<IReadOnlyList<VersionRow>> GetLastVersionsAsync(Guid entryId, IReadOnlyCollection<string> locales, CancellationToken cancellationToken);

    ValueTask InsertPartAsync(PartRow part, CancellationToken cancellationToken);

    ValueTask UpdatePartAsync(PartRow part, CancellationToken cancellationToken);

    /// <summary>Inserts or replaces a draft: the shared draft when its changeset is null, otherwise that changeset's.</summary>
    ValueTask SaveDraftAsync(DraftRow draft, CancellationToken cancellationToken);

    /// <summary>
    /// Records what the layer's drafts written at <paramref name="revision"/> stand beside (<see cref="DraftRow.Beside"/>), as the entry's
    /// parts are now. <see cref="SaveDraftAsync"/> leaves it unknown: a write of several parts is whole only after its last one.
    /// </summary>
    ValueTask RecordBesideAsync(Guid entryId, Guid? changesetId, long revision, CancellationToken cancellationToken);

    /// <summary>The checkpoints that hold an entry's drafts as they were at these revisions, newest first, without their values.</summary>
    ValueTask<IReadOnlyList<VersionRow>> GetCheckpointsOfDraftsAsync(Guid entryId, IReadOnlyCollection<long> revisions, CancellationToken cancellationToken);

    /// <summary>Removes a draft (the shared draft when <paramref name="changesetId"/> is null) and its rows in the reference index.</summary>
    ValueTask DeleteDraftAsync(Guid entryId, string locale, Guid? changesetId, CancellationToken cancellationToken);

    ValueTask InsertVersionAsync(VersionRow version, CancellationToken cancellationToken);

    /// <summary>The highest version number a part has used (0 when it has none), so numbers never repeat after an unpublish.</summary>
    ValueTask<int> GetLastVersionNumberAsync(Guid entryId, string locale, CancellationToken cancellationToken);

    /// <summary>
    /// An entry's versions (published and checkpoints), newest first (by creation time, then number and id), optionally of one part
    /// (<paramref name="locale"/>, the empty string for the invariant part), one kind, or one draft layer's checkpoints
    /// (<paramref name="layer"/>: <see cref="Guid.Empty"/> for the shared draft's). <paramref name="after"/> is the last
    /// row of the previous page. The rows carry no <see cref="VersionRow.Data"/> (an empty object): read one version for it.
    /// </summary>
    ValueTask<IReadOnlyList<VersionRow>> ListVersionsAsync(Guid entryId, string? locale, string? kind, Guid? layer, (DateTimeOffset CreatedAt, int Number, Guid Id)? after, int limit,
        CancellationToken cancellationToken, ChangesetAudience? audience = null);

    /// <summary>
    /// A draft layer's newest checkpoint of a part (the shared draft's when <paramref name="changesetId"/> is null), if any,
    /// locked against removal until the transaction ends (a publish names it as a parent).
    /// </summary>
    ValueTask<VersionRow?> GetLatestCheckpointAsync(Guid entryId, string locale, Guid? changesetId, CancellationToken cancellationToken);

    /// <summary>
    /// The number of the newest version a draft layer published of a part (the shared draft's when
    /// <paramref name="changesetId"/> is null), or 0: the layer's checkpoints above it were made since its last publish.
    /// </summary>
    ValueTask<int> GetLastLayerPublishNumberAsync(Guid entryId, string locale, Guid? changesetId, CancellationToken cancellationToken);

    /// <summary>
    /// The first half of <c>versions.prune</c>: locks (<c>FOR UPDATE SKIP LOCKED</c>, so a publish naming one as its parent
    /// is skipped) up to <paramref name="limit"/> checkpoints created before <paramref name="before"/> that look prunable,
    /// and returns their ids. <see cref="DeleteCheckpointsAsync"/> removes them in the same transaction.
    /// </summary>
    ValueTask<IReadOnlyList<Guid>> LockPrunableCheckpointsAsync(DateTimeOffset before, int limit, CancellationToken cancellationToken);

    /// <summary>
    /// The second half of <c>versions.prune</c>: removes the locked checkpoints that are still prunable, read again on a fresh
    /// snapshot (a publish that committed after the candidates were read and named one as its parent keeps it). Kept are a
    /// checkpoint a published version names as a parent, a part's newest version (so numbers never repeat), and a draft
    /// layer's newest checkpoint while that layer still has a draft of the part. Returns how many it removed.
    /// </summary>
    ValueTask<int> DeleteCheckpointsAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);

    /// <summary>The placements of the entries that have one.</summary>
    ValueTask<IReadOnlyList<PlacementRow>> GetPlacementsAsync(IReadOnlyCollection<Guid> entryIds, CancellationToken cancellationToken);

    ValueTask<PlacementRow?> GetPlacementAsync(Guid entryId, CancellationToken cancellationToken);

    /// <summary>A parent's published children (or the site's root pages), in sort order.</summary>
    ValueTask<IReadOnlyList<PlacementRow>> GetChildPlacementsAsync(string siteId, Guid? parentId, CancellationToken cancellationToken);

    /// <summary>Writes a placement; when its materialised path changes, its subtree's paths move with it.</summary>
    ValueTask UpsertPlacementAsync(PlacementRow placement, CancellationToken cancellationToken);

    ValueTask DeletePlacementAsync(Guid entryId, CancellationToken cancellationToken);

    /// <summary>
    /// Deletes all content in the session's transaction (<c>system.reset</c>, development and test environments): entries
    /// and everything of theirs, changesets, routes, documents, the event log and consumers' cursors, runs and content
    /// migrations. The schema, sites, users and tokens stay. Returns how many entries there were.
    /// </summary>
    ValueTask<long> ResetContentAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Whether the database has any entry, including deleted entries, drafts, entries in a changeset and entries of any
    /// site, in one <c>EXISTS</c> query: what <c>system.hasEntries</c> and the seed's empty check read.
    /// </summary>
    ValueTask<bool> HasEntriesAsync(CancellationToken cancellationToken);

    /// <summary>
    /// What a reset would delete: how many entries there are, the event log's last position (0 when empty) and how many
    /// events it holds, so a confirm token can bind to them (the count moves with every write, even one that commits
    /// after a later position). A dry run reads without locks; with <paramref name="lockForReset"/> the content and the
    /// event log are locked first, so nothing can be written between the confirmed state and the reset.
    /// </summary>
    ValueTask<(long Entries, long LastEvent, long Events)> GetResetStateAsync(bool lockForReset, CancellationToken cancellationToken);

    /// <summary>
    /// A page of entries for <c>entries.find</c>, in one statement: filtered and sorted as <paramref name="query"/> says
    /// (docs/spec/06-api.md), after its position, each with its last edit and the earliest scheduled publish that changes
    /// it. Entries created in a changeset are visible only in that changeset.
    /// </summary>
    ValueTask<IReadOnlyList<EntryFindRow>> FindEntriesAsync(EntryFindQuery query, CancellationToken cancellationToken);

    /// <summary>
    /// sites.tree's sibling ranges (docs/spec/06-api.md#searching-entries-and-the-authoring-tree): a site's pages under <paramref name="parentId"/> (null:
    /// the top of the site) as the shared drafts have them, after <paramref name="after"/>, at most <paramref name="limit"/>
    /// of each kind: placed pages by sort key (placements_children) and pages without a placement by their draft key
    /// (entry_find_keys_tree), both group 0 and ordered together by key, then id; then pages without a placement or a
    /// draft key, by id (group 2); leaving out <paramref name="excluded"/> (pages a changeset moves or creates).
    /// <see cref="TreeChildPage.Complete"/> says no range was cut at the limit.
    /// </summary>
    ValueTask<TreeChildPage> GetTreeChildrenAsync(string siteId, Guid? parentId, TreeChildRow? after, IReadOnlyCollection<Guid> excluded, int limit,
        CancellationToken cancellationToken);

    /// <summary>
    /// How many pages <see cref="GetTreeChildrenAsync"/> lists under <paramref name="parentId"/> in all, counted over its
    /// index ranges, each to at most <paramref name="limit"/>: a count of at least the limit says no more than that.
    /// </summary>
    ValueTask<int> CountTreeChildrenAsync(string siteId, Guid? parentId, IReadOnlyCollection<Guid> excluded, int limit, CancellationToken cancellationToken);

    /// <summary>
    /// The shared draft's pages without a placement under <paramref name="parentId"/> that have a draft key (their drafted
    /// places), with it, in key order (the transaction's own writes included).
    /// </summary>
    ValueTask<IReadOnlyList<PlacementRow>> GetDraftChildrenAsync(string siteId, Guid? parentId, CancellationToken cancellationToken);

    /// <summary>
    /// How many of each parent's children are unplaced in the shared draft (their drafted places name it, live entries
    /// only); parents without any are left out. For entries.find's deleted pages.
    /// </summary>
    ValueTask<IReadOnlyDictionary<Guid, int>> CountDraftChildrenAsync(IReadOnlyList<Guid> parentIds, CancellationToken cancellationToken);

    /// <summary>The greatest sort key under a parent in the shared draft: placed pages' and unplaced pages' draft keys (null without children).</summary>
    ValueTask<string?> GetLastChildKeyAsync(string siteId, Guid? parentId, CancellationToken cancellationToken);

    /// <summary>The greatest sort key a changeset's creates and moves put a page at under a parent (null without any), leaving out one entry's.</summary>
    ValueTask<string?> GetLastChangedChildKeyAsync(Guid changesetId, Guid? parentId, Guid excluding, CancellationToken cancellationToken);

    /// <summary>
    /// entries.search's page (docs/spec/06-api.md#searching-entries-and-the-authoring-tree): entries whose documents in the layer match the text,
    /// best rank first (one row per entry, at its best document), then id. A layer's drafted documents are matched
    /// through their draft search documents, the rest through the published ones; each side ranks at most its newest
    /// <c>MaxCandidates</c> matches per locale.
    /// </summary>
    ValueTask<IReadOnlyList<EntrySearchRow>> SearchEntriesAsync(EntrySearchQuery query, CancellationToken cancellationToken);

    /// <summary>
    /// An entry's events, newest first (events_entry), before <paramref name="before"/> (a position), at most
    /// <paramref name="limit"/>: with <paramref name="all"/> every one, else entry and changeset events and the
    /// <paramref name="actorId"/>'s own.
    /// </summary>
    ValueTask<IReadOnlyList<EntryEventRow>> ListEntryEventsAsync(Guid entryId, long? before, int limit, bool all, string actorId, CancellationToken cancellationToken,
        ChangesetAudience? audience = null);

    /// <summary>
    /// The event log, newest first (<c>position</c> descending), before <paramref name="before"/> (a position), at most
    /// <paramref name="limit"/> rows, matching <paramref name="filter"/>; for a reader limited to some sites, only events
    /// of changesets they see and of entries of sites they read (filtered before the limit).
    /// </summary>
    ValueTask<IReadOnlyList<EventListRow>> ListEventsAsync(EventListFilter filter, long? before, int limit, CancellationToken cancellationToken);

    /// <summary>Whether a path in a site and locale is a canonical route, published or drafted in the shared drafts or the layer.</summary>
    ValueTask<bool> IsRouteTakenAsync(string siteId, string locale, string path, Guid? layer, CancellationToken cancellationToken);

    /// <summary>Which of <paramref name="ids"/> have a child in the site as the shared drafts have it (one probe each), not counting <paramref name="excluded"/>.</summary>
    ValueTask<IReadOnlySet<Guid>> GetTreeParentsAsync(string siteId, IReadOnlyCollection<Guid> ids, IReadOnlyCollection<Guid> excluded, CancellationToken cancellationToken);

    /// <summary>The canonical routes of several entries (every site and locale), in one read.</summary>
    ValueTask<IReadOnlyList<RouteRow>> GetCanonicalRoutesAsync(IReadOnlyCollection<Guid> entryIds, CancellationToken cancellationToken);

    /// <summary>The ids of a tree page's published descendants (its subtree, without it), in id order.</summary>
    ValueTask<IReadOnlyList<Guid>> GetSubtreeAsync(Guid entryId, CancellationToken cancellationToken);

    /// <summary><see cref="GetSubtreeAsync"/> of several pages, by page, in one round trip.</summary>
    ValueTask<ILookup<Guid, Guid>> GetSubtreesAsync(IReadOnlyList<Guid> entryIds, CancellationToken cancellationToken);

    /// <summary>
    /// How many levels below the root a tree page is, as a changeset leaves the tree (its moves, then its creates, over the published
    /// places and the drafted ones), or as the shared draft has it. 0 for a root; a loop of parents counts each page once.
    /// </summary>
    ValueTask<int> GetTreeDepthAsync(Guid entryId, Guid? changesetId, CancellationToken cancellationToken);

    /// <summary>Whether a tree page has pages more than <paramref name="levels"/> levels below it, in the tree <see cref="GetTreeDepthAsync"/> reads.</summary>
    ValueTask<bool> IsTreeDeeperAsync(string siteId, Guid entryId, Guid? changesetId, int levels, CancellationToken cancellationToken);

    /// <summary>A tree page's drafted place in the shared draft (draft_places), or null when it has none (it is placed).</summary>
    ValueTask<DraftPlaceRow?> GetDraftPlaceAsync(Guid entryId, CancellationToken cancellationToken);

    /// <summary>
    /// Sets a tree page's drafted place in the shared draft: its parent and sort key while it has no placement (a null key
    /// keeps the stored one). Whoever chooses the key holds the placement lock under the parent (<see cref="LockPlacementAsync"/>).
    /// </summary>
    ValueTask SetDraftPlaceAsync(Guid entryId, Guid? parentId, string? sortKey, CancellationToken cancellationToken);

    /// <summary>Removes a tree page's drafted place: publishing placed it.</summary>
    ValueTask DeleteDraftPlaceAsync(Guid entryId, CancellationToken cancellationToken);

    /// <summary>Removes a redirect from route history at a path (a page now holds it).</summary>
    ValueTask DeleteHistoryRedirectsAsync(string siteId, string locale, string path, CancellationToken cancellationToken);

    /// <summary>The published tree children of a page that have a route in a locale.</summary>
    ValueTask<IReadOnlyList<Guid>> GetRoutedChildrenAsync(Guid entryId, string siteId, string locale, CancellationToken cancellationToken);

    /// <summary>The published tree children of many pages that have a route in a locale, by parent (one statement).</summary>
    ValueTask<ILookup<Guid, Guid>> GetRoutedChildrenAsync(IReadOnlyCollection<Guid> entryIds, string siteId, string locale, CancellationToken cancellationToken);

    // Routes, read with full paths

    /// <summary>An entry's canonical route in a site and locale.</summary>
    ValueTask<RouteRow?> GetCanonicalRouteAsync(string siteId, string locale, Guid entryId, CancellationToken cancellationToken);

    /// <summary>A stored canonical route with its entry's end times from the same statement.</summary>
    ValueTask<RouteRow?> GetCanonicalRouteWithUntilAsync(string siteId, string locale, Guid entryId, CancellationToken cancellationToken);

    /// <summary>An entry's canonical routes in every site and locale.</summary>
    ValueTask<IReadOnlyList<RouteRow>> GetCanonicalRoutesAsync(Guid entryId, CancellationToken cancellationToken);

    /// <summary>An entry's canonical and fallback routes.</summary>
    ValueTask<IReadOnlyList<RouteRow>> GetEntryRoutesAsync(Guid entryId, CancellationToken cancellationToken);

    /// <summary>
    /// A site's redirects from route history that haven't expired, exact and prefix (<see cref="RouteRow.AnchorPath"/> is where a prefix that
    /// follows an anchor leads now), by locale, path and id, after <paramref name="after"/>. Reads an index range: what <paramref name="limit"/> asks for, and the manual
    /// redirects between them.
    /// </summary>
    ValueTask<IReadOnlyList<RouteRow>> GetHistoryRedirectsAsync(string siteId, HistoryRedirectPosition? after, int limit, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>An entry's route history: the redirects its old paths left (full paths), newest first (by when the path stopped being the entry's, then by id).</summary>
    ValueTask<IReadOnlyList<RouteRow>> GetRouteHistoryAsync(Guid entryId, CancellationToken cancellationToken);

    /// <summary>
    /// The entries' publication events (<c>entry.published</c>, <c>entry.unpublished</c>, <c>entry.deleted</c>, <c>entry.restored</c>) in log
    /// order (events_entry): what was live when, without a tie between two publishes at the same instant (M24-B).
    /// </summary>
    ValueTask<IReadOnlyList<PublicationEventRow>> GetPublicationEventsAsync(IReadOnlyCollection<Guid> entryIds, CancellationToken cancellationToken);

    /// <summary>
    /// Writes a version overlay (M24-B, ADR 0037): its row, then its documents and routes in place of any it had. Its row is written
    /// first, so a second build of the same overlay waits for the first to commit and then replaces what it wrote.
    /// </summary>
    ValueTask SaveVersionOverlayAsync(VersionOverlayRow overlay, IReadOnlyList<StoredOverlayDocument> documents, IReadOnlyList<Query.OverlayRoute> routes,
        CancellationToken cancellationToken);

    /// <summary>A version overlay's row, if it is stored.</summary>
    ValueTask<VersionOverlayRow?> GetVersionOverlayAsync(Guid layerId, CancellationToken cancellationToken);

    /// <summary>
    /// Removes the version overlays no preview token needs (ADR 0037): one built for a schema hash other than <paramref name="appliedHash"/>
    /// that no live preview token names, and one no token was made for since <paramref name="usedBefore"/>. Returns how many it removed.
    /// </summary>
    ValueTask<int> PruneVersionOverlaysAsync(string appliedHash, DateTimeOffset usedBefore, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>The canonical routes at a full path: a full-path route, or one below an anchor whose path prefixes it.</summary>
    ValueTask<IReadOnlyList<RouteRow>> FindRouteHoldersAsync(string siteId, string locale, string path, CancellationToken cancellationToken);

    /// <summary>Removes an entry's route of a kind (<c>canonical</c> or <c>fallback</c>) in a site and locale.</summary>
    ValueTask DeleteEntryRouteAsync(string siteId, string locale, Guid entryId, string kind, CancellationToken cancellationToken);

    /// <summary>
    /// Inserts an entry's canonical or fallback route. An anchored one is stored below its anchor (a reference prefix's
    /// anchor row is created with its first route); a canonical one supersedes a redirect from history at its path.
    /// </summary>
    ValueTask InsertEntryRouteAsync(RouteRow route, CancellationToken cancellationToken);

    /// <summary>Inserts a redirect or prefix redirect; one from history replaces any other from history at its path.</summary>
    ValueTask InsertRedirectAsync(RouteRow redirect, CancellationToken cancellationToken);

    /// <summary>The prefix redirects that follow these anchors: each anchor's earlier paths, and when it left them.</summary>
    ValueTask<IReadOnlyList<AnchorPrefixRedirect>> GetPrefixRedirectsAsync(IReadOnlyCollection<Guid> anchorIds, CancellationToken cancellationToken);

    /// <summary>
    /// The URLs that only the prefix redirects from route history at <paramref name="paths"/> know: for each page still below an anchor (other than
    /// <paramref name="exceptAnchors"/>) that left one of the paths while the page was there, a redirect to the page from its URL then
    /// (<see cref="RouteRow.AnchorPath"/> is the path left and <see cref="RouteRow.LeftKind"/> the kind of route it was), dated and ending as the prefix redirect is.
    /// </summary>
    ValueTask<IReadOnlyList<RouteRow>> GetPathsBehindPrefixRedirectsAsync(string siteId, string locale, IReadOnlyCollection<string> paths, IReadOnlyCollection<Guid> exceptAnchors, DateTimeOffset now,
        CancellationToken cancellationToken);

    /// <summary>Removes the prefix redirects that follow an anchor from these of its earlier paths.</summary>
    ValueTask DeletePrefixRedirectsAsync(Guid anchorId, IReadOnlyCollection<string> paths, CancellationToken cancellationToken);

    /// <summary>
    /// For each move in turn, moves the full-path routes of the tree page's descendants from below
    /// <see cref="SubtreeMove.OldPath"/> to below <see cref="SubtreeMove.NewPath"/> and rewrites their published documents'
    /// <c>sys.url</c>. Descendants in the subtree of an entry in <see cref="SubtreeMove.Excluding"/> are left alone (another
    /// entry's own move in the same publish decides them). A move sees what those before it did. Returns each move's routes:
    /// its entry, old path and kind. Route history is decided by the publish's single history write, not here. One round
    /// trip for all of them.
    /// </summary>
    ValueTask<IReadOnlyList<IReadOnlyList<MovedRoute>>> MoveDescendantRoutesAsync(IReadOnlyList<SubtreeMove> moves, CancellationToken cancellationToken);

    /// <summary>
    /// Removes the redirects from history at the full paths these entries' canonical routes have now (a subtree moved onto
    /// them). Run after every route of a publish is written: a page that leaves such a path keeps it as a redirect.
    /// </summary>
    ValueTask DeleteSupersededRedirectsAsync(string siteId, string locale, IReadOnlyCollection<Guid> entryIds, CancellationToken cancellationToken);

    /// <summary>
    /// The same for every canonical route below an anchor that moved to <paramref name="anchor"/>'s path: run after every route
    /// of the publish is written.
    /// </summary>
    ValueTask DeleteSupersededRedirectsBelowAsync(RouteRow anchor, CancellationToken cancellationToken);

    /// <summary>The full-path canonical routes of a tree page's published descendants in a site and locale.</summary>
    ValueTask<IReadOnlyList<RouteRow>> GetDescendantRoutesAsync(Guid entryId, string siteId, string locale, CancellationToken cancellationToken);

    /// <summary>A site's anchors: mount rows and reference-prefix anchor rows.</summary>
    ValueTask<IReadOnlyList<RouteRow>> GetAnchorsAsync(string siteId, CancellationToken cancellationToken);

    /// <summary>The reference-prefix anchors keyed by an entry (a category whose slug prefixes routes).</summary>
    ValueTask<IReadOnlyList<RouteRow>> GetAnchorsOfEntryAsync(Guid entryId, CancellationToken cancellationToken);

    /// <summary>
    /// Writes an anchor (a mount or a reference prefix) in place: when its path changes, one prefix redirect from the old
    /// path follows it. The prefix redirects from history at the path it leaves and the one it takes are removed, except those that
    /// follow <paramref name="along"/>: the anchors that the same publish leaves at the same path. Returns the path it had (null when new).
    /// </summary>
    ValueTask<string?> SetAnchorAsync(RouteRow anchor, IReadOnlyCollection<Guid> along, DateTimeOffset redirectExpiry, CancellationToken cancellationToken);

    /// <summary>
    /// Removes an anchor when no route is stored below it; false when one is. Its prefix redirects become fixed ones to its last
    /// path, but for those from a path that another anchor left along with it, whose own prefix redirect answers there.
    /// </summary>
    ValueTask<bool> DeleteAnchorIfUnusedAsync(string siteId, string locale, string kind, string key, Guid? anchorEntry, CancellationToken cancellationToken);

    /// <summary>Entries with a canonical route below an anchor (up to <paramref name="limit"/>).</summary>
    ValueTask<IReadOnlyList<Guid>> GetAnchoredEntriesAsync(string siteId, string locale, string key, Guid? anchorEntry, int limit, CancellationToken cancellationToken);

    /// <summary>Whether an entry not among <paramref name="except"/> has a route (canonical or fallback) stored below a reference prefix.</summary>
    ValueTask<bool> HasAnchoredRoutesAsync(string siteId, string locale, string key, Guid anchorEntry, IReadOnlyCollection<Guid> except, CancellationToken cancellationToken);

    /// <summary>The anchor rows of a key at a path in a site and locale.</summary>
    ValueTask<IReadOnlyList<RouteRow>> FindAnchorsAtAsync(string siteId, string locale, string key, string path, CancellationToken cancellationToken);

    /// <summary>The entries below an anchor row whose stored rest is one of <paramref name="rests"/>.</summary>
    ValueTask<IReadOnlyList<(Guid Entry, string Remainder)>> FindAnchoredAtAsync(Guid anchorRouteId, IReadOnlyCollection<string> rests, CancellationToken cancellationToken);

    /// <summary>A few of the entries below an anchor row, or of those whose stored rest starts with one of the segments (in any letter case).</summary>
    ValueTask<IReadOnlyList<(Guid Entry, string Remainder)>> FindAnchoredUnderAsync(Guid anchorRouteId, IReadOnlyCollection<string>? segments, CancellationToken cancellationToken);

    /// <summary>An entry below an anchor row whose stored rest has more than <paramref name="bytes"/> bytes in UTF-8, not one of <paramref name="except"/>; null without one.</summary>
    ValueTask<Guid?> FindLongAnchoredAsync(Guid anchorRouteId, int bytes, IReadOnlyCollection<Guid> except, CancellationToken cancellationToken);

    /// <summary>The published pages of a site's locale whose full path has one of the first segments, in path order.</summary>
    ValueTask<IReadOnlyList<(Guid Entry, string Path)>> FindPagesUnderAsync(string siteId, string locale, IReadOnlyCollection<string> segments, int limit, CancellationToken cancellationToken);

    /// <summary>
    /// Published manual redirects of a type in <paramref name="sites"/> whose <c>from</c> holds a query or a fragment, up to
    /// <paramref name="limit"/>: each entry, its site and its <c>from</c> as published, by site and entry id. Sites outside the
    /// list are left out before the limit applies. Deleted entries have no published documents, so the query doesn't join entries.
    /// </summary>
    ValueTask<IReadOnlyList<(Guid Entry, string Site, string From)>> FindRedirectsWithQueryOrFragmentAsync(string type, IReadOnlyCollection<string> sites, int limit,
        CancellationToken cancellationToken);

    /// <summary>
    /// For each move, the stored descendants of a tree page whose path changes from <see cref="SubtreeMove.OldPath"/> to
    /// <see cref="SubtreeMove.NewPath"/>, each with its new full path and the entry outside the subtree whose full-path
    /// canonical route holds it (one query per subtree, all in one round trip). <see cref="SubtreeMove.Excluding"/> isn't read.
    /// </summary>
    ValueTask<IReadOnlyList<IReadOnlyList<MovedDescendant>>> GetMovedDescendantsAsync(IReadOnlyList<SubtreeMove> moves, CancellationToken cancellationToken);

    /// <summary>
    /// Full-path canonical routes that the routes below an anchor would collide with if the anchor moved to
    /// <paramref name="newPath"/>, up to <paramref name="limit"/>. With <paramref name="below"/> (<c>2027/</c>; else empty) only the routes
    /// whose rest begins with it count, and what comes after it is what would be at <paramref name="newPath"/>.
    /// </summary>
    ValueTask<IReadOnlyList<(Guid TreeEntry, Guid AnchoredEntry, string Path)>> FindAnchorCollisionsAsync(string siteId, string locale, string key, Guid? anchorEntry,
        string newPath, string below, int limit, CancellationToken cancellationToken);

    /// <summary>The anchor rows at, above or below any of these paths, each once.</summary>
    ValueTask<IReadOnlyList<RouteRow>> FindAnchorsNearAsync(IReadOnlyCollection<(string SiteId, string Locale, string Path)> places, CancellationToken cancellationToken);

    /// <summary>
    /// The canonical routes that would have one URL if each pair's lower anchor were <see cref="AnchorPair.Below"/> its upper
    /// one, wherever they are stored: up to <paramref name="limit"/>, by pair and then path. The path is the rest below the lower
    /// anchor. A pair costs what the anchor with fewer routes there has, not the other.
    /// </summary>
    ValueTask<IReadOnlyList<(int Pair, Guid UpperEntry, Guid LowerEntry, string Path)>> FindSharedPathsAsync(IReadOnlyList<AnchorPair> pairs, int limit, CancellationToken cancellationToken);

    /// <summary>Replaces the redirect routes a manual redirect entry declares.</summary>
    ValueTask ReplaceSourceRoutesAsync(Guid sourceEntryId, IReadOnlyList<RouteRow> rows, CancellationToken cancellationToken);

    /// <summary>A site's manual redirect routes.</summary>
    ValueTask<IReadOnlyList<RouteRow>> GetManualRedirectsAsync(string siteId, CancellationToken cancellationToken);

    /// <summary>The singleton of a type in a site with a key (empty for a plain singleton), if one exists.</summary>
    ValueTask<Guid?> FindSingletonAsync(string type, string? siteId, string key, CancellationToken cancellationToken);

    ValueTask UpsertPublishedDocumentAsync(PublishedDocumentRow document, CancellationToken cancellationToken);

    /// <summary>
    /// The marker saying which rules the stored document sort keys were made with (<see cref="Content.DocumentSortKeys"/>),
    /// or null when no rebuild has recorded one. Read alone (a site-only host waits for it).
    /// </summary>
    ValueTask<string?> GetSortKeysMarkerAsync(CancellationToken cancellationToken);

    /// <summary>
    /// When the stored marker isn't <paramref name="marker"/>, recomputes every document's sort keys in every layer from
    /// its title, its sortable text fields (by <paramref name="schema"/>) and its locale, refreshes
    /// <c>entry_find_keys</c>, and records the marker in the same transaction. Hosts starting at once take turns: the
    /// next finds the marker and leaves the database as it is. Startup calls this; an interrupted transaction leaves
    /// the old marker.
    /// </summary>
    ValueTask RebuildSortKeysAsync(string marker, ContentSchema schema, CancellationToken cancellationToken);

    /// <summary>
    /// Recomputes the stored sort keys of every document row of a type (or every type, when null) from its stored
    /// fields under <paramref name="schema"/>, in batches: schema plans call this when a sortable text field is added,
    /// removed or renamed, and the startup rebuild uses it for every type.
    /// </summary>
    ValueTask RefreshSortKeysAsync(ContentSchema schema, string? type, CancellationToken cancellationToken);

    /// <summary>Records which rules the stored sort keys were made with, in the caller's transaction.</summary>
    ValueTask SetSortKeysMarkerAsync(string marker, CancellationToken cancellationToken);

    /// <summary>Removes an entry's published documents except those in <paramref name="keep"/>.</summary>
    ValueTask DeletePublishedDocumentsAsync(Guid entryId, IReadOnlyCollection<DocumentKey> keep, CancellationToken cancellationToken);

    /// <summary>The title and URL of each of an entry's published documents.</summary>
    ValueTask<IReadOnlyList<DocumentStub>> GetDocumentStubsAsync(Guid entryId, CancellationToken cancellationToken);

    /// <summary>Where each of these entries has published documents (live), by site and locale.</summary>
    ValueTask<IReadOnlyDictionary<Guid, IReadOnlyList<LiveDocumentRow>>> GetLiveDocumentsAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);

    /// <summary>
    /// For each id, the published document in the first locale of <paramref name="locales"/> that has one, in the site
    /// (or shared); entries without one come back with a null document. The documents of <paramref name="whole"/> (null for
    /// every id) come whole, the others cut to what a stub shows (<see cref="ReferencedRow.Whole"/>).
    /// </summary>
    ValueTask<IReadOnlyList<ReferencedRow>> GetReferencedAsync(string? siteId, IReadOnlyList<string> locales, IReadOnlyCollection<Guid> ids, IReadOnlyCollection<Guid>? whole,
        CancellationToken cancellationToken);

    /// <summary>The size, in stored characters, of the document <see cref="GetReferencedAsync"/> finds for each id. Ids without one are left out.</summary>
    ValueTask<IReadOnlyDictionary<Guid, long>> GetReferencedSizesAsync(string? siteId, IReadOnlyList<string> locales, IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);

    /// <summary>
    /// For each of these values (scalars as JSON), the first live entry of a type, other than those in <paramref name="except"/>, that has it in a field in a
    /// site and locale (for <c>[Unique]</c>), or null. One statement, whose cost is the type's published documents there, however many values it asks for.
    /// </summary>
    ValueTask<IReadOnlyList<Guid?>> FindLiveDuplicatesAsync(string type, string? siteId, string locale, string field, IReadOnlyList<string> valuesJson, IReadOnlyCollection<Guid> except,
        CancellationToken cancellationToken);


    /// <summary>Replaces the reference rows of a draft (the shared draft when <paramref name="changesetId"/> is null).</summary>
    ValueTask ReplaceDraftReferencesAsync(Guid entryId, string locale, Guid? changesetId, IReadOnlyList<ReferenceRow> rows, CancellationToken cancellationToken);

    /// <summary>Records a new version's references.</summary>
    ValueTask InsertVersionReferencesAsync(IReadOnlyList<ReferenceRow> rows, CancellationToken cancellationToken);

    /// <summary>Replaces a version's rows in the reference index (after a schema action pruned values nested in it).</summary>
    ValueTask ReplaceVersionReferencesAsync(Guid versionId, IReadOnlyList<ReferenceRow> rows, CancellationToken cancellationToken);

    /// <summary>
    /// Marks the rows of a part's published version (none when null) as the published ones and the rows of its latest
    /// published version as the latest ones, and no others. Rows of the version it leaves, and any other row of the part
    /// left marked latest by an older replica, are unmarked.
    /// </summary>
    ValueTask SetPublishedReferencesAsync(Guid entryId, string locale, Guid? publishedVersionId, Guid latestVersionId, Guid? previousVersionId,
        CancellationToken cancellationToken);

    /// <summary>The site each of these entries belongs to (null for a shared entry), in one statement; missing ids are left out.</summary>
    ValueTask<IReadOnlyDictionary<Guid, string?>> GetEntrySitesAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);

    /// <summary>Reference rows pointing to an entry: published ones only, or drafts' as well.</summary>
    ValueTask<IReadOnlyList<ReferenceRow>> GetReferencesToAsync(Guid entryId, bool publishedOnly, CancellationToken cancellationToken);

    /// <summary>
    /// The published reference rows pointing to any of these entries, in one statement (a visibility change's referrers:
    /// their cached responses show the entries' stubs, and a required one must stay readable, docs/spec/09-security.md#visibility-m20).
    /// </summary>
    ValueTask<IReadOnlyList<ReferenceRow>> GetPublishedReferencesToAsync(IReadOnlyCollection<Guid> entryIds, CancellationToken cancellationToken);

    /// <summary>
    /// For each of these entries, the first entry whose published version references it (in the reference index's order: by
    /// the referring entry's id, then locale) and that has a canonical route in the locale it references it from (any locale, from
    /// an invariant field, whose locale is <see cref="PartRow.Invariant"/>): a page that
    /// shows an entry without a page of its own (changesets.compare, M24). Entries without one are left out. One statement,
    /// each entry's scan stopping at its first such row.
    /// </summary>
    ValueTask<IReadOnlyList<(Guid Entry, Guid Page, string Locale)>> GetFirstReferringPagesAsync(IReadOnlyCollection<Guid> entryIds, CancellationToken cancellationToken);

    /// <summary>Reference rows from an entry: its published versions' only, or its drafts' as well.</summary>
    ValueTask<IReadOnlyList<ReferenceRow>> GetReferencesFromAsync(Guid entryId, bool publishedOnly, CancellationToken cancellationToken);

    /// <summary>Whether a term has another among its ancestors, in any layer (each term's <c>parent</c>, drafted or published), however many levels there are.</summary>
    ValueTask<bool> IsTermUnderAsync(Guid termId, Guid ancestorId, CancellationToken cancellationToken);

    /// <summary>The published parent of a term, of that term, and so on to the top, whatever the number of levels: each term that has one, with it.</summary>
    ValueTask<IReadOnlyList<(Guid Term, Guid Parent)>> GetPublishedTermParentsAsync(Guid termId, CancellationToken cancellationToken);

    /// <summary>The shared components the published versions of any of these entries hold, in any locale, each once for the entry that holds it. One statement.</summary>
    ValueTask<IReadOnlyList<(Guid Entry, Guid Component)>> GetPublishedSharedComponentsAsync(IReadOnlyCollection<Guid> entryIds, CancellationToken cancellationToken);

    /// <summary>
    /// A page of reference rows to an entry (<see cref="ReferencePageQuery.Incoming"/>) or from it, in key order after the
    /// query's <c>After</c>: published rows, and unless published only, the shared drafts' and one changeset's rows, and the
    /// last published version's rows of an unpublished part for the fields its draft in the layer doesn't change; rows
    /// whose other entry is deleted are left out (the `reference_index_to_page` index walks the incoming order; the row's identity
    /// ends the key, so no two rows tie).
    /// </summary>
    ValueTask<IReadOnlyList<ReferencePageRow>> GetReferencePageAsync(ReferencePageQuery query, CancellationToken cancellationToken);

    /// <summary>A changeset's draft rows in the reference index that point to an entry.</summary>
    ValueTask<IReadOnlyList<ReferenceRow>> GetChangesetReferencesToAsync(Guid changesetId, Guid entryId, CancellationToken cancellationToken);

    /// <summary>Marks an entry created in a changeset as existing outside it (its changeset published), or sets it.</summary>
    ValueTask SetCreatedInAsync(Guid entryId, Guid? changesetId, CancellationToken cancellationToken);

    /// <summary>The entries that exist only in the changeset (created in it, not yet published), in id order.</summary>
    ValueTask<IReadOnlyList<Guid>> GetEntriesCreatedInAsync(Guid changesetId, CancellationToken cancellationToken);

    /// <summary>
    /// Whether anything besides the entry's own unpublished rows (its parts, drafts, checkpoints, changes, draft documents
    /// and draft references) names it: a published version or document, a placement or route, a search document, a
    /// recorded reference, or another entry's draft or place under it. Such an entry can't be purged.
    /// </summary>
    ValueTask<bool> IsUnpublishedEntryHeldAsync(Guid entryId, CancellationToken cancellationToken);

    /// <summary>
    /// The entries whose draft in the changeset (or whose drafted place) names the entry as its parent, other than the entry
    /// itself, in id order: the rows that hold an entry the changeset created from being purged. A move the changeset
    /// records isn't applied here (changesets.removeEntry's <c>draftedChildren</c> does that).
    /// </summary>
    ValueTask<IReadOnlyList<Guid>> GetDraftsUnderAsync(Guid changesetId, Guid entryId, CancellationToken cancellationToken);

    /// <summary>
    /// Removes an entry that only ever existed in a changeset, with its parts, drafts, changes, draft documents (and their search documents) and
    /// reference rows. Only for entries that were never published, <paramref name="createdIn"/> the changeset that made it. Other entries' drafts
    /// and checkpoints in that changeset that still name it as their parent (written
    /// before a move in the changeset took them elsewhere, which its move change records) are left naming none; whoever purges refuses first while
    /// pages are still under it (changesets.removeEntry's <c>draftedChildren</c>).
    /// </summary>
    ValueTask PurgeUnpublishedEntryAsync(Guid entryId, Guid createdIn, CancellationToken cancellationToken);

    // Changesets

    ValueTask InsertChangesetAsync(ChangesetRow changeset, CancellationToken cancellationToken);

    ValueTask<ChangesetRow?> GetChangesetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Reads the changesets with these ids in one query, keyed by id; an id with no row is left out.</summary>
    ValueTask<IReadOnlyDictionary<Guid, ChangesetRow>> GetChangesetsAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);

    /// <summary>
    /// Reads a changeset with its row locked (<c>FOR NO KEY UPDATE</c>: the key share a draft's
    /// foreign key holds on it doesn't wait for it, ADR 0022): what a write that changed a changeset's content as a
    /// side effect (a rebase, a schema rewrite), holding no changeset lock, reads it with, so a concurrent approval is
    /// either seen or waits. Unlike <see cref="LockChangesetAsync"/> it may follow writes.
    /// </summary>
    ValueTask<ChangesetRow?> GetChangesetForUpdateAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>
    /// Locks a changeset, then reads it: exclusively (state and metadata changes, publishing), or shared (draft writes
    /// into it, so a concurrent schedule or publish waits for them and they wait for it). Like an entry lock it assigns
    /// no transaction id.
    /// </summary>
    ValueTask<ChangesetRow?> LockChangesetAsync(Guid id, bool exclusive, CancellationToken cancellationToken);

    /// <summary>Writes a changeset's row as given (the caller has bumped its version).</summary>
    ValueTask UpdateChangesetAsync(ChangesetRow changeset, CancellationToken cancellationToken);

    /// <summary>
    /// Changesets, most recently updated first (then by id, descending), optionally in some states or of a kind, after
    /// <paramref name="after"/> (the last row of the previous page) when given.
    /// </summary>
    ValueTask<IReadOnlyList<ChangesetRow>> ListChangesetsAsync(IReadOnlyCollection<string>? states, string? kind, int limit, CancellationToken cancellationToken,
        (DateTimeOffset UpdatedAt, Guid Id)? after = null, ChangesetListFilter? filter = null);

    /// <summary>Which of these changesets the audience sees (<see cref="ChangesetAudience"/>), in one query.</summary>
    ValueTask<IReadOnlySet<Guid>> GetSeenChangesetsAsync(IReadOnlyCollection<Guid> changesetIds, ChangesetAudience audience, CancellationToken cancellationToken);

    /// <summary>
    /// Records the sites of the entries the changeset drafts or changes as it ends (published or abandoned), before its
    /// drafts go: who sees it afterwards goes by these.
    /// </summary>
    ValueTask RecordClosedSitesAsync(Guid changesetId, CancellationToken cancellationToken);

    /// <summary>
    /// The sites the entries of each changeset belong to (those of its drafts, recorded changes and versions), in site
    /// order per changeset; shared entries belong to none.
    /// </summary>
    ValueTask<IReadOnlyList<(Guid Changeset, string Site)>> GetChangesetSitesAsync(IReadOnlyCollection<Guid> changesetIds, CancellationToken cancellationToken);

    /// <summary>
    /// Compared with the recursive affected-changeset query: whether any changeset is in the approved state at all.
    /// A cheap pre-check before <see cref="GetApprovedChangesetIdsAffectedByEntriesAsync"/>.
    /// </summary>
    ValueTask<bool> AnyApprovedChangesetAsync(CancellationToken cancellationToken);

    /// <summary>
    /// The approved changesets that change one of these entries or a tree descendant of one (through published
    /// placements, drafted places, or an approved changeset's draft, create or move parent), in id order. What a change to
    /// shared publishing state can stale, without reading every approved changeset.
    /// </summary>
    ValueTask<IReadOnlyList<Guid>> GetApprovedChangesetIdsAffectedByEntriesAsync(IReadOnlyCollection<Guid> entryIds, CancellationToken cancellationToken);

    /// <summary>
    /// Serialises the first writes of one agent (by owner key) for the rest of the transaction, before anything is
    /// written, so two of them never create its per-client changeset twice or lock in opposite orders.
    /// </summary>
    ValueTask LockAgentKeyAsync(string ownerKey, CancellationToken cancellationToken);

    /// <summary>The open per-client changeset of an agent (by owner key), if it has one.</summary>
    ValueTask<ChangesetRow?> GetAgentChangesetAsync(string ownerKey, CancellationToken cancellationToken);

    /// <summary>How many per-client changesets an agent (by owner key) has had, in any state.</summary>
    ValueTask<int> CountAgentChangesetsAsync(string ownerKey, CancellationToken cancellationToken);

    /// <summary>
    /// The open per-client changeset of an agent (by owner key), creating <paramref name="create"/> when there is none.
    /// Safe under concurrency: two first writes get the same changeset.
    /// </summary>
    ValueTask<ChangesetRow> EnsureAgentChangesetAsync(ChangesetRow create, CancellationToken cancellationToken);

    /// <summary>A changeset's review history (requests, approvals, rejections, approvals dropped by edits), oldest first.</summary>
    ValueTask<IReadOnlyList<ChangesetReviewRow>> GetReviewsAsync(Guid changesetId, CancellationToken cancellationToken);

    /// <summary>A changeset's last approval or rejection with a record of what the reviewer saw (<see cref="ChangesetReviewRow.Seen"/>), with it.</summary>
    ValueTask<ChangesetReviewRow?> GetLastSeenReviewAsync(Guid changesetId, CancellationToken cancellationToken);

    /// <summary>The review histories of several changesets (a list's page: one query), each oldest first.</summary>
    ValueTask<IReadOnlyList<ChangesetReviewRow>> GetReviewsAsync(IReadOnlyCollection<Guid> changesetIds, CancellationToken cancellationToken);

    /// <summary>The drafts of several changesets (a list's page: one query), by changeset, entry and locale, with only the fields each changes.</summary>
    ValueTask<IReadOnlyList<DraftRow>> GetChangesetDraftsAsync(IReadOnlyCollection<Guid> changesetIds, CancellationToken cancellationToken);

    /// <summary>The structural changes of several changesets (a list's page: one query).</summary>
    ValueTask<IReadOnlyList<ChangeRow>> GetChangesAsync(IReadOnlyCollection<Guid> changesetIds, CancellationToken cancellationToken);

    ValueTask InsertReviewAsync(ChangesetReviewRow review, CancellationToken cancellationToken);

    /// <summary>
    /// Marks voided, as of <paramref name="at"/>, every approval not voided yet that was given with a token now revoked, in a
    /// changeset that may still publish (not published or abandoned); returns them as they were (docs/spec/09-security.md#approvals).
    /// </summary>
    ValueTask<IReadOnlyList<ChangesetReviewRow>> VoidRevokedApprovalsAsync(DateTimeOffset at, CancellationToken cancellationToken);

    /// <summary>Marks voided, as of <paramref name="at"/>, every approval not voided yet that the local developer gave, in a changeset that may still publish.</summary>
    ValueTask<IReadOnlyList<ChangesetReviewRow>> VoidLocalDeveloperApprovalsAsync(DateTimeOffset at, CancellationToken cancellationToken);

    /// <summary>The changesets in state <c>approved</c> whose approvals since the last rejection or drop are all voided (each checked again by the caller, under its row lock).</summary>
    ValueTask<IReadOnlyList<Guid>> GetApprovedWithVoidedApprovalsAsync(CancellationToken cancellationToken);

    /// <summary>Records who wrote to a changeset (once each; <c>agent</c> stays true once any of their writes came through an agent).</summary>
    ValueTask RecordAuthorsAsync(IReadOnlyCollection<ChangesetAuthorRow> authors, CancellationToken cancellationToken);

    /// <summary>Everyone who wrote to a changeset.</summary>
    ValueTask<IReadOnlyList<ChangesetAuthorRow>> GetAuthorsAsync(Guid changesetId, CancellationToken cancellationToken);

    /// <summary>Everyone who wrote to any of these changesets (a list's page: one query).</summary>
    ValueTask<IReadOnlyList<ChangesetAuthorRow>> GetAuthorsAsync(IReadOnlyCollection<Guid> changesetIds, CancellationToken cancellationToken);

    /// <summary>When each of these changesets last had a review requested (a list's page: one query); changesets never asked are absent.</summary>
    ValueTask<IReadOnlyDictionary<Guid, DateTimeOffset>> GetLastReviewRequestsAsync(IReadOnlyCollection<Guid> changesetIds, CancellationToken cancellationToken);

    /// <summary>Every scheduled changeset, in the order they come due (<c>publish_at</c>, then id).</summary>
    ValueTask<IReadOnlyList<ChangesetRow>> GetScheduledChangesetsAsync(CancellationToken cancellationToken);

    /// <summary>Whether any scheduled changeset is due at <paramref name="now"/> (an unlocked check).</summary>
    ValueTask<bool> HasDueChangesetAsync(DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>The first due scheduled changeset, locked exclusively. The caller holds the publish lock.</summary>
    ValueTask<ChangesetRow?> ClaimDueChangesetAsync(DateTimeOffset now, CancellationToken cancellationToken);

    ValueTask<IReadOnlyList<ChangeRow>> GetChangesAsync(Guid changesetId, CancellationToken cancellationToken);

    /// <summary>The structural changes of a changeset for these entries only.</summary>
    ValueTask<IReadOnlyList<ChangeRow>> GetChangesAsync(Guid changesetId, IReadOnlyCollection<Guid> entryIds, CancellationToken cancellationToken);

    /// <summary>
    /// A page of the entries a changeset has drafts or structural changes of, in entry id order after
    /// <paramref name="after"/>, and how many entries it has in all (a diff's pages).
    /// </summary>
    ValueTask<(IReadOnlyList<Guid> Ids, int Total)> ListChangesetEntriesAsync(Guid changesetId, Guid? after, int limit, CancellationToken cancellationToken);

    /// <summary>The structural changes that name an entry, in every unfinished changeset.</summary>
    ValueTask<IReadOnlyList<ChangeRow>> GetEntryChangesAsync(Guid entryId, CancellationToken cancellationToken);

    /// <summary>
    /// The entries a published changeset published a version of (its drafts are gone once it publishes; the versions keep
    /// the changeset that published them), in id order.
    /// </summary>
    ValueTask<IReadOnlyList<Guid>> GetChangesetPublishedEntriesAsync(Guid changesetId, CancellationToken cancellationToken);

    /// <summary>The published versions a changeset wrote, by entry and part (what it published).</summary>
    ValueTask<IReadOnlyList<VersionRow>> GetChangesetPublishedVersionsAsync(Guid changesetId, CancellationToken cancellationToken);

    ValueTask InsertChangeAsync(ChangeRow change, CancellationToken cancellationToken);

    /// <summary>Removes a changeset's structural changes of an entry (of one kind, when given).</summary>
    ValueTask DeleteChangesAsync(Guid changesetId, Guid entryId, string? kind, CancellationToken cancellationToken);

    /// <summary>
    /// Removes every draft of a changeset with its reference rows, draft documents (and their search documents) and draft
    /// routes. A caller whose changeset may have drafts holds <see cref="LockDraftRoutesAsync"/> for it first, so no publish
    /// derives routes into the layer after it is gone.
    /// </summary>
    ValueTask DeleteChangesetContentAsync(Guid changesetId, CancellationToken cancellationToken);

    /// <summary>Removes a changeset, and any drafts in it: one created in this operation and found to be of no use.</summary>
    ValueTask DeleteChangesetAsync(Guid changesetId, CancellationToken cancellationToken);

    // Draft documents (one layer per changeset, plus the shared drafts' layer)

    /// <summary>
    /// Replaces an entry's draft documents and draft routes in one layer, projected from its drafts there at
    /// <paramref name="sourceRevision"/> (the newest draft revision in the layer; 0 with none). Each statement first
    /// checks that this is still the newest revision of the entry's drafts in the layer (<paramref name="changesetId"/>,
    /// null for the shared drafts), as committed: a projection made without the entry's lock (a drafted page below a
    /// moved parent or mount) from drafts another transaction has replaced since is stale, and writes nothing.
    /// </summary>
    ValueTask ReplaceDraftDocumentsAsync(Guid layerId, Guid entryId, IReadOnlyList<DraftDocumentRow> documents, IReadOnlyList<DraftRouteRow> routes,
        Guid? changesetId, long sourceRevision, CancellationToken cancellationToken);

    /// <summary>
    /// Removes an entry's draft documents and its own draft routes in every layer except <paramref name="keep"/>. A layer's mount
    /// at the page stays: it says where the layer's settings point, whether or not the layer drafts the page. So do the routes
    /// derived for it and from it, which the caller derives again.
    /// </summary>
    ValueTask DeleteDraftDocumentsAsync(Guid entryId, IReadOnlyCollection<Guid> keep, CancellationToken cancellationToken);

    /// <summary>
    /// <see cref="DeleteDraftDocumentsAsync(Guid, IReadOnlyCollection{Guid}, CancellationToken)"/> for many entries, each with the layers it
    /// is kept in, in a fixed number of statements.
    /// </summary>
    ValueTask DeleteDraftDocumentsAsync(IReadOnlyDictionary<Guid, IReadOnlyCollection<Guid>> keep, CancellationToken cancellationToken);

    /// <summary>An entry's canonical draft route in a layer, site and locale (its own, or one a drafted ancestor derived for it).</summary>
    ValueTask<string?> GetDraftRouteAsync(Guid layerId, string siteId, string locale, Guid entryId, CancellationToken cancellationToken);

    /// <summary>
    /// The canonical draft routes of entries in the first of <paramref name="layerIds"/> that has one, one per site,
    /// locale and entry (within a layer, an entry's own before one a drafted ancestor derived for it), in one statement;
    /// each row names its layer.
    /// </summary>
    ValueTask<IReadOnlyList<DraftRouteRow>> GetCanonicalDraftRoutesAsync(IReadOnlyList<Guid> layerIds, IReadOnlyCollection<Guid> entryIds, CancellationToken cancellationToken);

    /// <summary>
    /// Where pages are, published and in a layer, per site and locale, ordered by both, in one statement. In the layer as a preview of it alone
    /// (<see cref="Query.StackSource"/>) reads them: its draft route, no path where it has a document of the page without one, else the published path.
    /// </summary>
    ValueTask<IReadOnlyList<PageAddressRow>> GetPageAddressesAsync(Guid layerId, IReadOnlyCollection<Guid> entryIds, CancellationToken cancellationToken);

    /// <summary>The canonical draft routes of entries, their own and derived ones, in a layer (in every layer when null).</summary>
    ValueTask<IReadOnlyList<DraftRouteRow>> GetEntryDraftRoutesAsync(Guid? layerId, IReadOnlyCollection<Guid> entryIds, CancellationToken cancellationToken);

    /// <summary>
    /// What tree pages' projections into layers need to choose their draft-routes locks before reading, in one query:
    /// those entries' own canonical routes there, the routes derived from them there, and the layers' own mount rows for
    /// the sites.
    /// </summary>
    ValueTask<IReadOnlyList<DraftRouteRow>> GetDraftRouteLockRowsAsync(IReadOnlyCollection<Guid> layerIds, IReadOnlyCollection<Guid> entryIds,
        IReadOnlyCollection<string> siteIds, CancellationToken cancellationToken);

    /// <summary>The routes some drafted entries derived for others (<see cref="DraftRouteRow.DerivedFrom"/>) in some layers.</summary>
    ValueTask<IReadOnlyList<DraftRouteRow>> GetDerivedDraftRoutesAsync(IReadOnlyCollection<Guid> layerIds, IReadOnlyCollection<Guid> derivedFrom, CancellationToken cancellationToken);

    /// <summary>
    /// Removes derived routes and writes others. A page has at most one in a layer, site and locale: writing one replaces any
    /// that is there, whoever derived it. Whoever writes them holds <see cref="LockDraftRoutesAsync"/>.
    /// </summary>
    ValueTask SaveDerivedDraftRoutesAsync(IReadOnlyCollection<DraftRouteRow> removed, IReadOnlyCollection<DraftRouteRow> written, CancellationToken cancellationToken);

    /// <summary>
    /// Takes the draft-routes lock (transaction-scoped, advisory, held to the end of the transaction, re-entrant), after the
    /// transaction's entry locks and possibly after its first write, but before it writes a draft document or route
    /// (ADR 0022). For a layer (its derived routes follow a draft written there) others may hold theirs for other layers; with
    /// null (published state or any layer's drafts changed) nobody else holds it. Derived routes are made of published routes
    /// and a layer's together, which two transactions may change at once: who comes second reads what the first committed.
    /// Returns whether it was taken now, so what was read before it may have changed.
    /// </summary>
    ValueTask<bool> LockDraftRoutesAsync(Guid? layerId, CancellationToken cancellationToken);

    /// <summary>
    /// Takes the shared side of the draft-routes lock (transaction-scoped, advisory, held to the end of the transaction):
    /// enough to exclude a publish that changes published routes or derived drafts from reading or writing routes
    /// alongside a draft write that only reads published state. It does not exclude another such read, nor another
    /// layer's derived routes.
    /// </summary>
    ValueTask LockDraftRoutesSharedAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Takes the global draft-routes lock and some layers' own (<c>draftRoutes:{layer}</c>) locks, in that order
    /// (transaction-scoped, advisory, held to the end of the transaction), some layers shared and some exclusively. A
    /// write projecting drafts into layers takes them before it reads the layers' routes, so a write that moves pages in
    /// one of those layers (which takes that layer's lock exclusively) either committed first or waits for this write.
    /// Above a quarter of the server's lock table in all, it takes the global lock exclusively instead of any layer lock
    /// (so a page drafted in very many changesets doesn't run out of locks). It doesn't exclude another shared reader in
    /// those layers, another layer's writes, or a publish that changes published state (which takes the global lock
    /// exclusively). Returns whether any lock was taken now (it wasn't already held), so what was read before it may
    /// have changed.
    /// </summary>
    ValueTask<bool> LockDraftRoutesLayersAsync(IReadOnlyCollection<Guid> exclusiveLayers, IReadOnlyCollection<Guid> sharedLayers, CancellationToken cancellationToken);

    /// <summary>A layer's own mount for a mount key, with the page it is at, when the layer moves it (an empty path: the layer has no mount where the published one is).</summary>
    ValueTask<DraftRouteRow?> GetLayerMountAsync(Guid layerId, string siteId, string locale, string key, CancellationToken cancellationToken);

    /// <summary>Every layer's own mounts of some mount keys, in every site and locale (an empty path: the layer has none).</summary>
    ValueTask<IReadOnlyList<DraftRouteRow>> GetLayerMountsAsync(IReadOnlyCollection<string> keys, CancellationToken cancellationToken);

    /// <summary>Sets (or, with a null path, removes) a layer's own mount path for a mount key; an empty path says the layer has no mount there.</summary>
    ValueTask SetLayerMountAsync(Guid layerId, string siteId, string locale, string key, Guid? pageId, string? path, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Removes the layers' own mounts under any key but these: what a schema plan leaves of mounts it renamed (#191).</summary>
    ValueTask DeleteLayerMountsExceptAsync(IReadOnlyCollection<string> keys, CancellationToken cancellationToken);

    /// <summary>The layers (and sites) whose own mounts are at any of these pages.</summary>
    ValueTask<IReadOnlyList<(Guid Layer, string Site)>> GetMountLayersAsync(IReadOnlyCollection<Guid> pageIds, CancellationToken cancellationToken);

    /// <summary>The layers (and sites) with a draft document of each of these entries.</summary>
    ValueTask<IReadOnlyList<(Guid Entry, Guid Layer, string Site)>> GetLayersDraftingAsync(IReadOnlyCollection<Guid> entryIds, CancellationToken cancellationToken);

    /// <summary>The layers (and sites) with a draft document of an entry of some types.</summary>
    ValueTask<IReadOnlyList<(Guid Layer, string Site)>> GetDraftedLayersAsync(IReadOnlyCollection<string> types, CancellationToken cancellationToken);

    /// <summary>The layers with a draft document of each of these entries, shared entries included.</summary>
    ValueTask<IReadOnlyList<(Guid Entry, Guid Layer)>> GetDraftingLayersAsync(IReadOnlyCollection<Guid> entryIds, CancellationToken cancellationToken);

    /// <summary>The pages some layers draft under some parents (their draft documents' <c>sys.parent</c>), each with its parent there.</summary>
    ValueTask<IReadOnlyList<(Guid Layer, Guid Entry, Guid Parent)>> GetDraftedChildrenAsync(IReadOnlyCollection<Guid> layerIds, IReadOnlyCollection<Guid> parentIds, CancellationToken cancellationToken);

    /// <summary>The pages any layer drafts under one of these parents.</summary>
    ValueTask<IReadOnlyList<Guid>> GetDraftedChildrenAsync(IReadOnlyCollection<Guid> parentIds, CancellationToken cancellationToken);

    /// <summary>The entries of some types with a draft document in any of some layers.</summary>
    ValueTask<IReadOnlyList<Guid>> GetEntriesDraftedInAsync(IReadOnlyCollection<Guid> layerIds, IReadOnlyCollection<string> types, CancellationToken cancellationToken);

    /// <summary>The entries of some types with a draft document in a layer (in any layer when null).</summary>
    ValueTask<IReadOnlyList<Guid>> GetDraftedEntriesAsync(Guid? layerId, IReadOnlyCollection<string> types, CancellationToken cancellationToken);

    /// <summary>
    /// The published canonical routes below an entry's reference prefixes (the <c>anchor</c> rows whose referenced entry it
    /// is, such as a category's), with full paths, the anchor's key and path.
    /// </summary>
    ValueTask<IReadOnlyList<RouteRow>> GetRoutesBelowReferenceAsync(Guid anchorEntryId, CancellationToken cancellationToken);

    /// <summary>The published canonical routes below a site's mount of a key, in every locale, with full paths, the mount's key and path.</summary>
    ValueTask<IReadOnlyList<RouteRow>> GetRoutesBelowMountAsync(string siteId, string key, CancellationToken cancellationToken);

    /// <summary>A field of an entry's draft document in a layer, in a site (or shared) and locale; null when the layer has no live document of it.</summary>
    ValueTask<System.Text.Json.Nodes.JsonNode?> GetLayerFieldAsync(Guid layerId, Guid entryId, string siteId, string locale, string field, CancellationToken cancellationToken);

    /// <summary>Whether a layer has a draft document of the entry (a tombstone counts).</summary>
    ValueTask<bool> HasLayerDocumentAsync(Guid layerId, Guid entryId, CancellationToken cancellationToken);

    // Schema plans: reading what a step affects, and applying its data actions

    /// <summary>
    /// Entry ids of a type in id order after <paramref name="after"/>: live ones (active, invariant part published), active
    /// ones (created in a changeset included), or all of them.
    /// </summary>
    ValueTask<IReadOnlyList<Guid>> GetEntryIdsAsync(string type, EntryScope scope, Guid? after, int limit, CancellationToken cancellationToken);

    /// <summary>The live pages of a site (of the given page types) in id order after <paramref name="after"/>.</summary>
    ValueTask<IReadOnlyList<Guid>> GetLivePagesAsync(string siteId, IReadOnlyCollection<string> types, Guid? after, int limit, CancellationToken cancellationToken);

    ValueTask<long> CountEntriesAsync(string type, EntryScope scope, CancellationToken cancellationToken);

    /// <summary>Whether any draft or version of an entry of the type holds a value under the key.</summary>
    ValueTask<bool> HasStoredFieldAsync(string type, string key, CancellationToken cancellationToken);

    /// <summary>
    /// Whether any version or draft of an entry of the type matches a SQL/JSON path (stored values nested in components and objects), or of the one
    /// <paramref name="entry"/>, whatever key its type has by now.
    /// </summary>
    ValueTask<bool> HasStoredValuesAsync(string type, string jsonPath, CancellationToken cancellationToken, Guid? entry = null);

    /// <summary>Whether the SQL/JSON path finds anything in a document of the type, published or drafted in any layer: computed values are stored nowhere else.</summary>
    ValueTask<bool> HasProjectedValuesAsync(string type, string jsonPath, CancellationToken cancellationToken);

    /// <summary>Entries of the type with a published document that holds a text of more than <paramref name="bytes"/> bytes (UTF-8) under the key, in id order.</summary>
    ValueTask<IReadOnlyList<Guid>> GetEntriesWithLongTextAsync(string type, string key, int bytes, CancellationToken cancellationToken);

    /// <summary>Entries of the type whose published documents share a non-empty value of the field with another entry's, in one site and locale.</summary>
    ValueTask<IReadOnlyList<Guid>> GetDuplicateValuesAsync(string type, string key, CancellationToken cancellationToken);

    /// <summary>
    /// The published values under some keys, as stored, of the published parts (the invariant parts, and the variants with
    /// <paramref name="variants"/>) of a page of active entries of a type after <paramref name="after"/>: an object of the keys the
    /// version has (null when it has none), with the hash of the manifest it was written under. In entry and locale order. An entry
    /// or a part that isn't published has a row without a hash, so no row means there are no more entries.
    /// </summary>
    ValueTask<IReadOnlyList<(Guid Entry, string? Locale, string? SchemaHash, string? ValuesJson)>> GetPublishedValuesAsync(
        string type, IReadOnlyCollection<string> keys, bool variants, Guid? after, int limit, CancellationToken cancellationToken);

    /// <summary>
    /// The published parts of those of these entries (each named once) that are active and exist outside changesets: each with the entry's type and site as
    /// stored, and the part's locale (empty for the invariant part).
    /// </summary>
    ValueTask<IReadOnlyList<(Guid Entry, string Type, string? Site, string Locale)>> GetPublishedPartsAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);

    /// <summary>
    /// Each active entry of a type with its site, the stored values of some keys from its shared draft or else its
    /// published version (null when it has none), and the hash of the manifest the version was written under (null for a draft).
    /// </summary>
    ValueTask<IReadOnlyList<(Guid Entry, string? Site, string? ValuesJson, string? SchemaHash)>> GetSingletonCandidatesAsync(string type, IReadOnlyCollection<string> keys, CancellationToken cancellationToken);

    /// <summary>Placed pages of a type, or placed under a page of the type: each with its type, parent and parent's type.</summary>
    ValueTask<IReadOnlyList<(Guid Entry, string Type, Guid? Parent, string? ParentType)>> GetPlacementsAroundAsync(string type, CancellationToken cancellationToken);

    /// <summary>Active entries of a type that belong to no site or to a site outside <paramref name="sites"/>.</summary>
    ValueTask<IReadOnlyList<Guid>> GetEntriesOutsideSitesAsync(string type, IReadOnlyCollection<string> sites, CancellationToken cancellationToken);

    /// <summary>Moves stored entries, documents and anchor keys from a type's earlier key to its current one.</summary>
    ValueTask RenameTypeKeyAsync(string from, string to, CancellationToken cancellationToken);

    /// <summary>Removes a field's key from the drafts of a type's entries (in every layer) and its rows from the reference index. Returns the entries whose drafts held it, as the removal itself found them.</summary>
    ValueTask<IReadOnlyList<Guid>> PruneFieldAsync(string type, string key, CancellationToken cancellationToken);

    /// <summary>Removes the documents, drafts and routes left by a type's (deleted) entries. Returns the entries whose drafts it removed, as the removal itself found them.</summary>
    ValueTask<IReadOnlyList<Guid>> PruneTypeAsync(string type, CancellationToken cancellationToken);

    /// <summary>
    /// What removing a site would remove, and what stops it (docs/spec/04-schema.md#removing-a-site): its entries (live
    /// ones, the first <paramref name="sample"/> of each list), the entries outside it that refer to them, the shared
    /// entries with a variant in <paramref name="orphanLocales"/> (the site's locales no other site has), the changesets
    /// that hold its entries, its routes and redirects, and its read and preview tokens and grants limited to it.
    /// </summary>
    ValueTask<SiteFootprint> GetSiteFootprintAsync(string site, IReadOnlyCollection<string> orphanLocales, int sample, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Every entry of a site (any lifecycle, made in a changeset or not), by id.</summary>
    ValueTask<IReadOnlyList<Guid>> GetSiteEntryIdsAsync(string site, CancellationToken cancellationToken);

    /// <summary>
    /// Right before a site's removal: keeps any other transaction from making an entry in it, or a new reference to its entries, until this one
    /// ends (on Postgres its row and its entries' are locked, which a foreign key check waits for; on SQLite the
    /// transaction is already the only writer), then returns the active entries outside it whose drafts or published
    /// versions refer to one (the first <paramref name="sample"/>), and how many there are. Its entries must be locked.
    /// </summary>
    ValueTask<(IReadOnlyList<Guid> Entries, int Count)> HoldSiteEntriesAsync(string site, int sample, CancellationToken cancellationToken);

    /// <summary>
    /// Removes a site's content for good: its entries with their parts, versions, drafts, recorded changes, references,
    /// documents, search documents, find keys, places, leases and sync rows; its routes (redirects included) and placements
    /// (its tree versions stay, so a site of the same id never matches an old cursor); the shared documents in <paramref name="orphanLocales"/>, and those locales' rows; and the site's
    /// row. Returns the changesets not yet published or abandoned that lost drafts or changes.
    /// </summary>
    ValueTask<IReadOnlyList<Guid>> RemoveSiteAsync(string site, IReadOnlyCollection<string> orphanLocales, CancellationToken cancellationToken);

    /// <summary>
    /// Active entries whose visibility names a visibility group: their own (as the shared draft has it), their effective
    /// one while they are live (with <paramref name="takenDown"/>, also the one an entry that went was last live with), or a
    /// changeset's recorded visibility change. The first <paramref name="limit"/> ids, and how many there are.
    /// </summary>
    ValueTask<(IReadOnlyList<Guid> Entries, int Count)> GetEntriesNamingGroupAsync(string group, int limit, bool takenDown, CancellationToken cancellationToken);

    /// <summary>The distinct stored visibility values that name a group (entries, versions, documents, recorded changes).</summary>
    ValueTask<IReadOnlyList<string>> GetVisibilityValuesNamingAsync(string group, CancellationToken cancellationToken);

    /// <summary>Replaces a stored visibility value wherever it is stored (a group's rename, value by value).</summary>
    ValueTask ReplaceVisibilityValueAsync(string from, string to, CancellationToken cancellationToken);

    /// <summary>
    /// Removes the search documents (published, draft and vector chunks) of entries of these types (M20-B: a field's
    /// visibility changed, so what the index holds of them must not outlive the change); indexed again after
    /// <c>schema.applied</c>.
    /// </summary>
    ValueTask DropSearchDocumentsAsync(IReadOnlyCollection<string> types, CancellationToken cancellationToken);

    /// <summary>Renames a group in read tokens' groups.</summary>
    ValueTask RenameTokenGroupAsync(string from, string to, CancellationToken cancellationToken);

    /// <summary>
    /// Renames a group in the visibilities <c>entry.visibilityChanged</c> events carry, so who could read an entry before
    /// is still answered for the group under its new key. What an event doesn't say it still doesn't.
    /// </summary>
    ValueTask RenameEventGroupAsync(string from, string to, CancellationToken cancellationToken);

    /// <summary>Entries of a type with their placement and visibility, for recomputing effective visibility.</summary>
    ValueTask<IReadOnlyList<(VisibilityTreeRow Row, string? Site)>> GetVisibilityRowsAsync(string type, CancellationToken cancellationToken);

    /// <summary>Sets the singleton keys of entries (null clears them) in one statement.</summary>
    ValueTask SetSingletonKeysAsync(IReadOnlyList<Guid> entries, IReadOnlyList<string?> keys, CancellationToken cancellationToken);
}

/// <summary>Which entries of a type a schema plan's scan covers.</summary>
public enum EntryScope
{
    /// <summary>
    /// Live in some locale (03): active, not only in a changeset, with a published invariant part and, when it has
    /// variants, a published variant.
    /// </summary>
    Live,

    /// <summary>Active (created in a changeset included).</summary>
    Active,

    /// <summary>Every entry, deleted ones included.</summary>
    All,
}

public interface IEventStore
{
    /// <summary>Appends events in the session's transaction, so they commit (or roll back) with the change.</summary>
    ValueTask AppendAsync(IReadOnlyList<EventRecord> events, CancellationToken cancellationToken);

    /// <summary>
    /// Whether the log says that an entry's <paramref name="revision"/> was written in another layer than
    /// <paramref name="changeset"/> (null: the shared draft): a draft saved, or a part added to a changeset, there. False for a
    /// revision the log doesn't place: one a publish or a schema plan took (each layer may show it), or whose event retention
    /// removed. Reads the entry's events back from the newest to the revision's, so the caller holds the entry's lock.
    /// </summary>
    ValueTask<bool> IsRevisionOfAnotherLayerAsync(Guid entryId, long revision, Guid? changeset, CancellationToken cancellationToken);

    // Event handlers (docs/spec/10-platform.md#event-handlers, ADR 0030): a handler's consumer is claimed, read and moved in
    // the transaction that holds the handler's writes, so they commit together.

    /// <summary>
    /// Takes the consumer's claim for the rest of the transaction (a transaction-scoped advisory lock: no transaction id,
    /// so it doesn't hold back the horizon). False when another transaction holds it.
    /// </summary>
    ValueTask<bool> TryClaimConsumerAsync(string consumer, CancellationToken cancellationToken);

    /// <summary>Takes the consumer's claim, waiting for a transaction that holds it (an operation moving a handler's cursor).</summary>
    ValueTask ClaimConsumerAsync(string consumer, CancellationToken cancellationToken);

    /// <summary>A consumer's cursor, or null when it has none.</summary>
    ValueTask<EventCursor?> GetConsumerCursorAsync(string consumer, CancellationToken cancellationToken);

    /// <summary>
    /// Adds a consumer when it has no row: at the start of the log, or (<paramref name="atEnd"/>) after the last event every
    /// reader can see now (a transaction still in flight is read later). Returns its cursor.
    /// </summary>
    ValueTask<EventCursor> EnsureConsumerAsync(string consumer, bool atEnd, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Moves a consumer's cursor forward to <paramref name="cursor"/> (never back).</summary>
    ValueTask MoveConsumerAsync(string consumer, EventCursor cursor, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Removes a consumer's row (its cursor).</summary>
    ValueTask<bool> DeleteConsumerAsync(string consumer, CancellationToken cancellationToken);

    /// <summary>Up to <paramref name="limit"/> events after <paramref name="after"/>, as consumers read them (finished transactions below the horizon).</summary>
    ValueTask<IReadOnlyList<LoggedEvent>> ReadEventsAsync(EventCursor after, int limit, CancellationToken cancellationToken);

    /// <summary><see cref="IEventLog.KnowsAsync"/>, for an operation, which waits for no other connection than its own.</summary>
    ValueTask<bool> KnowsAsync(EventCursor cursor, CancellationToken cancellationToken);

    /// <summary>
    /// Every consumer with how far behind it is: the events it can't have read yet (counted up to
    /// <paramref name="countLimit"/>) and when the oldest of them happened.
    /// </summary>
    ValueTask<IReadOnlyList<ConsumerLag>> GetConsumersAsync(int countLimit, CancellationToken cancellationToken);

    /// <summary>An event by id (null once retention removed it).</summary>
    ValueTask<LoggedEvent?> GetEventAsync(Guid id, CancellationToken cancellationToken);

    ValueTask<HandlerFailureRow?> GetHandlerFailureAsync(string handler, Guid eventId, CancellationToken cancellationToken);

    /// <summary>Inserts or replaces a handler's failure on an event.</summary>
    ValueTask SaveHandlerFailureAsync(HandlerFailureRow failure, CancellationToken cancellationToken);

    ValueTask<bool> DeleteHandlerFailureAsync(string handler, Guid eventId, CancellationToken cancellationToken);

    /// <summary>A handler's failures (every handler's when null), optionally in one state, oldest event first.</summary>
    ValueTask<IReadOnlyList<HandlerFailureRow>> ListHandlerFailuresAsync(string? handler, string? state, int limit, CancellationToken cancellationToken);

    /// <summary>Each handler's failures by state.</summary>
    ValueTask<IReadOnlyDictionary<string, IReadOnlyDictionary<string, int>>> CountHandlerFailuresAsync(CancellationToken cancellationToken);

    /// <summary>Marks a handler's parked events (one, or all when <paramref name="eventId"/> is null) for replay. Returns how many.</summary>
    ValueTask<int> MarkHandlerReplayAsync(string handler, Guid? eventId, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Removes a handler's retrying failures at or before <paramref name="cursor"/> (events its cursor passed). Returns how many.</summary>
    ValueTask<int> DeleteRetryingHandlerFailuresAsync(string handler, EventCursor cursor, CancellationToken cancellationToken);

    /// <summary>Removes every failure of a handler. Returns how many.</summary>
    ValueTask<int> DeleteHandlerFailuresAsync(string handler, CancellationToken cancellationToken);
}

/// <summary>
/// An event an event handler failed on (<c>handler_failures</c>): <see cref="HandlerFailureStates"/> says whether the
/// handler retries it (its cursor waits), parked it (its cursor moved on) or replays it.
/// </summary>
public sealed record HandlerFailureRow(
    string Handler,
    Guid EventId,
    EventCursor Cursor,
    string EventType,
    string State,
    int Attempts,
    string Error,
    DateTimeOffset FirstFailedAt,
    DateTimeOffset LastFailedAt,
    DateTimeOffset? NextAttemptAt,
    string? Reason = null);

public static class HandlerFailureStates
{
    public const string Retrying = "retrying";
    public const string Parked = "parked";
    public const string Replay = "replay";
}

/// <summary>
/// The reads a preview stack's overlay is made of (ADR 0013). A session of <see cref="IStorage.BeginQueryReadAsync"/> makes them itself
/// (<see cref="IStorageSession.StackReads"/>), so that building one takes a single connection.
/// </summary>
public interface IStackReads
{
    /// <summary>
    /// Entries of a site with their tree parents as the stack has them (the one their highest document in its layers names, else
    /// their published placement's), and everything above them, each once, in one statement.
    /// </summary>
    ValueTask<IReadOnlyList<StackPageRow>> GetStackAncestorsAsync(Query.StackSource stack, string siteId, IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);

    /// <summary>The pages right below some pages of a site in the stack: those its layers put there, and the published ones no layer has a document of.</summary>
    ValueTask<IReadOnlyList<StackPageRow>> GetStackChildrenAsync(Query.StackSource stack, string siteId, IReadOnlyCollection<Guid> parents, CancellationToken cancellationToken);

    /// <summary>
    /// The canonical routes (full paths) of entries in a site as the source sees them, with the anchors they hang off and
    /// the visibility of the document in each route's locale.
    /// </summary>
    ValueTask<IReadOnlyList<RouteRow>> GetCanonicalRoutesAsync(Query.ReadSource source, string siteId, IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);

    /// <summary>
    /// The canonical routes as <see cref="GetCanonicalRoutesAsync"/> reads them, and the published fallback routes of the
    /// entries in the site (preview stacks serve those too), with their full paths.
    /// </summary>
    ValueTask<IReadOnlyList<RouteRow>> GetRoutesAsync(Query.ReadSource source, string siteId, IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);

    /// <summary>Every document of the entries in the given locales, in the site or shared (field fallback reads the chain's other locales), cut by <paramref name="fields"/> when given.</summary>
    ValueTask<IReadOnlyList<Query.DocumentHit>> GetDocumentsInLocalesAsync(Query.ReadSource source, string siteId, IReadOnlyCollection<Guid> ids, IReadOnlyList<string> locales,
        CancellationToken cancellationToken, Query.DocumentFieldCut? fields = null);
}

public interface IQueryStore : IStackReads
{
    /// <summary>
    /// Makes reads that don't depend on each other, each with the store it is given, and ends when all have ended (or throws
    /// what one failed with, once none is running). Storage with a round trip per statement sends them as one, on one
    /// connection: a read never holds a connection while it waits for another. The others make them in order.
    /// </summary>
    async ValueTask TogetherAsync(IReadOnlyList<Func<IQueryStore, Task>> reads, CancellationToken cancellationToken)
    {
        foreach (var read in reads)
        {
            await read(this).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// What a full path in a site and locale matches among the published routes, in order: a canonical route (a full
    /// path, or the longest anchor prefix and the rest below it), a fallback route, a manual redirect, a redirect from
    /// route history, then the longest prefix redirect. Expired redirects don't match. A preview stack's own routes come
    /// from <see cref="FindDraftRouteHoldersAsync"/> first; the query engine combines the two.
    /// </summary>
    ValueTask<RouteMatch?> FindRouteAsync(string siteId, string locale, string path, DateTimeOffset now, CancellationToken cancellationToken, bool together = false);

    /// <summary>
    /// The redirects other locales of a site have at a full path, by <see cref="FindRouteAsync"/>'s rules for redirects within
    /// a locale, the locales in the order given, in one statement: what a path that names one locale may still have from
    /// another after the site's default locale or URL strategy changed.
    /// </summary>
    ValueTask<IReadOnlyList<RouteMatch>> FindRedirectsAsync(string siteId, IReadOnlyList<string> locales, string path, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary><see cref="FindRouteAsync"/> for many paths, each in its locale, in a constant number of statements (one read on SQLite): what each matches, in their order.</summary>
    ValueTask<IReadOnlyList<RouteMatch?>> FindRoutesAsync(string siteId, IReadOnlyList<(string Locale, string Path)> paths, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary><see cref="FindRedirectsAsync(string, IReadOnlyList{string}, string, DateTimeOffset, CancellationToken)"/> for many paths, each in locales of its own.</summary>
    ValueTask<IReadOnlyList<IReadOnlyList<RouteMatch>>> FindRedirectsAsync(string siteId, IReadOnlyList<(IReadOnlyList<string> Locales, string Path)> paths, DateTimeOffset now,
        CancellationToken cancellationToken);

    /// <summary>
    /// The stack's overlap in a site: entries that more than one of its layers drafts or records a change of (with a document
    /// of them or not), pages drafted in one layer whose tree parent has a canonical draft route in another, pages drafted in one
    /// layer that another derives a route for from a page it moves, mounted pages in one layer under a mount another moves, and
    /// drafted entries of <paramref name="mountSettings"/> (the types that say where a mount is), which come first: the page they
    /// point to may have another address in the stack than in their layer (ADR 0013). One indexed query over the layers' rows.
    /// </summary>
    ValueTask<IReadOnlyList<Guid>> FindStackOverlapAsync(Query.StackSource stack, string siteId, IReadOnlyCollection<string> mountSettings, CancellationToken cancellationToken);

    /// <summary>The entries with a canonical draft route at a full path in one of the stack's layers, highest layer first.</summary>
    ValueTask<IReadOnlyList<Guid>> FindDraftRouteHoldersAsync(Query.StackSource stack, string siteId, string locale, string path, CancellationToken cancellationToken);

    /// <summary>
    /// A tree page's ancestors (and the page itself with <paramref name="includeSelf"/>), root first, as stubs in the first
    /// of <paramref name="locales"/>: those with a document in one of them (the first that has one), with its visibility,
    /// and its URL: the document's own canonical route in its locale, or with <paramref name="hostUrls"/> (a site with a
    /// host per locale) the fallback route in the first locale when the document is from a later one. A stack reads the
    /// drafted parents of its layers.
    /// </summary>
    ValueTask<IReadOnlyList<BreadcrumbRow>> GetBreadcrumbsAsync(Query.ReadSource source, string siteId, IReadOnlyList<string> locales, Guid entryId, bool includeSelf,
        bool hostUrls, CancellationToken cancellationToken);

    /// <summary>
    /// For each id, the entry's type and site and its document in the first locale of <paramref name="locales"/> (the
    /// reading locale's reading chain) that has one, in the site or shared: what reference stubs and shared components
    /// are expanded from. With <paramref name="urls"/> (the locale read in, on a site with a host per locale), a document
    /// from another locale takes the reading locale's fallback route when it has one the reader may see, else its own
    /// canonical URL in its locale. The documents of <paramref name="whole"/> (null for every id) come whole (or cut by
    /// <paramref name="fields"/> when given), the others cut to what a stub shows (<see cref="ReferencedRow.Whole"/>): a
    /// menu of fifty links doesn't read fifty pages.
    /// </summary>
    ValueTask<IReadOnlyList<ReferencedRow>> GetReferencedAsync(Query.ReadSource source, string siteId, IReadOnlyList<string> locales, IReadOnlyCollection<Guid> ids,
        IReadOnlyCollection<Guid>? whole, ReadLocaleUrls? urls, CancellationToken cancellationToken, Query.DocumentFieldCut? fields = null);

    /// <summary>
    /// Whether a document of an asset, in any locale of the site (or shared), holds a file as the source sees it: what a preview's
    /// asset URL is checked against each time it is asked for (docs/spec/07-frontend.md#images-in-a-preview).
    /// </summary>
    ValueTask<bool> ShowsAssetFileAsync(Query.ReadSource source, string siteId, Guid assetId, string sha256, CancellationToken cancellationToken);

    /// <summary>
    /// Pages' URLs on a locale's host (a site with a host per locale), for entries read from another locale's document:
    /// the URL that host serves each at (its canonical route in the locale, else its fallback route there), when the reader
    /// sees the document it serves. Entries without one are left out.
    /// </summary>
    ValueTask<IReadOnlyList<LocaleUrlRow>> GetUrlsInLocaleAsync(Query.ReadSource source, string siteId, IReadOnlyCollection<Guid> ids, ReadLocaleUrls urls,
        CancellationToken cancellationToken);

    /// <summary>A listing: the query engine's plan compiled to one SQL query (and one more with <c>count</c>).</summary>
    ValueTask<Query.DocumentPage> QueryDocumentsAsync(Query.DocumentQuery query, CancellationToken cancellationToken);

    /// <summary>How many of a listing's entries have each value of a field, the largest counts first (one more than the limit).</summary>
    ValueTask<IReadOnlyList<Query.ValueCountRow>> CountValuesAsync(Query.ValueCountQuery query, CancellationToken cancellationToken);

    /// <summary>
    /// The entries whose published canonical routes in a site hang off the given anchor rows (a mount or a reference
    /// prefix): what the change feed reports when an anchor moves, since their URLs moved with it. In id order, after
    /// <paramref name="after"/>, at most <paramref name="limit"/>.
    /// </summary>
    ValueTask<IReadOnlyList<Guid>> GetEntriesBelowAnchorsAsync(string siteId, IReadOnlyCollection<Guid> anchorIds, Guid? after, int limit, CancellationToken cancellationToken);

    /// <summary>
    /// What the change feed reports of each entry: its type, its site, and the visibility of its document in each of the
    /// locales where it has one in the site (or shared). Entries that don't exist are left out. Documents aren't read.
    /// </summary>
    ValueTask<IReadOnlyDictionary<Guid, Query.FeedState>> GetFeedStatesAsync(Query.ReadSource source, string siteId, IReadOnlyCollection<Guid> ids, IReadOnlyList<string> locales,
        CancellationToken cancellationToken);

    /// <summary>
    /// A page of a navigation tree (docs/spec/06-api.md#trees): the root page (the site's first top-level page live in the
    /// locale and visible to the reader when <see cref="Query.TreeQuery.Root"/> is null) and its descendants down to
    /// <see cref="Query.TreeQuery.Depth"/> levels, in depth-first pre-order with siblings by sort key and then id, from
    /// <see cref="Query.TreeQuery.After"/>. Pages not live in the locale, or hidden from the reader, are left out with
    /// their descendants. Each item says exactly whether it has a child live in the locale that the reader sees. At most
    /// <see cref="Query.TreeQuery.Limit"/> items; fewer when the work budget (hidden pages stepped over) runs out first.
    /// <see cref="TreePage.Next"/> is where the next page starts (null at the end). One snapshot for the walk, the
    /// documents (in the locale) and the tree's version. A stack resolves its layers' tree rows once and merges them with
    /// the published index in order on every read of a page's children.
    /// </summary>
    ValueTask<TreePage> GetTreePageAsync(Query.TreeQuery query, CancellationToken cancellationToken);

    /// <summary>A site's singleton of a type (and key) in the first locale of the chain that has its document, cut by <paramref name="fields"/> when given.</summary>
    ValueTask<Query.DocumentHit?> GetSingletonAsync(Query.ReadSource source, string siteId, string type, string key, IReadOnlyList<string> chain, CancellationToken cancellationToken,
        Query.DocumentFieldCut? fields = null);

    /// <summary>
    /// A page of a site's canonical routes (full paths) as the source sees them, by locale and then entry id (one index
    /// range: the canonical route by entry), after <paramref name="after"/>, for sitemaps and static builds. Fallback
    /// routes are left out, and routes whose document the reader can't see.
    /// </summary>
    ValueTask<IReadOnlyList<SitemapRow>> ListRoutesAsync(Query.ReadSource source, string siteId, string? locale, (string Locale, Guid EntryId)? after, int limit,
        IReadOnlyCollection<string>? visibility, CancellationToken cancellationToken);

    /// <summary>Full-text search: documents matching a query in a locale, best first (rank, then id), paged by keyset.</summary>
    ValueTask<Query.DocumentPage> SearchAsync(Query.SearchQuery query, CancellationToken cancellationToken);

    /// <summary>
    /// Brings the search documents of entries (every entry with null) in line with their published documents: each
    /// published document's search vector is computed from its title (weight A), its searchable fields and the published
    /// titles of the entries its searchable references lead to, the text its snippets are excerpted from is kept with it
    /// (<see cref="Query.SearchSections"/>), and search documents without a published document any more are removed. The
    /// same for their draft documents in every layer (<c>draft_search_documents</c>, entries.search; a tombstone has none).
    /// Idempotent.
    /// </summary>
    ValueTask IndexSearchDocumentsAsync(IReadOnlyCollection<Guid>? ids, Query.SearchRules fields, DateTimeOffset now,
        CancellationToken cancellationToken);

    /// <summary>
    /// The entries whose draft documents or latest unpublished versions reference any of <paramref name="targets"/>
    /// (<c>reference_index</c> rows that are <c>draft</c>, or <c>latest</c> and not <c>published</c>), distinct and in
    /// id order. The cache tags of a target's event name only its published referrers; this finds the rest.
    /// </summary>
    ValueTask<IReadOnlyList<Guid>> FindDraftReferrersAsync(IReadOnlyCollection<Guid> targets, CancellationToken cancellationToken);

    /// <summary>
    /// The entries drafted under any of <paramref name="parents"/> in any layer: a tree page's parent in its draft
    /// document, and an unplaced shared-draft page's place. A visibility change re-projects those drafts without an
    /// event naming them.
    /// </summary>
    ValueTask<IReadOnlyList<Guid>> FindDraftChildrenAsync(IReadOnlyCollection<Guid> parents, CancellationToken cancellationToken);

    /// <summary>
    /// Among these entries, the ones whose published or draft search documents' <c>referenced_titles</c> hash is
    /// missing or differs from what their documents' searchable references resolve to now (the titles of the targets'
    /// published documents). A missing search document counts as missing.
    /// </summary>
    ValueTask<IReadOnlyList<Guid>> FindOutdatedReferencedTitlesAsync(IReadOnlyCollection<Guid> ids, Query.SearchRules fields, CancellationToken cancellationToken);

    /// <summary>
    /// The entries among these whose search document is missing, or has a snippet text made from another version of their published
    /// document (its etag). A move carries the texts of the pages below along, except of one the indexer was writing just then.
    /// </summary>
    ValueTask<IReadOnlyList<Guid>> FindOutdatedSnippetTextsAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);

    /// <summary>
    /// Rebuilds every search document when the locales' text-search configurations (<c>locales.fts_config</c>) differ
    /// from those the search documents were last built with (recorded in <c>system_keys</c> as <c>search.fts</c>), and
    /// records them. True when it rebuilt.
    /// </summary>
    /// <summary>Removes the draft search documents of these layers (changesets) whose draft documents are gone (a changeset published or abandoned).</summary>
    ValueTask PruneDraftSearchDocumentsAsync(IReadOnlyCollection<Guid> layers, CancellationToken cancellationToken);

    ValueTask<bool> RebuildSearchIfConfigurationChangedAsync(Query.SearchRules fields, DateTimeOffset now,
        CancellationToken cancellationToken);

    /// <summary>A secret the system keeps for itself (32 random bytes made on first use), the same for every replica.</summary>
    ValueTask<byte[]> GetSystemKeyAsync(string name, CancellationToken cancellationToken);

    /// <summary>A secret the system keeps for itself, or null when it hasn't been made: a read alone.</summary>
    ValueTask<byte[]?> FindSystemKeyAsync(string name, CancellationToken cancellationToken);
}

/// <summary>The names of the secrets the system keeps for itself (<see cref="IQueryStore.GetSystemKeyAsync"/>).</summary>
internal static class SystemKeys
{
    public const string MediaSigning = "media.signing";

    public const string QueryCursor = "query.cursor";

    /// <summary>For <c>entries.whereUsed</c>.</summary>
    public const string AuthoringCursor = "authoring.cursor";

    /// <summary>What a site-only host reads with: the host that manages the database makes them at startup, as the other can't.</summary>
    public static IReadOnlyList<string> Shared { get; } = [MediaSigning, QueryCursor];
}

/// <summary>
/// An item of a tree page: the page, its parent, its depth below the walk's root, whether it has a child live in the
/// locale that the reader sees, and its document in the locale (null when the walk saw it and the document didn't come
/// back, which one snapshot rules out).
/// </summary>
public sealed record TreeItemRow(Guid EntryId, Guid? ParentId, int Depth, bool HasChildren, Query.DocumentHit? Document);

/// <summary>
/// A page of a tree walk: its items in pre-order, where the next page starts (null at the end), and the tree's version
/// (changes whenever the locale's tree or routes may have; a stack's adds its layers' tree rows).
/// </summary>
public sealed record TreePage(IReadOnlyList<TreeItemRow> Items, Query.TreePosition? Next, string Version);

/// <summary>A canonical route as a sitemap lists it.</summary>
public sealed record SitemapRow(string Locale, string Path, Guid EntryId, string Type, DateTimeOffset LastModified);

/// <summary>An anchor's prefix redirect: a path the anchor had, when it left it, and when the redirect ends.</summary>
public sealed record AnchorPrefixRedirect(Guid AnchorId, string Path, DateTimeOffset CreatedAt, DateTimeOffset? ExpiresAt);

/// <summary>A tree page whose path in a site and locale changes, and the pages whose subtrees move on their own.</summary>
public sealed record SubtreeMove(Guid EntryId, string SiteId, string Locale, string OldPath, string NewPath)
{
    public IReadOnlyCollection<Guid> Excluding { get; init; } = [];
}

/// <summary>A stored descendant of a moving tree page: its materialised tree path, its new full path, and who holds that path now.</summary>
public sealed record MovedDescendant(Guid EntryId, string TreePath, string NewPath, Guid? Holder);

/// <summary>
/// The most connections this process opens to the database: its <see cref="Operations"/> and <see cref="Reads"/> (Query
/// API) pools and <see cref="Other"/> connections outside them (the wake-up listener), beside the server's
/// <c>max_connections</c> (<see cref="ServerMax"/>) less the slots it keeps for superusers (<see cref="Reserved"/>).
/// <see cref="Exceeds"/> means a burst can make the server refuse connections, to this process and to anything else.
/// </summary>
public sealed record ConnectionBudget(int Operations, int Reads, int Other, int ServerMax, int Reserved)
{
    public bool Exceeds => Operations + Reads + Other > ServerMax - Reserved;
}

/// <summary>A storage provider's own findings on its database (<c>sqlite</c>: backups, the file and where it is; either: a schema newer than the host's).</summary>
public sealed record StorageStatus(string Provider, IReadOnlyList<StorageFinding> Findings);

/// <summary>
/// One finding, as <c>aronia doctor</c> prints it: the check's name, <c>ok</c>, <c>info</c> or <c>warning</c>, the message, and what to
/// do about it. Anyone who may read <c>system.status</c> sees it, so it names no folder of the server.
/// </summary>
public sealed record StorageFinding(string Check, string Status, string Message, string? Fix);

/// <summary>
/// An operation's turn to wait for every entry's lock (<see cref="IStorage.WaitForEntriesAsync"/>), passed to the next
/// <see cref="IStorage.BeginAsync(EntriesTurn?, CancellationToken)"/>. Disposing it gives it back; it can be disposed more than once.
/// </summary>
public abstract class EntriesTurn : IDisposable
{
    public void Dispose()
    {
        Release();
        GC.SuppressFinalize(this);
    }

    /// <summary>Gives the turn back, once.</summary>
    protected abstract void Release();
}
