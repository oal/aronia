using Npgsql;
using NpgsqlTypes;
using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.Postgres;

internal sealed class PostgresIdentityStore(NpgsqlConnection connection, NpgsqlTransaction transaction, string schema, PendingWrites writes)
    : PostgresStoreBase(connection, transaction, writes), IIdentityStore
{
    private readonly string _lockPrefix = "aronia:" + schema + ":user:";

    /// <summary>Serializes token creation and every token revocation (ADR 0022's token lock).</summary>
    private async ValueTask LockTokensAsync(CancellationToken ct) =>
        await LockAsync($"pg_advisory_xact_lock({PostgresOperationStore.TokensLockKey(schema)})", PostgresOperationStore.TokensBusy, ct).ConfigureAwait(false);

    public async ValueTask LockUserAccessAsync(string userId, bool exclusive, CancellationToken ct) =>
        await LockAsync($"{(exclusive ? "pg_advisory_xact_lock" : "pg_advisory_xact_lock_shared")}($1)", () => Fail.WriteBusy("the user's access (a change to it)"), ct,
            Sql.Long(Migrator.LockKey(_lockPrefix + userId)))
            .ConfigureAwait(false);

    public async ValueTask LockRoleManagersAsync(CancellationToken ct) =>
        await LockAsync("pg_advisory_xact_lock($1)", () => Fail.WriteBusy("who manages roles"), ct,
            Sql.Long(Migrator.LockKey("aronia:" + schema + ":roleManagers"))).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<UserGrantRow>> GetStoredHoldersAsync(IReadOnlyCollection<string> roles, bool localDeveloperGrants, CancellationToken ct) =>
        roles.Count == 0 ? [] : await ListAsync(
            $"""
            SELECT {RoleGrantColumns} FROM grants
            WHERE role = ANY ($1) AND limits_key = '' AND ($2 OR NOT local_developer)
              AND user_id IN (SELECT id FROM users WHERE disabled_at IS NULL AND NOT (last_sign_in_at IS NULL AND invited_at IS NOT NULL))
            ORDER BY user_id, role, source
            """, MapRoleGrant, ct, Sql.TextArray(roles), Sql.Bool(localDeveloperGrants)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<(UserRow User, IReadOnlyList<UserGrantRow> Grants)>> GetUsersWithRolesAsync(IReadOnlyCollection<string> roles, IReadOnlyCollection<string> ids, CancellationToken ct)
    {
        // A row per grant, and one for a user without any.
        var rows = await ListAsync(UsersWithRolesSql, r => (User: MapUser(r, 0), Grant: r.IsDBNull(GrantAt) ? null : MapRoleGrant(r, GrantAt)), ct,
            Sql.TextArray(roles), Sql.TextArray(ids)).ConfigureAwait(false);
        return [.. rows.GroupBy(r => r.User.Id, StringComparer.Ordinal).Select(g => (g.First().User, (IReadOnlyList<UserGrantRow>)[.. g.Select(r => r.Grant).OfType<UserGrantRow>()]))];
    }

    private static readonly int GrantAt = UserColumns.Split(", ").Length;

    private static readonly string UsersWithRolesSql = $"""
        SELECT {Of("u", UserColumns)}, {Of("g", RoleGrantColumns)} FROM users u LEFT JOIN grants g ON g.user_id = u.id
        WHERE u.disabled_at IS NULL AND NOT (u.last_sign_in_at IS NULL AND u.invited_at IS NOT NULL)
          AND (u.id = ANY ($2) OR u.id IN (SELECT user_id FROM grants WHERE role = ANY ($1)))
        ORDER BY u.id, g.role, g.source, g.limits_key
        """;

    private static string Of(string alias, string columns) => string.Join(", ", columns.Split(", ").Select(c => alias + "." + c));

    public async ValueTask LockInviteesAsync(string inviterId, CancellationToken ct) =>
        await ListAsync("SELECT id FROM users WHERE invited_by ->> 'id' = $1 ORDER BY id FOR NO KEY UPDATE", r => r.GetString(0), ct, Sql.Text(inviterId)).ConfigureAwait(false);

    public async ValueTask<bool> ShareUserAsync(string userId, CancellationToken ct) =>
        await SingleAsync("SELECT id FROM users WHERE id = $1 FOR KEY SHARE", r => r.GetString(0), ct, Sql.Text(userId)).ConfigureAwait(false) is not null;

    private static NpgsqlParameter Bytes(byte[] value) => new() { Value = value, NpgsqlDbType = NpgsqlDbType.Bytea };

    private static UserRow MapUser(NpgsqlDataReader r) => MapUser(r, 0);

    /// <summary>A user whose columns start at <paramref name="at"/>.</summary>
    internal static UserRow MapUser(NpgsqlDataReader r, int at) => new(r.GetString(at + 0), r.GetText(at + 1), r.GetText(at + 2), r.GetTime(at + 3), r.GetTimeOrNull(at + 4))
    {
        InvitedAt = r.GetTimeOrNull(at + 5),
        InvitedBy = r.IsDBNull(at + 6) ? null : r.GetActor(at + 6),
        DisabledAt = r.GetTimeOrNull(at + 7),
        Language = r.GetText(at + 8),
    };

    internal const string UserColumns = "id, email, name, created_at, last_sign_in_at, invited_at, invited_by::text, disabled_at, language";

    private const string UserInsertColumns = "id, email, name, created_at, last_sign_in_at";

    public async ValueTask<UserRow> SignInAsync(string provider, string subject, string userId, string? email, string? name, DateTimeOffset now, CancellationToken ct)
    {
        // The login decides the user once linked; a first sign-in links (provider, subject) to the user with that id.
        var linked = await SingleAsync("SELECT user_id FROM user_logins WHERE provider = $1 AND subject = $2", r => r.GetString(0), ct, Sql.Text(provider), Sql.Text(subject))
            .ConfigureAwait(false);
        var id = linked ?? userId;
        var user = (await SingleAsync($"""
            INSERT INTO users ({UserInsertColumns}) VALUES ($1, $2, $3, $4, $4)
            ON CONFLICT (id) DO UPDATE SET email = coalesce(EXCLUDED.email, users.email), name = coalesce(EXCLUDED.name, users.name), last_sign_in_at = EXCLUDED.last_sign_in_at
            RETURNING {UserColumns}
            """, MapUser, ct, Sql.Text(id), Sql.Text(email), Sql.Text(name), Sql.Time(now)).ConfigureAwait(false))!;
        if (linked is null)
        {
            await ExecuteAsync("INSERT INTO user_logins (provider, subject, user_id, created_at) VALUES ($1, $2, $3, $4) ON CONFLICT DO NOTHING",
                ct, Sql.Text(provider), Sql.Text(subject), Sql.Text(id), Sql.Time(now)).ConfigureAwait(false);
        }
        return user;
    }

    public ValueTask<UserRow?> GetUserAsync(string id, CancellationToken ct) =>
        SingleAsync($"SELECT {UserColumns} FROM users WHERE id = $1", MapUser, ct, Sql.Text(id));

    public async ValueTask<IReadOnlyDictionary<string, string>> GetActorNamesAsync(IReadOnlyCollection<string> ids, CancellationToken ct)
    {
        if (ids.Count == 0)
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }
        var services = ids.Where(id => id.StartsWith("service:", StringComparison.Ordinal)).Select(id => id["service:".Length..]).ToList();
        var tokens = services.Select(s => Guid.TryParse(s, out var g) ? g : (Guid?)null).OfType<Guid>().ToArray();
        var rows = await ListAsync(
            """
            SELECT u.id, coalesce(nullif(u.name, ''), u.email) FROM users u WHERE u.id = ANY ($1) AND coalesce(nullif(u.name, ''), u.email) IS NOT NULL
            UNION ALL SELECT 'service:' || t.id::text, t.name FROM api_tokens t WHERE t.id = ANY ($2)
            UNION ALL SELECT 'service:' || c.id, c.name FROM clients c WHERE c.id = ANY ($3)
            """,
            r => (r.GetString(0), r.GetString(1)), ct, Sql.TextArray(ids), Sql.UuidArray(tokens), Sql.TextArray(services)).ConfigureAwait(false);
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (id, name) in rows)
        {
            names.TryAdd(id, name);
        }
        return names;
    }

    public ValueTask<ClientMetadataRow?> GetClientMetadataAsync(string clientId, CancellationToken ct) =>
        SingleAsync("SELECT client_id, document::text, fetched_at, expires_at FROM client_metadata_cache WHERE client_id = $1",
            r => new ClientMetadataRow(r.GetString(0), r.GetObject(1), r.GetTime(2), r.GetTime(3)), ct, Sql.Text(clientId));

    public async ValueTask PutClientMetadataAsync(ClientMetadataRow row, CancellationToken ct) =>
        await ExecuteAsync("""
            INSERT INTO client_metadata_cache (client_id, document, fetched_at, expires_at) VALUES ($1, $2, $3, $4)
            ON CONFLICT (client_id) DO UPDATE SET document = EXCLUDED.document, fetched_at = EXCLUDED.fetched_at, expires_at = EXCLUDED.expires_at
            """, ct, Sql.Text(row.ClientId), Sql.Jsonb(row.Document), Sql.Time(row.FetchedAt), Sql.Time(row.ExpiresAt)).ConfigureAwait(false);

    public async ValueTask InsertAuthorizationRequestAsync(AuthorizationRequestRow row, CancellationToken ct) =>
        await ExecuteAsync("INSERT INTO authorization_requests (id, binding_hash, request, user_id, csrf, created_at, expires_at) VALUES ($1, $2, $3, $4, $5, $6, $7)",
            ct, Sql.Uuid(row.Id), Bytes(row.BindingHash), Sql.Jsonb(row.Request), Sql.Text(row.UserId), Sql.Text(row.Csrf), Sql.Time(row.CreatedAt), Sql.Time(row.ExpiresAt))
            .ConfigureAwait(false);

    public ValueTask<AuthorizationRequestRow?> GetAuthorizationRequestAsync(Guid id, CancellationToken ct) =>
        SingleAsync("SELECT id, binding_hash, request::text, user_id, csrf, created_at, expires_at, ceremony FROM authorization_requests WHERE id = $1",
            r => new AuthorizationRequestRow(r.GetGuid(0), r.GetFieldValue<byte[]>(1), r.GetObject(2), r.GetText(3), r.GetString(4), r.GetTime(5), r.GetTime(6))
            {
                Ceremony = r.GetText(7),
            }, ct, Sql.Uuid(id));

    public async ValueTask SetAuthorizationRequestUserAsync(Guid id, string userId, CancellationToken ct) =>
        await ExecuteAsync("UPDATE authorization_requests SET user_id = $2 WHERE id = $1", ct, Sql.Uuid(id), Sql.Text(userId)).ConfigureAwait(false);

    public async ValueTask<bool> DeleteAuthorizationRequestAsync(Guid id, CancellationToken ct) =>
        await ExecuteAsync("DELETE FROM authorization_requests WHERE id = $1", ct, Sql.Uuid(id)).ConfigureAwait(false) == 1;

    private const string AuthorizationColumns = "id, user_id, client_id, client_name, scopes, audience, created_at, expires_at, revoked_at, issuer, first_party";

    public async ValueTask InsertAuthorizationAsync(AuthorizationRow row, CancellationToken ct) =>
        await ExecuteAsync($"INSERT INTO authorizations ({AuthorizationColumns}) VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11)",
            ct, Sql.Uuid(row.Id), Sql.Text(row.UserId), Sql.Text(row.ClientId), Sql.Text(row.ClientName), Sql.TextArray(row.Scopes), Sql.Text(row.Audience),
            Sql.Time(row.CreatedAt), Sql.Time(row.ExpiresAt), Sql.Time(row.RevokedAt), Sql.Text(row.Issuer), Sql.Bool(row.FirstParty)).ConfigureAwait(false);

    public ValueTask<AuthorizationRow?> GetAuthorizationAsync(Guid id, CancellationToken ct) =>
        SingleAsync($"SELECT {AuthorizationColumns} FROM authorizations WHERE id = $1", MapAuthorization, ct, Sql.Uuid(id));

    private static AuthorizationRow MapAuthorization(NpgsqlDataReader r) =>
        new(r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetFieldValue<string[]>(4), r.GetString(5), r.GetTime(6), r.GetTime(7), r.GetTimeOrNull(8), r.GetText(9), r.GetBoolean(10));

    public ValueTask<AuthorizationRow?> LockAuthorizationAsync(Guid id, CancellationToken ct) =>
        SingleAsync($"SELECT {AuthorizationColumns} FROM authorizations WHERE id = $1 FOR SHARE", MapAuthorization, ct, Sql.Uuid(id));

    public async ValueTask<IReadOnlyList<byte[]>> RevokeAuthorizationAsync(Guid id, DateTimeOffset at, CancellationToken ct)
    {
        await LockTokensAsync(ct).ConfigureAwait(false);
        await ExecuteAsync("UPDATE authorizations SET revoked_at = $2 WHERE id = $1 AND revoked_at IS NULL", ct, Sql.Uuid(id), Sql.Time(at)).ConfigureAwait(false);
        await ExecuteAsync("UPDATE oauth_grants SET used_at = coalesce(used_at, $2) WHERE authorization_id = $1", ct, Sql.Uuid(id), Sql.Time(at)).ConfigureAwait(false);
        return await ListAsync(RevokeAuthorizationTokensSql, r => (byte[])r.GetValue(0), ct, Sql.Uuid(id), Sql.Time(at)).ConfigureAwait(false);
    }

    /// <summary>
    /// Revokes the tokens that belong to a connection (<c>details.authorization</c>: its access tokens, and the tokens made
    /// with them, which inherit it), and every token made with any of those (<c>details.parent</c>, recursively; tokens
    /// made by another token before its parent was recorded are found through its <c>created_by</c> service actor id).
    /// The lookups are index-backed (<c>api_tokens_authorization</c>, <c>api_tokens_parent</c>,
    /// <c>api_tokens_creator</c>), so a revoke never scans the token table.
    /// </summary>
    internal const string RevokeAuthorizationTokensSql = """
        WITH RECURSIVE bound AS (SELECT id FROM api_tokens WHERE details ? 'authorization' AND details ->> 'authorization' = $1::text),
        lineage(id) AS (
            SELECT id FROM bound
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

    public async ValueTask InsertGrantAsync(OAuthGrantRow row, CancellationToken ct) =>
        await ExecuteAsync("""
            INSERT INTO oauth_grants (token_hash, kind, authorization_id, details, created_at, expires_at, used_at, user_code_hash) VALUES ($1, $2, $3, $4, $5, $6, $7, $8)
            """, ct, Bytes(row.TokenHash), Sql.Text(row.Kind), Sql.Uuid(row.AuthorizationId), Sql.Jsonb(row.Details), Sql.Time(row.CreatedAt), Sql.Time(row.ExpiresAt),
            Sql.Time(row.UsedAt), NullableBytes(row.UserCodeHash)).ConfigureAwait(false);

    private static NpgsqlParameter NullableBytes(byte[]? value) => new() { Value = (object?)value ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Bytea };

    private const string GrantColumns = "token_hash, kind, authorization_id, details::text, created_at, expires_at, used_at, user_code_hash";

    private static OAuthGrantRow MapGrant(NpgsqlDataReader r) =>
        new(r.GetFieldValue<byte[]>(0), r.GetString(1), r.GetUuid(2), r.GetObject(3), r.GetTime(4), r.GetTime(5), r.GetTimeOrNull(6))
        {
            UserCodeHash = r.IsDBNull(7) ? null : r.GetFieldValue<byte[]>(7),
        };

    public ValueTask<OAuthGrantRow?> FindGrantAsync(byte[] tokenHash, CancellationToken ct) =>
        SingleAsync($"SELECT {GrantColumns} FROM oauth_grants WHERE token_hash = $1", MapGrant, ct, Bytes(tokenHash));

    public ValueTask<OAuthGrantRow?> LockGrantAsync(byte[] tokenHash, CancellationToken ct) =>
        SingleAsync($"SELECT {GrantColumns} FROM oauth_grants WHERE token_hash = $1 FOR UPDATE", MapGrant, ct, Bytes(tokenHash));

    public ValueTask<OAuthGrantRow?> FindDeviceGrantAsync(byte[] userCodeHash, CancellationToken ct) =>
        SingleAsync($"SELECT {GrantColumns} FROM oauth_grants WHERE user_code_hash = $1 AND kind = 'device'", MapGrant, ct, Bytes(userCodeHash));

    public async ValueTask UpdateGrantAsync(byte[] tokenHash, Guid? authorizationId, System.Text.Json.Nodes.JsonObject details, CancellationToken ct) =>
        await ExecuteAsync("UPDATE oauth_grants SET authorization_id = $2, details = $3 WHERE token_hash = $1", ct, Bytes(tokenHash), Sql.Uuid(authorizationId), Sql.Jsonb(details))
            .ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<ConnectionRow>> ListConnectionsAsync(string? userId, bool ended, DateTimeOffset now, Guid? after, int limit, CancellationToken ct) =>
        await ListAsync($"""
            SELECT {Prefixed("a", AuthorizationColumns)},
                   (SELECT max(t.last_used_at) FROM api_tokens t WHERE t.details ? 'authorization' AND t.details ->> 'authorization' = a.id::text)
            FROM authorizations a
            WHERE ($1::text IS NULL OR a.user_id = $1) AND ($2 OR (a.revoked_at IS NULL AND a.expires_at > $3)) AND ($4::uuid IS NULL OR a.id < $4)
            ORDER BY a.id DESC LIMIT $5
            """, r => new ConnectionRow(MapAuthorization(r), r.GetTimeOrNull(11)), ct, Sql.Text(userId), Sql.Bool(ended), Sql.Time(now), Sql.Uuid(after), Sql.Int(limit))
            .ConfigureAwait(false);

    private static string Prefixed(string alias, string columns) => string.Join(", ", columns.Split(", ").Select(c => alias + "." + c));

    public async ValueTask<IReadOnlyList<AuthorizationRow>> FindConnectionsAsync(string userId, string clientId, string audience, DateTimeOffset now, CancellationToken ct) =>
        await ListAsync($"""
            SELECT {AuthorizationColumns} FROM authorizations
            WHERE client_id = $2 AND user_id = $1 AND audience = $3 AND revoked_at IS NULL AND expires_at > $4
            ORDER BY created_at DESC
            """, MapAuthorization, ct, Sql.Text(userId), Sql.Text(clientId), Sql.Text(audience), Sql.Time(now)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<AuthorizationRow>> ListClientConnectionsAsync(string clientId, CancellationToken ct) =>
        await ListAsync($"SELECT {AuthorizationColumns} FROM authorizations WHERE client_id = $1 AND revoked_at IS NULL", MapAuthorization, ct, Sql.Text(clientId))
            .ConfigureAwait(false);

    private const string ClientColumns =
        "id, kind, name, metadata::text, roles, scopes, created_at, created_by::text, secret_hash, secret_display, secret_rotated_at, last_used_at, expires_at, registered_from";

    private static ClientRow MapClient(NpgsqlDataReader r) =>
        new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetObject(3), r.GetFieldValue<string[]>(4), r.GetFieldValue<string[]>(5), r.GetTime(6),
            r.IsDBNull(7) ? null : r.GetActor(7))
        {
            SecretHash = r.IsDBNull(8) ? null : r.GetFieldValue<byte[]>(8),
            SecretDisplay = r.GetText(9),
            SecretRotatedAt = r.GetTimeOrNull(10),
            LastUsedAt = r.GetTimeOrNull(11),
            ExpiresAt = r.GetTimeOrNull(12),
            RegisteredFrom = r.GetText(13),
        };

    public async ValueTask<bool> InsertClientAsync(ClientRow row, CancellationToken ct) =>
        await ExecuteAsync("""
            INSERT INTO clients (id, kind, name, metadata, roles, scopes, created_at, created_by, secret_hash, secret_display, secret_rotated_at, last_used_at, expires_at, registered_from)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14) ON CONFLICT (id) DO NOTHING
            """, ct, Sql.Text(row.Id), Sql.Text(row.Kind), Sql.Text(row.Name), Sql.Jsonb(row.Metadata), Sql.TextArray(row.Roles), Sql.TextArray(row.Scopes),
            Sql.Time(row.CreatedAt), row.CreatedBy is { } by ? Sql.Actor(by) : Sql.NullableJsonb(null), NullableBytes(row.SecretHash), Sql.Text(row.SecretDisplay),
            Sql.Time(row.SecretRotatedAt), Sql.Time(row.LastUsedAt), Sql.Time(row.ExpiresAt), Sql.Text(row.RegisteredFrom)).ConfigureAwait(false) == 1;

    public ValueTask<ClientRow?> GetClientAsync(string id, CancellationToken ct) =>
        SingleAsync($"SELECT {ClientColumns} FROM clients WHERE id = $1", MapClient, ct, Sql.Text(id));

    public async ValueTask<IReadOnlyList<ClientRow>> ListClientsAsync(string? kind, string? after, int limit, CancellationToken ct) =>
        await ListAsync($"""
            SELECT {ClientColumns} FROM clients WHERE ($1::text IS NULL OR kind = $1) AND ($2::text IS NULL OR id > $2) ORDER BY id LIMIT $3
            """, MapClient, ct, Sql.Text(kind), Sql.Text(after), Sql.Int(limit)).ConfigureAwait(false);

    public async ValueTask LockRegistrationsAsync(CancellationToken ct) =>
        await LockAsync("pg_advisory_xact_lock($1)", () => Fail.WriteBusy("client registrations"), ct,
            Sql.Long(Migrator.LockKey("aronia:" + schema + ":registrations"))).ConfigureAwait(false);

    public async ValueTask<int> CountUnusedClientsAsync(DateTimeOffset now, CancellationToken ct)
    {
        await using var command = await CommandAsync(ct, "SELECT count(*)::int FROM clients WHERE kind = 'dynamic' AND last_used_at IS NULL AND expires_at > $1", Sql.Time(now));
        return (int)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
    }

    public async ValueTask<int> CountUnusedClientsFromAsync(string network, DateTimeOffset now, CancellationToken ct)
    {
        await using var command = await CommandAsync(ct, "SELECT count(*)::int FROM clients WHERE kind = 'dynamic' AND last_used_at IS NULL AND registered_from = $1 AND expires_at > $2",
            Sql.Text(network), Sql.Time(now));
        return (int)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
    }

    public async ValueTask<bool> EvictUnusedClientAsync(DateTimeOffset now, CancellationToken ct) =>
        await ExecuteAsync("""
            DELETE FROM clients WHERE id = (
                SELECT c.id FROM clients c
                JOIN (SELECT registered_from, count(*) AS unused FROM clients
                      WHERE kind = 'dynamic' AND last_used_at IS NULL AND expires_at > $1 GROUP BY registered_from) n
                  ON n.registered_from IS NOT DISTINCT FROM c.registered_from
                WHERE c.kind = 'dynamic' AND c.last_used_at IS NULL AND c.expires_at > $1
                  AND NOT EXISTS (SELECT 1 FROM authorizations a WHERE a.client_id = c.id)
                  AND NOT EXISTS (SELECT 1 FROM authorization_requests r WHERE r.request ->> 'clientId' = c.id AND r.expires_at > $1)
                ORDER BY n.unused DESC, c.created_at, c.id LIMIT 1 FOR UPDATE OF c SKIP LOCKED)
            """, ct, Sql.Time(now)).ConfigureAwait(false) == 1;

    public async ValueTask SetClientSecretAsync(string id, byte[] secretHash, string display, DateTimeOffset at, CancellationToken ct) =>
        await ExecuteAsync("UPDATE clients SET secret_hash = $2, secret_display = $3, secret_rotated_at = $4 WHERE id = $1", ct, Sql.Text(id), Bytes(secretHash),
            Sql.Text(display), Sql.Time(at)).ConfigureAwait(false);

    public async ValueTask UseClientAsync(string id, DateTimeOffset at, DateTimeOffset? keepUntil, CancellationToken ct) =>
        await ExecuteAsync("""
            UPDATE clients SET last_used_at = $2,
                expires_at = CASE WHEN expires_at IS NULL OR $3::timestamptz IS NULL THEN expires_at ELSE greatest(expires_at, $3::timestamptz) END
            WHERE id = $1
            """, ct, Sql.Text(id), Sql.Time(at), Sql.Time(keepUntil)).ConfigureAwait(false);

    public async ValueTask<bool> DeleteClientAsync(string id, CancellationToken ct) =>
        await ExecuteAsync("DELETE FROM clients WHERE id = $1", ct, Sql.Text(id)).ConfigureAwait(false) == 1;

    public async ValueTask<int> PruneClientsAsync(DateTimeOffset now, CancellationToken ct) =>
        await ExecuteAsync("""
            DELETE FROM clients c WHERE c.kind = 'dynamic' AND c.expires_at <= $1
              AND NOT EXISTS (SELECT 1 FROM authorizations a WHERE a.client_id = c.id AND a.revoked_at IS NULL AND a.expires_at > $1)
            """, ct, Sql.Time(now)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<byte[]>> RevokeClientTokensAsync(string clientId, DateTimeOffset at, CancellationToken ct)
    {
        await LockTokensAsync(ct).ConfigureAwait(false);
        return await ListAsync(RevokeClientTokensSql, r => (byte[])r.GetValue(0), ct, Sql.Text(clientId), Sql.Time(at)).ConfigureAwait(false);
    }

    internal const string RevokeClientTokensSql = """
        WITH RECURSIVE line(id) AS (
            SELECT id FROM api_tokens WHERE kind = 'oauth' AND user_id IS NULL AND details ->> 'clientId' = $1
            UNION
            SELECT c.id FROM line l
            JOIN LATERAL (
                SELECT t.id FROM api_tokens t WHERE t.details ? 'parent' AND t.details ->> 'parent' = l.id::text
                UNION
                SELECT t.id FROM api_tokens t WHERE t.details ->> 'parent' IS NULL AND t.created_by ->> 'kind' = 'service'
                    AND t.created_by ->> 'id' = 'service:' || l.id::text
            ) c ON true
        )
        UPDATE api_tokens SET revoked_at = $2
        WHERE revoked_at IS NULL AND id IN (SELECT id FROM line)
        RETURNING token_hash
        """;

    public async ValueTask<bool> ClaimGrantAsync(byte[] tokenHash, DateTimeOffset now, CancellationToken ct) =>
        await ExecuteAsync("UPDATE oauth_grants SET used_at = $2 WHERE token_hash = $1 AND used_at IS NULL", ct, Bytes(tokenHash), Sql.Time(now)).ConfigureAwait(false) == 1;

    public async ValueTask SetAuthorizationRequestCeremonyAsync(Guid id, string? ceremony, CancellationToken ct) =>
        await ExecuteAsync("UPDATE authorization_requests SET ceremony = $2 WHERE id = $1", ct, Sql.Uuid(id), Sql.Text(ceremony)).ConfigureAwait(false);

    public ValueTask<string?> TakeAuthorizationRequestCeremonyAsync(Guid id, CancellationToken ct) =>
        SingleAsync("""
            UPDATE authorization_requests r SET ceremony = NULL FROM (SELECT id, ceremony FROM authorization_requests WHERE id = $1 FOR UPDATE) old
            WHERE r.id = old.id AND old.ceremony IS NOT NULL RETURNING old.ceremony
            """, r => r.GetString(0), ct, Sql.Uuid(id));

    public ValueTask<string?> TakeFlowCeremonyAsync(Guid id, CancellationToken ct) =>
        SingleAsync("""
            UPDATE user_flows f SET ceremony = NULL FROM (SELECT id, ceremony FROM user_flows WHERE id = $1 FOR UPDATE) old
            WHERE f.id = old.id AND old.ceremony IS NOT NULL RETURNING old.ceremony
            """, r => r.GetString(0), ct, Sql.Uuid(id));

    public ValueTask<string?> FindLoginAsync(string provider, string subject, CancellationToken ct) =>
        SingleAsync("SELECT user_id FROM user_logins WHERE provider = $1 AND subject = $2", r => r.GetString(0), ct, Sql.Text(provider), Sql.Text(subject));

    public async ValueTask LinkLoginAsync(string provider, string subject, string userId, DateTimeOffset now, CancellationToken ct) =>
        await ExecuteAsync("INSERT INTO user_logins (provider, subject, user_id, created_at) VALUES ($1, $2, $3, $4) ON CONFLICT DO NOTHING",
            ct, Sql.Text(provider), Sql.Text(subject), Sql.Text(userId), Sql.Time(now)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<string>> GetLoginsAsync(string userId, CancellationToken ct) =>
        await ListAsync("SELECT DISTINCT provider FROM user_logins WHERE user_id = $1 ORDER BY provider", r => r.GetString(0), ct, Sql.Text(userId)).ConfigureAwait(false);

    public async ValueTask<bool> InsertUserAsync(UserRow row, CancellationToken ct) =>
        await ExecuteAsync("""
            INSERT INTO users (id, email, name, created_at, last_sign_in_at, invited_at, invited_by, disabled_at, language) VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9)
            ON CONFLICT (id) DO NOTHING
            """, ct, Sql.Text(row.Id), Sql.Text(row.Email), Sql.Text(row.Name), Sql.Time(row.CreatedAt), Sql.Time(row.LastSignInAt), Sql.Time(row.InvitedAt),
            row.InvitedBy is { } by ? Sql.Actor(by) : Sql.NullableJsonb(null), Sql.Time(row.DisabledAt), Sql.Text(row.Language)).ConfigureAwait(false) == 1;

    public ValueTask<UserRow?> LockUserAsync(string id, CancellationToken ct) =>
        SingleAsync($"SELECT {UserColumns} FROM users WHERE id = $1 FOR UPDATE", MapUser, ct, Sql.Text(id));

    public async ValueTask<UserRow> RecordSignInAsync(string id, string? email, string? name, DateTimeOffset now, CancellationToken ct) =>
        (await SingleAsync($"""
            UPDATE users SET email = coalesce($2, email), name = coalesce($3, name), last_sign_in_at = $4, invited_at = NULL, invited_by = NULL
            WHERE id = $1 RETURNING {UserColumns}
            """, MapUser, ct, Sql.Text(id), Sql.Text(email), Sql.Text(name), Sql.Time(now)).ConfigureAwait(false))!;

    public async ValueTask SetUserInvitedAsync(string id, DateTimeOffset? at, Operations.ActorRef? by, string? name, CancellationToken ct) =>
        await ExecuteAsync("UPDATE users SET invited_at = $2, invited_by = $3, name = coalesce($4, name) WHERE id = $1", ct, Sql.Text(id), Sql.Time(at),
            by is { } actor ? Sql.Actor(actor) : Sql.NullableJsonb(null), Sql.Text(name)).ConfigureAwait(false);

    public async ValueTask SetUserDisabledAsync(string id, DateTimeOffset? at, CancellationToken ct) =>
        await ExecuteAsync("UPDATE users SET disabled_at = $2 WHERE id = $1", ct, Sql.Text(id), Sql.Time(at)).ConfigureAwait(false);

    public async ValueTask SetUserLanguageAsync(string id, string? language, CancellationToken ct) =>
        await ExecuteAsync("UPDATE users SET language = $2 WHERE id = $1", ct, Sql.Text(id), Sql.Text(language)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<UserRow>> ListUsersAsync(string? after, int limit, string? pattern, string? state, CancellationToken ct) =>
        await ListAsync($"""
            SELECT {UserColumns} FROM users
            WHERE ($1::text IS NULL OR id > $1)
              AND ($3::text IS NULL OR id ILIKE $3 OR email ILIKE $3 OR name ILIKE $3)
              AND CASE $4::text WHEN 'disabled' THEN disabled_at IS NOT NULL
                                WHEN 'invited' THEN disabled_at IS NULL AND last_sign_in_at IS NULL AND invited_at IS NOT NULL
                                WHEN 'active' THEN disabled_at IS NULL AND NOT (last_sign_in_at IS NULL AND invited_at IS NOT NULL)
                                ELSE true END
            ORDER BY id LIMIT $2
            """, MapUser, ct, Sql.Text(after), Sql.Int(limit), Sql.Text(pattern), Sql.Text(state)).ConfigureAwait(false);

    public async ValueTask<DateTimeOffset?> GetInvitationExpiryAsync(string userId, CancellationToken ct)
    {
        await using var command = await CommandAsync(ct, """
            SELECT max(expires_at) FROM (
                SELECT expires_at FROM user_links WHERE user_id = $1 AND kind = 'invitation' AND used_at IS NULL
                UNION ALL SELECT expires_at FROM recovery_requests WHERE user_id = $1 AND kind = 'invitation' AND expires_at IS NOT NULL
            ) invitation
            """, Sql.Text(userId));
        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is DateTime at ? new DateTimeOffset(DateTime.SpecifyKind(at, DateTimeKind.Utc)) : null;
    }

    /// <summary>
    /// Deletes the user's token rows: their own tokens, the tokens that belong to their connections, the tokens they made,
    /// and every token made with any of those (<c>details.parent</c>, recursively). <c>created_by</c> and
    /// <c>details.parent</c> are read before the deletion's pseudonymization rewrites the creator.
    /// </summary>
    internal const string DeleteUserTokensSql = """
        WITH RECURSIVE roots(id) AS (
            SELECT id FROM api_tokens WHERE user_id = $1
            UNION
            SELECT t.id FROM authorizations a JOIN api_tokens t
                ON t.details ? 'authorization' AND t.details ->> 'authorization' = a.id::text
            WHERE a.user_id = $1
            UNION
            SELECT id FROM api_tokens WHERE created_by ->> 'kind' = 'user' AND created_by ->> 'id' = $1
        ),
        lineage(id) AS (
            SELECT id FROM roots
            UNION
            SELECT c.id FROM lineage l
            JOIN LATERAL (
                SELECT t.id FROM api_tokens t WHERE t.details ? 'parent' AND t.details ->> 'parent' = l.id::text
                UNION
                SELECT t.id FROM api_tokens t WHERE t.details ->> 'parent' IS NULL AND t.created_by ->> 'kind' = 'service'
                    AND t.created_by ->> 'id' = 'service:' || l.id::text
            ) c ON true
        )
        DELETE FROM api_tokens WHERE id IN (SELECT id FROM lineage)
        """;

    public async ValueTask DeleteUserAsync(string id, string pseudonym, CancellationToken ct)
    {
        await LockTokensAsync(ct).ConfigureAwait(false);
        // The audit trail stays, under a pseudonymous id, without the person's name or email (docs/spec/09-security.md#audit).
        // As the actor: their id, and a client name that spells it (a personal token named after them), name the pseudonym.
        await ExecuteAsync($"UPDATE events SET actor = {Pseudonymized("actor")} WHERE actor ->> 'id' = $1", ct, Sql.Text(id), Sql.Text(pseudonym)).ConfigureAwait(false);
        await ExecuteAsync("""
            UPDATE events SET payload = (payload - 'email' - 'name' - 'userName') || jsonb_build_object('user', $2::text)
                || CASE WHEN strpos(payload ->> 'client', $1) > 0 THEN jsonb_build_object('client', replace(payload ->> 'client', $1, $2)) ELSE '{}'::jsonb END
            WHERE payload ? 'user' AND payload ->> 'user' = $1
            """, ct, Sql.Text(id), Sql.Text(pseudonym)).ConfigureAwait(false);
        await PseudonymizePayloadActorsAsync(id, pseudonym, ct).ConfigureAwait(false);
        await ExecuteAsync(DeleteUserTokensSql, ct, Sql.Text(id)).ConfigureAwait(false);
        // Rows that name them as who did something (invited a user, made a link, a token or a client) name the pseudonym.
        foreach (var (table, column) in new[] { ("users", "invited_by"), ("user_links", "created_by"), ("api_tokens", "created_by"), ("clients", "created_by"),
                     ("grants", "granted_by"), ("recovery_requests", "created_by") })
        {
            await ExecuteAsync($"UPDATE {table} SET {column} = {Pseudonymized(column)} WHERE {column} ->> 'id' = $1", ct, Sql.Text(id), Sql.Text(pseudonym)).ConfigureAwait(false);
        }
        // Their runs, until they are pruned (a run holds its whole actor, with the name): whoever gets the address later finds none of them.
        await ExecuteAsync($"UPDATE runs SET actor = ({Pseudonymized("actor")}) || jsonb_build_object('name', $2::text) WHERE actor ->> 'id' = $1", ct, Sql.Text(id), Sql.Text(pseudonym)).ConfigureAwait(false);
        await ExecuteAsync("UPDATE recovery_requests SET actor_name = $2 WHERE actor_name = $1", ct, Sql.Text(id), Sql.Text(pseudonym)).ConfigureAwait(false);
        // Throttles and queued recovery requests keyed by their address go.
        await ExecuteAsync("DELETE FROM throttle_hits WHERE key = ANY (ARRAY['invite:' || $1, 'recover:' || $1])", ct, Sql.Text(id)).ConfigureAwait(false);
        await ExecuteAsync("DELETE FROM recovery_requests WHERE email = $1 OR user_id = $1", ct, Sql.Text(id)).ConfigureAwait(false);
        // Grants, logins, passkeys, secrets, links, sessions, requests and connections (with their codes and refresh tokens) cascade.
        await ExecuteAsync("DELETE FROM users WHERE id = $1", ct, Sql.Text(id)).ConfigureAwait(false);
        // Their comments and replies, last and by id, as a publish locks the comments fixed in its changeset (ADR 0022). A reply is its comment's to lock.
        await ExecuteAsync("""
            SELECT id FROM comments WHERE author ->> 'id' = $1 OR fixed_by ->> 'id' = $1 OR resolved_by ->> 'id' = $1
                OR id IN (SELECT comment_id FROM comment_replies WHERE author ->> 'id' = $1)
            ORDER BY id FOR UPDATE
            """, ct, Sql.Text(id)).ConfigureAwait(false);
        foreach (var (table, column) in new[] { ("comments", "author"), ("comments", "fixed_by"), ("comments", "resolved_by"), ("comment_replies", "author") })
        {
            await ExecuteAsync($"UPDATE {table} SET {column} = {Pseudonymized(column)} WHERE {column} ->> 'id' = $1", ct, Sql.Text(id), Sql.Text(pseudonym)).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The actor references inside events' payloads that are the user's: at the members that hold one
    /// (<see cref="Aronia.Events.EventPayloadActors.Members"/>), of kind <c>user</c> with their id. Each gets the
    /// pseudonym, in its id and anywhere in its client name, without a <c>name</c> or <c>email</c>. Nothing else in a
    /// payload changes (an object elsewhere whose <c>id</c> happens to be the same text is no actor), and each member's
    /// lookup is an index scan (<c>events_payload_{member}</c>, partial to references of kind <c>user</c>; the
    /// statement's predicate implies the index's, so keep the two spelled alike), so the work is bounded by the user's events.
    /// </summary>
    private async ValueTask PseudonymizePayloadActorsAsync(string id, string pseudonym, CancellationToken ct)
    {
        foreach (var member in Aronia.Events.EventPayloadActors.Members)
        {
            // The member is spelled into the statement, so it matches its index's expression and predicate; the names are ours, never input.
            if (!member.All(char.IsAsciiLetterLower))
            {
                throw new InvalidOperationException($"'{member}' isn't a payload member name.");
            }
            var at = $"(payload -> '{member}')";
            var path = "'{" + member + "}'";
            await ExecuteAsync(
                $"""
                UPDATE events SET payload = jsonb_set(payload, {path}, ({Pseudonymized(at)}) - 'name' - 'email')
                WHERE (payload -> '{member}' ->> 'id') = $1 AND (payload -> '{member}' ->> 'kind') = 'user'
                """, ct, Sql.Text(id), Sql.Text(pseudonym)).ConfigureAwait(false);
        }
    }

    /// <summary>An actor reference (jsonb) with the pseudonym (<c>$2</c>) for the user's id (<c>$1</c>), in its id and anywhere in its client name.</summary>
    private static string Pseudonymized(string column) =>
        $"jsonb_set({column}, '{{id}}', to_jsonb($2::text)) || CASE WHEN strpos({column} ->> 'client', $1) > 0 " +
        $"THEN jsonb_build_object('client', replace({column} ->> 'client', $1, $2)) ELSE '{{}}'::jsonb END";

    internal const string RoleGrantColumns = "user_id, role, source, created_at, granted_by::text, local_developer, site, subtree, types, locales, own_only, confirmed_at";

    private static UserGrantRow MapRoleGrant(NpgsqlDataReader r) => MapRoleGrant(r, 0);

    /// <summary>A grant whose columns start at <paramref name="at"/>.</summary>
    internal static UserGrantRow MapRoleGrant(NpgsqlDataReader r, int at) =>
        new(r.GetString(at + 0), r.GetString(at + 1), r.GetString(at + 2), r.GetTime(at + 3))
        {
            GrantedBy = r.IsDBNull(at + 4) ? null : r.GetActor(at + 4),
            LocalDeveloper = r.GetBoolean(at + 5),
            ConfirmedAt = r.IsDBNull(at + 11) ? null : r.GetTime(at + 11),
            Limits = new Operations.Access.GrantLimits
            {
                Site = r.IsDBNull(at + 6) ? null : r.GetString(at + 6),
                Subtree = r.IsDBNull(at + 7) ? null : r.GetGuid(at + 7),
                Types = r.IsDBNull(at + 8) ? null : r.GetFieldValue<string[]>(at + 8),
                Locales = r.IsDBNull(at + 9) ? null : r.GetFieldValue<string[]>(at + 9),
                OwnOnly = r.GetBoolean(at + 10),
            }.Normalized(),
        };

    public async ValueTask<IReadOnlyList<UserGrantRow>> GetGrantsAsync(string userId, CancellationToken ct) =>
        await ListAsync($"SELECT {RoleGrantColumns} FROM grants WHERE user_id = $1 ORDER BY role, source, limits_key", MapRoleGrant, ct, Sql.Text(userId)).ConfigureAwait(false);

    public async ValueTask ConfirmGrantsAsync(string userId, string source, DateTimeOffset at, CancellationToken ct) =>
        await ExecuteAsync("UPDATE grants SET confirmed_at = $3 WHERE user_id = $1 AND source = $2", ct, Sql.Text(userId), Sql.Text(source), Sql.Time(at)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<UserGrantRow>> DeleteSiteGrantsAsync(string site, CancellationToken ct) =>
        await ListAsync(
            $"WITH gone AS (DELETE FROM grants WHERE site = $1 OR subtree IN (SELECT id FROM entries WHERE site_id = $1) RETURNING *) SELECT {RoleGrantColumns} FROM gone ORDER BY user_id, source, role, limits_key",
            MapRoleGrant, ct, Sql.Text(site)).ConfigureAwait(false);

    public async ValueTask SetGrantsAsync(string userId, string source, IReadOnlyCollection<Operations.Access.GrantedRole> grants, DateTimeOffset now, CancellationToken ct,
        Operations.ActorRef? grantedBy = null, bool localDeveloper = false)
    {
        var rows = new System.Text.Json.Nodes.JsonArray();
        foreach (var grant in grants.DistinctBy(g => (g.Role, g.Limits.Key)))
        {
            var limits = grant.Limits.Normalized();
            rows.Add((System.Text.Json.Nodes.JsonNode)new System.Text.Json.Nodes.JsonObject
            {
                ["role"] = grant.Role,
                ["site"] = limits.Site,
                ["subtree"] = limits.Subtree?.ToString(),
                ["types"] = limits.Types is null ? null : new System.Text.Json.Nodes.JsonArray([.. limits.Types.Select(t => (System.Text.Json.Nodes.JsonNode?)t)]),
                ["locales"] = limits.Locales is null ? null : new System.Text.Json.Nodes.JsonArray([.. limits.Locales.Select(l => (System.Text.Json.Nodes.JsonNode?)l)]),
                ["own_only"] = limits.OwnOnly,
                ["limits_key"] = limits.Key,
            });
        }
        var keys = grants.Select(g => g.Role + "\u0001" + g.Limits.Normalized().Key).ToList();
        await ExecuteAsync("DELETE FROM grants WHERE user_id = $1 AND source = $2 AND NOT (role || chr(1) || limits_key = ANY ($3))", ct,
            Sql.Text(userId), Sql.Text(source), Sql.TextArray(keys)).ConfigureAwait(false);
        // A role the local developer granted, granted again by someone else, becomes theirs (and applies everywhere).
        await ExecuteAsync("""
            INSERT INTO grants (user_id, role, source, created_at, granted_by, local_developer, site, subtree, types, locales, own_only, limits_key)
            SELECT $1, g.role, $2, $4, $5, $6, g.site, g.subtree, g.types, g.locales, coalesce(g.own_only, false), g.limits_key
            FROM jsonb_to_recordset($3::jsonb) AS g(role text, site text, subtree uuid, types text[], locales text[], own_only boolean, limits_key text)
            ON CONFLICT (user_id, role, source, limits_key) DO UPDATE SET granted_by = EXCLUDED.granted_by, local_developer = false, created_at = EXCLUDED.created_at
            WHERE grants.local_developer AND NOT EXCLUDED.local_developer
            """, ct, Sql.Text(userId), Sql.Text(source), Sql.Jsonb(rows.ToJsonString()), Sql.Time(now), grantedBy is { } by ? Sql.Actor(by) : Sql.NullableJsonb(null),
            Sql.Bool(localDeveloper)).ConfigureAwait(false);
    }

    public async ValueTask<(IReadOnlyList<UserGrantRow> Grants, IReadOnlyList<UserLinkRow> Invitations)> GetLocalDeveloperLeftoversAsync(DateTimeOffset now, CancellationToken ct)
    {
        var grants = await ListAsync($"SELECT {RoleGrantColumns} FROM grants WHERE local_developer ORDER BY user_id, role, source", MapRoleGrant, ct).ConfigureAwait(false);
        var links = await ListAsync($"SELECT {LinkColumns} FROM user_links WHERE local_developer AND kind = 'invitation' AND used_at IS NULL AND expires_at > $1 ORDER BY email",
            MapLink, ct, Sql.Time(now)).ConfigureAwait(false);
        return (grants, links);
    }

    public async ValueTask<UserSignInMethods> GetSignInMethodsAsync(string userId, CancellationToken ct) =>
        (await SingleAsync("""
            SELECT (SELECT count(*) FROM passkeys WHERE user_id = $1)::int,
                   EXISTS (SELECT 1 FROM user_secrets WHERE user_id = $1 AND password_hash IS NOT NULL),
                   coalesce((SELECT array_agg(DISTINCT provider ORDER BY provider) FROM user_logins WHERE user_id = $1), '{}')
            """, r => new UserSignInMethods(r.GetInt32(0), r.GetBoolean(1), r.GetFieldValue<string[]>(2)), ct, Sql.Text(userId)).ConfigureAwait(false))!;

    private const string PasskeyColumns =
        "credential_id, user_id, name, public_key, sign_count, transports, user_verified, backup_eligible, backed_up, attestation_object, client_data_json, created_at, last_used_at";

    private static PasskeyRow MapPasskey(NpgsqlDataReader r) => new(r.GetFieldValue<byte[]>(0), r.GetString(1), r.GetText(2), r.GetFieldValue<byte[]>(3), r.GetInt64(4),
        r.GetFieldValue<string[]>(5), r.GetBoolean(6), r.GetBoolean(7), r.GetBoolean(8), r.GetFieldValue<byte[]>(9), r.GetFieldValue<byte[]>(10), r.GetTime(11), r.GetTimeOrNull(12));

    public async ValueTask InsertPasskeyAsync(PasskeyRow row, CancellationToken ct) =>
        await ExecuteAsync($"INSERT INTO passkeys ({PasskeyColumns}) VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13)", ct,
            Bytes(row.CredentialId), Sql.Text(row.UserId), Sql.Text(row.Name), Bytes(row.PublicKey), Sql.Long(row.SignCount), Sql.TextArray(row.Transports),
            Sql.Bool(row.UserVerified), Sql.Bool(row.BackupEligible), Sql.Bool(row.BackedUp), Bytes(row.AttestationObject), Bytes(row.ClientDataJson),
            Sql.Time(row.CreatedAt), Sql.Time(row.LastUsedAt)).ConfigureAwait(false);

    public ValueTask<PasskeyRow?> FindPasskeyAsync(byte[] credentialId, CancellationToken ct) =>
        SingleAsync($"SELECT {PasskeyColumns} FROM passkeys WHERE credential_id = $1", MapPasskey, ct, Bytes(credentialId));

    public async ValueTask<IReadOnlyList<PasskeyRow>> GetPasskeysAsync(string userId, CancellationToken ct) =>
        await ListAsync($"SELECT {PasskeyColumns} FROM passkeys WHERE user_id = $1 ORDER BY created_at", MapPasskey, ct, Sql.Text(userId)).ConfigureAwait(false);

    public async ValueTask UpdatePasskeyUseAsync(byte[] credentialId, long signCount, bool backedUp, DateTimeOffset now, CancellationToken ct) =>
        await ExecuteAsync("UPDATE passkeys SET sign_count = $2, backed_up = $3, last_used_at = $4 WHERE credential_id = $1", ct, Bytes(credentialId), Sql.Long(signCount),
            Sql.Bool(backedUp), Sql.Time(now)).ConfigureAwait(false);

    public async ValueTask<int> DeletePasskeysAsync(string userId, byte[]? except, CancellationToken ct) =>
        await ExecuteAsync("DELETE FROM passkeys WHERE user_id = $1 AND ($2::bytea IS NULL OR credential_id <> $2)", ct, Sql.Text(userId),
            NullableBytes(except)).ConfigureAwait(false);

    public async ValueTask<bool> DeletePasskeyAsync(string userId, byte[] credentialId, CancellationToken ct) =>
        await ExecuteAsync("DELETE FROM passkeys WHERE user_id = $1 AND credential_id = $2", ct, Sql.Text(userId), Bytes(credentialId)).ConfigureAwait(false) == 1;

    public ValueTask<UserSecretRow?> GetSecretAsync(string userId, CancellationToken ct) =>
        SingleAsync("SELECT user_id, password_hash, failed_attempts, locked_until, updated_at FROM user_secrets WHERE user_id = $1",
            r => new UserSecretRow(r.GetString(0), r.GetText(1), r.GetInt32(2), r.GetTimeOrNull(3), r.GetTime(4)), ct, Sql.Text(userId));

    public async ValueTask PutSecretAsync(UserSecretRow row, CancellationToken ct) =>
        await ExecuteAsync("""
            INSERT INTO user_secrets (user_id, password_hash, failed_attempts, locked_until, updated_at) VALUES ($1, $2, $3, $4, $5)
            ON CONFLICT (user_id) DO UPDATE SET password_hash = EXCLUDED.password_hash, failed_attempts = EXCLUDED.failed_attempts,
                locked_until = EXCLUDED.locked_until, updated_at = EXCLUDED.updated_at
            """, ct, Sql.Text(row.UserId), Sql.Text(row.PasswordHash), Sql.Int(row.FailedAttempts), Sql.Time(row.LockedUntil), Sql.Time(row.UpdatedAt)).ConfigureAwait(false);

    private const string LinkColumns = "token_hash, kind, user_id, email, created_at, expires_at, used_at, created_by::text, local_developer";

    private static UserLinkRow MapLink(NpgsqlDataReader r) =>
        new(r.GetFieldValue<byte[]>(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetTime(4), r.GetTime(5), r.GetTimeOrNull(6), r.IsDBNull(7) ? null : r.GetActor(7))
        {
            LocalDeveloper = r.GetBoolean(8),
        };

    public async ValueTask InsertLinkAsync(UserLinkRow row, CancellationToken ct) =>
        await ExecuteAsync(
            "INSERT INTO user_links (token_hash, kind, user_id, email, created_at, expires_at, used_at, created_by, local_developer) VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9)", ct,
            Bytes(row.TokenHash), Sql.Text(row.Kind), Sql.Text(row.UserId), Sql.Text(row.Email), Sql.Time(row.CreatedAt), Sql.Time(row.ExpiresAt), Sql.Time(row.UsedAt),
            row.CreatedBy is { } by ? Sql.Actor(by) : Sql.NullableJsonb(null), Sql.Bool(row.LocalDeveloper)).ConfigureAwait(false);

    public ValueTask<UserLinkRow?> FindLinkAsync(byte[] tokenHash, CancellationToken ct) =>
        SingleAsync($"SELECT {LinkColumns} FROM user_links WHERE token_hash = $1", MapLink, ct, Bytes(tokenHash));

    public async ValueTask<bool> ClaimLinkAsync(byte[] tokenHash, DateTimeOffset now, CancellationToken ct) =>
        await ExecuteAsync("UPDATE user_links SET used_at = $2 WHERE token_hash = $1 AND used_at IS NULL AND expires_at > $2", ct, Bytes(tokenHash), Sql.Time(now))
            .ConfigureAwait(false) == 1;

    public async ValueTask DeleteUnusedLinksAsync(string userId, string kind, CancellationToken ct, bool askedForOnly = false) =>
        await ExecuteAsync("DELETE FROM user_links WHERE user_id = $1 AND kind = $2 AND used_at IS NULL" + (askedForOnly ? " AND created_by IS NULL" : ""), ct, Sql.Text(userId), Sql.Text(kind)).ConfigureAwait(false);

    public async ValueTask InsertRecoveryRequestAsync(RecoveryRequestRow row, CancellationToken ct) =>
        await ExecuteAsync("""
            INSERT INTO recovery_requests (id, email, base_url, requested_at, kind, user_id, name, language, expires_at, actor_name, created_by, local_developer)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12)
            """, ct, Sql.Uuid(row.Id), Sql.Text(row.Email), Sql.Text(row.BaseUrl), Sql.Time(row.RequestedAt), Sql.Text(row.Kind), Sql.Text(row.UserId),
            Sql.Text(row.Name), Sql.Text(row.Language), Sql.Time(row.ExpiresAt), Sql.Text(row.ActorName),
            row.CreatedBy is { } by ? Sql.Actor(by) : Sql.NullableJsonb(null), Sql.Bool(row.LocalDeveloper)).ConfigureAwait(false);

    private const string RequestColumns = "id, email, base_url, requested_at, kind, user_id, name, language, expires_at, actor_name, created_by::text, local_developer";

    private static RecoveryRequestRow MapRequest(NpgsqlDataReader r) => new(r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetTime(3))
    {
        Kind = r.GetString(4),
        UserId = r.IsDBNull(5) ? null : r.GetString(5),
        Name = r.IsDBNull(6) ? null : r.GetString(6),
        Language = r.IsDBNull(7) ? null : r.GetString(7),
        ExpiresAt = r.IsDBNull(8) ? null : r.GetTime(8),
        ActorName = r.IsDBNull(9) ? null : r.GetString(9),
        CreatedBy = r.IsDBNull(10) ? null : r.GetActor(10),
        LocalDeveloper = r.GetBoolean(11),
    };

    public ValueTask<RecoveryRequestRow?> PeekRecoveryRequestAsync(CancellationToken ct) =>
        SingleAsync($"SELECT {RequestColumns} FROM recovery_requests ORDER BY requested_at, id LIMIT 1", MapRequest, ct);

    public ValueTask<RecoveryRequestRow?> ClaimRecoveryRequestAsync(Guid id, CancellationToken ct) =>
        SingleAsync($"DELETE FROM recovery_requests WHERE id = $1 RETURNING {RequestColumns}", MapRequest, ct, Sql.Uuid(id));

    public async ValueTask DeletePendingEmailsAsync(string userId, IReadOnlyCollection<string> kinds, CancellationToken ct) =>
        await ExecuteAsync("DELETE FROM recovery_requests WHERE user_id = $1 AND kind = ANY($2)", ct, Sql.Text(userId), Sql.TextArray(kinds)).ConfigureAwait(false);

    public async ValueTask InsertFlowAsync(UserFlowRow row, CancellationToken ct) =>
        await ExecuteAsync("INSERT INTO user_flows (id, kind, binding_hash, link_hash, csrf, ceremony, created_at, expires_at) VALUES ($1, $2, $3, $4, $5, $6, $7, $8)", ct,
            Sql.Uuid(row.Id), Sql.Text(row.Kind), Bytes(row.BindingHash), Bytes(row.LinkHash), Sql.Text(row.Csrf), Sql.Text(row.Ceremony), Sql.Time(row.CreatedAt),
            Sql.Time(row.ExpiresAt)).ConfigureAwait(false);

    public ValueTask<UserFlowRow?> GetFlowAsync(Guid id, CancellationToken ct) =>
        SingleAsync("SELECT id, kind, binding_hash, link_hash, csrf, ceremony, created_at, expires_at FROM user_flows WHERE id = $1",
            r => new UserFlowRow(r.GetGuid(0), r.GetString(1), r.GetFieldValue<byte[]>(2), r.GetFieldValue<byte[]>(3), r.GetString(4), r.GetText(5), r.GetTime(6), r.GetTime(7)),
            ct, Sql.Uuid(id));

    public async ValueTask SetFlowCeremonyAsync(Guid id, string? ceremony, CancellationToken ct) =>
        await ExecuteAsync("UPDATE user_flows SET ceremony = $2 WHERE id = $1", ct, Sql.Uuid(id), Sql.Text(ceremony)).ConfigureAwait(false);

    public async ValueTask DeleteFlowAsync(Guid id, CancellationToken ct) =>
        await ExecuteAsync("DELETE FROM user_flows WHERE id = $1", ct, Sql.Uuid(id)).ConfigureAwait(false);

    public async ValueTask InsertSessionAsync(UserSessionRow row, CancellationToken ct) =>
        await ExecuteAsync("""
            INSERT INTO user_sessions (id, user_id, secret_hash, method, authenticated_at, created_at, expires_at, revoked_at, stepped_up_at, step_up_method, passkey, step_up_passkey)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12)
            """, ct, Sql.Uuid(row.Id), Sql.Text(row.UserId), Bytes(row.SecretHash), Sql.Text(row.Method), Sql.Time(row.AuthenticatedAt), Sql.Time(row.CreatedAt),
            Sql.Time(row.ExpiresAt), Sql.Time(row.RevokedAt), Sql.Time(row.SteppedUpAt), Sql.Text(row.StepUpMethod),
            NullableBytes(row.Passkey), NullableBytes(row.StepUpPasskey)).ConfigureAwait(false);

    private const string SessionColumns = "id, user_id, secret_hash, method, authenticated_at, created_at, expires_at, revoked_at, stepped_up_at, step_up_method, passkey, step_up_passkey";

    private static UserSessionRow MapSession(NpgsqlDataReader r) =>
        new(r.GetGuid(0), r.GetString(1), r.GetFieldValue<byte[]>(2), r.GetString(3), r.GetTime(4), r.GetTime(5), r.GetTime(6), r.GetTimeOrNull(7))
        {
            SteppedUpAt = r.GetTimeOrNull(8),
            StepUpMethod = r.GetText(9),
            Passkey = r.IsDBNull(10) ? null : r.GetFieldValue<byte[]>(10),
            StepUpPasskey = r.IsDBNull(11) ? null : r.GetFieldValue<byte[]>(11),
        };

    public ValueTask<UserSessionRow?> FindSessionAsync(byte[] secretHash, CancellationToken ct) =>
        SingleAsync($"SELECT {SessionColumns} FROM user_sessions WHERE secret_hash = $1", MapSession, ct, Bytes(secretHash));

    public ValueTask<UserSessionRow?> GetSessionAsync(Guid id, CancellationToken ct) =>
        SingleAsync($"SELECT {SessionColumns} FROM user_sessions WHERE id = $1", MapSession, ct, Sql.Uuid(id));

    public async ValueTask<bool> SetSessionStepUpAsync(Guid id, DateTimeOffset at, string method, byte[]? passkey, CancellationToken ct) =>
        await ExecuteAsync("UPDATE user_sessions SET stepped_up_at = $2, step_up_method = $3, step_up_passkey = $4 WHERE id = $1 AND revoked_at IS NULL AND expires_at > $2", ct,
            Sql.Uuid(id), Sql.Time(at), Sql.Text(method), NullableBytes(passkey)).ConfigureAwait(false) == 1;

    public async ValueTask SetSessionCeremonyAsync(Guid id, string? ceremony, CancellationToken ct) =>
        await ExecuteAsync("UPDATE user_sessions SET ceremony = $2 WHERE id = $1", ct, Sql.Uuid(id), Sql.Text(ceremony)).ConfigureAwait(false);

    public ValueTask<string?> TakeSessionCeremonyAsync(Guid id, CancellationToken ct) =>
        SingleAsync("""
            UPDATE user_sessions s SET ceremony = NULL FROM (SELECT id, ceremony FROM user_sessions WHERE id = $1 FOR UPDATE) old
            WHERE s.id = old.id AND old.ceremony IS NOT NULL RETURNING old.ceremony
            """, r => r.GetString(0), ct, Sql.Uuid(id));

    public async ValueTask<IReadOnlyList<byte[]>> EndSessionAsync(Guid id, DateTimeOffset at, CancellationToken ct)
    {
        await LockTokensAsync(ct).ConfigureAwait(false);
        await ExecuteAsync("UPDATE user_sessions SET revoked_at = $2 WHERE id = $1 AND revoked_at IS NULL", ct, Sql.Uuid(id), Sql.Time(at)).ConfigureAwait(false);
        return await ListAsync(EndSessionTokensSql, r => (byte[])r.GetValue(0), ct, Sql.Text(id.ToString()), Sql.Time(at)).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyList<byte[]>> EndPasskeySessionsAsync(string userId, byte[] credentialId, Guid? keepSession, DateTimeOffset at, CancellationToken ct)
    {
        await LockTokensAsync(ct).ConfigureAwait(false);
        var sessions = await ListAsync("""
            SELECT id FROM user_sessions WHERE user_id = $1 AND revoked_at IS NULL AND expires_at > $3 AND ($4::uuid IS NULL OR id <> $4)
                AND ((method = 'passkey' AND (passkey IS NULL OR passkey = $2)) OR (step_up_method = 'passkey' AND (step_up_passkey IS NULL OR step_up_passkey = $2)))
            """, r => r.GetGuid(0), ct, Sql.Text(userId), Bytes(credentialId), Sql.Time(at), Sql.Uuid(keepSession)).ConfigureAwait(false);
        var hashes = new List<byte[]>();
        foreach (var id in sessions)
        {
            hashes.AddRange(await EndSessionAsync(id, at, ct).ConfigureAwait(false));
        }
        await ExecuteAsync("""
            UPDATE user_sessions SET stepped_up_at = NULL, step_up_method = NULL, step_up_passkey = NULL
            WHERE id = $1 AND step_up_method = 'passkey' AND (step_up_passkey IS NULL OR step_up_passkey = $2)
            """, ct, Sql.Uuid(keepSession), Bytes(credentialId)).ConfigureAwait(false);
        return hashes;
    }

    /// <summary>
    /// Ends the tokens made in a session and every token made with those (<c>details.parent</c>, recursively; tokens made
    /// by another token before the parent was recorded are found through its <c>created_by</c> service actor id), through
    /// indexes only.
    /// </summary>
    internal const string EndSessionTokensSql = """
        WITH RECURSIVE bound AS (SELECT id FROM api_tokens WHERE kind = 'oauth' AND details ->> 'session' = $1::text),
        lineage(id) AS (
            SELECT id FROM bound
            UNION
            SELECT c.id FROM lineage l
            JOIN LATERAL (
                SELECT t.id FROM api_tokens t WHERE t.details ? 'parent' AND t.details ->> 'parent' = l.id::text
                UNION
                SELECT t.id FROM api_tokens t WHERE t.details ->> 'parent' IS NULL AND t.created_by ->> 'kind' = 'service'
                    AND t.created_by ->> 'id' = 'service:' || l.id::text
            ) c ON true
        )
        UPDATE api_tokens SET expires_at = $2
        WHERE revoked_at IS NULL AND (expires_at IS NULL OR expires_at > $2) AND id IN (SELECT id FROM lineage)
        RETURNING token_hash
        """;

    public async ValueTask<RevokedAccess> RevokeUserAccessAsync(string userId, DateTimeOffset at, Guid? keepSession, CancellationToken ct)
    {
        await LockTokensAsync(ct).ConfigureAwait(false);
        var authorizations = await ListAsync($"""
            UPDATE authorizations SET revoked_at = $2 WHERE user_id = $1 AND revoked_at IS NULL RETURNING {AuthorizationColumns}
            """, MapAuthorization, ct, Sql.Text(userId), Sql.Time(at)).ConfigureAwait(false);
        await ExecuteAsync("""
            UPDATE oauth_grants SET used_at = coalesce(used_at, $2) WHERE authorization_id IN (SELECT id FROM authorizations WHERE user_id = $1)
            """, ct, Sql.Text(userId), Sql.Time(at)).ConfigureAwait(false);
        // The user's own tokens (personal access, OAuth access), the tokens they made (including service and read tokens),
        // every token that belongs to one of their connections (details.authorization), and every token made with any of
        // those (details.parent, recursively).
        var hashes = await ListAsync(RevokeUserTokensSql, r => (byte[])r.GetValue(0), ct, Sql.Text(userId), Sql.Time(at)).ConfigureAwait(false);
        var sessions = await ExecuteAsync("UPDATE user_sessions SET revoked_at = $2 WHERE user_id = $1 AND revoked_at IS NULL AND ($3::uuid IS NULL OR id <> $3)",
            ct, Sql.Text(userId), Sql.Time(at), Sql.Uuid(keepSession)).ConfigureAwait(false);
        return new RevokedAccess(hashes, authorizations, sessions);
    }

    internal const string RevokeUserTokensSql = """
        WITH RECURSIVE roots(id) AS (
            SELECT id FROM api_tokens WHERE user_id = $1
            UNION
            SELECT t.id FROM authorizations a JOIN api_tokens t
                ON t.details ? 'authorization' AND t.details ->> 'authorization' = a.id::text
            WHERE a.user_id = $1
            UNION
            SELECT id FROM api_tokens WHERE created_by ->> 'kind' = 'user' AND created_by ->> 'id' = $1
        ),
        lineage(id) AS (
            SELECT id FROM roots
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

    public async ValueTask<RevokedCredentials> RevokeAllCredentialsAsync(DateTimeOffset at, Guid? keepToken, Guid? keepSession, CancellationToken ct)
    {
        await LockTokensAsync(ct).ConfigureAwait(false);
        // What the caller signs in with stays: its token, every token that made it, their connection, session and client.
        IReadOnlyList<(Guid Id, string? Authorization, string? Session, string? Client)> kept = keepToken is null ? [] : await ListAsync("""
            WITH RECURSIVE owned(id, user_id, kind, details) AS (
                SELECT id, user_id, kind, details FROM api_tokens WHERE id = $1
                UNION
                SELECT t.id, t.user_id, t.kind, t.details FROM api_tokens t JOIN owned o
                    ON o.details ? 'parent' AND t.id::text = o.details ->> 'parent'
            )
            SELECT id, details ->> 'authorization', details ->> 'session', CASE WHEN kind = 'oauth' AND user_id IS NULL THEN details ->> 'clientId' END
            FROM owned
            """, r => (Id: r.GetGuid(0), Authorization: r.GetText(1), Session: r.GetText(2), Client: r.GetText(3)), ct, Sql.Uuid(keepToken)).ConfigureAwait(false);
        var tokens = kept.Select(k => k.Id).ToArray();
        var authorizations = kept.Select(k => k.Authorization).OfType<string>().Select(a => Guid.TryParse(a, out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty).ToArray();
        var sessions = kept.Select(k => k.Session).OfType<string>().Select(s => Guid.TryParse(s, out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty)
            .Concat(keepSession is { } session ? [session] : []).Distinct().ToArray();
        var clients = kept.Select(k => k.Client).OfType<string>().ToArray();
        // Row locks in ADR 0022's order: connections (and their grants), then tokens.
        var connections = await ExecuteAsync("UPDATE authorizations SET revoked_at = $1 WHERE revoked_at IS NULL AND id <> ALL($2)", ct, Sql.Time(at), Sql.UuidArray(authorizations))
            .ConfigureAwait(false);
        await ExecuteAsync("UPDATE oauth_grants SET used_at = $1 WHERE used_at IS NULL AND authorization_id <> ALL($2)", ct, Sql.Time(at), Sql.UuidArray(authorizations))
            .ConfigureAwait(false);
        var hashes = await ListAsync("""
            UPDATE api_tokens SET revoked_at = $1
            WHERE revoked_at IS NULL AND id <> ALL($2)
            AND NOT (details ? 'authorization' AND details ->> 'authorization' = ANY($3))
            AND NOT (details ? 'session' AND details ->> 'session' = ANY($4))
            RETURNING token_hash
            """, r => (byte[])r.GetValue(0), ct, Sql.Time(at), Sql.UuidArray(tokens), Sql.TextArray([.. authorizations.Select(a => a.ToString())]),
            Sql.TextArray([.. sessions.Select(s => s.ToString())])).ConfigureAwait(false);
        var ended = await ExecuteAsync("UPDATE user_sessions SET revoked_at = $1 WHERE revoked_at IS NULL AND id <> ALL($2)", ct, Sql.Time(at), Sql.UuidArray(sessions))
            .ConfigureAwait(false);
        var secrets = await ExecuteAsync("""
            UPDATE clients SET secret_hash = NULL, secret_display = NULL WHERE kind = 'service' AND secret_hash IS NOT NULL AND id <> ALL($1)
            """, ct, Sql.TextArray(clients)).ConfigureAwait(false);
        // Invitation and recovery links not yet used sign a person in too: they expire now (a new invitation or recovery
        // request on the copy makes a new one).
        var links = await ExecuteAsync("UPDATE user_links SET expires_at = $1 WHERE used_at IS NULL AND expires_at > $1", ct, Sql.Time(at)).ConfigureAwait(false);
        return new RevokedCredentials(hashes, connections, ended, secrets, links);
    }

    public async ValueTask<int> HitThrottleAsync(string key, DateTimeOffset now, TimeSpan window, CancellationToken ct)
    {
        // A statement of its own, so the count below sees what whoever held the key before committed.
        await LockAsync("pg_advisory_xact_lock($1)", () => Fail.WriteBusy("an attempt counter"), ct,
            Sql.Long(Migrator.LockKey("aronia:" + schema + ":throttle:" + key))).ConfigureAwait(false);
        await ExecuteAsync("INSERT INTO throttle_hits (key, at) VALUES ($1, $2)", ct, Sql.Text(key), Sql.Time(now)).ConfigureAwait(false);
        await using var command = await CommandAsync(ct, "SELECT count(*)::int FROM throttle_hits WHERE key = $1 AND at > $2", Sql.Text(key), Sql.Time(now - window));
        return (int)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
    }
}
