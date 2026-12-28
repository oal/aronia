using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Problems;
using Aronia.Schema;

namespace Aronia.Operations.Entries;

/// <summary>
/// List operations of a field patch (insert, move, remove by key), turned into a <c>set</c> of the whole list at its
/// path, so every rule a set follows (normalisation, new keys, references, merging, conflicts) holds for them too.
/// </summary>
/// <remarks>
/// Ops apply after <c>set</c>: a set inside an item of the list (<c>sections[k:a].headline</c>) is applied on top of the
/// list the ops make (<see cref="Drafts.Prepare"/> puts outer paths first), so it moves with its item, and one inside an
/// item an op removes is refused (<c>badPath</c>) rather than lost. A list set whole, unset, or inside a value set whole
/// can't also be changed by ops.
/// </remarks>
internal static class FieldOps
{
    public static JsonObject? Apply(ContentTypeSchema type, JsonObject current, JsonObject? set, IReadOnlyList<FieldOp>? ops, IReadOnlyList<string>? unset = null)
    {
        if (ops is not { Count: > 0 })
        {
            return set;
        }
        // The paths the patch also writes, in its order: a refusal names the first.
        var written = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var path in (set?.Select(p => p.Key) ?? []).Concat(unset ?? []))
        {
            written.TryAdd(path, written.Count);
        }
        var paths = new HashSet<string>(written.Keys, StringComparer.Ordinal);
        var taken = Keys(current);
        if (set is not null)
        {
            taken.UnionWith(Keys(set));
        }
        foreach (var op in ops)
        {
            taken.UnionWith(Keys(op.Value));
        }
        var positions = new ItemPositions();
        var lists = new List<(string Path, OpList List)>();
        var byPath = new Dictionary<string, OpList>(StringComparer.Ordinal);
        for (var i = 0; i < ops.Count; i++)
        {
            var op = ops[i];
            var pointer = $"/ops/{i}";
            if (!byPath.TryGetValue(op.Path, out var list))
            {
                if (paths.Contains(op.Path))
                {
                    throw Fail.Usage(UsageReason.BadPath, $"'{op.Path}' is both set and changed by an op.", "Set the list whole, or change it with ops, not both.",
                        [new ProblemError($"{pointer}/path", "badPath", "also in set")]);
                }
                if (Drafts.Outers(op.Path, paths).MinBy(p => written[p]) is { } outer)
                {
                    throw Fail.Usage(UsageReason.BadPath, $"'{op.Path}' is inside '{outer}', which the patch also writes whole.",
                        $"Send '{outer}' with the list as it should be, or change the list with ops and leave '{outer}' out.",
                        [new ProblemError($"{pointer}/path", "badPath", $"inside '{outer}', also written")]);
                }
                var (items, keyed) = Read(type, current, op.Path, pointer, positions);
                byPath[op.Path] = list = new OpList(items, taken, keyed);
                lists.Add((op.Path, list));
            }
            list.Apply(op, pointer);
        }
        var result = (JsonObject?)set?.DeepClone() ?? [];
        foreach (var (path, list) in lists)
        {
            result[path] = list.ToArray();
        }
        return result;
    }

    /// <summary>
    /// The list at a path: a top-level field, an object's field, or a field of a component (an item found by key, or a
    /// single <c>component</c> field's value, whose fields are under <c>fields</c> as an item's are).
    /// </summary>
    private static (JsonArray List, bool Keyed) Read(ContentTypeSchema type, JsonObject current, string path, string pointer, ItemPositions positions)
    {
        JsonNode? node = current;
        IFieldSet? fields = type;
        FieldSchema? target = null;
        var segments = Segments(path).ToList();
        for (var i = 0; i < segments.Count; i++)
        {
            var segment = segments[i];
            var field = fields?.FindField(segment.Field);
            target = field;
            if (segment.Key is { } key)
            {
                var item = (node as JsonObject)?[segment.Field] is JsonArray items
                    ? positions.Item(items, key)
                        ?? throw Fail.NotFound(NotFoundReason.Component, $"'{segment.Field}' has no item with the key '{key}'.", "Read the entry and use a key it returns.")
                    : null;
                node = item?["fields"];
                fields = field?.Kind == FieldKind.Objects ? field.Object : TypeOf(type, item);
                continue;
            }
            node = (node as JsonObject)?[segment.Field];
            if (field?.Kind == FieldKind.Component && i < segments.Count - 1)
            {
                // A single component: its fields are under "fields".
                var component = node as JsonObject;
                node = component?["fields"];
                fields = TypeOf(type, component);
            }
            else
            {
                fields = field?.Kind == FieldKind.Object ? field.Object : null;
            }
        }
        var top = EntryWrites.TopField(path);
        if (type.FindField(top) is null)
        {
            throw Fail.Usage(UsageReason.UnknownField, $"'{type.Key}' has no field '{top}'.", errors: [new ProblemError($"{pointer}/path", "unknownField", $"no field '{top}'")]);
        }
        return (node switch
        {
            JsonArray array => (JsonArray)array.DeepClone(),
            null => [],
            _ => throw Fail.Usage(UsageReason.BadPath, $"'{path}' isn't a list.", "Ops change component lists and lists of plain objects.",
                [new ProblemError($"{pointer}/path", "badPath", "not a list")]),
        }, target?.Kind is FieldKind.Components or FieldKind.Objects);
    }

    /// <summary>
    /// A list while ops change it: linked, with its items found by key, so an op costs as little in a long list as in a
    /// short one. Keys are unique in what is stored, and an insert can't take one the list has.
    /// </summary>
    private sealed class OpList
    {
        private readonly LinkedList<JsonNode?> _items;
        private readonly Dictionary<string, LinkedListNode<JsonNode?>> _byKey = new(StringComparer.Ordinal);
        private readonly HashSet<string> _taken;
        private readonly bool _keyed;

        public OpList(JsonArray list, HashSet<string> taken, bool keyed)
        {
            _taken = taken;
            _keyed = keyed;
            _items = new LinkedList<JsonNode?>(list);
            // Its items go into another array in the end, so they leave this one.
            list.Clear();
            for (var node = _items.First; node is not null; node = node.Next)
            {
                if (ItemPositions.KeyOf(node.Value) is { } key)
                {
                    _byKey.TryAdd(key, node);
                }
            }
        }

        public JsonArray ToArray() => new([.. _items]);

        public void Apply(FieldOp op, string pointer)
        {
            switch (op.Op)
            {
                case "insert":
                {
                    var value = op.Value!.DeepClone();
                    var key = ItemPositions.KeyOf(value);
                    if (_keyed && key is null && value is JsonObject inserted && inserted["key"] is null)
                    {
                        key = ComponentKeys.NewKey(_taken);
                        inserted["key"] = key;
                    }
                    if (key is not null && _byKey.ContainsKey(key))
                    {
                        throw Fail.Usage(UsageReason.BadInput, $"'{op.Path}' already has an item with the key '{key}'.", "Leave the key out to get a new one.",
                            [new ProblemError($"{pointer}/value/key", "badInput", "key taken")]);
                    }
                    var node = new LinkedListNode<JsonNode?>(value);
                    Place(node, op);
                    if (key is not null)
                    {
                        _byKey[key] = node;
                    }
                    break;
                }
                case "move":
                {
                    // Taken out first: an item can't be placed beside itself.
                    var node = Take(op);
                    Place(node, op);
                    _byKey[op.Key!] = node;
                    break;
                }
                default:
                    Take(op);
                    break;
            }
        }

        private LinkedListNode<JsonNode?> Take(FieldOp op)
        {
            var node = Find(op.Key!, "key", op);
            _items.Remove(node);
            _byKey.Remove(op.Key!);
            return node;
        }

        private void Place(LinkedListNode<JsonNode?> node, FieldOp op)
        {
            if (op.After is { } after)
            {
                _items.AddAfter(Find(after, "after", op), node);
            }
            else if (op.Before is { } before)
            {
                _items.AddBefore(Find(before, "before", op), node);
            }
            else
            {
                _items.AddLast(node);
            }
        }

        private LinkedListNode<JsonNode?> Find(string key, string what, FieldOp op) =>
            _byKey.TryGetValue(key, out var node) ? node
                : throw Fail.NotFound(NotFoundReason.Component, $"'{op.Path}' has no item with the key '{key}' ({what}).", "Read the entry and use a key it returns.");
    }

    private static HashSet<string> Keys(JsonNode? node)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        Walk(node);
        return keys;

        void Walk(JsonNode? value)
        {
            switch (value)
            {
                case JsonObject obj:
                    if (obj["key"] is JsonValue key && key.GetValueKind() == System.Text.Json.JsonValueKind.String)
                    {
                        keys.Add(key.GetValue<string>());
                    }
                    foreach (var (_, child) in obj)
                    {
                        Walk(child);
                    }
                    break;
                case JsonArray array:
                    foreach (var child in array)
                    {
                        Walk(child);
                    }
                    break;
            }
        }
    }

    private static IFieldSet? TypeOf(ContentTypeSchema type, JsonObject? component) =>
        component?["type"] is JsonValue t && t.GetValueKind() == System.Text.Json.JsonValueKind.String ? type.Schema?.FindType(t.GetValue<string>()) : null;

    private static IEnumerable<(string Field, string? Key)> Segments(string path)
    {
        foreach (var part in path.Split('.'))
        {
            var bracket = part.IndexOf("[k:", StringComparison.Ordinal);
            yield return bracket < 0 ? (part, null) : (part[..bracket], part[(bracket + 3)..].TrimEnd(']'));
        }
    }

    /// <summary>Where a component with a key is in an entry's view: its path (<c>sections[k:7Hq2]</c>) and its value.</summary>
    public static (string Path, JsonObject Component)? FindComponent(ContentTypeSchema type, JsonObject view, string key)
    {
        var found = FindComponentIn(type, view, key);
        return found is { } match ? (match.Path, match.Component) : null;
    }

    /// <summary>As <see cref="FindComponent"/>, and whether the component is in a matched list or a matched item (so a
    /// shared reference it takes is the same in every language).</summary>
    public static (string Path, JsonObject Component, bool Matched)? FindComponentIn(ContentTypeSchema type, JsonObject view, string key)
    {
        (string, JsonObject, bool)? Search(IFieldSet set, JsonObject values, string prefix, int depth, MatchedContext context)
        {
            if (depth > 6)
            {
                return null;
            }
            foreach (var field in set.Fields)
            {
                var childContext = field.ChildContext(context);
                if (field.Kind is FieldKind.Component or FieldKind.Components)
                {
                    var items = values[field.Key] switch
                    {
                        JsonArray array => array.OfType<JsonObject>(),
                        JsonObject single => [single],
                        _ => [],
                    };
                    foreach (var component in items)
                    {
                        var path = field.Kind == FieldKind.Components ? $"{prefix}{field.Key}[k:{component["key"]}]" : $"{prefix}{field.Key}";
                        if ((string?)component["key"] == key)
                        {
                            return (path, component, field.IsMatchedList(context) || context == MatchedContext.MatchedItem);
                        }
                        if (component["fields"] is JsonObject fields && field.Schema?.FindType((string?)component["type"] ?? "") is { } componentType &&
                            Search(componentType, fields, path + ".", depth + 1, childContext) is { } nested)
                        {
                            return nested;
                        }
                    }
                }
                else if (field.Kind == FieldKind.Object && field.Object is { } objectSchema && values[field.Key] is JsonObject objectValue &&
                    Search(objectSchema, objectValue, prefix + field.Key + ".", depth + 1, childContext) is { } inObject)
                {
                    return inObject;
                }
                else if (field.Kind == FieldKind.Objects && field.Object is { } itemSchema && values[field.Key] is JsonArray objectItems)
                {
                    foreach (var item in objectItems.OfType<JsonObject>())
                    {
                        if (item["fields"] is JsonObject itemFields &&
                            Search(itemSchema, itemFields, $"{prefix}{field.Key}[k:{item["key"]}].", depth + 1, childContext) is { } inItem)
                        {
                            return inItem;
                        }
                    }
                }
            }
            return null;
        }
        return Search(type, view, "", 0, MatchedContext.Entry);
    }
}
