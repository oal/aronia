using System.Text.Json.Nodes;
using Aronia.Operations;

namespace Aronia.Storage;

/// <summary>A token in <c>api_tokens</c>: only the hash of its secret is stored.</summary>
public sealed record TokenRow(
    Guid Id,
    string Kind,
    byte[] TokenHash,
    string Display,
    string Name,
    string? UserId,
    string? Client,
    bool Agent,
    IReadOnlyList<string> Scopes,
    IReadOnlyList<string> Roles,
    string? SiteId,
    JsonObject Details,
    DateTimeOffset CreatedAt,
    ActorRef CreatedBy,
    DateTimeOffset? ExpiresAt,
    DateTimeOffset? LastUsedAt,
    DateTimeOffset? RevokedAt);

/// <summary>A token with its user's row (null for a service's, or a user without one) and their stored grants.</summary>
public sealed record SignInRows(TokenRow Token, UserRow? User, IReadOnlyList<UserGrantRow> Grants);

/// <summary>A stored result under an idempotency key, or a key claimed before an external operation acts (result null until it stores one).</summary>
public sealed record IdempotencyRow(string Actor, string Key, string Operation, string RequestHash, string? ResultJson, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt);

/// <summary>A confirm token from a dry run.</summary>
public sealed record ConfirmTokenRow(
    byte[] TokenHash,
    string Actor,
    string Operation,
    string InputHash,
    string StateHash,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? UsedAt,
    string? ResultJson,
    string? SentHash);

/// <summary>A run: a long-running operation, applied in chunks from its checkpoint. A plan it applies is stored beside it (<see cref="IOperationStore.GetRunPlanAsync"/>).</summary>
public sealed record RunRow(
    Guid Id,
    string Operation,
    Actor Actor,
    string State,
    JsonObject Input,
    JsonObject Checkpoint,
    JsonObject Progress,
    JsonNode? Result,
    JsonObject? Problem,
    bool CancelRequested,
    int Attempts,
    DateTimeOffset? LeaseUntil,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? FinishedAt);

/// <summary>Run states.</summary>
public static class RunStates
{
    public const string Queued = "queued";
    public const string Running = "running";
    public const string Succeeded = "succeeded";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";

    public static bool IsFinished(string state) => state is Succeeded or Failed or Cancelled;
}

/// <summary>What the operation executor keeps: tokens, idempotency keys, confirm tokens and runs.</summary>
public interface IOperationStore
{
    ValueTask InsertTokenAsync(TokenRow token, CancellationToken cancellationToken);

    ValueTask<TokenRow?> FindTokenAsync(byte[] tokenHash, CancellationToken cancellationToken);

    ValueTask<TokenRow?> GetTokenAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>
    /// What a sign-in with a token stands on now, in one statement: the token, its user's row and the user's stored grants
    /// (in <see cref="IIdentityStore.GetGrantsAsync"/>'s order). Null when the token's row is gone.
    /// </summary>
    ValueTask<SignInRows?> GetSignInAsync(Guid tokenId, CancellationToken cancellationToken);

    /// <summary>
    /// The token, as <see cref="GetTokenAsync"/> reads it, for a transaction that acts because it isn't revoked: when it is
    /// revoked (or gone) by the time the transaction commits, the commit fails as a serialization failure does
    /// (<see cref="IStorage.IsTransient"/>) and the work runs again from the start. A revoke that comes while it commits waits
    /// for it, so once a revoke has returned nothing acts through the token any more. Nothing is locked before the commit:
    /// a row lock would give the transaction its id before its entry locks (ADR 0022), and keep a revoke waiting for all of its work.
    /// </summary>
    ValueTask<TokenRow?> RelyOnTokenAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>
    /// Serializes token creation and revocation for the rest of the transaction (one transaction-scoped exclusive
    /// advisory lock per schema on Postgres; SQLite's single writer): taken before reading the creator or snapshotting a
    /// revocation, so a revoke sees every token committed before it got the lock and a creation sees the revoke that
    /// won and refuses a revoked or expired creator. Never taken after a connection, grant, token or session row lock.
    /// </summary>
    ValueTask LockTokensAsync(CancellationToken cancellationToken);

