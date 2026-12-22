using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Json;

namespace Aronia.Schema;

/// <summary>
/// The key history of the applied manifests, as stored with each schema revision (<c>schema_revisions.history</c>):
/// every earlier key of a type, a field (of a type or a plain object) and an enum member, the field keys pruned, and
/// the revision from which stored values under a reused key count. It is cumulative, so removing a
/// <c>[RenamedFrom]</c> from the code never loses where values are stored (docs/spec/04-schema.md#reading-old-versions).
/// </summary>
public sealed record SchemaHistoryData
{
    /// <summary>Earlier type keys by the current key they read as.</summary>
    public Dictionary<string, string>? Types { get; init; }

    /// <summary>Per type (current key): earlier field keys by the current key.</summary>
    public Dictionary<string, Dictionary<string, string>>? Fields { get; init; }

    /// <summary>Per plain object type (name): earlier field keys by the current key.</summary>
    public Dictionary<string, Dictionary<string, string>>? ObjectFields { get; init; }

    /// <summary>Per enum (name): earlier member keys by the current key.</summary>
    public Dictionary<string, Dictionary<string, string>>? Enums { get; init; }

    /// <summary>Per type: field keys pruned, with the revision that pruned them. Their stored values are dropped when read and written.</summary>
    public Dictionary<string, Dictionary<string, int>>? Pruned { get; init; }

    /// <summary>Per plain object type: field keys pruned, with the revision that pruned them.</summary>
    public Dictionary<string, Dictionary<string, int>>? ObjectPruned { get; init; }

    /// <summary>
    /// Per type: field keys that were pruned (or were an earlier key) and then added again, with the revision that added
    /// them. Values under the key in versions written before that revision belong to the old field and are dropped.
    /// </summary>
    public Dictionary<string, Dictionary<string, int>>? ValidFrom { get; init; }

    /// <summary>Per plain object type: field keys pruned (or renamed away) and then added again, with the revision that added them.</summary>
    public Dictionary<string, Dictionary<string, int>>? ObjectValidFrom { get; init; }

    /// <summary>
    /// Per type: field keys that have belonged to more than one field, with what values stored under them before each change read as (#345),
    /// oldest first. It says more than <see cref="ValidFrom"/>, which stays for versions of Aronia that read nothing else. Null when the history was
    /// written by one of those: it is worked out from the manifests then (<see cref="SchemaHistory.IsComplete"/>).
    /// </summary>
    public Dictionary<string, Dictionary<string, List<KeyReading>>>? Taken { get; init; }

    /// <summary>Per plain object type: field keys that have belonged to more than one field, as <see cref="Taken"/>.</summary>
    public Dictionary<string, Dictionary<string, List<KeyReading>>>? ObjectTaken { get; init; }

    /// <summary>Component type keys that have belonged to more than one type, with the type stored components naming them before each change are of, oldest first.</summary>
    public Dictionary<string, List<KeyReading>>? TypesTaken { get; init; }
}

/// <summary>What a stored key means in versions written before revision <paramref name="Until"/>, when the key changed hands.</summary>
/// <param name="Fields">The current keys of the fields (or the component type) values under it are of; none when they are dropped.</param>
/// <param name="Own">
/// Whether they are also what the key reads as otherwise: a field was renamed and another added under its earlier key at once, which nothing stored
/// tells from a new field beside the old one, so both have the value.
/// </param>
public sealed record KeyReading(int Until, IReadOnlyList<string> Fields, bool Own = false);

/// <summary>The key history, ready for lookups, with the revision number of every applied manifest hash.</summary>
public sealed class SchemaHistory
{
    private readonly IReadOnlyDictionary<string, int> _revisions;
    private readonly Dictionary<string, Dictionary<string, List<KeyReading>>> _taken;
    private readonly Dictionary<string, Dictionary<string, List<KeyReading>>> _objectTaken;

    public SchemaHistory(SchemaHistoryData data, IReadOnlyDictionary<string, int> revisions)
    {
        Data = data;
        _revisions = revisions;
        _taken = Settled(data.Taken, data.ValidFrom);
        _objectTaken = Settled(data.ObjectTaken, data.ObjectValidFrom);
    }

    public static SchemaHistory Empty { get; } = new(new SchemaHistoryData(), new Dictionary<string, int>());

    public SchemaHistoryData Data { get; }

    public bool IsEmpty =>
        (Data.Types?.Count ?? 0) == 0 && (Data.Fields?.Count ?? 0) == 0 && (Data.ObjectFields?.Count ?? 0) == 0 && (Data.Enums?.Count ?? 0) == 0 &&
        (Data.Pruned?.Count ?? 0) == 0 && (Data.ObjectPruned?.Count ?? 0) == 0 && (Data.ValidFrom?.Count ?? 0) == 0 &&
        (Data.ObjectValidFrom?.Count ?? 0) == 0 && _taken.Count == 0 && _objectTaken.Count == 0 && (Data.TypesTaken?.Count ?? 0) == 0;

