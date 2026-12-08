using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Aronia.AspNetCore;
using Aronia.Operations.Users;

namespace Aronia.Identity;

/// <summary>
/// Sessions on the host's own pages (docs/spec/09-security.md#identity): signing in on them (a passkey, a password, an
/// identity provider, an invitation or recovery link) starts one, kept in the <c>aronia_session</c> cookie (HttpOnly,
/// <c>SameSite=Strict</c>, Secure over https; only a hash of its secret is stored). A session records how and when the
/// person signed in, which later steps (approvals' step-up) check; it never authenticates the APIs.
/// </summary>
public static class IdentitySessions
{
    public const string Cookie = "aronia_session";

    /// <summary>The session the request's cookie names, while it is good and its user enabled; else null.</summary>
    public static Task<SessionInfo?> GetAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.RequestServices.GetRequiredService<UserAccounts>().GetSessionAsync(context.Request.Cookies[Cookie], context.RequestAborted);
    }

    /// <summary>Removes the session cookie (sign-out).</summary>
    internal static void End(HttpContext context) =>
        context.Response.Cookies.Delete(Cookie, new CookieOptions
        {
            HttpOnly = true,
            Secure = context.Request.IsHttps,
            SameSite = SameSiteMode.Strict,
            Path = context.Request.PathBase.HasValue ? context.Request.PathBase.Value : "/",
        });

    internal static void Start(HttpContext context, SignedIn signedIn) =>
        context.Response.Cookies.Append(Cookie, signedIn.SessionSecret, new CookieOptions
        {
            HttpOnly = true,
            Secure = context.Request.IsHttps,
            SameSite = SameSiteMode.Strict,
            Path = context.Request.PathBase.HasValue ? context.Request.PathBase.Value : "/",
            // Relative, so a browser whose clock differs from the server's keeps it as long.
            MaxAge = signedIn.Session.ExpiresAt - signedIn.Session.CreatedAt,
            IsEssential = true,
        });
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