    /// <summary>
    /// The token, locked <c>FOR SHARE</c> until the transaction ends. Callers hold <see cref="LockTokensAsync"/> first;
    /// the row lock also makes the state read by the caller current.
    /// </summary>
    ValueTask<TokenRow?> LockTokenAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Tokens, newest first: a user's (or every one when <paramref name="userId"/> is null).</summary>
    ValueTask<IReadOnlyList<TokenRow>> ListTokensAsync(string? userId, int limit, CancellationToken cancellationToken);

    /// <summary>
    /// Revokes a token and every token made with it (<c>details.parent</c>, recursively; tokens made by another token
    /// before the parent was recorded are found through its creator), which never outlive it; returns the hashes of the
    /// tokens revoked, the token's own included.
    /// </summary>
    ValueTask<IReadOnlyList<byte[]>> RevokeTokenAsync(Guid id, DateTimeOffset at, CancellationToken cancellationToken);

    /// <summary>
    /// Revokes every token bound to a site (read and preview tokens) and the preview tokens they created, leaving those that
    /// already expired as they are; returns the tokens revoked, as revoked.
    /// </summary>
    ValueTask<IReadOnlyList<TokenRow>> RevokeSiteTokensAsync(string site, DateTimeOffset at, CancellationToken cancellationToken);

    ValueTask TouchTokenAsync(Guid id, DateTimeOffset at, CancellationToken cancellationToken);

