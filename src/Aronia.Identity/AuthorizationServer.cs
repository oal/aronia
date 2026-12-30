using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Text;
using Microsoft.Extensions.Options;
using Aronia.Content;
using Aronia.AspNetCore;
using Aronia.Events;
using Aronia.Localization;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Operations.Changesets;
using Aronia.Operations.Tokens;
using Aronia.Operations.Users;
using Aronia.Storage;

namespace Aronia.Identity;

/// <summary>An OAuth error for the client: shown on an error page before the redirect URI is trusted, sent to it after.</summary>
public sealed class OAuthException(string error, string description, int status = 400) : Exception(description)
{
    public string Error { get; } = error;

    public int Status { get; } = status;
}

/// <summary>
/// A validated authorization request, before the user signed in and consented: with the issuer it was made at (its code
/// and the connection's refresh tokens are bound to it) and whether its client is the host's own CLI, decided here once.
/// A device flow's request (<paramref name="Device"/>: its device grant's hash, base64; <paramref name="UserCode"/>: the
/// code the person entered) has no redirect URI: approving it approves the device grant.
/// </summary>
public sealed record AuthorizeRequest(
    OAuthClient Client, string RedirectUri, string? State, string CodeChallenge, IReadOnlyList<string> Scopes, string Audience, string Resource, string Issuer,
    bool FirstParty, bool RedirectUriSent = true, string? Device = null, string? UserCode = null)
{
    /// <summary>
    /// A sign-in to the host's own pages (the admin, the approval page; <c>/auth/signin?return=</c>), not an app's: it
    /// starts a session and returns to <see cref="RedirectUri"/>, a path on this host, without a consent page or a code.
    /// </summary>
    public bool Session { get; init; }
}

/// <summary>A request waiting on the consent page: who signed in, for which client, asking for what, and whether they have any access here.</summary>
public sealed record PendingConsent(Guid Id, UserRow User, AuthorizeRequest Request, string Csrf, IReadOnlyList<string> Offered, bool HasAccess)
{
    /// <summary>The providers (as people see them called) whose mapped roles won't count for the connection until the person signs in through them again.</summary>
    public IReadOnlyList<string> SignInAgain { get; init; } = [];

    /// <summary>Likewise, of providers that aren't configured here any more: signing in can't bring those back.</summary>
    public IReadOnlyList<string> RemovedProviders { get; init; } = [];
}

/// <summary>A request on the sign-in page (before anyone signed in): its id, CSRF value, client, and a passkey ceremony's state.</summary>
public sealed record SigningIn(Guid Id, AuthorizeRequest Request, string Csrf, string? Ceremony);

/// <summary>What the token endpoint answers (RFC 6749 section 5.1): no refresh token for the client credentials grant.</summary>
public sealed record TokenResponse(string AccessToken, int ExpiresIn, string? RefreshToken, string Scope);

/// <summary>A client's credentials from the token request's <c>Authorization: Basic</c> header (RFC 6749 section 2.3.1).</summary>
public sealed record BasicCredentials(string ClientId, string Secret);

