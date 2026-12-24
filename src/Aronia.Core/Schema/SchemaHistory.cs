using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Aronia.Json;

namespace Aronia.Schema;

/// <summary>
/// The key history of the applied manifests, as stored with each schema revision (<c>schema_revisions.history</c>):
/// every earlier key of a type, a field (of a type or a plain object) and an enum member, the field keys pruned, and
/// what values stored under a key before it was used again are. It is cumulative, so removing a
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
    /// Per type: field keys that have belonged to more than one field, with what values stored under them before each change read as (#345),
    /// oldest first.
    /// </summary>
    public Dictionary<string, Dictionary<string, List<KeyReading>>>? Taken { get; init; }

    /// <summary>Per plain object type: field keys that have belonged to more than one field, as <see cref="Taken"/>.</summary>
    public Dictionary<string, Dictionary<string, List<KeyReading>>>? ObjectTaken { get; init; }

    /// <summary>Component type keys that have belonged to more than one type, or to one that was removed, with the type stored components naming them before each change are of, oldest first.</summary>
    public Dictionary<string, List<KeyReading>>? TypesTaken { get; init; }

    /// <summary>Component types the model no longer has, by the last key, as they were then (#419): components of them can still be stored, so the rest of the history keeps what it says of them.</summary>
    public Dictionary<string, ManifestType>? Removed { get; init; }

    /// <summary>
    /// Per type and field: enum member keys that mean another member now than they did, with the member that values stored under them before each change are, oldest first (#352).
    /// By the field, not the enum: a field can move from one enum to another, and what it held then is of the enum it had. A last reading of no member says that the key isn't one the
    /// field's enum renamed while the field was of it (#402): <see cref="Enums"/> doesn't count for it there.
    /// </summary>
    public Dictionary<string, Dictionary<string, Dictionary<string, List<KeyReading>>>>? MembersTaken { get; init; }

    /// <summary>Per plain object type and field: enum member keys, as <see cref="MembersTaken"/>.</summary>
    public Dictionary<string, Dictionary<string, Dictionary<string, List<KeyReading>>>>? ObjectMembersTaken { get; init; }
}

