using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Json;
using Aronia.Schema;
namespace Aronia.Content;
/// <summary>What carrying one language's change to a matched list into another language did: the other language's new
/// list, whether it differs, and whether texts are lost in either language.</summary>
public sealed record MatchedListCarry(JsonArray List, bool Changed, bool WriterLostTexts, bool OtherLostTexts);
/// <summary>Matched lists (docs/spec/03-content-model.md#components): pure carrying, restoring, key settling and loss comparison.</summary>
public static class MatchedLists
{
    private const string Alphabet = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";

    /// <summary>
    /// The context of a list's item fields when comparing or aligning: an entry's localized component list counts as
    /// matched whether or not <c>[Matched]</c> is on it yet, so keys, order, nested lists and <c>[Invariant]</c> item
    /// fields align as they will once it is.
    /// </summary>
    internal static MatchedContext ItemContext(FieldSchema field, MatchedContext context) =>
        context == MatchedContext.Entry && field.Kind == FieldKind.Components && field.Localized
            ? MatchedContext.MatchedItem
            : field.ChildContext(context);

    /// <summary>Gives a new key that isn't in <paramref name="taken"/> (which it extends).</summary>
    internal static string NewKey(HashSet<string> taken)
    {
        string key;
        do
        {
            key = RandomNumberGenerator.GetString(Alphabet, 4);
        }
        while (!taken.Add(key));
        return key;
    }

    /// <summary>
    /// The context one patch's keys settle in: the schema, warnings and used keys shared across the patch's changes,
    /// scoped per change to the top-level field it writes and the whole field value before and after the patch (read
    /// only when a keyless list loses an item).
    /// </summary>
    internal readonly record struct KeySettlement(ContentSchema Schema, List<WriteWarning> Warnings, HashSet<string> Used,
        FieldSchema? RootField, JsonNode? WholePrevious, Func<JsonNode?>? WholeNext)
    {
        public KeySettlement(ContentSchema schema, List<WriteWarning> warnings, HashSet<string> used)
            : this(schema, warnings, used, null, null, null)
        {
        }

        /// <summary>The settlement for one change, with the top-level field it writes and the value that field has before
        /// and after the whole patch (read only when a keyless list loses an item).</summary>
        public KeySettlement For(FieldSchema? rootField, JsonNode? wholePrevious, Func<JsonNode?>? wholeNext) =>
            this with { RootField = rootField, WholePrevious = wholePrevious, WholeNext = wholeNext };

        /// <summary>
        /// Settles keys in a written value against what the snapshot held at the same place: matched lists at every level
        /// compare with the list the item with the same key (or position when the outer list was paired so) held before,
        /// and a keyless component or object item keeps its stored key when its type is the same. Lists that aren't
        /// matched keep the pointer rule, and named keys stay. <paramref name="replaceItem"/> is a path that replaces one
        /// item of a list, which settles its fields under the item's context.
        /// </summary>
        public void Settle(FieldSchema field, MatchedContext context, JsonNode? previous, JsonNode? next, string pointer,
            bool inheritUnmatched, bool replaceItem)
        {
            var keys = new KeyContext(Schema, Warnings, Used, RootField, WholePrevious, WholeNext);
            if (replaceItem && next is JsonObject item)
            {
                SettleItem(keys, field, context, previous as JsonObject, item, pointer, inheritUnmatched);
                return;
            }
            SettleKeys(keys, field, context, previous, next, pointer, inheritUnmatched);
        }
    }

