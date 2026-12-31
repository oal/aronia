using System.Text.Json.Nodes;
using Aronia.Operations;
using Aronia.Problems;

namespace Aronia.Storage;

/// <summary>A content-addressed file (<c>blobs</c>): its SHA-256 (lowercase hex), size, sniffed media type, where the blob store keeps it, and what probing found.</summary>
public sealed record BlobRow(
    string Sha256,
    long Size,
    string MediaType,
    string StorageKey,
    int? Width,
    int? Height,
    double? Duration,
    JsonObject Metadata,
    DateTimeOffset CreatedAt,
    ActorRef? CreatedBy);

/// <summary>A cached derived image (<c>transform_cache</c>).</summary>
public sealed record TransformRow(string BlobSha256, string ParamsHash, string Params, string StorageKey, string MediaType, long Size, DateTimeOffset CreatedAt, DateTimeOffset LastUsedAt)
{
    /// <summary>Rendered by <c>transforms.avif</c> for a preset: kept by <c>transforms.cleanup</c> (removed with its blob).</summary>
    public bool Pregenerated { get; init; }
}

/// <summary>A render waiting to be generated in the background (an AVIF the budget had no room for): the blob, the render's key and canonical form, and the render itself.</summary>
public sealed record QueuedTransformRow(string BlobSha256, string ParamsHash, string Params, JsonObject Request, DateTimeOffset QueuedAt, int Attempts)
{
    /// <summary>Queued by the preset sweep (rendered after the renders requests queued).</summary>
    public bool Preset { get; init; }
}

/// <summary>A published image asset: its entry and its blob field as published.</summary>
public sealed record PublishedImageRow(Guid EntryId, JsonObject File);

/// <summary>A run of a declared job (<c>job_runs</c>).</summary>
public sealed record JobRunRow(
    Guid Id,
    string Job,
    string ConcurrencyKey,
    string Trigger,
    string State,
    ActorRef? Actor,
    int Attempts,
    DateTimeOffset NotBefore,
    DateTimeOffset? LeaseUntil,
    DateTimeOffset? StartedAt,
    DateTimeOffset? HeartbeatAt,
    DateTimeOffset? FinishedAt,
    JsonNode? Result,
    string? Error,
    DateTimeOffset CreatedAt)
{
    /// <summary>The run's input (a job with typed input; null for none), shown only to holders of <c>jobs.run</c>.</summary>
    public JsonNode? Input { get; init; }

    /// <summary>The key that deduplicates runs queued from code: one run of the job per key waits to start.</summary>
    public string? Key { get; init; }
}

/// <summary>How a run was queued: by its schedule, by hand (<c>jobs.run</c>), or from code (<c>IJobQueue</c>, or work a request left).</summary>
public static class JobRunTriggers
{
    public const string Schedule = "schedule";
    public const string Manual = "manual";
    public const string Code = "code";
}

public static class JobRunStates
{
    public const string Queued = "queued";
    public const string Running = "running";
    public const string Succeeded = "succeeded";
    public const string Failed = "failed";
}

/// <summary>A webhook (<c>webhooks</c>): where to send which events, signed with its secret.</summary>
public sealed record WebhookRow(
    Guid Id,
    string Name,
    string Kind,
    string Source,
    string Url,
    IReadOnlyList<string> Events,
    IReadOnlyList<string> Sites,
    IReadOnlyList<string> Types,
    IReadOnlyList<string> Locales,
    JsonObject Headers,
    string Secret,
    bool Enabled,
    int Failures,
    string? DisabledReason,
    DateTimeOffset CreatedAt,
    ActorRef? CreatedBy,
    DateTimeOffset UpdatedAt)
{
    /// <summary><c>document</c>: deliveries carry the document the event is about (an events webhook on entry events); null: ids only.</summary>
    public string? Include { get; init; }

    /// <summary>The Query API's <c>where</c> (JSON form) a document must match for the event to be delivered.</summary>
    public JsonObject? Where { get; init; }

    /// <summary>The Query API's <c>select</c> that shapes the document's body.</summary>
    public string? Select { get; init; }

    /// <summary>
    /// <c>public</c>: deliveries carry what the public may read (M20-B): a restricted entry's events go with ids only
    /// (<c>documentWithheld</c>), and fields with a visibility are left out of the bodies. Null: what the reader may read.
    /// </summary>
    public string? Visibility { get; init; }

    /// <summary>
    /// Whose rights read documents: the actor who last saved the webhook's settings through the API, checked again at
    /// dispatch (<c>StoredActors.RecheckAsync</c>). Null for a webhook from configuration (code: it reads as the system).
    /// </summary>
    public Actor? Reader { get; init; }

    /// <summary>Why the last delivery went out without its document (<c>documentWithheld</c>), until one is read again.</summary>
    public string? DocumentWarning { get; init; }

    public DateTimeOffset? DocumentWarningAt { get; init; }

    /// <summary>When its current run of failed attempts began (null while its last attempt succeeded); read only, the store keeps it.</summary>
    public DateTimeOffset? FailingSince { get; init; }
}

