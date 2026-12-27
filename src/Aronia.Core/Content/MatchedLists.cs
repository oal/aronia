using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Json;
using Aronia.Schema;

namespace Aronia.Content;

/// <summary>
/// What carrying one language's change to a matched list into another language did: the other language's new list,
/// whether it differs from what that language held, whether either language's work in a removed or replaced item is
/// lost (so its draft is checkpointed first), and any warning about items without unique keys.
/// </summary>
public sealed record MatchedListCarry(
    JsonArray List,
    bool Changed,
    bool WriterLostTexts,
    bool OtherLostTexts,
    IReadOnlyList<WriteWarning> Warnings);

/// <summary>
/// Matched lists (docs/spec/03-content-model.md#components): one pure function takes the list a write changed in one
/// language, the list before the write, and another language's list, and gives that language's new list. It applies only
/// the difference: items added, removed or reordered, invariant values changed, and single components set, cleared or
/// changed in type. Text in one language is never copied to another, and nothing here reads storage or knows a layer.
/// </summary>
public static class MatchedLists
{
    /// <summary>
    /// Carries the difference between <paramref name="before"/> and <paramref name="after"/> (one language's matched list
    /// in one field) into <paramref name="other"/> (another language's list of the same field).
    /// <paramref name="context"/> is where the field's values sit: <see cref="MatchedContext.Entry"/> on an entry's own
    /// field, or <see cref="MatchedContext.MatchedItem"/> on a list inside a matched item. <paramref name="path"/> is
    /// the warning's JSON pointer, when there is one.
    /// </summary>
    public static MatchedListCarry Carry(ContentSchema schema, FieldSchema field, MatchedContext context, JsonArray? before, JsonArray? after, JsonArray? other,
        string? path = null) => Carry(schema, field, context, before, after, other, path, null);

