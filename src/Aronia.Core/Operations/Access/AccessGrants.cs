using System.Text.Json.Nodes;
using Aronia.Storage;

namespace Aronia.Operations.Access;

/// <summary>
/// What a user may do and why: the roles granted to them (in configuration, <c>Aronia:Access:Grants</c>, and in storage,
/// by hand or from an identity provider's claims), the permissions those give, and whether the user is disabled (then
/// nothing). The local developer identity is granted everything on a development host, and nothing elsewhere.
/// </summary>
public sealed record UserAccess(IReadOnlyList<string> Roles, IReadOnlyList<string> Permissions, bool Disabled)
{
    public static UserAccess Everything { get; } = new(["admin"], Actor.LocalDeveloperPermissions, false) { Grants = [new GrantedRole("admin", GrantLimits.None)] };

    public bool Any => Permissions.Count > 0;

    /// <summary>
    /// Each role granted with its grant's limits (docs/spec/09-security.md#grant-limits-m21): configuration's and the stored
    /// ones. <see cref="Permissions"/> is what they give somewhere.
    /// </summary>
    public IReadOnlyList<GrantedRole> Grants { get; init; } = [];

    /// <summary>
    /// The mapped roles that don't count now, because the person's last sign-in through their provider is too long ago
    /// (docs/spec/09-security.md#mapped-roles-and-connections). They are in none of the others, and count again after a sign-in.
    /// One whose permissions the roles that count give anyway isn't here: nothing is lost with it.
    /// </summary>
    public IReadOnlyList<LapsedGrant> Lapsed { get; init; } = [];

    /// <summary>
    /// When the user's row was created (null: the user has none, such as an address granted in configuration that never
    /// signed in): a token made while the row existed names it (<c>details.userSince</c>) and works only for that user,
    /// never for a later user with the same id (deleted, then invited again).
    /// </summary>
    public DateTimeOffset? Since { get; init; }
}

/// <summary>A role mapped from an identity provider (<paramref name="Provider"/>, its name) at a sign-in too long ago to count.</summary>
public sealed record LapsedGrant(GrantedRole Grant, string Provider, DateTimeOffset ConfirmedAt);

/// <summary>What an actor would hold besides, had its user signed in lately through a provider (<paramref name="Provider"/>, as people see it called).</summary>
public sealed record LapsedRights(string Provider, IReadOnlyList<string> Permissions)
{
    /// <summary>Whether the provider can't give them here any more (<see cref="AccessOptions.GivesRole"/>), so no sign-in brings them back.</summary>
    public bool Removed { get; init; }

    /// <summary>What a problem says of it for programs: <c>provider</c>, and <c>providerRemoved</c> when it can't give them here any more.</summary>
    internal JsonObject Facts(JsonObject? others = null)
    {
        var facts = others?.DeepClone().AsObject() ?? [];
        facts["provider"] = Provider;
        if (Removed)
        {
            facts["providerRemoved"] = true;
        }
        return facts;
    }

    /// <summary>What to do about it.</summary>
    public string Hint => Removed
        ? $"The identity provider '{Provider}' doesn't give the roles you had from it here any more, so signing in can't bring them back. Ask an administrator for a role given in Aronia, or to set the provider's roles up again."
        : $"Sign in again through {Provider} on the host's sign-in page (/auth/signin; sign out there first if you are signed in another way). It works again at once: keep the connection or token.";
}

/// <summary>Reads a user's access (docs/spec/09-security.md#permissions): configuration grants and stored grants together.</summary>
public static class AccessGrants
{
    /// <param name="store">Where users and grants are.</param>
    /// <param name="access">The configured roles and grants.</param>
    /// <param name="userId">The user.</param>
    /// <param name="at">The moment the access is for: roles a provider hasn't confirmed lately don't count then. Null for what
    /// the user holds, counting or not; never for deciding what they may do.</param>
    /// <param name="cancellationToken">Cancels the reads.</param>
    /// <param name="through">The provider the acting session was started through (<see cref="StartedThrough"/>), whose roles count while it lives, as far as it still gives them.</param>
    public static async ValueTask<UserAccess> LoadAsync(IIdentityStore store, AccessOptions access, string userId, DateTimeOffset? at, CancellationToken cancellationToken, string? through = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(access);
        if (userId == Actor.LocalDeveloperId)
        {
            return access.LocalDeveloperAllowed ? UserAccess.Everything : new UserAccess([], [], false);
        }
        var user = await store.GetUserAsync(userId, cancellationToken).ConfigureAwait(false);
        return Of(access, userId, user, user is null or { DisabledAt: not null } ? [] : await store.GetGrantsAsync(userId, cancellationToken).ConfigureAwait(false), at, through);
    }

    /// <summary>
    /// What a user may do at a moment in a session on the host's pages (null: through a connection, a personal token or work stored from
    /// one): <see cref="LoadAsync"/>, with the roles of the provider the session was started through while it is live.
    /// </summary>
    public static async ValueTask<UserAccess> LoadInSessionAsync(IIdentityStore store, AccessOptions access, string userId, DateTimeOffset at, Guid? sessionId, CancellationToken cancellationToken)
    {
        var now = await LoadAsync(store, access, userId, at, cancellationToken).ConfigureAwait(false);
        return await ThroughAsync(store, now, userId, at, sessionId, cancellationToken).ConfigureAwait(false) is { } through
            ? await LoadAsync(store, access, userId, at, cancellationToken, through).ConfigureAwait(false) : now;
    }

