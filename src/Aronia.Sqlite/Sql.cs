using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Aronia.Json;
using Aronia.Operations;
using Aronia.Problems;

namespace Aronia.Sqlite;

/// <summary>
/// Parameter and column helpers. Parameters are positional (<c>$1</c> is the first): <see cref="SqliteDb"/> names them.
/// Ids are lowercase text, times UTC text of one width, JSON and arrays JSON text (the first migration says why).
/// </summary>
internal static class Sql
{
    private const string TimeFormat = "yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'";

    private static readonly string[] ParameterNames = CreateParameterNames();

    private static string[] CreateParameterNames()
    {
        var names = new string[64];
        for (var i = 0; i < names.Length; i++)
        {
            names[i] = "$" + (i + 1).ToString(CultureInfo.InvariantCulture);
        }
        return names;
    }

    public static string ParameterName(int number) =>
        number >= 1 && number <= ParameterNames.Length ? ParameterNames[number - 1] : "$" + number.ToString(CultureInfo.InvariantCulture);

    private static SqliteParameter Of(object? value) => new() { Value = value ?? DBNull.Value };

    public static string Id(Guid value) => value.ToString("D", CultureInfo.InvariantCulture);

    public static string TimeText(DateTimeOffset value) => value.UtcDateTime.ToString(TimeFormat, CultureInfo.InvariantCulture);

