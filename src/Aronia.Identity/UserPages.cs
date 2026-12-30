using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Aronia.AspNetCore;
using Aronia.Operations.Users;
using Aronia.Problems;

namespace Aronia.Identity;

/// <summary>
/// The pages built-in users reach by email (docs/spec/09-security.md#identity): an invitation
/// (<c>/auth/invitation?token=</c>) or recovery link (<c>/auth/recovery?token=</c>) opens a flow bound to the browser
/// (a cookie) where the person registers a passkey (or sets a password, where allowed); <c>/auth/recover</c> asks for a
/// recovery link; <c>/auth/done</c> says who is signed in and what to connect next. Same hardening as the consent page.
/// </summary>
internal sealed partial class IdentityEndpoints
{
    private const string FlowCookie = "aronia_flow_";
    private const string RecoverCookie = "aronia_recover";

    private static void MapUserPages(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/auth/invitation", Guard(c => LinkPageAsync(c, UserAccounts.InvitationKind))).ExcludeFromDescription();
        endpoints.MapGet("/auth/recovery", Guard(c => LinkPageAsync(c, UserAccounts.RecoveryKind))).ExcludeFromDescription();
        endpoints.MapPost("/auth/passkeys/options", Guard(PasskeyCreationOptionsAsync)).ExcludeFromDescription().DisableAntiforgery();
        endpoints.MapPost("/auth/passkeys", Guard(PasskeyRegisterAsync)).ExcludeFromDescription().DisableAntiforgery();
        endpoints.MapPost("/auth/password", Guard(PasswordSetAsync)).ExcludeFromDescription().DisableAntiforgery();
        endpoints.MapGet("/auth/recover", Guard(RecoverPageAsync)).ExcludeFromDescription();
        endpoints.MapPost("/auth/recover", Guard(RecoverAsync)).ExcludeFromDescription().DisableAntiforgery();
        endpoints.MapGet("/auth/done", Guard(DonePageAsync)).ExcludeFromDescription();
    }

    private static CookieOptions FlowCookieOptions(HttpContext context, TimeSpan lifetime) => new()
    {
        HttpOnly = true,
        Secure = IdentityCookies.Secure(context),
        SameSite = SameSiteMode.Strict,
        Path = $"{context.Request.PathBase}/auth",
        MaxAge = lifetime,
        IsEssential = true,
    };

    private static async Task LinkPageAsync(HttpContext context, string kind)
    {
        var accounts = context.RequestServices.GetRequiredService<UserAccounts>();
        UserFlow flow;
        string binding;
        try
        {
            (flow, binding) = await accounts.BeginFlowAsync(context.Request.Query["token"].ToString(), context.RequestAborted).ConfigureAwait(false);
        }
        catch (UserAccountException ex)
        {
            var t = PageText.Of(context);
            if (ex.Reason == UserAccountException.SignedIn)
            {
                await AuthPage.WriteAsync(context, t, t["Link.BrokenTitle"], $"<h1>{Encode(t["Link.BrokenTitle"])}</h1><p>{Encode(t.Of(ex))}</p>" +
                    $"<p><a class=\"button\" href=\"{Encode($"{context.Request.PathBase}/auth/signin")}\">{Encode(t["SignIn.Submit"])}</a></p>", 400, null).ConfigureAwait(false);
                return;
            }
            await AuthPage.ErrorAsync(context, t, t["Link.BrokenTitle"], $"{t.Of(ex)} {t[kind == UserAccounts.InvitationKind ? "Link.AskInvitation" : "Link.AskLink"]}", 400)
                .ConfigureAwait(false);
            return;
        }
        if (flow.Link.Kind != kind)
        {
            await ConsentPage.ErrorAsync(context, "Link.BrokenTitle", "Link.WrongPage", 400).ConfigureAwait(false);
            return;
        }
        context.Response.Cookies.Append(FlowCookie + flow.Row.Id.ToString("N"), binding, FlowCookieOptions(context, flow.Row.ExpiresAt - flow.Row.CreatedAt));
        await RenderLinkPageAsync(context, flow, null, 200).ConfigureAwait(false);
    }

