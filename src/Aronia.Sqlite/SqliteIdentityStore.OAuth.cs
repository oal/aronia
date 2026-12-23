using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Aronia.Storage;

namespace Aronia.Sqlite;

/// <summary>The authorization server's requests, connections, codes, refresh and device grants, and clients (ADR 0023).</summary>
internal sealed partial class SqliteIdentityStore
{
    public ValueTask<ClientMetadataRow?> GetClientMetadataAsync(string clientId, CancellationToken ct) =>
        SingleAsync("SELECT client_id, document, fetched_at, expires_at FROM client_metadata_cache WHERE client_id = $1",
            r => new ClientMetadataRow(r.GetString(0), r.GetObject(1), r.GetTime(2), r.GetTime(3)), ct, Sql.Text(clientId));

    public ValueTask PutClientMetadataAsync(ClientMetadataRow row, CancellationToken ct) =>
        WriteAsync("""
            INSERT INTO client_metadata_cache (client_id, document, fetched_at, expires_at) VALUES ($1, $2, $3, $4)
            ON CONFLICT (client_id) DO UPDATE SET document = excluded.document, fetched_at = excluded.fetched_at, expires_at = excluded.expires_at
            """, ct, Sql.Text(row.ClientId), Sql.Jsonb(row.Document), Sql.Time(row.FetchedAt), Sql.Time(row.ExpiresAt));

    public ValueTask InsertAuthorizationRequestAsync(AuthorizationRequestRow row, CancellationToken ct) =>
        WriteAsync("INSERT INTO authorization_requests (id, binding_hash, request, user_id, csrf, created_at, expires_at) VALUES ($1, $2, $3, $4, $5, $6, $7)",
            ct, Sql.Uuid(row.Id), Sql.Bytes(row.BindingHash), Sql.Jsonb(row.Request), Sql.Text(row.UserId), Sql.Text(row.Csrf), Sql.Time(row.CreatedAt), Sql.Time(row.ExpiresAt));

    public ValueTask<AuthorizationRequestRow?> GetAuthorizationRequestAsync(Guid id, CancellationToken ct) =>
        SingleAsync("SELECT id, binding_hash, request, user_id, csrf, created_at, expires_at, ceremony FROM authorization_requests WHERE id = $1",
            r => new AuthorizationRequestRow(r.GetGuid(0), r.GetBytes(1), r.GetObject(2), r.GetText(3), r.GetString(4), r.GetTime(5), r.GetTime(6))
            {
                Ceremony = r.GetText(7),
            }, ct, Sql.Uuid(id));

    public ValueTask SetAuthorizationRequestUserAsync(Guid id, string userId, CancellationToken ct) =>
        WriteAsync("UPDATE authorization_requests SET user_id = $2 WHERE id = $1", ct, Sql.Uuid(id), Sql.Text(userId));

    public async ValueTask<bool> DeleteAuthorizationRequestAsync(Guid id, CancellationToken ct) =>
        await ExecuteAsync("DELETE FROM authorization_requests WHERE id = $1", ct, Sql.Uuid(id)).ConfigureAwait(false) == 1;

    public ValueTask SetAuthorizationRequestCeremonyAsync(Guid id, string? ceremony, CancellationToken ct) => SetCeremonyAsync("authorization_requests", id, ceremony, ct);

    public ValueTask<string?> TakeAuthorizationRequestCeremonyAsync(Guid id, CancellationToken ct) => TakeCeremonyAsync("authorization_requests", id, ct);

    private const string AuthorizationColumns = "id, user_id, client_id, client_name, scopes, audience, created_at, expires_at, revoked_at, issuer, first_party";

    private static AuthorizationRow MapAuthorization(SqliteDataReader r) =>
        new(r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetTexts(4), r.GetString(5), r.GetTime(6), r.GetTime(7), r.GetTimeOrNull(8), r.GetText(9), r.GetBoolean(10));

    public ValueTask InsertAuthorizationAsync(AuthorizationRow row, CancellationToken ct) =>
        WriteAsync($"INSERT INTO authorizations ({AuthorizationColumns}) VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11)",
            ct, Sql.Uuid(row.Id), Sql.Text(row.UserId), Sql.Text(row.ClientId), Sql.Text(row.ClientName), Sql.TextArray(row.Scopes), Sql.Text(row.Audience),
            Sql.Time(row.CreatedAt), Sql.Time(row.ExpiresAt), Sql.Time(row.RevokedAt), Sql.Text(row.Issuer), Sql.Bool(row.FirstParty));

    public ValueTask<AuthorizationRow?> GetAuthorizationAsync(Guid id, CancellationToken ct) =>
        SingleAsync($"SELECT {AuthorizationColumns} FROM authorizations WHERE id = $1", MapAuthorization, ct, Sql.Uuid(id));

