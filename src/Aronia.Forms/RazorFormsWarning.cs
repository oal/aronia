using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Aronia.Hosting;
using Aronia.Webhooks;

namespace Aronia.Forms;

/// <summary>Marks that <c>AddRazorForms()</c> registered the package's views and addresses.</summary>
internal sealed class FormViewsRegistered;

/// <summary>
/// Warns at startup when the host renders a Razor site and has forms, but the package with the views and the
/// <c>/__aronia/form</c> address was never added.
/// </summary>
internal sealed partial class RazorFormsWarning(IServiceProvider services, ILogger<RazorFormsWarning> logger) : IAroniaStartupTask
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
        // The Razor front end is checked by name so Aronia.Forms keeps no reference to it.
        var razor = Type.GetType("Aronia.Razor.RazorSiteOptions, Aronia.Razor");
        if (razor is not null && services.GetService(razor) is not null && services.GetService<FormViewsRegistered>() is null)
        {
            Missing();
        }
    }

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "A Razor site has forms without their views: add cms.AddRazorForms() from the package Aronia.Forms.Razor to draw forms and take their posts at /__aronia/form.")]
    private partial void Missing();
}
