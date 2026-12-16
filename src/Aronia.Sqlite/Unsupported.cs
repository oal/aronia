using System.Text.Json.Nodes;
using Aronia.Events;
using Aronia.Operations;
using Aronia.Query;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Sqlite;

internal sealed partial class SqliteContentStore
{
    public ValueTask SetOriginalPublishedAtAsync(Guid id, DateTimeOffset? at, CancellationToken ct) => throw Unsupported();

    public ValueTask SetEntryVisibilityAsync(Guid id, string visibility, CancellationToken ct) => throw Unsupported();

    public ValueTask SetEffectiveVisibilityAsync(IReadOnlyCollection<(Guid Entry, string Visibility)> entries, CancellationToken ct) => throw Unsupported();

    public ValueTask SetSingletonKeyAsync(Guid id, string? key, CancellationToken ct) => throw Unsupported();

    public ValueTask<VersionRow?> GetLatestCheckpointAsync(Guid entryId, string locale, Guid? changesetId, CancellationToken ct) => throw Unsupported();

    public ValueTask<int> GetLastLayerPublishNumberAsync(Guid entryId, string locale, Guid? changesetId, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<Guid>> LockPrunableCheckpointsAsync(DateTimeOffset before, int limit, CancellationToken ct) => throw Unsupported();

    public ValueTask<int> DeleteCheckpointsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct) => throw Unsupported();

    public ValueTask<VersionRow?> GetVersionAsOfAsync(Guid entryId, string locale, DateTimeOffset at, CancellationToken ct) => throw Unsupported();

