using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Aronia.AspNetCore;
using Aronia.Hosting;
using Aronia.Webhooks;

namespace Aronia.Forms.Razor;

/// <summary>Warns at startup when a site-only host has no ways to forward a form to the CMS, so every post would answer 503.</summary>
internal sealed partial class RazorFormsStartup(IOptions<RazorFormsOptions> options, IOptions<AroniaHostOptions> host, ILogger<RazorFormsStartup> logger) : IAroniaStartupTask
{
    public Task RunAsync(CancellationToken cancellationToken)
    {
        Warn();
        return Task.CompletedTask;
    }

    public Task RunSiteOnlyAsync(CancellationToken cancellationToken)
    {
        Warn();
        return Task.CompletedTask;
    }

    private void Warn()
    {
        if (!host.Value.SiteOnly)
        {
            return;
        }
        var forward = options.Value.Forward;
        if (string.IsNullOrWhiteSpace(forward.Url) && string.IsNullOrWhiteSpace(forward.Token))
        {
            Missing();
        }
    }

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "The site-only host has no forms forward settings: form posts will answer 503. Set Aronia:Forms:Forward:Url and Aronia:Forms:Forward:Token (a service token with the scope forms:submit).")]
    private partial void Missing();
}
