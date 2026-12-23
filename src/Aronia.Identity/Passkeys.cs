using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Aronia.Localization;
using Aronia.Operations.Users;
using Aronia.Storage;

namespace Aronia.Identity;

/// <summary>An Aronia user as ASP.NET Core Identity sees it (for its passkey handler and password hasher): the id is the Aronia user id.</summary>
public sealed class AroniaIdentityUser
{
    public required string Id { get; init; }

    public string? Email { get; init; }

    public string? Name { get; init; }

    internal static AroniaIdentityUser From(UserRow user) => new() { Id = user.Id, Email = user.Email, Name = user.Name };
}

/// <summary>
/// The store ASP.NET Core Identity's passkey handler reads users and passkeys through: our own tables with explicit SQL
/// (ADR 0009), read only. Writes (registering a passkey, recording its use) go through the domain core
/// (<see cref="UserAccounts"/>) in its transactions, so this implements only what the handler calls.
/// </summary>
internal sealed class AroniaUserStore(IStorage storage) : IUserStore<AroniaIdentityUser>, IUserPasskeyStore<AroniaIdentityUser>
{
    public void Dispose()
    {
    }

    public Task<string> GetUserIdAsync(AroniaIdentityUser user, CancellationToken cancellationToken) => Task.FromResult(user.Id);

    public Task<string?> GetUserNameAsync(AroniaIdentityUser user, CancellationToken cancellationToken) => Task.FromResult<string?>(user.Email ?? user.Id);

    /// <summary>
    /// The session of the operation whose ceremony this request runs, which it reads through: a session of its own would wait for a second
    /// connection of the pool the operation holds one of (#441). Null on the sign-in, invitation and recovery pages, which hold none.
    /// </summary>
    public IStorageSession? Session { get; set; }

    private async Task<T> ReadAsync<T>(Func<IIdentityStore, Task<T>> read, CancellationToken cancellationToken)
    {
        if (Session is { } open)
        {
            return await read(open.Identity).ConfigureAwait(false);
        }
        await using var session = await storage.BeginReadAsync(cancellationToken).ConfigureAwait(false);
        return await read(session.Identity).ConfigureAwait(false);
    }

    public Task<AroniaIdentityUser?> FindByIdAsync(string userId, CancellationToken cancellationToken) => ReadAsync(async identity =>
        await identity.GetUserAsync(userId, cancellationToken).ConfigureAwait(false) is { } user ? AroniaIdentityUser.From(user) : null, cancellationToken);

    public Task<IList<UserPasskeyInfo>> GetPasskeysAsync(AroniaIdentityUser user, CancellationToken cancellationToken) => ReadAsync<IList<UserPasskeyInfo>>(async identity =>
        [.. (await identity.GetPasskeysAsync(user.Id, cancellationToken).ConfigureAwait(false)).Select(Passkeys.ToInfo)], cancellationToken);

    public Task<AroniaIdentityUser?> FindByPasskeyIdAsync(byte[] credentialId, CancellationToken cancellationToken) => ReadAsync(async identity =>
        await identity.FindPasskeyAsync(credentialId, cancellationToken).ConfigureAwait(false) is { } passkey
            && await identity.GetUserAsync(passkey.UserId, cancellationToken).ConfigureAwait(false) is { } user ? AroniaIdentityUser.From(user) : null, cancellationToken);

    public Task<UserPasskeyInfo?> FindPasskeyAsync(AroniaIdentityUser user, byte[] credentialId, CancellationToken cancellationToken) => ReadAsync(async identity =>
        await identity.FindPasskeyAsync(credentialId, cancellationToken).ConfigureAwait(false) is { } passkey && passkey.UserId == user.Id ? Passkeys.ToInfo(passkey) : null, cancellationToken);

    // Writes go through the domain core, never through Identity's UserManager.

    public Task AddOrUpdatePasskeyAsync(AroniaIdentityUser user, UserPasskeyInfo passkey, CancellationToken cancellationToken) => throw ReadOnly();

    public Task RemovePasskeyAsync(AroniaIdentityUser user, byte[] credentialId, CancellationToken cancellationToken) => throw ReadOnly();

    public Task SetUserNameAsync(AroniaIdentityUser user, string? userName, CancellationToken cancellationToken) => throw ReadOnly();

    public Task<string?> GetNormalizedUserNameAsync(AroniaIdentityUser user, CancellationToken cancellationToken) => Task.FromResult<string?>((user.Email ?? user.Id).ToUpperInvariant());

    public Task SetNormalizedUserNameAsync(AroniaIdentityUser user, string? normalizedName, CancellationToken cancellationToken) => throw ReadOnly();