    /// <summary>Whether the history says what values under a key that changed hands read as; one written by a version of Aronia before #345 doesn't.</summary>
    internal static bool IsComplete(SchemaHistoryData data) => data.Taken is not null;

    /// <summary>The revision a manifest hash was applied as; 0 when it isn't in the history (treated as older than every revision).</summary>
    public int RevisionOf(string hash) => _revisions.GetValueOrDefault(hash);

    public string Serialize() => JsonSerializer.Serialize(Data, AroniaJson.Context.SchemaHistoryData);

    public static SchemaHistoryData Parse(string? json) =>
        string.IsNullOrEmpty(json) ? new SchemaHistoryData() : JsonSerializer.Deserialize(json, AroniaJson.Context.SchemaHistoryData) ?? new SchemaHistoryData();

    /// <summary>
    /// A version's stored values under the keys their fields have now, where a key changed hands since it was written: a value under a key that was
    /// a renamed field's then and is another's now is the renamed field's, and one of a field that was pruned before its key was added again is
    /// dropped. At the top level, inside plain objects and components (whose types have key histories of their own, and whose type keys can
    /// change hands too), in lists and rich text. <paramref name="schemaHash"/> is the manifest the version was written under. Every other
    /// earlier key is left as it is: the fields read those themselves (<see cref="FieldSchema.ReadKeys"/>). Once per stored version.
    /// </summary>
    public JsonObject Rekey(ContentTypeSchema type, JsonObject data, string schemaHash) => Rekey(type, data, RevisionOf(schemaHash));

    /// <summary>The same for values known to be written under a revision: a draft's, which are never older than the plan before the one being applied.</summary>
    internal JsonObject Rekey(ContentTypeSchema type, JsonObject data, int revision) =>
        RekeyCopy(type, data, (readings, _, _) => readings.FirstOrDefault(r => revision < r.Until));

    /// <summary>
    /// The reading for a draft from before the history told what a key's values are (<see cref="IsComplete"/>), which doesn't say when it was written. A
    /// draft holds every field of its model, so one without the renamed field, and with its earlier key, was written before the rename.
    /// </summary>
    private static KeyReading? Undated(IReadOnlyList<KeyReading> readings, IFieldSet? set, JsonObject values) =>
        set is null ? null : readings.FirstOrDefault(r => r.Fields.Count > 0 && r.Fields.All(f => set.FindField(f) is not null && !Holds(set, values, f)));

    /// <summary>Which reading of a key that changed hands goes for the values, if any; the set is null for a component's type key.</summary>
    private delegate KeyReading? Which(IReadOnlyList<KeyReading> readings, IFieldSet? set, JsonObject values);

    private bool AnyTaken => _taken.Count > 0 || _objectTaken.Count > 0 || (Data.TypesTaken?.Count ?? 0) > 0;

    private JsonObject RekeyCopy(IFieldSet set, JsonObject data, Which which)
    {
        if (!AnyTaken)
        {
            return data;
        }
        var result = (JsonObject)data.DeepClone();
        return RekeySet(set, result, which) ? result : data;
    }

    private Dictionary<string, List<KeyReading>>? TakenIn(IFieldSet set) => set switch
    {
        ContentTypeSchema type => _taken.GetValueOrDefault(type.Key),
        PartSchema part => _taken.GetValueOrDefault(part.Type.Key),
        ObjectSchema obj => _objectTaken.GetValueOrDefault(obj.Name),
        _ => null,
    };

    /// <summary>Whether the values already have one of the field with this key, under it or a key it is read from.</summary>
    private static bool Holds(IFieldSet set, JsonObject values, string field) => values.ContainsKey(field) || set.FindField(field)?.StoredKey(values) is not null;

    /// <summary>Where each key of a set's values goes that isn't its own field's: the fields whose values they are, and whether they stay as well.</summary>
    private List<(string Key, KeyReading Reading)> Moves(IFieldSet set, JsonObject values, Which which) =>
        [.. from taken in TakenIn(set) ?? []
            where values.ContainsKey(taken.Key)
            let reading = which(taken.Value, set, values)
            where reading is not null
            select (taken.Key, reading)];