    /// <summary>Carries the difference between <paramref name="before"/> and <paramref name="after"/> into another language's list.</summary>
    public static MatchedListCarry Carry(ContentSchema schema, FieldSchema field, MatchedContext context, JsonArray? before, JsonArray? after,
        JsonArray? other) =>
        Carry(schema, field, context, before, after, other, null);
    /// <summary>
    /// As above, with <paramref name="restored"/>: what the other language held before, of which the texts of
    /// items that the carry adds or replaces are taken (an undo puts back every language's own texts). An item the
    /// other language has now keeps its current texts. With <paramref name="appendLeftovers"/>, items only the
    /// other language has go after the writer's items instead of keeping their place among them.
    /// </summary>
    internal static MatchedListCarry Carry(ContentSchema schema, FieldSchema field, MatchedContext context, JsonArray? before, JsonArray? after,
        JsonArray? other, Action? step, JsonArray? restored = null, bool appendLeftovers = false)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(field);
        JsonArray beforeList = before ?? [];
        JsonArray afterList = after ?? [];
        JsonArray otherList = other ?? [];
        var state = new CarryState(schema, field, context, beforeList, afterList, otherList, step, appendLeftovers);
        var result = CarryList(state, field, context, afterList, otherList, restored);
        var writerLost = FindLostTexts(schema, field, context, beforeList, afterList);
        var otherLost = FindLostTexts(schema, field, context, otherList, result.List);
        return new MatchedListCarry(result.List, result.Changed, writerLost, otherLost);
    }

    /// <summary>
    /// What a language starting fresh keeps when a patch gives values in a matched field: what the language starts with and the
    /// patch names nowhere stays, at every level, before the given items of its list. A given node pairs with the one of the same key
    /// wherever it stood, and a list sent without keys pairs by position as <see cref="KeySettlement"/> does. A nested value left out
    /// stays as it starts. Invariant values follow the patch.
    /// </summary>
    /// <param name="Schema">The model.</param>
    /// <param name="Start">What the field starts with, by key.</param>
    /// <param name="Named">Whether the patch names a key anywhere in the field.</param>
    internal sealed record UnseenState(ContentSchema Schema, Dictionary<string, JsonObject> Start, Func<string, bool> Named)
    {
        /// <summary>
        /// The value to write where the patch gives <paramref name="given"/>: a matched list, an item of one by its key
        /// (<paramref name="isItem"/>), a single component or a plain object. Any other value is as given.
        /// </summary>
        public JsonNode? Keep(FieldSchema field, MatchedContext context, bool isItem, JsonNode? start, JsonNode? given)
        {
            if (isItem || field.Kind == FieldKind.Component)
            {
                var old = given is JsonObject keyed && Text(keyed["key"]) is { } key ? Start.GetValueOrDefault(key) : start as JsonObject;
                return given is JsonObject node && old is not null && (isItem ? SameItemShape(field, node, old) : SameSingleShape(node, old))
                    ? KeepUnseenNode(this, field, context, old, node)
                    : given?.DeepClone();
            }
            if (field.IsMatchedList(context) && (given is null or JsonArray))
            {
                return KeepUnseenList(this, field, context, start as JsonArray ?? [], given as JsonArray ?? []);
            }
            return field.Object is { } set && field.Kind == FieldKind.Object && given is JsonObject plain && start is JsonObject startPlain
                ? KeepUnseenFields(this, set, field.ChildContext(context), startPlain, plain)
                : given?.DeepClone();
        }
    }

    private static JsonArray KeepUnseenList(UnseenState state, FieldSchema field, MatchedContext context, JsonArray start, JsonArray given)
    {
        var positional = PairsByPosition(state, field, start, given);
        var result = positional ? [] : (JsonArray)PruneField(state.Schema, field, context, start, state.Named)!;
        for (var i = 0; i < given.Count; i++)
        {
            var old = positional ? start[i] as JsonObject
                : given[i] is JsonObject named && Text(named["key"]) is { } key ? state.Start.GetValueOrDefault(key) : null;
            result.Add(given[i] is JsonObject item && old is not null && SameItemShape(field, item, old)
                ? (JsonNode?)KeepUnseenNode(state, field, context, old, item)
                : given[i]?.DeepClone());
        }
        return result;
    }

    /// <summary>Whether a list with items without keys takes the stored keys by position (<see cref="PrepareKeys"/>), so it leaves no item unnamed.</summary>
    private static bool PairsByPosition(UnseenState state, FieldSchema field, JsonArray start, JsonArray given) =>
        given.Count == start.Count && given.Any(node => node is JsonObject item && Text(item["key"]) is null) &&
        given.Zip(start).All(pair => pair is { First: JsonObject item, Second: JsonObject old } && Text(old["key"]) is { } oldKey &&
            (Text(item["key"]) is { } key ? key == oldKey : !state.Named(oldKey)) && SameItemType(field, old, item));

    private static JsonObject KeepUnseenNode(UnseenState state, FieldSchema field, MatchedContext context, JsonObject start, JsonObject given)
    {
        var result = (JsonObject)given.DeepClone();
        if (!Shared(given) && given["fields"] is JsonObject givenFields && start["fields"] is JsonObject startFields &&
            ItemSet(state.Schema, field, given) is { } set)
        {
            result["fields"] = KeepUnseenFields(state, set, ItemContext(field, context), startFields, givenFields);
        }
        return result;
    }

    private static JsonObject KeepUnseenFields(UnseenState state, IFieldSet set, MatchedContext context, JsonObject startFields, JsonObject givenFields)
    {
        var result = (JsonObject)givenFields.DeepClone();
        foreach (var inner in set.Fields)
        {
            if (inner.IsItemInvariant(context) || inner.Retired)
            {
                continue;
            }
            var startValue = Field(startFields, inner);
            var isGiven = givenFields.TryGetPropertyValue(inner.Key, out var givenValue);
            if (inner.IsMatchedList(context))
            {
                if (givenValue is null or JsonArray)
                {
                    result[inner.Key] = KeepUnseenList(state, inner, context, startValue as JsonArray ?? [], givenValue as JsonArray ?? []);
                }
            }
            else if (inner.Kind is not (FieldKind.Component or FieldKind.Object))
            {
                continue;
            }
            else if (!isGiven)
            {
                if (startValue is not null)
                {
                    result[inner.Key] = PruneField(state.Schema, inner, context, startValue, state.Named);
                }
            }
            else if (inner.Kind == FieldKind.Component && givenValue is JsonObject component)
            {
                var old = Text(component["key"]) is { } key ? state.Start.GetValueOrDefault(key) : startValue as JsonObject;
                if (old is not null && SameSingleShape(component, old))
                {
                    result[inner.Key] = KeepUnseenNode(state, inner, context, old, component);
                }
            }
            else if (inner.Object is { } objectSchema && givenValue is JsonObject plain && startValue is JsonObject startPlain)
            {
                result[inner.Key] = KeepUnseenFields(state, objectSchema, inner.ChildContext(context), startPlain, plain);
            }
        }
        return result;
    }

    /// <summary>Restores a version's tree and puts every node added since into its container in the restored tree (rule 8).</summary>
    internal static JsonArray Restore(ContentSchema schema, FieldSchema field, MatchedContext context, JsonArray? version, JsonArray? current,
        IReadOnlySet<string>? versionPartKeys = null)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(field);
        JsonArray versionList = version ?? [];
        JsonArray currentList = current ?? [];
        var versionKeys = versionPartKeys ?? IndexItems(schema, field, context, versionList).Keys.ToHashSet(StringComparer.Ordinal);
        var currentIndex = IndexItems(schema, field, context, currentList);
        return RestoreList(schema, field, context, versionList, currentList, versionKeys, currentIndex);
    }
    private static JsonArray RestoreList(ContentSchema schema, FieldSchema field, MatchedContext context, JsonArray version, JsonArray current,
        IReadOnlySet<string> versionKeys, Dictionary<string, JsonObject> currentIndex)
    {
        var result = new JsonArray();
        foreach (var node in version)
        {
            if (node is not JsonObject item)
            {
                result.Add(node?.DeepClone());
                continue;
            }
            var existing = Text(item["key"]) is { } key ? currentIndex.GetValueOrDefault(key) : null;
            result.Add((JsonNode?)RestoreNode(schema, field, context, item, existing, versionKeys, currentIndex));
        }
        foreach (var node in current)
        {
            if (node is not JsonObject item)
            {
                result.Add(node?.DeepClone());
                continue;
            }
            if (Text(item["key"]) is { } key && versionKeys.Contains(key)) continue;
            result.Add((JsonNode?)PruneItem(schema, field, context, item, versionKeys.Contains));
        }
        return result;
    }
    private static JsonObject RestoreNode(ContentSchema schema, FieldSchema field, MatchedContext context, JsonObject version, JsonObject? current,
        IReadOnlySet<string> versionKeys, Dictionary<string, JsonObject> currentIndex)
    {
        var result = (JsonObject)version.DeepClone();
        if (Shared(version) || ItemSet(schema, field, version) is not { } set || version["fields"] is not JsonObject versionFields)
        {
            return result;
        }
        var currentFields = current is not null && SameItemShape(field, version, current) ? current["fields"] as JsonObject : null;
        result["fields"] = RestoreFields(schema, set, field.ChildContext(context), versionFields, currentFields, (JsonObject)result["fields"]!,
            versionKeys, currentIndex);
        return result;
    }
    private static JsonObject RestoreSingleComponent(ContentSchema schema, FieldSchema field, MatchedContext context, JsonObject version, JsonObject? current,
        IReadOnlySet<string> versionKeys, Dictionary<string, JsonObject> currentIndex)
    {
        var result = (JsonObject)version.DeepClone();
        if (Shared(version) || current is null || !SameSingleShape(version, current) || FindType(schema, TypeOf(version)) is not { } type ||
            version["fields"] is not JsonObject versionFields || current["fields"] is not JsonObject currentFields)
        {
            return result;
        }
        result["fields"] = RestoreFields(schema, type, field.ChildContext(context), versionFields, currentFields, (JsonObject)result["fields"]!,
            versionKeys, currentIndex);
        return result;
    }
    private static JsonObject RestoreFields(ContentSchema schema, IFieldSet set, MatchedContext context, JsonObject version, JsonObject? current,
        JsonObject kept, IReadOnlySet<string> versionKeys, Dictionary<string, JsonObject> currentIndex)
    {
        var now = current ?? new JsonObject();
        foreach (var field in set.Fields)
        {
            if (!version.TryGetPropertyValue(field.Key, out var prior))
            {
                // A field the version doesn't have was added since: its value stays as the entry has it.
                kept[field.Key] = now.TryGetPropertyValue(field.Key, out var added)
                    ? added is null ? null : PruneField(schema, field, context, added, versionKeys.Contains)
                    : field.CreateDefault();
                continue;
            }
            if (field.IsItemInvariant(context)) continue;
            var hasCurrent = now.TryGetPropertyValue(field.Key, out var currentValue);
            var childContext = field.ChildContext(context);
            if (field.IsMatchedList(context))
            {
                kept[field.Key] = RestoreList(schema, field, context, prior as JsonArray ?? [],
                    hasCurrent ? currentValue as JsonArray ?? [] : [], versionKeys, currentIndex);
            }
            else if (field.Kind == FieldKind.Component)
            {
                if (prior is JsonObject component)
                {
                    // A single component is keyed: its current copy may have moved to another field or item.
                    var counterpart = Text(component["key"]) is { } key
                        ? currentIndex.GetValueOrDefault(key)
                        : hasCurrent ? currentValue as JsonObject : null;
                    kept[field.Key] = RestoreSingleComponent(schema, field, context, component, counterpart, versionKeys, currentIndex);
                }
                else if (hasCurrent && currentValue is JsonObject added && Text(added["key"]) is { } addedKey && !versionKeys.Contains(addedKey))
                {
                    // A single place the version left empty keeps an added component.
                    kept[field.Key] = PruneField(schema, field, context, added, versionKeys.Contains);
                }
                else kept[field.Key] = field.CreateDefault();
            }
            else if (field.Kind == FieldKind.Object && field.Object is { } objectSchema)
            {
                if (prior is JsonObject plain)
                {
                    var currentPlain = hasCurrent ? currentValue as JsonObject : null;
                    kept[field.Key] = RestoreFields(schema, objectSchema, childContext, plain, currentPlain, (JsonObject)kept[field.Key]!,
                        versionKeys, currentIndex);
                }
                else kept[field.Key] = field.CreateDefault();
            }
        }
        return kept;
    }
    /// <summary>The result of merging a shared draft's matched list into a changeset draft's list by item key.</summary>
    internal sealed record MatchedListMerge(JsonArray List, bool Changed, bool Replaced)
    {
        /// <summary>Whether a text the changeset had written is gone from the list, with no other text in its place.</summary>
        public bool LostTexts { get; init; }
    }

    /// <summary>
    /// Merges a shared draft's matched list into a changeset draft's list, both against the base the changeset draft
    /// was made from. Items are paired by key. Where only the shared draft changed a value, that change is taken.
    /// Where only the changeset changed it, the changeset keeps it, and an item only the changeset has stays with its
    /// texts. Where both changed the same value differently, the shared draft wins as for any other field and
    /// <see cref="MatchedListMerge.Replaced"/> is true; the same when one side removed an item the other changed. When
    /// both moved items so that a key would be in two places, the shared list is taken whole. With
    /// <paramref name="ignoreTexts"/>, for a never-published language, a text alone doesn't bring back an item the changeset
    /// removed, as in <see cref="CollectBringBack"/>.
    /// </summary>
    internal static MatchedListMerge Merge(ContentSchema schema, FieldSchema field, MatchedContext context,
        JsonArray? before, JsonArray? shared, JsonArray? changeset, bool ignoreTexts = false)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(field);
        var baseList = before ?? [];
        var sharedList = shared ?? [];
        var changesetList = changeset ?? [];
        var state = new MergeState { ChangesetItems = ignoreTexts ? IndexItems(schema, field, context, changesetList) : null };
        var list = MergeList(schema, field, context, baseList, sharedList, changesetList, state);
        if (RepeatsKey(schema, field, context, list))
        {
            list = (JsonArray)sharedList.DeepClone();
            state.Replaced = true;
            state.LostTexts |= FindLostTexts(schema, field, context, changesetList, list);
        }
        return new MatchedListMerge(list, !SameNode(changesetList, list), state.Replaced) { LostTexts = state.LostTexts };
    }

    private static bool RepeatsKey(ContentSchema schema, FieldSchema field, MatchedContext context, JsonArray list)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var repeats = false;
        WalkKeyed(schema, field, context, list, item => repeats |= Text(item["key"]) is { } key && !seen.Add(key));
        return repeats;
    }

    private sealed class MergeState
    {
        public bool Replaced { get; set; }

        public bool LostTexts { get; set; }

        /// <summary>The changeset's items when texts don't count: one that isn't among them was removed, and comes back only for another change.</summary>
        public Dictionary<string, JsonObject>? ChangesetItems { get; init; }

        /// <summary>Whether the changeset removed the item, and nothing but its texts differs in the shared draft.</summary>
        public bool StaysRemoved(ContentSchema schema, FieldSchema field, MatchedContext context, JsonObject? before, JsonObject shared) =>
            ChangesetItems is { } items && before is not null && Text(shared["key"]) is { } key && Text(before["key"]) == key && !items.ContainsKey(key) &&
            !ChangedForMerge(schema, field, context, before, shared, ignoreTexts: true);
    }

    private static string Shape(JsonObject item) => (Shared(item) ? "shared:" : "embedded:") + TypeOf(item);

    private static JsonArray MergeList(ContentSchema schema, FieldSchema field, MatchedContext context,
        JsonArray before, JsonArray shared, JsonArray changeset, MergeState state)
    {
        static Dictionary<string, JsonObject> TopLevel(JsonArray list)
        {
            var map = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
            foreach (var node in list)
            {
                if (node is JsonObject item && Text(item["key"]) is { } key)
                {
                    map.TryAdd(key, item);
                }
            }
            return map;
        }

        var baseIndex = TopLevel(before);
        var sharedIndex = TopLevel(shared);
        var changesetIndex = TopLevel(changeset);
        var merged = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var key in sharedIndex.Keys.Concat(changesetIndex.Keys).Distinct(StringComparer.Ordinal))
        {
            var hasBase = baseIndex.TryGetValue(key, out var baseItem);
            var hasShared = sharedIndex.TryGetValue(key, out var sharedItem);
            var hasChangeset = changesetIndex.TryGetValue(key, out var changesetItem);
            if (hasShared && hasChangeset)
            {
                merged[key] = MergeNode(schema, field, context, hasBase ? baseItem : null, sharedItem!, changesetItem!, state);
            }
            else if (hasShared)
            {
                // Added by the shared draft (no base), or changed there while the changeset removed it.
                if (!hasBase || (!SameNode(sharedItem, baseItem) && !state.StaysRemoved(schema, field, context, baseItem, sharedItem!)))
                {
                    merged[key] = (JsonObject)sharedItem!.DeepClone();
                    state.Replaced |= hasBase;
                }
            }
            else if (hasChangeset)
            {
                // Added by the changeset (no base). The shared draft's removal wins over a change there.
                if (!hasBase)
                {
                    merged[key] = (JsonObject)changesetItem!.DeepClone();
                }
                else if (!SameNode(changesetItem, baseItem))
                {
                    state.Replaced = true;
                    state.LostTexts |= FindLostTexts(schema, field, context, new JsonArray(changesetItem!.DeepClone()), []);
                }
            }
        }

        var baseOrder = baseIndex.Keys.ToList();
        var sharedOrder = sharedIndex.Keys.ToList();
        var changesetOrder = changesetIndex.Keys.ToList();
        var kept = merged.Keys.ToHashSet(StringComparer.Ordinal);
        var baseSet = baseOrder.ToHashSet(StringComparer.Ordinal);
        var sharedSet = sharedOrder.ToHashSet(StringComparer.Ordinal);
        var changesetSet = changesetOrder.ToHashSet(StringComparer.Ordinal);
        var sharedCommon = sharedOrder.Where(baseSet.Contains).ToList();
        var changesetCommon = changesetOrder.Where(baseSet.Contains).ToList();
        var sharedReordered = !sharedCommon.SequenceEqual(baseOrder.Where(sharedSet.Contains), StringComparer.Ordinal);
        var changesetReordered = !changesetCommon.SequenceEqual(baseOrder.Where(changesetSet.Contains), StringComparer.Ordinal);
        if (sharedReordered && changesetReordered && !sharedCommon.SequenceEqual(changesetCommon, StringComparer.Ordinal))
        {
            state.Replaced = true;
        }
        var preferred = sharedReordered ? sharedOrder : changesetOrder;
        var other = sharedReordered ? changesetOrder : sharedOrder;
        var order = new List<string>();
        foreach (var key in preferred)
        {
            if (kept.Contains(key) && !order.Contains(key, StringComparer.Ordinal))
            {
                order.Add(key);
            }
        }
        for (var i = 0; i < other.Count; i++)
        {
            var key = other[i];
            if (!kept.Contains(key) || order.Contains(key, StringComparer.Ordinal))
            {
                continue;
            }
            var at = -1;
            for (var j = i + 1; j < other.Count; j++)
            {
                if (order.IndexOf(other[j]) is var index and >= 0)
                {
                    at = index;
                    break;
                }
            }
            if (at >= 0)
            {
                order.Insert(at, key);
            }
            else
            {
                order.Add(key);
            }
        }
        foreach (var key in kept.Order(StringComparer.Ordinal))
        {
            if (!order.Contains(key, StringComparer.Ordinal))
            {
                order.Add(key);
            }
        }
        var result = new JsonArray();
        foreach (var key in order)
        {
            result.Add((JsonNode?)merged[key].DeepClone());
        }
        return result;
    }

    private static JsonObject MergeNode(ContentSchema schema, FieldSchema field, MatchedContext context,
        JsonObject? before, JsonObject shared, JsonObject changeset, MergeState state)
    {
        var sharedShape = Shape(shared);
        var changesetShape = Shape(changeset);
        if (sharedShape != changesetShape)
        {
            if (before is not null && SameNode(shared, before))
            {
                return (JsonObject)changeset.DeepClone();
            }
            if (before is null || !SameNode(changeset, before))
            {
                state.Replaced = true;
                state.LostTexts |= FindLostTexts(schema, field, context, new JsonArray(changeset.DeepClone()), new JsonArray(shared.DeepClone()));
            }
            return (JsonObject)shared.DeepClone();
        }
        var keys = changeset.Select(p => p.Key).Concat(shared.Select(p => p.Key))
            .Concat(before?.Select(p => p.Key) ?? [])
            .Where(k => k != "fields").Distinct(StringComparer.Ordinal).ToList();
        var result = new JsonObject();
        foreach (var key in keys)
        {
            JsonNode? baseValue = null, sharedValue = null, changesetValue = null;
            var hasBase = before is not null && before.TryGetPropertyValue(key, out baseValue);
            var hasShared = shared.TryGetPropertyValue(key, out sharedValue);
            var hasChangeset = changeset.TryGetPropertyValue(key, out changesetValue);
            MergeValueWithPresence(hasBase, baseValue, hasShared, sharedValue, hasChangeset, changesetValue, state,
                out var present, out var value);
            if (present)
            {
                result[key] = value;
            }
        }
        var resultShared = Shared(result);
        if (!resultShared)
        {
            var sharedFields = shared["fields"] as JsonObject;
            var changesetFields = changeset["fields"] as JsonObject;
            var baseFields = before?["fields"] as JsonObject;
            if (sharedFields is not null || changesetFields is not null || baseFields is not null)
            {
                if (ItemSet(schema, field, result) is { } set)
                {
                    result["fields"] = MergeFields(schema, set, field.ChildContext(context), baseFields, sharedFields, changesetFields, state);
                }
            }
        }
        return result;
    }

    private static void MergeValueWithPresence(bool hasBase, JsonNode? baseValue,
        bool hasShared, JsonNode? sharedValue, bool hasChangeset, JsonNode? changesetValue,
        MergeState state, out bool present, out JsonNode? value)
    {
        if (hasShared && hasChangeset)
        {
            present = true;
            value = MergeValue(hasBase ? baseValue : null, sharedValue, changesetValue, state);
            return;
        }
        if (hasShared)
        {
            if (!hasBase)
            {
                present = true;
                value = sharedValue?.DeepClone();
                return;
            }
            if (!SameNode(sharedValue, baseValue))
            {
                present = true;
                value = sharedValue?.DeepClone();
                state.Replaced = true;
                return;
            }
            present = false;
            value = null;
            return;
        }
        if (hasChangeset)
        {
            if (!hasBase)
            {
                present = true;
                value = changesetValue?.DeepClone();
                return;
            }
            if (!SameNode(changesetValue, baseValue))
            {
                present = false;
                value = null;
                state.Replaced = true;
                return;
            }
            present = false;
            value = null;
            return;
        }
        present = false;
        value = null;
    }

    private static bool IsEmptyText(JsonNode? value) =>
        value is null || value is JsonValue text && text.GetValueKind() == JsonValueKind.String && text.GetValue<string>().Length == 0;

    private static JsonNode? MergeValue(JsonNode? before, JsonNode? shared, JsonNode? changeset, MergeState state)
    {
        if (SameNode(shared, before))
        {
            return changeset?.DeepClone();
        }
        if (!SameNode(changeset, before) && !SameNode(shared, changeset))
        {
            state.Replaced = true;
            state.LostTexts |= IsEmptyText(shared) && !IsEmptyText(changeset);
        }
        return shared?.DeepClone();
    }

    private static JsonObject MergeFields(ContentSchema schema, IFieldSet set, MatchedContext fieldsContext,
        JsonObject? before, JsonObject? shared, JsonObject? changeset, MergeState state)
    {
        var keys = new List<string>();
        foreach (var field in set.Fields)
        {
            keys.Add(field.Key);
        }
        foreach (var key in (changeset?.Select(p => p.Key) ?? []).Concat(shared?.Select(p => p.Key) ?? [])
                     .Concat(before?.Select(p => p.Key) ?? []))
        {
            if (!keys.Contains(key, StringComparer.Ordinal))
            {
                keys.Add(key);
            }
        }
        var result = new JsonObject();
        foreach (var key in keys)
        {
            JsonNode? baseValue = null, sharedValue = null, changesetValue = null;
            var hasBase = before is not null && before.TryGetPropertyValue(key, out baseValue);
            var hasShared = shared is not null && shared.TryGetPropertyValue(key, out sharedValue);
            var hasChangeset = changeset is not null && changeset.TryGetPropertyValue(key, out changesetValue);
            var field = set.FindField(key);
            if (field is not null && !field.IsItemInvariant(fieldsContext))
            {
                if (field.IsMatchedList(fieldsContext))
                {
                    if (!hasShared && !hasChangeset)
                    {
                        continue;
                    }
                    if (hasShared && hasChangeset)
                    {
                        result[key] = MergeList(schema, field, fieldsContext,
                            hasBase ? baseValue as JsonArray ?? [] : [],
                            sharedValue as JsonArray ?? [],
                            changesetValue as JsonArray ?? [], state);
                        continue;
                    }
                }
                else if (field.Kind is FieldKind.Component or FieldKind.Object)
                {
                    // A component replaced by another one, under a key of its own, is another value: its fields don't mix.
                    if (hasShared && hasChangeset && sharedValue is JsonObject sharedNode && changesetValue is JsonObject changesetNode &&
                        (field.Kind == FieldKind.Object || Text(sharedNode["key"]) == Text(changesetNode["key"])))
                    {
                        var baseNode = hasBase ? baseValue as JsonObject : null;
                        if (field.Kind == FieldKind.Component && Text(baseNode?["key"]) != Text(sharedNode["key"]))
                        {
                            baseNode = null;
                        }
                        result[key] = MergeNode(schema, field, fieldsContext, baseNode, sharedNode, changesetNode, state);
                        continue;
                    }
                    if (field.Kind == FieldKind.Component && hasChangeset && changesetValue is null && sharedValue is JsonObject left &&
                        state.StaysRemoved(schema, field, fieldsContext, baseValue as JsonObject, left))
                    {
                        result[key] = null;
                        continue;
                    }
                }
            }
            MergeValueWithPresence(hasBase, baseValue, hasShared, sharedValue, hasChangeset, changesetValue, state,
                out var present, out var value);
            if (present)
            {
                result[key] = value;
            }
        }
        return result;
    }

    /// <summary>
    /// Collects every key a list holds, at any depth: its items, nested matched items, plain-object keys and single
    /// components. Keys are unique within a part, so a key a list had before and has not now was removed.
    /// </summary>
    internal static void CollectKeys(ContentSchema schema, FieldSchema field, MatchedContext context,
        JsonArray? list, HashSet<string> keys)
    {
        foreach (var node in list ?? [])
        {
            if (node is not JsonObject item)
            {
                continue;
            }
            if (Text(item["key"]) is { } key)
            {
                keys.Add(key);
            }
            if (!Shared(item) && ItemSet(schema, field, item) is { } set && item["fields"] is JsonObject fields)
            {
                CollectKeysFields(schema, set, field.ChildContext(context), fields, keys);
            }
        }
    }

    private static void CollectKeysFields(ContentSchema schema, IFieldSet set, MatchedContext context,
        JsonObject fields, HashSet<string> keys)
    {
        foreach (var field in set.Fields)
        {
            if (field.IsItemInvariant(context))
            {
                continue;
            }
            if (field.IsMatchedList(context))
            {
                CollectKeys(schema, field, context, fields[field.Key] as JsonArray, keys);
            }
            else if (field.Kind == FieldKind.Component && fields[field.Key] is JsonObject component)
            {
                if (Text(component["key"]) is { } key)
                {
                    keys.Add(key);
                }
                if (!Shared(component) && ItemSet(schema, field, component) is { } componentSet &&
                    component["fields"] is JsonObject componentFields)
                {
                    CollectKeysFields(schema, componentSet, field.ChildContext(context), componentFields, keys);
                }
            }
            else if (field.Kind == FieldKind.Object && field.Object is { } objectSchema && fields[field.Key] is JsonObject plain)
            {
                CollectKeysFields(schema, objectSchema, field.ChildContext(context), plain, keys);
            }
        }
    }

    /// <summary>
    /// Collects the nodes a shared draft changed whose keys the changeset removed: the item to bring back, at any depth,
    /// with the shared draft's node as the template for a language that has neither a shared nor a published one.
    /// </summary>
    internal static void CollectBringBack(ContentSchema schema, FieldSchema field, MatchedContext context,
        JsonArray? before, JsonArray? shared, IReadOnlySet<string> removed, Dictionary<string, JsonObject> bringBack,
        bool ignoreTexts = false)
    {
        var beforeIndex = ByKey(before);
        foreach (var (key, sharedItem) in ByKey(shared))
        {
            var hasBefore = beforeIndex.TryGetValue(key, out var beforeItem);
            if (removed.Contains(key) && (!hasBefore || ChangedForMerge(schema, field, context, beforeItem!, sharedItem, ignoreTexts)))
            {
                bringBack.TryAdd(key, (JsonObject)sharedItem.DeepClone());
            }
            if (hasBefore && !Shared(sharedItem) && !Shared(beforeItem!) && ItemSet(schema, field, sharedItem) is { } set &&
                sharedItem["fields"] is JsonObject sharedFields && beforeItem!["fields"] is JsonObject beforeFields)
            {
                CollectBringBackFields(schema, set, field.ChildContext(context), beforeFields, sharedFields, removed, bringBack, ignoreTexts);
            }
        }
    }

    private static void CollectBringBackFields(ContentSchema schema, IFieldSet set, MatchedContext context,
        JsonObject before, JsonObject shared, IReadOnlySet<string> removed, Dictionary<string, JsonObject> bringBack,
        bool ignoreTexts)
    {
        foreach (var field in set.Fields)
        {
            if (field.IsItemInvariant(context))
            {
                continue;
            }
            if (field.IsMatchedList(context))
            {
                CollectBringBack(schema, field, context, before[field.Key] as JsonArray, shared[field.Key] as JsonArray, removed, bringBack, ignoreTexts);
            }
            else if (field.Kind == FieldKind.Component && shared[field.Key] is JsonObject sharedComponent)
            {
                var key = Text(sharedComponent["key"]);
                var priorComponent = before[field.Key] as JsonObject;
                if (key is not null && removed.Contains(key) &&
                    (priorComponent is null || Text(priorComponent["key"]) != key ||
                     ChangedForMerge(schema, field, context, priorComponent, sharedComponent, ignoreTexts)))
                {
                    bringBack.TryAdd(key, (JsonObject)sharedComponent.DeepClone());
                }
                if (key is not null && priorComponent is not null && Text(priorComponent["key"]) == key &&
                    !Shared(sharedComponent) && ItemSet(schema, field, sharedComponent) is { } componentSet &&
                    priorComponent["fields"] is JsonObject beforeComponent && sharedComponent["fields"] is JsonObject sharedComponentFields)
                {
                    CollectBringBackFields(schema, componentSet, field.ChildContext(context), beforeComponent, sharedComponentFields, removed, bringBack, ignoreTexts);
                }
            }
            else if (field.Kind == FieldKind.Object && field.Object is { } objectSchema &&
                before[field.Key] is JsonObject beforeObject && shared[field.Key] is JsonObject sharedObject)
            {
                CollectBringBackFields(schema, objectSchema, field.ChildContext(context), beforeObject, sharedObject, removed, bringBack, ignoreTexts);
            }
        }
    }

    /// <summary>
    /// Whether a shared node changed what merges across languages: its texts when <paramref name="ignoreTexts"/> is
    /// false, else only its items, order and invariant values.
    /// </summary>
    private static bool ChangedForMerge(ContentSchema schema, FieldSchema field, MatchedContext context,
        JsonObject before, JsonObject shared, bool ignoreTexts)
    {
        if (!ignoreTexts)
        {
            return !SameNode(shared, before);
        }
        return !SameNode(EmptyCopy(schema, field, context, new JsonArray(before.DeepClone())), EmptyCopy(schema, field, context, new JsonArray(shared.DeepClone())));
    }

    /// <summary>
    /// Puts each of <paramref name="keys"/> back into <paramref name="current"/> wherever its node belongs, at its place:
    /// from <paramref name="shared"/> if that has it, else <paramref name="published"/>, else an empty copy of its
    /// template in <paramref name="template"/>. Nested matched lists and single components are walked too.
    /// </summary>
    internal static JsonArray BringBack(ContentSchema schema, FieldSchema field, MatchedContext context,
        JsonArray? current, IReadOnlyCollection<string> keys, IReadOnlyDictionary<string, JsonObject> templates,
        JsonArray? shared, JsonArray? published, JsonArray? template)
    {
        if (keys.Count == 0)
        {
            return current ?? [];
        }
        var present = new HashSet<string>(StringComparer.Ordinal);
        CollectKeys(schema, field, context, current, present);
        var missing = keys.Where(k => !present.Contains(k)).ToList();
        if (missing.Count == 0)
        {
            return current ?? [];
        }
        return BringBackList(schema, field, context, current, missing, present, templates, shared, published, template);
    }

    private static JsonArray BringBackList(ContentSchema schema, FieldSchema field, MatchedContext context,
        JsonArray? current, IReadOnlyCollection<string> keys, HashSet<string> present, IReadOnlyDictionary<string, JsonObject> templates,
        JsonArray? shared, JsonArray? published, JsonArray? template)
    {
        var result = new JsonArray();
        foreach (var node in current ?? [])
        {
            result.Add(node?.DeepClone());
        }
        // Direct items of this list that came from a shared draft which changed them, ordered by the first source that has them.
        var order = template ?? shared ?? published;
        var candidateKeys = new List<string>();
        foreach (var source in new[] { template, shared, published })
        {
            foreach (var (key, _) in ByKey(source))
            {
                if (keys.Contains(key) && !candidateKeys.Contains(key) && !present.Contains(key))
                {
                    candidateKeys.Add(key);
                }
            }
        }
        foreach (var key in candidateKeys)
        {
            var sourceList = FindItem(shared, key) is not null ? shared
                : FindItem(published, key) is not null ? published
                : template;
            JsonObject? item = FindItem(shared, key) ?? FindItem(published, key);
            if (item is null && FindItem(template, key) is { } templateItem)
            {
                item = EmptyCopy(schema, field, context, new JsonArray([templateItem.DeepClone()]))[0] as JsonObject;
            }
            if (item is null)
            {
                continue;
            }
            // What the changeset moved out of the item stays where it is.
            item = PruneItem(schema, field, context, item, present.Contains);
            InsertItem(result, item, key, sourceList ?? order);
            CollectKeys(schema, field, context, new JsonArray([item.DeepClone()]), present);
        }
        for (var i = 0; i < result.Count; i++)
        {
            if (result[i] is not JsonObject item)
            {
                continue;
            }
            var key = Text(item["key"]);
            if (key is null || Shared(item))
            {
                continue;
            }
            var sharedItem = FindItem(shared, key);
            var publishedItem = FindItem(published, key);
            var templateItem = FindItem(template, key) ?? (templates.TryGetValue(key, out var found) ? found : null);
            if (ItemSet(schema, field, item) is { } set && item["fields"] is JsonObject fields)
            {
                EnsureFields(schema, set, field.ChildContext(context), fields,
                    sharedItem?["fields"] as JsonObject, publishedItem?["fields"] as JsonObject, templateItem?["fields"] as JsonObject,
                    keys, present, templates);
            }
        }
        return result;
    }

    private static bool EnsureFields(ContentSchema schema, IFieldSet set, MatchedContext context, JsonObject fields,
        JsonObject? sharedFields, JsonObject? publishedFields, JsonObject? templateFields,
        IReadOnlyCollection<string> keys, HashSet<string> present, IReadOnlyDictionary<string, JsonObject> templates)
    {
        var changed = false;
        foreach (var child in set.Fields)
        {
            if (child.IsItemInvariant(context))
            {
                continue;
            }
            if (child.IsMatchedList(context))
            {
                var nested = fields[child.Key] as JsonArray;
                var ensured = BringBackList(schema, child, context, nested, keys, present, templates,
                    sharedFields?[child.Key] as JsonArray, publishedFields?[child.Key] as JsonArray, templateFields?[child.Key] as JsonArray);
                if (!SameNode(nested, ensured))
                {
                    fields[child.Key] = ensured;
                    changed = true;
                }
            }
            else if (child.Kind == FieldKind.Component)
            {
                var currentComponent = fields[child.Key] as JsonObject;
                var sharedComponent = sharedFields?[child.Key] as JsonObject;
                var publishedComponent = publishedFields?[child.Key] as JsonObject;
                var templateComponent = templateFields?[child.Key] as JsonObject;
                if (currentComponent is null)
                {
                    var key = Text(sharedComponent?["key"]) ?? Text(publishedComponent?["key"]) ?? Text(templateComponent?["key"]);
                    if (key is not null && keys.Contains(key) && !present.Contains(key))
                    {
                        JsonObject? restored = sharedComponent ?? publishedComponent;
                        if (restored is null && templateComponent is not null)
                        {
                            restored = EmptyCopy(schema, child, context, new JsonArray([templateComponent.DeepClone()]))[0] as JsonObject;
                        }
                        if (restored is not null)
                        {
                            restored = PruneItem(schema, child, context, restored, present.Contains);
                            fields[child.Key] = restored;
                            CollectKeys(schema, child, context, new JsonArray([restored.DeepClone()]), present);
                            changed = true;
                        }
                    }
                }
                else if (!Shared(currentComponent) && ItemSet(schema, child, currentComponent) is { } componentSet &&
                    currentComponent["fields"] is JsonObject componentFields)
                {
                    changed |= EnsureFields(schema, componentSet, child.ChildContext(context), componentFields,
                        sharedComponent?["fields"] as JsonObject, publishedComponent?["fields"] as JsonObject,
                        templateComponent?["fields"] as JsonObject, keys, present, templates);
                }
            }
            else if (child.Kind == FieldKind.Object && child.Object is { } objectSchema && fields[child.Key] is JsonObject currentObject)
            {
                changed |= EnsureFields(schema, objectSchema, child.ChildContext(context), currentObject,
                    sharedFields?[child.Key] as JsonObject, publishedFields?[child.Key] as JsonObject, templateFields?[child.Key] as JsonObject,
                    keys, present, templates);
            }
        }
        return changed;
    }

    private static Dictionary<string, JsonObject> ByKey(JsonArray? list)
    {
        var result = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var node in list ?? [])
        {
            if (node is JsonObject item && Text(item["key"]) is { } key)
            {
                result.TryAdd(key, item);
            }
        }
        return result;
    }

    private static JsonObject? FindItem(JsonArray? list, string key)
    {
        foreach (var node in list ?? [])
        {
            if (node is JsonObject item && Text(item["key"]) == key)
            {
                return item;
            }
        }
        return null;
    }

    private static void InsertItem(JsonArray result, JsonObject item, string key, JsonArray? order)
    {
        var at = -1;
        if (order is not null)
        {
            var orderKeys = order.OfType<JsonObject>().Select(i => Text(i["key"])).Where(k => k is not null).Select(k => k!).ToList();
            var index = orderKeys.IndexOf(key);
            if (index >= 0)
            {
                for (var i = index + 1; i < orderKeys.Count && at < 0; i++)
                {
                    at = PositionOf(result, orderKeys[i]);
                }
                if (at < 0)
                {
                    for (var i = index - 1; i >= 0 && at < 0; i--)
                    {
                        var position = PositionOf(result, orderKeys[i]);
                        if (position >= 0)
                        {
                            at = position + 1;
                        }
                    }
                }
            }
        }
        if (at < 0)
        {
            result.Add((JsonNode)item);
        }
        else
        {
            result.Insert(at, item);
        }
    }

    private static int PositionOf(JsonArray list, string key)
    {
        for (var i = 0; i < list.Count; i++)
        {
            if (list[i] is JsonObject item && Text(item["key"]) == key)
            {
                return i;
            }
        }
        return -1;
    }

    /// <summary>The list a new language starts with: keys, types, shared references and invariant values, other fields default.</summary>
    internal static JsonArray EmptyCopy(ContentSchema schema, FieldSchema field, MatchedContext context, JsonArray? source)
    {
        var state = new CarryState(schema, field, context, [], [], [], null, false);
        var result = new JsonArray();
        foreach (var node in source ?? [])
        {
            state.Step();
            if (node is JsonObject item) result.Add((JsonNode?)CarryListItem(state, field, context, item));
        }
        return result;
    }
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
        WalkKeyed(schema, rootField, rootContext, root, item =>
        {
            if (Text(item["key"]) is { } key) map.TryAdd(key, item);
        });
        return map;
    }
    /// <summary>Every keyed component, shared reference and keyed list item in a part's top-level fields.</summary>
    internal static IEnumerable<JsonObject> KeyedNodes(ContentSchema schema, IFieldSet set, JsonObject fields)
    {
        var nodes = new List<JsonObject>();
        foreach (var field in set.Fields)
        {
            if (fields.TryGetPropertyValue(field.Key, out var value)) WalkKeyed(schema, field, MatchedContext.Entry, value, nodes.Add);
        }
        return nodes;
    }
    internal static JsonNode? PruneKeys(ContentSchema schema, FieldSchema field, MatchedContext context, JsonNode? value, Func<string, bool> drop) =>
        PruneField(schema, field, context, value, drop);
    /// <summary>Visits every keyed component, shared reference and keyed list item in a matched field, nested ones included.</summary>
    private static void WalkKeyed(ContentSchema schema, FieldSchema field, MatchedContext context, JsonNode? value, Action<JsonObject> visit)
    {
        switch (field.Kind)
        {
            case FieldKind.Components or FieldKind.Objects when value is JsonArray list:
                foreach (var node in list)
                {
                    if (node is not JsonObject item) continue;
                    visit(item);
                    if (!Shared(item) && ItemSet(schema, field, item) is { } set && item["fields"] is JsonObject fields)
                    {
                        WalkFields(schema, set, field.ChildContext(context), fields, visit);
                    }
                }
                break;
            case FieldKind.Component when value is JsonObject component:
                visit(component);
                if (!Shared(component) && ItemSet(schema, field, component) is { } type && component["fields"] is JsonObject componentFields)
                {
                    WalkFields(schema, type, field.ChildContext(context), componentFields, visit);
                }
                break;
            case FieldKind.Object when field.Object is { } objectSchema && value is JsonObject objectValue:
                WalkFields(schema, objectSchema, field.ChildContext(context), objectValue, visit);
                break;
        }
    }
    private static void WalkFields(ContentSchema schema, IFieldSet set, MatchedContext context, JsonObject fields, Action<JsonObject> visit)
    {
        foreach (var (inner, value) in FieldValues(set, fields))
        {
            WalkKeyed(schema, inner, context, value, visit);
        }
    }
    private static IEnumerable<(FieldSchema Field, JsonNode? Value)> FieldValues(IFieldSet set, JsonObject fields)
    {
        foreach (var inner in set.Fields)
        {
            if (fields.TryGetPropertyValue(inner.Key, out var value)) yield return (inner, value);
        }
    }
    /// <summary>Prunes keyed components whose key <paramref name="drop"/> accepts from a field's value.</summary>
    private static JsonNode? PruneField(ContentSchema schema, FieldSchema field, MatchedContext context, JsonNode? value, Func<string, bool> drop)
    {
        switch (field.Kind)
        {
            case FieldKind.Components or FieldKind.Objects when value is JsonArray list:
                var items = new JsonArray();
                foreach (var node in list)
                {
                    if (node is not JsonObject item)
                    {
                        items.Add(node?.DeepClone());
                        continue;
                    }
                    if (Text(item["key"]) is { } key && drop(key)) continue;
                    items.Add((JsonNode?)PruneItem(schema, field, context, item, drop));
                }
                return items;
            case FieldKind.Component when value is JsonObject component:
                return Text(component["key"]) is { } componentKey && drop(componentKey)
                    ? field.CreateDefault()
                    : PruneItem(schema, field, context, component, drop);
            case FieldKind.Object when field.Object is { } objectSchema && value is JsonObject plain:
                return PruneFields(schema, objectSchema, field.ChildContext(context), plain, drop);
            default:
                return value?.DeepClone();
        }
    }
    private static JsonObject PruneItem(ContentSchema schema, FieldSchema field, MatchedContext context, JsonObject item, Func<string, bool> drop)
    {
        var copy = (JsonObject)item.DeepClone();
        if (!Shared(item) && ItemSet(schema, field, item) is { } set && item["fields"] is JsonObject fields)
        {
            copy["fields"] = PruneFields(schema, set, ItemContext(field, context), fields, drop);
        }
        return copy;
    }
    private static JsonObject PruneFields(ContentSchema schema, IFieldSet set, MatchedContext context, JsonObject fields, Func<string, bool> drop)
    {
        var kept = (JsonObject)fields.DeepClone();
        foreach (var (inner, value) in FieldValues(set, fields))
        {
            kept[inner.Key] = PruneField(schema, inner, context, value, drop);
        }
        return kept;
    }
    private sealed class CarryState
    {
        private readonly Action? _step;
        public CarryState(ContentSchema schema, FieldSchema field, MatchedContext context, JsonArray before, JsonArray after, JsonArray other, Action? step,
            bool appendLeftovers)
        {
            Schema = schema;
            BeforeIndex = IndexItems(schema, field, context, before);
            AfterIndex = IndexItems(schema, field, context, after);
            OtherIndex = IndexItems(schema, field, context, other);
            _step = step;
            AppendLeftovers = appendLeftovers;
        }
        public bool AppendLeftovers { get; }
        public ContentSchema Schema { get; }
        public Dictionary<string, JsonObject> BeforeIndex { get; }
        public Dictionary<string, JsonObject> AfterIndex { get; }
        public Dictionary<string, JsonObject> OtherIndex { get; }
        public void Step() => _step?.Invoke();
        public bool AfterHas(string key) => AfterIndex.ContainsKey(key);
        public bool BeforeHas(string key) => BeforeIndex.ContainsKey(key);
        public bool DropsLeftoverKey(string key) => AfterIndex.ContainsKey(key) || BeforeIndex.ContainsKey(key);
    }
    private static (JsonArray List, bool Changed) CarryList(CarryState state, FieldSchema field, MatchedContext context, JsonArray after, JsonArray other,
        JsonArray? restored = null)
    {
        var restoreIndex = restored is null ? null : IndexItems(state.Schema, field, context, restored);
        // The items only the other language has, by the writer's item each goes before; those after the last one go at the end.
        var places = state.AppendLeftovers ? null : PlacesAmong(state, after, other);
        var leading = new Dictionary<int, List<JsonNode?>>();
        var trailing = new List<JsonNode?>();
        for (var i = 0; i < other.Count; i++)
        {
            state.Step();
            if (other[i] is not JsonObject theirs || Text(theirs["key"]) is not { } key)
            {
                trailing.Add(other[i]?.DeepClone());
                continue;
            }
            if (state.AfterHas(key) || state.BeforeHas(key)) continue;
            var item = PruneItem(state.Schema, field, context, theirs, state.DropsLeftoverKey);
            if (places?[i] is { } place)
            {
                if (!leading.TryGetValue(place, out var items)) leading[place] = items = [];
                items.Add(item);
            }
            else
            {
                trailing.Add(item);
            }
        }
        var result = new JsonArray();
        for (var i = 0; i < after.Count; i++)
        {
            state.Step();
            foreach (var item in leading.GetValueOrDefault(i) ?? [])
            {
                result.Add(item);
            }
            result.Add(after[i] is JsonObject current ? CarryListItem(state, field, context, current, restoreIndex) : after[i]?.DeepClone());
        }
        foreach (var item in trailing)
        {
            result.Add(item);
        }
        return (result, !SameNode(other, result));
    }

    /// <summary>
    /// For each item of the other language's list, where in the writer's list the next of its neighbours that the writer has
    /// there stands, or null after the last of them. An item only the other language has goes before that one, so it stays
    /// where it was unless the writer moved its neighbour. One pass over each list: a list can have thousands of items.
    /// </summary>
    private static int?[] PlacesAmong(CarryState state, JsonArray after, JsonArray other)
    {
        var writer = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < after.Count; i++)
        {
            state.Step();
            if (after[i] is JsonObject item && Text(item["key"]) is { } key) writer.TryAdd(key, i);
        }
        var places = new int?[other.Count];
        int? next = null;
        for (var i = other.Count - 1; i >= 0; i--)
        {
            state.Step();
            places[i] = next;
            if (other[i] is JsonObject item && Text(item["key"]) is { } key && writer.TryGetValue(key, out var at)) next = at;
        }
        return places;
    }

    private static JsonObject CarryListItem(CarryState state, FieldSchema field, MatchedContext context, JsonObject current,
        Dictionary<string, JsonObject>? restoreIndex = null)
    {
        var key = Text(current["key"]);
        JsonObject? prior = null, other = null, restored = null;
        if (key is not null)
        {
            if (state.BeforeIndex.TryGetValue(key, out var old) && SameItemShape(field, current, old)) prior = old;
            if (state.OtherIndex.TryGetValue(key, out var theirs) && SameItemShape(field, current, theirs)) other = theirs;
            if (restoreIndex is not null && restoreIndex.TryGetValue(key, out var kept) && SameItemShape(field, current, kept)) restored = kept;
        }
        if (Shared(current)) return CarryShared(current, other);
        var set = ItemSet(state.Schema, field, current);
        if (other is not null)
        {
            var result = (JsonObject)other.DeepClone();
            result["key"] = current["key"]?.DeepClone();
            if (field.Kind != FieldKind.Objects && current.ContainsKey("type")) result["type"] = current["type"]?.DeepClone();
            if (set is not null)
            {
                result["fields"] = CarryFields(state, set, ItemContext(field, context), prior?["fields"] as JsonObject,
                    current["fields"] as JsonObject ?? new JsonObject(), other["fields"] as JsonObject ?? new JsonObject(),
                    result["fields"] as JsonObject, restored?["fields"] as JsonObject);
            }
            return result;
        }
        // Not in the other language: the undo brings this item back, keeping the writer's structure. The version named
        // for the other language gives only the texts of nodes the writer has, never extra nodes of its own.
        var restoredFields = restored?["fields"] as JsonObject;
        if (field.Kind == FieldKind.Objects)
        {
            var item = CopyItemExtras(current);
            item["key"] = current["key"]?.DeepClone();
            item["fields"] = CarryFields(state, field.Object!, ItemContext(field, context), null,
                current["fields"] as JsonObject ?? new JsonObject(), null, null, restoredFields);
            return item;
        }
        var type = FindType(state.Schema, TypeOf(current));
        if (type is null) return (JsonObject)current.DeepClone();
        var component = CopyItemExtras(current);
        component["key"] = current["key"]?.DeepClone();
        component["type"] = type.Key;
        component["fields"] = CarryFields(state, type, ItemContext(field, context), null,
            current["fields"] as JsonObject ?? new JsonObject(), null, null, restoredFields);
        return component;
    }
    private static JsonObject CarryShared(JsonObject current, JsonObject? other)
    {
        if (other is null)
        {
            var fresh = (JsonObject)current.DeepClone();
            fresh.Remove("fields");
            return fresh;
        }
        var result = (JsonObject)other.DeepClone();
        result["key"] = current["key"]?.DeepClone();
        if (current.ContainsKey("type")) result["type"] = current["type"]?.DeepClone();
        result["ref"] = current["ref"]?.DeepClone();
        result.Remove("fields");
        return result;
    }
    private static JsonObject CarryFields(CarryState state, IFieldSet set, MatchedContext context, JsonObject? priorFields,
        JsonObject? currentFields, JsonObject? otherFields, JsonObject? start = null, JsonObject? restoreFields = null)
    {
        var result = start is not null ? (JsonObject)start.DeepClone() : new JsonObject();
        var paired = otherFields is not null;
        foreach (var field in set.Fields)
        {
            state.Step();
            if (field.IsItemInvariant(context))
            {
                if (paired && priorFields is not null && SameNode(Field(priorFields, field), Field(currentFields, field)))
                {
                    if (otherFields!.ContainsKey(field.Key)) result[field.Key] = Field(otherFields, field)?.DeepClone();
                }
                else if (currentFields is not null && currentFields.TryGetPropertyValue(field.Key, out var currentValue)) result[field.Key] = currentValue?.DeepClone();
                else result[field.Key] = field.CreateDefault();
                continue;
            }
            if (field.IsMatchedList(context))
            {
                var afterList = currentFields is not null ? Field(currentFields, field) as JsonArray ?? [] : [];
                var otherList = paired ? Field(otherFields!, field) as JsonArray ?? [] : [];
                var restoreList = restoreFields is not null && restoreFields.TryGetPropertyValue(field.Key, out var kept) ? kept as JsonArray : null;
                result[field.Key] = CarryList(state, field, context, afterList, otherList, restoreList).List;
                continue;
            }
            if (field.Kind == FieldKind.Component)
            {
                var prior = priorFields is not null ? Field(priorFields, field) as JsonObject : null;
                var current = currentFields is not null ? Field(currentFields, field) as JsonObject : null;
                var other = paired ? Field(otherFields!, field) as JsonObject : null;
                var restored = restoreFields is not null ? Field(restoreFields, field) as JsonObject : null;
                result[field.Key] = CarrySingleComponentField(state, field, context, prior, current, other, restored);
                continue;
            }
            if (field.Kind == FieldKind.Object && field.Object is { } objectSchema)
            {
                var prior = priorFields is not null ? Field(priorFields, field) as JsonObject : null;
                var current = currentFields is not null ? Field(currentFields, field) as JsonObject : null;
                var other = paired ? Field(otherFields!, field) as JsonObject : null;
                var restored = restoreFields != null ? Field(restoreFields, field) as JsonObject : null;
                result[field.Key] = CarrySingleObjectField(state, field, objectSchema, context, prior, current, other, priorFields is not null, restored);
                continue;
            }
            if (paired && otherFields!.ContainsKey(field.Key)) result[field.Key] = Field(otherFields, field)?.DeepClone();
            else if (!paired && restoreFields is not null && restoreFields.TryGetPropertyValue(field.Key, out var restoredValue)) result[field.Key] = restoredValue?.DeepClone();
            else result[field.Key] = field.CreateDefault();
        }
        if (paired)
        {
            foreach (var (key, value) in otherFields!)
            {
                if (UnknownFields.IsUnknown(set, key)) result[key] = value?.DeepClone();
            }
        }
        else
        {
            if (currentFields is not null)
            {
                foreach (var (key, value) in currentFields)
                {
                    if (UnknownFields.IsUnknown(set, key) &&
                        UnknownFields.AppliedFields(set, key).Any(f => !f.Retired && f.IsItemInvariant(context)))
                    {
                        result[key] = value?.DeepClone();
                    }
                }
            }
            // Unknown fields of the version are part of the node it brings back, and a write refuses them.
            if (restoreFields is not null)
            {
                foreach (var (key, value) in restoreFields)
                {
                    if (UnknownFields.IsUnknown(set, key)) result[key] = value?.DeepClone();
                }
            }
        }
        return result;
    }
    private static JsonObject? CarrySingleComponentField(CarryState state, FieldSchema field, MatchedContext context, JsonObject? priorLocal,
        JsonObject? current, JsonObject? otherLocal, JsonObject? restoredLocal = null)
    {
        if (current is not null)
        {
            var key = Text(current["key"]);
            JsonObject? prior = null, other = null, restored = null;
            if (key is not null)
            {
                if (state.BeforeIndex.TryGetValue(key, out var old) && SameSingleShape(current, old)) prior = old;
                if (state.OtherIndex.TryGetValue(key, out var theirs) && SameSingleShape(current, theirs)) other = theirs;
            }
            else
            {
                if (priorLocal is not null && SameSingleShape(current, priorLocal)) prior = priorLocal;
                if (otherLocal is not null && SameSingleShape(current, otherLocal)) other = otherLocal;
            }
            if (restoredLocal is not null && SameSingleShape(current, restoredLocal) &&
                (Text(current["key"]) is null || Text(current["key"]) == Text(restoredLocal["key"]))) restored = restoredLocal;
            return CarrySingleComponentNode(state, field, context, current, prior, other, restored);
        }
        if (priorLocal is not null) return null;
        if (otherLocal is not null)
        {
            var otherKey = Text(otherLocal["key"]);
            if (otherKey is null || (!state.AfterHas(otherKey) && !state.BeforeHas(otherKey))) return PruneField(state.Schema, field, context, otherLocal, state.DropsLeftoverKey) as JsonObject;
        }
        return null;
    }
    private static JsonObject? CarrySingleComponentNode(CarryState state, FieldSchema field, MatchedContext context, JsonObject current,
        JsonObject? prior, JsonObject? other, JsonObject? restored = null)
    {
        if (Shared(current))
        {
            if (other is not null && Shared(other) && TypeOf(other) == TypeOf(current))
            {
                var shared = (JsonObject)other.DeepClone();
                shared["key"] = current["key"]?.DeepClone();
                if (current.ContainsKey("type")) shared["type"] = current["type"]?.DeepClone();
                shared["ref"] = current["ref"]?.DeepClone();
                shared.Remove("fields");
                return shared;
            }
            var freshShared = (JsonObject)current.DeepClone();
            freshShared.Remove("fields");
            return freshShared;
        }
        if (other is not null && !Shared(other) && TypeOf(other) == TypeOf(current))
        {
            if (FindType(state.Schema, TypeOf(current)) is not { } pairedType) return (JsonObject)other.DeepClone();
            var paired = (JsonObject)other.DeepClone();
            paired["key"] = current["key"]?.DeepClone();
            if (current.ContainsKey("type")) paired["type"] = current["type"]?.DeepClone();
            paired["fields"] = CarryFields(state, pairedType, ItemContext(field, context), prior?["fields"] as JsonObject,
                current["fields"] as JsonObject ?? new JsonObject(), other["fields"] as JsonObject ?? new JsonObject(),
                paired["fields"] as JsonObject, restored?["fields"] as JsonObject);
            return paired;
        }
        if (FindType(state.Schema, TypeOf(current)) is not { } type) return (JsonObject)current.DeepClone();
        var matchingRestored = restored is not null && !Shared(restored) && TypeOf(restored) == type.Key &&
            (Text(current["key"]) is null || Text(current["key"]) == Text(restored["key"]))
            ? restored : null;
        var component = CopyItemExtras(current);
        component["key"] = current["key"]?.DeepClone();
        component["type"] = type.Key;
        component["fields"] = CarryFields(state, type, ItemContext(field, context), null,
            current["fields"] as JsonObject ?? new JsonObject(), null, null, matchingRestored?["fields"] as JsonObject);
        return component;
    }
    private static JsonObject? CarrySingleObjectField(CarryState state, FieldSchema field, ObjectSchema objectSchema, MatchedContext context,
        JsonObject? prior, JsonObject? current, JsonObject? other, bool parentHadPrior, JsonObject? restored = null)
    {
        var childContext = field.ChildContext(context);
        if (current is not null)
        {
            // A localized plain object the write brings back takes the version's texts when the other language lost it,
            // keeping the writer's structure.
            if (other is null && prior is not null && parentHadPrior) return null;
            return CarryFields(state, objectSchema, childContext, prior, current, other, other, restored);
        }
        if (prior is not null) return null;
        if (other is not null) return PruneField(state.Schema, field, context, other, state.DropsLeftoverKey) as JsonObject;
        return null;
    }
    /// <summary>
    /// Whether comparing <paramref name="before"/> and <paramref name="after"/> by key loses texts of this language:
    /// nodes gone, replaced or cleared, and nodes moved into an invariant value whose text there differs from what
    /// this language had. Nodes that were inside an invariant value are not this language's texts to lose.
    /// </summary>
    internal static bool FindLostTexts(ContentSchema schema, FieldSchema field, MatchedContext context, JsonArray? before, JsonArray? after)
    {
        var afterList = after ?? [];
        var afterIndex = IndexItems(schema, field, context, afterList);
        var afterInvariant = InvariantKeys(afterList);
        var lost = false;
        Visit(field, context, before ?? []);
        return lost;

        HashSet<string> InvariantKeys(JsonArray tree)
        {
            var keys = new HashSet<string>(StringComparer.Ordinal);
            if (field.IsItemInvariant(context))
            {
                MarkAll(tree);
                return keys;
            }
            WalkList(field, context, tree);
            return keys;

            void WalkList(FieldSchema listField, MatchedContext listContext, JsonArray? list)
            {
                foreach (var item in list?.OfType<JsonObject>() ?? [])
                {
                    if (Shared(item) || ItemSet(schema, listField, item) is not { } set || item["fields"] is not JsonObject fields) continue;
                    WalkFields(set, ItemContext(listField, listContext), fields);
                }
            }
            void WalkFields(IFieldSet set, MatchedContext fieldsContext, JsonObject fields)
            {
                foreach (var inner in set.Fields)
                {
                    if (!fields.TryGetPropertyValue(inner.Key, out var value)) continue;
                    if (inner.IsItemInvariant(fieldsContext))
                    {
                        MarkAll(value);
                    }
                    else if (inner.IsMatchedList(fieldsContext) && value is JsonArray list)
                    {
                        WalkList(inner, fieldsContext, list);
                    }
                    else if (inner.Kind == FieldKind.Component && value is JsonObject component && !Shared(component) &&
                             ItemSet(schema, inner, component) is { } type && component["fields"] is JsonObject componentFields)
                    {
                        WalkFields(type, inner.ChildContext(fieldsContext), componentFields);
                    }
                    else if (inner.Kind == FieldKind.Object && inner.Object is { } objectSchema && value is JsonObject plain)
                    {
                        WalkFields(objectSchema, inner.ChildContext(fieldsContext), plain);
                    }
                }
            }
            void MarkAll(JsonNode? node)
            {
                switch (node)
                {
                    case JsonObject obj:
                        if (Text(obj["key"]) is { } key) keys.Add(key);
                        foreach (var (_, child) in obj) MarkAll(child);
                        break;
                    case JsonArray list:
                        foreach (var child in list) MarkAll(child);
                        break;
                }
            }
        }

        void Visit(FieldSchema listField, MatchedContext listContext, JsonArray beforeList)
        {
            foreach (var node in beforeList)
            {
                if (node is not JsonObject item) continue;
                var key = Text(item["key"]);
                JsonObject? rawAfter = key is not null && afterIndex.TryGetValue(key, out var found) ? found : null;
                if (rawAfter is not null && key is not null && afterInvariant.Contains(key))
                {
                    lost |= LostIntoInvariant(listField, listContext, item, rawAfter);
                    continue;
                }
                var paired = rawAfter is not null && SameItemShape(listField, item, rawAfter) ? rawAfter : null;
                WalkNode(listField, listContext, item, rawAfter, paired, isListItem: true, ancestorRemoved: false);
            }
        }
        void WalkFields(IFieldSet set, MatchedContext fieldsContext, JsonObject beforeFields, JsonObject? afterFields, bool ancestorRemoved)
        {
            foreach (var inner in set.Fields)
            {
                if (inner.IsItemInvariant(fieldsContext) || !beforeFields.TryGetPropertyValue(inner.Key, out var beforeValue)) continue;
                if (inner.IsMatchedList(fieldsContext))
                {
                    if (beforeValue is JsonArray list) Visit(inner, fieldsContext, list);
                }
                else if (inner.Kind == FieldKind.Component && beforeValue is JsonObject beforeComponent)
                {
                    var key = Text(beforeComponent["key"]);
                    JsonObject? rawAfter = key is not null && afterIndex.TryGetValue(key, out var afterComponent) ? afterComponent : null;
                    if (key is null && afterFields is not null && afterFields[inner.Key] is JsonObject placed) rawAfter = placed;
                    if (key is not null && rawAfter is not null && afterInvariant.Contains(key))
                    {
                        lost |= LostIntoInvariant(inner, fieldsContext, beforeComponent, rawAfter);
                    }
                    else
                    {
                        var paired = rawAfter is not null && SameSingleShape(beforeComponent, rawAfter) ? rawAfter : null;
                        WalkNode(inner, fieldsContext, beforeComponent, rawAfter, paired, isListItem: false, ancestorRemoved);
                    }
                }
                else if (inner.Kind == FieldKind.Object && inner.Object is { } objectSchema && beforeValue is JsonObject beforeObject)
                {
                    var childContext = inner.ChildContext(fieldsContext);
                    var afterObject = afterFields is not null && afterFields.TryGetPropertyValue(inner.Key, out var value) ? value as JsonObject : null;
                    if (afterObject is null)
                    {
                        AddDirect(objectSchema, childContext, beforeObject);
                        WalkFields(objectSchema, childContext, beforeObject, null, ancestorRemoved);
                    }
                    else WalkFields(objectSchema, childContext, beforeObject, afterObject, ancestorRemoved);
                }
            }
        }
        void WalkNode(FieldSchema nodeField, MatchedContext parentContext, JsonObject beforeNode, JsonObject? rawAfter, JsonObject? paired,
            bool isListItem, bool ancestorRemoved)
        {
            if (Shared(beforeNode))
            {
                if (isListItem)
                {
                    if (rawAfter is null) return;
                    if (paired is null || !Shared(rawAfter) || TypeOf(rawAfter) != TypeOf(beforeNode)) lost = true;
                    return;
                }
                if (ancestorRemoved) return;
                if (rawAfter is null || paired is null || !Shared(rawAfter) || TypeOf(rawAfter) != TypeOf(beforeNode)) lost = true;
                return;
            }
            var set = ItemSet(schema, nodeField, beforeNode);
            if (set is null || beforeNode["fields"] is not JsonObject beforeFields) return;
            var childContext = ItemContext(nodeField, parentContext);
            if (paired is not null)
            {
                WalkFields(set, childContext, beforeFields, paired["fields"] as JsonObject, ancestorRemoved);
                return;
            }
            AddDirect(set, childContext, beforeFields);
            WalkFields(set, childContext, beforeFields, null, ancestorRemoved || (isListItem && rawAfter is null));
        }
        void AddDirect(IFieldSet set, MatchedContext fieldsContext, JsonObject fields)
        {
            foreach (var inner in set.Fields)
            {
                if (inner.IsItemInvariant(fieldsContext) || inner.IsMatchedList(fieldsContext) || inner.Kind == FieldKind.Component ||
                    !fields.TryGetPropertyValue(inner.Key, out var value))
                {
                    continue;
                }
                if (inner.Kind == FieldKind.Object && inner.Object is { } objectSchema && value is JsonObject plain)
                {
                    AddDirect(objectSchema, inner.ChildContext(fieldsContext), plain);
                    continue;
                }
                if (EmptyValue(inner, value)) continue;
                lost = true;
            }
            foreach (var (key, value) in fields)
            {
                if (!UnknownFields.IsUnknown(set, key) || value is null ||
                    value is JsonValue v && v.GetValueKind() == JsonValueKind.String && v.GetValue<string>().Length == 0)
                {
                    continue;
                }
                lost = true;
            }
        }
        bool LostIntoInvariant(FieldSchema nodeField, MatchedContext parentContext, JsonObject beforeNode, JsonObject afterNode)
        {
            if (Shared(beforeNode)) return !Shared(afterNode) || TypeOf(afterNode) != TypeOf(beforeNode);
            if (ItemSet(schema, nodeField, beforeNode) is not { } set || beforeNode["fields"] is not JsonObject beforeFields) return false;
            return LostFields(set, ItemContext(nodeField, parentContext), beforeFields, afterNode["fields"] as JsonObject);
        }
        bool LostFields(IFieldSet set, MatchedContext fieldsContext, JsonObject beforeFields, JsonObject? afterFields)
        {
            var any = false;
            // A stored field the running model doesn't know is this language's too: kept when the same value stays,
            // lost when the value goes or changes (an invariant value takes the writer's fields, which lack it).
            foreach (var (key, beforeValue) in beforeFields)
            {
                if (!UnknownFields.IsUnknown(set, key) || IsEmptyText(beforeValue))
                {
                    continue;
                }
                if (afterFields is null || !afterFields.TryGetPropertyValue(key, out var afterValue) || !SameNode(beforeValue, afterValue))
                {
                    any = true;
                }
            }
            foreach (var inner in set.Fields)
            {
                if (inner.IsItemInvariant(fieldsContext) || !beforeFields.TryGetPropertyValue(inner.Key, out var beforeValue)) continue;
                JsonNode? afterValue = afterFields is not null && afterFields.TryGetPropertyValue(inner.Key, out var placed) ? placed : null;
                if (inner.IsMatchedList(fieldsContext))
                {
                    if (beforeValue is not JsonArray beforeList) continue;
                    var afterByKey = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
                    if (afterValue is JsonArray afterList)
                    {
                        foreach (var afterItem in afterList.OfType<JsonObject>())
                        {
                            if (Text(afterItem["key"]) is { } afterKey) afterByKey.TryAdd(afterKey, afterItem);
                        }
                    }
                    foreach (var beforeItem in beforeList.OfType<JsonObject>())
                    {
                        var itemKey = Text(beforeItem["key"]);
                        if (itemKey is not null && afterByKey.TryGetValue(itemKey, out var afterItem))
                        {
                            any |= LostIntoInvariant(inner, fieldsContext, beforeItem, afterItem);
                        }
                        else if (itemKey is not null && afterIndex.TryGetValue(itemKey, out var moved) && SameItemShape(inner, beforeItem, moved))
                        {
                            any |= LostIntoInvariant(inner, fieldsContext, beforeItem, moved);
                        }
                        else
                        {
                            any |= HasOwnedContent(inner, fieldsContext, beforeItem);
                        }
                    }
                }
                else if (inner.Kind == FieldKind.Component)
                {
                    if (beforeValue is not JsonObject beforeComponent) continue;
                    if (Shared(beforeComponent))
                    {
                        any |= afterValue is not JsonObject afterComponent || !Shared(afterComponent) ||
                               TypeOf(afterComponent) != TypeOf(beforeComponent);
                    }
                    else if (afterValue is JsonObject afterComponent &&
                             ItemSet(schema, inner, beforeComponent) is { } type && beforeComponent["fields"] is JsonObject beforeComponentFields)
                    {
                        any |= LostFields(type, inner.ChildContext(fieldsContext), beforeComponentFields, afterComponent["fields"] as JsonObject);
                    }
                    else if (Text(beforeComponent["key"]) is { } movedKey && afterIndex.TryGetValue(movedKey, out var movedComponent) &&
                             !Shared(beforeComponent) && !Shared(movedComponent) && TypeOf(movedComponent) == TypeOf(beforeComponent) &&
                             ItemSet(schema, inner, beforeComponent) is { } movedType && beforeComponent["fields"] is JsonObject movedFields)
                    {
                        any |= LostFields(movedType, inner.ChildContext(fieldsContext), movedFields, movedComponent["fields"] as JsonObject);
                    }
                    else
                    {
                        any |= HasOwnedComponent(inner, fieldsContext, beforeComponent);
                    }
                }
                else if (inner.Kind == FieldKind.Object && inner.Object is { } objectSchema && beforeValue is JsonObject beforePlain)
                {
                    if (afterValue is JsonObject afterPlain)
                    {
                        any |= LostFields(objectSchema, inner.ChildContext(fieldsContext), beforePlain, afterPlain);
                    }
                    else
                    {
                        any |= HasOwnedFields(objectSchema, inner.ChildContext(fieldsContext), beforePlain);
                    }
                }
                else if (!EmptyValue(inner, beforeValue) && !SameNode(beforeValue, afterValue))
                {
                    any = true;
                }
            }
            return any;
        }
        bool HasOwnedContent(FieldSchema nodeField, MatchedContext parentContext, JsonObject beforeNode)
        {
            if (Shared(beforeNode)) return false;
            if (ItemSet(schema, nodeField, beforeNode) is not { } set || beforeNode["fields"] is not JsonObject fields) return false;
            return HasOwnedFields(set, nodeField.ChildContext(parentContext), fields);
        }
        bool HasOwnedComponent(FieldSchema componentField, MatchedContext context, JsonObject component)
        {
            if (Shared(component)) return false;
            return ItemSet(schema, componentField, component) is { } type && component["fields"] is JsonObject fields &&
                   HasOwnedFields(type, componentField.ChildContext(context), fields);
        }
        bool HasOwnedFields(IFieldSet set, MatchedContext fieldsContext, JsonObject fields)
        {
            foreach (var (key, value) in fields)
            {
                if (UnknownFields.IsUnknown(set, key) && !IsEmptyText(value))
                {
                    return true;
                }
            }
            foreach (var inner in set.Fields)
            {
                if (inner.IsItemInvariant(fieldsContext) || !fields.TryGetPropertyValue(inner.Key, out var value)) continue;
                if (inner.IsMatchedList(fieldsContext))
                {
                    if (value is JsonArray list && list.OfType<JsonObject>().Any(item => HasOwnedContent(inner, fieldsContext, item))) return true;
                }
                else if (inner.Kind == FieldKind.Component)
                {
                    if (value is JsonObject component && HasOwnedComponent(inner, fieldsContext, component)) return true;
                }
                else if (inner.Kind == FieldKind.Object && inner.Object is { } objectSchema && value is JsonObject plain)
                {
                    if (HasOwnedFields(objectSchema, inner.ChildContext(fieldsContext), plain)) return true;
                }
                else if (!EmptyValue(inner, value))
                {
                    return true;
                }
            }
            return false;
        }
    }
    /// <summary>
    /// The item keys whose shared invariant values or place in the list differ between two matched lists: what a
    /// carry from another language replaces or reorders. Per-language texts do not count.
    /// </summary>
    internal static List<string> ChangedInvariantKeys(ContentSchema schema, FieldSchema field, MatchedContext context, JsonArray? before, JsonArray? after)
    {
        var result = new List<string>();
        var beforeItems = new Dictionary<string, (int Index, JsonObject Value)>(StringComparer.Ordinal);
        var afterItems = new Dictionary<string, (int Index, JsonObject Value)>(StringComparer.Ordinal);
        var index = 0;
        foreach (var node in before ?? [])
        {
            if (node is JsonObject item && Text(item["key"]) is { } key)
            {
                beforeItems[key] = (index, NormalizeItem(schema, field, context, item));
            }
            index++;
        }
        index = 0;
        foreach (var node in after ?? [])
        {
            if (node is JsonObject item && Text(item["key"]) is { } key)
            {
                afterItems[key] = (index, NormalizeItem(schema, field, context, item));
            }
            index++;
        }
        foreach (var key in afterItems.Keys.Concat(beforeItems.Keys).Distinct(StringComparer.Ordinal))
        {
            if (beforeItems.TryGetValue(key, out var old) && afterItems.TryGetValue(key, out var now) && !SameNode(old.Value, now.Value))
            {
                result.Add(key);
            }
        }
        var beforeOrder = beforeItems.Where(p => afterItems.ContainsKey(p.Key)).OrderBy(p => p.Value.Index).Select(p => p.Key).ToList();
        var afterOrder = afterItems.Where(p => beforeItems.ContainsKey(p.Key)).OrderBy(p => p.Value.Index).Select(p => p.Key).ToList();
        if (!beforeOrder.SequenceEqual(afterOrder, StringComparer.Ordinal))
        {
            for (var i = 0; i < afterOrder.Count; i++)
            {
                if (i >= beforeOrder.Count || beforeOrder[i] != afterOrder[i])
                {
                    if (!result.Contains(afterOrder[i], StringComparer.Ordinal)) result.Add(afterOrder[i]);
                }
            }
        }
        return result;
    }

    /// <summary>
    /// Whether two matched lists have the same items, in the same order, with the same types, shared references and
    /// invariant item values. Per-language texts do not count.
    /// </summary>
    public static bool Aligned(ContentSchema schema, FieldSchema field, MatchedContext context, JsonArray? a, JsonArray? b) =>
        SameNode(NormalizeList(schema, field, context, a), NormalizeList(schema, field, context, b));

    /// <summary>What aligning one language's matched list to the language chosen did to it.</summary>
    /// <param name="Locale">The language.</param>
    /// <param name="List">Its list after aligning: the union of every language's items, the chosen language's items and order first, then items only others have, in the order given.</param>
    /// <param name="Changed">Whether its list differs from before.</param>
    /// <param name="LostTexts">Whether texts this language had are gone or replaced, as <see cref="FindLostTexts"/> compares them.</param>
    /// <param name="LostInvariantValues">Whether a non-empty invariant value this language had is gone or replaced.</param>
    public sealed record Alignment(string Locale, JsonArray List, bool Changed, bool LostTexts, bool LostInvariantValues);

    /// <summary>
    /// Aligns the languages' matched lists: takes the union of every language's items, with the items and order of
    /// <paramref name="from"/> first and items only other languages have after them, in the order given. Each
    /// language keeps its own texts in the items it pairs by key and shape, and gets default texts in the items it
    /// lacks. Invariant values follow the chosen language, or the first language that has the item. The returned
    /// records are in the order of <paramref name="languages"/>.
    /// </summary>
    public static IReadOnlyList<Alignment> Align(ContentSchema schema, FieldSchema field, MatchedContext context, string from,
        IReadOnlyList<(string Locale, JsonArray? List)> languages)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(field);
        if (languages.All(l => l.Locale != from))
        {
            throw new ArgumentException($"The languages have no '{from}' to align from.", nameof(languages));
        }
        // The chosen language's items and order first, then the others in the order given. An item that replaces another
        // shape under its key can leave a nested item of the replaced one in place elsewhere, with items the union
        // didn't have, so the pass is repeated until no list changes: later passes only add items by key.
        var keyed = WithKeys(schema, field, [.. languages.Select(l => l.List)]);
        var current = keyed;
        for (var pass = 0; pass < AlignPasses; pass++)
        {
            var first = languages.Select((l, i) => (l.Locale, Index: i)).First(l => l.Locale == from).Index;
            var union = (JsonArray)current[first].DeepClone();
            for (var i = 0; i < current.Count; i++)
            {
                if (i != first)
                {
                    union = Carry(schema, field, context, null, union, current[i], null, null, appendLeftovers: true).List;
                }
            }
            var next = current.Select(list => Carry(schema, field, context, null, union, list)).ToList();
            current = [.. next.Select(c => c.List)];
            if (!next.Any(c => c.Changed))
            {
                break;
            }
        }
        var result = new List<Alignment>();
        for (var i = 0; i < languages.Count; i++)
        {
            var (locale, list) = languages[i];
            var aligned = current[i];
            var changed = !SameNode(list ?? [], aligned);
            var lostTexts = changed && FindLostTexts(schema, field, context, keyed[i], aligned);
            var lostInvariant = changed && FindLostInvariantValues(schema, field, context, keyed[i], aligned);
            result.Add(new Alignment(locale, aligned, changed, lostTexts, lostInvariant));
        }
        return result;
    }

    /// <summary>How often aligning is repeated at most; two or three passes settle what languages can hold.</summary>
    private const int AlignPasses = 16;

    /// <summary>
    /// Copies of the languages' lists where every item has a key: writes give each one, and one stored without gets the
    /// same new key in every language that has an item of its type in the same place, so they pair as they stand.
    /// </summary>
    private static List<JsonArray> WithKeys(ContentSchema schema, FieldSchema field, IReadOnlyList<JsonArray?> lists)
    {
        var copies = lists.Select(l => (JsonArray)(l?.DeepClone() ?? new JsonArray())).ToList();
        var taken = copies.SelectMany(l => IndexItems(schema, field, MatchedContext.Entry, l).Keys).ToHashSet(StringComparer.Ordinal);
        var given = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var copy in copies)
        {
            Give(field, copy, field.Key);
        }
        return copies;

        void Give(FieldSchema at, JsonNode? value, string place)
        {
            switch (at.Kind)
            {
                case FieldKind.Components or FieldKind.Objects when value is JsonArray list:
                    for (var i = 0; i < list.Count; i++)
                    {
                        if (list[i] is JsonObject item) GiveItem(at, item, $"{place}/{i}");
                    }
                    break;
                case FieldKind.Component when value is JsonObject component:
                    GiveItem(at, component, place);
                    break;
                case FieldKind.Object when at.Object is { } objectSchema && value is JsonObject plain:
                    GiveFields(objectSchema, plain, place);
                    break;
            }
        }
        void GiveItem(FieldSchema at, JsonObject item, string place)
        {
            if (Text(item["key"]) is not { } key)
            {
                var id = $"{place}/{TypeOf(item)}";
                if (!given.TryGetValue(id, out var made)) given[id] = made = NewKey(taken);
                item["key"] = key = made;
            }
            if (!Shared(item) && ItemSet(schema, at, item) is { } set && item["fields"] is JsonObject fields) GiveFields(set, fields, key);
        }
        void GiveFields(IFieldSet set, JsonObject fields, string place)
        {
            foreach (var (inner, value) in FieldValues(set, fields)) Give(inner, value, $"{place}/{inner.Key}");
        }
    }

    /// <summary>
    /// Whether comparing <paramref name="before"/> and <paramref name="after"/> by key loses a non-empty invariant
    /// value of this language: one whose value changed or whose item was replaced by another shape.
    /// </summary>
    private static bool FindLostInvariantValues(ContentSchema schema, FieldSchema field, MatchedContext context, JsonArray? before, JsonArray? after) =>
        LostList(schema, field, context, before ?? [], after ?? []);

    private static bool LostList(ContentSchema schema, FieldSchema listField, MatchedContext listContext, JsonArray before, JsonArray after)
    {
        var afterIndex = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var node in after)
        {
            if (node is JsonObject item && Text(item["key"]) is { } key)
            {
                afterIndex.TryAdd(key, item);
            }
        }
        foreach (var node in before)
        {
            if (node is not JsonObject item || Shared(item))
            {
                continue;
            }
            var key = Text(item["key"]);
            JsonObject? afterItem = key is not null && afterIndex.TryGetValue(key, out var found) && SameItemShape(listField, item, found) ? found : null;
            if (ItemSet(schema, listField, item) is not { } set || item["fields"] is not JsonObject fields)
            {
                continue;
            }
            var fieldsContext = ItemContext(listField, listContext);
            if (afterItem is null)
            {
                if (AnyNonEmptyInvariant(schema, set, fieldsContext, fields))
                {
                    return true;
                }
                continue;
            }
            if (LostFields(schema, set, fieldsContext, fields, afterItem["fields"] as JsonObject))
            {
                return true;
            }
        }
        return false;
    }

    private static bool LostFields(ContentSchema schema, IFieldSet set, MatchedContext fieldsContext, JsonObject before, JsonObject? after)
    {
        foreach (var inner in set.Fields)
        {
            if (!before.TryGetPropertyValue(inner.Key, out var beforeValue))
            {
                continue;
            }
            JsonNode? afterValue = after is not null && after.TryGetPropertyValue(inner.Key, out var value) ? value : null;
            if (inner.IsItemInvariant(fieldsContext))
            {
                if (!EmptyValue(inner, beforeValue) && (after is null || !SameNode(beforeValue, afterValue)))
                {
                    return true;
                }
            }
            else if (inner.IsMatchedList(fieldsContext))
            {
                if (beforeValue is JsonArray beforeList && LostList(schema, inner, fieldsContext, beforeList, afterValue as JsonArray ?? []))
                {
                    return true;
                }
            }
            else if (inner.Kind == FieldKind.Component && beforeValue is JsonObject beforeComponent)
            {
                if (Shared(beforeComponent))
                {
                    continue;
                }
                var afterComponent = afterValue as JsonObject;
                if (afterComponent is null || !SameSingleShape(beforeComponent, afterComponent))
                {
                    if (ItemSet(schema, inner, beforeComponent) is { } missingSet && beforeComponent["fields"] is JsonObject missingFields &&
                        AnyNonEmptyInvariant(schema, missingSet, inner.ChildContext(fieldsContext), missingFields))
                    {
                        return true;
                    }
                    continue;
                }
                if (ItemSet(schema, inner, beforeComponent) is { } type && beforeComponent["fields"] is JsonObject beforeFields &&
                    LostFields(schema, type, inner.ChildContext(fieldsContext), beforeFields, afterComponent["fields"] as JsonObject))
                {
                    return true;
                }
            }
            else if (inner.Kind == FieldKind.Object && inner.Object is { } objectSchema && beforeValue is JsonObject beforePlain)
            {
                var afterPlain = afterValue as JsonObject;
                if (afterPlain is null)
                {
                    if (AnyNonEmptyInvariant(schema, objectSchema, inner.ChildContext(fieldsContext), beforePlain))
                    {
                        return true;
                    }
                }
                else if (LostFields(schema, objectSchema, inner.ChildContext(fieldsContext), beforePlain, afterPlain))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static bool AnyNonEmptyInvariant(ContentSchema schema, IFieldSet set, MatchedContext fieldsContext, JsonObject fields)
    {
        foreach (var inner in set.Fields)
        {
            if (!fields.TryGetPropertyValue(inner.Key, out var value))
            {
                continue;
            }
            if (inner.IsItemInvariant(fieldsContext))
            {
                if (!EmptyValue(inner, value))
                {
                    return true;
                }
            }
            else if (inner.IsMatchedList(fieldsContext))
            {
                if (value is JsonArray list)
                {
                    foreach (var node in list.OfType<JsonObject>())
                    {
                        if (!Shared(node) && ItemSet(schema, inner, node) is { } nestedSet && node["fields"] is JsonObject child &&
                            AnyNonEmptyInvariant(schema, nestedSet, inner.ChildContext(fieldsContext), child))
                        {
                            return true;
                        }
                    }
                }
            }
            else if (inner.Kind == FieldKind.Component && value is JsonObject component)
            {
                if (!Shared(component) && ItemSet(schema, inner, component) is { } type && component["fields"] is JsonObject child &&
                    AnyNonEmptyInvariant(schema, type, inner.ChildContext(fieldsContext), child))
                {
                    return true;
                }
            }
            else if (inner.Kind == FieldKind.Object && inner.Object is { } objectSchema && value is JsonObject plain &&
                AnyNonEmptyInvariant(schema, objectSchema, inner.ChildContext(fieldsContext), plain))
            {
                return true;
            }
        }
        return false;
    }

    private static JsonObject NormalizeItem(ContentSchema schema, FieldSchema listField, MatchedContext listContext, JsonObject item)
    {
        var normalized = new JsonObject { ["key"] = item["key"]?.DeepClone(), ["type"] = TypeOf(item) };
        if (Shared(item))
        {
            normalized["ref"] = item["ref"]?.DeepClone() ?? item["sys"]?["ref"]?.DeepClone();
            return normalized;
        }
        if (ItemSet(schema, listField, item) is { } set && item["fields"] is JsonObject fields)
        {
            normalized["fields"] = NormalizeFields(schema, set, ItemContext(listField, listContext), fields);
        }
        return normalized;
    }

    private static JsonArray NormalizeList(ContentSchema schema, FieldSchema listField, MatchedContext listContext, JsonArray? list)
    {
        var normalized = new JsonArray();
        foreach (var node in list ?? [])
        {
            if (node is JsonObject item)
            {
                normalized.Add((JsonNode)NormalizeItem(schema, listField, listContext, item));
            }
        }
        return normalized;
    }

    private static JsonObject NormalizeFields(ContentSchema schema, IFieldSet set, MatchedContext fieldsContext, JsonObject fields)
    {
        var normalized = new JsonObject();
        foreach (var inner in set.Fields)
        {
            var value = fields.TryGetPropertyValue(inner.Key, out var found) ? found : null;
            if (inner.IsItemInvariant(fieldsContext))
            {
                normalized[inner.Key] = (value ?? inner.CreateDefault())?.DeepClone();
            }
            else if (inner.IsMatchedList(fieldsContext))
            {
                normalized[inner.Key] = NormalizeList(schema, inner, fieldsContext, value as JsonArray);
            }
            else if (inner.Kind == FieldKind.Component && value is JsonObject component)
            {
                normalized[inner.Key] = NormalizeItem(schema, inner, fieldsContext, component);
            }
            else if (inner.Kind == FieldKind.Object && inner.Object is { } objectSchema && value is JsonObject plain)
            {
                normalized[inner.Key] = NormalizeFields(schema, objectSchema, inner.ChildContext(fieldsContext), plain);
            }
        }
        return normalized;
    }
    private static JsonObject CopyItemExtras(JsonObject item)
    {
        var copy = new JsonObject();
        foreach (var (key, value) in item)
        {
            if (key is not ("key" or "type" or "componentType" or "fields" or "ref" or "sys")) copy[key] = value?.DeepClone();
        }
        return copy;
    }
    private static bool SameNode(JsonNode? a, JsonNode? b) => StoredJson.Same(a, b);
    private static bool EmptyValue(FieldSchema field, JsonNode? value) =>
        value is null || JsonNode.DeepEquals(value, field.CreateDefault()) ||
        value is JsonValue text && text.GetValueKind() == JsonValueKind.String && text.GetValue<string>().Length == 0 ||
        value is JsonArray list && list.Count == 0 && field.IsList ||
        value is JsonObject doc && field.Kind == FieldKind.RichText && (string?)doc["type"] == "doc" &&
        doc["content"] is JsonArray content && content.Count == 0;
    private static ContentTypeSchema? FindType(ContentSchema schema, string? key) => key is null ? null : schema.FindTypeOrAlias(key) ?? schema.FindType(key);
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
