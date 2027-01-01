using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Aronia.Json;
using Aronia.Problems;
using Aronia.Schema;

namespace Aronia.Content;

/// <summary>The result of applying a patch to a snapshot.</summary>
/// <param name="Changes">Exactly what changed, by path (component paths by key: <c>sections[k:7Hq2].headline</c>).</param>
/// <param name="ChangedFields">The top-level fields whose values changed: the unit of merging and conflict detection.</param>
public sealed record PatchOutcome(JsonObject Snapshot, IReadOnlyList<FieldChange> Changes, IReadOnlyList<string> ChangedFields)
{
    /// <summary>What normalising the input reported (Markdown constructs a rich-text field couldn't express).</summary>
    public IReadOnlyList<WriteWarning> Notes { get; init; } = [];
}

/// <summary>
/// One step of a prepared patch: a normalised value (or an unset) at a path. <see cref="Schema"/> is the field the path
/// holds a value of (for a path ending in a key, the list's field), which the differ reads to report the change per component.
/// </summary>
public sealed record PreparedChange(string Path, string Field, IReadOnlyList<PathSegment> Segments, JsonNode? Value, bool Unset)
{
    public FieldSchema? Schema { get; init; }

    internal MatchedContext Matched { get; init; } = MatchedContext.Entry;

    internal string Pointer { get; init; } = "";
}

/// <summary>
/// A step of a patch path: a field name, or an item's key in a list of components or plain objects (<c>[k:7Hq2]</c>).
/// <see cref="HasFields"/> marks a step whose value keeps its fields under <c>fields</c> (a component, or an item of a
/// list of plain objects), so the next step reads them there; <see cref="PlainObject"/> marks an item of a list of plain
/// objects (it has no component type).
/// </summary>
public sealed record PathSegment(string? Field, string? Key, bool HasFields = false, bool PlainObject = false);

/// <summary>
/// Draft arithmetic: applying field patches and computing which top-level fields a draft changes relative to its
/// base. Pure functions, so the rules are unit-tested apart from storage.
/// </summary>
public static partial class Drafts
{
    [GeneratedRegex(@"^(?<field>[a-z][A-Za-z0-9]*)|\.(?<field>[a-z][A-Za-z0-9]*)|\[k:(?<key>[A-Za-z0-9][A-Za-z0-9_-]{0,15})\]", RegexOptions.CultureInvariant)]
    private static partial Regex SegmentPattern();

    /// <summary>
    /// Applies <paramref name="set"/> and <paramref name="unset"/> to a full snapshot, normalising scalar values.
    /// For types with references or components, use <see cref="Prepare"/> and <see cref="Apply"/>, so references can be
    /// resolved in between.
    /// </summary>
    public static PatchOutcome ApplyPatch(IFieldSet type, JsonObject snapshot, JsonObject? set, IReadOnlyList<string>? unset) =>
        Apply(snapshot, Prepare(type, snapshot, set, unset, normalizer: null));

    /// <summary>
    /// Parses and normalises a patch against the current snapshot. Paths address top-level fields (<c>heading</c>),
    /// fields of plain objects (<c>seo.title</c>), items of components and plain-object lists by key, and their fields
    /// (<c>sections[k:7Hq2].headline</c>, <c>links[k:l1].url</c>); unset restores a field's default. Components without a
    /// key get one that no other component in the part uses. A path inside a value the patch also writes (a component's
    /// field in a list that list ops rebuild) applies on top of that value: outer paths come first, and the inner ones are
    /// resolved against what the outer ones write, so one addressing an item the outer value no longer has is refused.
    /// </summary>
    public static IReadOnlyList<PreparedChange> Prepare(IFieldSet type, JsonObject snapshot, JsonObject? set, IReadOnlyList<string>? unset, ValueNormalizer? normalizer,
        IReadOnlySet<string>? freshKeysInFields = null)
    {
        var changes = new List<PreparedChange>();
        var touched = new HashSet<string>(StringComparer.Ordinal);
        var given = new List<(string Path, JsonNode? Value, bool Unset)>();
        foreach (var (key, value) in set ?? [])
        {
            if (IsComputed(type, key))
            {
                // Computed values are returned with the fields, and everything returned is accepted back: they are ignored.
                continue;
            }
            var path = CanonicalPath(type, key);
            touched.Add(path);
            given.Add((path, value, false));
        }
        foreach (var key in unset ?? [])
        {
            if (IsComputed(type, key))
            {
                continue;
            }
            var path = CanonicalPath(type, key);
            if (!touched.Add(path))
            {
                throw Fail.Usage(UsageReason.BadInput, $"'{path}' is in both 'set' and 'unset'.", "Send each field in one of them.");
            }
            given.Add((path, null, true));
        }
        // The paths inside another one given, and the paths that have such a path inside them.
        var paths = new HashSet<string>(given.Select(g => g.Path), StringComparer.Ordinal);
        var (inside, around) = (new HashSet<string>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal));
        foreach (var (path, _, _) in given)
        {
            foreach (var outer in Outers(path, paths))
            {
                inside.Add(path);
                around.Add(outer);
            }
        }
        var nested = inside.Count > 0;
        if (nested)
        {
            // Outer paths first (a stable sort, so the rest keep their order).
            given = [.. given.OrderBy(g => Depth(g.Path))];
        }
        var view = nested ? (JsonObject)snapshot.DeepClone() : snapshot;
        var positions = new ItemPositions();

        // The fields the patch gives whole, each once: what they hold now is nothing the write keeps.
        var whole = new HashSet<string>(StringComparer.Ordinal);
        if (!nested && paths.Count == given.Count)
        {
            whole.UnionWith(given.Where(g => !g.Unset && type.FindField(g.Path) is not null).Select(g => g.Path));
        }

