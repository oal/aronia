using System.Text.Json.Nodes;
using Aronia.Events;
using Aronia.Operations;
using Aronia.Query;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Sqlite;

internal sealed partial class SqliteContentStore
{
    public ValueTask<IReadOnlyList<EntrySearchRow>> SearchEntriesAsync(EntrySearchQuery query, CancellationToken ct) => throw Unsupported();
}

internal sealed partial class SqlitePlatformStore
{
    public ValueTask LockSyncSourceAsync(string name, CancellationToken ct) => throw Unsupported();

    public ValueTask<SyncSourceRow?> GetSyncSourceAsync(string name, CancellationToken ct) => throw Unsupported();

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
    public ValueTask<IReadOnlyList<string>> GetStoredHoldersAsync(IReadOnlyCollection<string> roles, bool localDeveloperGrants, CancellationToken ct) => throw Unsupported();

    public ValueTask LockInviteesAsync(string inviterId, CancellationToken ct) => throw Unsupported();

    public ValueTask<bool> ShareUserAsync(string userId, CancellationToken ct) => throw Unsupported();

    public ValueTask<UserRow> SignInAsync(string provider, string subject, string userId, string? email, string? name, DateTimeOffset now, CancellationToken ct) => throw Unsupported();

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

    public ValueTask<UserRow> RecordSignInAsync(string id, string? email, string? name, DateTimeOffset now, CancellationToken ct) => throw Unsupported();

    public ValueTask SetUserInvitedAsync(string id, DateTimeOffset? at, Operations.ActorRef? by, string? name, CancellationToken ct) => throw Unsupported();

    public ValueTask SetUserDisabledAsync(string id, DateTimeOffset? at, CancellationToken ct) => throw Unsupported();

    public ValueTask SetUserLanguageAsync(string id, string? language, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<UserRow>> ListUsersAsync(string? after, int limit, string? pattern, string? state, CancellationToken ct) => throw Unsupported();

    public ValueTask DeleteUserAsync(string id, string pseudonym, CancellationToken ct) => throw Unsupported();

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

    public ValueTask<bool> SetSessionStepUpAsync(Guid id, DateTimeOffset at, string method, CancellationToken ct) => throw Unsupported();

    public ValueTask SetSessionCeremonyAsync(Guid id, string? ceremony, CancellationToken ct) => throw Unsupported();

    public ValueTask<string?> TakeSessionCeremonyAsync(Guid id, CancellationToken ct) => throw Unsupported();

    public ValueTask<IReadOnlyList<byte[]>> EndSessionAsync(Guid id, DateTimeOffset at, CancellationToken ct) => throw Unsupported();

    public ValueTask<RevokedAccess> RevokeUserAccessAsync(string userId, DateTimeOffset at, Guid? keepSession, CancellationToken ct) => throw Unsupported();
}

internal sealed partial class SqliteQueryStore
{
    public ValueTask<DocumentPage> SearchAsync(SearchQuery query, CancellationToken ct) => throw Unsupported();
}
