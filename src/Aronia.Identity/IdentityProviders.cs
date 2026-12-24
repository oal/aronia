using Aronia.AspNetCore;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace Aronia.Identity;

/// <summary>A configured identity provider: its name, authentication scheme, callback path and options.</summary>
public sealed record IdentityProvider(string Name, string Scheme, string CallbackPath, AroniaOidcOptions Options)
{
    /// <summary>What the sign-in page calls it: its display name, else its authority's host.</summary>
    public string DisplayName => Options.DisplayName ?? (Uri.TryCreate(Options.Authority, UriKind.Absolute, out var uri) ? uri.Host : Name);

    /// <summary>Its issuer as user logins are keyed by (the authority without a trailing slash).</summary>
    public string Issuer => Options.Authority!.TrimEnd('/');

    /// <summary>The roles its groups can map to; null when a sign-in through it reads no groups.</summary>
    public IReadOnlySet<string>? Roles => Options.RoleClaim is { Length: > 0 } ? Options.RoleMappings.Values.SelectMany(r => r).ToHashSet(StringComparer.Ordinal) : null;
}

/// <summary>
/// The identity providers people sign in through (docs/spec/09-security.md#identity): <c>Aronia:Identity:Oidc</c> as
/// the provider <c>oidc</c> (scheme <c>aronia.oidc</c>, callback <c>/oauth/callback</c>, as in M7) and each of
/// <c>Aronia:Identity:Providers:{name}</c> (scheme <c>aronia.oidc.{name}</c>, callback <c>/oauth/callback/{name}</c>).
/// Each is ASP.NET Core's OpenID Connect handler, which checks state, nonce, PKCE and the ID token.
/// </summary>
public sealed class IdentityProviders(IOptions<AroniaIdentityOptions> options)
{
    public IReadOnlyList<IdentityProvider> All { get; } = [.. options.Value.ConfiguredProviders.Select(p => Create(p.Name, p.Options))];

    public IdentityProvider? Find(string? name) => All.FirstOrDefault(p => p.Name == name);

    public IdentityProvider? ByScheme(string? scheme) => All.FirstOrDefault(p => p.Scheme == scheme);

    internal static IdentityProvider Create(string name, AroniaOidcOptions provider) => name == AroniaIdentityOptions.LegacyProvider
        ? new IdentityProvider(name, IdentityEndpoints.OidcScheme, "/oauth/callback", provider)
        : new IdentityProvider(name, IdentityEndpoints.OidcScheme + "." + name, "/oauth/callback/" + name, provider);

    internal static IEnumerable<IdentityProvider> Configured(AroniaIdentityOptions options) => options.ConfiguredProviders.Select(p => Create(p.Name, p.Options));
}

/// <summary>Adds an authentication scheme for each configured provider besides <c>aronia.oidc</c> (which <c>AddIdentity()</c> registers itself).</summary>
internal sealed class ProviderSchemes(IOptions<AroniaIdentityOptions> identity) : IConfigureOptions<AuthenticationOptions>
{
    public void Configure(AuthenticationOptions options)
    {
        foreach (var provider in IdentityProviders.Configured(identity.Value).Where(p => p.Scheme != IdentityEndpoints.OidcScheme))
        {
            if (options.Schemes.All(s => s.Name != provider.Scheme))
            {
                options.AddScheme(provider.Scheme, scheme =>
                {
                    scheme.HandlerType = typeof(CmsOpenIdConnectHandler);
                    scheme.DisplayName = provider.DisplayName;
                });
            }
        }
    }
}

/// <summary>Configures the OpenID Connect handler of every provider's scheme from its options.</summary>
internal sealed class ProviderOidcOptions(IOptions<AroniaIdentityOptions> identity) : IConfigureNamedOptions<OpenIdConnectOptions>
{
    public void Configure(OpenIdConnectOptions options) => Configure(Options.DefaultName, options);

    public void Configure(string? name, OpenIdConnectOptions oidc)
    {
        if (name is null || !(name == IdentityEndpoints.OidcScheme || name.StartsWith(IdentityEndpoints.OidcScheme + ".", StringComparison.Ordinal)))
        {
            return;
        }
        var provider = IdentityProviders.Configured(identity.Value).FirstOrDefault(p => p.Scheme == name);
        // Without a provider the legacy scheme stays registered with inert values (so hosts with the authentication
        // middleware start), and nothing ever challenges it.
        oidc.Authority = provider?.Options.Authority ?? "https://oidc.invalid";
        oidc.ClientId = provider?.Options.ClientId ?? "unconfigured";
        oidc.ClientSecret = provider?.Options.ClientSecret;
        oidc.RequireHttpsMetadata = provider?.Options.RequireHttpsMetadata ?? true;
        oidc.ResponseType = "code";
        // Query, not form_post: the browser's return is a top-level GET, so SameSite=Lax cookies (correlation, nonce,
        // the request binding) come with it.
        oidc.ResponseMode = "query";
        oidc.UsePkce = true;
        oidc.CallbackPath = provider?.CallbackPath ?? "/oauth/callback";
        oidc.SignInScheme = IdentityEndpoints.ExternalScheme;
        oidc.MapInboundClaims = false;
        oidc.SaveTokens = false;
        oidc.GetClaimsFromUserInfoEndpoint = false;
        oidc.Scope.Clear();
        foreach (var scope in (provider?.Options.Scopes ?? "openid").Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            oidc.Scope.Add(scope);
        }
        oidc.CorrelationCookie.SameSite = SameSiteMode.Lax;
        oidc.NonceCookie.SameSite = SameSiteMode.Lax;
        // Secure over https and with an https issuer, and still usable on http://localhost in development.
        oidc.CorrelationCookie.SecurePolicy = oidc.NonceCookie.SecurePolicy =
            IdentityCookies.HttpsIssuer(identity.Value) ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;
        oidc.Events.OnTicketReceived = IdentityEndpoints.OnTicketReceivedAsync;
        oidc.Events.OnRemoteFailure = IdentityEndpoints.OnRemoteFailureAsync;
    }
}

/// <summary>
/// The OpenID Connect handler, answering a provider's return on the CMS's host name only: the authentication middleware asks it
/// about every request, and the same path on a site's own host name is the site's.
/// </summary>
internal sealed class CmsOpenIdConnectHandler(IOptionsMonitor<OpenIdConnectOptions> options, Microsoft.Extensions.Logging.ILoggerFactory logger, System.Text.Encodings.Web.HtmlEncoder htmlEncoder,
    System.Text.Encodings.Web.UrlEncoder encoder, HostNames names) : OpenIdConnectHandler(options, logger, htmlEncoder, encoder)
{
    public override async Task<bool> ShouldHandleRequestAsync() => names.On(Context).Cms && await base.ShouldHandleRequestAsync().ConfigureAwait(false);
}
