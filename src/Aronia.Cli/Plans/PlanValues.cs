using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Cli.Manifest;

namespace Aronia.Cli.Plans;

/// <summary>
/// Field values as <c>export --into</c> writes them again: in the plan's shape, and shortened only where applying fills in
/// the same. A value left out of a component, an object or a component in rich text is the field's default (else an empty
/// list, else null) when the plan is applied, so only a value that is exactly that may be left out. Rich text and JSON are
/// written with everything they hold.
/// </summary>
internal sealed class PlanValues(SchemaManifest schema)
{
    private static readonly HashSet<string> Lists = new(StringComparer.Ordinal) { "components", "refs", "objects", "list" };

    private static readonly HashSet<string> ReferenceNames = new(StringComparer.Ordinal) { "$key" };

    /// <summary>What a field left out of a create step, a component or an object is when the plan is applied.</summary>
    internal static JsonNode? Fill(ManifestField field) =>
        field.Default is { } d && d.ValueKind != JsonValueKind.Null ? JsonNode.Parse(d.GetRawText()) : Lists.Contains(field.Kind) ? new JsonArray() : null;

    private List<ManifestField>? ObjectFields(string? name) => schema.Objects?.FirstOrDefault(o => o.Name == name)?.Fields;

    private List<ManifestField>? TypeFields(JsonNode? key) => Text(key) is { } type ? schema.Types.FirstOrDefault(t => t.Key == type)?.Fields : null;

    /// <summary>
    /// A field's value written again in the plan's shape: an object's keys in the plan's order (a component's <c>type</c> and
    /// <c>key</c> first when the plan has none), what applying fills in left out unless the plan wrote it, list items
    /// matched by key, else by position. A reference keeps the names beside its <c>$key</c> that the plan gave the same key.
    /// </summary>
    public JsonNode? Shape(JsonNode? node, JsonNode? before, ManifestField? field) => field?.Kind switch
    {
        "component" or "components" => Each(node, before, Component),
        "object" => node is JsonObject o && ObjectFields(field.Object) is { } fields ? Fields(o, before as JsonObject, fields) : Ordered(node, before),
        "objects" when ObjectFields(field.Object) is { } item => Each(node, before, (o, plan) => Envelope(o, plan, item)),
        "richText" => Document(node, before),
        "json" or null => Ordered(node, before),
        _ => Short(node, before),
    };

    private static JsonNode? Each(JsonNode? node, JsonNode? before, Func<JsonObject, JsonObject?, JsonNode> item) => node switch
    {
        JsonArray array => new JsonArray([.. array.Select((i, n) => i is JsonObject o ? item(o, Match(before as JsonArray, o, n) as JsonObject) : i?.DeepClone())]),
        JsonObject o => item(o, before as JsonObject),
        _ => node?.DeepClone(),
    };

    private JsonNode Component(JsonObject component, JsonObject? plan) => Envelope(component, plan, TypeFields(component["type"]));

    /// <summary>A component (<c>{ type, key, fields, sys }</c>) or an item of a list of objects (<c>{ key, fields }</c>).</summary>
    private JsonObject Envelope(JsonObject item, JsonObject? plan, List<ManifestField>? fields)
    {
        var result = new JsonObject();
        foreach (var key in Order(item, plan))
        {
            var value = key == "fields" && item[key] is JsonObject inner && fields is not null ? Fields(inner, plan?[key] as JsonObject, fields) : Ordered(item[key], plan?[key]);
            // No fields to give, and a component that isn't shared (sys: { ref: null }), say nothing.
            if (plan?.ContainsKey(key) != true && (key == "fields" && value is JsonObject { Count: 0 } || key == "sys" && IsEmpty(value)))
            {
                continue;
            }
            result[key] = value;
        }
        return result;
    }

    private JsonObject Fields(JsonObject values, JsonObject? plan, List<ManifestField> fields)
    {
        var result = new JsonObject();
        foreach (var key in Order(values, plan))
        {
            var field = fields.FirstOrDefault(f => f.Key == key);
            if (plan?.ContainsKey(key) != true && field is not null && JsonNode.DeepEquals(values[key], Fill(field)))
            {
                continue;
            }
            result[key] = Shape(values[key], plan?[key], field);
        }
        return result;
    }

    /// <summary>A rich-text document with everything it holds, its components' fields shortened like any component's.</summary>
    private JsonNode? Document(JsonNode? node, JsonNode? before)
    {
        switch (node)
        {
            case JsonObject obj when !IsReference(obj):
            {
                var plan = before as JsonObject;
                var result = new JsonObject();
                var component = Text(obj["componentType"]) is not null ? TypeFields(obj["componentType"]) : null;
                foreach (var key in Order(obj, plan))
                {
                    result[key] = key == "fields" && obj[key] is JsonObject inner && component is not null
                        ? Fields(inner, plan?[key] as JsonObject, component)
                        : Document(obj[key], plan?[key]);
                }
                return result;
            }
            case JsonArray array:
                return new JsonArray([.. array.Select((i, n) => Document(i, Match(before as JsonArray, i, n)))]);
            default:
                return Ordered(node, before);
        }
    }

