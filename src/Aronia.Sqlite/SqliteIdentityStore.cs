using Microsoft.Data.Sqlite;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Storage;

namespace Aronia.Sqlite;

internal sealed partial class SqliteIdentityStore(SqliteSession session) : SqliteStoreBase(session), IIdentityStore
{
    /// <summary>Serializes token creation and every token revocation (SQLite has one writer; same transaction guard).</summary>
    private ValueTask LockTokensAsync(CancellationToken ct) => Session.Operations.LockTokensAsync(ct);

    private ValueTask LockTokensToRevokeAsync(CancellationToken ct) => ((SqliteOperationStore)Session.Operations).LockTokensToRevokeAsync(ct);

    /// <summary>
    /// Every write of a user's takes this shared, first, and some then wait for another site's network: so shared, it isn't
    /// the right to write. A session that comes to write after someone else had it exclusively starts over instead.
    /// </summary>
    public ValueTask LockUserAccessAsync(string userId, bool exclusive, CancellationToken ct)
    {
        if (exclusive)
        {
            return Session.ChangeAsync("access:" + userId, ct);
        }
        Session.RelyOn("access:" + userId);
        return ValueTask.CompletedTask;
    }

    internal const string UserColumns = "id, email, name, created_at, last_sign_in_at, invited_at, invited_by, disabled_at, language";

    private static UserRow MapUser(SqliteDataReader r) => MapUser(r, 0);

    /// <summary>A user whose columns start at <paramref name="at"/>.</summary>
    internal static UserRow MapUser(SqliteDataReader r, int at) => new(r.GetString(at + 0), r.GetText(at + 1), r.GetText(at + 2), r.GetTime(at + 3), r.GetTimeOrNull(at + 4))
    {
        InvitedAt = r.GetTimeOrNull(at + 5),
        InvitedBy = r.IsDBNull(at + 6) ? null : r.GetActor(at + 6),
        DisabledAt = r.GetTimeOrNull(at + 7),
        Language = r.GetText(at + 8),
    };

    public ValueTask<UserRow?> GetUserAsync(string id, CancellationToken ct) =>
        SingleAsync($"SELECT {UserColumns} FROM users WHERE id = $1", MapUser, ct, Sql.Text(id));

