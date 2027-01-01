using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Aronia.AspNetCore;

/// <summary>
/// <c>Aronia:ForwardedHeaders</c>: the reverse proxies whose <c>X-Forwarded-For</c>, <c>X-Forwarded-Proto</c> and
/// <c>X-Forwarded-Host</c> the host applies (docs/spec/09-security.md#identity). Addresses in <c>KnownProxies</c>, CIDR
/// networks in <c>KnownNetworks</c>; with either set, <c>AddAronia</c> runs ASP.NET Core's forwarded headers middleware
/// first in the pipeline, trusting those and nothing else. With neither, nothing is forwarded.
/// </summary>
public sealed class ForwardedHeadersSettings
{
    public const string Section = "Aronia:ForwardedHeaders";

    public string[] KnownProxies { get; set; } = [];

    public string[] KnownNetworks { get; set; } = [];
}

internal sealed class ForwardedHeadersSettingsValidator : IValidateOptions<ForwardedHeadersSettings>
{
    public ValidateOptionsResult Validate(string? name, ForwardedHeadersSettings options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var failures = new List<string>();
        foreach (var proxy in options.KnownProxies.Where(p => !string.IsNullOrWhiteSpace(p)))
        {
            if (!IPAddress.TryParse(proxy.Trim(), out _))
            {
                failures.Add($"{ForwardedHeadersSettings.Section}:KnownProxies has '{proxy}', which isn't an IP address (such as 10.0.0.10).");
            }
        }
        foreach (var network in options.KnownNetworks.Where(n => !string.IsNullOrWhiteSpace(n)))
        {
            if (!System.Net.IPNetwork.TryParse(network.Trim(), out _))
            {
                failures.Add($"{ForwardedHeadersSettings.Section}:KnownNetworks has '{network}', which isn't a CIDR network (10.0.0.0/24).");
            }
        }
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}

internal static class ForwardedHeadersSetup
{
    public static void Add(IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<ForwardedHeadersSettings>()
            .BindResumable(ForwardedHeadersSettings.Section, static (configuration, options) => configuration.Bind(options))
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<ForwardedHeadersSettings>, ForwardedHeadersSettingsValidator>());
        var settings = new ForwardedHeadersSettings();
        configuration.GetSection(ForwardedHeadersSettings.Section).Bind(settings);
        if (!settings.KnownProxies.Any(p => !string.IsNullOrWhiteSpace(p)) && !settings.KnownNetworks.Any(n => !string.IsNullOrWhiteSpace(n)))
        {
            return;
        }
        services.AddOptions<ForwardedHeadersOptions>()
            .Configure<IOptions<ForwardedHeadersSettings>>((o, configured) =>
            {
                var value = configured.Value;
                o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost;
                o.KnownProxies.Clear();
                o.KnownIPNetworks.Clear();
                // Validated by ForwardedHeadersSettingsValidator before the host serves requests.
                foreach (var proxy in value.KnownProxies.Where(p => !string.IsNullOrWhiteSpace(p)))
                {
                    if (IPAddress.TryParse(proxy.Trim(), out var address))
                    {
                        o.KnownProxies.Add(address);
                    }
                }
                foreach (var network in value.KnownNetworks.Where(n => !string.IsNullOrWhiteSpace(n)))
                {
                    if (System.Net.IPNetwork.TryParse(network.Trim(), out var parsed))
                    {
                        o.KnownIPNetworks.Add(parsed);
                    }
                }
            });
        services.AddTransient<IStartupFilter, ForwardedHeadersStartupFilter>();
    }

    private sealed class ForwardedHeadersStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.UseForwardedHeaders();
            next(app);
        };
    }
}
