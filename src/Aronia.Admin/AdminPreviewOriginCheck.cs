using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Aronia.AspNetCore;
using Aronia.Identity;
using Aronia.Webhooks;

namespace Aronia.Admin;

/// <summary>
/// Warns at startup when the preview site is served from the admin's own origin (docs/spec/09-security.md#the-admin):
/// the preview frame's sandbox allows scripts and same-origin access, which keeps a site apart from the admin only while
/// it lives on another origin. On the admin's origin, the site's scripts could act as the admin page.
/// </summary>
internal sealed partial class AdminPreviewOriginCheck(IServiceProvider services, ILogger<AdminPreviewOriginCheck> logger) : IAroniaStartupTask
{
    public Task RunAsync(CancellationToken cancellationToken)
    {
        // The options bind to the host's configuration (a test template's container has none, and nothing to check).
        if (services.GetService(typeof(IConfiguration)) is not IConfiguration configuration)
        {
            return Task.CompletedTask;
        }
        if (services.GetService(typeof(HostNames)) is HostNames names && names.PreviewUrl("") is not null)
        {
            // The site this host renders, which may share the admin's address (aronia doctor notes it).
            return Task.CompletedTask;
        }
        var admin = ((IOptions<AroniaAdminOptions>)services.GetService(typeof(IOptions<AroniaAdminOptions>))!).Value;
        var identity = ((IOptions<AroniaIdentityOptions>)services.GetService(typeof(IOptions<AroniaIdentityOptions>))!).Value;
        if (SameOrigin(admin, identity.Issuer, configuration["Aronia:Mcp:PreviewUrl"]) is { } origin)
        {
            LogSameOrigin(logger, origin);
        }
        return Task.CompletedTask;
    }

    /// <summary>The origin the preview site and the admin share, or null when they differ (or either is unknown).</summary>
    internal static string? SameOrigin(AroniaAdminOptions options, string? issuer, string? mcpPreviewUrl)
    {
        var frame = AroniaAdminOptions.FrameOriginOf(options.PreviewUrl ?? mcpPreviewUrl);
        var configured = options.Origin is { Length: > 0 } origin ? origin : issuer;
        var adminOrigin = Uri.TryCreate(configured, UriKind.Absolute, out var uri) ? AroniaAdminOptions.OriginOf(uri) : null;
        return frame is not null && string.Equals(frame, adminOrigin, StringComparison.Ordinal) ? frame : null;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The preview site is on the admin's own origin ({Origin}): the preview frame's sandbox allows " +
        "scripts and same-origin access, so the site's scripts could act as the admin page. Serve the preview site (Aronia:Admin:PreviewUrl) from " +
        "another origin, such as its own host name.")]
    private static partial void LogSameOrigin(ILogger logger, string origin);
}
