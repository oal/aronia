using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Json;
using Aronia.Schema;

namespace Aronia.Content;

/// <summary>What carrying one language's change to a matched list into another language did: the other language's new
/// list, whether it differs, and whether texts are lost in either language.</summary>
public sealed record MatchedListCarry(JsonArray List, bool Changed, bool WriterLostTexts, bool OtherLostTexts);

/// <summary>
/// Matched lists (docs/spec/03-content-model.md#components): one pure function takes the list a write changed in one
/// language, the list before the write, and another language's list, and gives that language's new list. It applies only
/// the difference; nothing here reads storage or knows a layer.
/// </summary>
public static class MatchedLists
{
    private enum ItemMode { Carry, Reuse, Fresh }

    /// <summary>Carries the difference between <paramref name="before"/> and <paramref name="after"/> (one language's
    /// matched list in one field) into <paramref name="other"/> (another language's list of the same field).</summary>
    public static MatchedListCarry Carry(ContentSchema schema, FieldSchema field, MatchedContext context, JsonArray? before, JsonArray? after,
        JsonArray? other) =>
        Carry(schema, field, context, before, after, other, null);

    internal static MatchedListCarry Carry(ContentSchema schema, FieldSchema field, MatchedContext context, JsonArray? before, JsonArray? after,
        JsonArray? other, Action? step)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(field);
        var state = new CarryState(schema, field, context, before ?? [], after ?? [], other ?? [], step);
        var (list, changed) = CarryList(state, field, context, before ?? [], after ?? [], other ?? []);
        return new MatchedListCarry(list, changed, HasLost(state, field, context, before ?? [], after ?? [], otherResult: false),
            state.ReplacementLost || HasLost(state, field, context, other ?? [], list, otherResult: true));
    }

    /// <summary>
    /// A language's matched list after restoring an older version of it (rule 8): its version's items come back with
    /// the version's values, items added since stay after them, and nested matched lists union the same way. The
    /// written language keeps each version item's texts and added items' values; carrying the difference brings the
    /// restored items back in the other languages.
    /// </summary>
    internal static JsonArray Restore(ContentSchema schema, FieldSchema field, MatchedContext context, JsonArray? version, JsonArray? current)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(field);
        JsonArray versionList = version ?? [];
        JsonArray currentList = current ?? [];
        // A key is unique in a part across every list and component, so items are matched over the whole matched field.
        var versionKeys = IndexItems(schema, field, context, versionList).Keys.ToHashSet(StringComparer.Ordinal);
        var currentIndex = IndexItems(schema, field, context, currentList);
        return RestoreList(schema, field, context, versionList, currentList, versionKeys, currentIndex);
    }

    private static JsonArray RestoreList(ContentSchema schema, FieldSchema field, MatchedContext context, JsonArray version, JsonArray current,
        HashSet<string> versionKeys, Dictionary<string, JsonObject> currentIndex)
    {
        var result = new JsonArray();
        foreach (var node in version)
        {
            if (node is not JsonObject item)
            {
                result.Add(node?.DeepClone());
                continue;
            }
            var key = Text(item["key"]);
            var existing = key is null ? null : currentIndex.GetValueOrDefault(key);
            result.Add((JsonNode?)RestoreItem(schema, field, context, item, existing, versionKeys, currentIndex));
        }
        foreach (var node in current)
        {
            if (node is not JsonObject item)
            {
                result.Add(node?.DeepClone());
                continue;
            }
            if (Text(item["key"]) is { } key && versionKeys.Contains(key)) continue;
            result.Add((JsonNode?)PruneRestoredItem(schema, field, context, item, versionKeys));
        }
        return result;
    }

    private static JsonObject RestoreItem(ContentSchema schema, FieldSchema field, MatchedContext context, JsonObject version, JsonObject? current,
        HashSet<string> versionKeys, Dictionary<string, JsonObject> currentIndex)
    {
        var result = (JsonObject)version.DeepClone();
        if (Shared(version) || current is null || !SameItemShape(field, version, current) ||
            ItemSet(schema, field, version) is not { } set || version["fields"] is not JsonObject versionFields || current["fields"] is not JsonObject currentFields)
        {
            return result;
        }
        result["fields"] = RestoreFields(schema, set, field.ChildContext(context), versionFields, currentFields, result["fields"] as JsonObject,
            versionKeys, currentIndex);
        return result;
    }

    /// <summary>
    /// Prunes items whose keys the version had from an item added since: they belong at the version's place and are
    /// restored there, whether they still stand there or moved into a nested list or another item.
    /// </summary>
    private static JsonObject PruneRestoredItem(ContentSchema schema, FieldSchema field, MatchedContext context, JsonObject item, HashSet<string> versionKeys)
    {
        var result = (JsonObject)item.DeepClone();
        if (Shared(item) || ItemSet(schema, field, item) is not { } set || result["fields"] is not JsonObject fields)
        {
            return result;
        }
        result["fields"] = PruneRestoredFields(schema, set, field.ChildContext(context), fields, versionKeys);
        return result;
    }

    private static JsonObject PruneRestoredFields(ContentSchema schema, IFieldSet set, MatchedContext context, JsonObject fields, HashSet<string> versionKeys)
    {
        var kept = (JsonObject)fields.DeepClone();
        foreach (var inner in set.Fields)
        {
            if (inner.IsItemInvariant(context) || !fields.TryGetPropertyValue(inner.Key, out var value)) continue;
            if (inner.IsMatchedList(context) && value is JsonArray list)
            {
                var items = new JsonArray();
                foreach (var node in list)
                {
                    if (node is not JsonObject item)
                    {
                        items.Add(node?.DeepClone());
                        continue;
                    }
                    if (Text(item["key"]) is { } key && versionKeys.Contains(key)) continue;
                    items.Add((JsonNode?)PruneRestoredItem(schema, inner, context, item, versionKeys));
                }
                kept[inner.Key] = items;
            }
            else if (inner.Kind == FieldKind.Component && value is JsonObject component && !Shared(component) &&
                FindType(schema, TypeOf(component)) is { } type && component["fields"] is JsonObject componentFields)
            {
                var copy = (JsonObject)component.DeepClone();
                copy["fields"] = PruneRestoredFields(schema, type, inner.ChildContext(context), componentFields, versionKeys);
                kept[inner.Key] = copy;
            }
            else if (inner.Kind == FieldKind.Object && inner.Object is { } obj && value is JsonObject plain)
            {
                kept[inner.Key] = PruneRestoredFields(schema, obj, inner.ChildContext(context), plain, versionKeys);
            }
        }
        return kept;
    }

    private static JsonObject RestoreFields(ContentSchema schema, IFieldSet set, MatchedContext context, JsonObject version, JsonObject current, JsonObject? result,
        HashSet<string> versionKeys, Dictionary<string, JsonObject> currentIndex)
    {
        var kept = result ?? new JsonObject();
        foreach (var field in set.Fields)
        {
            if (!version.TryGetPropertyValue(field.Key, out var prior))
            {
                // A field the version doesn't have was added since: its value stays as the entry has it.
                kept[field.Key] = current.TryGetPropertyValue(field.Key, out var added) ? added?.DeepClone() : field.CreateDefault();
                continue;
            }
            var now = current.TryGetPropertyValue(field.Key, out var c) ? c : null;
            if (field.IsItemInvariant(context))
            {
                kept[field.Key] = prior?.DeepClone() ?? field.CreateDefault();
                continue;
            }
            if (field.IsMatchedList(context))
            {
                kept[field.Key] = RestoreList(schema, field, context, prior as JsonArray ?? [], now as JsonArray ?? [], versionKeys, currentIndex);
                continue;
            }
            if (field.Kind == FieldKind.Component && prior is JsonObject component && now is JsonObject currentComponent &&
                !Shared(component) && !Shared(currentComponent) && SameSingleShape(component, currentComponent) &&
                FindType(schema, TypeOf(component)) is { } type && component["fields"] is JsonObject componentFields &&
                currentComponent["fields"] is JsonObject currentComponentFields)
            {
                var restored = (JsonObject)component.DeepClone();
                restored["fields"] = RestoreFields(schema, type, field.ChildContext(context), componentFields, currentComponentFields, restored["fields"] as JsonObject,
                    versionKeys, currentIndex);
                kept[field.Key] = restored;
                continue;
            }
            if (field.Kind == FieldKind.Object && field.Object is { } obj && prior is JsonObject plain && now is JsonObject currentPlain)
            {
                kept[field.Key] = RestoreFields(schema, obj, field.ChildContext(context), plain, currentPlain, (JsonObject?)plain.DeepClone(),
                    versionKeys, currentIndex);
                continue;
            }
            kept[field.Key] = prior?.DeepClone() ?? field.CreateDefault();
        }
        return kept;
    }

    /// <summary>
    /// The list a new language starts with without copying another language's texts: each item keeps its key, type,
    /// shared component reference and invariant values, and every other field takes its default.
    /// </summary>
    internal static JsonArray EmptyCopy(ContentSchema schema, FieldSchema field, MatchedContext context, JsonArray? source)
    {
        var state = new CarryState(schema, field, context, [], [], [], null);
        var result = new JsonArray();
        foreach (var node in source ?? [])
        {
            state.Step();
            if (node is JsonObject item && FreshItem(state, field, context, item) is { } copy) result.Add((JsonNode?)copy);
        }
        return result;
    }

    /// <summary>
    /// Settles keys in a written value against what the snapshot held at the same place: matched lists at every level
    /// compare with the list the item with the same key (or position when the outer list was paired so) held before, and
    /// a keyless component or object item keeps its stored key when its type is the same. Lists that aren't matched
    /// keep the pointer rule, and named keys stay.
    /// </summary>
    internal static void SettleKeys(ContentSchema schema, FieldSchema field, MatchedContext context, JsonNode? previous, JsonNode? next, string pointer,
        List<WriteWarning> warnings, HashSet<string> used, bool inheritUnmatched = true, FieldSchema? rootField = null, JsonNode? wholePrevious = null,
        Func<JsonNode?>? wholeNext = null) =>
        SettleKeys(new KeyContext(schema, warnings, used, rootField, wholePrevious, wholeNext), field, context, previous, next, pointer, inheritUnmatched);

    internal static void SettleItem(ContentSchema schema, FieldSchema field, MatchedContext context, JsonObject? previousItem, JsonObject nextItem,
        string pointer, List<WriteWarning> warnings, HashSet<string> used, bool inheritUnmatched = true, FieldSchema? rootField = null,
        JsonNode? wholePrevious = null, Func<JsonNode?>? wholeNext = null) =>
        SettleItem(new KeyContext(schema, warnings, used, rootField, wholePrevious, wholeNext), field, context, previousItem, nextItem, pointer,
            inheritUnmatched);

    private static void SettleKeys(KeyContext keys, FieldSchema field, MatchedContext context, JsonNode? previous, JsonNode? next, string pointer,
        bool inheritUnmatched)
    {
        if (next is null) return;
        var schema = keys.Schema;
        if (field.IsMatchedList(context))
        {
            if (next is JsonArray list) PrepareKeys(keys, field, context, previous as JsonArray, list, pointer);
            return;
        }
        switch (field.Kind)
        {
            case FieldKind.Components or FieldKind.Objects when next is JsonArray nextItems:
            {
                var previousItems = previous as JsonArray;
                var itemContext = field.ChildContext(context);
                for (var i = 0; i < nextItems.Count; i++)
                {
                    if (nextItems[i] is not JsonObject item) continue;
                    var previousItem = previousItems is not null && i < previousItems.Count ? previousItems[i] as JsonObject : null;
                    if (inheritUnmatched && item["key"] is null && previousItem is not null && Text(previousItem["key"]) is { } oldKey &&
                        SameItemType(field, previousItem, item) && keys.Used.Add(oldKey))
                    {
                        item["key"] = oldKey;
                    }
                    if (ItemSet(schema, field, item) is { } set)
                    {
                        SettleFields(keys, set, itemContext, previousItem?["fields"] as JsonObject, item["fields"] as JsonObject,
                            $"{pointer}/{i}/fields", inheritUnmatched);
                    }
                }
                break;
            }
            case FieldKind.Component when next is JsonObject component:
            {
                var previousComponent = previous as JsonObject;
                if (component["key"] is null && previousComponent is not null && Text(previousComponent["key"]) is { } oldKey &&
                    TypeOf(previousComponent) == TypeOf(component) && (inheritUnmatched || context == MatchedContext.MatchedItem) && keys.Used.Add(oldKey))
                {
                    component["key"] = oldKey;
                }
                if (component["fields"] is JsonObject componentFields && TypeOf(component) is { } typeKey &&
                    (schema.FindTypeOrAlias(typeKey) ?? schema.FindType(typeKey)) is { } type)
                {
                    var previousFields = previousComponent is not null && TypeOf(previousComponent) == typeKey
                        ? previousComponent["fields"] as JsonObject
                        : null;
                    SettleFields(keys, type, field.ChildContext(context), previousFields, componentFields, pointer + "/fields", inheritUnmatched);
                }
                break;
            }
            case FieldKind.Object when field.Object is { } objectSchema && next is JsonObject objectValue:
                SettleFields(keys, objectSchema, field.ChildContext(context), previous as JsonObject, objectValue, pointer, inheritUnmatched);
                break;
            case FieldKind.RichText when field.Components.Count > 0:
                SettleRichTextComponentKeys(keys, field, context, previous as JsonObject, next as JsonObject, pointer, inheritUnmatched);
                break;
        }
    }

    private static void SettleFields(KeyContext keys, IFieldSet set, MatchedContext context, JsonObject? previousFields, JsonObject? nextFields,
        string pointer, bool inheritUnmatched)
    {
        if (nextFields is null) return;
        foreach (var field in set.Fields)
        {
            if (nextFields.TryGetPropertyValue(field.Key, out var nextValue))
            {
                var previousValue = previousFields is not null && previousFields.TryGetPropertyValue(field.Key, out var value) ? value : null;
                SettleKeys(keys, field, context, previousValue, nextValue, pointer + "/" + field.Key, inheritUnmatched);
            }
        }
    }

    private static void SettleRichTextComponentKeys(KeyContext keys, FieldSchema field, MatchedContext context, JsonObject? previousDocument,
        JsonObject? nextDocument, string pointer, bool inheritUnmatched)
    {
        if (nextDocument?["content"] is not JsonArray nextBlocks) return;
        var schema = keys.Schema;
        var previousBlocks = previousDocument?["content"] as JsonArray;
        var componentContext = field.ChildContext(context);
        for (var i = 0; i < nextBlocks.Count; i++)
        {
            if (nextBlocks[i] is not JsonObject node || (string?)node["type"] != "component" || node["attrs"] is not JsonObject attrs) continue;
            var previousAttrs = previousBlocks is not null && i < previousBlocks.Count && previousBlocks[i] is JsonObject previousNode &&
                (string?)previousNode["type"] == "component" ? previousNode["attrs"] as JsonObject : null;
            if (inheritUnmatched && attrs["key"] is null && previousAttrs is not null && Text(previousAttrs["key"]) is { } oldKey &&
                TypeOf(previousAttrs) == TypeOf(attrs) && keys.Used.Add(oldKey))
            {
                attrs["key"] = oldKey;
            }
            if (attrs["fields"] is JsonObject attrsFields && TypeOf(attrs) is { } typeKey &&
                (schema.FindTypeOrAlias(typeKey) ?? schema.FindType(typeKey)) is { } type)
            {
                var previousFields = previousAttrs is not null && TypeOf(previousAttrs) == typeKey ? previousAttrs["fields"] as JsonObject : null;
                SettleFields(keys, type, componentContext, previousFields, attrsFields, $"{pointer}/content/{i}/attrs/fields", inheritUnmatched);
            }
        }
    }

    private static void PrepareKeys(KeyContext keys, FieldSchema field, MatchedContext context, JsonArray? previousList, JsonArray nextList, string pointer)
    {
        var old = (previousList ?? []).OfType<JsonObject>().ToList();
        var next = nextList.OfType<JsonObject>().ToList();
        var hasKeyless = next.Count != nextList.Count || next.Any(item => Text(item["key"]) is null);
        var positional = hasKeyless && old.Count == next.Count;
        for (var i = 0; positional && i < next.Count; i++)
        {
            var oldKey = Text(old[i]["key"]);
            var named = Text(next[i]["key"]);
            positional = oldKey is not null && (named is null ? !keys.Used.Contains(oldKey) : named == oldKey) && SameItemType(field, old[i], next[i]);
        }
        if (positional)
        {
            for (var i = 0; i < next.Count; i++)
            {
                var oldKey = old[i]["key"]!.GetValue<string>();
                next[i]["key"] = oldKey;
                keys.Used.Add(oldKey);
            }
            keys.Warnings.Add(new WriteWarning("matchedListKeys", pointer,
                "The matched list was sent without keys, so its items took the stored keys by position and type."));
        }
        else if (hasKeyless)
        {
            var oldKeys = old.Select(item => Text(item["key"])).OfType<string>().ToHashSet(StringComparer.Ordinal);
            var nextKeys = next.Select(item => Text(item["key"])).OfType<string>().ToHashSet(StringComparer.Ordinal);
            if (oldKeys.Any(key => !nextKeys.Contains(key) && !keys.InField(key)))
            {
                keys.Warnings.Add(new WriteWarning("matchedListKeys", pointer,
                    "The matched list was sent without keys and an existing item goes away, so the other languages' texts in it were replaced."));
            }
        }
        var oldByKey = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var item in old)
        {
            if (Text(item["key"]) is { } key) oldByKey.TryAdd(key, item);
        }
        for (var i = 0; i < next.Count; i++)
        {
            JsonObject? previousItem = positional
                ? (i < old.Count ? old[i] : null)
                : Text(next[i]["key"]) is { } key
                    ? oldByKey.TryGetValue(key, out var found) ? found : keys.PreviousAnywhere(key)
                    : null;
            SettleItem(keys, field, context, previousItem, next[i], $"{pointer}/{i}", inheritUnmatched: true);
        }
    }

    private static void SettleItem(KeyContext keys, FieldSchema field, MatchedContext context, JsonObject? previousItem, JsonObject nextItem,
        string pointer, bool inheritUnmatched)
    {
        if (nextItem["fields"] is not JsonObject nextFields || ItemSet(keys.Schema, field, nextItem) is not { } set) return;
        var previousFields = previousItem?["fields"] as JsonObject;
        if (field.Kind != FieldKind.Objects && previousItem is not null && !SameItemType(field, previousItem, nextItem)) previousFields = null;
        SettleFields(keys, set, field.ChildContext(context), previousFields, nextFields, pointer + "/fields", inheritUnmatched);
    }

    private sealed class KeyContext(ContentSchema schema, List<WriteWarning> warnings, HashSet<string> used, FieldSchema? rootField, JsonNode? wholePrevious,
        Func<JsonNode?>? wholeNext)
    {
        private Dictionary<string, JsonObject>? _previous;
        private HashSet<string>? _fieldKeys;

        public ContentSchema Schema { get; } = schema;

        public List<WriteWarning> Warnings { get; } = warnings;

        public HashSet<string> Used { get; } = used;

        public JsonObject? PreviousAnywhere(string key)
        {
            if (rootField is null) return null;
            _previous ??= IndexItems(Schema, rootField, MatchedContext.Entry, wholePrevious);
            return _previous.GetValueOrDefault(key);
        }

        public bool InField(string key)
        {
            _fieldKeys ??= FieldKeys();
            return _fieldKeys.Contains(key);
        }

        private HashSet<string> FieldKeys()
        {
            if (rootField is null || wholeNext?.Invoke() is not { } whole)
            {
                return [];
            }
            var holder = new JsonObject { [rootField.Key] = whole.DeepClone() };
            return ComponentKeys.Collect(Schema, new OneField(rootField), holder);
        }
    }

    private sealed class OneField(FieldSchema field) : IFieldSet
    {
        public IReadOnlyList<FieldSchema> Fields { get; } = [field];

        public FieldSchema? FindField(string key) => key == field.Key ? field : null;
    }

    internal static Dictionary<string, JsonObject> IndexItems(ContentSchema schema, FieldSchema rootField, MatchedContext rootContext, JsonNode? root)
    {
        var map = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        WalkList(rootField, rootContext, root as JsonArray);
        return map;

        void WalkList(FieldSchema listField, MatchedContext listContext, JsonArray? list)
        {
            foreach (var node in list ?? [])
            {
                if (node is not JsonObject item) continue;
                if (Text(item["key"]) is { } key) map.TryAdd(key, item);
                if (!Shared(item) && ItemSet(schema, listField, item) is { } set)
                {
                    WalkFields(set, listField.ChildContext(listContext), item["fields"] as JsonObject);
                }
            }
        }

        void WalkFields(IFieldSet set, MatchedContext context, JsonObject? fields)
        {
            if (fields is null) return;
            foreach (var inner in set.Fields)
            {
                if (inner.IsItemInvariant(context)) continue;
                if (inner.IsMatchedList(context)) WalkList(inner, context, fields[inner.Key] as JsonArray);
                else if (inner.Kind == FieldKind.Component && fields[inner.Key] is JsonObject component && !Shared(component))
                {
                    if (ItemSet(schema, inner, component) is { } type) WalkFields(type, inner.ChildContext(context), component["fields"] as JsonObject);
                }
                else if (inner.Kind == FieldKind.Object && inner.Object is { } plain && fields[inner.Key] is JsonObject value)
                {
                    WalkFields(plain, inner.ChildContext(context), value);
                }
            }
        }
    }

    private sealed class CarryState
    {
        private readonly FieldSchema _field;
        private readonly MatchedContext _context;
        private readonly JsonArray _before, _after, _other;
        private readonly Action? _step;
        private Dictionary<string, JsonObject>? _beforeIndex, _afterIndex, _otherIndex;
        private readonly HashSet<string> _used = new(StringComparer.Ordinal);

        public ContentSchema Schema { get; }

        public bool ReplacementLost { get; private set; }

        public void MarkReplacementLost() => ReplacementLost = true;

        public CarryState(ContentSchema schema, FieldSchema field, MatchedContext context, JsonArray before, JsonArray after, JsonArray other, Action? step)
        {
            (Schema, _field, _context, _before, _after, _other, _step) = (schema, field, context, before, after, other, step);
        }

        public void Step() => _step?.Invoke();

        public JsonObject? Prior(string? key, Dictionary<string, JsonObject> local) =>
            key is null ? null : local.TryGetValue(key, out var item) ? item : Index(_before, ref _beforeIndex).GetValueOrDefault(key);

        public JsonObject? Other(string? key, Dictionary<string, JsonObject> local) =>
            key is null ? null : local.TryGetValue(key, out var item) ? item : Index(_other, ref _otherIndex).GetValueOrDefault(key);

        public bool WriterAfterHas(string key, Dictionary<string, JsonObject> local) => local.ContainsKey(key) || WriterAfterHas(key);

        public bool WriterBeforeHas(string key, Dictionary<string, JsonObject> local) => local.ContainsKey(key) || WriterBeforeHas(key);

        public bool WriterAfterHas(string key) => Index(_after, ref _afterIndex).ContainsKey(key);

        public bool WriterBeforeHas(string key) => Index(_before, ref _beforeIndex).ContainsKey(key);

        public void MarkUsed(string key) => _used.Add(key);

        public bool IsUsed(string key) => _used.Contains(key);

        private Dictionary<string, JsonObject> Index(JsonArray root, ref Dictionary<string, JsonObject>? cache) =>
            cache ??= IndexItems(Schema, _field, _context, root);
    }

    private static (JsonArray List, bool Changed) CarryList(CarryState state, FieldSchema field, MatchedContext context, JsonArray beforeArray,
        JsonArray afterArray, JsonArray otherArray)
    {
        var (localBefore, localAfter, localOther) = (KeyMap(beforeArray), KeyMap(afterArray), KeyMap(otherArray));
        var result = new JsonArray();
        foreach (var node in afterArray)
        {
            state.Step();
            if (node is not JsonObject current)
            {
                result.Add(node?.DeepClone());
                continue;
            }
            var key = Text(current["key"]);
            var prior = key is null ? null : state.Prior(key, localBefore);
            var other = key is null ? null : state.Other(key, localOther);
            if (key is not null && other is not null) state.MarkUsed(key);
            if (CarryItem(state, field, context, current, prior, other) is { } carried) result.Add((JsonNode?)carried);
        }
        foreach (var node in otherArray)
        {
            state.Step();
            if (node is not JsonObject other) continue;
            var key = Text(other["key"]);
            if (key is null)
            {
                result.Add((JsonNode?)other.DeepClone());
                continue;
            }
            if (!state.IsUsed(key) && !state.WriterAfterHas(key, localAfter) && !state.WriterBeforeHas(key, localBefore))
            {
                result.Add((JsonNode?)CarryLeftover(state, field, context, other));
                state.MarkUsed(key);
            }
        }
        return (result, !SameNode(otherArray, result));
    }

    private static JsonObject CarryLeftover(CarryState state, FieldSchema field, MatchedContext context, JsonObject other)
    {
        var result = (JsonObject)other.DeepClone();
        if (!Shared(other) && ItemSet(state.Schema, field, other) is { } set && other["fields"] is JsonObject fields)
        {
            result["fields"] = PruneLeftovers(state, set, field.ChildContext(context), fields);
        }
        return result;
    }

    /// <summary>
    /// Keeps another language's fields while it has a component or object the writer doesn't, but removes items of
    /// matched lists inside them whose keys the write has elsewhere (or had and removed): keys are unique in a part,
    /// so leaving one would make carrying an item with that key duplicate it.
    /// </summary>
    private static JsonObject PruneLeftovers(CarryState state, IFieldSet set, MatchedContext context, JsonObject fields)
    {
        var kept = (JsonObject)fields.DeepClone();
        foreach (var inner in set.Fields)
        {
            if (inner.IsItemInvariant(context) || !fields.TryGetPropertyValue(inner.Key, out var value)) continue;
            if (inner.IsMatchedList(context) && value is JsonArray list)
            {
                var items = new JsonArray();
                foreach (var node in list)
                {
                    if (node is not JsonObject item) continue;
                    var key = Text(item["key"]);
                    if (key is not null && (state.IsUsed(key) || state.WriterAfterHas(key) || state.WriterBeforeHas(key))) continue;
                    items.Add((JsonNode?)CarryLeftover(state, inner, context, item));
                }
                kept[inner.Key] = items;
            }
            else if (inner.Kind == FieldKind.Component && value is JsonObject component && !Shared(component))
            {
                kept[inner.Key] = CarryLeftover(state, inner, context, component);
            }
            else if (inner.Kind == FieldKind.Object && inner.Object is not null && value is JsonObject obj)
            {
                kept[inner.Key] = CarryLeftover(state, inner, context, obj);
            }
        }
        return kept;
    }

    private static (JsonNode? Value, bool Changed) PruneSingleComponent(CarryState state, FieldSchema field, MatchedContext context, JsonObject other)
    {
        var result = (JsonObject)other.DeepClone();
        if (!Shared(other) && FindType(state.Schema, TypeOf(other)) is { } type && other["fields"] is JsonObject fields)
        {
            result["fields"] = PruneLeftovers(state, type, field.ChildContext(context), fields);
        }
        return (result, !SameNode(result, other));
    }

    private static (JsonNode? Value, bool Changed) PruneSingleObject(CarryState state, ObjectSchema type, MatchedContext context, JsonObject other)
    {
        var result = PruneLeftovers(state, type, context, other);
        return (result, !SameNode(result, other));
    }

    private static JsonObject? CarryItem(CarryState state, FieldSchema field, MatchedContext context, JsonObject current, JsonObject? priorRaw,
        JsonObject? otherRaw)
    {
        if (Shared(current)) return CarryShared(current, otherRaw);
        if (!SameItemShape(field, current, otherRaw)) return FreshItem(state, field, context, current);
        var mode = SameItemShape(field, current, priorRaw) ? ItemMode.Carry : ItemMode.Reuse;
        var result = (JsonObject)otherRaw!.DeepClone();
        result["key"] = current["key"]?.DeepClone();
        if (field.Kind != FieldKind.Objects && current.ContainsKey("type")) result["type"] = current["type"]?.DeepClone();
        if (ItemSet(state.Schema, field, current) is { } set)
        {
            if (result["fields"] is not JsonObject resultFields) result["fields"] = resultFields = new JsonObject();
            result["fields"] = CarryFields(state, set, field.ChildContext(context), mode,
                mode == ItemMode.Carry ? priorRaw!["fields"] as JsonObject : null,
                current["fields"] as JsonObject, otherRaw["fields"] as JsonObject, resultFields);
        }
        return result;
    }

    private static JsonObject CarryShared(JsonObject current, JsonObject? other)
    {
        var result = other is null ? (JsonObject)current.DeepClone() : (JsonObject)other.DeepClone();
        if (other is not null)
        {
            if (current.ContainsKey("key")) result["key"] = current["key"]?.DeepClone();
            if (current.ContainsKey("type")) result["type"] = current["type"]?.DeepClone();
            result["ref"] = current["ref"]?.DeepClone();
        }
        result.Remove("fields");
        return result;
    }

    private static JsonObject CarryFields(CarryState state, IFieldSet set, MatchedContext context, ItemMode mode, JsonObject? priorFields,
        JsonObject? afterFields, JsonObject? otherFields, JsonObject? resultFields)
    {
        var result = resultFields ?? new JsonObject();
        foreach (var field in set.Fields)
        {
            state.Step();
            var (prior, current, other) = (Field(priorFields, field), Field(afterFields, field), Field(otherFields, field));
            if (field.IsItemInvariant(context))
            {
                if (mode != ItemMode.Carry)
                {
                    result[field.Key] = afterFields is not null && afterFields.TryGetPropertyValue(field.Key, out var value)
                        ? value?.DeepClone()
                        : field.CreateDefault();
                }
                else if (!SameNode(prior, current)) result[field.Key] = current?.DeepClone();
                continue;
            }
            if (field.IsMatchedList(context))
            {
                var nested = CarryList(state, field, context, prior as JsonArray ?? [], current as JsonArray ?? [],
                    mode == ItemMode.Fresh ? [] : other as JsonArray ?? []);
                if (nested.Changed || mode == ItemMode.Fresh || !result.ContainsKey(field.Key)) result[field.Key] = nested.List;
                continue;
            }
            if (field.Kind == FieldKind.Component)
            {
                var carried = CarrySingleComponent(state, field, context, mode, prior as JsonObject, current as JsonObject, other as JsonObject);
                if (carried.Changed || mode == ItemMode.Fresh || !result.ContainsKey(field.Key)) result[field.Key] = carried.Value;
                continue;
            }
            if (field.Kind == FieldKind.Object && field.Object is { } objectSchema)
            {
                var carried = CarrySingleObject(state, field, objectSchema, context, mode, prior as JsonObject, current as JsonObject, other as JsonObject);
                if (carried.Changed || mode == ItemMode.Fresh || !result.ContainsKey(field.Key)) result[field.Key] = carried.Value;
                continue;
            }
            if (mode == ItemMode.Fresh) result[field.Key] = field.CreateDefault();
        }
        if (mode == ItemMode.Fresh && afterFields is not null)
        {
            foreach (var (key, value) in afterFields)
            {
                if (UnknownFields.IsUnknown(set, key) &&
                    UnknownFields.AppliedFields(set, key).Any(f => !f.Retired && f.IsItemInvariant(context)))
                {
                    result[key] = value?.DeepClone();
                }
            }
        }
        return result;
    }

    private static (JsonNode? Value, bool Changed) CarrySingleComponent(CarryState state, FieldSchema field, MatchedContext context,
        ItemMode mode, JsonObject? prior, JsonObject? current, JsonObject? other)
    {
        if (mode == ItemMode.Fresh)
        {
            var fresh = current is null ? field.CreateDefault() : FreshItem(state, field, context, current);
            return (fresh, !SameNode(fresh, other));
        }
        if (mode == ItemMode.Reuse)
        {
            if (current is null) return other is null ? ((JsonNode?)null, false) : PruneSingleComponent(state, field, context, other);
            if (other is not null && SameSingleShape(current, other))
            {
                var reused = CarryPairedComponent(state, field, context, mode, null, current, other);
                return (reused, !SameNode(reused, other));
            }
            var fresh = FreshItem(state, field, context, current);
            if (HasComponentTexts(state, field, context, other)) state.MarkReplacementLost();
            return (fresh, !SameNode(fresh, other));
        }
        if (prior is null && current is null) return other is null ? ((JsonNode?)null, false) : PruneSingleComponent(state, field, context, other);
        if (prior is null || current is null || !SameSingleShape(prior, current) || (Shared(current) && !SameNode(prior["ref"], current["ref"])))
        {
            var fresh = current is null ? field.CreateDefault() : FreshItem(state, field, context, current);
            if (HasComponentTexts(state, field, context, other)) state.MarkReplacementLost();
            return (fresh, !SameNode(fresh, other));
        }
        if (Shared(current))
        {
            if (other is null || !Shared(other) || TypeOf(other) != TypeOf(current))
            {
                var fresh = FreshItem(state, field, context, current);
                if (HasComponentTexts(state, field, context, other)) state.MarkReplacementLost();
                return (fresh, !SameNode(fresh, other));
            }
            var shared = (JsonObject)other.DeepClone();
            shared["key"] = current["key"]?.DeepClone();
            shared["type"] = current["type"]?.DeepClone();
            shared["ref"] = current["ref"]?.DeepClone();
            shared.Remove("fields");
            return (shared, !SameNode(shared, other));
        }
        if (other is null || Shared(other) || TypeOf(other) != TypeOf(current))
        {
            return other is not null && !Shared(other) && TypeOf(other) != TypeOf(current)
                ? PruneSingleComponent(state, field, context, other)
                : (other, false);
        }
        var carried = CarryPairedComponent(state, field, context, mode, prior, current, other);
        return (carried, !SameNode(carried, other));
    }

    private static JsonObject CarryPairedComponent(CarryState state, FieldSchema field, MatchedContext context, ItemMode mode,
        JsonObject? prior, JsonObject current, JsonObject other)
    {
        var typeKey = TypeOf(current);
        var type = typeKey is null ? null : state.Schema.FindTypeOrAlias(typeKey) ?? state.Schema.FindType(typeKey);
        if (type is null) return (JsonObject)other.DeepClone();
        var carried = (JsonObject)other.DeepClone();
        carried["key"] = current["key"]?.DeepClone();
        carried["fields"] = CarryFields(state, type, field.ChildContext(context), mode,
            mode == ItemMode.Reuse ? null : prior?["fields"] as JsonObject,
            current["fields"] as JsonObject, other["fields"] as JsonObject, carried["fields"] as JsonObject);
        return carried;
    }

    private static (JsonNode? Value, bool Changed) CarrySingleObject(CarryState state, FieldSchema field, ObjectSchema objectSchema,
        MatchedContext context, ItemMode mode, JsonObject? prior, JsonObject? current, JsonObject? other)
    {
        var childContext = field.ChildContext(context);
        if (mode == ItemMode.Fresh)
        {
            var fresh = current is null ? field.CreateDefault() : FreshFields(state, objectSchema, childContext, current);
            return (fresh, !SameNode(fresh, other));
        }
        if (mode == ItemMode.Reuse && current is null) return other is null ? ((JsonNode?)null, false) : PruneSingleObject(state, objectSchema, childContext, other);
        if (mode == ItemMode.Reuse && other is null || mode == ItemMode.Carry && prior is null && current is not null)
        {
            var fresh = FreshFields(state, objectSchema, childContext, current!);
            if (other is not null && HasDirectLanguageTexts(state, objectSchema, childContext, other)) state.MarkReplacementLost();
            return (fresh, !SameNode(fresh, other));
        }
        if (mode == ItemMode.Carry && prior is null && current is null) return other is null ? ((JsonNode?)null, false) : PruneSingleObject(state, objectSchema, childContext, other);
        if (current is null)
        {
            if (other is not null && HasDirectLanguageTexts(state, objectSchema, childContext, other)) state.MarkReplacementLost();
            return (field.CreateDefault(), !SameNode(field.CreateDefault(), other));
        }
        if (other is null) return (null, false);
        var carried = (JsonObject)other.DeepClone();
        var fields = CarryFields(state, objectSchema, childContext, mode, mode == ItemMode.Reuse ? null : prior, current, other, carried);
        return (fields, !SameNode(fields, other));
    }

    private static JsonObject? FreshItem(CarryState state, FieldSchema field, MatchedContext context, JsonObject after)
    {
        if (Shared(after))
        {
            var shared = (JsonObject)after.DeepClone();
            shared.Remove("fields");
            return shared;
        }
        if (field.Kind == FieldKind.Objects)
        {
            var item = CopyItemExtras(after);
            item["key"] = after["key"]?.DeepClone();
            item["fields"] = FreshFields(state, field.Object!, field.ChildContext(context), after["fields"] as JsonObject);
            return item;
        }
        var typeKey = TypeOf(after);
        var type = typeKey is null ? null : state.Schema.FindTypeOrAlias(typeKey) ?? state.Schema.FindType(typeKey);
        if (type is null) return (JsonObject)after.DeepClone();
        var component = CopyItemExtras(after);
        component["key"] = after["key"]?.DeepClone();
        component["type"] = type.Key;
        component["fields"] = FreshFields(state, type, field.ChildContext(context), after["fields"] as JsonObject);
        return component;
    }

    private static JsonObject FreshFields(CarryState state, IFieldSet set, MatchedContext context, JsonObject? after) =>
        CarryFields(state, set, context, ItemMode.Fresh, null, after, null, null);

    private static JsonObject CopyItemExtras(JsonObject item)
    {
        var copy = new JsonObject();
        foreach (var (key, value) in item) if (key is not ("key" or "type" or "componentType" or "fields" or "ref" or "sys")) copy[key] = value?.DeepClone();
        return copy;
    }

    private static bool HasLost(CarryState state, FieldSchema field, MatchedContext context, JsonArray beforeRoot, JsonArray afterRoot, bool otherResult)
    {
        if (beforeRoot.Count == 0) return false;
        var result = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        var afterKeys = new HashSet<string>(StringComparer.Ordinal);
        CollectList(field, context, afterRoot);
        return WalkList(field, context, beforeRoot);

        void CollectList(FieldSchema listField, MatchedContext listContext, JsonArray list)
        {
            foreach (var node in list)
            {
                if (node is not JsonObject item) continue;
                if (Text(item["key"]) is { } key) afterKeys.Add(key);
                if (Identity(listField, item) is { } id) result[id] = item;
                if (!Shared(item) && ItemSet(state.Schema, listField, item) is { } set)
                {
                    CollectFields(set, listField.ChildContext(listContext), item["fields"] as JsonObject);
                }
            }
        }

        void CollectFields(IFieldSet set, MatchedContext fieldsContext, JsonObject? fields)
        {
            foreach (var inner in set.Fields)
            {
                if (fields is null || inner.IsItemInvariant(fieldsContext)) continue;
                if (inner.IsMatchedList(fieldsContext)) CollectList(inner, fieldsContext, fields[inner.Key] as JsonArray ?? []);
                else if (inner.Kind == FieldKind.Component && fields[inner.Key] is JsonObject component && !Shared(component) &&
                    ItemSet(state.Schema, inner, component) is { } type)
                {
                    CollectFields(type, inner.ChildContext(fieldsContext), component["fields"] as JsonObject);
                }
                else if (inner.Kind == FieldKind.Object && inner.Object is { } plain && fields[inner.Key] is JsonObject value)
                {
                    CollectFields(plain, inner.ChildContext(fieldsContext), value);
                }
            }
        }

        bool WalkList(FieldSchema listField, MatchedContext listContext, JsonArray list)
        {
            foreach (var node in list)
            {
                if (node is not JsonObject item) continue;
                var key = Text(item["key"]);
                var resultItem = Identity(listField, item) is { } id && result.TryGetValue(id, out var found) ? found : null;
                var removed = key is not null ? !afterKeys.Contains(key) : resultItem is null;
                if (Shared(item))
                {
                    if (removed) continue;
                    if (resultItem is null || !Shared(resultItem)) return true;
                    continue;
                }
                if (resultItem is null && HasDirectTexts(state, listField, listContext, item)) return true;
                if (ItemSet(state.Schema, listField, item) is { } set &&
                    WalkFields(set, listField.ChildContext(listContext), item["fields"] as JsonObject, resultItem?["fields"] as JsonObject, removed)) return true;
            }
            return false;
        }

        bool WalkFields(IFieldSet set, MatchedContext fieldsContext, JsonObject? beforeFields, JsonObject? afterFields, bool removed = false)
        {
            if (beforeFields is null) return false;
            foreach (var inner in set.Fields)
            {
                if (inner.IsItemInvariant(fieldsContext) || !beforeFields.TryGetPropertyValue(inner.Key, out var beforeValue)) continue;
                var afterValue = afterFields is not null && afterFields.TryGetPropertyValue(inner.Key, out var value) ? value : null;
                if (inner.IsMatchedList(fieldsContext) && beforeValue is JsonArray list && WalkList(inner, fieldsContext, list)) return true;
                if (inner.Kind == FieldKind.Component && beforeValue is JsonObject component &&
                    WalkComponent(inner, fieldsContext, component, afterValue as JsonObject, removed)) return true;
                if (inner.Kind == FieldKind.Object && inner.Object is { } plain && beforeValue is JsonObject obj &&
                    WalkObject(inner, plain, fieldsContext, obj, afterValue as JsonObject, removed)) return true;
            }
            return false;
        }

        bool WalkComponent(FieldSchema componentField, MatchedContext fieldsContext, JsonObject beforeComponent, JsonObject? afterComponent, bool removed)
        {
            if (Shared(beforeComponent))
            {
                if (removed) return false;
                if (afterComponent is not null && Shared(afterComponent) && TypeOf(afterComponent) == TypeOf(beforeComponent))
                {
                    return false;
                }
                return true;
            }
            var sameType = afterComponent is not null && !Shared(afterComponent) && TypeOf(afterComponent) == TypeOf(beforeComponent);
            if (!sameType)
            {
                if (HasComponentDirectTexts(state, componentField, fieldsContext, beforeComponent)) return true;
                var beforeType = FindType(state.Schema, TypeOf(beforeComponent));
                return beforeType is not null &&
                    WalkFields(beforeType, componentField.ChildContext(fieldsContext), beforeComponent["fields"] as JsonObject, null, removed);
            }
            var type = FindType(state.Schema, TypeOf(afterComponent!));
            if (otherResult && type is not null && DirectTextsLost(state.Schema, type, componentField.ChildContext(fieldsContext),
                beforeComponent["fields"] as JsonObject, afterComponent!["fields"] as JsonObject))
            {
                return true;
            }
            return type is not null &&
                WalkFields(type, componentField.ChildContext(fieldsContext), beforeComponent["fields"] as JsonObject, afterComponent!["fields"] as JsonObject, removed);
        }

        bool WalkObject(FieldSchema objectField, ObjectSchema objectSchema, MatchedContext fieldsContext, JsonObject beforeObject, JsonObject? afterObject, bool removed)
        {
            var childContext = objectField.ChildContext(fieldsContext);
            if (afterObject is null)
            {
                return HasDirectLanguageTexts(state, objectSchema, childContext, beforeObject) ||
                    WalkFields(objectSchema, childContext, beforeObject, null, removed);
            }
            if (otherResult && DirectTextsLost(state.Schema, objectSchema, childContext, beforeObject, afterObject)) return true;
            return WalkFields(objectSchema, childContext, beforeObject, afterObject, removed);
        }
    }

    private static string? Identity(FieldSchema field, JsonObject item) =>
        Text(item["key"]) is not { } key ? null :
        field.Kind == FieldKind.Objects ? "o:" + key : $"c:{key}:{(Shared(item) ? "s" : "e")}:{TypeOf(item)}";

    private static bool HasDirectTexts(CarryState state, FieldSchema field, MatchedContext context, JsonObject item) =>
        !Shared(item) && ItemSet(state.Schema, field, item) is { } set &&
        HasDirectLanguageTexts(state, set, field.ChildContext(context), item["fields"] as JsonObject);

    private static bool HasComponentDirectTexts(CarryState state, FieldSchema field, MatchedContext context, JsonObject component) =>
        !Shared(component) && FindType(state.Schema, TypeOf(component)) is { } type &&
        HasDirectLanguageTexts(state, type, field.ChildContext(context), component["fields"] as JsonObject);

    private static bool HasComponentTexts(CarryState state, FieldSchema field, MatchedContext context, JsonObject? component) =>
        component is not null && (Shared(component) || HasComponentDirectTexts(state, field, context, component));

    private static bool HasDirectLanguageTexts(CarryState state, IFieldSet set, MatchedContext context, JsonObject? fields)
    {
        if (fields is null) return false;
        foreach (var field in set.Fields)
        {
            if (field.IsItemInvariant(context) || !fields.TryGetPropertyValue(field.Key, out var value) || EmptyValue(field, value)) continue;
            if (field.IsMatchedList(context)) continue;
            if (field.Kind == FieldKind.Component)
            {
                if (value is JsonObject component && HasComponentDirectTexts(state, field, context, component)) return true;
                continue;
            }
            if (field.Kind == FieldKind.Object && field.Object is { } obj)
            {
                if (value is JsonObject inner && HasDirectLanguageTexts(state, obj, field.ChildContext(context), inner)) return true;
                continue;
            }
            return true;
        }
        foreach (var (key, value) in fields)
        {
            if (UnknownFields.IsUnknown(set, key) && value is not null &&
                !(value is JsonValue text && text.GetValueKind() == JsonValueKind.String && text.GetValue<string>().Length == 0))
            {
                return true;
            }
        }
        return false;
    }

    private static bool DirectTextsLost(ContentSchema schema, IFieldSet set, MatchedContext context, JsonObject? beforeFields, JsonObject? afterFields)
    {
        if (beforeFields is null) return false;
        foreach (var field in set.Fields)
        {
            if (field.IsItemInvariant(context) || field.IsMatchedList(context) ||
                field.Kind is FieldKind.Component or FieldKind.Object or FieldKind.Components or FieldKind.Objects)
            {
                continue;
            }
            if (!beforeFields.TryGetPropertyValue(field.Key, out var beforeValue) || EmptyValue(field, beforeValue)) continue;
            var afterValue = afterFields is not null && afterFields.TryGetPropertyValue(field.Key, out var value) ? value : null;
            if (!SameNode(beforeValue, afterValue)) return true;
        }
        return false;
    }

    private static bool SameNode(JsonNode? a, JsonNode? b) => StoredJson.Same(a, b);

    private static bool EmptyValue(FieldSchema field, JsonNode? value) =>
        value is null || JsonNode.DeepEquals(value, field.CreateDefault()) ||
        value is JsonValue text && text.GetValueKind() == JsonValueKind.String && text.GetValue<string>().Length == 0 ||
        value is JsonArray list && list.Count == 0 && field.IsList ||
        value is JsonObject doc && field.Kind == FieldKind.RichText && (string?)doc["type"] == "doc" &&
        doc["content"] is JsonArray content && content.Count == 0;

    private static Dictionary<string, JsonObject> KeyMap(JsonArray items)
    {
        var map = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var node in items)
        {
            if (node is JsonObject item && Text(item["key"]) is { } key) map.TryAdd(key, item);
        }
        return map;
    }

    private static IFieldSet? FindType(ContentSchema schema, string? key) => key is null ? null : schema.FindTypeOrAlias(key) ?? schema.FindType(key);

    private static IFieldSet? ItemSet(ContentSchema schema, FieldSchema field, JsonObject item) =>
        field.Kind is FieldKind.Objects or FieldKind.Object ? field.Object : FindType(schema, TypeOf(item));

    private static bool SameItemShape(FieldSchema field, JsonObject? a, JsonObject? b) =>
        a is not null && b is not null && Shared(a) == Shared(b) &&
        (field.Kind == FieldKind.Objects ? TypeOf(a) is null && TypeOf(b) is null : TypeOf(a) is { } type && type == TypeOf(b));

    private static bool SameItemType(FieldSchema field, JsonObject a, JsonObject b) =>
        field.Kind == FieldKind.Objects || TypeOf(a) is { } type && type == TypeOf(b);

    private static bool SameSingleShape(JsonObject a, JsonObject b) => TypeOf(a) == TypeOf(b) && Shared(a) == Shared(b);

    private static JsonNode? Field(JsonObject? fields, FieldSchema field) =>
        fields is not null && fields.TryGetPropertyValue(field.Key, out var value) ? value : null;

    private static string? TypeOf(JsonObject item) => (string?)(item["componentType"] ?? item["type"]);

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;

    private static bool Shared(JsonObject item) => item.ContainsKey("ref") || item["sys"]?["ref"] is JsonValue;
}