    private static bool Move(IFieldSet set, JsonObject values, List<(string Key, KeyReading Reading)> moves)
    {
        // Out first: a key can be both what a value leaves and where another one goes.
        var taken = moves.Select(m => (m.Reading.Fields, Value: values[m.Key])).ToList();
        foreach (var (key, reading) in moves)
        {
            if (!reading.Own)
            {
                values.Remove(key);
            }
        }
        foreach (var (fields, value) in taken)
        {
            foreach (var field in fields)
            {
                // A value the field has of its own was written later.
                if (!Holds(set, values, field))
                {
                    values[field] = value?.DeepClone();
                }
            }
        }
        return moves.Count > 0;
    }

    private bool RekeySet(IFieldSet set, JsonObject values, Which which)
    {
        var changed = Move(set, values, Moves(set, values, which));
        foreach (var field in set.Fields)
        {
            foreach (var key in field.ReadKeys)
            {
                if (values[key] is { } value)
                {
                    changed |= RekeyIn(field, value, which);
                }
            }
        }
        return changed;
    }

    private bool RekeyIn(FieldSchema field, JsonNode value, Which which)
    {
        var changed = false;
        switch (field.Kind)
        {
            case FieldKind.Object when value is JsonObject obj && field.Object is { } schema:
                changed |= RekeySet(schema, obj, which);
                break;
            case FieldKind.Objects when value is JsonArray items && field.Object is { } schema:
                foreach (var item in items.OfType<JsonObject>())
                {
                    if (item["fields"] is JsonObject fields)
                    {
                        changed |= RekeySet(schema, fields, which);
                    }
                }
                break;
            case FieldKind.Component when value is JsonObject component:
                changed |= RekeyComponent(field, component, which);
                break;
            case FieldKind.Components when value is JsonArray list:
                foreach (var component in list.OfType<JsonObject>())
                {
                    changed |= RekeyComponent(field, component, which);
                }
                break;
            case FieldKind.RichText when value is JsonObject doc:
                foreach (var (attrs, _, _) in Content.ValueWalker.RichTextComponents(doc, "").ToList())
                {
                    changed |= RekeyComponent(field, attrs, which);
                }
                break;
        }
        return changed;
    }

    private bool RekeyComponent(FieldSchema field, JsonObject component, Which which)
    {
        var typeKey = component.ContainsKey("componentType") ? "componentType" : "type";
        if (component[typeKey] is not JsonValue named || named.GetValueKind() != JsonValueKind.String)
        {
            return false;
        }
        var (key, changed) = (named.GetValue<string>(), false);
        if (Data.TypesTaken?.GetValueOrDefault(key) is { } readings && which(readings, null, component) is { Fields: [var current, ..] })
        {
            component[typeKey] = key = current;
            changed = true;
        }
        return component["fields"] is JsonObject fields && field.Schema?.FindTypeOrAlias(key) is { IsComponent: true } type
            ? RekeySet(type, fields, which) || changed
            : changed;
    }

    /// <summary>
    /// A stored draft with what it holds, and what it says of each field (that it changed, its base, revision and conflict marker), under the
    /// keys the fields have now. <paramref name="revision"/> is the last one applied before the draft is read; null when it isn't known
    /// (<see cref="Undated"/>).
    /// </summary>
    internal Storage.DraftRow Rekey(ContentTypeSchema type, Storage.DraftRow draft, int? revision)
    {
        // An invariant draft can hold a field localized since. Undated, only what the part has of its own says anything.
        IFieldSet part = revision is null ? type.Part(draft.Locale == Storage.PartRow.Invariant) : type;
        Which which = revision is { } number ? (readings, _, _) => readings.FirstOrDefault(r => number < r.Until) : Undated;
        if (TakenIn(part) is not { } taken)
        {
            return draft with { Data = RekeyCopy(part, draft.Data, which) };
        }
        // Its values may have moved in an earlier plan that left what it says of them under the earlier key.
        var named = draft.ChangedFields.Concat(draft.Bases.Select(b => b.Key)).Concat(draft.FieldRevisions?.Select(r => r.Key) ?? [])
            .Concat(draft.Conflicts.OfType<JsonObject>().Select(c => (string?)c["field"]).OfType<string>()).ToHashSet(StringComparer.Ordinal);
        var moves = Moves(part, draft.Data, which);
        foreach (var (key, readings) in taken.Where(t => named.Contains(t.Key) && !draft.Data.ContainsKey(t.Key)))
        {
            var reading = revision is not null ? which(readings, part, draft.Data) : readings.FirstOrDefault(r => r.Fields.Count > 0 && r.Fields.All(f => part.FindField(f) is not null));
            if (reading is not null)
            {
                moves.Add((key, reading));
            }
        }
        draft = draft with { Data = RekeyCopy(part, draft.Data, which) };
        if (moves.Count == 0)
        {
            return draft;
        }
        IEnumerable<string> Now(string key) => moves.FirstOrDefault(m => m.Key == key).Reading is { } reading ? (reading.Own ? [key] : Array.Empty<string>()).Concat(reading.Fields) : [key];
        JsonObject Renamed(JsonObject values)
        {
            var result = (JsonObject)values.DeepClone();
            Move(part, result, [.. moves.Where(m => result.ContainsKey(m.Key))]);
            return result;
        }
        var conflicts = new JsonArray();
        foreach (var marker in draft.Conflicts)
        {
            foreach (var field in marker is JsonObject && (string?)marker["field"] is { } its ? Now(its) : [""])
            {
                var copy = marker?.DeepClone();
                if (field.Length > 0)
                {
                    copy!["field"] = field;
                }
                conflicts.Add(copy);
            }
        }
        return draft with
        {
            ChangedFields = [.. draft.ChangedFields.SelectMany(Now).Distinct(StringComparer.Ordinal)],
            Bases = Renamed(draft.Bases),
            Conflicts = conflicts,
            FieldRevisions = draft.FieldRevisions is { } revisions ? Renamed(revisions) : null,
        };
    }

