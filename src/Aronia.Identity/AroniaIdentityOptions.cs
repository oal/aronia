using Microsoft.Extensions.Options;
using Aronia.AspNetCore;
using Aronia.Email;

namespace Aronia.Identity;

/// <summary>
/// <c>Aronia:Identity</c> (docs/spec/09-security.md#identity): the authorization server's public URL and token
/// lifetimes, built-in users (passkeys, optional passwords, invitations and recovery by email), and the identity
/// providers people sign in through.
/// </summary>
public sealed class AroniaIdentityOptions
{
    public const string Section = "Aronia:Identity";

    /// <summary>
    /// The authorization server's issuer: the host's public base URL (<c>https://cms.example.com</c>). Required outside
    /// development (the host doesn't start without it): unset, it is the request's scheme, host and path base, which a
    /// request's Host header decides. Set it behind a proxy that changes them too.
    /// </summary>
    public string? Issuer { get; set; }

    /// <summary>
    /// The session cookie's name (docs/spec/09-security.md#identity). Unset: <c>aronia_session</c>, and in development on a
    /// port other than 80 or 443 <c>aronia_session_{port}</c>, so hosts on other ports of one machine don't replace each
    /// other's sessions (browsers keep cookies per host name, not per port). Set, it is used as it is, in every environment.
    /// A name is no boundary: anything served on the same host name can read the cookie whatever it is called.
    /// </summary>
    public string? SessionCookie { get; set; }

    /// <summary>How long an access token (<c>aro_</c>) works. Default one hour.</summary>
    public TimeSpan AccessTokenLifetime { get; set; } = TimeSpan.FromHours(1);

    /// <summary>
    /// How long after a person's last sign-in through an identity provider the roles its groups map to (<c>RoleMappings</c>) count
    /// for their connections, personal tokens, work that runs later, and sessions started some other way (a passkey, another
    /// provider). Then such calls are refused with <c>providerSignInRequired</c> until the person signs in through it again, which is
    /// when the groups are read. A session that sign-in started keeps them while it lives, and roles given in Aronia or in
    /// configuration always count. Default 7 days, at most <see cref="LongestMappedRolesMaxAge"/>; zero turns it off.
    /// </summary>
    public TimeSpan MappedRolesMaxAge { get; set; } = TimeSpan.FromDays(7);

    /// <summary>The longest <see cref="MappedRolesMaxAge"/> may be: a year.</summary>
    public static readonly TimeSpan LongestMappedRolesMaxAge = TimeSpan.FromDays(365);

    /// <summary>How long a refresh token works unused. Each use rotates it. Default 30 days.</summary>
    public TimeSpan RefreshTokenLifetime { get; set; } = TimeSpan.FromDays(30);

    /// <summary>The longest a connection (an authorization) lasts, refreshes included; then the user consents again. Default 90 days.</summary>
    public TimeSpan MaxConnectionLifetime { get; set; } = TimeSpan.FromDays(90);

