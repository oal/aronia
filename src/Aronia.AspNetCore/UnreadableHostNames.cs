using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Aronia.Content;

namespace Aronia.AspNetCore;

/// <summary>
/// Answers 400 for a host name that can't be read (<c>xn--a</c>, <c>!c!c-</c>), with an empty body as Kestrel answers one with characters no
/// host name has (docs/spec/02-architecture.md#one-process-two-host-names-m19). Kestrel looks at the characters only, and what reads the
/// name later throws: <see cref="HttpRequest.Host"/>, <see cref="HostString.ToUriComponent"/>, and Blazor, whose base address is a
/// <see cref="Uri"/>. It runs after <c>Aronia:ForwardedHeaders</c>' middleware, so it reads the name a trusted proxy gave. A request without
/// one (HTTP/1.0) passes.
/// </summary>
internal sealed class UnreadableHostNames : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use((context, nextMiddleware) =>
        {
            if (Readable(context.Request))
            {
                return nextMiddleware(context);
            }
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return Task.CompletedTask;
        });
        next(app);
    };

    private static bool Readable(HttpRequest request)
    {
        try
        {
            var host = request.Host.ToUriComponent();
            return host.Length == 0 || RequestUrl.TryParse("http://" + host, out _);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
