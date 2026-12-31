using System.Text.Json;
using Microsoft.Data.Sqlite;
using Aronia.Events;
using Aronia.Json;

namespace Aronia.Sqlite;

/// <summary>
/// The event log for consumers. With one writer at a time, events get their positions in the order their transactions
/// commit, so a reader that has seen a position has seen everything before it: no horizon is needed, and every event's
/// transaction id is 0. A claimed batch holds its claim in the process and no transaction; acknowledging it writes.
/// </summary>
internal sealed class SqliteEventLog(SqliteConnections connections) : IEventLog
{
    internal const string Columns = "position, tx_id, id, type, retention, entry_id, changeset_id, actor, payload, cache_tags, at";

    private async ValueTask<List<T>> ListAsync<T>(string sql, Func<SqliteDataReader, T> map, CancellationToken ct, params SqliteParameter[] parameters)
    {
        var db = await connections.RentAsync(ct).ConfigureAwait(false);
        try
        {
            return db.List(sql, map, parameters);
        }
        finally
        {
            connections.Return(db);
        }
    }

    private async ValueTask WriteAsync(string sql, CancellationToken ct, params SqliteParameter[] parameters)
    {
        await connections.Writer.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var db = await connections.RentAsync(ct).ConfigureAwait(false);
            try
            {
                db.Execute(sql, parameters);
            }
            finally
            {
                connections.Return(db);
            }
        }
        finally
        {
            connections.EndWrite();
        }
    }

    // The end of the log now (committed events only). Shared with EnsureConsumerAsync, which starts a consumer here.
    internal const string EndPosition = "SELECT coalesce(max(position), 0) FROM events";

    public async ValueTask<EventCursor> GetEndAsync(CancellationToken ct)
    {
        var rows = await ListAsync(EndPosition, r => r.GetInt64(0), ct).ConfigureAwait(false);
        return new EventCursor(0, rows.Count > 0 ? rows[0] : 0);
    }

    public async ValueTask<IReadOnlyList<LoggedEvent>> ReadAsync(EventCursor after, int limit, CancellationToken ct) =>
        await ListAsync($"SELECT {Columns} FROM events WHERE position > $1 ORDER BY position LIMIT $2", Map, ct,
            Sql.Long(after.Position), Sql.Int(Math.Clamp(limit, 1, 10_000))).ConfigureAwait(false);

    /// <summary>One transaction writes at a time, so events commit in the order of their positions: every one is settled.</summary>
    public async ValueTask<IReadOnlyList<EventTags>> ReadTagsAsync(EventCursor after, int limit, CancellationToken ct) =>
        await ListAsync("SELECT position, tx_id, cache_tags FROM events WHERE position > $1 ORDER BY position LIMIT $2",
            r => new EventTags(new EventCursor((ulong)r.GetInt64(1), r.GetInt64(0)), true, r.GetTexts(2)), ct,
            Sql.Long(after.Position), Sql.Int(Math.Clamp(limit, 1, 10_000))).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<EventHint>> ReadHintsAsync(EventCursor after, int limit, CancellationToken ct) =>
        await ListAsync("""
            SELECT position, tx_id, id, type, entry_id, changeset_id, json_extract(payload, '$.locale'), json_extract(payload, '$.fields'), actor, at
            FROM events WHERE position > $1 ORDER BY position LIMIT $2
            """, r => new EventHint(
                new EventCursor((ulong)r.GetInt64(1), r.GetInt64(0)),
                true,
                r.GetGuid(2),
                r.GetString(3),
                r.GetUuid(4),
                r.GetUuid(5),
                r.IsDBNull(6) ? null : r.GetString(6),
                r.IsDBNull(7) ? [] : EventHint.FieldsOf(r.GetString(7)),
                r.GetActor(8),
                r.GetTime(9)), ct, Sql.Long(after.Position), Sql.Int(Math.Clamp(limit, 1, 10_000))).ConfigureAwait(false);

    /// <summary>This log has no transaction ids, so it gives out cursors without one; Postgres' always have it.</summary>
    public ValueTask<bool> KnowsAsync(EventCursor cursor, CancellationToken ct) => ValueTask.FromResult(Knows(cursor));

    internal static bool Knows(EventCursor cursor) => cursor.TxId == 0;

    public async ValueTask<EventCursor?> GetCursorAsync(string consumer, CancellationToken ct)
    {
        var rows = await ListAsync("SELECT position FROM consumers WHERE name = $1", r => new EventCursor(0, r.GetInt64(0)), ct, Sql.Text(consumer)).ConfigureAwait(false);
        return rows.Count > 0 ? rows[0] : null;
    }

    public async ValueTask<IEventBatch?> ClaimAsync(string consumer, int limit, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(consumer);
        var claim = "consumer:" + consumer;
        if (!connections.TryClaim(claim))
        {
            return null;
        }
        try
        {
            var from = await GetCursorAsync(consumer, ct).ConfigureAwait(false);
            if (from is null)
            {
                await WriteAsync("INSERT INTO consumers (name, updated_at) VALUES ($1, $2) ON CONFLICT (name) DO NOTHING", ct,
                    Sql.Text(consumer), Sql.Time(DateTimeOffset.UtcNow)).ConfigureAwait(false);
            }
            var cursor = from ?? EventCursor.Start;
            return new Batch(this, connections, claim, consumer, cursor, await ReadAsync(cursor, limit, ct).ConfigureAwait(false));
        }
        catch
        {
            connections.Release(claim);
            throw;
        }
    }

    /// <summary>An event row read with <see cref="Columns"/>.</summary>
    internal static LoggedEvent Map(SqliteDataReader reader) => new(reader.GetInt64(0), (ulong)reader.GetInt64(1), new EventRecord(
        reader.GetGuid(2),
        reader.GetString(3),
        reader.GetString(4) == "audit" ? EventRetention.Audit : EventRetention.Draft,
        reader.GetUuid(5),
        reader.GetUuid(6),
        JsonSerializer.Deserialize(reader.GetString(7), AroniaJson.Context.ActorRef)!,
        reader.GetObject(8),
        reader.GetTexts(9),
        reader.GetTime(10)));

    private sealed class Batch(SqliteEventLog log, SqliteConnections connections, string claim, string consumer, EventCursor from, IReadOnlyList<LoggedEvent> events) : IEventBatch
    {
        private bool _done;

        public string Consumer => consumer;

        public EventCursor From => from;

        public IReadOnlyList<LoggedEvent> Events => events;

        public async ValueTask AcknowledgeAsync(EventCursor processed, CancellationToken ct)
        {
            ObjectDisposedException.ThrowIf(_done, this);
            await log.WriteAsync("UPDATE consumers SET position = $2, updated_at = $3 WHERE name = $1 AND position < $2", ct,
                Sql.Text(consumer), Sql.Long(processed.Position), Sql.Time(DateTimeOffset.UtcNow)).ConfigureAwait(false);
            End();
        }

        public ValueTask DisposeAsync()
        {
            End();
            return ValueTask.CompletedTask;
        }

        private void End()
        {
            if (!_done)
            {
                _done = true;
                connections.Release(claim);
            }
        }
    }
}
