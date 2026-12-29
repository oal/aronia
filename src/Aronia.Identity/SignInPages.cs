using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Aronia.Json;
using Aronia.Operations.Users;
using Aronia.Problems;

namespace Aronia.Identity;

/// <summary>
/// The sign-in page of an authorization request (<c>/oauth/signin</c>): a passkey (and a password, where allowed) for
/// built-in users, a button per identity provider, and the local developer in development over loopback without a
/// provider. Every post checks that it comes from this page (same origin), the request's CSRF value, and the browser's
/// binding to the request.
/// </summary>
internal sealed partial class IdentityEndpoints
{
    private static async Task<SigningIn?> SigningInAsync(HttpContext context, string? requestId)
    {
        if (!Guid.TryParse(requestId, out var id))
        {
            await ConsentPage.ErrorAsync(context, "SignIn.NothingTitle", "SignIn.NoRequest", 400).ConfigureAwait(false);
            return null;
        }
        try
        {
            return await context.RequestServices.GetRequiredService<AuthorizationServer>()
                .GetSigningInAsync(id, context.Request.Cookies[BindingCookie + id.ToString("N")], IssuerOf(context), context.RequestAborted).ConfigureAwait(false);
        }
        catch (OAuthClientException ex)
        {
            var t = PageText.Of(context);
            await AuthPage.ErrorAsync(context, t, t["SignIn.CantGoOnTitle"], t.Of(ex), 400).ConfigureAwait(false);
            return null;
        }
    }

    private static async Task SignInPageAsync(HttpContext context) => await RenderSignInAsync(context, await SigningInAsync(context, context.Request.Query["request"]).ConfigureAwait(false), null, 200)
        .ConfigureAwait(false);

