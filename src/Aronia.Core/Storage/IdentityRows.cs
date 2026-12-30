using System.Text.Json.Nodes;

namespace Aronia.Storage;

/// <summary>
/// An Aronia user: signed in through an identity provider, or a built-in user (invited by email, signing in with a
/// passkey or a password). The id is what grants are keyed by: the lower-cased email, or a provider's subject without a
/// trusted one. Invited until they first sign in; disabled users sign in nowhere.
/// </summary>
public sealed record UserRow(string Id, string? Email, string? Name, DateTimeOffset CreatedAt, DateTimeOffset? LastSignInAt)
{
    public DateTimeOffset? InvitedAt { get; init; }

    public Operations.ActorRef? InvitedBy { get; init; }

    public DateTimeOffset? DisabledAt { get; init; }

    /// <summary>The person's language for the host's pages and emails (<see cref="Operations.Users.UiLanguages"/>), or null for none chosen.</summary>
    public string? Language { get; init; }
}

/// <summary>A role granted to a user in storage: <c>assigned</c> by hand, or <c>provider:{name}</c> from an identity provider's claims.</summary>
public sealed record UserGrantRow(string UserId, string Role, string Source, DateTimeOffset CreatedAt)
{
    /// <summary>Who stored it (null: Aronia itself, an identity provider's claims, or not known).</summary>
    public Operations.ActorRef? GrantedBy { get; init; }

    /// <summary>
    /// The local developer, or a credential made through it, stored it: it applies on a development host only
    /// (docs/spec/09-security.md#identity), until someone else grants the role again.
    /// </summary>
    public bool LocalDeveloper { get; init; }

    /// <summary>For an identity provider's: when the person last signed in through it and it gave them the role. Null for one made by hand.</summary>
    public DateTimeOffset? ConfirmedAt { get; init; }

    /// <summary>What the grant is limited to (docs/spec/09-security.md#grant-limits-m21); none by default.</summary>
    public Operations.Access.GrantLimits Limits { get; init; } = Operations.Access.GrantLimits.None;
}

/// <summary>How a user signs in, as listed: passkeys, whether a password is set, and the identity providers linked.</summary>
public sealed record UserSignInMethods(int Passkeys, bool Password, IReadOnlyList<string> Providers);

/// <summary>A passkey (WebAuthn credential) as stored: what ASP.NET Core Identity's <c>UserPasskeyInfo</c> holds.</summary>
public sealed record PasskeyRow(
    byte[] CredentialId, string UserId, string? Name, byte[] PublicKey, long SignCount, IReadOnlyList<string> Transports, bool UserVerified,
    bool BackupEligible, bool BackedUp, byte[] AttestationObject, byte[] ClientDataJson, DateTimeOffset CreatedAt, DateTimeOffset? LastUsedAt);

/// <summary>A user's password hash and lockout state.</summary>
public sealed record UserSecretRow(string UserId, string? PasswordHash, int FailedAttempts, DateTimeOffset? LockedUntil, DateTimeOffset UpdatedAt);

/// <summary>An invitation or recovery link (by the hash of its secret): expiring, used once.</summary>
public sealed record UserLinkRow(
    byte[] TokenHash, string Kind, string UserId, string Email, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt, DateTimeOffset? UsedAt, Operations.ActorRef? CreatedBy)
{
    /// <summary>The local developer, or a credential made through it, sent this invitation: it can be accepted on a development host only.</summary>
    public bool LocalDeveloper { get; init; }
}

/// <summary>
/// A queued account email (the <c>users.recovery</c> job handles it outside the request or operation): a recovery link
/// someone asked for at the sign-in pages at <paramref name="BaseUrl"/>, or an invitation or administrator recovery link
/// (<see cref="Kind"/>, <see cref="UserId"/>, ...) an operation queued so its email goes out after commit, never for a write
/// that rolled back. A link is made by the job from these details, so no secret is kept here.
/// </summary>
public sealed record RecoveryRequestRow(Guid Id, string Email, string BaseUrl, DateTimeOffset RequestedAt)
{
    /// <summary><c>recovery</c> (asked for on the recovery page), <c>invitation</c>, <c>invitationProvider</c> or <c>adminRecovery</c>.</summary>
    public string Kind { get; init; } = "recovery";