    public async ValueTask<IReadOnlyDictionary<string, string>> GetActorNamesAsync(IReadOnlyCollection<string> ids, CancellationToken ct)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        if (ids.Count == 0)
        {
            return names;
        }
        const string prefix = "service:";
        var services = ids.Where(id => id.StartsWith(prefix, StringComparison.Ordinal)).Select(id => id[prefix.Length..]).ToList();
        var tokens = services.Select(s => Guid.TryParse(s, out var id) ? id : (Guid?)null).OfType<Guid>();
        var rows = await ListAsync(
            """
            SELECT u.id, coalesce(nullif(u.name, ''), u.email) FROM users u WHERE u.id IN (SELECT value FROM json_each($1)) AND coalesce(nullif(u.name, ''), u.email) IS NOT NULL
            UNION ALL SELECT 'service:' || t.id, t.name FROM api_tokens t WHERE t.id IN (SELECT value FROM json_each($2))
            UNION ALL SELECT 'service:' || c.id, c.name FROM clients c WHERE c.id IN (SELECT value FROM json_each($3))
            """,
            r => (r.GetString(0), r.GetString(1)), ct, Sql.TextArray(ids), Sql.UuidArray(tokens), Sql.TextArray(services)).ConfigureAwait(false);
        foreach (var (id, name) in rows)
        {
            names.TryAdd(id, name);
        }
        return names;
    }

    public async ValueTask<UserRow?> LockUserAsync(string id, CancellationToken ct)
    {
        await Session.BecomeWriterAsync(ct).ConfigureAwait(false);
        return await GetUserAsync(id, ct).ConfigureAwait(false);
    }

    public async ValueTask LockRoleManagersAsync(CancellationToken ct) => await Session.BecomeWriterAsync(ct).ConfigureAwait(false);

    internal const string RoleGrantColumns = "user_id, role, source, created_at, granted_by, local_developer, site, subtree, types, locales, own_only, confirmed_at";

    private static UserGrantRow MapRoleGrant(SqliteDataReader r) => MapRoleGrant(r, 0);

    /// <summary>A grant whose columns start at <paramref name="at"/>.</summary>
    internal static UserGrantRow MapRoleGrant(SqliteDataReader r, int at) =>
        new(r.GetString(at + 0), r.GetString(at + 1), r.GetString(at + 2), r.GetTime(at + 3))
        {
            GrantedBy = r.IsDBNull(at + 4) ? null : r.GetActor(at + 4),
            LocalDeveloper = r.GetBoolean(at + 5),
            ConfirmedAt = r.GetTimeOrNull(at + 11),
            Limits = new GrantLimits
            {
                Site = r.GetText(at + 6),
                Subtree = r.GetUuid(at + 7),
                Types = r.IsDBNull(at + 8) ? null : r.GetTexts(at + 8),
                Locales = r.IsDBNull(at + 9) ? null : r.GetTexts(at + 9),
                OwnOnly = r.GetBoolean(at + 10),
            }.Normalized(),
        };

    public async ValueTask<IReadOnlyList<UserGrantRow>> GetGrantsAsync(string userId, CancellationToken ct) =>
        await ListAsync($"SELECT {RoleGrantColumns} FROM grants WHERE user_id = $1 ORDER BY role, source, limits_key", MapRoleGrant, ct, Sql.Text(userId)).ConfigureAwait(false);

    public ValueTask ConfirmGrantsAsync(string userId, string source, DateTimeOffset at, CancellationToken ct) =>
        WriteAsync("UPDATE grants SET confirmed_at = $3 WHERE user_id = $1 AND source = $2", ct, Sql.Text(userId), Sql.Text(source), Sql.Time(at));

    public async ValueTask<IReadOnlyList<UserGrantRow>> DeleteSiteGrantsAsync(string site, CancellationToken ct) =>
        await WriteListAsync($"DELETE FROM grants WHERE site = $1 OR subtree IN (SELECT id FROM entries WHERE site_id = $1) RETURNING {RoleGrantColumns}",
            MapRoleGrant, ct, Sql.Text(site)).ConfigureAwait(false);

    public async ValueTask SetGrantsAsync(string userId, string source, IReadOnlyCollection<GrantedRole> grants, DateTimeOffset now, CancellationToken ct,
        ActorRef? grantedBy = null, bool localDeveloper = false)
    {
        var kept = grants.Select(g => g.Role + "\u0001" + g.Limits.Normalized().Key);
        await ExecuteAsync("DELETE FROM grants WHERE user_id = $1 AND source = $2 AND role || char(1) || limits_key NOT IN (SELECT value FROM json_each($3))", ct,
            Sql.Text(userId), Sql.Text(source), Sql.TextArray(kept)).ConfigureAwait(false);
        foreach (var grant in grants.DistinctBy(g => (g.Role, g.Limits.Key)))
        {
            var limits = grant.Limits.Normalized();
            // A role the local developer granted, granted again by someone else, becomes theirs (and applies everywhere).
            await ExecuteAsync("""
                INSERT INTO grants (user_id, role, source, created_at, granted_by, local_developer, site, subtree, types, locales, own_only, limits_key)
                VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12)
                ON CONFLICT (user_id, role, source, limits_key) DO UPDATE SET granted_by = excluded.granted_by, local_developer = false, created_at = excluded.created_at
                WHERE grants.local_developer AND NOT excluded.local_developer
                """, ct, Sql.Text(userId), Sql.Text(grant.Role), Sql.Text(source), Sql.Time(now), grantedBy is { } by ? Sql.Actor(by) : Sql.NullableJsonb(null),
                Sql.Bool(localDeveloper), Sql.Text(limits.Site), Sql.Uuid(limits.Subtree), limits.Types is { } types ? Sql.TextArray(types) : Sql.NullTextArray(),
                limits.Locales is { } locales ? Sql.TextArray(locales) : Sql.NullTextArray(), Sql.Bool(limits.OwnOnly), Sql.Text(limits.Key)).ConfigureAwait(false);
        }
    }

    public async ValueTask<UserSignInMethods> GetSignInMethodsAsync(string userId, CancellationToken ct) =>
        (await SingleAsync("""
            SELECT (SELECT count(*) FROM passkeys WHERE user_id = $1),
                   EXISTS (SELECT 1 FROM user_secrets WHERE user_id = $1 AND password_hash IS NOT NULL),
                   (SELECT json_group_array(provider ORDER BY provider) FROM (SELECT DISTINCT provider FROM user_logins WHERE user_id = $1))
            """, r => new UserSignInMethods(r.GetInt32(0), r.GetBoolean(1), r.GetTexts(2)), ct, Sql.Text(userId)).ConfigureAwait(false))!;

    public async ValueTask<DateTimeOffset?> GetInvitationExpiryAsync(string userId, CancellationToken ct) =>
        (await ListAsync("""
            SELECT max(expires_at) FROM (
                SELECT expires_at FROM user_links WHERE user_id = $1 AND kind = 'invitation' AND used_at IS NULL
                UNION ALL SELECT expires_at FROM recovery_requests WHERE user_id = $1 AND kind = 'invitation' AND expires_at IS NOT NULL
            ) invitation
            """, r => r.GetTimeOrNull(0), ct, Sql.Text(userId)).ConfigureAwait(false))[0];

    private const string LinkColumns = "token_hash, kind, user_id, email, created_at, expires_at, used_at, created_by, local_developer";

    private static UserLinkRow MapLink(SqliteDataReader r) =>
        new(r.GetBytes(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetTime(4), r.GetTime(5), r.GetTimeOrNull(6), r.IsDBNull(7) ? null : r.GetActor(7))
        {
            LocalDeveloper = r.GetBoolean(8),
        };

    public async ValueTask<(IReadOnlyList<UserGrantRow> Grants, IReadOnlyList<UserLinkRow> Invitations)> GetLocalDeveloperLeftoversAsync(DateTimeOffset now, CancellationToken ct)
    {
        var grants = await ListAsync($"SELECT {RoleGrantColumns} FROM grants WHERE local_developer ORDER BY user_id, role, source", MapRoleGrant, ct).ConfigureAwait(false);
        var links = await ListAsync($"SELECT {LinkColumns} FROM user_links WHERE local_developer AND kind = 'invitation' AND used_at IS NULL AND expires_at > $1 ORDER BY email",
            MapLink, ct, Sql.Time(now)).ConfigureAwait(false);
        return (grants, links);
    }

    public async ValueTask<RevokedCredentials> RevokeAllCredentialsAsync(DateTimeOffset at, Guid? keepToken, Guid? keepSession, CancellationToken ct)
    {
        await LockTokensToRevokeAsync(ct).ConfigureAwait(false);
        // What the caller signs in with stays: its token, every token that made it, their connection, session and client.
        IReadOnlyList<(Guid Id, string? Authorization, string? Session, string? Client)> kept = keepToken is null ? [] : await ListAsync("""
            WITH RECURSIVE owned(id, user_id, kind, details) AS (
                SELECT id, user_id, kind, details FROM api_tokens WHERE id = $1
                UNION
                SELECT t.id, t.user_id, t.kind, t.details FROM owned o JOIN api_tokens t ON t.id = o.details ->> 'parent'
            )
            SELECT id, details ->> 'authorization', details ->> 'session', CASE WHEN kind = 'oauth' AND user_id IS NULL THEN details ->> 'clientId' END
            FROM owned
            """, r => (Id: r.GetGuid(0), Authorization: r.GetText(1), Session: r.GetText(2), Client: r.GetText(3)), ct, Sql.Uuid(keepToken)).ConfigureAwait(false);
        static IEnumerable<Guid> Ids(IEnumerable<string?> texts) => texts.Select(t => Guid.TryParse(t, out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty);
        var authorizations = Ids(kept.Select(k => k.Authorization)).ToArray();
        var sessions = Ids(kept.Select(k => k.Session)).Concat(keepSession is { } session ? [session] : []).Distinct().ToArray();
        var connections = await ExecuteAsync("UPDATE authorizations SET revoked_at = $1 WHERE revoked_at IS NULL AND id NOT IN (SELECT value FROM json_each($2))",
            ct, Sql.Time(at), Sql.UuidArray(authorizations)).ConfigureAwait(false);
        await ExecuteAsync("UPDATE oauth_grants SET used_at = $1 WHERE used_at IS NULL AND authorization_id NOT IN (SELECT value FROM json_each($2))",
            ct, Sql.Time(at), Sql.UuidArray(authorizations)).ConfigureAwait(false);
        var hashes = await WriteListAsync("""
            UPDATE api_tokens SET revoked_at = $1
            WHERE revoked_at IS NULL AND id NOT IN (SELECT value FROM json_each($2))
            AND (details ->> 'authorization' IS NULL OR details ->> 'authorization' NOT IN (SELECT value FROM json_each($3)))
            AND (details ->> 'session' IS NULL OR details ->> 'session' NOT IN (SELECT value FROM json_each($4)))
            RETURNING token_hash
            """, r => r.GetBytes(0), ct, Sql.Time(at), Sql.UuidArray(kept.Select(k => k.Id)), Sql.UuidArray(authorizations), Sql.UuidArray(sessions)).ConfigureAwait(false);
        var ended = await ExecuteAsync("UPDATE user_sessions SET revoked_at = $1 WHERE revoked_at IS NULL AND id NOT IN (SELECT value FROM json_each($2))",
            ct, Sql.Time(at), Sql.UuidArray(sessions)).ConfigureAwait(false);
        var secrets = await ExecuteAsync("""
            UPDATE clients SET secret_hash = NULL, secret_display = NULL
            WHERE kind = 'service' AND secret_hash IS NOT NULL AND id NOT IN (SELECT value FROM json_each($1))
            """, ct, Sql.TextArray(kept.Select(k => k.Client).OfType<string>())).ConfigureAwait(false);
        // Invitation and recovery links not yet used sign a person in too: they expire now (a new invitation or recovery
        // request on the copy makes a new one).
        var links = await ExecuteAsync("UPDATE user_links SET expires_at = $1 WHERE used_at IS NULL AND expires_at > $1", ct, Sql.Time(at)).ConfigureAwait(false);
        return new RevokedCredentials(hashes, connections, ended, secrets, links);
    }

    public async ValueTask<int> HitThrottleAsync(string key, DateTimeOffset now, TimeSpan window, CancellationToken ct)
    {
        await ExecuteAsync("INSERT INTO throttle_hits (key, at) VALUES ($1, $2)", ct, Sql.Text(key), Sql.Time(now)).ConfigureAwait(false);
        return (await ListAsync("SELECT count(*) FROM throttle_hits WHERE key = $1 AND at > $2", r => r.GetInt32(0), ct, Sql.Text(key), Sql.Time(now - window)).ConfigureAwait(false))[0];
    }
}