        var targets = new List<(string Path, JsonNode? Value, bool Unset, FieldSchema Field, List<PathSegment> Segments, string Pointer, MatchedContext Context)>();
        foreach (var (path, value, isUnset) in given)
        {
            var (field, segments, pointer, current, context) = ResolveIn(path);
            targets.Add((path, value, isUnset, field, segments, pointer, context));
            if (normalizer is not null && !isUnset && !inside.Contains(path) && !whole.Contains(path) && RichTextBudget.CanHold(field))
            {
                // What the write replaces doesn't count against its part's rich-text budget (a value inside another the
                // patch writes is part of what that one replaces).
                Budget(segments).Release(RichTextBudget.CountValue(normalizer.Schema, field, current, item: segments[^1].Key is not null));
            }
            if (around.Contains(path))
            {
                Lay(view, segments, isUnset ? field.CreateDefault() : value?.DeepClone(), positions);
            }
        }
        foreach (var (path, value, isUnset, field, segments, pointer, context) in targets)
        {
            if (isUnset)
            {
                if (segments[^1].Key is not null)
                {
                    throw Fail.Usage(UsageReason.BadInput, $"'{path}' is an item of a list; it can't be unset.", "Remove it with a remove op, or by setting its list without it.");
                }
                changes.Add(new PreparedChange(path, segments[0].Field!, segments, field.CreateDefault(), true) { Schema = field, Matched = context, Pointer = pointer });
                continue;
            }
            if (normalizer is not null)
            {
                normalizer.RichTextBudget = RichTextBudget.CanHold(field) ? Budget(segments) : null;
            }
            var replacesItem = segments[^1].Key is not null;
            if (replacesItem && normalizer is null)
            {
                throw BadPath(path, "list items need the content schema");
            }
            var known = normalizer?.Unknown is { } unknown ? unknown.Take(path, field, segments, value) : value;
            var normalized = replacesItem ? normalizer!.NormalizeItem(field, known, pointer)
                : normalizer is null ? FieldValues.Normalize(field, known, pointer)
                : normalizer.Normalize(field, known, pointer);
            // Starting content gets fresh component and item keys: any key sent in it is dropped before Assign makes new ones.
            if (normalizer is not null && freshKeysInFields?.Contains(field.Key) == true)
            {
                ComponentKeys.Strip(normalizer.Schema, field, normalized);
            }
            // Replacing an item by its path keeps its key.
            if (segments[^1].Key is { } key && normalized is JsonObject item && item["key"] is null)
            {
                item["key"] = key;
            }
            changes.Add(new PreparedChange(path, segments[0].Field!, segments, normalized, false) { Schema = field, Matched = context, Pointer = pointer });
        }

        if (normalizer is not null)
        {
            List<PreparedChange>?[]? inners = null;
            for (var i = 0; i < changes.Count; i++)
            {
                var outer = changes[i];
                if (outer.Value is null || outer.Schema is null)
                {
                    continue;
                }
                for (var j = 0; j < changes.Count; j++)
                {
                    if (j != i && IsInside(changes[j].Path, outer.Path))
                    {
                        (inners ??= new List<PreparedChange>?[changes.Count])[i] ??= [];
                        inners[i]!.Add(changes[j]);
                    }
                }
            }
            var used = new HashSet<string>(StringComparer.Ordinal);
            var pruned = new Dictionary<int, JsonNode?>();
            for (var i = 0; i < changes.Count; i++)
            {
                var change = changes[i];
                if (change.Value is null || change.Schema is not { } field)
                {
                    continue;
                }
                // An inner path's value takes the place of the matching part of an outer value: the outer value's keys
                // there are not named by this write, so they don't keep a keyless list from reusing them, and the outer
                // value's settlement leaves that part to the inner path.
                var value = change.Value;
                if (inners?[i] is { } replaced)
                {
                    value = value.DeepClone();
                    var places = new ItemPositions();
                    foreach (var inner in replaced)
                    {
                        Prune(value, change.Segments, inner.Segments, places);
                    }
                    pruned[i] = value;
                }
                var wrapper = change.Segments[^1].Key is not null ? new JsonArray(value) : null;
                var holder = new JsonObject { [field.Key] = wrapper ?? value };
                used.UnionWith(ComponentKeys.Collect(normalizer.Schema, new SingleField(field), holder));
                holder.Remove(field.Key);
                wrapper?.Clear();
            }
            // Whole values keep their stored keys wherever their input leaves keys out: matched lists at every level
            // compare with the list the item held before, and other lists and single components keep the stored key by
            // position and type. Applying the same input twice then changes nothing.
            var wholeNexts = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
            var previousPositions = new ItemPositions();
            var previousAnywhere = new Dictionary<string, Dictionary<string, JsonObject>>(StringComparer.Ordinal);
            var keySettlement = new MatchedLists.KeySettlement(normalizer.Schema, normalizer.Notes, used);
            for (var i = 0; i < changes.Count; i++)
            {
                var change = changes[i];
                if (change.Value is null || change.Unset || change.Schema is not { } field)
                {
                    continue;
                }
                var rootField = type.FindField(change.Segments[0].Field!);
                Func<string, JsonObject?>? moved = null;
                if (rootField is { } root && root.IsMatchedList(MatchedContext.Entry))
                {
                    if (!previousAnywhere.TryGetValue(root.Key, out var items))
                    {
                        items = MatchedLists.IndexItems(normalizer.Schema, root, MatchedContext.Entry, snapshot[root.Key]);
                        previousAnywhere[root.Key] = items;
                    }
                    moved = key => items.GetValueOrDefault(key);
                }
                var hadPrevious = TryPathValue(snapshot, change.Segments, previousPositions, out var previous, moved);
                var wholePrevious = rootField is null ? null : snapshot[rootField.Key];
                Func<JsonNode?>? wholeNext = rootField is null ? null : () => WholeNext(rootField);
                var inheritUnmatched = change.Segments.Count == 1;
                var prunedSettle = pruned.TryGetValue(i, out var withoutInner) && rootField?.IsMatchedList(MatchedContext.Entry) == true;
                var settleValue = prunedSettle ? withoutInner : change.Value;
                keySettlement.For(rootField, wholePrevious, wholeNext).Settle(field, change.Matched,
                    hadPrevious ? previous : null, settleValue, change.Pointer,
                    inheritUnmatched: field.IsMatchedList(change.Matched) || inheritUnmatched,
                    replaceItem: change.Segments[^1].Key is not null);
                if (prunedSettle)
                {
                    // The settlement ran on a copy with the inner paths left out; the keys it reused belong on the real value.
                    CopySettledKeys(settleValue, change.Value);
                }
            }

            // The field as it stands after the write. Asked for only when a list without keys loses an item, since it copies the field.
            JsonNode? WholeNext(FieldSchema rootField)
            {
                if (wholeNexts.TryGetValue(rootField.Key, out var known))
                {
                    return known;
                }
                var holder = new JsonObject { [rootField.Key] = snapshot[rootField.Key]?.DeepClone() };
                var positions = new ItemPositions();
                foreach (var change in changes)
                {
                    if (change.Segments.Count == 0 || change.Segments[0].Field != rootField.Key)
                    {
                        continue;
                    }
                    Lay(holder, change.Segments, change.Value?.DeepClone(), positions);
                }
                var result = holder[rootField.Key];
                holder.Remove(rootField.Key);
                wholeNexts[rootField.Key] = result;
                return result;
            }
            // A text or a number has nowhere to put a key, so a patch of those alone doesn't look for the ones taken.
            var keyed = changes.Where(c => c.Value is not null && c.Schema is { } field && ComponentKeys.CanHold(field)).ToList();
            if (keyed.Count > 0)
            {
                var taken = ComponentKeys.Collect(normalizer.Schema, type, snapshot);
                taken.UnionWith(used);
                foreach (var change in keyed)
                {
                    Walk(change, (set, values) => ComponentKeys.Assign(normalizer.Schema, set, values, taken));
                }
            }

            void Walk(PreparedChange change, Action<IFieldSet, JsonObject> action)
            {
                if (change.Value is null || change.Schema is not { } field)
                {
                    return;
                }
                // An item replaced by its key is walked as a one-item list of its field.
                var wrapper = change.Segments[^1].Key is not null ? new JsonArray(change.Value) : null;
                var holder = new JsonObject { [field.Key] = wrapper ?? change.Value };
                action(new SingleField(field), holder);
                holder.Remove(field.Key);
                wrapper?.Clear();
            }
        }
        if (normalizer is not null)
        {
            normalizer.RichTextBudget = null;
        }
        return changes;

