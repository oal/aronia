using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Aronia.Email;
using Aronia.Events;
using Aronia.Json;
using Aronia.Localization;
using Aronia.Operations.Access;
using Aronia.Operations.Tokens;
using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.Operations.Users;

/// <summary>
/// How built-in users work in this installation (docs/spec/09-security.md#identity): set by <c>AddIdentity()</c> from
/// <c>Aronia:Identity</c>. Without it nobody can accept an invitation, so <c>users.invite</c> is unavailable.
/// </summary>
public sealed class UserOptions
{
    /// <summary>Built-in users (passkeys, optional passwords, invitation and recovery links). Off: an OIDC-only installation.</summary>
    public bool BuiltInUsers { get; set; }

    /// <summary>Passwords besides passkeys (<c>Aronia:Identity:Passwords</c>). Off by default.</summary>
    public bool Passwords { get; set; }

    /// <summary>The identity providers' display names, for the email an OIDC-only installation sends instead of a link.</summary>
    public IReadOnlyList<string> Providers { get; set; } = [];

    /// <summary>
    /// The configured identity providers by name and issuer, with what people see them called (their display name, else
    /// their authority's host): user views name linked providers and provider roles by it (<see cref="ProviderLabel"/>).
    /// </summary>
    public IReadOnlyList<IdentityProviderLabel> ProviderLabels { get; set; } = [];

    /// <summary>
    /// What a provider is called, from its issuer (a linked login) or its name (a <c>provider:{name}</c> role): the
    /// configured provider's display name; an issuer no longer configured by its host; else as it is.
    /// </summary>
    public string ProviderLabel(string issuerOrName)
    {
        var trimmed = issuerOrName.TrimEnd('/');
        if (ProviderLabels.FirstOrDefault(p => p.Issuer == trimmed || p.Name == issuerOrName) is { } known)
        {
            return known.DisplayName;
        }
        return Uri.TryCreate(issuerOrName, UriKind.Absolute, out var uri) && uri.Host.Length > 0 ? uri.Host : issuerOrName;
    }

    public TimeSpan InvitationLifetime { get; set; } = TimeSpan.FromDays(7);

    public TimeSpan RecoveryLifetime { get; set; } = TimeSpan.FromHours(1);

    /// <summary>How long a link handed to the person who made it (<c>delivery: link</c>) works.</summary>
    public TimeSpan HandedLinkLifetime { get; set; } = TimeSpan.FromHours(24);

    /// <summary>How long a session on the host's own pages lasts. Default 12 hours.</summary>
    public TimeSpan SessionLifetime { get; set; } = TimeSpan.FromHours(12);

    /// <summary>Invitations to one address per hour. Default 5.</summary>
    public int InvitationsPerAddress { get; set; } = 5;

    /// <summary>Recovery emails to one address per hour (more are dropped silently). Default 3.</summary>
    public int RecoveriesPerAddress { get; set; } = 3;

    /// <summary>Recovery requests from one IP address per hour. Default 10.</summary>
    public int RecoveriesPerIp { get; set; } = 10;

    /// <summary>
    /// Whether users linked to an identity provider may recover by email (<c>Aronia:Identity:Recovery:AllowLinkedUsers</c>).
    /// Default false: their provider (its multi-factor rules, its offboarding) decides who they are, so a mailbox alone
    /// must not give them a passkey here.
    /// </summary>
    public bool RecoveryAllowsLinkedUsers { get; set; }

    /// <summary>Password sign-in attempts from one IP address per 15 minutes. Default 20.</summary>
    public int PasswordAttemptsPerIp { get; set; } = 20;

    /// <summary>Failed password attempts before a user is locked out. Default 5.</summary>
    public int LockoutAttempts { get; set; } = 5;

    public TimeSpan LockoutDuration { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>The shortest password allowed. Default 12.</summary>
    public int MinPasswordLength { get; set; } = 12;
}

/// <summary>Where the sign-in pages are: the base URL invitation and recovery links point at (the issuer), when known.</summary>
public interface IUserLinks
{
    /// <summary>The host's public base URL (<c>https://cms.example.com</c>), or null when it isn't known here.</summary>
    string? BaseUrl { get; }
}

/// <summary>Hashes and checks passwords (ASP.NET Core Identity's hasher in <c>Aronia.Identity</c>).</summary>
public interface IPasswordHashing
{
    string Hash(string userId, string password);

    PasswordCheck Verify(string userId, string hash, string password);
}

public enum PasswordCheck
{
    Failed,
    Success,

    /// <summary>Right, but hashed with older parameters: hash it again.</summary>
    SuccessRehashNeeded,
}

/// <summary>A sign-in or link the person can't complete, with what to tell them (the sign-in pages show it).</summary>
public sealed class UserAccountException : Exception
{
    public UserAccountException(string reason, HostMessage text)
        : base(text.ToString())
    {
        Reason = reason;
        Text = text;
    }

    /// <summary>
    /// The user an identity provider's trusted email names already signs in another way, and the provider doesn't link by
    /// email (<see cref="ExternalSignIn.LinkByEmail"/>): the person signs in the way they usually do.
    /// </summary>
    public const string SignInElsewhere = "signInElsewhere";

    /// <summary>The invitation's person has signed in since it was sent, so it has done its job: they sign in as they do now.</summary>
    public const string SignedIn = "signedIn";

    /// <summary><c>disabled</c>, <c>notInvited</c>, <c>badLink</c>, <c>locked</c>, <c>badPassword</c>, <c>throttled</c>, <c>unavailable</c>, <c>badPasskey</c>, <c>signInElsewhere</c>, <c>signedIn</c>, <c>conflict</c>.</summary>
    public string Reason { get; }

    /// <summary>The message in the host's text, which the pages show in the person's language (<see cref="MessageIn"/>).</summary>
    public HostMessage Text { get; }

    /// <summary>The message in a language (<see cref="Exception.Message"/> is the English one).</summary>
    public string MessageIn(string? language) => Text.In(language);
}

/// <summary>Someone signed in: the user, and the secret of the session started for the host's own pages.</summary>
public sealed record SignedIn(UserRow User, UserSessionRow Session, string SessionSecret);

/// <summary>A configured identity provider as user views name it: its name, issuer and display name.</summary>
public sealed record IdentityProviderLabel(string Name, string Issuer, string DisplayName);

/// <summary>A sign-in through an identity provider, as its ID token said it.</summary>
public sealed record ExternalSignIn(string Provider, string Issuer, string Subject, string? Email, bool? EmailVerified, string? Name)
{
    /// <summary>Whether an email without <c>email_verified</c> counts as verified (the provider's <c>TrustEmailWithoutVerification</c>).</summary>
    public bool TrustEmailWithoutVerification { get; init; }

    /// <summary>The roles its claims map to, when the provider maps roles (null: it doesn't, so its grants are left alone).</summary>
    public IReadOnlyList<string>? Roles { get; init; }

    /// <summary>Whether a first sign-in creates the user (just-in-time provisioning).</summary>
    public bool Provisioning { get; init; } = true;

    /// <summary>
    /// Whether the trusted email may sign in (and link this provider to) a user who already signs in another way (the
    /// provider's <c>LinkByEmail</c>). False: it finds only a user with no sign-in method yet.
    /// </summary>
    public bool LinkByEmail { get; init; }

