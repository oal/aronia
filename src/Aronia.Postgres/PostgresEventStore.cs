using System.Text.Json;
using Npgsql;
using Aronia.Problems;
using Aronia.Events;
using Aronia.Json;
using Aronia.Storage;

namespace Aronia.Postgres;

internal sealed class PostgresEventStore(NpgsqlConnection connection, NpgsqlTransaction transaction, PendingWrites writes)
    : PostgresStoreBase(connection, transaction, writes), IEventStore
{
    public async ValueTask AppendAsync(IReadOnlyList<EventRecord> events, CancellationToken ct)
    {
        if (events.Count == 0)
        {
            return;
        }
        // One statement for all of them, inserted in the order given (their positions follow it).
        static NpgsqlParameter Array<T>(IEnumerable<T> values, NpgsqlTypes.NpgsqlDbType type) =>
            new() { Value = values.ToArray(), NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Array | type };
        await ExecuteAsync(
            """
            INSERT INTO events (id, type, retention, entry_id, changeset_id, actor, payload, cache_tags, at)
            SELECT e.id, e.type, e.retention, e.entry_id, e.changeset_id, e.actor, e.payload, ARRAY(SELECT jsonb_array_elements_text(e.tags)), e.at
            FROM unnest($1::uuid[], $2::text[], $3::text[], $4::uuid[], $5::uuid[], $6::jsonb[], $7::jsonb[], $8::jsonb[], $9::timestamptz[])
                 WITH ORDINALITY AS e(id, type, retention, entry_id, changeset_id, actor, payload, tags, at, n)
            ORDER BY e.n
            """,
            ct,
            Sql.UuidArray(events.Select(e => e.Id)),
            Sql.TextArray(events.Select(e => e.Type)),
            Sql.TextArray(events.Select(e => e.Retention == EventRetention.Audit ? "audit" : "draft")),
            Sql.NullableUuidArray(events.Select(e => e.EntryId)),
            Sql.NullableUuidArray(events.Select(e => e.ChangesetId)),
            Array(events.Select(e => JsonSerializer.Serialize(e.Actor, AroniaJson.Context.ActorRef)), NpgsqlTypes.NpgsqlDbType.Jsonb),
            Array(events.Select(e => JsonSerializer.Serialize(e.Payload, AroniaJson.Context.JsonObject)), NpgsqlTypes.NpgsqlDbType.Jsonb),
            Array(events.Select(e => new System.Text.Json.Nodes.JsonArray([.. e.CacheTags.Select(t => (System.Text.Json.Nodes.JsonNode?)t)]).ToJsonString()), NpgsqlTypes.NpgsqlDbType.Jsonb),
            Array(events.Select(e => e.At.ToUniversalTime()), NpgsqlTypes.NpgsqlDbType.TimestampTz)).ConfigureAwait(false);
        // Every r:{site}:{locale} purges that locale's trees and route sets: count it, so a client paging a tree sees the
        // change between pages (meta.treeVersion). In key order, so concurrent writers lock the rows alike.
        var trees = events.SelectMany(e => e.CacheTags).Where(t => t.StartsWith("r:", StringComparison.Ordinal)).Distinct(StringComparer.Ordinal)
            .Select(t => t.Split(':', 3)).Where(p => p.Length == 3).Select(p => (Site: p[1], Locale: p[2]))
            .OrderBy(k => k.Site, StringComparer.Ordinal).ThenBy(k => k.Locale, StringComparer.Ordinal).ToList();
        if (trees.Count > 0)
        {
            await WriteAsync(
                """
                INSERT INTO tree_versions (site_id, locale, version)
                SELECT k.site_id, k.locale, 1 FROM unnest($1::text[], $2::text[]) WITH ORDINALITY AS k(site_id, locale, n) ORDER BY k.n
                ON CONFLICT (site_id, locale) DO UPDATE SET version = tree_versions.version + 1
                """,
                ct, Sql.TextArray(trees.Select(k => k.Site)), Sql.TextArray(trees.Select(k => k.Locale))).ConfigureAwait(false);
        }
        // Delivered when the transaction commits: wakes the event consumers (webhooks, the search indexer).
        await ExecuteAsync("SELECT pg_notify('aronia_events', '')", ct).ConfigureAwait(false);
    }

    // An entry's writes take their revisions and their positions in one order (its lock), so the walk back over events_entry
    // ends at the revision's own event, or the first one below it. The entry is given as a range of (entry_id, position), which only that
    // index has in order: with an equality, the planner may walk the whole log back by position instead.
    // Until 0.1.0-preview.15, changesets.addEntry took one revision for the changeset's draft and the shared draft it threw away, and its
    // changeset.entryAdded (written at the same time) didn't name it: such a revision is the changeset's too.
    public async ValueTask<bool> IsRevisionOfAnotherLayerAsync(Guid entryId, long revision, Guid? changeset, CancellationToken ct)
    {
        await using var command = await CommandAsync(ct,
            """
            SELECT EXISTS (
                SELECT 1 FROM (
                    SELECT (payload ->> 'revision')::bigint AS revision, changeset_id, at, position FROM events
                    WHERE entry_id IS NOT NULL AND (entry_id, position) >= ($1, 0) AND (entry_id, position) <= ($1, 9223372036854775807)
                      AND type IN ('entry.draftSaved', 'changeset.entryAdded') AND (payload ->> 'revision')::bigint <= $2
                    ORDER BY entry_id DESC, position DESC LIMIT 1) w
                WHERE w.revision = $2 AND w.changeset_id IS DISTINCT FROM $3
                  AND NOT EXISTS (
                      SELECT 1 FROM events a
                      WHERE w.changeset_id IS NULL AND a.entry_id IS NOT NULL AND (a.entry_id, a.position) > ($1, w.position) AND (a.entry_id, a.position) <= ($1, 9223372036854775807)
                        AND a.type = 'changeset.entryAdded' AND a.changeset_id = $3 AND a.at = w.at AND a.payload ->> 'revision' IS NULL))
            """, Sql.Uuid(entryId), Sql.Long(revision), Sql.Uuid(changeset)).ConfigureAwait(false);
        return (bool)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
    }

    // Event handlers: the claim, the cursor and the failures, all in this session's transaction.

    private const string ClaimKey = "hashtextextended('aronia:consumer:' || current_schema() || ':' || $1, 0)";

    public async ValueTask<bool> TryClaimConsumerAsync(string consumer, CancellationToken ct)
    {
        await using var command = await CommandAsync(ct, $"SELECT pg_try_advisory_xact_lock({ClaimKey})", Sql.Text(consumer)).ConfigureAwait(false);
        return (bool)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
    }

    public async ValueTask ClaimConsumerAsync(string consumer, CancellationToken ct) =>
        await LockAsync($"pg_advisory_xact_lock({ClaimKey})", () => Fail.WriteBusy("the event consumer (it is handling an event)"), ct, Sql.Text(consumer)).ConfigureAwait(false);

    private sealed record CursorRow(EventCursor Cursor);

    public async ValueTask<EventCursor?> GetConsumerCursorAsync(string consumer, CancellationToken ct) =>
        (await SingleAsync("SELECT tx_id, position FROM consumers WHERE name = $1",
            r => new CursorRow(new EventCursor(r.GetFieldValue<ulong>(0), r.GetInt64(1))), ct, Sql.Text(consumer)).ConfigureAwait(false))?.Cursor;

    public async ValueTask<EventCursor> EnsureConsumerAsync(string consumer, bool atEnd, DateTimeOffset now, CancellationToken ct)
    {
        // The end is the last event every reader can see now: a transaction still in flight sorts after it, so its events
        // are read once it commits.
        await ExecuteAsync(atEnd
            ? $"""
              INSERT INTO consumers (name, tx_id, position, updated_at)
              SELECT $1, e.tx_id, e.position, $2
              FROM ({PostgresEventLog.EndCursor}) e
              ON CONFLICT (name) DO NOTHING
              """
            : "INSERT INTO consumers (name, updated_at) VALUES ($1, $2) ON CONFLICT (name) DO NOTHING",
            ct, Sql.Text(consumer), Sql.Time(now)).ConfigureAwait(false);
        return (await GetConsumerCursorAsync(consumer, ct).ConfigureAwait(false))!.Value;
    }

    public async ValueTask MoveConsumerAsync(string consumer, EventCursor cursor, DateTimeOffset now, CancellationToken ct) =>
        await ExecuteAsync(
            "UPDATE consumers SET tx_id = $2, position = $3, updated_at = $4 WHERE name = $1 AND (tx_id, position) < ($2::xid8, $3::bigint)",
            ct, Sql.Text(consumer), Sql.Xid8(cursor.TxId), Sql.Long(cursor.Position), Sql.Time(now)).ConfigureAwait(false);

    public async ValueTask<bool> DeleteConsumerAsync(string consumer, CancellationToken ct) =>
        await ExecuteAsync("DELETE FROM consumers WHERE name = $1", ct, Sql.Text(consumer)).ConfigureAwait(false) == 1;

    public async ValueTask<IReadOnlyList<LoggedEvent>> ReadEventsAsync(EventCursor after, int limit, CancellationToken ct) =>
        await ListAsync($"""
            SELECT {PostgresEventLog.Columns} FROM events
            WHERE tx_id < pg_snapshot_xmin(pg_current_snapshot()) AND (tx_id, position) > ($1::xid8, $2::bigint)
            ORDER BY tx_id, position LIMIT $3
            """, PostgresEventLog.Map, ct, Sql.Xid8(after.TxId), Sql.Long(after.Position), Sql.Int(Math.Clamp(limit, 1, 10_000))).ConfigureAwait(false);

    public async ValueTask<bool> KnowsAsync(EventCursor cursor, CancellationToken ct)
    {
        await using var command = await CommandAsync(ct, MovedEventLog.Knows, Sql.Xid8(cursor.TxId), Sql.Long(cursor.Position)).ConfigureAwait(false);
        return (bool)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
    }

    public async ValueTask<IReadOnlyList<ConsumerLag>> GetConsumersAsync(int countLimit, CancellationToken ct) =>
        await ListAsync("""
            SELECT c.name, c.tx_id, c.position, c.updated_at,
                   (SELECT count(*) FROM (SELECT 1 FROM events e WHERE (e.tx_id, e.position) > (c.tx_id, c.position) LIMIT $1) pending),
                   (SELECT min(e.at) FROM (SELECT e.at FROM events e WHERE (e.tx_id, e.position) > (c.tx_id, c.position) ORDER BY e.tx_id, e.position LIMIT 1) e)
            FROM consumers c ORDER BY c.name
            """, r => new ConsumerLag(r.GetString(0), new EventCursor(r.GetFieldValue<ulong>(1), r.GetInt64(2)), r.GetTime(3), r.GetInt64(4), r.GetTimeOrNull(5)),
            ct, Sql.Int(countLimit)).ConfigureAwait(false);

    public async ValueTask<LoggedEvent?> GetEventAsync(Guid id, CancellationToken ct) =>
        await SingleAsync($"SELECT {PostgresEventLog.Columns} FROM events WHERE id = $1", PostgresEventLog.Map, ct, Sql.Uuid(id)).ConfigureAwait(false);

    private const string FailureColumns = "handler, event_id, tx_id, position, event_type, state, attempts, error, first_failed_at, last_failed_at, next_attempt_at, reason";

    private static HandlerFailureRow MapFailure(NpgsqlDataReader r) => new(
        r.GetString(0), r.GetGuid(1), new EventCursor(r.GetFieldValue<ulong>(2), r.GetInt64(3)), r.GetString(4), r.GetString(5), r.GetInt32(6), r.GetString(7),
        r.GetTime(8), r.GetTime(9), r.GetTimeOrNull(10), r.IsDBNull(11) ? null : r.GetString(11));

    public ValueTask<HandlerFailureRow?> GetHandlerFailureAsync(string handler, Guid eventId, CancellationToken ct) =>
        SingleAsync($"SELECT {FailureColumns} FROM handler_failures WHERE handler = $1 AND event_id = $2", MapFailure, ct, Sql.Text(handler), Sql.Uuid(eventId));

    public async ValueTask SaveHandlerFailureAsync(HandlerFailureRow f, CancellationToken ct) =>
        await ExecuteAsync($"""
            INSERT INTO handler_failures ({FailureColumns}) VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12)
            ON CONFLICT (handler, event_id) DO UPDATE SET state = excluded.state, attempts = excluded.attempts, error = excluded.error,
                last_failed_at = excluded.last_failed_at, next_attempt_at = excluded.next_attempt_at, reason = excluded.reason
            """, ct, Sql.Text(f.Handler), Sql.Uuid(f.EventId), Sql.Xid8(f.Cursor.TxId), Sql.Long(f.Cursor.Position), Sql.Text(f.EventType), Sql.Text(f.State),
            Sql.Int(f.Attempts), Sql.Text(f.Error), Sql.Time(f.FirstFailedAt), Sql.Time(f.LastFailedAt), Sql.Time(f.NextAttemptAt), Sql.Text(f.Reason)).ConfigureAwait(false);

    public async ValueTask<bool> DeleteHandlerFailureAsync(string handler, Guid eventId, CancellationToken ct) =>
        await ExecuteAsync("DELETE FROM handler_failures WHERE handler = $1 AND event_id = $2", ct, Sql.Text(handler), Sql.Uuid(eventId)).ConfigureAwait(false) == 1;

    public async ValueTask<IReadOnlyList<HandlerFailureRow>> ListHandlerFailuresAsync(string? handler, string? state, int limit, CancellationToken ct) =>
        await ListAsync($"""
            SELECT {FailureColumns} FROM handler_failures
            WHERE ($1::text IS NULL OR handler = $1) AND ($2::text IS NULL OR state = $2)
            ORDER BY handler, tx_id, position LIMIT $3
            """, MapFailure, ct, Sql.Text(handler), Sql.Text(state), Sql.Int(limit)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyDictionary<string, IReadOnlyDictionary<string, int>>> CountHandlerFailuresAsync(CancellationToken ct) =>
        (await ListAsync("SELECT handler, state, count(*)::int FROM handler_failures GROUP BY handler, state", r => (r.GetString(0), r.GetString(1), r.GetInt32(2)), ct).ConfigureAwait(false))
            .GroupBy(r => r.Item1, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => (IReadOnlyDictionary<string, int>)g.ToDictionary(r => r.Item2, r => r.Item3, StringComparer.Ordinal), StringComparer.Ordinal);

    public async ValueTask<int> MarkHandlerReplayAsync(string handler, Guid? eventId, DateTimeOffset now, CancellationToken ct) =>
        await ExecuteAsync("""
            UPDATE handler_failures SET state = 'replay', next_attempt_at = $3
            WHERE handler = $1 AND state = 'parked' AND ($2::uuid IS NULL OR event_id = $2)
            """, ct, Sql.Text(handler), Sql.Uuid(eventId), Sql.Time(now)).ConfigureAwait(false);

    public async ValueTask<int> DeleteRetryingHandlerFailuresAsync(string handler, EventCursor cursor, CancellationToken ct) =>
        await ExecuteAsync("DELETE FROM handler_failures WHERE handler = $1 AND state = 'retrying' AND (tx_id, position) <= ($2::xid8, $3::bigint)",
            ct, Sql.Text(handler), Sql.Xid8(cursor.TxId), Sql.Long(cursor.Position)).ConfigureAwait(false);

    public async ValueTask<int> DeleteHandlerFailuresAsync(string handler, CancellationToken ct) =>
        await ExecuteAsync("DELETE FROM handler_failures WHERE handler = $1", ct, Sql.Text(handler)).ConfigureAwait(false);
}