    /// <summary>
    /// How soon after a refresh token was used a second use is taken for a client's retry (refused, the connection
    /// kept) rather than a stolen token (the connection revoked). Default 10 seconds.
    /// </summary>
    public TimeSpan RefreshReuseGrace { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>How long a device code (<c>aronia login --device</c>) waits for its user to approve it. Default 10 minutes.</summary>
    public TimeSpan DeviceCodeLifetime { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>Dynamic client registration (<c>Aronia:Identity:Registration</c>, RFC 7591): MCP hosts that register themselves.</summary>
    public AroniaRegistrationOptions Registration { get; set; } = new();

    /// <summary>
    /// Client ID Metadata Documents on <c>http://</c> loopback URLs (and fetched from loopback addresses). Default: in
    /// development only. Elsewhere a client id must be an <c>https</c> URL on the public internet.
    /// </summary>
    public bool? AllowLoopbackClients { get; set; }

    /// <summary>
    /// Built-in users: people invited by email who sign in with a passkey (or a password, with <see cref="Passwords"/>),
    /// and recover by email. Default true. False makes an OIDC-only installation (sign-in through
    /// <see cref="Providers"/> only; invitations then just tell people to sign in there).
    /// </summary>
    public bool BuiltInUsers { get; set; } = true;

    /// <summary>Passwords besides passkeys for built-in users (hashed with ASP.NET Core Identity's hasher, with lockout). Default false.</summary>
    public bool Passwords { get; set; }

    /// <summary>How long an invitation link works. Default 7 days.</summary>
    public TimeSpan InvitationLifetime { get; set; } = TimeSpan.FromDays(7);

    /// <summary>How long a recovery link works. Default 1 hour.</summary>
    public TimeSpan RecoveryLifetime { get; set; } = TimeSpan.FromHours(1);

    /// <summary>
    /// How long an invitation or recovery link handed to the person who made it works (<c>delivery: link</c>, and the
    /// host's <c>recovery-link</c> command): it passes through a clipboard or a terminal instead of a mailbox. Default 24 hours.
    /// </summary>
    public TimeSpan HandedLinkLifetime { get; set; } = TimeSpan.FromHours(24);

    /// <summary>Recovery by email (<c>Aronia:Identity:Recovery</c>).</summary>
    public AroniaRecoveryOptions Recovery { get; set; } = new();

    /// <summary>
    /// One OIDC provider (<c>Aronia:Identity:Oidc</c>, M7's single provider): it is the provider named <c>oidc</c>, with
    /// its callback at <c>/oauth/callback</c> as before. More go in <see cref="Providers"/>.
    /// </summary>
    public AroniaOidcOptions Oidc { get; set; } = new();

    /// <summary>
    /// Identity providers by name (<c>Aronia:Identity:Providers:{name}</c>: Entra ID, Google, Okta, Keycloak or any OIDC
    /// provider), each with its callback at <c>/oauth/callback/{name}</c>. Names are lower case letters, digits and
    /// dashes; <c>oidc</c> is <see cref="Oidc"/>'s.
    /// </summary>
    public Dictionary<string, AroniaOidcOptions> Providers { get; set; } = new(StringComparer.Ordinal);

    /// <summary>The name of the provider in <see cref="Oidc"/>.</summary>
    public const string LegacyProvider = "oidc";

    /// <summary>Every configured provider, by name: <see cref="Oidc"/> (as <c>oidc</c>) when configured, then <see cref="Providers"/>.</summary>
    public IReadOnlyList<(string Name, AroniaOidcOptions Options)> ConfiguredProviders =>
    [
        .. Oidc.IsConfigured ? [(LegacyProvider, Oidc)] : Array.Empty<(string, AroniaOidcOptions)>(),
        .. Providers.Where(p => p.Value.IsConfigured).OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => (p.Key, p.Value)),
    ];
}

/// <summary>An OIDC provider (Entra ID, Google, Okta, Keycloak, …): authorization code flow with PKCE, and how its sign-ins map to users and roles.</summary>
public sealed class AroniaOidcOptions
{
    /// <summary>The provider's issuer URL (its discovery document is at <c>{Authority}/.well-known/openid-configuration</c>).</summary>
    public string? Authority { get; set; }

    public string? ClientId { get; set; }

    /// <summary>The client secret, for a confidential client registration (keep it in user secrets or the environment).</summary>
    public string? ClientSecret { get; set; }

    /// <summary>The scopes asked for. Default <c>openid profile email</c>.</summary>
    public string Scopes { get; set; } = "openid profile email";

    /// <summary>Whether the provider's metadata must be fetched over HTTPS. Default true; turn it off only for a local provider in development.</summary>
    public bool RequireHttpsMetadata { get; set; } = true;

    /// <summary>The provider's name on the sign-in step (<c>Entra ID</c>). Default: its host.</summary>
    public string? DisplayName { get; set; }

