namespace Aronia.Postgres;

/// <summary>
/// Another transaction holds the lock that covers every entry, or waits for it (ADR 0022's <i>Many entries</i>): this one
/// rolls back and runs again later, without waiting on a pooled connection meanwhile (<see cref="PostgresStorage.IsEntriesBusy"/>).
/// </summary>
internal sealed class EntriesBusyException()
    : Exception("Another transaction is writing very many entries and holds the lock that covers every entry; run this one again when it is done.");
