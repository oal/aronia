namespace Aronia.Postgres;

/// <summary>
/// Another transaction holds the lock that covers every entry, or waits for it (ADR 0022's <i>Many entries</i>): this one
/// rolls back and runs again later, without waiting on a pooled connection meanwhile (<see cref="PostgresStorage.IsEntriesBusy"/>).
/// </summary>
/// <param name="queue">
/// Whether the next attempt should wait for a turn (<see cref="EntryQueue"/>) and then for the covering lock before its entries':
/// it found no share. False: it had its share but another writer held one of its entries, so it runs again as usual after a pause.
/// </param>
internal sealed class EntriesBusyException(bool queue, Exception? inner = null)
    : Exception("Another transaction is writing very many entries and holds the lock that covers every entry; run this one again when it is done.", inner)
{
    public bool Queue { get; } = queue;
}

/// <summary>
/// The turns of a process's operations to wait, on a connection, in Postgres' queue for a share of the covering lock: a third of
/// the pool's connections for operations, so the rest stay for reads and for other writes. Operations wait for a turn in the order
/// they asked, without a connection.
/// </summary>
internal sealed class EntryQueue(int operationConnections)
{
    /// <summary>How long one waits in Postgres' queue before it gives its connection back and waits for another turn.</summary>
    public static readonly TimeSpan Wait = TimeSpan.FromSeconds(2);

    private readonly SemaphoreSlim _slots = new(Math.Max(1, operationConnections / 3));

    /// <summary>A turn, or null after <paramref name="wait"/>.</summary>
    public async ValueTask<Aronia.Storage.EntriesTurn?> WaitAsync(TimeSpan wait, CancellationToken ct) =>
        // SemaphoreSlim gives a released slot to the longest waiter.
        await _slots.WaitAsync(wait, ct).ConfigureAwait(false) ? new Turn(_slots) : null;

    private sealed class Turn(SemaphoreSlim slots) : Aronia.Storage.EntriesTurn
    {
        private int _released;

        protected override void Release()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                slots.Release();
            }
        }
    }
}