    private static async Task RenderLinkPageAsync(HttpContext context, UserFlow flow, string? error, int status)
    {
        var accounts = context.RequestServices.GetRequiredService<UserAccounts>();
        // The person the link is for: their language when they chose one (an invitation sets it to the language it was sent in).
        var t = PageText.Of(context, flow.User);
        var recovery = flow.Link.Kind == UserAccounts.RecoveryKind;
        var basePath = context.Request.PathBase;
        var host = new Uri(IssuerOf(context)).Authority;
        var hidden = $"<input type=\"hidden\" name=\"flow\" value=\"{flow.Row.Id}\"><input type=\"hidden\" name=\"csrf\" value=\"{Encode(flow.Row.Csrf)}\">";
        // A recovery link someone else made always replaces the person's other ways in (UserAccounts.CompleteFlowAsync): said, not offered.
        var revoke = !recovery ? ""
            : flow.Link.CreatedBy is { } maker ? $"<p class=\"warn\">{t.Html("Link.RevokeOthersMade", Encode(maker.Kind == Aronia.Operations.ActorKind.System ? host : maker.Id))}</p>"
            : $"<label><input type=\"checkbox\" name=\"revokeOthers\" value=\"on\"> {Encode(t["Link.RevokeOthers"])}</label>";
        var html = new StringBuilder();
        html.Append($"<h1>{t.Html(recovery ? "Link.RecoveryTitle" : "Link.WelcomeTitle", Encode(host))}</h1>");
        html.Append("<p>").Append(t.Html("Link.YouAre", $"<strong>{Encode(flow.User.Email ?? flow.User.Id)}</strong>{(flow.User.Name is { } name ? $" ({Encode(name)})" : "")}")).Append(' ');
        html.Append(Encode(t["Link.Register"])).Append("</p>");
        if (error is not null)
        {
            html.Append($"<p class=\"warn\" role=\"alert\">{Encode(error)}</p>");
        }
        html.Append($"<form id=\"passkey\" data-mode=\"create\" data-options=\"{Encode($"{basePath}/auth/passkeys/options")}\" data-verify=\"{Encode($"{basePath}/auth/passkeys")}\"{t.PasskeyMessages()}>{hidden}{revoke}");
        html.Append($"<button class=\"primary\" type=\"submit\">{Encode(t["Link.RegisterButton"])}</button></form><p id=\"passkey-status\" role=\"status\"></p>");
        if (accounts.PasswordsEnabled)
        {
            html.Append($"<p class=\"or\">{Encode(t.Format("Link.OrPassword", accounts.Options.MinPasswordLength))}</p>");
            html.Append($"<form method=\"post\" action=\"{Encode($"{basePath}/auth/password")}\">{hidden}");
            html.Append($"<input type=\"hidden\" name=\"username\" value=\"{Encode(flow.User.Email ?? flow.User.Id)}\" autocomplete=\"username\">");
            html.Append($"<label>{Encode(t["Field.Password"])} <input type=\"password\" name=\"password\" autocomplete=\"new-password\" required></label>");
            html.Append(revoke).Append($"<button type=\"submit\">{Encode(t["Link.SetPassword"])}</button></form>");
        }
        html.Append($"<p><small>{Encode(t.Format("Link.WorksOnce", t.When(flow.Link.ExpiresAt)))}</small></p>");
        await AuthPage.WriteAsync(context, t, recovery ? t["Recover.Title"] : t.Format("Link.WelcomeTitle", host), html.ToString(), status, null, passkeys: true).ConfigureAwait(false);
    }

    /// <summary>A post from an invitation or recovery page: same origin, a flow this browser holds, its CSRF value.</summary>
    private static async Task<UserFlow?> FlowAsync(HttpContext context, string? flowId, string? csrf, bool json)
    {
        if (!IsSameOrigin(context, IssuerOf(context)))
        {
            await FailAsync(403, PageText.Of(context)["Flow.FromPage"]).ConfigureAwait(false);
            return null;
        }
        if (!Guid.TryParse(flowId, out var id))
        {
            await FailAsync(400, PageText.Of(context)["Flow.NoLink"]).ConfigureAwait(false);
            return null;
        }
        try
        {
            var flow = await context.RequestServices.GetRequiredService<UserAccounts>()
                .GetFlowAsync(id, context.Request.Cookies[FlowCookie + id.ToString("N")], context.RequestAborted).ConfigureAwait(false);
            if (!CsrfMatches(csrf, flow.Row.Csrf))
            {
                await FailAsync(403, PageText.Of(context, flow.User)["Flow.Stale"]).ConfigureAwait(false);
                return null;
            }
            return flow;
        }
        catch (UserAccountException ex)
        {
            await FailAsync(400, PageText.Of(context).Of(ex)).ConfigureAwait(false);
            return null;
        }

        Task FailAsync(int status, string message)
        {
            var t = PageText.Of(context);
            return json ? JsonErrorAsync(context, status, message) : AuthPage.ErrorAsync(context, t, t["Flow.CantGoOnTitle"], message, status);
        }
    }