/// <summary>One delivery of one message to one webhook (<c>webhook_deliveries</c>).</summary>
public sealed record DeliveryRow(
    Guid Id,
    Guid WebhookId,
    string MessageId,
    Guid? EventId,
    string Type,
    JsonObject Payload,
    string State,
    int Attempts,
    DateTimeOffset NextAttemptAt,
    DateTimeOffset? LeaseUntil,
    int? LastStatus,
    string? LastResponse,
    string? LastError,
    DateTimeOffset CreatedAt,
    DateTimeOffset? DeliveredAt)
{
    /// <summary>The key of whose rights read the document the delivery carries (<c>WebhookDocuments.ReaderKey</c>); null for none.</summary>
    public string? Reader { get; init; }
}

public static class DeliveryStates
{
    public const string Pending = "pending";
    public const string Sending = "sending";
    public const string Succeeded = "succeeded";
    public const string Dead = "dead";
}

/// <summary>What <see cref="IPlatformStore.GetStackEventsAsync"/> read of a preview stack's events.</summary>
/// <param name="Position">The highest position among them, 0 when there is none. A write can commit after one with a higher position, so this alone doesn't tell what is new.</param>
/// <param name="Cursor">
/// Which events the read could see, for a later read to compare with; opaque outside the storage. It goes in URLs, so it is made of
/// characters they take as they are, and is never longer than <see cref="MaxCursorLength"/>: where it would be, it counts some events the
/// read saw as new to it, never the other way round.
/// </param>
/// <param name="Changed">Whether there are events the read at the given cursor couldn't see; false without one.</param>
/// <param name="Exact">The cursor without that bound, for a reader that keeps it to itself.</param>
public sealed record StackEvents(long Position, string Cursor, bool Changed, string Exact)
{
    /// <summary>The longest cursor a read gives out, and takes from outside.</summary>
    public const int MaxCursorLength = 1000;

    /// <summary>What a storage answers a cursor it can't read.</summary>
    public static ProblemException BadCursor() =>
        Fail.Usage(UsageReason.BadCursor, "'since' (or Last-Event-ID) isn't a cursor this host's preview gave out.",
            "Pass the preview session's cursor, or the id of the stream's last event, unchanged. Without one the stream starts now.");
}

/// <summary>What the platform keeps besides content: blobs, derived images, jobs, webhooks and their deliveries, and retention.</summary>
public interface IPlatformStore
{
    // Blobs

    ValueTask<BlobRow?> GetBlobAsync(string sha256, CancellationToken ct);

    /// <summary>
    /// The events that can change what a preview stack shows: shared drafts and publishing (no changeset) or one of the
    /// stack's changesets. <paramref name="since"/> is the <see cref="StackEvents.Cursor"/> of an earlier read, and what this
    /// answers as changed is what that read couldn't see, however its events are numbered. One the storage can't read is refused (<c>badCursor</c>).
    /// </summary>
    ValueTask<StackEvents> GetStackEventsAsync(IReadOnlyCollection<Guid> changesets, string? since, CancellationToken ct);

    /// <summary>The blob stored for an upload whose bytes had this SHA-256 before they were changed (a location stripped).</summary>
    ValueTask<BlobRow?> GetBlobBySourceAsync(string sourceSha256, CancellationToken ct);

    /// <summary>Blobs by SHA-256, locked against the collector until the transaction ends (for writes that reference them).</summary>
    ValueTask<IReadOnlyList<BlobRow>> GetBlobsAsync(IReadOnlyCollection<string> sha256s, CancellationToken ct);

