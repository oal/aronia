using System.Buffers;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Aronia.Content;
using Aronia.AspNetCore;
using Aronia.Json;
using Aronia.Localization;
using Aronia.Operations.Users;

namespace Aronia.Identity;

/// <summary>
/// The identity surface <c>MapAronia()</c> maps when <c>AddIdentity()</c> was called (docs/spec/09-security.md#identity):
/// <list type="bullet">
/// <item><c>GET /.well-known/oauth-authorization-server</c> (RFC 8414) and <c>GET /.well-known/oauth-protected-resource/mcp</c>
/// and <c>…/api/authoring/v1</c> (RFC 9728);</item>
/// <item><c>GET /oauth/authorize</c>: checks the request, then the sign-in page (or straight to the one identity provider);</item>
/// <item><c>GET /oauth/signin</c> and its posts (<c>…/passkey/options</c>, <c>…/passkey</c>, <c>…/password</c>, <c>…/local</c>) and
/// <c>GET /oauth/signin/provider/{name}</c>: signing in for an authorization request;</item>
/// <item><c>GET /oauth/callback</c> and <c>/oauth/callback/{provider}</c>: a provider's redirect back (the OIDC handler checks state,
/// nonce, PKCE and the ID token);</item>
/// <item><c>GET|POST /oauth/consent</c>: the consent page (client, redirect host, scopes; approve or deny);</item>
/// <item><c>POST /oauth/token</c> and <c>POST /oauth/revoke</c>;</item>
/// <item><c>/auth/invitation</c>, <c>/auth/recovery</c>, <c>/auth/recover</c>, <c>/auth/passkeys</c>, <c>/auth/password</c> and
/// <c>/auth/done</c>: the pages built-in users reach by email (<see cref="IdentityEndpoints"/>' user pages).</item>
/// </list>
/// </summary>
/// <summary>The authorization server's URLs as other surfaces need them (the MCP server's challenge).</summary>
public static class IdentityUrls
{
    /// <summary>The issuer: <c>Aronia:Identity:Issuer</c>, or the request's scheme, host and path base.</summary>
    public static string IssuerOf(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var configured = context.RequestServices.GetRequiredService<IOptions<AroniaIdentityOptions>>().Value.Issuer;
        var request = context.Request;
        return (configured ?? $"{request.Scheme}://{request.Host.ToUriComponent().ToLowerInvariant()}{request.PathBase}").TrimEnd('/');
    }

    /// <summary>The protected resource metadata URL of a resource path (<c>/mcp</c>), for <c>WWW-Authenticate</c>.</summary>
    public static string ResourceMetadataOf(HttpContext context, string path) => $"{IssuerOf(context)}/.well-known/oauth-protected-resource{path}";
}

internal sealed partial class IdentityEndpoints : IAroniaEndpoints
{
    public const string OidcScheme = "aronia.oidc";
    public const string ExternalScheme = "aronia.oidc.external";
    internal const string RequestItem = "aronia.request";
    internal const string BindingCookie = "aronia_oauth_";

    public void Map(IEndpointRouteBuilder routes)
    {
        // Every sign-in, OAuth and account endpoint counts against the identity rate limits (per network; docs/spec/06-api.md#rate-limits),
        // besides the per-flow throttles kept in storage.
        routes.MapGet(AuthPage.StylePath, AuthPage.StylesheetAsync).ExcludeFromDescription();
        routes.MapGet("/auth/assets/{file}", AuthPage.FileAsync).ExcludeFromDescription();
        var endpoints = routes.MapGroup("");
        endpoints.RequireRateLimit(Aronia.RateLimits.RateLimitPolicies.Identity);
        endpoints.MapGet("/.well-known/oauth-authorization-server", Guard(AuthorizationServerMetadata)).ExcludeFromDescription();
        endpoints.MapGet("/.well-known/oauth-protected-resource/mcp", Guard(c => ProtectedResourceMetadata(c, Aronia.Operations.Tokens.TokenAudiences.Mcp))).ExcludeFromDescription();
        endpoints.MapGet("/.well-known/oauth-protected-resource/api/authoring/v1", Guard(c => ProtectedResourceMetadata(c, Aronia.Operations.Tokens.TokenAudiences.Authoring)))
            .ExcludeFromDescription();
        endpoints.MapGet(AuthorizationServer.CliClientPath, Guard(CliClientMetadata)).ExcludeFromDescription();
        endpoints.MapGet("/oauth/authorize", Guard(AuthorizeAsync)).ExcludeFromDescription();
        endpoints.MapGet("/oauth/signin", Guard(SignInPageAsync)).ExcludeFromDescription();
        endpoints.MapGet("/oauth/signin/provider/{provider}", Guard(ProviderSignInAsync)).ExcludeFromDescription();
        endpoints.MapPost("/oauth/signin/local", Guard(LocalSignInAsync)).ExcludeFromDescription().DisableAntiforgery();
        endpoints.MapPost("/oauth/signin/password", Guard(PasswordSignInAsync)).ExcludeFromDescription().DisableAntiforgery();
        endpoints.MapPost("/oauth/signin/passkey/options", Guard(PasskeySignInOptionsAsync)).ExcludeFromDescription().DisableAntiforgery();
        endpoints.MapPost("/oauth/signin/passkey", Guard(PasskeySignInAsync)).ExcludeFromDescription().DisableAntiforgery();
        endpoints.MapGet("/oauth/callback", Guard(c => CallbackAsync(c, OidcScheme))).ExcludeFromDescription();
        endpoints.MapGet("/oauth/callback/{provider}", Guard(c => CallbackAsync(c, OidcScheme + "." + c.Request.RouteValues["provider"]))).ExcludeFromDescription();
        endpoints.MapGet("/oauth/consent", Guard(ConsentAsync)).ExcludeFromDescription();
        endpoints.MapPost("/oauth/consent", Guard(DecideAsync)).ExcludeFromDescription().DisableAntiforgery();
        endpoints.MapPost("/oauth/token", Guard(TokenAsync)).ExcludeFromDescription().DisableAntiforgery();
        endpoints.MapPost("/oauth/revoke", Guard(RevokeAsync)).ExcludeFromDescription().DisableAntiforgery();
        endpoints.MapPost("/oauth/register", Guard(RegisterAsync)).ExcludeFromDescription().DisableAntiforgery();
        endpoints.MapPost("/oauth/device_authorization", Guard(DeviceAuthorizationAsync)).ExcludeFromDescription().DisableAntiforgery();
        endpoints.MapGet("/oauth/device", Guard(DevicePageAsync)).ExcludeFromDescription();
        endpoints.MapPost("/oauth/device", Guard(DeviceCodeAsync)).ExcludeFromDescription().DisableAntiforgery();
        MapUserPages(endpoints);
        MapSessionPages(endpoints);
    }