    /// <summary>
    /// Whether an email without an <c>email_verified</c> claim is taken as verified (it then becomes the user's id, which
    /// grants are keyed by). Default false: only <c>email_verified: true</c> is trusted, and a user without it is keyed by
    /// the provider's subject. Turn it on only for a provider that issues verified emails alone (a single-tenant
    /// workforce directory, for example) and omits the claim; an email the provider says isn't verified is never trusted.
    /// </summary>
    public bool TrustEmailWithoutVerification { get; set; }

    /// <summary>
    /// Whether this provider's trusted email (verified, or trusted by <see cref="TrustEmailWithoutVerification"/>) signs in
    /// a user who already signs in another way (a passkey, a password, another identity provider) and links the provider
    /// to them. Default false: a trusted email then finds only a user with no way to sign in yet (invited and not joined,
    /// or created for an address granted in configuration), and anyone else is told to sign in the way they usually do, so
    /// a second provider that vouches for an address can't take over an account the person secured otherwise. Turn it on
    /// for the organisation's own directory, whose addresses are the people's.
    /// </summary>
    public bool LinkByEmail { get; set; }

    /// <summary>
    /// Just-in-time provisioning: a first sign-in by someone who isn't a user yet creates them (with only the roles their
    /// claims map to). Default true. False: only people who are users already (invited, or linked by a verified email)
    /// sign in through this provider.
    /// </summary>
    public bool Provisioning { get; set; } = true;

    /// <summary>
    /// The ID token claim whose values map to roles (<c>roles</c> for Entra ID app roles, <c>groups</c> for Okta or
    /// Keycloak groups). Unset: the provider maps no roles, and grants come from Aronia alone.
    /// </summary>
    public string? RoleClaim { get; set; }

    /// <summary>
    /// Claim values to roles (<c>"cms-editors": ["editor"]</c>). At each sign-in through the provider, the user's roles from
    /// it are replaced with what their claim values map to now (so removing someone from a group takes the role away at
    /// their next sign-in). Values without a mapping grant nothing.
    /// </summary>
    public Dictionary<string, string[]> RoleMappings { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Whether a provider is configured.</summary>
    public bool IsConfigured => !string.IsNullOrWhiteSpace(Authority) && !string.IsNullOrWhiteSpace(ClientId);

    /// <summary>
    /// Which sign-ins through this provider count as a step-up for approvals (docs/spec/09-security.md#approvals): one
    /// whose ID token's <c>amr</c> names one of these methods (default <c>mfa</c>), or whose <c>acr</c> is one of
    /// <see cref="StepUpAcr"/>, or any fresh one with <see cref="StepUpAnySignIn"/>.
    /// </summary>
    public List<string>? StepUpAmr { get; set; }

    /// <summary>Authentication context classes (<c>acr</c>) that count as a step-up through this provider.</summary>
    public List<string> StepUpAcr { get; set; } = [];

    /// <summary>
    /// Any fresh sign-in through this provider counts as a step-up, whatever its <c>amr</c> and <c>acr</c> say: for a
    /// provider that always asks for a second factor itself but doesn't say so in its ID tokens. Fresh is still by the
    /// ID token's <c>auth_time</c> (within five minutes), so a provider that sends none (Dex) never steps up, with this
    /// or any rule. Off by default; without it (or a matching rule) the provider's users step up only with a passkey.
    /// </summary>
    public bool StepUpAnySignIn { get; set; }

    /// <summary>Whether an ID token's <c>amr</c> and <c>acr</c> meet <see cref="StepUpAmr"/>/<see cref="StepUpAcr"/> (or <see cref="StepUpAnySignIn"/> is on).</summary>
    public bool MeetsStepUp(IEnumerable<string> amr, string? acr) =>
        StepUpAnySignIn || amr.Any((StepUpAmr ?? ["mfa"]).Contains) || (acr is not null && StepUpAcr.Contains(acr));

    /// <summary>The roles a set of claim values maps to.</summary>
    public IReadOnlyList<string> MapRoles(IEnumerable<string> values) =>
        [.. values.SelectMany(v => RoleMappings.GetValueOrDefault(v) ?? []).Distinct(StringComparer.Ordinal)];
}

/// <summary>The CMS's origin in a host without the admin: <c>Aronia:Admin:Origin</c> all the same, else the issuer.</summary>
internal sealed class IdentityCmsOrigin(Microsoft.Extensions.Configuration.IConfiguration configuration, IOptions<AroniaIdentityOptions> options) : ICmsOrigin
{
    public string? Configured => configuration["Aronia:Admin:Origin"] is { Length: > 0 } origin ? origin : Issuer;

