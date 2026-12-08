using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Aronia.Operations.Users;

namespace Aronia.Identity;

/// <summary>
/// The host's own pages' session (docs/spec/09-security.md#approvals, ADR 0025): <c>/auth/signin?return=</c> signs a
/// person in to the host itself (the admin, the approval page) and returns; <c>POST /auth/session/token</c> gives the
/// page a short-lived bearer token bound to the session for the Authoring API; <c>/auth/step-up?return=</c> asks the
/// person to prove it's them again (a passkey with user verification, the identity provider's multi-factor sign-in, or
/// the local developer in development), which approving needs within <c>Aronia:Approvals:StepUpWindow</c>.
/// </summary>
internal sealed partial class IdentityEndpoints
{
    internal const string StepUpItem = "aronia.stepup";
    internal const string ReturnItem = "aronia.return";

    private static void MapSessionPages(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/auth/signin", Guard(SessionSignInAsync)).ExcludeFromDescription();
        endpoints.MapPost("/auth/session/token", Guard(SessionTokenAsync)).ExcludeFromDescription().DisableAntiforgery();
        endpoints.MapPost("/auth/signout", Guard(SignOutAsync)).ExcludeFromDescription().DisableAntiforgery();
        endpoints.MapGet("/auth/step-up", Guard(StepUpPageAsync)).ExcludeFromDescription();
        endpoints.MapPost("/auth/step-up/passkey/options", Guard(StepUpPasskeyOptionsAsync)).ExcludeFromDescription().DisableAntiforgery();
        endpoints.MapPost("/auth/step-up/passkey", Guard(StepUpPasskeyAsync)).ExcludeFromDescription().DisableAntiforgery();
        endpoints.MapGet("/auth/step-up/provider/{provider}", Guard(StepUpProviderAsync)).ExcludeFromDescription();
        endpoints.MapPost("/auth/step-up/local", Guard(StepUpLocalAsync)).ExcludeFromDescription().DisableAntiforgery();
    }

    /// <summary>A path on this host to return to: absolute, not protocol-relative, no backslashes or control characters; else <c>/auth/done</c>.</summary>
    internal static string SafeReturn(HttpContext context, string? path) =>
        path is { Length: > 0 and < 2048 } p && p[0] == '/' && !p.StartsWith("//", StringComparison.Ordinal) && !p.Contains('\\', StringComparison.Ordinal) && !p.Any(char.IsControl)
            ? context.Request.PathBase + p
            : context.Request.PathBase + "/auth/done";

    private static async Task SessionSignInAsync(HttpContext context)
    {
        var back = SafeReturn(context, context.Request.Query["return"]);
        if (await IdentitySessions.GetAsync(context).ConfigureAwait(false) is not null)
        {
            Redirect(context, back);
            return;
        }
        if (await SignInUnavailableAsync(context).ConfigureAwait(false))
        {
            return;
        }
        var server = context.RequestServices.GetRequiredService<AuthorizationServer>();
        var (id, binding) = await server.BeginSessionSignInAsync(IssuerOf(context), back[context.Request.PathBase.Value!.Length..], context.RequestAborted).ConfigureAwait(false);
        await SignInForAsync(context, id, binding).ConfigureAwait(false);
    }