    /// <summary>The user the link (or OIDC-only invitation) is for; null for a recovery page request (found by its address).</summary>
    public string? UserId { get; init; }

    /// <summary>The person's name as the email greets them (when known).</summary>
    public string? Name { get; init; }

    /// <summary>The language the email goes out in (the invitation's, the person's preference).</summary>
    public string? Language { get; init; }

    /// <summary>When the link expires (null for an OIDC-only invitation, which carries no link).</summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>The administrator the email names as having invited or made the link for the person.</summary>
    public string? ActorName { get; init; }

    /// <summary>Who made the link (kept on <c>user_links.created_by</c>).</summary>
    public Operations.ActorRef? CreatedBy { get; init; }

    /// <summary>The local developer (or a credential made through it) queued it: the link works on a development host only.</summary>
    public bool LocalDeveloper { get; init; }
}

/// <summary>A browser on an invitation or recovery page: its binding, CSRF value and passkey ceremony state.</summary>
public sealed record UserFlowRow(Guid Id, string Kind, byte[] BindingHash, byte[] LinkHash, string Csrf, string? Ceremony, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt);

/// <summary>A sign-in on the host's own pages: how (<c>passkey</c>, <c>password</c>, <c>oidc:{provider}</c>, <c>local</c>) and when.</summary>
public sealed record UserSessionRow(
    Guid Id, string UserId, byte[] SecretHash, string Method, DateTimeOffset AuthenticatedAt, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt, DateTimeOffset? RevokedAt)
{
    /// <summary>
    /// The session's last step-up (docs/spec/09-security.md#approvals): a passkey sign-in (user verification is always
    /// required), the identity provider's multi-factor sign-in, or the local developer in development, at sign-in or
    /// again on the step-up page. Approving needs one within <c>Aronia:Approvals:StepUpWindow</c>.
    /// </summary>
    public DateTimeOffset? SteppedUpAt { get; init; }

    /// <summary>How the session last stepped up: <c>passkey</c>, <c>oidc:{provider}</c> or <c>local</c>.</summary>
    public string? StepUpMethod { get; init; }

    /// <summary>The passkey (its credential id) the session was started with; null for another method, and for a passkey session from before it was recorded.</summary>
    public byte[]? Passkey { get; init; }

    /// <summary>The passkey the session last stepped up with, likewise.</summary>
    public byte[]? StepUpPasskey { get; init; }

    /// <summary>
    /// Whether the session was started with a passkey, for ending it with the passkey
    /// (docs/spec/09-security.md#identity). One that doesn't tell which passkey is taken for every one's.
    /// </summary>
    public bool StartedWith(byte[] credentialId) => Method == "passkey" && (Passkey is null || Passkey.AsSpan().SequenceEqual(credentialId));
}

/// <summary>What revoking a user's access revoked: the tokens' hashes (to drop from caches) and the connections.</summary>
public sealed record RevokedAccess(IReadOnlyList<byte[]> TokenHashes, IReadOnlyList<AuthorizationRow> Authorizations, int Sessions);

/// <summary>
/// What revoking every credential of a restored copy revoked (<c>environment.adopt</c>): the tokens' hashes (to drop from
/// caches), and how many connections, sessions, service client secrets and unused invitation and recovery links.
/// </summary>
public sealed record RevokedCredentials(IReadOnlyList<byte[]> TokenHashes, int Connections, int Sessions, int ClientSecrets, int Links);

/// <summary>A Client ID Metadata Document as fetched, until it expires.</summary>
public sealed record ClientMetadataRow(string ClientId, JsonObject Document, DateTimeOffset FetchedAt, DateTimeOffset ExpiresAt);

/// <summary>
/// A user's consent to an OAuth client for scopes on one resource (a connection): made at <paramref name="Issuer"/> (its
/// refresh tokens work there only; null for connections made before it was recorded), and <paramref name="FirstParty"/>
/// when its client is the host's own CLI (decided at authorize time).
/// </summary>
public sealed record AuthorizationRow(
    Guid Id, string UserId, string ClientId, string ClientName, IReadOnlyList<string> Scopes, string Audience,
    DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt, DateTimeOffset? RevokedAt, string? Issuer, bool FirstParty);

