namespace Aronia.Operations.Access;

/// <summary>
/// Roles and grants from configuration (<c>Aronia:Access</c>; docs/spec/09-security.md#permissions): the built-in roles
/// plus any declared here, and roles granted to user ids. Roles are defined here only (deployed with the code); grants
/// can also be stored (users.invite, users.setRoles, an identity provider's role mapping), which
/// <see cref="AccessGrants"/> adds. The local developer identity is granted everything. A user with no grant may do
/// nothing, whatever a token's scopes say.
/// </summary>
public sealed class AccessOptions
{
    /// <summary>Roles beyond the built-in ones: name to permissions.</summary>
    public Dictionary<string, string[]> Roles { get; set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// The roles granted to users, by a name per grant (<c>Aronia:Access:Grants:{name}:Roles</c>): the user is the grant's
    /// <see cref="AccessGrant.User"/>, or its name when it has none. A user id is an email address (matched in lower case,
    /// as user ids are) or an identity provider's subject (matched exactly). Two grants of the same user, or one without
    /// roles, are refused at startup (<see cref="GrantProblems"/>).
    /// </summary>
    public Dictionary<string, AccessGrant> Grants { get; set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Whether the local developer may act here: set by the host from its environment (development only), never from
    /// configuration. Stored work of the local developer (or acting through its credentials) is refused elsewhere
    /// (<see cref="StoredActors"/>). False until a host says so.
    /// </summary>
    public bool LocalDeveloperAllowed { get; private set; }

    /// <summary>Records the host's environment kind: the local developer may act only on a development host.</summary>
    public AccessOptions ForEnvironment(string? kind)
    {
        LocalDeveloperAllowed = Tokens.LocalDeveloperCredentials.AllowedOn(kind is null ? null : new HostInfo(kind, []));
        return this;
    }

    /// <summary>
    /// How long after a person's last sign-in through an identity provider the roles mapped from it count, except in a
    /// session started by that sign-in (docs/spec/09-security.md#mapped-roles-and-connections); null for as long as they are
    /// stored. Set by <c>AddIdentity()</c> from <c>Aronia:Identity:MappedRolesMaxAge</c>, never from <c>Aronia:Access</c>.
    /// </summary>
    public TimeSpan? MappedRolesMaxAge { get; private set; } = TimeSpan.FromDays(7);

    /// <summary>What people see a provider called, by its name (<see cref="Users.UserOptions.ProviderLabel"/>).</summary>
    public Func<string, string> ProviderLabel { get; private set; } = static name => name;

    /// <summary>The identity providers whose sign-ins read groups here, by name, each with the roles its groups can map to; null when nothing says which.</summary>
    public IReadOnlyDictionary<string, IReadOnlySet<string>>? ProviderRoles { get; private set; }

    /// <summary>
    /// Whether a sign-in through an identity provider can still give a role: it is configured here, its groups are read, and some group
    /// maps to the role. The one rule for a mapped role that its provider might confirm again.
    /// </summary>
    public bool GivesRole(string provider, string role) => ProviderRoles is null || (ProviderRoles.TryGetValue(provider, out var roles) && roles.Contains(role));

    /// <summary>Records the identity providers' rule for mapped roles: a zero <see cref="MappedRoleRule.MaxAge"/> turns it off.</summary>
    public AccessOptions ForProviders(MappedRoleRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        MappedRolesMaxAge = rule.MaxAge > TimeSpan.Zero ? rule.MaxAge : null;
        ProviderLabel = rule.Label;
        ProviderRoles = rule.Roles;
        return this;
    }

    private (Dictionary<string, AccessGrant> Source, int Count, Dictionary<string, string[]> Normalized, Dictionary<string, List<GrantedRole>> Limited)? _grants;

    /// <summary>A grant's user as user ids are spelled: an email address in lower case; anything else (a subject) as it is.</summary>
    public static string GrantKey(string key) => Users.UserEmails.Normalize(key) ?? key;

    /// <summary>The user a grant names: its <see cref="AccessGrant.User"/>, or its name.</summary>
    private static string UserOf(KeyValuePair<string, AccessGrant> grant) => GrantKey(grant.Value.User is { Length: > 0 } user ? user : grant.Key);

    /// <summary>
    /// What's wrong with <see cref="Grants"/>, for startup to refuse: a grant without roles (as the map of user ids to
    /// role lists before v1 binds, <c>Grants:{user}:0</c>), a limit that limits nothing (an empty list of types or locales,
    /// an unknown page id is checked against the model later), and grants that name the same user once normalized
    /// (<c>Kari@Example.com</c> and <c>kari@example.com</c>) with the same limits (merge them; grants with different
    /// limits add up, docs/spec/09-security.md#grant-limits-m21).
    /// </summary>
    public IReadOnlyList<string> GrantProblems()
    {
        var problems = new List<string>();
        foreach (var (name, grant) in Grants.Where(g => g.Value.Roles is not { Length: > 0 }).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            problems.Add($"Aronia:Access:Grants:{name} has no roles. A grant is Aronia:Access:Grants:{{name}}:Roles:{{n}} = role, with :User = the user id when the name isn't it " +
                $"(as environment variables: Aronia__Access__Grants__ops__User=ops@example.com and Aronia__Access__Grants__ops__Roles__0=admin).");
        }
        foreach (var (name, grant) in Grants.Where(g => g.Value.Types is { Length: 0 } || g.Value.Locales is { Length: 0 }).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            problems.Add($"Aronia:Access:Grants:{name} limits its {(grant.Types is { Length: 0 } ? "types" : "locales")} to none, so it gives nothing. Leave the limit out for all of them, or name some.");
        }
        foreach (var same in Grants.GroupBy(g => (UserOf(g), g.Value.Limits.Key)).Where(g => g.Count() > 1))
        {
            problems.Add($"Aronia:Access:Grants has {string.Join(" and ", same.Select(g => $"'{g.Key}'").Order(StringComparer.Ordinal))}, which grant the same user ({same.Key.Item1}; email addresses are matched in lower case) with the same limits. Merge them into one grant.");
        }
        return problems;
    }

    private Dictionary<string, string[]> NormalizedGrants
    {
        get
        {
            var cached = _grants;
            if (cached is { } c && ReferenceEquals(c.Source, Grants) && c.Count == Grants.Count)
            {
                return c.Normalized;
            }
            return Build().Normalized;
        }
    }

    private Dictionary<string, List<GrantedRole>> GrantedRoles
    {
        get
        {
            var cached = _grants;
            if (cached is { } c && ReferenceEquals(c.Source, Grants) && c.Count == Grants.Count)
            {
                return c.Limited;
            }
            return Build().Limited;
        }
    }

    private (Dictionary<string, AccessGrant> Source, int Count, Dictionary<string, string[]> Normalized, Dictionary<string, List<GrantedRole>> Limited) Build()
    {
        var normalized = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var granted = new Dictionary<string, List<GrantedRole>>(StringComparer.Ordinal);
        foreach (var grant in Grants)
        {
            var id = UserOf(grant);
            var roles = grant.Value.Roles ?? [];
            normalized[id] = normalized.TryGetValue(id, out var other) ? [.. other.Union(roles, StringComparer.Ordinal)] : roles;
            if (!granted.TryGetValue(id, out var list))
            {
                granted[id] = list = [];
            }
            var limits = grant.Value.Limits;
            list.AddRange(roles.Select(r => new GrantedRole(r, limits)));
        }
        var built = (Grants, Grants.Count, normalized, granted);
        _grants = built;
        return built;
    }

    public IReadOnlyList<Role> AllRoles =>
        [.. AccessRules.BuiltInRoles.Where(r => !Roles.ContainsKey(r.Name)), .. Roles.Select(p => new Role(p.Key, p.Value))];

    /// <summary>
    /// The permissions a user's configuration grants give (stored grants not included: <see cref="AccessGrants.LoadAsync"/>
    /// reads both).
    /// </summary>
    public IReadOnlyList<string> GrantedTo(string userId) =>
        userId == Actor.LocalDeveloperId ? Actor.LocalDeveloperPermissions : AccessRules.GrantedSomewhere(GrantsOf(userId), AllRoles);

    /// <summary>The roles configuration grants a user id, each with its grant's limits.</summary>
    public IReadOnlyList<GrantedRole> GrantsOf(string userId) => GrantedRoles.GetValueOrDefault(userId) ?? [];

    /// <summary>The user ids configuration grants roles to (as user ids are spelled), with their roles.</summary>
    public IReadOnlyDictionary<string, string[]> GrantedUsers => NormalizedGrants;

    /// <summary>The roles configuration grants a user id.</summary>
    public IReadOnlyList<string> RolesOf(string userId) => NormalizedGrants.GetValueOrDefault(userId) ?? [];

    /// <summary>Whether a role is defined (built in, or in <c>Aronia:Access:Roles</c>).</summary>
    public bool HasRole(string name) => AllRoles.Any(r => r.Name == name);
}

/// <summary>
/// One grant of roles from configuration (<c>Aronia:Access:Grants:{name}</c>): the roles, and the user when the grant's
/// name isn't the user id. A name that isn't an address keeps every key valid as an environment variable name, which
/// Kubernetes needs (<c>Aronia__Access__Grants__ops__User=ops@example.com</c>).
/// </summary>
public sealed class AccessGrant
{
    /// <summary>The user id (an email address or a provider's subject); the grant's name when unset.</summary>
    public string? User { get; set; }

    /// <summary>The roles granted.</summary>
    public string[]? Roles { get; set; }

    /// <summary>The site the roles apply in (docs/spec/09-security.md#grant-limits-m21); every site when unset.</summary>
    public string? Site { get; set; }

    /// <summary>The page (by id) whose subtree the roles change; the whole site when unset.</summary>
    public Guid? Subtree { get; set; }

    /// <summary>The content types the roles change; every type when unset.</summary>
    public string[]? Types { get; set; }

    /// <summary>The locales the roles change; every locale when unset.</summary>
    public string[]? Locales { get; set; }

    /// <summary>Whether the roles change only entries the user created.</summary>
    public bool OwnOnly { get; set; }

    /// <summary>The grant's limits.</summary>
    public GrantLimits Limits => new GrantLimits { Site = Site, Subtree = Subtree, Types = Types, Locales = Locales, OwnOnly = OwnOnly }.Normalized();
}

/// <summary>
/// The identity providers' rule for the roles their groups map to, which <c>AddIdentity()</c> registers and the access rules take
/// (<see cref="AccessOptions.ForProviders"/>): how long after a sign-in they count, what people see a provider called,
/// and whether one is configured.
/// </summary>
public sealed record MappedRoleRule(TimeSpan MaxAge, Func<string, string> Label, IReadOnlyDictionary<string, IReadOnlySet<string>> Roles);
