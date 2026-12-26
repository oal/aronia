using System.Globalization;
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

    /// <summary>What the grant limits the role to (docs/spec/09-security.md#grant-limits-m21); left out for a grant without limits.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GrantLimits? Limits { get; init; }
}

/// <summary>
/// A role to grant with limits (docs/spec/09-security.md#grant-limits-m21): a site, a subtree (a page id), content types,
/// locales, and the holder's own entries. Every limit set applies; leave all of them out to grant the role everywhere.
/// A property it doesn't have is refused: a misspelt limit left out would grant the role without it.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record GrantInput
{
    /// <summary>The role.</summary>
    public required string Role { get; init; }

    /// <summary>The site the role applies in (reading included); every site when left out.</summary>
    public string? Site { get; init; }

    /// <summary>The page (by id) whose subtree the role changes: the page, its descendants and the entries anchored under them.</summary>
    public Guid? Subtree { get; init; }

    /// <summary>The content types the role changes.</summary>
    public IReadOnlyList<string>? Types { get; init; }

    /// <summary>The locales whose variants the role changes (fields shared by every locale, and an entry's place, are left out).</summary>
    public IReadOnlyList<string>? Locales { get; init; }

    /// <summary>Whether the role changes only entries the user created.</summary>
    public bool? OwnOnly { get; init; }

    /// <summary>The role with its limits.</summary>
    public GrantedRole ToGranted() =>
        new(Role, new GrantLimits { Site = Site, Subtree = Subtree, Types = Types, Locales = Locales, OwnOnly = OwnOnly == true }.Normalized());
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

/// <summary>
/// An invitation: the user, where the email went (null when the link was handed to the caller instead) and how long its
/// link works (null when the email has no link: an OIDC-only installation).
/// </summary>
public sealed record UserInvited(UserView User, string? SentTo, DateTimeOffset? ExpiresAt) : IShownOnceResult
{
    /// <summary>
    /// The invitation link, when it was handed to the caller (<c>delivery: link</c>): single use, shown once (a retry
    /// with the same idempotency key answers without it). Null when it went by email.
    /// </summary>
    public string? Link { get; init; }

    public object WithoutSecret() => this with { Link = null };
}

/// <summary>A recovery link: the user, where the email went (null when the link was handed to the caller) and how long it works.</summary>
public sealed record UserRecoveryLink(UserView User, string? SentTo, DateTimeOffset ExpiresAt) : IShownOnceResult
{
    /// <summary>The recovery link, when it was handed to the caller (<c>delivery: link</c>): single use, shown once. Null when it went by email.</summary>
    public string? Link { get; init; }

    public object WithoutSecret() => this with { Link = null };
}

/// <summary>How an invitation or recovery link reaches the person (docs/spec/09-security.md#identity).</summary>
public static class LinkDelivery
{
    /// <summary>By email, through the host's sender (the default).</summary>
    public const string Email = "email";

    /// <summary>
    /// Handed to the caller, who passes it on themselves (a host without an email sender, or a first administrator): for a
    /// person or the host's own command only, confirmed first, and valid for <see cref="UserOptions.HandedLinkLifetime"/>.
    /// </summary>
    public const string Link = "link";

    internal static ProblemError? Check(string? delivery) =>
        delivery is null or Email or Link ? null : new ProblemError("/delivery", "badInput", "delivery must be email or link");
}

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
    Summary = "Invite someone by email: the user is created (invited) with the roles given (which needs roles.manage), and gets an email with a single-use link to register a passkey (or a password, where the installation allows them) that works for 7 days. Inviting an invited user again sends a new link. Where built-in users are off, the email tells them to sign in through the identity provider. With delivery=link no email goes out: the link comes back in the result (shown once, valid for 24 hours) for you to pass on, which works without an email sender. That is for a person only (not an agent or a service), needs confirming with the dry run's token, and needs every permission the invited user will hold.")]
