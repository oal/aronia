namespace Aronia.Operations.Access;

/// <summary>The built-in permissions (docs/spec/09-security.md#permissions). Field permissions (<c>[RequiresPermission]</c>) add their own.</summary>
public static class Permissions
{
    public const string ContentRead = "content.read";
    public const string ContentWrite = "content.write";
    public const string ContentPublish = "content.publish";
    public const string ContentDelete = "content.delete";

    /// <summary>Changes an entry's visibility (<c>entries.setVisibility</c>, <c>visibility</c> on <c>entries.create</c>; M20); covered by <c>content:write</c>.</summary>
    public const string ContentVisibility = "content.visibility";
    public const string ChangesetsApprove = "changesets.approve";
    public const string AssetsUpload = "assets.upload";
    public const string SchemaApply = "schema.apply";
    public const string UsersManage = "users.manage";
    public const string RolesManage = "roles.manage";
    public const string SettingsManage = "settings.manage";
    public const string WebhooksManage = "webhooks.manage";
    public const string JobsRun = "jobs.run";

    /// <summary>Sees and manages event handlers: their cursors, parked events, replays and skips (<c>handlers.*</c>).</summary>
    public const string HandlersManage = "handlers.manage";
    public const string TokensManage = "tokens.manage";
    public const string AuditRead = "audit.read";

    /// <summary>Registers trusted GraphQL documents (<c>graphql.registerDocuments</c>): what a front end's deploy pipeline needs.</summary>
    public const string GraphQLRegister = "graphql.register";

    /// <summary>
    /// Reads [PersonalData] values unscrubbed from this environment's change feed (<c>sync.changes</c>, where
    /// <c>Aronia:Sync:RequireScrub</c> is off): granted only by naming it in a role, never by <c>*</c>.
    /// </summary>
    public const string SyncReadPersonalData = "sync.readPersonalData";

    /// <summary>
    /// Creates an entry with its original publish time (<c>publishedAt</c> on <c>entries.create</c> and a plan's create
    /// step): what its first publish records instead of the moment it publishes, for content brought in from elsewhere.
    /// Granted only by naming it in a role, never by <c>*</c>: backdating makes content look older than it is here.
    /// </summary>
    public const string ContentBackdate = "content.backdate";

    /// <summary>
    /// Talks to the admin assistant (M22, docs/spec/08-agents.md#the-admin-assistant-m22), which spends the host's model
    /// budget. Not a platform permission: what the assistant then does is judged by the person's grants and their limits.
    /// Covered by <c>content:write</c>.
    /// </summary>
    public const string AssistantUse = "assistant.use";

    /// <summary>
    /// Reads how the site is used (docs/spec/10-platform.md#statistics): views, searches, missing pages, bots' fetches. Totals
    /// alone, about nobody. Site-wide numbers need it for the whole site, an entry's where the entry is.
    /// Covered by <c>content:read</c>.
    /// </summary>
    public const string StatisticsRead = "statistics.read";

    /// <summary>
    /// Reads a form's submissions and recipients (the forms package's operations), covered by <c>forms:read</c>.
    /// An explicit permission: <c>*</c> doesn't stand for it, no built-in role has it, and a grant's limits narrow it.
    /// </summary>
    public const string FormsReadSubmissions = "forms.readSubmissions";

    /// <summary>Every permission but the explicit ones: what a grant of <c>*</c> (the <c>admin</c> role) stands for.</summary>
    public const string All = "*";

    public static IReadOnlyList<string> BuiltIn { get; } =
    [
        ContentRead, ContentWrite, ContentPublish, ContentDelete, ContentVisibility, ChangesetsApprove, AssetsUpload, SchemaApply,
        UsersManage, RolesManage, SettingsManage, WebhooksManage, JobsRun, HandlersManage, TokensManage, AuditRead, GraphQLRegister, SyncReadPersonalData,
        ContentBackdate, AssistantUse, StatisticsRead, FormsReadSubmissions,
    ];

    /// <summary>
    /// The permissions <c>*</c> doesn't stand for: a role has them only by naming them, and no built-in role does (the local
    /// developer, an identity of development only, has them too).
    /// </summary>
    public static IReadOnlyList<string> Explicit { get; } = [SyncReadPersonalData, ContentBackdate, FormsReadSubmissions];

    /// <summary>
    /// The permissions that give no rights over content or people (<see cref="AssistantUse"/>: the assistant acts as the
    /// person, within their own permissions; <see cref="StatisticsRead"/>: totals about nobody). Granting a role and acting
    /// on another user's access don't require the actor to hold them (docs/spec/09-security.md#permissions), so a custom role
    /// that grants <c>editor</c> or <c>author</c> without them keeps working.
    /// </summary>
    public static IReadOnlyList<string> NoRights { get; } = [AssistantUse, StatisticsRead];