    /// <summary>
    /// When the sign-in meets the provider's step-up rule (its <c>amr</c>/<c>acr</c>): the time the person authenticated at
    /// the provider (the ID token's <c>auth_time</c>). The session starts stepped up at that time, and only when it is within
    /// <see cref="UserAccounts.ProviderStepUpMaxAge"/>: a provider's single sign-on session whose second factor was a day
    /// ago is no step-up now. Null: no step-up (the rule isn't met, or the provider gave no <c>auth_time</c>).
    /// </summary>
    public DateTimeOffset? StepUpAt { get; init; }
}

/// <summary>An invitation or recovery link opened in a browser: the flow it started, and whose it is.</summary>
public sealed record UserFlow(UserFlowRow Row, UserLinkRow Link, UserRow User);

/// <summary>A credential an invitation or recovery link registers: a passkey, or a password hash.</summary>
public sealed record NewCredential(PasskeyRow? Passkey, string? PasswordHash);

/// <summary>A session on the host's own pages: whose, and how and when they signed in (the seam a later step-up checks).</summary>
public sealed record SessionInfo(UserRow User, UserSessionRow Session);

/// <summary>
/// The rules of built-in users and sign-in (docs/spec/09-security.md#identity), in the domain core: who an identity
/// provider's sign-in is (linking, just-in-time provisioning, role mapping), invitation and recovery links (hashed,
/// expiring, single use, throttled per address and IP), passkey and password sign-ins (disabled users refused, lockout),
/// and sessions. <c>Aronia.Identity</c> does the cryptography (WebAuthn, password hashing) and the pages, and calls in here.
/// </summary>
public sealed partial class UserAccounts(
    IStorage storage,
    TimeProvider clock,
    AccessOptions access,
    UserOptions options,
    TokenAuthenticator authenticator,
    ILogger<UserAccounts> logger,
    IEmailSender? sender = null,
    IUserLinks? links = null,
    IPasswordHashing? passwords = null,
    Jobs.JobScheduler? jobs = null,
    Hosting.EnvironmentState? environment = null)
{
    /// <summary>The source of roles granted by hand (users.invite, users.setRoles).</summary>
    public const string AssignedSource = "assigned";

    public const string InvitationKind = "invitation";
    public const string RecoveryKind = "recovery";

    /// <summary>Queued email kinds (beside a recovery page request, <see cref="RecoveryRequestKind"/>).</summary>
    public const string RecoveryRequestKind = "recovery";
    public const string InvitationEmailKind = "invitation";
    public const string InvitationProviderEmailKind = "invitationProvider";
    public const string AdminRecoveryEmailKind = "adminRecovery";

    /// <summary>The queued emails an invitation or recovery link replaces.</summary>
    public static readonly IReadOnlyCollection<string> InvitationEmailKinds = [InvitationEmailKind, InvitationProviderEmailKind];

    /// <summary>Every queued account email about a user (the recovery page requests aren't keyed by a user).</summary>
    public static readonly IReadOnlyCollection<string> PendingEmailKinds = [InvitationEmailKind, InvitationProviderEmailKind, AdminRecoveryEmailKind];

    private static readonly TimeSpan FlowLifetime = TimeSpan.FromMinutes(30);

    /// <summary>
    /// How recent an identity provider's authentication (its ID token's <c>auth_time</c>) must be to count as a step-up:
    /// the same five minutes for a sign-in that starts a session and for the step-up page's fresh sign-in (<c>max_age</c>).
    /// </summary>
    public static readonly TimeSpan ProviderStepUpMaxAge = TimeSpan.FromMinutes(5);

    /// <summary>How far ahead of this host's clock a provider's <c>auth_time</c> may be (clock skew).</summary>
    public static readonly TimeSpan ProviderClockSkew = TimeSpan.FromMinutes(1);

    public UserOptions Options => options;

    public bool PasswordsEnabled => options.BuiltInUsers && options.Passwords && passwords is not null;

    /// <summary>Whether invitations and recovery can go out: a sender, and sign-in pages to send people to.</summary>
    public bool CanEmail => sender is not null && links?.BaseUrl is not null;

    public static string ProviderSource(string provider) => "provider:" + provider;

    internal async ValueTask EnsureEmailAsync(IStorageSession session, CancellationToken ct)
    {
        if (environment is not null && !await environment.AllowsOutboundAsync(session, ct).ConfigureAwait(false))
        {
            throw Fail.Unavailable(UnavailableReason.RestoredDatabase,
                $"This database was restored from another environment ({environment.Stored?.Name}, {environment.Stored?.Kind}), so no email goes out here until it is adopted.",
                "Check that nothing in it points at the other environment, then run aronia env adopt.");
        }
        if (sender is null || links is null)
        {
            throw Fail.Unavailable(UnavailableReason.EmailUnavailable,
                sender is null ? "No email sender is configured, so invitations can't be sent." : "This host serves no sign-in pages (AddIdentity()), so nobody could accept an invitation.",
                sender is null ? "Configure Aronia:Email (Smtp:Host and From); the development sender works in development." : "Add AddIdentity() (or AddMcp()) to the host.");
        }
        if (links.BaseUrl is null)
        {
            throw Fail.Unavailable(UnavailableReason.EmailUnavailable, "The host's public URL isn't known, so an invitation link can't be made.",
                "Set Aronia:Identity:Issuer to the host's public base URL.");
        }
    }

    /// <summary>
    /// A link handed to the caller (<c>delivery: link</c>) needs built-in users, the sign-in pages and the host's public
    /// URL, but no email sender; and a person (or the host's own command) to take it: an agent's or a service's token
    /// would leave it in a transcript or a log (docs/spec/09-security.md#identity). Asked of a person, it is confirmed
    /// with the dry run's token first.
    /// </summary>
    internal void EnsureHandedLink(OperationContext ctx, string what)
    {
        if (ctx.Actor.Kind == ActorKind.Service || ctx.Actor.Agent)
        {
            throw Fail.Refused(RefusedReason.PersonRequired,
                $"{what} handed back (delivery=link) is for a person: {(ctx.Actor.Agent ? "an agent's" : "a service's")} token would leave it in a transcript or a log.",
                "Run it yourself, with a token of your own that isn't an agent's (ARONIA_AGENT=0 for the CLI), or send the link by email.");
        }
        if (!options.BuiltInUsers)
        {
            throw Fail.Usage(UsageReason.NotSupported, "Built-in users are off (Aronia:Identity:BuiltInUsers), so there is no link to hand out: people sign in through the identity provider.",
                "Invite them by email, or grant them roles in the identity provider.");
        }
        if (links is null)
        {
            throw Fail.Usage(UsageReason.NotSupported, "This host serves no sign-in pages (AddIdentity()), so nobody could open the link.", "Add AddIdentity() (or AddMcp()) to the host.");
        }
        if (links.BaseUrl is null)
        {
            throw Fail.Usage(UsageReason.NotSupported, "The host's public URL isn't known, so a link can't be made.", "Set Aronia:Identity:Issuer to the host's public base URL.");
        }
    }

    internal async ValueTask ThrottleInvitationAsync(IIdentityStore store, string email, DateTimeOffset now, CancellationToken ct)
    {
        if (await store.HitThrottleAsync("invite:" + email, now, TimeSpan.FromHours(1), ct).ConfigureAwait(false) > options.InvitationsPerAddress)
        {
            throw Fail.RateLimited(RateLimitedReason.TooManyEmails, $"'{email}' was invited {options.InvitationsPerAddress} times in the last hour.", "Wait an hour, or check the address.");
        }
    }

    /// <summary>
    /// Makes an invitation's link (built-in users) and queues its email after this operation commits, or,
    /// <paramref name="handed"/>, makes the link and returns it instead (null on a dry run: it is shown once, by the real
    /// call); returns until when the link works.
    /// </summary>
    internal async ValueTask<(DateTimeOffset? Expires, string? Link)> SendInvitationAsync(OperationContext ctx, UserRow user, bool handed, CancellationToken ct)
    {
        if (handed)
        {
            await ctx.Session.Identity.DeletePendingEmailsAsync(user.Id, InvitationEmailKinds, ct).ConfigureAwait(false);
            var url = await InsertLinkAsync(ctx, user, InvitationKind, options.HandedLinkLifetime, ct).ConfigureAwait(false);
            return (ctx.Now + options.HandedLinkLifetime, ctx.DryRun ? null : url);
        }
        var baseUrl = links!.BaseUrl!.TrimEnd('/');
        var language = user.Language;
        DateTimeOffset? expires = options.BuiltInUsers ? ctx.Now + options.InvitationLifetime : null;
        // A new invitation replaces the old link and any queued invitation email, so an old email can't make another link.
        await ctx.Session.Identity.DeleteUnusedLinksAsync(user.Id, InvitationKind, ct).ConfigureAwait(false);
        await ctx.Session.Identity.DeletePendingEmailsAsync(user.Id, InvitationEmailKinds, ct).ConfigureAwait(false);
        await QueueEmailAsync(ctx, new RecoveryRequestRow(Guid.CreateVersion7(ctx.Now), user.Email ?? user.Id, baseUrl, ctx.Now)
        {
            Kind = options.BuiltInUsers ? InvitationEmailKind : InvitationProviderEmailKind,
            UserId = user.Id,
            Name = user.Name,
            Language = language,
            ExpiresAt = expires,
            ActorName = ctx.Actor.Name ?? ctx.Actor.Id,
            CreatedBy = ctx.Actor.ToRef(),
            LocalDeveloper = await LocalDeveloperCredentials.ActsAsAsync(ctx, ct).ConfigureAwait(false),
        }, ct).ConfigureAwait(false);
        return (expires, null);
    }

    /// <summary>
    /// <c>users.recover</c>: makes a recovery link an administrator made and queues its email after this operation
    /// commits (valid for <see cref="UserOptions.RecoveryLifetime"/>), or, <paramref name="handed"/>, makes the link and
    /// returns it (valid for <see cref="UserOptions.HandedLinkLifetime"/>; null on a dry run). Replaces the user's unused
    /// recovery links and any pending invitation.
    /// </summary>
    internal async ValueTask<(DateTimeOffset Expires, string? Link)> SendRecoveryAsync(OperationContext ctx, UserRow user, bool handed, CancellationToken ct)
    {
        var lifetime = handed ? options.HandedLinkLifetime : options.RecoveryLifetime;
        // An invited user's pending invitation goes: the recovery link replaces it, and an earlier queued recovery email too.
        await ctx.Session.Identity.DeleteUnusedLinksAsync(user.Id, InvitationKind, ct).ConfigureAwait(false);
        await ctx.Session.Identity.DeletePendingEmailsAsync(user.Id, [.. InvitationEmailKinds, AdminRecoveryEmailKind], ct).ConfigureAwait(false);
        var expires = ctx.Now + lifetime;
        if (handed)
        {
            var url = await InsertLinkAsync(ctx, user, RecoveryKind, lifetime, ct).ConfigureAwait(false);
            return (expires, ctx.DryRun ? null : url);
        }
        await ctx.Session.Identity.DeleteUnusedLinksAsync(user.Id, RecoveryKind, ct).ConfigureAwait(false);
        await QueueEmailAsync(ctx, new RecoveryRequestRow(Guid.CreateVersion7(ctx.Now), user.Email ?? user.Id, links!.BaseUrl!.TrimEnd('/'), ctx.Now)
        {
            Kind = AdminRecoveryEmailKind,
            UserId = user.Id,
            Name = user.Name,
            Language = user.Language,
            ExpiresAt = expires,
            ActorName = ctx.Actor.Name ?? ctx.Actor.Id,
            CreatedBy = ctx.Actor.ToRef(),
            LocalDeveloper = await LocalDeveloperCredentials.ActsAsAsync(ctx, ct).ConfigureAwait(false),
        }, ct).ConfigureAwait(false);
        return (expires, null);
    }

    /// <summary>Records a queued account email in the operation's transaction and asks the worker to send it after commit.</summary>
    private async ValueTask QueueEmailAsync(OperationContext ctx, RecoveryRequestRow row, CancellationToken ct)
    {
        if (jobs is null || jobs.Find(RecoveryEmailJob.Name) is null || !jobs.Options.Enabled)
        {
            throw Fail.Unavailable(UnavailableReason.EmailUnavailable, "This host doesn't run jobs, so it can't send email outside a transaction.",
                "Run the host with the worker role and jobs enabled (Aronia:Jobs:Enabled).");
        }
        await ctx.Session.Identity.InsertRecoveryRequestAsync(row, ct).ConfigureAwait(false);
        await jobs.QueueForRequestAsync(ctx.Session, RecoveryEmailJob.Name, ct).ConfigureAwait(false);
        ctx.OnCommitted(jobs.Wake);
    }

    /// <summary>Whether a user may get a recovery link (no identity provider linked to them, unless allowed).</summary>
    internal ValueTask<bool> MayRecoverAsync(OperationContext ctx, string userId, CancellationToken ct) => MayRecoverAsync(ctx.Session.Identity, userId, ct);

    /// <summary>Replaces the user's unused links of a kind with a new one made by the actor; returns its URL.</summary>
    private async ValueTask<string> InsertLinkAsync(OperationContext ctx, UserRow user, string kind, TimeSpan lifetime, CancellationToken ct)
    {
        await ctx.Session.Identity.DeleteUnusedLinksAsync(user.Id, kind, ct).ConfigureAwait(false);
        var secret = Secret();
        await ctx.Session.Identity.InsertLinkAsync(new UserLinkRow(Hash(secret), kind, user.Id, user.Email ?? user.Id, ctx.Now, ctx.Now + lifetime, null, ctx.Actor.ToRef())
        {
            LocalDeveloper = await LocalDeveloperCredentials.ActsAsAsync(ctx, ct).ConfigureAwait(false),
        }, ct).ConfigureAwait(false);
        return $"{links!.BaseUrl!.TrimEnd('/')}/auth/{(kind == RecoveryKind ? "recovery" : "invitation")}?token={secret}";
    }

    /// <summary>
    /// Someone asked for a recovery link (an unauthenticated form): throttled per IP (refused with a message) and per
    /// address (dropped silently), then queued for the <see cref="RecoveryEmailJob"/>. The request does the same work
    /// whatever the address is (it never looks the address up, and sends nothing itself), so neither its answer nor its
    /// timing says whether the address is a user's; the job decides, outside the request, whether a link goes out.
    /// </summary>
    public async Task RequestRecoveryAsync(string email, string? ip, CancellationToken ct)
    {
        if (!options.BuiltInUsers || sender is null || links?.BaseUrl is not { } baseUrl || jobs?.Find(RecoveryEmailJob.Name) is null)
        {
            throw new UserAccountException("unavailable", new HostMessage("Account.RecoveryUnavailable"));
        }
        var now = clock.GetUtcNow();
        var address = UserEmails.Normalize(email) ?? throw new UserAccountException("badInput", new HostMessage("Account.NotAnEmail"));
        await using var session = await storage.BeginAsync(ct).ConfigureAwait(false);
        var store = session.Identity;
        if (ip is not null && await store.HitThrottleAsync("recover-ip:" + Aronia.RateLimits.ClientNetwork.Of(ip), now, TimeSpan.FromHours(1), ct).ConfigureAwait(false) > options.RecoveriesPerIp)
        {
            await session.CommitAsync(ct).ConfigureAwait(false);
            throw new UserAccountException("throttled", new HostMessage("Account.RecoveryThrottled"));
        }
        if (await store.HitThrottleAsync("recover:" + address, now, TimeSpan.FromHours(1), ct).ConfigureAwait(false) <= options.RecoveriesPerAddress)
        {
            await store.InsertRecoveryRequestAsync(new RecoveryRequestRow(Guid.CreateVersion7(now), address, baseUrl.TrimEnd('/'), now), ct).ConfigureAwait(false);
            await jobs.QueueForRequestAsync(session, RecoveryEmailJob.Name, ct).ConfigureAwait(false);
        }
        await session.CommitAsync(ct).ConfigureAwait(false);
        jobs.Wake();
    }

    /// <summary>
    /// Handles the queued account emails (the <see cref="RecoveryEmailJob"/>): recovery requests from <c>/auth/recover</c>,
    /// invitations and administrator recovery links. Each email's link is made (if it has one) and committed in a short
    /// transaction first, then the email is sent outside any transaction; a send that fails is logged and counted.
    /// </summary>
    public async Task<(int Sent, int Skipped, int Failed)> SendQueuedEmailsAsync(CancellationToken ct)
    {
        int sent = 0, skipped = 0, failed = 0;
        while (!ct.IsCancellationRequested)
        {
            var now = clock.GetUtcNow();
            EmailMessage? message = null;
            string? recipient = null;
            await using (var session = await storage.BeginAsync(ct).ConfigureAwait(false))
            {
                var store = session.Identity;
                if (await store.PeekRecoveryRequestAsync(ct).ConfigureAwait(false) is not { } candidate)
                {
                    break;
                }
                var skip = (candidate.LocalDeveloper && !access.LocalDeveloperAllowed) || (candidate.ExpiresAt is { } due && due <= now);
                UserRow? user = null;
                if (!skip)
                {
                    // Lock the user's row first: an operation that changes a user locks their row before deleting the user's
                    // queued emails, so claiming the queued row before locking the user would invert that order (ADR 0022).
                    switch (candidate.Kind)
                    {
                        case InvitationEmailKind or InvitationProviderEmailKind or AdminRecoveryEmailKind:
                            user = candidate.UserId is { } id ? await store.LockUserAsync(id, ct).ConfigureAwait(false) : null;
                            break;
                        default:
                            var address = candidate.Email;
                            user = candidate.RequestedAt + options.RecoveryLifetime <= now ? null : await store.LockUserAsync(address, ct).ConfigureAwait(false);
                            if (user is null && candidate.RequestedAt + options.RecoveryLifetime > now && access.RolesOf(address).Count > 0)
                            {
                                user = new UserRow(address, address, null, now, null) { InvitedAt = now };
                                await store.InsertUserAsync(user, ct).ConfigureAwait(false);
                            }
                            break;
                    }
                }
                var request = await store.ClaimRecoveryRequestAsync(candidate.Id, ct).ConfigureAwait(false);
                if (request is null)
                {
                    // Another worker claimed it between the peek and the claim.
                    await session.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                    continue;
                }
                if (skip)
                {
                    await session.CommitAsync(ct).ConfigureAwait(false);
                    skipped++;
                    continue;
                }
                var baseUrl = request.BaseUrl.TrimEnd('/');
                var host = HostOf(baseUrl);
                switch (request.Kind)
                {
                    case InvitationEmailKind or InvitationProviderEmailKind:
                    {
                        if (user is null || user.DisabledAt is not null || user.LastSignInAt is not null)
                        {
                            break;
                        }
                        var language = request.Language ?? user.Language;
                        var inviter = request.ActorName ?? request.CreatedBy?.Id ?? "";
                        if (request.Kind == InvitationEmailKind)
                        {
                            if (request.ExpiresAt is not { } expires)
                            {
                                break;
                            }
                            await store.DeleteUnusedLinksAsync(user.Id, InvitationKind, ct).ConfigureAwait(false);
                            var secret = Secret();
                            await store.InsertLinkAsync(new UserLinkRow(Hash(secret), InvitationKind, user.Id, request.Email, now, expires, null, request.CreatedBy)
                            {
                                LocalDeveloper = request.LocalDeveloper,
                            }, ct).ConfigureAwait(false);
                            message = EmailTo(request.Email, HeaderName(request.Name ?? user.Name), HostText.Format("Email.Invitation.Subject", language, host),
                                HostText.Format("Email.Invitation.Body", language, inviter, host, $"{baseUrl}/auth/invitation?token={secret}", HostText.DateTime(expires, language)), language);
                        }
                        else
                        {
                            var providers = options.Providers.Count == 0 ? HostText.Get("Email.InvitationProvider.Default", language) : HostText.Or(options.Providers, language);
                            message = EmailTo(request.Email, HeaderName(request.Name ?? user.Name), HostText.Format("Email.Invitation.Subject", language, host),
                                HostText.Format("Email.InvitationProvider.Body", language, inviter, host, baseUrl, providers, user.Email ?? user.Id), language);
                        }
                        recipient = user.Id;
                        break;
                    }
                    case AdminRecoveryEmailKind:
                    {
                        // Sent though they signed in since it was asked for: a sign-in doesn't end an administrator's link.
                        if (user is null || user.DisabledAt is not null || request.ExpiresAt is not { } expires || !await MayRecoverAsync(store, user.Id, ct).ConfigureAwait(false))
                        {
                            break;
                        }
                        await store.DeleteUnusedLinksAsync(user.Id, RecoveryKind, ct).ConfigureAwait(false);
                        var secret = Secret();
                        await store.InsertLinkAsync(new UserLinkRow(Hash(secret), RecoveryKind, user.Id, request.Email, now, expires, null, request.CreatedBy)
                        {
                            LocalDeveloper = request.LocalDeveloper,
                        }, ct).ConfigureAwait(false);
                        var language = request.Language ?? user.Language;
                        var admin = request.ActorName ?? request.CreatedBy?.Id ?? "";
                        message = EmailTo(request.Email, HeaderName(request.Name ?? user.Name), HostText.Format("Email.Recovery.Subject", language, host),
                            HostText.Format("Email.RecoveryByAdmin.Body", language, admin, host, user.Email ?? user.Id, $"{baseUrl}/auth/recovery?token={secret}", HostText.DateTime(expires, language)), language);
                        recipient = user.Id;
                        break;
                    }
                    default:
                    {
                        if (user is { DisabledAt: null } && sender is not null && await MayRecoverAsync(store, user.Id, ct).ConfigureAwait(false))
                        {
                            // Anyone can ask for one: it replaces those asked for before, never an administrator's.
                            await store.DeleteUnusedLinksAsync(user.Id, RecoveryKind, ct, askedForOnly: true).ConfigureAwait(false);
                            var secret = Secret();
                            var expires = now + options.RecoveryLifetime;
                            await store.InsertLinkAsync(new UserLinkRow(Hash(secret), RecoveryKind, user.Id, request.Email, now, expires, null, null), ct).ConfigureAwait(false);
                            recipient = user.Id;
                            // In the person's language (their preference, else English): the request doesn't say who asked.
                            message = new EmailMessage(request.Email, HostText.Format("Email.Recovery.Subject", user.Language, HostOf(baseUrl)),
                                HostText.Format("Email.Recovery.Body", user.Language, HostOf(baseUrl), request.Email, $"{baseUrl}/auth/recovery?token={secret}", HostText.DateTime(expires, user.Language)))
                            {
                                ToName = HeaderName(user.Name),
                                Language = HostText.Culture(user.Language).Name,
                            };
                        }
                        break;
                    }
                }
                await session.CommitAsync(ct).ConfigureAwait(false);
            }
            if (message is null)
            {
                skipped++;
                continue;
            }
            try
            {
                await sender!.SendAsync(message, ct).ConfigureAwait(false);
                sent++;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                failed++;
                Log.EmailFailed(logger, recipient ?? message.To, e);
            }
        }
        return (sent, skipped, failed);
    }

    /// <summary>Whether a user may get a passkey outside an invitation (recovery): not when an identity provider is linked to them, unless allowed.</summary>
    private async ValueTask<bool> MayRecoverAsync(IIdentityStore store, string userId, CancellationToken ct) =>
        options.RecoveryAllowsLinkedUsers || (await store.GetLoginsAsync(userId, ct).ConfigureAwait(false)).Count == 0;

    /// <summary>Opens an invitation or recovery link in a browser: a flow bound to it (by a cookie's secret) with a CSRF value.</summary>
    public async Task<(UserFlow Flow, string Binding)> BeginFlowAsync(string? secret, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        await using var session = await storage.BeginAsync(ct).ConfigureAwait(false);
        var (link, user) = await OpenLinkAsync(session.Identity, secret, now, ct).ConfigureAwait(false);
        var binding = Secret();
        var row = new UserFlowRow(Guid.CreateVersion7(now), link.Kind, Hash(binding), link.TokenHash, Secret(), null, now, Min(now + FlowLifetime, link.ExpiresAt));
        await session.Identity.InsertFlowAsync(row, ct).ConfigureAwait(false);
        await session.CommitAsync(ct).ConfigureAwait(false);
        return (new UserFlow(row, link, user), binding);
    }

    private async Task<(UserLinkRow Link, UserRow User)> OpenLinkAsync(IIdentityStore store, string? secret, DateTimeOffset now, CancellationToken ct)
    {
        if (!options.BuiltInUsers)
        {
            throw new UserAccountException("unavailable", new HostMessage("Account.ProviderOnly"));
        }
        var link = secret is { Length: > 20 and < 200 } ? await store.FindLinkAsync(Hash(secret), ct).ConfigureAwait(false) : null;
        if (link is null || link.UsedAt is not null || link.ExpiresAt <= now)
        {
            throw new UserAccountException("badLink", new HostMessage(link is null ? "Account.LinkInvalid" : link.UsedAt is not null ? "Account.LinkUsed" : "Account.LinkExpired"));
        }
        var user = await store.GetUserAsync(link.UserId, ct).ConfigureAwait(false);
        if (user is null || user.DisabledAt is not null)
        {
            throw new UserAccountException("disabled", new HostMessage("Account.Disabled"));
        }
        await EnsureStillMeantAsync(store, link, user, ct).ConfigureAwait(false);
        EnsureNotLocalDeveloperInvitation(link);
        return (link, user);
    }

    /// <summary>
    /// An invitation (or, since <c>users.recover</c>, a recovery link) the local developer (or a credential made through
    /// it) made is accepted on a development host only: on a restored development database elsewhere it would let someone
    /// in on the local developer's word (docs/spec/09-security.md#identity). An administrator here invites them again.
    /// </summary>
    private void EnsureNotLocalDeveloperInvitation(UserLinkRow link)
    {
        if (link.LocalDeveloper && !access.LocalDeveloperAllowed)
        {
            throw new UserAccountException("badLink", new HostMessage(link.Kind == InvitationKind ? "Account.LocalDeveloperInvitation" : "Account.LocalDeveloperRecovery"));
        }
    }

    /// <summary>The flow a browser is in: it holds the binding, the flow and its link are still good.</summary>
    public async Task<UserFlow> GetFlowAsync(Guid id, string? binding, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        await using var session = await storage.BeginReadAsync(ct).ConfigureAwait(false);
        return await GetFlowAsync(session.Identity, id, binding, now, ct).ConfigureAwait(false);
    }

    private async Task<UserFlow> GetFlowAsync(IIdentityStore store, Guid id, string? binding, DateTimeOffset now, CancellationToken ct)
    {
        var row = await store.GetFlowAsync(id, ct).ConfigureAwait(false);
        if (row is null || row.ExpiresAt <= now || binding is null || !CryptographicOperations.FixedTimeEquals(row.BindingHash, Hash(binding)))
        {
            throw new UserAccountException("badLink", new HostMessage("Account.FlowGone"));
        }
        var link = await store.FindLinkAsync(row.LinkHash, ct).ConfigureAwait(false);
        if (link is null || link.UsedAt is not null || link.ExpiresAt <= now)
        {
            throw new UserAccountException("badLink", new HostMessage("Account.LinkUsedOrExpired"));
        }
        var user = await store.GetUserAsync(link.UserId, ct).ConfigureAwait(false);
        if (user is null || user.DisabledAt is not null)
        {
            throw new UserAccountException("disabled", new HostMessage("Account.Disabled"));
        }
        await EnsureStillMeantAsync(store, link, user, ct).ConfigureAwait(false);
        EnsureNotLocalDeveloperInvitation(link);
        return new UserFlow(row, link, user);
    }

    /// <summary>
    /// A link stops working when what it was sent for has changed: an invitation once its person has signed in, whichever
    /// way they did (it lets in someone who has no way in yet; later it would add one beside theirs), and a recovery link the
    /// person asked for themselves once they have signed in since (they found their way in). One an administrator made stays: it replaces
    /// the person's ways in, whoever may be using them. Any recovery link stops when the user was linked to an identity provider since (unless that is allowed).
    /// </summary>
    private async ValueTask EnsureStillMeantAsync(IIdentityStore store, UserLinkRow link, UserRow user, CancellationToken ct)
    {
        if (link.Kind == InvitationKind && user.LastSignInAt is not null)
        {
            throw new UserAccountException(UserAccountException.SignedIn, new HostMessage("Account.InvitationDone"));
        }
        if (link is { Kind: RecoveryKind, CreatedBy: null } && user.LastSignInAt > link.CreatedAt)
        {
            throw new UserAccountException(UserAccountException.SignedIn, new HostMessage("Account.RecoveryDone"));
        }
        if (link.Kind == RecoveryKind && !await MayRecoverAsync(store, user.Id, ct).ConfigureAwait(false))
        {
            throw new UserAccountException("disabled", new HostMessage("Account.RecoverAtProvider"));
        }
    }

    /// <summary>Ends a user's unused invitation and recovery links and the queued emails that would make one. The user's row is locked first.</summary>
    internal static async ValueTask EndLinksAsync(IIdentityStore store, string userId, CancellationToken ct)
    {
        await store.DeleteUnusedLinksAsync(userId, InvitationKind, ct).ConfigureAwait(false);
        await store.DeleteUnusedLinksAsync(userId, RecoveryKind, ct).ConfigureAwait(false);
        await store.DeletePendingEmailsAsync(userId, PendingEmailKinds, ct).ConfigureAwait(false);
    }

    /// <summary>Keeps a flow's passkey ceremony state (between the creation options and the browser's answer).</summary>
    public async Task SetFlowCeremonyAsync(Guid id, string? ceremony, CancellationToken ct)
    {
        await using var session = await storage.BeginAsync(ct).ConfigureAwait(false);
        await session.Identity.SetFlowCeremonyAsync(id, ceremony, ct).ConfigureAwait(false);
        await session.CommitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Takes a flow's passkey ceremony state, once (a second answer to the same options finds none).</summary>
    public async Task<string?> TakeFlowCeremonyAsync(Guid id, CancellationToken ct)
    {
        await using var session = await storage.BeginAsync(ct).ConfigureAwait(false);
        var ceremony = await session.Identity.TakeFlowCeremonyAsync(id, ct).ConfigureAwait(false);
        await session.CommitAsync(ct).ConfigureAwait(false);
        return ceremony;
    }

    /// <summary>Keeps a session's step-up passkey ceremony state (between the options and the browser's answer).</summary>
    public async Task SetSessionCeremonyAsync(Guid sessionId, string? ceremony, CancellationToken ct)
    {
        await using var session = await storage.BeginAsync(ct).ConfigureAwait(false);
        await session.Identity.SetSessionCeremonyAsync(sessionId, ceremony, ct).ConfigureAwait(false);
        await session.CommitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Takes a session's step-up passkey ceremony state, once.</summary>
    public async Task<string?> TakeSessionCeremonyAsync(Guid sessionId, CancellationToken ct)
    {
        await using var session = await storage.BeginAsync(ct).ConfigureAwait(false);
        var ceremony = await session.Identity.TakeSessionCeremonyAsync(sessionId, ct).ConfigureAwait(false);
        await session.CommitAsync(ct).ConfigureAwait(false);
        return ceremony;
    }

    /// <summary>How a user signs in: passkeys, a password, the identity providers (issuers) linked to them.</summary>
    public async Task<UserSignInMethods> SignInMethodsAsync(string userId, CancellationToken ct)
    {
        await using var session = await storage.BeginReadAsync(ct).ConfigureAwait(false);
        return await session.Identity.GetSignInMethodsAsync(userId, ct).ConfigureAwait(false);
    }

    /// <summary>The user an identity provider's subject is linked to, or null.</summary>
    public async Task<string?> LinkedUserAsync(string issuer, string subject, CancellationToken ct)
    {
        await using var session = await storage.BeginReadAsync(ct).ConfigureAwait(false);
        return await session.Identity.FindLoginAsync(issuer, subject, ct).ConfigureAwait(false);
    }

    /// <summary>A live session by its id (not revoked or expired), or null.</summary>
    public async Task<UserSessionRow?> SessionByIdAsync(Guid sessionId, CancellationToken ct)
    {
        await using var session = await storage.BeginReadAsync(ct).ConfigureAwait(false);
        return await session.Identity.GetSessionAsync(sessionId, ct).ConfigureAwait(false) is { RevokedAt: null } row && row.ExpiresAt > clock.GetUtcNow() ? row : null;
    }

    /// <summary>The password rules (where passwords are allowed), or null when the password is fine.</summary>
    public HostMessage? PasswordProblem(string? password) =>
        !PasswordsEnabled ? new HostMessage("Account.NoPasswordsRegister")
        : password is null || password.Length < options.MinPasswordLength ? new HostMessage("Account.PasswordTooShort", options.MinPasswordLength)
        : password.Length > 256 ? new HostMessage("Account.PasswordTooLong") : null;

    public string HashPassword(string userId, string password) => passwords?.Hash(userId, password) ?? throw new UserAccountException("unavailable", new HostMessage("Account.NoPasswords"));

    /// <summary>
    /// Completes an invitation or recovery: the link is used (once), the credential stored, the user signed in (a session
    /// started). An invitation's user becomes active (<c>user.joined</c>). A recovery adds the credential and, only when
    /// the person asks (<paramref name="revokeOthers"/>), removes their other passkeys and password and revokes their
    /// tokens, connections and other sessions (<c>user.recovered</c>); a notice goes to the address either way.
    /// </summary>
    public async Task<SignedIn> CompleteFlowAsync(Guid id, string? binding, NewCredential credential, bool revokeOthers, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(credential);
        var now = clock.GetUtcNow();
        await using var session = await storage.BeginAsync(ct).ConfigureAwait(false);
        var store = session.Identity;
        var flow = await GetFlowAsync(store, id, binding, now, ct).ConfigureAwait(false);
        var recovery = flow.Link.Kind == RecoveryKind;
        // A recovery link someone else made (an administrator's users.recover, the host's recovery-link command) never adds
        // a passkey quietly beside the person's own: it replaces them, so a link taken by someone other than its person
        // can't impersonate them unnoticed (docs/spec/09-security.md#identity).
        revokeOthers |= recovery && flow.Link.CreatedBy is not null;
        if (recovery && revokeOthers)
        {
            // As disabling them does: what their sessions and tokens are writing (a passkey, say) finishes first and is
            // replaced with the rest, and what comes after finds them ended.
            await store.LockUserAccessAsync(flow.User.Id, exclusive: true, ct).ConfigureAwait(false);
        }
        // The user before their link, as whoever replaces or ends a user's links locks them (ADR 0022).
        var user = await store.LockUserAsync(flow.User.Id, ct).ConfigureAwait(false);
        if (user is null || user.DisabledAt is not null)
        {
            throw new UserAccountException("disabled", new HostMessage("Account.Disabled"));
        }
        // Checked again under the user's lock: a sign-in since the flow was read ends either, a provider linked since a recovery.
        await EnsureStillMeantAsync(store, flow.Link, user, ct).ConfigureAwait(false);
        if (!await store.ClaimLinkAsync(flow.Link.TokenHash, now, ct).ConfigureAwait(false))
        {
            throw new UserAccountException("badLink", new HostMessage("Account.LinkUsed"));
        }
        // The person has their way in: no recovery link they asked for before adds another. (Signing in ends their invitation.)
        // An administrator's ends only by being used itself, as at any sign-in.
        var replaces = recovery && flow.Link.CreatedBy is not null;
        await store.DeleteUnusedLinksAsync(user.Id, RecoveryKind, ct, askedForOnly: !replaces).ConfigureAwait(false);
        await store.DeletePendingEmailsAsync(user.Id, replaces ? PendingEmailKinds : InvitationEmailKinds, ct).ConfigureAwait(false);
        var method = credential.Passkey is not null ? "passkey" : "password";
        if (credential.Passkey is { } passkey)
        {
            await store.InsertPasskeyAsync(passkey with { UserId = user.Id }, ct).ConfigureAwait(false);
        }
        else if (credential.PasswordHash is { } hash)
        {
            await store.PutSecretAsync(new UserSecretRow(user.Id, hash, 0, null, now), ct).ConfigureAwait(false);
        }
        else
        {
            throw new ArgumentException("A passkey or a password hash.", nameof(credential));
        }
        RevokedAccess? revoked = null;
        if (recovery && revokeOthers)
        {
            await store.DeletePasskeysAsync(user.Id, credential.Passkey?.CredentialId ?? [], ct).ConfigureAwait(false);
            if (credential.Passkey is not null)
            {
                await store.PutSecretAsync(new UserSecretRow(user.Id, null, 0, null, now), ct).ConfigureAwait(false);
            }
            revoked = await store.RevokeUserAccessAsync(user.Id, now, keepSession: null, ct).ConfigureAwait(false);
            await Changesets.ChangesetReviews.VoidRevokedAsync(session, Actor.System, now, ct, moveState: false).ConfigureAwait(false);
            foreach (var authorization in revoked.Authorizations)
            {
                await AppendAsync(session, EventTypes.AuthorizationRevoked, user.Id, AuthorizationPayload.From(authorization), AroniaJson.Context.AuthorizationPayload, now, ct)
                    .ConfigureAwait(false);
            }
        }
        user = await store.RecordSignInAsync(user.Id, null, null, now, ct).ConfigureAwait(false);
        var signedIn = await StartSessionAsync(store, user, method, now, ct, passkey: credential.Passkey?.CredentialId).ConfigureAwait(false);
        await store.DeleteFlowAsync(id, ct).ConfigureAwait(false);
        await AppendAsync(session, recovery ? EventTypes.UserRecovered : EventTypes.UserJoined, user.Id,
            new UserSignedUpPayload(user.Id, method) { RevokedOthers = recovery ? revokeOthers : null }, AroniaJson.Context.UserSignedUpPayload, now, ct).ConfigureAwait(false);
        var sends = environment is null || await environment.AllowsOutboundAsync(session, ct).ConfigureAwait(false);
        await session.CommitAsync(ct).ConfigureAwait(false);
        foreach (var hash in revoked?.TokenHashes ?? [])
        {
            authenticator.Forget(hash);
        }
        authenticator.ForgetUser(user.Id);
        if (recovery && sender is not null && links?.BaseUrl is { } baseUrl && sends)
        {
            try
            {
                var language = user.Language;
                var text = HostText.Format(method == "passkey" ? "Email.SignInChanged.Passkey" : "Email.SignInChanged.Password", language, user.Id, HostOf(baseUrl), HostText.DateTime(now, language)) +
                    "\n" + HostText.Get(revokeOthers ? "Email.SignInChanged.Revoked" : "Email.SignInChanged.Kept", language) +
                    "\n\n" + HostText.Get("Email.SignInChanged.NotYou", language);
                await sender.SendAsync(new EmailMessage(flow.Link.Email, HostText.Format("Email.SignInChanged.Subject", language, HostOf(baseUrl)), text)
                {
                    ToName = HeaderName(user.Name),
                    Language = HostText.Culture(language).Name,
                }, ct).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                Log.NoticeFailed(logger, user.Id, e);
            }
        }
        return signedIn;
    }

    /// <summary>A passkey sign-in verified by WebAuthn: the user (refused when disabled), the passkey's use recorded, a session started.</summary>
    public async Task<SignedIn> PasskeySignedInAsync(string userId, byte[] credentialId, long signCount, bool backedUp, CancellationToken ct)
    {
        if (!options.BuiltInUsers)
        {
            throw new UserAccountException("unavailable", new HostMessage("Passkey.NotUsed"));
        }
        var now = clock.GetUtcNow();
        await using var session = await storage.BeginAsync(ct).ConfigureAwait(false);
        var store = session.Identity;
        var user = await store.LockUserAsync(userId, ct).ConfigureAwait(false);
        var passkey = await store.FindPasskeyAsync(credentialId, ct).ConfigureAwait(false);
        if (user is null || passkey is null || passkey.UserId != userId)
        {
            throw new UserAccountException("badPasskey", new HostMessage("Account.PasskeyUnknown"));
        }
        if (user.DisabledAt is not null)
        {
            throw new UserAccountException("disabled", new HostMessage("Account.Disabled"));
        }
        await store.UpdatePasskeyUseAsync(credentialId, signCount, backedUp, now, ct).ConfigureAwait(false);
        user = await store.RecordSignInAsync(user.Id, null, null, now, ct).ConfigureAwait(false);
        var signedIn = await StartSessionAsync(store, user, "passkey", now, ct, passkey: credentialId).ConfigureAwait(false);
        await session.CommitAsync(ct).ConfigureAwait(false);
        return signedIn;
    }

    /// <summary>
    /// A password sign-in (where passwords are allowed): throttled per IP, locked out after
    /// <see cref="UserOptions.LockoutAttempts"/> failures for <see cref="UserOptions.LockoutDuration"/>; an unknown
    /// address and a locked-out one cost the same hashing work as any other, and get a wrong password's answer.
    /// </summary>
    public async Task<SignedIn> PasswordSignInAsync(string email, string password, string? ip, CancellationToken ct)
    {
        if (!PasswordsEnabled)
        {
            throw new UserAccountException("unavailable", new HostMessage("Account.NoPasswords"));
        }
        var now = clock.GetUtcNow();
        var address = UserEmails.Normalize(email);
        if (ip is not null)
        {
            // Counted and committed first: attempts from one network wait for each other to be counted, not for the hashing.
            int attempts;
            await using (var counting = await storage.BeginAsync(ct).ConfigureAwait(false))
            {
                attempts = await counting.Identity.HitThrottleAsync("password-ip:" + Aronia.RateLimits.ClientNetwork.Of(ip), now, TimeSpan.FromMinutes(15), ct).ConfigureAwait(false);
                await counting.CommitAsync(ct).ConfigureAwait(false);
            }
            if (attempts > options.PasswordAttemptsPerIp)
            {
                throw new UserAccountException("throttled", new HostMessage("Account.PasswordThrottled"));
            }
        }
        // Hashed before the user is locked, so attempts at one address don't wait for each other's hashing; what the password
        // is worth is decided under the lock below, by the attempts counted until then. An address without a password costs the
        // same work, so the answer's timing doesn't tell whether it is a user.
        string? hash = null;
        if (address is not null)
        {
            await using var reading = await storage.BeginReadAsync(ct).ConfigureAwait(false);
            hash = (await reading.Identity.GetSecretAsync(address, ct).ConfigureAwait(false))?.PasswordHash;
        }
        var check = passwords!.Verify(hash is null ? "nobody" : address!, hash ?? DummyHash.Value, password);
        await using var session = await storage.BeginAsync(ct).ConfigureAwait(false);
        var store = session.Identity;
        var user = address is null ? null : await store.LockUserAsync(address, ct).ConfigureAwait(false);
        var secret = user is null ? null : await store.GetSecretAsync(user.Id, ct).ConfigureAwait(false);
        if (user is null || secret?.PasswordHash is null)
        {
            await session.CommitAsync(ct).ConfigureAwait(false);
            throw new UserAccountException("badPassword", new HostMessage("Account.BadPassword"));
        }
        if (secret.PasswordHash != hash)
        {
            // Changed meanwhile: only the one that counts now is checked.
            check = passwords.Verify(user.Id, secret.PasswordHash, password);
        }
        if (secret.LockedUntil is { } locked && locked > now)
        {
            // Checked all the same and answered as a wrong one, right or not: the answer, which mentions the lockout to
            // everyone, tells neither that the address is a user nor that the password was right.
            await session.CommitAsync(ct).ConfigureAwait(false);
            throw new UserAccountException("badPassword", new HostMessage("Account.BadPassword"));
        }
        if (check == PasswordCheck.Failed)
        {
            var failures = secret.FailedAttempts + 1;
            var lockout = failures >= options.LockoutAttempts;
            await store.PutSecretAsync(secret with { FailedAttempts = lockout ? 0 : failures, LockedUntil = lockout ? now + options.LockoutDuration : null, UpdatedAt = now }, ct)
                .ConfigureAwait(false);
            await session.CommitAsync(ct).ConfigureAwait(false);
            throw new UserAccountException("badPassword", new HostMessage("Account.BadPassword"));
        }
        if (user.DisabledAt is not null)
        {
            await session.CommitAsync(ct).ConfigureAwait(false);
            throw new UserAccountException("disabled", new HostMessage("Account.Disabled"));
        }
        await store.PutSecretAsync(secret with
        {
            PasswordHash = check == PasswordCheck.SuccessRehashNeeded ? passwords.Hash(user.Id, password) : secret.PasswordHash,
            FailedAttempts = 0,
            LockedUntil = null,
            UpdatedAt = now,
        }, ct).ConfigureAwait(false);
        user = await store.RecordSignInAsync(user.Id, null, null, now, ct).ConfigureAwait(false);
        var signedIn = await StartSessionAsync(store, user, "password", now, ct).ConfigureAwait(false);
        await session.CommitAsync(ct).ConfigureAwait(false);
        return signedIn;
    }

    private Lazy<string> DummyHash => _dummy ??= new Lazy<string>(() => passwords!.Hash("nobody", Secret()));

    private Lazy<string>? _dummy;

    /// <summary>
    /// A sign-in through an identity provider (docs/spec/09-security.md#identity). The user is, in order: the one the
    /// provider's subject is linked to; the user whose id is the provider's trusted email (verified, or trusted by the
    /// provider's <c>TrustEmailWithoutVerification</c>) when that user has no way to sign in yet (invited, or created for a
    /// configured grant), or whatever way they sign in when the provider links by email (<c>LinkByEmail</c>); or, with just-in-time provisioning, a new user keyed by that email (or by
    /// the subject without one, when it isn't email-shaped or an id of Aronia's own). A bare subject never finds an existing user (another
    /// provider's user can have the same id), so a new subject-keyed user whose id is taken is refused. Without
    /// provisioning an unknown person is refused. Disabled users are refused. A provider that maps roles replaces that
    /// provider's grants with what the claims map to now.
    /// </summary>
    public async Task<SignedIn> ExternalSignInAsync(ExternalSignIn signIn, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(signIn);
        // Only a sign-in that changes what the person may do waits for what they are writing.
        return await ExternalSignInAsync(signIn, changesAccess: false, ct).ConfigureAwait(false)
            ?? (await ExternalSignInAsync(signIn, changesAccess: true, ct).ConfigureAwait(false))!;
    }

    /// <summary>
    /// The sign-in, or null (and nothing written) when it changes an existing user's mapped roles without
    /// <paramref name="changesAccess"/>: with it, the user's access lock is held exclusively, which comes before every other lock (ADR 0022).
    /// </summary>
    private async Task<SignedIn?> ExternalSignInAsync(ExternalSignIn signIn, bool changesAccess, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var trusted = signIn.EmailVerified == true || (signIn.EmailVerified is null && signIn.TrustEmailWithoutVerification);
        var email = trusted ? UserEmails.Normalize(signIn.Email) : null;
        var name = Clean(signIn.Name);
        await using var session = await storage.BeginAsync(ct).ConfigureAwait(false);
        var store = session.Identity;
        var linked = await store.FindLoginAsync(signIn.Issuer, signIn.Subject, ct).ConfigureAwait(false);
        // Without a trusted email the subject is the key of a new user, but never an email-shaped one (a subject that
        // looks like an address could otherwise become, or sign in as, the user that address is), nor an id Aronia gives itself.
        var reserved = Actor.IsReservedId(signIn.Subject);
        var subjectKey = !reserved && UserEmails.Normalize(signIn.Subject) is null ? signIn.Subject : null;
        // An existing user is found by the link (this provider's subject, linked before) or by a trusted email, never by a
        // bare subject: another provider's user with the same id is someone else (subjects are unique per provider only).
        if (changesAccess && (linked ?? email) is { } changed)
        {
            await store.LockUserAccessAsync(changed, exclusive: true, ct).ConfigureAwait(false);
        }
        var user = linked is not null ? await store.LockUserAsync(linked, ct).ConfigureAwait(false)
            : email is not null ? await store.LockUserAsync(email, ct).ConfigureAwait(false)
            : null;
        if (user?.Id == Actor.LocalDeveloperId)
        {
            // The local developer signs in over loopback in development, never through a provider.
            throw new UserAccountException("notInvited", new HostMessage("Account.ReservedKey"));
        }
        var existing = user is not null;
        if (user is null)
        {
            if (!signIn.Provisioning)
            {
                throw new UserAccountException("notInvited", new HostMessage("Account.NotInvited", email ?? signIn.Email ?? signIn.Subject));
            }
            if ((email ?? subjectKey) is not { } id)
            {
                throw new UserAccountException("notInvited", new HostMessage(reserved ? "Account.ReservedKey" : "Account.NoUsableKey"));
            }
            user = new UserRow(id, email, name, now, null);
            if (!await store.InsertUserAsync(user, ct).ConfigureAwait(false))
            {
                // A user with this id exists but isn't linked to this provider's subject (another provider made it).
                throw new UserAccountException("conflict", new HostMessage("Account.Indistinct", user.Id));
            }
            await AppendAsync(session, EventTypes.UserProvisioned, user.Id, new UserProvisionedPayload(user.Id, signIn.Provider), AroniaJson.Context.UserProvisionedPayload, now, ct)
                .ConfigureAwait(false);
        }
        if (user.DisabledAt is not null)
        {
            throw new UserAccountException("disabled", new HostMessage("Account.Disabled"));
        }
        if (linked is null && !signIn.LinkByEmail && await store.GetSignInMethodsAsync(user.Id, ct).ConfigureAwait(false) is var methods &&
            (methods.Passkeys > 0 || methods.Password || methods.Providers.Count > 0))
        {
            // Found by email, but the user secured their account another way: this provider vouching for the address isn't
            // enough to take it over (or to change its profile). Which way they sign in isn't said.
            throw new UserAccountException(UserAccountException.SignInElsewhere, new HostMessage("Account.SignInElsewhere"));
        }
        if (linked is null)
        {
            await store.LinkLoginAsync(signIn.Issuer, signIn.Subject, user.Id, now, ct).ConfigureAwait(false);
            // The profile (name, email) is only ever recorded from a provider linked to the user: a concurrent first
            // sign-in that linked this subject to someone else wins, and this one is refused.
            if (await store.FindLoginAsync(signIn.Issuer, signIn.Subject, ct).ConfigureAwait(false) != user.Id)
            {
                throw new UserAccountException("conflict", new HostMessage("Account.JustLinked"));
            }
        }
        if (signIn.Roles is { } mapped)
        {
            var source = ProviderSource(signIn.Provider);
            var roles = mapped.Where(access.HasRole).Distinct(StringComparer.Ordinal).ToList();
            var before = (await store.GetGrantsAsync(user.Id, ct).ConfigureAwait(false)).Where(g => g.Source == source).Select(g => g.Role).ToList();
            if (!before.Order(StringComparer.Ordinal).SequenceEqual(roles.Order(StringComparer.Ordinal), StringComparer.Ordinal))
            {
                if (existing && !changesAccess)
                {
                    return null;
                }
                await store.SetGrantsAsync(user.Id, source, roles, now, ct).ConfigureAwait(false);
                await AppendAsync(session, EventTypes.UserRolesChanged, user.Id, new UserRolesChangedPayload(user.Id, source, [.. roles.Order(StringComparer.Ordinal)],
                    [.. roles.Except(before, StringComparer.Ordinal).Order(StringComparer.Ordinal)], [.. before.Except(roles, StringComparer.Ordinal).Order(StringComparer.Ordinal)]),
                    AroniaJson.Context.UserRolesChangedPayload, now, ct).ConfigureAwait(false);
            }
            // Also when they are the same: a sign-in that read the groups is what makes them count a while longer.
            await store.ConfirmGrantsAsync(user.Id, source, now, ct).ConfigureAwait(false);
        }
        user = await store.RecordSignInAsync(user.Id, email, name, now, ct).ConfigureAwait(false);
        var stepUpAt = signIn.StepUpAt is { } at && at <= now + ProviderClockSkew && now - at <= ProviderStepUpMaxAge ? (at > now ? now : at) : (DateTimeOffset?)null;
        var signedIn = await StartSessionAsync(store, user, AccessGrants.ProviderMethod + signIn.Provider, now, ct, stepUpAt).ConfigureAwait(false);
        await session.CommitAsync(ct).ConfigureAwait(false);
        authenticator.ForgetUser(user.Id);
        return signedIn;
    }

    /// <summary>The local developer identity (development over loopback without an identity provider).</summary>
    public async Task<SignedIn> LocalDeveloperSignedInAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        await using var session = await storage.BeginAsync(ct).ConfigureAwait(false);
        var user = await session.Identity.SignInAsync("aronia:local", Actor.LocalDeveloperId, Actor.LocalDeveloperId, null, "Local developer", now, ct).ConfigureAwait(false);
        var signedIn = await StartSessionAsync(session.Identity, user, "local", now, ct).ConfigureAwait(false);
        await session.CommitAsync(ct).ConfigureAwait(false);
        return signedIn;
    }

    private async Task<SignedIn> StartSessionAsync(IIdentityStore store, UserRow user, string method, DateTimeOffset now, CancellationToken ct, DateTimeOffset? stepUpAt = null,
        byte[]? passkey = null)
    {
        if (!MaySignIn(user))
        {
            throw new UserAccountException("disabled", new HostMessage("Account.Disabled"));
        }
        var secret = Secret();
        // A passkey sign-in (user verification is required) and the local developer (development only) are step-ups
        // themselves, now; an identity provider's sign-in is when it meets the provider's step-up rule (amr/acr) and the
        // person authenticated there recently, as of when they did (auth_time). A password never is.
        var steppedUpAt = method is "passkey" or "local" ? now : stepUpAt;
        var row = new UserSessionRow(Guid.CreateVersion7(now), user.Id, Hash(secret), method, now, now, now + options.SessionLifetime, null)
        {
            SteppedUpAt = steppedUpAt,
            StepUpMethod = steppedUpAt is null ? null : method,
            Passkey = passkey,
            StepUpPasskey = passkey,
        };
        await store.InsertSessionAsync(row, ct).ConfigureAwait(false);
        return new SignedIn(user, row, secret);
    }

    /// <summary>The session a browser's cookie names, while it is good and its user enabled; else null.</summary>
    public async Task<SessionInfo?> GetSessionAsync(string? secret, CancellationToken ct)
    {
        if (secret is not { Length: > 20 and < 200 })
        {
            return null;
        }
        var now = clock.GetUtcNow();
        await using var session = await storage.BeginReadAsync(ct).ConfigureAwait(false);
        var row = await session.Identity.FindSessionAsync(Hash(secret), ct).ConfigureAwait(false);
        if (row is null || row.RevokedAt is not null || row.ExpiresAt <= now)
        {
            return null;
        }
        var user = await session.Identity.GetUserAsync(row.UserId, ct).ConfigureAwait(false);
        return user is null || user.DisabledAt is not null || !MaySignIn(user) ? null : new SessionInfo(user, row);
    }

    /// <summary>The local developer has sessions on a development host only (docs/spec/09-security.md#identity): a copied database's are nobody's elsewhere.</summary>
    private bool MaySignIn(UserRow user) => user.Id != Actor.LocalDeveloperId || access.LocalDeveloperAllowed;

    /// <summary>
    /// Signs a session out (the host's pages' sign-out): the session ends and the session-bound tokens issued for it (and
    /// tokens made with them) expire at once, so a page's token stops working with the session. Expired, not revoked: an
    /// approval given in the session still counts (docs/spec/09-security.md#approvals).
    /// </summary>
    public async Task SignOutAsync(Guid sessionId, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        await using var session = await storage.BeginAsync(ct).ConfigureAwait(false);
        var hashes = await session.Identity.EndSessionAsync(sessionId, now, ct).ConfigureAwait(false);
        await session.CommitAsync(ct).ConfigureAwait(false);
        foreach (var hash in hashes)
        {
            authenticator.Forget(hash);
        }
    }

    /// <summary>
    /// A step-up in a live session (docs/spec/09-security.md#approvals): the person proved again it's them (a passkey with
    /// user verification, the provider's multi-factor sign-in, the local developer in development), recorded on the
    /// session with how. False when the session ended meanwhile.
    /// </summary>
    public async Task<bool> SteppedUpAsync(Guid sessionId, string method, CancellationToken ct, DateTimeOffset? at = null)
    {
        var now = clock.GetUtcNow();
        await using var session = await storage.BeginAsync(ct).ConfigureAwait(false);
        var done = await session.Identity.SetSessionStepUpAsync(sessionId, at is { } when && when < now ? when : now, method, passkey: null, ct).ConfigureAwait(false);
        await session.CommitAsync(ct).ConfigureAwait(false);
        return done;
    }

    /// <summary>
    /// A passkey step-up verified by WebAuthn (user verification required) in a live session: the passkey must be the
    /// session's user's, who must be enabled; its use is recorded and the session marked stepped up. False when the
    /// session ended meanwhile.
    /// </summary>
    public async Task<bool> PasskeySteppedUpAsync(Guid sessionId, string userId, byte[] credentialId, long signCount, bool backedUp, CancellationToken ct)
    {
        if (!options.BuiltInUsers)
        {
            throw new UserAccountException("unavailable", new HostMessage("Passkey.NotUsed"));
        }
        var now = clock.GetUtcNow();
        await using var session = await storage.BeginAsync(ct).ConfigureAwait(false);
        var store = session.Identity;
        var user = await store.LockUserAsync(userId, ct).ConfigureAwait(false);
        var passkey = await store.FindPasskeyAsync(credentialId, ct).ConfigureAwait(false);
        var signedIn = await store.GetSessionAsync(sessionId, ct).ConfigureAwait(false);
        if (user is null || passkey is null || passkey.UserId != userId || signedIn?.UserId != userId)
        {
            throw new UserAccountException("badPasskey", new HostMessage("Account.PasskeyNotYours"));
        }
        if (user.DisabledAt is not null)
        {
            throw new UserAccountException("disabled", new HostMessage("Account.Disabled"));
        }
        await store.UpdatePasskeyUseAsync(credentialId, signCount, backedUp, now, ct).ConfigureAwait(false);
        var done = await store.SetSessionStepUpAsync(sessionId, now, "passkey", credentialId, ct).ConfigureAwait(false);
        await session.CommitAsync(ct).ConfigureAwait(false);
        return done;
    }

    /// <summary>What the user holds (every mapped role, however long ago its provider confirmed it; grants from configuration and storage; none when disabled).</summary>
    public async Task<UserAccess> AccessOfAsync(string userId, CancellationToken ct)
    {
        await using var session = await storage.BeginReadAsync(ct).ConfigureAwait(false);
        return await AccessGrants.LoadAsync(session.Identity, access, userId, at: null, ct).ConfigureAwait(false);
    }

    private static async ValueTask AppendAsync<T>(IStorageSession session, EventType type, string userId, T payload, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> info,
        DateTimeOffset now, CancellationToken ct) =>
        await session.Events.AppendAsync([new EventRecord(Guid.CreateVersion7(now), type.Name, type.Retention, null, null, new ActorRef(ActorKind.User, userId, "sign-in"),
            System.Text.Json.JsonSerializer.SerializeToNode(payload, info)!.AsObject(), [], now)], ct).ConfigureAwait(false);

    private static string? Clean(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }
        var cleaned = new string([.. name.Where(c => !char.IsControl(c) && char.GetUnicodeCategory(c) is not System.Globalization.UnicodeCategory.Format)]).Trim();
        return cleaned.Length == 0 ? null : cleaned.Length > 100 ? cleaned[..100] : cleaned;
    }

    private static string HostOf(string baseUrl) => Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) ? uri.Authority : baseUrl;