    /// <summary>
    /// Every identity endpoint: in development without <c>Aronia:Identity:Issuer</c>, the issuer comes from the request's
    /// Host header, and the local developer signs in over loopback without a provider, so only a loopback Host is
    /// answered (a page that rebinds its own name to 127.0.0.1 gets nothing). Outside development the issuer is required.
    /// </summary>
    private static RequestDelegate Guard(RequestDelegate next) => async context =>
    {
        var issuer = context.RequestServices.GetRequiredService<IOptions<AroniaIdentityOptions>>().Value.Issuer;
        if (string.IsNullOrEmpty(issuer) && !DevelopmentTokenAuthenticator.IsLoopbackHost(context.Request.Host.Host))
        {
            await RefuseAsync(context, "Page.MisdirectedTitle", "Page.Misdirected", StatusCodes.Status421MisdirectedRequest).ConfigureAwait(false);
            return;
        }
        // Storage can't hold a NUL character, so a parameter carrying one is a bad request here, not a 500 in a lookup; so is
        // a form ASP.NET Core can't read (it refuses a %00 in a form value itself).
        if (await BadParametersAsync(context).ConfigureAwait(false))
        {
            await RefuseAsync(context, "Page.BadRequest", "Page.BadParameters", StatusCodes.Status400BadRequest).ConfigureAwait(false);
            return;
        }
        await next(context).ConfigureAwait(false);
    };

    /// <summary>An OAuth error for the endpoints clients call (in English), an error page for those a browser shows (in its language).</summary>
    private static Task RefuseAsync(HttpContext context, string titleKey, string messageKey, int status)
    {
        var path = context.Request.Path;
        return path.StartsWithSegments("/oauth/token") || path.StartsWithSegments("/oauth/revoke") || path.StartsWithSegments("/.well-known") ||
            path.StartsWithSegments("/oauth/register") || path.StartsWithSegments("/oauth/device_authorization")
            ? OAuthErrorAsync(context, new OAuthException("invalid_request", HostText.Get(messageKey, UiLanguages.Default), status))
            : ConsentPage.ErrorAsync(context, titleKey, messageKey, status);
    }

    private static async Task<bool> BadParametersAsync(HttpContext context)
    {
        static bool Any(IEnumerable<KeyValuePair<string, Microsoft.Extensions.Primitives.StringValues>> values) =>
            values.Any(p => p.Key.Contains('\0', StringComparison.Ordinal) || p.Value.Any(v => v?.Contains('\0', StringComparison.Ordinal) == true));
        if (Any(context.Request.Query) || context.Request.RouteValues.Values.Any(v => v is string s && s.Contains('\0', StringComparison.Ordinal)))
        {
            return true;
        }
        if (!context.Request.HasFormContentType)
        {
            return false;
        }
        try
        {
            return Any(await context.Request.ReadFormAsync(context.RequestAborted).ConfigureAwait(false));
        }
        catch (InvalidDataException)
        {
            return true;
        }
    }

    public static string IssuerOf(HttpContext context) => IdentityUrls.IssuerOf(context);

