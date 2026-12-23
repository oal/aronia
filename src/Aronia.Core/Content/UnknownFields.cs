using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Schema;

namespace Aronia.Content;

/// <summary>
/// Nested fields only the applied model has, in what a host on an older one writes
/// (docs/spec/04-schema.md#applying-plans): inside plain objects, items of lists and components, rich text's included. A
/// value sent back as it was read holds them, and is accepted while they are what the entry holds for the same object, or
/// the item with the same key and type; one that leaves them out keeps them. A host on the applied model has none.
/// </summary>
internal sealed class UnknownFields
{
    private delegate void Visit(IFieldSet set, JsonObject fields, IReadOnlyList<JsonObject?> held, string address);

    private readonly ContentSchema _schema;
    private readonly ContentTypeSchema _type;
    private readonly JsonObject[] _sources;
    private readonly ItemPositions _positions = new();
    private readonly Dictionary<(int Source, bool Invariant), Dictionary<(string Key, string Type), JsonObject>> _items = [];
    private readonly Dictionary<string, List<(string Key, JsonNode? Value)>> _taken = new(StringComparer.Ordinal);

    private UnknownFields(ContentSchema schema, ContentTypeSchema type, JsonObject[] sources)
    {
        _schema = schema;
        _type = type;
        _sources = sources;
    }

    /// <summary>
    /// For a write over <paramref name="current"/>, the entry's values; null on a host whose model is the applied one.
    /// <paramref name="stored"/> is what the written values were copied from, where that isn't the entry as it is: a version
    /// being restored, the entry a copy is of.
    /// </summary>
    public static UnknownFields? For(ContentSchema schema, ContentTypeSchema type, JsonObject current, JsonObject? stored) =>
        schema.Applied is null ? null : new UnknownFields(schema, type, stored is null ? [current] : [current, stored]);

    /// <summary>Whether <paramref name="key"/> in a nested set's values is of a field this model doesn't have (an earlier or a pruned key isn't).</summary>
    public static bool IsUnknown(IFieldSet set, string key) => set.FindField(key) is null && !set.Fields.Any(f => f.ReadKeys.Contains(key)) && set switch
    {
        ContentTypeSchema type => !type.IsPrunedKey(key),
        ObjectSchema obj => !obj.PrunedKeys.Contains(key),
        _ => true,
    };

    /// <summary>The applied model's fields that values under <paramref name="key"/> of a nested set belong to.</summary>
    public static IEnumerable<FieldSchema> AppliedFields(IFieldSet set, string key) => (set switch
    {
        ContentTypeSchema type => type.Applied is { } applied ? [applied] : [],
        ObjectSchema obj => obj.Applied,
        _ => (IReadOnlyList<IFieldSet>)[],
    }).Select(s => s.FindField(key) ?? s.Fields.FirstOrDefault(f => f.ReadKeys.Contains(key))).OfType<FieldSchema>();

    /// <summary>
    /// A given value without the unknown keys whose values are what the entry holds there: the rest is normalised, and
    /// <see cref="Carry"/> puts them back. Any other unknown key stays, and is refused as one.
    /// </summary>
    public JsonNode? Take(string path, FieldSchema field, IReadOnlyList<PathSegment> segments, JsonNode? value)
    {
        if (value is not (JsonObject or JsonArray) || !Nests(field))
        {
            return value;
        }
        var copy = value.DeepClone();
        Walk(field, copy, [.. _sources.Select(s => RetiredFields.At(s, segments, _positions))], path, segments, (set, fields, held, address) =>
        {
            foreach (var key in fields.Select(p => p.Key).Where(k => IsUnknown(set, k)).ToList())
            {
                var given = fields[key];
                if (held.Any(h => h is not null && h.TryGetPropertyValue(key, out var stored) && JsonNode.DeepEquals(given, stored)))
                {
                    fields.Remove(key);
                    if (!_taken.TryGetValue(address, out var taken))
                    {
                        _taken[address] = taken = [];
                    }
                    taken.Add((key, given));
                }
            }
        });
        return copy;
    }

