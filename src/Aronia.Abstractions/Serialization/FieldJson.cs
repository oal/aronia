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
            CreatedAt = file["createdAt"] is { } createdAt ? ItemInstant(createdAt) : null,
        }
        : null;

    /// <summary>
    /// The writer's own maximum depth, as <c>StoredJson</c> in the core: a stored raw JSON field reads back as deep as it
    /// was written (docs/spec/05-storage.md).
    /// </summary>
    private static readonly JsonDocumentOptions StoredOptions = new() { MaxDepth = 1000 };

    public static JsonNode? FromJson(JsonElement value) =>
        value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? null : JsonNode.Parse(value.GetRawText(), documentOptions: StoredOptions);

    public static JsonNode? FromJson(JsonElement? value) => value is { } v ? FromJson(v) : null;

    public static JsonElement? ToJson(JsonObject fields, string key)
    {
        if (Get(fields, key) is not { } node)
        {
            return null;
        }
        using var document = JsonDocument.Parse(node.ToJsonString(), StoredOptions);
        return document.RootElement.Clone();
    }

    public static JsonNode FromEnum<T>(T value, Func<T, string> toKey) where T : struct, Enum => JsonValue.Create(toKey(value));

    public static JsonNode? FromEnum<T>(T? value, Func<T, string> toKey) where T : struct, Enum => value is { } v ? FromEnum(v, toKey) : null;

    public static T? ToEnum<T>(JsonObject fields, string key, Func<string, T> fromKey) where T : struct, Enum
    {
        // A member removed from the enum is no value in a read (the field's default, or the value 0 of a required one), so a
        // page outlives it, and where values are computed; everywhere else it is an error.
        if (Get(fields, key) is not { } node || (node.GetValue<string>() is var member && t_level?.HasMember(key, member) == false))
        {
            return null;
        }
        try
        {
            return fromKey(member);
        }
        catch (JsonException) when (t_removedMembers > 0)
        {
            return null;
        }
    }

    public static JsonNode FromList<T>(IReadOnlyList<T>? values, Func<T, JsonNode?> write) => new JsonArray([.. (values ?? []).Select(write)]);

    public static IReadOnlyList<T> ToList<T>(JsonObject fields, string key, Func<JsonNode, T> read) =>
        Get(fields, key) is not JsonArray items ? []
        : t_level is { } level ? [.. items.OfType<JsonNode>().Where(i => i is not JsonValue v || !v.TryGetValue<string>(out var member) || level.HasMember(key, member)).Select(read)]
        : t_defaultRemovedInLists > 0
            ? [.. items.Select(i => i ?? throw Missing(key)).Select(i => IsRemovedMember(i, read) ? default! : read(i))]
            : [.. items.Select(i => i ?? throw Missing(key)).Where(i => t_removedMembers == 0 || !IsRemovedMember(i, read)).Select(read)];

    /// <summary>Whether a list's item is a member its enum no longer has: the only text a generated reader refuses as JSON.</summary>
    private static bool IsRemovedMember<T>(JsonNode item, Func<JsonNode, T> read)
    {
        try
        {
            _ = item is JsonValue ? read(item) : default;
            return false;
        }
        catch (JsonException)
        {
            return true;
        }
    }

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
        Get(fields, key) is JsonObject doc ? t_level is { } level ? RichText<T>.AsRead(doc, level, key) : RichText<T>.FromJson(doc) : null;

    public static string? ToString(JsonObject fields, string key) => Get(fields, key)?.GetValue<string>();

    public static string ToRequiredString(JsonObject fields, string key) => ToString(fields, key) ?? (t_level is not null ? "" : t_lenient > 0 ? null! : throw Missing(key));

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
        Get(fields, key) is JsonObject doc ? t_level is { } level ? RichText.AsRead(doc, level, key) : RichText.FromJson(doc) : null;

    public static JsonNode? FromRef<T>(Ref<T>? value) where T : IEntry => value is null ? null : IdObject(value.Id);

    public static Ref<T>? ToRef<T>(JsonObject fields, string key) where T : IEntry =>
        ReadRef<T>(Get(fields, key), key);

    public static JsonNode FromRefs<T>(Refs<T> value) where T : IEntry => new JsonArray([.. value.Select(r => (JsonNode)IdObject(r.Id))]);

    public static Refs<T> ToRefs<T>(JsonObject fields, string key) where T : IEntry =>
        Get(fields, key) is JsonArray items
            ? Refs.Create<T>([.. items.Select(i => ReadRef<T>(i, key) ?? throw Missing(key))])
            : Refs<T>.Empty;

    public static JsonNode? FromAsset<T>(Asset<T>? value) where T : IAsset => value is null ? null : IdObject(value.Id);

    public static Asset<T>? ToAsset<T>(JsonObject fields, string key) where T : IAsset =>
        Get(fields, key) is var node && ReadId(node, key) is { } id ? new Asset<T>(id, t_level is null ? null : ReadFile(node)) : null;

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
        var result = (string?)link["kind"] == "internal"
            ? Link.Internal(ReadId(link["ref"], key) ?? throw Missing(key), (string?)link["anchor"], (string?)link["query"])
            : Link.External((string?)link["href"] ?? throw Missing(key));
        return t_level is null ? result : result.AsRead((string?)link["url"], (string?)(link["ref"] as JsonObject)?["sys"]?["title"], (string?)link["locale"]);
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
        Get(fields, key) is JsonObject item && Allowed(item, key) ? ReadComponent(item, key, read, sharedType) : null;

    public static JsonNode FromComponents<T>(Components<T> value, Func<T, KeyValuePair<string, JsonObject>> write, Func<Type, string> sharedKey)
        where T : IComponent =>
        new JsonArray([.. value.Select(c => FromComponent(c, write, sharedKey))]);

    public static Components<T> ToComponents<T>(JsonObject fields, string key, Func<string, JsonObject, T> read, Func<string, Type> sharedType)
        where T : IComponent =>
        Get(fields, key) is JsonArray items
            ? Components.Create<T>([.. items.Select(i => i as JsonObject ?? throw Missing(key)).Where(i => Allowed(i, key)).Select(i => ReadComponent(i, key, read, sharedType))])
            : Components<T>.Empty;

    public static JsonNode? FromObject<T>(T? value, Func<T, JsonObject> write) where T : class => value is null ? null : write(value);

    /// <summary>A list of plain objects as items <c>{ "fields" }</c>; the domain core gives each a key when it is saved.</summary>
    public static JsonNode FromObjects<T>(IReadOnlyList<T>? values, Func<T, JsonObject> write) where T : class =>
        new JsonArray([.. (values ?? []).Select(v => (JsonNode)new JsonObject { ["fields"] = write(v) })]);

    /// <summary>A list of plain objects read from its items' fields (their keys stay in storage).</summary>
    public static IReadOnlyList<T> ToObjects<T>(JsonObject fields, string key, Func<JsonObject, T> read) where T : class =>
        Get(fields, key) is JsonArray items ? [.. items.OfType<JsonObject>().Select(i => Inside(key, null, i["fields"] as JsonObject ?? [], read))] : [];

    public static T? ToObject<T>(JsonObject fields, string key, Func<JsonObject, T> read) where T : class =>
        Get(fields, key) is JsonObject obj ? Inside(key, null, obj, read) : null;

    /// <summary>A required plain object: in a read that has none (a draft being written), one with every field empty.</summary>
    public static T ToRequiredObject<T>(JsonObject fields, string key, Func<JsonObject, T> read) where T : class =>
        ToObject(fields, key, read) ?? (t_level is not null ? Inside(key, null, [], read) : t_lenient > 0 ? null! : throw Missing(key));

    public static T Required<T>(T? value, string key) where T : struct => value ?? (IsLenient ? default : throw Missing(key));

    /// <summary>
    /// A required reference. In a read of the query engine one without a value (its target isn't live, or is hidden from
    /// the reader; or a draft hasn't set it yet) is a reference to nothing, so a template can ask it for its title.
    /// </summary>
    public static Ref<T> RequiredReference<T>(Ref<T>? value, string key) where T : IEntry =>
        value ?? (t_level is { } level
            ? new Ref<T>(Guid.Empty, null, null, null, default, level.Includes(key) ? null : () => level.NotIncluded(key))
            : t_lenient > 0 ? null! : throw Missing(key));

    /// <summary>A required asset, read like a required reference.</summary>
    public static Asset<T> RequiredReference<T>(Asset<T>? value, string key) where T : IAsset =>
        value ?? (t_level is not null ? new Asset<T>(Guid.Empty) : t_lenient > 0 ? null! : throw Missing(key));

    /// <summary>A required link, read like a required reference: without a target it goes nowhere.</summary>
    public static Link RequiredReference(Link? value, string key) =>
        value ?? (t_level is not null ? Link.Nowhere : t_lenient > 0 ? null! : throw Missing(key));

    /// <summary>Required rich text: empty in a read that has none.</summary>
    public static RichText RequiredReference(RichText? value, string key) =>
        value ?? (t_level is not null ? RichText.Empty : t_lenient > 0 ? null! : throw Missing(key));

    /// <summary>Required rich text that embeds components: empty in a read that has none.</summary>
    public static RichText<T> RequiredReference<T>(RichText<T>? value, string key) where T : IComponent =>
        value ?? (t_level is not null ? RichText<T>.Empty : t_lenient > 0 ? null! : throw Missing(key));

    /// <summary>
    /// A required component: in a read that has none (a shared one that isn't live or is hidden from the reader, a type
    /// the model no longer has, a draft that hasn't set it) a component without a <see cref="Component{T}.Value"/>.
    /// </summary>
    public static Component<T> RequiredReference<T>(Component<T>? value, string key) where T : IComponent =>
        value ?? (t_level is not null ? Component<T>.Missing : t_lenient > 0 ? null! : throw Missing(key));

    /// <summary>A required file: in a read of an asset without one, a blob without a hash.</summary>
    public static AssetBlob RequiredReference(AssetBlob? value, string key) =>
        value ?? (t_level is not null ? new AssetBlob("") : t_lenient > 0 ? null! : throw Missing(key));

    private static bool IsLenient => t_lenient > 0 || t_level is not null;

    [ThreadStatic]
    private static int t_lenient;

    [ThreadStatic]
    private static int t_removedMembers;

    [ThreadStatic]
    private static int t_defaultRemovedInLists;

    [ThreadStatic]
    private static ReadLevel? t_level;

    /// <summary>
    /// Runs a generated reader over what the query engine returned: while it runs, on this thread, references, assets and
    /// links keep what the read resolved, with <paramref name="level"/> saying what it included, and a required field
    /// without a value (a draft being written, a target the reader can't have) is empty instead of an error. Only for
    /// synchronous reads (<c>FromFields</c>).
    /// </summary>
    public static T Read<T>(ReadLevel level, JsonObject fields, Func<JsonObject, T> read)
    {
        ArgumentNullException.ThrowIfNull(level);
        ArgumentNullException.ThrowIfNull(read);
        var outer = t_level;
        t_level = level;
        try
        {
            return read(fields);
        }
        finally
        {
            t_level = outer;
        }
    }

    /// <summary>Reads what is inside a field (a plain object, a component), one level down in what the read included.</summary>
    private static T Inside<T>(string key, string? component, JsonObject fields, Func<JsonObject, T> read) =>
        t_level is { } level ? Read(level.Inside(key, component), fields, read) : read(fields);

    private static Ref<T>? ReadRef<T>(JsonNode? node, string key) where T : IEntry
    {
        if (ReadId(node, key) is not { } id)
        {
            return null;
        }
        if (t_level is not { } level || node is not JsonObject target)
        {
            return new Ref<T>(id);
        }
        var sys = target["sys"] as JsonObject;
        // An included reference is the target whole, with its fields; any other is a stub.
        var entry = target["fields"] is JsonObject fields && (string?)target["type"] is { } type && level.ReadEntry(key, type, fields) is T read ? read : default;
        var url = (string?)sys?["url"];
        // A stub says which locale its URL is in; a whole entry only where that differs from its own.
        var urlLocale = url is null ? null : (string?)sys?["locale"] ?? (string?)target["locale"];
        return new Ref<T>(id, (string?)sys?["title"], url, urlLocale, entry, level.Includes(key) ? null : () => level.NotIncluded(key));
    }

    private static AssetFile? ReadFile(JsonNode? node) => node is not JsonObject asset || !asset.ContainsKey("url") ? null : new AssetFile
    {
        Url = (string?)asset["url"],
        MediaType = (string?)asset["mediaType"],
        Width = (int?)asset["width"],
        Height = (int?)asset["height"],
        Duration = (double?)asset["duration"],
        CreatedAt = asset["createdAt"] is { } createdAt ? ItemInstant(createdAt) : null,
        Alt = (string?)asset["alt"],
        Decorative = asset["decorative"] is JsonValue decorative && decorative.TryGetValue<bool>(out var isDecorative) && isDecorative,
        FocalPoint = asset["focalPoint"] is JsonObject p ? new FocalPoint((double?)p["x"] ?? 0.5, (double?)p["y"] ?? 0.5) : null,
        Placeholder = (string?)asset["placeholder"],
    };

    /// <summary>
    /// While the returned scope is open, on this thread, a required field without a value reads as null (or the
    /// default of a value type) instead of failing: content migrations read entries published before a field became
    /// required this way, so they can backfill it. Only for synchronous reads (<c>FromFields</c>) inside the scope.
    /// </summary>
    /// <param name="removedMembers">Whether a member its enum no longer has is no value too, as in a read of the query engine; a list leaves it out.</param>
    /// <param name="defaultRemovedInLists">
    /// When <paramref name="removedMembers"/> is true, read a removed enum member in a list as the item's default value
    /// instead of leaving it out, so the list's positions stay (publish checks). Requires <paramref name="removedMembers"/>.
    /// </param>
    public static IDisposable Lenient(bool removedMembers = false, bool defaultRemovedInLists = false)
    {
        if (defaultRemovedInLists && !removedMembers)
        {
            throw new ArgumentException("defaultRemovedInLists needs removedMembers.", nameof(defaultRemovedInLists));
        }
        t_lenient++;
        t_removedMembers += removedMembers ? 1 : 0;
        t_defaultRemovedInLists += defaultRemovedInLists ? 1 : 0;
        return new LenientScope(removedMembers, defaultRemovedInLists);
    }

    private sealed class LenientScope(bool removedMembers, bool defaultRemovedInLists) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (!_disposed)
            {
                _disposed = true;
                t_lenient--;
                t_removedMembers -= removedMembers ? 1 : 0;
                t_defaultRemovedInLists -= defaultRemovedInLists ? 1 : 0;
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
            // As read, a shared component carries its entry's fields; a stored one only its reference.
            var value = item["fields"] is JsonObject sharedFields ? Inside(key, type, sharedFields, f => read(type, f)) : default;
            return Component<T>.FromShared(sharedType(type), Guid.Parse(sharedId.GetValue<string>()), componentKey, value, (string?)item["sys"]?["locale"]);
        }
        return new Component<T>(Inside(key, type, item["fields"] as JsonObject ?? [], f => read(type, f)), componentKey);
    }

    /// <summary>Whether a component can be read: in a read of the query engine one the model no longer allows is left out.</summary>
    private static bool Allowed(JsonObject item, string key) =>
        t_level is not { } level || (string?)item["type"] is not { } type || level.AllowsComponent(key, type, (item["ref"] ?? item["sys"]?["ref"]) is JsonValue);

    private static JsonException Missing(string key) => new($"The required field '{key}' has no value.");
}
