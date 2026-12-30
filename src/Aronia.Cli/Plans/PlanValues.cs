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
internal sealed class PlanValues
{
    private readonly PlanRules _rules;

    private static readonly HashSet<string> ReferenceNames = new(StringComparer.Ordinal) { "$key" };

    public PlanValues(SchemaManifest schema) : this(new PlanRules(schema))
    {
    }

    public PlanValues(PlanRules rules)
    {
        _rules = rules;
    }

    /// <summary>
    /// A field's value written again in the plan's shape: an object's keys in the plan's order (a component's <c>type</c> and
    /// <c>key</c> first when the plan has none), what applying fills in left out unless the plan wrote it, list items
    /// matched by key, else by position. A reference keeps the names beside its <c>$key</c> that the plan gave the same key.
    /// </summary>
    public JsonNode? Shape(JsonNode? node, JsonNode? before, ManifestField? field) => field?.Kind switch
    {
        "component" or "components" => Each(node, before, Component),
        "object" => node is JsonObject o && _rules.ObjectFields(field.Object) is { } fields ? Fields(o, before as JsonObject, fields, null) : Ordered(node, before),
        "objects" when _rules.ObjectFields(field.Object) is { } item => Each(node, before, (o, plan) => Envelope(o, plan, item, null)),
        "richText" => Document(node, before),
        "json" => node?.DeepClone(),
        null => Ordered(node, before),
        _ => Short(node, before),
    };

    private static JsonNode? Each(JsonNode? node, JsonNode? before, Func<JsonObject, JsonObject?, JsonNode> item) => node switch
    {
        JsonArray array => new JsonArray([.. array.Select((i, n) => i is JsonObject o ? item(o, Match(before as JsonArray, o, n) as JsonObject) : i?.DeepClone())]),
        JsonObject o => item(o, before as JsonObject),
        _ => node?.DeepClone(),
    };

    private JsonNode Component(JsonObject component, JsonObject? plan)
    {
        var type = Text(component["type"]);
        return Envelope(component, plan, type is null ? null : _rules.TypeFields(type), type is null ? null : _rules.Computed(_rules.Type(type)));
    }

    /// <summary>A component (<c>{ type, key, fields, sys }</c>) or an item of a list of objects (<c>{ key, fields }</c>).</summary>
    private JsonObject Envelope(JsonObject item, JsonObject? plan, List<ManifestField>? fields, IReadOnlySet<string>? computed)
    {
        var result = new JsonObject();
        foreach (var key in Order(item, plan))
        {
            var value = key == "fields" && item[key] is JsonObject inner && fields is not null
                ? Fields(inner, plan?[key] as JsonObject, fields, computed)
                : Ordered(item[key], plan?[key]);
            // No fields to give, and a component that isn't shared (sys: { ref: null }), say nothing.
            if (plan?.ContainsKey(key) != true && (key == "fields" && value is JsonObject { Count: 0 } || key == "sys" && PlanRules.IsEmpty(value)))
            {
                continue;
            }
            result[key] = value;
        }
        return result;
    }

    private JsonObject Fields(JsonObject values, JsonObject? plan, List<ManifestField> fields, IReadOnlySet<string>? computed)
    {
        var result = new JsonObject();
        foreach (var key in Order(values, plan))
        {
            var field = PlanRules.Field(fields, key, computed);
            if (plan?.ContainsKey(key) != true && field is not null && PlanRules.IsExactDefault(values[key], field))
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
                var componentType = Text(obj["componentType"]);
                var component = componentType is not null ? _rules.TypeFields(componentType) : null;
                var computed = componentType is not null ? _rules.Computed(_rules.Type(componentType)) : null;
                foreach (var key in Order(obj, plan))
                {
                    result[key] = key == "fields" && obj[key] is JsonObject inner && component is not null
                        ? Fields(inner, plan?[key] as JsonObject, component, computed)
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
                var result = new JsonObject(Order(obj, plan).Where(k => plan?.ContainsKey(k) == true || !PlanRules.IsEmpty(obj[k]))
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

    /// <summary>The keys in the plan's order, then a component's <c>type</c> and <c>key</c> when the plan has none, then the rest.</summary>
    private static List<string> Order(JsonObject obj, JsonObject? plan) =>
        [.. (plan ?? []).Select(p => p.Key).Where(obj.ContainsKey)
            .Concat(new[] { "type", "key" }.Where(k => plan is null && obj.ContainsKey(k)))
            .Concat(obj.Select(p => p.Key)).Distinct(StringComparer.Ordinal)];

    private static JsonNode? Match(JsonArray? plan, JsonNode? item, int index) =>
        item is JsonObject o && Text(o["key"]) is { } key ? plan?.FirstOrDefault(p => p is JsonObject candidate && Text(candidate["key"]) == key)
            : index < plan?.Count ? plan[index] : null;

    private static string? Text(JsonNode? node) => node is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

}
