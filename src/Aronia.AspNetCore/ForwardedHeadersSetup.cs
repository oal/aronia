using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Aronia.AspNetCore;

/// <summary>
/// <c>Aronia:ForwardedHeaders</c>: the reverse proxies whose <c>X-Forwarded-For</c> and <c>X-Forwarded-Proto</c> the host
/// applies (docs/spec/09-security.md#identity). Addresses in <c>KnownProxies</c>, CIDR networks in <c>KnownNetworks</c>;
/// with either set, <c>AddAronia</c> runs ASP.NET Core's forwarded headers middleware first in the pipeline, trusting
/// those and nothing else. With neither, nothing is forwarded.
/// </summary>
public sealed class ForwardedHeadersSettings
{
    public const string Section = "Aronia:ForwardedHeaders";

    public string[] KnownProxies { get; set; } = [];

    public string[] KnownNetworks { get; set; } = [];
}

internal static class ForwardedHeadersSetup
{
    public static void Add(IServiceCollection services, IConfiguration configuration)
    {
        var settings = new ForwardedHeadersSettings();
        configuration.GetSection(ForwardedHeadersSettings.Section).Bind(settings);
        var proxies = settings.KnownProxies.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p =>
            IPAddress.TryParse(p.Trim(), out var address)
                ? address
                : throw new InvalidOperationException($"{ForwardedHeadersSettings.Section}:KnownProxies has '{p}', which isn't an IP address.")).ToList();
        var networks = settings.KnownNetworks.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n =>
            System.Net.IPNetwork.TryParse(n.Trim(), out var network)
                ? network
                : throw new InvalidOperationException($"{ForwardedHeadersSettings.Section}:KnownNetworks has '{n}', which isn't a CIDR network (10.0.0.0/24).")).ToList();
        if (proxies.Count + networks.Count == 0)
        {
            return;
        }
        services.Configure<ForwardedHeadersOptions>(o =>
        {
            o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            o.KnownProxies.Clear();
            o.KnownIPNetworks.Clear();
            foreach (var proxy in proxies)
            {
                o.KnownProxies.Add(proxy);
            }
            foreach (var network in networks)
            {
                o.KnownIPNetworks.Add(network);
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