        // The rich-text node budget of the part a path's top-level field is in (06): the limit, less what the part's
        // values the write keeps hold. Those it gives whole are counted only when what it gives may not fit without.
        RichTextBudget Budget(List<PathSegment> segments)
        {
            var part = type is ContentTypeSchema content
                ? content.Invariant.FindField(segments[0].Field!) is not null ? content.Invariant : content.Variant
                : type;
            if (!normalizer!.PartBudgets.TryGetValue(part, out var budget))
            {
                budget = new RichTextBudget(normalizer.MaxRichTextNodes,
                    RichTextBudget.CountFields(normalizer.Schema, part, snapshot, f => !whole.Contains(f.Key)),
                    () => RichTextBudget.CountFields(normalizer.Schema, part, snapshot, f => whole.Contains(f.Key)));
                normalizer.PartBudgets[part] = budget;
            }
            return budget;
        }

        // A path resolved against the patch's view: when that fails only because an outer value the patch writes no
        // longer has what it addresses, say so.
        (FieldSchema, List<PathSegment>, string, JsonNode?, MatchedContext) ResolveIn(string path)
        {
            if (!nested || ReferenceEquals(view, snapshot))
            {
                return Resolve(type, snapshot, path, normalizer?.Schema, positions);
            }
            try
            {
                return Resolve(type, view, path, normalizer?.Schema, positions);
            }
            catch (ProblemException) when (inside.Contains(path) && Resolves(path))
            {
                throw BadPath(path, $"this patch also writes '{Outers(path, paths).First()}' (whole, or with list ops), and what it writes there no longer has what the path addresses " +
                    "(an op removes the item, or the value set whole leaves it out)");
            }
        }

