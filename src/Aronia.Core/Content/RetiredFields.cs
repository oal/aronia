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
    /// Keeps retired values a patch's whole values would clear: where a written object, item or component is the one the
    /// entry holds (the same object, or an item, component or rich-text component with the same key and type), a retired
    /// field it leaves empty (absent, null or its default) keeps its current value. Runs on the prepared (normalised)
    /// changes, after keys are inherited, so a keyless list sent again matches its items. A change whose path is the
    /// retired field itself carries nothing: that is a write of it, which the field rules refuse.
    /// </summary>
    public static void Carry(ContentSchema schema, JsonObject current, IEnumerable<PreparedChange> changes)
    {
        foreach (var change in changes)
        {
            if (change.Unset || change.Value is not (JsonObject or JsonArray) || change.Schema is not { } field || !HoldsRetired(schema, field, []))
            {
                continue;
            }
            var held = At(current, change.Segments);
            if (change.Segments[^1].Key is not null)
            {
                CarryItem(schema, field, change.Value, held);
            }
            else
            {
                CarryValue(schema, field, change.Value, held);
            }
        }
    }

    /// <summary>The value a path's segments reach in <paramref name="root"/>, or null where nothing matches (a new item).</summary>
    internal static JsonNode? At(JsonObject root, IReadOnlyList<PathSegment> segments)
    {
        JsonNode? node = root;
        for (var i = 0; i < segments.Count && node is not null; i++)
        {
            var segment = segments[i];
            if (segment.Key is { } key)
            {
                node = (node as JsonArray)?.OfType<JsonObject>().FirstOrDefault(item => (string?)item["key"] == key);
                continue;
            }
            if (i > 0 && segments[i - 1].HasFields)
            {
                node = node["fields"];
            }
            node = (node as JsonObject)?[segment.Field!];
        }
        return node;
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

    /// <summary>Whether any field a value of this field can hold is retired.</summary>
    private static bool HoldsRetired(ContentSchema schema, FieldSchema field, HashSet<string> seen)
    {
        IEnumerable<IFieldSet> inner = field.Kind switch
        {
            FieldKind.Object or FieldKind.Objects when field.Object is { } obj => [obj],
            FieldKind.Component or FieldKind.Components or FieldKind.RichText => field.Components.Where(seen.Add).Select(schema.FindType).OfType<IFieldSet>(),
            _ => [],
        };
        return inner.Any(set => set.Fields.Any(f => f.Retired || HoldsRetired(schema, f, seen)));
    }

    private static void CarryValue(ContentSchema schema, FieldSchema field, JsonNode written, JsonNode? held)
    {
        switch (field.Kind)
        {
            case FieldKind.Object when field.Object is { } obj && written is JsonObject w && held is JsonObject h:
                CarryFields(schema, obj, w, h);
                break;
            case FieldKind.Component:
                CarryItem(schema, field, written, held);
                break;
            case FieldKind.Objects or FieldKind.Components when written is JsonArray w && held is JsonArray h:
                foreach (var entry in w.OfType<JsonObject>())
                {
                    CarryItem(schema, field, entry, Keyed(h.OfType<JsonObject>(), entry));
                }
                break;
            case FieldKind.RichText when written is JsonObject w && held is JsonObject h:
                var before = ValueWalker.RichTextComponents(h, "").Select(c => c.Attrs).ToList();
                foreach (var (attrs, _, _) in ValueWalker.RichTextComponents(w, ""))
                {
                    CarryItem(schema, field, attrs, Keyed(before, attrs));
                }
                break;
        }
    }

    private static JsonObject? Keyed(IEnumerable<JsonObject> items, JsonObject item) =>
        (string?)item["key"] is { } key ? items.FirstOrDefault(i => (string?)i["key"] == key) : null;

    /// <summary>An item of a list of objects, or a component (list, single or rich-text) of the same key and type, written whole.</summary>
    private static void CarryItem(ContentSchema schema, FieldSchema field, JsonNode written, JsonNode? held)
    {
        if (written is not JsonObject w || held is not JsonObject h || w["fields"] is not JsonObject wf || h["fields"] is not JsonObject hf
            || (string?)w["key"] != (string?)h["key"])
        {
            return;
        }
        var type = (string?)(w["componentType"] ?? w["type"]);
        IFieldSet? set = field.Kind is FieldKind.Objects ? field.Object
            : type is not null && type == (string?)(h["componentType"] ?? h["type"]) ? schema.FindType(type) : null;
        if (set is not null)
        {
            CarryFields(schema, set, wf, hf);
        }
    }

    private static void CarryFields(ContentSchema schema, IFieldSet set, JsonObject written, JsonObject held)
    {
        foreach (var field in set.Fields)
        {
            if (field.Retired)
            {
                if (IsEmpty(field, written[field.Key]) && held[field.Key] is { } value && !IsEmpty(field, value))
                {
                    written[field.Key] = value.DeepClone();
                }
            }
            else if (written[field.Key] is { } inner)
            {
                CarryValue(schema, field, inner, held[field.Key]);
            }
        }
    }

    private static bool IsEmpty(FieldSchema field, JsonNode? value) => value is null || JsonNode.DeepEquals(value, field.CreateDefault());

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
            case FieldKind.RichText when value is JsonObject doc:
                foreach (var (attrs, _, _) in ValueWalker.RichTextComponents(doc, ""))
                {
                    Visit(attrs);
                }
                break;
        }

        void Visit(JsonObject component)
        {
            if (component["fields"] is JsonObject fields && (string?)(component["componentType"] ?? component["type"]) is { } type && schema.FindType(type) is { } set)
            {
                visit(set, fields);
            }
        }
    }
}