/// <summary>An authorization request waiting for its user's sign-in and consent (and a passkey sign-in's ceremony state meanwhile).</summary>
public sealed record AuthorizationRequestRow(
    Guid Id, byte[] BindingHash, JsonObject Request, string? UserId, string Csrf, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt)
{
    public string? Ceremony { get; init; }
}

/// <summary>
/// An authorization code, refresh token or device code (by the hash of its secret), used once. A device grant has no
/// connection until its user approves it, and is found by its user code's hash.
/// </summary>
public sealed record OAuthGrantRow(
    byte[] TokenHash, string Kind, Guid? AuthorizationId, JsonObject Details, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt, DateTimeOffset? UsedAt)
{
    public byte[]? UserCodeHash { get; init; }
}

/// <summary>
/// A registered OAuth client (docs/spec/09-security.md#identity): <c>dynamic</c>, an MCP host that registered itself
/// (RFC 7591; <paramref name="Metadata"/> is what it registered), or <c>service</c>, a confidential client an
/// administrator registered for CI or a service (a hashed secret; its tokens act with <paramref name="Roles"/>, narrowed
/// by <paramref name="Scopes"/>).
/// </summary>
public sealed record ClientRow(
    string Id, string Kind, string Name, JsonObject Metadata, IReadOnlyList<string> Roles, IReadOnlyList<string> Scopes, DateTimeOffset CreatedAt, Operations.ActorRef? CreatedBy)
{
    public byte[]? SecretHash { get; init; }

    /// <summary>The secret's prefix and first characters, as lists show it.</summary>
    public string? SecretDisplay { get; init; }

    public DateTimeOffset? SecretRotatedAt { get; init; }

    public DateTimeOffset? LastUsedAt { get; init; }

    /// <summary>A dynamic client's end: a day after registration until it is used, then its longest connection's end.</summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>The network a dynamic registration came from (an IPv4 address, or an IPv6 /64), for the per-network cap on unused ones.</summary>
    public string? RegisteredFrom { get; init; }
}

/// <summary>A connection as listed: the authorization, and when one of its tokens was last used.</summary>
public sealed record ConnectionRow(AuthorizationRow Authorization, DateTimeOffset? LastUsedAt);

/// <summary>Users, OAuth clients' metadata, authorizations and their grants (docs/spec/05-storage.md).</summary>
public interface IIdentityStore
{
    /// <summary>
    /// The user an upstream identity signs in as: the one its (provider, subject) login names, or a new user with
    /// <paramref name="userId"/> (or that existing user, when one has that id) linked to it. Email, name and the sign-in time are updated.
    /// </summary>
    ValueTask<UserRow> SignInAsync(string provider, string subject, string userId, string? email, string? name, DateTimeOffset now, CancellationToken ct);

    ValueTask<UserRow?> GetUserAsync(string id, CancellationToken ct);

    /// <summary>
    /// Display names of actors by id, in one read: a user's name (else email), a service token's name
    /// (<c>service:{token id}</c>) and a service client's (<c>service:{client id}</c>). Ids without a name are left out.
    /// </summary>
    ValueTask<IReadOnlyDictionary<string, string>> GetActorNamesAsync(IReadOnlyCollection<string> ids, CancellationToken ct);

    ValueTask<ClientMetadataRow?> GetClientMetadataAsync(string clientId, CancellationToken ct);

    ValueTask PutClientMetadataAsync(ClientMetadataRow row, CancellationToken ct);

    ValueTask InsertAuthorizationRequestAsync(AuthorizationRequestRow row, CancellationToken ct);

    ValueTask<AuthorizationRequestRow?> GetAuthorizationRequestAsync(Guid id, CancellationToken ct);

    ValueTask SetAuthorizationRequestUserAsync(Guid id, string userId, CancellationToken ct);

    /// <summary>Removes a request; false when it was gone already (so a consent is acted on once).</summary>
    ValueTask<bool> DeleteAuthorizationRequestAsync(Guid id, CancellationToken ct);

    ValueTask InsertAuthorizationAsync(AuthorizationRow row, CancellationToken ct);