    /// <summary>The stored result under a key, unless it has expired; a claimed key has no result until its call stores one.</summary>
    ValueTask<IdempotencyRow?> GetIdempotencyAsync(string actor, string key, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Stores a result under a key (replacing an expired one); false when another request holds the key.</summary>
    ValueTask<bool> InsertIdempotencyAsync(IdempotencyRow row, CancellationToken cancellationToken);

    /// <summary>
    /// Claims a key with no result yet for an operation that acts outside Aronia (replacing an expired one); false when
    /// another request holds the key.
    /// </summary>
    ValueTask<bool> ClaimIdempotencyAsync(IdempotencyRow row, CancellationToken cancellationToken);

    /// <summary>Records the result of a key claimed without one, if none was recorded yet.</summary>
    ValueTask RecordIdempotencyResultAsync(string actor, string key, string resultJson, CancellationToken cancellationToken);

    ValueTask InsertConfirmTokenAsync(ConfirmTokenRow token, CancellationToken cancellationToken);

    ValueTask<ConfirmTokenRow?> GetConfirmTokenAsync(byte[] tokenHash, CancellationToken cancellationToken);

    /// <summary>
    /// Claims an unused, unexpired token with the call's result, or with none when <paramref name="resultJson"/> is null (an
    /// operation that acts outside claims before it acts and records its result after), and with the input as sent when it named a
    /// path in <paramref name="sentHash"/>, so a repeat finds its result once the path is gone; false when it was used (or has expired) meanwhile.
    /// </summary>
    ValueTask<bool> ClaimConfirmTokenAsync(byte[] tokenHash, DateTimeOffset now, string? resultJson, string? sentHash, CancellationToken cancellationToken);

    /// <summary>Records the result of a token claimed without one (an operation that acts outside), if none was recorded yet.</summary>
    ValueTask RecordConfirmTokenResultAsync(byte[] tokenHash, string resultJson, CancellationToken cancellationToken);

    /// <summary>Stores a run, and the plan it applies (its JSON), if any.</summary>
    ValueTask InsertRunAsync(RunRow run, string? plan, CancellationToken cancellationToken);

    /// <summary>The JSON of the plan a run applies: as large as an import, so only its worker reads it, once.</summary>
    ValueTask<string?> GetRunPlanAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>
    /// Starting runs as an actor, one transaction at a time until it ends: what <see cref="CountUnfinishedRunsAsync"/> says then holds
    /// until the run is stored. Taken before the transaction's first write (ADR 0022).
    /// </summary>
    ValueTask LockRunsOfAsync(string actorId, CancellationToken cancellationToken);

    /// <summary>How many of an actor's runs wait or run.</summary>
    ValueTask<int> CountUnfinishedRunsAsync(string actorId, CancellationToken cancellationToken);

    /// <summary>Whether a queued or running run other than <paramref name="runId"/> has this changeset as its own.</summary>
    ValueTask<bool> HasOtherUnfinishedRunWithChangesetAsync(Guid runId, Guid changesetId, CancellationToken cancellationToken);

    /// <summary>An actor's runs of the plan with a hash (<c>input.planHash</c>) that haven't succeeded, newest first.</summary>
    ValueTask<IReadOnlyList<RunRow>> FindRunsOfPlanAsync(string actorId, string planHash, CancellationToken cancellationToken);

    /// <summary>The runs whose changeset (<c>input.changeset</c>) is this one, newest first.</summary>
    ValueTask<IReadOnlyList<RunRow>> FindRunsWithChangesetAsync(Guid changesetId, CancellationToken cancellationToken);

    ValueTask<RunRow?> GetRunAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Locks a run for an update (FOR UPDATE).</summary>
    ValueTask<RunRow?> LockRunAsync(Guid id, CancellationToken cancellationToken);

    ValueTask UpdateRunAsync(RunRow run, CancellationToken cancellationToken);

    /// <summary>
    /// Claims a queued run, or a running one whose lease has expired (FOR UPDATE SKIP LOCKED); null when there is none. Actors take
    /// turns: the one with the fewest runs being worked on comes first, then the one whose last run ended longest ago (or who
    /// had none), and of one actor's runs the oldest.
    /// The lease begins when the claim gets to write, which may be after a wait (SQLite has one writer), so the store reads
    /// the clock; which runs are due is decided as of when the claim asked, so that it never takes a run whose worker's
    /// heartbeat waits behind it.
    /// </summary>
    ValueTask<RunRow?> ClaimRunAsync(TimeProvider clock, TimeSpan lease, CancellationToken cancellationToken);

    /// <summary>
    /// Writes a run's progress or end (state, checkpoint, progress, result, problem, lease, timestamps; never
    /// <c>cancel_requested</c>, which only <c>runs.cancel</c> sets) if it is still running under the claim with
    /// <paramref name="attempts"/>, the fencing token. Returns false when another worker has taken it over, or it ended.
    /// </summary>
    ValueTask<bool> UpdateOwnedRunAsync(RunRow run, int attempts, CancellationToken cancellationToken);

    /// <summary>
    /// Leases a run again, from when the heartbeat gets to write, while it is still running under the claim with
    /// <paramref name="attempts"/> (the worker's heartbeat). Returns false when another worker has taken it over, or it ended.
    /// </summary>
    ValueTask<bool> HeartbeatRunAsync(Guid id, int attempts, TimeProvider clock, TimeSpan lease, CancellationToken cancellationToken);

    /// <summary>Deletes expired idempotency keys and expired confirm tokens (used or not); returns how many rows went.</summary>
    ValueTask<int> PruneExpiredAsync(DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Removes runs (their input, a plan's content, included) that finished before <paramref name="before"/>; one that waits or runs stays. Returns how many went.</summary>
    ValueTask<int> PruneRunsAsync(DateTimeOffset before, CancellationToken cancellationToken);

    /// <summary>
    /// Runs newest first, for <paramref name="actorId"/> when given. When <paramref name="allowedOperations"/> is given,
    /// only runs of those operation names are read: others are left out before <paramref name="limit"/>.
    /// </summary>
    ValueTask<IReadOnlyList<RunRow>> ListRunsAsync(string? actorId, int limit, IReadOnlyCollection<string>? allowedOperations, CancellationToken cancellationToken);

    /// <summary>
    /// Cancels the runs a user started that haven't ended (a user deleted or disabled): queued ones end as cancelled at
    /// once, running ones are asked to stop (their next chunk sees it). Returns how many.
    /// </summary>
    ValueTask<int> CancelRunsOfAsync(string actorId, DateTimeOffset now, CancellationToken cancellationToken);
}
