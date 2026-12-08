using Microsoft.Extensions.Logging;
using Aronia.Operations;
using Aronia.Operations.Tokens;
using Aronia.Storage;

namespace Aronia.Hosting;

/// <summary>
/// At startup on a host that isn't a development host: the local developer's approvals in changesets that may still
/// publish are voided for good (docs/spec/09-security.md#identity), so a development database restored elsewhere carries
/// no approval of an identity that exists only in development, not even once a development host opens it again. Its
/// tokens are refused there by <see cref="TokenAuthenticator"/>, its stored work by
/// <see cref="Operations.Access.StoredActors"/>, and the role grants and invitations it stored are ignored
/// (<see cref="Operations.Access.AccessGrants"/>, <see cref="Operations.Users.UserAccounts"/>): this sweep lists those in
/// a warning, so an administrator here can grant or invite again whom they mean to. Without a <see cref="HostInfo"/>
/// nothing runs.
/// </summary>
public sealed class LocalDeveloperSweep(IStorage storage, TimeProvider clock, ILogger<LocalDeveloperSweep> logger, HostInfo? host = null) : Webhooks.IAroniaStartupTask
{
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        if (host is null || LocalDeveloperCredentials.AllowedOn(host))
        {
            return;
        }
        await using var session = await storage.BeginAsync(cancellationToken).ConfigureAwait(false);
        await Operations.Changesets.ChangesetReviews.VoidLocalDeveloperAsync(session, clock.GetUtcNow(), cancellationToken).ConfigureAwait(false);
        var (grants, invitations) = await session.Identity.GetLocalDeveloperLeftoversAsync(clock.GetUtcNow(), cancellationToken).ConfigureAwait(false);
        await session.CommitAsync(cancellationToken).ConfigureAwait(false);
        if (grants.Count > 0)
        {
            logger.LogWarning(
                "Aronia: {Count} role grants were stored by the local developer, an identity of development only, and don't apply on this {Environment} host: {Grants}. " +
                "An administrator grants them again (users.setRoles) where they are meant.",
                grants.Count, host.Environment, string.Join(", ", grants.Select(g => $"{g.Role} for {g.UserId}")));
        }
        if (invitations.Count > 0)
        {
            logger.LogWarning(
                "Aronia: {Count} invitations sent by the local developer can't be accepted on this {Environment} host: {Invited}. An administrator invites them again (users.invite).",
                invitations.Count, host.Environment, string.Join(", ", invitations.Select(i => i.Email).Distinct(StringComparer.Ordinal)));
        }
    }
}