    /// <summary>The authorization, locked <c>FOR SHARE</c> until the transaction ends (a revoke waits for tokens being made under it).</summary>
    ValueTask<AuthorizationRow?> LockAuthorizationAsync(Guid id, CancellationToken ct);

    ValueTask<AuthorizationRow?> GetAuthorizationAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// Revokes an authorization and every token that belongs to it (<c>details.authorization</c>: its access tokens and
    /// the tokens made with them, such as the CLI sign-in's agent token and preview tokens), plus older tokens that name
    /// one of those as <c>details.parent</c>; returns those tokens' hashes (to drop from caches).
    /// </summary>
    ValueTask<IReadOnlyList<byte[]>> RevokeAuthorizationAsync(Guid id, DateTimeOffset at, CancellationToken ct);

    ValueTask InsertGrantAsync(OAuthGrantRow row, CancellationToken ct);

    ValueTask<OAuthGrantRow?> FindGrantAsync(byte[] tokenHash, CancellationToken ct);

    /// <summary>Marks a grant used, once: true for the one caller that claimed it, across replicas.</summary>
    ValueTask<bool> ClaimGrantAsync(byte[] tokenHash, DateTimeOffset now, CancellationToken ct);

    /// <summary>A grant locked <c>FOR UPDATE</c> until the transaction ends (a device grant being polled or decided).</summary>
    ValueTask<OAuthGrantRow?> LockGrantAsync(byte[] tokenHash, CancellationToken ct);

    /// <summary>A device grant by its user code's hash.</summary>
    ValueTask<OAuthGrantRow?> FindDeviceGrantAsync(byte[] userCodeHash, CancellationToken ct);

    /// <summary>Replaces a grant's details and connection (a device grant polled, approved or denied).</summary>
    ValueTask UpdateGrantAsync(byte[] tokenHash, Guid? authorizationId, JsonObject details, CancellationToken ct);

    /// <summary>
    /// A user's connections (all users' with null), newest first, after <paramref name="after"/>: live ones only (not
    /// revoked, not expired at <paramref name="now"/>) unless <paramref name="ended"/>.
    /// </summary>
    ValueTask<IReadOnlyList<ConnectionRow>> ListConnectionsAsync(string? userId, bool ended, DateTimeOffset now, Guid? after, int limit, CancellationToken ct);

    /// <summary>The live connections of a user to a client for a resource (audience), newest first: remembered consent.</summary>
    ValueTask<IReadOnlyList<AuthorizationRow>> FindConnectionsAsync(string userId, string clientId, string audience, DateTimeOffset now, CancellationToken ct);

    /// <summary>A client's connections that aren't revoked (to revoke them with it).</summary>
    ValueTask<IReadOnlyList<AuthorizationRow>> ListClientConnectionsAsync(string clientId, CancellationToken ct);

    // Registered clients (M8-B1).

    /// <summary>Registers a client; false when the id is taken.</summary>
    ValueTask<bool> InsertClientAsync(ClientRow row, CancellationToken ct);

    ValueTask<ClientRow?> GetClientAsync(string id, CancellationToken ct);

    /// <summary>Registered clients (of a kind, or all), newest first, after <paramref name="after"/>.</summary>
    ValueTask<IReadOnlyList<ClientRow>> ListClientsAsync(string? kind, string? after, int limit, CancellationToken ct);

    /// <summary>
    /// Lets one registration at a time count the unused clients and add its own, to the end of the transaction, so
    /// registrations made at once keep to the cap. Taken after the network's throttle.
    /// </summary>
    ValueTask LockRegistrationsAsync(CancellationToken ct);

    /// <summary>Dynamic clients registered and never used that haven't expired at <paramref name="now"/> (the registration cap).</summary>
    ValueTask<int> CountUnusedClientsAsync(DateTimeOffset now, CancellationToken ct);

    /// <summary>Unused dynamic registrations from one network (<see cref="ClientRow.RegisteredFrom"/>) that haven't expired.</summary>
    ValueTask<int> CountUnusedClientsFromAsync(string network, DateTimeOffset now, CancellationToken ct);

