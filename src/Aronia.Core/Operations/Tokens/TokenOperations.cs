using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Aronia.Events;
using Aronia.Json;
using Aronia.Operations.Access;
using Aronia.Problems;
using Aronia.Query;
using Aronia.Storage;

namespace Aronia.Operations.Tokens;

/// <summary>Token kinds and their typed prefixes (docs/spec/09-security.md#identity), recognisable to secret scanners.</summary>
public static class TokenKinds
{
    public const string Personal = "personal";
    public const string Service = "service";
    public const string Read = "read";
    public const string Preview = "preview";

    /// <summary>An OAuth access token (<c>aro_</c>), issued by the authorization server to a client for a user, bound to one resource.</summary>
    public const string OAuth = "oauth";

    public static string PrefixOf(string kind) => kind switch
    {
        Personal => "aru_",
        Service => "ars_",
        Read => "arr_",
        Preview => "arp_",
        OAuth => "aro_",
        _ => throw new ArgumentException($"'{kind}' isn't a token kind.", nameof(kind)),
    };

    /// <summary>Whether a token authenticates on the Authoring API (read and preview tokens are for the Query API only).</summary>
    public static bool IsAuthoring(string kind) => kind is Personal or Service or OAuth;
}

/// <summary>
/// The resources an OAuth access token can be bound to (RFC 8707): the remote MCP server or the Authoring API. A token
/// works on its own resource only (<c>details.audience</c>).
/// </summary>
public static class TokenAudiences
{
    public const string Mcp = "mcp";
    public const string Authoring = "authoring";
}

[Operation("tokens.create", Effect = Effect.Write, Scope = Operations.Scopes.ContentRead,
    Summary = "Create a token: a personal access token (aru_) for yourself, or, with tokens.manage, a service token (ars_) or a Query API read token (arr_). The secret is returned once; only its hash is stored. A token's scopes can't exceed the creating token's.")]