    /// <summary>Blobs by SHA-256 without locking them, for a read-only operation (such as <c>plans.check</c>).</summary>
    ValueTask<IReadOnlyList<BlobRow>> GetBlobsForReadAsync(IReadOnlyCollection<string> sha256s, CancellationToken ct);

    /// <summary>Records a blob; false when it was there already (content-addressed: the same bytes are stored once).</summary>
    ValueTask<bool> InsertBlobAsync(BlobRow blob, CancellationToken ct);

    /// <summary>
    /// Notes that a blob's bytes were uploaded again, which starts its grace period over, and keeps the collector from it until
    /// the transaction ends; false when the collector removed it meanwhile (no blob has this file any more).
    /// </summary>
    ValueTask<bool> TouchBlobAsync(string sha256, string storageKey, DateTimeOffset at, CancellationToken ct);

    /// <summary>
    /// Blobs a sync recorded without their bytes (<c>metadata.fallthrough</c>) that the asset it recorded them for references
    /// (a version, draft or conflict marker of that entry names the hash), from <paramref name="source"/> or any, after
    /// <paramref name="after"/> in SHA-256 order: what <c>sync.fetchFiles</c> pages through. One nothing references is the
    /// collector's, not fetched.
    /// </summary>
    ValueTask<IReadOnlyList<BlobRow>> ListFallthroughBlobsAsync(string? source, string after, int limit, CancellationToken ct);

    /// <summary>How many blobs <see cref="ListFallthroughBlobsAsync"/> would list from every source.</summary>
    ValueTask<long> CountFallthroughBlobsAsync(CancellationToken ct);

    /// <summary>
    /// Forgets where a blob falls through to once its bytes are in the blob store under <paramref name="storageKey"/>; false when
    /// the row is gone or has another key now.
    /// </summary>
    ValueTask<bool> ForgetFallthroughAsync(string sha256, string storageKey, CancellationToken ct);

    /// <summary>Blobs last uploaded before <paramref name="before"/> that no version, draft or change of any entry references.</summary>
    ValueTask<IReadOnlyList<BlobRow>> ListUnreferencedBlobsAsync(DateTimeOffset before, int limit, CancellationToken ct);

    /// <summary>
    /// Removes a blob's row and its cached transforms', and records their files as removed (<see cref="ListRemovedFilesAsync"/>),
    /// when the blob is still unreferenced and last uploaded before <paramref name="before"/>; false otherwise. The file of a
    /// blob that falls through to a sync source is recorded pending: a fetch that began earlier may still put it.
    /// </summary>
    ValueTask<bool> DeleteUnreferencedBlobAsync(string sha256, DateTimeOffset before, DateTimeOffset at, CancellationToken ct);

    // Removed files

    /// <summary>Records a file no row names (any more), for the next job that deletes removed files.</summary>
    ValueTask AddRemovedFileAsync(string sha256, string storageKey, DateTimeOffset at, CancellationToken ct);

    /// <summary>
    /// Records a key somebody may still be putting a file under, which the collector leaves alone until its grace passes: an
    /// upload's, before its transaction writes its row (forgotten when the row commits), or one a blob that falls through to
    /// a sync source had, which a fetch may be about to put.
    /// </summary>
    ValueTask AddPendingRemovedFileAsync(string sha256, string storageKey, DateTimeOffset at, CancellationToken ct);

    /// <summary>
    /// Files waiting to be deleted from the blob store, by storage key after <paramref name="after"/>. One that a blob or a
    /// transform has now is forgotten instead: only a host from before storage keys were unique takes a key again. A pending
    /// file is only listed once it was recorded before <paramref name="pendingBefore"/> (its grace passed).
    /// </summary>
    ValueTask<IReadOnlyList<string>> ListRemovedFilesAsync(string after, int limit, DateTimeOffset pendingBefore, CancellationToken ct);

    /// <summary>Forgets removed files that are gone from the blob store.</summary>
    ValueTask ForgetRemovedFilesAsync(IReadOnlyCollection<string> storageKeys, CancellationToken ct);

    /// <summary>
    /// An asset's published <c>file</c> value (the same in every locale: the field is invariant), with the entry's type and
    /// whether any of its documents is restricted (an effective visibility that isn't <c>public</c>: its file needs a signed
    /// URL, M20-C); null when it isn't published.
    /// </summary>
    ValueTask<(string Type, JsonObject? File, bool Restricted)?> GetPublishedFileAsync(Guid entryId, CancellationToken ct);

