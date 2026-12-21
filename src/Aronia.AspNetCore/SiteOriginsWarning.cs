using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Aronia.Schema;

namespace Aronia.AspNetCore;

/// <summary>
/// At startup outside development, one warning when the host serves several sites and any of them has no origin here
/// (docs/spec/03-content-model.md#sites): without an origin a front end can't tell the sites apart by host name, and a
/// production site's canonical links and sitemaps have no absolute URLs. Warn, never refuse: a host that serves only the
/// APIs works without origins. A host-per-locale site whose options aren't named under <c>Aronia:Sites</c> reaches this
/// warning; one that is named without every locale's origin is refused by <see cref="SiteOriginsOptionsValidator"/> in
/// the startup report.
/// </summary>
public sealed partial class SiteOriginsWarning(IOptions<AroniaHostOptions> options, SchemaRegistry registry, ILogger<SiteOriginsWarning> logger) : Aronia.Webhooks.IAroniaStartupTask
{
    public Task RunAsync(CancellationToken cancellationToken)
    {
        var value = options.Value;
        if (value.EnvironmentKind == EnvironmentKind.Development || registry.ServedSites.Count <= 1)
        {
            return Task.CompletedTask;
        }
        var missing = new List<string>();
        foreach (var site in registry.ServedSites)
        {
            var configured = value.Sites.GetValueOrDefault(site.Id) ?? new AroniaSiteOptions();
            if (site.UrlStrategy == UrlStrategy.HostPerLocale)
            {
                foreach (var locale in site.Locales.Where(locale => configured.Locales.GetValueOrDefault(locale)?.Origin is null))
                {
                    missing.Add($"Aronia:Sites:{site.Id}:Locales:{locale}:Origin");
                }
            }
            else if (configured.Origin is null)
            {
                missing.Add($"Aronia:Sites:{site.Id}:Origin");
            }
        }
        if (missing.Count > 0)
        {
            LogMissingOrigins(logger, string.Join(", ", missing));
        }
        return Task.CompletedTask;
    }

    public Task RunSiteOnlyAsync(CancellationToken cancellationToken) => RunAsync(cancellationToken);

    [LoggerMessage(Level = LogLevel.Warning, Message = "This host serves several sites, and these have no origin in this environment: {Keys}. Without an origin a site's host names and aliases aren't known, so a front end serving several sites can't pick the site by host name (every host gets the first site or a 404), and absolute URLs (canonical links, sitemaps) are missing. Set each in this environment's configuration, such as https://www.example.com.")]
    private static partial void LogMissingOrigins(ILogger logger, string keys);
}
