using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Schema;

namespace Aronia.Content;

/// <summary>
/// The differ behind every list of <see cref="FieldChange"/>s (changeset diffs, write and publish results): what changed
/// between two values, by path, per component. A list of keyed items (components, plain objects) is compared by key: an
/// inserted item is <c>sections[k:7Hq2]</c> with <c>before</c> null, a removed one the same path with <c>after</c> null,
/// an item on both sides is compared field by field (<c>sections[k:7Hq2].headline</c>, as deep as it goes), and unless
/// the list after is the list before with its removed items dropped and its new items appended at the end (items moved,
/// or inserted anywhere but the end), <c>sections#order</c> carries the list's items (<c>{ key, type }</c>) before and
/// after, so where an inserted item lands is always known. A single component or plain object is compared field by field too (<c>seo.title</c>). Everything
/// else (scalars, references, rich text, assets, lists without keys) is one change of the whole value. A change of or
/// inside a component names that component's type (<see cref="FieldChange.Component"/>): the innermost keyed item or
/// component its path names, none when that is a plain object. Merging and conflicts stay per top-level field; this only
/// says what changed.
/// </summary>
public static class FieldChanges
{
    /// <summary>The suffix of a keyed list's order change: <c>sections#order</c>.</summary>
    public const string OrderSuffix = "#order";

    /// <summary>
    /// The changes of <paramref name="fields"/> (top-level keys of <paramref name="set"/>) from <paramref name="before"/>
    /// to <paramref name="after"/>. A null <paramref name="before"/> (a part never published) reports each field whole.
    /// </summary>
    public static List<FieldChange> Between(IFieldSet set, JsonObject? before, JsonObject after, IEnumerable<string> fields)
    {
        var changes = new List<FieldChange>();
        foreach (var key in fields)
        {
            var field = set.FindField(key);
            if (before is null || field is null)
            {
                changes.Add(new FieldChange(key, before?[key]?.DeepClone(), after[key]?.DeepClone()));
                continue;
            }
            Value(field, key, before[key], after[key], changes, null);
        }
        return changes;
    }

    /// <summary>
    /// Adds the changes between two values of <paramref name="field"/> at <paramref name="path"/> to <paramref name="into"/>.
    /// With <paramref name="item"/>, the values are one item of the field's list (the path ends in <c>[k:KEY]</c>);
    /// <paramref name="component"/> is the type of the component the path is inside, if any.
    /// </summary>
    public static void Of(FieldSchema field, string path, JsonNode? before, JsonNode? after, bool item, List<FieldChange> into, string? component = null)
    {
        if (item)
        {
            Item(field, path, before, after, into, component);
        }
        else
        {
            Value(field, path, before, after, into, component);
        }
    }

    private static void Value(FieldSchema field, string path, JsonNode? before, JsonNode? after, List<FieldChange> into, string? component)
    {
        if (JsonNode.DeepEquals(before, after))
        {
            return;
        }
        var count = into.Count;
        switch (field.Kind)
        {
            case FieldKind.Components or FieldKind.Objects when before is JsonArray from && after is JsonArray to:
                if (!List(field, path, from, to, into, component))
                {
                    into.RemoveRange(count, into.Count - count);
                }
                break;
            case FieldKind.Component when before is JsonObject && after is JsonObject:
                Item(field, path, before, after, into, component);
                break;
            case FieldKind.Object when before is JsonObject from && after is JsonObject to && field.Object is { } inner:
                Fields(inner, path, from, to, into, component);
                break;
        }
        if (into.Count == count)
        {
            // Not comparable part by part (null on one side, another shape, keys missing), or the difference is outside
            // the fields the schema knows: the whole value.
            into.Add(new FieldChange(path, before?.DeepClone(), after?.DeepClone()) { Component = field.Kind == FieldKind.Component ? TypeOf(before, after) ?? component : component });
        }
    }

    /// <summary>A keyed list compared by key; false when its items can't be told apart by key (the caller reports it whole).</summary>
    private static bool List(FieldSchema field, string path, JsonArray before, JsonArray after, List<FieldChange> into, string? component)
    {
        if (Keyed(before) is not { } from || Keyed(after) is not { } to)
        {
            return false;
        }
        foreach (var (key, item) in from.Where(p => !to.ContainsKey(p.Key)).Select(p => (p.Key, p.Value.Item)))
        {
            into.Add(new FieldChange(ItemPath(path, key), item.DeepClone(), null) { Component = field.Kind == FieldKind.Objects ? null : TypeOf(item, null) ?? component });
        }
        foreach (var (key, (_, item)) in to.OrderBy(p => p.Value.Index))
        {
            if (from.TryGetValue(key, out var old))
            {
                Item(field, ItemPath(path, key), old.Item, item, into, component);
            }
            else
            {
                into.Add(new FieldChange(ItemPath(path, key), null, item.DeepClone()) { Component = field.Kind == FieldKind.Objects ? null : TypeOf(item, null) ?? component });
            }
        }
        // The order is reported unless the list is the old one with removed items dropped and new ones appended at the
        // end: a moved item, or one inserted anywhere but the end, changes where the items are.
        var expected = Order(before).Where(to.ContainsKey).Concat(Order(after).Where(k => !from.ContainsKey(k)));
        if (!expected.SequenceEqual(Order(after), StringComparer.Ordinal))
        {
            into.Add(new FieldChange(path + OrderSuffix, Summary(before), Summary(after)) { Component = component });
        }
        return true;

        static IEnumerable<string> Order(JsonArray list) => list.Select(i => (string)i!["key"]!);

        static JsonArray Summary(JsonArray list) => new([.. list.Select(i =>
        {
            var entry = new JsonObject { ["key"] = i!["key"]!.DeepClone() };
            if (i["type"] is JsonValue type)
            {
                entry["type"] = type.DeepClone();
            }
            return (JsonNode)entry;
        })]);
    }