    // The transform cache

    ValueTask<TransformRow?> GetTransformAsync(string sha256, string paramsHash, CancellationToken ct);

    /// <summary>
    /// Records a render and returns the storage key the cache has for it: the render's own, another's when one was kept before
    /// it, or null when its blob is gone (nothing is recorded).
    /// </summary>
    ValueTask<string?> InsertTransformAsync(TransformRow transform, CancellationToken ct);

    /// <summary>
    /// Points a blob's row at the file an upload put under <paramref name="storageKey"/> (repairing one whose file was
    /// missing or replacing another upload's while keeping the old key to be removed); false when the row isn't there with
    /// <paramref name="oldStorageKey"/> any more.
    /// </summary>
    ValueTask<bool> ReplaceBlobFileAsync(string sha256, string oldStorageKey, string storageKey, DateTimeOffset at, CancellationToken ct);

    /// <summary>Gives a cached transform whose file is missing another file; false when it isn't there with <paramref name="missing"/> any more.</summary>
    ValueTask<bool> ReplaceTransformFileAsync(string sha256, string paramsHash, string missing, string storageKey, CancellationToken ct);

    /// <summary>Marks a cached transform used (only when its last use is older than <paramref name="olderThan"/>, so hits stay cheap).</summary>
    ValueTask TouchTransformAsync(string sha256, string paramsHash, DateTimeOffset at, DateTimeOffset olderThan, CancellationToken ct);

    /// <summary>
    /// Removes up to <paramref name="limit"/> cached transforms unused since <paramref name="before"/>, oldest first, except
    /// pregenerated ones, and records their files as removed; returns how many.
    /// </summary>
    ValueTask<int> DeleteTransformsUnusedSinceAsync(DateTimeOffset before, int limit, DateTimeOffset at, CancellationToken ct);

    /// <summary>Marks these cached renders pregenerated (a preset's: kept by the cleanup).</summary>
    ValueTask MarkTransformsPregeneratedAsync(IReadOnlyCollection<(string Sha256, string ParamsHash)> renders, CancellationToken ct);

    /// <summary>Which of these renders (blob and params hash) are in the transform cache, as <c>{sha256}/{paramsHash}</c>.</summary>
    ValueTask<IReadOnlySet<string>> GetCachedTransformsAsync(IReadOnlyCollection<(string Sha256, string ParamsHash)> renders, CancellationToken ct);

    /// <summary>Queues a render for the background, unless it is queued already or the queue holds <paramref name="max"/>; true when it queued it.</summary>
    ValueTask<bool> EnqueueTransformAsync(QueuedTransformRow transform, int max, CancellationToken ct);

    /// <summary>The oldest queued renders, those a request queued before the preset sweep's, locked for this transaction (others skip them).</summary>
    ValueTask<IReadOnlyList<QueuedTransformRow>> ClaimQueuedTransformsAsync(int limit, CancellationToken ct);

    /// <summary>Removes a queued render (done), or counts a failed attempt (removed after <paramref name="maxAttempts"/>).</summary>
    ValueTask FinishQueuedTransformAsync(string sha256, string paramsHash, bool done, int maxAttempts, CancellationToken ct);

    /// <summary>Published image assets (an image in their blob field), by entry id after <paramref name="after"/>.</summary>
    ValueTask<IReadOnlyList<PublishedImageRow>> ListPublishedImagesAsync(Guid? after, int limit, CancellationToken ct);

    // Jobs

    /// <summary>The jobs table: each declared job's next scheduled run.</summary>
    ValueTask<IReadOnlyDictionary<string, DateTimeOffset?>> GetJobSchedulesAsync(CancellationToken ct);

    /// <summary>Adds a job's row when missing (with its first run), and keeps an existing one.</summary>
    ValueTask EnsureJobAsync(string name, DateTimeOffset? firstRun, DateTimeOffset now, CancellationToken ct);

    /// <summary>A job's own state between runs (<c>jobs.state</c>; null when it keeps none).</summary>
    ValueTask<JsonObject?> GetJobStateAsync(string name, CancellationToken ct);

