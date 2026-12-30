using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Aronia.Events;
using Aronia.Localization;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Operations.Tokens;
using Aronia.Storage;

namespace Aronia.Identity;

/// <summary>What the device authorization endpoint answers (RFC 8628 section 3.2).</summary>
public sealed record DeviceAuthorization(string DeviceCode, string UserCode, string VerificationUri, string VerificationUriComplete, int ExpiresIn, int Interval);

/// <summary>
/// The rest of the authorization server (M8-B1; docs/spec/08-agents.md#sign-in, 09-security.md#identity): dynamic client
/// registration (RFC 7591) for MCP hosts, the device flow (RFC 8628) for the CLI on a machine without a browser, and the
/// client credentials grant for service clients.
/// </summary>
public sealed partial class AuthorizationServer
{
    /// <summary>The user code's alphabet: consonants only (no vowels, so no words; no look-alike digits), RFC 8628 section 6.1.</summary>
    private const string UserCodeAlphabet = "BCDFGHJKLMNPQRSTVWXZ";

    private const int UserCodeLength = 8;

    /// <summary>How often a device may poll, in seconds (each <c>slow_down</c> adds five).</summary>
    public const int DeviceInterval = 5;

    /// <summary>Device sign-ins started from one IP address per hour.</summary>
    private const int DeviceStartsPerIp = 30;

    /// <summary>User codes tried from one IP address per 15 minutes (a code has 20^8, about 2.6 × 10^10, values).</summary>
    private const int UserCodeAttemptsPerIp = 20;

    // Registration (RFC 7591).

    /// <summary>
    /// Registers a public client (<c>POST /oauth/register</c>): its metadata validated strictly, its redirect URIs on loopback
    /// or the allow-list, at most <see cref="AroniaRegistrationOptions.PerIpPerHour"/> registrations per IP address an hour
    /// and <see cref="AroniaRegistrationOptions.MaxUnused"/> unused ones in all; it expires after
    /// <see cref="AroniaRegistrationOptions.UnusedLifetime"/> unless someone connects it. No registration access token is
    /// issued (RFC 7592's management isn't offered): a client that needs other metadata registers again.
    /// </summary>
    public async Task<JsonObject> RegisterAsync(JsonObject body, string? ip, CancellationToken cancellationToken)
    {
        var registration = Options.Registration;
        if (!registration.Enabled)
        {
            throw new OAuthException("invalid_request", "Dynamic client registration is off here: use a Client ID Metadata Document as the client_id.", 404);
        }
        var (name, metadata) = ClientMetadataResolver.ValidateRegistration(body, registration.RedirectHosts, SupportedScopes);
        var now = Clock.GetUtcNow();
        var network = NetworkOf(ip);
        await using var session = await Storage.BeginAsync(cancellationToken).ConfigureAwait(false);
        if (network is not null && await session.Identity.HitThrottleAsync("register-ip:" + network, now, TimeSpan.FromHours(1), cancellationToken).ConfigureAwait(false) > registration.PerIpPerHour)
        {
            await session.CommitAsync(cancellationToken).ConfigureAwait(false);
            throw new OAuthException("invalid_request", "Too many clients registered from here in the last hour. Try again later.", 429);
        }
        if (network is not null && await session.Identity.CountUnusedClientsFromAsync(network, now, cancellationToken).ConfigureAwait(false) >= registration.MaxUnusedPerNetwork)
        {
            await session.CommitAsync(cancellationToken).ConfigureAwait(false);
            throw new OAuthException("invalid_request", "Too many clients registered from here haven't connected yet. Connect one of them, or try again tomorrow.", 429);
        }
        await session.Identity.LockRegistrationsAsync(cancellationToken).ConfigureAwait(false);
        if (await session.Identity.CountUnusedClientsAsync(now, cancellationToken).ConfigureAwait(false) >= registration.MaxUnused &&
            !await session.Identity.EvictUnusedClientAsync(now, cancellationToken).ConfigureAwait(false))
        {
            // Full of unused registrations: one makes room (a client registers when it connects, so a real one is used
            // within minutes): the oldest from the network holding the most, never one someone is signing in with right
            // now (a live authorization request); unless none can go.
            await session.CommitAsync(cancellationToken).ConfigureAwait(false);
            throw new OAuthException("invalid_request", "Too many registered clients here haven't connected yet. Try again later.", 503);
        }
        var row = new ClientRow(OAuthClients.NewId(OAuthClients.Dynamic), OAuthClients.Dynamic, name, metadata, [], [], now, null)
        {
            ExpiresAt = now + registration.UnusedLifetime,
            RegisteredFrom = network,
        };
        await session.Identity.InsertClientAsync(row, cancellationToken).ConfigureAwait(false);
        await session.Events.AppendAsync([new EventRecord(Guid.CreateVersion7(now), EventTypes.ClientRegistered.Name, EventTypes.ClientRegistered.Retention, null, null,
            new ActorRef(ActorKind.System, "oauth:registration", name), System.Text.Json.JsonSerializer.SerializeToNode(ClientPayload.From(row), Json.AroniaJson.Context.ClientPayload)!.AsObject(),
            [], now)], cancellationToken).ConfigureAwait(false);
        await session.CommitAsync(cancellationToken).ConfigureAwait(false);
        var response = new JsonObject
        {
            ["client_id"] = row.Id,
            ["client_id_issued_at"] = now.ToUnixTimeSeconds(),
            ["client_name"] = name,
            ["token_endpoint_auth_method"] = "none",
            ["response_types"] = new JsonArray("code"),
        };
        foreach (var (key, value) in metadata)
        {
            response[key] = value?.DeepClone();
        }
        return response;
    }

