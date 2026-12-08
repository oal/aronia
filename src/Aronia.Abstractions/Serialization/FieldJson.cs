using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Aronia.Serialization;

/// <summary>
/// Conversions between field values and their wire JSON, used by generated serializers. Not meant to be called
/// from model code.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class FieldJson
{
    public static JsonNode? FromString(string? value) => value is null ? null : JsonValue.Create(value);

    public static JsonNode FromInt32(int value) => JsonValue.Create(value);

    public static JsonNode FromInt64(long value) => JsonValue.Create(value);

    public static JsonNode FromDouble(double value) => JsonValue.Create(value);

    public static JsonNode FromBoolean(bool value) => JsonValue.Create(value);

    public static JsonNode? FromInt32(int? value) => value is { } v ? JsonValue.Create(v) : null;

    public static JsonNode? FromInt64(long? value) => value is { } v ? JsonValue.Create(v) : null;

    public static JsonNode? FromDouble(double? value) => value is { } v ? JsonValue.Create(v) : null;

    public static JsonNode? FromBoolean(bool? value) => value is { } v ? JsonValue.Create(v) : null;

    public static JsonNode FromDate(DateOnly value) => JsonValue.Create(value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

    public static JsonNode? FromDate(DateOnly? value) => value is { } v ? FromDate(v) : null;

    public static JsonNode FromTime(TimeOnly value) => JsonValue.Create(FormatTime(value));

    public static JsonNode? FromTime(TimeOnly? value) => value is { } v ? FromTime(v) : null;

    public static JsonNode FromInstant(DateTimeOffset value) => JsonValue.Create(FormatInstant(value));

    public static JsonNode? FromInstant(DateTimeOffset? value) => value is { } v ? FromInstant(v) : null;

    public static JsonNode? FromRichText(RichText? value) => value?.ToJson();

    public static JsonNode FromDecimal(decimal value) => JsonValue.Create(FormatDecimal(value));

    public static JsonNode? FromDecimal(decimal? value) => value is { } v ? FromDecimal(v) : null;

    public static decimal? ToDecimal(JsonObject fields, string key) => Get(fields, key) is { } node ? ItemDecimal(node) : null;

    /// <summary>A decimal the way the wire carries it: a string in invariant culture, without an exponent or trailing zeros.</summary>
    public static string FormatDecimal(decimal value) => value.ToString("0.############################", CultureInfo.InvariantCulture);

    public static JsonNode FromSlug(Slug value) => JsonValue.Create(value.Value ?? "");

    public static JsonNode? FromSlug(Slug? value) => value is { } v ? FromSlug(v) : null;

    public static Slug? ToSlug(JsonObject fields, string key) => Get(fields, key) is { } node ? (Slug?)new Slug(node.GetValue<string>()) : null;

    public static JsonNode FromGeo(GeoPoint value) => new JsonObject { ["lat"] = value.Lat, ["lng"] = value.Lng };

    public static JsonNode? FromGeo(GeoPoint? value) => value is { } v ? FromGeo(v) : null;

    public static GeoPoint? ToGeo(JsonObject fields, string key) => Get(fields, key) is { } node ? ItemGeo(node) : null;

    public static JsonNode? FromBlob(AssetBlob? value) => value is null ? null : new JsonObject
    {
        ["sha256"] = value.Sha256,
        ["name"] = value.Name,
        ["focalPoint"] = value.FocalPoint is { } p ? new JsonObject { ["x"] = p.X, ["y"] = p.Y } : null,
    };

    public static AssetBlob? ToBlob(JsonObject fields, string key) => Get(fields, key) is JsonObject file && file["sha256"] is JsonValue sha
        ? new AssetBlob(sha.GetValue<string>())
        {
            Name = file["name"]?.GetValue<string>(),
            FocalPoint = file["focalPoint"] is JsonObject p ? new FocalPoint(p["x"]?.GetValue<double>() ?? 0.5, p["y"]?.GetValue<double>() ?? 0.5) : null,
            MediaType = file["mediaType"]?.GetValue<string>(),
            Size = file["size"]?.GetValue<long>(),
            Width = file["width"]?.GetValue<int>(),
            Height = file["height"]?.GetValue<int>(),
            Duration = file["duration"]?.GetValue<double>(),
        }
        : null;

    public static JsonNode? FromJson(JsonElement value) =>
        value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? null : JsonNode.Parse(value.GetRawText());

    public static JsonNode? FromJson(JsonElement? value) => value is { } v ? FromJson(v) : null;

    public static JsonElement? ToJson(JsonObject fields, string key)
    {
        if (Get(fields, key) is not { } node)
        {
            return null;
        }
        using var document = JsonDocument.Parse(node.ToJsonString());
        return document.RootElement.Clone();
    }

    public static JsonNode FromEnum<T>(T value, Func<T, string> toKey) where T : struct, Enum => JsonValue.Create(toKey(value));

    public static JsonNode? FromEnum<T>(T? value, Func<T, string> toKey) where T : struct, Enum => value is { } v ? FromEnum(v, toKey) : null;

    public static T? ToEnum<T>(JsonObject fields, string key, Func<string, T> fromKey) where T : struct, Enum =>
        Get(fields, key) is { } node ? fromKey(node.GetValue<string>()) : null;

    public static JsonNode FromList<T>(IReadOnlyList<T>? values, Func<T, JsonNode?> write) => new JsonArray([.. (values ?? []).Select(write)]);

    public static IReadOnlyList<T> ToList<T>(JsonObject fields, string key, Func<JsonNode, T> read) =>
        Get(fields, key) is JsonArray items ? [.. items.Select(i => read(i ?? throw Missing(key)))] : [];

    public static string ItemString(JsonNode node) => node.GetValue<string>();

    public static int ItemInt32(JsonNode node) => node.GetValue<int>();

    public static long ItemInt64(JsonNode node) => node.GetValue<long>();

    public static double ItemDouble(JsonNode node) => node.GetValue<double>();

    public static bool ItemBoolean(JsonNode node) => node.GetValue<bool>();

    public static decimal ItemDecimal(JsonNode node) => node.GetValueKind() == JsonValueKind.Number
        ? decimal.Parse(node.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture)
        : decimal.Parse(node.GetValue<string>(), NumberStyles.Float, CultureInfo.InvariantCulture);

    public static DateOnly ItemDate(JsonNode node) => DateOnly.ParseExact(node.GetValue<string>(), "yyyy-MM-dd", CultureInfo.InvariantCulture);

    public static TimeOnly ItemTime(JsonNode node) => TimeOnly.Parse(node.GetValue<string>(), CultureInfo.InvariantCulture);

    public static DateTimeOffset ItemInstant(JsonNode node) =>
        DateTimeOffset.Parse(node.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal);

    public static GeoPoint ItemGeo(JsonNode node) =>
        new(node["lat"]?.GetValue<double>() ?? throw new JsonException("A geo point needs 'lat'."), node["lng"]?.GetValue<double>() ?? throw new JsonException("A geo point needs 'lng'."));

    public static RichText<T>? ToRichText<T>(JsonObject fields, string key) where T : IComponent =>
        Get(fields, key) is JsonObject doc ? RichText<T>.FromJson(doc) : null;

    public static string? ToString(JsonObject fields, string key) => Get(fields, key)?.GetValue<string>();

    public static string ToRequiredString(JsonObject fields, string key) => ToString(fields, key) ?? (t_lenient > 0 ? null! : throw Missing(key));

    public static int? ToInt32(JsonObject fields, string key) => Get(fields, key)?.GetValue<int>();

    public static long? ToInt64(JsonObject fields, string key) => Get(fields, key)?.GetValue<long>();

    public static double? ToDouble(JsonObject fields, string key) => Get(fields, key)?.GetValue<double>();

    public static bool? ToBoolean(JsonObject fields, string key) => Get(fields, key)?.GetValue<bool>();

    public static DateOnly? ToDate(JsonObject fields, string key) =>
        Get(fields, key) is { } node ? DateOnly.ParseExact(node.GetValue<string>(), "yyyy-MM-dd", CultureInfo.InvariantCulture) : null;

    public static TimeOnly? ToTime(JsonObject fields, string key) =>
        Get(fields, key) is { } node ? TimeOnly.Parse(node.GetValue<string>(), CultureInfo.InvariantCulture) : null;

    public static DateTimeOffset? ToInstant(JsonObject fields, string key) =>
        Get(fields, key) is { } node
            ? DateTimeOffset.Parse(node.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal)
            : null;

    public static RichText? ToRichText(JsonObject fields, string key) =>
        Get(fields, key) is JsonObject doc ? RichText.FromJson(doc) : null;

    public static JsonNode? FromRef<T>(Ref<T>? value) where T : IEntry => value is null ? null : IdObject(value.Id);

    public static Ref<T>? ToRef<T>(JsonObject fields, string key) where T : IEntry =>
        ReadId(Get(fields, key), key) is { } id ? new Ref<T>(id) : null;

    public static JsonNode FromRefs<T>(Refs<T> value) where T : IEntry => new JsonArray([.. value.Select(r => (JsonNode)IdObject(r.Id))]);

    public static Refs<T> ToRefs<T>(JsonObject fields, string key) where T : IEntry =>
        Get(fields, key) is JsonArray items
            ? Refs.Create<T>([.. items.Select(i => new Ref<T>(ReadId(i, key) ?? throw Missing(key)))])
            : Refs<T>.Empty;

    public static JsonNode? FromAsset<T>(Asset<T>? value) where T : IAsset => value is null ? null : IdObject(value.Id);

    public static Asset<T>? ToAsset<T>(JsonObject fields, string key) where T : IAsset =>
        ReadId(Get(fields, key), key) is { } id ? new Asset<T>(id) : null;

    public static JsonNode? FromLink(Link? value) => value is null
        ? null
        : value.Kind == LinkKind.Internal
            ? new JsonObject { ["kind"] = "internal", ["ref"] = IdObject(value.EntryId!.Value), ["anchor"] = value.Anchor, ["query"] = value.Query }
            : new JsonObject { ["kind"] = "external", ["href"] = value.Href };

    public static Link? ToLink(JsonObject fields, string key)
    {
        if (Get(fields, key) is not JsonObject link)
        {
            return null;
        }
        return (string?)link["kind"] == "internal"
            ? Link.Internal(ReadId(link["ref"], key) ?? throw Missing(key), (string?)link["anchor"], (string?)link["query"])
            : Link.External((string?)link["href"] ?? throw Missing(key));
    }

    /// <summary>Writes one component: an embedded one as <c>{ key, type, fields }</c>, a shared one as <c>{ key, type, ref }</c>.</summary>
    public static JsonNode? FromComponent<T>(Component<T>? value, Func<T, KeyValuePair<string, JsonObject>> write, Func<Type, string> sharedKey)
        where T : IComponent
    {
        if (value is null)
        {
            return null;
        }
        if (value.SharedEntryId is { } shared)
        {
            return new JsonObject { ["key"] = value.Key, ["type"] = sharedKey(value.SharedType!), ["ref"] = shared.ToString() };
        }
        var (type, fields) = write(value.Value!);
        return new JsonObject { ["key"] = value.Key, ["type"] = type, ["fields"] = fields };
    }

    public static Component<T>? ToComponent<T>(JsonObject fields, string key, Func<string, JsonObject, T> read, Func<string, Type> sharedType)
        where T : IComponent =>
        Get(fields, key) is JsonObject item ? ReadComponent(item, key, read, sharedType) : null;

    public static JsonNode FromComponents<T>(Components<T> value, Func<T, KeyValuePair<string, JsonObject>> write, Func<Type, string> sharedKey)
        where T : IComponent =>
        new JsonArray([.. value.Select(c => FromComponent(c, write, sharedKey))]);

    public static Components<T> ToComponents<T>(JsonObject fields, string key, Func<string, JsonObject, T> read, Func<string, Type> sharedType)
        where T : IComponent =>
        Get(fields, key) is JsonArray items
            ? Components.Create<T>([.. items.Select(i => ReadComponent(i as JsonObject ?? throw Missing(key), key, read, sharedType))])
            : Components<T>.Empty;

    public static JsonNode? FromObject<T>(T? value, Func<T, JsonObject> write) where T : class => value is null ? null : write(value);

    /// <summary>A list of plain objects as items <c>{ "fields" }</c>; the domain core gives each a key when it is saved.</summary>
    public static JsonNode FromObjects<T>(IReadOnlyList<T>? values, Func<T, JsonObject> write) where T : class =>
        new JsonArray([.. (values ?? []).Select(v => (JsonNode)new JsonObject { ["fields"] = write(v) })]);

    /// <summary>A list of plain objects read from its items' fields (their keys stay in storage).</summary>
    public static IReadOnlyList<T> ToObjects<T>(JsonObject fields, string key, Func<JsonObject, T> read) where T : class =>
        Get(fields, key) is JsonArray items ? [.. items.OfType<JsonObject>().Select(i => read(i["fields"] as JsonObject ?? []))] : [];

    public static T? ToObject<T>(JsonObject fields, string key, Func<JsonObject, T> read) where T : class =>
        Get(fields, key) is JsonObject obj ? read(obj) : null;

    public static T Required<T>(T? value, string key) where T : struct => value ?? (t_lenient > 0 ? default : throw Missing(key));

    public static T RequiredReference<T>(T? value, string key) where T : class => value ?? (t_lenient > 0 ? null! : throw Missing(key));

    [ThreadStatic]
    private static int t_lenient;

    /// <summary>
    /// While the returned scope is open, on this thread, a required field without a value reads as null (or the
    /// default of a value type) instead of failing: content migrations read entries published before a field became
    /// required this way, so they can backfill it. Only for synchronous reads (<c>FromFields</c>) inside the scope.
    /// </summary>
    public static IDisposable Lenient()
    {
        t_lenient++;
        return new LenientScope();
    }

    private sealed class LenientScope : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (!_disposed)
            {
                _disposed = true;
                t_lenient--;
            }
        }
    }

    /// <summary>Formats a time of day the way the wire carries it: <c>HH:mm:ss</c>, plus a fraction when present.</summary>
    public static string FormatTime(TimeOnly value) =>
        value.ToString(value.Ticks % TimeSpan.TicksPerSecond == 0 ? "HH':'mm':'ss" : "HH':'mm':'ss'.'FFFFFFF", CultureInfo.InvariantCulture);

    /// <summary>Formats an instant the way the wire carries it: RFC 3339 in UTC with a <c>Z</c>.</summary>
    public static string FormatInstant(DateTimeOffset value) =>
        value.UtcDateTime.ToString(value.Ticks % TimeSpan.TicksPerSecond == 0 ? "yyyy'-'MM'-'dd'T'HH':'mm':'ss'Z'" : "yyyy'-'MM'-'dd'T'HH':'mm':'ss'.'FFFFFFF'Z'", CultureInfo.InvariantCulture);

    private static JsonNode? Get(JsonObject fields, string key) => fields.TryGetPropertyValue(key, out var node) ? node : null;

    private static JsonObject IdObject(Guid id) => new() { ["id"] = id.ToString() };

    /// <summary>Reads a reference's target id: from <c>{ "id": … }</c> (a stub or a stored reference) or a plain id string.</summary>
    private static Guid? ReadId(JsonNode? node, string key) => node switch
    {
        null => null,
        JsonObject obj => obj["id"] is JsonValue id ? Guid.Parse(id.GetValue<string>()) : throw Missing(key),
        JsonValue value => Guid.Parse(value.GetValue<string>()),
        _ => throw Missing(key),
    };

    private static Component<T> ReadComponent<T>(JsonObject item, string key, Func<string, JsonObject, T> read, Func<string, Type> sharedType)
        where T : IComponent
    {
        var type = (string?)item["type"] ?? throw Missing(key);
        var componentKey = (string?)item["key"];
        var shared = item["ref"] ?? item["sys"]?["ref"];
        if (shared is JsonValue sharedId)
        {
            return Component<T>.FromShared(sharedType(type), Guid.Parse(sharedId.GetValue<string>()), componentKey);
        }
        return new Component<T>(read(type, item["fields"] as JsonObject ?? []), componentKey);
    }

    private static JsonException Missing(string key) => new($"The required field '{key}' has no value.");
}