    /// <summary>
    /// The built-in permissions that administer the platform rather than content: a limited grant
    /// (docs/spec/09-security.md#grant-limits-m21) never gives them, since none of them is about an entry.
    /// </summary>
    public static IReadOnlyList<string> Platform { get; } =
    [
        SchemaApply, UsersManage, RolesManage, SettingsManage, WebhooksManage, JobsRun, HandlersManage, TokensManage, AuditRead, GraphQLRegister,
        SyncReadPersonalData,
    ];

    /// <summary>
    /// Whether a grant's limits can narrow a permission: every permission about content (reading, writing, publishing,
    /// deleting, approving, uploading, setting visibility, a field's permission), not those that administer the platform.
    /// </summary>
    public static bool Limitable(string permission) => permission != All && !Platform.Contains(permission);
}

/// <summary>A role: a named bundle of permissions.</summary>
public sealed record Role(string Name, IReadOnlyList<string> Permissions);

/// <summary>
/// Effective rights (docs/spec/09-security.md#effective-rights): <c>grants(user) ∩ scopes(token) ∩ policy(client kind,
/// environment)</c>. Scopes are coarse; each covers a set of permissions. A field permission that isn't built in
/// (<c>[RequiresPermission&lt;SeoPermission&gt;]</c>) narrows <c>content.write</c>, so <c>content:write</c> covers it.
/// </summary>
public static class AccessRules
{
    /// <summary>The roles every installation has. Configuration can add more.</summary>
    public static IReadOnlyList<Role> BuiltInRoles { get; } =
    [
        new("admin", [Permissions.All]),
        new("editor", [Permissions.ContentRead, Permissions.ContentWrite, Permissions.ContentPublish, Permissions.ContentDelete, Permissions.ContentVisibility,
            Permissions.ChangesetsApprove, Permissions.AssetsUpload, Permissions.AssistantUse, Permissions.StatisticsRead]),
        new("author", [Permissions.ContentRead, Permissions.ContentWrite, Permissions.AssetsUpload, Permissions.AssistantUse, Permissions.StatisticsRead]),
        new("viewer", [Permissions.ContentRead, Permissions.StatisticsRead]),
    ];

    /// <summary>The permission an operation's scope implies (null for an operation without a scope).</summary>
    public static string? PermissionOf(string scope) => scope switch
    {
        Scopes.ContentRead => Permissions.ContentRead,
        Scopes.ContentWrite => Permissions.ContentWrite,
        Scopes.ContentPublish => Permissions.ContentPublish,
        Scopes.ContentDelete => Permissions.ContentDelete,
        Scopes.SchemaApply => Permissions.SchemaApply,
        Scopes.FormsRead => Permissions.FormsReadSubmissions,
        "" => null,
        _ => null,
    };

    /// <summary>Whether a token's scopes cover a permission.</summary>
    public static bool ScopesCover(IReadOnlyCollection<string> scopes, string permission)
    {
        if (scopes.Contains("*") || scopes.Contains(Scopes.Admin))
        {
            return true;
        }
        return permission switch
        {
            Permissions.ContentRead or Permissions.StatisticsRead => scopes.Contains(Scopes.ContentRead),
            Permissions.ContentWrite or Permissions.AssetsUpload or Permissions.ContentVisibility or Permissions.ContentBackdate or Permissions.AssistantUse
                => scopes.Contains(Scopes.ContentWrite),
            Permissions.ContentPublish => scopes.Contains(Scopes.ContentPublish),
            Permissions.ContentDelete => scopes.Contains(Scopes.ContentDelete),
            Permissions.SchemaApply => scopes.Contains(Scopes.SchemaApply),
            Permissions.FormsReadSubmissions => scopes.Contains(Scopes.FormsRead),
            // Reading personal data unscrubbed narrows reading content.
            Permissions.SyncReadPersonalData => scopes.Contains(Scopes.ContentRead),
            _ when Permissions.BuiltIn.Contains(permission) => false,
            // A field permission narrows content.write.
            _ => scopes.Contains(Scopes.ContentWrite),
        };
    }

    /// <summary>
    /// What a service token's or client's roles would give that the actor hasn't got everywhere, and so can't give; null when
    /// there is nothing. <see cref="Permissions.StatisticsRead"/> isn't asked for: every built-in role has it, and whoever
    /// could make a <c>viewer</c> before there were statistics still can.
    /// </summary>
    internal static string? Beyond(Actor actor, IEnumerable<string> roles, AccessOptions access) =>
        Granted(roles, access.AllRoles).FirstOrDefault(p => p != Permissions.StatisticsRead && !actor.HasPermissionEverywhere(p));

    /// <summary>The permissions a set of roles grants (unknown role names grant nothing).</summary>
    public static IReadOnlyList<string> Granted(IEnumerable<string> roles, IReadOnlyList<Role> known) =>
        [.. roles.SelectMany(r => known.FirstOrDefault(k => k.Name == r)?.Permissions ?? []).Distinct(StringComparer.Ordinal)];