/// <summary>
/// The v0 authorization server (docs/spec/09-security.md#identity, 08 "Sign-in"): the authorization code flow with
/// PKCE (S256 only) for public clients identified by Client ID Metadata Documents, bound to one resource (RFC 8707: the
/// MCP server or the Authoring API), with refresh tokens that rotate (a reused one revokes the connection after a
/// short grace), single-use codes (a reused code revokes the connection), and revocation (RFC 7009). Access tokens
/// are opaque <c>aro_</c> tokens in <c>api_tokens</c>, validated by the domain core like every other token: the actor
/// is the user, narrowed by the scopes they consented to, marked as an agent with the client as its client.
/// </summary>
public sealed partial class AuthorizationServer(
    IStorage storage,
    TimeProvider clock,
    AccessOptions access,
    TokenAuthenticator tokens,
    UserAccounts accounts,
    ClientMetadataResolver clients,
    IOptions<AroniaIdentityOptions> identityOptions,
    IOptions<AroniaHostOptions> hostOptions)
{
    /// <summary>The scopes a client can ask for in v0 (<c>schema:apply</c> and <c>admin</c> aren't offered to OAuth clients).</summary>
    public static readonly IReadOnlyList<string> SupportedScopes = [Scopes.ContentRead, Scopes.ContentWrite, Scopes.ContentPublish, Scopes.ContentDelete];

    /// <summary>What a client gets without asking for scopes.</summary>
    public static readonly IReadOnlyList<string> DefaultScopes = [Scopes.ContentRead, Scopes.ContentWrite];

    public const string AuthoringPath = "/api/authoring/v1";
    public const string McpPath = "/mcp";
    public const string RefreshPrefix = "aror_";

    /// <summary>
    /// The first-party CLI client's metadata document, on the host itself (<c>{issuer}/oauth/clients/aronia-cli</c>): the
    /// <c>aronia</c> CLI signs in with it as a public native client on a loopback redirect (RFC 8252). Its tokens are the
    /// person's own (not an agent's), named <see cref="CliClientName"/>, and may mint the agent token coding agents use.
    /// </summary>
    public const string CliClientPath = "/oauth/clients/aronia-cli";

    /// <summary>The client name a CLI sign-in's tokens carry (as the CLI's personal access tokens do).</summary>
    public const string CliClientName = "aronia-cli";

    /// <summary>
    /// The scopes the first-party CLI may ask for: an OAuth client's, <c>schema:apply</c> for <c>aronia schema apply</c>,
    /// and <c>admin</c> for identity and platform administration (<c>aronia login --admin</c>: users, roles, tokens,
    /// webhooks), offered only to a person whose grants go beyond content.
    /// </summary>
    public static readonly IReadOnlyList<string> CliScopes = [.. SupportedScopes, Scopes.SchemaApply, Scopes.Admin];

    /// <summary>Whether the consent page offers a scope to a user with these permissions: what their grants allow (<c>content:read</c> always).</summary>
    public static bool Offers(string scope, IReadOnlyList<string> granted) =>
        scope == Scopes.ContentRead
        || (scope == Scopes.Admin ? granted.Any(p => p == Permissions.All || (Permissions.BuiltIn.Contains(p) && !ContentPermissions.Contains(p)))
            : AccessRules.PermissionOf(scope) is { } permission && AccessRules.Allows(granted, permission));

    private static readonly HashSet<string> ContentPermissions =
        [Permissions.ContentRead, Permissions.ContentWrite, Permissions.ContentPublish, Permissions.ContentDelete, Permissions.ContentVisibility, Permissions.ChangesetsApprove, Permissions.AssetsUpload,
            Permissions.ContentBackdate, Permissions.SchemaApply, Permissions.AssistantUse, Permissions.StatisticsRead, Permissions.FormsReadSubmissions];

    public static string CliClientId(string issuer) => issuer + CliClientPath;

    /// <summary>
    /// The first-party CLI client, as its metadata document describes it: redirects on a loopback IP literal on any port
    /// (RFC 8252 section 8.3: <c>127.0.0.1</c>, or <c>[::1]</c>; never <c>localhost</c>, which a resolver could point elsewhere).
    /// </summary>
    public static OAuthClient CliClient(string issuer) => new(CliClientId(issuer), "Aronia CLI", new Uri(issuer).IdnHost, null, null,
        ["http://127.0.0.1/callback", "http://[::1]/callback"]);

    /// <summary>
    /// The client a client id names, and whether it is this host's own CLI: only the exact id at this issuer is, and the
    /// server knows it without fetching anything. A client id anywhere else on the CLI client's path (another host's, or
    /// this host under another name) is refused rather than fetched: no document that looks like the CLI is a client here.
    /// </summary>
    private async Task<(OAuthClient Client, bool FirstParty)> ResolveClientAsync(string issuer, string? clientId, CancellationToken cancellationToken)
    {
        if (clientId == CliClientId(issuer))
        {
            return (CliClient(issuer), true);
        }
        if (RequestUrl.TryParse(clientId, out var uri) && uri.AbsolutePath.TrimEnd('/').EndsWith(CliClientPath, StringComparison.OrdinalIgnoreCase))
        {
            throw new OAuthClientException("invalid_client", $"This client id names an Aronia CLI client other than this host's ({CliClientId(issuer)}). Sign in with aronia login against this host.");
        }
        return (await clients.ResolveAsync(clientId, AllowLoopbackClients, cancellationToken).ConfigureAwait(false), false);
    }

    private static readonly TimeSpan RequestLifetime = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan CodeLifetime = TimeSpan.FromSeconds(60);

    private AroniaIdentityOptions Options => identityOptions.Value;

    // For the other parts of this class (registration, the device flow, client credentials).
    private IStorage Storage => storage;

    private TimeProvider Clock => clock;

    private AccessOptions Access => access;

    private UserAccounts Accounts => accounts;

    public bool AllowLoopbackClients => Options.AllowLoopbackClients ?? hostOptions.Value.EnvironmentKind == EnvironmentKind.Development;

    /// <summary>The resources this server issues tokens for, by the audience their tokens carry.</summary>
    public static IReadOnlyDictionary<string, string> Resources(string issuer) => new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [TokenAudiences.Mcp] = issuer + McpPath,
        [TokenAudiences.Authoring] = issuer + AuthoringPath,
    };

    /// <summary>The audience a resource indicator names (canonical form: lower-case scheme and host, no trailing slash), or null.</summary>
    public static string? AudienceOf(string issuer, string resource)
    {
        if (!RequestUrl.TryParse(resource, out var uri) || uri.Fragment.Length > 0 || uri.Query.Length > 0)
        {
            return null;
        }
        var canonical = $"{uri.Scheme.ToLowerInvariant()}://{uri.Authority.ToLowerInvariant()}{uri.AbsolutePath.TrimEnd('/')}";
        return Resources(issuer).FirstOrDefault(r => string.Equals(r.Value, canonical, StringComparison.Ordinal)).Key;
    }

    /// <summary>
    /// Checks <c>/oauth/authorize</c>'s parameters. Until the client and the redirect URI are known good it throws
    /// <see cref="OAuthClientException"/> (shown as a page, never a redirect); after, <see cref="OAuthRedirectException"/>.
    /// </summary>
    public async Task<AuthorizeRequest> ValidateAsync(string issuer, Func<string, string?> parameter, Func<string, bool> multiple, CancellationToken cancellationToken)
    {
        var (client, firstParty) = await ResolveClientAsync(issuer, parameter("client_id"), cancellationToken).ConfigureAwait(false);
        var supported = firstParty ? CliScopes : SupportedScopes;
        var sentRedirect = parameter("redirect_uri");
        var redirect = sentRedirect ?? (client.RedirectUris.Count == 1 ? client.RedirectUris[0] : null);
        if (redirect is null || !client.RedirectUris.Any(r => RedirectMatches(r, redirect)))
        {
            throw new OAuthClientException("invalid_request", "The redirect_uri isn't one of the client's registered redirect URIs.");
        }
        var state = parameter("state");
        OAuthRedirectException Fail(string error, string description) => new(redirect, state, error, description);
        if (parameter("response_type") != "code")
        {
            throw Fail("unsupported_response_type", "Only response_type=code is supported.");
        }
        var challenge = parameter("code_challenge");
        if (challenge is null || parameter("code_challenge_method") != "S256" || !PkcePattern().IsMatch(challenge))
        {
            throw Fail("invalid_request", "PKCE is required: send code_challenge with code_challenge_method=S256.");
        }
        // A client that registered here for some scopes gets no others.
        supported = client.RegisteredScopes is { } registered ? [.. supported.Where(registered.Contains)] : supported;
        var requested = parameter("scope") is { Length: > 0 } scope ? scope.Split(' ', StringSplitOptions.RemoveEmptyEntries).Distinct().ToList()
            : [.. DefaultScopes.Where(supported.Contains)];
        if (requested.FirstOrDefault(s => !supported.Contains(s)) is { } unknown)
        {
            throw Fail("invalid_scope", $"The scope '{unknown}' isn't offered. Scopes: {string.Join(' ', supported)}.");
        }
        if (!requested.Contains(Scopes.ContentRead))
        {
            requested.Insert(0, Scopes.ContentRead);
        }
        if (multiple("resource"))
        {
            throw Fail("invalid_target", "Send one resource: a token is bound to a single resource here.");
        }
        // The CLI signs in for the Authoring API (its default and its only resource); other clients default to the MCP server.
        var resource = parameter("resource") ?? Resources(issuer)[firstParty ? TokenAudiences.Authoring : TokenAudiences.Mcp];
        var audience = AudienceOf(issuer, resource) ?? throw Fail("invalid_target", $"The resource '{resource}' isn't served here: use {issuer}{McpPath} or {issuer}{AuthoringPath}.");
        if (firstParty && audience != TokenAudiences.Authoring)
        {
            throw Fail("invalid_target", $"The Aronia CLI signs in for the Authoring API only ({issuer}{AuthoringPath}).");
        }
        return new AuthorizeRequest(client, redirect, state, challenge, requested, audience, Resources(issuer)[audience], issuer, firstParty, sentRedirect is not null);
    }

    /// <summary>
    /// Whether a requested redirect URI matches a registered one: exactly, or for an <c>http</c> loopback URI on any port
    /// (RFC 8252 section 7.3: native apps listen on an ephemeral port).
    /// </summary>
    public static bool RedirectMatches(string registered, string requested)
    {
        // Uri ignores a line break at the end, and the Location header can't carry one.
        if (requested.Any(char.IsControl))
        {
            return false;
        }
        if (string.Equals(registered, requested, StringComparison.Ordinal))
        {
            return true;
        }
        if (!Uri.TryCreate(registered, UriKind.Absolute, out var a) || !RequestUrl.TryParse(requested, out var b))
        {
            return false;
        }
        return a.Scheme == Uri.UriSchemeHttp && b.Scheme == Uri.UriSchemeHttp && ClientMetadataResolver.IsLoopbackHost(a.Host) &&
            string.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase) && a.PathAndQuery == b.PathAndQuery && b.Fragment.Length == 0 && b.UserInfo.Length == 0;
    }

    /// <summary>Records a validated request; returns its id and the secret the starting browser keeps in a cookie.</summary>
    public async Task<(Guid Id, string Binding)> BeginAsync(AuthorizeRequest request, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var id = Guid.CreateVersion7(now);
        var binding = Secret();
        var json = new JsonObject
        {
            ["clientId"] = request.Client.ClientId,
            ["redirectUri"] = request.RedirectUri,
            ["state"] = request.State,
            ["codeChallenge"] = request.CodeChallenge,
            ["scopes"] = new JsonArray([.. request.Scopes.Select(s => (JsonNode)s)]),
            ["audience"] = request.Audience,
            ["resource"] = request.Resource,
            ["redirectUriSent"] = request.RedirectUriSent,
            ["issuer"] = request.Issuer,
            ["firstParty"] = request.FirstParty,
        };
        if (request.Device is { } device)
        {
            json["device"] = device;
            json["userCode"] = request.UserCode;
        }
        if (request.Session)
        {
            json["session"] = true;
        }
        await using var session = await storage.BeginAsync(cancellationToken).ConfigureAwait(false);
        await session.Identity.InsertAuthorizationRequestAsync(new AuthorizationRequestRow(id, Hash(binding), json, null, Secret(), now, now + RequestLifetime), cancellationToken)
            .ConfigureAwait(false);
        await session.CommitAsync(cancellationToken).ConfigureAwait(false);
        return (id, binding);
    }

    /// <summary>A request on the sign-in page: the browser holds its binding, it hasn't expired, it was made at this issuer.</summary>
    public async Task<SigningIn> GetSigningInAsync(Guid id, string? binding, string issuer, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        await using var session = await storage.BeginReadAsync(cancellationToken).ConfigureAwait(false);
        var row = await session.Identity.GetAuthorizationRequestAsync(id, cancellationToken).ConfigureAwait(false);
        if (row is null || row.ExpiresAt <= now || binding is null || !CryptographicOperations.FixedTimeEquals(row.BindingHash, Hash(binding)))
        {
            throw new OAuthClientException("invalid_request", new HostMessage("OAuth.RequestGone"));
        }
        if ((string?)row.Request["issuer"] != issuer)
        {
            throw new OAuthClientException("invalid_request", new HostMessage("OAuth.OtherAddress"));
        }
        var firstParty = (bool?)row.Request["firstParty"] == true;
        var client = (bool?)row.Request["session"] == true ? HostClient(issuer)
            : firstParty ? CliClient(issuer) : await clients.ResolveAsync((string?)row.Request["clientId"], AllowLoopbackClients, cancellationToken).ConfigureAwait(false);
        return new SigningIn(id, RequestOf(row, client, issuer, firstParty), row.Csrf, row.Ceremony);
    }

    private static AuthorizeRequest RequestOf(AuthorizationRequestRow row, OAuthClient client, string issuer, bool firstParty) =>
        new(client, (string)row.Request["redirectUri"]!, (string?)row.Request["state"], (string)row.Request["codeChallenge"]!,
            [.. row.Request["scopes"]!.AsArray().Select(s => (string)s!)], (string)row.Request["audience"]!, (string)row.Request["resource"]!, issuer, firstParty,
            (bool?)row.Request["redirectUriSent"] ?? true, (string?)row.Request["device"], (string?)row.Request["userCode"]) { Session = (bool?)row.Request["session"] == true };

    /// <summary>The host's own pages as the "client" of a session sign-in (it is never a client of the token endpoint).</summary>
    public static OAuthClient HostClient(string issuer) => new(issuer + "/auth/signin", "Aronia", new Uri(issuer).IdnHost, null, null, [issuer + "/"]);

    /// <summary>How long a token issued to a first-party session lasts at most (never past the session).</summary>
    public static readonly TimeSpan SessionTokenLifetime = TimeSpan.FromMinutes(15);

    /// <summary>The client name a session-bound token carries.</summary>
    public const string SessionClientName = "aronia-admin";

    /// <summary>
    /// Starts a sign-in to the host's own pages (<c>/auth/signin?return=</c>): an authorization request flagged as a session
    /// sign-in, returning to <paramref name="returnPath"/> (a path on this host) once the person signed in.
    /// </summary>
    public Task<(Guid Id, string Binding)> BeginSessionSignInAsync(string issuer, string returnPath, CancellationToken cancellationToken) =>
        BeginAsync(new AuthorizeRequest(HostClient(issuer), issuer + returnPath, null, "", [Scopes.ContentRead], TokenAudiences.Authoring, Resources(issuer)[TokenAudiences.Authoring],
            issuer, FirstParty: true, RedirectUriSent: false) { Session = true }, cancellationToken);

    /// <summary>Where a session sign-in returns once its person signed in (the request is used up), or null for an app's request.</summary>
    public async Task<string?> CompleteSessionSignInAsync(Guid requestId, CancellationToken cancellationToken)
    {
        await using var session = await storage.BeginAsync(cancellationToken).ConfigureAwait(false);
        var row = await session.Identity.GetAuthorizationRequestAsync(requestId, cancellationToken).ConfigureAwait(false);
        if (row is null || (bool?)row.Request["session"] != true)
        {
            return null;
        }
        await session.Identity.DeleteAuthorizationRequestAsync(requestId, cancellationToken).ConfigureAwait(false);
        await session.CommitAsync(cancellationToken).ConfigureAwait(false);
        return (string?)row.Request["redirectUri"];
    }

    /// <summary>
    /// A token for the host's own pages, bound to the person's first-party session (ADR 0025): the admin (M8-C) calls the
    /// Authoring API with it as a bearer token, so the API never takes cookies. An OAuth access token (<c>aro_</c>) for the
    /// Authoring API with the person's rights (every scope, narrowed by nothing but their grants), at most
    /// <see cref="SessionTokenLifetime"/> and never past the session; it names the session (<c>details.session</c>), which
    /// is what approving checks (with the session's step-up), and goes with the user's access when they are disabled or deleted.
    /// </summary>
    public async Task<(string Token, DateTimeOffset ExpiresAt)> IssueSessionTokenAsync(SessionInfo signedIn, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(signedIn);
        return await RetryOnceAsync(async () =>
        {
            await using var session = await storage.BeginAsync(cancellationToken).ConfigureAwait(false);
            // The lock order of the token endpoint: the user's access lock shared, then their row, then the token lineage
            // lock, then the session and tokens. Sign-out takes the token lock before revoking the session, so one of
            // them always sees the other; deletion's exclusive access lock queues behind in-flight token requests.
            await session.Identity.LockUserAccessAsync(signedIn.User.Id, exclusive: false, cancellationToken).ConfigureAwait(false);
            if (!await session.Identity.ShareUserAsync(signedIn.User.Id, cancellationToken).ConfigureAwait(false))
            {
                throw new OAuthException("invalid_grant", "The session has ended. Sign in again.", 401);
            }
            await session.Operations.LockTokensAsync(cancellationToken).ConfigureAwait(false);
            var now = clock.GetUtcNow();
            if (await session.Identity.GetSessionAsync(signedIn.Session.Id, cancellationToken).ConfigureAwait(false) is not { RevokedAt: null } live || live.ExpiresAt <= now)
            {
                throw new OAuthException("invalid_grant", "The session has ended. Sign in again.", 401);
            }
            var user = await session.Identity.GetUserAsync(signedIn.User.Id, cancellationToken).ConfigureAwait(false);
            var token = TokenKinds.PrefixOf(TokenKinds.OAuth) + Secret();
            var expires = Min(now + SessionTokenLifetime, live.ExpiresAt);
            var details = new JsonObject
            {
                ["audience"] = TokenAudiences.Authoring,
                ["session"] = live.Id.ToString(),
                ["userName"] = user?.Name ?? user?.Email,
            };
            TokenUsers.Stamp(details, signedIn.User.Id, user);
            await session.Operations.InsertTokenAsync(new TokenRow(
                Guid.CreateVersion7(now), TokenKinds.OAuth, OperationExecutor.HashToken(token), token[..10] + "…", "Aronia admin", signedIn.User.Id, SessionClientName, Agent: false,
                Scopes.Default, [], null, details, now, new ActorRef(ActorKind.User, signedIn.User.Id, SessionClientName), expires, null, null), cancellationToken).ConfigureAwait(false);
            await session.CommitAsync(cancellationToken).ConfigureAwait(false);
            return (token, expires);
        }, () => new OAuthException("temporarily_unavailable", "Something changed at the same time. Try again.", 503), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Keeps a passkey sign-in's ceremony state on the request (between the options and the browser's answer).</summary>
    public async Task SetCeremonyAsync(Guid id, string? ceremony, CancellationToken cancellationToken)
    {
        await using var session = await storage.BeginAsync(cancellationToken).ConfigureAwait(false);
        await session.Identity.SetAuthorizationRequestCeremonyAsync(id, ceremony, cancellationToken).ConfigureAwait(false);
        await session.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Takes the request's passkey ceremony state, once (a second answer to the same options finds none).</summary>
    public async Task<string?> TakeCeremonyAsync(Guid id, CancellationToken cancellationToken)
    {
        await using var session = await storage.BeginAsync(cancellationToken).ConfigureAwait(false);
        var ceremony = await session.Identity.TakeAuthorizationRequestCeremonyAsync(id, cancellationToken).ConfigureAwait(false);
        await session.CommitAsync(cancellationToken).ConfigureAwait(false);
        return ceremony;
    }

    /// <summary>Binds the user who signed in (by any method: an identity provider, a passkey, a password, the local developer) to the request.</summary>
    public async Task BindUserAsync(Guid requestId, string userId, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        await using var session = await storage.BeginAsync(cancellationToken).ConfigureAwait(false);
        var request = await session.Identity.GetAuthorizationRequestAsync(requestId, cancellationToken).ConfigureAwait(false);
        if (request is null || request.ExpiresAt <= now)
        {
            throw new OAuthClientException("invalid_request", new HostMessage("OAuth.TookTooLong"));
        }
        await session.Identity.SetAuthorizationRequestUserAsync(requestId, userId, cancellationToken).ConfigureAwait(false);
        await session.Identity.SetAuthorizationRequestCeremonyAsync(requestId, null, cancellationToken).ConfigureAwait(false);
        await session.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A request for the consent page, when the browser holds its binding, it hasn't expired and its user signed in.</summary>
    public async Task<PendingConsent> GetPendingAsync(Guid id, string? binding, string issuer, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        await using var session = await storage.BeginReadAsync(cancellationToken).ConfigureAwait(false);
        var row = await session.Identity.GetAuthorizationRequestAsync(id, cancellationToken).ConfigureAwait(false);
        if (row is null || row.ExpiresAt <= now || binding is null || !CryptographicOperations.FixedTimeEquals(row.BindingHash, Hash(binding)))
        {
            throw new OAuthClientException("invalid_request", new HostMessage("OAuth.RequestGone"));
        }
        var user = row.UserId is null ? null : await session.Identity.GetUserAsync(row.UserId, cancellationToken).ConfigureAwait(false);
        if (user is null)
        {
            throw new OAuthClientException("invalid_request", new HostMessage("OAuth.SignInFirst"));
        }
        // Consent happens at the address the request was made at; the client is what it was resolved as then (the CLI
        // only if it was this host's own CLI at authorize time).
        if ((string?)row.Request["issuer"] != issuer)
        {
            throw new OAuthClientException("invalid_request", new HostMessage("OAuth.OtherAddress"));
        }
        var firstParty = (bool?)row.Request["firstParty"] == true;
        var client = (bool?)row.Request["session"] == true ? HostClient(issuer)
            : firstParty ? CliClient(issuer) : await clients.ResolveAsync((string?)row.Request["clientId"], AllowLoopbackClients, cancellationToken).ConfigureAwait(false);
        var request = RequestOf(row, client, issuer, firstParty);
        // Only what the user's own grants allow is offered (content:read always, so a user without access sees why).
        // Roles a provider hasn't confirmed lately are offered too: the connection works with them once the person signs in there again.
        var userAccess = await AccessGrants.LoadAsync(session.Identity, access, user.Id, at: null, cancellationToken).ConfigureAwait(false);
        var asConnection = await AccessGrants.LoadAsync(session.Identity, access, user.Id, clock.GetUtcNow(), cancellationToken).ConfigureAwait(false);
        var offered = request.Scopes.Where(s => Offers(s, userAccess.Permissions)).ToList();
        var lapsed = Actor.LapsedOf(asConnection, access, offered);
        return new PendingConsent(id, user, request, row.Csrf, offered, userAccess.Any)
        {
            SignInAgain = [.. lapsed.Where(l => !l.Removed).Select(l => l.Provider).Distinct(StringComparer.Ordinal)],
            RemovedProviders = [.. lapsed.Where(l => l.Removed).Select(l => l.Provider).Distinct(StringComparer.Ordinal)],
        };
    }

    /// <summary>The user approved: the authorization (connection) is recorded and a single-use code issued; returns where to send the browser.</summary>
    public async Task<string> ApproveAsync(PendingConsent pending, IReadOnlyCollection<string> chosen, CancellationToken cancellationToken)
    {
        if (!(await accounts.AccessOfAsync(pending.User.Id, cancellationToken).ConfigureAwait(false)).Any)
        {
            throw new OAuthClientException("access_denied", new HostMessage("OAuth.NoRole", pending.User.Id));
        }
        var scopes = pending.Offered.Where(s => s == Scopes.ContentRead || chosen.Contains(s)).ToList();
        var now = clock.GetUtcNow();
        var request = pending.Request;
        var clientName = request.FirstParty ? CliClientName : request.Client.Label;
        var authorization = new AuthorizationRow(Guid.CreateVersion7(now), pending.User.Id, request.Client.ClientId, clientName, scopes, request.Audience,
            now, now + Options.MaxConnectionLifetime, null, request.Issuer, request.FirstParty);
        var code = Secret();
        return await RetryOnceAsync(async () =>
        {
            await using var session = await storage.BeginAsync(cancellationToken).ConfigureAwait(false);
            await ShareRequestUserAsync(session, pending, cancellationToken).ConfigureAwait(false);
            if (request.Client.Registered)
            {
                // Serializes with a client's deletion, which revokes its connections and removes it under this lock.
                await session.Operations.LockTokensAsync(cancellationToken).ConfigureAwait(false);
                ClientMetadataResolver.RequireLiveRegistration(
                    await session.Identity.GetClientAsync(request.Client.ClientId, cancellationToken).ConfigureAwait(false), clock.GetUtcNow());
            }
            if (!await session.Identity.DeleteAuthorizationRequestAsync(pending.Id, cancellationToken).ConfigureAwait(false))
            {
                throw new OAuthClientException("invalid_request", new HostMessage("OAuth.Answered"));
            }
            await session.Identity.InsertAuthorizationAsync(authorization, cancellationToken).ConfigureAwait(false);
            if (request.Client.Registered)
            {
                // A registered client is kept while it has a connection (an unused registration expires in a day).
                await session.Identity.UseClientAsync(request.Client.ClientId, now, authorization.ExpiresAt, cancellationToken).ConfigureAwait(false);
            }
            await session.Identity.InsertGrantAsync(CodeGrant(code, authorization.Id, request, scopes, now), cancellationToken).ConfigureAwait(false);
            await session.Events.AppendAsync([AuthorizationEvent(EventTypes.AuthorizationCreated, authorization, now)], cancellationToken).ConfigureAwait(false);
            await session.CommitAsync(cancellationToken).ConfigureAwait(false);
            return AppendQuery(request.RedirectUri, ("code", code), ("state", request.State), ("iss", request.Issuer));
        }, Busy, cancellationToken).ConfigureAwait(false);
    }

    private static OAuthGrantRow CodeGrant(string code, Guid authorizationId, AuthorizeRequest request, IReadOnlyList<string> scopes, DateTimeOffset now) =>
        new(Hash(code), "code", authorizationId, new JsonObject
        {
            ["clientId"] = request.Client.ClientId,
            ["redirectUri"] = request.RedirectUri,
            ["codeChallenge"] = request.CodeChallenge,
            ["resource"] = request.Resource,
            ["redirectUriSent"] = request.RedirectUriSent,
            ["issuer"] = request.Issuer,
            ["scopes"] = new JsonArray([.. scopes.Select(s => (JsonNode)s)]),
        }, now, now + CodeLifetime, null);

    /// <summary>
    /// Remembered consent (docs/spec/08-agents.md#sign-in): the user's live connection to this client for this resource,
    /// made at this issuer, whose scopes cover everything offered now; null when the consent page must ask. Never for a
    /// device sign-in (its code is confirmed every time), nor for a redirect URI on loopback or an app's own scheme: any
    /// app on the computer can claim those (RFC 8252 section 8.6), so only an https redirect, which the client's host
    /// controls, is trusted without the person looking.
    /// </summary>
    public async Task<AuthorizationRow?> RememberedAsync(PendingConsent pending, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pending);
        var request = pending.Request;
        if (request.Device is not null || !pending.HasAccess || !Uri.TryCreate(request.RedirectUri, UriKind.Absolute, out var redirect) ||
            redirect.Scheme != Uri.UriSchemeHttps || ClientMetadataResolver.IsLoopbackHost(redirect.Host))
        {
            return null;
        }
        await using var session = await storage.BeginReadAsync(cancellationToken).ConfigureAwait(false);
        var connections = await session.Identity.FindConnectionsAsync(pending.User.Id, request.Client.ClientId, request.Audience, clock.GetUtcNow(), cancellationToken)
            .ConfigureAwait(false);
        return connections.FirstOrDefault(c => c.FirstParty == request.FirstParty && c.Issuer == request.Issuer && pending.Offered.All(c.Scopes.Contains));
    }

    /// <summary>
    /// A re-authorization within a connection whose consent covers it: a code under that connection (no new connection,
    /// no consent page) for the scopes asked for now; its tokens carry those scopes, and the connection's end is unchanged.
    /// </summary>
    public async Task<string> ReauthorizeAsync(PendingConsent pending, AuthorizationRow connection, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pending);
        ArgumentNullException.ThrowIfNull(connection);
        var now = clock.GetUtcNow();
        var request = pending.Request;
        var code = Secret();
        return await RetryOnceAsync(async () =>
        {
            await using var session = await storage.BeginAsync(cancellationToken).ConfigureAwait(false);
            await ShareRequestUserAsync(session, pending, cancellationToken).ConfigureAwait(false);
            if (!await session.Identity.DeleteAuthorizationRequestAsync(pending.Id, cancellationToken).ConfigureAwait(false))
            {
                throw new OAuthClientException("invalid_request", new HostMessage("OAuth.Answered"));
            }
            // Locked, so a revoke either waits and then revokes this code too, or went first and the consent is asked again.
            if (await session.Identity.LockAuthorizationAsync(connection.Id, cancellationToken).ConfigureAwait(false) is not { RevokedAt: null } live || live.ExpiresAt <= now)
            {
                throw new OAuthClientException("invalid_request", new HostMessage("OAuth.ConnectionRevoked"));
            }
            await session.Identity.InsertGrantAsync(CodeGrant(code, connection.Id, request, pending.Offered, now), cancellationToken).ConfigureAwait(false);
            await session.CommitAsync(cancellationToken).ConfigureAwait(false);
            return AppendQuery(request.RedirectUri, ("code", code), ("state", request.State), ("iss", request.Issuer));
        }, Busy, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Locks the signed-in user's access (shared) and row (<c>FOR KEY SHARE</c>) before a consent or device decision
    /// deletes its request or writes a connection (the lock order of <see cref="ShareConnectionUserAsync"/>): a deletion
    /// (or a disabling) racing it either waits for the decision (and then revokes the new connection) or went first, and then
    /// there is nobody to approve for.
    /// </summary>
    private static async Task ShareRequestUserAsync(IStorageSession session, PendingConsent pending, CancellationToken cancellationToken)
    {
        await session.Identity.LockUserAccessAsync(pending.User.Id, exclusive: false, cancellationToken).ConfigureAwait(false);
        if (!await session.Identity.ShareUserAsync(pending.User.Id, cancellationToken).ConfigureAwait(false))
        {
            throw new OAuthClientException("access_denied", new HostMessage("OAuth.UserGone"));
        }
        // Read under the locks: whoever disabled the user since the request was checked has revoked what they had then, so
        // nothing new may be made for them now.
        if (await session.Identity.GetUserAsync(pending.User.Id, cancellationToken).ConfigureAwait(false) is { DisabledAt: not null })
        {
            throw new OAuthClientException("access_denied", new HostMessage("Account.Disabled"));
        }
    }

    /// <summary>The user declined (or has no access): where to send the browser with <c>access_denied</c>.</summary>
    public async Task<string> DenyAsync(PendingConsent pending, CancellationToken cancellationToken)
    {
        await using var session = await storage.BeginAsync(cancellationToken).ConfigureAwait(false);
        await session.Identity.DeleteAuthorizationRequestAsync(pending.Id, cancellationToken).ConfigureAwait(false);
        await session.CommitAsync(cancellationToken).ConfigureAwait(false);
        return AppendQuery(pending.Request.RedirectUri, ("error", "access_denied"), ("error_description", "The user declined."), ("state", pending.Request.State), ("iss", pending.Request.Issuer));
    }

    /// <summary>The device flow's grant type (RFC 8628 section 3.4).</summary>
    public const string DeviceCodeGrant = "urn:ietf:params:oauth:grant-type:device_code";

    /// <summary>
    /// The token endpoint: <c>authorization_code</c>, <c>refresh_token</c>, the device flow's <c>device_code</c> (the CLI)
    /// and <c>client_credentials</c> (service clients, authenticated with <paramref name="basic"/> or the form's secret).
    /// </summary>
    public Task<TokenResponse> TokenAsync(string issuer, Func<string, string?> parameter, Func<string, bool> multiple, BasicCredentials? basic, CancellationToken cancellationToken) =>
        multiple("resource")
        ? throw new OAuthException("invalid_target", "Send one resource: a token is bound to a single resource here.")
        : RetryOnceAsync(() => parameter("grant_type") switch
    {
        "authorization_code" => ExchangeCodeAsync(issuer, parameter, cancellationToken),
        "refresh_token" => RefreshAsync(issuer, parameter, cancellationToken),
        DeviceCodeGrant => DeviceTokenAsync(issuer, parameter, cancellationToken),
        "client_credentials" => ClientCredentialsAsync(issuer, parameter, basic, cancellationToken),
        _ => throw new OAuthException("unsupported_grant_type", $"Use grant_type authorization_code, refresh_token, {DeviceCodeGrant} or client_credentials."),
    }, () => new OAuthException("temporarily_unavailable", "The server was busy with a conflicting change (a user or connection changing). Try again.", 503), cancellationToken);

    /// <summary>
    /// Runs a transaction of the authorization server, again once after a deadlock or a serialization failure (a token
    /// request racing a user's deletion, say); when the second attempt fails that way too, the caller gets
    /// <paramref name="busy"/> (an OAuth error, never a 500).
    /// </summary>
    internal async Task<T> RetryOnceAsync<T>(Func<Task<T>> work, Func<Exception> busy, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await work().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OAuthException and not OAuthClientException && (storage.IsTransient(ex) || storage.IsBusy(ex)))
            {
                // A wait that ran out isn't waited for again.
                if (attempt >= 2 || storage.IsBusy(ex))
                {
                    throw busy();
                }
                await Task.Delay(TimeSpan.FromMilliseconds(20 + Random.Shared.Next(30)), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    internal Task RetryOnceAsync(Func<Task> work, Func<Exception> busy, CancellationToken cancellationToken) =>
        RetryOnceAsync(async () =>
        {
            await work().ConfigureAwait(false);
            return true;
        }, busy, cancellationToken);

    /// <summary>The error a consent or device decision shows when it lost to a conflicting change twice.</summary>
    internal static OAuthClientException Busy() => new("temporarily_unavailable", "Something changed at the same time (your user or this request). Start again from the app.");

    /// <summary>
    /// Locks the user a connection belongs to (the shared access lock, then the row <c>FOR KEY SHARE</c>) before
    /// anything of the connection is claimed or written. One lock order everywhere (docs/adr/0022): the user, then the
    /// token lock, then the connection and its grants, then tokens; <c>users.delete</c> and <c>users.disable</c> take
    /// the access lock exclusively and the row <c>FOR UPDATE</c> first too, so a token request racing them either issues
    /// first (and they revoke what it issued) or waits behind the deletion and finds nothing to issue for.
    /// </summary>
    private static async Task<AuthorizationRow> ShareConnectionUserAsync(IStorageSession session, Guid authorizationId, CancellationToken cancellationToken)
    {
        var authorization = await session.Identity.GetAuthorizationAsync(authorizationId, cancellationToken).ConfigureAwait(false)
            ?? throw new OAuthException("invalid_grant", "The connection was revoked or its user deleted. Sign in again.");
        await session.Identity.LockUserAccessAsync(authorization.UserId, exclusive: false, cancellationToken).ConfigureAwait(false);
        if (!await session.Identity.ShareUserAsync(authorization.UserId, cancellationToken).ConfigureAwait(false))
        {
            throw new OAuthException("invalid_grant", "The connection's user no longer exists.");
        }
        return authorization;
    }

    private async Task<TokenResponse> ExchangeCodeAsync(string issuer, Func<string, string?> parameter, CancellationToken cancellationToken)
    {
        var code = parameter("code") ?? throw new OAuthException("invalid_request", "Send the authorization code.");
        var verifier = parameter("code_verifier") ?? throw new OAuthException("invalid_request", "Send the PKCE code_verifier.");
        var clientId = parameter("client_id") ?? throw new OAuthException("invalid_client", "Send the client_id.", 401);
        await using var session = await storage.BeginAsync(cancellationToken).ConfigureAwait(false);
        var grant = await session.Identity.FindGrantAsync(Hash(code), cancellationToken).ConfigureAwait(false);
        if (grant is null || grant.Kind != "code")
        {
            throw new OAuthException("invalid_grant", "The authorization code isn't valid.");
        }
        await ShareConnectionUserAsync(session, grant.AuthorizationId!.Value, cancellationToken).ConfigureAwait(false);
        await session.Operations.LockTokensAsync(cancellationToken).ConfigureAwait(false);
        // Read the clock after the wait: a sign-out or revocation that won the token lock may have set the creator's
        // expiry or left the grant/connection expired meanwhile (docs/spec/09-security.md#identity).
        var now = clock.GetUtcNow();
        if (!await session.Identity.ClaimGrantAsync(grant.TokenHash, now, cancellationToken).ConfigureAwait(false))
        {
            // A code presented twice: someone else may hold it, so the connection it made is revoked (RFC 9700 4.4).
            await RevokeAsync(session, grant.AuthorizationId!.Value, now, cancellationToken).ConfigureAwait(false);
            await session.CommitAsync(cancellationToken).ConfigureAwait(false);
            throw new OAuthException("invalid_grant", "The authorization code was used already; the connection it made is revoked.");
        }
        if (grant.ExpiresAt <= now)
        {
            throw new OAuthException("invalid_grant", "The authorization code has expired.");
        }
        if ((string?)grant.Details["clientId"] != clientId)
        {
            throw new OAuthException("invalid_grant", "The authorization code was issued to another client.");
        }
        // Bound to the issuer it was issued at: the token request comes to the same address (a Host header naming
        // another one gets nothing).
        if ((string?)grant.Details["issuer"] != issuer)
        {
            throw new OAuthException("invalid_grant", "The authorization code was issued by this server at another address (issuer).");
        }
        // OAuth 2.1 section 4.1.3: required when the authorization request carried one, and then identical.
        var redirect = parameter("redirect_uri");
        if (redirect is null ? (bool?)grant.Details["redirectUriSent"] == true : redirect != (string?)grant.Details["redirectUri"])
        {
            throw new OAuthException("invalid_grant", "The redirect_uri is missing or differs from the authorization request's.");
        }
        if (!PkceMatches(verifier, (string)grant.Details["codeChallenge"]!))
        {
            throw new OAuthException("invalid_grant", "The code_verifier doesn't match the code_challenge.");
        }
        if (parameter("resource") is { } resource && AudienceOf(issuer, resource) is var audience && Resources(issuer).GetValueOrDefault(audience ?? "") != (string?)grant.Details["resource"])
        {
            throw new OAuthException("invalid_target", "The resource differs from the authorization request's.");
        }
        var authorization = await session.Identity.GetAuthorizationAsync(grant.AuthorizationId!.Value, cancellationToken).ConfigureAwait(false);
        if (authorization is null || authorization.RevokedAt is not null)
        {
            throw new OAuthException("invalid_grant", "The connection was revoked.");
        }
        var response = await IssueAsync(session, WithScopes(authorization, grant), cancellationToken).ConfigureAwait(false);
        await session.CommitAsync(cancellationToken).ConfigureAwait(false);
        return response;
    }

    private async Task<TokenResponse> RefreshAsync(string issuer, Func<string, string?> parameter, CancellationToken cancellationToken)
    {
        var refresh = parameter("refresh_token") ?? throw new OAuthException("invalid_request", "Send the refresh_token.");
        var clientId = parameter("client_id") ?? throw new OAuthException("invalid_client", "Send the client_id.", 401);
        await using var session = await storage.BeginAsync(cancellationToken).ConfigureAwait(false);
        var grant = await session.Identity.FindGrantAsync(Hash(refresh), cancellationToken).ConfigureAwait(false);
        if (grant is null || grant.Kind != "refresh" || (string?)grant.Details["clientId"] != clientId)
        {
            throw new OAuthException("invalid_grant", "The refresh token isn't valid.");
        }
        await ShareConnectionUserAsync(session, grant.AuthorizationId!.Value, cancellationToken).ConfigureAwait(false);
        await session.Operations.LockTokensAsync(cancellationToken).ConfigureAwait(false);
        // Read the clock after the wait: a revocation that won the token lock may have expired the connection meanwhile.
        var now = clock.GetUtcNow();
        if (!await session.Identity.ClaimGrantAsync(grant.TokenHash, now, cancellationToken).ConfigureAwait(false))
        {
            // A revoke marks every grant of the connection used: that refresh token wasn't just used by a retry.
            if (await session.Identity.GetAuthorizationAsync(grant.AuthorizationId!.Value, cancellationToken).ConfigureAwait(false) is { RevokedAt: not null })
            {
                throw new OAuthException("invalid_grant", "The connection was revoked. Sign in again.");
            }
            // Read used_at again: a concurrent refresh may have claimed the token after the first read (the claim waited
            // for its commit), and that winner's time is what the grace is measured from.
            var claimed = await session.Identity.FindGrantAsync(grant.TokenHash, cancellationToken).ConfigureAwait(false);
            if (claimed?.UsedAt is { } used && now - used <= Options.RefreshReuseGrace)
            {
                throw new OAuthException("invalid_grant", "The refresh token was just used (a retry?). Use the new one it gave.");
            }
            // A rotated refresh token used again: it leaked, so the whole connection goes (RFC 9700 4.14.2).
            await RevokeAsync(session, grant.AuthorizationId!.Value, now, cancellationToken).ConfigureAwait(false);
            await session.CommitAsync(cancellationToken).ConfigureAwait(false);
            throw new OAuthException("invalid_grant", "The refresh token was used already; the connection is revoked. Sign in again.");
        }
        var authorization = await session.Identity.GetAuthorizationAsync(grant.AuthorizationId!.Value, cancellationToken).ConfigureAwait(false);
        if (grant.ExpiresAt <= now || authorization is null || authorization.RevokedAt is not null || authorization.ExpiresAt <= now)
        {
            throw new OAuthException("invalid_grant", "The connection has expired or was revoked. Sign in again.");
        }
        // A connection with no issuer recorded; every later one is bound to its own.
        if (authorization.Issuer is { } bound && bound != issuer)
        {
            throw new OAuthException("invalid_grant", "The refresh token was issued by this server at another address (issuer).");
        }
        if (parameter("resource") is { } resource && AudienceOf(issuer, resource) != authorization.Audience)
        {
            throw new OAuthException("invalid_target", "A refresh token is for its connection's resource only.");
        }
        // Roles that don't count until the person signs in through their provider again don't end the connection: its calls say so.
        if (!(await AccessGrants.LoadAsync(session.Identity, access, authorization.UserId, at: null, cancellationToken).ConfigureAwait(false)).Any)
        {
            throw new OAuthException("invalid_grant", "The user has no access here any more.");
        }
        // Scopes can only narrow on a refresh: from what this refresh token was issued with (a re-authorization within a
        // connection may have asked for fewer than the connection has).
        authorization = WithScopes(authorization, grant);
        if (parameter("scope") is { Length: > 0 } scope)
        {
            var asked = scope.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (asked.FirstOrDefault(s => !authorization.Scopes.Contains(s)) is { } wider)
            {
                throw new OAuthException("invalid_scope", $"A refresh can't add the scope '{wider}'.");
            }
            authorization = authorization with { Scopes = [.. asked.Distinct()] };
        }
        var response = await IssueAsync(session, authorization, cancellationToken).ConfigureAwait(false);
        await session.CommitAsync(cancellationToken).ConfigureAwait(false);
        return response;
    }

    private async Task<TokenResponse> IssueAsync(IStorageSession session, AuthorizationRow authorization, CancellationToken cancellationToken)
    {
        // The first-party CLI's tokens are the person's: their writes go where the person's would (the shared draft), and
        // they may mint the agent token (tokens.create with agent: true), which lives as long as the connection. Whether a
        // connection is the CLI's was decided once, at authorize time, and is never computed from a token request.
        var firstParty = authorization.FirstParty;
        // The user's access lock is held shared and their row FOR KEY SHARE until this commits: a deletion takes the
        // access lock exclusively first, so it waits for token requests in flight, issues no new ones meanwhile, and
        // then removes (or revokes) the token; a token request that got the lock after the deletion finds it gone. The
        // token lock serializes with every revocation: one that waits sees this token; one that won leaves the
        // connection revoked or expired in the fresh read below.
        await session.Identity.LockUserAccessAsync(authorization.UserId, exclusive: false, cancellationToken).ConfigureAwait(false);
        if (!await session.Identity.ShareUserAsync(authorization.UserId, cancellationToken).ConfigureAwait(false))
        {
            throw new OAuthException("invalid_grant", "The connection's user no longer exists.");
        }
        await session.Operations.LockTokensAsync(cancellationToken).ConfigureAwait(false);
        // Read the clock after the waits: sign-out or a revocation that won the token lock may have expired the connection.
        var now = clock.GetUtcNow();
        var live = await session.Identity.GetAuthorizationAsync(authorization.Id, cancellationToken).ConfigureAwait(false);
        if (live is null || live.RevokedAt is not null || live.ExpiresAt <= now)
        {
            throw new OAuthException("invalid_grant", "The connection was revoked or expired. Sign in again.");
        }
        authorization = live with { Scopes = authorization.Scopes };
        var user = await session.Identity.GetUserAsync(authorization.UserId, cancellationToken).ConfigureAwait(false);
        if (user?.DisabledAt is not null)
        {
            throw new OAuthException("invalid_grant", "The connection's user is disabled.");
        }
        var accessToken = TokenKinds.PrefixOf(TokenKinds.OAuth) + Secret();
        var accessExpires = Min(now + Options.AccessTokenLifetime, authorization.ExpiresAt);
        var details = new JsonObject
        {
            ["authorization"] = authorization.Id.ToString(),
            ["clientId"] = authorization.ClientId,
            ["audience"] = authorization.Audience,
            ["userName"] = user?.Name ?? user?.Email,
        };
        TokenUsers.Stamp(details, authorization.UserId, user);
        if (firstParty)
        {
            details["firstParty"] = true;
            details["connectionExpiresAt"] = authorization.ExpiresAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        }
        await session.Operations.InsertTokenAsync(new TokenRow(
            Guid.CreateVersion7(now), TokenKinds.OAuth, OperationExecutor.HashToken(accessToken), accessToken[..10] + "…", authorization.ClientName,
            authorization.UserId, authorization.ClientName, Agent: !firstParty, authorization.Scopes, [], null, details,
            now, new ActorRef(ActorKind.User, authorization.UserId, authorization.ClientName), accessExpires, null, null), cancellationToken).ConfigureAwait(false);
        // A registration whose grant_types leave out refresh_token gets no refresh token (RFC 7591 section 2).
        if (authorization.ClientId.StartsWith(OAuthClients.DynamicPrefix, StringComparison.Ordinal) &&
            (await session.Identity.GetClientAsync(authorization.ClientId, cancellationToken).ConfigureAwait(false))?.Metadata["grant_types"] is JsonArray grants &&
            !grants.Any(g => (string?)g == "refresh_token"))
        {
            return new TokenResponse(accessToken, (int)Math.Max(1, (accessExpires - now).TotalSeconds), null, string.Join(' ', authorization.Scopes));
        }
        var refresh = RefreshPrefix + Secret();
        await session.Identity.InsertGrantAsync(new OAuthGrantRow(Hash(refresh), "refresh", authorization.Id, new JsonObject
        {
            ["clientId"] = authorization.ClientId,
            ["scopes"] = new JsonArray([.. authorization.Scopes.Select(s => (JsonNode)s)]),
        }, now, Min(now + Options.RefreshTokenLifetime, authorization.ExpiresAt), null), cancellationToken).ConfigureAwait(false);
        return new TokenResponse(accessToken, (int)Math.Max(1, (accessExpires - now).TotalSeconds), refresh, string.Join(' ', authorization.Scopes));
    }

    /// <summary>The scopes a code or refresh token was issued with (within the connection's), or the connection's.</summary>
    private static AuthorizationRow WithScopes(AuthorizationRow authorization, OAuthGrantRow grant) =>
        grant.Details["scopes"] is JsonArray scopes
            ? authorization with { Scopes = [.. scopes.Select(s => (string?)s).OfType<string>().Where(authorization.Scopes.Contains)] }
            : authorization;

    /// <summary>Token revocation (RFC 7009): an access token by itself, a refresh token with its whole connection. Unknown tokens are ignored.</summary>
    public async Task RevokeTokenAsync(string? token, string? clientId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(token) || clientId is null)
        {
            throw new OAuthException("invalid_request", "Send the token and the client_id.");
        }
        var now = clock.GetUtcNow();
        await using var session = await storage.BeginAsync(cancellationToken).ConfigureAwait(false);
        if (token.StartsWith(RefreshPrefix, StringComparison.Ordinal))
        {
            if (await session.Identity.FindGrantAsync(Hash(token), cancellationToken).ConfigureAwait(false) is { Kind: "refresh" } grant && (string?)grant.Details["clientId"] == clientId)
            {
                await RevokeAsync(session, grant.AuthorizationId!.Value, now, cancellationToken).ConfigureAwait(false);
            }
        }
        else if (await session.Operations.FindTokenAsync(OperationExecutor.HashToken(token), cancellationToken).ConfigureAwait(false) is { Kind: TokenKinds.OAuth } row &&
            (string?)row.Details["clientId"] == clientId)
        {
            foreach (var hash in await session.Operations.RevokeTokenAsync(row.Id, now, cancellationToken).ConfigureAwait(false))
            {
                tokens.Forget(hash);
            }
            await ChangesetReviews.VoidRevokedAsync(session, Actor.System, now, cancellationToken).ConfigureAwait(false);
        }
        await session.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task RevokeAsync(IStorageSession session, Guid authorizationId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var authorization = await session.Identity.GetAuthorizationAsync(authorizationId, cancellationToken).ConfigureAwait(false);
        foreach (var hash in await session.Identity.RevokeAuthorizationAsync(authorizationId, now, cancellationToken).ConfigureAwait(false))
        {
            tokens.Forget(hash);
        }
        await ChangesetReviews.VoidRevokedAsync(session, Actor.System, now, cancellationToken).ConfigureAwait(false);
        if (authorization is { RevokedAt: null })
        {
            await session.Events.AppendAsync([AuthorizationEvent(EventTypes.AuthorizationRevoked, authorization, now)], cancellationToken).ConfigureAwait(false);
        }
    }

    internal static EventRecord AuthorizationEvent(EventType type, AuthorizationRow authorization, DateTimeOffset now) => new(
        Guid.CreateVersion7(now), type.Name, type.Retention, null, null, new ActorRef(ActorKind.User, authorization.UserId, authorization.ClientName),
        new JsonObject
        {
            ["authorization"] = authorization.Id.ToString(),
            ["user"] = authorization.UserId,
            ["clientId"] = authorization.ClientId,
            ["client"] = authorization.ClientName,
            ["scopes"] = new JsonArray([.. authorization.Scopes.Select(s => (JsonNode)s)]),
            ["audience"] = authorization.Audience,
        }, [], now);

    public static bool PkceMatches(string verifier, string challenge)
    {
        if (!PkcePattern().IsMatch(verifier))
        {
            return false;
        }
        var computed = OperationExecutor.Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(computed), Encoding.ASCII.GetBytes(challenge));
    }

    internal static string AppendQuery(string uri, params (string Name, string? Value)[] parameters)
    {
        var builder = new StringBuilder(uri);
        var separator = uri.Contains('?', StringComparison.Ordinal) ? '&' : '?';
        foreach (var (name, value) in parameters)
        {
            if (value is null)
            {
                continue;
            }
            builder.Append(separator).Append(name).Append('=').Append(Uri.EscapeDataString(value));
            separator = '&';
        }
        return builder.ToString();
    }

    internal static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;

    internal static string Secret() => OperationExecutor.Base64Url(RandomNumberGenerator.GetBytes(32));

    public static byte[] Hash(string secret) => SHA256.HashData(Encoding.UTF8.GetBytes(secret));

    // RFC 7636: 43 to 128 unreserved characters (a S256 challenge is 43 base64url characters).
    [GeneratedRegex(@"^[A-Za-z0-9._~-]{43,128}\z")]
    private static partial Regex PkcePattern();
}

/// <summary>An authorization error the redirect URI may receive (it is known good by then): sent as <c>error</c> and <c>state</c>.</summary>
public sealed class OAuthRedirectException(string redirectUri, string? state, string error, string description) : Exception(description)
{
    public string RedirectUri { get; } = redirectUri;

    public string? State { get; } = state;

    public string Error { get; } = error;
}
