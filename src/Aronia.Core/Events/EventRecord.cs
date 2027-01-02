using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Aronia.Json;
using Aronia.Operations;

namespace Aronia.Events;

/// <summary>How long the event log keeps an event type.</summary>
[JsonConverter(typeof(CamelCaseEnumConverter<EventRetention>))]
public enum EventRetention
{
    /// <summary>Draft-level events, kept for 90 days.</summary>
    Draft,

    /// <summary>The audit trail, kept forever.</summary>
    Audit,
}

/// <summary>An immutable record of something that happened, appended in the same transaction as the change.</summary>
public sealed record EventRecord(
    Guid Id,
    string Type,
    EventRetention Retention,
    Guid? EntryId,
    Guid? ChangesetId,
    ActorRef Actor,
    JsonObject Payload,
    IReadOnlyList<string> CacheTags,
    DateTimeOffset At);

/// <summary>An event type: its name (<c>{area}.{verb}</c>) and the retention class it declares.</summary>
public sealed record EventType(string Name, EventRetention Retention)
{
    public override string ToString() => Name;
}

/// <summary>Every event type Aronia.Core writes, with its retention class. Payloads are the records in <see cref="EventPayloads"/>.</summary>
public static class EventTypes
{
    public static readonly EventType EntryCreated = new("entry.created", EventRetention.Audit);
    public static readonly EventType EntryDraftSaved = new("entry.draftSaved", EventRetention.Draft);
    public static readonly EventType EntryVariantCreated = new("entry.variantCreated", EventRetention.Audit);
    public static readonly EventType EntryPublished = new("entry.published", EventRetention.Audit);
    public static readonly EventType EntryUnpublished = new("entry.unpublished", EventRetention.Audit);
    public static readonly EventType EntryDeleted = new("entry.deleted", EventRetention.Audit);
    public static readonly EventType EntryRestored = new("entry.restored", EventRetention.Audit);
    public static readonly EventType EntryDraftRebased = new("entry.draftRebased", EventRetention.Draft);
    public static readonly EventType EntryMoved = new("entry.moved", EventRetention.Audit);
    public static readonly EventType EntryVisibilityChanged = new("entry.visibilityChanged", EventRetention.Audit);
    public static readonly EventType EntryPublishUntilChanged = new("entry.publishUntilChanged", EventRetention.Audit);
    public static readonly EventType EntryPublishUntilFailed = new("entry.publishUntilFailed", EventRetention.Audit);
    public static readonly EventType EntryCheckpointSaved = new("entry.checkpointSaved", EventRetention.Draft);
    public static readonly EventType ChangesetCreated = new("changeset.created", EventRetention.Audit);
    public static readonly EventType ChangesetUpdated = new("changeset.updated", EventRetention.Audit);
    public static readonly EventType ChangesetEntryAdded = new("changeset.entryAdded", EventRetention.Audit);
    public static readonly EventType ChangesetEntryRemoved = new("changeset.entryRemoved", EventRetention.Audit);
    public static readonly EventType ChangesetChangeAdded = new("changeset.changeAdded", EventRetention.Audit);
    public static readonly EventType ChangesetScheduled = new("changeset.scheduled", EventRetention.Audit);
    public static readonly EventType ChangesetUnscheduled = new("changeset.unscheduled", EventRetention.Audit);
    public static readonly EventType ChangesetPublished = new("changeset.published", EventRetention.Audit);
    public static readonly EventType ChangesetFailed = new("changeset.failed", EventRetention.Audit);
    public static readonly EventType ChangesetAbandoned = new("changeset.abandoned", EventRetention.Audit);
    public static readonly EventType ChangesetReviewRequested = new("changeset.reviewRequested", EventRetention.Audit);
    public static readonly EventType ChangesetApproved = new("changeset.approved", EventRetention.Audit);
    public static readonly EventType ChangesetRejected = new("changeset.rejected", EventRetention.Audit);
    public static readonly EventType ChangesetApprovalDropped = new("changeset.approvalDropped", EventRetention.Audit);
    public static readonly EventType SchemaPlanApproved = new("schema.planApproved", EventRetention.Audit);
    public static readonly EventType SchemaApplied = new("schema.applied", EventRetention.Audit);
    public static readonly EventType OperationRefused = new("operation.refused", EventRetention.Audit);
    public static readonly EventType TokenCreated = new("token.created", EventRetention.Audit);
    public static readonly EventType TokenRevoked = new("token.revoked", EventRetention.Audit);
    public static readonly EventType AuthorizationCreated = new("authorization.created", EventRetention.Audit);
    public static readonly EventType AuthorizationRevoked = new("authorization.revoked", EventRetention.Audit);
    public static readonly EventType UserInvited = new("user.invited", EventRetention.Audit);
    public static readonly EventType UserJoined = new("user.joined", EventRetention.Audit);
    public static readonly EventType UserProvisioned = new("user.provisioned", EventRetention.Audit);
    public static readonly EventType UserPasskeyAdded = new("user.passkeyAdded", EventRetention.Audit);
    public static readonly EventType UserPasskeyRemoved = new("user.passkeyRemoved", EventRetention.Audit);
    public static readonly EventType UserRolesChanged = new("user.rolesChanged", EventRetention.Audit);
    public static readonly EventType UserPreferencesChanged = new("user.preferencesChanged", EventRetention.Audit);
    public static readonly EventType UserDisabled = new("user.disabled", EventRetention.Audit);
    public static readonly EventType UserEnabled = new("user.enabled", EventRetention.Audit);
    public static readonly EventType UserDeleted = new("user.deleted", EventRetention.Audit);
    public static readonly EventType UserInvitationRevoked = new("user.invitationRevoked", EventRetention.Audit);
    public static readonly EventType UserRecovered = new("user.recovered", EventRetention.Audit);
    public static readonly EventType UserRecoveryLinkMade = new("user.recoveryLinkMade", EventRetention.Audit);
    public static readonly EventType ClientRegistered = new("client.registered", EventRetention.Audit);
    public static readonly EventType ClientSecretRotated = new("client.secretRotated", EventRetention.Audit);
    public static readonly EventType ClientDeleted = new("client.deleted", EventRetention.Audit);
    public static readonly EventType GraphQLDocumentsRegistered = new("graphql.documentsRegistered", EventRetention.Audit);
    public static readonly EventType EnvironmentAdopted = new("environment.adopted", EventRetention.Audit);
    public static readonly EventType SyncApplied = new("sync.applied", EventRetention.Audit);
    public static readonly EventType EntryDraftDiscarded = new("entry.draftDiscarded", EventRetention.Draft);
    public static readonly EventType DraftLeaseTakenOver = new("draft.leaseTakenOver", EventRetention.Draft);
    public static readonly EventType ContentReset = new("content.reset", EventRetention.Audit);