    /// <summary>Whether what a version stored under a key of a set was a field's that is gone: it is no other field's, though one may have the key now.</summary>
    internal bool IsDropped(IFieldSet set, string key, string schemaHash)
    {
        var revision = RevisionOf(schemaHash);
        return TakenIn(set)?.GetValueOrDefault(key)?.FirstOrDefault(r => revision < r.Until) is { Own: false, Fields.Count: 0 };
    }

    /// <summary>The keys under which older versions hold a field's values though they are another field's now.</summary>
    internal IReadOnlyList<string> MovedKeys(IFieldSet set, string field) =>
        [.. (TakenIn(set) ?? []).Where(t => t.Key != field && t.Value.Any(r => r.Fields.Contains(field))).Select(t => t.Key)];

    /// <summary>The keys under which older versions hold components of a type though they name another type now.</summary>
    internal IEnumerable<string> MovedTypeKeys(string type) => (Data.TypesTaken ?? []).Where(t => t.Value.Any(r => r.Fields.Contains(type))).Select(t => t.Key);

    /// <summary>
    /// Where a model has a field (or a component type) under a key that has gone to another one since it was applied, as "'type.field'": what this
    /// history's model stores under it isn't what the older model reads. Not one that was pruned and has come back, which is the older model's again.
    /// </summary>
    internal IReadOnlyList<string> ReusedSince(ContentSchema older)
    {
        var revision = RevisionOf(older.Hash);
        bool Another(List<KeyReading>? readings) => readings?.FirstOrDefault(r => revision < r.Until) is { Own: false, Fields.Count: > 0 };
        return
        [
            .. older.Types.Where(t => Another(Data.TypesTaken?.GetValueOrDefault(t.Key))).Select(t => $"'{t.Key}'"),
            .. older.Types.SelectMany(t => t.Fields.Where(f => Another(_taken.GetValueOrDefault(t.Key)?.GetValueOrDefault(f.Key))).Select(f => $"'{t.Key}.{f.Key}'")),
            .. older.Objects.SelectMany(o => o.Fields.Where(f => Another(_objectTaken.GetValueOrDefault(o.Name)?.GetValueOrDefault(f.Key))).Select(f => $"'{o.Name}.{f.Key}'")),
        ];
    }