    private static async Task AuthorizationServerMetadata(HttpContext context)
    {
        var issuer = IssuerOf(context);
        var metadata = new JsonObject
        {
            ["issuer"] = issuer,
            ["authorization_endpoint"] = issuer + "/oauth/authorize",
            ["token_endpoint"] = issuer + "/oauth/token",
            ["revocation_endpoint"] = issuer + "/oauth/revoke",
            ["device_authorization_endpoint"] = issuer + "/oauth/device_authorization",
            ["response_types_supported"] = new JsonArray("code"),
            ["response_modes_supported"] = new JsonArray("query"),
            ["grant_types_supported"] = new JsonArray("authorization_code", "refresh_token", AuthorizationServer.DeviceCodeGrant, "client_credentials"),
            ["code_challenge_methods_supported"] = new JsonArray("S256"),
            ["token_endpoint_auth_methods_supported"] = new JsonArray("none", "client_secret_basic", "client_secret_post"),
            ["revocation_endpoint_auth_methods_supported"] = new JsonArray("none"),
            ["scopes_supported"] = Array(AuthorizationServer.SupportedScopes),
            ["client_id_metadata_document_supported"] = true,
            ["authorization_response_iss_parameter_supported"] = true,
        };
        if (context.RequestServices.GetRequiredService<IOptions<AroniaIdentityOptions>>().Value.Registration.Enabled)
        {
            metadata["registration_endpoint"] = issuer + "/oauth/register";
        }
        await WriteJsonAsync(context, metadata, "public, max-age=300").ConfigureAwait(false);
    }

    /// <summary>The first-party CLI client's Client ID Metadata Document (the server knows it without fetching it).</summary>
    private static async Task CliClientMetadata(HttpContext context)
    {
        var client = AuthorizationServer.CliClient(IssuerOf(context));
        await WriteJsonAsync(context, new JsonObject
        {
            ["client_id"] = client.ClientId,
            ["client_name"] = client.Name,
            ["redirect_uris"] = Array(client.RedirectUris),
            ["grant_types"] = new JsonArray("authorization_code", "refresh_token", AuthorizationServer.DeviceCodeGrant),
            ["response_types"] = new JsonArray("code"),
            ["token_endpoint_auth_method"] = "none",
            ["scope"] = string.Join(' ', AuthorizationServer.CliScopes),
        }, "public, max-age=3600").ConfigureAwait(false);
    }

    private static async Task ProtectedResourceMetadata(HttpContext context, string audience)
    {
        var issuer = IssuerOf(context);
        var metadata = new JsonObject
        {
            ["resource"] = AuthorizationServer.Resources(issuer)[audience],
            ["authorization_servers"] = new JsonArray(issuer),
            ["scopes_supported"] = Array(AuthorizationServer.SupportedScopes),
            ["bearer_methods_supported"] = new JsonArray("header"),
            ["resource_name"] = audience == Aronia.Operations.Tokens.TokenAudiences.Mcp ? "Aronia MCP server" : "Aronia Authoring API",
        };
        await WriteJsonAsync(context, metadata, "public, max-age=300").ConfigureAwait(false);
    }

    private static async Task AuthorizeAsync(HttpContext context)
    {
        var services = context.RequestServices;
        var server = services.GetRequiredService<AuthorizationServer>();
        var identity = services.GetRequiredService<IOptions<AroniaIdentityOptions>>().Value;
        AuthorizeRequest request;
        try
        {
            request = await server.ValidateAsync(IssuerOf(context), name => Single(context.Request.Query, name), name => Repeated(context.Request.Query, name),
                context.RequestAborted).ConfigureAwait(false);
        }
        catch (OAuthClientException ex)
        {
            var t = PageText.Of(context);
            await AuthPage.ErrorAsync(context, t, t["App.CantSignInTitle"], t.Of(ex), 400).ConfigureAwait(false);
            return;
        }
        catch (OAuthRedirectException ex)
        {
            Redirect(context, ErrorRedirect(ex.RedirectUri, ex.Error, ex.Message, ex.State, IssuerOf(context)));
            return;
        }
        if (await SignInUnavailableAsync(context).ConfigureAwait(false))
        {
            return;
        }
        var (id, binding) = await server.BeginAsync(request, context.RequestAborted).ConfigureAwait(false);
        await SignInForAsync(context, id, binding).ConfigureAwait(false);
    }

    /// <summary>Answers with an error page (and true) when nobody can sign in here: no provider, no built-in users, not local development.</summary>
    private static async Task<bool> SignInUnavailableAsync(HttpContext context)
    {
        var services = context.RequestServices;
        var providers = services.GetRequiredService<IdentityProviders>().All;
        if (providers.Count == 0 && !services.GetRequiredService<IOptions<AroniaIdentityOptions>>().Value.BuiltInUsers && !IsLocalDevelopment(context))
        {
            await ConsentPage.ErrorAsync(context, "SignIn.NotConfiguredTitle", "SignIn.NotConfigured", 503).ConfigureAwait(false);
            return true;
        }
        return false;
    }

    /// <summary>Binds a recorded request to this browser and sends it to sign in: the sign-in page, or straight to the one way there is.</summary>
    private static async Task SignInForAsync(HttpContext context, Guid id, string binding)
    {
        var services = context.RequestServices;
        var identity = services.GetRequiredService<IOptions<AroniaIdentityOptions>>().Value;
        var providers = services.GetRequiredService<IdentityProviders>().All;
        var local = providers.Count == 0 && IsLocalDevelopment(context);
        context.Response.Cookies.Append(BindingCookie + id.ToString("N"), binding, BindingCookieOptions(context));
        if (!identity.BuiltInUsers && providers.Count == 1)
        {
            // One way to sign in: straight to the provider.
            await ChallengeAsync(context, providers[0], id).ConfigureAwait(false);
            return;
        }
        if (!identity.BuiltInUsers && local)
        {
            // Development on this machine without a provider or built-in users: the local developer identity signs in (as POST /auth/local).
            await SignedInAsync(context, id, await services.GetRequiredService<UserAccounts>().LocalDeveloperSignedInAsync(context.RequestAborted).ConfigureAwait(false))
                .ConfigureAwait(false);
            return;
        }
        Redirect(context, $"{context.Request.PathBase}/oauth/signin?request={id}");
    }