    /// <summary>Whether an event is a comment's, which changes nothing of the entry it names.</summary>
    public static bool IsComment(string type) => type.StartsWith("comment.", StringComparison.Ordinal);

    public static readonly EventType CommentCreated = new("comment.created", EventRetention.Audit);
    public static readonly EventType CommentReplied = new("comment.replied", EventRetention.Audit);
    public static readonly EventType CommentFixed = new("comment.fixed", EventRetention.Audit);
    public static readonly EventType CommentResolved = new("comment.resolved", EventRetention.Audit);
    public static readonly EventType CommentReopened = new("comment.reopened", EventRetention.Audit);
    public static readonly EventType CommentDeleted = new("comment.deleted", EventRetention.Audit);

    public static IReadOnlyList<EventType> All { get; } =
    [
        EntryCreated, EntryDraftSaved, EntryVariantCreated, EntryPublished, EntryUnpublished, EntryDeleted, EntryRestored, EntryDraftRebased, EntryMoved, EntryCheckpointSaved,
        EntryVisibilityChanged, EntryPublishUntilChanged, EntryPublishUntilFailed, ChangesetCreated, ChangesetUpdated, ChangesetEntryAdded, ChangesetEntryRemoved, ChangesetChangeAdded, ChangesetScheduled, ChangesetUnscheduled,
        ChangesetPublished, ChangesetFailed, ChangesetAbandoned, ChangesetReviewRequested, ChangesetApproved, ChangesetRejected, ChangesetApprovalDropped,
        SchemaApplied, SchemaPlanApproved, OperationRefused, TokenCreated, TokenRevoked,
        AuthorizationCreated, AuthorizationRevoked, UserInvited, UserJoined, UserProvisioned, UserRolesChanged, UserPreferencesChanged, UserDisabled, UserEnabled, UserDeleted,
        UserInvitationRevoked, UserRecovered, UserRecoveryLinkMade, UserPasskeyAdded, UserPasskeyRemoved, ClientRegistered, ClientSecretRotated, ClientDeleted, GraphQLDocumentsRegistered,
        EnvironmentAdopted, SyncApplied, EntryDraftDiscarded, DraftLeaseTakenOver, ContentReset,
        CommentCreated, CommentReplied, CommentFixed, CommentResolved, CommentReopened, CommentDeleted,
    ];
}
