using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Aronia.AspNetCore;
using Aronia.Operations.Users;

namespace Aronia.Identity;

/// <summary>
/// Sessions on the host's own pages (docs/spec/09-security.md#identity): signing in on them (a passkey, a password, an
/// identity provider, an invitation or recovery link) starts one, kept in the session cookie (HttpOnly,
/// <c>SameSite=Strict</c>, Secure over https and with an https issuer; only a hash of its secret is stored). A session records how and when the
/// person signed in, which later steps (approvals' step-up) check; it never authenticates the APIs. The cookie's name
/// is <see cref="CookieName"/>'s.
/// </summary>
public static class IdentitySessions
{
    /// <summary>The session cookie's default name (<c>Aronia:Identity:SessionCookie</c> unset, and outside development or on port 80 or 443).</summary>
    public const string Cookie = "aronia_session";

    /// <summary>The session cookie's name for a request: what every read and write of it uses (<see cref="IdentityCookies.Name"/>).</summary>
    public static string CookieName(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.RequestServices.GetRequiredService<IOptions<AroniaIdentityOptions>>().Value.SessionCookie is { } configured && !string.IsNullOrWhiteSpace(configured)
            ? configured
            : IdentityCookies.Name(context, Cookie);
    }

    /// <summary>The session the request's cookie names, while it is good and its user enabled; else null.</summary>
    public static Task<SessionInfo?> GetAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.RequestServices.GetRequiredService<UserAccounts>().GetSessionAsync(context.Request.Cookies[CookieName(context)], context.RequestAborted);
    }

    /// <summary>Removes the session cookie (sign-out).</summary>
    internal static void End(HttpContext context) =>
        context.Response.Cookies.Delete(CookieName(context), new CookieOptions
        {
            HttpOnly = true,
            Secure = IdentityCookies.Secure(context),
            SameSite = SameSiteMode.Strict,
            Path = context.Request.PathBase.HasValue ? context.Request.PathBase.Value : "/",
        });

    internal static void Start(HttpContext context, SignedIn signedIn) =>
        context.Response.Cookies.Append(CookieName(context), signedIn.SessionSecret, new CookieOptions
        {
            HttpOnly = true,
            Secure = IdentityCookies.Secure(context),
            SameSite = SameSiteMode.Strict,
            Path = context.Request.PathBase.HasValue ? context.Request.PathBase.Value : "/",
            // Relative, so a browser whose clock differs from the server's keeps it as long.
            MaxAge = signedIn.Session.ExpiresAt - signedIn.Session.CreatedAt,
            IsEssential = true,
        });
}

/// <summary>
/// The names of the identity pages' cookies that aren't per flow (the session, recovery's and the device page's form
/// cookies, the external sign-in cookie). Browsers keep cookies per host name, not per port, so in development a request
/// on a port other than 80 or 443 gets the port in the name (<c>aronia_session_5280</c>): two hosts on one machine then
/// don't replace each other's cookies. Elsewhere the name is the base name. The port is the request's, which the browser
/// sends on every request to that host, so writing and reading agree. Not a boundary: the same host name on another port
/// can read the cookie whatever its name.
/// </summary>
internal static class IdentityCookies
{
    /// <summary>
    /// Whether a cookie is <c>Secure</c>: the request came over https, or the issuer, the address people sign in at, is https.
    /// A proxy that ends TLS and isn't a known one (<c>Aronia:ForwardedHeaders</c>) makes every request look like http.
    /// </summary>
    public static bool Secure(HttpContext context) =>
        context.Request.IsHttps || HttpsIssuer(context.RequestServices.GetRequiredService<IOptions<AroniaIdentityOptions>>().Value);

    public static bool HttpsIssuer(AroniaIdentityOptions identity) =>
        Uri.TryCreate(identity.Issuer, UriKind.Absolute, out var issuer) && issuer.Scheme == Uri.UriSchemeHttps;

    public static string Name(HttpContext context, string name)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrEmpty(name);
        var port = context.Request.Host.Port;
        return port is { } p and not (80 or 443) &&
            context.RequestServices.GetRequiredService<IOptions<AroniaHostOptions>>().Value.EnvironmentKind == EnvironmentKind.Development
            ? $"{name}_{p.ToString(System.Globalization.CultureInfo.InvariantCulture)}"
            : name;
    }
}

/// <summary>
/// The external sign-in cookie's manager: the handler's fixed name, through <see cref="IdentityCookies.Name"/> per request.
/// </summary>
internal sealed class PerPortCookieManager(Microsoft.AspNetCore.Authentication.Cookies.ICookieManager inner) : Microsoft.AspNetCore.Authentication.Cookies.ICookieManager
{
    public string? GetRequestCookie(HttpContext context, string key) => inner.GetRequestCookie(context, IdentityCookies.Name(context, key));

    public void AppendResponseCookie(HttpContext context, string key, string? value, CookieOptions options) =>
        inner.AppendResponseCookie(context, IdentityCookies.Name(context, key), value, options);

    public void DeleteCookie(HttpContext context, string key, CookieOptions options) => inner.DeleteCookie(context, IdentityCookies.Name(context, key), options);
}

/// <summary>Where invitation and recovery links point: the issuer, or, in development without one, the request's own (loopback) address.</summary>
internal sealed class IdentityLinks(IOptions<AroniaIdentityOptions> identity, IOptions<AroniaHostOptions> host, IHttpContextAccessor accessor) : IUserLinks
{
    public string? BaseUrl
    {
        get
        {
            if (identity.Value.Issuer is { Length: > 0 } issuer)
            {
                return issuer.TrimEnd('/');
            }
            return host.Value.EnvironmentKind == EnvironmentKind.Development && accessor.HttpContext is { } context &&
                DevelopmentTokenAuthenticator.IsLoopbackHost(context.Request.Host.Host)
                ? IdentityUrls.IssuerOf(context)
                : null;
        }
    }
}
