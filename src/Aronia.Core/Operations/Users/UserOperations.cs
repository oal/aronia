using System.Text.Json.Serialization;
using Aronia.Events;
using Aronia.Json;
using Aronia.Operations.Access;
using Aronia.Operations.Tokens;
using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.Operations.Users;

/// <summary>A role a user holds, and where the grant comes from: <c>configuration</c>, <c>assigned</c> or <c>provider:{name}</c>.</summary>
public sealed record UserRoleView(string Role, string Source)
{
    /// <summary>For a <c>provider:{name}</c> role, what the provider is called (its display name, else its authority's host); null otherwise.</summary>
    public string? SourceName { get; init; }
}

/// <summary>How a user signs in: passkeys, a password, and the identity providers linked (by issuer).</summary>
public sealed record UserSignInView(int Passkeys, bool Password, IReadOnlyList<string> Providers)
{
    /// <summary>What each linked provider is called, in the order of <see cref="Providers"/>: its display name, else its authority's host.</summary>
    public IReadOnlyList<string> ProviderNames { get; init; } = [];

    public static UserSignInView From(UserSignInMethods methods, UserOptions users) =>
        new(methods.Passkeys, methods.Password, methods.Providers) { ProviderNames = [.. methods.Providers.Select(users.ProviderLabel)] };
}

/// <summary>A user as the API shows it.</summary>
public sealed record UserView(
    string Id,
    string? Email,
    string? Name,
    string State,
    IReadOnlyList<UserRoleView> Roles,
    UserSignInView SignIn,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastSignInAt,
    DateTimeOffset? InvitedAt,
    DateTimeOffset? DisabledAt)
{
    /// <summary>The person's preferences (an invited user's language is the invitation's).</summary>
    public UserPreferences Preferences { get; init; } = new(null);

    /// <summary>
    /// An invited user's pending invitation: until when its link works (it may have passed), or null when no link is
    /// waiting (revoked, used, or a user who isn't invited).
    /// </summary>
    public DateTimeOffset? InvitationExpiresAt { get; init; }
}

/// <summary>
/// A person's preferences: <see cref="Language"/>, the language of the host's own pages and emails (one of
/// <see cref="UiLanguages.All"/>; null for none chosen, when the browser's language counts, else English).
/// </summary>
public sealed record UserPreferences(string? Language);

/// <summary>
/// The languages the admin, the host's pages and its emails come in (docs/spec/13-admin.md#languages): the one list
/// preferences and invitations are checked against. Content locales are separate.
/// </summary>
public static class UiLanguages
{
    public const string English = "en";
    public const string NorwegianBokmal = "nb";

    /// <summary>The default when a person has chosen none and the browser asks for none of these.</summary>
    public const string Default = English;

    public static readonly IReadOnlyList<string> All = [English, NorwegianBokmal];

    public static ProblemError? Check(string? language, string pointer) =>
        language is null || All.Contains(language) ? null : new ProblemError(pointer, "badInput", $"'{pointer.TrimStart('/')}' must be one of {string.Join(", ", All)}");

    /// <summary>
    /// The language for a person (the host's pages): their preference when it is one of these, else the first language
    /// of the browser's <c>Accept-Language</c> (by quality, then order) whose primary subtag is one of these (<c>no</c>
    /// and <c>nn</c> choose <c>nb</c>), else English.
    /// </summary>
    public static string Negotiate(string? preference, string? acceptLanguage)
    {
        if (preference is not null && All.Contains(preference))
        {
            return preference;
        }
        var asked = new List<(string Language, double Quality, int Order)>();
        foreach (var (part, order) in (acceptLanguage ?? "").Split(',').Take(32).Select((p, i) => (p, i)))
        {
            var pieces = part.Split(';');
            var tag = pieces[0].Trim();
            var quality = 1.0;
            foreach (var parameter in pieces.Skip(1))
            {
                var kv = parameter.Split('=', 2);
                if (kv.Length == 2 && kv[0].Trim().Equals("q", StringComparison.OrdinalIgnoreCase) &&
                    double.TryParse(kv[1].Trim(), System.Globalization.NumberStyles.AllowDecimalPoint, System.Globalization.CultureInfo.InvariantCulture, out var q))
                {
                    quality = q;
                }
            }
            var primary = tag.Split('-')[0].ToLowerInvariant();
            var language = primary is "no" or "nn" ? NorwegianBokmal : primary;
            if (quality > 0 && All.Contains(language))
            {
                asked.Add((language, quality, order));
            }
        }
        return asked.OrderByDescending(a => a.Quality).ThenBy(a => a.Order).Select(a => a.Language).FirstOrDefault() ?? Default;
    }
}

public sealed record UserList(IReadOnlyList<UserView> Items, string? Next);

/// <summary>An invitation: the user, where the email went and how long its link works (null when the email has no link: an OIDC-only installation).</summary>
public sealed record UserInvited(UserView User, string SentTo, DateTimeOffset? ExpiresAt);

/// <summary>What disabling a user revoked.</summary>
public sealed record UserDisabled(UserView User, int Tokens, int Connections, int Sessions);

public sealed record UserDeleted(string User, bool Deleted);

/// <summary>A role as defined (built in, or in <c>Aronia:Access:Roles</c>), with its permissions.</summary>
public sealed record RoleView(string Name, IReadOnlyList<string> Permissions, string Source);

public sealed record RoleList(IReadOnlyList<RoleView> Items);

/// <summary>What a change does to a user, for <see cref="UserViews.GuardRoleManagersAsync"/>.</summary>
public enum RoleManagerChange
{
    /// <summary><c>users.setRoles</c>: their assigned roles change; configuration's and providers' stay.</summary>
    SetRoles,

    /// <summary><c>users.disable</c>: they hold nothing.</summary>
    Disable,

    /// <summary><c>users.delete</c>: their stored roles go; a configuration grant still names their id.</summary>
    Delete,
}

/// <summary>User states (docs/spec/09-security.md#identity).</summary>
public static class UserStates
{
    /// <summary>Invited and not signed in yet.</summary>
    public const string Invited = "invited";