    /// <summary>A value with everything it holds, its objects' keys in the plan's order.</summary>
    private static JsonNode? Ordered(JsonNode? node, JsonNode? before)
    {
        switch (node)
        {
            case JsonObject obj:
            {
                var plan = before as JsonObject;
                var result = new JsonObject(Order(obj, plan).Select(k => KeyValuePair.Create(k, Ordered(obj[k], plan?[k]))));
                Carry(result, obj, plan);
                return result;
            }
            case JsonArray array:
                return new JsonArray([.. array.Select((i, n) => Ordered(i, Match(before as JsonArray, i, n)))]);
            default:
                return node?.DeepClone();
        }
    }

    /// <summary>A link, a reference or a list of values: its empty parts (null, false, <c>""</c>) left out unless the plan wrote them.</summary>
    private static JsonNode? Short(JsonNode? node, JsonNode? before)
    {
        switch (node)
        {
            case JsonObject obj:
            {
                var plan = before as JsonObject;
                var result = new JsonObject(Order(obj, plan).Where(k => plan?.ContainsKey(k) == true || !IsEmpty(obj[k]))
                    .Select(k => KeyValuePair.Create(k, Short(obj[k], plan?[k]))));
                Carry(result, obj, plan);
                return result;
            }
            case JsonArray array:
                return new JsonArray([.. array.Select((i, n) => Short(i, Match(before as JsonArray, i, n)))]);
            default:
                return node?.DeepClone();
        }
    }

    private static bool IsReference(JsonObject obj) => obj.ContainsKey("$key");

    /// <summary>The names beside a reference's <c>$key</c> that this CLI doesn't know (a newer host's), where the plan's named the same entry.</summary>
    private static void Carry(JsonObject written, JsonObject value, JsonObject? plan)
    {
        if (plan is null || !IsReference(value) || Text(value["$key"]) != Text(plan["$key"]))
        {
            return;
        }
        foreach (var (name, extra) in plan.Where(p => !ReferenceNames.Contains(p.Key) && !written.ContainsKey(p.Key)))
        {
            written[name] = extra?.DeepClone();
        }
    }

    /// <summary>
    /// The plan's step's fields with what it leaves out of those <paramref name="written"/> gives, so that leaving a value
    /// out and giving an empty one compare as applying takes them: a create step's missing field is its default, a set
    /// step's what the create step gives (<paramref name="fallback"/>).
    /// </summary>
    public JsonObject Completed(JsonObject plan, JsonObject written, List<ManifestField> fields, JsonObject? fallback = null)
    {
        var result = (JsonObject)plan.DeepClone();
        foreach (var (key, value) in written)
        {
            var field = fields.FirstOrDefault(f => f.Key == key);
            if (field is null)
            {
                continue;
            }
            if (!result.ContainsKey(key))
            {
                var missing = fallback?[key] is { } other ? other.DeepClone() : Fill(field);
                if (!IsEmpty(missing))
                {
                    result[key] = missing;
                }
                continue;
            }
            Complete(result[key], value, field);
        }
        return result;
    }

    private void Complete(JsonNode? plan, JsonNode? written, ManifestField field)
    {
        void Inner(JsonObject? mine, JsonObject? theirs, List<ManifestField>? fields)
        {
            if (mine is null || theirs?["fields"] is not JsonObject values || fields is null)
            {
                return;
            }
            mine["fields"] = Completed(mine["fields"] as JsonObject ?? [], values, fields);
        }
        switch (field.Kind)
        {
            case "object" when plan is JsonObject mine && written is JsonObject theirs && ObjectFields(field.Object) is { } fields:
                foreach (var (key, value) in Completed(mine, theirs, fields))
                {
                    if (!mine.ContainsKey(key) || !JsonNode.DeepEquals(mine[key], value))
                    {
                        mine[key] = value?.DeepClone();
                    }
                }
                break;
            case "component" when plan is JsonObject mine && written is JsonObject theirs:
                Inner(mine, theirs, TypeFields(theirs["type"]));
                break;
            case "components" or "objects" when plan is JsonArray mine && written is JsonArray theirs:
                for (var i = 0; i < mine.Count && i < theirs.Count; i++)
                {
                    Inner(mine[i] as JsonObject, theirs[i] as JsonObject, field.Kind == "objects" ? ObjectFields(field.Object) : TypeFields(theirs[i]?["type"]));
                }
                break;
        }
    }

    /// <summary>The keys in the plan's order, then a component's <c>type</c> and <c>key</c> when the plan has none, then the rest.</summary>
    private static List<string> Order(JsonObject obj, JsonObject? plan) =>
        [.. (plan ?? []).Select(p => p.Key).Where(obj.ContainsKey)
            .Concat(new[] { "type", "key" }.Where(k => plan is null && obj.ContainsKey(k)))
            .Concat(obj.Select(p => p.Key)).Distinct(StringComparer.Ordinal)];

    private static JsonNode? Match(JsonArray? plan, JsonNode? item, int index) =>
        item is JsonObject o && Text(o["key"]) is { } key ? plan?.FirstOrDefault(p => p is JsonObject candidate && Text(candidate["key"]) == key)
            : index < plan?.Count ? plan[index] : null;

    private static string? Text(JsonNode? node) => node is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    public static bool IsEmpty(JsonNode? node) => node switch
    {
        null => true,
        JsonValue v => v.GetValueKind() is JsonValueKind.False or JsonValueKind.Null || (v.GetValueKind() == JsonValueKind.String && v.GetValue<string>().Length == 0),
        JsonArray a => a.Count == 0,
        JsonObject o => o.All(p => IsEmpty(p.Value)),
        _ => false,
    };
}