    /// <summary>
    /// What values stored under a key of a plain object type are read as (the type with this history attached), by the revision they were
    /// written under: the fields they are of (none: dropped) until each revision, the last one for good. Two types read a key alike
    /// when these are equal.
    /// </summary>
    internal IReadOnlyList<(int Until, IReadOnlyList<string> Fields)> ReadingsOf(ObjectSchema type, string key)
    {
        var own = (type.FindField(key) ?? type.Fields.FirstOrDefault(f => f.ReadKeys.Contains(key)))?.Key;
        var result = new List<(int Until, IReadOnlyList<string> Fields)>();
        foreach (var reading in _objectTaken.GetValueOrDefault(type.Name)?.GetValueOrDefault(key) ?? [])
        {
            Add(reading.Until, reading.Own && own is not null ? [.. reading.Fields, own] : reading.Fields);
        }
        Add(int.MaxValue, own is null ? [] : [own]);
        return result;

        void Add(int until, IReadOnlyList<string> fields)
        {
            if (result.Count > 0 && result[^1].Until >= until)
            {
                return;
            }
            fields = [.. fields.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
            if (result.Count > 0 && result[^1].Fields.SequenceEqual(fields))
            {
                result.RemoveAt(result.Count - 1);
            }
            result.Add((until, fields));
        }
    }

    /// <summary>The readings of keys that changed hands, with those only <see cref="SchemaHistoryData.ValidFrom"/> records: what is older is dropped.</summary>
    private static Dictionary<string, Dictionary<string, List<KeyReading>>> Settled(Dictionary<string, Dictionary<string, List<KeyReading>>>? taken,
        Dictionary<string, Dictionary<string, int>>? validFrom)
    {
        var result = Copy(taken);
        foreach (var (set, keys) in validFrom ?? [])
        {
            foreach (var (key, from) in keys)
            {
                Get(result, set).TryAdd(key, [new KeyReading(from, [])]);
            }
        }
        foreach (var key in result.Where(p => p.Value.Count == 0).Select(p => p.Key).ToList())
        {
            result.Remove(key);
        }
        return result;
    }

    /// <summary>
    /// The history after a revision applies <paramref name="code"/> over <paramref name="applied"/>: the renames both
    /// manifests declare, the renames and prunes between them, and keys added again.
    /// </summary>
    public static SchemaHistoryData Fold(SchemaHistoryData previous, ContentSchema? applied, ContentSchema code, int revision)
    {
        var types = new Dictionary<string, string>(previous.Types ?? [], StringComparer.Ordinal);
        var fields = Copy(previous.Fields);
        var objectFields = Copy(previous.ObjectFields);
        var enums = Copy(previous.Enums);
        var pruned = Copy(previous.Pruned);
        var objectPruned = Copy(previous.ObjectPruned);
        var validFrom = Copy(previous.ValidFrom);
        var objectValidFrom = Copy(previous.ObjectValidFrom);
        var taken = Settled(previous.Taken, previous.ValidFrom);
        var objectTaken = Settled(previous.ObjectTaken, previous.ObjectValidFrom);
        var typesTaken = (previous.TypesTaken ?? []).ToDictionary(p => p.Key, p => new List<KeyReading>(p.Value), StringComparer.Ordinal);

        // Renames the applied manifest declares are history the earlier revisions recorded.
        if (applied is not null)
        {
            Declared(applied, types, fields, objectFields, enums, pruned, objectPruned);
        }

        if (applied is not null)
        {
            // Types: a type renamed between the manifests moves its history to the new key.
            var matched = new HashSet<string>(StringComparer.Ordinal);
            foreach (var type in code.Types)
            {
                var previousType = applied.FindType(type.Key);
                if (previousType is null && code.EarlierType(type, applied) is { } renamed)
                {
                    previousType = renamed;
                    TakeKey(types, null, typesTaken, type.Key, renamed.Key, revision);
                    Retarget(typesTaken, renamed.Key, type.Key);
                    Rename(types, renamed.Key, type.Key);
                    Move(fields, renamed.Key, type.Key);
                    Move(pruned, renamed.Key, type.Key);
                    Move(validFrom, renamed.Key, type.Key);
                    Move(taken, renamed.Key, type.Key);
                }
                if (previousType is null)
                {
                    // An added type under a key that was another's: components stored under it are that one's.
                    TakeKey(types, null, typesTaken, type.Key, null, revision);
                    continue;
                }
                matched.Add(previousType.Key);
                FoldFields(previousType, type, Get(fields, type.Key), Get(pruned, type.Key), Get(validFrom, type.Key), Get(taken, type.Key), revision);
            }
            foreach (var type in applied.Types.Where(t => !matched.Contains(t.Key) && code.FindType(t.Key) is null))
            {
                // A pruned type takes its history with it.
                fields.Remove(type.Key);
                pruned.Remove(type.Key);
                validFrom.Remove(type.Key);
                taken.Remove(type.Key);
                Retarget(typesTaken, type.Key, null);
                foreach (var earlier in types.Where(p => p.Value == type.Key).Select(p => p.Key).ToList())
                {
                    types.Remove(earlier);
                }
            }
            // Plain objects: a class starts from the history of the earlier ones whose values it holds, whatever they were called.
            // That of a name no longer in the code stays, for a host on the older model that goes on reading.
            var (objectFieldsBefore, objectPrunedBefore, objectValidFromBefore, objectTakenBefore) = (Copy(objectFields), Copy(objectPruned), Copy(objectValidFrom), Copy(objectTaken));
            foreach (var (obj, earlier) in code.EarlierObjects(applied))
            {
                var folded = earlier.Select(previousObject =>
                {
                    var (renames, gone, from) = (Of(objectFieldsBefore), Of(objectPrunedBefore), Of(objectValidFromBefore));
                    var readings = objectTakenBefore.TryGetValue(previousObject.Name, out var before) ? before.ToDictionary(p => p.Key, p => new List<KeyReading>(p.Value), StringComparer.Ordinal)
                        : new Dictionary<string, List<KeyReading>>(StringComparer.Ordinal);
                    FoldFields(previousObject, obj, renames, gone, from, readings, revision);
                    var holds = obj.Fields.Where(f => obj.EarlierField(f, previousObject) is not null).Select(f => f.Key).ToHashSet(StringComparer.Ordinal);
                    return (Renames: renames, Pruned: gone, ValidFrom: from, Taken: readings, Holds: holds, Knows: previousObject.StoredKeys.ToHashSet(StringComparer.Ordinal));

                    Dictionary<string, T> Of<T>(Dictionary<string, Dictionary<string, T>> map) => new(map.GetValueOrDefault(previousObject.Name) ?? [], StringComparer.Ordinal);
                }).ToList();
                // Classes that become one. A plan is refused where a stored value would read otherwise than in its own class
                // (SchemaPlanner.PlanMergedObjects), so what is chosen for a key they read differently only has to fit the classes that have
                // it stored: one that reads as two fields reads as neither, one that is a field's earlier key in any isn't pruned, and one
                // counts from a revision where that holds in every class that already had the field.
                objectFields[obj.Name] = folded.SelectMany(f => f.Renames).GroupBy(p => p.Key, p => p.Value, StringComparer.Ordinal)
                    .Where(g => g.Distinct(StringComparer.Ordinal).Count() == 1).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
                objectPruned[obj.Name] = folded.SelectMany(f => f.Pruned.Concat(f.Renames.Keys.Where(k => !objectFields[obj.Name].ContainsKey(k) && !obj.Fields.Any(o => o.RenamedFrom.Contains(k))).Select(k => KeyValuePair.Create(k, revision))))
                    .Where(p => !objectFields[obj.Name].ContainsKey(p.Key)).GroupBy(p => p.Key, p => p.Value, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Max(), StringComparer.Ordinal);
                objectValidFrom[obj.Name] = folded.SelectMany(f => f.ValidFrom).GroupBy(p => p.Key, p => p.Value, StringComparer.Ordinal)
                    .Where(g => folded.All(f => !f.Holds.Contains(g.Key) || f.ValidFrom.ContainsKey(g.Key))).ToDictionary(g => g.Key, g => g.Min(), StringComparer.Ordinal);
                // What a key read as before it changed hands, where every class that stored it says the same.
                objectTaken[obj.Name] = folded.SelectMany(f => f.Taken.Keys).Distinct(StringComparer.Ordinal).Select(key =>
                {
                    var known = folded.Where(f => f.Knows.Contains(key) || f.Taken.ContainsKey(key)).Select(f => f.Taken.GetValueOrDefault(key) ?? []).ToList();
                    return KeyValuePair.Create(key, known.All(k => Alike(k, known[0])) ? known[0]
                        : objectValidFrom[obj.Name].TryGetValue(key, out var from) ? [new KeyReading(from, [])] : []);
                }).Where(p => p.Value.Count > 0).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
            }
        }

        Declared(code, types, fields, objectFields, enums, pruned, objectPruned);
        // A key the code uses again is no longer an earlier key of another type.
        foreach (var type in code.Types)
        {
            types.Remove(type.Key);
        }

        return new SchemaHistoryData
        {
            Types = types.Count == 0 ? null : types,
            Fields = Trim(fields),
            ObjectFields = Trim(objectFields),
            Enums = Trim(enums),
            Pruned = Trim(pruned),
            ObjectPruned = Trim(objectPruned),
            ValidFrom = Trim(validFrom),
            ObjectValidFrom = Trim(objectValidFrom),
            // Never null: that is a history an older version of Aronia wrote.
            Taken = Trim(taken) ?? [],
            ObjectTaken = Trim(objectTaken),
            TypesTaken = typesTaken.Count == 0 ? null : typesTaken,
        };
    }

    private static bool Alike(List<KeyReading> a, List<KeyReading> b) =>
        a.Count == b.Count && a.Zip(b).All(p => p.First.Until == p.Second.Until && p.First.Own == p.Second.Own && p.First.Fields.SequenceEqual(p.Second.Fields));

    /// <summary>
    /// A key goes to a field (or type) that is new to it from this revision on: what older versions hold under it is that of the one it was an
    /// earlier key of, or dropped after a prune. Nothing when it only goes back to that one (<paramref name="renamed"/>, renamed to it).
    /// </summary>
    /// <returns>Whether the key was another's.</returns>
    private static bool TakeKey(Dictionary<string, string> renames, Dictionary<string, int>? pruned, Dictionary<string, List<KeyReading>> taken, string key, string? renamed, int revision)
    {
        // A pruned key was the pruned field's to the last, also where another field's attribute still names it.
        var gone = pruned?.Remove(key) == true;
        var owner = gone ? null : renames.GetValueOrDefault(key);
        if (!gone && (owner is null || owner == renamed))
        {
            return false;
        }
        if (!taken.TryGetValue(key, out var readings))
        {
            taken[key] = readings = [];
        }
        for (var i = 0; i < readings.Count; i++)
        {
            // What the key read as otherwise is what it stops reading as.
            if (readings[i].Own)
            {
                readings[i] = readings[i] with { Own = false, Fields = owner is null ? readings[i].Fields : [.. readings[i].Fields.Append(owner).Distinct(StringComparer.Ordinal)] };
            }
        }
        readings.Add(new KeyReading(revision, owner is null ? [] : [owner]));
        renames.Remove(key);
        return true;
    }

    /// <summary>What reads as <paramref name="from"/> reads as <paramref name="to"/>, the key it has now; null: it is gone.</summary>
    private static void Retarget(Dictionary<string, List<KeyReading>> taken, string from, string? to)
    {
        foreach (var readings in taken.Values)
        {
            for (var i = 0; i < readings.Count; i++)
            {
                if (readings[i].Fields.Contains(from))
                {
                    readings[i] = readings[i] with { Fields = [.. readings[i].Fields.Select(f => f == from ? to : f).OfType<string>().Distinct(StringComparer.Ordinal)] };
                }
            }
        }
    }

    /// <summary>
    /// The field of the previous model an added field names with <c>[RenamedFrom]</c> though the model still has one under that key, with the same kind of values:
    /// renamed and its key used again in one deploy, or a new field that starts as a copy of the other. Nothing stored tells them apart, so both keep the values.
    /// </summary>
    internal static FieldSchema? CopiedFrom(IFieldSet previous, IFieldSet current, FieldSchema added) =>
        added.RenamedFrom.Where(k => current.FindField(k) is not null).Select(previous.FindField).FirstOrDefault(f => f is not null && f.HoldsLike(added) && (added.Localized || !f.Localized));

    private static void FoldFields(IFieldSet previous, IFieldSet current, Dictionary<string, string> renames, Dictionary<string, int> pruned,
        Dictionary<string, int> validFrom, Dictionary<string, List<KeyReading>> taken, int revision)
    {
        var matched = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in current.Fields)
        {
            var old = previous.FindField(field.Key);
            if (old is null && current.EarlierField(field, previous) is { } renamed)
            {
                matched.Add(renamed.Key);
                TakeKey(renames, pruned, taken, field.Key, renamed.Key, revision);
                // Not from this revision, as an added field: the renamed one's values are older.
                validFrom.Remove(field.Key);
                Retarget(taken, renamed.Key, field.Key);
                Rename(renames, renamed.Key, field.Key);
                continue;
            }
            if (old is not null)
            {
                matched.Add(old.Key);
                continue;
            }
            // An added field whose key was pruned, or was an earlier key: values stored under it before now aren't its own.
            if (TakeKey(renames, pruned, taken, field.Key, null, revision))
            {
                validFrom[field.Key] = revision;
                // Nor are those under a pruned key it says it was renamed from.
                foreach (var earlier in field.RenamedFrom.Where(k => current.FindField(k) is null && pruned.ContainsKey(k)).ToList())
                {
                    TakeKey(renames, pruned, taken, earlier, null, revision);
                }
            }
            if (CopiedFrom(previous, current, field) is { } source)
            {
                // Wherever versions hold the other's values: under its key, those it was renamed from, and those that have gone to another field since.
                foreach (var readings in taken.Values)
                {
                    for (var i = 0; i < readings.Count; i++)
                    {
                        if (readings[i].Fields.Contains(source.Key))
                        {
                            readings[i] = readings[i] with { Fields = [.. readings[i].Fields, field.Key] };
                        }
                    }
                }
                foreach (var key in renames.Where(p => p.Value == source.Key).Select(p => p.Key).Prepend(source.Key).ToList())
                {
                    var before = (taken.GetValueOrDefault(key) ?? []).Select(r => r.Own ? r with { Fields = [.. r.Fields, field.Key] } : r);
                    taken[key] = [.. before, new KeyReading(revision, [field.Key], Own: true)];
                }
            }
        }
        foreach (var field in previous.Fields.Where(f => !matched.Contains(f.Key) && current.FindField(f.Key) is null))
        {
            pruned[field.Key] = revision;
            Retarget(taken, field.Key, null);
            // The field's earlier keys go with it: they no longer read as anything, so a field added later under the
            // pruned key can't pick up values stored under them.
            foreach (var earlier in renames.Where(p => p.Value == field.Key).Select(p => p.Key).ToList())
            {
                renames.Remove(earlier);
                if (current.FindField(earlier) is null)
                {
                    pruned[earlier] = revision;
                }
            }
        }
    }