    /// <summary>Sends the browser to an identity provider for the request.</summary>
    internal static async Task ChallengeAsync(HttpContext context, IdentityProvider provider, Guid requestId)
    {
        var properties = new AuthenticationProperties { RedirectUri = $"{context.Request.PathBase}/oauth/consent?request={requestId}" };
        properties.Items[RequestItem] = requestId.ToString();
        await context.ChallengeAsync(provider.Scheme, properties).ConfigureAwait(false);
    }

    /// <summary>Someone signed in for a request: they are bound to it, their session starts, and the browser goes to the consent page.</summary>
    internal static async Task SignedInAsync(HttpContext context, Guid requestId, SignedIn signedIn, bool json = false)
    {
        var server = context.RequestServices.GetRequiredService<AuthorizationServer>();
        await server.BindUserAsync(requestId, signedIn.User.Id, context.RequestAborted).ConfigureAwait(false);
        IdentitySessions.Start(context, signedIn);
        // A sign-in to the host's own pages goes back where it started; an app's request goes on to the consent page.
        var consent = await server.CompleteSessionSignInAsync(requestId, context.RequestAborted).ConfigureAwait(false)
            ?? $"{context.Request.PathBase}/oauth/consent?request={requestId}";
        if (json)
        {
            await WriteJsonAsync(context, new JsonObject { ["redirect"] = consent }, "no-store").ConfigureAwait(false);
        }
        else
        {
            context.Response.StatusCode = StatusCodes.Status303SeeOther;
            context.Response.Headers.Location = consent;
            context.Response.Headers.CacheControl = "no-store";
        }
    }

    /// <summary>A development host reached over loopback, not from a web page (the checks of the local developer identity).</summary>
    internal static bool IsLocalDevelopment(HttpContext context) =>
        context.RequestServices.GetRequiredService<IOptions<AroniaHostOptions>>().Value.EnvironmentKind == EnvironmentKind.Development &&
        DevelopmentTokenAuthenticator.IsLoopback(context) && DevelopmentTokenAuthenticator.LocalRequestRefusal(context.Request) is null;

    internal static CookieOptions BindingCookieOptions(HttpContext context) => new()
    {
        HttpOnly = true,
        Secure = IdentityCookies.Secure(context),
        // Lax: the browser comes back from the identity provider with a top-level GET.
        SameSite = SameSiteMode.Lax,
        Path = $"{context.Request.PathBase}/oauth",
        MaxAge = TimeSpan.FromMinutes(10),
        IsEssential = true,
    };

    private static async Task CallbackAsync(HttpContext context, string scheme)
    {
        var handlers = context.RequestServices.GetRequiredService<IAuthenticationHandlerProvider>();
        if (context.RequestServices.GetRequiredService<IdentityProviders>().ByScheme(scheme) is null)
        {
            await ConsentPage.ErrorAsync(context, "SignIn.FailedTitle", "SignIn.NoProvider", 404).ConfigureAwait(false);
            return;
        }
        // The OIDC handler does the callback (state, correlation, nonce, the code exchange with PKCE, the ID token's
        // signature, issuer, audience and lifetime) and then calls OnTicketReceived below. Hosts that use the
        // authentication middleware let it run there first; this endpoint covers hosts that don't.
        if (await handlers.GetHandlerAsync(context, scheme).ConfigureAwait(false) is IAuthenticationRequestHandler handler &&
            await handler.HandleRequestAsync().ConfigureAwait(false))
        {
            return;
        }
        await ConsentPage.ErrorAsync(context, "SignIn.FailedTitle", "SignIn.ProviderAnswer", 400).ConfigureAwait(false);
    }

