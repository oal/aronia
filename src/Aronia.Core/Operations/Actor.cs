using System.Text.Json.Serialization;
using Aronia.Json;

namespace Aronia.Operations;

[JsonConverter(typeof(CamelCaseEnumConverter<ActorKind>))]
public enum ActorKind
{
    User,
    Service,
    System,
}

/// <summary>The user and client behind an action, with the scopes the request carries.</summary>
public sealed record Actor(ActorKind Kind, string Id, string? Name, string? Client, IReadOnlyList<string> Scopes)
{
    /// <summary>
    /// Whether the client is an agent (an MCP host, or the CLI reporting <c>agent: true</c>). The mark stored on a token or
    /// a service client is enforced for operations marked <c>NoAgents</c>; whoever makes a token with a person's own
    /// credentials still chooses whether it is marked. It also drives defaults and labels (agents write to their per-client
    /// changeset by default).
    /// </summary>
    public bool Agent { get; init; }

    /// <summary>Aronia itself, for startup work such as applying schema plans.</summary>
    public static Actor System { get; } = new(ActorKind.System, "system", "Aronia", null, ["*"]) { Permissions = [Access.Permissions.All] };

    /// <summary>The local developer identity: development environments only. It is granted everything.</summary>
    public static Actor LocalDeveloper(string client) =>
        new(ActorKind.User, LocalDeveloperId, "Local developer", client, ["*"]) { Permissions = LocalDeveloperPermissions };

    /// <summary>
    /// What the local developer (an identity of development only) may do: everything, the explicit permissions included,
    /// so a push from a development environment carries its personal data as it is.
    /// </summary>
    public static IReadOnlyList<string> LocalDeveloperPermissions { get; } = [Access.Permissions.All, .. Access.Permissions.Explicit];

    /// <summary>
    /// A user acting with the rights their grants give them (<c>Aronia:Access:Grants</c>), narrowed by
    /// <paramref name="scopes"/>: what host code (a bootstrap command) runs operations as, for example to issue a
    /// user's first token. Without a grant the user may do nothing.
    /// </summary>
    public static Actor ForUser(string userId, Access.AccessOptions access, IReadOnlyList<string> scopes, string? client = null) =>
        userId == LocalDeveloperId
            ? new(ActorKind.User, userId, "Local developer", client, scopes) { Permissions = Access.AccessRules.Effective(LocalDeveloperPermissions, scopes) }
            : new Actor(ActorKind.User, userId, userId, client, scopes).WithGrants(access.GrantsOf(userId), access);

    /// <summary>
    /// The actor with the rights these grants give with its scopes: <see cref="Permissions"/> (what they give somewhere) and,
    /// when a grant is limited, <see cref="Grants"/>.
    /// </summary>
    public Actor WithGrants(IReadOnlyList<Access.GrantedRole> grants, Access.AccessOptions access)
    {
        ArgumentNullException.ThrowIfNull(grants);
        ArgumentNullException.ThrowIfNull(access);
        return this with
        {
            Permissions = Access.AccessRules.EffectiveSomewhere(grants, access.AllRoles, Scopes),
            Grants = Access.AccessRules.EffectiveGrants(grants, access.AllRoles, Scopes),
        };
    }

    /// <summary>The actor with what a user's access gives with its scopes (<see cref="WithGrants"/>), and what they would hold besides (<see cref="Lapsed"/>).</summary>
    public Actor WithAccess(Access.UserAccess userAccess, Access.AccessOptions access)
    {
        ArgumentNullException.ThrowIfNull(userAccess);
        return WithGrants(userAccess.Grants, access) with { Lapsed = LapsedOf(userAccess, access, Scopes) };
    }