    /// <summary>Keeps a job's state for its next run (a job the scheduler registered; nothing otherwise).</summary>
    ValueTask SetJobStateAsync(string name, JsonObject? state, DateTimeOffset now, CancellationToken ct);

    /// <summary>
    /// Moves a due job's schedule to <paramref name="next"/>; true when this caller should queue the run: the slot was
    /// due and no scheduled run of the job that has never been attempted (<c>state = 'queued'</c> and
    /// <c>attempts = 0</c>) is waiting. A due slot with such a run moves the schedule on and returns false, so a slow
    /// job's slots don't pile up; a run waiting for a retry (<c>attempts &gt; 0</c>) doesn't skip the slot.
    /// </summary>
    ValueTask<bool> TakeScheduledSlotAsync(string name, DateTimeOffset now, DateTimeOffset? next, CancellationToken ct);

    /// <summary>
    /// Whether a run is runnable now under the same rules as <see cref="ClaimJobRunAsync"/> (a queued run that is due,
    /// or a running run whose lease has expired, and whose concurrency key is free). A read: nothing is claimed.
    /// </summary>
    ValueTask<bool> HasRunnableJobRunAsync(TimeProvider clock, CancellationToken ct, IReadOnlyCollection<string>? jobs = null);

    ValueTask InsertJobRunAsync(JobRunRow run, CancellationToken ct);

    /// <summary>Inserts the run unless one of its job is queued already (and not yet running); true when inserted.</summary>
    ValueTask<bool> InsertJobRunUnlessQueuedAsync(JobRunRow run, CancellationToken ct);

    /// <summary>
    /// Inserts a run with a <see cref="JobRunRow.Key"/>, unless a run of its job with that key waits to start (queued, never
    /// attempted): then that run is returned and nothing is inserted.
    /// </summary>
    ValueTask<(JobRunRow Run, bool Existing)> InsertKeyedJobRunAsync(JobRunRow run, CancellationToken ct);

    /// <summary>
    /// Claims the next runnable run (queued and due, or running with an expired lease) whose concurrency key has no other
    /// run under a live lease, with <c>FOR UPDATE SKIP LOCKED</c>: it becomes running, its attempts go up by one, and it holds a lease.
    /// As for <see cref="IOperationStore.ClaimRunAsync"/>, the lease begins when the claim gets to write, and what is runnable is decided as of when it asked.
    /// </summary>
    ValueTask<JobRunRow?> ClaimJobRunAsync(TimeProvider clock, TimeSpan lease, CancellationToken ct, IReadOnlyCollection<string>? jobs = null);

    /// <summary>Leases a run again from when the heartbeat gets to write (fenced by its attempts); false when the run isn't this claim's any more.</summary>
    ValueTask<bool> HeartbeatJobRunAsync(Guid id, int attempts, TimeProvider clock, TimeSpan lease, CancellationToken ct);

    /// <summary>Finishes (or requeues, when <paramref name="state"/> is queued) a run, fenced by its attempts.</summary>
    ValueTask<bool> FinishJobRunAsync(Guid id, int attempts, string state, JsonNode? result, string? error, DateTimeOffset at, DateTimeOffset? notBefore, CancellationToken ct);

    ValueTask<JobRunRow?> GetJobRunAsync(Guid id, CancellationToken ct);

    ValueTask<IReadOnlyList<JobRunRow>> ListJobRunsAsync(string? job, int limit, CancellationToken ct);

    /// <summary>Each job's latest run.</summary>
    ValueTask<IReadOnlyDictionary<string, JobRunRow>> GetLatestJobRunsAsync(CancellationToken ct);

    // Webhooks

    ValueTask InsertWebhookAsync(WebhookRow webhook, CancellationToken ct);

    ValueTask UpdateWebhookAsync(WebhookRow webhook, CancellationToken ct);

    /// <summary>Sets (or, with null, clears) each webhook's document warning, writing only those that change.</summary>
    ValueTask SetWebhookDocumentWarningsAsync(IReadOnlyDictionary<Guid, string?> warnings, DateTimeOffset at, CancellationToken ct);

    ValueTask<bool> DeleteWebhookAsync(Guid id, CancellationToken ct);

    ValueTask<WebhookRow?> GetWebhookAsync(Guid id, CancellationToken ct);

    ValueTask<WebhookRow?> GetWebhookByNameAsync(string name, CancellationToken ct);

