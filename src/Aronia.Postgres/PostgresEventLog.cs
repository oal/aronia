using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;
using Aronia.Events;
using Aronia.Json;

namespace Aronia.Postgres;

/// <summary>
/// The event log for consumers. Positions are assigned before commit, so they don't follow commit order: an event a
/// long transaction writes can get a lower position than one a shorter transaction committed first. Readers therefore
/// see only events from transactions older than every transaction still in flight
/// (<c>tx_id &lt; pg_snapshot_xmin(pg_current_snapshot())</c>), in (<c>tx_id</c>, <c>position</c>) order. A
/// transaction that is still running has an id at or above that horizon, so its events can only sort after the
/// cursor of anything read so far, and nothing is ever skipped. A claim holds a connection of <paramref name="claims"/>, a
/// pool of its own, while its consumer writes through the operations pool (<see cref="PostgresStorageOptions.ClaimConnections"/>).
/// </summary>
internal sealed class PostgresEventLog(NpgsqlDataSource dataSource, NpgsqlDataSource claims, string schema) : IEventLog
{
    internal const string Columns = "position, tx_id, id, type, retention, entry_id, changeset_id, actor::text, payload::text, cache_tags, at";

    private const string Select = $"""
        SELECT {Columns}
        FROM events
        WHERE tx_id < pg_snapshot_xmin(pg_current_snapshot())
          AND (tx_id, position) > ($1::xid8, $2::bigint)
        ORDER BY tx_id, position
        LIMIT $3
        """;

    // The last event every reader can see now: a transaction still in flight sorts after it, so its events are read once
    // it commits. Shared with EnsureConsumerAsync, which starts a consumer here.
    internal const string EndCursor = """
        SELECT coalesce(l.tx_id, '0') AS tx_id, coalesce(l.position, 0) AS position
        FROM (SELECT 1) one LEFT JOIN LATERAL (
            SELECT tx_id, position FROM events WHERE tx_id < pg_snapshot_xmin(pg_current_snapshot()) ORDER BY tx_id DESC, position DESC LIMIT 1) l ON true
        """;

    public async ValueTask<EventCursor> GetEndAsync(CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = new NpgsqlCommand($"SELECT tx_id, position FROM ({EndCursor}) e", connection);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? new EventCursor(reader.GetFieldValue<ulong>(0), reader.GetInt64(1)) : EventCursor.Start;
    }

    public async ValueTask<IReadOnlyList<LoggedEvent>> ReadAsync(EventCursor after, int limit, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        return await ReadAsync(connection, null, after, limit, ct).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyList<EventTags>> ReadTagsAsync(EventCursor after, int limit, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = new NpgsqlCommand("""
            SELECT tx_id, position, tx_id < pg_snapshot_xmin(pg_current_snapshot()), cache_tags
            FROM events
            WHERE (tx_id, position) > ($1::xid8, $2::bigint)
            ORDER BY tx_id, position
            LIMIT $3
            """, connection);
        command.Parameters.Add(Sql.Xid8(after.TxId));
        command.Parameters.Add(Sql.Long(after.Position));
        command.Parameters.Add(Sql.Int(Math.Clamp(limit, 1, 10_000)));
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var result = new List<EventTags>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            result.Add(new EventTags(new EventCursor(reader.GetFieldValue<ulong>(0), reader.GetInt64(1)), reader.GetBoolean(2), reader.GetFieldValue<string[]>(3)));
        }
        return result;
    }