    public ValueTask<int> GetLastVersionNumberAsync(Guid entryId, string locale, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<DocumentStub>> GetDocumentStubsAsync(Guid entryId, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyDictionary<Guid, IReadOnlyList<DocumentKey>>> GetLiveDocumentsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct) => throw Unsupported();

    public ValueTask<Guid?> FindLiveDuplicateAsync(string type, string? siteId, string locale, string field, string valueJson, IReadOnlyCollection<Guid> except, CancellationToken ct) => throw Unsupported();

    public ValueTask ReplaceVersionReferencesAsync(Guid versionId, IReadOnlyList<ReferenceRow> rows, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<ReferenceRow>> GetPublishedReferencesToAsync(IReadOnlyCollection<Guid> entryIds, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<ReferenceRow>> GetReferencesFromAsync(Guid entryId, bool publishedOnly, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<ReferencePageRow>> GetReferencePageAsync(ReferencePageQuery query, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<ReferenceRow>> GetChangesetReferencesToAsync(Guid changesetId, Guid entryId, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<Guid>> GetEntriesCreatedInAsync(Guid changesetId, CancellationToken ct) => throw Unsupported();

    public ValueTask<bool> IsUnpublishedEntryHeldAsync(Guid entryId, CancellationToken ct) => throw Unsupported();

    public ValueTask PurgeUnpublishedEntryAsync(Guid entryId, CancellationToken ct) => throw Unsupported();

    public ValueTask<ChangesetRow?> GetChangesetForUpdateAsync(Guid id, CancellationToken ct) => throw Unsupported();

    public ValueTask LockAgentKeyAsync(string ownerKey, CancellationToken ct) => throw Unsupported();

    public ValueTask<ChangesetRow?> GetAgentChangesetAsync(string ownerKey, CancellationToken ct) => throw Unsupported();

    public ValueTask<int> CountAgentChangesetsAsync(string ownerKey, CancellationToken ct) => throw Unsupported();

    public ValueTask<ChangesetRow> EnsureAgentChangesetAsync(ChangesetRow create, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<Guid>> GetApprovedWithVoidedApprovalsAsync(CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<ChangesetReviewRow>> VoidRevokedApprovalsAsync(DateTimeOffset at, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<ChangesetReviewRow>> VoidLocalDeveloperApprovalsAsync(DateTimeOffset at, CancellationToken ct) => throw Unsupported();

    public ValueTask InsertReviewAsync(ChangesetReviewRow review, CancellationToken ct) => throw Unsupported();

    public ValueTask<ChangesetRow?> ClaimDueChangesetAsync(DateTimeOffset now, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<Guid>> GetChangesetPublishedEntriesAsync(Guid changesetId, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<VersionRow>> GetChangesetPublishedVersionsAsync(Guid changesetId, CancellationToken ct) => throw Unsupported();

    public ValueTask DeleteChangesAsync(Guid changesetId, Guid entryId, string? kind, CancellationToken ct) => throw Unsupported();

    public ValueTask DeleteChangesetAsync(Guid changesetId, CancellationToken ct) => throw Unsupported();

    public ValueTask DeletePlacementAsync(Guid entryId, CancellationToken ct) => throw Unsupported();

    public ValueTask<(long Entries, long LastEvent, long Events)> GetResetStateAsync(bool lockForReset, CancellationToken ct) => throw Unsupported();

    public ValueTask<long> ResetContentAsync(CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyDictionary<Guid, int>> CountDraftChildrenAsync(IReadOnlyList<Guid> parentIds, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<VisibilityTreeRow>> GetVisibilityTreeAsync(IReadOnlyCollection<Guid> roots, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<RouteRow>> GetAnchorsOfEntryAsync(Guid entryId, CancellationToken ct) => throw Unsupported();

    public ValueTask<bool> DeleteAnchorIfUnusedAsync(string siteId, string locale, string kind, string key, Guid? anchorEntry, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<Guid>> GetAnchoredEntriesAsync(string siteId, string locale, string key, Guid? anchorEntry, int limit, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<RouteRow>> FindAnchorsAtAsync(string siteId, string locale, string key, string path, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<(Guid Entry, string Remainder)>> FindAnchoredAtAsync(Guid anchorRouteId, IReadOnlyCollection<string> rests, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<(Guid Entry, string Remainder)>> FindAnchoredUnderAsync(Guid anchorRouteId, IReadOnlyCollection<string>? segments, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<(Guid Entry, string Path)>> FindPagesUnderAsync(string siteId, string locale, IReadOnlyCollection<string> segments, int limit, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<RouteRow>> GetRoutesBelowReferenceAsync(Guid anchorEntryId, CancellationToken ct) => throw Unsupported();

    public ValueTask<System.Text.Json.Nodes.JsonNode?> GetLayerFieldAsync(Guid layerId, Guid entryId, string siteId, string locale, string field, CancellationToken ct) => throw Unsupported();

    public ValueTask<bool> HasLayerDocumentAsync(Guid layerId, Guid entryId, CancellationToken ct) => throw Unsupported();

    public ValueTask<LeaseRow?> LockLeaseAsync(Guid entryId, string locale, Guid? changesetId, CancellationToken ct) => throw Unsupported();

    public ValueTask<bool> InsertLeaseAsync(LeaseRow lease, CancellationToken ct) => throw Unsupported();

    public ValueTask UpdateLeaseAsync(LeaseRow lease, CancellationToken ct) => throw Unsupported();

    public ValueTask DeleteLeaseAsync(Guid entryId, string locale, Guid? changesetId, CancellationToken ct) => throw Unsupported();

    public ValueTask<string?> GetRoutePathAsync(Guid entryId, string siteId, string locale, Guid? layer, CancellationToken ct) => throw Unsupported();

    public ValueTask<bool> IsRouteTakenAsync(string siteId, string locale, string path, Guid? layer, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<EntryEventRow>> ListEntryEventsAsync(Guid entryId, long? before, int limit, bool all, string actorId, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<EntrySearchRow>> SearchEntriesAsync(EntrySearchQuery query, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<Guid>> GetEntryIdsAsync(string type, EntryScope scope, Guid? after, int limit, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<Guid>> GetLivePagesAsync(string siteId, IReadOnlyCollection<string> types, Guid? after, int limit, CancellationToken ct) => throw Unsupported();

    public ValueTask<long> CountEntriesAsync(string type, EntryScope scope, CancellationToken ct) => throw Unsupported();

    public ValueTask<bool> HasStoredValuesAsync(string type, string jsonPath, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<Guid>> GetDuplicateValuesAsync(string type, string key, CancellationToken ct) => throw Unsupported();

    public ValueTask<bool> HasStoredFieldAsync(string type, string key, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<(Guid Entry, string Locale, string? ValueJson)>> GetPublishedValuesAsync(string type, string key, bool variants, Guid? after, int limit, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<(Guid Entry, string? Site, string? Key)>> GetSingletonCandidatesAsync(string type, string? keyField, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<(Guid Entry, string Type, Guid? Parent, string? ParentType)>> GetPlacementsAroundAsync(string type, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<Guid>> GetEntriesOutsideSitesAsync(string type, IReadOnlyCollection<string> sites, CancellationToken ct) => throw Unsupported();

    public ValueTask<(IReadOnlyList<Guid> Entries, int Count)> GetEntriesNamingGroupAsync(string group, int limit, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<string>> GetVisibilityValuesNamingAsync(string group, CancellationToken ct) => throw Unsupported();

    public ValueTask ReplaceVisibilityValueAsync(string from, string to, CancellationToken ct) => throw Unsupported();

    public ValueTask DropSearchDocumentsAsync(IReadOnlyCollection<string> types, CancellationToken ct) => throw Unsupported();

    public ValueTask RenameTokenGroupAsync(string from, string to, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<(VisibilityTreeRow Row, string? Site)>> GetVisibilityRowsAsync(string type, CancellationToken ct) => throw Unsupported();

    public ValueTask RenameTypeKeyAsync(string from, string to, CancellationToken ct) => throw Unsupported();

    public ValueTask PruneFieldAsync(string type, string key, CancellationToken ct) => throw Unsupported();

    public ValueTask PruneTypeAsync(string type, CancellationToken ct) => throw Unsupported();

    public ValueTask SetSingletonKeysAsync(IReadOnlyList<Guid> entries, IReadOnlyList<string?> keys, CancellationToken ct) => throw Unsupported();
}

internal sealed partial class SqliteSchemaStore
{
    public ValueTask DropFieldIndexAsync(string name, CancellationToken ct) => throw Unsupported();

    public ValueTask RecordContentMigrationAsync(string id, Guid changesetId, DateTimeOffset at, Aronia.Operations.ActorRef by, CancellationToken ct) => throw Unsupported();

    public ValueTask<Guid?> GetContentMigrationAsync(string id, CancellationToken ct) => throw Unsupported();

    public ValueTask PutSchemaApprovalAsync(SchemaApprovalRow approval, CancellationToken ct) => throw Unsupported();

    public ValueTask<SchemaApprovalRow?> GetSchemaApprovalAsync(string planHash, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<SchemaApprovalRow>> GetSchemaApprovalsFromAsync(string? fromHash, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<string>> AddGraphQLDocumentsAsync(IReadOnlyList<GraphQLDocumentRow> documents, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<GraphQLDocumentRow>> GetGraphQLDocumentsAsync(IReadOnlyCollection<string> ids, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<GraphQLDocumentRow>> ListGraphQLDocumentsAsync(int limit, (DateTimeOffset RegisteredAt, string Id)? after, CancellationToken ct) => throw Unsupported();
}

internal sealed partial class SqliteEventStore
{
    public ValueTask ClaimConsumerAsync(string consumer, CancellationToken ct) => throw Unsupported();

    public ValueTask<bool> DeleteConsumerAsync(string consumer, CancellationToken ct) => throw Unsupported();

    public ValueTask<LoggedEvent?> GetEventAsync(Guid id, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyDictionary<string, IReadOnlyDictionary<string, int>>> CountHandlerFailuresAsync(CancellationToken ct) => throw Unsupported();

    public ValueTask<int> MarkHandlerReplayAsync(string handler, Guid? eventId, DateTimeOffset now, CancellationToken ct) => throw Unsupported();

    public ValueTask<int> DeleteHandlerFailuresAsync(string handler, CancellationToken ct) => throw Unsupported();
}

internal sealed partial class SqliteOperationStore
{
    public ValueTask<IReadOnlyList<TokenRow>> ListTokensAsync(string? userId, int limit, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<byte[]>> RevokeTokenAsync(Guid id, DateTimeOffset at, CancellationToken ct) => throw Unsupported();

    public ValueTask InsertRunAsync(RunRow run, CancellationToken ct) => throw Unsupported();

    public ValueTask<RunRow?> GetRunAsync(Guid id, CancellationToken ct) => throw Unsupported();

    public ValueTask<RunRow?> LockRunAsync(Guid id, CancellationToken ct) => throw Unsupported();

    public ValueTask UpdateRunAsync(RunRow run, CancellationToken ct) => throw Unsupported();

    public ValueTask<bool> UpdateOwnedRunAsync(RunRow run, int attempts, CancellationToken ct) => throw Unsupported();

    public ValueTask<bool> HeartbeatRunAsync(Guid id, int attempts, DateTimeOffset leaseUntil, CancellationToken ct) => throw Unsupported();

    public ValueTask<int> PruneExpiredAsync(DateTimeOffset now, CancellationToken ct) => throw Unsupported();

    public ValueTask<int> CancelRunsOfAsync(string actorId, DateTimeOffset now, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<RunRow>> ListRunsAsync(string? actorId, int limit, CancellationToken ct) => throw Unsupported();
}

internal sealed partial class SqlitePlatformStore
{
    public ValueTask<long> LatestStackEventAsync(IReadOnlyCollection<Guid> changesets, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<BlobRow>> ListUnreferencedBlobsAsync(DateTimeOffset before, int limit, CancellationToken ct) => throw Unsupported();

    public ValueTask<bool> DeleteUnreferencedBlobAsync(string sha256, CancellationToken ct) => throw Unsupported();

    public ValueTask<(string Type, JsonObject? File, bool Restricted)?> GetPublishedFileAsync(Guid entryId, CancellationToken ct) => throw Unsupported();

    public ValueTask<TransformRow?> GetTransformAsync(string sha256, string paramsHash, CancellationToken ct) => throw Unsupported();

    public ValueTask InsertTransformAsync(TransformRow t, CancellationToken ct) => throw Unsupported();

    public ValueTask TouchTransformAsync(string sha256, string paramsHash, DateTimeOffset at, DateTimeOffset olderThan, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<TransformRow>> ListTransformsUnusedSinceAsync(DateTimeOffset before, int limit, CancellationToken ct) => throw Unsupported();

    public ValueTask MarkTransformsPregeneratedAsync(IReadOnlyCollection<(string Sha256, string ParamsHash)> renders, CancellationToken ct) => throw Unsupported();

    public ValueTask DeleteTransformAsync(string sha256, string paramsHash, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<TransformRow>> ListTransformsOfAsync(string sha256, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlySet<string>> GetCachedTransformsAsync(IReadOnlyCollection<(string Sha256, string ParamsHash)> renders, CancellationToken ct) => throw Unsupported();

    public ValueTask<bool> EnqueueTransformAsync(QueuedTransformRow t, int max, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<QueuedTransformRow>> ClaimQueuedTransformsAsync(int limit, CancellationToken ct) => throw Unsupported();

    public ValueTask FinishQueuedTransformAsync(string sha256, string paramsHash, bool done, int maxAttempts, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<PublishedImageRow>> ListPublishedImagesAsync(Guid? after, int limit, CancellationToken ct) => throw Unsupported();

    public ValueTask<JsonObject?> GetJobStateAsync(string name, CancellationToken ct) => throw Unsupported();

    public ValueTask SetJobStateAsync(string name, JsonObject? state, DateTimeOffset now, CancellationToken ct) => throw Unsupported();

    public ValueTask<bool> TakeScheduledSlotAsync(string name, DateTimeOffset now, DateTimeOffset? next, CancellationToken ct) => throw Unsupported();

    public ValueTask<(JobRunRow Run, bool Existing)> InsertKeyedJobRunAsync(JobRunRow run, CancellationToken ct) => throw Unsupported();

    public ValueTask<bool> InsertJobRunUnlessQueuedAsync(JobRunRow run, CancellationToken ct) => throw Unsupported();

    public ValueTask<JobRunRow?> GetJobRunAsync(Guid id, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<JobRunRow>> ListJobRunsAsync(string? job, int limit, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyDictionary<string, JobRunRow>> GetLatestJobRunsAsync(CancellationToken ct) => throw Unsupported();

    public ValueTask InsertWebhookAsync(WebhookRow w, CancellationToken ct) => throw Unsupported();

    public ValueTask UpdateWebhookAsync(WebhookRow w, CancellationToken ct) => throw Unsupported();

    public ValueTask SetWebhookDocumentWarningsAsync(IReadOnlyDictionary<Guid, string?> warnings, DateTimeOffset at, CancellationToken ct) => throw Unsupported();

    public ValueTask<bool> DeleteWebhookAsync(Guid id, CancellationToken ct) => throw Unsupported();

    public ValueTask<WebhookRow?> GetWebhookAsync(Guid id, CancellationToken ct) => throw Unsupported();

    public ValueTask<WebhookRow?> GetWebhookByNameAsync(string name, CancellationToken ct) => throw Unsupported();

    public ValueTask InsertDeliveriesAsync(IReadOnlyList<DeliveryRow> deliveries, CancellationToken ct) => throw Unsupported();

    public ValueTask<bool> CompleteDeliveryAsync(Guid id, int attempts, string state, int? status, string? response, string? error, DateTimeOffset nextAttemptAt, DateTimeOffset? deliveredAt, CancellationToken ct) => throw Unsupported();

    public ValueTask<DeliveryRow?> GetDeliveryAsync(Guid id, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<DeliveryRow>> ListDeliveriesAsync(Guid webhookId, int limit, CancellationToken ct) => throw Unsupported();

    public ValueTask<bool> RequeueDeliveryAsync(Guid id, DateTimeOffset now, CancellationToken ct) => throw Unsupported();

    public ValueTask<int> WithholdDeliveryDocumentsAsync(Guid webhookId, Guid? delivery, string? reader, CancellationToken ct) => throw Unsupported();

    public ValueTask<bool> RecordWebhookOutcomeAsync(Guid id, bool success, int threshold, TimeSpan period, string reason, DateTimeOffset at, CancellationToken ct) => throw Unsupported();

    public ValueTask<long> PruneDraftEventsAsync(DateTimeOffset before, CancellationToken ct) => throw Unsupported();

    public ValueTask<long> PruneDeliveriesAsync(DateTimeOffset before, CancellationToken ct) => throw Unsupported();

    public ValueTask<long> PruneJobRunsAsync(DateTimeOffset before, CancellationToken ct) => throw Unsupported();

    public ValueTask<long> PruneExpiredRedirectsAsync(DateTimeOffset now, CancellationToken ct) => throw Unsupported();

    public ValueTask<EnvironmentRow?> LockEnvironmentAsync(CancellationToken ct) => throw Unsupported();

    public ValueTask UpdateEnvironmentAsync(EnvironmentRow environment, CancellationToken ct) => throw Unsupported();

    public ValueTask<(int Webhooks, int Deliveries, int Runs, int RecoveryRequests)> QuietRestoredOutboundAsync(string reason, IReadOnlyList<string> outboundConsumers, DateTimeOffset now, CancellationToken ct) => throw Unsupported();

    public ValueTask<int> DropUnsentDeliveriesAsync(string reason, CancellationToken ct) => throw Unsupported();

    public ValueTask<int> ResetSyncStateAsync(CancellationToken ct) => throw Unsupported();

    public ValueTask LockSyncSourceAsync(string name, CancellationToken ct) => throw Unsupported();

    public ValueTask<SyncSourceRow?> GetSyncSourceAsync(string name, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<SyncSourceRow>> ListSyncSourcesAsync(CancellationToken ct) => throw Unsupported();

    public ValueTask UpsertSyncSourceAsync(SyncSourceRow s, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyDictionary<Guid, string>> GetSyncEntriesAsync(string source, IReadOnlyCollection<Guid> entries, CancellationToken ct) => throw Unsupported();

    public ValueTask UpsertSyncEntriesAsync(string source, IReadOnlyCollection<(Guid Entry, string Hash)> entries, DateTimeOffset at, CancellationToken ct) => throw Unsupported();

    public ValueTask MarkSyncConflictsAsync(string source, IReadOnlyCollection<Guid> entries, DateTimeOffset at, CancellationToken ct) => throw Unsupported();

    public ValueTask ClearSyncConflictsAsync(string source, IReadOnlyCollection<Guid> entries, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<Guid>> GetSyncConflictsAsync(string source, int limit, CancellationToken ct) => throw Unsupported();

    public ValueTask ReplaceSyncPendingBasesAsync(string source, Guid changeset, IReadOnlyCollection<(Guid Entry, string Hash)> entries, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyDictionary<Guid, string>> GetSyncPendingBasesAsync(string source, Guid changeset, CancellationToken ct) => throw Unsupported();

    public ValueTask DeleteSyncPendingBasesAsync(string source, CancellationToken ct) => throw Unsupported();
}

internal sealed partial class SqliteIdentityStore
{
    public ValueTask LockRoleManagersAsync(CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<string>> GetStoredHoldersAsync(IReadOnlyCollection<string> roles, bool localDeveloperGrants, CancellationToken ct) => throw Unsupported();

    public ValueTask LockInviteesAsync(string inviterId, CancellationToken ct) => throw Unsupported();

    public ValueTask<bool> ShareUserAsync(string userId, CancellationToken ct) => throw Unsupported();

    public ValueTask<UserRow> SignInAsync(string provider, string subject, string userId, string? email, string? name, DateTimeOffset now, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyDictionary<string, string>> GetActorNamesAsync(IReadOnlyCollection<string> ids, CancellationToken ct) => throw Unsupported();

    public ValueTask<ClientMetadataRow?> GetClientMetadataAsync(string clientId, CancellationToken ct) => throw Unsupported();

    public ValueTask PutClientMetadataAsync(ClientMetadataRow row, CancellationToken ct) => throw Unsupported();

    public ValueTask InsertAuthorizationRequestAsync(AuthorizationRequestRow row, CancellationToken ct) => throw Unsupported();

    public ValueTask<AuthorizationRequestRow?> GetAuthorizationRequestAsync(Guid id, CancellationToken ct) => throw Unsupported();

    public ValueTask SetAuthorizationRequestUserAsync(Guid id, string userId, CancellationToken ct) => throw Unsupported();

    public ValueTask<bool> DeleteAuthorizationRequestAsync(Guid id, CancellationToken ct) => throw Unsupported();

    public ValueTask InsertAuthorizationAsync(AuthorizationRow row, CancellationToken ct) => throw Unsupported();

    public ValueTask<AuthorizationRow?> GetAuthorizationAsync(Guid id, CancellationToken ct) => throw Unsupported();

    public ValueTask<AuthorizationRow?> LockAuthorizationAsync(Guid id, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<byte[]>> RevokeAuthorizationAsync(Guid id, DateTimeOffset at, CancellationToken ct) => throw Unsupported();

    public ValueTask InsertGrantAsync(OAuthGrantRow row, CancellationToken ct) => throw Unsupported();

    public ValueTask<OAuthGrantRow?> FindGrantAsync(byte[] tokenHash, CancellationToken ct) => throw Unsupported();

    public ValueTask<OAuthGrantRow?> LockGrantAsync(byte[] tokenHash, CancellationToken ct) => throw Unsupported();

    public ValueTask<OAuthGrantRow?> FindDeviceGrantAsync(byte[] userCodeHash, CancellationToken ct) => throw Unsupported();

    public ValueTask UpdateGrantAsync(byte[] tokenHash, Guid? authorizationId, System.Text.Json.Nodes.JsonObject details, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<ConnectionRow>> ListConnectionsAsync(string? userId, bool ended, DateTimeOffset now, Guid? after, int limit, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<AuthorizationRow>> FindConnectionsAsync(string userId, string clientId, string audience, DateTimeOffset now, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<AuthorizationRow>> ListClientConnectionsAsync(string clientId, CancellationToken ct) => throw Unsupported();

    public ValueTask<bool> InsertClientAsync(ClientRow row, CancellationToken ct) => throw Unsupported();

    public ValueTask<ClientRow?> GetClientAsync(string id, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<ClientRow>> ListClientsAsync(string? kind, string? after, int limit, CancellationToken ct) => throw Unsupported();

    public ValueTask<int> CountUnusedClientsAsync(DateTimeOffset now, CancellationToken ct) => throw Unsupported();

    public ValueTask<int> CountUnusedClientsFromAsync(string network, DateTimeOffset now, CancellationToken ct) => throw Unsupported();

    public ValueTask<bool> EvictUnusedClientAsync(DateTimeOffset now, CancellationToken ct) => throw Unsupported();

    public ValueTask SetClientSecretAsync(string id, byte[] secretHash, string display, DateTimeOffset at, CancellationToken ct) => throw Unsupported();

    public ValueTask UseClientAsync(string id, DateTimeOffset at, DateTimeOffset? keepUntil, CancellationToken ct) => throw Unsupported();

    public ValueTask<bool> DeleteClientAsync(string id, CancellationToken ct) => throw Unsupported();

    public ValueTask<int> PruneClientsAsync(DateTimeOffset now, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<byte[]>> RevokeClientTokensAsync(string clientId, DateTimeOffset at, CancellationToken ct) => throw Unsupported();

    public ValueTask<bool> ClaimGrantAsync(byte[] tokenHash, DateTimeOffset now, CancellationToken ct) => throw Unsupported();

    public ValueTask SetAuthorizationRequestCeremonyAsync(Guid id, string? ceremony, CancellationToken ct) => throw Unsupported();

    public ValueTask<string?> TakeAuthorizationRequestCeremonyAsync(Guid id, CancellationToken ct) => throw Unsupported();

    public ValueTask<string?> TakeFlowCeremonyAsync(Guid id, CancellationToken ct) => throw Unsupported();

    public ValueTask<string?> FindLoginAsync(string provider, string subject, CancellationToken ct) => throw Unsupported();

    public ValueTask LinkLoginAsync(string provider, string subject, string userId, DateTimeOffset now, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<string>> GetLoginsAsync(string userId, CancellationToken ct) => throw Unsupported();

    public ValueTask<bool> InsertUserAsync(UserRow row, CancellationToken ct) => throw Unsupported();

    public ValueTask<UserRow?> LockUserAsync(string id, CancellationToken ct) => throw Unsupported();

    public ValueTask<UserRow> RecordSignInAsync(string id, string? email, string? name, DateTimeOffset now, CancellationToken ct) => throw Unsupported();

    public ValueTask SetUserInvitedAsync(string id, DateTimeOffset? at, Operations.ActorRef? by, string? name, CancellationToken ct) => throw Unsupported();

    public ValueTask SetUserDisabledAsync(string id, DateTimeOffset? at, CancellationToken ct) => throw Unsupported();

    public ValueTask SetUserLanguageAsync(string id, string? language, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<UserRow>> ListUsersAsync(string? after, int limit, string? pattern, string? state, CancellationToken ct) => throw Unsupported();

    public ValueTask<DateTimeOffset?> GetInvitationExpiryAsync(string userId, CancellationToken ct) => throw Unsupported();

    public ValueTask DeleteUserAsync(string id, string pseudonym, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<UserGrantRow>> GetGrantsAsync(string userId, CancellationToken ct) => throw Unsupported();

    public ValueTask SetGrantsAsync(string userId, string source, IReadOnlyCollection<Operations.Access.GrantedRole> grants, DateTimeOffset now, CancellationToken ct, Operations.ActorRef? grantedBy = null, bool localDeveloper = false) => throw Unsupported();

    public ValueTask<(IReadOnlyList<UserGrantRow> Grants, IReadOnlyList<UserLinkRow> Invitations)> GetLocalDeveloperLeftoversAsync(DateTimeOffset now, CancellationToken ct) => throw Unsupported();

    public ValueTask<UserSignInMethods> GetSignInMethodsAsync(string userId, CancellationToken ct) => throw Unsupported();

    public ValueTask InsertPasskeyAsync(PasskeyRow row, CancellationToken ct) => throw Unsupported();

    public ValueTask<PasskeyRow?> FindPasskeyAsync(byte[] credentialId, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<PasskeyRow>> GetPasskeysAsync(string userId, CancellationToken ct) => throw Unsupported();

    public ValueTask UpdatePasskeyUseAsync(byte[] credentialId, long signCount, bool backedUp, DateTimeOffset now, CancellationToken ct) => throw Unsupported();

    public ValueTask<int> DeletePasskeysAsync(string userId, byte[]? except, CancellationToken ct) => throw Unsupported();

    public ValueTask<bool> DeletePasskeyAsync(string userId, byte[] credentialId, CancellationToken ct) => throw Unsupported();

    public ValueTask<UserSecretRow?> GetSecretAsync(string userId, CancellationToken ct) => throw Unsupported();

    public ValueTask PutSecretAsync(UserSecretRow row, CancellationToken ct) => throw Unsupported();

    public ValueTask InsertLinkAsync(UserLinkRow row, CancellationToken ct) => throw Unsupported();

    public ValueTask<UserLinkRow?> FindLinkAsync(byte[] tokenHash, CancellationToken ct) => throw Unsupported();

    public ValueTask<bool> ClaimLinkAsync(byte[] tokenHash, DateTimeOffset now, CancellationToken ct) => throw Unsupported();

    public ValueTask DeleteUnusedLinksAsync(string userId, string kind, CancellationToken ct) => throw Unsupported();

    public ValueTask InsertRecoveryRequestAsync(RecoveryRequestRow row, CancellationToken ct) => throw Unsupported();

    public ValueTask<RecoveryRequestRow?> TakeRecoveryRequestAsync(CancellationToken ct) => throw Unsupported();

    public ValueTask InsertFlowAsync(UserFlowRow row, CancellationToken ct) => throw Unsupported();

    public ValueTask<UserFlowRow?> GetFlowAsync(Guid id, CancellationToken ct) => throw Unsupported();

    public ValueTask SetFlowCeremonyAsync(Guid id, string? ceremony, CancellationToken ct) => throw Unsupported();

    public ValueTask DeleteFlowAsync(Guid id, CancellationToken ct) => throw Unsupported();

    public ValueTask InsertSessionAsync(UserSessionRow row, CancellationToken ct) => throw Unsupported();

    public ValueTask<UserSessionRow?> FindSessionAsync(byte[] secretHash, CancellationToken ct) => throw Unsupported();

    public ValueTask<UserSessionRow?> GetSessionAsync(Guid id, CancellationToken ct) => throw Unsupported();

    public ValueTask<bool> SetSessionStepUpAsync(Guid id, DateTimeOffset at, string method, CancellationToken ct) => throw Unsupported();

    public ValueTask SetSessionCeremonyAsync(Guid id, string? ceremony, CancellationToken ct) => throw Unsupported();

    public ValueTask<string?> TakeSessionCeremonyAsync(Guid id, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<byte[]>> EndSessionAsync(Guid id, DateTimeOffset at, CancellationToken ct) => throw Unsupported();

    public ValueTask<RevokedAccess> RevokeUserAccessAsync(string userId, DateTimeOffset at, Guid? keepSession, CancellationToken ct) => throw Unsupported();

    public ValueTask<RevokedCredentials> RevokeAllCredentialsAsync(DateTimeOffset at, Guid? keepToken, Guid? keepSession, CancellationToken ct) => throw Unsupported();

    public ValueTask<int> HitThrottleAsync(string key, DateTimeOffset now, TimeSpan window, CancellationToken ct) => throw Unsupported();
}

internal sealed partial class SqliteQueryStore
{
    public ValueTask<IReadOnlyList<Guid>> FindStackOverlapAsync(StackSource stack, string siteId, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<RouteRow>> GetRoutesBelowAsync(ReadSource source, string siteId, string locale, string path, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<Guid>> FindDraftRouteHoldersAsync(StackSource stack, string siteId, string locale, string path, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<LocaleUrlRow>> GetUrlsInLocaleAsync(ReadSource source, string siteId, IReadOnlyCollection<Guid> ids, ReadLocaleUrls urls, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<Guid>> GetEntriesBelowAnchorsAsync(string siteId, IReadOnlyCollection<Guid> anchorIds, Guid? after, int limit, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyDictionary<Guid, FeedState>> GetFeedStatesAsync(ReadSource source, string siteId, IReadOnlyCollection<Guid> ids, IReadOnlyList<string> locales, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<DocumentHit>> GetDocumentsInLocalesAsync(ReadSource source, string siteId, IReadOnlyCollection<Guid> ids, IReadOnlyList<string> locales, CancellationToken ct) => throw Unsupported();

    public ValueTask<DocumentHit?> GetSingletonAsync(ReadSource source, string siteId, string type, string key, IReadOnlyList<string> chain, CancellationToken ct) => throw Unsupported();

    public ValueTask<DocumentPage> SearchAsync(SearchQuery query, CancellationToken ct) => throw Unsupported();
}