[HttpEndpoint("POST", "users", SuccessStatus = 201)]
[OperationExample("Invite an editor", """{ "email": "ola@example.com", "name": "Ola Nordmann", "roles": ["editor"] }""")]
[OperationExample("Get the link to pass on yourself", """{ "email": "ola@example.com", "roles": ["editor"], "delivery": "link" }""")]
[OperationReasons(ConflictReason.UserExists, ConflictReason.ConcurrentChange, UnavailableReason.EmailUnavailable, RateLimitedReason.TooManyEmails, RefusedReason.MissingPermission,
    RefusedReason.PersonRequired, RefusedReason.StepUpRequired, UsageReason.NotSupported)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record InviteUser : IOperation<UserInvited>, IValidatableOperation, IRequiresPermissions, IChangesAccess
{
    public required string Email { get; init; }

    public string? Name { get; init; }

    /// <summary>Roles to grant (assigned; replacing those of an earlier invitation): needs <c>roles.manage</c>, and each role's permissions must be the inviter's own.</summary>
    [MaxItems(100)]
    public IReadOnlyList<string>? Roles { get; init; }

    /// <summary>
    /// Roles to grant with limits (docs/spec/09-security.md#grant-limits-m21), assigned with <see cref="Roles"/>: needs
    /// <c>roles.manage</c>, and a grant of the inviter's own that gives each permission with limits no narrower.
    /// </summary>
    [MaxItems(100)]
    public IReadOnlyList<GrantInput>? Grants { get; init; }

    /// <summary>The invitation's language, which becomes the person's (<c>en</c> or <c>nb</c>); null leaves it unset.</summary>
    public string? Language { get; init; }

    /// <summary>
    /// How the link reaches them: <c>email</c> (the default) or <c>link</c> (returned to you, shown once and valid for 24
    /// hours, for you to pass on; a person only, confirmed with the dry run's token).
    /// </summary>
    [System.ComponentModel.DataAnnotations.AllowedValues(LinkDelivery.Email, LinkDelivery.Link, null)]
    public string? Delivery { get; init; }

    /// <summary>Roles given at all (an empty list clears the assigned ones) need <c>roles.manage</c>.</summary>
    public IEnumerable<string> RequiredPermissions => Roles is not null || Grants is not null ? [Access.Permissions.RolesManage] : [];

    /// <inheritdoc/>
    string? IChangesAccess.AccessOf => Roles is not null || Grants is not null ? UserEmails.Normalize(Email) : null;

    public IEnumerable<ProblemError> Validate()
    {
        if (LinkDelivery.Check(Delivery) is { } delivery)
        {
            yield return delivery;
        }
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
    Summary = "Set the roles assigned to a user (replacing the assigned ones; roles from configuration and from an identity provider stay): roles everywhere, and grants of roles limited to a site, a subtree (a page id), content types, locales or the user's own entries. Each grant added or removed must give only permissions you have, from grants of yours with limits no narrower than its own, and you can't take roles.manage away from yourself (nobody might be left to give it back), nor from the last user who has signed in and holds it through stored roles when no configuration grant gives it to someone who isn't disabled.")]
[HttpEndpoint("PUT", "users/{user}/roles")]
[OperationExample("Make a user an editor", """{ "user": "ola@example.com", "roles": ["editor"] }""")]
[OperationExample("An author of the blog, who also keeps the authors and tags", """{ "user": "ola@example.com", "roles": [], "grants": [{ "role": "author", "site": "main", "subtree": "0190a8c4-7c1e-7a4d-9b2f-3e5d6c7b8a91" }, { "role": "author", "types": ["author", "tag"] }] }""")]
[OperationReasons(NotFoundReason.User, RefusedReason.MissingPermission, RefusedReason.OwnUser, RefusedReason.LastRoleManager, RefusedReason.StepUpRequired, UsageReason.BadInput)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SetUserRoles : IOperation<UserView>, IChangesAccess
{
    public required string User { get; init; }

    /// <inheritdoc/>
    string? IChangesAccess.AccessOf => User;

    /// <summary>The roles assigned without limits (everywhere).</summary>
    [MaxItems(100)]
    public required IReadOnlyList<string> Roles { get; init; }

    /// <summary>
    /// The roles assigned with limits (docs/spec/09-security.md#grant-limits-m21): a site, a subtree, content types, locales,
    /// own entries. With <see cref="Roles"/> they replace the assigned grants; the same role can be granted more than once with
    /// different limits.
    /// </summary>
    [MaxItems(100)]
    public IReadOnlyList<GrantInput>? Grants { get; init; }
}

[Operation("users.disable", Effect = Effect.Write, Scope = Scopes.Admin, Permissions = [Access.Permissions.UsersManage], Idempotent = true,
    Summary = "Disable a user: they sign in nowhere, and their tokens (and the tokens made with them), connections and sessions are revoked at once. Their passkeys and roles stay, for users.enable. You need every permission the user has (so users.manage alone can't disable an administrator), and you can't disable the last who can give roles back (a user who has signed in and holds roles.manage through stored roles, or one a configuration grant gives it to).")]
[HttpEndpoint("POST", "users/{user}/disable")]
[OperationExample("Disable a user", """{ "user": "ola@example.com" }""")]
[OperationReasons(NotFoundReason.User, RefusedReason.OwnUser, RefusedReason.ConfiguredInCode, RefusedReason.MissingPermission, RefusedReason.LastRoleManager)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record DisableUser : IOperation<UserDisabled>, IChangesAccess
{
    public required string User { get; init; }

    /// <inheritdoc/>
    string? IChangesAccess.AccessOf => User;
}

[Operation("users.enable", Effect = Effect.Write, Scope = Scopes.Admin, Permissions = [Access.Permissions.UsersManage], Idempotent = true,
    Summary = "Enable a disabled user: they can sign in again (their old tokens stay revoked). You need every permission the user has.")]
[HttpEndpoint("POST", "users/{user}/enable")]
[OperationExample("Enable a user", """{ "user": "ola@example.com" }""")]
[OperationReasons(NotFoundReason.User, RefusedReason.MissingPermission, RefusedReason.StepUpRequired)]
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

[Operation("users.recover", Effect = Effect.Write, Scope = Scopes.Admin, Permissions = [Access.Permissions.UsersManage],
    Summary = "Make a recovery link for a user who can't sign in (a lost passkey): opening it registers a new passkey that replaces their other passkeys and password, and signs them out everywhere else (so a link someone else took can't impersonate them unnoticed). It goes to their email (valid for an hour), or with delivery=link comes back in the result (shown once, valid for 24 hours) for you to pass on, which works without an email sender; that is for a person only and needs confirming with the dry run's token. An address granted roles in configuration without a user yet gets one (the first administrator's way in). You need every permission the user has; a disabled user, or one an identity provider signs in (unless recovery is allowed for them), gets none.")]
[HttpEndpoint("POST", "users/{user}/recover")]
[OperationExample("Email a recovery link", """{ "user": "ola@example.com" }""")]
[OperationExample("Get the link to pass on yourself", """{ "user": "ola@example.com", "delivery": "link" }""")]
[OperationReasons(NotFoundReason.User, ConflictReason.UserExists, ConflictReason.ConcurrentChange, UnavailableReason.EmailUnavailable, RateLimitedReason.TooManyEmails,
    RefusedReason.MissingPermission, RefusedReason.PersonRequired, RefusedReason.StepUpRequired, UsageReason.NotSupported)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RecoverUser : IOperation<UserRecoveryLink>, IValidatableOperation
{
    /// <summary>The user's id (their email), or an address granted roles in configuration.</summary>
    public required string User { get; init; }

    /// <summary>How the link reaches them: <c>email</c> (the default) or <c>link</c> (returned to you, shown once and valid for 24 hours).</summary>
    [System.ComponentModel.DataAnnotations.AllowedValues(LinkDelivery.Email, LinkDelivery.Link, null)]
    public string? Delivery { get; init; }

    public IEnumerable<ProblemError> Validate()
    {
        if (LinkDelivery.Check(Delivery) is { } delivery)
        {
            yield return delivery;
        }
    }
}

[Operation("users.delete", Effect = Effect.Destructive, Scope = Scopes.Admin, Permissions = [Access.Permissions.UsersManage], Destructive = true,
    Summary = "Delete a user: their grants, passkeys, password, identity provider links, tokens, connections and sessions go, and their events keep a pseudonymous id instead of theirs, without their name or email. It can't be undone (agents confirm it with their dry run's token; the CLI asks first). You need every permission the user has, and the last user who has signed in and holds roles.manage through stored roles can't be deleted when no configuration grant gives it to someone who isn't disabled. Roles granted in configuration stay there.")]
[HttpEndpoint("POST", "users/{user}/delete")]
[OperationExample("Delete a user", """{ "user": "ola@example.com" }""")]
[OperationReasons(NotFoundReason.User, RefusedReason.OwnUser, RefusedReason.ConfiguredInCode, RefusedReason.MissingPermission, RefusedReason.LastRoleManager, RefusedReason.StepUpRequired)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record DeleteUser : IOperation<UserDeleted>, IChangesAccess
{
    public required string User { get; init; }

    /// <inheritdoc/>
    string? IChangesAccess.AccessOf => User;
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
        return value is not null && IsAddress(value) ? value.ToLowerInvariant() : null;
    }

    /// <summary>
    /// Whether a text is exactly one plain address (<c>name@example.com</c>): one <c>@</c>, no surrounding space,
    /// display name or list, a dotted domain, and only characters a mail parser reads as an <c>addr-spec</c>. Letters
    /// outside ASCII are allowed.
    /// </summary>
    public static bool IsAddress(string? email)
    {
        if (email is not { Length: > 2 and <= 254 }
            || email.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '\u2028' or '\u2029'))
        {
            return false;
        }
        var at = email.IndexOf('@', StringComparison.Ordinal);
        if (at <= 0 || at != email.LastIndexOf('@') || at == email.Length - 1)
        {
            return false;
        }
        var local = email[..at];
        var domain = email[(at + 1)..];
        if (local[0] == '.' || local[^1] == '.' || local.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }
        foreach (var c in local)
        {
            if (c == '.')
            {
                continue;
            }
            if (c <= '\u007f')
            {
                if (!(char.IsAsciiLetterOrDigit(c) || "!#$%&'*+-/=?^_`{|}~".Contains(c)))
                {
                    return false;
                }
            }
            else if (!IsLetterOrDigitOrMark(c))
            {
                return false;
            }
        }
        var labels = domain.Split('.');
        if (labels.Length < 2)
        {
            return false;
        }
        foreach (var label in labels)
        {
            if (label.Length == 0 || label[0] == '-' || label[^1] == '-')
            {
                return false;
            }
            foreach (var c in label)
            {
                if (c <= '\u007f')
                {
                    if (!(char.IsAsciiLetterOrDigit(c) || c == '-'))
                    {
                        return false;
                    }
                }
                else if (!IsLetterOrDigitOrMark(c))
                {
                    return false;
                }
            }
        }
        return true;
    }

    private static bool IsLetterOrDigitOrMark(char c) =>
        char.IsLetterOrDigit(c) || CharUnicodeInfo.GetUnicodeCategory(c) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark;
}

internal static class UserViews
{
    public static async ValueTask<UserView> LoadAsync(IIdentityStore store, AccessOptions access, UserOptions users, UserRow user, CancellationToken ct)
    {
        var stored = Effective(access, await store.GetGrantsAsync(user.Id, ct).ConfigureAwait(false));
        var methods = await store.GetSignInMethodsAsync(user.Id, ct).ConfigureAwait(false);
        var roles = access.GrantsOf(user.Id).Distinct().Select(g => new UserRoleView(g.Role, "configuration") { Limits = g.Limits.IsEmpty ? null : g.Limits })
            .Concat(stored.Select(g => new UserRoleView(g.Role, g.Source)
            {
                SourceName = g.Source.StartsWith(UserAccounts.ProviderSource(""), StringComparison.Ordinal) ? users.ProviderLabel(g.Source[UserAccounts.ProviderSource("").Length..]) : null,
                Limits = g.Limits.IsEmpty ? null : g.Limits,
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

    /// <summary>The grants a user was assigned by hand that apply here: the ones an assignment replaces (and must be grantable to change).</summary>
    public static async ValueTask<List<GrantedRole>> AssignedAsync(IIdentityStore store, AccessOptions access, string userId, CancellationToken ct) =>
        [.. Effective(access, await store.GetGrantsAsync(userId, ct).ConfigureAwait(false)).Where(g => g.Source == UserAccounts.AssignedSource).Select(g => new GrantedRole(g.Role, g.Limits))];

    /// <summary>
    /// Refuses a grant limited to a site or a page that was removed meanwhile, right before the grants are stored: a schema plan that
    /// removes a site takes the token lock before it deletes the grants limited to it (docs/adr/0022-event-consumers-read-in-transaction-order.md),
    /// so either it deletes these too, or it has committed and the site is gone from the applied model here.
    /// </summary>
    public static async ValueTask HoldLimitsAsync(OperationContext ctx, IReadOnlyList<GrantedRole> grants, CancellationToken ct)
    {
        if (grants.All(g => g.Limits.Site is null && g.Limits.Subtree is null))
        {
            return;
        }
        await ctx.Session.Operations.LockTokensAsync(ct).ConfigureAwait(false);
        foreach (var grant in grants)
        {
            if (grant.Limits.Site is { } site && !await Tokens.TokenSites.DeclaredAsync(ctx, site, ct).ConfigureAwait(false))
            {
                throw Fail.Usage(UsageReason.BadInput, $"The grant of '{grant.Role}' names the site '{site}', which was removed.", "List the sites with sites.list.");
            }
            if (grant.Limits.Subtree is { } page && await ctx.Content.GetEntryAsync(page, ct).ConfigureAwait(false) is null)
            {
                throw Fail.Usage(UsageReason.BadInput, $"The grant of '{grant.Role}' names the page '{page}', which was removed.", "Name a page that exists.");
            }
        }
    }

    /// <summary>
    /// The grants an input gives: its roles everywhere and its limited grants, each limit checked against the model (a served
    /// site, content types and locales it has, a page of the site for a subtree, as the shared draft has it).
    /// </summary>
    public static async ValueTask<List<GrantedRole>> GrantsAsync(OperationContext ctx, AccessOptions access, IReadOnlyList<string>? roles, IReadOnlyList<GrantInput>? grants,
        CancellationToken ct)
    {
        var result = (roles ?? []).Select(r => new GrantedRole(r, GrantLimits.None)).ToList();
        var i = 0;
        foreach (var input in grants ?? [])
        {
            var grant = input.ToGranted();
            var limits = grant.Limits;
            var pointer = $"/grants/{i++}";
            ProblemException Bad(string field, string message) =>
                Fail.Usage(UsageReason.BadInput, $"The grant of '{grant.Role}' {message}.", "Name what the model and the served sites have (aronia schema, aronia sites).",
                    [new ProblemError($"{pointer}/{field}", "badInput", message)]);
            // An empty site would be stored as none: the role everywhere.
            if (input.Site is { Length: 0 })
            {
                throw Bad("site", "names an empty site; leave site out to grant the role in every site");
            }
            if (limits.Site is { } site && ctx.Registry.FindServedSite(site) is null)
            {
                throw Bad("site", $"names the site '{site}', which this host doesn't serve");
            }
            if (limits.Types is { Count: 0 })
            {
                throw Bad("types", "limits its types to none");
            }
            if (limits.Types?.FirstOrDefault(t => ctx.Schema.FindType(t) is not { CanBeEntry: true }) is { } unknownType)
            {
                throw Bad("types", $"names the type '{unknownType}', which isn't a content type of the model");
            }
            var locales = limits.Site is { } s ? ctx.Registry.FindServedSite(s)!.Locales : [.. ctx.Registry.ServedSites.SelectMany(x => x.Locales).Distinct(StringComparer.Ordinal)];
            if (limits.Locales is { } named && (named.Count == 0 || named.Any(l => !locales.Contains(l, StringComparer.Ordinal))))
            {
                throw Bad("locales", named.Count == 0 ? "limits its locales to none" : $"names the locale '{named.First(l => !locales.Contains(l, StringComparer.Ordinal))}', which {(limits.Site is null ? "no served site has" : $"the site '{limits.Site}' doesn't have")}");
            }
            if (limits.Subtree is { } page)
            {
                var row = await ctx.Content.GetEntryAsync(page, ct).ConfigureAwait(false);
                if (row is null || row.CreatedIn is not null || row.Lifecycle != "active" || ctx.Schema.FindType(row.Type) is not { IsPage: true } || (limits.Site is { } inSite && row.SiteId != inSite))
                {
                    throw Bad("subtree", $"names '{page}', which isn't a page{(limits.Site is null ? "" : $" of the site '{limits.Site}'")} outside changesets");
                }
            }
            result.Add(grant);
        }
        return [.. result.Distinct()];
    }
    public static async ValueTask<UserRow> GetAsync(OperationContext ctx, string id, bool lockIt, CancellationToken ct)
    {
        var user = lockIt ? await ctx.Session.Identity.LockUserAsync(id, ct).ConfigureAwait(false) : await ctx.Session.Identity.GetUserAsync(id, ct).ConfigureAwait(false);
        return user ?? throw Fail.NotFound(NotFoundReason.User, $"There is no user '{id}'.", "List the users with users.list.");
    }

    /// <summary>
    /// Grants an actor may give or take away (docs/spec/09-security.md#grant-limits-m21): the role exists, and each permission
    /// it gives (a limited grant only its content permissions) comes from a grant of the actor's own whose limits are no
    /// narrower than this grant's, so <c>roles.manage</c> can't make an administrator, and a person limited to a subtree
    /// can't give a grant outside it.
    /// </summary>
    public static async ValueTask CheckGrantableAsync(OperationContext ctx, AccessOptions access, IEnumerable<GrantedRole> grants, CancellationToken ct)
    {
        foreach (var grant in grants)
        {
            if (!access.HasRole(grant.Role))
            {
                throw Fail.Usage(UsageReason.BadInput, $"There is no role '{grant.Role}'.", $"Roles: {string.Join(", ", access.AllRoles.Select(r => r.Name))} (aronia roles).",
                    [new ProblemError("/roles", "badInput", $"unknown role '{grant.Role}'")]);
            }
            if (await BeyondAsync(ctx, access, grant, ct).ConfigureAwait(false) is { } beyond)
            {
                throw Fail.Refused(RefusedReason.MissingPermission,
                    $"The role '{grant.Role}'{(grant.Limits.IsEmpty ? "" : " with these limits")} grants '{beyond}', which {ctx.Actor.Name ?? ctx.Actor.Id} doesn't have{(grant.Limits.IsEmpty ? "" : " with limits no narrower")}{(ctx.Actor.TokenId is null ? "" : " with this token")}.",
                    "Grant roles within your own permissions and limits, or ask an administrator.");
            }
        }
    }

    /// <summary>The first permission a grant gives that no grant of the actor gives with limits no narrower; null when the actor covers it.</summary>
    private static async ValueTask<string?> BeyondAsync(OperationContext ctx, AccessOptions access, GrantedRole grant, CancellationToken ct)
    {
        var permissions = AccessRules.GrantedSomewhere([grant], access.AllRoles).Where(p => !Access.Permissions.NoRights.Contains(p)).ToList();
        if (ctx.Actor.Grants is not { } mine)
        {
            return permissions.FirstOrDefault(p => !ctx.Actor.HasPermission(p));
        }
        IReadOnlyList<Guid> chain = grant.Limits.Subtree is { } page && mine.Any(a => a.Limits.Subtree is not null)
            ? await Entries.EntryLimits.ChainAsync(ctx, page, null, ct).ConfigureAwait(false)
            : [];
        return permissions.FirstOrDefault(p => p != AccessRules.FieldPermissions && !mine.Any(a => a.Allows(p) && a.Limits.Contains(grant.Limits, chain)))
            ?? (permissions.Contains(AccessRules.FieldPermissions) && !mine.Any(a => (a.Permissions.Contains(AccessRules.FieldPermissions) || a.Permissions.Contains(Access.Permissions.All)) && a.Limits.Contains(grant.Limits, chain))
                ? AccessRules.FieldPermissions : null);
    }

    /// <summary>
    /// An actor may act on another user's access (disable, enable, delete) only when they hold every permission that user
    /// holds (from configuration and storage; a disabled user's too), the rule <see cref="CheckGrantable"/> applies to
    /// roles: so <c>users.manage</c> alone can't disable, re-enable or delete an administrator.
    /// </summary>
    /// <summary>Every role a user id holds (configuration's and stored), sorted and joined: for a confirm token to pin.</summary>
    public static async ValueTask<string> HeldRolesAsync(IIdentityStore store, AccessOptions access, string userId, CancellationToken ct) =>
        string.Join(",", access.GrantsOf(userId).Select(g => g.Role + Limited(g.Limits))
            .Concat((await store.GetGrantsAsync(userId, ct).ConfigureAwait(false)).Select(g => g.Source + ":" + g.Role + Limited(g.Limits)))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));

    private static string Limited(GrantLimits limits) => limits.IsEmpty ? "" : "[" + limits.Key + "]";

    public static async ValueTask CheckManageableAsync(OperationContext ctx, AccessOptions access, UserRow user, string action, CancellationToken ct)
    {
        var stored = await ctx.Session.Identity.GetGrantsAsync(user.Id, ct).ConfigureAwait(false);
        var grants = access.GrantsOf(user.Id).Concat(stored.Select(g => new GrantedRole(g.Role, g.Limits))).Distinct().ToList();
        string? beyond = null;
        foreach (var grant in grants)
        {
            if ((beyond = await BeyondAsync(ctx, access, grant, ct).ConfigureAwait(false)) is not null)
            {
                break;
            }
        }
        if (beyond is not null)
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
    /// invited user doesn't count: sending their link again needs someone who manages roles; nor does a role from an identity provider
    /// that doesn't count now, or that no sign-in can confirm any more, docs/spec/09-security.md#mapped-roles-and-connections). A change that leaves this
    /// user counting as they did, or a user who didn't count, passes; otherwise someone else must count, else
    /// <c>refused</c>/<c>lastRoleManager</c>. On a development host the local developer, who holds everything, can always
    /// act. The others are counted under the role managers' lock (after the user's row lock, ADR 0022), so two managers
    /// taking it from each other at once serialize: the second sees the first's change and is refused. Disabling a
    /// configured holder takes that lock too, so a change counting them sees it.
    /// </summary>
    public static async ValueTask GuardRoleManagersAsync(OperationContext ctx, AccessOptions access, UserRow user, RoleManagerChange change,
        IReadOnlyCollection<GrantedRole>? assignedAfter, CancellationToken ct)
    {
        if (user.DisabledAt is not null || access.LocalDeveloperAllowed)
        {
            return;
        }
        var store = ctx.Session.Identity;
        // A limited grant never gives roles.manage (docs/spec/09-security.md#grant-limits-m21).
        var configured = ManagesRoles(AccessRules.GrantedSomewhere(access.GrantsOf(user.Id), access.AllRoles));
        var signedIn = UserStates.Of(user) == UserStates.Active;
        var stored = Effective(access, await store.GetGrantsAsync(user.Id, ct).ConfigureAwait(false));
        // New roles take nothing from a mapped role that doesn't last, and leave nothing in it either. A disable or a deletion would
        // keep a sign-in from bringing it back, so it is guarded.
        var counting = stored.Where(g => AccessGrants.Lasts(access, g, ctx.Now)).ToList();
        var countsBefore = configured || (signedIn && ManagesRoles(AccessRules.GrantedSomewhere(
            [.. (change == RoleManagerChange.SetRoles ? counting : stored).Select(g => new GrantedRole(g.Role, g.Limits))], access.AllRoles)));
        var countsAfter = change switch
        {
            RoleManagerChange.SetRoles => configured || (signedIn && ManagesRoles(AccessRules.GrantedSomewhere(
                [.. counting.Where(g => g.Source != UserAccounts.AssignedSource).Select(g => new GrantedRole(g.Role, g.Limits)).Concat(assignedAfter ?? [])], access.AllRoles))),
            RoleManagerChange.Delete => configured,
            _ => false,
        };
        if (!countsBefore || countsAfter)
        {
            return;
        }
        await store.LockRoleManagersAsync(ct).ConfigureAwait(false);
        foreach (var (id, _) in access.GrantedUsers)
        {
            if (id != user.Id && ManagesRoles(AccessRules.GrantedSomewhere(access.GrantsOf(id), access.AllRoles)) &&
                await store.GetUserAsync(id, ct).ConfigureAwait(false) is null or { DisabledAt: null })
            {
                return;
            }
        }
        var managing = access.AllRoles.Where(r => ManagesRoles(AccessRules.Granted([r.Name], access.AllRoles))).Select(r => r.Name).ToList();
        var holders = await store.GetStoredHoldersAsync(managing, localDeveloperGrants: false, ct).ConfigureAwait(false);
        if (!holders.Any(g => g.UserId != user.Id && AccessGrants.Lasts(access, g, ctx.Now)))
        {
            var action = change switch { RoleManagerChange.Disable => "disable them", RoleManagerChange.Delete => "delete them", _ => "take it from them" };
            throw Fail.Refused(RefusedReason.LastRoleManager,
                $"{user.Id} is the last who can give roles: nobody else who has signed in holds roles.manage through stored roles, and no configuration grant gives it " +
                $"to someone who isn't disabled. If you {action}, nobody is left to give roles back.",
                "Give a person who has signed in a role that grants roles.manage first, or grant one in configuration (Aronia:Access:Grants).");
        }
    }

    public static void EmitRolesChanged(OperationContext ctx, string user, string source, IReadOnlyCollection<string> before, IReadOnlyCollection<string> after) =>
        EmitRolesChanged(ctx, user, source, [.. before.Select(r => new GrantedRole(r, GrantLimits.None))], [.. after.Select(r => new GrantedRole(r, GrantLimits.None))]);

    /// <summary>
    /// <c>user.rolesChanged</c> when the grants changed: the roles before and after by name, and, when a grant is limited, every
    /// grant after with its limits (a change of limits alone is a change).
    /// </summary>
    public static void EmitRolesChanged(OperationContext ctx, string user, string source, IReadOnlyCollection<GrantedRole> before, IReadOnlyCollection<GrantedRole> after)
    {
        if (before.ToHashSet().SetEquals(after))
        {
            return;
        }
        var beforeRoles = before.Select(g => g.Role).Distinct(StringComparer.Ordinal).ToList();
        var afterRoles = after.Select(g => g.Role).Distinct(StringComparer.Ordinal).ToList();
        var added = afterRoles.Except(beforeRoles, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var removed = beforeRoles.Except(afterRoles, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        ctx.Emit(EventTypes.UserRolesChanged, null, new UserRolesChangedPayload(user, source, [.. afterRoles.Order(StringComparer.Ordinal)], added, removed)
        {
            Grants = after.Concat(before).Any(g => !g.Limits.IsEmpty)
                ? [.. after.OrderBy(g => g.Role, StringComparer.Ordinal).ThenBy(g => g.Limits.Key, StringComparer.Ordinal).Select(g => new UserRoleView(g.Role, source) { Limits = g.Limits.IsEmpty ? null : g.Limits })]
                : null,
        }, AroniaJson.Context.UserRolesChangedPayload);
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
        var handed = op.Delivery == LinkDelivery.Link;
        if (handed)
        {
            accounts.EnsureHandedLink(ctx, "An invitation link");
        }
        else
        {
            await accounts.EnsureEmailAsync(ctx.Session, ct).ConfigureAwait(false);
        }
        var grants = await UserViews.GrantsAsync(ctx, access, op.Roles, op.Grants, ct).ConfigureAwait(false);
        var roles = grants.Select(g => g.Role).Distinct(StringComparer.Ordinal).ToList();
        await UserViews.CheckGrantableAsync(ctx, access, grants, ct).ConfigureAwait(false);
        var store = ctx.Session.Identity;
        var user = await store.LockUserAsync(email, ct).ConfigureAwait(false);
        // What a confirm token pins: the address's state and the roles it holds now (a handed link signs in with them).
        ctx.Observe("user:" + email, $"invite;{(user is null ? "none" : UserStates.Of(user))};{await UserViews.HeldRolesAsync(store, access, email, ct).ConfigureAwait(false)}");
        if (handed && user is null)
        {
            // A link handed back signs in as whoever the address is: configuration may already grant it roles (the first
            // administrator's address), which an email would have kept with its owner. Only someone who holds all of them
            // takes such a link.
            await UserViews.CheckManageableAsync(ctx, access, new UserRow(email, email, null, ctx.Now, null), "take an invitation link for them", ct).ConfigureAwait(false);
        }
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
        await StepUps.RequireForAccessAsync(ctx, "Inviting someone", ct).ConfigureAwait(false);
        if (handed && !ctx.Actor.IsAronia)
        {
            ctx.RequireConfirmation(NeedsConfirmationReason.ConfirmTokenRequired, "Handing back an invitation link needs confirming",
                $"This makes a sign-in link for {email}, shown once and valid for {Hours(accounts.Options.HandedLinkLifetime)}: whoever opens it first registers a passkey as {email}. No email goes out; pass it on yourself, over a channel you trust.");
        }
        await accounts.ThrottleInvitationAsync(store, email, ctx.Now, ct).ConfigureAwait(false);
        var name = op.Name?.Trim() is { Length: > 0 } n ? n : null;
        if (user is null)
        {
            user = new UserRow(email, email, name, ctx.Now, null) { InvitedAt = ctx.Now, InvitedBy = ctx.Actor.ToRef(), Language = op.Language };
            if (!await store.InsertUserAsync(user, ct).ConfigureAwait(false))
            {
                // Someone else made the user meanwhile (with roles this check didn't see): nothing is decided on a stale view.
                throw Fail.Conflict(ConflictReason.ConcurrentChange, $"'{email}' became a user while this invitation was made.", "Try again: it sees the user as they are now.");
            }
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
        if (op.Roles is not null || op.Grants is not null)
        {
            var before = await UserViews.AssignedAsync(store, access, email, ct).ConfigureAwait(false);
            await UserViews.CheckGrantableAsync(ctx, access, before.Except(grants), ct).ConfigureAwait(false);
            await UserViews.HoldLimitsAsync(ctx, grants, ct).ConfigureAwait(false);
            await store.SetGrantsAsync(email, UserAccounts.AssignedSource, grants, ctx.Now, ct, ctx.Actor.ToRef(),
                await LocalDeveloperCredentials.ActsAsAsync(ctx, ct).ConfigureAwait(false)).ConfigureAwait(false);
            UserViews.EmitRolesChanged(ctx, email, UserAccounts.AssignedSource, before, grants);
        }
        var (expires, link) = await accounts.SendInvitationAsync(ctx, user, handed, ct).ConfigureAwait(false);
        ctx.Emit(EventTypes.UserInvited, null, new UserInvitedPayload(email, email, roles, expires) { Delivery = handed ? LinkDelivery.Link : null },
            AroniaJson.Context.UserInvitedPayload);
        return new UserInvited(await UserViews.LoadAsync(store, access, users, user, ct).ConfigureAwait(false), handed ? null : email, expires) { Link = link };
    }

    internal static string Hours(TimeSpan lifetime) => lifetime.TotalHours == 1 ? "1 hour" : lifetime.TotalHours % 1 == 0 ? $"{lifetime.TotalHours:0} hours" : $"{lifetime.TotalMinutes:0} minutes";
}

/// <summary>
/// <c>users.recover</c> (docs/spec/09-security.md#identity): a recovery link an administrator makes for a user who
/// can't sign in, by email or handed back. It acts on the user's access, so the actor needs every permission they hold.
/// </summary>
internal sealed class RecoverUserHandler(AccessOptions access, UserOptions users, UserAccounts accounts) : IOperationHandler<RecoverUser, UserRecoveryLink>
{
    public async ValueTask<UserRecoveryLink> Handle(RecoverUser op, OperationContext ctx, CancellationToken ct)
    {
        var handed = op.Delivery == LinkDelivery.Link;
        if (handed)
        {
            accounts.EnsureHandedLink(ctx, "A recovery link");
        }
        else
        {
            await accounts.EnsureEmailAsync(ctx.Session, ct).ConfigureAwait(false);
            if (!users.BuiltInUsers)
            {
                throw Fail.Usage(UsageReason.NotSupported, "Built-in users are off (Aronia:Identity:BuiltInUsers): people recover their sign-in at the identity provider.", "Ask them to recover it there.");
            }
        }
        var store = ctx.Session.Identity;
        var id = UserEmails.Normalize(op.User) ?? op.User;
        var user = await store.LockUserAsync(id, ct).ConfigureAwait(false);
        ctx.Observe("user:" + id, $"recover;{(user is null ? "none" : UserStates.Of(user))};{await UserViews.HeldRolesAsync(store, access, id, ct).ConfigureAwait(false)}");
        if (user is null)
        {
            // An address granted roles in configuration has no user until it first signs in: this is how it gets one (the
            // recovery job does the same for the address's own request).
            if (UserEmails.Normalize(op.User) is null || access.RolesOf(id).Count == 0)
            {
                throw Fail.NotFound(NotFoundReason.User, $"There is no user '{op.User}'.", "List them with users.list; invite someone new with users.invite.");
            }
            user = new UserRow(id, id, null, ctx.Now, null) { InvitedAt = ctx.Now };
            await UserViews.CheckManageableAsync(ctx, access, user, "make a recovery link for them", ct).ConfigureAwait(false);
            if (!await store.InsertUserAsync(user, ct).ConfigureAwait(false))
            {
                throw Fail.Conflict(ConflictReason.ConcurrentChange, $"'{id}' became a user while this link was made.", "Try again: it sees the user as they are now.");
            }
        }
        else
        {
            if (user.DisabledAt is not null)
            {
                throw Fail.Conflict(ConflictReason.UserExists, $"'{user.Id}' is a disabled user.", "Enable them with users.enable first.");
            }
            await UserViews.CheckManageableAsync(ctx, access, user, "make a recovery link for them", ct).ConfigureAwait(false);
        }
        if (user.Email is null)
        {
            throw Fail.Usage(UsageReason.NotSupported, $"'{user.Id}' has no email address: an identity provider signs them in.", "They recover their sign-in at the identity provider.");
        }
        if (!await accounts.MayRecoverAsync(ctx, user.Id, ct).ConfigureAwait(false))
        {
            throw Fail.Usage(UsageReason.NotSupported, $"An identity provider signs '{user.Id}' in, so they recover their sign-in there.",
                "Aronia:Identity:Recovery:AllowLinkedUsers lets them recover a passkey here too.");
        }
        await StepUps.RequireForAccessAsync(ctx, "Making a recovery link", ct).ConfigureAwait(false);
        if (handed && !ctx.Actor.IsAronia)
        {
            ctx.RequireConfirmation(NeedsConfirmationReason.ConfirmTokenRequired, "Handing back a recovery link needs confirming",
                $"This makes a recovery link for {user.Id}, shown once and valid for {InviteUserHandler.Hours(users.HandedLinkLifetime)}: whoever opens it first registers a passkey as {user.Id}, and their other passkeys, password, tokens and sessions are removed then. No email goes out; pass it on yourself, over a channel you trust.");
        }
        if (await store.HitThrottleAsync("recover-admin:" + user.Id, ctx.Now, TimeSpan.FromHours(1), ct).ConfigureAwait(false) > users.InvitationsPerAddress)
        {
            throw Fail.RateLimited(RateLimitedReason.TooManyEmails, $"Recovery links were made for '{user.Id}' {users.InvitationsPerAddress} times in the last hour.", "Wait an hour.");
        }
        var (expires, link) = await accounts.SendRecoveryAsync(ctx, user, handed, ct).ConfigureAwait(false);
        ctx.Emit(EventTypes.UserRecoveryLinkMade, null, new UserRecoveryLinkPayload(user.Id, handed ? LinkDelivery.Link : LinkDelivery.Email, expires),
            AroniaJson.Context.UserRecoveryLinkPayload);
        return new UserRecoveryLink(await UserViews.LoadAsync(store, access, users, user, ct).ConfigureAwait(false), handed ? null : user.Email, expires) { Link = link };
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
        var roles = await UserViews.GrantsAsync(ctx, access, op.Roles, op.Grants, ct).ConfigureAwait(false);
        var store = ctx.Session.Identity;
        // Outside development a role the local developer assigned doesn't count as held: assigning it again grants it.
        var before = await UserViews.AssignedAsync(store, access, user.Id, ct).ConfigureAwait(false);
        ctx.Observe("user:" + user.Id + ":assigned", string.Join(",", before.Select(g => g.Role + "[" + g.Limits.Key + "]").Order(StringComparer.Ordinal)));
        // Every grant that changes hands, either way, must be within the actor's own permissions and limits.
        await UserViews.CheckGrantableAsync(ctx, access, roles.Except(before).Concat(before.Except(roles)), ct).ConfigureAwait(false);
        if (user.Id == ctx.Actor.Id)
        {
            // Your own last role that manages roles can't go: nobody might be left to give it back (an administrator granted
            // in configuration is the way back, which is why only roles held otherwise count).
            var others = (await store.GetGrantsAsync(user.Id, ct).ConfigureAwait(false)).Where(g => g.Source != UserAccounts.AssignedSource && AccessGrants.Lasts(access, g, ctx.Now))
                .Select(g => new GrantedRole(g.Role, g.Limits)).Concat(access.GrantsOf(user.Id)).ToList();
            var held = AccessRules.GrantedSomewhere([.. others.Concat(before)], access.AllRoles);
            var after = AccessRules.GrantedSomewhere([.. others.Concat(roles)], access.AllRoles);
            if (UserViews.ManagesRoles(held) && !UserViews.ManagesRoles(after))
            {
                throw Fail.Refused(RefusedReason.OwnUser, "You can't take roles.manage away from yourself: nobody might be left to give it back.",
                    "Keep a role that grants roles.manage, or ask another administrator to change your roles.");
            }
        }
        await UserViews.GuardRoleManagersAsync(ctx, access, user, RoleManagerChange.SetRoles, roles, ct).ConfigureAwait(false);
        await StepUps.RequireForAccessAsync(ctx, "Changing someone's roles", ct).ConfigureAwait(false);
        await UserViews.HoldLimitsAsync(ctx, roles, ct).ConfigureAwait(false);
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
        // Enabling them again brings no old link back.
        await UserAccounts.EndLinksAsync(store, user.Id, ct).ConfigureAwait(false);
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
        await StepUps.RequireForAccessAsync(ctx, "Enabling a user", ct).ConfigureAwait(false);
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
        await store.DeletePendingEmailsAsync(user.Id, UserAccounts.InvitationEmailKinds, ct).ConfigureAwait(false);
        return await UserViews.LoadAsync(store, access, users, user, ct).ConfigureAwait(false);
    }
}

internal sealed class DeleteUserHandler(AccessOptions access, TokenAuthenticator authenticator, IEnumerable<IUserRecords> records) : IOperationHandler<DeleteUser, UserDeleted>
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
        var user = await UserViews.GetAsync(ctx, op.User, lockIt: true, ct).ConfigureAwait(false);
        await UserViews.CheckManageableAsync(ctx, access, user, "delete them", ct).ConfigureAwait(false);
        // The users they invited name them (invited_by), which the deletion rewrites: their rows are locked before the role
        // managers' lock, so nothing holding that lock waits for a user's row (ADR 0022).
        await ctx.Session.Identity.LockInviteesAsync(user.Id, ct).ConfigureAwait(false);
        await UserViews.GuardRoleManagersAsync(ctx, access, user, RoleManagerChange.Delete, null, ct).ConfigureAwait(false);
        var store = ctx.Session.Identity;
        var methods = await store.GetSignInMethodsAsync(user.Id, ct).ConfigureAwait(false);
        ctx.Observe("user:" + user.Id, $"{UserStates.Of(user)};{methods.Passkeys};{methods.Password};{string.Join(",", methods.Providers)}");
        await StepUps.RequireForAccessAsync(ctx, "Deleting a user", ct).ConfigureAwait(false);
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
        foreach (var kept in records)
        {
            ctx.OnCommitted(token => kept.DeleteUserAsync(user.Id, token));
        }
        return new UserDeleted(user.Id, true);
    }
}

internal sealed class ListRolesHandler(AccessOptions access) : IOperationHandler<ListRoles, RoleList>
{
    public ValueTask<RoleList> Handle(ListRoles op, OperationContext ctx, CancellationToken ct) => ValueTask.FromResult(new RoleList([..
        access.AllRoles.Select(r => new RoleView(r.Name, r.Permissions, access.Roles.ContainsKey(r.Name) ? "configuration" : "builtIn"))]));
}

/// <summary><c>user.invited</c>: who, to which address, with which assigned roles, and until when the link works (null: no link).</summary>
public sealed record UserInvitedPayload(string User, string Email, IReadOnlyList<string> Roles, DateTimeOffset? ExpiresAt)
{
    /// <summary><c>link</c> when the link was handed to the inviter instead of emailed; null for an email.</summary>
    public string? Delivery { get; init; }
}

/// <summary><c>user.recoveryLinkMade</c>: an administrator (or the host's command) made a recovery link, how it went (<c>email</c> or <c>link</c>) and until when it works.</summary>
public sealed record UserRecoveryLinkPayload(string User, string Delivery, DateTimeOffset ExpiresAt);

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
public sealed record UserRolesChangedPayload(string User, string Source, IReadOnlyList<string> Roles, IReadOnlyList<string> Added, IReadOnlyList<string> Removed)
{
    /// <summary>The source's grants after the change with their limits, when a grant before or after is limited (docs/spec/09-security.md#grant-limits-m21).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<UserRoleView>? Grants { get; init; }
}

/// <summary><c>user.preferencesChanged</c>: a person's preferences now (the language of the host's pages, the admin and emails; null for none).</summary>
public sealed record UserPreferencesChangedPayload(string User, string? Language);

/// <summary><c>user.disabled</c>: what was revoked with it.</summary>
public sealed record UserDisabledPayload(string User, int Tokens, int Connections, int Sessions);

/// <summary><c>authorization.created</c> and <c>authorization.revoked</c>: a connection.</summary>
public sealed record AuthorizationPayload(string Authorization, string User, string ClientId, string Client, IReadOnlyList<string> Scopes, string Audience)
{
    public static AuthorizationPayload From(AuthorizationRow row) => new(row.Id.ToString(), row.UserId, row.ClientId, row.ClientName, row.Scopes, row.Audience);
}