    private static async Task PasskeyCreationOptionsAsync(HttpContext context)
    {
        var body = await ReadTextsAsync(context).ConfigureAwait(false);
        if (await FlowAsync(context, body?["flow"], body?["csrf"], json: true).ConfigureAwait(false) is not { } flow)
        {
            return;
        }
        var (options, state) = await Passkeys.CreationOptionsAsync(context, flow.User).ConfigureAwait(false);
        await context.RequestServices.GetRequiredService<UserAccounts>().SetFlowCeremonyAsync(flow.Row.Id, state, context.RequestAborted).ConfigureAwait(false);
        await WriteJsonAsync(context, new JsonObject { ["options"] = JsonNode.Parse(options) }, "no-store").ConfigureAwait(false);
    }

    private static async Task PasskeyRegisterAsync(HttpContext context)
    {
        var body = await ReadTextsAsync(context).ConfigureAwait(false);
        if (await FlowAsync(context, body?["flow"], body?["csrf"], json: true).ConfigureAwait(false) is not { } flow)
        {
            return;
        }
        var accounts = context.RequestServices.GetRequiredService<UserAccounts>();
        // The ceremony is used once: taken (and cleared) before the answer is checked.
        var ceremony = await accounts.TakeFlowCeremonyAsync(flow.Row.Id, context.RequestAborted).ConfigureAwait(false);
        try
        {
            var clock = context.RequestServices.GetRequiredService<TimeProvider>();
            var passkey = await Passkeys.AttestAsync(context, flow.User, body!["credential"] ?? "", ceremony, clock.GetUtcNow()).ConfigureAwait(false);
            var signedIn = await accounts.CompleteFlowAsync(flow.Row.Id, context.Request.Cookies[FlowCookie + flow.Row.Id.ToString("N")], new NewCredential(passkey, null),
                body["revokeOthers"] == "on", context.RequestAborted).ConfigureAwait(false);
            Finish(context, flow, signedIn);
            await WriteJsonAsync(context, new JsonObject { ["redirect"] = $"{context.Request.PathBase}/auth/done" }, "no-store").ConfigureAwait(false);
        }
        catch (UserAccountException ex)
        {
            await JsonErrorAsync(context, 400, PageText.Of(context, flow.User).Of(ex)).ConfigureAwait(false);
        }
    }

    private static async Task PasswordSetAsync(HttpContext context)
    {
        if (!context.Request.HasFormContentType)
        {
            await ConsentPage.ErrorAsync(context, "Page.Refused", "Flow.SendForm", 400).ConfigureAwait(false);
            return;
        }
        var form = await context.Request.ReadFormAsync(context.RequestAborted).ConfigureAwait(false);
        if (await FlowAsync(context, form["flow"], form["csrf"], json: false).ConfigureAwait(false) is not { } flow)
        {
            return;
        }
        var accounts = context.RequestServices.GetRequiredService<UserAccounts>();
        var password = form["password"].ToString();
        if (accounts.PasswordProblem(password) is { } problem)
        {
            await RenderLinkPageAsync(context, flow, problem.In(PageText.Of(context, flow.User).Language), 400).ConfigureAwait(false);
            return;
        }
        try
        {
            var signedIn = await accounts.CompleteFlowAsync(flow.Row.Id, context.Request.Cookies[FlowCookie + flow.Row.Id.ToString("N")],
                new NewCredential(null, accounts.HashPassword(flow.User.Id, password)), form["revokeOthers"] == "on", context.RequestAborted).ConfigureAwait(false);
            Finish(context, flow, signedIn);
            Redirect(context, $"{context.Request.PathBase}/auth/done");
            context.Response.StatusCode = StatusCodes.Status303SeeOther;
        }
        catch (UserAccountException ex)
        {
            var t = PageText.Of(context, flow.User);
            await AuthPage.ErrorAsync(context, t, t["Flow.CantGoOnTitle"], t.Of(ex), 400).ConfigureAwait(false);
        }
    }

    private static void Finish(HttpContext context, UserFlow flow, SignedIn signedIn)
    {
        context.Response.Cookies.Delete(FlowCookie + flow.Row.Id.ToString("N"), FlowCookieOptions(context, flow.Row.ExpiresAt - flow.Row.CreatedAt));
        IdentitySessions.Start(context, signedIn);
    }

    private static async Task RecoverPageAsync(HttpContext context) => await RenderRecoverAsync(context, null, null, 200).ConfigureAwait(false);

