using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Aronia.Statistics;

/// <summary>
/// Writes the counts every <c>FlushInterval</c>, and what is left when the host stops, on every host with the CMS. A write that
/// fails is tried again at the next.
/// </summary>
internal sealed partial class StatisticsFlushService(StatisticsBuffer buffer, StatisticsState state, TimeProvider clock, ILogger<StatisticsFlushService> logger) : BackgroundService
{
    /// <summary>How long the host waits for the last counts when it stops.</summary>
    public static readonly TimeSpan LastFlush = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan LogEvery = TimeSpan.FromMinutes(1);

    private long? _logged;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (true)
            {
                await Task.Delay(state.Options.FlushInterval, clock, stoppingToken).ConfigureAwait(false);
                await TryFlushAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        using var last = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        last.CancelAfter(LastFlush);
        await TryFlushAsync(last.Token).ConfigureAwait(false);
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Counts wait for the next flush, whatever kept this one from being written.")]
    private async Task TryFlushAsync(CancellationToken ct)
    {
        try
        {
            await buffer.FlushAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            var now = clock.GetTimestamp();
            if (_logged is not { } logged || clock.GetElapsedTime(logged, now) >= LogEvery)
            {
                _logged = now;
                LogFailed(logger, StatisticsState.Name(ex));
            }
        }
    }

    // The failure by its kind alone: what a database says about a row can have a visitor's text in it.
    [LoggerMessage(Level = LogLevel.Warning, Message = "The statistics couldn't be written ({Failure}); they wait for the next try, and what is past what fits meanwhile is lost")]
    private static partial void LogFailed(ILogger logger, string failure);
}