    /// <summary>
    /// Makes room for a registration: removes an unused dynamic registration (no connection, and no authorization request
    /// for it still waiting at <paramref name="now"/>, so nobody is signing in with it), from the network holding the most
    /// unused registrations, its oldest; false when none can go.
    /// </summary>
    ValueTask<bool> EvictUnusedClientAsync(DateTimeOffset now, CancellationToken ct);

    /// <summary>Replaces a service client's secret.</summary>
    ValueTask SetClientSecretAsync(string id, byte[] secretHash, string display, DateTimeOffset at, CancellationToken ct);

    /// <summary>Records a client's use; a dynamic client is kept at least until <paramref name="keepUntil"/> (its connection's end).</summary>
    ValueTask UseClientAsync(string id, DateTimeOffset at, DateTimeOffset? keepUntil, CancellationToken ct);

    ValueTask<bool> DeleteClientAsync(string id, CancellationToken ct);

    /// <summary>Removes dynamic clients past their end with no live connection; returns how many.</summary>
    ValueTask<int> PruneClientsAsync(DateTimeOffset now, CancellationToken ct);

    /// <summary>Revokes a service client's access tokens; returns their hashes (to drop from caches).</summary>
    ValueTask<IReadOnlyList<byte[]>> RevokeClientTokensAsync(string clientId, DateTimeOffset at, CancellationToken ct);

    /// <summary>Keeps a passkey sign-in's ceremony state on its authorization request.</summary>
    ValueTask SetAuthorizationRequestCeremonyAsync(Guid id, string? ceremony, CancellationToken ct);

    /// <summary>Takes a request's ceremony state, once: it is cleared, and only one caller gets it (null when there was none).</summary>
    ValueTask<string?> TakeAuthorizationRequestCeremonyAsync(Guid id, CancellationToken ct);

    // Users (M8-A).

    /// <summary>The user an identity provider's subject is linked to, if any.</summary>
    ValueTask<string?> FindLoginAsync(string provider, string subject, CancellationToken ct);

    /// <summary>Links an identity provider's subject to a user (once; an existing link is kept).</summary>
    ValueTask LinkLoginAsync(string provider, string subject, string userId, DateTimeOffset now, CancellationToken ct);

    /// <summary>The identity providers (their issuers) linked to a user.</summary>
    ValueTask<IReadOnlyList<string>> GetLoginsAsync(string userId, CancellationToken ct);

    /// <summary>Creates a user; false when one with the id exists already.</summary>
    ValueTask<bool> InsertUserAsync(UserRow row, CancellationToken ct);

    /// <summary>The user, locked <c>FOR UPDATE</c> until the transaction ends.</summary>
    ValueTask<UserRow?> LockUserAsync(string id, CancellationToken ct);

    /// <summary>
    /// A transaction-scoped advisory lock on a user's access: shared by every write the user makes through the operation
    /// executor (taken before its first read; it assigns no transaction id, ADR 0022), exclusive for what changes what they may
    /// do (<c>users.setRoles</c>, <c>users.invite</c> with roles, <c>users.disable</c>, <c>users.delete</c>, a provider's sign-in that
    /// changes their mapped roles, a recovery that replaces their ways in): it waits for the user's writes in flight, and
    /// the writes after it read the user's rights as it left them.
    /// </summary>
    ValueTask LockUserAccessAsync(string userId, bool exclusive, CancellationToken ct);

    /// <summary>
    /// A transaction-scoped advisory lock (exclusive) on who holds <c>roles.manage</c>: a change that takes it from a user
    /// (<c>users.setRoles</c>, <c>users.disable</c>, <c>users.delete</c>) takes it after that user's row lock and before
    /// counting the holders, so two such changes can't each leave the other as the last holder (ADR 0022, step 3).
    /// </summary>
    ValueTask LockRoleManagersAsync(CancellationToken ct);

    /// <summary>
    /// The unlimited stored grants of <paramref name="roles"/> to users who have signed in (not invited, not disabled:
    /// <see cref="Operations.Users.UserStates.Active"/>), one the local developer stored only when
    /// <paramref name="localDeveloperGrants"/>, by user. Whether a mapped one counts is the caller's to ask.
    /// </summary>
    ValueTask<IReadOnlyList<UserGrantRow>> GetStoredHoldersAsync(IReadOnlyCollection<string> roles, bool localDeveloperGrants, CancellationToken ct);