    /// <summary>The items of a list by key, or null when an item has no string key or two share one.</summary>
    private static Dictionary<string, (int Index, JsonObject Item)>? Keyed(JsonArray list)
    {
        var items = new Dictionary<string, (int, JsonObject)>(StringComparer.Ordinal);
        for (var i = 0; i < list.Count; i++)
        {
            if (list[i] is not JsonObject item || item["key"] is not JsonValue key || key.GetValueKind() != JsonValueKind.String ||
                !items.TryAdd(key.GetValue<string>(), (i, item)))
            {
                return null;
            }
        }
        return items;
    }

    /// <summary>One item of a list (or a single component): field by field when both sides hold the same kind of item, else whole.</summary>
    private static void Item(FieldSchema field, string path, JsonNode? before, JsonNode? after, List<FieldChange> into, string? component)
    {
        if (JsonNode.DeepEquals(before, after))
        {
            return;
        }
        var count = into.Count;
        // The changes of and in an item name its type: a component's, none for a plain object (the innermost item counts).
        var holder = field.Kind == FieldKind.Objects ? null : TypeOf(before, after) ?? component;
        if (before is JsonObject from && after is JsonObject to && from["fields"] is JsonObject fromFields && to["fields"] is JsonObject toFields &&
            Inner(field, from, to) is { } inner && SameApartFromFields(from, to))
        {
            Fields(inner, path, fromFields, toFields, into, holder);
        }
        if (into.Count == count)
        {
            into.Add(new FieldChange(path, before?.DeepClone(), after?.DeepClone()) { Component = holder });
        }
    }

    /// <summary>A component's type: the side after's, else before's (null for plain objects).</summary>
    private static string? TypeOf(JsonNode? before, JsonNode? after) =>
        (after as JsonObject)?["type"] is JsonValue a && a.GetValueKind() == JsonValueKind.String ? a.GetValue<string>()
        : (before as JsonObject)?["type"] is JsonValue b && b.GetValueKind() == JsonValueKind.String ? b.GetValue<string>()
        : null;

    /// <summary>
    /// The fields an item holds when both sides can be compared field by field: a plain object's, or an embedded
    /// component's of one type (a shared component's fields belong to its own entry; a changed type is a new component).
    /// </summary>
    private static IFieldSet? Inner(FieldSchema field, JsonObject before, JsonObject after)
    {
        if (field.Kind == FieldKind.Objects)
        {
            return field.Object;
        }
        if (Shared(before) || Shared(after) || (string?)before["type"] is not { } type || (string?)after["type"] != type)
        {
            return null;
        }
        return field.Schema?.FindType(type);

        static bool Shared(JsonObject item) => item.ContainsKey("ref") || item["sys"]?["ref"] is JsonValue;
    }

    /// <summary>Whether two items agree on everything but their fields (key, type and anything else stored beside them).</summary>
    private static bool SameApartFromFields(JsonObject before, JsonObject after) =>
        before.Count == after.Count && before.All(p => p.Key == "fields" || (after.TryGetPropertyValue(p.Key, out var other) && JsonNode.DeepEquals(p.Value, other)));

    private static void Fields(IFieldSet set, string path, JsonObject before, JsonObject after, List<FieldChange> into, string? component)
    {
        var count = into.Count;
        foreach (var field in set.Fields)
        {
            Value(field, path + "." + field.Key, before[field.Key], after[field.Key], into, component);
        }
        // A value under a key the schema doesn't know changed (a newer replica's field): the caller reports the whole value.
        if (into.Count == count)
        {
            return;
        }
        if (before.Concat(after).Any(p => set.FindField(p.Key) is null &&
            !JsonNode.DeepEquals(before.TryGetPropertyValue(p.Key, out var b) ? b : null, after.TryGetPropertyValue(p.Key, out var a) ? a : null)))
        {
            into.RemoveRange(count, into.Count - count);
        }
    }

    private static string ItemPath(string path, string key) => $"{path}[k:{key}]";
}
