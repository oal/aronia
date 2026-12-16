using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Aronia.Events;
using Aronia.Json;
using Aronia.Operations;
using Aronia.Problems;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Sqlite;

internal sealed partial class SqliteOperationStore(SqliteSession session) : SqliteStoreBase(session), IOperationStore
{
    private const string TokenColumns =
        "id, kind, token_hash, display, name, user_id, client, agent, scopes, roles, site_id, details, created_at, created_by, expires_at, last_used_at, revoked_at";

    private static TokenRow MapToken(SqliteDataReader r) => new(
        r.GetGuid(0), r.GetString(1), r.GetBytes(2), r.GetString(3), r.GetString(4), r.GetText(5), r.GetText(6), r.GetBoolean(7),
        r.GetTexts(8), r.GetTexts(9), r.GetText(10), r.GetObject(11), r.GetTime(12), r.GetActor(13),
        r.GetTimeOrNull(14), r.GetTimeOrNull(15), r.GetTimeOrNull(16));

    public async ValueTask InsertTokenAsync(TokenRow t, CancellationToken ct) =>
        await ExecuteAsync(
            "INSERT INTO api_tokens (id, kind, token_hash, display, name, user_id, client, agent, scopes, roles, site_id, details, created_at, created_by, expires_at, last_used_at, revoked_at) VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14, $15, $16, $17)",
            ct, Sql.Uuid(t.Id), Sql.Text(t.Kind), Sql.Bytes(t.TokenHash), Sql.Text(t.Display), Sql.Text(t.Name), Sql.Text(t.UserId), Sql.Text(t.Client),
            Sql.Bool(t.Agent), Sql.TextArray(t.Scopes), Sql.TextArray(t.Roles), Sql.Text(t.SiteId), Sql.Jsonb(t.Details), Sql.Time(t.CreatedAt),
            Sql.Actor(t.CreatedBy), Sql.Time(t.ExpiresAt), Sql.Time(t.LastUsedAt), Sql.Time(t.RevokedAt)).ConfigureAwait(false);

    public ValueTask<TokenRow?> FindTokenAsync(byte[] tokenHash, CancellationToken ct) =>
        SingleAsync($"SELECT {TokenColumns} FROM api_tokens WHERE token_hash = $1", MapToken, ct, Sql.Bytes(tokenHash));

    public ValueTask<TokenRow?> GetTokenAsync(Guid id, CancellationToken ct) =>
        SingleAsync($"SELECT {TokenColumns} FROM api_tokens WHERE id = $1", MapToken, ct, Sql.Uuid(id));

    public async ValueTask TouchTokenAsync(Guid id, DateTimeOffset at, CancellationToken ct) =>
        await ExecuteAsync("UPDATE api_tokens SET last_used_at = $2 WHERE id = $1 AND (last_used_at IS NULL OR last_used_at < $2)", ct, Sql.Uuid(id), Sql.Time(at)).ConfigureAwait(false);

    public async ValueTask InsertConfirmTokenAsync(ConfirmTokenRow t, CancellationToken ct) =>
        await ExecuteAsync(
            "INSERT INTO confirm_tokens (token_hash, actor, operation, input_hash, state_hash, created_at, expires_at) VALUES ($1, $2, $3, $4, $5, $6, $7)",
            ct, Sql.Bytes(t.TokenHash), Sql.Text(t.Actor), Sql.Text(t.Operation), Sql.Text(t.InputHash), Sql.Text(t.StateHash), Sql.Time(t.CreatedAt), Sql.Time(t.ExpiresAt))
            .ConfigureAwait(false);

