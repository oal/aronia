using Microsoft.Data.Sqlite;
using Aronia.Events;
using Aronia.Operations;
using Aronia.Storage;

namespace Aronia.Sqlite;

/// <summary>
/// People: their logins, passkeys, passwords, links, sessions and what deleting or disabling them takes away. Where the
/// Postgres store locks a row to decide on it, this one becomes the writer first, so what it reads stays true until the
/// session ends, and nobody else takes the same thing in between.
/// </summary>
internal sealed partial class SqliteIdentityStore
{
    public async ValueTask<IReadOnlyList<UserGrantRow>> GetStoredHoldersAsync(IReadOnlyCollection<string> roles, bool localDeveloperGrants, CancellationToken ct) =>
        roles.Count == 0 ? [] : await ListAsync(
            $"""
            SELECT {RoleGrantColumns} FROM grants
            WHERE role IN (SELECT value FROM json_each($1)) AND limits_key = '' AND ($2 OR NOT local_developer)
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
          AND (u.id IN (SELECT value FROM json_each($2)) OR u.id IN (SELECT user_id FROM grants WHERE role IN (SELECT value FROM json_each($1))))
        ORDER BY u.id, g.role, g.source, g.limits_key
        """;

    private static string Of(string alias, string columns) => string.Join(", ", columns.Split(", ").Select(c => alias + "." + c));

    public async ValueTask LockInviteesAsync(string inviterId, CancellationToken ct) => await Session.BecomeWriterAsync(ct).ConfigureAwait(false);

    public async ValueTask<bool> ShareUserAsync(string userId, CancellationToken ct) => await LockUserAsync(userId, ct).ConfigureAwait(false) is not null;

    public async ValueTask<UserRow> SignInAsync(string provider, string subject, string userId, string? email, string? name, DateTimeOffset now, CancellationToken ct)
    {
        await Session.BecomeWriterAsync(ct).ConfigureAwait(false);
        // The login decides the user once linked; a first sign-in links (provider, subject) to the user with that id.
        var linked = await FindLoginAsync(provider, subject, ct).ConfigureAwait(false);
        var id = linked ?? userId;
        var user = (await WriteListAsync($"""
            INSERT INTO users (id, email, name, created_at, last_sign_in_at) VALUES ($1, $2, $3, $4, $4)
            ON CONFLICT (id) DO UPDATE SET email = coalesce(excluded.email, users.email), name = coalesce(excluded.name, users.name), last_sign_in_at = excluded.last_sign_in_at
            RETURNING {UserColumns}
            """, MapUser, ct, Sql.Text(id), Sql.Text(email), Sql.Text(name), Sql.Time(now)).ConfigureAwait(false))[0];
        if (linked is null)
        {
            await LinkLoginAsync(provider, subject, id, now, ct).ConfigureAwait(false);
        }
        return user;
    }

    public ValueTask<string?> FindLoginAsync(string provider, string subject, CancellationToken ct) =>
        SingleAsync("SELECT user_id FROM user_logins WHERE provider = $1 AND subject = $2", r => r.GetString(0), ct, Sql.Text(provider), Sql.Text(subject));

    public ValueTask LinkLoginAsync(string provider, string subject, string userId, DateTimeOffset now, CancellationToken ct) =>
        WriteAsync("INSERT INTO user_logins (provider, subject, user_id, created_at) VALUES ($1, $2, $3, $4) ON CONFLICT DO NOTHING",
            ct, Sql.Text(provider), Sql.Text(subject), Sql.Text(userId), Sql.Time(now));

    public async ValueTask<IReadOnlyList<string>> GetLoginsAsync(string userId, CancellationToken ct) =>
        await ListAsync("SELECT DISTINCT provider FROM user_logins WHERE user_id = $1 ORDER BY provider", r => r.GetString(0), ct, Sql.Text(userId)).ConfigureAwait(false);

    public async ValueTask<bool> InsertUserAsync(UserRow row, CancellationToken ct) =>
        await ExecuteAsync($"INSERT INTO users ({UserColumns}) VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9) ON CONFLICT (id) DO NOTHING",
            ct, Sql.Text(row.Id), Sql.Text(row.Email), Sql.Text(row.Name), Sql.Time(row.CreatedAt), Sql.Time(row.LastSignInAt), Sql.Time(row.InvitedAt),
            NullableActor(row.InvitedBy), Sql.Time(row.DisabledAt), Sql.Text(row.Language)).ConfigureAwait(false) == 1;

    private static SqliteParameter NullableActor(ActorRef? actor) => actor is { } by ? Sql.Actor(by) : Sql.NullableJsonb(null);

    public async ValueTask<UserRow> RecordSignInAsync(string id, string? email, string? name, DateTimeOffset now, CancellationToken ct) =>
        (await WriteListAsync($"""
            UPDATE users SET email = coalesce($2, email), name = coalesce($3, name), last_sign_in_at = $4, invited_at = NULL, invited_by = NULL
            WHERE id = $1 RETURNING {UserColumns}
            """, MapUser, ct, Sql.Text(id), Sql.Text(email), Sql.Text(name), Sql.Time(now)).ConfigureAwait(false)).FirstOrDefault()!;

    public ValueTask SetUserInvitedAsync(string id, DateTimeOffset? at, ActorRef? by, string? name, CancellationToken ct) =>
        WriteAsync("UPDATE users SET invited_at = $2, invited_by = $3, name = coalesce($4, name) WHERE id = $1", ct, Sql.Text(id), Sql.Time(at), NullableActor(by), Sql.Text(name));

    public ValueTask SetUserDisabledAsync(string id, DateTimeOffset? at, CancellationToken ct) =>
        WriteAsync("UPDATE users SET disabled_at = $2 WHERE id = $1", ct, Sql.Text(id), Sql.Time(at));

    public ValueTask SetUserLanguageAsync(string id, string? language, CancellationToken ct) =>
        WriteAsync("UPDATE users SET language = $2 WHERE id = $1", ct, Sql.Text(id), Sql.Text(language));

    /// <summary><c>fold</c> is Unicode's lower case, as <c>ILIKE</c>'s is: SQLite's own <c>LIKE</c> folds ASCII only.</summary>
    public async ValueTask<IReadOnlyList<UserRow>> ListUsersAsync(string? after, int limit, string? pattern, string? state, CancellationToken ct) =>
        await ListAsync($"""
            SELECT {UserColumns} FROM users
            WHERE ($1 IS NULL OR id > $1)
              AND ($3 IS NULL OR fold(id) LIKE fold($3) ESCAPE '\' OR fold(email) LIKE fold($3) ESCAPE '\' OR fold(name) LIKE fold($3) ESCAPE '\')
              AND CASE $4 WHEN 'disabled' THEN disabled_at IS NOT NULL
                          WHEN 'invited' THEN disabled_at IS NULL AND last_sign_in_at IS NULL AND invited_at IS NOT NULL
                          WHEN 'active' THEN disabled_at IS NULL AND NOT (last_sign_in_at IS NULL AND invited_at IS NOT NULL)
                          ELSE true END
            ORDER BY id LIMIT $2
            """, MapUser, ct, Sql.Text(after), Sql.Int(limit), Sql.Text(pattern), Sql.Text(state)).ConfigureAwait(false);

    /// <summary>
    /// Deletes the user's token rows: their own tokens, the tokens that belong to their connections, the tokens they made,
    /// and every token made with any of those (<c>details.parent</c>, recursively). <c>created_by</c> and
    /// <c>details.parent</c> are read before the deletion's pseudonymization rewrites the creator. Lookups are indexes
    /// (<c>api_tokens_user</c>, <c>api_tokens_authorization</c>, <c>api_tokens_creator</c>, <c>api_tokens_parent</c>).
    /// </summary>
    internal const string DeleteUserTokensSql = """
        WITH RECURSIVE roots(id) AS (
            SELECT id FROM api_tokens WHERE user_id = $1
            UNION
            SELECT t.id FROM authorizations a CROSS JOIN api_tokens t ON t.details ->> 'authorization' = +a.id WHERE a.user_id = $1
            UNION
            SELECT id FROM api_tokens WHERE created_by ->> 'kind' = 'user' AND created_by ->> 'id' = $1
        ),
        lineage(id) AS (
            SELECT id FROM roots
            UNION
            SELECT t.id FROM lineage l CROSS JOIN api_tokens t ON t.details ->> 'parent' = +l.id
            UNION
            SELECT t.id FROM lineage l CROSS JOIN api_tokens t ON t.created_by ->> 'id' = 'service:' || +l.id
                AND t.created_by ->> 'kind' = 'service' AND t.details ->> 'parent' IS NULL
        )
        DELETE FROM api_tokens WHERE id IN (SELECT id FROM lineage)
        """;

    public async ValueTask DeleteUserAsync(string id, string pseudonym, CancellationToken ct)
    {
        await LockTokensToRevokeAsync(ct).ConfigureAwait(false);
        SqliteParameter[] names = [Sql.Text(id), Sql.Text(pseudonym)];
        // The audit trail stays, under a pseudonymous id, without the person's name or email (docs/spec/09-security.md#audit).
        foreach (var rewrite in PseudonymizeEventsSql())
        {
            await WriteAsync(rewrite, ct, names).ConfigureAwait(false);
        }
        await WriteAsync(DeleteUserTokensSql, ct, Sql.Text(id)).ConfigureAwait(false);
        // Rows that name them as who did something (invited a user, made a link, a token or a client, wrote a comment) name the pseudonym.
        foreach (var (table, column) in new[] { ("users", "invited_by"), ("user_links", "created_by"), ("api_tokens", "created_by"), ("clients", "created_by"),
                     ("grants", "granted_by"), ("recovery_requests", "created_by"),
                     ("comments", "author"), ("comments", "fixed_by"), ("comments", "resolved_by"), ("comment_replies", "author") })
        {
            await WriteAsync($"UPDATE {table} SET {column} = {Pseudonymized(column, "$.")} WHERE {column} ->> 'id' = $1", ct, names).ConfigureAwait(false);
        }
        // Their runs, until they are pruned (a run holds its whole actor, with the name): whoever gets the address later finds none of them.
        await WriteAsync($"UPDATE runs SET actor = json_set({Pseudonymized("actor", "$.")}, '$.name', $2) WHERE actor ->> 'id' = $1", ct, names).ConfigureAwait(false);
        await WriteAsync("UPDATE recovery_requests SET actor_name = $2 WHERE actor_name = $1", ct, Sql.Text(id), Sql.Text(pseudonym)).ConfigureAwait(false);
        // Throttles and queued recovery requests keyed by their address go.
        await WriteAsync("DELETE FROM throttle_hits WHERE key IN ('invite:' || $1, 'recover:' || $1)", ct, Sql.Text(id)).ConfigureAwait(false);
        await WriteAsync("DELETE FROM recovery_requests WHERE email = $1 OR user_id = $1", ct, Sql.Text(id)).ConfigureAwait(false);
        // Grants, logins, passkeys, secrets, links, sessions, requests and connections (with their codes and refresh tokens) cascade.
        await WriteAsync("DELETE FROM users WHERE id = $1", ct, Sql.Text(id)).ConfigureAwait(false);
    }

    /// <summary>
    /// The events that name a user, rewritten: each lookup is an index's (<c>events_actor</c>, <c>events_user</c>,
    /// <c>events_payload_{member}</c>), so the work is bounded by the user's events, and nothing else in a payload changes.
    /// </summary>
    internal static IEnumerable<string> PseudonymizeEventsSql()
    {
        // As the actor: their id, and a client name that spells it (a personal token named after them), name the pseudonym.
        yield return $"UPDATE events SET actor = {Pseudonymized("actor", "$.")} WHERE actor ->> 'id' = $1";
        yield return """
            UPDATE events SET payload = json_remove(CASE WHEN instr(payload ->> 'client', $1) > 0
                THEN json_set(payload, '$.user', $2, '$.client', replace(payload ->> 'client', $1, $2)) ELSE json_set(payload, '$.user', $2) END, '$.email', '$.name', '$.userName')
            WHERE payload ->> 'user' = $1
            """;
        foreach (var member in EventPayloadActors.Members)
        {
            // The member is spelled into the statement, as its index spells it; the names are ours, never input.
            if (!member.All(char.IsAsciiLetterLower))
            {
                throw new InvalidOperationException($"'{member}' isn't a payload member name.");
            }
            yield return $"""
                UPDATE events SET payload = json_remove({Pseudonymized("payload", $"$.{member}.")}, '$.{member}.name', '$.{member}.email')
                WHERE ((payload -> '{member}') ->> 'id') = $1 AND ((payload -> '{member}') ->> 'kind') = 'user'
                """;
        }
    }

    /// <summary>
    /// <paramref name="column"/> with the pseudonym (<c>$2</c>) for the user's id (<c>$1</c>) in the actor reference at
    /// <paramref name="path"/>: in its id, and anywhere in its client name. The members exist, so they keep their order.
    /// </summary>
    private static string Pseudonymized(string column, string path) =>
        $"CASE WHEN instr({column} ->> '{path}client', $1) > 0 THEN json_set({column}, '{path}id', $2, '{path}client', replace({column} ->> '{path}client', $1, $2)) " +
        $"ELSE json_set({column}, '{path}id', $2) END";

    private const string PasskeyColumns =
        "credential_id, user_id, name, public_key, sign_count, transports, user_verified, backup_eligible, backed_up, attestation_object, client_data_json, created_at, last_used_at";

    private static PasskeyRow MapPasskey(SqliteDataReader r) => new(r.GetBytes(0), r.GetString(1), r.GetText(2), r.GetBytes(3), r.GetInt64(4),
        r.GetTexts(5), r.GetBoolean(6), r.GetBoolean(7), r.GetBoolean(8), r.GetBytes(9), r.GetBytes(10), r.GetTime(11), r.GetTimeOrNull(12));

    public ValueTask InsertPasskeyAsync(PasskeyRow row, CancellationToken ct) =>
        WriteAsync($"INSERT INTO passkeys ({PasskeyColumns}) VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13)", ct,
            Sql.Bytes(row.CredentialId), Sql.Text(row.UserId), Sql.Text(row.Name), Sql.Bytes(row.PublicKey), Sql.Long(row.SignCount), Sql.TextArray(row.Transports),
            Sql.Bool(row.UserVerified), Sql.Bool(row.BackupEligible), Sql.Bool(row.BackedUp), Sql.Bytes(row.AttestationObject), Sql.Bytes(row.ClientDataJson),
            Sql.Time(row.CreatedAt), Sql.Time(row.LastUsedAt));

    public ValueTask<PasskeyRow?> FindPasskeyAsync(byte[] credentialId, CancellationToken ct) =>
        SingleAsync($"SELECT {PasskeyColumns} FROM passkeys WHERE credential_id = $1", MapPasskey, ct, Sql.Bytes(credentialId));

    public async ValueTask<IReadOnlyList<PasskeyRow>> GetPasskeysAsync(string userId, CancellationToken ct) =>
        await ListAsync($"SELECT {PasskeyColumns} FROM passkeys WHERE user_id = $1 ORDER BY created_at, credential_id", MapPasskey, ct, Sql.Text(userId)).ConfigureAwait(false);

    public ValueTask UpdatePasskeyUseAsync(byte[] credentialId, long signCount, bool backedUp, DateTimeOffset now, CancellationToken ct) =>
        WriteAsync("UPDATE passkeys SET sign_count = $2, backed_up = $3, last_used_at = $4 WHERE credential_id = $1", ct, Sql.Bytes(credentialId), Sql.Long(signCount),
            Sql.Bool(backedUp), Sql.Time(now));

    public ValueTask<int> DeletePasskeysAsync(string userId, byte[]? except, CancellationToken ct) =>
        ExecuteAsync("DELETE FROM passkeys WHERE user_id = $1 AND ($2 IS NULL OR credential_id <> $2)", ct, Sql.Text(userId), Sql.Bytes(except));

    public async ValueTask<bool> DeletePasskeyAsync(string userId, byte[] credentialId, CancellationToken ct) =>
        await ExecuteAsync("DELETE FROM passkeys WHERE user_id = $1 AND credential_id = $2", ct, Sql.Text(userId), Sql.Bytes(credentialId)).ConfigureAwait(false) == 1;

    public ValueTask<UserSecretRow?> GetSecretAsync(string userId, CancellationToken ct) =>
        SingleAsync("SELECT user_id, password_hash, failed_attempts, locked_until, updated_at FROM user_secrets WHERE user_id = $1",
            r => new UserSecretRow(r.GetString(0), r.GetText(1), r.GetInt32(2), r.GetTimeOrNull(3), r.GetTime(4)), ct, Sql.Text(userId));

    public ValueTask PutSecretAsync(UserSecretRow row, CancellationToken ct) =>
        WriteAsync("""
            INSERT INTO user_secrets (user_id, password_hash, failed_attempts, locked_until, updated_at) VALUES ($1, $2, $3, $4, $5)
            ON CONFLICT (user_id) DO UPDATE SET password_hash = excluded.password_hash, failed_attempts = excluded.failed_attempts,
                locked_until = excluded.locked_until, updated_at = excluded.updated_at
            """, ct, Sql.Text(row.UserId), Sql.Text(row.PasswordHash), Sql.Int(row.FailedAttempts), Sql.Time(row.LockedUntil), Sql.Time(row.UpdatedAt));

    public ValueTask InsertLinkAsync(UserLinkRow row, CancellationToken ct) =>
        WriteAsync($"INSERT INTO user_links ({LinkColumns}) VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9)", ct,
            Sql.Bytes(row.TokenHash), Sql.Text(row.Kind), Sql.Text(row.UserId), Sql.Text(row.Email), Sql.Time(row.CreatedAt), Sql.Time(row.ExpiresAt), Sql.Time(row.UsedAt),
            NullableActor(row.CreatedBy), Sql.Bool(row.LocalDeveloper));

    public ValueTask<UserLinkRow?> FindLinkAsync(byte[] tokenHash, CancellationToken ct) =>
        SingleAsync($"SELECT {LinkColumns} FROM user_links WHERE token_hash = $1", MapLink, ct, Sql.Bytes(tokenHash));

    public async ValueTask<bool> ClaimLinkAsync(byte[] tokenHash, DateTimeOffset now, CancellationToken ct) =>
        await ExecuteAsync("UPDATE user_links SET used_at = $2 WHERE token_hash = $1 AND used_at IS NULL AND expires_at > $2", ct, Sql.Bytes(tokenHash), Sql.Time(now))
            .ConfigureAwait(false) == 1;

    public ValueTask DeleteUnusedLinksAsync(string userId, string kind, CancellationToken ct, bool askedForOnly = false) =>
        WriteAsync("DELETE FROM user_links WHERE user_id = $1 AND kind = $2 AND used_at IS NULL" + (askedForOnly ? " AND created_by IS NULL" : ""), ct, Sql.Text(userId), Sql.Text(kind));

    public ValueTask InsertRecoveryRequestAsync(RecoveryRequestRow row, CancellationToken ct) =>
        WriteAsync("""
            INSERT INTO recovery_requests (id, email, base_url, requested_at, kind, user_id, name, language, expires_at, actor_name, created_by, local_developer)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12)
            """, ct, Sql.Uuid(row.Id), Sql.Text(row.Email), Sql.Text(row.BaseUrl), Sql.Time(row.RequestedAt), Sql.Text(row.Kind), Sql.Text(row.UserId),
            Sql.Text(row.Name), Sql.Text(row.Language), Sql.Time(row.ExpiresAt), Sql.Text(row.ActorName),
            row.CreatedBy is { } by ? Sql.Actor(by) : Sql.NullableJsonb(null), Sql.Bool(row.LocalDeveloper));

    private const string RequestColumns = "id, email, base_url, requested_at, kind, user_id, name, language, expires_at, actor_name, created_by, local_developer";

    private static RecoveryRequestRow MapRequest(SqliteDataReader r) => new(r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetTime(3))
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

    public async ValueTask<RecoveryRequestRow?> ClaimRecoveryRequestAsync(Guid id, CancellationToken ct) =>
        (await WriteListAsync($"DELETE FROM recovery_requests WHERE id = $1 RETURNING {RequestColumns}", MapRequest, ct, Sql.Uuid(id)).ConfigureAwait(false)).FirstOrDefault();

    public ValueTask DeletePendingEmailsAsync(string userId, IReadOnlyCollection<string> kinds, CancellationToken ct) =>
        WriteAsync("DELETE FROM recovery_requests WHERE user_id = $1 AND kind IN (SELECT value FROM json_each($2))", ct, Sql.Text(userId), Sql.TextArray(kinds));

    public ValueTask InsertFlowAsync(UserFlowRow row, CancellationToken ct) =>
        WriteAsync("INSERT INTO user_flows (id, kind, binding_hash, link_hash, csrf, ceremony, created_at, expires_at) VALUES ($1, $2, $3, $4, $5, $6, $7, $8)", ct,
            Sql.Uuid(row.Id), Sql.Text(row.Kind), Sql.Bytes(row.BindingHash), Sql.Bytes(row.LinkHash), Sql.Text(row.Csrf), Sql.Text(row.Ceremony), Sql.Time(row.CreatedAt),
            Sql.Time(row.ExpiresAt));

    public ValueTask<UserFlowRow?> GetFlowAsync(Guid id, CancellationToken ct) =>
        SingleAsync("SELECT id, kind, binding_hash, link_hash, csrf, ceremony, created_at, expires_at FROM user_flows WHERE id = $1",
            r => new UserFlowRow(r.GetGuid(0), r.GetString(1), r.GetBytes(2), r.GetBytes(3), r.GetString(4), r.GetText(5), r.GetTime(6), r.GetTime(7)), ct, Sql.Uuid(id));

    public ValueTask SetFlowCeremonyAsync(Guid id, string? ceremony, CancellationToken ct) => SetCeremonyAsync("user_flows", id, ceremony, ct);

    public ValueTask<string?> TakeFlowCeremonyAsync(Guid id, CancellationToken ct) => TakeCeremonyAsync("user_flows", id, ct);

    public ValueTask DeleteFlowAsync(Guid id, CancellationToken ct) => WriteAsync("DELETE FROM user_flows WHERE id = $1", ct, Sql.Uuid(id));

    private ValueTask SetCeremonyAsync(string table, Guid id, string? ceremony, CancellationToken ct) =>
        WriteAsync($"UPDATE {table} SET ceremony = $2 WHERE id = $1", ct, Sql.Uuid(id), Sql.Text(ceremony));

    /// <summary>A ceremony answers once. SQLite's <c>RETURNING</c> gives the new values, so it is read first, as the writer.</summary>
    private async ValueTask<string?> TakeCeremonyAsync(string table, Guid id, CancellationToken ct)
    {
        await Session.BecomeWriterAsync(ct).ConfigureAwait(false);
        var ceremony = await SingleAsync($"SELECT ceremony FROM {table} WHERE id = $1 AND ceremony IS NOT NULL", r => r.GetString(0), ct, Sql.Uuid(id)).ConfigureAwait(false);
        if (ceremony is not null)
        {
            await SetCeremonyAsync(table, id, null, ct).ConfigureAwait(false);
        }
        return ceremony;
    }

    private const string SessionColumns = "id, user_id, secret_hash, method, authenticated_at, created_at, expires_at, revoked_at, stepped_up_at, step_up_method, passkey, step_up_passkey";

    private static UserSessionRow MapSession(SqliteDataReader r) =>
        new(r.GetGuid(0), r.GetString(1), r.GetBytes(2), r.GetString(3), r.GetTime(4), r.GetTime(5), r.GetTime(6), r.GetTimeOrNull(7))
        {
            SteppedUpAt = r.GetTimeOrNull(8),
            StepUpMethod = r.GetText(9),
            Passkey = r.IsDBNull(10) ? null : r.GetBytes(10),
            StepUpPasskey = r.IsDBNull(11) ? null : r.GetBytes(11),
        };

    public ValueTask InsertSessionAsync(UserSessionRow row, CancellationToken ct) =>
        WriteAsync($"INSERT INTO user_sessions ({SessionColumns}) VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12)", ct,
            Sql.Uuid(row.Id), Sql.Text(row.UserId), Sql.Bytes(row.SecretHash), Sql.Text(row.Method), Sql.Time(row.AuthenticatedAt), Sql.Time(row.CreatedAt),
            Sql.Time(row.ExpiresAt), Sql.Time(row.RevokedAt), Sql.Time(row.SteppedUpAt), Sql.Text(row.StepUpMethod), Sql.Bytes(row.Passkey), Sql.Bytes(row.StepUpPasskey));

    public ValueTask<UserSessionRow?> FindSessionAsync(byte[] secretHash, CancellationToken ct) =>
        SingleAsync($"SELECT {SessionColumns} FROM user_sessions WHERE secret_hash = $1", MapSession, ct, Sql.Bytes(secretHash));

    public ValueTask<UserSessionRow?> GetSessionAsync(Guid id, CancellationToken ct) =>
        SingleAsync($"SELECT {SessionColumns} FROM user_sessions WHERE id = $1", MapSession, ct, Sql.Uuid(id));

    public async ValueTask<bool> SetSessionStepUpAsync(Guid id, DateTimeOffset at, string method, byte[]? passkey, CancellationToken ct) =>
        await ExecuteAsync("UPDATE user_sessions SET stepped_up_at = $2, step_up_method = $3, step_up_passkey = $4 WHERE id = $1 AND revoked_at IS NULL AND expires_at > $2", ct,
            Sql.Uuid(id), Sql.Time(at), Sql.Text(method), Sql.Bytes(passkey)).ConfigureAwait(false) == 1;

    public ValueTask SetSessionCeremonyAsync(Guid id, string? ceremony, CancellationToken ct) => SetCeremonyAsync("user_sessions", id, ceremony, ct);

    public ValueTask<string?> TakeSessionCeremonyAsync(Guid id, CancellationToken ct) => TakeCeremonyAsync("user_sessions", id, ct);

    public async ValueTask<IReadOnlyList<byte[]>> EndSessionAsync(Guid id, DateTimeOffset at, CancellationToken ct)
    {
        await LockTokensAsync(ct).ConfigureAwait(false);
        await WriteAsync("UPDATE user_sessions SET revoked_at = $2 WHERE id = $1 AND revoked_at IS NULL", ct, Sql.Uuid(id), Sql.Time(at)).ConfigureAwait(false);
        return await WriteListAsync(EndSessionTokensSql, r => r.GetBytes(0), ct, Sql.Uuid(id), Sql.Time(at)).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyList<byte[]>> EndPasskeySessionsAsync(string userId, byte[] credentialId, Guid? keepSession, DateTimeOffset at, CancellationToken ct)
    {
        await LockTokensAsync(ct).ConfigureAwait(false);
        var sessions = await ListAsync("""
            SELECT id FROM user_sessions WHERE user_id = $1 AND revoked_at IS NULL AND expires_at > $3 AND ($4 IS NULL OR id <> $4)
                AND ((method = 'passkey' AND (passkey IS NULL OR passkey = $2)) OR (step_up_method = 'passkey' AND (step_up_passkey IS NULL OR step_up_passkey = $2)))
            """, r => r.GetGuid(0), ct, Sql.Text(userId), Sql.Bytes(credentialId), Sql.Time(at), Sql.Uuid(keepSession)).ConfigureAwait(false);
        var hashes = new List<byte[]>();
        foreach (var id in sessions)
        {
            hashes.AddRange(await EndSessionAsync(id, at, ct).ConfigureAwait(false));
        }
        await WriteAsync("""
            UPDATE user_sessions SET stepped_up_at = NULL, step_up_method = NULL, step_up_passkey = NULL
            WHERE id = $1 AND step_up_method = 'passkey' AND (step_up_passkey IS NULL OR step_up_passkey = $2)
            """, ct, Sql.Uuid(keepSession), Sql.Bytes(credentialId)).ConfigureAwait(false);
        return hashes;
    }

    /// <summary>
    /// Ends the tokens made in a session and every token made with those (<c>details.parent</c>, recursively; tokens made
    /// by another token before the parent was recorded are found through its <c>created_by</c> service actor id); like the
    /// revocations, through indexes only.
    /// </summary>
    internal const string EndSessionTokensSql = """
        WITH RECURSIVE bound AS (SELECT id FROM api_tokens WHERE kind = 'oauth' AND details ->> 'session' = $1),
        lineage(id) AS (
            SELECT id FROM bound
            UNION
            SELECT t.id FROM lineage l CROSS JOIN api_tokens t ON t.details ->> 'parent' = +l.id
            UNION
            SELECT t.id FROM lineage l CROSS JOIN api_tokens t ON t.created_by ->> 'id' = 'service:' || +l.id
                AND t.created_by ->> 'kind' = 'service' AND t.details ->> 'parent' IS NULL
        )
        UPDATE api_tokens SET expires_at = $2
        WHERE id IN (SELECT id FROM lineage) AND revoked_at IS NULL AND (expires_at IS NULL OR expires_at > $2)
        RETURNING token_hash
        """;

    public async ValueTask<RevokedAccess> RevokeUserAccessAsync(string userId, DateTimeOffset at, Guid? keepSession, CancellationToken ct)
    {
        await LockTokensToRevokeAsync(ct).ConfigureAwait(false);
        var authorizations = await WriteListAsync($"UPDATE authorizations SET revoked_at = $2 WHERE user_id = $1 AND revoked_at IS NULL RETURNING {AuthorizationColumns}",
            MapAuthorization, ct, Sql.Text(userId), Sql.Time(at)).ConfigureAwait(false);
        await WriteAsync("UPDATE oauth_grants SET used_at = coalesce(used_at, $2) WHERE authorization_id IN (SELECT id FROM authorizations WHERE user_id = $1)",
            ct, Sql.Text(userId), Sql.Time(at)).ConfigureAwait(false);
        var hashes = await WriteListAsync(RevokeUserTokensSql, r => r.GetBytes(0), ct, Sql.Text(userId), Sql.Time(at)).ConfigureAwait(false);
        var sessions = await ExecuteAsync("UPDATE user_sessions SET revoked_at = $2 WHERE user_id = $1 AND revoked_at IS NULL AND ($3 IS NULL OR id <> $3)",
            ct, Sql.Text(userId), Sql.Time(at), Sql.Uuid(keepSession)).ConfigureAwait(false);
        return new RevokedAccess(hashes, authorizations, sessions);
    }

    /// <summary>
    /// The user's own tokens (personal access, OAuth access), the tokens they made (including service and read tokens),
    /// every token that belongs to one of their connections (<c>details.authorization</c>: the CLI sign-in's agent token,
    /// preview tokens), and every token made with any of those (<c>details.parent</c>, recursively).
    /// </summary>
    internal const string RevokeUserTokensSql = """
        WITH RECURSIVE roots(id) AS (
            SELECT id FROM api_tokens WHERE user_id = $1
            UNION
            SELECT t.id FROM authorizations a CROSS JOIN api_tokens t ON t.details ->> 'authorization' = +a.id WHERE a.user_id = $1
            UNION
            SELECT id FROM api_tokens WHERE created_by ->> 'kind' = 'user' AND created_by ->> 'id' = $1
        ),
        lineage(id) AS (
            SELECT id FROM roots
            UNION
            SELECT t.id FROM lineage l CROSS JOIN api_tokens t ON t.details ->> 'parent' = +l.id
            UNION
            SELECT t.id FROM lineage l CROSS JOIN api_tokens t ON t.created_by ->> 'id' = 'service:' || +l.id
                AND t.created_by ->> 'kind' = 'service' AND t.details ->> 'parent' IS NULL
        )
        UPDATE api_tokens SET revoked_at = $2
        WHERE id IN (SELECT id FROM lineage) AND revoked_at IS NULL
        RETURNING token_hash
        """;
}