    /// <summary>
    /// <c>grants ∩ scopes</c>, as an explicit list. <c>*</c> in the grants with <c>*</c> or <c>admin</c> in the scopes
    /// stays <c>*</c>; otherwise every built-in permission the grants include and the scopes cover, plus field permissions.
    /// </summary>
    public static IReadOnlyList<string> Effective(IReadOnlyList<string> granted, IReadOnlyList<string> scopes)
    {
        var all = granted.Contains(Permissions.All);
        var named = granted.Where(Permissions.Explicit.Contains).ToList();
        if (all && (scopes.Contains("*") || scopes.Contains(Scopes.Admin)))
        {
            return [Permissions.All, .. named];
        }
        var candidates = all ? [.. Permissions.BuiltIn.Where(p => !Permissions.Explicit.Contains(p)), .. named] : granted;
        var result = candidates.Where(p => ScopesCover(scopes, p)).ToList();
        if (all && scopes.Contains(Scopes.ContentWrite))
        {
            // Every field permission, too: a grant of everything with content:write may edit every field.
            result.Add(FieldPermissions);
        }
        return [.. result.Distinct(StringComparer.Ordinal)];
    }

    /// <summary>Stands for every field permission (not built in) in an effective list.</summary>
    public const string FieldPermissions = "fields.*";

    /// <summary>
    /// An actor's grants as they apply with a token's scopes (docs/spec/09-security.md#grant-limits-m21): each grant's
    /// permissions narrowed by the scopes, a limited grant's to the <see cref="Permissions.Limitable"/> ones. Null when no
    /// grant is limited, so the actor's permissions apply everywhere.
    /// </summary>
    public static IReadOnlyList<ActorGrant>? EffectiveGrants(IReadOnlyList<GrantedRole> grants, IReadOnlyList<Role> known, IReadOnlyList<string> scopes)
    {
        ArgumentNullException.ThrowIfNull(grants);
        if (grants.All(g => g.Limits.IsEmpty))
        {
            return null;
        }
        var result = new List<ActorGrant>();
        foreach (var group in grants.GroupBy(g => g.Limits.Key, StringComparer.Ordinal))
        {
            var limits = group.First().Limits;
            var effective = Effective(Granted(group.Select(g => g.Role), known), scopes);
            if (!limits.IsEmpty)
            {
                effective = Limited(effective);
            }
            if (effective.Count > 0)
            {
                result.Add(new ActorGrant(effective, limits));
            }
        }
        return result;
    }

    /// <summary>
    /// The permissions a set of grants gives somewhere (with the token's scopes): every unlimited grant's, and the
    /// <see cref="Permissions.Limitable"/> ones of the limited grants. What the executor checks before an operation runs;
    /// grant limits narrow it per entry.
    /// </summary>
    public static IReadOnlyList<string> EffectiveSomewhere(IReadOnlyList<GrantedRole> grants, IReadOnlyList<Role> known, IReadOnlyList<string> scopes)
    {
        ArgumentNullException.ThrowIfNull(grants);
        var unlimited = Effective(Granted(grants.Where(g => g.Limits.IsEmpty).Select(g => g.Role), known), scopes);
        var limited = Limited(Effective(Granted(grants.Where(g => !g.Limits.IsEmpty).Select(g => g.Role), known), scopes));
        return [.. unlimited.Concat(limited).Distinct(StringComparer.Ordinal)];
    }

    /// <summary>The permissions a set of grants gives somewhere, without a token (<see cref="EffectiveSomewhere"/> with every scope).</summary>
    public static IReadOnlyList<string> GrantedSomewhere(IReadOnlyList<GrantedRole> grants, IReadOnlyList<Role> known) =>
        [.. Granted(grants.Where(g => g.Limits.IsEmpty).Select(g => g.Role), known)
            .Concat(Limited(Granted(grants.Where(g => !g.Limits.IsEmpty).Select(g => g.Role), known)))
            .Distinct(StringComparer.Ordinal)];

    /// <summary>An effective list as a limited grant gives it: <c>*</c> becomes the content permissions it stands for, and platform permissions go.</summary>
    private static IReadOnlyList<string> Limited(IReadOnlyList<string> effective)
    {
        var expanded = effective.Contains(Permissions.All)
            ? effective.Where(p => p != Permissions.All).Concat(Permissions.BuiltIn.Where(p => !Permissions.Explicit.Contains(p))).Append(FieldPermissions)
            : effective;
        return [.. expanded.Where(Permissions.Limitable).Distinct(StringComparer.Ordinal)];
    }

    /// <summary>Whether an effective permission list allows a permission.</summary>
    public static bool Allows(IReadOnlyList<string> effective, string permission) =>
        (effective.Contains(Permissions.All) && !Permissions.Explicit.Contains(permission)) || effective.Contains(permission) ||
        (!Permissions.BuiltIn.Contains(permission) && effective.Contains(FieldPermissions));
}