    ValueTask<IReadOnlyList<WebhookRow>> ListWebhooksAsync(CancellationToken ct);

    /// <summary>Records deliveries as given: pending ones to send, or one already sent (a webhook's test) with what its attempt got. One the webhook already has (its message id) stays as it is.</summary>
    ValueTask InsertDeliveriesAsync(IReadOnlyList<DeliveryRow> deliveries, CancellationToken ct);

    /// <summary>Claims due deliveries (pending, or sending with an expired lease) with <c>FOR UPDATE SKIP LOCKED</c>: they become sending under a lease, attempts up by one.
    /// At most <paramref name="limit"/>, in the order they are due, whose payloads come to at most <paramref name="size"/> bytes of JSON; the first is claimed whatever its size.</summary>
    ValueTask<IReadOnlyList<DeliveryRow>> ClaimDeliveriesAsync(DateTimeOffset now, DateTimeOffset leaseUntil, int limit, long size, CancellationToken ct);

    /// <summary>Records an attempt's outcome, fenced by its attempts: succeeded, dead, or pending again at <paramref name="nextAttemptAt"/>.</summary>
    ValueTask<bool> CompleteDeliveryAsync(Guid id, int attempts, string state, int? status, string? response, string? error, DateTimeOffset nextAttemptAt, DateTimeOffset? deliveredAt, CancellationToken ct);

    ValueTask<DeliveryRow?> GetDeliveryAsync(Guid id, CancellationToken ct);

    ValueTask<IReadOnlyList<DeliveryRow>> ListDeliveriesAsync(Guid webhookId, int limit, CancellationToken ct);

    /// <summary>Sends a delivery again: pending now, its attempts kept (redelivery is a new attempt of the same message).</summary>
    ValueTask<bool> RequeueDeliveryAsync(Guid id, DateTimeOffset now, CancellationToken ct);

    /// <summary>
    /// Withholds the documents of deliveries read with other rights than <paramref name="reader"/>'s (<c>document</c> null,
    /// <c>documentReason</c> <c>documentWithheld</c>), a document without a recorded reader included: a webhook's undelivered
    /// ones (<paramref name="delivery"/> null) or one delivery. Returns how many changed.
    /// </summary>
    ValueTask<int> WithholdDeliveryDocumentsAsync(Guid webhookId, Guid? delivery, string? reader, CancellationToken ct);

    /// <summary>
    /// Counts a webhook's consecutive failures (or resets them on success); disables it when they reach
    /// <paramref name="threshold"/>. Returns true when this call disabled it.
    /// </summary>
    ValueTask<bool> RecordWebhookOutcomeAsync(Guid id, bool success, int threshold, TimeSpan period, string reason, DateTimeOffset at, CancellationToken ct);

    /// <summary>Notifies a wake channel (<see cref="WakeChannels"/>) when the transaction commits.</summary>
    ValueTask NotifyAsync(string channel, CancellationToken ct);

    // Retention

    /// <summary>Removes events of the <c>draft</c> retention class older than <paramref name="before"/>.</summary>
    ValueTask<long> PruneDraftEventsAsync(DateTimeOffset before, CancellationToken ct);

    ValueTask<long> PruneDeliveriesAsync(DateTimeOffset before, CancellationToken ct);

    /// <summary>Removes finished job runs older than <paramref name="before"/>.</summary>
    ValueTask<long> PruneJobRunsAsync(DateTimeOffset before, CancellationToken ct);

    /// <summary>Removes redirects from route history whose expiry passed.</summary>
    ValueTask<long> PruneExpiredRedirectsAsync(DateTimeOffset now, CancellationToken ct);

    // The ASP.NET Core Data Protection key ring (data_protection_keys), shared by every replica.

    /// <summary>Every stored key element, as XML, oldest first.</summary>
    ValueTask<IReadOnlyList<string>> GetDataProtectionKeysAsync(CancellationToken ct);

    /// <summary>Stores a key element under its friendly name (a name stored before keeps its first element).</summary>
    ValueTask InsertDataProtectionKeyAsync(string name, string xml, DateTimeOffset at, CancellationToken ct);

    /// <summary>
    /// Serialises the key ring's warm-up across replicas until the transaction ends (a transaction-scoped advisory lock):
    /// replicas starting together against an empty ring create one key, not one each.
    /// </summary>
    ValueTask AcquireDataProtectionLockAsync(CancellationToken ct);

