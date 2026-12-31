using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Aronia.AspNetCore;
using Aronia.Content;
using Aronia.Identity;
using Aronia.Operations;
using Aronia.Operations.Entries;
using Aronia.Schema;
using Aronia.Webhooks;

namespace Aronia.Admin;

/// <summary>
/// Warns at startup, per site, when a site's preview is served from the admin's own origin
/// (docs/spec/09-security.md#a-site-and-the-admin-on-one-host-name): the preview frame's sandbox allows scripts and same-origin access, which keeps a site
/// apart from the admin only while it lives on another origin. On the admin's origin, the site's scripts could act as the
/// admin page. A site the host renders itself (<c>AddRazorSite</c>) may share the admin's address on purpose: that is warned
/// about outside development only, since every script on its pages then runs where the admin does, in a preview or not.
/// </summary>
internal sealed partial class AdminPreviewOriginCheck(IServiceProvider services, ILogger<AdminPreviewOriginCheck> logger) : IAroniaStartupTask
{
    public Task RunAsync(CancellationToken cancellationToken)
    {
        // The options bind to the host's configuration (a test template's container has none, and nothing to check).
        if (services.GetService(typeof(IConfiguration)) is null || services.GetService(typeof(SiteOrigins)) is not SiteOrigins sites)
        {
            return Task.CompletedTask;
        }
        var admin = ((IOptions<AroniaAdminOptions>)services.GetService(typeof(IOptions<AroniaAdminOptions>))!).Value;
        var identity = ((IOptions<AroniaIdentityOptions>)services.GetService(typeof(IOptions<AroniaIdentityOptions>))!).Value;
        var rendered = services.GetService(typeof(RenderedSite)) as RenderedSite;
        var registry = (SchemaRegistry)services.GetService(typeof(SchemaRegistry))!;
        var development = services.GetService(typeof(HostInfo)) is not HostInfo { Environment: not "development" };
        var shared = services.GetService(typeof(ISharedAddresses)) as ISharedAddresses;
        foreach (var site in registry.ServedSites)
        {
            if (rendered?.Renders(site.Id) == true)
            {
                if (!development && site.Locales.Any(locale => shared?.Of(site.Id, locale) is not null))
                {
                    LogRenderedHere(logger, site.Id);
                }
                continue;
            }
            if (SameOrigin(admin, identity.Issuer, sites.AddressOf(site.Id), site.Locales) is { } origin)
            {
                LogSameOrigin(logger, site.Id, origin);
            }
        }
        return Task.CompletedTask;
    }

    /// <summary>The origin a site's preview (any locale's) and the admin share, or null when they differ (or either is unknown).</summary>
    internal static string? SameOrigin(AroniaAdminOptions options, string? issuer, SiteAddress site, IEnumerable<string> locales)
    {
        var configured = options.Origin is { Length: > 0 } origin ? origin : issuer;
        var adminOrigin = Uri.TryCreate(configured, UriKind.Absolute, out var uri) ? AroniaAdminOptions.OriginOf(uri) : null;
        return adminOrigin is null ? null
            : site.Previews(locales).Values.Select(AroniaAdminOptions.FrameOriginOf).FirstOrDefault(frame => string.Equals(frame, adminOrigin, StringComparison.Ordinal));
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The preview of the site '{Site}' is on the admin's own origin ({Origin}): the preview frame's sandbox allows " +
        "scripts and same-origin access, so the site's scripts could act as the admin page. Serve the site's preview from another origin, such as its own host name " +
        "(Aronia:Sites:{{site}}:PreviewUrl, else the site's Origin).")]
    private static partial void LogSameOrigin(ILogger logger, string site, string origin);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The site '{Site}' shares the admin's address: every script on its pages, a third party's included, could act as " +
        "the admin page for whoever is signed in there. Give the site and the CMS a host name each (Aronia:Sites:{{site}}:Origin and Aronia:Admin:Origin).")]
    private static partial void LogRenderedHere(ILogger logger, string site);
}
