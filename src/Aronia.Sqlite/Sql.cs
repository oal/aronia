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
    private static readonly JsonDocumentOptions StoredDocumentOptions = new() { MaxDepth = StoredJson.MaxDepth, AllowDuplicateProperties = false };

    public static SqliteParameter Jsonb(string json)
    {
        using var document = JsonDocument.Parse(json, StoredDocumentOptions);
        return Of(Ordered(document.RootElement, json.Length + 16));
    }

    public static SqliteParameter Jsonb(JsonNode node) => Of(Ordered(node));

    public static SqliteParameter NullableJsonb(JsonNode? node) => Of(node is null ? null : Ordered(node));

    private readonly struct JsonPropertyValue(string name, JsonElement value, int bytes)
    {
        public string Name => name;

        public JsonElement Value => value;

        public int Bytes => bytes;
    }

    private readonly struct NodeProperty(string name, JsonNode? value, int bytes)
    {
        public string Name => name;

        public JsonNode? Value => value;

        public int Bytes => bytes;
    }

    private sealed class JsonPropertyComparer : IComparer<JsonPropertyValue>
    {
        public static readonly JsonPropertyComparer Instance = new();

        public int Compare(JsonPropertyValue x, JsonPropertyValue y) =>
            x.Bytes != y.Bytes ? x.Bytes.CompareTo(y.Bytes) : string.CompareOrdinal(x.Name, y.Name);
    }

    private sealed class NodePropertyComparer : IComparer<NodeProperty>
    {
        public static readonly NodePropertyComparer Instance = new();

        public int Compare(NodeProperty x, NodeProperty y) =>
            x.Bytes != y.Bytes ? x.Bytes.CompareTo(y.Bytes) : string.CompareOrdinal(x.Name, y.Name);
    }

    /// <summary>Sorts an object's properties. Most objects have a few (a rich-text node has three), and the library's sort allocates for each call.</summary>
    private static void Sort<T>(Span<T> properties, IComparer<T> comparer)
    {
        if (properties.Length > 16)
        {
            properties.Sort(comparer);
            return;
        }
        for (var i = 1; i < properties.Length; i++)
        {
            var property = properties[i];
            var at = i;
            for (; at > 0 && comparer.Compare(properties[at - 1], property) > 0; at--)
            {
                properties[at] = properties[at - 1];
            }
            properties[at] = property;
        }
    }

    private static string Ordered(JsonElement element, int capacity)
    {
        using var buffer = new RentedBuffer(capacity);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            Write(writer, element);
        }
        return System.Text.Encoding.UTF8.GetString(buffer.Written);
    }

    private static string Ordered(JsonNode? node)
    {
        using var buffer = new RentedBuffer();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            Write(writer, node);
        }
        return System.Text.Encoding.UTF8.GetString(buffer.Written);
    }

    private static void Write(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                WriteObject(writer, element);
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    Write(writer, item);
                }
                writer.WriteEndArray();
                break;
            default:
                element.WriteTo(writer);
                break;
        }
    }

    private static void WriteObject(Utf8JsonWriter writer, JsonElement element)
    {
        var count = 0;
        foreach (var _ in element.EnumerateObject())
        {
            count++;
        }
        writer.WriteStartObject();
        if (count == 1)
        {
            foreach (var property in element.EnumerateObject())
            {
                writer.WritePropertyName(property.Name);
                Write(writer, property.Value);
            }
        }
        else if (count > 1)
        {
            var properties = System.Buffers.ArrayPool<JsonPropertyValue>.Shared.Rent(count);
            try
            {
                var index = 0;
                foreach (var property in element.EnumerateObject())
                {
                    properties[index++] = new JsonPropertyValue(property.Name, property.Value, Encoding.UTF8.GetByteCount(property.Name));
                }
                Sort(properties.AsSpan(0, count), JsonPropertyComparer.Instance);
                for (var i = 0; i < count; i++)
                {
                    writer.WritePropertyName(properties[i].Name);
                    Write(writer, properties[i].Value);
                }
            }
            finally
            {
                System.Buffers.ArrayPool<JsonPropertyValue>.Shared.Return(properties, clearArray: true);
            }
        }
        writer.WriteEndObject();
    }

    private static void Write(Utf8JsonWriter writer, JsonNode? node)
    {
        switch (node)
        {
            case JsonObject o:
                WriteObject(writer, o);
                break;
            case JsonArray a:
                writer.WriteStartArray();
                // By index, here and below: a foreach over a JsonArray or a JsonObject boxes its enumerator.
                for (var i = 0; i < a.Count; i++)
                {
                    Write(writer, a[i]);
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

    private static void WriteObject(Utf8JsonWriter writer, JsonObject o)
    {
        writer.WriteStartObject();
        if (o.Count == 1)
        {
            var (key, value) = o.GetAt(0);
            writer.WritePropertyName(key);
            Write(writer, value);
        }
        else if (o.Count > 1)
        {
            var properties = System.Buffers.ArrayPool<NodeProperty>.Shared.Rent(o.Count);
            try
            {
                for (var i = 0; i < o.Count; i++)
                {
                    var (key, value) = o.GetAt(i);
                    properties[i] = new NodeProperty(key, value, Encoding.UTF8.GetByteCount(key));
                }
                Sort(properties.AsSpan(0, o.Count), NodePropertyComparer.Instance);
                for (var i = 0; i < o.Count; i++)
                {
                    writer.WritePropertyName(properties[i].Name);
                    Write(writer, properties[i].Value);
                }
            }
            finally
            {
                System.Buffers.ArrayPool<NodeProperty>.Shared.Return(properties, clearArray: true);
            }
        }
        writer.WriteEndObject();
    }

    public static SqliteParameter Actor(ActorRef actor) => Of(JsonSerializer.Serialize(actor, AroniaJson.Context.ActorRef));

    public static SqliteParameter NullableFullActor(Actor? actor) => Of(actor is null ? null : JsonSerializer.Serialize(actor, AroniaJson.Context.Actor));

    public static SqliteParameter TextArray(IEnumerable<string?> values)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>(values is ICollection<string?> collection ? 2 + collection.Count * 8 : 32);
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
    public static SqliteParameter TextRows(IEnumerable<string?[]> rows)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>(32);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            foreach (var row in rows)
            {
                writer.WriteStartArray();
                foreach (var value in row)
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
            writer.WriteEndArray();
        }
        return Of(Encoding.UTF8.GetString(buffer.WrittenSpan));
    }

    public static SqliteParameter NullableTextArray(IEnumerable<string?> values) => TextArray(values);

    public static SqliteParameter NullTextArray() => Of(null);

    public static SqliteParameter NullableLong(long? value) => Of(value);

    public static SqliteParameter LongArray(IEnumerable<long> values) => Of(new JsonArray([.. values.Select(v => (JsonNode?)v)]).ToJsonString());

    public static SqliteParameter UuidArray(IEnumerable<Guid> values)
    {
        var all = values as IReadOnlyCollection<Guid> ?? [.. values];
        if (all.Count == 0)
        {
            return Of("[]");
        }
        // ["id","id"]: each id with its quotes and the bracket or comma before it, then the last bracket.
        return Of(string.Create((all.Count * 39) + 1, all, static (text, ids) =>
        {
            var at = 0;
            foreach (var id in ids)
            {
                text[at] = at == 0 ? '[' : ',';
                text[at + 1] = '"';
                id.TryFormat(text[(at + 2)..], out _);
                text[at + 38] = '"';
                at += 39;
            }
            text[at] = ']';
        }));
    }

    public static Guid? GetUuid(this SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetGuid(ordinal);

    public static string? GetText(this SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    public static DateTimeOffset GetTime(this SqliteDataReader reader, int ordinal) => ReadTime(reader.GetString(ordinal));

    public static DateTimeOffset? GetTimeOrNull(this SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetTime(ordinal);

    public static JsonObject GetObject(this SqliteDataReader reader, int ordinal) => StoredJson.Parse(reader.GetUtf8(ordinal))!.AsObject();

    public static JsonArray GetArray(this SqliteDataReader reader, int ordinal) => StoredJson.Parse(reader.GetUtf8(ordinal))!.AsArray();

    public static string[] GetTexts(this SqliteDataReader reader, int ordinal) => [.. reader.GetArray(ordinal).Select(v => (string)v!)];

    public static Guid[] GetGuids(this SqliteDataReader reader, int ordinal) => [.. reader.GetTexts(ordinal).Select(Guid.Parse)];

    /// <summary>
    /// A column's UTF-8 bytes as SQLite has them, without copying. The span is valid only until the reader moves to the next
    /// row, and the same column must not also be read as a string.
    /// </summary>
    public static ReadOnlySpan<byte> GetUtf8(this SqliteDataReader reader, int ordinal) => SQLitePCL.raw.sqlite3_column_blob(reader.Handle!, ordinal);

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