    /// <summary>
    /// The users who have signed in (as <see cref="GetStoredHoldersAsync"/> has it) and have a stored grant of one of <paramref name="roles"/>,
    /// or are one of <paramref name="ids"/>, by id, each with all their stored grants, in one read. Whether a grant counts is the caller's to ask.
    /// </summary>
    ValueTask<IReadOnlyList<(UserRow User, IReadOnlyList<UserGrantRow> Grants)>> GetUsersWithRolesAsync(IReadOnlyCollection<string> roles, IReadOnlyCollection<string> ids, CancellationToken ct);

    /// <summary>
    /// Locks the rows of the users <paramref name="inviterId"/> invited (whose <c>invited_by</c> names them), in id order:
    /// <c>users.delete</c> rewrites them, and takes them before the role managers' lock (ADR 0022, step 3).
    /// </summary>
    ValueTask LockInviteesAsync(string inviterId, CancellationToken ct);

    /// <summary>
    /// Locks the user's row <c>FOR KEY SHARE</c> (a deletion, which locks it <c>FOR UPDATE</c>, waits) and says whether it
    /// exists: the authorization server takes it before it issues a token to a user.
    /// </summary>
    ValueTask<bool> ShareUserAsync(string userId, CancellationToken ct);

    /// <summary>Records a sign-in: the time, and the email and name when given (null keeps them).</summary>
    ValueTask<UserRow> RecordSignInAsync(string id, string? email, string? name, DateTimeOffset now, CancellationToken ct);

    /// <summary>Sets the user's invitation (when and by whom), or clears it.</summary>
    ValueTask SetUserInvitedAsync(string id, DateTimeOffset? at, Operations.ActorRef? by, string? name, CancellationToken ct);

    ValueTask SetUserDisabledAsync(string id, DateTimeOffset? at, CancellationToken ct);

    /// <summary>Sets a user's language (null: none chosen).</summary>
    ValueTask SetUserLanguageAsync(string id, string? language, CancellationToken ct);

    /// <summary>
    /// Users ordered by id, after <paramref name="after"/>: those whose id, email or name matches the <c>ILIKE</c>
    /// <paramref name="pattern"/> (null: any), in a <see cref="Operations.Users.UserStates"/> state (null: any).
    /// </summary>
    ValueTask<IReadOnlyList<UserRow>> ListUsersAsync(string? after, int limit, string? pattern, string? state, CancellationToken ct);

    /// <summary>When the newest of a user's unused invitation links expires (null: none; it may have expired).</summary>
    ValueTask<DateTimeOffset?> GetInvitationExpiryAsync(string userId, CancellationToken ct);

    /// <summary>
    /// Removes a user and everything that is theirs (grants, logins, passkeys, secrets, links, sessions, connections and
    /// their grants, tokens), and rewrites their events: <paramref name="pseudonym"/> instead of their id as the actor and
    /// as <c>user</c> in payloads, which lose <c>email</c>, <c>name</c> and <c>userName</c>.
    /// </summary>
    ValueTask DeleteUserAsync(string id, string pseudonym, CancellationToken ct);

    /// <summary>The roles granted to a user in storage.</summary>
    ValueTask<IReadOnlyList<UserGrantRow>> GetGrantsAsync(string userId, CancellationToken ct);

    /// <summary>Records that a source (an identity provider) confirmed the grants a user has from it: they signed in through it now.</summary>
    ValueTask ConfirmGrantsAsync(string userId, string source, DateTimeOffset at, CancellationToken ct);

    /// <summary>
    /// Removes the stored grants limited to a site, or to a subtree under one of its pages (a site being removed); returns
    /// the grants removed.
    /// </summary>
    ValueTask<IReadOnlyList<UserGrantRow>> DeleteSiteGrantsAsync(string site, CancellationToken ct);

