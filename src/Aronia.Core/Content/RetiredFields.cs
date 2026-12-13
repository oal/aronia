using System.Text.Json.Nodes;
using Aronia.Schema;

namespace Aronia.Content;

/// <summary>
/// Retired fields at every depth, in values a write sends: a retired field is read-only (the core refuses changing it,
/// <c>EntryWrites.CheckFieldWrites</c>), so writers that don't know about it may leave it out of a whole value they write.
/// </summary>
public static class RetiredFields
{
    /// <summary>
    /// Fills in what a patch's whole values leave out: where a written object, item or component is the one the entry
    /// holds (the same object, or an item or component with the same key and type), a retired field it doesn't mention
    /// keeps its current value. Returns a copy of <paramref name="set"/> when it changes anything.
    /// </summary>
    public static JsonObject? Carry(ContentSchema schema, IFieldSet type, JsonObject current, JsonObject? set)
    {
        if (set is null)
        {
            return null;
        }
        JsonObject? result = null;
        foreach (var (path, value) in set)
        {
            // Only whole objects and lists hold fields; most patches write scalars, and most fields hold nothing retired.
            if (value is not (JsonObject or JsonArray) || Locate(schema, type, current, path) is not ({ } field, var holds, var item)
                || !HoldsRetired(schema, field, []))
            {
                continue;
            }
            var copy = value.DeepClone();
            var changed = item ? CarryItem(schema, field, copy, holds) : CarryValue(schema, field, copy, holds);
            if (changed)
            {
                result ??= (JsonObject)set.DeepClone();
                result[path] = copy;
            }
        }
        return result ?? set;
    }

    /// <summary>Removes retired fields at every depth (a copy's values, or values from elsewhere for a new entry), in place.</summary>
    public static void Strip(ContentSchema schema, IFieldSet type, JsonObject values)
    {
        foreach (var field in type.Fields)
        {
            if (field.Retired)
            {
                values.Remove(field.Key);
            }
            else if (values[field.Key] is { } value)
            {
                Walk(schema, field, value, (set, fields) => Strip(schema, set, fields));
            }
        }
    }

    /// <summary>The field a patch path writes, the value it holds now, and whether the path is a list item.</summary>
    private static (FieldSchema? Field, JsonNode? Holds, bool Item) Locate(ContentSchema schema, IFieldSet type, JsonObject current, string path)
    {
        if (path.IndexOfAny(['.', '[']) < 0)
        {
            return (type.FindField(path), current[path], false);
        }
        var item = path.EndsWith(']');
        var fieldPath = item ? path[..path.LastIndexOf('[')] : path;
        foreach (var site in ValueWalker.Fields(schema, type, current))
        {
            if (site.Path == fieldPath)
            {
                if (!item)
                {
                    return (site.Field, site.Value, false);
                }
                var key = path[(path.LastIndexOf("[k:", StringComparison.Ordinal) + 3)..^1];
                return (site.Field, (site.Value as JsonArray)?.OfType<JsonObject>().FirstOrDefault(i => (string?)i["key"] == key), true);
            }
        }
        return (null, null, false);
    }

    /// <summary>Whether any field a value of this field can hold is retired.</summary>
    private static bool HoldsRetired(ContentSchema schema, FieldSchema field, HashSet<string> seen)
    {
        IEnumerable<IFieldSet> inner = field.Kind switch
        {
            FieldKind.Object or FieldKind.Objects when field.Object is { } obj => [obj],
            FieldKind.Component or FieldKind.Components => field.Components.Where(seen.Add).Select(schema.FindType).OfType<IFieldSet>(),
            _ => [],
        };
        return inner.Any(set => set.Fields.Any(f => f.Retired || HoldsRetired(schema, f, seen)));
    }

    private static bool CarryValue(ContentSchema schema, FieldSchema field, JsonNode written, JsonNode? holds)
    {
        switch (field.Kind)
        {
            case FieldKind.Object when field.Object is { } obj && written is JsonObject w && holds is JsonObject h:
                return CarryFields(schema, obj, w, h);
            case FieldKind.Component when written is JsonObject w && holds is JsonObject h:
                return CarryItem(schema, field, w, h);
            case FieldKind.Objects or FieldKind.Components when written is JsonArray w && holds is JsonArray h:
                var changed = false;
                foreach (var entry in w.OfType<JsonObject>())
                {
                    if ((string?)entry["key"] is { } key && h.OfType<JsonObject>().FirstOrDefault(i => (string?)i["key"] == key) is { } held)
                    {
                        changed |= CarryItem(schema, field, entry, held);
                    }
                }
                return changed;
            default:
                return false;
        }
    }

    /// <summary>An item of a list of objects, or a component (the same type), written whole.</summary>
    private static bool CarryItem(ContentSchema schema, FieldSchema field, JsonNode written, JsonNode? holds)
    {
        if (written is not JsonObject w || holds is not JsonObject h || w["fields"] is not JsonObject wf || h["fields"] is not JsonObject hf)
        {
            return false;
        }
        IFieldSet? set = field.Kind is FieldKind.Objects ? field.Object
            : (string?)w["type"] is { } t && t == (string?)h["type"] ? schema.FindType(t) : null;
        return set is not null && CarryFields(schema, set, wf, hf);
    }

    private static bool CarryFields(ContentSchema schema, IFieldSet set, JsonObject written, JsonObject holds)
    {
        var changed = false;
        foreach (var field in set.Fields)
        {
            if (field.Retired)
            {
                if (!written.ContainsKey(field.Key) && holds[field.Key] is { } value)
                {
                    written[field.Key] = value.DeepClone();
                    changed = true;
                }
            }
            else if (written[field.Key] is { } inner)
            {
                changed |= CarryValue(schema, field, inner, holds[field.Key]);
            }
        }
        return changed;
    }

    /// <summary>Calls <paramref name="visit"/> with each object of fields directly under a value (an object, items, components).</summary>
    private static void Walk(ContentSchema schema, FieldSchema field, JsonNode value, Action<IFieldSet, JsonObject> visit)
    {
        switch (field.Kind)
        {
            case FieldKind.Object when field.Object is { } obj && value is JsonObject fields:
                visit(obj, fields);
                break;
            case FieldKind.Objects when field.Object is { } obj && value is JsonArray items:
                foreach (var item in items.OfType<JsonObject>())
                {
                    if (item["fields"] is JsonObject fields)
                    {
                        visit(obj, fields);
                    }
                }
                break;
            case FieldKind.Component when value is JsonObject component:
                Visit(component);
                break;
            case FieldKind.Components when value is JsonArray components:
                foreach (var component in components.OfType<JsonObject>())
                {
                    Visit(component);
                }
                break;
        }

        void Visit(JsonObject component)
        {
            if (component["fields"] is JsonObject fields && (string?)component["type"] is { } type && schema.FindType(type) is { } set)
            {
                visit(set, fields);
            }
        }
    }
}
