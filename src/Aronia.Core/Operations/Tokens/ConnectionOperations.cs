using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Aronia.Events;
using Aronia.Json;
using Aronia.Operations.Access;
using Aronia.Operations.Users;
using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.Operations.Tokens;

/// <summary>
/// Registered OAuth clients (docs/spec/09-security.md#identity): MCP hosts that register themselves (dynamic client
/// registration, ids <c>dcr_…</c>, public) and service clients an administrator registers for CI and services (ids
/// <c>svc_…</c>, confidential, a <c>arcs_</c> secret shown once and stored as its SHA-256).
/// </summary>
public static class OAuthClients
{
    public const string Dynamic = "dynamic";
    public const string Service = "service";

    public const string DynamicPrefix = "dcr_";
    public const string ServicePrefix = "svc_";

    /// <summary>A service client's secret's prefix, recognisable to secret scanners.</summary>
    public const string SecretPrefix = "arcs_";

    /// <summary>The client metadata key that marks a service client registered by an agent or the assistant as an agent's.</summary>
    public const string AgentKey = "agent";

    public static string NewId(string kind) => (kind == Service ? ServicePrefix : DynamicPrefix) + OperationExecutor.Base64Url(RandomNumberGenerator.GetBytes(16));

    public static string NewSecret() => SecretPrefix + OperationExecutor.Base64Url(RandomNumberGenerator.GetBytes(32));

    public static byte[] Hash(string secret) => SHA256.HashData(Encoding.UTF8.GetBytes(secret));

    /// <summary>Whether a secret is the client's: compared in fixed time against its stored hash.</summary>
    public static bool SecretMatches(ClientRow client, string? secret) =>
        client is { Kind: Service, SecretHash: { } hash } && secret is { Length: > 0 and < 512 } && CryptographicOperations.FixedTimeEquals(hash, Hash(secret));

    /// <summary>The actor id a service client's tokens act as (stable across its hour-long tokens, for the audit and its changesets).</summary>
    public static string ActorId(string clientId) => "service:" + clientId;

    /// <summary>Whether a service client is an agent's: registered by an agent or the assistant, so every token it issues is an agent's too.</summary>
    public static bool IsAgent(ClientRow client)
    {
        ArgumentNullException.ThrowIfNull(client);
        return client.Metadata[AgentKey] is JsonValue value && value.TryGetValue<bool>(out var agent) && agent;
    }

    /// <summary>Marks a service client's metadata as an agent's.</summary>
    public static void MarkAgent(JsonObject metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        metadata[AgentKey] = true;
    }

    /// <summary>Whether the actor is a service client acting with one of its access tokens (client credentials).</summary>
    public static bool IsClientActor(Actor actor) =>
        actor is { Kind: ActorKind.Service } && actor.Id.StartsWith("service:" + ServicePrefix, StringComparison.Ordinal);

    /// <summary>
    /// A service client mints no lasting credentials (docs/spec/09-security.md#identity): refused for <c>tokens.create</c>
    /// and <c>clients.*</c> writes, whatever its roles; a person (or a service token) does those. A preview token it may
    /// make: that one never outlives the hour-long access token that made it, and is revoked with it.
    /// </summary>
    public static void RefuseClientActor(Actor actor, string what)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (IsClientActor(actor))
        {
            throw Fail.Refused(RefusedReason.ServiceClient, $"A service client can't {what}: what it made would outlive its secret and its deletion.",
                "Sign in as a person (or use a service token) for that.");
        }
    }
}

/// <summary>A connection as listed (docs/spec/08-agents.md#sign-in): who consented to which client, for what, until when.</summary>
public sealed record ConnectionView(
    Guid Id,
    string User,
    string ClientId,
    string Client,
    string Kind,
    IReadOnlyList<string> Scopes,
    string Audience,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? RevokedAt,
    DateTimeOffset? LastUsedAt)
{
    /// <summary><c>cli</c> (the host's own CLI), <c>dynamic</c> (registered here) or <c>metadata</c> (a Client ID Metadata Document).</summary>
    public static string KindOf(AuthorizationRow row) =>
        row.FirstParty ? "cli" : row.ClientId.StartsWith(OAuthClients.DynamicPrefix, StringComparison.Ordinal) ? OAuthClients.Dynamic : "metadata";

    internal static ConnectionView From(ConnectionRow row) => From(row.Authorization, row.LastUsedAt);

    internal static ConnectionView From(AuthorizationRow a, DateTimeOffset? lastUsed) =>
        new(a.Id, a.UserId, a.ClientId, a.ClientName, KindOf(a), a.Scopes, a.Audience, a.CreatedAt, a.ExpiresAt, a.RevokedAt, lastUsed);
}