    /// <summary>
    /// Replaces a user's grants from one source with these roles, as granted by <paramref name="grantedBy"/> (through the
    /// local developer's credentials when <paramref name="localDeveloper"/>). A role kept keeps its granter, except that
    /// one the local developer granted becomes this granter's when it isn't the local developer's.
    /// </summary>
    ValueTask SetGrantsAsync(string userId, string source, IReadOnlyCollection<string> roles, DateTimeOffset now, CancellationToken ct,
        Operations.ActorRef? grantedBy = null, bool localDeveloper = false) =>
        SetGrantsAsync(userId, source, [.. roles.Select(r => new Operations.Access.GrantedRole(r, Operations.Access.GrantLimits.None))], now, ct, grantedBy, localDeveloper);

    /// <summary>
    /// Replaces a user's grants from one source with these roles and limits (docs/spec/09-security.md#grant-limits-m21): a
    /// grant is its role with its limits, so the same role can be granted twice with different limits.
    /// </summary>
    ValueTask SetGrantsAsync(string userId, string source, IReadOnlyCollection<Operations.Access.GrantedRole> grants, DateTimeOffset now, CancellationToken ct,
        Operations.ActorRef? grantedBy = null, bool localDeveloper = false);

    /// <summary>What the local developer left that a host outside development ignores: its role grants, and its invitations not used yet.</summary>
    ValueTask<(IReadOnlyList<UserGrantRow> Grants, IReadOnlyList<UserLinkRow> Invitations)> GetLocalDeveloperLeftoversAsync(DateTimeOffset now, CancellationToken ct);

    ValueTask<UserSignInMethods> GetSignInMethodsAsync(string userId, CancellationToken ct);

    ValueTask InsertPasskeyAsync(PasskeyRow row, CancellationToken ct);

    ValueTask<PasskeyRow?> FindPasskeyAsync(byte[] credentialId, CancellationToken ct);

    ValueTask<IReadOnlyList<PasskeyRow>> GetPasskeysAsync(string userId, CancellationToken ct);

    /// <summary>Records a passkey's use: its new signature counter and backup state.</summary>
    ValueTask UpdatePasskeyUseAsync(byte[] credentialId, long signCount, bool backedUp, DateTimeOffset now, CancellationToken ct);

    /// <summary>Removes a user's passkeys but one (null: all); returns how many.</summary>
    ValueTask<int> DeletePasskeysAsync(string userId, byte[]? except, CancellationToken ct);

    /// <summary>Removes one of a user's passkeys; false when they have none with the id.</summary>
    ValueTask<bool> DeletePasskeyAsync(string userId, byte[] credentialId, CancellationToken ct);

    ValueTask<UserSecretRow?> GetSecretAsync(string userId, CancellationToken ct);

    ValueTask PutSecretAsync(UserSecretRow row, CancellationToken ct);

    ValueTask InsertLinkAsync(UserLinkRow row, CancellationToken ct);

    ValueTask<UserLinkRow?> FindLinkAsync(byte[] tokenHash, CancellationToken ct);

    /// <summary>Marks a link used, once: true for the one caller that claimed it (unexpired and unused).</summary>
    ValueTask<bool> ClaimLinkAsync(byte[] tokenHash, DateTimeOffset now, CancellationToken ct);

    /// <summary>
    /// Removes a user's unused links of a kind (a new invitation replaces the old ones): all of them, or, with
    /// <paramref name="askedForOnly"/>, those nobody else made (<see cref="UserLinkRow.CreatedBy"/> is null).
    /// </summary>
    ValueTask DeleteUnusedLinksAsync(string userId, string kind, CancellationToken ct, bool askedForOnly = false);

    /// <summary>Queues an account email (the <c>users.recovery</c> job handles it outside the request or operation).</summary>
    ValueTask InsertRecoveryRequestAsync(RecoveryRequestRow row, CancellationToken ct);

    /// <summary>The oldest queued account email, read without locking it (null when the queue is empty).</summary>
    ValueTask<RecoveryRequestRow?> PeekRecoveryRequestAsync(CancellationToken ct);

    /// <summary>Claims (removes) a peeked queued account email by its id; null when another worker claimed it meanwhile.</summary>
    ValueTask<RecoveryRequestRow?> ClaimRecoveryRequestAsync(Guid id, CancellationToken ct);

    /// <summary>Removes a user's queued emails of these kinds (a new invitation or recovery link replaces the old one).</summary>
    ValueTask DeletePendingEmailsAsync(string userId, IReadOnlyCollection<string> kinds, CancellationToken ct);

