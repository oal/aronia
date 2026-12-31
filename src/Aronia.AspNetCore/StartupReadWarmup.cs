using Microsoft.Extensions.Logging;
using Aronia.Hosting;
using Aronia.Reading;
using Aronia.Schema;
using Aronia.Webhooks;

namespace Aronia.AspNetCore;

/// <summary>
/// Reads one page through the query engine before the host reports ready, so what compiling the read path costs
/// (docs/spec/02-architecture.md#processes-and-roles) is paid at startup instead of by the first visitor. Only on a host that maps
/// the site or the Query API (<see cref="AroniaHostingExtensions.MapAronia"/>, <see cref="AroniaHostingExtensions.MapAroniaQuery"/>).
/// It changes nothing: no cache, no statistics, no rate limit, no write; a site-only host's read-only user is enough.
/// A miss (no site or no page yet), a pending schema plan or a failing read is fine, and the read has a short time limit.
/// </summary>
internal sealed partial class StartupReadWarmup(SiteReaders readers, SchemaRegistry registry, TimeProvider clock, ILogger<StartupReadWarmup> logger) : IStartupAfterSchema
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(2);

    private volatile bool _enabled;

    /// <summary>The host maps the site or the Query API, so a visitor's first read would compile the same path.</summary>
    public void Enable() => _enabled = true;

    public Task RunAsync(CancellationToken cancellationToken) => WarmAsync(cancellationToken);

    public Task RunSiteOnlyAsync(CancellationToken cancellationToken) => WarmAsync(cancellationToken);

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "The warm-up is an optimization: any read that fails leaves the host to start, with the first visitor paying what the read would have made compile.")]
    private async Task WarmAsync(CancellationToken cancellationToken)
    {
        if (!_enabled)
        {
            return;
        }
        using var timeout = new CancellationTokenSource(Limit, clock);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            foreach (var site in registry.ServedSites)
            {
                var reader = await readers.OpenAsync(new ReadRequest { Site = site.Id, Locale = site.DefaultLocale }, cancellationToken: limit.Token).ConfigureAwait(false);
                var prefix = site.PathPrefix(site.DefaultLocale);
                var root = prefix.Length == 0 ? "/" : prefix;
                if (await reader.ResolveAsync(root, limit.Token).ConfigureAwait(false) is ResolvedPage)
                {
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            LogLimit(logger, Limit.TotalSeconds);
        }
        catch (Exception ex)
        {
            LogFailed(logger, ex.Message);
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "The startup read warm-up stopped at its {Seconds} s limit; the first page pays what it would have made compile")]
    private static partial void LogLimit(ILogger logger, double seconds);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The startup read warm-up read nothing ({Error}); the first page pays what it would have made compile")]
    private static partial void LogFailed(ILogger logger, string error);
}