    // The environment the database belongs to (M10-B)

    /// <summary>The database's environment identity, or null before a host stamped it.</summary>
    ValueTask<EnvironmentRow?> GetEnvironmentAsync(CancellationToken ct);

    /// <summary>Stamps the database with an environment identity unless it has one; returns the one it has afterwards.</summary>
    ValueTask<EnvironmentRow> StampEnvironmentAsync(EnvironmentRow environment, CancellationToken ct);

    /// <summary>Locks the identity row for this transaction (adopting), or null when there is none.</summary>
    ValueTask<EnvironmentRow?> LockEnvironmentAsync(CancellationToken ct);

    /// <summary>Writes an adopted identity (the row exists).</summary>
    ValueTask UpdateEnvironmentAsync(EnvironmentRow environment, CancellationToken ct);

    /// <summary>
    /// What a restored database brought that must not go out once it is adopted: webhooks made through the API are
    /// disabled (their URLs are the other environment's), deliveries not sent are dropped, the webhook consumer moves to
    /// the end of the log, queued or running job runs fail. Returns how many webhooks, deliveries and runs it touched.
    /// </summary>
    ValueTask<(int Webhooks, int Deliveries, int Runs, int RecoveryRequests)> QuietRestoredOutboundAsync(string reason, IReadOnlyList<string> outboundConsumers, DateTimeOffset now, CancellationToken ct);

    /// <summary>
    /// Drops the webhook deliveries not yet sent (pending, or sending under a lease): they end as dead with
    /// <paramref name="reason"/> as their last error, and are never sent. Returns how many.
    /// </summary>
    ValueTask<int> DropUnsentDeliveriesAsync(string reason, CancellationToken ct);

    // Environment sync (M10-B)

    /// <summary>Serialises syncs of one source (a transaction-scoped advisory lock: it assigns no transaction id, so entry locks may follow).</summary>
    ValueTask LockSyncSourceAsync(string name, CancellationToken ct);

    ValueTask<SyncSourceRow?> GetSyncSourceAsync(string name, CancellationToken ct);

    ValueTask<IReadOnlyList<SyncSourceRow>> ListSyncSourcesAsync(CancellationToken ct);

    ValueTask UpsertSyncSourceAsync(SyncSourceRow source, CancellationToken ct);

    /// <summary>
    /// Forgets every sync this environment applied (<c>system.reset</c>): each source's cursor, sync changeset and
    /// identity, the bases and conflicts kept per entry and the hashes recorded for review, so the next sync reads its
    /// source from the start as a first one does. The sources' configuration isn't stored here. Returns how many sources
    /// had state.
    /// </summary>
    ValueTask<int> ResetSyncStateAsync(CancellationToken ct);

    /// <summary>The base the last sync from <paramref name="source"/> left on each of these entries.</summary>
    ValueTask<IReadOnlyDictionary<Guid, SyncBaseRow>> GetSyncEntriesAsync(string source, IReadOnlyCollection<Guid> entries, CancellationToken ct);

    /// <summary>Records each entry's base (and clears a conflict the last sync left on it), unless a base recorded at a later time is already stored.</summary>
    ValueTask UpsertSyncEntriesAsync(string source, IReadOnlyCollection<(Guid Entry, SyncBaseRow Base)> entries, DateTimeOffset at, CancellationToken ct);

    /// <summary>Marks entries a sync left alone as conflicts (their base is kept), so a sync that takes the incoming side reads them again.</summary>
    ValueTask MarkSyncConflictsAsync(string source, IReadOnlyCollection<Guid> entries, DateTimeOffset at, CancellationToken ct);

    /// <summary>Clears the conflict marks of entries a sync has now written (their base follows when the changeset publishes).</summary>
    ValueTask ClearSyncConflictsAsync(string source, IReadOnlyCollection<Guid> entries, CancellationToken ct);

    /// <summary>The entries the last syncs from <paramref name="source"/> left as conflicts, at most <paramref name="limit"/>.</summary>
    ValueTask<IReadOnlyList<Guid>> GetSyncConflictsAsync(string source, int limit, CancellationToken ct);

    /// <summary>
    /// Records the hash, state and written item of these entries of a sync changeset, replacing only their rows.
    /// </summary>
    ValueTask UpsertSyncPendingBasesAsync(string source, Guid changeset, IReadOnlyCollection<(Guid Entry, SyncBaseRow Base)> entries, CancellationToken ct);