    /// <summary>
    /// A bearer token for the host's own pages, bound to the browser's session (ADR 0025). The page posts here (same
    /// origin, the session cookie); without a session it gets 401 and where to sign in.
    /// </summary>
    private static async Task SessionTokenAsync(HttpContext context)
    {
        if (!IsSameOrigin(context, IssuerOf(context)))
        {
            await JsonErrorAsync(context, 403, "Ask for a session token from this host's own pages.").ConfigureAwait(false);
            return;
        }
        if (await IdentitySessions.GetAsync(context).ConfigureAwait(false) is not { } session)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await WriteJsonAsync(context, new JsonObject
            {
                ["error"] = "no_session",
                ["error_description"] = "This browser isn't signed in here.",
                ["signIn"] = $"{context.Request.PathBase}/auth/signin",
            }, "no-store").ConfigureAwait(false);
            return;
        }
        try
        {
            var (token, expires) = await context.RequestServices.GetRequiredService<AuthorizationServer>().IssueSessionTokenAsync(session, context.RequestAborted).ConfigureAwait(false);
            var now = context.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow();
            var window = context.RequestServices.GetRequiredService<Aronia.Operations.Changesets.ApprovalOptions>().StepUpWindow;
            await WriteJsonAsync(context, new JsonObject
            {
                ["access_token"] = token,
                ["token_type"] = "Bearer",
                ["expires_in"] = (int)Math.Max(1, (expires - now).TotalSeconds),
                ["user"] = new JsonObject { ["id"] = session.User.Id, ["name"] = session.User.Name, ["email"] = session.User.Email },
                // What the page sends back to sign out (POST /auth/signout): the session's own value, never in a cookie.
                ["csrf"] = SessionCsrf(session),
                ["session"] = new JsonObject
                {
                    ["method"] = session.Session.Method,
                    ["authenticatedAt"] = session.Session.AuthenticatedAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                    ["steppedUpAt"] = session.Session.SteppedUpAt?.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                    ["stepUpUntil"] = (session.Session.SteppedUpAt + window)?.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                },
            }, "no-store").ConfigureAwait(false);
        }
        catch (OAuthException ex)
        {
            await OAuthErrorAsync(context, ex).ConfigureAwait(false);
        }
    }

    /// <summary>The host's pages' CSRF value for posts about the session itself (sign-out): derived from the session's stored hash.</summary>
    private static string SessionCsrf(SessionInfo session) =>
        Convert.ToBase64String(SHA256.HashData([.. session.Session.SecretHash, .. "aronia:session"u8])).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>
    /// Sign-out (<c>POST /auth/signout</c>, JSON <c>{ "csrf" }</c> or a form): same origin, the session's CSRF value from
    /// the session token response; the session ends, the session-bound tokens issued for it are revoked, and the cookie
    /// goes. 204; without a session there is nothing to end (204 too, the cookie cleared).
    /// </summary>
    private static async Task SignOutAsync(HttpContext context)
    {
        if (!IsSameOrigin(context, IssuerOf(context)))
        {
            await JsonErrorAsync(context, 403, "Sign out from this host's own pages.").ConfigureAwait(false);
            return;
        }
        var csrf = context.Request.HasFormContentType
            ? (await context.Request.ReadFormAsync(context.RequestAborted).ConfigureAwait(false))["csrf"].ToString()
            : (string?)(await ReadJsonAsync(context).ConfigureAwait(false))?["csrf"];
        if (await IdentitySessions.GetAsync(context).ConfigureAwait(false) is { } session)
        {
            if (!CsrfMatches(csrf, SessionCsrf(session)))
            {
                await JsonErrorAsync(context, 403, "The sign-out wasn't sent from this host's pages. Reload the page and try again.").ConfigureAwait(false);
                return;
            }
            await context.RequestServices.GetRequiredService<UserAccounts>().SignOutAsync(session.Session.Id, context.RequestAborted).ConfigureAwait(false);
        }
        IdentitySessions.End(context);
        context.Response.StatusCode = StatusCodes.Status204NoContent;
        context.Response.Headers.CacheControl = "no-store";
    }

    /// <summary>The step-up page's CSRF value: derived from the session (its secret's stored hash), so it is the session's own.</summary>
    private static string StepUpCsrf(SessionInfo session) =>
        Convert.ToBase64String(SHA256.HashData([.. session.Session.SecretHash, .. "aronia:step-up"u8])).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static async Task StepUpPageAsync(HttpContext context)
    {
        var back = SafeReturn(context, context.Request.Query["return"]);
        if (await IdentitySessions.GetAsync(context).ConfigureAwait(false) is not { } session)
        {
            var self = $"/auth/step-up?return={Uri.EscapeDataString(back[context.Request.PathBase.Value!.Length..])}";
            Redirect(context, $"{context.Request.PathBase}/auth/signin?return={Uri.EscapeDataString(self)}");
            return;
        }
        var services = context.RequestServices;
        var t = PageText.Of(context, session.User);
        var identity = services.GetRequiredService<IOptions<AroniaIdentityOptions>>().Value;
        var basePath = context.Request.PathBase;
        var csrf = StepUpCsrf(session);
        var hidden = $"<input type=\"hidden\" name=\"csrf\" value=\"{Encode(csrf)}\"><input type=\"hidden\" name=\"return\" value=\"{Encode(back[basePath.Value!.Length..])}\">";
        var html = new StringBuilder($"<h1>{Encode(t["StepUp.Title"])}</h1>");
        html.Append($"<p>{t.Html("StepUp.Lede", $"<strong>{Encode(session.User.Email ?? session.User.Id)}</strong>")}</p>");
        var offered = false;
        if (session.User.Id == Aronia.Operations.Actor.LocalDeveloperId && IsLocalDevelopment(context))
        {
            html.Append($"<form method=\"post\" action=\"{Encode($"{basePath}/auth/step-up/local")}\" data-local>{hidden}");
            html.Append($"<button class=\"primary\" type=\"submit\">{Encode(t["StepUp.Local"])}</button> <small>{Encode(t["Local.Note"])}</small></form>");
            offered = true;
        }
        var methods = await services.GetRequiredService<UserAccounts>().SignInMethodsAsync(session.User.Id, context.RequestAborted).ConfigureAwait(false);
        if (identity.BuiltInUsers && methods.Passkeys > 0)
        {
            html.Append($"<form id=\"passkey\" data-mode=\"get\" data-options=\"{Encode($"{basePath}/auth/step-up/passkey/options")}\" data-verify=\"{Encode($"{basePath}/auth/step-up/passkey")}\"{t.PasskeyMessages()}>{hidden}");
            html.Append($"<button{(offered ? "" : " class=\"primary\"")} type=\"submit\">{Encode(t["StepUp.Passkey"])}</button></form><p id=\"passkey-status\" role=\"status\"></p>");
            offered = true;
        }
        foreach (var provider in services.GetRequiredService<IdentityProviders>().All.Where(p => methods.Providers.Contains(p.Issuer)))
        {
            html.Append($"<p><a class=\"button\" data-provider=\"{Encode(provider.Name)}\" href=\"{Encode($"{basePath}/auth/step-up/provider/{provider.Name}?return={Uri.EscapeDataString(back[basePath.Value!.Length..])}")}\">{t.Html("StepUp.Provider", Encode(provider.DisplayName))}</a></p>");
            offered = true;
        }
        if (!offered)
        {
            html.Append($"<p class=\"warn\" role=\"alert\">{Encode(t["StepUp.NoWay"])}</p>");
        }
        await AuthPage.WriteAsync(context, t, t["StepUp.Title"], html.ToString(), 200, null, passkeys: identity.BuiltInUsers && methods.Passkeys > 0).ConfigureAwait(false);
    }

    /// <summary>A post from the step-up page: same origin, the browser's live session, the page's CSRF value.</summary>
    private static async Task<SessionInfo?> StepUpSessionAsync(HttpContext context, string? csrf, bool json)
    {
        var session = IsSameOrigin(context, IssuerOf(context)) ? await IdentitySessions.GetAsync(context).ConfigureAwait(false) : null;
        if (session is null || !CsrfMatches(csrf, StepUpCsrf(session)))
        {
            if (json)
            {
                await JsonErrorAsync(context, 403, PageText.Of(context, session?.User)["StepUp.Stale"]).ConfigureAwait(false);
            }
            else
            {
                await ConsentPage.ErrorAsync(context, "Page.Refused", "StepUp.Stale", 403).ConfigureAwait(false);
            }
            return null;
        }
        return session;
    }

    private static async Task StepUpPasskeyOptionsAsync(HttpContext context)
    {
        var body = await ReadJsonAsync(context).ConfigureAwait(false);
        if (await StepUpSessionAsync(context, (string?)body?["csrf"], json: true).ConfigureAwait(false) is not { } session)
        {
            return;
        }
        var (options, state) = await Passkeys.RequestOptionsAsync(context, session.User).ConfigureAwait(false);
        await context.RequestServices.GetRequiredService<UserAccounts>().SetSessionCeremonyAsync(session.Session.Id, state, context.RequestAborted).ConfigureAwait(false);
        await WriteJsonAsync(context, new JsonObject { ["options"] = JsonNode.Parse(options) }, "no-store").ConfigureAwait(false);
    }

    private static async Task StepUpPasskeyAsync(HttpContext context)
    {
        var body = await ReadJsonAsync(context).ConfigureAwait(false);
        if (await StepUpSessionAsync(context, (string?)body?["csrf"], json: true).ConfigureAwait(false) is not { } session)
        {
            return;
        }
        var accounts = context.RequestServices.GetRequiredService<UserAccounts>();
        // Used once: taken (and cleared) before the answer is checked.
        var ceremony = await accounts.TakeSessionCeremonyAsync(session.Session.Id, context.RequestAborted).ConfigureAwait(false);
        try
        {
            var assertion = await Passkeys.AssertAsync(context, (string?)body!["credential"] ?? "", ceremony).ConfigureAwait(false);
            if (!await accounts.PasskeySteppedUpAsync(session.Session.Id, assertion.UserId, assertion.CredentialId, assertion.SignCount, assertion.BackedUp, context.RequestAborted)
                .ConfigureAwait(false))
            {
                await JsonErrorAsync(context, 401, PageText.Of(context, session.User)["StepUp.SessionEnded"]).ConfigureAwait(false);
                return;
            }
            await WriteJsonAsync(context, new JsonObject { ["redirect"] = SafeReturn(context, (string?)body["return"]) }, "no-store").ConfigureAwait(false);
        }
        catch (UserAccountException ex)
        {
            await JsonErrorAsync(context, ex.Reason == "disabled" ? 403 : 400, PageText.Of(context, session.User).Of(ex)).ConfigureAwait(false);
        }
    }

    private static async Task StepUpLocalAsync(HttpContext context)
    {
        if (!context.Request.HasFormContentType)
        {
            await ConsentPage.ErrorAsync(context, "Page.Refused", "StepUp.SendForm", 400).ConfigureAwait(false);
            return;
        }
        var form = await context.Request.ReadFormAsync(context.RequestAborted).ConfigureAwait(false);
        if (await StepUpSessionAsync(context, form["csrf"], json: false).ConfigureAwait(false) is not { } session)
        {
            return;
        }
        if (session.User.Id != Aronia.Operations.Actor.LocalDeveloperId || !IsLocalDevelopment(context))
        {
            await ConsentPage.ErrorAsync(context, "Page.Refused", "StepUp.LocalOnly", 403).ConfigureAwait(false);
            return;
        }
        await context.RequestServices.GetRequiredService<UserAccounts>().SteppedUpAsync(session.Session.Id, "local", context.RequestAborted).ConfigureAwait(false);
        context.Response.StatusCode = StatusCodes.Status303SeeOther;
        context.Response.Headers.Location = SafeReturn(context, form["return"]);
        context.Response.Headers.CacheControl = "no-store";
    }

    /// <summary>
    /// A step-up through the identity provider the user is linked to: a fresh sign-in there (<c>prompt=login</c>,
    /// <c>max_age</c> of <see cref="UserAccounts.ProviderStepUpMaxAge"/>); the callback checks that the same person signed in just now, in a way the provider's step-up rule
    /// accepts (<c>amr</c>/<c>acr</c>).
    /// </summary>
    private static async Task StepUpProviderAsync(HttpContext context)
    {
        var back = SafeReturn(context, context.Request.Query["return"]);
        var provider = context.RequestServices.GetRequiredService<IdentityProviders>().Find(context.Request.RouteValues["provider"] as string);
        if (provider is null || await IdentitySessions.GetAsync(context).ConfigureAwait(false) is not { } session)
        {
            await ConsentPage.ErrorAsync(context, "StepUp.CantTitle", "StepUp.Cant", 400).ConfigureAwait(false);
            return;
        }
        var properties = new OpenIdConnectChallengeProperties { RedirectUri = back, Prompt = "login", MaxAge = UserAccounts.ProviderStepUpMaxAge };
        properties.Items[StepUpItem] = session.Session.Id.ToString();
        properties.Items[ReturnItem] = back;
        await context.ChallengeAsync(provider.Scheme, properties).ConfigureAwait(false);
    }

    /// <summary>The provider's answer to a step-up: the session's own user, signed in within the last few minutes, by a method its rule accepts.</summary>
    private static async Task StepUpReceivedAsync(TicketReceivedContext context, IdentityProvider provider, string subject, Guid sessionId)
    {
        var http = context.HttpContext;
        var principal = context.Principal!;
        var services = http.RequestServices;
        var accounts = services.GetRequiredService<UserAccounts>();
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
        var authTime = AuthTimeOf(principal);
        var amr = principal.FindAll("amr").Select(c => c.Value).ToList();
        if (await accounts.LinkedUserAsync(provider.Issuer, subject, http.RequestAborted).ConfigureAwait(false) is not { } userId ||
            await accounts.SessionByIdAsync(sessionId, http.RequestAborted).ConfigureAwait(false) is not { } session || session.UserId != userId)
        {
            await ConsentPage.ErrorAsync(http, "StepUp.NotSameTitle", "StepUp.NotSame", 403).ConfigureAwait(false);
            return;
        }
        if (authTime is null)
        {
            await ConsentPage.ErrorAsync(http, "StepUp.NotConfirmedTitle", "StepUp.NoAuthTime", 403).ConfigureAwait(false);
            return;
        }
        if (authTime is not { } at || now - at > UserAccounts.ProviderStepUpMaxAge || at > now + UserAccounts.ProviderClockSkew ||
            !provider.Options.MeetsStepUp(amr, principal.FindFirst("acr")?.Value))
        {
            await ConsentPage.ErrorAsync(http, "StepUp.NotConfirmedTitle", "StepUp.NoSecondFactor", 403).ConfigureAwait(false);
            return;
        }
        if (!await accounts.SteppedUpAsync(sessionId, "oidc:" + provider.Name, http.RequestAborted, at).ConfigureAwait(false))
        {
            await ConsentPage.ErrorAsync(http, "StepUp.SignedOutTitle", "StepUp.EndedMeanwhile", 401).ConfigureAwait(false);
            return;
        }
        http.Response.StatusCode = StatusCodes.Status303SeeOther;
        http.Response.Headers.Location = context.Properties!.Items.TryGetValue(ReturnItem, out var back) && back is not null ? SafeReturn(http, back[http.Request.PathBase.Value!.Length..]) : "/auth/done";
        http.Response.Headers.CacheControl = "no-store";
    }
}