    public static DateTimeOffset ReadTime(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

    public static SqliteParameter Uuid(Guid? value) => Of(value is { } v ? Id(v) : null);

    public static SqliteParameter Text(string? value) => Of(value);

    public static SqliteParameter Int(int? value) => Of(value);

    public static SqliteParameter Long(long value) => Of(value);

    public static SqliteParameter Double(double? value) => Of(value);

    public static SqliteParameter Bool(bool value) => Of(value ? 1L : 0L);

    public static SqliteParameter Bytes(byte[]? value) => Of(value);

    public static SqliteParameter Time(DateTimeOffset? value) => Of(value is { } v ? TimeText(v) : null);

    /// <summary>
    /// JSON with its keys in the order Postgres's <c>jsonb</c> keeps them (shorter first, then by their bytes): readers see
    /// one order on both, and equal content has one text, so one ETag.
    /// </summary>
    public static SqliteParameter Jsonb(string json) => Of(Ordered(StoredJson.Parse(json)));

    public static SqliteParameter Jsonb(JsonNode node) => Of(Ordered(node));

    public static SqliteParameter NullableJsonb(JsonNode? node) => Of(node is null ? null : Ordered(node));

    private static string Ordered(JsonNode? node)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            Write(writer, node);
        }
        return System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void Write(Utf8JsonWriter writer, JsonNode? node)
    {
        switch (node)
        {
            case JsonObject o:
                writer.WriteStartObject();
                foreach (var (key, value) in o.OrderBy(p => System.Text.Encoding.UTF8.GetByteCount(p.Key)).ThenBy(p => p.Key, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(key);
                    Write(writer, value);
                }
                writer.WriteEndObject();
                break;
            case JsonArray a:
                writer.WriteStartArray();
                foreach (var item in a)
                {
                    Write(writer, item);
                }
                writer.WriteEndArray();
                break;
            case null:
                writer.WriteNullValue();
                break;
            default:
                node.WriteTo(writer);
                break;
        }
    }

    public static SqliteParameter Actor(ActorRef actor) => Of(JsonSerializer.Serialize(actor, AroniaJson.Context.ActorRef));

    public static SqliteParameter NullableFullActor(Actor? actor) => Of(actor is null ? null : JsonSerializer.Serialize(actor, AroniaJson.Context.Actor));

    public static SqliteParameter TextArray(IEnumerable<string?> values)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            foreach (var value in values)
            {
                if (value is null)
                {
                    writer.WriteNullValue();
                }
                else
                {
                    writer.WriteStringValue(value);
                }
            }
            writer.WriteEndArray();
        }
        return Of(Encoding.UTF8.GetString(buffer.WrittenSpan));
    }

    /// <summary>Rows of texts, as an array of arrays.</summary>
    public static SqliteParameter TextRows(IEnumerable<string?[]> rows) =>
        Of(new JsonArray([.. rows.Select(row => (JsonNode?)new JsonArray([.. row.Select(v => (JsonNode?)v)]))]).ToJsonString());

    public static SqliteParameter NullableTextArray(IEnumerable<string?> values) => TextArray(values);

    public static SqliteParameter NullTextArray() => Of(null);

    public static SqliteParameter NullableLong(long? value) => Of(value);

    public static SqliteParameter LongArray(IEnumerable<long> values) => Of(new JsonArray([.. values.Select(v => (JsonNode?)v)]).ToJsonString());

    public static SqliteParameter UuidArray(IEnumerable<Guid> values)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            foreach (var value in values)
            {
                writer.WriteStringValue(value);
            }
            writer.WriteEndArray();
        }
        return Of(Encoding.UTF8.GetString(buffer.WrittenSpan));
    }

    public static Guid? GetUuid(this SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetGuid(ordinal);

    public static string? GetText(this SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    public static DateTimeOffset GetTime(this SqliteDataReader reader, int ordinal) => ReadTime(reader.GetString(ordinal));

    public static DateTimeOffset? GetTimeOrNull(this SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetTime(ordinal);

    public static JsonObject GetObject(this SqliteDataReader reader, int ordinal) => StoredJson.Parse(reader.GetFieldValue<byte[]>(ordinal).AsSpan())!.AsObject();

    public static JsonArray GetArray(this SqliteDataReader reader, int ordinal) => StoredJson.Parse(reader.GetFieldValue<byte[]>(ordinal).AsSpan())!.AsArray();

    public static string[] GetTexts(this SqliteDataReader reader, int ordinal) => [.. reader.GetArray(ordinal).Select(v => (string)v!)];

    public static Guid[] GetGuids(this SqliteDataReader reader, int ordinal) => [.. reader.GetTexts(ordinal).Select(Guid.Parse)];

    public static byte[] GetBytes(this SqliteDataReader reader, int ordinal) => reader.GetFieldValue<byte[]>(ordinal);

    public static ActorRef GetActor(this SqliteDataReader reader, int ordinal) =>
        JsonSerializer.Deserialize(reader.GetFieldValue<byte[]>(ordinal).AsSpan(), AroniaJson.Context.ActorRef)!;

    public static Actor GetFullActor(this SqliteDataReader reader, int ordinal) =>
        JsonSerializer.Deserialize(reader.GetFieldValue<byte[]>(ordinal).AsSpan(), AroniaJson.Context.Actor)!;
}

/// <summary>A store of one session. Reads run where the session stands; writes make it the writer first.</summary>
internal abstract class SqliteStoreBase(SqliteSession session)
{
    protected SqliteSession Session => session;

    protected ValueTask<List<T>> ListAsync<T>(string sql, Func<SqliteDataReader, T> map, CancellationToken ct, params SqliteParameter[] parameters)
    {
        ct.ThrowIfCancellationRequested();
        return ValueTask.FromResult(session.Read(db => db.List(sql, map, parameters), ct));
    }

    protected async ValueTask<T?> SingleAsync<T>(string sql, Func<SqliteDataReader, T> map, CancellationToken ct, params SqliteParameter[] parameters)
        where T : class => (await ListAsync(sql, map, ct, parameters).ConfigureAwait(false)).FirstOrDefault();

    protected async ValueTask<int> ExecuteAsync(string sql, CancellationToken ct, params SqliteParameter[] parameters)
    {
        await session.BecomeWriterAsync(ct).ConfigureAwait(false);
        var changed = session.Write(db => db.Execute(sql, parameters));
        session.Wrote |= changed > 0;
        return changed;
    }

    /// <summary>A write that is left out while someone else writes, so that a read that comes with it never waits: what it notes is noted the next time.</summary>
    protected async ValueTask ExecuteIfFreeAsync(string sql, CancellationToken ct, params SqliteParameter[] parameters)
    {
        if (await session.TryBecomeWriterAsync(ct).ConfigureAwait(false))
        {
            await ExecuteAsync(sql, ct, parameters).ConfigureAwait(false);
        }
    }

    protected async ValueTask WriteAsync(string sql, CancellationToken ct, params SqliteParameter[] parameters) =>
        await ExecuteAsync(sql, ct, parameters).ConfigureAwait(false);

    /// <summary>A write that answers rows (<c>RETURNING</c>).</summary>
    protected async ValueTask<List<T>> WriteListAsync<T>(string sql, Func<SqliteDataReader, T> map, CancellationToken ct, params SqliteParameter[] parameters)
    {
        await session.BecomeWriterAsync(ct).ConfigureAwait(false);
        var rows = session.Write(db => db.List(sql, map, parameters));
        session.Wrote |= rows.Count > 0;
        return rows;
    }
}

/// <summary>Turns a unique violation into the typed conflict it means, as the Postgres provider does.</summary>
internal static class UniqueViolations
{
    public static bool Is(SqliteException ex) => ex.SqliteExtendedErrorCode is 1555 or 2067;

    public static ProblemException ToProblem(SqliteException ex)
    {
        // SQLite names the columns ("UNIQUE constraint failed: entries.id") or, over expressions, the index.
        var what = ex.Message;
        return what.Contains("entries.id", StringComparison.Ordinal) || what.Contains("parts.entry_id", StringComparison.Ordinal)
            ? Fail.Conflict(ConflictReason.EntryExists, "An entry with this id already exists.",
                "Leave out 'id' to have one generated, or update the existing entry.")
            : what.Contains("entries.type", StringComparison.Ordinal)
                ? Fail.Conflict(ConflictReason.SingletonExists, "Another request created this singleton at the same time.",
                    "Find it with entries.singleton and update it.")
                : ConcurrentChange(what);
    }

    public static ProblemException RouteTaken() => Fail.Conflict(ConflictReason.RouteTaken,
        "Another entry took this path at the same time.", "Read the entry's route again; change the slug or move the page.");

    public static ProblemException ConcurrentChange(string what) => Fail.Conflict(ConflictReason.ConcurrentChange,
        $"A concurrent operation changed the same data ({what}).", "Read the current state and try again.");
}
