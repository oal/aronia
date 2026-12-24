using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Aronia.AspNetCore;
using Aronia.Email;
using Aronia.Hosting;
using Aronia.Operations.Users;

namespace Aronia.Identity;

public static class IdentityBuilderExtensions
{
    /// <summary>
    /// Adds identity (docs/spec/09-security.md#identity): built-in users (passkeys, optional passwords, invitation and
    /// recovery pages, email through <c>Aronia:Email</c>), sign-in through the identity providers in
    /// <c>Aronia:Identity:Oidc</c> and <c>Aronia:Identity:Providers</c>, and the authorization server MCP hosts and the
    /// CLI sign in through (<c>/oauth/*</c>, <c>/auth/*</c> and the <c>/.well-known</c> metadata, mapped by
    /// <c>MapAronia()</c>). OAuth access tokens then work on the remote MCP server (<c>AddMcp()</c>) or the Authoring
    /// API, whichever they were issued for.
    /// </summary>
    public static AroniaBuilder AddIdentity(this AroniaBuilder builder, Action<AroniaIdentityOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var services = builder.Services;
        if (services.Any(d => d.ServiceType == typeof(AuthorizationServer)))
        {
            // Added already (AddMcp() and AddAdmin() add it too): only the extra configuration applies.
            if (configure is not null)
            {
                services.Configure(configure);
            }
            return builder;
        }
        var options = services.AddOptions<AroniaIdentityOptions>()
            .BindResumable(AroniaIdentityOptions.Section, static (configuration, options) => configuration.Bind(options))
            .ValidateOnStart();
        // A host built through AddAroniaCore alone (test templates) still registers this validator, which reads the
        // host's environment and roles through AroniaHostSettings; AddAronia registers the same singleton.
        services.TryAddSingleton<AroniaHostSettings>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<AroniaIdentityOptions>, AroniaIdentityOptionsValidator>());
        if (configure is not null)
        {
            options.Configure(configure);
        }
        services.TryAddSingleton<ICmsOrigin, IdentityCmsOrigin>();
        services.TryAddSingleton<ClientMetadataResolver>();
        services.TryAddSingleton<AuthorizationServer>();
        services.TryAddSingleton<IdentityProviders>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAroniaEndpoints, IdentityEndpoints>());
        services.AddHttpContextAccessor();

        // The domain core's user rules, configured from Aronia:Identity.
        services.Replace(ServiceDescriptor.Singleton(sp =>
        {
            var identity = sp.GetRequiredService<IOptions<AroniaIdentityOptions>>().Value;
            return new Aronia.Operations.Users.UserOptions
            {
                BuiltInUsers = identity.BuiltInUsers,
                Passwords = identity.Passwords,
                Providers = [.. IdentityProviders.Configured(identity).Select(p => p.DisplayName)],
                ProviderLabels = [.. IdentityProviders.Configured(identity).Select(p => new Aronia.Operations.Users.IdentityProviderLabel(p.Name, p.Issuer, p.DisplayName))],
                InvitationLifetime = identity.InvitationLifetime,
                RecoveryLifetime = identity.RecoveryLifetime,
                HandedLinkLifetime = identity.HandedLinkLifetime,
                RecoveryAllowsLinkedUsers = identity.Recovery.AllowLinkedUsers,
            };
        }));
        // How long the roles its providers' groups map to count, for the core's access rules.
        services.TryAddSingleton(sp => new Aronia.Operations.Access.MappedRoleRule(sp.GetRequiredService<IOptions<AroniaIdentityOptions>>().Value.MappedRolesMaxAge,
            sp.GetRequiredService<Aronia.Operations.Users.UserOptions>().ProviderLabel,
            IdentityProviders.Configured(sp.GetRequiredService<IOptions<AroniaIdentityOptions>>().Value).Where(p => p.Roles is not null).ToDictionary(p => p.Name, p => p.Roles!, StringComparer.Ordinal)));
        services.TryAddSingleton<IUserLinks, IdentityLinks>();
        // Recovery links go out from the worker's scheduler, never inside the request that asked for them.
        // (AddMcp() adds identity too, so a host calling both gets the job once.)
        if (!services.Any(d => d.ImplementationInstance is Aronia.Jobs.JobRegistration { Definition.Name: RecoveryEmailJob.Name }))
        {
            builder.AddJob<RecoveryEmailJob>();
            builder.AddJob<ClientRegistrationsJob>();
        }

        // Email (Aronia:Email): SMTP when a host is set, the development sender in development, else none.
        services.TryAddSingleton(sp =>
        {
            var email = new EmailOptions();
            sp.GetRequiredService<IConfiguration>().GetSection("Aronia:Email").Bind(email);
            return email;
        });
        services.TryAddSingleton<DevelopmentEmailSender>();
        services.TryAddSingleton<IEmailSender>(SelectEmailSender);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IUnencryptedConnections, IdentityConnections>());

        // Passkeys and passwords: ASP.NET Core Identity's passkey handler and password hasher over Aronia's own store.
        services.AddIdentityCore<AroniaIdentityUser>().AddUserStore<AroniaUserStore>();
        services.TryAddScoped<IPasskeyHandler<AroniaIdentityUser>, PasskeyHandler<AroniaIdentityUser>>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IConfigureOptions<IdentityPasskeyOptions>, PasskeyOptionsSetup>());
        services.TryAddSingleton<IPasswordHashing>(sp => new IdentityPasswordHashing(new PasswordHasher<AroniaIdentityUser>()));
        services.TryAddSingleton<IPasskeyCeremonies, HttpPasskeyCeremonies>();

        // Identity providers: the legacy scheme aronia.oidc (Aronia:Identity:Oidc), and one scheme per provider in
        // Aronia:Identity:Providers, all configured by ProviderOidcOptions. The external cookie is never written: sign-in
        // ends in OnTicketReceived, which binds the user to the request instead of a session of the handler's.
        services.AddAuthentication()
            .AddCookie(IdentityEndpoints.ExternalScheme, cookie =>
            {
                cookie.Cookie.Name = "aronia_oidc_external";
                cookie.CookieManager = new PerPortCookieManager(new ChunkingCookieManager());
                cookie.Cookie.HttpOnly = true;
                cookie.Cookie.SameSite = SameSiteMode.Lax;
            })
            .AddOpenIdConnect(IdentityEndpoints.OidcScheme, _ => { });
        services.Configure<AuthenticationOptions>(authentication => authentication.SchemeMap[IdentityEndpoints.OidcScheme].HandlerType = typeof(CmsOpenIdConnectHandler));
        services.TryAddTransient<CmsOpenIdConnectHandler>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IConfigureOptions<AuthenticationOptions>, ProviderSchemes>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IConfigureOptions<OpenIdConnectOptions>, ProviderOidcOptions>());
        return builder;
    }

    private static IEmailSender SelectEmailSender(IServiceProvider services)
    {
        var email = services.GetRequiredService<EmailOptions>();
        var sender = email.Sender?.ToLowerInvariant() ?? (email.Smtp.Host is { Length: > 0 } ? "smtp"
            : services.GetRequiredService<IOptions<AroniaHostOptions>>().Value.EnvironmentKind == EnvironmentKind.Development ? "development" : null);
        return sender switch
        {
            "smtp" => new SmtpEmailSender(email),
            "development" => services.GetRequiredService<DevelopmentEmailSender>(),
            // None: invitations and recovery are unavailable (UserAccounts takes a null sender).
            _ => null!,
        };
    }
}

/// <summary>The SMTP server when mail goes to it in plain text, and identity providers signed in with over http.</summary>
internal sealed class IdentityConnections(EmailOptions email, IOptions<AroniaIdentityOptions> identity) : IUnencryptedConnections
{
    public IEnumerable<UnencryptedConnection> Find()
    {
        if (email.Smtp.Host is { Length: > 0 } host && SmtpEmailSender.SecurityOf(email.Smtp) == MailKit.Security.SecureSocketOptions.None)
        {
            yield return new UnencryptedConnection("Aronia:Email:Smtp:Security", host);
        }
        var providers = identity.Value.Providers.Select(p => ($"Aronia:Identity:Providers:{p.Key}:Authority", p.Value)).Append(("Aronia:Identity:Oidc:Authority", identity.Value.Oidc));
        foreach (var connection in providers.SelectMany(p => UnencryptedConnection.OfUrl(p.Item1, p.Item2.Authority)))
        {
            yield return connection;
        }
    }
}