    /// <summary>The bases recorded for <paramref name="changeset"/> when it went to review (empty when none were).</summary>
    ValueTask<IReadOnlyDictionary<Guid, SyncBaseRow>> GetSyncPendingBasesAsync(string source, Guid changeset, CancellationToken ct);

    /// <summary>The bases recorded for these entries of <paramref name="changeset"/>.</summary>
    ValueTask<IReadOnlyDictionary<Guid, SyncBaseRow>> GetSyncPendingBasesAsync(string source, Guid changeset, IReadOnlyCollection<Guid> entries, CancellationToken ct);

    /// <summary>Forgets what was recorded for the source's changesets (once the changeset is settled).</summary>
    ValueTask DeleteSyncPendingBasesAsync(string source, CancellationToken ct);

    /// <summary>Forgets what was recorded for these entries of a source's changesets.</summary>
    ValueTask DeleteSyncPendingBasesAsync(string source, IReadOnlyCollection<Guid> entries, CancellationToken ct);

    /// <summary>Replaces a piece of text in the recorded sync bases' state wherever it occurs.</summary>
    ValueTask ReplaceSyncStateTextAsync(string from, string to, CancellationToken ct);
}

/// <summary>
/// A sync source as the target keeps it (<c>sync_sources</c>): the source environment, the cursor in its change feed applied
/// so far, and the sync changeset being written or waiting. <see cref="CaughtUp"/> is true when the last sync read the feed
/// to its end, whether that changeset is waiting or has already been published.
/// </summary>
public sealed record SyncSourceRow(string Name, string Direction, Guid? SourceId, string? SourceName, string? SourceKind, string? Cursor, Guid? PendingChangeset,
    bool CaughtUp, DateTimeOffset? LastSyncedAt, DateTimeOffset? LastPublishedAt, DateTimeOffset UpdatedAt);

/// <summary>A sync base: the published-state hash, and the published versions and non-value state it was recorded with (both null for bases recorded before they were). A pending base also keeps the sync item sync wrote, for telling it from a reviewer's further edit after a model change.</summary>
public sealed record SyncBaseRow(string Hash, string? State = null, string? Content = null)
{
    /// <summary>When the base was recorded: read from storage, or the published changeset's time for a settlement (null for an immediate write, which uses now).</summary>
    public DateTimeOffset? SyncedAt { get; init; }
}

/// <summary>
/// The environment a database belongs to (<c>environment</c>, docs/spec/11-dx-testing.md#environment-sync): an id of its
/// own, and the configured name and kind of the host that stamped (or adopted) it.
/// </summary>
public sealed record EnvironmentRow(Guid EnvironmentId, string Name, string Kind, DateTimeOffset CreatedAt)
{
    public DateTimeOffset? AdoptedAt { get; init; }

    public ActorRef? AdoptedBy { get; init; }

    /// <summary>The identity it had before it was adopted (id, name, kind).</summary>
    public JsonObject? AdoptedFrom { get; init; }
}

/// <summary>
/// Wakes worker loops when there is work (docs/spec/10-platform.md#event-log): <c>LISTEN/NOTIFY</c> in Postgres, so a
/// committed event or a queued job run is picked up at once; the loops still poll on their interval as the fallback.
/// </summary>
public interface IWakeSignals
{
    /// <summary>Completes when <paramref name="channel"/> is notified (<see cref="WakeChannels"/>); without a listener it never completes.</summary>
    Task WaitAsync(string channel, CancellationToken cancellationToken);
}

/// <summary>The channels worker loops wake on.</summary>
public static class WakeChannels
{
    /// <summary>Events were committed (every append notifies it).</summary>
    public const string Events = "aronia_events";

    /// <summary>A job run was queued.</summary>
    public const string Jobs = "aronia_jobs";

    /// <summary>Presence or a lease changed (a form reported or left, or a claim was taken, released or taken over).</summary>
    public const string Presence = "aronia_presence";
}

/// <summary>No listener: loops wake on their interval only.</summary>
public sealed class NoWakeSignals : IWakeSignals
{
    public Task WaitAsync(string channel, CancellationToken cancellationToken) => Task.Delay(Timeout.Infinite, cancellationToken);
}