        bool Resolves(string path)
        {
            try
            {
                Resolve(type, snapshot, path, normalizer?.Schema, positions);
                return true;
            }
            catch (ProblemException)
            {
                return false;
            }
        }
    }

    /// <summary>Whether <paramref name="path"/> addresses something inside the value at <paramref name="outer"/> (<c>sections[k:a].headline</c> inside <c>sections</c>).</summary>
    internal static bool IsInside(string path, string outer) =>
        path.Length > outer.Length && path.StartsWith(outer, StringComparison.Ordinal) && path[outer.Length] is '.' or '[';

    /// <summary>Copies the keys <see cref="MatchedLists.SettleKeys"/> assigned on a pruned copy back to the value the patch applies.</summary>
    private static void CopySettledKeys(JsonNode? settled, JsonNode? value)
    {
        switch (settled, value)
        {
            case (JsonObject source, JsonObject target):
                if (source.ContainsKey("key")) target["key"] = source["key"]?.DeepClone();
                foreach (var (name, child) in source)
                {
                    if (name != "key" && target.TryGetPropertyValue(name, out var existing) && child is not null)
                    {
                        CopySettledKeys(child, existing);
                    }
                }
                break;
            case (JsonArray source, JsonArray target):
                for (var i = 0; i < Math.Min(source.Count, target.Count); i++)
                {
                    if (source[i] is not null) CopySettledKeys(source[i], target[i]);
                }
                break;
        }
    }

    /// <summary>Removes from the value at <paramref name="outerSegments"/> the part that <paramref name="innerSegments"/> replaces.</summary>
    private static void Prune(JsonNode root, IReadOnlyList<PathSegment> outerSegments, IReadOnlyList<PathSegment> innerSegments, ItemPositions positions)
    {
        var at = outerSegments.Count;
        JsonNode? current = root;
        if (outerSegments[^1].HasFields && at < innerSegments.Count && innerSegments[at].Field is not null &&
            current is JsonObject outerItem && outerItem["fields"] is JsonObject outerFields)
        {
            current = outerFields;
        }
        for (var i = at; i < innerSegments.Count; i++)
        {
            var segment = innerSegments[i];
            var last = i == innerSegments.Count - 1;
            if (segment.Key is { } key)
            {
                if (current is not JsonArray list)
                {
                    return;
                }
                var index = positions.Find(list, key);
                if (index < 0)
                {
                    return;
                }
                if (last)
                {
                    // Emptied, not removed: the positions of the others hold.
                    positions.Replace(list, index, null);
                    return;
                }
                var item = list[index];
                var next = innerSegments[i + 1];
                current = segment.HasFields && next.Field is not null && item is JsonObject obj && obj["fields"] is JsonObject itemFields
                    ? itemFields
                    : item;
            }
            else
            {
                if (current is not JsonObject obj || segment.Field is not { } field)
                {
                    return;
                }
                if (last)
                {
                    obj.Remove(field);
                    return;
                }
                var value = obj[field];
                var next = innerSegments[i + 1];
                current = segment.HasFields && next.Field is not null && value is JsonObject item && item["fields"] is JsonObject itemFields
                    ? itemFields
                    : value;
            }
        }
    }

    /// <summary>
    /// Those of <paramref name="paths"/> that <paramref name="path"/> is inside (<see cref="IsInside"/>), the outermost
    /// first. Looks as deep as a value can be nested (<see cref="MaxDepth"/>): a longer path addresses nothing.
    /// </summary>
    internal static List<string> Outers(string path, HashSet<string> paths)
    {
        var found = new List<string>();
        var lookup = paths.GetAlternateLookup<ReadOnlySpan<char>>();
        var end = 0;
        for (var depth = 0; depth < MaxDepth && end < path.Length; depth++)
        {
            var next = path.AsSpan(end + 1).IndexOfAny('.', '[');
            if (next < 0)
            {
                break;
            }
            end += 1 + next;
            if (lookup.TryGetValue(path.AsSpan(0, end), out var outer))
            {
                found.Add(outer);
            }
        }
        return found;
    }

    /// <summary>How deep JSON is read, and so the most steps a path to anything stored has.</summary>
    private const int MaxDepth = 64;

    private static int Depth(string path) => path.Count(c => c is '.' or '[');

    /// <summary>Puts a value the patch writes (as given) into its view, so the paths inside it resolve against it.</summary>
    private static void Lay(JsonObject view, IReadOnlyList<PathSegment> segments, JsonNode? value, ItemPositions positions)
    {
        var container = Navigate(view, segments, positions, out var leaf, out _);
        if (leaf.Key is { } key && container is JsonArray list)
        {
            if (value is JsonObject item && item["key"] is null)
            {
                item["key"] = key;
            }
            positions.Replace(list, IndexOf(list, key, positions), value);
        }
        else if (leaf.Field is { } name && container is JsonObject obj)
        {
            obj[name] = value;
        }
    }

    private static bool IsComputed(IFieldSet type, string path) => type is ContentTypeSchema t && t.Computed.Any(c => c.Key == path);

    /// <summary>
    /// Refuses a patch, as <see cref="Prepare"/> does, when the <paramref name="top"/> field its <paramref name="paths"/> start in isn't one of the
    /// type's (nor an earlier key of one, or a computed one, which is ignored), without looking at a value.
    /// </summary>
    internal static void CheckTopField(ContentTypeSchema type, string top, IEnumerable<string> paths)
    {
        if (type.FindField(top) is null && !IsComputed(type, top) && !type.Fields.Any(f => f.RenamedFrom.Contains(top)))
        {
            _ = Prepare(type, [], new JsonObject(paths.Select(p => KeyValuePair.Create(p, (JsonNode?)null))), null, normalizer: null);
        }
    }

    /// <summary>
    /// Applies prepared changes to a copy of the snapshot, in order. Changes that leave a value as it was are not
    /// reported; the rest are reported per component (<see cref="FieldChanges"/>): a list written whole, or by list
    /// operations, shows up as the items inserted, removed and changed, and its order. A change inside another one the
    /// patch made (a component's field in a list ops rebuilt) is reported with that one, which compares its value before
    /// with its value after both.
    /// </summary>
    public static PatchOutcome Apply(JsonObject snapshot, IReadOnlyList<PreparedChange> prepared) => Apply(snapshot, prepared, copyUnchanged: true);

    /// <summary>
    /// <see cref="Apply(JsonObject, IReadOnlyList{PreparedChange})"/>; without <paramref name="copyUnchanged"/>, a patch that
    /// changes nothing returns <paramref name="snapshot"/> itself as its snapshot rather than a copy (the caller's to give).
    /// </summary>
    internal static PatchOutcome Apply(JsonObject snapshot, IReadOnlyList<PreparedChange> prepared, bool copyUnchanged)
    {
        // The copy is made when the first change applies: until then the snapshot is what it would hold.
        JsonObject? result = null;
        var applied = new List<(PreparedChange Change, JsonNode? Before, string? Component)>();
        var positions = new ItemPositions();
        foreach (var change in prepared)
        {
            var container = Navigate(result ?? snapshot, change.Segments, positions, out var leaf, out var component);
            JsonNode? before;
            if (leaf.Key is { } key)
            {
                var list = (JsonArray)container!;
                var index = IndexOf(list, key, positions, change.Path);
                before = list[index];
                if (Holds(before, change.Value))
                {
                    continue;
                }
                if (result is null)
                {
                    result = (JsonObject)snapshot.DeepClone();
                    list = (JsonArray)Navigate(result, change.Segments, positions, out _, out _)!;
                    before = list[index];
                }
                positions.Replace(list, index, change.Value?.DeepClone());
            }
            else
            {
                var obj = (JsonObject)container!;
                before = obj[leaf.Field!];
                if (Holds(before, change.Value))
                {
                    continue;
                }
                if (result is null)
                {
                    result = (JsonObject)snapshot.DeepClone();
                    obj = (JsonObject)Navigate(result, change.Segments, positions, out _, out _)!;
                    before = obj[leaf.Field!];
                }
                obj[leaf.Field!] = change.Value?.DeepClone();
            }
            applied.Add((change, before, component));
        }
        if (result is null)
        {
            return new PatchOutcome(copyUnchanged ? (JsonObject)snapshot.DeepClone() : snapshot, [], []);
        }

        var changes = new List<FieldChange>();
        var top = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var paths = new HashSet<string>(applied.Select(a => a.Change.Path), StringComparer.Ordinal);
        foreach (var (change, before, component) in applied)
        {
            if (seen.Add(change.Field))
            {
                top.Add(change.Field);
            }
            if (Outers(change.Path, paths).Count > 0)
            {
                continue;
            }
            var after = ValueAt(result, change.Segments, positions);
            if (change.Schema is { } field)
            {
                FieldChanges.Of(field, change.Path, before, after, item: change.Segments[^1].Key is not null, changes, component);
            }
            else if (!JsonNode.DeepEquals(before, after))
            {
                changes.Add(new FieldChange(change.Path, before?.DeepClone(), after?.DeepClone()));
            }
        }
        var changed = top.Where(f => !JsonNode.DeepEquals(result[f], snapshot[f])).ToList();
        return new PatchOutcome(result, changes, changed);
    }

    /// <summary>The value a path holds in <paramref name="root"/>.</summary>
    private static JsonNode? ValueAt(JsonObject root, IReadOnlyList<PathSegment> segments, ItemPositions positions)
    {
        var container = Navigate(root, segments, positions, out var leaf, out _);
        return leaf.Key is { } key ? ((JsonArray)container!)[IndexOf((JsonArray)container!, key, positions)] : ((JsonObject)container!)[leaf.Field!];
    }

    /// <summary>The top-level fields whose values differ from the base, in schema order.</summary>
    public static List<string> ChangedFields(IFieldSet type, JsonObject draft, JsonObject baseFields) =>
        [.. type.Fields.Where(f => !JsonNode.DeepEquals(draft[f.Key], baseFields[f.Key])).Select(f => f.Key)];

    /// <summary>A draft read: the base (what is published now) with the draft's changed fields laid over it.</summary>
    public static JsonObject Overlay(JsonObject baseFields, JsonObject draft, IEnumerable<string> changedFields)
    {
        var result = (JsonObject)baseFields.DeepClone();
        OverlayInPlace(result, draft, changedFields);
        return result;
    }

    /// <summary>Lays the draft's changed fields over an object the caller owns.</summary>
    public static void OverlayInPlace(JsonObject result, JsonObject draft, IEnumerable<string> changedFields)
    {
        foreach (var key in changedFields)
        {
            result[key] = draft[key]?.DeepClone();
        }
    }

    /// <summary>
    /// <see cref="JsonNode.DeepEquals"/>, which makes a node of everything in both values. Here objects and lists are compared as they are
    /// written first: stored values nobody has looked inside are then compared without a node made, and what is written alike is alike.
    /// </summary>
    internal static bool SameValue(JsonNode? a, JsonNode? b)
    {
        if (ReferenceEquals(a, b))
        {
            return true;
        }
        if ((a, b) is not ((JsonObject, JsonObject) or (JsonArray, JsonArray)))
        {
            return JsonNode.DeepEquals(a, b);
        }
        using (var first = Written(a!))
        using (var second = Written(b!))
        {
            if (first.Written.SequenceEqual(second.Written))
            {
                return true;
            }
        }
        return JsonNode.DeepEquals(a, b);
    }

    /// <summary>
    /// <see cref="JsonNode.DeepEquals"/> of a stored value, which nobody may have looked inside, and one just made: the stored one is read as
    /// it is written along the other, so no node is made of it while they are alike, whatever the order of its properties (jsonb has its own).
    /// </summary>
    internal static bool Holds(JsonNode? stored, JsonNode? value)
    {
        if (ReferenceEquals(stored, value))
        {
            return true;
        }
        if ((stored, value) is (JsonObject, JsonObject) or (JsonArray, JsonArray))
        {
            using var written = Written(stored!);
            var reader = new Utf8JsonReader(written.Written, new JsonReaderOptions { MaxDepth = StoredJson.MaxDepth });
            if (reader.Read() && Reads(ref reader, value))
            {
                return true;
            }
        }
        return JsonNode.DeepEquals(stored, value);
    }

    /// <summary>
    /// Whether the value the reader is at is surely <paramref name="value"/>, leaving the reader at its end. False says nothing: numbers that
    /// aren't plain integers, and objects of more properties than are looked through here, are for <see cref="JsonNode.DeepEquals"/>.
    /// </summary>
    private static bool Reads(ref Utf8JsonReader reader, JsonNode? value)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.StartObject:
            {
                if (value is not JsonObject { Count: <= 64 } obj)
                {
                    return false;
                }
                // Which of the properties were met: each once, so as many as there are is all of them.
                ulong met = 0;
                var next = 0;
                var count = 0;
                while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
                {
                    var at = -1;
                    for (var i = 0; i < obj.Count; i++)
                    {
                        // Most often in the same order.
                        var candidate = (next + i) % obj.Count;
                        if (reader.ValueTextEquals(obj.GetAt(candidate).Key))
                        {
                            at = candidate;
                            break;
                        }
                    }
                    if (at < 0 || (met & (1UL << at)) != 0 || !reader.Read() || !Reads(ref reader, obj.GetAt(at).Value))
                    {
                        return false;
                    }
                    met |= 1UL << at;
                    next = at + 1;
                    count++;
                }
                return count == obj.Count;
            }
            case JsonTokenType.StartArray:
            {
                if (value is not JsonArray list)
                {
                    return false;
                }
                var i = 0;
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    if (i >= list.Count || !Reads(ref reader, list[i++]))
                    {
                        return false;
                    }
                }
                return i == list.Count;
            }
            case JsonTokenType.String:
                return value is JsonValue text && text.GetValueKind() == JsonValueKind.String && text.TryGetValue<string>(out var expected) && reader.ValueTextEquals(expected);
            case JsonTokenType.Number:
                return value is JsonValue number && number.GetValueKind() == JsonValueKind.Number && reader.TryGetInt64(out var integer) &&
                    (number.TryGetValue<long>(out var l) ? l == integer : number.TryGetValue<int>(out var n) && n == integer);
            case JsonTokenType.True:
                return value?.GetValueKind() == JsonValueKind.True;
            case JsonTokenType.False:
                return value?.GetValueKind() == JsonValueKind.False;
            default:
                return value is null;
        }
    }

    /// <summary>A value as it is written, in a rented buffer.</summary>
    private static RentedBuffer Written(JsonNode value)
    {
        var buffer = new RentedBuffer();
        using var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { SkipValidation = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        value.WriteTo(writer);
        return buffer;
    }

    /// <summary>A patch path with a renamed field's earlier key replaced by its current key (input may still name the old one).</summary>
    private static string CanonicalPath(IFieldSet type, string path)
    {
        var end = path.IndexOfAny(['.', '[']);
        var head = end < 0 ? path : path[..end];
        if (type.FindField(head) is not null)
        {
            return path;
        }
        return type.Fields.FirstOrDefault(f => f.RenamedFrom.Contains(head)) is { } renamed ? renamed.Key + path[head.Length..] : path;
    }

    /// <summary>Whether <paramref name="path"/> has a patch path's form (<c>heading</c>, <c>seo.title</c>, <c>sections[k:7Hq2].headline</c>).</summary>
    public static bool IsPath(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        try
        {
            Parse(path);
            return true;
        }
        catch (ProblemException)
        {
            return false;
        }
    }

    /// <summary>
    /// The field a path names in an entry's fields and the value it holds there, read by the same rules a patch path is
    /// (a renamed field's earlier key, objects, components and list items by key): the admin assistant's pointed element
    /// (M22-C, docs/spec/08-agents.md#context-from-the-admin). Refuses as a patch would (<c>badPath</c>, an unknown field).
    /// <paramref name="top"/> is the entry type's own field the path starts in.
    /// </summary>
    public static (FieldSchema Field, FieldSchema Top, JsonNode? Value) ReadPath(ContentTypeSchema type, JsonObject fields, string path)
    {
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(fields);
        ArgumentNullException.ThrowIfNull(path);
        var canonical = CanonicalPath(type, path);
        var (field, segments, _, value, _) = Resolve(type, fields, canonical, type.Schema, new ItemPositions());
        return (field, type.FindField(segments[0].Field!)!, value);
    }

    /// <summary>The value at a patch path, or false when the path doesn't resolve in <paramref name="fields"/> (a missing item or component).</summary>
    internal static bool TryReadPath(ContentTypeSchema type, JsonObject fields, string path, out JsonNode? value) =>
        TryReadPath(type, fields, path, out value, out _);

    /// <summary>
    /// As <see cref="TryReadPath(ContentTypeSchema, JsonObject, string, out JsonNode?)"/>, also saying whether the path
    /// exists there (a missing field reads as null, but is not present).
    /// </summary>
    internal static bool TryReadPath(ContentTypeSchema type, JsonObject fields, string path, out JsonNode? value, out bool present)
    {
        try
        {
            var canonical = CanonicalPath(type, path);
            var (_, segments, _, current, _) = Resolve(type, fields, canonical, type.Schema, new ItemPositions());
            value = current?.DeepClone();
            present = IsPresent(fields, segments);
            return true;
        }
        catch (ProblemException)
        {
            value = null;
            present = false;
            return false;
        }
    }

    /// <summary>The field a patch path names, its matched context and whether the path ends at an item, or false when it doesn't resolve in <paramref name="fields"/>.</summary>
    internal static bool TryResolveField(ContentTypeSchema type, JsonObject fields, string path, ItemPositions positions,
        out FieldSchema field, out MatchedContext context, out bool isItem)
    {
        try
        {
            (field, var segments, _, _, context) = Resolve(type, fields, CanonicalPath(type, path), type.Schema, positions);
            isItem = segments[^1].Key is not null;
            return true;
        }
        catch (ProblemException)
        {
            (field, context, isItem) = (null!, MatchedContext.Entry, false);
            return false;
        }
    }

    /// <summary>A path of a patch whose value can hold keyed items: what it sets, what it held before the patch and what it holds after it.</summary>
    internal sealed record LaidPath(string Path, FieldSchema Field, MatchedContext Context, bool IsItem, bool IsInner, JsonNode? Before, JsonNode? After);

    /// <summary>
    /// Resolves the paths of <paramref name="set"/> that can hold keyed items as <see cref="Prepare"/> does, the outer ones first and the inner
    /// ones against what those write. A path that doesn't resolve is left out. <paramref name="anywhere"/> finds the item with a key before the
    /// patch, for a path through an item that the patch moves.
    /// </summary>
    internal static List<LaidPath> LayPaths(ContentTypeSchema type, JsonObject fields, JsonObject set, Func<string, JsonObject?> anywhere)
    {
        var view = (JsonObject)fields.DeepClone();
        var (positions, before) = (new ItemPositions(), new ItemPositions());
        var given = set.Select(p => (p.Key, Path: CanonicalPath(type, p.Key), p.Value)).OrderBy(g => Depth(g.Path)).ToList();
        var paths = new HashSet<string>(given.Select(g => g.Path), StringComparer.Ordinal);
        var found = new List<(string Key, string Path, FieldSchema Field, List<PathSegment> Segments, MatchedContext Context)>();
        foreach (var (key, path, value) in given)
        {
            try
            {
                var (field, segments, _, _, context) = Resolve(type, view, path, type.Schema, positions);
                if (ComponentKeys.CanHold(field))
                {
                    Lay(view, segments, value?.DeepClone(), positions);
                    found.Add((key, path, field, segments, context));
                }
            }
            catch (ProblemException)
            {
                // Prepare refuses the patch, and says why.
            }
        }
        var laid = new List<LaidPath>();
        foreach (var (key, path, field, segments, context) in found)
        {
            // An item given another key or none at all is no longer where its path says: Prepare refuses that too.
            if (TryPathValue(view, segments, positions, out var now))
            {
                laid.Add(new LaidPath(key, field, context, segments[^1].Key is not null, Outers(path, paths).Count > 0,
                    TryPathValue(fields, segments, before, out var old, anywhere) ? old : null, now));
            }
        }
        return laid;
    }

    /// <summary>Whether the path resolved by <see cref="Resolve"/> is actually in <paramref name="fields"/>, not merely readable as null.</summary>
    private static bool IsPresent(JsonObject fields, IReadOnlyList<PathSegment> segments)
    {
        JsonNode? container = fields;
        for (var i = 0; i < segments.Count; i++)
        {
            var segment = segments[i];
            if (segment.Key is { } key)
            {
                if (container is not JsonArray list)
                {
                    return false;
                }
                JsonObject? match = null;
                foreach (var node in list)
                {
                    if (node is JsonObject item && item["key"] is JsonValue itemKey &&
                        itemKey.GetValueKind() == System.Text.Json.JsonValueKind.String &&
                        itemKey.GetValue<string>() == key)
                    {
                        match = item;
                        break;
                    }
                }
                if (match is null)
                {
                    return false;
                }
                if (i == segments.Count - 1)
                {
                    return true;
                }
                container = match["fields"];
            }
            else
            {
                if (segment.Field is not { } field || container is not JsonObject obj || !obj.TryGetPropertyValue(field, out var value))
                {
                    return false;
                }
                if (i == segments.Count - 1)
                {
                    return true;
                }
                container = segment.HasFields
                    ? (value is JsonObject component ? component["fields"] : null)
                    : value;
            }
            if (container is null)
            {
                return false;
            }
        }
        return false;
    }

    /// <summary>Sets the value at a patch path that resolves in <paramref name="fields"/>.</summary>
    internal static void SetPath(ContentTypeSchema type, JsonObject fields, string path, JsonNode? value)
    {
        var canonical = CanonicalPath(type, path);
        var (_, segments, _, _, _) = Resolve(type, fields, canonical, type.Schema, new ItemPositions());
        Lay(fields, segments, value?.DeepClone(), new ItemPositions());
    }

    /// <summary>Parses a patch path into segments and finds the field it sets, with a JSON Pointer for errors and the value the path holds now.</summary>
    private static (FieldSchema Field, List<PathSegment> Segments, string Pointer, JsonNode? Current, MatchedContext Context) Resolve(IFieldSet type, JsonObject snapshot, string path, ContentSchema? schema, ItemPositions positions)
    {
        var segments = Parse(path);
        var field = type.FindField(segments[0].Field!) ?? throw UnknownField(type, segments[0].Field!, path);
        var context = MatchedContext.Entry;
        if (field.Kind == FieldKind.Component)
        {
            segments[0] = segments[0] with { HasFields = true };
        }
        var pointer = "/fields/" + field.Key;
        JsonNode? value = snapshot[field.Key];
        for (var i = 1; i < segments.Count; i++)
        {
            var segment = segments[i];
            if (segment.Key is { } key)
            {
                if (field.Kind is not (FieldKind.Components or FieldKind.Objects) || value is not JsonArray list)
                {
                    throw BadPath(path, $"'{field.Key}' isn't a list of components or plain objects, so it can't be addressed by key");
                }
                context = field.ChildContext(context);
                var index = IndexOf(list, key, positions, path);
                value = list[index];
                pointer += "/" + index;
                segments[i] = segment with { HasFields = true, PlainObject = field.Kind == FieldKind.Objects };
                continue;
            }

            IFieldSet? inner;
            switch (field.Kind)
            {
                case FieldKind.Object:
                    if (value is not JsonObject)
                    {
                        throw BadPath(path, $"'{field.Key}' is null; set the whole object");
                    }
                    inner = field.Object;
                    context = field.ChildContext(context);
                    break;
                case FieldKind.Objects:
                    if (segments[i - 1].Key is null)
                    {
                        throw BadPath(path, $"address an item of '{field.Key}' by its key first, as {field.Key}[k:KEY]");
                    }
                    if (value is not JsonObject objectItem)
                    {
                        throw BadPath(path, $"the item of '{field.Key}' isn't an object; set the whole item");
                    }
                    inner = field.Object;
                    value = objectItem["fields"];
                    pointer += "/fields";
                    break;
                case FieldKind.Component or FieldKind.Components:
                    if (field.Kind == FieldKind.Components && segments[i - 1].Key is null)
                    {
                        throw BadPath(path, $"address a component of '{field.Key}' by its key first, as {field.Key}[k:KEY]");
                    }
                    if (value is null)
                    {
                        throw BadPath(path, $"'{field.Key}' is null; set the whole component");
                    }
                    if (value is not JsonObject item || item.ContainsKey("ref") || item["sys"]?["ref"] is JsonValue)
                    {
                        throw BadPath(path, "a shared component's fields belong to its own entry; change them there");
                    }
                    inner = schema?.FindType((string)item["type"]!);
                    value = item["fields"];
                    context = field.ChildContext(context);
                    pointer += "/fields";
                    break;
                default:
                    throw BadPath(path, $"'{field.Key}' has no nested fields");
            }
            if (inner is null)
            {
                throw BadPath(path, "nested paths into components need the content schema");
            }
            field = inner.FindField(segment.Field!) ?? throw UnknownField(inner, segment.Field!, path);
            pointer += "/" + field.Key;
            value = (value as JsonObject)?[field.Key];
            if (field.Kind == FieldKind.Component)
            {
                segments[i] = segment with { HasFields = true };
            }
        }
        return (field, segments, pointer, value, context);
    }

    private static List<PathSegment> Parse(string path)
    {
        var segments = new List<PathSegment>();
        var at = 0;
        foreach (Match match in SegmentPattern().Matches(path))
        {
            if (match.Index != at || (at == 0) != (match.Value[0] is not '.' and not '['))
            {
                break;
            }
            segments.Add(match.Groups["key"].Success ? new PathSegment(null, match.Groups["key"].Value) : new PathSegment(match.Groups["field"].Value, null));
            at += match.Length;
        }
        if (at != path.Length || segments.Count == 0)
        {
            throw BadPath(path, "use a field key, 'object.field' or 'list[k:KEY].field'");
        }
        return segments;
    }

    /// <summary>The value a path holds in <paramref name="root"/>, if the path resolves through what is there.
    /// <paramref name="anywhere"/> finds an item with a key wherever it stood in the field, for a moved item whose
    /// earlier place a path at its new place no longer names.</summary>
    private static bool TryPathValue(JsonObject root, IReadOnlyList<PathSegment> segments, ItemPositions positions, out JsonNode? value,
        Func<string, JsonObject?>? anywhere = null)
    {
        JsonNode? container = root;
        for (var i = 0; i < segments.Count - 1; i++)
        {
            var segment = segments[i];
            if (segment.Key is { } key)
            {
                if (container is JsonArray list && positions.Find(list, key) is >= 0 and var index)
                {
                    value = list[index];
                }
                else if (anywhere?.Invoke(key) is { } moved)
                {
                    value = moved;
                }
                else
                {
                    value = null;
                    return false;
                }
            }
            else
            {
                if (container is not JsonObject obj)
                {
                    value = null;
                    return false;
                }
                value = obj[segment.Field!];
            }
            container = segment.HasFields && segments[i + 1].Field is not null && value is JsonObject item
                ? item["fields"]
                : value;
        }
        var leaf = segments[^1];
        if (leaf.Key is { } leafKey)
        {
            if (container is JsonArray list && positions.Find(list, leafKey) is >= 0 and var index)
            {
                value = list[index];
                return true;
            }
            if (anywhere?.Invoke(leafKey) is { } movedLeaf)
            {
                value = movedLeaf;
                return true;
            }
            value = null;
            return false;
        }
        if (container is not JsonObject leafObject)
        {
            value = null;
            return false;
        }
        value = leafObject[leaf.Field!];
        return true;
    }

    /// <summary>The object or list that holds the last segment of a path, and the type of the innermost component it is in.</summary>
    private static JsonNode? Navigate(JsonObject root, IReadOnlyList<PathSegment> segments, ItemPositions positions, out PathSegment leaf, out string? component)
    {
        JsonNode? container = root;
        component = null;
        for (var i = 0; i < segments.Count - 1; i++)
        {
            var segment = segments[i];
            var next = segments[i + 1];
            JsonNode? value;
            if (segment.Key is { } key)
            {
                value = ((JsonArray)container!)[IndexOf((JsonArray)container!, key, positions)];
            }
            else
            {
                value = ((JsonObject)container!)[segment.Field!];
            }
            // Fields of a component (and of an item of a list of plain objects) live under its "fields". The innermost
            // item names the component: none for a plain object.
            if (segment.HasFields && next.Field is not null && value is JsonObject item)
            {
                component = segment.PlainObject ? null : (string?)(item["type"] as JsonValue) ?? component;
                value = item["fields"];
            }
            container = value;
        }
        leaf = segments[^1];
        return container;
    }

    private static int IndexOf(JsonArray list, string key, ItemPositions positions, string? path = null) =>
        positions.Find(list, key) is >= 0 and var index ? index : throw BadPath(path ?? key, $"there is no item with the key '{key}'");

    private static ProblemException UnknownField(IFieldSet type, string key, string path)
    {

        var owner = type switch
        {
            ContentTypeSchema t => t.Key,
            PartSchema p => p.Type.Key,
            ObjectSchema o => o.Name,
            _ => "The entry",
        };
        return Fail.Usage(UsageReason.UnknownField, $"'{owner}' has no field '{key}'.",
            $"'{owner}' has the fields: {string.Join(", ", type.Fields.Select(f => f.Key))}.",
            [new ProblemError("/set/" + path, "unknownField", $"'{owner}' has no field '{key}'")]);
    }

    private static ProblemException BadPath(string path, string why) =>
        Fail.Usage(UsageReason.BadPath, $"The patch path '{path}' can't be applied: {why}.",
            "Paths address fields (heading), object fields (seo.title), and items of lists and their fields by key (sections[k:7Hq2].headline, links[k:l1].url).",
            [new ProblemError("/set/" + path, "badPath", why)]);

    private sealed class SingleField(FieldSchema field) : IFieldSet
    {
        public IReadOnlyList<FieldSchema> Fields { get; } = [field];

        public FieldSchema? FindField(string key) => key == field.Key ? field : null;
    }
}