    /// <summary>
    /// The provider signed the user in: the domain core maps them to an Aronia user (linking, just-in-time provisioning,
    /// role mapping, disabled users refused), who is bound to the request; then the consent page.
    /// </summary>
    public static async Task OnTicketReceivedAsync(TicketReceivedContext context)
    {
        context.HandleResponse();
        var http = context.HttpContext;
        var principal = context.Principal;
        var provider = http.RequestServices.GetRequiredService<IdentityProviders>().ByScheme(context.Scheme.Name);
        if (provider is not null && principal?.FindFirst("sub")?.Value is { Length: > 0 } stepUpSubject &&
            context.Properties?.Items.TryGetValue(StepUpItem, out var stepUp) == true && Guid.TryParse(stepUp, out var sessionId))
        {
            await StepUpReceivedAsync(context, provider, stepUpSubject, sessionId).ConfigureAwait(false);
            return;
        }
        if (provider is null || context.Properties?.Items.TryGetValue(RequestItem, out var value) != true || !Guid.TryParse(value, out var requestId) ||
            principal?.FindFirst("sub")?.Value is not { Length: > 0 } subject)
        {
            await ConsentPage.ErrorAsync(http, "SignIn.FailedTitle", "SignIn.ProviderNoSubject", 400).ConfigureAwait(false);
            return;
        }
        var verified = principal.FindFirst("email_verified")?.Value is { } v ? bool.TryParse(v, out var b) ? b : (bool?)null : null;
        var options = provider.Options;
        var signIn = new ExternalSignIn(provider.Name, provider.Issuer, subject, principal.FindFirst("email")?.Value, verified, principal.FindFirst("name")?.Value)
        {
            TrustEmailWithoutVerification = options.TrustEmailWithoutVerification,
            LinkByEmail = options.LinkByEmail,
            Provisioning = options.Provisioning,
            Roles = options.RoleClaim is { Length: > 0 } claim ? options.MapRoles(principal.FindAll(claim).Select(c => c.Value)) : null,
            // A sign-in the provider's step-up rule accepts (amr/acr) starts the session stepped up as of its auth_time, when
            // that is recent (the core checks); without auth_time it doesn't count.
            StepUpAt = options.MeetsStepUp(principal.FindAll("amr").Select(c => c.Value), principal.FindFirst("acr")?.Value) ? AuthTimeOf(principal) : null,
        };
        try
        {
            var signedIn = await http.RequestServices.GetRequiredService<UserAccounts>().ExternalSignInAsync(signIn, http.RequestAborted).ConfigureAwait(false);
            await SignedInAsync(http, requestId, signedIn).ConfigureAwait(false);
        }
        catch (UserAccountException ex)
        {
            var t = PageText.Of(http);
            await AuthPage.ErrorAsync(http, t, t[ex.Reason == UserAccountException.SignInElsewhere ? "SignIn.UsualWayTitle" : "SignIn.RefusedTitle"], t.Of(ex), 403).ConfigureAwait(false);
        }
        catch (OAuthClientException ex)
        {
            var t = PageText.Of(http);
            await AuthPage.ErrorAsync(http, t, t["SignIn.FailedTitle"], t.Of(ex), 400).ConfigureAwait(false);
        }
    }

    /// <summary>The ID token's <c>auth_time</c> (seconds since the epoch), when it has one.</summary>
    internal static DateTimeOffset? AuthTimeOf(System.Security.Claims.ClaimsPrincipal principal) =>
        long.TryParse(principal.FindFirst("auth_time")?.Value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var seconds) &&
        seconds is > 0 and < 253402300799
            ? DateTimeOffset.FromUnixTimeSeconds(seconds)
            : null;

    [LoggerMessage(Level = LogLevel.Warning, Message = "A sign-in through {Provider} didn't complete")]
    private static partial void LogRemoteFailure(ILogger logger, string provider, Exception? exception);

