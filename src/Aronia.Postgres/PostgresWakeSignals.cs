using Microsoft.Extensions.Logging;
using Npgsql;
using Aronia.Storage;

namespace Aronia.Postgres;

/// <summary>
/// <c>LISTEN</c> on one dedicated connection for the wake channels (<see cref="WakeChannels"/>), opened on first use and
/// reopened after a failure. A notification completes every waiter of its channel; the loops poll as the fallback, so a
/// lost connection only slows them down.
/// </summary>
public sealed partial class PostgresWakeSignals(PostgresStorageOptions options, ILogger<PostgresWakeSignals> logger) : IWakeSignals, IAsyncDisposable
{
    private static readonly string[] Channels = [WakeChannels.Events, WakeChannels.Jobs, WakeChannels.Presence];
    private readonly Dictionary<string, TaskCompletionSource> _waiters = Channels.ToDictionary(c => c, _ => NewSource(), StringComparer.Ordinal);
    private readonly CancellationTokenSource _stop = new();
    private Task? _listener;

    public Task WaitAsync(string channel, CancellationToken cancellationToken)
    {
        lock (_waiters)
        {
            _listener ??= Task.Run(() => ListenAsync(_stop.Token));
            if (!_waiters.TryGetValue(channel, out var source))
            {
                return Task.Delay(Timeout.Infinite, cancellationToken);
            }
            return source.Task.WaitAsync(cancellationToken);
        }
    }

    private static TaskCompletionSource NewSource() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private void Signal(string channel)
    {
        TaskCompletionSource? fired = null;
        lock (_waiters)
        {
            if (_waiters.TryGetValue(channel, out var source))
            {
                fired = source;
                _waiters[channel] = NewSource();
            }
        }
        fired?.TrySetResult();
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "A lost listener reconnects; the loops poll meanwhile.")]
    private async Task ListenAsync(CancellationToken stop)
    {
        var delay = TimeSpan.FromSeconds(1);
        var failures = 0;
        while (!stop.IsCancellationRequested)
        {
            try
            {
                var builder = new NpgsqlConnectionStringBuilder(options.ConnectionString) { KeepAlive = 30, Pooling = false };
                await using var connection = new NpgsqlConnection(builder.ConnectionString);
                await connection.OpenAsync(stop).ConfigureAwait(false);
                connection.Notification += (_, e) => Signal(e.Channel);
                foreach (var channel in Channels)
                {
                    await using var listen = new NpgsqlCommand($"LISTEN {channel}", connection);
                    await listen.ExecuteNonQueryAsync(stop).ConfigureAwait(false);
                }
                delay = TimeSpan.FromSeconds(1);
                if (failures > 0)
                {
                    LogListening(logger, failures);
                    failures = 0;
                }
                // Whatever happened while not listening: wake everyone once.
                foreach (var channel in Channels)
                {
                    Signal(channel);
                }
                while (!stop.IsCancellationRequested)
                {
                    await connection.WaitAsync(stop).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // One warning per outage, not one per reconnect attempt (v1 readiness #16).
                if (failures++ == 0)
                {
                    LogListenFailed(logger, ex);
                }
                else
                {
                    LogListenStillFailing(logger, failures, ex.Message);
                }
                try
                {
                    await Task.Delay(delay, stop).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, 30));
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        if (_listener is not null)
        {
            try
            {
                await _listener.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }
        _stop.Dispose();
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The LISTEN connection for worker wake-ups failed; reconnecting (the loops poll meanwhile, and the next line comes when it listens again)")]
    private static partial void LogListenFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Debug, Message = "The LISTEN connection for worker wake-ups is still down (attempt {Attempt}: {Error})")]
    private static partial void LogListenStillFailing(ILogger logger, int attempt, string error);

    [LoggerMessage(Level = LogLevel.Information, Message = "The LISTEN connection for worker wake-ups is back after {Attempts} failed attempts")]
    private static partial void LogListening(ILogger logger, int attempts);
}
