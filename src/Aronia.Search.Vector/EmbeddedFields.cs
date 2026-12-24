using System.Text.Json.Nodes;
using Aronia.Query;
using Aronia.Schema;

namespace Aronia.Search.Vector;

/// <summary>
/// Which of a model's fields an embedding provider gets the text of (docs/spec/10-platform.md#search): each entry type's <c>[Searchable]</c>
/// fields and the fields its title is read from, but for <c>[PersonalData]</c> and, as in full text, what has a visibility. The index remembers
/// it (<c>vector_meta.fields</c>), so it is built again when a model's rules change what may be in it.
/// </summary>
internal static class EmbeddedFields
{
    /// <summary>The model's fields as the index remembers them: a JSON object of each entry type's keys, in order.</summary>
    public static string Of(ContentSchema schema) => new JsonObject(Keys(schema, personal: false).Select(t =>
        KeyValuePair.Create(t.Key, (JsonNode?)new JsonArray([.. t.Value.Select(k => (JsonNode)k)])))).ToJsonString();

    /// <summary>
    /// The types whose chunks may hold text a provider doesn't get under <paramref name="schema"/>, under every key a chunk may name them by:
    /// they are removed at once, whether or not the provider answers. <paramref name="stored"/> is what the index remembers; null for one from
    /// before it did, which took personal data too.
    /// </summary>
    public static IReadOnlyList<string> Outdated(string? stored, ContentSchema schema)
    {
        var types = new List<string>();
        if (stored is null)
        {
            foreach (var (key, fields) in Keys(schema, personal: true))
            {
                var type = schema.FindType(key)!;
                if (fields.Any(type.IsPersonal))
                {
                    types.AddRange([key, .. type.RenamedFrom]);
                }
            }
            return types;
        }
        foreach (var (key, fields) in JsonNode.Parse(stored)!.AsObject())
        {
            if (schema.FindTypeOrAlias(key) is { } type && fields!.AsArray().Any(f => IsWithheld(type, (string)f!)))
            {
                types.AddRange(type.Key == key ? [key] : [key, type.Key]);
            }
        }
        return types;
    }

    /// <summary>A document's title, or null when it is a personal-data field's text.</summary>
    public static string? Title(ContentTypeSchema? type, JsonObject document)
    {
        if (type is null || (string?)document["sys"]?["title"] is not { } title)
        {
            return null;
        }
        var fields = document["fields"] as JsonObject;
        return type.Fields.Any(f => f.PersonalData && fields?[f.Key] is JsonValue value && value.TryGetValue<string>(out var text) && text.Trim() == title.Trim()) ? null : title;
    }

    private static bool IsWithheld(ContentTypeSchema type, string key) =>
        type.IsPersonal(key) || type.Fields.Any(f => f.Visibility is not null && (f.Key == key || f.RenamedFrom.Contains(key)));

    private static IEnumerable<KeyValuePair<string, IReadOnlyList<string>>> Keys(ContentSchema schema, bool personal)
    {
        foreach (var (key, fields) in QueryEngine.SearchFields(schema, personal).OrderBy(t => t.Key, StringComparer.Ordinal))
        {
            var type = schema.FindType(key)!;
            var titles = type.TitleFields.Where(k => personal || !type.IsPersonal(k));
            yield return KeyValuePair.Create(key, (IReadOnlyList<string>)[.. fields.Select(f => f.Key).Union(titles).Order(StringComparer.Ordinal)]);
        }
    }
}