    public async ValueTask<IReadOnlyList<EventHint>> ReadHintsAsync(EventCursor after, int limit, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = new NpgsqlCommand("""
            SELECT tx_id, position, tx_id < pg_snapshot_xmin(pg_current_snapshot()), id, type, entry_id, changeset_id,
                   payload ->> 'locale', payload ->> 'fields', actor::text, at
            FROM events
            WHERE (tx_id, position) > ($1::xid8, $2::bigint)
            ORDER BY tx_id, position
            LIMIT $3
            """, connection);
        command.Parameters.Add(Sql.Xid8(after.TxId));
        command.Parameters.Add(Sql.Long(after.Position));
        command.Parameters.Add(Sql.Int(Math.Clamp(limit, 1, 10_000)));
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var result = new List<EventHint>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            result.Add(new EventHint(
                new EventCursor(reader.GetFieldValue<ulong>(0), reader.GetInt64(1)),
                reader.GetBoolean(2),
                reader.GetGuid(3),
                reader.GetString(4),
                reader.GetUuid(5),
                reader.GetUuid(6),
                reader.IsDBNull(7) ? null : reader.GetString(7),
                reader.IsDBNull(8) ? [] : EventHint.FieldsOf(reader.GetString(8)),
                JsonSerializer.Deserialize(reader.GetString(9), AroniaJson.Context.ActorRef)!,
                reader.GetTime(10)));
        }
        return result;
    }

    public async ValueTask<bool> KnowsAsync(EventCursor cursor, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(MovedEventLog.Knows, connection);
        command.Parameters.Add(Sql.Xid8(cursor.TxId));
        command.Parameters.Add(Sql.Long(cursor.Position));
        return (bool)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
    }

    public async ValueTask<EventCursor?> GetCursorAsync(string consumer, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = new NpgsqlCommand("SELECT tx_id, position FROM consumers WHERE name = $1", connection);
        command.Parameters.Add(Sql.Text(consumer));
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? new EventCursor(reader.GetFieldValue<ulong>(0), reader.GetInt64(1)) : null;
    }

    public async ValueTask<IEventBatch?> ClaimAsync(string consumer, int limit, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(consumer);
        var connection = await claims.OpenConnectionAsync(ct).ConfigureAwait(false);
        try
        {
            await using (var register = new NpgsqlCommand("INSERT INTO consumers (name, updated_at) VALUES ($1, now()) ON CONFLICT (name) DO NOTHING", connection))
            {
                register.Parameters.Add(Sql.Text(consumer));
                await register.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, ct).ConfigureAwait(false);
            // An advisory lock rather than a row lock: it needs no transaction id, so an open batch doesn't hold back
            // the visibility horizon of every reader until it is acknowledged.
            await using (var claim = new NpgsqlCommand("SELECT pg_try_advisory_xact_lock($1)", connection, transaction))
            {
                claim.Parameters.Add(new NpgsqlParameter { Value = Migrator.LockKey($"aronia:consumer:{schema}:{consumer}") });
                if (!(bool)(await claim.ExecuteScalarAsync(ct).ConfigureAwait(false))!)
                {
                    await transaction.DisposeAsync().ConfigureAwait(false);
                    await connection.DisposeAsync().ConfigureAwait(false);
                    return null;
                }
            }

            EventCursor from;
            await using (var cursor = new NpgsqlCommand("SELECT tx_id, position FROM consumers WHERE name = $1", connection, transaction))
            {
                cursor.Parameters.Add(Sql.Text(consumer));
                await using var reader = await cursor.ExecuteReaderAsync(ct).ConfigureAwait(false);
                await reader.ReadAsync(ct).ConfigureAwait(false);
                from = new EventCursor(reader.GetFieldValue<ulong>(0), reader.GetInt64(1));
            }
            var events = await ReadAsync(connection, transaction, from, limit, ct).ConfigureAwait(false);
            return new Batch(connection, transaction, consumer, from, events);
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async ValueTask<IReadOnlyList<LoggedEvent>> ReadAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, EventCursor after, int limit, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(Select, connection, transaction);
        command.Parameters.Add(Sql.Xid8(after.TxId));
        command.Parameters.Add(Sql.Long(after.Position));
        command.Parameters.Add(Sql.Int(Math.Clamp(limit, 1, 10_000)));
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var result = new List<LoggedEvent>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            result.Add(Map(reader));
        }
        return result;
    }

    /// <summary>An event row read with <see cref="Columns"/>.</summary>
    internal static LoggedEvent Map(NpgsqlDataReader reader)
    {
        var record = new EventRecord(
            reader.GetGuid(2),
            reader.GetString(3),
            reader.GetString(4) == "audit" ? EventRetention.Audit : EventRetention.Draft,
            reader.GetUuid(5),
            reader.GetUuid(6),
            JsonSerializer.Deserialize(reader.GetString(7), AroniaJson.Context.ActorRef)!,
            StoredJson.Parse(reader.GetString(8))!.AsObject(),
            reader.GetFieldValue<string[]>(9),
            reader.GetTime(10));
        return new LoggedEvent(reader.GetInt64(0), reader.GetFieldValue<ulong>(1), record);
    }

    private sealed class Batch(NpgsqlConnection connection, NpgsqlTransaction transaction, string consumer, EventCursor from, IReadOnlyList<LoggedEvent> events) : IEventBatch
    {
        private bool _done;

        public string Consumer => consumer;

        public EventCursor From => from;

        public IReadOnlyList<LoggedEvent> Events => events;

        public async ValueTask AcknowledgeAsync(EventCursor processed, CancellationToken ct)
        {
            ObjectDisposedException.ThrowIf(_done, this);
            // The cursor only moves forward, even if a caller acknowledges an older position.
            await using (var update = new NpgsqlCommand(
                "UPDATE consumers SET tx_id = $2, position = $3, updated_at = now() WHERE name = $1 AND (tx_id, position) < ($2::xid8, $3::bigint)",
                connection, transaction))
            {
                update.Parameters.Add(Sql.Text(consumer));
                update.Parameters.Add(Sql.Xid8(processed.TxId));
                update.Parameters.Add(Sql.Long(processed.Position));
                await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            await transaction.CommitAsync(ct).ConfigureAwait(false);
            _done = true;
        }

        public async ValueTask DisposeAsync()
        {
            _done = true;
            await transaction.DisposeAsync().ConfigureAwait(false);
            await connection.DisposeAsync().ConfigureAwait(false);
        }
    }
}