    public const string Active = "active";

    /// <summary>Signs in nowhere; their tokens, connections and sessions were revoked.</summary>
    public const string Disabled = "disabled";

    public static string Of(UserRow user) => user.DisabledAt is not null ? Disabled : user.LastSignInAt is null && user.InvitedAt is not null ? Invited : Active;
}

[Operation("users.list", Effect = Effect.Read, Scope = Scopes.Admin, Permissions = [Access.Permissions.UsersManage],
    Summary = "List the users (built-in and signed in through identity providers), by id: each one's state (invited, active, disabled), roles and where they come from, how they sign in, when they last signed in, and an invited user's pending invitation. Filter by a text in the id, email or name, and by state.")]
[HttpEndpoint("GET", "users")]
[OperationExample("Every user", "{}")]
[OperationExample("The next page", """{ "after": "kari@example.com", "limit": 50 }""")]
[OperationExample("Invited users named Kari", """{ "q": "kari", "state": "invited" }""")]
[OperationReasons(UsageReason.BadInput)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ListUsers : IOperation<UserList>, IValidatableOperation
{
    /// <summary>At most this many (default 50, at most 200).</summary>
    [System.ComponentModel.DataAnnotations.Range(1, 200)]
    public int? Limit { get; init; }

    /// <summary>The <c>next</c> of the previous page.</summary>
    public string? After { get; init; }

    /// <summary>Only users whose id, email or name holds this text (case-insensitive).</summary>
    public string? Q { get; init; }

    /// <summary>Only users in this state: <c>invited</c>, <c>active</c> or <c>disabled</c>.</summary>
    [System.ComponentModel.DataAnnotations.AllowedValues(UserStates.Invited, UserStates.Active, UserStates.Disabled, null)]
    public string? State { get; init; }

    public IEnumerable<ProblemError> Validate()
    {
        if (State is not (null or UserStates.Invited or UserStates.Active or UserStates.Disabled))
        {
            yield return new ProblemError("/state", "badInput", "state must be invited, active or disabled");
        }
        if (Q is { Length: > 200 })
        {
            yield return new ProblemError("/q", "badInput", "q must be at most 200 characters");
        }
    }
}

[Operation("users.get", Effect = Effect.Read, Scope = Scopes.Admin, Permissions = [Access.Permissions.UsersManage],
    Summary = "Read a user: state, roles (configuration, assigned, or from an identity provider), sign-in methods and times.")]
[HttpEndpoint("GET", "users/{user}")]
[OperationExample("A user", """{ "user": "kari@example.com" }""")]
[OperationReasons(NotFoundReason.User)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record GetUser : IOperation<UserView>
{
    /// <summary>The user's id (their email, lower case, or an identity provider's subject).</summary>
    public required string User { get; init; }
}

[Operation("users.invite", Effect = Effect.Write, Scope = Scopes.Admin, Permissions = [Access.Permissions.UsersManage],
    Summary = "Invite someone by email: the user is created (invited) with the roles given (which needs roles.manage), and gets an email with a single-use link to register a passkey (or a password, where the installation allows them) that works for 7 days. Inviting an invited user again sends a new link. Where built-in users are off, the email tells them to sign in through the identity provider.")]
[HttpEndpoint("POST", "users", SuccessStatus = 201)]
[OperationExample("Invite an editor", """{ "email": "ola@example.com", "name": "Ola Nordmann", "roles": ["editor"] }""")]
[OperationReasons(ConflictReason.UserExists, UnavailableReason.EmailUnavailable, RateLimitedReason.TooManyEmails, RefusedReason.MissingPermission)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record InviteUser : IOperation<UserInvited>, IValidatableOperation, IRequiresPermissions
{
    public required string Email { get; init; }

    public string? Name { get; init; }

    /// <summary>Roles to grant (assigned; replacing those of an earlier invitation): needs <c>roles.manage</c>, and each role's permissions must be the inviter's own.</summary>
    public IReadOnlyList<string>? Roles { get; init; }

    /// <summary>The invitation's language, which becomes the person's (<c>en</c> or <c>nb</c>); null leaves it unset.</summary>
    public string? Language { get; init; }

    /// <summary>Roles given at all (an empty list clears the assigned ones) need <c>roles.manage</c>.</summary>
    public IEnumerable<string> RequiredPermissions => Roles is not null ? [Access.Permissions.RolesManage] : [];

    public IEnumerable<ProblemError> Validate()
    {
        if (UserEmails.Normalize(Email) is null)
        {
            yield return new ProblemError("/email", "badInput", "email must be an email address (at most 254 characters)");
        }
        if (UiLanguages.Check(Language, "/language") is { } language)
        {
            yield return language;
        }
        if (Name is { Length: > 100 })
        {
            yield return new ProblemError("/name", "badInput", "name must be at most 100 characters");
        }
    }
}

[Operation("users.setPreferences", Effect = Effect.Write, Scope = Scopes.ContentRead, Idempotent = true,
    Summary = "Set your own preferences: the language of the host's pages, the admin and the emails you get (en or nb; null clears it, and then your browser's language counts, else English). Only a stored user has preferences, and only the person sets them: a service, an agent acting for the person, or the local developer before it signs in on the host's pages, can't.")]
[HttpEndpoint("PUT", "users/me/preferences")]
[OperationExample("Norwegian", """{ "language": "nb" }""")]
[OperationExample("Back to the browser's language", """{ "language": null }""")]
[OperationReasons(UsageReason.BadInput, RefusedReason.UserRequired, RefusedReason.PersonRequired)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SetUserPreferences : IOperation<UserPreferences>, IValidatableOperation
{
    /// <summary>One of the languages the host ships (<c>en</c>, <c>nb</c>), or null for none.</summary>
    public string? Language { get; init; }

    public IEnumerable<ProblemError> Validate()
    {
        if (UiLanguages.Check(Language, "/language") is { } language)
        {
            yield return language;
        }
    }
}

[Operation("users.setRoles", Effect = Effect.Write, Scope = Scopes.Admin, Permissions = [Access.Permissions.RolesManage], Idempotent = true,
    Summary = "Set the roles assigned to a user (replacing the assigned ones; roles from configuration and from an identity provider stay). Each role added or removed must grant only permissions you have, and you can't take roles.manage away from yourself (nobody might be left to give it back), nor from the last user who has signed in and holds it through stored roles when no configuration grant gives it to someone who isn't disabled.")]
[HttpEndpoint("PUT", "users/{user}/roles")]
[OperationExample("Make a user an editor", """{ "user": "ola@example.com", "roles": ["editor"] }""")]
[OperationReasons(NotFoundReason.User, RefusedReason.MissingPermission, RefusedReason.OwnUser, RefusedReason.LastRoleManager, UsageReason.BadInput)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SetUserRoles : IOperation<UserView>
{
    public required string User { get; init; }

    public required IReadOnlyList<string> Roles { get; init; }
}

[Operation("users.disable", Effect = Effect.Write, Scope = Scopes.Admin, Permissions = [Access.Permissions.UsersManage], Idempotent = true,
    Summary = "Disable a user: they sign in nowhere, and their tokens (and the tokens made with them), connections and sessions are revoked at once. Their passkeys and roles stay, for users.enable. You need every permission the user has (so users.manage alone can't disable an administrator), and you can't disable the last who can give roles back (a user who has signed in and holds roles.manage through stored roles, or one a configuration grant gives it to).")]
[HttpEndpoint("POST", "users/{user}/disable")]
[OperationExample("Disable a user", """{ "user": "ola@example.com" }""")]
[OperationReasons(NotFoundReason.User, RefusedReason.OwnUser, RefusedReason.ConfiguredInCode, RefusedReason.MissingPermission, RefusedReason.LastRoleManager)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record DisableUser : IOperation<UserDisabled>
{
    public required string User { get; init; }
}

[Operation("users.enable", Effect = Effect.Write, Scope = Scopes.Admin, Permissions = [Access.Permissions.UsersManage], Idempotent = true,
    Summary = "Enable a disabled user: they can sign in again (their old tokens stay revoked). You need every permission the user has.")]
[HttpEndpoint("POST", "users/{user}/enable")]
[OperationExample("Enable a user", """{ "user": "ola@example.com" }""")]
[OperationReasons(NotFoundReason.User, RefusedReason.MissingPermission)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record EnableUser : IOperation<UserView>
{
    public required string User { get; init; }
}

[Operation("users.revokeInvitation", Effect = Effect.Write, Scope = Scopes.Admin, Permissions = [Access.Permissions.UsersManage], Idempotent = true,
    Summary = "Revoke an invited user's pending invitation: its link stops working. The user stays invited, with their roles, so users.invite sends a new link; users.delete removes them. You need every permission the user has.")]
[HttpEndpoint("POST", "users/{user}/invitation/revoke")]
[OperationExample("Revoke an invitation", """{ "user": "ola@example.com" }""")]
[OperationReasons(NotFoundReason.User, ConflictReason.UserExists, RefusedReason.MissingPermission)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RevokeInvitation : IOperation<UserView>
{
    public required string User { get; init; }
}

[Operation("users.delete", Effect = Effect.Destructive, Scope = Scopes.Admin, Permissions = [Access.Permissions.UsersManage], Destructive = true,
    Summary = "Delete a user: their grants, passkeys, password, identity provider links, tokens, connections and sessions go, and their events keep a pseudonymous id instead of theirs, without their name or email. It can't be undone (agents confirm it with their dry run's token; the CLI asks first). You need every permission the user has, and the last user who has signed in and holds roles.manage through stored roles can't be deleted when no configuration grant gives it to someone who isn't disabled. Roles granted in configuration stay there.")]
[HttpEndpoint("POST", "users/{user}/delete")]
[OperationExample("Delete a user", """{ "user": "ola@example.com" }""")]
[OperationReasons(NotFoundReason.User, RefusedReason.OwnUser, RefusedReason.ConfiguredInCode, RefusedReason.MissingPermission, RefusedReason.LastRoleManager)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record DeleteUser : IOperation<UserDeleted>
{
    public required string User { get; init; }
}

[Operation("roles.list", Effect = Effect.Read, Scope = Scopes.ContentRead,
    Summary = "List the roles: the built-in ones (admin, editor, author, viewer) and those in Aronia:Access:Roles, with their permissions. Roles are defined in configuration; users.setRoles grants them.")]
[HttpEndpoint("GET", "roles")]
[OperationExample("Every role", "{}")]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ListRoles : IOperation<RoleList>;

/// <summary>Email addresses as user ids: trimmed and lower case, or null when it isn't one.</summary>
public static class UserEmails
{
    public static string? Normalize(string? email)
    {
        var value = email?.Trim();
        if (value is not { Length: > 2 and <= 254 } || value.Count(c => c == '@') != 1 || value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '<' or '>' or ',' or ';'))
        {
            return null;
        }
        var at = value.IndexOf('@', StringComparison.Ordinal);
        return at <= 0 || at == value.Length - 1 || !value[(at + 1)..].Contains('.', StringComparison.Ordinal) ? null : value.ToLowerInvariant();
    }
}

internal static class UserViews
{
    public static async ValueTask<UserView> LoadAsync(IIdentityStore store, AccessOptions access, UserOptions users, UserRow user, CancellationToken ct)
    {
        var stored = Effective(access, await store.GetGrantsAsync(user.Id, ct).ConfigureAwait(false));
        var methods = await store.GetSignInMethodsAsync(user.Id, ct).ConfigureAwait(false);
        var roles = access.RolesOf(user.Id).Select(r => new UserRoleView(r, "configuration"))
            .Concat(stored.Select(g => new UserRoleView(g.Role, g.Source)
            {
                SourceName = g.Source.StartsWith(UserAccounts.ProviderSource(""), StringComparison.Ordinal) ? users.ProviderLabel(g.Source[UserAccounts.ProviderSource("").Length..]) : null,
            }))
            .ToList();
        var state = UserStates.Of(user);
        var invitation = state == UserStates.Invited ? await store.GetInvitationExpiryAsync(user.Id, ct).ConfigureAwait(false) : null;
        return new UserView(user.Id, user.Email, user.Name, state, roles, UserSignInView.From(methods, users),
            user.CreatedAt, user.LastSignInAt, user.InvitedAt, user.DisabledAt) { Preferences = new UserPreferences(user.Language), InvitationExpiresAt = invitation };
    }

    /// <summary>The stored grants that apply on this host: not the local developer's outside development (docs/spec/09-security.md#identity).</summary>
    public static List<UserGrantRow> Effective(AccessOptions access, IEnumerable<UserGrantRow> stored) =>
        [.. stored.Where(g => access.LocalDeveloperAllowed || !g.LocalDeveloper)];

    /// <summary>The roles a user was assigned by hand that apply here: the ones an assignment replaces (and must be grantable to change).</summary>
    public static async ValueTask<List<string>> AssignedAsync(IIdentityStore store, AccessOptions access, string userId, CancellationToken ct) =>
        [.. Effective(access, await store.GetGrantsAsync(userId, ct).ConfigureAwait(false)).Where(g => g.Source == UserAccounts.AssignedSource).Select(g => g.Role)];

    public static async ValueTask<UserRow> GetAsync(OperationContext ctx, string id, bool lockIt, CancellationToken ct)
    {
        var user = lockIt ? await ctx.Session.Identity.LockUserAsync(id, ct).ConfigureAwait(false) : await ctx.Session.Identity.GetUserAsync(id, ct).ConfigureAwait(false);
        return user ?? throw Fail.NotFound(NotFoundReason.User, $"There is no user '{id}'.", "List the users with users.list.");
    }

    /// <summary>Roles an actor may grant or take away: each one's permissions must be the actor's own (so roles.manage can't make an admin).</summary>
    public static void CheckGrantable(OperationContext ctx, AccessOptions access, IEnumerable<string> roles)
    {
        foreach (var role in roles)
        {
            if (!access.HasRole(role))
            {
                throw Fail.Usage(UsageReason.BadInput, $"There is no role '{role}'.", $"Roles: {string.Join(", ", access.AllRoles.Select(r => r.Name))} (aronia roles).",
                    [new ProblemError("/roles", "badInput", $"unknown role '{role}'")]);
            }
            if (AccessRules.Granted([role], access.AllRoles).FirstOrDefault(p => !ctx.Actor.HasPermission(p)) is { } beyond)
            {
                throw Fail.Refused(RefusedReason.MissingPermission, $"The role '{role}' grants '{beyond}', which {ctx.Actor.Name ?? ctx.Actor.Id} doesn't have{(ctx.Actor.TokenId is null ? "" : " with this token")}.",
                    "Grant roles within your own permissions, or ask an administrator.");
            }
        }
    }

    /// <summary>
    /// An actor may act on another user's access (disable, enable, delete) only when they hold every permission that user
    /// holds (from configuration and storage; a disabled user's too), the rule <see cref="CheckGrantable"/> applies to
    /// roles: so <c>users.manage</c> alone can't disable, re-enable or delete an administrator.
    /// </summary>
    public static async ValueTask CheckManageableAsync(OperationContext ctx, AccessOptions access, UserRow user, string action, CancellationToken ct)
    {
        var stored = await ctx.Session.Identity.GetGrantsAsync(user.Id, ct).ConfigureAwait(false);
        var roles = access.RolesOf(user.Id).Concat(stored.Select(g => g.Role)).Distinct(StringComparer.Ordinal);
        if (AccessRules.Granted(roles, access.AllRoles).FirstOrDefault(p => !ctx.Actor.HasPermission(p)) is { } beyond)
        {
            throw Fail.Refused(RefusedReason.MissingPermission,
                $"{user.Id} holds '{beyond}', which {ctx.Actor.Name ?? ctx.Actor.Id} doesn't have{(ctx.Actor.TokenId is null ? "" : " with this token")}, so you can't {action}.",
                "Only someone who has every permission a user has can act on their access (disable, enable, delete, invite again, revoke their tokens or connections): ask an administrator.");
        }
    }

    /// <summary>Whether permissions include <c>roles.manage</c> (or every permission).</summary>
    public static bool ManagesRoles(IReadOnlyList<string> permissions) =>
        permissions.Contains(Access.Permissions.All) || permissions.Contains(Access.Permissions.RolesManage);

    /// <summary>
    /// A change that takes <c>roles.manage</c> from a user (<see cref="RoleManagerChange"/>: their new assigned roles,
    /// <paramref name="assignedAfter"/>, or all of it, a disable or a deletion) must leave someone who can give roles back
    /// (docs/spec/09-security.md#effective-rights). Who can: a user id a configuration grant gives <c>roles.manage</c> to,
    /// unless that user is disabled (an id without a user can still sign in and gets it then, so a deletion leaves a
    /// configured holder counting); and a user who has signed in and isn't disabled, holding it through stored roles (an
    /// invited user doesn't count: sending their link again needs someone who manages roles). A change that leaves this
    /// user counting as they did, or a user who didn't count, passes; otherwise someone else must count, else
    /// <c>refused</c>/<c>lastRoleManager</c>. On a development host the local developer, who holds everything, can always
    /// act. The others are counted under the role managers' lock (after the user's row lock, ADR 0022), so two managers
    /// taking it from each other at once serialize: the second sees the first's change and is refused. Disabling a
    /// configured holder takes that lock too, so a change counting them sees it.
    /// </summary>
    public static async ValueTask GuardRoleManagersAsync(OperationContext ctx, AccessOptions access, UserRow user, RoleManagerChange change,
        IReadOnlyCollection<string>? assignedAfter, CancellationToken ct)
    {
        if (user.DisabledAt is not null || access.LocalDeveloperAllowed)
        {
            return;
        }
        var store = ctx.Session.Identity;
        var configured = ManagesRoles(AccessRules.Granted(access.RolesOf(user.Id), access.AllRoles));
        var signedIn = UserStates.Of(user) == UserStates.Active;
        var stored = Effective(access, await store.GetGrantsAsync(user.Id, ct).ConfigureAwait(false));
        var countsBefore = configured || (signedIn && ManagesRoles(AccessRules.Granted(stored.Select(g => g.Role), access.AllRoles)));
        var countsAfter = change switch
        {
            RoleManagerChange.SetRoles => configured || (signedIn && ManagesRoles(AccessRules.Granted(
                stored.Where(g => g.Source != UserAccounts.AssignedSource).Select(g => g.Role).Concat(assignedAfter ?? []), access.AllRoles))),
            RoleManagerChange.Delete => configured,
            _ => false,
        };
        if (!countsBefore || countsAfter)
        {
            return;
        }
        await store.LockRoleManagersAsync(ct).ConfigureAwait(false);
        foreach (var (id, roles) in access.GrantedUsers)
        {
            if (id != user.Id && ManagesRoles(AccessRules.Granted(roles, access.AllRoles)) &&
                await store.GetUserAsync(id, ct).ConfigureAwait(false) is null or { DisabledAt: null })
            {
                return;
            }
        }
        var managing = access.AllRoles.Where(r => ManagesRoles(AccessRules.Granted([r.Name], access.AllRoles))).Select(r => r.Name).ToList();
        var holders = await store.GetStoredHoldersAsync(managing, localDeveloperGrants: false, ct).ConfigureAwait(false);
        if (!holders.Any(h => h != user.Id))
        {
            var action = change switch { RoleManagerChange.Disable => "disable them", RoleManagerChange.Delete => "delete them", _ => "take it from them" };
            throw Fail.Refused(RefusedReason.LastRoleManager,
                $"{user.Id} is the last who can give roles: nobody else who has signed in holds roles.manage through stored roles, and no configuration grant gives it " +
                $"to someone who isn't disabled. If you {action}, nobody is left to give roles back.",
                "Give a person who has signed in a role that grants roles.manage first, or grant one in configuration (Aronia:Access:Grants).");
        }
    }

    public static void EmitRolesChanged(OperationContext ctx, string user, string source, IReadOnlyCollection<string> before, IReadOnlyCollection<string> after)
    {
        var added = after.Except(before, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var removed = before.Except(after, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        if (added.Count > 0 || removed.Count > 0)
        {
            ctx.Emit(EventTypes.UserRolesChanged, null, new UserRolesChangedPayload(user, source, [.. after.Order(StringComparer.Ordinal)], added, removed),
                AroniaJson.Context.UserRolesChangedPayload);
        }
    }
}

internal sealed class ListUsersHandler(AccessOptions access, UserOptions users) : IOperationHandler<ListUsers, UserList>
{
    public async ValueTask<UserList> Handle(ListUsers op, OperationContext ctx, CancellationToken ct)
    {
        var limit = Math.Clamp(op.Limit ?? 50, 1, 200);
        var pattern = op.Q?.Trim() is { Length: > 0 } q
            ? "%" + q.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal) + "%"
            : null;
        var rows = await ctx.Session.Identity.ListUsersAsync(op.After, limit + 1, pattern, op.State, ct).ConfigureAwait(false);
        var items = new List<UserView>();
        foreach (var row in rows.Take(limit))
        {
            items.Add(await UserViews.LoadAsync(ctx.Session.Identity, access, users, row, ct).ConfigureAwait(false));
        }
        return new UserList(items, rows.Count > limit ? items[^1].Id : null);
    }
}

internal sealed class GetUserHandler(AccessOptions access, UserOptions users) : IOperationHandler<GetUser, UserView>
{
    public async ValueTask<UserView> Handle(GetUser op, OperationContext ctx, CancellationToken ct) =>
        await UserViews.LoadAsync(ctx.Session.Identity, access, users, await UserViews.GetAsync(ctx, op.User, lockIt: false, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
}

internal sealed class InviteUserHandler(AccessOptions access, UserOptions users, UserAccounts accounts) : IOperationHandler<InviteUser, UserInvited>
{
    public async ValueTask<UserInvited> Handle(InviteUser op, OperationContext ctx, CancellationToken ct)
    {
        var email = UserEmails.Normalize(op.Email)!;
        accounts.EnsureEmail();
        var roles = (op.Roles ?? []).Distinct(StringComparer.Ordinal).ToList();
        UserViews.CheckGrantable(ctx, access, roles);
        ctx.Observe("user:" + email, "invite");
        var store = ctx.Session.Identity;
        var user = await store.LockUserAsync(email, ct).ConfigureAwait(false);
        if (user is not null)
        {
            var methods = await store.GetSignInMethodsAsync(email, ct).ConfigureAwait(false);
            if (user.LastSignInAt is not null || methods.Passkeys > 0 || methods.Password || methods.Providers.Count > 0)
            {
                throw Fail.Conflict(ConflictReason.UserExists, $"'{email}' is a user already and has signed in.",
                    UserStates.Of(user) == UserStates.Disabled ? "Enable them with users.enable." : "Change their roles with users.setRoles; a user who lost their passkey recovers it by email.");
            }
            if (user.DisabledAt is not null)
            {
                throw Fail.Conflict(ConflictReason.UserExists, $"'{email}' is a disabled user.", "Enable them with users.enable first.");
            }
            // Inviting again renames them, replaces who invited them and their pending link: acting on their access.
            await UserViews.CheckManageableAsync(ctx, access, user, "invite them again", ct).ConfigureAwait(false);
        }
        await accounts.ThrottleInvitationAsync(store, email, ctx.Now, ct).ConfigureAwait(false);
        var name = op.Name?.Trim() is { Length: > 0 } n ? n : null;
        if (user is null)
        {
            user = new UserRow(email, email, name, ctx.Now, null) { InvitedAt = ctx.Now, InvitedBy = ctx.Actor.ToRef(), Language = op.Language };
            await store.InsertUserAsync(user, ct).ConfigureAwait(false);
        }
        else
        {
            await store.SetUserInvitedAsync(email, ctx.Now, ctx.Actor.ToRef(), name, ct).ConfigureAwait(false);
            user = user with { InvitedAt = ctx.Now, InvitedBy = ctx.Actor.ToRef(), Name = name ?? user.Name };
            // The invitation's language is the person's until they choose one (they haven't signed in yet).
            if (op.Language is { } language && language != user.Language)
            {
                await store.SetUserLanguageAsync(email, language, ct).ConfigureAwait(false);
                user = user with { Language = language };
            }
        }
        if (op.Roles is not null)
        {
            var before = await UserViews.AssignedAsync(store, access, email, ct).ConfigureAwait(false);
            UserViews.CheckGrantable(ctx, access, before.Except(roles, StringComparer.Ordinal));
            await store.SetGrantsAsync(email, UserAccounts.AssignedSource, roles, ctx.Now, ct, ctx.Actor.ToRef(),
                await LocalDeveloperCredentials.ActsAsAsync(ctx, ct).ConfigureAwait(false)).ConfigureAwait(false);
            UserViews.EmitRolesChanged(ctx, email, UserAccounts.AssignedSource, before, roles);
        }
        var expires = await accounts.SendInvitationAsync(ctx, user, ct).ConfigureAwait(false);
        ctx.Emit(EventTypes.UserInvited, null, new UserInvitedPayload(email, email, roles, expires), AroniaJson.Context.UserInvitedPayload);
        return new UserInvited(await UserViews.LoadAsync(store, access, users, user, ct).ConfigureAwait(false), email, expires);
    }
}

internal sealed class SetUserPreferencesHandler : IOperationHandler<SetUserPreferences, UserPreferences>
{
    public async ValueTask<UserPreferences> Handle(SetUserPreferences op, OperationContext ctx, CancellationToken ct)
    {
        // Preferences are the person's own: what they belong to is a stored user, not a right (anyone may set their own).
        // An agent acting with its person's rights reads them (access.mine) but doesn't change them.
        if (ctx.Actor.Agent)
        {
            throw Fail.Refused(RefusedReason.PersonRequired, "Preferences are the person's own: an agent acting for them can't change them.",
                "Set your preferences yourself, in the admin or with a token of your own that isn't an agent's.");
        }
        var user = ctx.Actor.Kind == ActorKind.User ? await ctx.Session.Identity.LockUserAsync(ctx.Actor.Id, ct).ConfigureAwait(false) : null;
        if (user is null)
        {
            throw Fail.Refused(RefusedReason.UserRequired,
                ctx.Actor.Kind == ActorKind.User
                    ? $"'{ctx.Actor.Id}' has no stored user to keep preferences on{(ctx.Actor.Id == Actor.LocalDeveloperId ? " (the local developer gets one when it signs in on the host's pages)" : "")}."
                    : "Only a user has preferences; a service or Aronia itself has none.",
                "Set preferences as a person signed in to the host.");
        }
        ctx.Observe("user:" + user.Id + ":language", user.Language ?? "");
        if (op.Language != user.Language)
        {
            await ctx.Session.Identity.SetUserLanguageAsync(user.Id, op.Language, ct).ConfigureAwait(false);
            ctx.Emit(EventTypes.UserPreferencesChanged, null, new UserPreferencesChangedPayload(user.Id, op.Language), AroniaJson.Context.UserPreferencesChangedPayload);
        }
        return new UserPreferences(op.Language);
    }
}

internal sealed class SetUserRolesHandler(AccessOptions access, UserOptions users, TokenAuthenticator authenticator) : IOperationHandler<SetUserRoles, UserView>
{
    public async ValueTask<UserView> Handle(SetUserRoles op, OperationContext ctx, CancellationToken ct)
    {
        var user = await UserViews.GetAsync(ctx, op.User, lockIt: true, ct).ConfigureAwait(false);
        var roles = op.Roles.Distinct(StringComparer.Ordinal).ToList();
        var store = ctx.Session.Identity;
        // Outside development a role the local developer assigned doesn't count as held: assigning it again grants it.
        var before = await UserViews.AssignedAsync(store, access, user.Id, ct).ConfigureAwait(false);
        ctx.Observe("user:" + user.Id + ":assigned", string.Join(",", before.Order(StringComparer.Ordinal)));
        // Every role that changes hands, either way, must be within the actor's own permissions.
        UserViews.CheckGrantable(ctx, access, roles.Except(before, StringComparer.Ordinal).Concat(before.Except(roles, StringComparer.Ordinal)));
        if (user.Id == ctx.Actor.Id)
        {
            // Your own last role that manages roles can't go: nobody might be left to give it back (an administrator granted
            // in configuration is the way back, which is why only roles held otherwise count).
            var others = (await store.GetGrantsAsync(user.Id, ct).ConfigureAwait(false)).Where(g => g.Source != UserAccounts.AssignedSource).Select(g => g.Role)
                .Concat(access.RolesOf(user.Id));
            var held = AccessRules.Granted(others.Concat(before), access.AllRoles);
            var after = AccessRules.Granted(others.Concat(roles), access.AllRoles);
            if (UserViews.ManagesRoles(held) && !UserViews.ManagesRoles(after))
            {
                throw Fail.Refused(RefusedReason.OwnUser, "You can't take roles.manage away from yourself: nobody might be left to give it back.",
                    "Keep a role that grants roles.manage, or ask another administrator to change your roles.");
            }
        }
        await UserViews.GuardRoleManagersAsync(ctx, access, user, RoleManagerChange.SetRoles, roles, ct).ConfigureAwait(false);
        await store.SetGrantsAsync(user.Id, UserAccounts.AssignedSource, roles, ctx.Now, ct, ctx.Actor.ToRef(),
            await LocalDeveloperCredentials.ActsAsAsync(ctx, ct).ConfigureAwait(false)).ConfigureAwait(false);
        UserViews.EmitRolesChanged(ctx, user.Id, UserAccounts.AssignedSource, before, roles);
        ctx.OnCommitted(() => authenticator.ForgetUser(user.Id));
        return await UserViews.LoadAsync(store, access, users, user, ct).ConfigureAwait(false);
    }
}

internal sealed class DisableUserHandler(AccessOptions access, UserOptions users, TokenAuthenticator authenticator) : IOperationHandler<DisableUser, UserDisabled>
{
    public async ValueTask<UserDisabled> Handle(DisableUser op, OperationContext ctx, CancellationToken ct)
    {
        if (op.User == ctx.Actor.Id)
        {
            throw Fail.Refused(RefusedReason.OwnUser, "You can't disable your own user.", "Ask another administrator.");
        }
        if (op.User == Actor.LocalDeveloperId)
        {
            throw Fail.Refused(RefusedReason.ConfiguredInCode, "The local developer identity can't be disabled: it exists in development environments only.", null);
        }
        // As for a deletion: the user's writes in flight finish first, later ones find their token revoked.
        await ctx.Session.Identity.LockUserAccessAsync(op.User, exclusive: true, ct).ConfigureAwait(false);
        var user = await UserViews.GetAsync(ctx, op.User, lockIt: true, ct).ConfigureAwait(false);
        await UserViews.CheckManageableAsync(ctx, access, user, "disable them", ct).ConfigureAwait(false);
        await UserViews.GuardRoleManagersAsync(ctx, access, user, RoleManagerChange.Disable, null, ct).ConfigureAwait(false);
        ctx.Observe("user:" + user.Id, UserStates.Of(user));
        var store = ctx.Session.Identity;
        if (user.DisabledAt is not null)
        {
            return new UserDisabled(await UserViews.LoadAsync(store, access, users, user, ct).ConfigureAwait(false), 0, 0, 0);
        }
        await store.SetUserDisabledAsync(user.Id, ctx.Now, ct).ConfigureAwait(false);
        user = user with { DisabledAt = ctx.Now };
        var revoked = await store.RevokeUserAccessAsync(user.Id, ctx.Now, keepSession: null, ct).ConfigureAwait(false);
        await Changesets.ChangesetReviews.VoidRevokedAsync(ctx, ct, moveState: false).ConfigureAwait(false);
        // Their runs stop too (each chunk checks its actor again; scheduled changesets fail when due, StoredActors).
        await ctx.Session.Operations.CancelRunsOfAsync(user.Id, ctx.Now, ct).ConfigureAwait(false);
        foreach (var authorization in revoked.Authorizations)
        {
            ctx.Emit(EventTypes.AuthorizationRevoked, null, AuthorizationPayload.From(authorization), AroniaJson.Context.AuthorizationPayload);
        }
        ctx.Emit(EventTypes.UserDisabled, null, new UserDisabledPayload(user.Id, revoked.TokenHashes.Count, revoked.Authorizations.Count, revoked.Sessions),
            AroniaJson.Context.UserDisabledPayload);
        ctx.OnCommitted(() =>
        {
            foreach (var hash in revoked.TokenHashes)
            {
                authenticator.Forget(hash);
            }
            authenticator.ForgetUser(user.Id);
        });
        return new UserDisabled(await UserViews.LoadAsync(store, access, users, user, ct).ConfigureAwait(false), revoked.TokenHashes.Count, revoked.Authorizations.Count, revoked.Sessions);
    }
}

internal sealed class EnableUserHandler(AccessOptions access, UserOptions users, TokenAuthenticator authenticator) : IOperationHandler<EnableUser, UserView>
{
    public async ValueTask<UserView> Handle(EnableUser op, OperationContext ctx, CancellationToken ct)
    {
        var user = await UserViews.GetAsync(ctx, op.User, lockIt: true, ct).ConfigureAwait(false);
        await UserViews.CheckManageableAsync(ctx, access, user, "enable them", ct).ConfigureAwait(false);
        ctx.Observe("user:" + user.Id, UserStates.Of(user));
        if (user.DisabledAt is not null)
        {
            await ctx.Session.Identity.SetUserDisabledAsync(user.Id, null, ct).ConfigureAwait(false);
            user = user with { DisabledAt = null };
            ctx.Emit(EventTypes.UserEnabled, null, new UserPayload(user.Id), AroniaJson.Context.UserPayload);
            ctx.OnCommitted(() => authenticator.ForgetUser(user.Id));
        }
        return await UserViews.LoadAsync(ctx.Session.Identity, access, users, user, ct).ConfigureAwait(false);
    }
}

internal sealed class RevokeInvitationHandler(AccessOptions access, UserOptions users) : IOperationHandler<RevokeInvitation, UserView>
{
    public async ValueTask<UserView> Handle(RevokeInvitation op, OperationContext ctx, CancellationToken ct)
    {
        var user = await UserViews.GetAsync(ctx, op.User, lockIt: true, ct).ConfigureAwait(false);
        await UserViews.CheckManageableAsync(ctx, access, user, "revoke their invitation", ct).ConfigureAwait(false);
        var store = ctx.Session.Identity;
        if (UserStates.Of(user) != UserStates.Invited)
        {
            throw Fail.Conflict(ConflictReason.UserExists, $"'{user.Id}' isn't waiting for an invitation: they have signed in{(user.DisabledAt is null ? "" : ", or are disabled")}.",
                UserStates.Of(user) == UserStates.Disabled ? "Enable them with users.enable, or delete them with users.delete." : "Disable them with users.disable, or delete them with users.delete.");
        }
        var pending = await store.GetInvitationExpiryAsync(user.Id, ct).ConfigureAwait(false);
        ctx.Observe("user:" + user.Id + ":invitation", pending?.ToString("O", System.Globalization.CultureInfo.InvariantCulture) ?? "");
        if (pending is not null)
        {
            await store.DeleteUnusedLinksAsync(user.Id, UserAccounts.InvitationKind, ct).ConfigureAwait(false);
            ctx.Emit(EventTypes.UserInvitationRevoked, null, new UserPayload(user.Id), AroniaJson.Context.UserPayload);
        }
        return await UserViews.LoadAsync(store, access, users, user, ct).ConfigureAwait(false);
    }
}

internal sealed class DeleteUserHandler(AccessOptions access, TokenAuthenticator authenticator) : IOperationHandler<DeleteUser, UserDeleted>
{
    public async ValueTask<UserDeleted> Handle(DeleteUser op, OperationContext ctx, CancellationToken ct)
    {
        if (op.User == ctx.Actor.Id)
        {
            throw Fail.Refused(RefusedReason.OwnUser, "You can't delete your own user.", "Ask another administrator.");
        }
        if (op.User == Actor.LocalDeveloperId)
        {
            throw Fail.Refused(RefusedReason.ConfiguredInCode, "The local developer identity can't be deleted: it exists in development environments only.", null);
        }
        // Before anything is locked or written: the user's own writes in flight finish first (they hold this lock shared),
        // and the ones after see their token gone (OperationExecutor), so nothing they make outlives the deletion.
        await ctx.Session.Identity.LockUserAccessAsync(op.User, exclusive: true, ct).ConfigureAwait(false);
        var user = await UserViews.GetAsync(ctx, op.User, lockIt: true, ct).ConfigureAwait(false);
        await UserViews.CheckManageableAsync(ctx, access, user, "delete them", ct).ConfigureAwait(false);
        // The users they invited name them (invited_by), which the deletion rewrites: their rows are locked before the role
        // managers' lock, so nothing holding that lock waits for a user's row (ADR 0022).
        await ctx.Session.Identity.LockInviteesAsync(user.Id, ct).ConfigureAwait(false);
        await UserViews.GuardRoleManagersAsync(ctx, access, user, RoleManagerChange.Delete, null, ct).ConfigureAwait(false);
        var store = ctx.Session.Identity;
        var methods = await store.GetSignInMethodsAsync(user.Id, ct).ConfigureAwait(false);
        ctx.Observe("user:" + user.Id, $"{UserStates.Of(user)};{methods.Passkeys};{methods.Password};{string.Join(",", methods.Providers)}");
        var revoked = await store.RevokeUserAccessAsync(user.Id, ctx.Now, keepSession: null, ct).ConfigureAwait(false);
        await Changesets.ChangesetReviews.VoidRevokedAsync(ctx, ct, moveState: false).ConfigureAwait(false);
        await ctx.Session.Operations.CancelRunsOfAsync(user.Id, ctx.Now, ct).ConfigureAwait(false);
        var pseudonym = "deleted-user:" + ctx.NewId().ToString("N")[..16];
        // This operation's own events name the pseudonym, never the person: they are written after the rewrite below.
        foreach (var authorization in revoked.Authorizations)
        {
            ctx.Emit(EventTypes.AuthorizationRevoked, null, AuthorizationPayload.From(authorization) with { User = pseudonym }, AroniaJson.Context.AuthorizationPayload);
        }
        ctx.Emit(EventTypes.UserDeleted, null, new UserPayload(pseudonym), AroniaJson.Context.UserPayload);
        await store.DeleteUserAsync(user.Id, pseudonym, ct).ConfigureAwait(false);
        ctx.OnCommitted(() =>
        {
            foreach (var hash in revoked.TokenHashes)
            {
                authenticator.Forget(hash);
            }
            authenticator.ForgetUser(user.Id);
        });
        return new UserDeleted(user.Id, true);
    }
}

internal sealed class ListRolesHandler(AccessOptions access) : IOperationHandler<ListRoles, RoleList>
{
    public ValueTask<RoleList> Handle(ListRoles op, OperationContext ctx, CancellationToken ct) => ValueTask.FromResult(new RoleList([..
        access.AllRoles.Select(r => new RoleView(r.Name, r.Permissions, access.Roles.ContainsKey(r.Name) ? "configuration" : "builtIn"))]));
}

/// <summary><c>user.invited</c>: who, to which address, with which assigned roles, and until when the link works (null: no link).</summary>
public sealed record UserInvitedPayload(string User, string Email, IReadOnlyList<string> Roles, DateTimeOffset? ExpiresAt);

/// <summary><c>user.enabled</c>, <c>user.deleted</c> (the pseudonymous id).</summary>
public sealed record UserPayload(string User);

/// <summary><c>user.joined</c> (an invitation accepted) and <c>user.recovered</c>: how the user signs in now.</summary>
public sealed record UserSignedUpPayload(string User, string Method)
{
    /// <summary>Recovery: whether the user removed their other passkeys and ended their other sign-ins.</summary>
    public bool? RevokedOthers { get; init; }
}

/// <summary><c>user.provisioned</c>: a user created at their first sign-in through an identity provider.</summary>
public sealed record UserProvisionedPayload(string User, string Provider);

/// <summary><c>user.rolesChanged</c>: a user's roles from one source (<c>assigned</c>, <c>provider:{name}</c>) now, and what changed.</summary>
public sealed record UserRolesChangedPayload(string User, string Source, IReadOnlyList<string> Roles, IReadOnlyList<string> Added, IReadOnlyList<string> Removed);

/// <summary><c>user.preferencesChanged</c>: a person's preferences now (the language of the host's pages, the admin and emails; null for none).</summary>
public sealed record UserPreferencesChangedPayload(string User, string? Language);

/// <summary><c>user.disabled</c>: what was revoked with it.</summary>
public sealed record UserDisabledPayload(string User, int Tokens, int Connections, int Sessions);

/// <summary><c>authorization.created</c> and <c>authorization.revoked</c>: a connection.</summary>
public sealed record AuthorizationPayload(string Authorization, string User, string ClientId, string Client, IReadOnlyList<string> Scopes, string Audience)
{
    public static AuthorizationPayload From(AuthorizationRow row) => new(row.Id.ToString(), row.UserId, row.ClientId, row.ClientName, row.Scopes, row.Audience);
}
