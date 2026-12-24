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
    /// When the user's row was created (null: the user has none, such as an address granted in configuration that never
    /// signed in): a token made while the row existed names it (<c>details.userSince</c>) and works only for that user,
    /// never for a later user with the same id (deleted, then invited again).
    /// </summary>
    public DateTimeOffset? Since { get; init; }
}

/// <summary>Reads a user's access (docs/spec/09-security.md#permissions): configuration grants and stored grants together.</summary>
public static class AccessGrants
{
    public static async ValueTask<UserAccess> LoadAsync(IIdentityStore store, AccessOptions access, string userId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(access);
        if (userId == Actor.LocalDeveloperId)
        {
            return access.LocalDeveloperAllowed ? UserAccess.Everything : new UserAccess([], [], false);
        }
        var user = await store.GetUserAsync(userId, cancellationToken).ConfigureAwait(false);
        return Of(access, userId, user, user is null or { DisabledAt: not null } ? [] : await store.GetGrantsAsync(userId, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>A user's access from their row (null: they have none) and stored grants, as read already.</summary>
    public static UserAccess Of(AccessOptions access, string userId, UserRow? user, IReadOnlyList<UserGrantRow> storedGrants)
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
        var grants = access.GrantsOf(userId).Concat(stored.Select(g => new GrantedRole(g.Role, g.Limits))).Distinct().ToList();
        var roles = grants.Select(g => g.Role).Distinct(StringComparer.Ordinal).ToList();
        return new UserAccess(roles, AccessRules.GrantedSomewhere(grants, access.AllRoles), false) { Since = user?.CreatedAt, Grants = grants };
    }
}
