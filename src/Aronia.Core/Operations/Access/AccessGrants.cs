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
    /// <summary>What to do about it.</summary>
    public string Hint => $"Sign in again through {Provider} on the host's sign-in page (/auth/signin; sign out there first if you are signed in another way). It works again at once: keep the connection or token.";
}

/// <summary>Reads a user's access (docs/spec/09-security.md#permissions): configuration grants and stored grants together.</summary>
public static class AccessGrants
{
    /// <param name="store">Where users and grants are.</param>
    /// <param name="access">The configured roles and grants.</param>
    /// <param name="userId">The user.</param>
    /// <param name="connectionAt">The moment the access is for when a connection, a personal token or stored work uses it: roles
    /// a provider hasn't confirmed lately don't count then. Null for a session on the host's pages, where every role does.</param>
    /// <param name="cancellationToken">Cancels the reads.</param>
    public static async ValueTask<UserAccess> LoadAsync(IIdentityStore store, AccessOptions access, string userId, DateTimeOffset? connectionAt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(access);
        if (userId == Actor.LocalDeveloperId)
        {
            return access.LocalDeveloperAllowed ? UserAccess.Everything : new UserAccess([], [], false);
        }
        var user = await store.GetUserAsync(userId, cancellationToken).ConfigureAwait(false);
        return Of(access, userId, user, user is null or { DisabledAt: not null } ? [] : await store.GetGrantsAsync(userId, cancellationToken).ConfigureAwait(false), connectionAt);
    }

    /// <summary>When a stored grant stops counting for connections until the person signs in through its provider again; null for one that doesn't.</summary>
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

    /// <summary>A user's access from their row (null: they have none) and stored grants, as read already (<paramref name="connectionAt"/> as for <see cref="LoadAsync"/>).</summary>
    public static UserAccess Of(AccessOptions access, string userId, UserRow? user, IReadOnlyList<UserGrantRow> storedGrants, DateTimeOffset? connectionAt)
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
        var lapsed = stored.Where(g => connectionAt is { } at && CountsUntil(access, g) <= at).ToList();
        var grants = access.GrantsOf(userId).Concat(stored.Except(lapsed).Select(g => new GrantedRole(g.Role, g.Limits))).Distinct().ToList();
        var roles = grants.Select(g => g.Role).Distinct(StringComparer.Ordinal).ToList();
        return new UserAccess(roles, AccessRules.GrantedSomewhere(grants, access.AllRoles), false)
        {
            Since = user?.CreatedAt,
            Grants = grants,
            Lapsed = [.. lapsed.Select(g => new LapsedGrant(new GrantedRole(g.Role, g.Limits), Provider(g)!, g.ConfirmedAt ?? g.CreatedAt))],
        };
    }
}