    /// <summary>The renames a manifest declares with <c>[RenamedFrom]</c>; never of a key pruned since, whose values were another field's.</summary>
    private static void Declared(ContentSchema schema, Dictionary<string, string> types, Dictionary<string, Dictionary<string, string>> fields,
        Dictionary<string, Dictionary<string, string>> objectFields, Dictionary<string, Dictionary<string, string>> enums,
        Dictionary<string, Dictionary<string, int>> pruned, Dictionary<string, Dictionary<string, int>> objectPruned)
    {
        foreach (var type in schema.Types)
        {
            foreach (var earlier in type.RenamedFrom.Where(k => schema.FindType(k) is null && !(types.TryGetValue(k, out var owner) && owner != type.Key && schema.FindType(owner) is not null)))
            {
                Rename(types, earlier, type.Key);
            }
            foreach (var field in type.Fields)
            {
                foreach (var earlier in field.RenamedFrom.Where(k => type.FindField(k) is null && !Another(type, Get(fields, type.Key), k, field) && !Get(pruned, type.Key).ContainsKey(k)))
                {
                    Rename(Get(fields, type.Key), earlier, field.Key);
                }
            }
        }
        foreach (var obj in schema.Objects)
        {
            foreach (var field in obj.Fields)
            {
                foreach (var earlier in field.RenamedFrom.Where(k => obj.FindField(k) is null && !Another(obj, Get(objectFields, obj.Name), k, field) && !Get(objectPruned, obj.Name).ContainsKey(k)))
                {
                    Rename(Get(objectFields, obj.Name), earlier, field.Key);
                }
            }
        }
        foreach (var declared in schema.Manifest.Enums ?? [])
        {
            var members = Get(enums, declared.Name);
            foreach (var value in declared.Values)
            {
                members.Remove(value);
            }
            foreach (var (current, earlier) in declared.RenamedFrom ?? new Dictionary<string, IReadOnlyList<string>>())
            {
                foreach (var old in earlier.Where(o => !declared.Values.Contains(o)))
                {
                    Rename(members, old, current);
                }
            }
        }
    }

