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

    /// <summary>Every permission but the explicit ones: what a grant of <c>*</c> (the <c>admin</c> role) stands for.</summary>
    public const string All = "*";

    public static IReadOnlyList<string> BuiltIn { get; } =
    [
        ContentRead, ContentWrite, ContentPublish, ContentDelete, ContentVisibility, ChangesetsApprove, AssetsUpload, SchemaApply,
        UsersManage, RolesManage, SettingsManage, WebhooksManage, JobsRun, HandlersManage, TokensManage, AuditRead, GraphQLRegister, SyncReadPersonalData,
    ];

    /// <summary>
    /// The permissions <c>*</c> doesn't stand for: a role has them only by naming them, and no built-in role does (the local
    /// developer, an identity of development only, has them too).
    /// </summary>
    public static IReadOnlyList<string> Explicit { get; } = [SyncReadPersonalData];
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
            Permissions.ChangesetsApprove, Permissions.AssetsUpload]),
        new("author", [Permissions.ContentRead, Permissions.ContentWrite, Permissions.AssetsUpload]),
        new("viewer", [Permissions.ContentRead]),
    ];

    /// <summary>The permission an operation's scope implies (null for an operation without a scope).</summary>
    public static string? PermissionOf(string scope) => scope switch
    {
        Scopes.ContentRead => Permissions.ContentRead,
        Scopes.ContentWrite => Permissions.ContentWrite,
        Scopes.ContentPublish => Permissions.ContentPublish,
        Scopes.ContentDelete => Permissions.ContentDelete,
        Scopes.SchemaApply => Permissions.SchemaApply,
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
            Permissions.ContentRead => scopes.Contains(Scopes.ContentRead),
            Permissions.ContentWrite or Permissions.AssetsUpload or Permissions.ContentVisibility => scopes.Contains(Scopes.ContentWrite),
            Permissions.ContentPublish => scopes.Contains(Scopes.ContentPublish),
            Permissions.ContentDelete => scopes.Contains(Scopes.ContentDelete),
            Permissions.SchemaApply => scopes.Contains(Scopes.SchemaApply),
            // Reading personal data unscrubbed narrows reading content.
            Permissions.SyncReadPersonalData => scopes.Contains(Scopes.ContentRead),
            _ when Permissions.BuiltIn.Contains(permission) => false,
            // A field permission narrows content.write.
            _ => scopes.Contains(Scopes.ContentWrite),
        };
    }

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

    /// <summary>Whether an effective permission list allows a permission.</summary>
    public static bool Allows(IReadOnlyList<string> effective, string permission) =>
        (effective.Contains(Permissions.All) && !Permissions.Explicit.Contains(permission)) || effective.Contains(permission) ||
        (!Permissions.BuiltIn.Contains(permission) && effective.Contains(FieldPermissions));
}