    /// <summary>A display name for a header: control characters and Unicode line or paragraph separators, which a header can't carry, become spaces.</summary>
    private static string? HeaderName(string? name) =>
        name is null ? null : string.Concat(name.Select(c => char.IsControl(c) || c is '\u2028' or '\u2029' ? ' ' : c));

    /// <summary>An email that greets the person by name (when known) in a language.</summary>
    private static EmailMessage EmailTo(string address, string? name, string subject, string body, string? language) =>
        new(address, subject, HostText.Format("Email.Greeting", language, name is { } who ? " " + who : "") + "\n\n" + body)
        {
            ToName = name,
            Language = HostText.Culture(language).Name,
        };

    private static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;

    public static string Secret() => OperationExecutor.Base64Url(RandomNumberGenerator.GetBytes(32));

    public static byte[] Hash(string secret) => SHA256.HashData(Encoding.UTF8.GetBytes(secret));

    private static partial class Log
    {
        [LoggerMessage(Level = LogLevel.Warning, Message = "The notice about {User}'s recovery couldn't be sent.")]
        public static partial void NoticeFailed(ILogger logger, string user, Exception exception);

        [LoggerMessage(Level = LogLevel.Warning, Message = "The queued account email for {User} couldn't be sent.")]
        public static partial void EmailFailed(ILogger logger, string user, Exception exception);
    }
}