    private static async Task RenderSignInAsync(HttpContext context, SigningIn? signingIn, string? error, int status)
    {
        if (signingIn is null)
        {
            return;
        }
        var services = context.RequestServices;
        var t = PageText.Of(context);
        var identity = services.GetRequiredService<IOptions<AroniaIdentityOptions>>().Value;
        var accounts = services.GetRequiredService<UserAccounts>();
        var providers = services.GetRequiredService<IdentityProviders>().All;
        var local = providers.Count == 0 && IsLocalDevelopment(context);
        var client = signingIn.Request.Client;
        var basePath = context.Request.PathBase;
        var hidden = $"<input type=\"hidden\" name=\"request\" value=\"{signingIn.Id}\"><input type=\"hidden\" name=\"csrf\" value=\"{Encode(signingIn.Csrf)}\">";
        var html = new StringBuilder();
        if (signingIn.Request.Session)
        {
            html.Append($"<h1>{t.Html("SignIn.SessionTitle", Encode(client.Host))}</h1><p>{Encode(t["SignIn.SessionLede"])}</p>");
        }
        else
        {
            html.Append($"<h1>{t.Html("SignIn.ConnectTitle", Encode(client.Name))}</h1>");
            html.Append($"<p>{t.Html("SignIn.ConnectLede", $"<strong>{Encode(client.Name)}</strong>", $"<span class=\"host\">{Encode(client.Host)}</span>")}</p>");
        }
        if (error is not null)
        {
            html.Append($"<p class=\"warn\" role=\"alert\">{Encode(error)}</p>");
        }
        if (local)
        {
            html.Append($"<form method=\"post\" action=\"{Encode($"{basePath}/oauth/signin/local")}\" data-local>{hidden}");
            html.Append($"<button class=\"primary\" type=\"submit\">{Encode(t["SignIn.Local"])}</button> <small>{Encode(t["Local.Note"])}</small></form>");
        }
        if (identity.BuiltInUsers)
        {
            html.Append($"<form id=\"passkey\" data-mode=\"get\" data-options=\"{Encode($"{basePath}/oauth/signin/passkey/options")}\" data-verify=\"{Encode($"{basePath}/oauth/signin/passkey")}\"{t.PasskeyMessages()}>{hidden}");
            html.Append($"<button{(local ? "" : " class=\"primary\"")} type=\"submit\">{Encode(t["SignIn.Passkey"])}</button></form><p id=\"passkey-status\" role=\"status\"></p>");
            if (accounts.PasswordsEnabled)
            {
                html.Append($"<p class=\"or\">{Encode(t["SignIn.OrPassword"])}</p><form method=\"post\" action=\"{Encode($"{basePath}/oauth/signin/password")}\">{hidden}");
                html.Append($"<label>{Encode(t["Field.Email"])} <input type=\"email\" name=\"email\" autocomplete=\"username\" required></label>");
                html.Append($"<label>{Encode(t["Field.Password"])} <input type=\"password\" name=\"password\" autocomplete=\"current-password\" required></label>");
                html.Append($"<button type=\"submit\">{Encode(t["SignIn.Submit"])}</button></form>");
            }
        }
        if (providers.Count > 0)
        {
            html.Append(identity.BuiltInUsers ? $"<p class=\"or\">{Encode(t["SignIn.OrProvider"])}</p><p>" : "<p>");
            foreach (var provider in providers)
            {
                html.Append($"<a class=\"button\" data-provider=\"{Encode(provider.Name)}\" href=\"{Encode($"{basePath}/oauth/signin/provider/{provider.Name}?request={signingIn.Id}")}\">{t.Html("SignIn.Provider", Encode(provider.DisplayName))}</a>");
            }
            html.Append("</p>");
        }
        if (identity.BuiltInUsers && accounts.CanEmail)
        {
            html.Append($"<p><small>{t.Html("SignIn.Lost", $"<a href=\"{Encode($"{basePath}/auth/recover")}\">{Encode(t["SignIn.LostLink"])}</a>")}</small></p>");
        }
        await AuthPage.WriteAsync(context, t, signingIn.Request.Session ? t.Format("SignIn.SessionTitle", client.Host) : t.Format("SignIn.ConnectTitle", client.Name), html.ToString(), status, null,
            passkeys: identity.BuiltInUsers).ConfigureAwait(false);
    }

    private static async Task ProviderSignInAsync(HttpContext context)
    {
        var provider = context.RequestServices.GetRequiredService<IdentityProviders>().Find(context.Request.RouteValues["provider"] as string);
        if (provider is null)
        {
            await ConsentPage.ErrorAsync(context, "SignIn.UnknownProviderTitle", "SignIn.UnknownProvider", 404).ConfigureAwait(false);
            return;
        }
        if (await SigningInAsync(context, context.Request.Query["request"]).ConfigureAwait(false) is { } signingIn)
        {
            await ChallengeAsync(context, provider, signingIn.Id).ConfigureAwait(false);
        }
    }

    /// <summary>A form post from the sign-in page: same origin, a request this browser holds, its CSRF value.</summary>
    private static async Task<(SigningIn SigningIn, IFormCollection Form)?> SignInFormAsync(HttpContext context)
    {
        if (!IsSameOrigin(context, IssuerOf(context)) || !context.Request.HasFormContentType)
        {
            await ConsentPage.ErrorAsync(context, "Page.Refused", "SignIn.FormFromPage", 403).ConfigureAwait(false);
            return null;
        }
        var form = await context.Request.ReadFormAsync(context.RequestAborted).ConfigureAwait(false);
        if (await SigningInAsync(context, form["request"]).ConfigureAwait(false) is not { } signingIn)
        {
            return null;
        }
        if (!CsrfMatches(form["csrf"].ToString(), signingIn.Csrf))
        {
            await ConsentPage.ErrorAsync(context, "Page.Refused", "SignIn.FormStale", 403).ConfigureAwait(false);
            return null;
        }
        return (signingIn, form);
    }

    private static async Task LocalSignInAsync(HttpContext context)
    {
        if (await SignInFormAsync(context).ConfigureAwait(false) is not var (signingIn, _))
        {
            return;
        }
        if (context.RequestServices.GetRequiredService<IdentityProviders>().All.Count > 0 || !IsLocalDevelopment(context))
        {
            await ConsentPage.ErrorAsync(context, "Page.Refused", "SignIn.LocalOnly", 403).ConfigureAwait(false);
            return;
        }
        var signedIn = await context.RequestServices.GetRequiredService<UserAccounts>().LocalDeveloperSignedInAsync(context.RequestAborted).ConfigureAwait(false);
        await SignedInAsync(context, signingIn.Id, signedIn).ConfigureAwait(false);
    }

    private static async Task PasswordSignInAsync(HttpContext context)
    {
        if (await SignInFormAsync(context).ConfigureAwait(false) is not var (signingIn, form))
        {
            return;
        }
        try
        {
            var signedIn = await context.RequestServices.GetRequiredService<UserAccounts>()
                .PasswordSignInAsync(form["email"].ToString(), form["password"].ToString(), RemoteIp(context), context.RequestAborted).ConfigureAwait(false);
            await SignedInAsync(context, signingIn.Id, signedIn).ConfigureAwait(false);
        }
        catch (UserAccountException ex)
        {
            await RenderSignInAsync(context, signingIn, PageText.Of(context).Of(ex), ex.Reason == "throttled" ? 429 : 400).ConfigureAwait(false);
        }
    }

    /// <summary>A passkey post from the sign-in page (JSON): same origin, a request this browser holds, its CSRF value.</summary>
    private static async Task<(SigningIn SigningIn, PostedTexts Body)?> PasskeyPostAsync(HttpContext context)
    {
        if (!IsSameOrigin(context, IssuerOf(context)))
        {
            await JsonErrorAsync(context, 403, PageText.Of(context)["SignIn.FromPage"]).ConfigureAwait(false);
            return null;
        }
        if (!context.RequestServices.GetRequiredService<IOptions<AroniaIdentityOptions>>().Value.BuiltInUsers)
        {
            await JsonErrorAsync(context, 404, PageText.Of(context)["Passkey.NotUsed"]).ConfigureAwait(false);
            return null;
        }
        var body = await ReadTextsAsync(context).ConfigureAwait(false);
        if (body is null || !Guid.TryParse(body["request"], out var id))
        {
            await JsonErrorAsync(context, 400, PageText.Of(context)["SignIn.SendJson"]).ConfigureAwait(false);
            return null;
        }
        try
        {
            var signingIn = await context.RequestServices.GetRequiredService<AuthorizationServer>()
                .GetSigningInAsync(id, context.Request.Cookies[BindingCookie + id.ToString("N")], IssuerOf(context), context.RequestAborted).ConfigureAwait(false);
            if (!CsrfMatches(body["csrf"], signingIn.Csrf))
            {
                await JsonErrorAsync(context, 403, PageText.Of(context)["SignIn.PageStale"]).ConfigureAwait(false);
                return null;
            }
            return (signingIn, body);
        }
        catch (OAuthClientException ex)
        {
            await JsonErrorAsync(context, 400, PageText.Of(context).Of(ex)).ConfigureAwait(false);
            return null;
        }
    }

    private static async Task PasskeySignInOptionsAsync(HttpContext context)
    {
        if (await PasskeyPostAsync(context).ConfigureAwait(false) is not var (signingIn, _))
        {
            return;
        }
        var (options, state) = await Passkeys.RequestOptionsAsync(context).ConfigureAwait(false);
        await context.RequestServices.GetRequiredService<AuthorizationServer>().SetCeremonyAsync(signingIn.Id, state, context.RequestAborted).ConfigureAwait(false);
        await WriteJsonAsync(context, new JsonObject { ["options"] = JsonNode.Parse(options) }, "no-store").ConfigureAwait(false);
    }

    private static async Task PasskeySignInAsync(HttpContext context)
    {
        if (await PasskeyPostAsync(context).ConfigureAwait(false) is not var (signingIn, body))
        {
            return;
        }
        var server = context.RequestServices.GetRequiredService<AuthorizationServer>();
        // The ceremony is used once: taken (and cleared) before the answer is checked, so the same answer can't be replayed.
        var ceremony = await server.TakeCeremonyAsync(signingIn.Id, context.RequestAborted).ConfigureAwait(false);
        try
        {
            var assertion = await Passkeys.AssertAsync(context, body["credential"] ?? "", ceremony).ConfigureAwait(false);
            var signedIn = await context.RequestServices.GetRequiredService<UserAccounts>()
                .PasskeySignedInAsync(assertion.UserId, assertion.CredentialId, assertion.SignCount, assertion.BackedUp, context.RequestAborted).ConfigureAwait(false);
            await SignedInAsync(context, signingIn.Id, signedIn, json: true).ConfigureAwait(false);
        }
        catch (UserAccountException ex)
        {
            await JsonErrorAsync(context, ex.Reason == "disabled" ? 403 : 400, PageText.Of(context).Of(ex)).ConfigureAwait(false);
        }
        catch (OAuthClientException ex)
        {
            await JsonErrorAsync(context, 400, PageText.Of(context).Of(ex)).ConfigureAwait(false);
        }
    }

    internal static bool CsrfMatches(string? sent, string expected) =>
        sent is not null && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(sent), Encoding.UTF8.GetBytes(expected));

    internal static string? RemoteIp(HttpContext context) => context.Connection.RemoteIpAddress?.ToString();

    /// <summary>What a page of the host's posted as JSON: names and texts, as a form's.</summary>
    internal sealed class PostedTexts(JsonObject body)
    {
        /// <summary>The text under a name, or null when it wasn't sent.</summary>
        public string? this[string name] => (string?)body[name];
    }

    /// <summary>
    /// A page's post: a small JSON object (at most 64 KB) whose values are all texts, which is all the pages send. Null when it
    /// isn't one: a number or a list where a text belongs is as unreadable as broken JSON.
    /// </summary>
    internal static async Task<PostedTexts?> ReadTextsAsync(HttpContext context) =>
        await ReadJsonAsync(context).ConfigureAwait(false) is { } body && body.All(p => p.Value is null || p.Value.GetValueKind() == System.Text.Json.JsonValueKind.String)
            ? new PostedTexts(body) : null;

    /// <summary>A small JSON body (at most 64 KB), or null when it isn't JSON.</summary>
    private static async Task<JsonObject?> ReadJsonAsync(HttpContext context)
    {
        if (context.Request.ContentType?.StartsWith("application/json", StringComparison.OrdinalIgnoreCase) != true || context.Request.ContentLength > 65536)
        {
            return null;
        }
        const int chunkSize = 8192;
        var chunk = ArrayPool<byte>.Shared.Rent(chunkSize);
        try
        {
            using var buffer = new MemoryStream(context.Request.ContentLength is { } contentLength && contentLength > 0 ? (int)Math.Min(contentLength, 65536) : 0);
            int read;
            while ((read = await context.Request.Body.ReadAsync(chunk.AsMemory(0, chunkSize), context.RequestAborted).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > 65536)
                {
                    return null;
                }
                buffer.Write(chunk, 0, read);
            }
            try
            {
                // A body holding U+0000 is as unreadable as broken JSON: no stored text can hold one (06).
                return RequestJson.Parse(buffer.GetBuffer().AsMemory(0, (int)buffer.Length).Span) is JsonObject body && !HoldsNul(body) ? body : null;
            }
            catch (System.Text.Json.JsonException)
            {
                return null;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
    }

    /// <summary>Whether a JSON document holds U+0000 in any string or property name.</summary>
    internal static bool HoldsNul(JsonNode? node) => node switch
    {
        JsonObject o => o.Any(p => p.Key.Contains('\0', StringComparison.Ordinal) || HoldsNul(p.Value)),
        JsonArray a => a.Any(HoldsNul),
        JsonValue v => v.GetValueKind() == System.Text.Json.JsonValueKind.String && v.GetValue<string>().Contains('\0', StringComparison.Ordinal),
        _ => false,
    };

    internal static async Task JsonErrorAsync(HttpContext context, int status, string message)
    {
        context.Response.StatusCode = status;
        await WriteJsonAsync(context, new JsonObject { ["message"] = message }, "no-store").ConfigureAwait(false);
    }

    /// <summary>A problem from the domain core (email unavailable, say), as the pages show it.</summary>
    internal static string MessageOf(ProblemException problem) => problem.Problem.Detail ?? problem.Problem.Title;
}