    /// <summary>The provider a live session was started through, when that may make roles count that <paramref name="access"/> says don't; else null. The session is read only then.</summary>
    internal static async ValueTask<string?> ThroughAsync(IIdentityStore store, UserAccess access, string userId, DateTimeOffset at, Guid? sessionId, CancellationToken cancellationToken) =>
        access.Lapsed.Count > 0 && sessionId is { } id &&
        StartedThrough(await store.GetSessionAsync(id, cancellationToken).ConfigureAwait(false), userId, at) is { } through && access.Lapsed.Any(l => l.Provider == through)
            ? through : null;

    /// <summary>
    /// The name of the identity provider a session was started by signing in through, when it is <paramref name="userId"/>'s and live at
    /// <paramref name="at"/>; null for one started another way, whatever it stepped up with (a step-up doesn't read the groups).
    /// </summary>
    public static string? StartedThrough(UserSessionRow? session, string userId, DateTimeOffset at) =>
        session is { RevokedAt: null } && session.UserId == userId && session.ExpiresAt > at && session.Method.StartsWith(ProviderMethod, StringComparison.Ordinal)
            ? session.Method[ProviderMethod.Length..] : null;

    /// <summary>What <see cref="UserSessionRow.Method"/> starts with for a sign-in through an identity provider, before its name.</summary>
    public const string ProviderMethod = "oidc:";

    /// <summary>When a stored grant stops counting, outside a session started through its provider, until the person signs in through its provider again; null for one that doesn't.</summary>
    public static DateTimeOffset? CountsUntil(AccessOptions access, UserGrantRow grant)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(grant);
        return access.MappedRolesMaxAge is { } age && Provider(grant) is not null ? (grant.ConfirmedAt ?? grant.CreatedAt) + age : null;
    }

    /// <summary>The name of the identity provider a grant is mapped from; null for one made by hand.</summary>
    public static string? Provider(UserGrantRow grant)
    {
        ArgumentNullException.ThrowIfNull(grant);
        var prefix = Users.UserAccounts.ProviderSource("");
        return grant.Source.StartsWith(prefix, StringComparison.Ordinal) ? grant.Source[prefix.Length..] : null;
    }

    /// <summary>A user's access from their row (null: they have none) and stored grants, as read already (<paramref name="at"/> and <paramref name="through"/> as for <see cref="LoadAsync"/>).</summary>
    public static UserAccess Of(AccessOptions access, string userId, UserRow? user, IReadOnlyList<UserGrantRow> storedGrants, DateTimeOffset? at, string? through = null)
    {
        ArgumentNullException.ThrowIfNull(access);
        if (userId == Actor.LocalDeveloperId)
        {
            return access.LocalDeveloperAllowed ? UserAccess.Everything : new UserAccess([], [], false);
        }
        if (user?.DisabledAt is not null)
        {
            return new UserAccess([], [], true) { Since = user.CreatedAt };
        }
        // A grant the local developer stored applies on a development host only (docs/spec/09-security.md#identity).
        var stored = storedGrants.Where(g => access.LocalDeveloperAllowed || !g.LocalDeveloper).ToList();
        var lapsed = stored.Where(g => at is { } moment && CountsUntil(access, g) <= moment && !(Provider(g) == through && access.GivesRole(through!, g.Role))).ToList();
        var grants = access.GrantsOf(userId).Concat(stored.Except(lapsed).Select(g => new GrantedRole(g.Role, g.Limits))).Distinct().ToList();
        var roles = grants.Select(g => g.Role).Distinct(StringComparer.Ordinal).ToList();
        return new UserAccess(roles, AccessRules.GrantedSomewhere(grants, access.AllRoles), false)
        {
            Since = user?.CreatedAt,
            Grants = grants,
            Lapsed = [.. lapsed.Where(g => !Covers(access, grants, g)).Select(g => new LapsedGrant(new GrantedRole(g.Role, g.Limits), Provider(g)!, g.ConfirmedAt ?? g.CreatedAt))],
        };
    }

    /// <summary>
    /// Whether a stored grant counts at a moment and can go on counting: not a mapped one whose time is over, nor one the next
    /// sign-in takes away, or whose time will be over with no sign-in that could confirm it. What may be relied on for someone still being able to give roles back.
    /// </summary>
    public static bool Lasts(AccessOptions access, UserGrantRow grant, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(grant);
        if (Provider(grant) is not { } provider)
        {
            return true;
        }
        // Without a limit, a role stays as long as no sign-in through its provider reads the groups.
        return CountsUntil(access, grant) is { } until ? until > at && access.GivesRole(provider, grant.Role)
            : access.GivesRole(provider, grant.Role) || access.ProviderRoles?.ContainsKey(provider) == false;
    }

    /// <summary>Whether roles give everything a stored grant's does, where it does, so nothing is lost without it.</summary>
    public static bool Covers(AccessOptions access, IReadOnlyList<GrantedRole> roles, UserGrantRow grant)
    {
        ArgumentNullException.ThrowIfNull(grant);
        return Covers(access, roles, new GrantedRole(grant.Role, grant.Limits), ["*"]);
    }

    /// <summary>Whether roles give everything another role does, where it does, as a token's scopes narrow them both.</summary>
    public static bool Covers(AccessOptions access, IReadOnlyList<GrantedRole> roles, GrantedRole role, IReadOnlyList<string> scopes)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(roles);
        ArgumentNullException.ThrowIfNull(role);
        var given = AccessRules.EffectiveSomewhere([.. roles.Where(r => r.Limits.IsEmpty || r.Limits == role.Limits)], access.AllRoles, scopes);
        return AccessRules.EffectiveSomewhere([role], access.AllRoles, scopes)
            .All(p => p == Permissions.All ? given.Contains(p) : AccessRules.Allows(given, p));
    }
}
