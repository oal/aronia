using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Aronia.Events;
using Aronia.Json;
using Aronia.Operations;
using Aronia.Problems;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Sqlite;

internal sealed partial class SqliteEventStore(SqliteSession session) : SqliteStoreBase(session), IEventStore
{
    public async ValueTask AppendAsync(IReadOnlyList<EventRecord> events, CancellationToken ct)
    {
        if (events.Count == 0)
        {
            return;
        }
        foreach (var e in events)
        {
            await WriteAsync(
                "INSERT INTO events (id, type, retention, entry_id, changeset_id, actor, payload, cache_tags, at) VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9)",
                ct, Sql.Uuid(e.Id), Sql.Text(e.Type), Sql.Text(e.Retention == EventRetention.Audit ? "audit" : "draft"), Sql.Uuid(e.EntryId), Sql.Uuid(e.ChangesetId),
                Sql.Actor(e.Actor), Sql.Jsonb(e.Payload), Sql.TextArray(e.CacheTags), Sql.Time(e.At)).ConfigureAwait(false);
        }
        // Every r:{site}:{locale} purges that locale's trees and route sets: count it, so a client paging a tree sees the
        // change between pages (meta.treeVersion).
        var trees = events.SelectMany(e => e.CacheTags).Where(t => t.StartsWith("r:", StringComparison.Ordinal)).Distinct(StringComparer.Ordinal)
            .Select(t => t.Split(':', 3)).Where(p => p.Length == 3).Select(p => (Site: p[1], Locale: p[2]))
            .OrderBy(k => k.Site, StringComparer.Ordinal).ThenBy(k => k.Locale, StringComparer.Ordinal).ToList();
        foreach (var (site, locale) in trees)
        {
            await WriteAsync("INSERT INTO tree_versions (site_id, locale, version) VALUES ($1, $2, 1) ON CONFLICT (site_id, locale) DO UPDATE SET version = version + 1",
                ct, Sql.Text(site), Sql.Text(locale)).ConfigureAwait(false);
        }
        Session.Signal(WakeChannels.Events);
    }

    // An entry's writes take their revisions and their positions in one order (its lock), so the walk back over events_entry
    // ends at the revision's own event, or the first one below it.
    // Until 0.1.0-preview.15, changesets.addEntry took one revision for the changeset's draft and the shared draft it threw away, and its
    // changeset.entryAdded (written at the same time) didn't name it: such a revision is the changeset's too.
    public async ValueTask<bool> IsRevisionOfAnotherLayerAsync(Guid entryId, long revision, Guid? changeset, CancellationToken ct) =>
        (await ListAsync(
            """
            SELECT 1 FROM (
                SELECT payload ->> 'revision' AS revision, changeset_id, at, position FROM events INDEXED BY events_entry
                WHERE entry_id = $1 AND type IN ('entry.draftSaved', 'changeset.entryAdded') AND payload ->> 'revision' <= $2
                ORDER BY position DESC LIMIT 1) w
            WHERE w.revision = $2 AND w.changeset_id IS NOT $3
              AND NOT EXISTS (
                  SELECT 1 FROM events a INDEXED BY events_entry
                  WHERE w.changeset_id IS NULL AND a.entry_id = $1 AND a.position > w.position AND a.type = 'changeset.entryAdded' AND a.changeset_id = $3 AND a.at = w.at
                    AND a.payload ->> 'revision' IS NULL)
            """,
            r => r.GetInt64(0), ct, Sql.Uuid(entryId), Sql.Long(revision), Sql.Uuid(changeset)).ConfigureAwait(false)).Count > 0;

    // A claim in the process, not a write: a claimed batch leaves the writer to others until the cursor moves.
    public ValueTask<bool> TryClaimConsumerAsync(string consumer, CancellationToken ct) => ValueTask.FromResult(Session.TryClaim("consumer:" + consumer));

    public ValueTask ClaimConsumerAsync(string consumer, CancellationToken ct) => Session.ClaimAsync("consumer:" + consumer, ct);