    internal static MatchedListCarry Carry(ContentSchema schema, FieldSchema field, MatchedContext context, JsonArray? before, JsonArray? after, JsonArray? other,
        string? path, Action? step)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(field);
        var state = new CarryState(schema, path, step);
        var result = CarryList(state, field, context, before ?? [], after ?? [], other ?? []);
        return new MatchedListCarry(result.List, result.Changed, result.WriterLostTexts, result.OtherLostTexts, state.Warnings);
    }

    /// <summary>
    /// The list a new language starts with, without copying another language's texts: each item keeps its key, type,
    /// shared component reference and invariant values, and every other field takes its default. Used for a language
    /// added without <c>from</c> (<c>entries.addLocale</c>, and a write that creates a variant).
    /// </summary>
    internal static JsonArray EmptyCopy(ContentSchema schema, FieldSchema field, MatchedContext context, JsonArray? source)
    {
        var state = new CarryState(schema, null, null);
        var result = new JsonArray();
        foreach (var node in source ?? [])
        {
            state.Step();
            if (node is JsonObject item && NewItem(state, field, context, item) is { } copy)
            {
                result.Add((JsonNode?)copy);
            }
        }
        return result;
    }

    private sealed class CarryState(ContentSchema schema, string? path, Action? step)
    {
        public ContentSchema Schema { get; } = schema;

        public string? Path { get; } = path;

        public List<WriteWarning> Warnings { get; } = [];

        public void Step() => step?.Invoke();
    }

    private sealed record ListOutcome(JsonArray List, bool Changed, bool WriterLostTexts, bool OtherLostTexts);

    private sealed record ItemView(JsonObject? Item, string? Key, string? Type, bool IsShared)
    {
        public static ItemView Of(JsonNode? node) => node is JsonObject item
            ? new(infer: item)
            : new(null, null, null, false);

        private ItemView(JsonObject infer)
            : this(infer, Text(infer["key"]), (string?)(infer["componentType"] ?? infer["type"]), Shared(infer))
        {
        }
    }

    private static ListOutcome CarryList(CarryState state, FieldSchema field, MatchedContext context, JsonArray beforeArray, JsonArray afterArray, JsonArray otherArray)
    {
        var schema = state.Schema;
        var before = beforeArray.Select(ItemView.Of).ToList();
        var after = afterArray.Select(ItemView.Of).ToList();
        var other = otherArray.Select(ItemView.Of).ToList();
        var writerLost = false;
        var otherLost = false;

        var beforeByKey = KeyMap(before);
        var afterByKey = KeyMap(after);
        var keyed = before.All(i => i.Key is not null) && beforeByKey.Count == before.Count &&
                    after.All(i => i.Key is not null) && afterByKey.Count == after.Count;
        var pairBefore = new int[after.Count];
        Array.Fill(pairBefore, -1);
        var pairedBefore = new bool[before.Count];
        var positional = false;
        if (keyed)
        {
            foreach (var (key, index) in afterByKey)
            {
                if (beforeByKey.TryGetValue(key, out var prior))
                {
                    pairBefore[index] = prior;
                    pairedBefore[prior] = true;
                }
            }
        }
        else
        {
            positional = before.Count == after.Count;
            if (positional)
            {
                for (var i = 0; i < before.Count; i++)
                {
                    if (!SamePositionType(field, before[i], after[i]))
                    {
                        positional = false;
                        break;
                    }
                }
            }
            if (positional)
            {
                for (var i = 0; i < after.Count; i++)
                {
                    pairBefore[i] = i;
                    pairedBefore[i] = true;
                }
                Warn(state, "The matched list has items without unique keys, so this language's items were paired with the other languages' by position and type.");
            }
            else
            {
                Warn(state, "The matched list has items without unique keys that couldn't be paired by position and type, so they were treated as new items; the other languages' old items were replaced.");
            }
        }

        // The other language's items are looked up once, by key, or by position when the lists weren't keyed.
        var otherByKey = KeyMap(other);
        var otherKeyed = other.All(i => i.Key is not null) && otherByKey.Count == other.Count;
        var otherPositional = positional && other.Count == after.Count && PositionsMatch(field, after, other);
        if (keyed && !otherKeyed)
        {
            otherPositional = other.Count == after.Count && PositionsMatch(field, after, other);
            Warn(state, otherPositional
                ? "The other language's matched list has items without unique keys, so its items were paired with this write's by position and type."
                : "The other language's matched list has items without unique keys that couldn't be paired by position and type, so its old items were replaced.");
        }
        if (!keyed && !positional && other.Count > 0)
        {
            // The write's own lists couldn't be paired; the other language's old items are all replaced.
            otherPositional = false;
        }
        var usedOther = new bool[other.Count];
        var result = new JsonArray();
        for (var i = 0; i < after.Count; i++)
        {
            state.Step();
            var current = after[i];
            if (current.Item is null)
            {
                // Normalised lists hold objects; keep anything unexpected as it was, without touching the other language.
                if ((positional || otherPositional) && i < other.Count && other[i].Item is { } otherValue)
                {
                    usedOther[i] = true;
                    result.Add((JsonNode?)otherValue.DeepClone());
                    AlignKey(result[^1] as JsonObject, current.Item);
                }
                else
                {
                    result.Add((JsonNode?)afterArray[i]?.DeepClone());
                }
                continue;
            }

            var priorIndex = pairBefore[i];
            var prior = priorIndex >= 0 ? before[priorIndex] : null;
            var otherIndex = FindOther(field, current, i, keyed, otherKeyed, otherPositional, other, otherByKey);
            var otherItem = otherIndex is { } found ? other[found] : null;
            var common = prior?.Item is not null && SameItemShape(field, prior, current);

            if (otherIndex is { } taken)
            {
                usedOther[taken] = true;
            }
            if (prior?.Item is null)
            {
                // An item added by the write: same key, type, invariant values and shared reference; other fields default.
                if (otherItem?.Item is not null)
                {
                    otherLost |= HasTexts(state, field, context, otherItem.Item);
                }
                var added = NewItem(state, field, context, current.Item!);
                if (added is not null)
                {
                    result.Add((JsonNode?)added);
                }
                continue;
            }
            if (!common)
            {
                // The item's type or shared/embedded shape changed: it is replaced in the other language.
                writerLost |= HasTexts(state, field, context, prior.Item!);
                if (otherItem?.Item is not null)
                {
                    otherLost |= HasTexts(state, field, context, otherItem.Item);
                }
                var replaced = NewItem(state, field, context, current.Item!);
                if (replaced is not null)
                {
                    result.Add((JsonNode?)replaced);
                }
                continue;
            }
            if (current.IsShared)
            {
                // Which entry a shared component refers to is the same in every language.
                writerLost |= false;
                var shared = CloneOrNew(otherItem?.Item, current.Item!);
                if (current.Item.ContainsKey("key"))
                {
                    shared["key"] = current.Item["key"]?.DeepClone();
                }
                if (current.Item.ContainsKey("type"))
                {
                    shared["type"] = current.Item["type"]?.DeepClone();
                }
                shared["ref"] = current.Item["ref"]?.DeepClone();
                shared.Remove("fields");
                result.Add((JsonNode?)shared);
                continue;
            }
            if (otherItem?.Item is not { } existing || !SameItemShape(field, otherItem, current))
            {
                // No counterpart of the same type in the other language (existing content before matched lists were
                // aligned): the item takes the writer's shape with the other language's fields at their defaults.
                if (otherItem?.Item is { } old)
                {
                    otherLost |= HasTexts(state, field, context, old);
                }
                var fresh = NewItem(state, field, context, current.Item!);
                if (fresh is not null)
                {
                    result.Add((JsonNode?)fresh);
                }
                continue;
            }

            var carried = (JsonObject)existing.DeepClone();
            AlignKey(carried, current.Item);
            if (field.Kind != FieldKind.Objects && current.Item.ContainsKey("type"))
            {
                carried["type"] = current.Item["type"]?.DeepClone();
            }
            if (ItemSet(schema, field, current.Item) is not { } itemSet)
            {
                result.Add((JsonNode?)carried);
                continue;
            }
            var carriedFields = (JsonObject)carried["fields"]!.DeepClone();
            var outcome = CarryFields(state, itemSet, ItemContext(field, context), prior.Item["fields"] as JsonObject ?? [],
                current.Item["fields"] as JsonObject ?? [], carriedFields);
            writerLost |= outcome.WriterLostTexts;
            otherLost |= outcome.OtherLostTexts;
            carried["fields"] = outcome.Fields;
            result.Add((JsonNode?)carried);
        }

        // Before items without a partner were removed by the write.
        for (var i = 0; i < before.Count; i++)
        {
            state.Step();
            if (!pairedBefore[i] && before[i].Item is { } removed)
            {
                writerLost |= HasTexts(state, field, context, removed);
            }
        }
        var removedKeys = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < before.Count; i++)
        {
            if (!pairedBefore[i] && before[i].Key is { } key)
            {
                removedKeys.Add(key);
            }
        }
        // Remaining items of the other language: removed ones go; an item no language's list knows is kept.
        for (var i = 0; i < other.Count; i++)
        {
            state.Step();
            if (usedOther[i] || other[i].Item is not { } leftover)
            {
                continue;
            }
            if (other[i].Key is { } key && removedKeys.Contains(key))
            {
                otherLost |= HasTexts(state, field, context, leftover);
                continue;
            }
            if ((!keyed && !positional) || (keyed && !otherKeyed && !otherPositional))
            {
                otherLost |= HasTexts(state, field, context, leftover);
                continue;
            }
            result.Add((JsonNode?)leftover.DeepClone());
        }

        return new ListOutcome(result, !SameNode(otherArray, result), writerLost, otherLost);
    }

    private static MatchedContext ItemContext(FieldSchema field, MatchedContext context) => field.ChildContext(context);

    private static IFieldSet? ItemSet(ContentSchema schema, FieldSchema field, JsonObject item)
    {
        if (field.Kind == FieldKind.Objects)
        {
            return field.Object!;
        }
        return (string?)(item["componentType"] ?? item["type"]) is { } type ? schema.FindTypeOrAlias(type) : null;
    }

    private static IFieldSet? ItemSetOrNull(ContentSchema schema, FieldSchema field, JsonObject item) =>
        field.Kind == FieldKind.Objects ? field.Object : (string?)(item["componentType"] ?? item["type"]) is { } type ? schema.FindTypeOrAlias(type) : null;

    private sealed record FieldsOutcome(JsonObject Fields, bool WriterLostTexts, bool OtherLostTexts);

    private static FieldsOutcome CarryFields(CarryState state, IFieldSet set, MatchedContext context, JsonObject before, JsonObject after, JsonObject other)
    {
        var schema = state.Schema;
        var writerLost = false;
        var otherLost = false;
        foreach (var itemField in set.Fields)
        {
            state.Step();
            var prior = Field(before, itemField);
            var current = Field(after, itemField);
            if (itemField.IsItemInvariant(context))
            {
                if (!SameNode(prior, current))
                {
                    other[itemField.Key] = current?.DeepClone();
                }
                continue;
            }
            if (itemField.IsMatchedList(context))
            {
                var nested = CarryList(state, itemField, context, prior as JsonArray ?? [], current as JsonArray ?? [], Field(other, itemField) as JsonArray ?? []);
                if (nested.Changed || !other.ContainsKey(itemField.Key))
                {
                    other[itemField.Key] = nested.List;
                }
                writerLost |= nested.WriterLostTexts;
                otherLost |= nested.OtherLostTexts;
                continue;
            }
            switch (itemField.Kind)
            {
                case FieldKind.Component:
                {
                    var component = CarrySingleComponent(state, itemField, context, prior, current, other[itemField.Key], out var singleWriterLost, out var singleOtherLost);
                    writerLost |= singleWriterLost;
                    otherLost |= singleOtherLost;
                    if (component.Changed)
                    {
                        other[itemField.Key] = component.Value;
                    }
                    break;
                }
                case FieldKind.Object when itemField.Object is { }:
                {
                    var single = CarrySingleObject(state, itemField, context, prior, current, other[itemField.Key], out var singleWriterLost, out var singleOtherLost);
                    writerLost |= singleWriterLost;
                    otherLost |= singleOtherLost;
                    if (single.Changed)
                    {
                        other[itemField.Key] = single.Value;
                    }
                    break;
                }
            }
        }
        return new FieldsOutcome(other, writerLost, otherLost);
    }

    private sealed record ComponentOutcome(JsonNode? Value, bool Changed, bool WriterLostTexts, bool OtherLostTexts);

    private static ComponentOutcome CarrySingleComponent(CarryState state, FieldSchema field, MatchedContext context, JsonNode? beforeNode, JsonNode? afterNode,
        JsonNode? otherNode, out bool writerLost, out bool otherLost)
    {
        writerLost = otherLost = false;
        var schema = state.Schema;
        var before = beforeNode as JsonObject;
        var after = afterNode as JsonObject;
        var other = otherNode as JsonObject;
        var childContext = field.ChildContext(context);

        if (before is null && after is null)
        {
            return new ComponentOutcome(otherNode, false, false, false);
        }
        if (before is null && after is not null)
        {
            if (other is not null)
            {
                otherLost = HasComponentTexts(state, field, context, other);
            }
            return new ComponentOutcome(NewComponent(state, field, context, after), true, false, otherLost);
        }
        if (before is not null && after is null)
        {
            writerLost = HasComponentTexts(state, field, context, before);
            otherLost = other is not null && HasComponentTexts(state, field, context, other);
            return new ComponentOutcome(field.CreateDefault(), true, writerLost, otherLost);
        }
        if (before is null || after is null)
        {
            return new ComponentOutcome(otherNode, false, false, false);
        }
        var sameType = TypeOf(before) == TypeOf(after);
        var sharedBefore = Shared(before);
        var sharedAfter = Shared(after);
        if (!sameType || sharedBefore != sharedAfter || (sharedAfter && !SameNode(before["ref"], after["ref"])))
        {
            writerLost = HasComponentTexts(state, field, context, before);
            otherLost = other is not null && HasComponentTexts(state, field, context, other);
            return new ComponentOutcome(NewComponent(state, field, context, after), true, writerLost, otherLost);
        }
        if (sharedAfter)
        {
            if (other is null || !Shared(other) || TypeOf(other) != TypeOf(after))
            {
                otherLost = other is not null && HasComponentTexts(state, field, context, other);
                var copy = NewComponent(state, field, context, after);
                return new ComponentOutcome(copy, true, false, otherLost);
            }
            var shared = (JsonObject)other.DeepClone();
            shared["key"] = after["key"]?.DeepClone();
            shared["type"] = after["type"]?.DeepClone();
            shared["ref"] = after["ref"]?.DeepClone();
            shared.Remove("fields");
            return new ComponentOutcome(shared, !SameNode(shared, other), false, false);
        }
        if (other is null || Shared(other) || TypeOf(other) != TypeOf(after))
        {
            // Paired by type: only a component of the same type is the other language's counterpart.
            return new ComponentOutcome(otherNode, false, false, false);
        }
        var type = schema.FindTypeOrAlias(TypeOf(after)!) ?? schema.FindType(TypeOf(after)!);
        if (type is null)
        {
            return new ComponentOutcome(otherNode, false, false, false);
        }
        var carried = (JsonObject)other.DeepClone();
        var carriedFields = (JsonObject)carried["fields"]!.DeepClone();
        var outcome = CarryFields(state, type, childContext, before["fields"] as JsonObject ?? [], after["fields"] as JsonObject ?? [], carriedFields);
        carried["fields"] = outcome.Fields;
        writerLost = outcome.WriterLostTexts;
        otherLost = outcome.OtherLostTexts;
        return new ComponentOutcome(carried, !SameNode(carried, other), writerLost, otherLost);
    }

    private static ComponentOutcome CarrySingleObject(CarryState state, FieldSchema field, MatchedContext context, JsonNode? beforeNode, JsonNode? afterNode,
        JsonNode? otherNode, out bool writerLost, out bool otherLost)
    {
        writerLost = otherLost = false;
        var obj = field.Object!;
        var childContext = field.ChildContext(context);
        var before = beforeNode as JsonObject;
        var after = afterNode as JsonObject;
        var other = otherNode as JsonObject;
        if (before is null && after is null)
        {
            return new ComponentOutcome(otherNode, false, false, false);
        }
        if (before is null && after is not null)
        {
            if (other is not null)
            {
                otherLost = HasLanguageTexts(state, obj, childContext, other);
            }
            return new ComponentOutcome(NewObject(state, field, context, after), true, false, otherLost);
        }
        if (before is not null && after is null)
        {
            writerLost = HasLanguageTexts(state, obj, childContext, before);
            otherLost = other is not null && HasLanguageTexts(state, obj, childContext, other);
            return new ComponentOutcome(field.CreateDefault(), true, writerLost, otherLost);
        }
        if (before is null || after is null)
        {
            return new ComponentOutcome(otherNode, false, false, false);
        }
        if (other is null)
        {
            // As a single component: an object neither set nor cleared doesn't fill a missing counterpart.
            return new ComponentOutcome(otherNode, false, false, false);
        }
        var carried = (JsonObject)other.DeepClone();
        var outcome = CarryFields(state, obj, childContext, before, after, carried);
        writerLost = outcome.WriterLostTexts;
        otherLost = outcome.OtherLostTexts;
        return new ComponentOutcome(outcome.Fields, !SameNode(other, outcome.Fields), writerLost, otherLost);
    }

    private static JsonObject NewObject(CarryState state, FieldSchema field, MatchedContext context, JsonObject after) =>
        NewFields(state, field.Object!, field.ChildContext(context), after);

    private static JsonNode? NewComponent(CarryState state, FieldSchema field, MatchedContext context, JsonObject after)
    {
        if (Shared(after))
        {
            return after.DeepClone();
        }
        var schema = state.Schema;
        var typeKey = TypeOf(after);
        var type = typeKey is null ? null : schema.FindTypeOrAlias(typeKey);
        if (type is null)
        {
            return after.DeepClone();
        }
        var copy = CopyItemExtras(after);
        copy["key"] = after["key"]?.DeepClone();
        copy["type"] = type.Key;
        copy["fields"] = NewFields(state, type, field.ChildContext(context), after["fields"] as JsonObject);
        return copy;
    }

    private static JsonObject? NewItem(CarryState state, FieldSchema field, MatchedContext context, JsonObject after)
    {
        if (Shared(after))
        {
            var shared = (JsonObject)after.DeepClone();
            shared.Remove("fields");
            return shared;
        }
        var schema = state.Schema;
        if (field.Kind == FieldKind.Objects)
        {
            var item = CopyItemExtras(after);
            item["key"] = after["key"]?.DeepClone();
            item["fields"] = NewFields(state, field.Object!, field.ChildContext(context), after["fields"] as JsonObject);
            return item;
        }
        var typeKey = TypeOf(after);
        var type = typeKey is null ? null : schema.FindTypeOrAlias(typeKey);
        if (type is null)
        {
            return (JsonObject)after.DeepClone();
        }
        var component = CopyItemExtras(after);
        component["key"] = after["key"]?.DeepClone();
        component["type"] = type.Key;
        component["fields"] = NewFields(state, type, field.ChildContext(context), after["fields"] as JsonObject);
        return component;
    }

    private static JsonObject CopyItemExtras(JsonObject item)
    {
        var copy = new JsonObject();
        foreach (var (key, value) in item)
        {
            if (key is "key" or "type" or "componentType" or "fields" or "ref" or "sys")
            {
                continue;
            }
            copy[key] = value?.DeepClone();
        }
        return copy;
    }

    private static JsonObject NewFields(CarryState state, IFieldSet set, MatchedContext context, JsonObject? after)
    {
        var schema = state.Schema;
        var result = new JsonObject();
        foreach (var field in set.Fields)
        {
            state.Step();
            var has = after is not null && after.TryGetPropertyValue(field.Key, out _);
            var value = after?[field.Key];
            if (field.IsItemInvariant(context))
            {
                result[field.Key] = has ? value?.DeepClone() : field.CreateDefault();
            }
            else if (field.Kind == FieldKind.Component)
            {
                result[field.Key] = value is JsonObject component ? NewComponent(state, field, context, component) : field.CreateDefault();
            }
            else if (field.Kind == FieldKind.Object && field.Object is { } obj)
            {
                result[field.Key] = value is JsonObject objectValue ? NewObject(state, field, context, objectValue) : field.CreateDefault();
            }
            else if (field.IsMatchedList(context))
            {
                result[field.Key] = EmptyCopy(schema, field, context, value as JsonArray);
            }
            else
            {
                result[field.Key] = field.CreateDefault();
            }
        }
        if (after is not null)
        {
            foreach (var (key, value) in after)
            {
                // Only a field the applied model knows to be invariant in this matched item carries; another host's
                // unknown field may be a text or need a permission and would be copied wrongly.
                if (UnknownFields.IsUnknown(set, key) && UnknownFields.AppliedFields(set, key).Any(f => !f.Retired && f.IsItemInvariant(context)))
                {
                    result[key] = value?.DeepClone();
                }
            }
        }
        return result;
    }

    private static bool HasTexts(CarryState state, FieldSchema field, MatchedContext context, JsonObject item)
    {
        var schema = state.Schema;
        if (Shared(item))
        {
            return false;
        }
        var set = ItemSetOrNull(schema, field, item);
        return set is not null && HasLanguageTexts(state, set, field.ChildContext(context), item["fields"] as JsonObject);
    }

    private static bool HasComponentTexts(CarryState state, FieldSchema field, MatchedContext context, JsonObject component)
    {
        if (Shared(component))
        {
            return false;
        }
        var typeKey = TypeOf(component);
        var type = typeKey is null ? null : state.Schema.FindTypeOrAlias(typeKey);
        return type is not null && HasLanguageTexts(state, type, field.ChildContext(context), component["fields"] as JsonObject);
    }

    private static bool HasLanguageTexts(CarryState state, IFieldSet set, MatchedContext context, JsonObject? fields)
    {
        if (fields is null)
        {
            return false;
        }
        var schema = state.Schema;
        foreach (var field in set.Fields)
        {
            state.Step();
            if (field.IsItemInvariant(context))
            {
                continue;
            }
            if (!fields.TryGetPropertyValue(field.Key, out var value) || EmptyValue(field, value))
            {
                continue;
            }
            if (field.IsMatchedList(context))
            {
                if (value is JsonArray list)
                {
                    foreach (var node in list)
                    {
                        if (node is JsonObject item && HasTexts(state, field, context, item))
                        {
                            return true;
                        }
                    }
                }
                continue;
            }
            if (field.Kind == FieldKind.Component)
            {
                if (value is JsonObject component && HasComponentTexts(state, field, context, component))
                {
                    return true;
                }
                continue;
            }
            if (field.Kind == FieldKind.Object && field.Object is { } obj)
            {
                if (value is JsonObject inner && HasLanguageTexts(state, obj, field.ChildContext(context), inner))
                {
                    return true;
                }
                continue;
            }
            return true;
        }
        foreach (var (key, value) in fields)
        {
            if (UnknownFields.IsUnknown(set, key) && value is not null && !(value is JsonValue stringValue && stringValue.GetValueKind() == JsonValueKind.String && stringValue.GetValue<string>().Length == 0))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Deep equality of JSON where an object's properties compare by name whatever their order.</summary>
    private static bool SameNode(JsonNode? a, JsonNode? b) => StoredJson.Same(a, b);

    private static bool EmptyValue(FieldSchema field, JsonNode? value)
    {
        if (value is null || JsonNode.DeepEquals(value, field.CreateDefault()))
        {
            return true;
        }
        if (value is JsonValue text && text.GetValueKind() == JsonValueKind.String && text.GetValue<string>().Length == 0)
        {
            return true;
        }
        if (value is JsonArray list && list.Count == 0 && field.IsList)
        {
            return true;
        }
        if (value is JsonObject doc && field.Kind == FieldKind.RichText && (string?)doc["type"] == "doc" && doc["content"] is JsonArray content && content.Count == 0)
        {
            return true;
        }
        return false;
    }

    private static int? FindOther(FieldSchema field, ItemView current, int index, bool keyed, bool otherKeyed, bool otherPositional, List<ItemView> other,
        Dictionary<string, int> otherByKey)
    {
        if (keyed && otherKeyed)
        {
            return current.Key is { } key && otherByKey.TryGetValue(key, out var found) ? found : null;
        }
        if (otherPositional && index < other.Count && other[index].Item is not null && SamePositionType(field, other[index], current))
        {
            return index;
        }
        return null;
    }

    private static bool PositionsMatch(FieldSchema field, List<ItemView> after, List<ItemView> other)
    {
        for (var i = 0; i < after.Count; i++)
        {
            if (other[i].Item is null || !SamePositionType(field, after[i], other[i]))
            {
                return false;
            }
        }
        return true;
    }

    private static Dictionary<string, int> KeyMap(List<ItemView> items)
    {
        var map = new Dictionary<string, int>(items.Count, StringComparer.Ordinal);
        for (var i = 0; i < items.Count; i++)
        {
            if (items[i].Key is { } key)
            {
                map.TryAdd(key, i);
            }
        }
        return map;
    }

    private static bool SamePositionType(FieldSchema field, ItemView a, ItemView b) => field.Kind == FieldKind.Objects
        ? a.Item is JsonObject && b.Item is JsonObject
        : a.Type is not null && a.Type == b.Type;

    private static bool SameItemShape(FieldSchema field, ItemView a, ItemView b)
    {
        if (a.Item is null || b.Item is null)
        {
            return false;
        }
        if (a.IsShared != b.IsShared)
        {
            return false;
        }
        return field.Kind == FieldKind.Objects || (a.Type is not null && a.Type == b.Type);
    }

    private static JsonObject CloneOrNew(JsonObject? existing, JsonObject after) =>
        existing is null ? (JsonObject)after.DeepClone() : (JsonObject)existing.DeepClone();

    private static void AlignKey(JsonObject? item, JsonObject? after)
    {
        if (item is null || after is null || !after.ContainsKey("key"))
        {
            return;
        }
        item["key"] = after["key"]?.DeepClone();
    }

    private static JsonNode? Field(JsonObject fields, FieldSchema field) =>
        fields.TryGetPropertyValue(field.Key, out var value) ? value : null;

    private static string? TypeOf(JsonObject item) => (string?)(item["componentType"] ?? item["type"]);

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;

    private static bool Shared(JsonObject item) => item.ContainsKey("ref") || item["sys"]?["ref"] is JsonValue;

    private static void Warn(CarryState state, string message) =>
        state.Warnings.Add(new WriteWarning("matchedListKeys", state.Path, message));
}