    public static async Task OnRemoteFailureAsync(RemoteFailureContext context)
    {
        context.HandleResponse();
        // The page has words of its own; what went wrong is in the log, for whoever runs the host.
        LogRemoteFailure(context.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Aronia.Identity.Providers"), context.Scheme.Name, context.Failure);
        await ConsentPage.ErrorAsync(context.HttpContext, "SignIn.FailedTitle", "SignIn.RemoteFailure", 400).ConfigureAwait(false);
    }

    private static async Task ConsentAsync(HttpContext context)
    {
        var server = context.RequestServices.GetRequiredService<AuthorizationServer>();
        if (!Guid.TryParse(context.Request.Query["request"].ToString(), out var id))
        {
            await ConsentPage.ErrorAsync(context, "Consent.NothingTitle", "SignIn.NoRequest", 400).ConfigureAwait(false);
            return;
        }
        try
        {
            var pending = await server.GetPendingAsync(id, context.Request.Cookies[BindingCookie + id.ToString("N")], IssuerOf(context), context.RequestAborted).ConfigureAwait(false);
            if (await server.RememberedAsync(pending, context.RequestAborted).ConfigureAwait(false) is { } connection)
            {
                // Consent remembered: this connection already covers what is asked, so the app gets a code without asking again.
                var location = await server.ReauthorizeAsync(pending, connection, context.RequestAborted).ConfigureAwait(false);
                context.Response.Cookies.Delete(BindingCookie + id.ToString("N"), BindingCookieOptions(context));
                context.Response.StatusCode = StatusCodes.Status303SeeOther;
                context.Response.Headers.Location = location;
                context.Response.Headers.CacheControl = "no-store";
                return;
            }
            await ConsentPage.RenderAsync(context, pending).ConfigureAwait(false);
        }
        catch (OAuthClientException ex)
        {
            var t = PageText.Of(context);
            await AuthPage.ErrorAsync(context, t, t["Consent.CantApproveTitle"], t.Of(ex), 400).ConfigureAwait(false);
        }
    }

    private static async Task DecideAsync(HttpContext context)
    {
        var server = context.RequestServices.GetRequiredService<AuthorizationServer>();
        var issuer = IssuerOf(context);
        if (!IsSameOrigin(context, issuer) || !context.Request.HasFormContentType)
        {
            await ConsentPage.ErrorAsync(context, "Page.Refused", "Consent.FormFromPage", 403).ConfigureAwait(false);
            return;
        }
        var form = await context.Request.ReadFormAsync(context.RequestAborted).ConfigureAwait(false);
        if (!Guid.TryParse(form["request"].ToString(), out var id))
        {
            await ConsentPage.ErrorAsync(context, "Consent.NothingTitle", "Consent.NoRequest", 400).ConfigureAwait(false);
            return;
        }
        try
        {
            var pending = await server.GetPendingAsync(id, context.Request.Cookies[BindingCookie + id.ToString("N")], IssuerOf(context), context.RequestAborted).ConfigureAwait(false);
            if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(form["csrf"].ToString()), Encoding.UTF8.GetBytes(pending.Csrf)))
            {
                await ConsentPage.ErrorAsync(context, "Page.Refused", "Consent.FormStale", 403).ConfigureAwait(false);
                return;
            }
            var approve = form["decision"].ToString() == "approve";
            if (pending.Request.Device is not null)
            {
                // A device sign-in: nothing to redirect to; the CLI's next poll gets the answer.
                if (approve)
                {
                    await server.ApproveDeviceAsync(pending, [.. form["scope"].OfType<string>()], context.RequestAborted).ConfigureAwait(false);
                }
                else
                {
                    await server.DenyDeviceAsync(pending, context.RequestAborted).ConfigureAwait(false);
                }
                context.Response.Cookies.Delete(BindingCookie + id.ToString("N"), BindingCookieOptions(context));
                var t = PageText.Of(context, pending.User);
                var title = t[approve ? "Device.SignedInTitle" : "Device.DeclinedTitle"];
                await AuthPage.WriteAsync(context, t, title, approve
                    ? $"<h1>{Encode(title)}</h1><p>{t.Html("Device.SignedIn", $"<span class=\"host\">{Encode(pending.Request.UserCode)}</span>", $"<strong>{Encode(pending.User.Id)}</strong>")}</p>"
                    : $"<h1>{Encode(title)}</h1><p>{Encode(t["Device.Declined"])}</p>", 200, null).ConfigureAwait(false);
                return;
            }
            var location = approve
                ? await server.ApproveAsync(pending, [.. form["scope"].OfType<string>()], context.RequestAborted).ConfigureAwait(false)
                : await server.DenyAsync(pending, context.RequestAborted).ConfigureAwait(false);
            context.Response.Cookies.Delete(BindingCookie + id.ToString("N"), BindingCookieOptions(context));
            context.Response.StatusCode = StatusCodes.Status303SeeOther;
            context.Response.Headers.Location = location;
            context.Response.Headers.CacheControl = "no-store";
        }
        catch (OAuthClientException ex)
        {
            var t = PageText.Of(context);
            await AuthPage.ErrorAsync(context, t, t["Consent.CantApproveTitle"], t.Of(ex), 400).ConfigureAwait(false);
        }
    }

    /// <summary>A form post from this site: <c>Sec-Fetch-Site: same-origin</c> when the browser sends it, else a matching <c>Origin</c> when sent.</summary>
    internal static bool IsSameOrigin(HttpContext context, string issuer)
    {
        var site = context.Request.Headers["Sec-Fetch-Site"].ToString();
        if (site.Length > 0)
        {
            return site == "same-origin";
        }
        var origin = context.Request.Headers.Origin.ToString();
        if (origin.Length == 0)
        {
            return true;
        }
        var self = new Uri(issuer);
        return RequestUrl.TryParse(origin, out var uri) && uri.Scheme == self.Scheme && string.Equals(uri.Authority, self.Authority, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task TokenAsync(HttpContext context)
    {
        var server = context.RequestServices.GetRequiredService<AuthorizationServer>();
        context.Response.Headers.Pragma = "no-cache";
        if (!context.Request.HasFormContentType)
        {
            await OAuthErrorAsync(context, new OAuthException("invalid_request", "Send the token request as application/x-www-form-urlencoded.")).ConfigureAwait(false);
            return;
        }
        var form = await context.Request.ReadFormAsync(context.RequestAborted).ConfigureAwait(false);
        var basic = BasicCredentialsOf(context.Request);
        try
        {
            if (basic is { ClientId: null })
            {
                throw new OAuthException("invalid_client", "The Authorization header's client credentials aren't valid Basic credentials.", 401);
            }
            var issued = await server.TokenAsync(IssuerOf(context), name => Single(form, name), name => Repeated(form, name),
                basic is { ClientId: { } id, Secret: { } secret } ? new BasicCredentials(id, secret) : null, context.RequestAborted).ConfigureAwait(false);
            var body = new JsonObject
            {
                ["access_token"] = issued.AccessToken,
                ["token_type"] = "Bearer",
                ["expires_in"] = issued.ExpiresIn,
            };
            if (issued.RefreshToken is { } refresh)
            {
                body["refresh_token"] = refresh;
            }
            body["scope"] = issued.Scope;
            await WriteJsonAsync(context, body, "no-store").ConfigureAwait(false);
        }
        catch (OAuthException ex)
        {
            if (ex.Status == StatusCodes.Status401Unauthorized && basic is not null)
            {
                context.Response.Headers.WWWAuthenticate = "Basic realm=\"aronia\"";
            }
            await OAuthErrorAsync(context, ex).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Client credentials from an <c>Authorization: Basic</c> header (RFC 6749 section 2.3.1: the id and secret each
    /// form-urlencoded); null without one, and (null, null) when it is malformed.
    /// </summary>
    private static (string? ClientId, string? Secret)? BasicCredentialsOf(HttpRequest request)
    {
        var header = request.Headers.Authorization.ToString();
        if (!header.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        try
        {
            var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(header[6..].Trim()));
            var colon = decoded.IndexOf(':', StringComparison.Ordinal);
            return colon <= 0 ? (null, null) : (Uri.UnescapeDataString(decoded[..colon].Replace('+', ' ')), Uri.UnescapeDataString(decoded[(colon + 1)..].Replace('+', ' ')));
        }
        catch (FormatException)
        {
            return (null, null);
        }
    }

    /// <summary>Dynamic client registration (RFC 7591): a JSON body of client metadata; 201 with the client's id, or an RFC 7591 error.</summary>
    private static async Task RegisterAsync(HttpContext context)
    {
        var server = context.RequestServices.GetRequiredService<AuthorizationServer>();
        if (context.Request.ContentType?.StartsWith("application/json", StringComparison.OrdinalIgnoreCase) != true || context.Request.ContentLength > ClientMetadataResolver.MaxDocumentBytes)
        {
            await OAuthErrorAsync(context, new OAuthException("invalid_client_metadata", "Send the client metadata as a JSON object (application/json, at most 16 KB).")).ConfigureAwait(false);
            return;
        }
        JsonObject? body;
        const int chunkSize = 4096;
        var buffer = ArrayPool<byte>.Shared.Rent(chunkSize);
        try
        {
            try
            {
                using var limited = new MemoryStream(context.Request.ContentLength is { } contentLength && contentLength > 0 ? (int)Math.Min(contentLength, ClientMetadataResolver.MaxDocumentBytes) : 0);
                int read;
                while ((read = await context.Request.Body.ReadAsync(buffer.AsMemory(0, chunkSize), context.RequestAborted).ConfigureAwait(false)) > 0)
                {
                    if (limited.Length + read > ClientMetadataResolver.MaxDocumentBytes)
                    {
                        throw new OAuthException("invalid_client_metadata", "The client metadata is too large (at most 16 KB).");
                    }
                    limited.Write(buffer, 0, read);
                }
                body = RequestJson.Parse(limited.GetBuffer().AsMemory(0, (int)limited.Length).Span) as JsonObject;
                if (HoldsNul(body))
                {
                    throw new OAuthException("invalid_client_metadata", "The client metadata holds a NUL character.");
                }
            }
            catch (System.Text.Json.JsonException)
            {
                body = null;
            }
            catch (OAuthException ex)
            {
                await OAuthErrorAsync(context, ex).ConfigureAwait(false);
                return;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
        if (body is null)
        {
            await OAuthErrorAsync(context, new OAuthException("invalid_client_metadata", "The client metadata isn't a JSON object.")).ConfigureAwait(false);
            return;
        }
        try
        {
            var registered = await server.RegisterAsync(body, context.Connection.RemoteIpAddress?.ToString(), context.RequestAborted).ConfigureAwait(false);
            context.Response.StatusCode = StatusCodes.Status201Created;
            await WriteJsonAsync(context, registered, "no-store").ConfigureAwait(false);
        }
        catch (OAuthException ex)
        {
            await OAuthErrorAsync(context, ex).ConfigureAwait(false);
        }
    }

    /// <summary>The device authorization endpoint (RFC 8628 section 3.1), for the CLI.</summary>
    private static async Task DeviceAuthorizationAsync(HttpContext context)
    {
        var server = context.RequestServices.GetRequiredService<AuthorizationServer>();
        context.Response.Headers.Pragma = "no-cache";
        if (!context.Request.HasFormContentType)
        {
            await OAuthErrorAsync(context, new OAuthException("invalid_request", "Send the request as application/x-www-form-urlencoded.")).ConfigureAwait(false);
            return;
        }
        var form = await context.Request.ReadFormAsync(context.RequestAborted).ConfigureAwait(false);
        try
        {
            var device = await server.DeviceAuthorizeAsync(IssuerOf(context), name => Single(form, name), name => Repeated(form, name), context.Connection.RemoteIpAddress?.ToString(),
                context.RequestAborted).ConfigureAwait(false);
            await WriteJsonAsync(context, new JsonObject
            {
                ["device_code"] = device.DeviceCode,
                ["user_code"] = device.UserCode,
                ["verification_uri"] = device.VerificationUri,
                ["verification_uri_complete"] = device.VerificationUriComplete,
                ["expires_in"] = device.ExpiresIn,
                ["interval"] = device.Interval,
            }, "no-store").ConfigureAwait(false);
        }
        catch (OAuthException ex)
        {
            await OAuthErrorAsync(context, ex).ConfigureAwait(false);
        }
    }

    internal const string DeviceCookie = "aronia_device";

    /// <summary>
    /// The device page (<c>GET /oauth/device</c>, <c>?user_code=</c> fills the field in): the person enters the code their
    /// terminal shows. Its form's CSRF value is bound to this browser by a <c>SameSite=Strict</c> cookie.
    /// </summary>
    private static async Task DevicePageAsync(HttpContext context)
    {
        var csrf = AuthorizationServer.Secret();
        context.Response.Cookies.Append(IdentityCookies.Name(context, DeviceCookie), csrf, new CookieOptions
        {
            HttpOnly = true,
            Secure = IdentityCookies.Secure(context),
            SameSite = SameSiteMode.Strict,
            Path = $"{context.Request.PathBase}/oauth/device",
            MaxAge = TimeSpan.FromMinutes(30),
            IsEssential = true,
        });
        await ConsentPage.DeviceAsync(context, csrf, AuthorizationServer.NormalizeUserCode(context.Request.Query["user_code"].ToString()) is { Length: > 0 } code
            ? AuthorizationServer.FormatUserCode(code) : null, null, 200).ConfigureAwait(false);
    }

    /// <summary>The device page's form: the code (throttled per IP address) starts a request, then sign-in and the consent page, which shows the code again.</summary>
    private static async Task DeviceCodeAsync(HttpContext context)
    {
        var issuer = IssuerOf(context);
        if (!IsSameOrigin(context, issuer) || !context.Request.HasFormContentType)
        {
            await ConsentPage.ErrorAsync(context, "Page.Refused", "Form.FromPage", 403).ConfigureAwait(false);
            return;
        }
        var form = await context.Request.ReadFormAsync(context.RequestAborted).ConfigureAwait(false);
        var cookie = context.Request.Cookies[IdentityCookies.Name(context, DeviceCookie)];
        if (cookie is null || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(form["csrf"].ToString()), Encoding.UTF8.GetBytes(cookie)))
        {
            await ConsentPage.ErrorAsync(context, "Page.Refused", "Form.StaleReopen", 403).ConfigureAwait(false);
            return;
        }
        if (await SignInUnavailableAsync(context).ConfigureAwait(false))
        {
            return;
        }
        var server = context.RequestServices.GetRequiredService<AuthorizationServer>();
        try
        {
            var (id, binding) = await server.BeginDeviceAsync(issuer, form["user_code"].ToString(), context.Connection.RemoteIpAddress?.ToString(), context.RequestAborted)
                .ConfigureAwait(false);
            await SignInForAsync(context, id, binding).ConfigureAwait(false);
        }
        catch (OAuthClientException ex)
        {
            await ConsentPage.DeviceAsync(context, cookie, null, PageText.Of(context).Of(ex), ex.Error == "slow_down" ? 429 : 400).ConfigureAwait(false);
        }
    }

    private static async Task RevokeAsync(HttpContext context)
    {
        var server = context.RequestServices.GetRequiredService<AuthorizationServer>();
        if (!context.Request.HasFormContentType)
        {
            await OAuthErrorAsync(context, new OAuthException("invalid_request", "Send the revocation request as application/x-www-form-urlencoded.")).ConfigureAwait(false);
            return;
        }
        var form = await context.Request.ReadFormAsync(context.RequestAborted).ConfigureAwait(false);
        try
        {
            await server.RevokeTokenAsync(Single(form, "token"), Single(form, "client_id"), context.RequestAborted).ConfigureAwait(false);
            context.Response.StatusCode = StatusCodes.Status200OK;
            context.Response.Headers.CacheControl = "no-store";
        }
        catch (OAuthException ex)
        {
            await OAuthErrorAsync(context, ex).ConfigureAwait(false);
        }
    }

    /// <summary>Whether a parameter was given more than once (a repeated <c>resource</c> is <c>invalid_target</c>, RFC 8707 section 2).</summary>
    private static bool Repeated(IEnumerable<KeyValuePair<string, Microsoft.Extensions.Primitives.StringValues>> values, string name) =>
        values.Any(v => v.Key == name && v.Value.Count > 1);

    /// <summary>A parameter given once; a repeated parameter is refused (RFC 6749 section 3.1) by reading as absent.</summary>
    private static string? Single(IEnumerable<KeyValuePair<string, Microsoft.Extensions.Primitives.StringValues>> values, string name)
    {
        foreach (var (key, value) in values)
        {
            if (key == name)
            {
                return value.Count == 1 && value[0] is { Length: > 0 and <= 4096 } text ? text : null;
            }
        }
        return null;
    }

    private static string ErrorRedirect(string redirectUri, string error, string description, string? state, string issuer)
    {
        var separator = redirectUri.Contains('?', StringComparison.Ordinal) ? '&' : '?';
        var location = $"{redirectUri}{separator}error={Uri.EscapeDataString(error)}&error_description={Uri.EscapeDataString(description)}&iss={Uri.EscapeDataString(issuer)}";
        return state is null ? location : $"{location}&state={Uri.EscapeDataString(state)}";
    }

    internal static void Redirect(HttpContext context, string location)
    {
        context.Response.StatusCode = StatusCodes.Status302Found;
        context.Response.Headers.Location = location;
        context.Response.Headers.CacheControl = "no-store";
    }

    internal static async Task OAuthErrorAsync(HttpContext context, OAuthException error)
    {
        context.Response.StatusCode = error.Status;
        await WriteJsonAsync(context, new JsonObject { ["error"] = error.Error, ["error_description"] = error.Message }, "no-store").ConfigureAwait(false);
    }

    internal static async Task WriteJsonAsync(HttpContext context, JsonObject body, string cacheControl)
    {
        context.Response.Headers.CacheControl = cacheControl;
        context.Response.Headers.XContentTypeOptions = "nosniff";
        context.Response.ContentType = "application/json; charset=utf-8";
        await context.Response.WriteAsync(body.ToJsonString(), context.RequestAborted).ConfigureAwait(false);
    }

    private static JsonArray Array(IEnumerable<string> values) => new([.. values.Select(v => (JsonNode)v)]);

    internal static string Encode(string? value) => PageText.Encode(value);
}