    public async ValueTask<bool> DeleteConsumerAsync(string consumer, CancellationToken ct) =>
        await ExecuteAsync("DELETE FROM consumers WHERE name = $1", ct, Sql.Text(consumer)).ConfigureAwait(false) == 1;

    private sealed record CursorRow(EventCursor Cursor);

    public async ValueTask<EventCursor?> GetConsumerCursorAsync(string consumer, CancellationToken ct) =>
        (await SingleAsync("SELECT tx_id, position FROM consumers WHERE name = $1",
            r => new CursorRow(new EventCursor((ulong)r.GetInt64(0), r.GetInt64(1))), ct, Sql.Text(consumer)).ConfigureAwait(false))?.Cursor;

    public async ValueTask<EventCursor> EnsureConsumerAsync(string consumer, bool atEnd, DateTimeOffset now, CancellationToken ct)
    {
        // One writer at a time: the events' positions follow the order they were committed in.
        await ExecuteAsync(atEnd
            ? $"""
              INSERT INTO consumers (name, tx_id, position, updated_at)
              SELECT $1, 0, ({SqliteEventLog.EndPosition}), $2 WHERE true
              ON CONFLICT (name) DO NOTHING
              """
            : "INSERT INTO consumers (name, updated_at) VALUES ($1, $2) ON CONFLICT (name) DO NOTHING",
            ct, Sql.Text(consumer), Sql.Time(now)).ConfigureAwait(false);
        return (await GetConsumerCursorAsync(consumer, ct).ConfigureAwait(false))!.Value;
    }