/// <summary>
/// Sends queued account emails (docs/spec/09-security.md#identity): recovery links people asked for on <c>/auth/recover</c>,
/// invitations and administrator recovery links queued by an operation. Run by the worker's scheduler, so every email goes
/// out after the transaction that queued it commits and outside any request or transaction, and a failed write never sends
/// one. Added by <c>AddIdentity()</c>; off with the jobs (<c>Aronia:Jobs:Enabled</c>).
/// </summary>
public sealed class RecoveryEmailJob(UserAccounts accounts) : Jobs.IJob
{
    public const string Name = "users.recovery";

    public static Jobs.JobDefinition Definition => new(Name, "5m")
    {
        MaxAttempts = 1,
        Timeout = TimeSpan.FromMinutes(5),
        Description = "Sends queued account emails: recovery links people asked for, invitations and administrator recovery links.",
    };

    public async Task<System.Text.Json.Nodes.JsonNode?> RunAsync(Jobs.JobContext context, CancellationToken cancellationToken)
    {
        var (sent, skipped, failed) = await accounts.SendQueuedEmailsAsync(cancellationToken).ConfigureAwait(false);
        if (failed > 0)
        {
            throw new InvalidOperationException($"{failed} email(s) couldn't be sent ({sent} sent); see the log.");
        }
        return new System.Text.Json.Nodes.JsonObject { ["sent"] = sent, ["skipped"] = skipped };
    }
}
