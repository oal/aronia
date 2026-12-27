using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Aronia.Events;
using Aronia.Json;
using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.Operations.Users;

/// <summary>
/// The WebAuthn half of registering a passkey, which needs the request (its origin) and a WebAuthn library:
/// <c>Aronia.Identity</c> implements it on ASP.NET Core Identity's passkey handler. Without it (no <c>AddIdentity()</c>)
/// the passkey operations that register answer <c>usage</c>/<c>notSupported</c>. It reads users and passkeys through the operation's session.
/// </summary>
public interface IPasskeyCeremonies
{
    /// <summary>Creation options for a new passkey of <paramref name="user"/> (JSON, as the browser's <c>navigator.credentials.create</c> takes them) and the state to check the answer with.</summary>
    Task<(string OptionsJson, string State)> CreationOptionsAsync(IStorageSession session, UserRow user, CancellationToken cancellationToken);

    /// <summary>Checks the browser's answer to the creation options; throws <see cref="UserAccountException"/> when it isn't good.</summary>
    Task<PasskeyRow> AttestAsync(IStorageSession session, UserRow user, string credentialJson, string state, DateTimeOffset now, CancellationToken cancellationToken);
}

/// <summary>A passkey as the API shows it: never its key material. <c>id</c> is the credential id, base64url.</summary>
public sealed record PasskeyView(string Id, string? Name, DateTimeOffset CreatedAt, DateTimeOffset? LastUsedAt, bool BackedUp, IReadOnlyList<string> Transports)
{
    /// <summary>This session was started with it, so removing it signs you out here too; left out otherwise.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Current { get; init; }

    internal static PasskeyView From(PasskeyRow row, UserSessionRow? session = null) =>
        new(OperationExecutor.Base64Url(row.CredentialId), row.Name, row.CreatedAt, row.LastUsedAt, row.BackedUp, row.Transports)
        {
            Current = session?.StartedWith(row.CredentialId) == true,
        };
}

/// <summary>Your passkeys, and every way you sign in (what removing one would leave).</summary>
public sealed record PasskeyList(IReadOnlyList<PasskeyView> Items, UserSignInView SignIn)
{
    /// <summary>After removing the passkey this session was started with: the session has ended, sign in again. Left out otherwise.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SignedOut { get; init; }
}

/// <summary>The options a browser registers a new passkey with (<c>navigator.credentials.create({ publicKey })</c>).</summary>
public sealed record PasskeyCreationOptions(JsonObject Options);

/// <summary><c>user.passkeyAdded</c> and <c>user.passkeyRemoved</c>.</summary>
public sealed record UserPasskeyPayload(string User, string Passkey, string? Name);

[Operation("passkeys.list", Effect = Effect.Read, Scope = Scopes.ContentRead,
    Summary = "List your own passkeys (name, when added and last used, whether backed up), and how else you sign in (a password, identity providers).")]