    public async ValueTask MoveConsumerAsync(string consumer, EventCursor cursor, DateTimeOffset now, CancellationToken ct) =>
        await ExecuteAsync(
            "UPDATE consumers SET tx_id = $2, position = $3, updated_at = $4 WHERE name = $1 AND (tx_id, position) < ($2, $3)",
            ct, Sql.Text(consumer), Sql.Long((long)cursor.TxId), Sql.Long(cursor.Position), Sql.Time(now)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<LoggedEvent>> ReadEventsAsync(EventCursor after, int limit, CancellationToken ct) =>
        await ListAsync($"""
            SELECT {SqliteEventLog.Columns} FROM events
            WHERE (tx_id, position) > ($1, $2)
            ORDER BY tx_id, position LIMIT $3
            """, SqliteEventLog.Map, ct, Sql.Long((long)after.TxId), Sql.Long(after.Position), Sql.Int(Math.Clamp(limit, 1, 10_000))).ConfigureAwait(false);

    public ValueTask<bool> KnowsAsync(EventCursor cursor, CancellationToken ct) => ValueTask.FromResult(SqliteEventLog.Knows(cursor));

    public async ValueTask<IReadOnlyList<ConsumerLag>> GetConsumersAsync(int countLimit, CancellationToken ct) =>
        await ListAsync("""
            SELECT c.name, c.position, c.updated_at,
                   (SELECT count(*) FROM (SELECT 1 FROM events e WHERE e.position > c.position LIMIT $1)),
                   (SELECT e.at FROM events e WHERE e.position > c.position ORDER BY e.position LIMIT 1)
            FROM consumers c ORDER BY c.name
            """, r => new ConsumerLag(r.GetString(0), new EventCursor(0, r.GetInt64(1)), r.GetTime(2), r.GetInt64(3), r.GetTimeOrNull(4)), ct, Sql.Int(countLimit))
            .ConfigureAwait(false);

    public ValueTask<LoggedEvent?> GetEventAsync(Guid id, CancellationToken ct) =>
        SingleAsync($"SELECT {SqliteEventLog.Columns} FROM events WHERE id = $1", SqliteEventLog.Map, ct, Sql.Uuid(id));

    private const string FailureColumns = "handler, event_id, tx_id, position, event_type, state, attempts, error, first_failed_at, last_failed_at, next_attempt_at, reason";

    private static HandlerFailureRow MapFailure(SqliteDataReader r) => new(
        r.GetString(0), r.GetGuid(1), new EventCursor((ulong)r.GetInt64(2), r.GetInt64(3)), r.GetString(4), r.GetString(5), r.GetInt32(6), r.GetString(7),
        r.GetTime(8), r.GetTime(9), r.GetTimeOrNull(10), r.IsDBNull(11) ? null : r.GetString(11));

    public ValueTask<HandlerFailureRow?> GetHandlerFailureAsync(string handler, Guid eventId, CancellationToken ct) =>
        SingleAsync($"SELECT {FailureColumns} FROM handler_failures WHERE handler = $1 AND event_id = $2", MapFailure, ct, Sql.Text(handler), Sql.Uuid(eventId));

    public async ValueTask SaveHandlerFailureAsync(HandlerFailureRow f, CancellationToken ct) =>
        await ExecuteAsync($"""
            INSERT INTO handler_failures ({FailureColumns}) VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12)
            ON CONFLICT (handler, event_id) DO UPDATE SET state = excluded.state, attempts = excluded.attempts, error = excluded.error,
                last_failed_at = excluded.last_failed_at, next_attempt_at = excluded.next_attempt_at, reason = excluded.reason
            """, ct, Sql.Text(f.Handler), Sql.Uuid(f.EventId), Sql.Long((long)f.Cursor.TxId), Sql.Long(f.Cursor.Position), Sql.Text(f.EventType), Sql.Text(f.State),
            Sql.Int(f.Attempts), Sql.Text(f.Error), Sql.Time(f.FirstFailedAt), Sql.Time(f.LastFailedAt), Sql.Time(f.NextAttemptAt), Sql.Text(f.Reason)).ConfigureAwait(false);

    public async ValueTask<bool> DeleteHandlerFailureAsync(string handler, Guid eventId, CancellationToken ct) =>
        await ExecuteAsync("DELETE FROM handler_failures WHERE handler = $1 AND event_id = $2", ct, Sql.Text(handler), Sql.Uuid(eventId)).ConfigureAwait(false) == 1;

    public async ValueTask<IReadOnlyList<HandlerFailureRow>> ListHandlerFailuresAsync(string? handler, string? state, int limit, CancellationToken ct) =>
        await ListAsync($"""
            SELECT {FailureColumns} FROM handler_failures WHERE ($1 IS NULL OR handler = $1) AND ($2 IS NULL OR state = $2)
            ORDER BY handler, tx_id, position LIMIT $3
            """, MapFailure, ct, Sql.Text(handler), Sql.Text(state), Sql.Int(limit)).ConfigureAwait(false);

    public async ValueTask<int> DeleteRetryingHandlerFailuresAsync(string handler, EventCursor cursor, CancellationToken ct) =>
        await ExecuteAsync("DELETE FROM handler_failures WHERE handler = $1 AND state = 'retrying' AND (tx_id, position) <= ($2, $3)",
            ct, Sql.Text(handler), Sql.Long((long)cursor.TxId), Sql.Long(cursor.Position)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyDictionary<string, IReadOnlyDictionary<string, int>>> CountHandlerFailuresAsync(CancellationToken ct) =>
        (await ListAsync("SELECT handler, state, count(*) FROM handler_failures GROUP BY handler, state", r => (r.GetString(0), r.GetString(1), r.GetInt32(2)), ct).ConfigureAwait(false))
            .GroupBy(r => r.Item1, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => (IReadOnlyDictionary<string, int>)g.ToDictionary(r => r.Item2, r => r.Item3, StringComparer.Ordinal), StringComparer.Ordinal);

    public async ValueTask<int> MarkHandlerReplayAsync(string handler, Guid? eventId, DateTimeOffset now, CancellationToken ct) =>
        await ExecuteAsync("UPDATE handler_failures SET state = 'replay', next_attempt_at = $3 WHERE handler = $1 AND state = 'parked' AND ($2 IS NULL OR event_id = $2)",
            ct, Sql.Text(handler), Sql.Uuid(eventId), Sql.Time(now)).ConfigureAwait(false);

    public async ValueTask<int> DeleteHandlerFailuresAsync(string handler, CancellationToken ct) =>
        await ExecuteAsync("DELETE FROM handler_failures WHERE handler = $1", ct, Sql.Text(handler)).ConfigureAwait(false);
}
