using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Json;
using Aronia.Query;
using Aronia.Schema;

namespace Aronia.Search.Vector;

/// <summary>
/// Which of a model's fields an embedding provider gets the text of (docs/spec/10-platform.md#search): each entry type's <c>[Searchable]</c>
/// fields, those of its components and plain objects, and the fields its title is read from, but for <c>[PersonalData]</c> and, as in full
/// text, what has a visibility (or, inside a component or object, asks for a permission). The index remembers
/// it (<c>vector_meta.fields</c>), so it is built again when a model's rules change what may be in it.
/// </summary>
internal static class EmbeddedFields
{
    /// <summary>The model's fields as the index remembers them: a JSON object of each entry type's keys, what is inside them as <c>holder.field</c>, and the ways there as <c>holder.field&gt;component</c>, in order.</summary>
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
        var now = Keys(schema, personal: false).ToDictionary(t => t.Key, t => t.Value.ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);
        foreach (var (key, fields) in StoredJson.Parse(stored)!.AsObject())
        {
            // A field inside a component or object that isn't taken any more may be withheld now, or renamed: the index is built again either way.
            if (schema.FindTypeOrAlias(key) is { } type && fields!.AsArray().Select(f => (string)f!).Any(f =>
                f.Contains('.', StringComparison.Ordinal) ? now.GetValueOrDefault(type.Key)?.Contains(f) != true : IsWithheld(type, f)))
            {
                types.AddRange(type.Key == key ? [key] : [key, type.Key]);
            }
        }
        return types;
    }

    /// <summary>A document's title, or null when it is a personal-data field's text.</summary>
    public static string? Title(ContentTypeSchema? type, JsonElement document)
    {
        if (type is null || document.ValueKind != JsonValueKind.Object || !document.TryGetProperty("sys", out var sys) || sys.ValueKind != JsonValueKind.Object
            || !sys.TryGetProperty("title", out var titleNode) || titleNode.ValueKind != JsonValueKind.String || titleNode.GetString() is not { } title)
        {
            return null;
        }
        var fields = document.TryGetProperty("fields", out var fieldSet) && fieldSet.ValueKind == JsonValueKind.Object ? fieldSet : default;
        return type.Fields.Any(f => f.PersonalData && fields.ValueKind == JsonValueKind.Object && fields.TryGetProperty(f.Key, out var value)
            && value.ValueKind == JsonValueKind.String && value.GetString()?.Trim() == title.Trim()) ? null : title;
    }

    private static bool IsWithheld(ContentTypeSchema type, string key) =>
        type.IsPersonal(key) || type.Fields.Any(f => f.Visibility is not null && (f.Key == key || f.RenamedFrom.Contains(key)));

    private static IEnumerable<KeyValuePair<string, IReadOnlyList<string>>> Keys(ContentSchema schema, bool personal)
    {
        var rules = QueryEngine.SearchFields(schema, personal).WithoutReferences;
        foreach (var (key, set) in rules.EntryTypes.OrderBy(t => t.Key, StringComparer.Ordinal))
        {
            var type = schema.FindType(key)!;
            var titles = type.TitleFields.Where(k => personal || !type.IsPersonal(k));
            yield return KeyValuePair.Create(key, (IReadOnlyList<string>)[.. rules.RootKeys(key).Union(titles).Union(Inside(rules, set)).Order(StringComparer.Ordinal)]);
        }
    }

    /// <summary>The searchable fields of the components and plain objects a type can hold, at any depth, and the fields that lead to them.</summary>
    private static IEnumerable<string> Inside(SearchRules rules, SearchRuleSet root)
    {
        var seen = new HashSet<SearchRuleSet> { root };
        var pending = new Stack<SearchRuleSet>([root]);
        while (pending.TryPop(out var set))
        {
            foreach (var child in set.Rules.Select(r => r.Child).OfType<SearchChild>())
            {
                foreach (var target in rules.Targets(child).Where(t => t.HasSearchable))
                {
                    // The way there too: a field that starts to hide what it holds may not be the only one that holds it.
                    yield return $"{set.Key}.{child.Key}>{target.Key}";
                    if (!seen.Add(target))
                    {
                        continue;
                    }
                    pending.Push(target);
                    foreach (var field in target.Fields)
                    {
                        yield return target.Key + "." + field.Key;
                    }
                }
            }
        }
    }
}
