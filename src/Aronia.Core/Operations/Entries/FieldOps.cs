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
        var result = (JsonObject?)set?.DeepClone() ?? [];
        for (var i = 0; i < ops.Count; i++)
        {
            var op = ops[i];
            var pointer = $"/ops/{i}";
            if ((result.ContainsKey(op.Path) && !ops.Take(i).Any(o => o.Path == op.Path)) || unset?.Contains(op.Path, StringComparer.Ordinal) == true)
            {
                throw Fail.Usage(UsageReason.BadPath, $"'{op.Path}' is both set and changed by an op.", "Set the list whole, or change it with ops, not both.",
                    [new ProblemError($"{pointer}/path", "badPath", "also in set")]);
            }
            if ((set?.Select(p => p.Key) ?? []).Concat(unset ?? []).FirstOrDefault(p => Drafts.IsInside(op.Path, p)) is { } outer)
            {
                throw Fail.Usage(UsageReason.BadPath, $"'{op.Path}' is inside '{outer}', which the patch also writes whole.",
                    $"Send '{outer}' with the list as it should be, or change the list with ops and leave '{outer}' out.",
                    [new ProblemError($"{pointer}/path", "badPath", $"inside '{outer}', also written")]);
            }
            var list = result[op.Path] is JsonArray pending ? pending : Read(type, current, op.Path, pointer);
            result[op.Path] = ApplyOne(list, op, pointer);
        }
        return result;
    }

    /// <summary>
    /// The list at a path: a top-level field, an object's field, or a field of a component (an item found by key, or a
    /// single <c>component</c> field's value, whose fields are under <c>fields</c> as an item's are).
    /// </summary>
    private static JsonArray Read(ContentTypeSchema type, JsonObject current, string path, string pointer)
    {
        JsonNode? node = current;
        IFieldSet? fields = type;
        var segments = Segments(path).ToList();
        for (var i = 0; i < segments.Count; i++)
        {
            var segment = segments[i];
            var field = fields?.FindField(segment.Field);
            if (segment.Key is { } key)
            {
                var item = (node as JsonObject)?[segment.Field] is JsonArray items
                    ? items.OfType<JsonObject>().FirstOrDefault(c => (string?)c["key"] == key)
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
        return node switch
        {
            JsonArray array => (JsonArray)array.DeepClone(),
            null => [],
            _ => throw Fail.Usage(UsageReason.BadPath, $"'{path}' isn't a list.", "Ops change component lists and lists of plain objects.",
                [new ProblemError($"{pointer}/path", "badPath", "not a list")]),
        };
    }

    private static JsonArray ApplyOne(JsonArray list, FieldOp op, string pointer)
    {
        int IndexOf(string key, string what) =>
            list.Select((item, index) => (item, index)).FirstOrDefault(p => (string?)p.item?["key"] == key) is { item: not null } found
                ? found.index
                : throw Fail.NotFound(NotFoundReason.Component, $"'{op.Path}' has no item with the key '{key}' ({what}).", "Read the entry and use a key it returns.");
        int Position(JsonNode? moving)
        {
            if (op.After is { } after)
            {
                return IndexOf(after, "after") + 1;
            }
            if (op.Before is { } before)
            {
                return IndexOf(before, "before");
            }
            return list.Count;
        }

        switch (op.Op)
        {
            case "insert":
            {
                var value = op.Value!.DeepClone();
                if ((string?)value["key"] is { } key && list.Any(i => (string?)i?["key"] == key))
                {
                    throw Fail.Usage(UsageReason.BadInput, $"'{op.Path}' already has an item with the key '{key}'.", "Leave the key out to get a new one.",
                        [new ProblemError($"{pointer}/value/key", "badInput", "key taken")]);
                }
                list.Insert(Position(null), value);
                return list;
            }
            case "move":
            {
                var index = IndexOf(op.Key!, "key");
                var item = list[index];
                list.RemoveAt(index);
                list.Insert(Position(item), item);
                return list;
            }
            default:
                list.RemoveAt(IndexOf(op.Key!, "key"));
                return list;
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
        (string, JsonObject)? Search(IFieldSet set, JsonObject values, string prefix, int depth)
        {
            if (depth > 6)
            {
                return null;
            }
            foreach (var field in set.Fields.Where(f => f.Kind is FieldKind.Component or FieldKind.Components))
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
                        return (path, component);
                    }
                    if (component["fields"] is JsonObject fields && field.Schema?.FindType((string?)component["type"] ?? "") is { } componentType &&
                        Search(componentType, fields, path + ".", depth + 1) is { } nested)
                    {
                        return nested;
                    }
                }
            }
            return null;
        }
        return Search(type, view, "", 0);
    }
}