[HttpEndpoint("GET", "passkeys")]
[OperationExample("Your passkeys", "{}")]
[OperationReasons(RefusedReason.MissingScope)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ListPasskeys : IOperation<PasskeyList>;

[Operation("passkeys.beginRegistration", Effect = Effect.Write, Scope = Scopes.ContentRead,
    Summary = "Start registering a passkey for yourself: the WebAuthn creation options for the browser. Only a person in a session on the host's pages (the account page), with a recent step-up (a passkey, or the identity provider's multi-factor sign-in); a first passkey otherwise comes from an invitation or recovery link.")]
[HttpEndpoint("POST", "passkeys/options")]
[OperationExample("Start adding a passkey", "{}")]
[OperationReasons(RefusedReason.PersonRequired, RefusedReason.StepUpRequired, UsageReason.NotSupported)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BeginPasskeyRegistration : IOperation<PasskeyCreationOptions>;

[Operation("passkeys.register", Effect = Effect.Write, Scope = Scopes.ContentRead,
    Summary = "Finish registering a passkey for yourself: the browser's answer to passkeys.beginRegistration's options (used once), checked by WebAuthn, with an optional name.")]
[HttpEndpoint("POST", "passkeys", SuccessStatus = 201)]
[OperationExample("Register the passkey the browser made", """{ "credential": "{\"id\":\"…\",\"type\":\"public-key\",\"response\":{}}", "name": "Work laptop" }""")]
[OperationReasons(RefusedReason.PersonRequired, RefusedReason.StepUpRequired, UsageReason.BadInput, UsageReason.NotSupported)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RegisterPasskey : IOperation<PasskeyView>, IValidatableOperation
{
    /// <summary>The browser's <c>PublicKeyCredential</c> as JSON (<c>credential.toJSON()</c>).</summary>
    public required string Credential { get; init; }

    /// <summary>What to call it (at most 100 characters).</summary>
    public string? Name { get; init; }

    public IEnumerable<ProblemError> Validate()
    {
        if (Credential.Length is 0 or > 65536)
        {
            yield return new ProblemError("/credential", "badInput", "'credential' must be the browser's credential as JSON (at most 64 KB)");
        }
        if (Name is { Length: > 100 })
        {
            yield return new ProblemError("/name", "badInput", "'name' must be at most 100 characters");
        }
    }
}

[Operation("passkeys.delete", Effect = Effect.Write, Scope = Scopes.ContentRead,
    Summary = "Remove one of your own passkeys, and sign out the sessions that were started, or last stepped up, with it. The session you are in stays, unless it was started with that passkey (signedOut is then true). Only a person in a session on the host's pages with a recent step-up. Removing your last way to sign in needs allowLastSignInMethod: you then sign in again only through a recovery link: by email where this host sends it, from an administrator, or with the host's recovery-link command.")]
[HttpEndpoint("POST", "passkeys/{passkey}/delete")]
[OperationExample("Remove a passkey", """{ "passkey": "q83vEjRWeJA" }""")]
[OperationReasons(NotFoundReason.Passkey, RefusedReason.PersonRequired, RefusedReason.StepUpRequired, RefusedReason.LastSignInMethod)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record DeletePasskey : IOperation<PasskeyList>
{
    /// <summary>The passkey's id (its credential id, base64url, as passkeys.list shows it).</summary>
    public required string Passkey { get; init; }

    /// <summary>Remove it even when it is your last way to sign in (you then need a recovery link: by email where this host sends it, from an administrator, or with the host's recovery-link command).</summary>
    public bool? AllowLastSignInMethod { get; init; }
}

/// <summary>The rules of a person's own passkeys (docs/spec/09-security.md#identity), for every surface.</summary>
internal static class PasskeyRules
{
    /// <summary>The settings page the step-up returns to (the admin's passkeys page).</summary>
    public const string AccountPath = "/admin/settings/passkeys";

    private const string CeremonyPrefix = "register:";

    /// <summary>
    /// A person in a live session on the host's pages (a session-bound token), with a step-up within the window, for
    /// adding a passkey as for removing one. A fresh sign-in alone never does (M9-A): a passkey is itself a step-up from
    /// then on, so registering one on the strength of a password, or of a provider sign-in that didn't meet its
    /// multi-factor rule, would turn a phished password or a hijacked provider session into a lasting second factor. A
    /// person's first passkey comes from an invitation or recovery link (they prove the mailbox; recovery is refused for
    /// provider-linked users unless allowed), or, for a provider-linked person, from a session stepped up by the
    /// provider's multi-factor rule (<c>StepUpAmr</c>/<c>StepUpAcr</c>).
    /// </summary>
    public static async ValueTask<(UserSessionRow Session, UserRow User)> RequireSessionAsync(OperationContext ctx, int passkeys, CancellationToken ct)
    {
        var actor = ctx.Actor;
        if (actor.Kind != ActorKind.User || actor.Agent || actor.SessionId is not { } sessionId)
        {
            throw Fail.Refused(RefusedReason.PersonRequired,
                "Only a person in a session on the host's pages can change their passkeys; a token with API scopes alone can't.",
                $"Open the account page in a browser ({AccountPath}).", null, new JsonObject { ["accountPath"] = AccountPath });
        }
        var user = await ctx.Session.Identity.GetUserAsync(actor.Id, ct).ConfigureAwait(false);
        if (user is null || user.DisabledAt is not null)
        {
            throw Fail.Unauthenticated(UnauthenticatedReason.TokenRevoked, "The session this token belongs to has ended.", "Sign in again on the host's pages.");
        }
        var session = await StepUps.RequireAsync(ctx, sessionId, AccountPath,
            window => $"Changing your passkeys needs a step-up within the last {window.TotalMinutes:0} minutes: confirm it's you with a passkey you have (or your identity provider's multi-factor sign-in). A password sign-in never steps up.",
            stepUp => passkeys == 0
                ? $"You have no passkey yet: get your first one through a recovery link: by email where this host sends it, from an administrator, or with the host's recovery-link command; or, if you sign in through an identity provider, confirm it's you with its multi-factor sign-in ({stepUp})."
                : $"Confirm it's you ({stepUp}), then try again.", ct).ConfigureAwait(false);
        return (session, user);
    }

    public static IPasskeyCeremonies Ceremonies(IPasskeyCeremonies? ceremonies) =>
        ceremonies ?? throw Fail.Usage(UsageReason.NotSupported, "This host has no passkey sign-in (Aronia.Identity isn't added).", "Add AddIdentity() with built-in users.");

    public static async ValueTask<PasskeyList> ListAsync(OperationContext ctx, UserOptions users, string userId, CancellationToken ct)
    {
        var store = ctx.Session.Identity;
        var passkeys = await store.GetPasskeysAsync(userId, ct).ConfigureAwait(false);
        var methods = await store.GetSignInMethodsAsync(userId, ct).ConfigureAwait(false);
        var session = ctx.Actor.SessionId is { } id ? await store.GetSessionAsync(id, ct).ConfigureAwait(false) : null;
        return new PasskeyList([.. passkeys.OrderBy(p => p.CreatedAt).Select(p => PasskeyView.From(p, session))], UserSignInView.From(methods, users));
    }

    public static string State(string state) => CeremonyPrefix + state;

    public static string? FromCeremony(string? ceremony) =>
        ceremony is not null && ceremony.StartsWith(CeremonyPrefix, StringComparison.Ordinal) ? ceremony[CeremonyPrefix.Length..] : null;
}

internal sealed class ListPasskeysHandler(UserOptions users) : IOperationHandler<ListPasskeys, PasskeyList>
{
    public ValueTask<PasskeyList> Handle(ListPasskeys op, OperationContext ctx, CancellationToken ct) => PasskeyRules.ListAsync(ctx, users, ctx.Actor.Id, ct);
}

internal sealed class BeginPasskeyRegistrationHandler(IPasskeyCeremonies? ceremonies = null) : IOperationHandler<BeginPasskeyRegistration, PasskeyCreationOptions>
{
    public async ValueTask<PasskeyCreationOptions> Handle(BeginPasskeyRegistration op, OperationContext ctx, CancellationToken ct)
    {
        var passkeys = PasskeyRules.Ceremonies(ceremonies);
        var methods = await ctx.Session.Identity.GetSignInMethodsAsync(ctx.Actor.Id, ct).ConfigureAwait(false);
        var (session, user) = await PasskeyRules.RequireSessionAsync(ctx, methods.Passkeys, ct).ConfigureAwait(false);
        var (options, state) = await passkeys.CreationOptionsAsync(ctx.Session, user, ct).ConfigureAwait(false);
        // Kept on the session (never in the browser) until the answer comes, and used once.
        await ctx.Session.Identity.SetSessionCeremonyAsync(session.Id, PasskeyRules.State(state), ct).ConfigureAwait(false);
        return new PasskeyCreationOptions(StoredJson.Parse(options) as JsonObject ?? []);
    }
}

internal sealed class RegisterPasskeyHandler(IPasskeyCeremonies? ceremonies = null) : IOperationHandler<RegisterPasskey, PasskeyView>
{
    public async ValueTask<PasskeyView> Handle(RegisterPasskey op, OperationContext ctx, CancellationToken ct)
    {
        var passkeys = PasskeyRules.Ceremonies(ceremonies);
        var store = ctx.Session.Identity;
        var methods = await store.GetSignInMethodsAsync(ctx.Actor.Id, ct).ConfigureAwait(false);
        var (session, user) = await PasskeyRules.RequireSessionAsync(ctx, methods.Passkeys, ct).ConfigureAwait(false);
        await store.LockUserAsync(user.Id, ct).ConfigureAwait(false);
        var state = PasskeyRules.FromCeremony(await store.TakeSessionCeremonyAsync(session.Id, ct).ConfigureAwait(false))
            ?? throw Fail.Usage(UsageReason.BadInput, "There is no passkey registration in progress in this session.", "Start again with passkeys.beginRegistration.");
        PasskeyRow passkey;
        try
        {
            passkey = await passkeys.AttestAsync(ctx.Session, user, op.Credential, state, ctx.Now, ct).ConfigureAwait(false);
        }
        catch (UserAccountException ex)
        {
            throw Fail.Usage(UsageReason.BadInput, ex.Message, "Start again with passkeys.beginRegistration.");
        }
        if (await store.FindPasskeyAsync(passkey.CredentialId, ct).ConfigureAwait(false) is not null)
        {
            throw Fail.Usage(UsageReason.BadInput, "That passkey is registered already.", "Make a new passkey on your device, or keep the one you have.");
        }
        var name = op.Name?.Trim() is { Length: > 0 } given ? given : passkey.Name;
        passkey = passkey with { Name = name };
        await store.InsertPasskeyAsync(passkey, ct).ConfigureAwait(false);
        var view = PasskeyView.From(passkey);
        ctx.Emit(EventTypes.UserPasskeyAdded, null, new UserPasskeyPayload(user.Id, view.Id, name), AroniaJson.Context.UserPasskeyPayload);
        return view;
    }
}

internal sealed class DeletePasskeyHandler(UserOptions users, Tokens.TokenAuthenticator authenticator) : IOperationHandler<DeletePasskey, PasskeyList>
{
    public async ValueTask<PasskeyList> Handle(DeletePasskey op, OperationContext ctx, CancellationToken ct)
    {
        var (session, user) = await PasskeyRules.RequireSessionAsync(ctx, passkeys: 1, ct).ConfigureAwait(false);
        var store = ctx.Session.Identity;
        await store.LockUserAsync(user.Id, ct).ConfigureAwait(false);
        byte[] id;
        try
        {
            id = Base64UrlDecode(op.Passkey);
        }
        catch (FormatException)
        {
            id = [];
        }
        if (id.Length == 0 || await store.FindPasskeyAsync(id, ct).ConfigureAwait(false) is not { } passkey || passkey.UserId != user.Id)
        {
            throw Fail.NotFound(NotFoundReason.Passkey, $"You have no passkey '{op.Passkey}'.", "List your passkeys with passkeys.list.");
        }
        var methods = await store.GetSignInMethodsAsync(user.Id, ct).ConfigureAwait(false);
        if (methods.Passkeys <= 1 && !methods.Password && methods.Providers.Count == 0 && op.AllowLastSignInMethod != true)
        {
            throw Fail.Refused(RefusedReason.LastSignInMethod,
                "This is your last way to sign in here: without it you can sign in again only through a recovery link: by email where this host sends it, from an administrator, or with the host's recovery-link command.",
                "Add another passkey first, or remove it anyway with allowLastSignInMethod: true and get a recovery link: by email where this host sends it, from an administrator, or with the host's recovery-link command.");
        }
        await store.DeletePasskeyAsync(user.Id, id, ct).ConfigureAwait(false);
        // What was signed in with it goes with it: whoever else has the passkey is out. This session too, if that is how it began.
        var signedOut = session.StartedWith(id);
        var hashes = await store.EndPasskeySessionsAsync(user.Id, id, signedOut ? null : session.Id, ctx.Now, ct).ConfigureAwait(false);
        ctx.OnCommitted(() =>
        {
            foreach (var hash in hashes)
            {
                authenticator.Forget(hash);
            }
        });
        ctx.Emit(EventTypes.UserPasskeyRemoved, null, new UserPasskeyPayload(user.Id, op.Passkey, passkey.Name), AroniaJson.Context.UserPasskeyPayload);
        return (await PasskeyRules.ListAsync(ctx, users, user.Id, ct).ConfigureAwait(false)) with { SignedOut = signedOut };
    }

    private static byte[] Base64UrlDecode(string text)
    {
        var padded = text.Replace('-', '+').Replace('_', '/');
        padded += (padded.Length % 4) switch { 2 => "==", 3 => "=", 0 => "", _ => throw new FormatException() };
        return Convert.FromBase64String(padded);
    }
}