    /// <summary>
    /// The network an address belongs to, for per-IP throttles and caps: an IPv4 address itself (also when written as an
    /// IPv4-mapped IPv6 address), an IPv6 address's /64 (one subscriber gets a whole /64, so keying on full addresses
    /// would let them use as many keys as they like). Null for no address; an unparsable one is kept as it is.
    /// </summary>
    public static string? NetworkOf(string? ip) => Aronia.RateLimits.ClientNetwork.Of(ip);

    // The device flow (RFC 8628).

    /// <summary>
    /// The device authorization endpoint (<c>POST /oauth/device_authorization</c>), for the host's own CLI only (a device
    /// code can be phished, so it is offered to no other client): a device code to poll with, and a user code the person
    /// enters at <c>{issuer}/oauth/device</c> after signing in. Like the browser sign-in, the CLI gets the Authoring API only.
    /// </summary>
    public async Task<DeviceAuthorization> DeviceAuthorizeAsync(string issuer, Func<string, string?> parameter, Func<string, bool> multiple, string? ip,
        CancellationToken cancellationToken)
    {
        var clientId = parameter("client_id") ?? throw new OAuthException("invalid_client", "Send the client_id.", 401);
        if (clientId != CliClientId(issuer))
        {
            throw new OAuthException("unauthorized_client", $"The device flow is for the Aronia CLI ({CliClientId(issuer)}) only: run aronia login --device.");
        }
        if (multiple("resource") || (parameter("resource") is { } resource && AudienceOf(issuer, resource) != TokenAudiences.Authoring))
        {
            throw new OAuthException("invalid_target", $"The Aronia CLI signs in for the Authoring API only ({issuer}{AuthoringPath}).");
        }
        var requested = parameter("scope") is { Length: > 0 } scope ? scope.Split(' ', StringSplitOptions.RemoveEmptyEntries).Distinct().ToList() : [.. DefaultScopes];
        if (requested.FirstOrDefault(s => !CliScopes.Contains(s)) is { } unknown)
        {
            throw new OAuthException("invalid_scope", $"The scope '{unknown}' isn't offered. Scopes: {string.Join(' ', CliScopes)}.");
        }
        if (!requested.Contains(Scopes.ContentRead))
        {
            requested.Insert(0, Scopes.ContentRead);
        }
        var now = Clock.GetUtcNow();
        await using var session = await Storage.BeginAsync(cancellationToken).ConfigureAwait(false);
        if (ip is not null && await session.Identity.HitThrottleAsync("device-ip:" + NetworkOf(ip), now, TimeSpan.FromHours(1), cancellationToken).ConfigureAwait(false) > DeviceStartsPerIp)
        {
            await session.CommitAsync(cancellationToken).ConfigureAwait(false);
            throw new OAuthException("slow_down", "Too many device sign-ins from here in the last hour. Try again later.", 429);
        }
        string userCode;
        do
        {
            userCode = string.Create(UserCodeLength, 0, static (chars, _) =>
            {
                for (var i = 0; i < chars.Length; i++)
                {
                    chars[i] = UserCodeAlphabet[RandomNumberGenerator.GetInt32(UserCodeAlphabet.Length)];
                }
            });
        }
        while (await session.Identity.FindDeviceGrantAsync(Hash(userCode), cancellationToken).ConfigureAwait(false) is not null);
        var deviceCode = Secret();
        await session.Identity.InsertGrantAsync(new OAuthGrantRow(Hash(deviceCode), "device", null, new JsonObject
        {
            ["clientId"] = clientId,
            ["scopes"] = new JsonArray([.. requested.Select(s => (JsonNode)s)]),
            ["audience"] = TokenAudiences.Authoring,
            ["resource"] = Resources(issuer)[TokenAudiences.Authoring],
            ["issuer"] = issuer,
            ["interval"] = DeviceInterval,
            ["state"] = "pending",
        }, now, now + Options.DeviceCodeLifetime, null) { UserCodeHash = Hash(userCode) }, cancellationToken).ConfigureAwait(false);
        await session.CommitAsync(cancellationToken).ConfigureAwait(false);
        var shown = FormatUserCode(userCode);
        return new DeviceAuthorization(deviceCode, shown, issuer + "/oauth/device", issuer + "/oauth/device?user_code=" + shown, (int)Options.DeviceCodeLifetime.TotalSeconds,
            DeviceInterval);
    }