/// <summary>What a stored key means in versions written before revision <paramref name="Until"/>, when the key changed hands.</summary>
/// <param name="Fields">The current keys of the fields (or the component type, or the enum member) values under it are of; none when they are dropped.</param>
/// <param name="Another">
/// Whether a removed field or type's key was renamed into by another field or type (rather than the removed one added back):
/// an older host gives the removed one nothing rather than another's value.
/// </param>
public sealed record KeyReading(int Until, IReadOnlyList<string> Fields, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Another = false)
{
    /// <summary>The same reading with the fields renamed, or left out where <paramref name="now"/> gives null.</summary>
    internal KeyReading With(Func<string, string?> now) => this with { Fields = [.. Fields.Select(now).OfType<string>().Distinct(StringComparer.Ordinal)] };
}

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
        _taken = data.Taken ?? [];
        _objectTaken = data.ObjectTaken ?? [];
    }

    public static SchemaHistory Empty { get; } = new(new SchemaHistoryData(), new Dictionary<string, int>());

    public SchemaHistoryData Data { get; }

    public bool IsEmpty =>
        (Data.Types?.Count ?? 0) == 0 && (Data.Fields?.Count ?? 0) == 0 && (Data.ObjectFields?.Count ?? 0) == 0 && (Data.Enums?.Count ?? 0) == 0 &&
        (Data.Pruned?.Count ?? 0) == 0 && (Data.ObjectPruned?.Count ?? 0) == 0 && !AnyTaken;

    /// <summary>The revision a manifest hash was applied as; 0 when it isn't in the history (treated as older than every revision).</summary>
    public int RevisionOf(string hash) => _revisions.GetValueOrDefault(hash);

    public string Serialize() => JsonSerializer.Serialize(Data, AroniaJson.Context.SchemaHistoryData);

    public static SchemaHistoryData Parse(string? json) =>
        string.IsNullOrEmpty(json) ? new SchemaHistoryData() : JsonSerializer.Deserialize(json, AroniaJson.Context.SchemaHistoryData) ?? new SchemaHistoryData();

    /// <summary>
    /// A version's stored values under the keys their fields have now, where a key changed hands since it was written: a value under a key that was
    /// a renamed field's then and is another's now is the renamed field's, and one of a field that was pruned before its key was added again is
    /// dropped. At the top level, inside plain objects and components (whose types have key histories of their own, and whose type keys can
    /// change hands too), in lists and rich text; and enum members whose key went to another member (#352). <paramref name="schemaHash"/> is the manifest the version was written under. Every other
    /// earlier key is left as it is: the fields read those themselves (<see cref="FieldSchema.ReadKeys"/>). Once per stored version.
    /// </summary>
    public JsonObject Rekey(ContentTypeSchema type, JsonObject data, string schemaHash) => Rekey(type, data, RevisionOf(schemaHash));

    /// <summary>The same for values known to be written under a revision: a draft's, which are never older than the plan before the one being applied.</summary>
    internal JsonObject Rekey(ContentTypeSchema type, JsonObject data, int revision)
    {
        if (!AnyTaken)
        {
            return data;
        }
        var result = (JsonObject)data.DeepClone();
        return RekeySet(type, result, revision) ? result : data;
    }

    /// <summary>What a key that changed hands was when a value was written, if it was another's then.</summary>
    private static KeyReading? At(IReadOnlyList<KeyReading> readings, int revision) => readings.FirstOrDefault(r => revision < r.Until);

    private bool AnyTaken => _taken.Count > 0 || _objectTaken.Count > 0 || (Data.TypesTaken?.Count ?? 0) > 0 || AnyMembersTaken;

    private bool AnyMembersTaken => (Data.MembersTaken?.Count ?? 0) > 0 || (Data.ObjectMembersTaken?.Count ?? 0) > 0;

    private Dictionary<string, List<KeyReading>>? TakenIn(IFieldSet set) => set switch
    {
        ContentTypeSchema type => _taken.GetValueOrDefault(type.Key),
        PartSchema part => _taken.GetValueOrDefault(part.Type.Key),
        ObjectSchema obj => _objectTaken.GetValueOrDefault(obj.Name),
        _ => null,
    };

    /// <summary>Whether the values already have one of the field with this key, under it or a key it is read from.</summary>
    private static bool Holds(IFieldSet set, JsonObject values, string field) => values.ContainsKey(field) || set.FindField(field)?.StoredKey(values) is not null;

    /// <summary>Where each key of a set's values goes that isn't its own field's: the fields whose values they are.</summary>
    private List<(string Key, KeyReading Reading)> Moves(IFieldSet set, JsonObject values, int revision) =>
        [.. from taken in TakenIn(set) ?? []
            where values.ContainsKey(taken.Key)
            let reading = At(taken.Value, revision)
            where reading is not null
            select (taken.Key, reading)];

    private static bool Move(IFieldSet set, JsonObject values, List<(string Key, KeyReading Reading)> moves)
    {
        // Out first: a key can be both what a value leaves and where another one goes.
        var taken = moves.Select(m => (m.Reading.Fields, Value: values[m.Key])).ToList();
        foreach (var (key, _) in moves)
        {
            values.Remove(key);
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

    private bool RekeySet(IFieldSet set, JsonObject values, int revision)
    {
        var changed = Move(set, values, Moves(set, values, revision));
        foreach (var field in set.Fields)
        {
            foreach (var key in field.ReadKeys)
            {
                if (values[key] is { } value)
                {
                    if (Member(set, field, field, value, revision) is { } member)
                    {
                        values[key] = member;
                        changed = true;
                        continue;
                    }
                    changed |= RekeyIn(set, field, value, revision);
                }
            }
        }
        return changed;
    }

    /// <summary>The member keys that mean another member now than they did in a field (or a list's items), if any.</summary>
    internal IReadOnlyDictionary<string, List<KeyReading>>? MembersTakenIn(IFieldSet set, string field) => (set switch
    {
        ContentTypeSchema type => Data.MembersTaken?.GetValueOrDefault(type.Key),
        PartSchema part => Data.MembersTaken?.GetValueOrDefault(part.Type.Key),
        ObjectSchema obj => Data.ObjectMembersTaken?.GetValueOrDefault(obj.Name),
        _ => null,
    })?.GetValueOrDefault(field);

    /// <summary>
    /// The keys a stored value of an enum field may have that reads as a former member: its own, and those that were an earlier key of it and another member's since. After
    /// a rename versions keep the key they were written with, so the member itself can be in no version, only in the documents.
    /// </summary>
    internal IReadOnlyList<string> KeysReadAs(IFieldSet set, string field, string member) =>
        [member, .. (MembersTakenIn(set, field) ?? new Dictionary<string, List<KeyReading>>()).Where(t => t.Key != member && t.Value.Any(r => r.Fields.Contains(member))).Select(t => t.Key)];

    /// <summary>
    /// The earlier member keys an enum field reads, by the member they read as: those its enum had while the field was of it. One the enum renamed before the field moved to it
    /// is of no member there (#402), though the field may have held the same key as a member of the enum it had.
    /// </summary>
    internal IReadOnlyDictionary<string, string> EarlierMembers(IFieldSet set, FieldSchema field)
    {
        var taken = MembersTakenIn(set, field.Key);
        return (Data.Enums?.GetValueOrDefault((field.Item ?? field).Manifest.Enum!) ?? []).Where(m => !IsForeign(taken?.GetValueOrDefault(m.Key))).ToDictionary(StringComparer.Ordinal);
    }

    /// <summary>Whether a member key's readings end with that of no member: the enum the field has now renamed it before the field was of it.</summary>
    internal static bool IsForeign(List<KeyReading>? readings) => readings is [.., { Fields.Count: 0 }];

    /// <summary>The member a stored enum value of a field (<paramref name="its"/>: the field, or its list's items) is, when its key went to another one since; else null.</summary>
    private string? Member(IFieldSet set, FieldSchema field, FieldSchema its, JsonNode? value, int revision) =>
        its.Kind == FieldKind.Enum && value is JsonValue stored && stored.TryGetValue<string>(out var key) &&
        MembersTakenIn(set, field.Key)?.GetValueOrDefault(key) is { } readings && At(readings, revision) is { Fields: [var member, ..] } ? member : null;

    private bool RekeyIn(IFieldSet holder, FieldSchema field, JsonNode value, int revision)
    {
        var changed = false;
        if (field.Item is { Kind: FieldKind.Enum } item && value is JsonArray list)
        {
            for (var i = 0; i < list.Count; i++)
            {
                if (Member(holder, field, item, list[i], revision) is { } member)
                {
                    list[i] = member;
                    changed = true;
                }
            }
        }
        foreach (var (set, values, component) in Sets(field, value))
        {
            if (component is null)
            {
                changed |= RekeySet(set!, values!, revision);
                continue;
            }
            var (typeKey, key) = TypeKeyOf(component) ?? default;
            var type = set;
            if (key is not null && Data.TypesTaken?.GetValueOrDefault(key) is { } readings && At(readings, revision) is { Fields: [var current, ..] })
            {
                component[typeKey] = current;
                type = field.Schema?.FindTypeOrAlias(current);
                changed = true;
            }
            if (values is not null && type is ContentTypeSchema { IsComponent: true })
            {
                changed |= RekeySet(type, values, revision);
            }
        }
        return changed;
    }

    /// <summary>
    /// The field sets directly in a field's value: plain objects, and components with the type their key names, in lists and
    /// rich text too. Without a set or values for a component of no type this model has, or with no fields.
    /// </summary>
    private static IEnumerable<(IFieldSet? Set, JsonObject? Values, JsonObject? Component)> Sets(FieldSchema field, JsonNode value)
    {
        switch (field.Kind)
        {
            case FieldKind.Object when value is JsonObject obj && field.Object is { } schema:
                return [(schema, obj, null)];
            case FieldKind.Objects when value is JsonArray items && field.Object is { } schema:
                return [.. items.OfType<JsonObject>().Where(i => i["fields"] is JsonObject).Select(i => ((IFieldSet?)schema, (JsonObject?)i["fields"], (JsonObject?)null))];
            case FieldKind.Component when value is JsonObject component:
                return [Of(component)];
            case FieldKind.Components when value is JsonArray list:
                return [.. list.OfType<JsonObject>().Select(Of)];
            case FieldKind.RichText when value is JsonObject doc:
                return [.. Content.ValueWalker.RichTextComponents(doc, "").Select(c => Of(c.Attrs))];
            default:
                return [];
        }

        (IFieldSet?, JsonObject?, JsonObject?) Of(JsonObject component) =>
            (TypeKeyOf(component) is { } named && field.Schema?.FindTypeOrAlias(named.Type) is { IsComponent: true } type ? type : null, component["fields"] as JsonObject, component);
    }

    private static (string Key, string Type)? TypeKeyOf(JsonObject component)
    {
        var key = component.ContainsKey("componentType") ? "componentType" : "type";
        return component[key] is JsonValue named && named.GetValueKind() == JsonValueKind.String ? (key, named.GetValue<string>()) : null;
    }

    /// <summary>
    /// A stored draft with what it holds, and what it says of each field (that it changed, its base, revision and conflict marker), under the
    /// keys the fields have now. <paramref name="revision"/> is the last one applied before the draft is read.
    /// </summary>
    internal Storage.DraftRow Rekey(ContentTypeSchema type, Storage.DraftRow draft, int revision)
    {
        if (TakenIn(type) is not { } taken)
        {
            return draft with { Data = Rekey(type, draft.Data, revision) };
        }
        // Its values may have moved in an earlier plan that left what it says of them under the earlier key.
        var named = draft.ChangedFields.Concat(draft.Bases.Select(b => b.Key)).Concat(draft.FieldRevisions?.Select(r => r.Key) ?? [])
            .Concat(draft.Conflicts.OfType<JsonObject>().Select(c => (string?)c["field"]).OfType<string>()).ToHashSet(StringComparer.Ordinal);
        var moves = Moves(type, draft.Data, revision);
        foreach (var (key, readings) in taken.Where(t => named.Contains(t.Key) && !draft.Data.ContainsKey(t.Key)))
        {
            if (At(readings, revision) is { } reading)
            {
                moves.Add((key, reading));
            }
        }
        draft = draft with { Data = Rekey(type, draft.Data, revision) };
        if (moves.Count == 0)
        {
            return draft;
        }
        IEnumerable<string> Now(string key) => moves.FirstOrDefault(m => m.Key == key).Reading is { } reading ? reading.Fields : [key];
        JsonObject Renamed(JsonObject values)
        {
            var result = (JsonObject)values.DeepClone();
            Move(type, result, [.. moves.Where(m => result.ContainsKey(m.Key))]);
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
        return TakenIn(set)?.GetValueOrDefault(key)?.FirstOrDefault(r => revision < r.Until) is { Fields.Count: 0 };
    }

    /// <summary>Whether the history says the set's key changed hands to another field (a removed one's renamed into, or another's) after <paramref name="revision"/>.</summary>
    internal bool TakenByAnother(IFieldSet set, string key, int revision) =>
        TakenIn(set)?.GetValueOrDefault(key)?.Any(r => revision < r.Until && r.Another) == true;

    /// <summary>Whether the history says a type's key was removed and another type renamed into it after <paramref name="revision"/>.</summary>
    internal bool TypeTakenByAnother(string key, int revision) =>
        Data.TypesTaken?.GetValueOrDefault(key)?.Any(r => revision < r.Until && r.Another) == true;

    /// <summary>The keys under which older versions hold a field's values though they are another field's now.</summary>
    internal IReadOnlyList<string> MovedKeys(IFieldSet set, string field) =>
        [.. (TakenIn(set) ?? []).Where(t => t.Key != field && t.Value.Any(r => r.Fields.Contains(field))).Select(t => t.Key)];

    /// <summary>The keys under which older versions hold components of a type though they name another type now.</summary>
    internal IEnumerable<string> MovedTypeKeys(string type) => (Data.TypesTaken ?? []).Where(t => t.Key != type && t.Value.Any(r => r.Fields.Contains(type))).Select(t => t.Key);

    /// <summary>The keys components read as a type can be stored under: its own, its earlier ones, and those that name another type now.</summary>
    internal IEnumerable<string> TypeKeysReadAs(string type) => (Data.Types ?? []).Where(p => p.Value == type).Select(p => p.Key).Concat(MovedTypeKeys(type)).Prepend(type).Distinct(StringComparer.Ordinal);

    /// <summary>A component type the model no longer has, as it was when it went (its fields alone: not what they refer to).</summary>
    internal ContentTypeSchema? RemovedType(string key) => Data.Removed?.GetValueOrDefault(key) is { } type ? new(type) : null;

    /// <summary>The keys a value of a removed type's field can be stored under: the one it had last, and those before it.</summary>
    internal IEnumerable<string> FormerFieldKeys(string type, string field) => (Data.Fields?.GetValueOrDefault(type) ?? []).Where(p => p.Value == field).Select(p => p.Key)
        .Concat((_taken.GetValueOrDefault(type) ?? []).Where(t => t.Value.Any(r => r.Fields.Contains(field))).Select(t => t.Key)).Prepend(field).Distinct(StringComparer.Ordinal);

    /// <summary>Whether a type has had a field key renamed, removed or used again.</summary>
    internal bool HasFieldHistory(string type) => Data.Fields?.ContainsKey(type) == true || Data.Pruned?.ContainsKey(type) == true || _taken.ContainsKey(type);

    /// <summary>
    /// Where a model has a field (or a component type) under a key that has gone to another one since it was applied, as "'type.field'": what this
    /// history's model stores under it isn't what the older model reads. Not one that was pruned (or a type removed) and has come back, which is the older model's again.
    /// </summary>
    internal IReadOnlyList<string> ReusedSince(ContentSchema older)
    {
        var revision = RevisionOf(older.Hash);
        bool Another(List<KeyReading>? readings) => readings?.FirstOrDefault(r => revision < r.Until) is { Fields.Count: > 0 } or { Another: true };
        return
        [
            .. older.Types.Where(t => Another(Data.TypesTaken?.GetValueOrDefault(t.Key)?.Where(r => !r.Fields.Contains(t.Key)).ToList())).Select(t => $"'{t.Key}'"),
            .. older.Types.SelectMany(t => t.Fields.Where(f => Another(_taken.GetValueOrDefault(t.Key)?.GetValueOrDefault(f.Key))).Select(f => $"'{t.Key}.{f.Key}'")),
            .. older.Objects.SelectMany(o => o.Fields.Where(f => Another(_objectTaken.GetValueOrDefault(o.Name)?.GetValueOrDefault(f.Key))).Select(f => $"'{o.Name}.{f.Key}'")),
        ];
    }

    /// <summary>Whether a stored key of two plain object types has changed hands alike in both.</summary>
    internal bool TakenAlike(ObjectSchema a, ObjectSchema b, string key) => Alike(TakenIn(a)?.GetValueOrDefault(key) ?? [], TakenIn(b)?.GetValueOrDefault(key) ?? []);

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
        var taken = Copy(previous.Taken);
        var objectTaken = Copy(previous.ObjectTaken);
        var typesTaken = (previous.TypesTaken ?? []).ToDictionary(p => p.Key, p => new List<KeyReading>(p.Value), StringComparer.Ordinal);
        var removed = new Dictionary<string, ManifestType>(previous.Removed ?? [], StringComparer.Ordinal);
        var membersTaken = new Dictionary<string, Dictionary<string, Dictionary<string, List<KeyReading>>>>(StringComparer.Ordinal);
        // That of a plain object's name no longer in the code stays, as its other keys do.
        var objectMembersTaken = (previous.ObjectMembersTaken ?? []).Where(p => code.Objects.All(o => o.Name != p.Key)).ToDictionary(StringComparer.Ordinal);

        // Renames the applied manifest declares are history the earlier revisions recorded.
        if (applied is not null)
        {
            Declared(applied, types, fields, objectFields, enums, pruned, objectPruned);
        }
        var enumsBefore = Copy(enums);

        if (applied is not null)
        {
            // A component type that goes leaves its record, since components of it can still be stored (#419). Another pruned type takes its history with it.
            foreach (var type in applied.Types.Where(t => code.FindType(t.Key) is null && !code.Types.Any(c => code.EarlierType(c, applied) == t)))
            {
                foreach (var earlier in types.Where(p => p.Value == type.Key).Select(p => p.Key).Append(type.Key).ToList())
                {
                    types.Remove(earlier);
                    if (type.IsComponent)
                    {
                        Get(typesTaken, earlier).Add(new KeyReading(revision, [type.Key]));
                    }
                    else
                    {
                        // An entry or page type that goes: its key is no type's from here on, so one renamed into it later isn't the removed type.
                        Get(typesTaken, earlier).Add(new KeyReading(revision, []));
                    }
                }
                if (type.IsComponent)
                {
                    removed[type.Key] = type.Manifest;
                    continue;
                }
                Forget(type.Key);
                Retarget(typesTaken, type.Key, null);
            }
            // Types: a type renamed between the manifests moves its history to the new key. Components stored under the key of an added one can be another's.
            foreach (var type in code.Types.Where(t => applied.FindType(t.Key) is null))
            {
                var renamed = code.EarlierType(type, applied);
                if (renamed is not null && typesTaken.TryGetValue(type.Key, out var readings))
                {
                    // Another type renamed into a removed type's key: the removed type doesn't read its components or entries.
                    for (var i = 0; i < readings.Count; i++)
                    {
                        if (readings[i].Fields.Count == 0 || readings[i].Fields.Contains(type.Key))
                        {
                            readings[i] = readings[i] with { Another = true };
                        }
                    }
                }
                TakeKey(types, null, typesTaken, type.Key, renamed?.Key, revision);
                if (renamed is not null)
                {
                    Forget(type.Key);
                    Retarget(typesTaken, renamed.Key, type.Key);
                    Rename(types, renamed.Key, type.Key);
                    Move(fields, renamed.Key, type.Key);
                    Move(pruned, renamed.Key, type.Key);
                    Move(taken, renamed.Key, type.Key);
                }
            }
            foreach (var type in code.Types)
            {
                // One that comes back goes on from what it was.
                var before = code.EarlierType(type, applied) ?? (removed.Remove(type.Key, out var back) ? new ContentTypeSchema(back) : null);
                // The components of a removed type it names, or whose key it is renamed to, are its own from now on. The plan is refused where the two could read one differently
                // (SchemaPlanner.PlanFormerTypes), so only what this one has no field for is left to say.
                foreach (var former in removed.Keys.Where(k => type.IsComponent && (k == type.Key || (type.RenamedFrom.Contains(k) && code.FindType(k) is null))).ToList())
                {
                    foreach (var key in type.Lacks(new ContentTypeSchema(removed[former])).Where(k => !Get(fields, type.Key).ContainsKey(k)))
                    {
                        Get(pruned, type.Key).TryAdd(key, revision);
                    }
                    removed.Remove(former);
                    if (former != type.Key)
                    {
                        Retarget(typesTaken, former, type.Key);
                        types[former] = type.Key;
                        Forget(former);
                    }
                }
                if (before is not null)
                {
                    FoldFields(before, type, Get(fields, type.Key), Get(pruned, type.Key), Get(taken, type.Key), revision);
                }
            }
            // Plain objects: a class starts from the history of the earlier ones whose values it holds, whatever they were called.
            // That of a name no longer in the code stays, for a host on the older model that goes on reading.
            var (objectFieldsBefore, objectPrunedBefore, objectTakenBefore) = (Copy(objectFields), Copy(objectPruned), Copy(objectTaken));
            foreach (var (obj, earlier) in code.EarlierObjects(applied))
            {
                var folded = earlier.Select(previousObject =>
                {
                    var (renames, gone, readings) = (Of(objectFieldsBefore), Of(objectPrunedBefore), Of(objectTakenBefore).ToDictionary(p => p.Key, p => new List<KeyReading>(p.Value), StringComparer.Ordinal));
                    FoldFields(previousObject, obj, renames, gone, readings, revision);
                    return (Renames: renames, Pruned: gone, Taken: readings);

                    Dictionary<string, T> Of<T>(Dictionary<string, Dictionary<string, T>> map) => new(map.GetValueOrDefault(previousObject.Name) ?? [], StringComparer.Ordinal);
                }).ToList();
                // Classes that become one: a plan is refused where two that may have a key stored read it differently (SchemaPlanner.PlanMergedObjects), so each key is of any that knows it.
                objectFields[obj.Name] = folded.SelectMany(f => f.Renames).DistinctBy(p => p.Key).ToDictionary(StringComparer.Ordinal);
                objectPruned[obj.Name] = folded.SelectMany(f => f.Pruned).DistinctBy(p => p.Key).ToDictionary(StringComparer.Ordinal);
                objectTaken[obj.Name] = folded.SelectMany(f => f.Taken).OrderByDescending(p => p.Value.Count).DistinctBy(p => p.Key).ToDictionary(StringComparer.Ordinal);
            }
            foreach (var declared in code.Manifest.Enums ?? [])
            {
                FoldEnum(declared, code, applied, enums);
            }
        }

        Declared(code, types, fields, objectFields, enums, pruned, objectPruned);
        // A key the code uses again is no longer an earlier key of another type.
        foreach (var type in code.Types)
        {
            types.Remove(type.Key);
        }
        if (applied is not null)
        {
            foreach (var type in code.Types)
            {
                if (code.EarlierType(type, applied) is { } before)
                {
                    membersTaken[type.Key] = FoldMembers(before, type, previous.MembersTaken?.GetValueOrDefault(before.Key), enumsBefore, enums, revision);
                }
                else if (previous.Removed?.GetValueOrDefault(type.Key) is { } back && previous.MembersTaken?.GetValueOrDefault(type.Key) is { } left)
                {
                    var was = new ContentTypeSchema(back);
                    membersTaken[type.Key] = type.Fields.Where(f => type.EarlierField(f, was) is { } old && left.ContainsKey(old.Key)).ToDictionary(f => f.Key, f => left[type.EarlierField(f, was)!.Key], StringComparer.Ordinal);
                }
            }
            foreach (var key in removed.Keys.Where(k => previous.MembersTaken?.ContainsKey(k) == true))
            {
                membersTaken[key] = previous.MembersTaken![key];
            }
            foreach (var (obj, earlier) in code.EarlierObjects(applied))
            {
                // Classes that become one: a plan is refused where the members of a field they have read differently (SchemaPlanner.PlanMergedObjects).
                var folded = earlier.Select(o => FoldMembers(o, obj, previous.ObjectMembersTaken?.GetValueOrDefault(o.Name), enumsBefore, enums, revision));
                objectMembersTaken[obj.Name] = folded.SelectMany(f => f).DistinctBy(m => m.Key).ToDictionary(StringComparer.Ordinal);
            }
        }

        return new SchemaHistoryData
        {
            Types = types.Count == 0 ? null : types,
            Fields = Trim(fields),
            ObjectFields = Trim(objectFields),
            Enums = Trim(enums),
            Pruned = Trim(pruned),
            ObjectPruned = Trim(objectPruned),
            Taken = Trim(taken),
            ObjectTaken = Trim(objectTaken),
            TypesTaken = typesTaken.Count == 0 ? null : typesTaken,
            Removed = removed.Count == 0 ? null : removed,
            MembersTaken = Trim(membersTaken),
            ObjectMembersTaken = Trim(objectMembersTaken),
        };

        void Forget(string type)
        {
            fields.Remove(type);
            pruned.Remove(type);
            taken.Remove(type);
        }
    }

    /// <summary>An enum's earlier member keys, which follow its class to a new name.</summary>
    private static void FoldEnum(ManifestEnum declared, ContentSchema code, ContentSchema applied, Dictionary<string, Dictionary<string, string>> enums)
    {
        if (EarlierEnum(declared, code, applied) is not { } earlier)
        {
            return;
        }
        if (earlier.Name != declared.Name)
        {
            // The history under the earlier name stays, for a class that was split from it.
            enums[declared.Name] = new Dictionary<string, string>(Get(enums, earlier.Name), StringComparer.Ordinal);
        }
        foreach (var (old, current) in declared.Renames((_, current) => !earlier.Values.Contains(current)).Where(r => earlier.Values.Contains(r.Key)))
        {
            Rename(Get(enums, declared.Name), old, current);
        }
    }

    /// <summary>
    /// The enum fields of a set: wherever a key stored in one would now read as another member than it did, whether the enum gave it to another one or the field has another
    /// enum, it keeps saying whose the values from before are. When that member is gone, nothing else can have the values: one that comes back under the earlier key reads
    /// them, as a member that is removed and added again does. And wherever the enum a field has now renamed a key before the field was of it, it says that the key isn't that
    /// member's there (#402), unless the model itself does with <c>[RenamedFrom]</c>.
    /// </summary>
    /// <param name="taken">What the earlier set recorded, by field and member key.</param>
    /// <param name="before">Per enum: the earlier member keys until now, by the member they read as.</param>
    /// <param name="after">The same from now on.</param>
    internal static Dictionary<string, Dictionary<string, List<KeyReading>>> FoldMembers(IFieldSet previous, IFieldSet current, Dictionary<string, Dictionary<string, List<KeyReading>>>? taken,
        Dictionary<string, Dictionary<string, string>>? before, Dictionary<string, Dictionary<string, string>>? after, int revision)
    {
        var result = new Dictionary<string, Dictionary<string, List<KeyReading>>>(StringComparer.Ordinal);
        foreach (var field in current.Fields)
        {
            if (current.EarlierField(field, previous) is not { } old ||
                (old.Item ?? old) is not { Kind: FieldKind.Enum } was || (field.Item ?? field) is not { Kind: FieldKind.Enum } now)
            {
                continue;
            }
            var readings = (taken?.GetValueOrDefault(old.Key) ?? []).ToDictionary(p => p.Key, p => new List<KeyReading>(p.Value), StringComparer.Ordinal);
            var renames = now.DeclaredEnum.Renames((_, member) => !was.EnumValues.Contains(member));
            foreach (var (from, to) in renames.Where(r => was.EnumValues.Contains(r.Key)))
            {
                Retarget(readings, from, to);
            }
            // What each key the field may have stored has meant, also as a member that is gone.
            var meant = (before?.GetValueOrDefault(was.Manifest.Enum!) ?? []).Where(p => !was.EnumValues.Contains(p.Key) && !IsForeign(taken?.GetValueOrDefault(old.Key)?.GetValueOrDefault(p.Key)))
                .Concat(was.EnumValues.Select(m => KeyValuePair.Create(m, m))).ToDictionary(StringComparer.Ordinal);
            var recorded = after?.GetValueOrDefault(now.Manifest.Enum!) ?? [];
            var foreign = recorded.Where(p => !now.EnumValues.Contains(p.Key) && !renames.ContainsKey(p.Key) &&
                !(meant.TryGetValue(p.Key, out var member) && (now.EnumValues.Contains(member) ? member : renames.GetValueOrDefault(member, member)) == p.Value))
                .Select(p => p.Key).ToHashSet(StringComparer.Ordinal);
            var reads = now.DeclaredEnum.Reads(recorded.Where(p => !foreign.Contains(p.Key)).ToDictionary(StringComparer.Ordinal));
            // Those of a member that went in an earlier deploy are the member's that names it now (#406), whoever takes the key later.
            foreach (var (from, to) in reads.Where(r => !was.EnumValues.Contains(r.Key)))
            {
                Retarget(readings, from, to);
            }
            foreach (var key in readings.Where(r => IsForeign(r.Value) && !foreign.Contains(r.Key)).Select(r => r.Key).ToList())
            {
                readings[key].RemoveAt(readings[key].Count - 1);
                if (readings[key].Count == 0)
                {
                    readings.Remove(key);
                }
            }
            foreach (var (key, member) in meant.Where(p => was.EnumValues.Contains(p.Value)))
            {
                if ((now.EnumValues.Contains(member) ? member : renames.GetValueOrDefault(member)) is { } its && its != (now.EnumValues.Contains(key) ? key : reads.GetValueOrDefault(key)))
                {
                    Get(readings, key).Add(new KeyReading(revision, [its]));
                }
            }
            foreach (var key in foreign.Where(k => !IsForeign(readings.GetValueOrDefault(k))))
            {
                Get(readings, key).Add(new KeyReading(revision, []));
            }
            if (readings.Count > 0)
            {
                result[field.Key] = readings;
            }
        }
        return result;
    }

    /// <summary>Whether a member key reads the same by both: since when it is no member's doesn't matter, as it reads so after that too.</summary>
    internal static bool MembersAlike(List<KeyReading> a, List<KeyReading> b) =>
        IsForeign(a) == IsForeign(b) && (IsForeign(a) ? Alike(a[..^1], b[..^1]) : Alike(a, b));

    /// <summary>The enum of the earlier model that is this one: the one of its name, else, when the class was renamed, the one the same fields had.</summary>
    private static ManifestEnum? EarlierEnum(ManifestEnum declared, ContentSchema code, ContentSchema applied)
    {
        var earlier = (applied.Manifest.Enums ?? []).ToDictionary(e => e.Name, StringComparer.Ordinal);
        if (earlier.TryGetValue(declared.Name, out var same))
        {
            return same;
        }
        var sets = code.Types.Select(t => (Set: (IFieldSet)t, Before: (IFieldSet?)code.EarlierType(t, applied)))
            .Concat(code.EarlierObjects(applied).SelectMany(o => o.Value.Select(b => (Set: (IFieldSet)o.Key, Before: (IFieldSet?)b))));
        var names = sets.Where(s => s.Before is not null).SelectMany(s => s.Set.Fields.Where(f => NameOf(f) == declared.Name).Select(f => s.Set.EarlierField(f, s.Before!)))
            .Select(f => f is null ? null : NameOf(f)).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        return names.Count == 1 ? earlier[names[0]] : null;

        static string? NameOf(FieldSchema field) => (field.Item ?? field).Manifest.Enum;
    }

    private static bool Alike(List<KeyReading> a, List<KeyReading> b) =>
        a.Count == b.Count && a.Zip(b).All(p => p.First.Until == p.Second.Until && p.First.Fields.SequenceEqual(p.Second.Fields) && p.First.Another == p.Second.Another);

    /// <summary>
    /// A key goes to a field (or type) that is new to it from this revision on: what older versions hold under it is that of the one it was an
    /// earlier key of, or dropped after a prune. Nothing when it only goes back to that one (<paramref name="renamed"/>, renamed to it).
    /// </summary>
    private static bool TakeKey(Dictionary<string, string> renames, Dictionary<string, int>? pruned, Dictionary<string, List<KeyReading>> taken, string key, string? renamed, int revision)
    {
        // A pruned key was the pruned field's to the last, also where another field's attribute still names it.
        var gone = pruned?.Remove(key) == true;
        var owner = gone ? null : renames.GetValueOrDefault(key);
        if (!gone && (owner is null || owner == renamed))
        {
            return false;
        }
        Get(taken, key).Add(new KeyReading(revision, owner is null ? [] : [owner], Another: owner is not null || renamed is not null));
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
                    readings[i] = readings[i].With(f => f == from ? to : f);
                }
            }
        }
    }

    private static void FoldFields(IFieldSet previous, IFieldSet current, Dictionary<string, string> renames, Dictionary<string, int> pruned,
        Dictionary<string, List<KeyReading>> taken, int revision)
    {
        var matched = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in current.Fields)
        {
            var old = previous.FindField(field.Key);
            if (old is null && current.EarlierField(field, previous) is { } renamed)
            {
                matched.Add(renamed.Key);
                TakeKey(renames, pruned, taken, field.Key, renamed.Key, revision);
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
                // Nor are those under a pruned key it says it was renamed from.
                foreach (var earlier in field.RenamedFrom.Where(k => current.FindField(k) is null && pruned.ContainsKey(k)).ToList())
                {
                    TakeKey(renames, pruned, taken, earlier, null, revision);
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
            foreach (var (old, current) in declared.Renames((old, current) => members.GetValueOrDefault(old) == current))
            {
                Rename(members, old, current);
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

    private static List<KeyReading> Get(Dictionary<string, List<KeyReading>> map, string key)
    {
        if (!map.TryGetValue(key, out var readings))
        {
            map[key] = readings = [];
        }
        return readings;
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