    public Task<IdentityResult> CreateAsync(AroniaIdentityUser user, CancellationToken cancellationToken) => throw ReadOnly();

    public Task<IdentityResult> UpdateAsync(AroniaIdentityUser user, CancellationToken cancellationToken) => throw ReadOnly();

    public Task<IdentityResult> DeleteAsync(AroniaIdentityUser user, CancellationToken cancellationToken) => throw ReadOnly();

    public Task<AroniaIdentityUser?> FindByNameAsync(string normalizedUserName, CancellationToken cancellationToken) => FindByIdAsync(normalizedUserName.ToLowerInvariant(), cancellationToken);

    private static NotSupportedException ReadOnly() => new("Aronia's user store is read only for ASP.NET Core Identity: users change through the domain core.");
}

/// <summary>Passwords hashed with ASP.NET Core Identity's hasher (PBKDF2 with HMAC-SHA512, its current iteration count).</summary>
internal sealed class IdentityPasswordHashing(IPasswordHasher<AroniaIdentityUser> hasher) : IPasswordHashing
{
    public string Hash(string userId, string password) => hasher.HashPassword(new AroniaIdentityUser { Id = userId }, password);

    public PasswordCheck Verify(string userId, string hash, string password) => hasher.VerifyHashedPassword(new AroniaIdentityUser { Id = userId }, hash, password) switch
    {
        PasswordVerificationResult.Success => PasswordCheck.Success,
        PasswordVerificationResult.SuccessRehashNeeded => PasswordCheck.SuccessRehashNeeded,
        _ => PasswordCheck.Failed,
    };
}

/// <summary>A passkey sign-in WebAuthn verified: whose passkey, and its new counter and backup state.</summary>
public sealed record PasskeyAssertion(string UserId, byte[] CredentialId, long SignCount, bool BackedUp);

/// <summary>
/// The WebAuthn ceremonies (docs/spec/09-security.md#identity) on ASP.NET Core Identity's passkey handler: creation
/// options and attestation for registering a passkey (invitation, recovery), request options (discoverable credentials:
/// no user named) and assertion for signing in. The state between options and answer is kept server-side by the caller
/// (on the authorization request or the flow), never in the browser. The relying party is the issuer's host; the
/// answer's origin must be the issuer's (or, in development without one, the request's) and the request's own Origin.
/// </summary>
public static class Passkeys
{
    internal static UserPasskeyInfo ToInfo(PasskeyRow row) => new(row.CredentialId, row.PublicKey, row.CreatedAt, (uint)row.SignCount, [.. row.Transports], row.UserVerified,
        row.BackupEligible, row.BackedUp, row.AttestationObject, row.ClientDataJson) { Name = row.Name };

    private static IPasskeyHandler<AroniaIdentityUser> Handler(HttpContext context) => context.RequestServices.GetRequiredService<IPasskeyHandler<AroniaIdentityUser>>();

    public static async Task<(string OptionsJson, string State)> CreationOptionsAsync(HttpContext context, UserRow user)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(user);
        var result = await Handler(context).MakeCreationOptionsAsync(new PasskeyUserEntity { Id = user.Id, Name = user.Email ?? user.Id, DisplayName = user.Name ?? user.Email ?? user.Id },
            context).ConfigureAwait(false);
        return (result.CreationOptionsJson, result.AttestationState ?? "");
    }

    /// <summary>Checks a new passkey (the browser's answer to the creation options) for <paramref name="user"/>; throws when it isn't good.</summary>
    public static async Task<PasskeyRow> AttestAsync(HttpContext context, UserRow user, string credentialJson, string? state, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(user);
        if (state is null)
        {
            throw new UserAccountException("badPasskey", new HostMessage("Account.CeremonyGone"));
        }
        var result = await Handler(context).PerformAttestationAsync(new PasskeyAttestationContext { HttpContext = context, CredentialJson = credentialJson, AttestationState = state })
            .ConfigureAwait(false);
        if (!result.Succeeded || result.UserEntity.Id != user.Id)
        {
            throw new UserAccountException("badPasskey", new HostMessage("Account.PasskeyRejected", result.Failure?.Message is { } failure ? failure : new HostMessage("Account.PasskeyOtherUser")));
        }
        var info = result.Passkey;
        return new PasskeyRow(info.CredentialId, user.Id, info.Name, info.PublicKey, info.SignCount, info.Transports ?? [], info.IsUserVerified, info.IsBackupEligible, info.IsBackedUp,
            info.AttestationObject, info.ClientDataJson, now, null);
    }

    public static async Task<(string OptionsJson, string State)> RequestOptionsAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var result = await Handler(context).MakeRequestOptionsAsync(null!, context).ConfigureAwait(false);
        return (result.RequestOptionsJson, result.AssertionState ?? "");
    }

    /// <summary>Request options for one user's passkeys (a step-up: the session's person proves it's them again).</summary>
    public static async Task<(string OptionsJson, string State)> RequestOptionsAsync(HttpContext context, UserRow user)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(user);
        var result = await Handler(context).MakeRequestOptionsAsync(AroniaIdentityUser.From(user), context).ConfigureAwait(false);
        return (result.RequestOptionsJson, result.AssertionState ?? "");
    }

    /// <summary>Checks a passkey sign-in (the browser's answer to the request options); throws when it isn't good.</summary>
    public static async Task<PasskeyAssertion> AssertAsync(HttpContext context, string credentialJson, string? state)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (state is null)
        {
            throw new UserAccountException("badPasskey", new HostMessage("Account.SignInCeremonyGone"));
        }
        var result = await Handler(context).PerformAssertionAsync(new PasskeyAssertionContext { HttpContext = context, CredentialJson = credentialJson, AssertionState = state })
            .ConfigureAwait(false);
        if (!result.Succeeded)
        {
            throw new UserAccountException("badPasskey", new HostMessage("Account.PasskeyRejected", result.Failure?.Message));
        }
        return new PasskeyAssertion(result.User.Id, result.Passkey.CredentialId, result.Passkey.SignCount, result.Passkey.IsBackedUp);
    }
}