    /// <summary>A user code as typed: letters only, upper case (dashes, spaces and case don't matter).</summary>
    public static string NormalizeUserCode(string? code) =>
        new([.. (code ?? "").ToUpperInvariant().Where(c => UserCodeAlphabet.Contains(c, StringComparison.Ordinal))]);

    public static string FormatUserCode(string code) => code.Length == UserCodeLength ? $"{code[..4]}-{code[4..]}" : code;

    /// <summary>
    /// The person entered a user code on the device page: throttled per IP address; a pending, unexpired code made at this
    /// issuer starts an authorization request for it (then the sign-in page and the consent page, which shows the code
    /// again to compare with the terminal). Returns the request and the browser's binding, as <see cref="BeginAsync"/> does.
    /// </summary>
    public async Task<(Guid Id, string Binding)> BeginDeviceAsync(string issuer, string? userCode, string? ip, CancellationToken cancellationToken)
    {
        var code = NormalizeUserCode(userCode);
        var now = Clock.GetUtcNow();
        AuthorizeRequest request;
        await using (var session = await Storage.BeginAsync(cancellationToken).ConfigureAwait(false))
        {
            if (ip is not null && await session.Identity.HitThrottleAsync("device-code-ip:" + NetworkOf(ip), now, TimeSpan.FromMinutes(15), cancellationToken).ConfigureAwait(false) > UserCodeAttemptsPerIp)
            {
                await session.CommitAsync(cancellationToken).ConfigureAwait(false);
                throw new OAuthClientException("slow_down", new HostMessage("OAuth.CodeThrottled"));
            }
            var grant = code.Length == UserCodeLength ? await session.Identity.FindDeviceGrantAsync(Hash(code), cancellationToken).ConfigureAwait(false) : null;
            await session.CommitAsync(cancellationToken).ConfigureAwait(false);
            if (grant is null || grant.ExpiresAt <= now || grant.UsedAt is not null || (string?)grant.Details["state"] != "pending" || (string?)grant.Details["issuer"] != issuer)
            {
                throw new OAuthClientException("invalid_request", new HostMessage("OAuth.CodeInvalid"));
            }
            request = new AuthorizeRequest(CliClient(issuer), "", null, "", [.. grant.Details["scopes"]!.AsArray().Select(s => (string)s!)], TokenAudiences.Authoring,
                Resources(issuer)[TokenAudiences.Authoring], issuer, FirstParty: true, RedirectUriSent: false, Convert.ToBase64String(grant.TokenHash), FormatUserCode(code));
        }
        return await BeginAsync(request, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The person approved a device sign-in on the consent page: the connection (the CLI's, first party) is recorded and the
    /// device grant bound to it, once; the CLI's next poll gets its tokens.
    /// </summary>
    public async Task ApproveDeviceAsync(PendingConsent pending, IReadOnlyCollection<string> chosen, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pending);
        if (!(await Accounts.AccessOfAsync(pending.User.Id, cancellationToken).ConfigureAwait(false)).Any)
        {
            throw new OAuthClientException("access_denied", new HostMessage("OAuth.NoRole", pending.User.Id));
        }
        var request = pending.Request;
        var scopes = pending.Offered.Where(s => s == Scopes.ContentRead || chosen.Contains(s)).ToList();
        var now = Clock.GetUtcNow();
        var authorization = new AuthorizationRow(Guid.CreateVersion7(now), pending.User.Id, request.Client.ClientId, CliClientName, scopes, request.Audience,
            now, now + Options.MaxConnectionLifetime, null, request.Issuer, FirstParty: true);
        await RetryOnceAsync(async () =>
        {
            await using var session = await Storage.BeginAsync(cancellationToken).ConfigureAwait(false);
            await ShareRequestUserAsync(session, pending, cancellationToken).ConfigureAwait(false);
            var grant = await TakeDeviceRequestAsync(session, pending, now, cancellationToken).ConfigureAwait(false);
            await session.Identity.InsertAuthorizationAsync(authorization, cancellationToken).ConfigureAwait(false);
            var details = (JsonObject)grant.Details.DeepClone();
            details["state"] = "approved";
            details["scopes"] = new JsonArray([.. scopes.Select(s => (JsonNode)s)]);
            await session.Identity.UpdateGrantAsync(grant.TokenHash, authorization.Id, details, cancellationToken).ConfigureAwait(false);
            await session.Events.AppendAsync([AuthorizationEvent(EventTypes.AuthorizationCreated, authorization, now)], cancellationToken).ConfigureAwait(false);
            await session.CommitAsync(cancellationToken).ConfigureAwait(false);
        }, Busy, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The person declined a device sign-in: the CLI's next poll gets <c>access_denied</c>.</summary>
    public async Task DenyDeviceAsync(PendingConsent pending, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pending);
        var now = Clock.GetUtcNow();
        await using var session = await Storage.BeginAsync(cancellationToken).ConfigureAwait(false);
        var grant = await TakeDeviceRequestAsync(session, pending, now, cancellationToken).ConfigureAwait(false);
        var details = (JsonObject)grant.Details.DeepClone();
        details["state"] = "denied";
        await session.Identity.UpdateGrantAsync(grant.TokenHash, null, details, cancellationToken).ConfigureAwait(false);
        await session.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<OAuthGrantRow> TakeDeviceRequestAsync(IStorageSession session, PendingConsent pending, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (!await session.Identity.DeleteAuthorizationRequestAsync(pending.Id, cancellationToken).ConfigureAwait(false))
        {
            throw new OAuthClientException("invalid_request", new HostMessage("OAuth.Answered"));
        }
        var grant = await session.Identity.LockGrantAsync(Convert.FromBase64String(pending.Request.Device!), cancellationToken).ConfigureAwait(false);
        if (grant is not { Kind: "device", UsedAt: null, AuthorizationId: null } || grant.ExpiresAt <= now || (string?)grant.Details["state"] != "pending")
        {
            throw new OAuthClientException("invalid_request", new HostMessage("OAuth.CodeAnswered"));
        }
        return grant;
    }

    /// <summary>
    /// The CLI polls with its device code (RFC 8628 section 3.4): <c>authorization_pending</c> until the person decides,
    /// <c>slow_down</c> (and five seconds more between polls) when it polls sooner than its interval, <c>expired_token</c>
    /// after the code's lifetime, <c>access_denied</c> when declined; once approved, the connection's tokens, once. A device
    /// code presented again after that revokes the connection, as a code presented twice does.
    /// </summary>
    private async Task<TokenResponse> DeviceTokenAsync(string issuer, Func<string, string?> parameter, CancellationToken cancellationToken)
    {
        var deviceCode = parameter("device_code") ?? throw new OAuthException("invalid_request", "Send the device_code.");
        var clientId = parameter("client_id") ?? throw new OAuthException("invalid_client", "Send the client_id.", 401);
        await using var session = await Storage.BeginAsync(cancellationToken).ConfigureAwait(false);
        // An approved code belongs to a connection: its user's row is locked before the grant (the lock order of
        // users.delete and users.disable, which lock the user and then revoke the connection's grants).
        var sharedUser = false;
        if (await session.Identity.FindGrantAsync(Hash(deviceCode), cancellationToken).ConfigureAwait(false) is { AuthorizationId: { } connection })
        {
            await ShareConnectionUserAsync(session, connection, cancellationToken).ConfigureAwait(false);
            sharedUser = true;
        }
        await session.Operations.LockTokensAsync(cancellationToken).ConfigureAwait(false);
        var grant = await session.Identity.LockGrantAsync(Hash(deviceCode), cancellationToken).ConfigureAwait(false);
        // Read the clock after the waits: sign-out or a revocation that won the token lock may have expired the grant
        // or its connection meanwhile.
        var now = Clock.GetUtcNow();
        if (grant is null || grant.Kind != "device" || (string?)grant.Details["clientId"] != clientId || (string?)grant.Details["issuer"] != issuer)
        {
            throw new OAuthException("invalid_grant", "The device code isn't valid.");
        }
        if (grant.UsedAt is not null)
        {
            if (grant.AuthorizationId is { } used)
            {
                await RevokeAsync(session, used, now, cancellationToken).ConfigureAwait(false);
                await session.CommitAsync(cancellationToken).ConfigureAwait(false);
                throw new OAuthException("invalid_grant", "The device code was used already; the connection it made is revoked.");
            }
            throw new OAuthException("invalid_grant", "The device code was used already.");
        }
        if (grant.ExpiresAt <= now)
        {
            throw new OAuthException("expired_token", "The device code has expired: run aronia login --device again.");
        }
        var details = (JsonObject)grant.Details.DeepClone();
        switch ((string?)details["state"])
        {
            case "denied":
                await session.Identity.ClaimGrantAsync(grant.TokenHash, now, cancellationToken).ConfigureAwait(false);
                await session.CommitAsync(cancellationToken).ConfigureAwait(false);
                throw new OAuthException("access_denied", "The sign-in was declined.");
            case "approved" when grant.AuthorizationId is { } id && !sharedUser:
                // Approved between the first read and the lock: the user wasn't locked first, so this poll issues nothing
                // (the lock order holds) and the next one does.
                throw new OAuthException("authorization_pending", "Waiting for the person to enter the code and approve.");
            case "approved" when grant.AuthorizationId is { } id:
                await session.Identity.ClaimGrantAsync(grant.TokenHash, now, cancellationToken).ConfigureAwait(false);
                var authorization = await session.Identity.GetAuthorizationAsync(id, cancellationToken).ConfigureAwait(false);
                if (authorization is null || authorization.RevokedAt is not null || authorization.ExpiresAt <= now)
                {
                    throw new OAuthException("invalid_grant", "The connection was revoked.");
                }
                var response = await IssueAsync(session, authorization, cancellationToken).ConfigureAwait(false);
                await session.CommitAsync(cancellationToken).ConfigureAwait(false);
                return response;
            default:
                var interval = (int?)details["interval"] ?? DeviceInterval;
                var polled = (string?)details["polledAt"] is { } at ? DateTimeOffset.Parse(at, CultureInfo.InvariantCulture) : (DateTimeOffset?)null;
                details["polledAt"] = now.ToString("O", CultureInfo.InvariantCulture);
                var tooSoon = polled is { } last && now - last < TimeSpan.FromSeconds(interval);
                if (tooSoon)
                {
                    details["interval"] = interval + 5;
                }
                await session.Identity.UpdateGrantAsync(grant.TokenHash, null, details, cancellationToken).ConfigureAwait(false);
                await session.CommitAsync(cancellationToken).ConfigureAwait(false);
                throw tooSoon
                    ? new OAuthException("slow_down", $"Polling too often: wait {interval + 5} seconds between polls.")
                    : new OAuthException("authorization_pending", "Waiting for the person to enter the code and approve.");
        }
    }

    // Client credentials (service clients).

    /// <summary>
    /// The client credentials grant (RFC 6749 section 4.4) for a service client registered by an administrator
    /// (<c>clients.create</c>): authenticated with its secret (<c>client_secret_basic</c>, or <c>client_secret_post</c>; one,
    /// not both), it gets an access token (<c>aro_</c>, no refresh token) for the Authoring API acting as a service with the
    /// client's roles, narrowed by the scopes asked for within the client's.
    /// </summary>
    /// <summary>A service client's access token's details: its client and audience, and whether the local developer registered the client.</summary>
    private static JsonObject ServiceTokenDetails(ClientRow client)
    {
        var details = new JsonObject { ["clientId"] = client.Id, ["audience"] = TokenAudiences.Authoring };
        if (LocalDeveloperCredentials.Made(client))
        {
            LocalDeveloperCredentials.Stamp(details);
        }
        return details;
    }

    private async Task<TokenResponse> ClientCredentialsAsync(string issuer, Func<string, string?> parameter, BasicCredentials? basic, CancellationToken cancellationToken)
    {
        var posted = parameter("client_secret");
        if (basic is not null && (posted is not null || (parameter("client_id") is { } formId && formId != basic.ClientId)))
        {
            throw new OAuthException("invalid_request", "Authenticate the client one way: the Authorization header (client_secret_basic) or the form (client_secret_post).");
        }
        var clientId = basic?.ClientId ?? parameter("client_id");
        var secret = basic?.Secret ?? posted;
        if (clientId is null || secret is null)
        {
            throw new OAuthException("invalid_client", "Send the client's id and secret (client_secret_basic or client_secret_post).", 401);
        }
        if (parameter("resource") is { } resource && AudienceOf(issuer, resource) != TokenAudiences.Authoring)
        {
            throw new OAuthException("invalid_target", $"A service client's tokens are for the Authoring API only ({issuer}{AuthoringPath}).");
        }
        await using var session = await Storage.BeginAsync(cancellationToken).ConfigureAwait(false);
        // Serializes with client rotation/deletion and token revocation before reading the secret's client.
        await session.Operations.LockTokensAsync(cancellationToken).ConfigureAwait(false);
        // Read the clock after the wait: a client rotated or deleted meanwhile is read fresh below, and an expiry or
        // timestamp never predates the lock acquisition.
        var now = Clock.GetUtcNow();
        var client = clientId.Length <= 64 ? await session.Identity.GetClientAsync(clientId, cancellationToken).ConfigureAwait(false) : null;
        if (client is null || !OAuthClients.SecretMatches(client, secret))
        {
            throw new OAuthException("invalid_client", "The client's id or secret isn't right.", 401);
        }
        var scopes = client.Scopes.ToList();
        if (parameter("scope") is { Length: > 0 } scope)
        {
            var asked = scope.Split(' ', StringSplitOptions.RemoveEmptyEntries).Distinct().ToList();
            if (asked.FirstOrDefault(s => !client.Scopes.Contains(s)) is { } wider)
            {
                throw new OAuthException("invalid_scope", $"The client may not have the scope '{wider}'. Its scopes: {string.Join(' ', client.Scopes)}.");
            }
            scopes = asked;
        }
        var accessToken = TokenKinds.PrefixOf(TokenKinds.OAuth) + Secret();
        var expires = now + Options.AccessTokenLifetime;
        await session.Operations.InsertTokenAsync(new TokenRow(
            Guid.CreateVersion7(now), TokenKinds.OAuth, OperationExecutor.HashToken(accessToken), accessToken[..10] + "…", client.Name, null, client.Name, Agent: OAuthClients.IsAgent(client),
            scopes, client.Roles, null, ServiceTokenDetails(client), now,
            new ActorRef(ActorKind.Service, OAuthClients.ActorId(client.Id), client.Name), expires, null, null), cancellationToken).ConfigureAwait(false);
        if (client.LastUsedAt is not { } last || now - last > TimeSpan.FromMinutes(1))
        {
            await session.Identity.UseClientAsync(client.Id, now, null, cancellationToken).ConfigureAwait(false);
        }
        await session.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new TokenResponse(accessToken, (int)Options.AccessTokenLifetime.TotalSeconds, null, string.Join(' ', scopes));
    }
}

/// <summary>
/// <c>oauth.registrations</c> (docs/spec/08-agents.md#sign-in): removes dynamically registered clients past their end (a
/// day after registering when nobody connected them, else their longest connection's end) that have no live connection,
/// every hour. Not destructive: a client past its end can't be used any more (it registers again). Added by <c>AddIdentity()</c>.
/// </summary>
public sealed class ClientRegistrationsJob : Aronia.Jobs.IJob
{
    public const string Name = "oauth.registrations";

    public static Aronia.Jobs.JobDefinition Definition => new(Name, "1h")
    {
        Description = "Remove dynamically registered OAuth clients that expired unused (or whose connections all ended).",
        Timeout = TimeSpan.FromMinutes(2),
    };

    public async Task<JsonNode?> RunAsync(Aronia.Jobs.JobContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        await using var session = await context.Storage.BeginAsync(cancellationToken).ConfigureAwait(false);
        // Serializes with approvals that check a registered client under the token lock.
        await session.Operations.LockTokensAsync(cancellationToken).ConfigureAwait(false);
        var removed = await session.Identity.PruneClientsAsync(context.Clock.GetUtcNow(), cancellationToken).ConfigureAwait(false);
        await session.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new JsonObject { ["removed"] = removed };
    }
}