    public string? Issuer => options.Value.Issuer;
}

/// <summary>Checks <c>Aronia:Identity</c> at startup (a misconfiguration stops the host, docs/spec/02-architecture.md).</summary>
internal sealed partial class AroniaIdentityOptionsValidator(AroniaHostSettings host, EmailOptions email) : IValidateOptions<AroniaIdentityOptions>
{
    public ValidateOptionsResult Validate(string? name, AroniaIdentityOptions options)
    {
        var failures = new List<string>();
        if (options.AllowLoopbackClients == true && host.Value.EnvironmentKind != EnvironmentKind.Development)
        {
            failures.Add("Aronia:Identity:AllowLoopbackClients is true, but the environment isn't development. Remove it: a client id on a loopback address is for local development only.");
        }
        if (string.Equals(email.Sender, "development", StringComparison.OrdinalIgnoreCase) && host.Value.EnvironmentKind != EnvironmentKind.Development && !host.Value.SiteOnly)
        {
            failures.Add("Aronia:Email:Sender is development, but the environment isn't: that sender writes invitation and recovery links to the log. Set Aronia:Email:Smtp, " +
                "or Sender to none, where an administrator hands out the links (delivery: link).");
        }
        if (string.IsNullOrWhiteSpace(options.Issuer))
        {
            // A site-only host signs nobody in.
            if (host.Value.EnvironmentKind != EnvironmentKind.Development && !host.Value.SiteOnly)
            {
                failures.Add("Aronia:Identity:Issuer isn't set, and the environment isn't development. Set it to the host's public base URL (https://cms.example.com): " +
                    "without it the issuer comes from each request's Host header.");
            }
        }
        else if (!Uri.TryCreate(options.Issuer, UriKind.Absolute, out var issuer) || issuer.Scheme is not ("https" or "http") || issuer.Query.Length > 0 || issuer.Fragment.Length > 0 ||
            issuer.UserInfo.Length > 0)
        {
            failures.Add($"Aronia:Identity:Issuer ('{options.Issuer}') must be an absolute http(s) URL without a query, fragment or user info: the host's public base URL.");
        }
        if (!string.IsNullOrWhiteSpace(options.SessionCookie))
        {
            var cookie = options.SessionCookie;
            if (!CookieName().IsMatch(cookie))
            {
                failures.Add($"Aronia:Identity:SessionCookie ('{cookie}') must be 1 to 64 letters, digits, dashes, dots and underscores.");
            }
            else if (cookie.StartsWith("__Host-", StringComparison.OrdinalIgnoreCase) || cookie.StartsWith("__Secure-", StringComparison.OrdinalIgnoreCase))
            {
                failures.Add($"Aronia:Identity:SessionCookie ('{cookie}') has a __Host- or __Secure- prefix: browsers drop such a cookie unless it is Secure, " +
                    "and the session cookie is Secure only on https requests (a request over http behind a proxy would never keep its session). Use a name without the prefix.");
            }
            else if (OwnCookieNames.Any(n => cookie.Equals(n, StringComparison.OrdinalIgnoreCase)) ||
                OwnCookiePrefixes.Any(p => cookie.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
            {
                failures.Add($"Aronia:Identity:SessionCookie ('{cookie}') is the name of one of Aronia's other cookies ({string.Join(", ", OwnCookieNames)}, " +
                    $"or one starting with {string.Join(", ", OwnCookiePrefixes)}). Choose another name.");
            }
        }
        if (options.AccessTokenLifetime <= TimeSpan.Zero || options.RefreshTokenLifetime <= TimeSpan.Zero || options.MaxConnectionLifetime <= TimeSpan.Zero || options.RefreshReuseGrace < TimeSpan.Zero ||
            options.InvitationLifetime <= TimeSpan.Zero || options.RecoveryLifetime <= TimeSpan.Zero || options.HandedLinkLifetime <= TimeSpan.Zero)
        {
            failures.Add("Aronia:Identity's token and link lifetimes must be positive (and RefreshReuseGrace not negative).");
        }
        if (options.MappedRolesMaxAge < TimeSpan.Zero || options.MappedRolesMaxAge > AroniaIdentityOptions.LongestMappedRolesMaxAge)
        {
            failures.Add("Aronia:Identity:MappedRolesMaxAge must be between 0 and 365 days: write a time (7.00:00:00 is seven days), or 0 for no limit.");
        }
        if (options.DeviceCodeLifetime < TimeSpan.FromMinutes(1) || options.DeviceCodeLifetime > TimeSpan.FromHours(1))
        {
            failures.Add("Aronia:Identity:DeviceCodeLifetime must be between 1 minute and 1 hour.");
        }
        if (options.Registration.PerIpPerHour < 1 || options.Registration.MaxUnused < 1 || options.Registration.MaxUnusedPerNetwork < 1 || options.Registration.UnusedLifetime <= TimeSpan.Zero)
        {
            failures.Add("Aronia:Identity:Registration's PerIpPerHour, MaxUnused, MaxUnusedPerNetwork and UnusedLifetime must be positive.");
        }
        foreach (var entry in options.Registration.RedirectHosts)
        {
            if (entry.Any(c => c > 127))
            {
                // Redirect hosts are compared in their ASCII (punycode) form, as browsers send them.
                failures.Add($"Aronia:Identity:Registration:RedirectHosts has '{entry}': write an internationalized host name in its punycode form ({SafeIdn(entry)}).");
            }
            else if (!ClientMetadataResolver.IsRedirectHostEntry(entry))
            {
                failures.Add($"Aronia:Identity:Registration:RedirectHosts has '{entry}': use a host (claude.ai), a host's subdomains (*.example.com) or an app's scheme (com.example.app:).");
            }
        }
        if (options.Passwords && !options.BuiltInUsers)
        {
            failures.Add("Aronia:Identity:Passwords is true, but BuiltInUsers is false: passwords are for built-in users.");
        }
        if (options.Providers.ContainsKey(AroniaIdentityOptions.LegacyProvider) && options.Oidc.IsConfigured)
        {
            failures.Add($"Aronia:Identity:Providers:{AroniaIdentityOptions.LegacyProvider} and Aronia:Identity:Oidc both name the provider '{AroniaIdentityOptions.LegacyProvider}'. Keep one.");
        }
        var roles = host.Value.Access.AllRoles.Select(r => r.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var (providerName, provider) in options.Providers.Select(p => (p.Key, p.Value)).Append((AroniaIdentityOptions.LegacyProvider, options.Oidc)))
        {
            if (!ProviderName().IsMatch(providerName))
            {
                failures.Add($"Aronia:Identity:Providers:{providerName}: a provider's name is 1 to 32 lower case letters, digits and dashes.");
            }
            if (!provider.IsConfigured && (provider.Authority is { Length: > 0 } || provider.ClientId is { Length: > 0 }) && providerName != AroniaIdentityOptions.LegacyProvider)
            {
                failures.Add($"Aronia:Identity:Providers:{providerName} needs both Authority and ClientId.");
            }
            foreach (var role in provider.RoleMappings.Values.SelectMany(r => r).Where(r => !roles.Contains(r)).Distinct())
            {
                failures.Add($"Aronia:Identity:Providers:{providerName}:RoleMappings names the role '{role}', which isn't defined (built-in roles, or Aronia:Access:Roles).");
            }
            if (provider.RoleMappings.Count > 0 && string.IsNullOrWhiteSpace(provider.RoleClaim))
            {
                failures.Add($"Aronia:Identity:Providers:{providerName} has RoleMappings but no RoleClaim to read them from.");
            }
        }
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    private static string SafeIdn(string entry)
    {
        try
        {
            var wildcard = entry.StartsWith("*.", StringComparison.Ordinal);
            var ascii = new System.Globalization.IdnMapping().GetAscii(wildcard ? entry[2..] : entry);
            return wildcard ? "*." + ascii : ascii;
        }
        catch (ArgumentException)
        {
            return "xn--…";
        }
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^[a-z0-9][a-z0-9-]{0,31}\z")]
    private static partial System.Text.RegularExpressions.Regex ProviderName();

    /// <summary>Aronia's other cookies, which the session cookie's configured name must not take.</summary>
    private static readonly string[] OwnCookieNames = ["aronia_recover", "aronia_device", "aronia_oidc_external"];

    private static readonly string[] OwnCookiePrefixes = ["aronia_preview", "aronia_flow_", "aronia_oauth_"];

    [System.Text.RegularExpressions.GeneratedRegex(@"^[A-Za-z0-9_.-]{1,64}\z")]
    private static partial System.Text.RegularExpressions.Regex CookieName();
}

/// <summary>
/// <c>Aronia:Identity:Registration</c> (docs/spec/08-agents.md#sign-in): dynamic client registration for MCP hosts that
/// don't publish a Client ID Metadata Document. Registered clients are public (PKCE, no secret); nothing vouches for
/// their name, so their redirect URIs must be on <see cref="RedirectHosts"/> (loopback is always allowed for native apps,
/// RFC 8252), and registrations are capped and removed when unused.
/// </summary>
public sealed class AroniaRegistrationOptions
{
    /// <summary>Whether <c>POST /oauth/register</c> is served (and advertised). Default true.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Where registered clients may redirect besides loopback: a host (<c>claude.ai</c>, matched exactly over https), a
    /// host's subdomains (<c>*.example.com</c>), or an app's own scheme (<c>com.example.app:</c>). Empty by default: only
    /// clients with loopback redirect URIs (native apps such as Claude Code) can register.
    /// </summary>
    public List<string> RedirectHosts { get; set; } = [];

    /// <summary>Registrations from one IP address per hour. Default 10.</summary>
    public int PerIpPerHour { get; set; } = 10;

    /// <summary>
    /// Registered clients that haven't connected yet, at most. When it is full, a new registration removes an unused one:
    /// the oldest from the network holding the most, never one with an authorization request still waiting. Default 500.
    /// </summary>
    public int MaxUnused { get; set; } = 500;

    /// <summary>
    /// Unused registrations from one network (an IPv4 address, or an IPv6 /64) at most; more are refused until they
    /// connect or expire. Default 20.
    /// </summary>
    public int MaxUnusedPerNetwork { get; set; } = 20;

    /// <summary>How long a registration that never connects is kept. Default one day.</summary>
    public TimeSpan UnusedLifetime { get; set; } = TimeSpan.FromDays(1);
}

/// <summary><c>Aronia:Identity:Recovery</c>: who may recover by email.</summary>
public sealed class AroniaRecoveryOptions
{
    /// <summary>
    /// Whether users linked to an identity provider may register a passkey by recovery. Default false: such a user signs
    /// in through their provider (its multi-factor rules and offboarding apply), and a mailbox alone doesn't get round
    /// it. Turn it on only where the provider adds nothing a mailbox doesn't.
    /// </summary>
    public bool AllowLinkedUsers { get; set; }
}
