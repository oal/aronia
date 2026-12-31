using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;
using NpgsqlTypes;
using Aronia.Problems;
using Aronia.Json;
using Aronia.Storage;

namespace Aronia.Postgres;

internal sealed class PostgresOperationStore(NpgsqlConnection connection, NpgsqlTransaction transaction, string schema, PendingWrites writes)
    : PostgresStoreBase(connection, transaction, writes), IOperationStore
{
    private const string TokenColumns =
        "id, kind, token_hash, display, name, user_id, client, agent, scopes, roles, site_id, details::text, created_at, created_by::text, expires_at, last_used_at, revoked_at";

    internal static long TokensLockKey(string schema) => Migrator.LockKey("aronia:" + schema + ":tokens");

    public async ValueTask LockTokensAsync(CancellationToken ct) =>
        await LockAsync($"pg_advisory_xact_lock({TokensLockKey(schema)})", TokensBusy, ct).ConfigureAwait(false);

    private static NpgsqlParameter Bytes(byte[] value) => new() { Value = value, NpgsqlDbType = NpgsqlDbType.Bytea };

    private static TokenRow MapToken(NpgsqlDataReader r) => new(
        r.GetGuid(0), r.GetString(1), r.GetFieldValue<byte[]>(2), r.GetString(3), r.GetString(4), r.GetText(5), r.GetText(6), r.GetBoolean(7),
        r.GetFieldValue<string[]>(8), r.GetFieldValue<string[]>(9), r.GetText(10), r.GetObject(11), r.GetTime(12), r.GetActor(13),
        r.GetTimeOrNull(14), r.GetTimeOrNull(15), r.GetTimeOrNull(16));

    public async ValueTask InsertTokenAsync(TokenRow t, CancellationToken ct) =>
        await ExecuteAsync(
            "INSERT INTO api_tokens (id, kind, token_hash, display, name, user_id, client, agent, scopes, roles, site_id, details, created_at, created_by, expires_at, last_used_at, revoked_at) VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14, $15, $16, $17)",
            ct, Sql.Uuid(t.Id), Sql.Text(t.Kind), Bytes(t.TokenHash), Sql.Text(t.Display), Sql.Text(t.Name), Sql.Text(t.UserId), Sql.Text(t.Client),
            Sql.Bool(t.Agent), Sql.TextArray(t.Scopes), Sql.TextArray(t.Roles), Sql.Text(t.SiteId), Sql.Jsonb(t.Details), Sql.Time(t.CreatedAt),
            Sql.Actor(t.CreatedBy), Sql.Time(t.ExpiresAt), Sql.Time(t.LastUsedAt), Sql.Time(t.RevokedAt)).ConfigureAwait(false);

    public ValueTask<TokenRow?> FindTokenAsync(byte[] tokenHash, CancellationToken ct) =>
        SingleAsync($"SELECT {TokenColumns} FROM api_tokens WHERE token_hash = $1", MapToken, ct, Bytes(tokenHash));

    public ValueTask<TokenRow?> GetTokenAsync(Guid id, CancellationToken ct) =>
        SingleAsync($"SELECT {TokenColumns} FROM api_tokens WHERE id = $1", MapToken, ct, Sql.Uuid(id));

    /// <summary>The columns of the token, the user and the grant, in their mappers' order, each named by its table's alias.</summary>
    private static readonly string SignInSql =
        $"SELECT {Of("t", TokenColumns)}, {Of("u", PostgresIdentityStore.UserColumns)}, {Of("g", PostgresIdentityStore.RoleGrantColumns)} " +
        "FROM api_tokens t LEFT JOIN users u ON u.id = t.user_id LEFT JOIN grants g ON g.user_id = u.id WHERE t.id = $1 ORDER BY g.role, g.source, g.limits_key";

    private static string Of(string alias, string columns) => string.Join(", ", columns.Split(", ").Select(c => alias + "." + c));

    private static readonly int UserAt = TokenColumns.Split(", ").Length;

    private static readonly int GrantAt = UserAt + PostgresIdentityStore.UserColumns.Split(", ").Length;

    public async ValueTask<SignInRows?> GetSignInAsync(Guid tokenId, CancellationToken ct)
    {
        // A row per grant, and one for a token without any.
        var rows = await ListAsync(SignInSql, r => (Token: MapToken(r), User: r.IsDBNull(UserAt) ? null : PostgresIdentityStore.MapUser(r, UserAt),
            Grant: r.IsDBNull(GrantAt) ? null : PostgresIdentityStore.MapRoleGrant(r, GrantAt)), ct, Sql.Uuid(tokenId)).ConfigureAwait(false);
        return rows.Count == 0 ? null : new SignInRows(rows[0].Token, rows[0].User, [.. rows.Select(r => r.Grant).OfType<UserGrantRow>()]);
    }

    private readonly HashSet<Guid> _reliesOn = [];

    public async ValueTask<TokenRow?> RelyOnTokenAsync(Guid id, CancellationToken ct)
    {
        var token = await GetTokenAsync(id, ct).ConfigureAwait(false);
        if (token is { RevokedAt: null })
        {
            _reliesOn.Add(id);
        }
        return token;
    }

    internal static Problems.ProblemException TokensBusy() => Problems.Fail.WriteBusy("the tokens (a revoke or a change of users)");

    /// <summary>
    /// At commit: fails as a serialization failure when a token the transaction relied on was revoked or is gone, and keeps
    /// the others as they are until it has committed. It waits for nobody (<c>NOWAIT</c>), so it closes no cycle with a
    /// revoke, which locks changesets after its tokens: whoever has the row now is most likely revoking it.
    /// </summary>
    internal async ValueTask EnsureTokensStandAsync(CancellationToken ct)
    {
        if (_reliesOn.Count == 0)
        {
            return;
        }
        List<bool> standing;
        try
        {
            standing = await ListAsync("SELECT revoked_at IS NULL FROM api_tokens WHERE id = ANY($1) ORDER BY id FOR SHARE NOWAIT", r => r.GetBoolean(0), ct,
                Sql.UuidArray(_reliesOn)).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.LockNotAvailable)
        {
            // Held by a revoke that is committing: run again and find it done, not a wait that ran out.
            throw new PostgresException("A token this transaction relied on is being revoked.", "ERROR", "ERROR", PostgresErrorCodes.SerializationFailure);
        }
        if (standing.Count(s => s) != _reliesOn.Count)
        {
            throw new PostgresException("A token this transaction relied on was revoked before it committed.", "ERROR", "ERROR", PostgresErrorCodes.SerializationFailure);
        }
    }

    public ValueTask<TokenRow?> LockTokenAsync(Guid id, CancellationToken ct) =>
        SingleAsync($"SELECT {TokenColumns} FROM api_tokens WHERE id = $1 FOR SHARE", MapToken, ct, Sql.Uuid(id));

    public async ValueTask<IReadOnlyList<TokenRow>> ListTokensAsync(string? userId, int limit, CancellationToken ct) =>
        await ListAsync($"SELECT {TokenColumns} FROM api_tokens WHERE ($1::text IS NULL OR user_id = $1) ORDER BY created_at DESC, id DESC LIMIT $2",
            MapToken, ct, Sql.Text(userId), Sql.Int(limit)).ConfigureAwait(false);

    /// <summary>
    /// A token and every token made with it (<c>details.parent</c>, recursively; a token made by another token before the
    /// parent was recorded is found through its <c>created_by</c> service actor id). The lookups are index-backed
    /// (<c>api_tokens_parent</c>, <c>api_tokens_creator</c>).
    /// </summary>
    internal const string RevokeTokenSql = """
        WITH RECURSIVE lineage(id) AS (
            SELECT id FROM api_tokens WHERE id = $1
            UNION
            SELECT c.id FROM lineage l
            JOIN LATERAL (
                SELECT t.id FROM api_tokens t WHERE t.details ? 'parent' AND t.details ->> 'parent' = l.id::text
                UNION
                SELECT t.id FROM api_tokens t WHERE t.details ->> 'parent' IS NULL AND t.created_by ->> 'kind' = 'service'
                    AND t.created_by ->> 'id' = 'service:' || l.id::text
            ) c ON true
        )
        UPDATE api_tokens SET revoked_at = $2
        WHERE revoked_at IS NULL AND id IN (SELECT id FROM lineage)
        RETURNING token_hash
        """;

    public async ValueTask<IReadOnlyList<byte[]>> RevokeTokenAsync(Guid id, DateTimeOffset at, CancellationToken ct)
    {
        await LockTokensAsync(ct).ConfigureAwait(false);
        return await ListAsync(RevokeTokenSql, r => (byte[])r.GetValue(0), ct, Sql.Uuid(id), Sql.Time(at)).ConfigureAwait(false);
    }

    internal const string RevokeSiteTokensSql = $"""
        WITH RECURSIVE lineage(id) AS (
            SELECT id FROM api_tokens WHERE site_id = $1
            UNION
            SELECT c.id FROM lineage l
            JOIN LATERAL (
                SELECT t.id FROM api_tokens t WHERE t.details ? 'parent' AND t.details ->> 'parent' = l.id::text
                UNION
                SELECT t.id FROM api_tokens t WHERE t.details ->> 'parent' IS NULL AND t.created_by ->> 'kind' = 'service'
                    AND t.created_by ->> 'id' = 'service:' || l.id::text
            ) c ON true
        )
        UPDATE api_tokens SET revoked_at = $2
        WHERE id IN (SELECT id FROM lineage) AND revoked_at IS NULL AND (expires_at IS NULL OR expires_at > $2)
        RETURNING {TokenColumns}
        """;

    public async ValueTask<IReadOnlyList<TokenRow>> RevokeSiteTokensAsync(string site, DateTimeOffset at, CancellationToken ct)
    {
        await LockTokensAsync(ct).ConfigureAwait(false);
        return await ListAsync(RevokeSiteTokensSql, MapToken, ct, Sql.Text(site), Sql.Time(at)).ConfigureAwait(false);
    }

    public async ValueTask TouchTokenAsync(Guid id, DateTimeOffset at, CancellationToken ct) =>
        await ExecuteAsync("UPDATE api_tokens SET last_used_at = $2 WHERE id = $1 AND (last_used_at IS NULL OR last_used_at < $2)", ct, Sql.Uuid(id), Sql.Time(at)).ConfigureAwait(false);

    public ValueTask<IdempotencyRow?> GetIdempotencyAsync(string actor, string key, DateTimeOffset now, CancellationToken ct) =>
        SingleAsync(
            "SELECT actor, key, operation, request_hash, result::text, created_at, expires_at FROM idempotency_keys WHERE actor = $1 AND key = $2 AND expires_at > $3",
            r => new IdempotencyRow(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetText(4), r.GetTime(5), r.GetTime(6)),
            ct, Sql.Text(actor), Sql.Text(key), Sql.Time(now));

    public async ValueTask<bool> InsertIdempotencyAsync(IdempotencyRow row, CancellationToken ct) =>
        await UpsertIdempotencyAsync(row, ct).ConfigureAwait(false);

    public async ValueTask<bool> ClaimIdempotencyAsync(IdempotencyRow row, CancellationToken ct) =>
        await UpsertIdempotencyAsync(row with { ResultJson = null }, ct).ConfigureAwait(false);

    public async ValueTask RecordIdempotencyResultAsync(string actor, string key, string resultJson, CancellationToken ct) =>
        await ExecuteAsync("UPDATE idempotency_keys SET result = $3 WHERE actor = $1 AND key = $2 AND result IS NULL",
            ct, Sql.Text(actor), Sql.Text(key), Sql.Jsonb(resultJson)).ConfigureAwait(false);

    private async ValueTask<bool> UpsertIdempotencyAsync(IdempotencyRow row, CancellationToken ct)
    {
        // An expired row under the key is replaced; a live one (committed, claimed or committing meanwhile) wins.
        var inserted = await ExecuteAsync(
            """
            INSERT INTO idempotency_keys (actor, key, operation, request_hash, result, created_at, expires_at)
            VALUES ($1, $2, $3, $4, $5, $6, $7)
            ON CONFLICT (actor, key) DO UPDATE SET operation = EXCLUDED.operation, request_hash = EXCLUDED.request_hash, result = EXCLUDED.result,
                created_at = EXCLUDED.created_at, expires_at = EXCLUDED.expires_at
            WHERE idempotency_keys.expires_at <= EXCLUDED.created_at
            """,
            ct, Sql.Text(row.Actor), Sql.Text(row.Key), Sql.Text(row.Operation), Sql.Text(row.RequestHash), Sql.NullableJsonbText(row.ResultJson),
            Sql.Time(row.CreatedAt), Sql.Time(row.ExpiresAt)).ConfigureAwait(false);
        return inserted == 1;
    }

    public async ValueTask InsertConfirmTokenAsync(ConfirmTokenRow t, CancellationToken ct) =>
        await ExecuteAsync(
            "INSERT INTO confirm_tokens (token_hash, actor, operation, input_hash, state_hash, created_at, expires_at) VALUES ($1, $2, $3, $4, $5, $6, $7)",
            ct, Bytes(t.TokenHash), Sql.Text(t.Actor), Sql.Text(t.Operation), Sql.Text(t.InputHash), Sql.Text(t.StateHash), Sql.Time(t.CreatedAt), Sql.Time(t.ExpiresAt))
            .ConfigureAwait(false);

    public ValueTask<ConfirmTokenRow?> GetConfirmTokenAsync(byte[] tokenHash, CancellationToken ct) =>
        SingleAsync(
            "SELECT token_hash, actor, operation, input_hash, state_hash, created_at, expires_at, used_at, result::text, sent_hash FROM confirm_tokens WHERE token_hash = $1",
            r => new ConfirmTokenRow(r.GetFieldValue<byte[]>(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetTime(5), r.GetTime(6),
                r.GetTimeOrNull(7), r.GetText(8), r.GetText(9)),
            ct, Bytes(tokenHash));

    public async ValueTask<bool> ClaimConfirmTokenAsync(byte[] tokenHash, DateTimeOffset now, string? resultJson, string? sentHash, CancellationToken ct) =>
        await ExecuteAsync("UPDATE confirm_tokens SET used_at = $2, result = $3, sent_hash = $4 WHERE token_hash = $1 AND used_at IS NULL AND expires_at > $2",
            ct, Bytes(tokenHash), Sql.Time(now), Sql.NullableJsonbText(resultJson), Sql.Text(sentHash)).ConfigureAwait(false) == 1;

    public async ValueTask RecordConfirmTokenResultAsync(byte[] tokenHash, string resultJson, CancellationToken ct) =>
        await ExecuteAsync("UPDATE confirm_tokens SET result = $2 WHERE token_hash = $1 AND used_at IS NOT NULL AND result IS NULL",
            ct, Bytes(tokenHash), Sql.Jsonb(resultJson)).ConfigureAwait(false);

    private const string RunColumns =
        "id, operation, actor::text, state, input::text, checkpoint::text, progress::text, result::text, problem::text, cancel_requested, attempts, lease_until, created_at, updated_at, finished_at";

    private static RunRow MapRun(NpgsqlDataReader r) => new(
        r.GetGuid(0), r.GetString(1), JsonSerializer.Deserialize(r.GetString(2), AroniaJson.Context.Actor)!, r.GetString(3), r.GetObject(4), r.GetObject(5),
        r.GetObject(6), r.IsDBNull(7) ? null : StoredJson.Parse(r.GetString(7)), r.IsDBNull(8) ? null : r.GetObject(8), r.GetBoolean(9), r.GetInt32(10),
        r.GetTimeOrNull(11), r.GetTime(12), r.GetTime(13), r.GetTimeOrNull(14));

    public async ValueTask InsertRunAsync(RunRow run, string? plan, CancellationToken ct)
    {
        await ExecuteAsync(
            "INSERT INTO runs (id, operation, actor, state, input, checkpoint, progress, result, problem, cancel_requested, attempts, lease_until, created_at, updated_at, finished_at, ended_at) VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14, $15, $15)",
            ct, RunParameters(run)).ConfigureAwait(false);
        if (plan is not null)
        {
            await ExecuteAsync("INSERT INTO run_plans (run_id, plan) VALUES ($1, $2)", ct, Sql.Uuid(run.Id), Sql.Jsonb(plan)).ConfigureAwait(false);
        }
    }

    public ValueTask<string?> GetRunPlanAsync(Guid id, CancellationToken ct) =>
        SingleAsync("SELECT plan::text FROM run_plans WHERE run_id = $1", r => r.GetString(0), ct, Sql.Uuid(id));

    public async ValueTask LockRunsOfAsync(string actorId, CancellationToken ct) =>
        await LockAsync("pg_advisory_xact_lock($1)", () => Fail.WriteBusy("the actor's runs"), ct,
            Sql.Long(Migrator.LockKey("aronia:" + schema + ":runs:" + actorId))).ConfigureAwait(false);

    public async ValueTask<int> CountUnfinishedRunsAsync(string actorId, CancellationToken ct) =>
        (await ListAsync("SELECT count(*)::int FROM runs WHERE actor ->> 'id' = $1 AND state IN ('queued', 'running')", r => r.GetInt32(0), ct, Sql.Text(actorId)).ConfigureAwait(false))[0];

    public async ValueTask<bool> HasOtherUnfinishedRunWithChangesetAsync(Guid runId, Guid changesetId, CancellationToken ct) =>
        (await ListAsync("SELECT EXISTS (SELECT 1 FROM runs WHERE state IN ('queued', 'running') AND id <> $1 AND input ->> 'changeset' = $2)", r => r.GetBoolean(0),
            ct, Sql.Uuid(runId), Sql.Text(changesetId.ToString())).ConfigureAwait(false))[0];

    public async ValueTask<IReadOnlyList<RunRow>> FindRunsOfPlanAsync(string actorId, string planHash, CancellationToken ct) =>
        await ListAsync($"SELECT {RunColumns} FROM runs WHERE actor ->> 'id' = $1 AND input ->> 'planHash' = $2 AND state <> 'succeeded' ORDER BY created_at DESC, id DESC LIMIT 10",
            MapRun, ct, Sql.Text(actorId), Sql.Text(planHash)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<RunRow>> FindRunsWithChangesetAsync(Guid changesetId, CancellationToken ct) =>
        await ListAsync($"SELECT {RunColumns} FROM runs WHERE input ->> 'changeset' = $1 ORDER BY created_at DESC, id DESC",
            MapRun, ct, Sql.Text(changesetId.ToString())).ConfigureAwait(false);

    public ValueTask<RunRow?> GetRunAsync(Guid id, CancellationToken ct) =>
        SingleAsync($"SELECT {RunColumns} FROM runs WHERE id = $1", MapRun, ct, Sql.Uuid(id));

    public ValueTask<RunRow?> LockRunAsync(Guid id, CancellationToken ct) =>
        SingleAsync($"SELECT {RunColumns} FROM runs WHERE id = $1 FOR UPDATE", MapRun, ct, Sql.Uuid(id));

    public async ValueTask UpdateRunAsync(RunRow run, CancellationToken ct) =>
        await ExecuteAsync(
            """
            UPDATE runs SET operation = $2, actor = $3, state = $4, input = $5, checkpoint = $6, progress = $7, result = $8, problem = $9,
                cancel_requested = $10, attempts = $11, lease_until = $12, created_at = $13, updated_at = $14, finished_at = $15, ended_at = coalesce($15, ended_at)
            WHERE id = $1
            """,
            ct, RunParameters(run)).ConfigureAwait(false);

    public ValueTask<RunRow?> ClaimRunAsync(TimeProvider clock, TimeSpan lease, CancellationToken ct)
    {
        // Nothing to wait for: a locked run is skipped.
        var now = clock.GetUtcNow();
        return SingleAsync(
            $"""
            UPDATE runs SET state = 'running', lease_until = $2, attempts = attempts + 1, updated_at = $1,
                checkpoint = CASE WHEN checkpoint ? 'claims' THEN checkpoint ELSE checkpoint || jsonb_build_object('claims', attempts) END
            WHERE id = (
                SELECT r.id FROM runs r WHERE r.state IN ('queued', 'running') AND (r.lease_until IS NULL OR r.lease_until <= $1)
                ORDER BY
                    (SELECT count(*) FROM runs o WHERE o.actor ->> 'id' = r.actor ->> 'id' AND o.state = 'running' AND o.lease_until > $1),
                    (SELECT max(o.ended_at) FROM runs o WHERE o.actor ->> 'id' = r.actor ->> 'id') NULLS FIRST,
                    r.created_at, r.id
                LIMIT 1 FOR UPDATE OF r SKIP LOCKED)
            RETURNING {RunColumns}
            """,
            MapRun, ct, Sql.Time(now), Sql.Time(now + lease));
    }

    public async ValueTask<bool> UpdateOwnedRunAsync(RunRow run, int attempts, CancellationToken ct) =>
        await ExecuteAsync(
            """
            UPDATE runs SET state = $2, checkpoint = $3, progress = $4, result = $5, problem = $6, lease_until = $7, updated_at = $8, finished_at = $9, ended_at = coalesce($9, ended_at)
            WHERE id = $1 AND state = 'running' AND attempts = $10
            """,
            ct, Sql.Uuid(run.Id), Sql.Text(run.State), Sql.Jsonb(run.Checkpoint), Sql.Jsonb(run.Progress), Sql.NullableJsonb(run.Result),
            Sql.NullableJsonb(run.Problem), Sql.Time(run.LeaseUntil), Sql.Time(run.UpdatedAt), Sql.Time(run.FinishedAt), Sql.Int(attempts)).ConfigureAwait(false) == 1;

    public async ValueTask<bool> HeartbeatRunAsync(Guid id, int attempts, TimeProvider clock, TimeSpan lease, CancellationToken ct) =>
        await ExecuteAsync("UPDATE runs SET lease_until = $3 WHERE id = $1 AND attempts = $2 AND state = 'running'",
            ct, Sql.Uuid(id), Sql.Int(attempts), Sql.Time(clock.GetUtcNow() + lease)).ConfigureAwait(false) == 1;

    /// <summary>
    /// OAuth access tokens a day after they expire, except one that stored work still names (a queued or running run, a scheduled
    /// changeset, a schema approval, an approval not voided, a webhook's reader), revoked or not: a revoke that comes later is
    /// noted on its row, which is what says the work can't act any more (<c>StoredActors</c>). It goes once nothing names it, so
    /// there are at most as many such rows as pieces of waiting work. Whatever comes to store an actor to act as later joins this list.
    /// </summary>
    internal const string PruneOAuthTokensSql = """
        DELETE FROM api_tokens t WHERE t.kind = 'oauth' AND t.expires_at <= $1
          AND NOT EXISTS (SELECT 1 FROM runs r WHERE r.state IN ('queued', 'running') AND r.actor ->> 'tokenId' = t.id::text)
          AND NOT EXISTS (SELECT 1 FROM changesets c WHERE c.state = 'scheduled' AND c.scheduled_by ->> 'tokenId' = t.id::text)
          AND NOT EXISTS (SELECT 1 FROM schema_approvals s WHERE s.approver ->> 'tokenId' = t.id::text)
          AND NOT EXISTS (SELECT 1 FROM webhooks w WHERE w.include IS NOT NULL AND w.reader ->> 'tokenId' = t.id::text)
          AND NOT EXISTS (SELECT 1 FROM changeset_reviews v JOIN changesets c ON c.id = v.changeset_id
                          WHERE v.kind = 'approved' AND v.voided_at IS NULL AND v.actor ->> 'tokenId' = t.id::text AND c.state NOT IN ('published', 'abandoned'))
        """;

    /// <summary>Schema approvals of plans from a schema that isn't the applied one any more (they can never be used).</summary>
    internal const string PruneSchemaApprovalsSql = """
        DELETE FROM schema_approvals
        WHERE EXISTS (SELECT 1 FROM schema_revisions)
          AND from_hash IS DISTINCT FROM (SELECT hash FROM schema_revisions ORDER BY number DESC LIMIT 1)
        """;

    public async ValueTask<int> PruneExpiredAsync(DateTimeOffset now, CancellationToken ct) =>
        await ExecuteAsync("DELETE FROM idempotency_keys WHERE expires_at <= $1", ct, Sql.Time(now)).ConfigureAwait(false) +
        await ExecuteAsync("DELETE FROM confirm_tokens WHERE expires_at <= $1", ct, Sql.Time(now)).ConfigureAwait(false) +
        // OAuth: pending requests and codes or refresh tokens past their expiry, and access tokens a day after theirs.
        await ExecuteAsync("DELETE FROM authorization_requests WHERE expires_at <= $1", ct, Sql.Time(now)).ConfigureAwait(false) +
        await ExecuteAsync("DELETE FROM oauth_grants WHERE expires_at <= $1", ct, Sql.Time(now)).ConfigureAwait(false) +
        // Client metadata documents past their cache lifetime (fetched again on the next use).
        await ExecuteAsync("DELETE FROM client_metadata_cache WHERE expires_at <= $1", ct, Sql.Time(now)).ConfigureAwait(false) +
        // A schema approval is of a plan from the schema applied when it was given: once another schema is applied, the plan
        // can't run any more, so its approval goes (and with it what kept its approver's token row, below).
        await ExecuteAsync(PruneSchemaApprovalsSql, ct).ConfigureAwait(false) +
        await ExecuteAsync(PruneOAuthTokensSql, ct, Sql.Time(now.AddDays(-1))).ConfigureAwait(false) +
        // Users: expired invitation and recovery links (a day after), flows, sessions and throttle hits.
        await ExecuteAsync("DELETE FROM user_links WHERE expires_at <= $1", ct, Sql.Time(now.AddDays(-1))).ConfigureAwait(false) +
        await ExecuteAsync("DELETE FROM user_flows WHERE expires_at <= $1", ct, Sql.Time(now)).ConfigureAwait(false) +
        await ExecuteAsync("DELETE FROM user_sessions WHERE expires_at <= $1", ct, Sql.Time(now)).ConfigureAwait(false) +
        await ExecuteAsync("DELETE FROM throttle_hits WHERE at <= $1", ct, Sql.Time(now.AddDays(-1))).ConfigureAwait(false) +
        // Recovery requests the job never got to (jobs off): a link mailed a day late is no use.
        await ExecuteAsync("DELETE FROM recovery_requests WHERE requested_at <= $1", ct, Sql.Time(now.AddDays(-1))).ConfigureAwait(false) +
        // Edit leases and presence that lapsed (reads ignore them already).
        await ExecuteAsync("DELETE FROM draft_leases WHERE expires_at <= $1", ct, Sql.Time(now)).ConfigureAwait(false) +
        await ExecuteAsync("DELETE FROM presence WHERE expires_at <= $1", ct, Sql.Time(now)).ConfigureAwait(false);

    public async ValueTask<int> CancelRunsOfAsync(string actorId, DateTimeOffset now, CancellationToken ct) =>
        await ExecuteAsync("""
            UPDATE runs SET cancel_requested = true, updated_at = $2,
                state = CASE WHEN state = 'queued' THEN 'cancelled' ELSE state END,
                finished_at = CASE WHEN state = 'queued' THEN $2 ELSE finished_at END,
                ended_at = CASE WHEN state = 'queued' THEN $2 ELSE ended_at END,
                lease_until = CASE WHEN state = 'queued' THEN NULL ELSE lease_until END
            WHERE actor ->> 'id' = $1 AND state IN ('queued', 'running')
            """, ct, Sql.Text(actorId), Sql.Time(now)).ConfigureAwait(false);

    public async ValueTask<int> PruneRunsAsync(DateTimeOffset before, CancellationToken ct) =>
        await ExecuteAsync("DELETE FROM runs WHERE state IN ('succeeded', 'failed', 'cancelled') AND finished_at < $1", ct, Sql.Time(before)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<RunRow>> ListRunsAsync(string? actorId, int limit, IReadOnlyCollection<string>? allowedOperations, CancellationToken ct) =>
        // Cut first: no index gives this order, and each run's plan would be written out before the sort.
        await ListAsync($"SELECT {RunColumns} FROM (SELECT * FROM runs WHERE ($1::text IS NULL OR actor ->> 'id' = $1) AND ($3::text[] IS NULL OR operation = ANY($3::text[])) ORDER BY created_at DESC, id DESC LIMIT $2) r ORDER BY created_at DESC, id DESC",
            MapRun, ct, Sql.Text(actorId), Sql.Int(limit), allowedOperations is null ? Sql.NullTextArray() : Sql.TextArray(allowedOperations)).ConfigureAwait(false);

    private static NpgsqlParameter[] RunParameters(RunRow run) =>
    [
        Sql.Uuid(run.Id), Sql.Text(run.Operation), Sql.Jsonb(JsonSerializer.Serialize(run.Actor, AroniaJson.Context.Actor)), Sql.Text(run.State),
        Sql.Jsonb(run.Input), Sql.Jsonb(run.Checkpoint), Sql.Jsonb(run.Progress), Sql.NullableJsonb(run.Result),
        Sql.NullableJsonb(run.Problem), Sql.Bool(run.CancelRequested), Sql.Int(run.Attempts), Sql.Time(run.LeaseUntil), Sql.Time(run.CreatedAt),
        Sql.Time(run.UpdatedAt), Sql.Time(run.FinishedAt),
    ];
}