    /// <summary>The rights roles that don't count now would add with these scopes, by provider: none where the roles that count give as much with them.</summary>
    public static IReadOnlyList<Access.LapsedRights> LapsedOf(Access.UserAccess? userAccess, Access.AccessOptions access, IReadOnlyList<string> scopes)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(scopes);
        return userAccess is not { Lapsed: { Count: > 0 } lapsed } ? []
            : [.. lapsed.Where(l => !Access.AccessGrants.Covers(access, userAccess.Grants, l.Grant, scopes))
                .GroupBy(l => (l.Provider, Removed: !access.GivesRole(l.Provider, l.Grant.Role))).OrderBy(g => g.Key.Removed).Select(g => new Access.LapsedRights(access.ProviderLabel(g.Key.Provider),
                Access.AccessRules.EffectiveSomewhere([.. g.Select(l => l.Grant)], access.AllRoles, scopes)) { Removed = g.Key.Removed })];
    }

    /// <summary>
    /// What roles mapped from identity providers would give this session, connection, token or stored work, had its user signed in through
    /// them lately (docs/spec/09-security.md#mapped-roles-and-connections): for saying so when something is refused, never a right.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyList<Access.LapsedRights> Lapsed { get; init; } = [];

    /// <summary>A refusal for a permission the actor lacks, saying what to do when roles that don't count now may be why.</summary>
    internal Problems.Problem Explain(Problems.Problem refusal) =>
        Lapsed.Count == 0 || refusal.Reason != Problems.ReasonRef.From(Problems.RefusedReason.MissingPermission).Reason || refusal.Extensions?.ContainsKey("provider") == true ? refusal
            : refusal with { Hint = $"{Lapsed[0].Hint} {refusal.Hint}", Extensions = Lapsed[0].Facts(refusal.Extensions) };

    /// <summary>
    /// The site's own code acting through operations (docs/spec/10-platform.md#event-handlers): an event handler or a job,
    /// as <c>system:{name}</c>. It holds what <c>Aronia:Access:Grants</c> gives that id (a grant whose user is
    /// <c>system:{name}</c>), and reading content always; every rule applies to it as to any caller, and it is not
    /// <see cref="IsAronia"/> (no approval, lease or confirmation is waived for it).
    /// </summary>
    public static Actor ForCode(string name, Access.AccessOptions access, string? origin = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(access);
        var id = CodePrefix + name;
        // Reading content always, everywhere (a grant's site limit narrows what it gives, not this).
        var reader = new Access.Role("$code-reader", [Access.Permissions.ContentRead]);
        var grants = access.GrantsOf(id).Append(new Access.GrantedRole(reader.Name, Access.GrantLimits.None)).ToList();
        var roles = access.AllRoles.Append(reader).ToList();
        return new(ActorKind.System, id, name, null, ["*"])
        {
            Permissions = Access.AccessRules.EffectiveSomewhere(grants, roles, ["*"]),
            Grants = Access.AccessRules.EffectiveGrants(grants, roles, ["*"]),
            Origin = origin,
        };
    }

    /// <summary>
    /// For the site's own code: the event handler (or the code) whose queued job this actor is, directly or through jobs
    /// that queued jobs. Its events carry it, so that handler's loop guard skips what the jobs it queued did.
    /// </summary>
    public string? Origin { get; init; }

    /// <summary>
    /// The origin a job run's actor carries: the origin of the code actor that queued the run, else that actor's name
    /// (a handler queuing through its context); null for a run a person or Aronia queued.
    /// </summary>
    public static string? OriginOf(ActorRef? queuedBy) =>
        queuedBy is { Kind: ActorKind.System } q && q.Id.StartsWith(CodePrefix, StringComparison.Ordinal) ? q.Origin ?? q.Id[CodePrefix.Length..] : null;

    /// <summary>The id prefix of the site's own code acting (<see cref="ForCode"/>).</summary>
    public const string CodePrefix = "system:";

    /// <summary>
    /// Whether this is Aronia itself (<see cref="System"/>: startup work, the scheduled publisher), which is trusted as
    /// stored; the site's own code (<c>system:{name}</c>) is a system actor too but isn't.
    /// </summary>
    public bool IsAronia => Kind == ActorKind.System && Id == "system";

    /// <summary>The user id of the local developer identity.</summary>
    public const string LocalDeveloperId = "local-developer";

    /// <summary>
    /// Whether an id is one Aronia gives itself (the local developer, the system, the site's own code, a service, a deleted
    /// user's pseudonym): nobody signing in through an identity provider becomes a user with it.
    /// </summary>
    public static bool IsReservedId(string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        return id is LocalDeveloperId or "system" || id.StartsWith(CodePrefix, StringComparison.Ordinal) || id.StartsWith("service:", StringComparison.Ordinal) ||
            id.StartsWith("deleted-user:", StringComparison.Ordinal);
    }

    public bool HasScope(string scope) => Scopes.Contains("*") || Scopes.Contains(scope) || (scope != "" && Scopes.Contains(Operations.Scopes.Admin));

    /// <summary>
    /// The effective permissions: the user's grants, narrowed by the token's scopes (and the client's policy). They are
    /// always explicit: an actor constructed without them may do nothing (scopes alone grant no permission). Use
    /// <see cref="ForUser"/> to derive them from the configured grants.
    /// </summary>
    public IReadOnlyList<string> Permissions { get; init; } = [];

    public bool HasPermission(string permission) => Access.AccessRules.Allows(Permissions, permission);

    /// <summary>
    /// The actor's grants with their limits (docs/spec/09-security.md#grant-limits-m21), each narrowed by the token's
    /// scopes; null when no grant is limited, and then <see cref="Permissions"/> apply everywhere. With limits,
    /// <see cref="Permissions"/> is what the grants give somewhere, and <see cref="MayAt"/> decides for an entry.
    /// </summary>
    public IReadOnlyList<Access.ActorGrant>? Grants { get; init; }

    /// <summary>Whether a grant limit can narrow what this actor may do.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Limited => Grants is not null;

    /// <summary>Whether a grant without limits gives the permission (so no entry's place matters).</summary>
    public bool HasPermissionEverywhere(string permission) =>
        Grants is null ? HasPermission(permission) : Grants.Any(g => g.Limits.IsEmpty && g.Allows(permission));

    /// <summary>Whether one of the actor's grants gives the permission for an entry at this place (limits and within a grant, or across grants).</summary>
    public bool MayAt(string permission, Access.EntryPlace place) =>
        Grants is null ? HasPermission(permission) : Grants.Any(g => g.Allows(permission) && g.Limits.Covers(place, Id));

    /// <summary>Whether one of the actor's grants gives the permission somewhere in a site (its other limits aside).</summary>
    public bool MayIn(string permission, string site) =>
        Grants is null ? HasPermission(permission) : Grants.Any(g => g.Allows(permission) && (g.Limits.Site is null || g.Limits.Site == site));

    /// <summary>Whether the actor may read entries of a site at all: a site limit narrows reading too.</summary>
    public bool ReadsSite(string? site) =>
        Grants is null || site is null || Grants.Any(g => g.Allows(Access.Permissions.ContentRead) && (g.Limits.Site is null || g.Limits.Site == site));

    /// <summary>
    /// Whether the actor is told of a site at all (its addresses in <c>sites.list</c>, its id where a hint lists the sites): one it
    /// reads, or one a grant of it names. Without a site limit, every site.
    /// </summary>
    public bool SeesSite(string site) => ReadsSite(site) || Grants!.Any(g => g.Limits.Site == site);

    /// <summary>
    /// Whether the actor reads content anywhere (<c>content.read</c>). One that doesn't may still write: what its writes answer
    /// with leaves out the values and titles of the entries they are about (<see cref="Entries.EntryLoader"/>'s <c>Withhold</c>).
    /// </summary>
    [JsonIgnore]
    public bool ReadsContent => HasPermission(Access.Permissions.ContentRead);

    /// <summary>The sites the actor reads, when a site limit narrows them; null for every site.</summary>
    public IReadOnlyList<string>? ReadableSites =>
        Grants is null || Grants.Any(g => g.Allows(Access.Permissions.ContentRead) && g.Limits.Site is null)
            ? null
            : [.. Grants.Where(g => g.Allows(Access.Permissions.ContentRead)).Select(g => g.Limits.Site!).Distinct(StringComparer.Ordinal)];

    /// <summary>The token this actor signed in with (its id), if any: client identity and audit come from it.</summary>
    public Guid? TokenId { get; init; }

    /// <summary>When the token this actor signed in with expires: a token it creates for itself can't outlive it.</summary>
    public DateTimeOffset? TokenExpiresAt { get; init; }

    /// <summary>
    /// Until when what was read of the token and its user's rights is trusted without asking again (set by
    /// <see cref="Tokens.TokenAuthenticator"/>, which <see cref="OperationExecutor"/> asks): null for one that has to be asked about.
    /// </summary>
    [JsonIgnore]
    internal Tokens.SignInLook? Look { get; init; }

    /// <summary>
    /// When the user's row was created, as the token named it (<c>details.userSince</c>): work stored to run later as this
    /// actor (a run, a scheduled changeset, an approval) counts only while that same row exists, never for a later user
    /// with the same id (<see cref="Access.StoredActors"/>).
    /// </summary>
    public DateTimeOffset? UserSince { get; init; }

    /// <summary>
    /// The first-party session this actor's token was issued to (a session-bound token, for the host's own pages), if
    /// any: approving needs one with a recent step-up (docs/spec/09-security.md#approvals).
    /// </summary>
    public Guid? SessionId { get; init; }

    /// <summary>
    /// Authoring reads leave out the values of <c>[PersonalData]</c> fields for this actor and name them in
    /// <c>withheld</c> instead (docs/spec/08-agents.md#personal-data): the admin assistant's actor, unless
    /// <c>Aronia:Assistant:SendPersonalData</c>. Best effort, not a boundary: it shapes what operations answer with
    /// (<see cref="Entries.EntryLoader"/>'s <c>Withhold</c>, which the executor runs on every result and problem), and
    /// refuses no write.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool WithholdsPersonalData { get; init; }

    /// <summary>
    /// The client the admin assistant acts through (docs/spec/08-agents.md#where-its-writes-go): first party, an agent,
    /// with the person's user and the turn's session. The person's own edit leases don't count against its writes.
    /// </summary>
    public const string AssistantClient = "aronia-assistant";

    /// <summary>
    /// Set by <c>Aronia.Assistant</c> only, where it builds its actor from the person's session (never from a token's name
    /// or client, which anyone can call <see cref="AssistantClient"/>), and never stored.
    /// </summary>
    [JsonIgnore]
    public bool Assistant { get; init; }

    /// <summary>Whether this actor is the admin assistant acting for its user (<see cref="Assistant"/>).</summary>
    [JsonIgnore]
    public bool IsAssistant => Assistant && Kind == ActorKind.User;

    /// <summary>
    /// The one changeset this actor's content writes may go to (the nil UUID for none yet): set by <c>Aronia.Assistant</c> on
    /// the actor its write tools run as, whatever the tool (a module's included), and never stored. The core refuses every
    /// other target with <c>outsideChangeset</c>: the shared drafts, another changeset, the per-client one, and publishing,
    /// directly or through a changeset (docs/spec/08-agents.md#where-its-writes-go).
    /// </summary>
    [JsonIgnore]
    public Guid? ConfinedTo { get; init; }

    /// <summary>
    /// The actor's client came from a registration (an OAuth client's token, first party or not), not from a name a token was
    /// given: set by the token authenticator. Only such clients (and service clients and the assistant) are recorded as a
    /// changeset author's (<see cref="AuthorClient"/>).
    /// </summary>
    [JsonIgnore]
    public bool RegisteredClient { get; init; }

    /// <summary>
    /// The client recorded in <c>changeset_authors.clients</c> for this actor's writes (<c>changesets.list</c>'s
    /// <c>authorClient</c>): a service's, a registered OAuth client's, or the assistant's; never a personal token's name.
    /// </summary>
    [JsonIgnore]
    public string? AuthorClient =>
        IsAssistant ? AssistantClient
        : Kind == ActorKind.Service || RegisteredClient ? Client
        : null;

    /// <summary>The actor as recorded in the event log and on versions.</summary>
    public ActorRef ToRef() => new(Kind, Id, Client) { Origin = Origin };
}

