using Aronia.Operations.Tokens;
using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.Operations.Access;

/// <summary>
/// Work stored to run later as an actor (a run's chunks, a scheduled changeset, an approval counted at publish time)
/// never acts through the stored snapshot alone (docs/spec/09-security.md#identity): the actor is checked again, in the
/// transaction that acts, and their rights read again.
/// </summary>
public static class StoredActors
{
    /// <summary>
    /// The actor as they are now, or an <c>unauthenticated</c> problem (<c>tokenRevoked</c>) when they can't act any more.
    /// A user: their access lock taken shared first (the exclusion <c>users.delete</c> and <c>users.disable</c> wait for),
    /// then their row must be the one the actor was stored with (not deleted, nor deleted and invited again), not
    /// disabled, and the token they acted with must not have been revoked (one that merely expired still counts: scheduling is
    /// meant to outlive a sign-in). A token's row is never purged while stored work names it, so a revoke is always found, however
    /// long after the token expired it came; a row that is missing was purged by a version that kept only revoked ones, and its work
    /// goes on. Their permissions are read again (grants,
    /// narrowed by the stored scopes). A service: its token not revoked, or its service client still registered; its
    /// roles read again. Aronia itself acts as stored, and so does the local developer, on a development host only: anywhere
    /// else the local developer, and anyone acting through a credential it made, can't act
    /// (<see cref="LocalDeveloperCredentials"/>; its scheduled changesets fail, its approvals don't count). Signing out, and a session's end, expire the
    /// session's tokens (they never revoke them): what a person did in a session they left still stands; a revoke (an
    /// explicit one, recovery signing the others out, a connection's revoke) is what says a credential was compromised.
    /// The token is looked at again as the transaction commits (<see cref="IOperationStore.RelyOnTokenAsync"/>): one revoked
    /// meanwhile makes it start over, and then this refuses. A view that only shows whether stored work would count passes
    /// <paramref name="lockAccess"/> false. Roles mapped from an identity provider count as they do for a connection
    /// (docs/spec/09-security.md#mapped-roles-and-connections): while the person's last sign-in through it is recent enough at
    /// <paramref name="now"/>, or while the session on the host's pages the work was stored from is live.
    /// </summary>
    public static async ValueTask<Actor> RecheckAsync(IStorageSession session, AccessOptions access, Actor actor, DateTimeOffset now, CancellationToken cancellationToken, bool lockAccess = true)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(actor);
        if (actor.Kind == ActorKind.System)
        {
            // Aronia acts as stored; the site's own code (system:{name}) with what its grants give it now,
            // still naming the handler it works for, whose loop guard goes by that.
            return actor.IsAronia || !actor.Id.StartsWith(Actor.CodePrefix, StringComparison.Ordinal)
                ? actor
                : Actor.ForCode(actor.Id[Actor.CodePrefix.Length..], access, actor.Origin);
        }
        if (actor.Id == Actor.LocalDeveloperId)
        {
            return access.LocalDeveloperAllowed ? actor : throw Gone(actor, LocalDeveloperOnly);
        }
        // Work that acts counts on the token to its commit, so a revoke that finished first is never missed; a view only reads it.
        var token = actor.TokenId is not { } tokenId ? null
            : lockAccess ? await session.Operations.RelyOnTokenAsync(tokenId, cancellationToken).ConfigureAwait(false)
            : await session.Operations.GetTokenAsync(tokenId, cancellationToken).ConfigureAwait(false);
        if (token?.RevokedAt is not null)
        {
            throw Gone(actor, "the token it acted with was revoked");
        }
        if (token is not null && !access.LocalDeveloperAllowed && LocalDeveloperCredentials.Made(token))
        {
            throw Gone(actor, "it acted with a credential of the local developer, an identity of development only, and this isn't a development host");
        }
        if (actor.Kind == ActorKind.Service)
        {
            var clientId = actor.Id.StartsWith("service:", StringComparison.Ordinal) ? actor.Id["service:".Length..] : null;
            var client = clientId is not null && clientId.StartsWith(OAuthClients.ServicePrefix, StringComparison.Ordinal)
                ? await session.Identity.GetClientAsync(clientId, cancellationToken).ConfigureAwait(false)
                : null;
            if (client is null && (token is null || token.Kind != TokenKinds.Service))
            {
                throw Gone(actor, "its service client was deleted or its token is gone");
            }
            if (client is not null && !access.LocalDeveloperAllowed && LocalDeveloperCredentials.Made(client))
            {
                throw Gone(actor, "its service client was registered by the local developer, an identity of development only, and this isn't a development host");
            }
            var roles = token is { Kind: TokenKinds.Service } ? token.Roles : client!.Roles;
            return actor with { Permissions = AccessRules.Effective(AccessRules.Granted(roles, access.AllRoles), actor.Scopes), Grants = null };
        }

        if (lockAccess)
        {
            await session.Identity.LockUserAccessAsync(actor.Id, exclusive: false, cancellationToken).ConfigureAwait(false);
        }
        var user = await session.Identity.GetUserAsync(actor.Id, cancellationToken).ConfigureAwait(false);
        if (actor.UserSince is { } since && user?.CreatedAt != since)
        {
            throw Gone(actor, "the user was deleted");
        }
        if (user?.DisabledAt is not null)
        {
            throw Gone(actor, "the user is disabled");
        }
        var userAccess = await AccessGrants.LoadAsync(session.Identity, access, actor.Id, now, cancellationToken).ConfigureAwait(false);
        if (userAccess.Lapsed.Count > 0 && actor.SessionId is { } sessionId &&
            await session.Identity.GetSessionAsync(sessionId, cancellationToken).ConfigureAwait(false) is { RevokedAt: null } live && live.UserId == actor.Id && live.ExpiresAt > now)
        {
            userAccess = await AccessGrants.LoadAsync(session.Identity, access, actor.Id, connectionAt: null, cancellationToken).ConfigureAwait(false);
        }
        // Their grants with their limits as they are now (docs/spec/09-security.md#grant-limits-m21), narrowed by the stored scopes.
        return actor.WithAccess(userAccess, access);
    }

    /// <summary>Why the local developer's stored work is refused outside development.</summary>
    public const string LocalDeveloperOnly = "the local developer is an identity of development only, and this isn't a development host";

    private static ProblemException Gone(Actor actor, string why) =>
        Fail.Unauthenticated(UnauthenticatedReason.TokenRevoked, $"{actor.Name ?? actor.Id} can't act any more: {why}.",
            "Someone who can act now has to do it again (apply the plan again, or schedule the changeset again).");
}