    private static async Task RenderRecoverAsync(HttpContext context, string? message, string? error, int status)
    {
        var accounts = context.RequestServices.GetRequiredService<UserAccounts>();
        var t = PageText.Of(context);
        if (!accounts.Options.BuiltInUsers || !accounts.CanEmail)
        {
            await ConsentPage.ErrorAsync(context, "Recover.UnavailableTitle", "Account.RecoveryUnavailable", 404).ConfigureAwait(false);
            return;
        }
        // Double-submit: the form's value must match this browser's cookie (the form has no request or flow to bind to).
        var csrf = UserAccounts.Secret();
        context.Response.Cookies.Append(IdentityCookies.Name(context, RecoverCookie), csrf, FlowCookieOptions(context, TimeSpan.FromMinutes(30)));
        var html = new StringBuilder($"<h1>{Encode(t["Recover.Title"])}</h1>");
        if (message is not null)
        {
            html.Append($"<p role=\"status\">{Encode(message)}</p>");
        }
        if (error is not null)
        {
            html.Append($"<p class=\"warn\" role=\"alert\">{Encode(error)}</p>");
        }
        html.Append($"<p>{Encode(t["Recover.Lede"])}</p>");
        html.Append($"<form method=\"post\" action=\"{Encode($"{context.Request.PathBase}/auth/recover")}\"><input type=\"hidden\" name=\"csrf\" value=\"{csrf}\">");
        html.Append($"<label>{Encode(t["Field.Email"])} <input type=\"email\" name=\"email\" autocomplete=\"username\" required></label>");
        html.Append($"<button class=\"primary\" type=\"submit\">{Encode(t["Recover.Send"])}</button></form>");
        await AuthPage.WriteAsync(context, t, t["Recover.Title"], html.ToString(), status, null).ConfigureAwait(false);
    }

    private static async Task RecoverAsync(HttpContext context)
    {
        if (!IsSameOrigin(context, IssuerOf(context)) || !context.Request.HasFormContentType)
        {
            await ConsentPage.ErrorAsync(context, "Page.Refused", "Form.FromPage", 403).ConfigureAwait(false);
            return;
        }
        var form = await context.Request.ReadFormAsync(context.RequestAborted).ConfigureAwait(false);
        var cookie = context.Request.Cookies[IdentityCookies.Name(context, RecoverCookie)];
        if (cookie is null || !CsrfMatches(form["csrf"].ToString(), cookie))
        {
            await ConsentPage.ErrorAsync(context, "Page.Refused", "Recover.FormStale", 403).ConfigureAwait(false);
            return;
        }
        var email = form["email"].ToString();
        try
        {
            await context.RequestServices.GetRequiredService<UserAccounts>().RequestRecoveryAsync(email, RemoteIp(context), context.RequestAborted).ConfigureAwait(false);
            await RenderRecoverAsync(context, PageText.Of(context).Format("Recover.Sent", email), null, 200).ConfigureAwait(false);
        }
        catch (UserAccountException ex)
        {
            await RenderRecoverAsync(context, null, PageText.Of(context).Of(ex), ex.Reason == "throttled" ? 429 : 400).ConfigureAwait(false);
        }
    }

    private static async Task DonePageAsync(HttpContext context)
    {
        var session = await IdentitySessions.GetAsync(context).ConfigureAwait(false);
        if (session is null)
        {
            await ConsentPage.ErrorAsync(context, "Session.NotSignedInTitle", "Session.NotSignedIn", 401).ConfigureAwait(false);
            return;
        }
        var t = PageText.Of(context, session.User);
        var issuer = IssuerOf(context);
        var kinds = context.RequestServices.GetServices<IAroniaEndpoints>().Select(e => e.Kind).ToHashSet();
        var admin = kinds.Contains(AroniaEndpointsKind.Admin);
        var html = new StringBuilder($"<h1>{Encode(t["Done.Title"])}</h1><p>{t.Html("Done.SignedInAs", $"<strong>{Encode(session.User.Email ?? session.User.Id)}</strong>")}</p>");
        if (admin)
        {
            html.Append($"<p><a class=\"button primary\" href=\"{Encode($"{context.Request.PathBase}/admin/")}\">{Encode(t["Done.OpenAdmin"])}</a></p>");
        }
        // What only some connect stands apart, folded, where there is an admin to open.
        html.Append(admin ? $"<details><summary>{Encode(t["Done.Developers"])}</summary>" : $"<p>{Encode(t["Done.Connect"])}</p>").Append("<ul>");
        if (kinds.Contains(AroniaEndpointsKind.Mcp))
        {
            html.Append($"<li>{t.Html("Done.Assistant", $"<span class=\"host\">{Encode(issuer + "/mcp")}</span>")}</li>");
        }
        html.Append($"<li>{t.Html("Done.Cli", "<span class=\"host\">aronia</span>", $"<span class=\"host\">aronia login --env {Encode(issuer)}</span>")}</li></ul>");
        html.Append(admin ? "</details>" : $"<p><small>{Encode(t["Done.Close"])}</small></p>");
        await AuthPage.WriteAsync(context, t, t["Done.Title"], html.ToString(), 200, null).ConfigureAwait(false);
    }
}