[HttpEndpoint("POST", "tokens", SuccessStatus = 201)]
[OperationExample("A personal access token for a script", """{ "name": "Import script", "scopes": ["content:read", "content:write"], "expiresAt": "2027-06-01T00:00:00Z" }""")]
[OperationExample("A read token for a front end's server", """{ "kind": "read", "name": "Site server", "site": "main" }""")]
[OperationReasons(RefusedReason.MissingPermission, RefusedReason.MissingScope, RefusedReason.ServiceClient, RefusedReason.StepUpRequired)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CreateToken : IOperation<CreatedToken>, IValidatableOperation
{
    /// <summary><c>personal</c> (the default), <c>service</c> or <c>read</c>. Preview tokens come from <c>preview.createToken</c>.</summary>
    public string? Kind { get; init; }

    internal string KindOrDefault => Kind ?? TokenKinds.Personal;

    public required string Name { get; init; }

    /// <summary>The scopes (personal and service tokens). Left out: the creating token's own.</summary>
    [MaxItems(100)]
    public IReadOnlyList<string>? Scopes { get; init; }

    /// <summary>A service token's roles (its grants).</summary>
    [MaxItems(100)]
    public IReadOnlyList<string>? Roles { get; init; }

    /// <summary>The client the token signs in as (its name, shown in the audit and on per-client changesets).</summary>
    public string? Client { get; init; }

    /// <summary>The client is an agent: its untargeted writes go to its per-client changeset.</summary>
    public bool Agent { get; init; }

    /// <summary>A read token's site.</summary>
    public string? Site { get; init; }

    /// <summary>The visibility groups a read token unlocks (besides <c>public</c> and <c>signedIn</c>, which every read token sees).</summary>
    [MaxItems(100)]
    public IReadOnlyList<string>? Groups { get; init; }

    /// <summary>When it stops working. Personal tokens default to 90 days and last at most a year.</summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    public IEnumerable<ProblemError> Validate()
    {
        if (KindOrDefault is not (TokenKinds.Personal or TokenKinds.Service or TokenKinds.Read))
        {
            yield return new ProblemError("/kind", "badInput", "kind must be personal, service or read (preview tokens come from preview.createToken)");
        }
        if (string.IsNullOrWhiteSpace(Name) || Name.Length > 100)
        {
            yield return new ProblemError("/name", "badInput", "name must be 1 to 100 characters");
        }
        foreach (var scope in Scopes ?? [])
        {
            if (!Operations.Scopes.All.Contains(scope))
            {
                yield return new ProblemError("/scopes", "badInput", $"'{scope}' isn't a scope ({string.Join(", ", Operations.Scopes.All)})");
            }
        }
        if (KindOrDefault == TokenKinds.Read && Site is null)
        {
            yield return new ProblemError("/site", "badInput", "a read token is for one site");
        }
        if (Client is { Length: > 64 })
        {
            yield return new ProblemError("/client", "badInput", "client must be at most 64 characters");
        }
        if (Groups is { Count: > 0 } && KindOrDefault != TokenKinds.Read)
        {
            yield return new ProblemError("/groups", "badInput", "only a read token unlocks visibility groups");
        }
        foreach (var group in Groups ?? [])
        {
            // A stored visibility joins names with | and requirements with &, and the visitor header lists names with commas:
            // a group name holding one of them (or a space) would read as several names, and names are ASCII only.
            if (!VisibilityGroupNames.IsName(group))
            {
                yield return new ProblemError("/groups", "badInput", $"'{group}' isn't a group name ({VisibilityGroupNames.Rule})");
            }
        }
    }
}

/// <summary>A token as listed: never its secret.</summary>
public sealed record TokenView(
    Guid Id,
    string Kind,
    string Name,
    string Display,
    string? User,
    string? Client,
    bool Agent,
    IReadOnlyList<string> Scopes,
    IReadOnlyList<string> Roles,
    string? Site,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ExpiresAt,
    DateTimeOffset? LastUsedAt,
    DateTimeOffset? RevokedAt)
{
    internal static TokenView From(TokenRow t) => new(t.Id, t.Kind, t.Name, t.Display, t.UserId, t.Client, t.Agent, t.Scopes, t.Roles, t.SiteId, t.CreatedAt,
        t.ExpiresAt, t.LastUsedAt, t.RevokedAt);
}

/// <summary>A new token: its view and its secret, shown this once (a retry with the same idempotency key answers without it).</summary>
public sealed record CreatedToken(TokenView Token, string? Secret) : IShownOnceResult
{
    /// <summary>
    /// A preview token's link: the site's preview address with the token in it (<c>sites.list</c>'s <c>preview</c>; with a host
    /// per locale the default locale's). Relative (the standard route alone) for a site the host renders on the CMS's own
    /// address; null for other tokens and for a site without a preview.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Url { get; init; }

    public object WithoutSecret() => this with { Secret = null, Url = null };
}

public sealed record TokenList(IReadOnlyList<TokenView> Items, string? Next);

[Operation("tokens.list", Effect = Effect.Read, Scope = Scopes.ContentRead,
    Summary = "List your tokens (with tokens.manage and all=true, everyone's), newest first. Secrets are never returned.")]
[HttpEndpoint("GET", "tokens")]
[OperationExample("Your tokens", "{}")]
[OperationReasons(RefusedReason.MissingPermission)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ListTokens : IOperation<TokenList>
{
    public bool All { get; init; }

    [System.ComponentModel.DataAnnotations.Range(1, 500)]
    public int? Limit { get; init; }
}

[Operation("tokens.revoke", Effect = Effect.Write, Scope = Scopes.ContentRead, Idempotent = true,
    Summary = "Revoke a token: it stops working within seconds. Your own, or anyone's with tokens.manage (another user's only when you have every permission they have).")]
[HttpEndpoint("POST", "tokens/{token}/revoke")]
[OperationExample("Revoke a token", """{ "token": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90" }""")]
[OperationReasons(NotFoundReason.Token, RefusedReason.MissingPermission)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RevokeToken : IOperation<TokenView>
{
    public required Guid Token { get; init; }
}

[Operation("preview.createToken", Effect = Effect.Write, Scope = Scopes.ContentRead,
    Summary = "Create a preview token (arp_) for the Query API: a stack of changesets over published content (optionally the shared drafts), what is published only (published: true), or a published changeset's version overlay (versions: { changeset, side }), for one site, short-lived (default 1 hour, at most 24). url is the site's preview link with the token in it, when the site has a preview address (sites.list's preview).")]
[HttpEndpoint("POST", "preview-tokens", SuccessStatus = 201)]
[OperationExample("Preview a changeset over the shared drafts", """{ "site": "main", "changesets": ["0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90"], "shared": true }""")]
[OperationExample("Preview what is published only (a changeset's before side)", """{ "site": "main", "published": true }""")]
[OperationExample("Preview a published changeset as it was before it published", """{ "site": "main", "versions": { "changeset": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "side": "before" } }""")]
[OperationReasons(NotFoundReason.Changeset, NotFoundReason.Site, ConflictReason.ChangesetNotOpen, ConflictReason.ChangesetNotPublished, RefusedReason.MissingPermission, UsageReason.BadInput)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CreatePreviewToken : IOperation<CreatedToken>, IValidatableOperation
{
    public required string Site { get; init; }

    /// <summary>The changesets of the stack, bottom first.</summary>
    public IReadOnlyList<Guid>? Changesets { get; init; }

    /// <summary>Include the shared drafts under the changesets.</summary>
    public bool Shared { get; init; }

    /// <summary>
    /// Preview what is published now, with no drafts (the before side of an open changeset, M24): read as a preview
    /// (<c>private, no-store</c>, stega marks, every visibility). Excludes <see cref="Changesets"/> and <see cref="Shared"/>.
    /// </summary>
    public bool? Published { get; init; }

    /// <summary>
    /// Preview a published changeset as a version overlay (M24-B, ADR 0037): what is published now, except the changeset's entries
    /// at the versions of one side. Making the token builds the overlay and stores it. Excludes <see cref="Published"/>,
    /// <see cref="Changesets"/> and <see cref="Shared"/>.
    /// </summary>
    public PreviewVersions? Versions { get; init; }

    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>
    /// The language of the field hints and labels the preview's reads carry (one of the host's languages, <c>en</c> or
    /// <c>nb</c>), or null for the creator's stored language, else the model's own.
    /// </summary>
    public string? Language { get; init; }

    public IEnumerable<ProblemError> Validate()
    {
        if (Users.UiLanguages.Check(Language, "/language") is { } language)
        {
            yield return language;
        }
    }
}

/// <summary>A published changeset and the side of it a preview token reads: <c>after</c> (the versions it published) or <c>before</c> (the versions those replaced).</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PreviewVersions
{
    public required Guid Changeset { get; init; }

    /// <summary><c>before</c> or <c>after</c>.</summary>
    public required string Side { get; init; }
}

internal static class TokenSecrets
{
    public static string New(string kind) => TokenKinds.PrefixOf(kind) + OperationExecutor.Base64Url(RandomNumberGenerator.GetBytes(24));

    /// <summary>What lists show: the prefix and the first characters.</summary>
    public static string Display(string secret) => secret[..Math.Min(secret.Length, 10)] + "…";
}

internal static class TokenSites
{
    /// <summary>
    /// Whether the latest applied manifest still declares <paramref name="site"/> (the operation's schema view can be
    /// older than a removal committed while this transaction waited for the token lock).
    /// </summary>
    public static async ValueTask<bool> DeclaredAsync(OperationContext ctx, string site, CancellationToken ct)
    {
        if (await ctx.Session.Schema.GetLatestRevisionAsync(ct).ConfigureAwait(false) is { } latest)
        {
            try
            {
                if (StoredJson.Parse(latest.ManifestJson) is JsonObject manifest && manifest["sites"] is JsonArray sites)
                {
                    return sites.Any(s => string.Equals((string?)s?["id"], site, StringComparison.Ordinal));
                }
            }
            catch (System.Text.Json.JsonException)
            {
                // Fall back to the schema this request goes by.
            }
        }
        return ctx.Schema.FindSite(site) is not null;
    }
}

internal sealed class CreateTokenHandler(AccessOptions access) : IOperationHandler<CreateToken, CreatedToken>
{
    public static readonly TimeSpan DefaultLifetime = TimeSpan.FromDays(90);

    public static readonly TimeSpan MaxLifetime = TimeSpan.FromDays(366);

    public async ValueTask<CreatedToken> Handle(CreateToken op, OperationContext ctx, CancellationToken ct)
    {
        var actor = ctx.Actor;
        var kind = op.KindOrDefault;
        OAuthClients.RefuseClientActor(actor, "create tokens");
        // Token creation and revocation are serialized for the rest of the transaction (ADR 0022's token lock): a revoke
        // that wins revokes this token too, or this creation sees the revoked creator and is refused. All times and
        // expiry checks after the wait use the clock read here, not the operation's time before it waited.
        await ctx.Session.Operations.LockTokensAsync(ct).ConfigureAwait(false);
        var now = ctx.Clock.GetUtcNow();
        if (kind != TokenKinds.Personal && !actor.HasPermission(Permissions.TokensManage))
        {
            throw Fail.Refused(RefusedReason.MissingPermission, $"Creating a {kind} token needs the permission 'tokens.manage'.",
                "Create a personal access token instead, or ask an administrator.");
        }
        if (kind == TokenKinds.Personal && actor.Kind != ActorKind.User)
        {
            throw Fail.Refused(RefusedReason.MissingPermission, "Only a user has personal access tokens.", "Create a service token (kind: service) with tokens.manage.");
        }
        var creator = actor.TokenId is { } tokenId ? await ctx.Session.Operations.GetTokenAsync(tokenId, ct).ConfigureAwait(false) : null;
        if (actor.TokenId is not null && creator is null)
        {
            throw Fail.Unauthenticated(UnauthenticatedReason.TokenRevoked, "The token creating this token no longer exists.", "Sign in again.");
        }
        TokenRow? signIn = null;
        if (creator is not null && !actor.HasPermission(Permissions.TokensManage))
        {
            // A token can't mint tokens (it could renew itself forever); a person signs in for that (the local identity,
            // OIDC in M7), or a token with tokens.manage does it. The one exception is the person's own CLI sign-in
            // (an OAuth access token of the first-party CLI client): it may mint the agent token coding agents use on
            // that machine, which goes with the sign-in's connection (revoked with it, never outliving it).
            signIn = creator;
            if (!(signIn is { Kind: TokenKinds.OAuth, Agent: false } && (bool?)signIn.Details["firstParty"] == true && op.Agent && kind == TokenKinds.Personal))
            {
                throw Fail.Refused(RefusedReason.MissingPermission, "Creating a token with a token needs the permission 'tokens.manage'.",
                    "Sign in to create a personal access token (in development: POST /api/authoring/v1/auth/local), or ask an administrator.");
            }
        }
        var scopes = kind == TokenKinds.Read ? [] : (op.Scopes ?? (actor.Scopes.Contains("*") ? Operations.Scopes.Default : actor.Scopes.Where(Operations.Scopes.Default.Contains))).Distinct(StringComparer.Ordinal).ToList();
        if (scopes.FirstOrDefault(s => !actor.HasScope(s)) is { } wider)
        {
            throw Fail.Refused(RefusedReason.MissingScope, $"A token can't have the scope '{wider}', which the token creating it doesn't carry.",
                "Ask for fewer scopes, or create it with a token that has them.");
        }
        var roles = kind == TokenKinds.Service ? (op.Roles ?? []).ToList() : [];
        if (roles.FirstOrDefault(r => access.AllRoles.All(k => k.Name != r)) is { } unknown)
        {
            throw Fail.Usage(UsageReason.BadInput, $"There is no role '{unknown}'.", $"Roles: {string.Join(", ", access.AllRoles.Select(r => r.Name))}.");
        }
        // A service token's roles hold everywhere: a permission a grant limit narrows for the actor isn't the actor's to give
        // (docs/spec/09-security.md#grant-limits-m21, M21-B's verification).
        if (AccessRules.Beyond(actor, roles, access) is { } beyond)
        {
            // tokens.manage issues tokens; it doesn't make its holder an administrator through a service token's roles.
            throw Fail.Refused(RefusedReason.MissingPermission,
                $"A service token's roles can't grant '{beyond}', which {actor.Name ?? actor.Id} doesn't have{(actor.TokenId is null ? "" : " with this token")}.",
                "Give the token roles within your own permissions, or ask an administrator.");
        }
        // A site a grant's site limit leaves out isn't there for the actor, as for a preview token.
        if (op.Site is { } site && (!await TokenSites.DeclaredAsync(ctx, site, ct).ConfigureAwait(false) || !actor.ReadsSite(site)))
        {
            throw Fail.NotFound(NotFoundReason.Site, $"There is no site '{site}'.", $"Sites: {ctx.SiteIds}.");
        }
        // Personal tokens default to 90 days; service and read tokens are long-lived by design (no default expiry) and
        // outlive a creator that merely expires, though revoking or disabling the creator revokes them too.
        var expires = op.ExpiresAt ?? (kind == TokenKinds.Personal ? now + DefaultLifetime : null);
        if (expires is { } at && (at <= now || at > now + MaxLifetime))
        {
            throw Fail.Usage(UsageReason.BadInput, "expiresAt must be in the future and at most a year away.", "Leave it out for the default (90 days for personal tokens).");
        }
        // An agent token minted by a CLI sign-in lives as long as the sign-in's connection, not its hour-long access token.
        var connectionEnd = signIn?.Details["connectionExpiresAt"] is JsonValue end && DateTimeOffset.TryParse((string?)end, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out var ends) ? ends : (DateTimeOffset?)null;
        if (kind == TokenKinds.Personal && (signIn is not null ? connectionEnd ?? actor.TokenExpiresAt : actor.TokenExpiresAt) is { } cap)
        {
            // A personal token created with a token never outlives it: the default is capped, a later expiry refused.
            if (op.ExpiresAt is { } asked && asked > cap)
            {
                throw Fail.Usage(UsageReason.BadInput, $"A token can't outlive the token creating it, which expires at {Aronia.Serialization.FieldJson.FormatInstant(cap)}.",
                    "Ask for an earlier expiresAt, or leave it out.");
            }
            expires = expires is { } e && e < cap ? e : cap;
        }
        if (op.Groups is { Count: > 0 } named && ctx.Schema.VisibilityGroups is { Count: > 0 } declared &&
            named.Where(g => !declared.Contains(g)).ToList() is { Count: > 0 } undeclared)
        {
            // Groups are declared in the model (docs/spec/04-schema.md#visibility-groups-m20): a name it doesn't declare is a typo
            // that would unlock nothing.
            throw Fail.Usage(UsageReason.BadInput, $"The model declares no visibility group {string.Join(", ", undeclared.Select(g => $"'{g}'"))}.",
                $"Declared groups: {string.Join(", ", declared.Order(StringComparer.Ordinal))}.", [new ProblemError("/groups", "badInput", string.Join(", ", undeclared))]);
        }
        await Users.StepUps.RequireToMintAsync(ctx, "Creating a token", ct).ConfigureAwait(false);
        var details = new JsonObject();
        if (creator is not null)
        {
            // Every token made with another belongs to it: revoking the creator, or ending its connection, session or
            // user, revokes this one too. The creator is locked FOR SHARE, so a concurrent revoke waits and then includes
            // this token, or won the race and this creation is refused (docs/spec/09-security.md#identity).
            var connection = await TokenConnections.BindAsync(ctx, creator, ct).ConfigureAwait(false);
            creator = await ctx.Session.Operations.LockTokenAsync(creator.Id, ct).ConfigureAwait(false);
            now = ctx.Clock.GetUtcNow();
            if (creator is null || creator.RevokedAt is not null)
            {
                throw Fail.Unauthenticated(UnauthenticatedReason.TokenRevoked, "The token creating this token was revoked.", "Sign in again.");
            }
            if (creator.ExpiresAt is { } creatorExpires && creatorExpires <= now)
            {
                throw Fail.Unauthenticated(UnauthenticatedReason.TokenExpired, "The token creating this token has expired.", "Sign in again.");
            }
            details["parent"] = creator.Id.ToString();
            if (connection is not null)
            {
                details["authorization"] = connection;
            }
        }
        if (op.Groups is { Count: > 0 } groups)
        {
            details["groups"] = new JsonArray([.. groups.Distinct(StringComparer.Ordinal).Select(g => (JsonNode)g)]);
        }
        if (kind == TokenKinds.Personal)
        {
            TokenUsers.Stamp(details, actor.Id, await ctx.Session.Identity.GetUserAsync(actor.Id, ct).ConfigureAwait(false));
        }
        if (actor.Id == Actor.LocalDeveloperId || (creator is not null && LocalDeveloperCredentials.Made(creator)))
        {
            LocalDeveloperCredentials.Stamp(details);
        }
        var secret = TokenSecrets.New(kind);
        var row = new TokenRow(ctx.NewId(), kind, OperationExecutor.HashToken(secret), TokenSecrets.Display(secret), op.Name.Trim(),
            kind == TokenKinds.Personal ? actor.Id : null, op.Client ?? (kind == TokenKinds.Personal ? null : op.Name.Trim()), op.Agent || actor.Agent,
            scopes, roles, op.Site, details, now, actor.ToRef(), expires, null, null);
        await ctx.Session.Operations.InsertTokenAsync(row, ct).ConfigureAwait(false);
        TokenEvents.Emit(ctx, EventTypes.TokenCreated, row);
        return new CreatedToken(TokenView.From(row), secret);
    }
}

internal sealed class ListTokensHandler : IOperationHandler<ListTokens, TokenList>
{
    public async ValueTask<TokenList> Handle(ListTokens op, OperationContext ctx, CancellationToken ct)
    {
        if (op.All && !ctx.Actor.HasPermission(Permissions.TokensManage))
        {
            throw Fail.Refused(RefusedReason.MissingPermission, "Listing everyone's tokens needs the permission 'tokens.manage'.", "List your own (leave out all).");
        }
        var rows = await ctx.Session.Operations.ListTokensAsync(op.All ? null : ctx.Actor.Id, Math.Clamp(op.Limit ?? 50, 1, 500), ct).ConfigureAwait(false);
        return new TokenList([.. rows.Select(TokenView.From)], null);
    }
}

internal sealed class RevokeTokenHandler(AccessOptions access, TokenAuthenticator authenticator) : IOperationHandler<RevokeToken, TokenView>
{
    public async ValueTask<TokenView> Handle(RevokeToken op, OperationContext ctx, CancellationToken ct)
    {
        var row = await ctx.Session.Operations.GetTokenAsync(op.Token, ct).ConfigureAwait(false);
        if (row is null || (row.UserId != ctx.Actor.Id && !ctx.Actor.HasPermission(Permissions.TokensManage)))
        {
            throw Fail.NotFound(NotFoundReason.Token, $"There is no token '{op.Token}' of yours.", "List your tokens with tokens.list.");
        }
        if (row.UserId is { } owner && owner != ctx.Actor.Id && await ctx.Session.Identity.GetUserAsync(owner, ct).ConfigureAwait(false) is var user)
        {
            // Another user's token: only someone with every permission that user holds acts on their access (as for users.disable).
            await Users.UserViews.CheckManageableAsync(ctx, access, user ?? new UserRow(owner, null, null, ctx.Now, null), "revoke their tokens", ct).ConfigureAwait(false);
        }
        if (row.RevokedAt is null)
        {
            // The preview tokens it created go with it.
            var revoked = await ctx.Session.Operations.RevokeTokenAsync(row.Id, ctx.Now, ct).ConfigureAwait(false);
            row = row with { RevokedAt = ctx.Now };
            await Changesets.ChangesetReviews.VoidRevokedAsync(ctx, ct).ConfigureAwait(false);
            TokenEvents.Emit(ctx, EventTypes.TokenRevoked, row);
            ctx.OnCommitted(() =>
            {
                foreach (var hash in revoked.Append(row.TokenHash))
                {
                    authenticator.Forget(hash);
                }
            });
        }
        return TokenView.From(row);
    }
}

internal sealed class CreatePreviewTokenHandler(Content.IUrlSites? hosts = null) : IOperationHandler<CreatePreviewToken, CreatedToken>
{
    /// <summary>The longest a preview token lives (its <c>expiresAt</c> at most this far away).</summary>
    public static readonly TimeSpan MaxLifetime = TimeSpan.FromHours(24);

    public async ValueTask<CreatedToken> Handle(CreatePreviewToken op, OperationContext ctx, CancellationToken ct)
    {
        var language = op.Language ?? (ctx.Actor.Kind == ActorKind.User
            ? (await ctx.Session.Identity.GetUserAsync(ctx.Actor.Id, ct).ConfigureAwait(false))?.Language
            : null);
        if (language is not null && !Users.UiLanguages.All.Contains(language))
        {
            language = null;
        }
        if (op.Versions is { } pinned)
        {
            // A version overlay's rows go with its changeset: its lock, shared, comes before the token lock and anything
            // written (ADR 0022's order: changeset locks, then the token lock).
            await ctx.Content.LockChangesetAsync(pinned.Changeset, exclusive: false, ct).ConfigureAwait(false);
        }
        // Token creation and revocation are serialized for the rest of the transaction (ADR 0022's token lock).
        await ctx.Session.Operations.LockTokensAsync(ct).ConfigureAwait(false);
        var now = ctx.Clock.GetUtcNow();
        // A site a grant's site limit leaves out isn't there for the actor (docs/spec/09-security.md#grant-limits-m21).
        if (!await TokenSites.DeclaredAsync(ctx, op.Site, ct).ConfigureAwait(false) || !ctx.Actor.ReadsSite(op.Site))
        {
            throw Fail.NotFound(NotFoundReason.Site, $"There is no site '{op.Site}'.", $"Sites: {ctx.SiteIds}.");
        }
        // A preview token reads drafts, so its creator must be able to read them: the site's content and every changeset
        // in the stack (content.read; a site limit narrows the site, above).
        if (!ctx.Actor.HasPermission(Permissions.ContentRead))
        {
            throw Fail.Refused(RefusedReason.MissingPermission, $"Previewing '{op.Site}' needs the permission 'content.read'.", "Ask for a role that reads content.");
        }
        var published = op.Published == true;
        if (published && (op.Shared || (op.Changesets ?? []).Count > 0))
        {
            throw Fail.Usage(UsageReason.BadInput, "A preview token reads either what is published only (published: true) or a stack (changesets, shared), not both.",
                "Leave out changesets and shared with published: true.",
                [new ProblemError(op.Shared ? "/shared" : "/changesets", "badInput", "published excludes a stack")]);
        }
        if (op.Versions is { } versions)
        {
            if (published || op.Shared || (op.Changesets ?? []).Count > 0)
            {
                throw Fail.Usage(UsageReason.BadInput, "A preview token reads a version overlay (versions) on its own: not with published, changesets or shared.",
                    "Leave out published, changesets and shared with versions.",
                    [new ProblemError(published ? "/published" : op.Shared ? "/shared" : "/changesets", "badInput", "versions excludes the other forms")]);
            }
            if (versions.Side is not (VersionPin.Before or VersionPin.After))
            {
                throw Fail.Usage(UsageReason.BadInput, $"A version overlay's side is before or after, not '{versions.Side}'.", "Send side: before or side: after.",
                    [new ProblemError("/versions/side", "badInput", versions.Side)]);
            }
            var changeset = await Changesets.ChangesetRules.GetAsync(ctx, versions.Changeset, ct).ConfigureAwait(false);
            if (changeset.State != Changesets.ChangesetStates.Published)
            {
                throw Fail.Conflict(ConflictReason.ChangesetNotPublished, $"The changeset '{versions.Changeset}' is {changeset.State}: only a published changeset has versions to compare.",
                    "Preview an open changeset with changesets (its after side) and published: true (its before side).");
            }
            // Its changeset is locked above (shared), before the token lock and anything written.
            // The site is declared (above), though perhaps only by a manifest newer than the one this request goes by.
            var site = ctx.Schema.FindSite(op.Site)
                ?? throw Fail.NotFound(NotFoundReason.Site, $"There is no site '{op.Site}' in the model this host runs yet.", "Try again once the host follows the applied model.");
            var overlay = await Entries.VersionOverlayBuilder.BuildAsync(ctx, changeset, versions.Side, site, ct).ConfigureAwait(false);
            return await IssueAsync(op, ctx, new JsonObject
            {
                ["changesets"] = new JsonArray(),
                ["shared"] = false,
                ["versions"] = new JsonObject
                {
                    ["changeset"] = changeset.Id.ToString(), ["side"] = versions.Side, ["overlay"] = overlay.LayerId.ToString(), ["schemaHash"] = overlay.SchemaHash,
                },
            }, language, now, ct).ConfigureAwait(false);
        }
        if (!published && !op.Shared && (op.Changesets ?? []).Count == 0)
        {
            throw Fail.Usage(UsageReason.BadInput, "A preview token names a stack: changesets, the shared drafts (shared: true), or both; or published: true for what is published only.", "Send shared: true to preview the shared drafts.",
                [new ProblemError("/changesets", "badInput", "empty stack")]);
        }
        if ((op.Changesets ?? []).Count > 10 || (op.Changesets ?? []).Distinct().Count() != (op.Changesets ?? []).Count)
        {
            throw Fail.Usage(UsageReason.BadInput, "A preview stack names up to 10 changesets, each once.", null, [new ProblemError("/changesets", "badInput", "too many or repeated")]);
        }
        foreach (var id in op.Changesets ?? [])
        {
            var changeset = await Changesets.ChangesetRules.GetAsync(ctx, id, ct).ConfigureAwait(false);
            if (changeset.State is Changesets.ChangesetStates.Published or Changesets.ChangesetStates.Abandoned)
            {
                throw Fail.Conflict(ConflictReason.ChangesetNotOpen, $"The changeset '{id}' is {changeset.State}: it has nothing left to preview.", "Preview open, in-review, approved or scheduled changesets.");
            }
        }
        var details = new JsonObject
        {
            ["changesets"] = new JsonArray([.. (op.Changesets ?? []).Select(c => (JsonNode)c.ToString())]),
            ["shared"] = op.Shared,
        };
        if (published)
        {
            details["published"] = true;
        }
        return await IssueAsync(op, ctx, details, language, now, ct).ConfigureAwait(false);
    }

    private async ValueTask<CreatedToken> IssueAsync(CreatePreviewToken op, OperationContext ctx, JsonObject details, string? language, DateTimeOffset now, CancellationToken ct)
    {
        if (language is not null)
        {
            details["language"] = language;
        }
        var expires = op.ExpiresAt ?? now.AddHours(1);
        if (expires <= now || expires > now + MaxLifetime)
        {
            throw Fail.Usage(UsageReason.BadInput, "A preview token's expiresAt must be in the future and at most 24 hours away.", "Leave it out for one hour.");
        }
        if (ctx.Actor.TokenExpiresAt is { } cap)
        {
            // Like a personal token, a preview token never outlives the token that created it.
            if (op.ExpiresAt is { } asked && asked > cap)
            {
                throw Fail.Usage(UsageReason.BadInput, $"A preview token can't outlive the token creating it, which expires at {Aronia.Serialization.FieldJson.FormatInstant(cap)}.",
                    "Ask for an earlier expiresAt, or leave it out.");
            }
            expires = expires < cap ? expires : cap;
        }
        var secret = TokenSecrets.New(TokenKinds.Preview);
        if (ctx.Actor.TokenId is { } parent)
        {
            var creator = await ctx.Session.Operations.GetTokenAsync(parent, ct).ConfigureAwait(false);
            var connection = await TokenConnections.BindAsync(ctx, creator, ct).ConfigureAwait(false);
            creator = await ctx.Session.Operations.LockTokenAsync(parent, ct).ConfigureAwait(false);
            now = ctx.Clock.GetUtcNow();
            if (creator is null || creator.RevokedAt is not null)
            {
                throw Fail.Unauthenticated(UnauthenticatedReason.TokenRevoked, "The token creating this preview token was revoked.", "Sign in again.");
            }
            if (creator.ExpiresAt is { } creatorExpires && creatorExpires <= now)
            {
                throw Fail.Unauthenticated(UnauthenticatedReason.TokenExpired, "The token creating this preview token has expired.", "Sign in again.");
            }
            // Revoking the token that created it revokes the preview token too, and so does revoking the connection
            // that token belongs to (an OAuth access token's, which is purged a day after it expires).
            details["parent"] = creator.Id.ToString();
            if (connection is not null)
            {
                details["authorization"] = connection;
            }
            if (LocalDeveloperCredentials.Made(creator))
            {
                LocalDeveloperCredentials.Stamp(details);
            }
        }
        var row = new TokenRow(ctx.NewId(), TokenKinds.Preview, OperationExecutor.HashToken(secret), TokenSecrets.Display(secret), "Preview",
            ctx.Actor.Id, ctx.Actor.Client, ctx.Actor.Agent, [], [], op.Site, details, now, ctx.Actor.ToRef(), expires, null, null);
        await ctx.Session.Operations.InsertTokenAsync(row, ct).ConfigureAwait(false);
        TokenEvents.Emit(ctx, EventTypes.TokenCreated, row);
        return new CreatedToken(TokenView.From(row), secret)
        {
            Url = hosts?.AddressOf(op.Site).Preview is { } template ? Content.SiteAddress.PreviewUrl(template, secret) : null,
        };
    }
}

/// <summary>
/// Tokens made by a connection's tokens belong to the connection (docs/spec/09-security.md#identity): an OAuth access
/// token carries its authorization as <c>details.authorization</c>, and so does every token made with it (the CLI
/// sign-in's agent token, preview tokens) or with one of those. Revoking the connection (logout, reuse detection, a
/// revoked refresh token) revokes them all by that id, so a child outlives neither the connection nor the purge of the
/// hour-long access token that made it.
/// </summary>
internal static class TokenConnections
{
    /// <summary>
    /// The connection a token made with <paramref name="creator"/> belongs to, or null. The connection is locked
    /// (<c>FOR SHARE</c>) for the rest of the transaction, so a concurrent revoke either waits and then revokes the new
    /// token too, or wins and this creation is refused.
    /// </summary>
    public static async ValueTask<string?> BindAsync(OperationContext ctx, TokenRow? creator, CancellationToken ct)
    {
        if (creator?.Details["authorization"] is not JsonValue value || !Guid.TryParse((string?)value, out var id))
        {
            return null;
        }
        var authorization = await ctx.Session.Identity.LockAuthorizationAsync(id, ct).ConfigureAwait(false);
        if (authorization is null || authorization.RevokedAt is not null || authorization.ExpiresAt <= ctx.Clock.GetUtcNow())
        {
            throw Fail.Unauthenticated(UnauthenticatedReason.TokenRevoked, "The sign-in this token belongs to was revoked or has expired.", "Sign in again.");
        }
        return id.ToString();
    }
}

/// <summary>
/// How long a sign-in is good for without being asked about again: as long as the authenticator keeps what it read, and only
/// while no token or user's access changed in this process since (<paramref name="Changes"/>, its count of those).
/// </summary>
internal sealed record SignInLook(DateTimeOffset Until, long Changes);

/// <summary>
/// A user's token is that user's, not a later user's with the same id (docs/spec/09-security.md#identity): made while the
/// user's row existed, it names the row's creation time (<c>details.userSince</c>), and <see cref="TokenAuthenticator"/>
/// refuses it once the row is gone or was made again (the user deleted, then invited again).
/// </summary>
public static class TokenUsers
{
    public static void Stamp(JsonObject details, string userId, UserRow? user)
    {
        ArgumentNullException.ThrowIfNull(details);
        if (user is not null && userId != Actor.LocalDeveloperId)
        {
            details["userSince"] = user.CreatedAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    /// <summary>Whether a token still belongs to its user: unstamped, or stamped with the current row's creation time.</summary>
    public static bool BelongsTo(TokenRow row, UserAccess? userAccess)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (row.Details["userSince"] is not JsonValue value || !DateTimeOffset.TryParse((string?)value, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out var since))
        {
            return true;
        }
        return userAccess?.Since is { } current && current == since;
    }
}

internal static class TokenEvents
{
    public static void Emit(OperationContext ctx, EventType type, TokenRow row) =>
        ctx.Emit(type, null, new TokenPayload(row.Id, row.Kind, row.Name, row.UserId, row.Client, row.Scopes, row.SiteId), AroniaJson.Context.TokenPayload);
}

/// <summary><c>token.created</c> and <c>token.revoked</c> (audit): never the secret.</summary>
public sealed record TokenPayload(Guid Token, string Kind, string Name, string? User, string? Client, IReadOnlyList<string> Scopes, string? Site);

/// <summary>
/// Validates Authoring API bearer tokens (personal access and service tokens) into actors, with a short in-process
/// cache, so revoking takes effect within seconds (docs/spec/09-security.md#identity). Effective rights are the
/// user's grants (or a service token's roles) narrowed by the token's scopes.
/// </summary>
public sealed class TokenAuthenticator(IStorage storage, AccessOptions access, TimeProvider clock, HostInfo? host = null)
{
    /// <summary>
    /// The local developer is an identity of development only: no token of it, made by it or made through its credentials
    /// (<see cref="LocalDeveloperCredentials"/>; personal, agent, OAuth, preview, read and service tokens) signs in
    /// anywhere else, so a development database restored on another host grants nothing through it.
    /// </summary>
    private bool LocalDeveloperAllowed => LocalDeveloperCredentials.AllowedOn(host);

    private ProblemException LocalDeveloperRefused() =>
        Fail.Unauthenticated(UnauthenticatedReason.InvalidToken,
            $"The token is the local developer's (or was made with its credentials), an identity of development only, and this host runs as '{host?.Environment ?? "production"}'.",
            "Sign in as a user of this environment (aronia login), or create a token as one.");

    /// <summary>How long a validated token is trusted without reading it again.</summary>
    public static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How many validations are held, of tokens and of preview tokens by id: when there are as many, all are let go and read
    /// again as they are asked for, so tokens that aren't used any more (access tokens live an hour) don't stay.
    /// </summary>
    internal int Capacity { get; init; } = 10_000;

    /// <summary>
    /// A validated token, with its user's access where that was read with it (<see cref="AuthenticateAsync"/>): neither is
    /// trusted after <paramref name="Until"/>. Reading the token alone again (<see cref="FindAsync"/>, which the rate limits come
    /// to first) never lengthens what was read of its user.
    /// </summary>
    private sealed record Validated(TokenRow Row, DateTimeOffset Until, bool HasAccess = false, UserAccess? Access = null);

    private readonly ConcurrentDictionary<string, Validated> _cache = new(StringComparer.Ordinal);

    /// <summary>How many validated tokens are held (a test's view of the cache).</summary>
    internal int Held => _cache.Count;

    /// <summary>
    /// How often a token or a user's access was let go here. Counted after the cache dropped it, and read before the cache or
    /// storage is: whoever read something older than a change holds an older count.
    /// </summary>
    private long _changes;

    private void Keep<TKey, TValue>(ConcurrentDictionary<TKey, TValue> cache, TKey key, TValue value) where TKey : notnull
    {
        if (cache.Count >= Capacity)
        {
            cache.Clear();
        }
        cache[key] = value;
    }

    /// <summary>
    /// Keeps what was read unless a token or a user's access changed since <paramref name="changes"/> was read. Looked at
    /// again once it is stored: a change in between may have dropped the user's cached tokens just before this one was there.
    /// </summary>
    private void KeepUnlessChanged<TKey, TValue>(ConcurrentDictionary<TKey, TValue> cache, TKey key, TValue value, long changes) where TKey : notnull
    {
        if (changes != Volatile.Read(ref _changes))
        {
            return;
        }
        Keep(cache, key, value);
        if (changes != Volatile.Read(ref _changes))
        {
            cache.TryRemove(key, out _);
        }
    }

    /// <summary>Whether a bearer value looks like one of Aronia's tokens.</summary>
    public static bool IsAroniaToken(string token) =>
        token.Length > 4 && token[0] == 'a' && token[1] == 'r' && token[2] is 'u' or 's' or 'r' or 'p' or 'o' && token[3] == '_';

    /// <summary>
    /// A Query API token (read or preview): valid, not revoked, not expired. Authoring tokens are refused there, as
    /// read tokens are on the Authoring API.
    /// </summary>
    public async ValueTask<TokenRow> AuthenticateQueryTokenAsync(string token, CancellationToken cancellationToken)
    {
        var row = await FindAsync(token, cancellationToken).ConfigureAwait(false);
        if (row is null || TokenKinds.IsAuthoring(row.Kind))
        {
            throw Fail.Unauthenticated(UnauthenticatedReason.InvalidToken, "The token isn't valid on the Query API.",
                row is null ? "Check the token." : "Personal access and service tokens work only on the Authoring API; use a read token (arr_).");
        }
        Check(row);
        if (!LocalDeveloperAllowed && LocalDeveloperCredentials.Made(row))
        {
            throw LocalDeveloperRefused();
        }
        return row;
    }

    private readonly ConcurrentDictionary<Guid, (TokenRow? Row, DateTimeOffset Until)> _byId = new();

    /// <summary>Whether the preview token with this id is live (<see cref="LivePreviewTokenAsync"/>).</summary>
    public async ValueTask<bool> PreviewTokenLiveAsync(Guid id, CancellationToken cancellationToken) =>
        await LivePreviewTokenAsync(id, cancellationToken).ConfigureAwait(false) is not null;

    /// <summary>
    /// The preview token with this id while it is live (not revoked, not expired, allowed on this host), else null; read by id
    /// and cached like a validation. A preview asset URL (docs/spec/07-frontend.md#images-in-a-preview) names its token this way.
    /// </summary>
    public async ValueTask<TokenRow?> LivePreviewTokenAsync(Guid id, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        TokenRow? row;
        var changes = Volatile.Read(ref _changes);
        if (_byId.TryGetValue(id, out var cached) && cached.Until > now)
        {
            row = cached.Row;
        }
        else
        {
            await using (var session = await storage.BeginReadAsync(cancellationToken).ConfigureAwait(false))
            {
                row = await session.Operations.GetTokenAsync(id, cancellationToken).ConfigureAwait(false);
            }
            KeepUnlessChanged(_byId, id, (row, now + CacheLifetime), changes);
        }
        return row is not null && row.Kind == TokenKinds.Preview && Valid(row, now) && (LocalDeveloperAllowed || !LocalDeveloperCredentials.Made(row)) ? row : null;
    }

    /// <summary>
    /// Who a token's requests count as for rate limits, from the cache only: its row while a validation of it is cached
    /// and it is valid (any kind of token), else null.
    /// </summary>
    public TokenRow? Cached(string token)
    {
        if (!IsAroniaToken(token))
        {
            return null;
        }
        var now = clock.GetUtcNow();
        return _cache.TryGetValue(Convert.ToHexString(OperationExecutor.HashToken(token)), out var cached) && cached.Until > now && Valid(cached.Row, now) ? cached.Row : null;
    }

    /// <summary>Who a token's requests count as for rate limits: its row when the token is valid (any kind), else null; read as authentication reads it, and cached with it.</summary>
    public async ValueTask<TokenRow?> IdentifyAsync(string token, CancellationToken cancellationToken)
    {
        if (!IsAroniaToken(token))
        {
            return null;
        }
        var row = await FindAsync(token, cancellationToken).ConfigureAwait(false);
        return row is not null && Valid(row, clock.GetUtcNow()) ? row : null;
    }

    private static bool Valid(TokenRow row, DateTimeOffset now) => row.RevokedAt is null && (row.ExpiresAt is not { } expires || expires > now);

    private void Check(TokenRow row)
    {
        if (row.RevokedAt is not null)
        {
            throw Fail.Unauthenticated(UnauthenticatedReason.TokenRevoked, "The token was revoked.", "Create a new token.");
        }
        if (row.ExpiresAt is { } expires && expires <= clock.GetUtcNow())
        {
            throw Fail.Unauthenticated(UnauthenticatedReason.TokenExpired, "The token has expired.", "Create a new token.");
        }
    }

    /// <summary>Whether a token's use is recorded (<c>lastUsedAt</c>, once a minute): never by a site-only host, which writes nothing.</summary>
    private bool Touches(TokenRow? row, DateTimeOffset now) =>
        host?.SiteOnly != true && row is { RevokedAt: null } && (row.LastUsedAt is null || row.LastUsedAt < now.AddMinutes(-1));

    private async ValueTask<TokenRow?> FindAsync(string token, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var key = Convert.ToHexString(OperationExecutor.HashToken(token));
        var changes = Volatile.Read(ref _changes);
        if (_cache.TryGetValue(key, out var cached) && cached.Until > now)
        {
            return cached.Row;
        }
        await using var session = await storage.BeginAsync(cancellationToken).ConfigureAwait(false);
        var row = await session.Operations.FindTokenAsync(OperationExecutor.HashToken(token), cancellationToken).ConfigureAwait(false);
        if (Touches(row, now))
        {
            await session.Operations.TouchTokenAsync(row!.Id, now, cancellationToken).ConfigureAwait(false);
        }
        await session.CommitAsync(cancellationToken).ConfigureAwait(false);
        if (row is not null)
        {
            KeepUnlessChanged(_cache, key, new Validated(row, now + CacheLifetime), changes);
        }
        return row;
    }

    /// <summary>
    /// The actor a token signs in as on <paramref name="audience"/> (the Authoring API by default, or the remote MCP
    /// server); throws an <c>unauthenticated</c> problem when it doesn't. An OAuth access token works only on the resource
    /// it was issued for; on the MCP server only OAuth access tokens work (it accepts no token issued for another use).
    /// A user's rights are their grants (configuration and storage, read with the token and cached with it), none when
    /// the user is disabled.
    /// </summary>
    public async ValueTask<Actor> AuthenticateAsync(string token, CancellationToken cancellationToken, string audience = TokenAudiences.Authoring)
    {
        var now = clock.GetUtcNow();
        var key = Convert.ToHexString(OperationExecutor.HashToken(token));
        TokenRow? row;
        UserAccess? userAccess;
        var look = new SignInLook(now + CacheLifetime, Volatile.Read(ref _changes));
        if (_cache.TryGetValue(key, out var cached) && cached.Until > now && cached.HasAccess)
        {
            row = cached.Row;
            userAccess = cached.Access;
            look = look with { Until = cached.Until };
        }
        else
        {
            await using var session = await storage.BeginAsync(cancellationToken).ConfigureAwait(false);
            row = await session.Operations.FindTokenAsync(OperationExecutor.HashToken(token), cancellationToken).ConfigureAwait(false);
            if (Touches(row, now))
            {
                await session.Operations.TouchTokenAsync(row!.Id, now, cancellationToken).ConfigureAwait(false);
            }
            userAccess = row is { UserId: { } userId } && row.Kind != TokenKinds.Service
                ? await AccessGrants.LoadInSessionAsync(session.Identity, access, userId, now, SessionOf(row), cancellationToken).ConfigureAwait(false)
                : null;
            await session.CommitAsync(cancellationToken).ConfigureAwait(false);
            if (row is not null)
            {
                KeepUnlessChanged(_cache, key, new Validated(row, look.Until, true, userAccess), look.Changes);
            }
        }
        if (row is null || !TokenKinds.IsAuthoring(row.Kind))
        {
            throw Fail.Unauthenticated(UnauthenticatedReason.InvalidToken, "The token isn't valid on the Authoring API.",
                row is null ? "Check the token." : "Read and preview tokens work only on the Query API; use a personal access token.");
        }
        Check(row);
        CheckUser(row, userAccess);
        if (row.Kind == TokenKinds.OAuth ? (string?)row.Details["audience"] != audience : audience != TokenAudiences.Authoring)
        {
            throw Fail.Unauthenticated(UnauthenticatedReason.InvalidToken,
                row.Kind == TokenKinds.OAuth ? "This access token was issued for another resource." : "Only OAuth access tokens issued for this server work here.",
                audience == TokenAudiences.Mcp ? "Sign in through the MCP server's OAuth flow (its protected resource metadata names the authorization server)." : "Request a token with this resource as its resource indicator.");
        }
        var service = IsService(row);
        var (permissions, grants) = RightsOf(row, userAccess, row.Scopes);
        var serviceId = row.Kind == TokenKinds.OAuth && (string?)row.Details["clientId"] is { } clientId ? OAuthClients.ActorId(clientId) : "service:" + row.Id;
        return service
            ? new Actor(ActorKind.Service, serviceId, row.Name, row.Client, row.Scopes)
            {
                Agent = row.Agent, Permissions = permissions, TokenId = row.Id, TokenExpiresAt = row.ExpiresAt, Look = look,
            }
            : new Actor(ActorKind.User, row.UserId!, row.UserId == Actor.LocalDeveloperId ? "Local developer" : (string?)row.Details["userName"] ?? row.UserId, row.Client ?? row.Name, row.Scopes)
            {
                Agent = row.Agent, Permissions = permissions, TokenId = row.Id, TokenExpiresAt = row.ExpiresAt, UserSince = userAccess?.Since, Look = look,
                Grants = grants, Lapsed = Actor.LapsedOf(userAccess, access, row.Scopes),
                SessionId = SessionOf(row),
                RegisteredClient = row.Kind == TokenKinds.OAuth,
            };
    }

    /// <summary>The session on the host's pages a token was given to its page by; null for a connection's and a personal one, however it was made.</summary>
    private static Guid? SessionOf(TokenRow row) => (string?)row.Details["session"] is { } boundTo && Guid.TryParse(boundTo, out var id) ? id : null;

    /// <summary>A service token, or a service client's access token (client credentials: OAuth, no user), acts as a service with its roles.</summary>
    private static bool IsService(TokenRow row) => row.Kind == TokenKinds.Service || (row.Kind == TokenKinds.OAuth && row.UserId is null);

    /// <summary>What a token gives with these scopes: its roles', or its user's grants with their limits (docs/spec/09-security.md#grant-limits-m21; the local developer's are everything).</summary>
    private (IReadOnlyList<string> Permissions, IReadOnlyList<ActorGrant>? Grants) RightsOf(TokenRow row, UserAccess? userAccess, IReadOnlyList<string> scopes) => IsService(row)
        ? (AccessRules.Effective(AccessRules.Granted(row.Roles, access.AllRoles), scopes), null)
        : (AccessRules.Effective(userAccess?.Permissions ?? access.GrantedTo(row.UserId!), scopes),
            AccessRules.EffectiveGrants(userAccess?.Grants ?? access.GrantsOf(row.UserId!), access.AllRoles, scopes));

    /// <summary>Refuses a token of the local developer outside development, a disabled user's, and one whose user was deleted.</summary>
    private void CheckUser(TokenRow row, UserAccess? userAccess)
    {
        if (!LocalDeveloperAllowed && LocalDeveloperCredentials.Made(row))
        {
            throw LocalDeveloperRefused();
        }
        if (userAccess is { Disabled: true })
        {
            throw Fail.Unauthenticated(UnauthenticatedReason.TokenRevoked, "The token's user is disabled.", "Ask an administrator.");
        }
        if (row.UserId is not null && row.Kind != TokenKinds.Service && !TokenUsers.BelongsTo(row, userAccess))
        {
            throw Fail.Unauthenticated(UnauthenticatedReason.TokenRevoked, "The token's user was deleted.", "Sign in again.");
        }
    }

    /// <summary>
    /// The actor as a request that arrived now would sign in: a request's body can arrive long after its token was looked at.
    /// Nothing is read while the first look still counts, which is as long as it would for a new request with the same token
    /// here: within <see cref="CacheLifetime"/> of being read, its token not expired, and no token or access changed by this
    /// process since. An actor without a token (the host's own code) is as it was made.
    /// </summary>
    public async ValueTask<Actor> CurrentAsync(Actor actor, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var now = clock.GetUtcNow();
        if (actor.TokenId is null ||
            (actor.Look is { } look && look.Until > now && look.Changes == Volatile.Read(ref _changes) && !(actor.TokenExpiresAt <= now)))
        {
            return actor;
        }
        await using var session = await storage.BeginReadAsync(cancellationToken).ConfigureAwait(false);
        return await CurrentAsync(session, actor, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// <see cref="CurrentAsync(Actor, CancellationToken)"/> read in a transaction, whatever was read before it: what a write goes
    /// by, on every host. Only the rights are new (its roles' or grants', narrowed by the scopes the actor has): who acts, through which client and
    /// session, and what narrows it (<see cref="Actor.Assistant"/>, <see cref="Actor.ConfinedTo"/>, <see cref="Actor.WithholdsPersonalData"/>) stay.
    /// </summary>
    internal async ValueTask<Actor> CurrentAsync(IStorageSession session, Actor actor, CancellationToken cancellationToken)
    {
        if (actor.TokenId is not { } tokenId)
        {
            return actor;
        }
        var now = clock.GetUtcNow();
        var look = new SignInLook(now + CacheLifetime, Volatile.Read(ref _changes));
        var rows = await session.Operations.GetSignInAsync(tokenId, cancellationToken).ConfigureAwait(false)
            ?? throw Fail.Unauthenticated(UnauthenticatedReason.TokenRevoked, "The token was revoked (or its user deleted).", "Sign in again.");
        var row = rows.Token;
        // The assistant's turn goes by the person's session, which it checks before each step and which outlasts the session's
        // short tokens: one that expired under the turn is no end of it while the session is live (signing out ends both).
        if (!(row.RevokedAt is null && row.ExpiresAt <= now && actor is { IsAssistant: true, SessionId: { } sessionId } &&
              await session.Identity.GetSessionAsync(sessionId, cancellationToken).ConfigureAwait(false) is { RevokedAt: null } live && live.UserId == actor.Id && live.ExpiresAt > now))
        {
            Check(row);
        }
        var userAccess = IsService(row) ? null : AccessGrants.Of(access, row.UserId!, rows.User, rows.Grants, now);
        if (userAccess is not null &&
            await AccessGrants.ThroughAsync(session.Identity, userAccess, row.UserId!, now, SessionOf(row), cancellationToken).ConfigureAwait(false) is { } through)
        {
            userAccess = AccessGrants.Of(access, row.UserId!, rows.User, rows.Grants, now, through);
        }
        CheckUser(row, userAccess);
        if (actor.UserSince is { } since && userAccess?.Since != since)
        {
            throw Fail.Unauthenticated(UnauthenticatedReason.TokenRevoked, "The token's user was deleted.", "Sign in again.");
        }
        var (permissions, grants) = RightsOf(row, userAccess, actor.Scopes);
        return actor with { Permissions = permissions, Grants = grants, Lapsed = Actor.LapsedOf(userAccess, access, actor.Scopes), TokenExpiresAt = row.ExpiresAt, UserSince = userAccess?.Since, Look = look };
    }

    /// <summary>
    /// Drops the cached tokens of a user whose access changed (roles set, disabled, enabled) at once on this replica;
    /// others see the change within <see cref="CacheLifetime"/>.
    /// </summary>
    public void ForgetUser(string userId)
    {
        // Counted before and after: a sign-in that read the old rights drops what it keeps meanwhile (KeepUnlessChanged), and one
        // that finds an entry about to go doesn't take it for the newest (CurrentAsync).
        Interlocked.Increment(ref _changes);
        foreach (var (key, entry) in _cache)
        {
            if (entry.Row.UserId == userId)
            {
                _cache.TryRemove(key, out _);
            }
        }
        foreach (var (id, entry) in _byId)
        {
            if (entry.Row?.UserId == userId)
            {
                _byId.TryRemove(id, out _);
            }
        }
        Interlocked.Increment(ref _changes);
    }

    /// <summary>Drops a revoked token from the cache at once (on this replica; others within <see cref="CacheLifetime"/>).</summary>
    public void Forget(byte[] tokenHash)
    {
        Interlocked.Increment(ref _changes);
        _cache.TryRemove(Convert.ToHexString(tokenHash), out _);
        // A preview token's asset URLs are checked by id (LivePreviewTokenAsync): they stop working at once too.
        foreach (var (id, entry) in _byId)
        {
            if (entry.Row is { } row && row.TokenHash.AsSpan().SequenceEqual(tokenHash))
            {
                _byId.TryRemove(id, out _);
            }
        }
        Interlocked.Increment(ref _changes);
    }
}
