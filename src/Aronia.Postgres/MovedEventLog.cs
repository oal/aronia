using System.Globalization;
using Npgsql;

namespace Aronia.Postgres;

/// <summary>
/// The event log of a database that came from another Postgres server (<c>pg_dump</c>, logical replication). Its events and
/// cursors carry the other server's transaction ids, which this one, counting from its own, may take long to reach: until then the
/// restored events are above every reader's horizon, and new ones sort before the restored cursors (ADR 0022's <i>Another server's ids</i>).
/// </summary>
internal static class MovedEventLog
{
    /// <summary>
    /// Below the id of any transaction that writes an event: making a server takes more transactions than this. The ids
    /// <see cref="RenumberAsync"/> gives are below it, one for each cursor at most.
    /// </summary>
    internal const int FirstOwnId = 500;

    // An event or a cursor anyone can see is from a transaction that ended before the snapshot, so on its own server it is below the
    // snapshot's xmax, always. pg_upgrade and copies of the data folder take the counter along.
    private const string IsMoved = """
        SELECT EXISTS (SELECT 1 FROM events WHERE tx_id >= pg_snapshot_xmax(pg_current_snapshot()))
            OR EXISTS (SELECT 1 FROM consumers WHERE tx_id >= pg_snapshot_xmax(pg_current_snapshot()))
        """;

    // One statement, so everything goes by one snapshot. What came with the database is every event up to the last position that has
    // an id of the other server's: the dump has the sequence too, so what was written here before this ran is after it, and stays.
    //
    // The new id is how many cursors are before the event. So the events between two cursors share one and are in order of position:
    // an entry's stay in the order they were written, and no event changes sides of any cursor. A cursor goes to the end of the
    // events it had passed. All the new ids are below those of this server's transactions, so what is written here comes after.
    //
    // A consumer that read some of what was written here before this ran gets that again, and nothing is skipped. Nothing is changed when
    // this server has counted past the last of the other's ids since the check.
    private const string Rank = "(SELECT count(*) FROM cursors c WHERE (c.tx_id, c.position) < (t.tx_id, t.position))::text::xid8";

    private const string Renumber = $"""
        WITH server AS MATERIALIZED (SELECT pg_snapshot_xmax(pg_current_snapshot()) AS next),
        moved AS MATERIALIZED (
            SELECT greatest((SELECT max(position) FROM events WHERE tx_id >= next), (SELECT max(position) FROM consumers WHERE tx_id >= next)) AS last FROM server),
        cursors AS MATERIALIZED (SELECT DISTINCT tx_id, position FROM consumers),
        e AS (UPDATE events t SET tx_id = {Rank} FROM moved WHERE t.position <= moved.last RETURNING 1),
        f AS (UPDATE handler_failures t SET tx_id = {Rank} FROM moved WHERE t.position <= moved.last),
        c AS (UPDATE consumers t SET tx_id = {Rank}, position = moved.last FROM moved WHERE moved.last IS NOT NULL AND (t.tx_id, t.position) > ('0', 0) RETURNING 1)
        SELECT (SELECT count(*) FROM e), (SELECT count(*) FROM c)
        """;

    /// <summary>
    /// Gives the restored events and cursors ids of their own below this server's, when there are any of another server's. It keeps
    /// the order of each entry's events, and which events each consumer has read. Null when there was nothing to do. The caller holds the migration lock.
    /// </summary>
    public static async Task<(long Events, long Consumers)?> RenumberAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using (var moved = new NpgsqlCommand(IsMoved, connection))
        {
            if (await moved.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not true)
            {
                return null;
            }
        }
        // As a migration, it takes as long as the log is.
        await using var renumber = new NpgsqlCommand(Renumber, connection) { CommandTimeout = 0 };
        await using var reader = await renumber.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        return (reader.GetInt64(0), reader.GetInt64(1));
    }

    /// <summary>
    /// Whether a cursor (<c>$1</c>, <c>$2</c>) kept outside the database is one this log gave out. After a move its id is the other
    /// server's: ahead of this one's, or, once this server has got that far, not the id its event has. If that event is pruned,
    /// the last one before it tells: a restored one means the cursor may be from before the move, and it isn't trusted.
    /// </summary>
    internal static readonly string Knows = string.Create(CultureInfo.InvariantCulture, $"""
        SELECT $1::xid8 < pg_snapshot_xmax(pg_current_snapshot())
           AND NOT EXISTS (SELECT 1 FROM events WHERE position = $2 AND tx_id <> $1)
           AND ($1 < '{FirstOwnId}' OR coalesce((SELECT tx_id FROM events WHERE position <= $2 ORDER BY position DESC LIMIT 1) >= '{FirstOwnId}', true))
        """);
}
