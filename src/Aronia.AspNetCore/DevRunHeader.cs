using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

namespace Aronia.AspNetCore;

/// <summary>
/// Adds <c>Aronia-Dev-Run</c> to the response of <c>/health/ready</c> (and the site's <c>/__aronia/health/ready</c>)
/// when the process was started with <c>ARONIA_DEV_RUN</c>, which <c>aronia dev</c> sets for every run. The value is
/// read from the environment itself, not from configuration, so a project's own settings can't replace or hide it,
/// and the header is written whatever the health status is. Without the variable there is no header.
/// </summary>
internal sealed class DevRunHeader : IStartupFilter
{
    internal const string Variable = "ARONIA_DEV_RUN";
    internal const string Header = "Aronia-Dev-Run";

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(async (context, nextMiddleware) =>
        {
            if (IsHealthReady(context.Request.Path))
            {
                var run = Environment.GetEnvironmentVariable(Variable);
                if (!string.IsNullOrEmpty(run))
                {
                    context.Response.OnStarting(() =>
                    {
                        context.Response.Headers[Header] = run;
                        return Task.CompletedTask;
                    });
                }
            }
            await nextMiddleware(context).ConfigureAwait(false);
        });
        next(app);
    };

    private static bool IsHealthReady(PathString path) =>
        string.Equals(path.Value, "/health/ready", StringComparison.OrdinalIgnoreCase)
        || string.Equals(path.Value, RenderedSite.Path + "/health/ready", StringComparison.OrdinalIgnoreCase);
}
