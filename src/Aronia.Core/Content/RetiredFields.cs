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
        var positions = new ItemPositions();
        foreach (var change in changes)
        {
            if (change.Unset || change.Value is not (JsonObject or JsonArray) || change.Schema is not { } field || !HoldsRetired(schema, field, []))
            {
                continue;
            }
            Beside(schema, field, change.Value, At(current, change.Segments, positions), change.Segments[^1].Key is not null, (set, written, held) => CarryInto(schema, set, written, held));
        }
    }

    /// <summary>The value a path's segments reach in <paramref name="root"/>, or null where nothing matches (a new item).</summary>
    internal static JsonNode? At(JsonObject root, IReadOnlyList<PathSegment> segments, ItemPositions positions)
    {
        JsonNode? node = root;
        for (var i = 0; i < segments.Count && node is not null; i++)
        {
            var segment = segments[i];
            if (segment.Key is { } key)
            {
                node = node is JsonArray list ? positions.Item(list, key) : null;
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

    /// <summary>
    /// A copy of <paramref name="values"/> with only the retired fields that <paramref name="reads"/> can't read left
    /// out: each is left out or kept whole, with the retired fields inside it. Null when there are no retired values, or when the values still
    /// can't be read with every retired field out (so what can't be read is outside them).
    /// </summary>
    public static JsonObject? WithoutUnreadable(ContentSchema schema, IFieldSet type, JsonObject values, Func<JsonObject, bool> reads)
    {
        var copy = (JsonObject)values.DeepClone();
        var retired = new List<(JsonObject Fields, string Key, JsonNode Value)>();
        Collect(schema, type, copy, retired);
        if (retired.Count == 0)
        {
            return null;
        }
        Strip(schema, type, copy);
        if (!reads(copy))
        {
            return null;
        }
        foreach (var (fields, key, value) in retired)
        {
            fields[key] = value.DeepClone();
            if (!reads(copy))
            {
                fields.Remove(key);
            }
        }
        return copy;
    }

    private static void Collect(ContentSchema schema, IFieldSet type, JsonObject values, List<(JsonObject Fields, string Key, JsonNode Value)> retired)
    {
        foreach (var field in type.Fields)
        {
            if (!values.TryGetPropertyValue(field.Key, out var value) || value is null)
            {
                continue;
            }
            if (field.Retired)
            {
                retired.Add((values, field.Key, value.DeepClone()));
                continue;
            }
            Walk(schema, field, value, (set, fields) => Collect(schema, set, fields, retired));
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

    /// <summary>
    /// Calls <paramref name="visit"/> with each object of fields directly under a written value (<paramref name="item"/>: an
    /// item of the field's list) and the one it is in the held value: the same plain object, or the item, component or
    /// rich-text component with the same key and type. One the held value doesn't have isn't visited.
    /// </summary>
    internal static void Beside(ContentSchema schema, FieldSchema field, JsonNode? written, JsonNode? held, bool item, Action<IFieldSet, JsonObject, JsonObject> visit)
    {
        if (item)
        {
            Item(written, held);
            return;
        }
        switch (field.Kind)
        {
            case FieldKind.Object when field.Object is { } obj && written is JsonObject w && held is JsonObject h:
                visit(obj, w, h);
                break;
            case FieldKind.Component:
                Item(written, held);
                break;
            case FieldKind.Objects or FieldKind.Components when written is JsonArray w && held is JsonArray h:
                var items = Keyed(h.OfType<JsonObject>());
                foreach (var entry in w.OfType<JsonObject>())
                {
                    Item(entry, Find(items, entry));
                }
                break;
            case FieldKind.RichText when written is JsonObject w && held is JsonObject h:
                var before = Keyed(ValueWalker.RichTextComponents(h, "").Select(c => c.Attrs));
                foreach (var (attrs, _, _) in ValueWalker.RichTextComponents(w, ""))
                {
                    Item(attrs, Find(before, attrs));
                }
                break;
        }

        // An item of a list of objects, or a component (list, single or rich-text) of the same key and type.
        void Item(JsonNode? one, JsonNode? other)
        {
            if (one is not JsonObject w || other is not JsonObject h || w["fields"] is not JsonObject wf || h["fields"] is not JsonObject hf
                || (string?)w["key"] != (string?)h["key"])
            {
                return;
            }
            var type = (string?)(w["componentType"] ?? w["type"]);
            IFieldSet? set = field.Kind is FieldKind.Objects ? field.Object
                : type is not null && type == (string?)(h["componentType"] ?? h["type"]) ? schema.FindType(type) : null;
            if (set is not null)
            {
                visit(set, wf, hf);
            }
        }
    }

    /// <summary>Items by their keys (the first with each), so a long list is matched without a search per item.</summary>
    private static Dictionary<string, JsonObject> Keyed(IEnumerable<JsonObject> items)
    {
        var keyed = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            if ((string?)item["key"] is { } key)
            {
                keyed.TryAdd(key, item);
            }
        }
        return keyed;
    }

    private static JsonObject? Find(Dictionary<string, JsonObject> items, JsonObject item) =>
        (string?)item["key"] is { } key ? items.GetValueOrDefault(key) : null;

    private static void CarryInto(ContentSchema schema, IFieldSet set, JsonObject written, JsonObject held)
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
            else
            {
                Beside(schema, field, written[field.Key], held[field.Key], item: false, (inner, w, h) => CarryInto(schema, inner, w, h));
            }
        }
    }

    private static bool IsEmpty(FieldSchema field, JsonNode? value) => value is null || JsonNode.DeepEquals(value, field.CreateDefault());

    /// <summary>Calls <paramref name="visit"/> with each object of fields directly under a value (an object, items, components).</summary>
    internal static void Walk(ContentSchema schema, FieldSchema field, JsonNode value, Action<IFieldSet, JsonObject> visit)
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