/// <summary>An actor as recorded in storage: who, and through which client.</summary>
public sealed record ActorRef(ActorKind Kind, string Id, string? Client)
{
    /// <summary>The site's own code: the event handler whose queued job acted (<see cref="Actor.Origin"/>); left out otherwise.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Origin { get; init; }
}

/// <summary>
/// An actor as a view shows it: the stored reference (<see cref="ActorRef"/>'s fields) and the display name Aronia knows
/// for it now (a user's name or email, a service token's or service client's name; the local developer and Aronia itself
/// by their names), null when it knows none. Surfaces render it in their own language.
/// </summary>
public sealed record ActorView(ActorKind Kind, string Id, string? Client, string? Name);

/// <summary>Display names for actors, read once for a result (<see cref="ActorView"/>).</summary>
public sealed class ActorNames
{
    private readonly IReadOnlyDictionary<string, string> _names;

    private ActorNames(IReadOnlyDictionary<string, string> names) => _names = names;

    /// <summary>The names of the actors with these ids, in one read.</summary>
    public static async ValueTask<ActorNames> LoadAsync(OperationContext ctx, IEnumerable<string> ids, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var wanted = ids.Where(id => id is not (Actor.LocalDeveloperId or "system")).Distinct(StringComparer.Ordinal).ToList();
        return new ActorNames(wanted.Count == 0 ? new Dictionary<string, string>() : await ctx.Session.Identity.GetActorNamesAsync(wanted, ct).ConfigureAwait(false));
    }

    /// <summary>The name of the actor with this id, if Aronia knows one.</summary>
    public string? NameOf(ActorKind kind, string id) => kind switch
    {
        ActorKind.System when id.StartsWith(Actor.CodePrefix, StringComparison.Ordinal) => id[Actor.CodePrefix.Length..],
        ActorKind.System => "Aronia",
        _ when id == Actor.LocalDeveloperId => "Local developer",
        _ when _names.TryGetValue(id, out var name) => name,
        // A user granted in configuration by email who never signed in has no row: the email names them.
        ActorKind.User when id.Contains('@', StringComparison.Ordinal) => id,
        _ => null,
    };

    public ActorView View(ActorRef actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        return new(actor.Kind, actor.Id, actor.Client, NameOf(actor.Kind, actor.Id));
    }
}