/// <summary>The relying party and origin rules of passkeys, from <c>Aronia:Identity:Issuer</c>.</summary>
internal sealed class PasskeyOptionsSetup(IOptions<AroniaIdentityOptions> identity) : IConfigureOptions<IdentityPasskeyOptions>
{
    public void Configure(IdentityPasskeyOptions options)
    {
        var issuer = identity.Value.Issuer is { } configured && Uri.TryCreate(configured, UriKind.Absolute, out var uri) ? uri : null;
        options.ServerDomain = issuer?.Host;
        options.UserVerificationRequirement = "required";
        options.ResidentKeyRequirement = "required";
        options.ValidateOrigin = context =>
        {
            var expected = issuer is not null ? issuer.GetLeftPart(UriPartial.Authority)
                : $"{context.HttpContext.Request.Scheme}://{context.HttpContext.Request.Host.Value}";
            // The answer's origin is this host's, it wasn't made in a frame on another site, and the request carrying it came from this host's page.
            var origin = context.HttpContext.Request.Headers.Origin.ToString();
            return ValueTask.FromResult(!context.CrossOrigin && string.Equals(context.Origin, expected, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(origin, expected, StringComparison.OrdinalIgnoreCase));
        };
    }
}

/// <summary>
/// The domain core's passkey ceremonies (<see cref="IPasskeyCeremonies"/>, for <c>passkeys.beginRegistration</c> and
/// <c>passkeys.register</c>) on the current request: the same WebAuthn checks as the invitation and recovery pages (the
/// relying party is the issuer's host; the answer's origin and the request's must be this host's).
/// </summary>
internal sealed class HttpPasskeyCeremonies(IHttpContextAccessor accessor, IOptions<AroniaIdentityOptions> identity) : IPasskeyCeremonies
{
    private HttpContext Context =>
        identity.Value.BuiltInUsers
            ? accessor.HttpContext ?? throw Aronia.Problems.Fail.Usage(Aronia.Problems.UsageReason.NotSupported, "Passkeys are registered from a browser, on the host's pages.")
            : throw Aronia.Problems.Fail.Usage(Aronia.Problems.UsageReason.NotSupported, "This host has no built-in users (Aronia:Identity:BuiltInUsers), so nobody registers passkeys here.");

    public Task<(string OptionsJson, string State)> CreationOptionsAsync(IStorageSession session, UserRow user, CancellationToken cancellationToken) =>
        RunAsync(session, context => Passkeys.CreationOptionsAsync(context, user));

    public Task<PasskeyRow> AttestAsync(IStorageSession session, UserRow user, string credentialJson, string state, DateTimeOffset now, CancellationToken cancellationToken) =>
        RunAsync(session, context => Passkeys.AttestAsync(context, user, credentialJson, state, now));

    /// <summary>Runs a ceremony with the request's user store (the one the passkey handler gets too) reading through the operation's session.</summary>
    private async Task<T> RunAsync<T>(IStorageSession session, Func<HttpContext, Task<T>> ceremony)
    {
        var context = Context;
        var store = (AroniaUserStore)context.RequestServices.GetRequiredService<IUserStore<AroniaIdentityUser>>();
        store.Session = session;
        try
        {
            return await ceremony(context).ConfigureAwait(false);
        }
        finally
        {
            store.Session = null;
        }
    }
}