    ValueTask InsertFlowAsync(UserFlowRow row, CancellationToken ct);

    ValueTask<UserFlowRow?> GetFlowAsync(Guid id, CancellationToken ct);

    ValueTask SetFlowCeremonyAsync(Guid id, string? ceremony, CancellationToken ct);

    /// <summary>Takes a flow's ceremony state, once: it is cleared, and only one caller gets it (null when there was none).</summary>
    ValueTask<string?> TakeFlowCeremonyAsync(Guid id, CancellationToken ct);

    ValueTask DeleteFlowAsync(Guid id, CancellationToken ct);

    ValueTask InsertSessionAsync(UserSessionRow row, CancellationToken ct);

    ValueTask<UserSessionRow?> GetSessionAsync(Guid id, CancellationToken ct);

    /// <summary>Records a session's step-up (the session must be live: false when it was revoked meanwhile).</summary>
    ValueTask<bool> SetSessionStepUpAsync(Guid id, DateTimeOffset at, string method, byte[]? passkey, CancellationToken ct);

    ValueTask SetSessionCeremonyAsync(Guid id, string? ceremony, CancellationToken ct);

    /// <summary>Takes a session's step-up passkey ceremony state, once (null when there was none).</summary>
    ValueTask<string?> TakeSessionCeremonyAsync(Guid id, CancellationToken ct);

    ValueTask<UserSessionRow?> FindSessionAsync(byte[] secretHash, CancellationToken ct);

    /// <summary>
    /// Ends a session (sign-out): it is revoked, and the session-bound tokens issued for it (<c>details.session</c>) and the
    /// tokens made with those (<c>details.parent</c>) expire now. They aren't revoked: a revoke says a credential was
    /// compromised, which voids what was done with it (an approval); signing out doesn't. Returns the expired tokens'
    /// hashes (to forget them in caches).
    /// </summary>
    ValueTask<IReadOnlyList<byte[]>> EndSessionAsync(Guid id, DateTimeOffset at, CancellationToken ct);

    /// <summary>
    /// Ends the user's sessions that were started, or last stepped up, with a passkey, each as <see cref="EndSessionAsync"/> does,
    /// but <paramref name="keepSession"/>, which only loses a step-up made with it. A session that doesn't tell which passkey it
    /// went by counts as this one's. Returns the expired tokens' hashes.
    /// </summary>
    ValueTask<IReadOnlyList<byte[]>> EndPasskeySessionsAsync(string userId, byte[] credentialId, Guid? keepSession, DateTimeOffset at, CancellationToken ct);

    /// <summary>
    /// Revokes everything a user signs in with somewhere: their tokens (personal access, OAuth and the tokens made with
    /// them), their connections (and those connections' codes and refresh tokens), and their sessions but
    /// <paramref name="keepSession"/>. Passkeys and passwords stay.
    /// </summary>
    ValueTask<RevokedAccess> RevokeUserAccessAsync(string userId, DateTimeOffset at, Guid? keepSession, CancellationToken ct);

    /// <summary>
    /// Revokes every credential the database holds (a restored copy's, <c>environment.adopt</c>) but the one making the
    /// call: every token (personal, service, read, preview, OAuth) except <paramref name="keepToken"/>, the token it was
    /// made with and the tokens of their connection and session; every connection (and its unused codes and refresh
    /// tokens) but theirs; every session but <paramref name="keepSession"/> and theirs; and every service client's secret
    /// but the caller's own client's. Rows are only marked, never removed. Passkeys and passwords stay.
    /// </summary>
    ValueTask<RevokedCredentials> RevokeAllCredentialsAsync(DateTimeOffset at, Guid? keepToken, Guid? keepSession, CancellationToken ct);

    /// <summary>
    /// Counts an attempt under a throttle key and returns how many there were within the window (this one included).
    /// Attempts under one key count one at a time, each waiting for the transaction of the one before to end, so attempts made at
    /// once never see the same number: commit before slow work.
    /// </summary>
    ValueTask<int> HitThrottleAsync(string key, DateTimeOffset now, TimeSpan window, CancellationToken ct);
}
