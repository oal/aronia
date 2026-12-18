namespace Aronia.Postgres;

/// <summary>
/// Another transaction holds the lock that covers every entry, or waits for it (ADR 0022's <i>Many entries</i>): this one
/// rolls back and runs again later, without waiting on a pooled connection meanwhile (<see cref="PostgresStorage.IsEntriesBusy"/>).
/// </summary>
internal sealed class EntriesBusyException(Exception? inner = null)
    : Exception("Another transaction is writing very many entries and holds the lock that covers every entry; run this one again when it is done.", inner);

/// <summary>
/// How many of a process's transactions may wait on their connections, in Postgres' queue, for a share of the covering lock
/// (<see cref="PostgresContentStore"/>'s <c>QueueForShareAsync</c>): a third of the pool's connections for operations, so the
/// rest stay for reads and for other writes.
/// </summary>
internal sealed class EntryQueue(int operationConnections)
{
    /// <summary>How long one waits in the queue before it gives its connection back and tries again later.</summary>
    public static readonly TimeSpan Wait = TimeSpan.FromSeconds(2);

    private readonly SemaphoreSlim _slots = new(Math.Max(1, operationConnections / 3));

    public bool TryEnter() => _slots.Wait(0);

    public void Exit() => _slots.Release();
}