    /// <summary>Puts unknown fields into the prepared changes: those the given values had, then those the entry holds and they leave out.</summary>
    public void Carry(IEnumerable<PreparedChange> changes)
    {
        foreach (var change in changes)
        {
            if (change.Unset || change.Value is not (JsonObject or JsonArray) || change.Schema is not { } field || !Nests(field))
            {
                continue;
            }
            Walk(field, change.Value, [RetiredFields.At(_sources[0], change.Segments, _positions)], change.Path, change.Segments, (set, fields, held, address) =>
            {
                foreach (var (key, value) in _taken.GetValueOrDefault(address) ?? [])
                {
                    Put(set, fields, key, value);
                }
                foreach (var (key, value) in held[0] ?? [])
                {
                    if (IsUnknown(set, key))
                    {
                        Put(set, fields, key, value);
                    }
                }
            });
        }
    }

    /// <summary>Removes the unknown fields the applied model has retired, as <see cref="RetiredFields.Strip"/> does this model's.</summary>
    public static void StripRetired(ContentSchema schema, ContentTypeSchema type, JsonObject values)
    {
        if (schema.Applied is null)
        {
            return;
        }
        var walk = new UnknownFields(schema, type, []);
        foreach (var field in type.Fields)
        {
            walk.Walk(field, values[field.Key], [], field.Key, null, (set, fields, _, _) =>
            {
                foreach (var key in fields.Select(p => p.Key).Where(k => IsUnknown(set, k) && AppliedFields(set, k).Any(f => f.Retired)).ToList())
                {
                    fields.Remove(key);
                }
            });
        }
    }

    private static void Put(IFieldSet set, JsonObject fields, string key, JsonNode? value)
    {
        // A field of this model that the applied one renamed to the key: what is written to it is the value.
        if (fields.ContainsKey(key) || AppliedFields(set, key).SelectMany(f => f.ReadKeys).Select(set.FindField).OfType<FieldSchema>()
            .Any(f => fields[f.Key] is { } own && !JsonNode.DeepEquals(own, f.CreateDefault())))
        {
            return;
        }
        fields[key] = value?.DeepClone();
    }

    private static bool Nests(FieldSchema field) => field.Kind is FieldKind.Object or FieldKind.Objects or FieldKind.Component or FieldKind.Components ||
        (field.Kind == FieldKind.RichText && field.Components.Count > 0);

    /// <summary>
    /// Every object of nested fields in a value, outermost first, with the same object in each value beside it and an address that
    /// is the same before and after the value is normalised. Takes any JSON: what has another shape is left for the normaliser.
    /// </summary>
    private void Walk(FieldSchema field, JsonNode? value, IReadOnlyList<JsonNode?> held, string address, IReadOnlyList<PathSegment>? segments, Visit visit)
    {
        var invariant = segments is null || _type.FindField(segments[0].Field!) is not { Localized: true };
        if (segments is not null && segments[^1].Key is not null)
        {
            Item(field, value, held);
        }
        else
        {
            Value(field, value, held, address);
        }

        void Value(FieldSchema f, JsonNode? v, IReadOnlyList<JsonNode?> beside, string at)
        {
            switch (f.Kind)
            {
                case FieldKind.Object when f.Object is { } obj && v is JsonObject o:
                    Fields(obj, o, [.. beside.Select(h => h as JsonObject)], at);
                    break;
                case FieldKind.Component:
                    Item(f, v, beside, at);
                    break;
                case FieldKind.Objects or FieldKind.Components when v is JsonArray items:
                    var lists = beside.Select(h => (h as JsonArray)?.ToList()).ToList();
                    for (var i = 0; i < items.Count; i++)
                    {
                        Item(f, items[i], [.. lists.Select(l => Beside(l, items[i], i))], $"{at}/{i}");
                    }
                    break;
                case FieldKind.RichText when f.Components.Count > 0:
                    var nodes = ComponentsOf(v);
                    var documents = beside.Select(ComponentsOf).ToList();
                    for (var i = 0; i < nodes.Count; i++)
                    {
                        Item(f, nodes[i], [.. documents.Select(d => Beside(d, nodes[i], i))], $"{at}/{i}");
                    }
                    break;
            }
        }

        void Item(FieldSchema f, JsonNode? v, IReadOnlyList<JsonNode?> beside, string? at = null)
        {
            if (v is not JsonObject item || IsShared(item) || SetOf(f, item) is not { } set || item["fields"] is not JsonObject fields)
            {
                return;
            }
            var key = Text(item["key"]);
            var found = beside.Select((h, source) =>
                h is JsonObject there && SetOf(f, there) == set && (key is null || Text(there["key"]) == key) ? there["fields"] as JsonObject
                : key is null ? null
                // Moved here from another list of the part: still the same item.
                : Items(source, invariant).GetValueOrDefault((key, Name(set)))).ToList();
            Fields(set, fields, found, at ?? address);
        }

        void Fields(IFieldSet set, JsonObject fields, IReadOnlyList<JsonObject?> beside, string at)
        {
            visit(set, fields, beside, at);
            foreach (var inner in set.Fields.Where(Nests))
            {
                if (fields[inner.Key] is { } value)
                {
                    Value(inner, value, [.. beside.Select(h => inner.TryRead(h, out var v) ? v : null)], $"{at}.{inner.Key}");
                }
            }
        }
    }

