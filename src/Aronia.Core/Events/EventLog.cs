namespace Aronia.Events;

/// <summary>
/// A consumer's position in the event log: the writing transaction and the event's position within the log. Events
/// are read in (<see cref="TxId"/>, <see cref="Position"/>) order, and only from transactions that finished before
/// every transaction still in flight, so an event a late-committing transaction wrote is never skipped.
/// </summary>
public readonly record struct EventCursor(ulong TxId, long Position)
{
    /// <summary>Before the first event.</summary>
    public static EventCursor Start => default;

    public bool IsAfter(EventCursor other) => TxId > other.TxId || (TxId == other.TxId && Position > other.Position);
}

/// <summary>An event as the log stores it: its record plus where it sits in the log.</summary>
public sealed record LoggedEvent(long Position, ulong TxId, EventRecord Event)
{
    public EventCursor Cursor => new(TxId, Position);
}

/// <summary>An event's cache tags, and whether no event that sorts before it can still come (<see cref="IEventLog.ReadTagsAsync"/>).</summary>
public sealed record EventTags(EventCursor Cursor, bool Settled, IReadOnlyList<string> Tags);

/// <summary>
/// A batch claimed by a consumer. The batch's transaction holds an advisory lock on the consumer while it is open (no
/// row lock, so it takes no transaction id and doesn't hold back the horizon), so two workers of the same consumer never
/// process the same events (the second one's claim comes back empty). Acknowledging moves the
/// cursor and releases the claim; disposing without acknowledging releases it and leaves the cursor where it was.
/// </summary>
public interface IEventBatch : IAsyncDisposable
{
    string Consumer { get; }

    /// <summary>The cursor before this batch.</summary>
    EventCursor From { get; }

    IReadOnlyList<LoggedEvent> Events { get; }

    /// <summary>Moves the consumer's cursor to <paramref name="processed"/> (the last event handled) and releases the claim.</summary>
    ValueTask AcknowledgeAsync(EventCursor processed, CancellationToken cancellationToken);
}

/// <summary>
/// The event log as its consumers read it (docs/spec/10-platform.md#event-log). Events are appended by operations in
/// their own transactions; readers see only events of finished transactions older than every transaction still in
/// flight (<c>pg_snapshot_xmin</c>), so ordering by (transaction id, position) never skips a late commit. A long
/// transaction holds every consumer back until it finishes.
/// </summary>
public interface IEventLog
{
    /// <summary>
    /// The end of the log now: after the last event every reader can see (a transaction still in flight sorts after it,
    /// so its events are read once it commits). Writes nothing.
    /// </summary>
    ValueTask<EventCursor> GetEndAsync(CancellationToken cancellationToken);

    /// <summary>Reads up to <paramref name="limit"/> events after <paramref name="after"/>, without a consumer.</summary>
    ValueTask<IReadOnlyList<LoggedEvent>> ReadAsync(EventCursor after, int limit, CancellationToken cancellationToken);

    /// <summary>
    /// The cache tags of up to <paramref name="limit"/> events after <paramref name="after"/>, for a cache in this process: every committed
    /// event, also those that other reads hold back until older transactions finish. Such an event isn't <see cref="EventTags.Settled"/>: one
    /// that sorts before it may still come, so a reader moves its cursor past settled events only, and sees the others again.
    /// </summary>
    ValueTask<IReadOnlyList<EventTags>> ReadTagsAsync(EventCursor after, int limit, CancellationToken cancellationToken);

    /// <summary>
    /// Whether a cursor kept outside the database (a feed's reader's, another environment's) is one this log gave out. One from before
    /// the database moved to another server isn't: reading on from it would skip events without saying so.
    /// </summary>
    ValueTask<bool> KnowsAsync(EventCursor cursor, CancellationToken cancellationToken);

    /// <summary>
    /// Claims the next batch for a consumer (created at the start of the log on first use). Returns null when another
    /// worker holds the consumer's claim.
    /// </summary>
    ValueTask<IEventBatch?> ClaimAsync(string consumer, int limit, CancellationToken cancellationToken);

    /// <summary>A consumer's cursor, or null when it has never claimed.</summary>
    ValueTask<EventCursor?> GetCursorAsync(string consumer, CancellationToken cancellationToken);
}

/// <summary>A consumer's lag: <see cref="Pending"/> events after its cursor (at most the count limit asked for), the oldest at <see cref="OldestPendingAt"/>.</summary>
public sealed record ConsumerLag(string Name, EventCursor Cursor, DateTimeOffset UpdatedAt, long Pending, DateTimeOffset? OldestPendingAt);

/// <summary>
/// An event consumer whose lag depends on something outside the host (vector search's embedding provider): readiness
/// reports its lag as degraded, not unhealthy, so an outage elsewhere doesn't take the host out of rotation. Register it
/// as a singleton.
/// </summary>
public sealed record AdvisoryConsumer(string Name);

