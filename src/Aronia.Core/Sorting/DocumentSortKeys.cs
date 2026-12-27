using System.Globalization;
using System.Text.Json.Nodes;
using Aronia.Json;
using Aronia.Schema;

namespace Aronia.Content;

/// <summary>
/// What a document's <c>sort_keys</c> row holds: the title's key and one key per <c>[Sortable]</c> text field of
/// its entry type (<see cref="SortKeys.Of"/>), in the document's own locale.
/// </summary>
public static class DocumentSortKeys
{
    /// <summary>The name of the <c>system_keys</c> row saying which rules the stored keys were made with.</summary>
    public const string MarkerKey = "sort.keys";

    /// <summary>The title's key in the document's shape.</summary>
    public const string TitleField = "sys.title";

    /// <summary>
    /// What the stored keys must have been made with: the key version and the sortable text fields of every entry
    /// type. A database with another marker has its keys recomputed at startup.
    /// </summary>
    public static string MarkerFor(ContentSchema schema)
    {
        var types = schema.Types
            .Where(t => t.CanBeEntry)
            .Select(t => (t.Key, Fields: t.Fields.Where(f => f.SortsByKey).Select(f => f.Key).Order(StringComparer.Ordinal).ToList()))
            .Where(x => x.Fields.Count > 0)
            .OrderBy(x => x.Key, StringComparer.Ordinal)
            .Select(x => $"{x.Key}:{string.Join(",", x.Fields)}");
        // The title rule is part of the marker: a blank [Title] became no title (#669), so keys made before must be rebuilt.
        return $"v{SortKeys.Version.ToString(CultureInfo.InvariantCulture)}:{TitleField}|" + string.Join(";", types) + "|blankTitle=none";
    }

    /// <summary>
    /// Every key a stored document fields object may hold a sortable text field's value under (its current and
    /// earlier keys), for reading just those fields during a rebuild.
    /// </summary>
    public static IReadOnlyList<string> ExtractionKeys(ContentSchema schema) => ExtractionKeys(schema, null);

    /// <summary>
    /// The keys of one entry type's sortable text fields (their current and earlier keys), or of every entry type's when
    /// <paramref name="type"/> is null.
    /// </summary>
    public static IReadOnlyList<string> ExtractionKeys(ContentSchema schema, string? type) =>
        [.. schema.Types.Where(t => t.CanBeEntry && (type is null || t.Key == type)).SelectMany(t => t.Fields).Where(f => f.SortsByKey)
            .SelectMany(f => f.ReadKeys).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

    /// <summary>The key set of a document: its title and each sortable text field of its type, in its own locale.</summary>
    public static JsonObject Of(ContentTypeSchema type, JsonObject? fields, string? title, string locale)
    {
        var keys = new JsonObject { [TitleField] = SortKeys.Of(title, locale) };
        foreach (var field in type.Fields)
        {
            if (!field.SortsByKey)
            {
                continue;
            }
            string? text = null;
            if (fields is not null && field.TryRead(fields, out var value) && value is JsonValue json && json.TryGetValue<string>(out var s))
            {
                text = s;
            }
            keys[field.Key] = SortKeys.Of(text, locale);
        }
        return keys;
    }

    /// <summary>The stored JSON of <see cref="Of(ContentTypeSchema, JsonObject, string?, string)"/>.</summary>
    public static string ToJson(ContentTypeSchema type, JsonObject? fields, string? title, string locale) =>
        Of(type, fields, title, locale).ToJsonString();

    /// <summary>
    /// The stored JSON of the keys of the type in both the code's and the applied/stored model, while a plan waits: a
    /// newer code's plan adds its own keys while an applied host still reads the applied ones. An older host passes the
    /// applied model as both (its readers and writers go by that model's keys), and a type in one model is read once.
    /// </summary>
    public static string ToJson(ContentSchema schema, ContentSchema stored, string type, JsonObject? fields, string? title, string locale)
    {
        if (ReferenceEquals(schema, stored) || schema.Hash == stored.Hash)
        {
            return schema.FindType(type) is { CanBeEntry: true } one ? ToJson(one, fields, title, locale) : ToJson(title, locale);
        }
        var keys = new JsonObject { [TitleField] = SortKeys.Of(title, locale) };
        Add(schema.FindType(type));
        Add(stored.FindType(type));
        return keys.ToJsonString();

        void Add(ContentTypeSchema? typeSchema)
        {
            if (typeSchema is not { CanBeEntry: true })
            {
                return;
            }
            foreach (var field in typeSchema.Fields)
            {
                if (!field.SortsByKey)
                {
                    continue;
                }
                string? text = null;
                if (fields is not null && field.TryRead(fields, out var value) && value is JsonValue json && json.TryGetValue<string>(out var s))
                {
                    text = s;
                }
                keys[field.Key] = SortKeys.Of(text, locale);
            }
        }
    }

    /// <summary>
    /// The stored JSON for a row read during a rebuild: the sortable fields' values as the store's extraction
    /// expression selected them (one-element arrays of each present key), unwrapped and keyed as the document stored
    /// them. A type the schema doesn't know keeps only the title key.
    /// </summary>
    public static string ToJson(ContentSchema schema, string type, string locale, string? title, string? extractedFieldsJson)
    {
        var fields = Unwrap(extractedFieldsJson);
        return schema.FindType(type) is { CanBeEntry: true } typeSchema
            ? ToJson(typeSchema, fields, title, locale)
            : ToJson(title, locale);
    }

    /// <summary>The sortable values in the shape <c>json_object</c> gives them: each present key holds a one-element array.</summary>
    public static JsonObject Unwrap(string? extractedFieldsJson)
    {
        var fields = new JsonObject();
        if (string.IsNullOrEmpty(extractedFieldsJson))
        {
            return fields;
        }
        if (StoredJson.Parse(extractedFieldsJson) is not JsonObject raw)
        {
            return fields;
        }
        foreach (var (key, value) in raw)
        {
            if (value is JsonArray { Count: 1 } array)
            {
                fields[key] = array[0]?.DeepClone();
            }
        }
        return fields;
    }

    /// <summary>The key set of a document's title in its own locale, including the empty key for a missing or empty title.</summary>
    public static JsonObject Of(string? title, string locale) => new() { [TitleField] = SortKeys.Of(title, locale) };

    /// <summary>The stored JSON of <see cref="Of(string, string)"/>.</summary>
    public static string ToJson(string? title, string locale) => new JsonObject { [TitleField] = SortKeys.Of(title, locale) }.ToJsonString();

    /// <summary>
    /// A title key as entries.find keeps it: null for an empty title (the empty key), else the key. Untitled
    /// entries stay null so they sort last in either direction.
    /// </summary>
    public static string? TitleKey(string? title, string? locale)
    {
        var key = SortKeys.Of(title, locale);
        return key == "!!" ? null : key;
    }
}
