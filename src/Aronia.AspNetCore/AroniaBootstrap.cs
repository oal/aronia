using Microsoft.Extensions.DependencyInjection;
using Aronia.Hosting;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Operations.Tokens;
using Aronia.Operations.Users;

namespace Aronia.AspNetCore;

/// <summary>
/// Host code's bootstrap (docs/spec/09-security.md#identity, ADR 0014): what a host without a signed-in person yet runs
/// to issue a user's first token, outside development too (where the local developer can't act). A host exposes it as a
/// command of its own, as the sample's <c>bootstrap-token</c> does.
/// </summary>
public static class AroniaBootstrap
{
    /// <summary>
    /// Runs startup (the migrations, the startup tasks and the schema plan), then <c>tokens.create</c> through the executor
    /// as <paramref name="userId"/>: a personal access token whose rights are the user's grants in configuration
    /// (<c>Aronia:Access:Grants</c>) narrowed by <paramref name="scopes"/>. Returns the secret, shown once.
    /// </summary>
    public static async Task<string> IssueUserTokenAsync(this IServiceProvider services, string userId, string name, IReadOnlyList<string> scopes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        if (userId == Actor.LocalDeveloperId)
        {
            throw new ArgumentException("The local developer is an identity of development only; bootstrap a user of this environment.", nameof(userId));
        }
        await services.GetRequiredService<AroniaInitializer>().InitializeAsync(cancellationToken).ConfigureAwait(false);
        var access = services.GetRequiredService<AccessOptions>();
        var created = await services.GetRequiredService<OperationExecutor>().ExecuteAsync(new CreateToken { Name = name, Scopes = scopes },
            new ExecutionOptions(Actor.ForUser(userId, access, scopes)), cancellationToken).ConfigureAwait(false);
        return created.Secret!;
    }

    /// <summary>
    /// Runs startup, then <c>users.recover</c> through the executor as Aronia itself, holding every permission (whoever runs host
    /// code on the server holds everything already): a recovery link for <paramref name="user"/>, handed back rather than emailed, so it works
    /// without an email sender (docs/spec/09-security.md#identity). For the first administrator (an address granted roles
    /// in <c>Aronia:Access:Grants</c>, which gets a user here) or anyone locked out. Returns the link and until when it works.
    /// </summary>
    public static async Task<(string Link, DateTimeOffset ExpiresAt)> IssueRecoveryLinkAsync(this IServiceProvider services, string user,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(user);
        await services.GetRequiredService<AroniaInitializer>().InitializeAsync(cancellationToken).ConfigureAwait(false);
        var made = await services.GetRequiredService<OperationExecutor>().ExecuteAsync(new RecoverUser { User = user, Delivery = LinkDelivery.Link },
            new ExecutionOptions(Actor.System with { Permissions = Actor.LocalDeveloperPermissions }), cancellationToken).ConfigureAwait(false);
        return (made.Link!, made.ExpiresAt);
    }
}