    /// <summary>Whether the history has the key as an earlier one of another field of the set: what is stored under it is that one's, whatever the attribute says.</summary>
    private static bool Another(IFieldSet set, Dictionary<string, string> renames, string key, FieldSchema field) =>
        renames.TryGetValue(key, out var owner) && owner != field.Key && set.FindField(owner) is not null;

    /// <summary>Records <paramref name="from"/> as an earlier key of <paramref name="to"/>, and re-points keys that read as <paramref name="from"/>.</summary>
    private static void Rename(Dictionary<string, string> renames, string from, string to)
    {
        foreach (var key in renames.Where(p => p.Value == from).Select(p => p.Key).ToList())
        {
            renames[key] = to;
        }
        renames[from] = to;
        renames.Remove(to);
    }

    private static void Move<T>(Dictionary<string, Dictionary<string, T>> map, string from, string to)
    {
        if (map.Remove(from, out var moved))
        {
            var target = Get(map, to);
            foreach (var (key, value) in moved)
            {
                target[key] = value;
            }
        }
    }

    private static Dictionary<string, T> Get<T>(Dictionary<string, Dictionary<string, T>> map, string key)
    {
        if (!map.TryGetValue(key, out var inner))
        {
            map[key] = inner = new Dictionary<string, T>(StringComparer.Ordinal);
        }
        return inner;
    }

    private static Dictionary<string, Dictionary<string, List<KeyReading>>> Copy(Dictionary<string, Dictionary<string, List<KeyReading>>>? map) =>
        (map ?? []).ToDictionary(p => p.Key, p => p.Value.ToDictionary(k => k.Key, k => new List<KeyReading>(k.Value), StringComparer.Ordinal), StringComparer.Ordinal);

    private static Dictionary<string, Dictionary<string, T>> Copy<T>(Dictionary<string, Dictionary<string, T>>? map) =>
        (map ?? []).ToDictionary(p => p.Key, p => new Dictionary<string, T>(p.Value, StringComparer.Ordinal), StringComparer.Ordinal);

    private static Dictionary<string, Dictionary<string, T>>? Trim<T>(Dictionary<string, Dictionary<string, T>> map)
    {
        foreach (var key in map.Where(p => p.Value.Count == 0).Select(p => p.Key).ToList())
        {
            map.Remove(key);
        }
        return map.Count == 0 ? null : map;
    }
}
