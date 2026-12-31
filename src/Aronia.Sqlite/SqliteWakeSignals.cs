using Aronia.Storage;

namespace Aronia.Sqlite;

/// <summary>Wakes the worker loops when a session that appended events or queued a job commits. The loops run in the same process, so nothing is listened to.</summary>
public sealed class SqliteWakeSignals : IWakeSignals
{
    private readonly Dictionary<string, TaskCompletionSource> _waiters = new(StringComparer.Ordinal)
    {
        [WakeChannels.Events] = NewSource(),
        [WakeChannels.Jobs] = NewSource(),
        [WakeChannels.Presence] = NewSource(),
    };

    public Task WaitAsync(string channel, CancellationToken cancellationToken)
    {
        lock (_waiters)
        {
            return _waiters.TryGetValue(channel, out var source) ? source.Task.WaitAsync(cancellationToken) : Task.Delay(Timeout.Infinite, cancellationToken);
        }
    }

    internal void Signal(string channel)
    {
        TaskCompletionSource fired;
        lock (_waiters)
        {
            fired = _waiters[channel];
            _waiters[channel] = NewSource();
        }
        fired.TrySetResult();
    }

    private static TaskCompletionSource NewSource() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
