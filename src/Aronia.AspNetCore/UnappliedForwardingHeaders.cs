using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Aronia.AspNetCore;

/// <summary>
/// Outside development, warns once about forwarding headers nothing applied (docs/spec/09-security.md#identity): the
/// sender isn't a known proxy, or the header is <c>Forwarded</c>, which ASP.NET Core's middleware doesn't read. One
/// latch per host: a misconfigured proxy sends them on every request, and a visitor can't fill the log by sending them.
/// </summary>
internal sealed class UnappliedForwardingHeaders
{
    private int _warned;

    /// <summary>Whether to warn now: true the first time only.</summary>
    public bool ShouldWarn() => Interlocked.Exchange(ref _warned, 1) == 0;

    /// <summary>
    /// Whether the request still carries a forwarding header the middleware applies (<c>X-Forwarded-For</c>,
    /// <c>X-Forwarded-Proto</c>, and <c>X-Forwarded-Host</c> when <c>Aronia:ForwardedHeaders:ForwardHost</c> is on), or
    /// <c>Forwarded</c>, which it doesn't read. A known proxy's are applied and removed, so only headers nothing
    /// applied remain.
    /// </summary>
    public static bool Present(HttpRequest request, bool forwardHost) =>
        request.Headers.ContainsKey("X-Forwarded-For")
        || request.Headers.ContainsKey("X-Forwarded-Proto")
        || (forwardHost && request.Headers.ContainsKey("X-Forwarded-Host"))
        || request.Headers.ContainsKey("Forwarded");
}

/// <summary>
/// Runs <see cref="UnappliedForwardingHeaders"/> around the rest of the pipeline, on every request outside development,
/// whatever rate limits are configured and whether the endpoint is rate limited (docs/spec/09-security.md#identity). It
/// looks after the next middleware so a host's own <c>UseForwardedHeaders()</c> has removed the headers it applies.
/// </summary>
internal sealed class UnappliedForwardingHeadersStartupFilter : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        if (app.ApplicationServices.GetRequiredService<AroniaHostSettings>().Value.EnvironmentKind != EnvironmentKind.Development)
        {
            app.Use(async (context, nextMiddleware) =>
            {
                try
                {
                    await nextMiddleware(context).ConfigureAwait(false);
                }
                finally
                {
                    var forwardHost = context.RequestServices.GetRequiredService<IOptions<ForwardedHeadersSettings>>().Value.ForwardHost;
                    if (UnappliedForwardingHeaders.Present(context.Request, forwardHost)
                        && context.RequestServices.GetRequiredService<UnappliedForwardingHeaders>().ShouldWarn())
                    {
                        var address = context.Connection.RemoteIpAddress?.ToString() ?? "an unknown address";
                        context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Aronia.ForwardedHeaders").LogWarning(
                            "A request from {Address} carries X-Forwarded-For, X-Forwarded-Proto, X-Forwarded-Host or Forwarded that wasn't applied (the address isn't a known proxy, or the header is Forwarded, which isn't read; X-Forwarded-Host is only applied with Aronia:ForwardedHeaders:ForwardHost true, and is otherwise ignored silently). If it is your reverse proxy, add it to Aronia:ForwardedHeaders:KnownProxies (or KnownNetworks), such as 10.0.0.10 or 10.0.2.0/24; if not, a client sent the header itself and it was rightly ignored (docs/spec/09-security.md#identity).",
                            address);
                    }
                }
            });
        }
        next(app);
    };
}