    public ValueTask<ConfirmTokenRow?> GetConfirmTokenAsync(byte[] tokenHash, CancellationToken ct) =>
        SingleAsync(
            "SELECT token_hash, actor, operation, input_hash, state_hash, created_at, expires_at, used_at, result FROM confirm_tokens WHERE token_hash = $1",
            r => new ConfirmTokenRow(r.GetBytes(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetTime(5), r.GetTime(6),
                r.GetTimeOrNull(7), r.GetText(8)),
            ct, Sql.Bytes(tokenHash));

    public async ValueTask<bool> ClaimConfirmTokenAsync(byte[] tokenHash, DateTimeOffset now, string resultJson, CancellationToken ct) =>
        await ExecuteAsync("UPDATE confirm_tokens SET used_at = $2, result = $3 WHERE token_hash = $1 AND used_at IS NULL AND expires_at > $2",
            ct, Sql.Bytes(tokenHash), Sql.Time(now), Sql.Jsonb(resultJson)).ConfigureAwait(false) == 1;

    private const string RunColumns =
        "id, operation, actor, state, input, checkpoint, progress, result, problem, cancel_requested, attempts, lease_until, created_at, updated_at, finished_at";

    private static RunRow MapRun(SqliteDataReader r) => new(
        r.GetGuid(0), r.GetString(1), JsonSerializer.Deserialize(r.GetString(2), AroniaJson.Context.Actor)!, r.GetString(3), r.GetObject(4), r.GetObject(5),
        r.GetObject(6), r.IsDBNull(7) ? null : JsonNode.Parse(r.GetString(7)), r.IsDBNull(8) ? null : r.GetObject(8), r.GetBoolean(9), r.GetInt32(10),
        r.GetTimeOrNull(11), r.GetTime(12), r.GetTime(13), r.GetTimeOrNull(14));

    public async ValueTask<RunRow?> ClaimRunAsync(DateTimeOffset now, DateTimeOffset leaseUntil, CancellationToken ct)
    {
        const string due = "state IN ('queued', 'running') AND (lease_until IS NULL OR lease_until <= $1)";
        // Asked before writing, so an idle worker's polling doesn't queue for the writer.
        if ((await ListAsync($"SELECT 1 FROM runs WHERE {due} LIMIT 1", r => r.GetInt32(0), ct, Sql.Time(now)).ConfigureAwait(false)).Count == 0)
        {
            return null;
        }
        return (await WriteListAsync(
            $"""
            UPDATE runs SET state = 'running', lease_until = $2, attempts = attempts + 1, updated_at = $1
            WHERE id = (SELECT id FROM runs WHERE {due} ORDER BY created_at, id LIMIT 1)
            RETURNING {RunColumns}
            """,
            MapRun, ct, Sql.Time(now), Sql.Time(leaseUntil)).ConfigureAwait(false)).FirstOrDefault();
    }

    public ValueTask<IdempotencyRow?> GetIdempotencyAsync(string actor, string key, DateTimeOffset now, CancellationToken ct) =>
        SingleAsync(
            "SELECT actor, key, operation, request_hash, result, created_at, expires_at FROM idempotency_keys WHERE actor = $1 AND key = $2 AND expires_at > $3",
            r => new IdempotencyRow(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetTime(5), r.GetTime(6)),
            ct, Sql.Text(actor), Sql.Text(key), Sql.Time(now));

    public async ValueTask<bool> InsertIdempotencyAsync(IdempotencyRow row, CancellationToken ct)
    {
        // An expired row under the key is replaced; a live one (committed, or committing meanwhile) wins.
        var inserted = await ExecuteAsync(
            """
            INSERT INTO idempotency_keys (actor, key, operation, request_hash, result, created_at, expires_at)
            VALUES ($1, $2, $3, $4, $5, $6, $7)
            ON CONFLICT (actor, key) DO UPDATE SET operation = EXCLUDED.operation, request_hash = EXCLUDED.request_hash, result = EXCLUDED.result,
                created_at = EXCLUDED.created_at, expires_at = EXCLUDED.expires_at
            WHERE idempotency_keys.expires_at <= EXCLUDED.created_at
            """,
            ct, Sql.Text(row.Actor), Sql.Text(row.Key), Sql.Text(row.Operation), Sql.Text(row.RequestHash), Sql.Jsonb(row.ResultJson),
            Sql.Time(row.CreatedAt), Sql.Time(row.ExpiresAt)).ConfigureAwait(false);
        return inserted == 1;
    }

    public async ValueTask<IReadOnlyList<byte[]>> RevokeTokenAsync(Guid id, DateTimeOffset at, CancellationToken ct) =>
        await WriteListAsync("UPDATE api_tokens SET revoked_at = $2 WHERE (id = $1 OR details ->> 'parent' = $1) AND revoked_at IS NULL RETURNING token_hash",
            r => r.GetBytes(0), ct, Sql.Uuid(id), Sql.Time(at)).ConfigureAwait(false);
}
