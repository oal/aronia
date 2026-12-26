using Microsoft.Extensions.Logging;
using Aronia.Storage;

namespace Aronia.Hosting;

/// <summary>
/// How a background loop (scheduled publishing, runs, the indexers, jobs, webhooks) logs its failures. The database being
/// out of reach (<see cref="IStorage.IsUnavailable"/>, or a transient failure while it is) is one warning when the loop
/// first meets it, debug while it lasts, and one information line when the loop gets through again, with how long it
/// was out; a restarting Postgres no longer means an error per loop per tick. Any other failure is an error each time.
/// One instance per loop; a loop runs one pass at a time, so it needs no locking.
/// </summary>
public sealed partial class LoopLog(string loop, ILogger logger, IStorage storage, TimeProvider clock)
{
    private int _failures;
    private DateTimeOffset _since;

    /// <summary>Whether the loop is in an outage it has warned about.</summary>
    public bool InOutage => _failures > 0;

    /// <summary>A pass failed with <paramref name="exception"/>.</summary>
    public void Failed(Exception exception)
    {
        if (storage.IsUnavailable(exception) || (_failures > 0 && storage.IsTransient(exception)))
        {
            if (_failures++ == 0)
            {
                _since = clock.GetUtcNow();
                LogUnavailable(logger, loop, exception.Message);
            }
            else
            {
                LogStillUnavailable(logger, exception, loop, _failures);
            }
            return;
        }
        if (storage.IsBusy(exception))
        {
            LogBusy(logger, loop, exception.Message);
            return;
        }
        LogFailed(logger, exception, loop);
    }

    /// <summary>A pass got through: ends an outage, saying so once.</summary>
    public void Succeeded()
    {
        if (_failures == 0)
        {
            return;
        }
        LogRecovered(logger, loop, _failures, clock.GetUtcNow() - _since);
        _failures = 0;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Loop} can't reach the database ({Error}); it keeps retrying on its ticks and logs again once it gets through")]
    private static partial void LogUnavailable(ILogger logger, string loop, string error);

    [LoggerMessage(Level = LogLevel.Debug, Message = "{Loop} still can't reach the database (failure {Failures})")]
    private static partial void LogStillUnavailable(ILogger logger, Exception exception, string loop, int failures);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Loop} reached the database again after {Failures} failed passes over {Duration}")]
    private static partial void LogRecovered(ILogger logger, string loop, int failures, TimeSpan duration);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Loop} waited too long for another operation ({Error}); it retries on its next tick")]
    private static partial void LogBusy(ILogger logger, string loop, string error);

    [LoggerMessage(Level = LogLevel.Error, Message = "{Loop} failed; it retries on its next tick")]
    private static partial void LogFailed(ILogger logger, Exception exception, string loop);
}
