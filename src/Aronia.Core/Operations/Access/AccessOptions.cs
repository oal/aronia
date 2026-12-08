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

    private (Dictionary<string, AccessGrant> Source, int Count, Dictionary<string, string[]> Normalized)? _grants;

    /// <summary>A grant's user as user ids are spelled: an email address in lower case; anything else (a subject) as it is.</summary>
    public static string GrantKey(string key) => Users.UserEmails.Normalize(key) ?? key;

    /// <summary>The user a grant names: its <see cref="AccessGrant.User"/>, or its name.</summary>
    private static string UserOf(KeyValuePair<string, AccessGrant> grant) => GrantKey(grant.Value.User is { Length: > 0 } user ? user : grant.Key);

    /// <summary>
    /// What's wrong with <see cref="Grants"/>, for startup to refuse: a grant without roles (as the map of user ids to
    /// role lists before v1 binds, <c>Grants:{user}:0</c>), and grants that name the same user once normalized
    /// (<c>Kari@Example.com</c> and <c>kari@example.com</c>).
    /// </summary>
    public IReadOnlyList<string> GrantProblems()
    {
        var problems = new List<string>();
        foreach (var (name, grant) in Grants.Where(g => g.Value.Roles is not { Length: > 0 }).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            problems.Add($"Aronia:Access:Grants:{name} has no roles. A grant is Aronia:Access:Grants:{{name}}:Roles:{{n}} = role, with :User = the user id when the name isn't it " +
                $"(as environment variables: Aronia__Access__Grants__ops__User=ops@example.com and Aronia__Access__Grants__ops__Roles__0=admin).");
        }
        foreach (var same in Grants.GroupBy(UserOf, StringComparer.Ordinal).Where(g => g.Count() > 1))
        {
            problems.Add($"Aronia:Access:Grants has {string.Join(" and ", same.Select(g => $"'{g.Key}'").Order(StringComparer.Ordinal))}, which grant the same user ({same.Key}; email addresses are matched in lower case). Merge them into one grant.");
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
            var normalized = new Dictionary<string, string[]>(StringComparer.Ordinal);
            foreach (var grant in Grants)
            {
                var id = UserOf(grant);
                var roles = grant.Value.Roles ?? [];
                normalized[id] = normalized.TryGetValue(id, out var other) ? [.. other.Union(roles, StringComparer.Ordinal)] : roles;
            }
            _grants = (Grants, Grants.Count, normalized);
            return normalized;
        }
    }

    public IReadOnlyList<Role> AllRoles =>
        [.. AccessRules.BuiltInRoles.Where(r => !Roles.ContainsKey(r.Name)), .. Roles.Select(p => new Role(p.Key, p.Value))];

    /// <summary>
    /// The permissions a user's configuration grants give (stored grants not included: <see cref="AccessGrants.LoadAsync"/>
    /// reads both).
    /// </summary>
    public IReadOnlyList<string> GrantedTo(string userId) =>
        userId == Actor.LocalDeveloperId ? Actor.LocalDeveloperPermissions : AccessRules.Granted(RolesOf(userId), AllRoles);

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
}