public sealed record ConnectionList(IReadOnlyList<ConnectionView> Items, string? Next);

[Operation("connections.list", Effect = Effect.Read, Scope = Scopes.ContentRead,
    Summary = "List your connections: the apps (MCP hosts, the aronia CLI's browser or device sign-in) you consented to, with their scopes, resource and last use, newest first. With tokens.manage and all=true, everyone's.")]
[HttpEndpoint("GET", "connections")]
[OperationExample("Your live connections", "{}")]
[OperationExample("Everyone's, ended ones too", """{ "all": true, "ended": true, "limit": 50 }""")]
[OperationReasons(RefusedReason.MissingPermission)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ListConnections : IOperation<ConnectionList>
{
    /// <summary>Everyone's connections (needs <c>tokens.manage</c>).</summary>
    public bool All { get; init; }

    /// <summary>Revoked and expired connections too.</summary>
    public bool Ended { get; init; }

    /// <summary>At most this many (default 50, at most 200).</summary>
    [System.ComponentModel.DataAnnotations.Range(1, 200)]
    public int? Limit { get; init; }

    /// <summary>The <c>next</c> of the previous page.</summary>
    public Guid? After { get; init; }
}

[Operation("connections.revoke", Effect = Effect.Write, Scope = Scopes.ContentRead, Idempotent = true,
    Summary = "Revoke a connection: its access and refresh tokens, and the tokens made with them (the CLI sign-in's agent token, preview tokens), stop working within seconds, and its remembered consent is forgotten. Your own, or anyone's with tokens.manage (another user's only when you have every permission they have).")]
[HttpEndpoint("POST", "connections/{connection}/revoke")]
[OperationExample("Revoke a connection", """{ "connection": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90" }""")]
[OperationReasons(NotFoundReason.Connection, RefusedReason.MissingPermission)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RevokeConnection : IOperation<ConnectionView>
{
    public required Guid Connection { get; init; }
}

internal sealed class ListConnectionsHandler : IOperationHandler<ListConnections, ConnectionList>
{
    public async ValueTask<ConnectionList> Handle(ListConnections op, OperationContext ctx, CancellationToken ct)
    {
        if (op.All && !ctx.Actor.HasPermission(Permissions.TokensManage))
        {
            throw Fail.Refused(RefusedReason.MissingPermission, "Listing everyone's connections needs the permission 'tokens.manage'.", "List your own (leave out all).");
        }
        var limit = Math.Clamp(op.Limit ?? 50, 1, 200);
        var rows = await ctx.Session.Identity.ListConnectionsAsync(op.All ? null : ctx.Actor.Id, op.Ended, ctx.Now, op.After, limit + 1, ct).ConfigureAwait(false);
        var items = rows.Take(limit).Select(ConnectionView.From).ToList();
        return new ConnectionList(items, rows.Count > limit ? items[^1].Id.ToString() : null);
    }
}

internal sealed class RevokeConnectionHandler(AccessOptions access, TokenAuthenticator authenticator) : IOperationHandler<RevokeConnection, ConnectionView>
{
    public async ValueTask<ConnectionView> Handle(RevokeConnection op, OperationContext ctx, CancellationToken ct)
    {
        var store = ctx.Session.Identity;
        var connection = await store.GetAuthorizationAsync(op.Connection, ct).ConfigureAwait(false);
        if (connection is null || (connection.UserId != ctx.Actor.Id && !ctx.Actor.HasPermission(Permissions.TokensManage)))
        {
            throw Fail.NotFound(NotFoundReason.Connection, $"There is no connection '{op.Connection}' of yours.", "List your connections with connections.list.");
        }
        if (connection.UserId != ctx.Actor.Id)
        {
            var user = await store.GetUserAsync(connection.UserId, ct).ConfigureAwait(false) ?? new UserRow(connection.UserId, null, null, ctx.Now, null);
            await UserViews.CheckManageableAsync(ctx, access, user, "revoke their connections", ct).ConfigureAwait(false);
        }
        ctx.Observe("connection:" + connection.Id, connection.RevokedAt is null ? "live" : "revoked");
        if (connection.RevokedAt is null)
        {
            var hashes = await store.RevokeAuthorizationAsync(connection.Id, ctx.Now, ct).ConfigureAwait(false);
            await Changesets.ChangesetReviews.VoidRevokedAsync(ctx, ct).ConfigureAwait(false);
            ctx.Emit(EventTypes.AuthorizationRevoked, null, AuthorizationPayload.From(connection), AroniaJson.Context.AuthorizationPayload);
            connection = connection with { RevokedAt = ctx.Now };
            ctx.OnCommitted(() =>
            {
                foreach (var hash in hashes)
                {
                    authenticator.Forget(hash);
                }
            });
        }
        return ConnectionView.From(connection, null);
    }
}

/// <summary>A registered OAuth client as listed: never its secret.</summary>
public sealed record ClientView(
    string Id,
    string Kind,
    string Name,
    IReadOnlyList<string> RedirectUris,
    IReadOnlyList<string> Roles,
    IReadOnlyList<string> Scopes,
    bool Agent,
    string? Secret,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastUsedAt,
    DateTimeOffset? SecretRotatedAt,
    DateTimeOffset? ExpiresAt)
{
    internal static ClientView From(ClientRow c) => new(c.Id, c.Kind, c.Name,
        [.. (c.Metadata["redirect_uris"] as JsonArray ?? []).Select(u => (string?)u).OfType<string>()], c.Roles, c.Scopes, OAuthClients.IsAgent(c), c.SecretDisplay, c.CreatedAt, c.LastUsedAt,
        c.SecretRotatedAt, c.ExpiresAt);
}

public sealed record ClientList(IReadOnlyList<ClientView> Items, string? Next);

/// <summary>A service client and its secret, shown this once (a retry with the same idempotency key answers without it).</summary>
public sealed record CreatedClient(ClientView Client, string? Secret) : IShownOnceResult
{
    public object WithoutSecret() => this with { Secret = null };
}

[Operation("clients.list", Effect = Effect.Read, Scope = Scopes.Admin, Permissions = [Access.Permissions.TokensManage],
    Summary = "List the registered OAuth clients: MCP hosts that registered themselves (dynamic) and service clients for CI and services (with their roles and scopes). Secrets are never returned.")]
[HttpEndpoint("GET", "clients")]
[OperationExample("Every registered client", "{}")]
[OperationExample("Service clients", """{ "kind": "service" }""")]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ListClients : IOperation<ClientList>
{
    /// <summary><c>dynamic</c> or <c>service</c>; all when left out.</summary>
    public string? Kind { get; init; }

    [System.ComponentModel.DataAnnotations.Range(1, 200)]
    public int? Limit { get; init; }

    public string? After { get; init; }
}

[Operation("clients.create", Effect = Effect.Write, Scope = Operations.Scopes.Admin, Permissions = [Access.Permissions.TokensManage],
    Summary = "Register a service client for CI or a service: it gets Authoring API access tokens with the client credentials grant (client_secret_basic or client_secret_post), acting as a service with the client's roles, narrowed by its scopes. The secret is returned once. The roles may grant only permissions you have, and the scopes only those your token carries. A client an agent or the assistant registers is an agent too: its tokens are agents' tokens and are refused operations marked NoAgents.")]
[HttpEndpoint("POST", "clients", SuccessStatus = 201)]
[OperationExample("A deploy pipeline that publishes", """{ "name": "Deploy pipeline", "roles": ["editor"], "scopes": ["content:read", "content:write", "content:publish"] }""")]
[OperationReasons(RefusedReason.MissingPermission, RefusedReason.MissingScope, RefusedReason.ServiceClient, RefusedReason.StepUpRequired)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CreateClient : IOperation<CreatedClient>, IValidatableOperation
{
    public required string Name { get; init; }

    /// <summary>The roles its tokens act with.</summary>
    [MaxItems(100)]
    public required IReadOnlyList<string> Roles { get; init; }

    /// <summary>The scopes its tokens may carry. Default <c>content:read content:write</c>.</summary>
    [MaxItems(100)]
    public IReadOnlyList<string>? Scopes { get; init; }

    public IEnumerable<ProblemError> Validate()
    {
        if (string.IsNullOrWhiteSpace(Name) || Name.Trim().Length > 64)
        {
            yield return new ProblemError("/name", "badInput", "name must be 1 to 64 characters");
        }
        foreach (var scope in Scopes ?? [])
        {
            if (!Operations.Scopes.All.Contains(scope))
            {
                yield return new ProblemError("/scopes", "badInput", $"'{scope}' isn't a scope ({string.Join(", ", Operations.Scopes.All)})");
            }
        }
    }
}

[Operation("clients.rotateSecret", Effect = Effect.Write, Scope = Scopes.Admin, Permissions = [Access.Permissions.TokensManage],
    Summary = "Give a service client a new secret (returned once): the old one stops working at once, and so do the access tokens issued with it. Its roles must grant only permissions you have. An agent or the assistant may rotate only a client an agent registered.")]
[HttpEndpoint("POST", "clients/{client}/rotate-secret")]
[OperationExample("Rotate a leaked secret", """{ "client": "svc_Qm9vdHN0cmFwQ2xpZW50" }""")]
[OperationReasons(NotFoundReason.Client, RefusedReason.MissingPermission, RefusedReason.ServiceClient, RefusedReason.AgentNotAllowed, RefusedReason.StepUpRequired)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RotateClientSecret : IOperation<CreatedClient>
{
    public required string Client { get; init; }
}

[Operation("clients.delete", Effect = Effect.Write, Scope = Scopes.Admin, Permissions = [Access.Permissions.TokensManage],
    Summary = "Remove a registered client: a service client's tokens stop working; a dynamically registered client's connections are revoked (it can register again). A service client's roles must grant only permissions you have.")]
[HttpEndpoint("POST", "clients/{client}/delete")]
[OperationExample("Remove a client", """{ "client": "svc_Qm9vdHN0cmFwQ2xpZW50" }""")]
[OperationReasons(NotFoundReason.Client, RefusedReason.MissingPermission, RefusedReason.ServiceClient)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record DeleteClient : IOperation<ClientView>
{
    public required string Client { get; init; }
}

internal static class ClientRules
{
    public static readonly IReadOnlyList<string> DefaultScopes = [Scopes.ContentRead, Scopes.ContentWrite];

    /// <summary>A service client's roles bound what its tokens do: like a service token's, they may grant only what the actor has.</summary>
    public static void CheckRoles(OperationContext ctx, AccessOptions access, IEnumerable<string> roles, string what)
    {
        foreach (var role in roles)
        {
            if (!access.HasRole(role))
            {
                throw Fail.Usage(UsageReason.BadInput, $"There is no role '{role}'.", $"Roles: {string.Join(", ", access.AllRoles.Select(r => r.Name))} (aronia roles).",
                    [new ProblemError("/roles", "badInput", $"unknown role '{role}'")]);
            }
        }
        // A service client's roles hold everywhere: only what the actor holds without grant limits is its to give.
        if (AccessRules.Beyond(ctx.Actor, roles, access) is { } beyond)
        {
            throw Fail.Refused(RefusedReason.MissingPermission,
                $"{what} grants '{beyond}', which {ctx.Actor.Name ?? ctx.Actor.Id} doesn't have{(ctx.Actor.TokenId is null ? "" : " with this token")}.",
                "Use roles within your own permissions, or ask an administrator.");
        }
    }

    public static async ValueTask<ClientRow> GetAsync(OperationContext ctx, string id, CancellationToken ct) =>
        await ctx.Session.Identity.GetClientAsync(id, ct).ConfigureAwait(false)
        ?? throw Fail.NotFound(NotFoundReason.Client, $"There is no registered client '{id}'.", "List the registered clients with clients.list.");

    public static void Emit(OperationContext ctx, EventType type, ClientRow row) =>
        ctx.Emit(type, null, ClientPayload.From(row), AroniaJson.Context.ClientPayload);
}

internal sealed class ListClientsHandler : IOperationHandler<ListClients, ClientList>
{
    public async ValueTask<ClientList> Handle(ListClients op, OperationContext ctx, CancellationToken ct)
    {
        if (op.Kind is not (null or OAuthClients.Dynamic or OAuthClients.Service))
        {
            throw Fail.Usage(UsageReason.BadInput, "kind must be dynamic or service.", null, [new ProblemError("/kind", "badInput", "dynamic or service")]);
        }
        var limit = Math.Clamp(op.Limit ?? 50, 1, 200);
        var rows = await ctx.Session.Identity.ListClientsAsync(op.Kind, op.After, limit + 1, ct).ConfigureAwait(false);
        var items = rows.Take(limit).Select(ClientView.From).ToList();
        return new ClientList(items, rows.Count > limit ? items[^1].Id : null);
    }
}

internal sealed class CreateClientHandler(AccessOptions access) : IOperationHandler<CreateClient, CreatedClient>
{
    public async ValueTask<CreatedClient> Handle(CreateClient op, OperationContext ctx, CancellationToken ct)
    {
        OAuthClients.RefuseClientActor(ctx.Actor, "register clients");
        var roles = op.Roles.Distinct(StringComparer.Ordinal).ToList();
        ClientRules.CheckRoles(ctx, access, roles, "A service client's roles");
        var scopes = (op.Scopes ?? ClientRules.DefaultScopes).Distinct(StringComparer.Ordinal).ToList();
        if (scopes.FirstOrDefault(s => !ctx.Actor.HasScope(s)) is { } wider)
        {
            throw Fail.Refused(RefusedReason.MissingScope, $"A service client can't have the scope '{wider}', which the token creating it doesn't carry.",
                "Ask for fewer scopes, or create it with a token that has them.");
        }
        await Users.StepUps.RequireToMintAsync(ctx, "Registering a service client", ct).ConfigureAwait(false);
        var secret = OAuthClients.NewSecret();
        var metadata = new JsonObject();
        if (ctx.Actor.Agent || ctx.Actor.IsAssistant)
        {
            OAuthClients.MarkAgent(metadata);
        }
        if (await LocalDeveloperCredentials.ActsAsAsync(ctx, ct).ConfigureAwait(false))
        {
            LocalDeveloperCredentials.Stamp(metadata);
        }
        var row = new ClientRow(OAuthClients.NewId(OAuthClients.Service), OAuthClients.Service, op.Name.Trim(), metadata, roles, scopes, ctx.Now, ctx.Actor.ToRef())
        {
            SecretHash = OAuthClients.Hash(secret),
            SecretDisplay = TokenSecrets.Display(secret),
        };
        await ctx.Session.Identity.InsertClientAsync(row, ct).ConfigureAwait(false);
        ClientRules.Emit(ctx, EventTypes.ClientRegistered, row);
        return new CreatedClient(ClientView.From(row), secret);
    }
}

internal sealed class RotateClientSecretHandler(AccessOptions access, TokenAuthenticator authenticator) : IOperationHandler<RotateClientSecret, CreatedClient>
{
    public async ValueTask<CreatedClient> Handle(RotateClientSecret op, OperationContext ctx, CancellationToken ct)
    {
        OAuthClients.RefuseClientActor(ctx.Actor, "rotate client secrets");
        // Serializes with token issue (client credentials) and revocation before the client row or its tokens change.
        await ctx.Session.Operations.LockTokensAsync(ct).ConfigureAwait(false);
        var row = await ClientRules.GetAsync(ctx, op.Client, ct).ConfigureAwait(false);
        if ((ctx.Actor.Agent || ctx.Actor.IsAssistant) && !OAuthClients.IsAgent(row))
        {
            throw Fail.Refused(RefusedReason.AgentNotAllowed,
                $"An agent can rotate only a client an agent made; '{row.Name}' isn't an agent's client.",
                "Have a person rotate this client's secret.");
        }
        if (row.Kind != OAuthClients.Service)
        {
            throw Fail.Usage(UsageReason.BadInput, $"'{row.Id}' registered itself and has no secret.", "Only service clients have secrets.");
        }
        ClientRules.CheckRoles(ctx, access, row.Roles, $"The client '{row.Name}'s roles");
        ctx.Observe("client:" + row.Id, row.SecretDisplay ?? "");
        await Users.StepUps.RequireToMintAsync(ctx, "Giving a service client a new secret", ct).ConfigureAwait(false);
        var secret = OAuthClients.NewSecret();
        row = row with { SecretHash = OAuthClients.Hash(secret), SecretDisplay = TokenSecrets.Display(secret), SecretRotatedAt = ctx.Now };
        await ctx.Session.Identity.SetClientSecretAsync(row.Id, row.SecretHash, row.SecretDisplay, ctx.Now, ct).ConfigureAwait(false);
        var revoked = await ctx.Session.Identity.RevokeClientTokensAsync(row.Id, ctx.Now, ct).ConfigureAwait(false);
        await Changesets.ChangesetReviews.VoidRevokedAsync(ctx, ct).ConfigureAwait(false);
        ClientRules.Emit(ctx, EventTypes.ClientSecretRotated, row);
        ctx.OnCommitted(() =>
        {
            foreach (var hash in revoked)
            {
                authenticator.Forget(hash);
            }
        });
        return new CreatedClient(ClientView.From(row), secret);
    }
}

internal sealed class DeleteClientHandler(AccessOptions access, TokenAuthenticator authenticator) : IOperationHandler<DeleteClient, ClientView>
{
    public async ValueTask<ClientView> Handle(DeleteClient op, OperationContext ctx, CancellationToken ct)
    {
        OAuthClients.RefuseClientActor(ctx.Actor, "delete clients");
        // Serializes with token issue (client credentials) and revocation before its connections, tokens or row change.
        await ctx.Session.Operations.LockTokensAsync(ct).ConfigureAwait(false);
        var store = ctx.Session.Identity;
        var row = await ClientRules.GetAsync(ctx, op.Client, ct).ConfigureAwait(false);
        if (row.Kind == OAuthClients.Service)
        {
            ClientRules.CheckRoles(ctx, access, row.Roles, $"The client '{row.Name}'s roles");
        }
        ctx.Observe("client:" + row.Id, row.SecretDisplay ?? row.Kind);
        var hashes = new List<byte[]>(await store.RevokeClientTokensAsync(row.Id, ctx.Now, ct).ConfigureAwait(false));
        foreach (var connection in await store.ListClientConnectionsAsync(row.Id, ct).ConfigureAwait(false))
        {
            hashes.AddRange(await store.RevokeAuthorizationAsync(connection.Id, ctx.Now, ct).ConfigureAwait(false));
            ctx.Emit(EventTypes.AuthorizationRevoked, null, AuthorizationPayload.From(connection), AroniaJson.Context.AuthorizationPayload);
        }
        await Changesets.ChangesetReviews.VoidRevokedAsync(ctx, ct).ConfigureAwait(false);
        await store.DeleteClientAsync(row.Id, ct).ConfigureAwait(false);
        ClientRules.Emit(ctx, EventTypes.ClientDeleted, row);
        ctx.OnCommitted(() =>
        {
            foreach (var hash in hashes)
            {
                authenticator.Forget(hash);
            }
        });
        return ClientView.From(row);
    }
}

/// <summary><c>client.registered</c>, <c>client.secretRotated</c> and <c>client.deleted</c>: never the secret.</summary>
public sealed record ClientPayload(string Client, string Kind, string Name, IReadOnlyList<string> Roles, IReadOnlyList<string> Scopes, IReadOnlyList<string> RedirectUris)
{
    public static ClientPayload From(ClientRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        return new(row.Id, row.Kind, row.Name, row.Roles, row.Scopes, [.. (row.Metadata["redirect_uris"] as JsonArray ?? []).Select(u => (string?)u).OfType<string>()]);
    }
}