    public async ValueTask<AuthorizationRow?> LockAuthorizationAsync(Guid id, CancellationToken ct)
    {
        await Session.BecomeWriterAsync(ct).ConfigureAwait(false);
        return await GetAuthorizationAsync(id, ct).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyList<byte[]>> RevokeAuthorizationAsync(Guid id, DateTimeOffset at, CancellationToken ct)
    {
        await LockTokensToRevokeAsync(ct).ConfigureAwait(false);
        await WriteAsync("UPDATE authorizations SET revoked_at = $2 WHERE id = $1 AND revoked_at IS NULL", ct, Sql.Uuid(id), Sql.Time(at)).ConfigureAwait(false);
        await WriteAsync("UPDATE oauth_grants SET used_at = coalesce(used_at, $2) WHERE authorization_id = $1", ct, Sql.Uuid(id), Sql.Time(at)).ConfigureAwait(false);
        return await WriteListAsync(RevokeAuthorizationTokensSql, r => r.GetBytes(0), ct, Sql.Uuid(id), Sql.Time(at)).ConfigureAwait(false);
    }

    /// <summary>
    /// Revokes the tokens that belong to a connection (<c>details.authorization</c>) and every token made with any of
    /// them (<c>details.parent</c>, recursively; tokens made by another token before the parent was recorded are found
    /// through its <c>created_by</c> service actor id). The lookups are index-backed (<c>api_tokens_authorization</c>,
    /// <c>api_tokens_parent</c>, <c>api_tokens_creator</c>), so a revoke never scans the token table: the <c>CROSS JOIN</c>
    /// makes SQLite go from the connection's tokens to those made with them, by an equality, which a partial index answers
    /// (an <c>IN</c> isn't one), with an id stripped of its column's affinity by the <c>+</c>, which an index on an
    /// expression has none of.
    /// </summary>
    internal const string RevokeAuthorizationTokensSql = """
        WITH RECURSIVE bound AS (SELECT id FROM api_tokens WHERE details ->> 'authorization' = $1),
        lineage(id) AS (
            SELECT id FROM bound
            UNION
            SELECT t.id FROM lineage l CROSS JOIN api_tokens t ON t.details ->> 'parent' = +l.id
            UNION
            SELECT t.id FROM lineage l CROSS JOIN api_tokens t ON t.created_by ->> 'id' = 'service:' || +l.id
                AND t.created_by ->> 'kind' = 'service' AND t.details ->> 'parent' IS NULL
        )
        UPDATE api_tokens SET revoked_at = $2
        WHERE revoked_at IS NULL AND id IN (SELECT id FROM lineage)
        RETURNING token_hash
        """;

    private const string GrantColumns = "token_hash, kind, authorization_id, details, created_at, expires_at, used_at, user_code_hash";

    private static OAuthGrantRow MapGrant(SqliteDataReader r) =>
        new(r.GetBytes(0), r.GetString(1), r.GetUuid(2), r.GetObject(3), r.GetTime(4), r.GetTime(5), r.GetTimeOrNull(6))
        {
            UserCodeHash = r.IsDBNull(7) ? null : r.GetBytes(7),
        };

    public ValueTask InsertGrantAsync(OAuthGrantRow row, CancellationToken ct) =>
        WriteAsync($"INSERT INTO oauth_grants ({GrantColumns}) VALUES ($1, $2, $3, $4, $5, $6, $7, $8)",
            ct, Sql.Bytes(row.TokenHash), Sql.Text(row.Kind), Sql.Uuid(row.AuthorizationId), Sql.Jsonb(row.Details), Sql.Time(row.CreatedAt), Sql.Time(row.ExpiresAt),
            Sql.Time(row.UsedAt), Sql.Bytes(row.UserCodeHash));

    public ValueTask<OAuthGrantRow?> FindGrantAsync(byte[] tokenHash, CancellationToken ct) =>
        SingleAsync($"SELECT {GrantColumns} FROM oauth_grants WHERE token_hash = $1", MapGrant, ct, Sql.Bytes(tokenHash));

    public async ValueTask<OAuthGrantRow?> LockGrantAsync(byte[] tokenHash, CancellationToken ct)
    {
        await Session.BecomeWriterAsync(ct).ConfigureAwait(false);
        return await FindGrantAsync(tokenHash, ct).ConfigureAwait(false);
    }

    public ValueTask<OAuthGrantRow?> FindDeviceGrantAsync(byte[] userCodeHash, CancellationToken ct) =>
        SingleAsync($"SELECT {GrantColumns} FROM oauth_grants WHERE user_code_hash = $1 AND kind = 'device'", MapGrant, ct, Sql.Bytes(userCodeHash));

    public ValueTask UpdateGrantAsync(byte[] tokenHash, Guid? authorizationId, JsonObject details, CancellationToken ct) =>
        WriteAsync("UPDATE oauth_grants SET authorization_id = $2, details = $3 WHERE token_hash = $1", ct, Sql.Bytes(tokenHash), Sql.Uuid(authorizationId), Sql.Jsonb(details));

    public async ValueTask<bool> ClaimGrantAsync(byte[] tokenHash, DateTimeOffset now, CancellationToken ct) =>
        await ExecuteAsync("UPDATE oauth_grants SET used_at = $2 WHERE token_hash = $1 AND used_at IS NULL", ct, Sql.Bytes(tokenHash), Sql.Time(now)).ConfigureAwait(false) == 1;

    public async ValueTask<IReadOnlyList<ConnectionRow>> ListConnectionsAsync(string? userId, bool ended, DateTimeOffset now, Guid? after, int limit, CancellationToken ct) =>
        await ListAsync(ConnectionsSql, r => new ConnectionRow(MapAuthorization(r), r.GetTimeOrNull(11)), ct,
            Sql.Text(userId), Sql.Bool(ended), Sql.Time(now), Sql.Uuid(after), Sql.Int(limit)).ConfigureAwait(false);

    internal const string ConnectionsSql = $"""
        SELECT {AuthorizationColumns}, (SELECT max(t.last_used_at) FROM api_tokens t WHERE t.details ->> 'authorization' = +a.id)
        FROM authorizations a
        WHERE ($1 IS NULL OR user_id = $1) AND ($2 OR (revoked_at IS NULL AND expires_at > $3)) AND ($4 IS NULL OR id < $4)
        ORDER BY id DESC LIMIT $5
        """;

    public async ValueTask<IReadOnlyList<AuthorizationRow>> FindConnectionsAsync(string userId, string clientId, string audience, DateTimeOffset now, CancellationToken ct) =>
        await ListAsync($"""
            SELECT {AuthorizationColumns} FROM authorizations
            WHERE client_id = $2 AND user_id = $1 AND audience = $3 AND revoked_at IS NULL AND expires_at > $4
            ORDER BY created_at DESC, id DESC
            """, MapAuthorization, ct, Sql.Text(userId), Sql.Text(clientId), Sql.Text(audience), Sql.Time(now)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<AuthorizationRow>> ListClientConnectionsAsync(string clientId, CancellationToken ct) =>
        await ListAsync($"SELECT {AuthorizationColumns} FROM authorizations WHERE client_id = $1 AND revoked_at IS NULL", MapAuthorization, ct, Sql.Text(clientId))
            .ConfigureAwait(false);

    private const string ClientColumns =
        "id, kind, name, metadata, roles, scopes, created_at, created_by, secret_hash, secret_display, secret_rotated_at, last_used_at, expires_at, registered_from";

    private static ClientRow MapClient(SqliteDataReader r) =>
        new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetObject(3), r.GetTexts(4), r.GetTexts(5), r.GetTime(6), r.IsDBNull(7) ? null : r.GetActor(7))
        {
            SecretHash = r.IsDBNull(8) ? null : r.GetBytes(8),
            SecretDisplay = r.GetText(9),
            SecretRotatedAt = r.GetTimeOrNull(10),
            LastUsedAt = r.GetTimeOrNull(11),
            ExpiresAt = r.GetTimeOrNull(12),
            RegisteredFrom = r.GetText(13),
        };

    public async ValueTask<bool> InsertClientAsync(ClientRow row, CancellationToken ct) =>
        await ExecuteAsync($"""
            INSERT INTO clients ({ClientColumns}) VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14) ON CONFLICT (id) DO NOTHING
            """, ct, Sql.Text(row.Id), Sql.Text(row.Kind), Sql.Text(row.Name), Sql.Jsonb(row.Metadata), Sql.TextArray(row.Roles), Sql.TextArray(row.Scopes),
            Sql.Time(row.CreatedAt), NullableActor(row.CreatedBy), Sql.Bytes(row.SecretHash), Sql.Text(row.SecretDisplay),
            Sql.Time(row.SecretRotatedAt), Sql.Time(row.LastUsedAt), Sql.Time(row.ExpiresAt), Sql.Text(row.RegisteredFrom)).ConfigureAwait(false) == 1;

    public ValueTask<ClientRow?> GetClientAsync(string id, CancellationToken ct) =>
        SingleAsync($"SELECT {ClientColumns} FROM clients WHERE id = $1", MapClient, ct, Sql.Text(id));

    public async ValueTask<IReadOnlyList<ClientRow>> ListClientsAsync(string? kind, string? after, int limit, CancellationToken ct) =>
        await ListAsync($"SELECT {ClientColumns} FROM clients WHERE ($1 IS NULL OR kind = $1) AND ($2 IS NULL OR id > $2) ORDER BY id LIMIT $3",
            MapClient, ct, Sql.Text(kind), Sql.Text(after), Sql.Int(limit)).ConfigureAwait(false);

    public async ValueTask LockRegistrationsAsync(CancellationToken ct) => await Session.BecomeWriterAsync(ct).ConfigureAwait(false);

    public async ValueTask<int> CountUnusedClientsAsync(DateTimeOffset now, CancellationToken ct) =>
        (await ListAsync("SELECT count(*) FROM clients WHERE kind = 'dynamic' AND last_used_at IS NULL AND expires_at > $1", r => r.GetInt32(0), ct, Sql.Time(now))
            .ConfigureAwait(false))[0];

    public async ValueTask<int> CountUnusedClientsFromAsync(string network, DateTimeOffset now, CancellationToken ct) =>
        (await ListAsync("SELECT count(*) FROM clients WHERE kind = 'dynamic' AND last_used_at IS NULL AND registered_from = $1 AND expires_at > $2",
            r => r.GetInt32(0), ct, Sql.Text(network), Sql.Time(now)).ConfigureAwait(false))[0];

    public async ValueTask<bool> EvictUnusedClientAsync(DateTimeOffset now, CancellationToken ct) =>
        await ExecuteAsync("""
            DELETE FROM clients WHERE id = (
                SELECT c.id FROM clients c
                JOIN (SELECT registered_from, count(*) AS unused FROM clients
                      WHERE kind = 'dynamic' AND last_used_at IS NULL AND expires_at > $1 GROUP BY registered_from) n
                  ON n.registered_from IS c.registered_from
                WHERE c.kind = 'dynamic' AND c.last_used_at IS NULL AND c.expires_at > $1
                  AND NOT EXISTS (SELECT 1 FROM authorizations a WHERE a.client_id = c.id)
                  AND NOT EXISTS (SELECT 1 FROM authorization_requests r WHERE r.request ->> 'clientId' = c.id AND r.expires_at > $1)
                ORDER BY n.unused DESC, c.created_at, c.id LIMIT 1)
            """, ct, Sql.Time(now)).ConfigureAwait(false) == 1;

    public ValueTask SetClientSecretAsync(string id, byte[] secretHash, string display, DateTimeOffset at, CancellationToken ct) =>
        WriteAsync("UPDATE clients SET secret_hash = $2, secret_display = $3, secret_rotated_at = $4 WHERE id = $1", ct, Sql.Text(id), Sql.Bytes(secretHash),
            Sql.Text(display), Sql.Time(at));

    public ValueTask UseClientAsync(string id, DateTimeOffset at, DateTimeOffset? keepUntil, CancellationToken ct) =>
        WriteAsync("""
            UPDATE clients SET last_used_at = $2, expires_at = CASE WHEN expires_at IS NULL OR $3 IS NULL THEN expires_at ELSE max(expires_at, $3) END WHERE id = $1
            """, ct, Sql.Text(id), Sql.Time(at), Sql.Time(keepUntil));

    public async ValueTask<bool> DeleteClientAsync(string id, CancellationToken ct) =>
        await ExecuteAsync("DELETE FROM clients WHERE id = $1", ct, Sql.Text(id)).ConfigureAwait(false) == 1;

    public ValueTask<int> PruneClientsAsync(DateTimeOffset now, CancellationToken ct) =>
        ExecuteAsync("""
            DELETE FROM clients WHERE kind = 'dynamic' AND expires_at <= $1
              AND NOT EXISTS (SELECT 1 FROM authorizations a WHERE a.client_id = clients.id AND a.revoked_at IS NULL AND a.expires_at > $1)
            """, ct, Sql.Time(now));

    public async ValueTask<IReadOnlyList<byte[]>> RevokeClientTokensAsync(string clientId, DateTimeOffset at, CancellationToken ct)
    {
        await LockTokensToRevokeAsync(ct).ConfigureAwait(false);
        return await WriteListAsync(RevokeClientTokensSql, r => r.GetBytes(0), ct, Sql.Text(clientId), Sql.Time(at)).ConfigureAwait(false);
    }

    internal const string RevokeClientTokensSql = """
        WITH RECURSIVE line(id) AS (
            SELECT id FROM api_tokens WHERE kind = 'oauth' AND user_id IS NULL AND details ->> 'clientId' = $1
            UNION
            SELECT t.id FROM line l CROSS JOIN api_tokens t ON t.details ->> 'parent' = +l.id
            UNION
            SELECT t.id FROM line l CROSS JOIN api_tokens t ON t.created_by ->> 'id' = 'service:' || +l.id
                AND t.created_by ->> 'kind' = 'service' AND t.details ->> 'parent' IS NULL
        )
        UPDATE api_tokens SET revoked_at = $2
        WHERE revoked_at IS NULL AND id IN (SELECT id FROM line)
        RETURNING token_hash
        """;
}