    /// <summary>The item of a held list that is the given one: by its key, or by its place when it has none.</summary>
    private static JsonNode? Beside(List<JsonNode?>? held, JsonNode? item, int index) => held is null ? null
        : Text((item as JsonObject)?["key"]) is { } key ? held.Find(h => Text((h as JsonObject)?["key"]) == key)
        : index < held.Count ? held[index] : null;

    private Dictionary<(string Key, string Type), JsonObject> Items(int source, bool invariant)
    {
        if (_items.TryGetValue((source, invariant), out var items))
        {
            return items;
        }
        items = [];
        foreach (var field in _type.Part(invariant || !_type.HasVariants).Fields)
        {
            Collect(field, _sources[source][field.Key]);
        }
        return _items[(source, invariant)] = items;

        void Collect(FieldSchema field, JsonNode? value)
        {
            IEnumerable<JsonNode?> found = field.Kind switch
            {
                FieldKind.Object => [new JsonObject { ["fields"] = value?.DeepClone() }],
                FieldKind.Component => [value],
                FieldKind.Objects or FieldKind.Components => value as JsonArray ?? [],
                FieldKind.RichText => ComponentsOf(value),
                _ => [],
            };
            foreach (var item in found.OfType<JsonObject>())
            {
                if ((field.Kind == FieldKind.Object ? field.Object : SetOf(field, item)) is { } set && item["fields"] is JsonObject fields)
                {
                    if (Text(item["key"]) is { } key)
                    {
                        items.TryAdd((key, Name(set)), fields);
                    }
                    foreach (var inner in set.Fields.Where(Nests))
                    {
                        Collect(inner, inner.TryRead(fields, out var v) ? v : null);
                    }
                }
            }
        }
    }

    private static string Name(IFieldSet set) => set is ObjectSchema obj ? "object " + obj.Name : ((ContentTypeSchema)set).Key;

    private IFieldSet? SetOf(FieldSchema field, JsonObject item) => field.Kind == FieldKind.Objects ? field.Object
        : (Text(item["componentType"]) ?? Text(item["type"])) is { } type && _schema.FindTypeOrAlias(type) is { IsComponent: true } component ? component : null;

    private static bool IsShared(JsonObject item) => (item["ref"] ?? (item["sys"] as JsonObject)?["ref"]) is not null;

    private static List<JsonNode?> ComponentsOf(JsonNode? document) =>
        [.. ((document as JsonObject)?["content"] as JsonArray ?? []).OfType<JsonObject>().Where(n => Text(n["type"]) == "component").Select(n => n["attrs"])];

    private static string? Text(JsonNode? node) => node is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;
}
