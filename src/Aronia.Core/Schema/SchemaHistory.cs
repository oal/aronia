using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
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

    /// <summary>
    /// Component type keys that have belonged to more than one type, or to one that was removed under a later key (#419), with the type stored components naming them before each
    /// change are of, oldest first. That type can be one the model no longer has.
    /// </summary>
    public Dictionary<string, List<KeyReading>>? TypesTaken { get; init; }

    /// <summary>
    /// Per type and field: enum member keys that mean another member now than they did, with the member that values stored under them before each change are, oldest first (#352).
    /// By the field, not the enum: a field can move from one enum to another, and what it held then is of the enum it had. A last reading of no member says that the key isn't one the
    /// field's enum renamed while the field was of it (#402): <see cref="Enums"/> doesn't count for it there. Null too in a history that #345 alone completed, which no release did.
    /// </summary>
    public Dictionary<string, Dictionary<string, Dictionary<string, List<KeyReading>>>>? MembersTaken { get; init; }

    /// <summary>Per plain object type and field: enum member keys, as <see cref="MembersTaken"/>.</summary>
    public Dictionary<string, Dictionary<string, Dictionary<string, List<KeyReading>>>>? ObjectMembersTaken { get; init; }
}

/// <summary>What a stored key means in versions written before revision <paramref name="Until"/>, when the key changed hands.</summary>
/// <param name="Fields">The current keys of the fields (or the component type, or the enum member) values under it are of; none when they are dropped.</param>
/// <param name="Own">
/// Whether they are also what the key reads as otherwise: a field was renamed and another added under its earlier key at once, which nothing stored
/// tells from a new field beside the old one, so both have the value.
/// </param>
/// <param name="Copies">
/// Fields that have it where they have no value of their own: before #345 a field whose <c>[RenamedFrom]</c> named a key another field still had read what
/// was stored under it. Null when there are none.
/// </param>
public sealed record KeyReading(int Until, IReadOnlyList<string> Fields, bool Own = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Copies = null)
{
    /// <summary>
    /// Whether nothing else can have come under the key since in a draft that wasn't edited: no field that has had the key from <see cref="Until"/> on was renamed to it,
    /// names another key with <c>[RenamedFrom]</c> or has a default, which a plan that rewrites drafts puts there without a trace. Known only of a history
    /// folded from the manifests just now, and never recorded: it says how to put right what is stored, once.
    /// </summary>
    [JsonIgnore]
    internal bool Undisturbed { get; init; }

    /// <summary>
    /// Whether what a draft from before the change has under the key can only be the field's: it never took over a key that was another's, whose value would have been read as
    /// its own and moved along with it. Known as <see cref="Undisturbed"/> is.
    /// </summary>
    [JsonIgnore]
    internal bool Sole { get; init; }

    /// <summary>Every field that has the value, whether as its own or as a copy.</summary>
    internal IEnumerable<string> Readers => Fields.Concat(Copies ?? []);

    /// <summary>The same reading with the fields renamed, or left out where <paramref name="now"/> gives null.</summary>
    internal KeyReading With(Func<string, string?> now)
    {
        List<string> fields = [.. Fields.Select(now).OfType<string>().Distinct(StringComparer.Ordinal)];
        List<string> copies = [.. (Copies ?? []).Select(now).OfType<string>().Except(fields, StringComparer.Ordinal)];
        return this with { Fields = fields, Copies = copies.Count == 0 ? null : copies };
    }
}

/// <summary>What a history that was completed just now was before (<see cref="SchemaHistory.IsComplete"/>).</summary>
/// <param name="AppliedAt">When each revision was applied, which tells how old a draft is.</param>
/// <param name="Recorded">The history as the version of Aronia that applied the last revision recorded it.</param>
internal sealed record CompletedHistory(IReadOnlyDictionary<int, DateTimeOffset> AppliedAt, SchemaHistoryData Recorded);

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
        (Data.ObjectValidFrom?.Count ?? 0) == 0 && _taken.Count == 0 && _objectTaken.Count == 0 && (Data.TypesTaken?.Count ?? 0) == 0 && !AnyMembersTaken;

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
    /// change hands too), in lists and rich text; and enum members whose key went to another member (#352). <paramref name="schemaHash"/> is the manifest the version was written under. Every other
    /// earlier key is left as it is: the fields read those themselves (<see cref="FieldSchema.ReadKeys"/>). Once per stored version.
    /// </summary>
    public JsonObject Rekey(ContentTypeSchema type, JsonObject data, string schemaHash) => Rekey(type, data, RevisionOf(schemaHash));

    /// <summary>The same for values known to be written under a revision: a draft's, which are never older than the plan before the one being applied.</summary>
    internal JsonObject Rekey(ContentTypeSchema type, JsonObject data, int revision) =>
        RekeyCopy(type, data, At(revision));

    /// <summary>Which reading of a key that changed hands goes for a set's values, if any.</summary>
    /// <param name="set">Null for a component's type key and for an enum member's.</param>
    /// <param name="path">Where the set is in the entry's own values, by its items' keys: empty for those values themselves, null where an item has no key.</param>
    private delegate KeyReading? Which(string key, IReadOnlyList<KeyReading> readings, IFieldSet? set, JsonObject values, string? path);

    /// <summary>How stored values are rekeyed: which readings go for them, and whether a field that holds nothing (<see cref="IsNone"/>) has no value of its own.</summary>
    private readonly record struct Rekeying(Which Which, bool Fills = false);

    /// <summary>What a field reads as when nothing was stored for it, and what a plan that rewrites a draft stores then: null, or an empty list.</summary>
    private static bool IsNone(JsonNode? value) => value is null or JsonArray { Count: 0 };

    /// <summary>For values known to be written under a revision.</summary>
    private static Rekeying At(int revision) => new((_, readings, _, _, _) => readings.FirstOrDefault(r => revision < r.Until));

    private bool AnyTaken => _taken.Count > 0 || _objectTaken.Count > 0 || (Data.TypesTaken?.Count ?? 0) > 0 || AnyMembersTaken;

    private bool AnyMembersTaken => (Data.MembersTaken?.Count ?? 0) > 0 || (Data.ObjectMembersTaken?.Count ?? 0) > 0;

    private JsonObject RekeyCopy(IFieldSet set, JsonObject data, Rekeying how)
    {
        if (!AnyTaken)
        {
            return data;
        }
        var result = (JsonObject)data.DeepClone();
        return RekeySet(set, result, how, "") ? result : data;
    }

    private Dictionary<string, List<KeyReading>>? TakenIn(IFieldSet set) => set switch
    {
        ContentTypeSchema type => _taken.GetValueOrDefault(type.Key),
        PartSchema part => _taken.GetValueOrDefault(part.Type.Key),
        ObjectSchema obj => _objectTaken.GetValueOrDefault(obj.Name),
        _ => null,
    };

    private static Dictionary<string, string> RenamesIn(SchemaHistoryData history, IFieldSet set) => (set switch
    {
        ContentTypeSchema type => history.Fields?.GetValueOrDefault(type.Key),
        PartSchema part => history.Fields?.GetValueOrDefault(part.Type.Key),
        ObjectSchema obj => history.ObjectFields?.GetValueOrDefault(obj.Name),
        _ => null,
    }) ?? [];

    /// <summary>Whether the values already have one of the field with this key, under it or a key it is read from.</summary>
    private static bool Holds(IFieldSet set, JsonObject values, string field) => values.ContainsKey(field) || set.FindField(field)?.StoredKey(values) is not null;

    /// <summary>
    /// What of a reading goes for a set. Before #345 only an entry's own field read a key by its attribute while another field had it; inside a component
    /// or an object it did once no field had.
    /// </summary>
    private static KeyReading? Applied(IFieldSet set, string key, KeyReading reading)
    {
        if (reading.Copies is not null && IsNested(set) && set.FindField(key) is not null)
        {
            reading = reading with { Copies = null };
        }
        return reading is { Own: true, Fields.Count: 0, Copies: null } ? null : reading;
    }

    private static bool IsNested(IFieldSet set) => set is ObjectSchema or ContentTypeSchema { IsComponent: true };

    /// <summary>Where each key of a set's values goes that isn't its own field's: the fields whose values they are, and whether they stay as well.</summary>
    private List<(string Key, KeyReading Reading)> Moves(IFieldSet set, JsonObject values, Rekeying how, string? path) =>
        [.. from taken in TakenIn(set) ?? []
            where values.ContainsKey(taken.Key)
            let reading = how.Which(taken.Key, taken.Value, set, values, path) is { } found ? Applied(set, taken.Key, found) : null
            where reading is not null
            select (taken.Key, reading)];

    private static bool Move(IFieldSet set, JsonObject values, List<(string Key, KeyReading Reading)> moves, bool fills = false)
    {
        // Out first: a key can be both what a value leaves and where another one goes. A field's own value counts before a copy of another's.
        var taken = moves.OrderBy(m => m.Reading.Own).Select(m => (m.Reading.Fields, Value: values[m.Key]))
            .Concat(moves.Where(m => m.Reading.Copies is not null).Select(m => (Fields: m.Reading.Copies!, Value: values[m.Key]))).ToList();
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
                if (!Holds(set, values, field) || (fills && !IsNone(value) && IsNone(values[set.FindField(field)?.StoredKey(values) ?? field])))
                {
                    values[field] = value?.DeepClone();
                }
            }
        }
        return moves.Count > 0;
    }

    private bool RekeySet(IFieldSet set, JsonObject values, Rekeying how, string? path)
    {
        var changed = Move(set, values, Moves(set, values, how, path), how.Fills);
        foreach (var field in set.Fields)
        {
            foreach (var key in field.ReadKeys)
            {
                if (values[key] is { } value)
                {
                    if (Member(set, field, field, value, how) is { } member)
                    {
                        values[key] = member;
                        changed = true;
                        continue;
                    }
                    changed |= RekeyIn(set, field, value, how, path is null ? null : $"{path}/{field.Key}");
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
    private string? Member(IFieldSet set, FieldSchema field, FieldSchema its, JsonNode? value, Rekeying how) =>
        its.Kind == FieldKind.Enum && value is JsonValue stored && stored.TryGetValue<string>(out var key) &&
        MembersTakenIn(set, field.Key)?.GetValueOrDefault(key) is { } readings && how.Which(key, readings, null, [], null) is { Fields: [var member, ..] } ? member : null;

    private bool RekeyIn(IFieldSet holder, FieldSchema field, JsonNode value, Rekeying how, string? path)
    {
        var changed = false;
        if (field.Item is { Kind: FieldKind.Enum } item && value is JsonArray list)
        {
            for (var i = 0; i < list.Count; i++)
            {
                if (Member(holder, field, item, list[i], how) is { } member)
                {
                    list[i] = member;
                    changed = true;
                }
            }
        }
        foreach (var (set, values, component, at) in Sets(field, value, path))
        {
            if (component is null)
            {
                changed |= RekeySet(set!, values!, how, at);
                continue;
            }
            changed |= RekeyComponent(field.Schema!, component, how, at);
        }
        return changed;
    }

    private bool RekeyComponent(ContentSchema schema, JsonObject component, Rekeying how, string? path)
    {
        if (TypeKeyOf(component) is not var (typeKey, key))
        {
            return false;
        }
        var changed = false;
        var readings = Data.TypesTaken?.GetValueOrDefault(key);
        if (readings is not null && how.Which(key, readings, null, component, path) is { Fields: [var current, ..] })
        {
            component[typeKey] = key = current;
            changed = true;
        }
        if (component["fields"] is JsonObject values)
        {
            var type = schema.FindTypeOrAlias(key);
            if (type is null)
            {
                // One that was removed (#419): by its key history, and what is in it as in UpgradeRemoved.
                changed |= RekeySet(new ContentTypeSchema(new ManifestType { Key = key, Name = key, Kind = "component" }), values, how, null);
                changed = ComponentsIn(values).ToList().Aggregate(changed, (any, inner) => RekeyComponent(schema, inner, how, null) || any);
            }
            else if (type.IsComponent)
            {
                changed |= RekeySet(type, values, how, how.Fills && readings is not null ? null : path);
            }
        }
        return changed;
    }

    /// <summary>
    /// The values of a component whose type was removed under the keys they had last, by the record it left (#419): the earlier keys and the pruned ones, as an upgrade does for a type the model has. The
    /// kinds of its fields went with it, so what looks like a component in one is taken for one.
    /// </summary>
    internal void UpgradeRemoved(ContentSchema schema, string type, JsonObject values)
    {
        foreach (var (earlier, field) in Data.Fields?.GetValueOrDefault(type) ?? [])
        {
            if (values.Remove(earlier, out var value))
            {
                values.TryAdd(field, value);
            }
        }
        foreach (var key in Data.Pruned?.GetValueOrDefault(type)?.Keys ?? Enumerable.Empty<string>())
        {
            values.Remove(key);
        }
        foreach (var component in ComponentsIn(values).ToList())
        {
            foreach (var (key, value) in FieldSchema.UpgradeComponent(schema, component))
            {
                component[key] = value?.DeepClone();
            }
        }
    }

    private static IEnumerable<JsonObject> ComponentsIn(JsonNode? value) => value switch
    {
        JsonObject obj when obj["fields"] is JsonObject && TypeKeyOf(obj) is not null => [obj],
        JsonObject obj => obj.SelectMany(p => ComponentsIn(p.Value)),
        JsonArray items => items.SelectMany(ComponentsIn),
        _ => [],
    };

    /// <summary>
    /// The field sets directly in a field's value, where they are (by their items' keys): plain objects, and components with the type their key names, in lists and
    /// rich text too. Without a set or values for a component of no type this model has, or with no fields.
    /// </summary>
    private static IEnumerable<(IFieldSet? Set, JsonObject? Values, JsonObject? Component, string? Path)> Sets(FieldSchema field, JsonNode value, string? path)
    {
        switch (field.Kind)
        {
            case FieldKind.Object when value is JsonObject obj && field.Object is { } schema:
                return [(schema, obj, null, path)];
            case FieldKind.Objects when value is JsonArray items && field.Object is { } schema:
                return [.. items.OfType<JsonObject>().Where(i => i["fields"] is JsonObject).Select(i => ((IFieldSet?)schema, (JsonObject?)i["fields"], (JsonObject?)null, Item(i)))];
            case FieldKind.Component when value is JsonObject component:
                return [Of(component, path)];
            case FieldKind.Components when value is JsonArray list:
                return [.. list.OfType<JsonObject>().Select(c => Of(c, Item(c)))];
            case FieldKind.RichText when value is JsonObject doc:
                return [.. Content.ValueWalker.RichTextComponents(doc, "").Select(c => Of(c.Attrs, Item(c.Attrs)))];
            default:
                return [];
        }

        string? Item(JsonObject item) => path is not null && item["key"] is JsonValue key && key.TryGetValue<string>(out var text) ? $"{path}[{text}]" : null;

        (IFieldSet?, JsonObject?, JsonObject?, string?) Of(JsonObject component, string? at) =>
            (TypeKeyOf(component) is { } named && field.Schema?.FindTypeOrAlias(named.Type) is { IsComponent: true } type ? type : null, component["fields"] as JsonObject, component, at);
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
    internal Storage.DraftRow Rekey(ContentTypeSchema type, Storage.DraftRow draft, int revision) => Rekeyed(type, draft, At(revision));

    /// <summary>
    /// How far a draft's last write and the time a revision was applied have to be apart to say which came first: they can be of two hosts, with two clocks.
    /// </summary>
    internal static readonly TimeSpan ClockMargin = TimeSpan.FromMinutes(5);

    /// <summary>
    /// The same for a draft from before the history told what a key's values are (<see cref="IsComplete"/>), as versions of Aronia that didn't know went on
    /// reading and writing it. Nothing stored says what model it was written under. Nor does the time it was last edited alone: a plan that rewrites drafts
    /// (an attribute removed, a field pruned) keeps that time, and can have put another field's value under the key. So only what is certain moves, and only to a
    /// renamed field that holds nothing:
    /// <list type="bullet">
    /// <item>in the entry's own values, when the renamed field isn't there at all: whatever is under the key. An edit or a plan that rewrites the draft stores every field of the
    /// entry, so there has been neither since the rename;</item>
    /// <item>in a draft last edited before the key went to another field: whatever is under the key, when no such plan can have put anything there since
    /// (<see cref="KeyReading.Undisturbed"/>). An edit stores the whole draft under its model's keys, so one made after the
    /// rename left nothing under the earlier key, and a renamed field that holds nothing beside a value there wasn't cleared: a plan filled it in;</item>
    /// <item>in any: a value inside a component or an object, when the version the draft is based on has the very same one there, from before the key changed hands,
    /// and the renamed field isn't there at all. One that is there and empty can have been cleared. One that two fields could hold by chance (a number, a switch, a
    /// choice) stays.</item>
    /// </list>
    /// The first two only where nobody else's value can have been under the key: no pruned field had it before and no other renamed one since, and the renamed one never took over
    /// another's (<see cref="KeyReading.Sole"/>). Everything else stays as it is, and is read as before: a renamed field that showed the draft's value through another
    /// field's key, over the version the draft is based on, gets that value and is named as changed.
    /// </summary>
    /// <param name="completed">What was recorded before the history was completed, which is what that version read by.</param>
    /// <param name="bases">The versions the draft's changed fields are based on, by id, as stored.</param>
    internal Storage.DraftRow Repair(ContentTypeSchema type, Storage.DraftRow draft, CompletedHistory completed, IReadOnlyDictionary<Guid, Storage.VersionRow> bases)
    {
        Dictionary<string, (JsonObject Values, int Revision)>? based = null;
        var says = SaysOf(draft);
        var part = type.Part(draft.Locale == Storage.PartRow.Invariant);
        return Named(Rekeyed(part, draft, new Rekeying(Certain, Fills: true)));

        // A plan that rewrote the draft left the earlier key of a renamed field among the changed ones. That version still showed the draft's value, reading the field from that
        // key; now the key is only its own field's, so the renamed one is named too, where it was read so. Otherwise it would go back to what is published.
        Storage.DraftRow Named(Storage.DraftRow mended)
        {
            // Not those whose value moved now, which are named already.
            foreach (var key in draft.ChangedFields.Where(mended.ChangedFields.Contains).ToList())
            {
                var from = ValueOf(key);
                foreach (var field in Shown(key).Where(f => !mended.ChangedFields.Contains(f)).ToList())
                {
                    mended = mended with
                    {
                        Data = draft.Data.ContainsKey(from) ? With(mended.Data, field, (mended.Data.ContainsKey(from) ? mended : draft).Data[from]) : mended.Data,
                        ChangedFields = [.. mended.ChangedFields, field],
                        Bases = draft.Bases.ContainsKey(key) ? With(mended.Bases, field, draft.Bases[key]) : mended.Bases,
                        FieldRevisions = draft.FieldRevisions?.ContainsKey(key) == true ? With(mended.FieldRevisions!, field, draft.FieldRevisions[key]) : mended.FieldRevisions,
                    };
                }
                if (part.FindField(key) is null && OldReader(key) is not null && !mended.Data.ContainsKey(key))
                {
                    // It stood for that field, whichever has had the key too.
                    mended = mended with { ChangedFields = [.. mended.ChangedFields.Where(f => f != key)] };
                }
            }
            return mended;

            static JsonObject With(JsonObject values, string key, JsonNode? value)
            {
                var result = (JsonObject)values.DeepClone();
                result[key] = value?.DeepClone();
                return result;
            }
        }

        // The other fields that showed the draft's value because it named this key.
        IEnumerable<string> Shown(string key)
        {
            // No field's own: it stood for the field it was an earlier key of.
            var own = part.FindField(key) is null ? OldReader(key) : key;
            if (own is null)
            {
                return [];
            }
            IEnumerable<string> itself = own == key ? [] : [own];
            if (!draft.Data.ContainsKey(ValueOf(key)) || draft.Bases[key] is not JsonValue id || !id.TryGetValue<string>(out var text) || !Guid.TryParse(text, out var version) ||
                !bases.TryGetValue(version, out var row))
            {
                return itself;
            }
            // The changed fields over the version, as far as that version of Aronia took it for this model's.
            var (over, revision, renames) = ((JsonObject)row.Data.DeepClone(), RevisionOf(row.SchemaHash), RenamesIn(completed.Recorded, part));
            foreach (var (stale, _) in (completed.Recorded.ValidFrom?.GetValueOrDefault(type.Key) ?? []).Where(p => revision < p.Value))
            {
                foreach (var held in renames.Where(p => p.Value == stale).Select(p => p.Key).Append(stale))
                {
                    over.Remove(held);
                }
            }
            foreach (var changed in draft.ChangedFields)
            {
                over[part.FindField(changed) is null ? OldReader(changed) ?? changed : changed] = null;
            }
            // One the draft holds just as the version has it wasn't changed: what was shown of it was the other field's.
            var now = Rekey(type, row.Data, row.SchemaHash);
            return itself.Concat(Readers(own, part, over, inside: false).Where(f => f.Key != own && !Apart(f, own) &&
                (IsNone(draft.Data[f.Key]) || f.StoredKey(now) is not { } held || !JsonNode.DeepEquals(draft.Data[f.Key], now[held]))).Select(f => f.Key));
        }

        // Whether the draft's value under the key was set as that of the key's own field: the only other one the key has been is there and empty, where an edit or a plan that carried
        // that one's value would have stored it.
        bool Apart(FieldSchema field, string own) => draft.Data.TryGetPropertyValue(field.Key, out var held) && IsNone(held) &&
            TakenIn(part)?.GetValueOrDefault(own) is [{ Own: false, Sole: true, Undisturbed: true } only] && only.Fields.SequenceEqual([field.Key]);

        // A field the draft says changed, with nothing under its key nor one that stood for it: it was read as empty.
        bool Blank(string key) => part.FindField(key) is not null && draft.ChangedFields.Contains(key) && !draft.Data.ContainsKey(key) && !HasOther(key);

        // Whether the draft has a value under an earlier key that stands for the field.
        bool HasOther(string key) => draft.Data.Any(p => part.FindField(p.Key) is null && OldReader(p.Key) == key);

        // The key a changed one's value was read from: its field's own, or the first that stood for that.
        string ValueOf(string key) => part.FindField(key) is not null || OldReader(key) is not { } own ? key
            : draft.Data.ContainsKey(own) ? own : draft.Data.Select(p => p.Key).FirstOrDefault(k => part.FindField(k) is null && OldReader(k) == own) ?? key;

        string? OldReader(string key) => part.Fields.FirstOrDefault(f => OldKeys(f, part).Contains(key))?.Key;

        // The keys that version read a field from.
        IEnumerable<string> OldKeys(FieldSchema field, IFieldSet set) =>
            field.RenamedFrom.Prepend(field.Key).Concat(RenamesIn(completed.Recorded, set).Where(p => p.Value == field.Key && set.FindField(p.Key) is null).Select(p => p.Key));

        KeyReading? Certain(string key, IReadOnlyList<KeyReading> readings, IFieldSet? set, JsonObject values, string? path)
        {
            if (set is null || path is null)
            {
                return null;
            }
            if (Moved(key, readings, set, values, path, []) is { } reading)
            {
                // A field that started as a copy keeps it when it was read from there.
                return reading with { Copies = reading.Copies?.Intersect(Readers(key, set, values, path.Length > 0).Select(f => f.Key)).ToList() is { Count: > 0 } copies ? copies : null };
            }
            return IsNone(values[key]) ? null : AsRead(key, set, values, inside: path.Length > 0);
        }

        // In doubt, the fields that version read from the key keep the value, where they would read otherwise now.
        KeyReading? AsRead(string key, IFieldSet set, JsonObject values, bool inside)
        {
            var (owner, readers) = (set.FindField(key), Readers(key, set, values, inside));
            var now = owner is not null ? [owner] : inside ? set.Fields.Where(f => f.ReadKeys.Contains(key)).Take(1).ToList() : set.Fields.Where(f => f.StoredKey(values) == key).ToList();
            return readers.SequenceEqual(now) ? null : new KeyReading(int.MaxValue, [.. readers.Where(f => f != owner).Select(f => f.Key)], Own: owner is not null);
        }

        // The fields that version read from a key. An entry's own fields each looked for theirs, so more than one could; inside a component or an object a key was one field's.
        List<FieldSchema> Readers(string key, IFieldSet set, JsonObject values, bool inside)
        {
            IEnumerable<FieldSchema> fields = !inside ? set.Fields : set.FindField(key) is { } owner ? [owner] : set.Fields.Where(f => OldKeys(f, set).Contains(key)).Take(1);
            return [.. fields.Where(f => OldKeys(f, set).FirstOrDefault(k => k == key || values.ContainsKey(k) || (!inside && Blank(k))) == key)];
        }

        // The reading that certainly goes for what is under a key. With the keys being looked at, which can wait for each other.
        KeyReading? Moved(string key, IReadOnlyList<KeyReading> readings, IFieldSet set, JsonObject values, string path, IReadOnlyList<string> asking)
        {
            // What was under the key before it went to a field for the first time; a pruned field's values have left the drafts.
            var first = readings.TakeWhile(r => r is { Own: false, Fields.Count: 0 }).Count();
            return first < readings.Count && readings[first] is { Own: false } reading && IsCertain(key, reading, readings, set, values, path, [.. asking, key]) ? reading : null;
        }

        bool IsCertain(string key, KeyReading reading, IReadOnlyList<KeyReading> readings, IFieldSet set, JsonObject values, string path, IReadOnlyList<string> asking)
        {
            // Whether what is under one of a renamed field's keys is another's, and moves to that one.
            bool Leaves(FieldSchema field, string own) => !asking.Contains(own) && TakenIn(set)?.GetValueOrDefault(own) is { } its &&
                Moved(own, its, set, values, path, asking) is { } goes && !goes.Fields.Contains(field.Key);
            var (value, renamed) = (values[key], reading.Fields.Select(set.FindField).OfType<FieldSchema>().ToList());
            bool Holding(FieldSchema field) => field.StoredKey(values) is { } own && !IsNone(values[own]);
            // With nothing under the key, only what the draft says of the field can be the renamed one's, when a plan moved the value alone.
            if (renamed.Count == 0 || (IsNone(value) ? path.Length > 0 || !says.Contains(key) || HasOther(key) || !renamed.Any(Holding) : renamed.Any(f => Holding(f) && !Leaves(f, f.StoredKey(values)!))))
            {
                return false;
            }
            // Not there under any of its keys, nor under one a plan can have dropped since another field's attribute names it too.
            var gone = !renamed.Any(f => f.VersionKeys.Any(k => k != key && (values.ContainsKey(k) ? !Leaves(f, k) : set.Fields.Any(o => o != f && o.RenamedFrom.Contains(k)))));
            var since = readings.TakeWhile(r => r != reading).LastOrDefault()?.Until ?? 0;
            // The key has been no other field's that is still there.
            var only = since == 0 && reading.Sole && readings.Skip(1).All(r => r is { Own: false, Fields.Count: 0 });
            if (only && ((path.Length == 0 && gone && !IsNone(value)) || (reading.Undisturbed && completed.AppliedAt.TryGetValue(reading.Until, out var at) && draft.UpdatedAt < at - ClockMargin)))
            {
                return true;
            }
            return path.Length > 0 && gone && !IsNone(value) && renamed.All(f => f.IsTelling) && Tells(value!) &&
                (based ??= Based()).TryGetValue(path, out var there) && there.Revision >= since && there.Revision < reading.Until && JsonNode.DeepEquals(value, there.Values[key]);
        }

        static bool Tells(JsonNode value) => value switch
        {
            JsonValue text => text.GetValueKind() == JsonValueKind.String && text.GetValue<string>().Length > 0,
            JsonArray items => items.Count > 0,
            JsonObject fields => fields.Count > 0,
            _ => false,
        };

        Dictionary<string, (JsonObject, int)> Based()
        {
            var result = new Dictionary<string, (JsonObject, int)>(StringComparer.Ordinal);
            foreach (var field in type.Fields)
            {
                if (draft.Bases[field.Key] is JsonValue id && id.TryGetValue<string>(out var text) && Guid.TryParse(text, out var version) && bases.TryGetValue(version, out var row) &&
                    field.StoredKey(row.Data) is { } key && row.Data[key] is { } value)
                {
                    Add(field, value, $"/{field.Key}", RevisionOf(row.SchemaHash));
                }
            }
            return result;

            void Add(FieldSchema field, JsonNode value, string path, int revision)
            {
                foreach (var (set, values, _, at) in Sets(field, value, path))
                {
                    if (set is null || values is null || at is null || !result.TryAdd(at, (values, revision)))
                    {
                        continue;
                    }
                    foreach (var inner in set.Fields)
                    {
                        if (inner.StoredKey(values) is { } key && values[key] is { } held)
                        {
                            Add(inner, held, $"{at}/{inner.Key}", revision);
                        }
                    }
                }
            }
        }
    }

    /// <summary>The keys of the fields a draft says something of: that they changed, their bases, revisions and conflict markers.</summary>
    private static HashSet<string> SaysOf(Storage.DraftRow draft) => draft.ChangedFields.Concat(draft.Bases.Select(b => b.Key)).Concat(draft.FieldRevisions?.Select(r => r.Key) ?? [])
        .Concat(draft.Conflicts.OfType<JsonObject>().Select(c => (string?)c["field"]).OfType<string>()).ToHashSet(StringComparer.Ordinal);

    private Storage.DraftRow Rekeyed(IFieldSet part, Storage.DraftRow draft, Rekeying how)
    {
        if (TakenIn(part) is not { } taken)
        {
            return draft with { Data = RekeyCopy(part, draft.Data, how) };
        }
        // Its values may have moved in an earlier plan that left what it says of them under the earlier key.
        var named = SaysOf(draft);
        var moves = Moves(part, draft.Data, how, "");
        foreach (var (key, readings) in taken.Where(t => named.Contains(t.Key) && !draft.Data.ContainsKey(t.Key)))
        {
            if (how.Which(key, readings, part, draft.Data, "") is { } reading)
            {
                moves.Add((key, reading));
            }
        }
        draft = draft with { Data = RekeyCopy(part, draft.Data, how) };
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

    /// <summary>
    /// The keys of a set under which a version of Aronia before #345 read a value as another field's, with the readings that say whose it is: a renamed
    /// field's, or that of one that is gone. Not one it dropped too (<see cref="SchemaHistoryData.ValidFrom"/>), nor a copy, which it read or left out as it is.
    /// </summary>
    internal IEnumerable<(string Key, KeyReading Reading)> Misread(IFieldSet set) =>
        from taken in TakenIn(set) ?? []
        from reading in taken.Value
        where !reading.Own && (reading.Fields.Count > 0 ||
            (reading.Copies is null && !DroppedBefore(set, taken.Key, reading) && set.Fields.Any(f => f.ReadKeys.Contains(taken.Key))))
        select (taken.Key, reading);

    private bool DroppedBefore(IFieldSet set, string key, KeyReading reading) =>
        (set switch
        {
            ContentTypeSchema type => Data.ValidFrom?.GetValueOrDefault(type.Key),
            ObjectSchema obj => Data.ObjectValidFrom?.GetValueOrDefault(obj.Name),
            _ => null,
        })?.TryGetValue(key, out var from) == true && reading.Until <= from;

    /// <summary>Whether a version (or some of its fields' values) holds a value that was misread (<see cref="Misread"/>), or a component whose type or an enum value whose member was.</summary>
    internal bool HasMisread(ContentTypeSchema type, JsonObject data, string schemaHash)
    {
        var (revision, found) = (RevisionOf(schemaHash), false);
        RekeyCopy(type, data, new Rekeying((key, readings, set, values, _) =>
        {
            var reading = readings.FirstOrDefault(r => revision < r.Until);
            found |= reading is not null && (set is null || (values[key] is not null && Misread(set).Any(m => m.Key == key && m.Reading == reading)));
            return reading;
        }));
        return found;
    }

    /// <summary>The revision from which nothing stored is older than a key's change of hands; 0 when no key has changed hands.</summary>
    internal int SettledSince => _taken.Values.Concat(_objectTaken.Values).Concat((Data.MembersTaken?.Values ?? Enumerable.Empty<Dictionary<string, Dictionary<string, List<KeyReading>>>>())
        .Concat(Data.ObjectMembersTaken?.Values ?? Enumerable.Empty<Dictionary<string, Dictionary<string, List<KeyReading>>>>()).SelectMany(f => f.Values)).SelectMany(t => t.Values).Concat(Data.TypesTaken?.Values ?? Enumerable.Empty<List<KeyReading>>())
        .SelectMany(r => r).Select(r => r.Until).DefaultIfEmpty().Max();

    /// <summary>Whether what a version stored under a key of a set was a field's that is gone: it is no other field's, though one may have the key now.</summary>
    internal bool IsDropped(IFieldSet set, string key, string schemaHash)
    {
        var revision = RevisionOf(schemaHash);
        return TakenIn(set)?.GetValueOrDefault(key)?.FirstOrDefault(r => revision < r.Until) is { Own: false, Fields.Count: 0, Copies: null };
    }

    /// <summary>The keys under which older versions hold a field's values though they are another field's now.</summary>
    internal IReadOnlyList<string> MovedKeys(IFieldSet set, string field) =>
        [.. (TakenIn(set) ?? []).Where(t => t.Key != field && t.Value.Any(r => r.Readers.Contains(field))).Select(t => t.Key)];

    /// <summary>The keys under which older versions hold components of a type though they name another type now.</summary>
    internal IEnumerable<string> MovedTypeKeys(string type) => (Data.TypesTaken ?? []).Where(t => t.Key != type && t.Value.Any(r => r.Fields.Contains(type))).Select(t => t.Key);

    /// <summary>The keys components read as a type can be stored under: its own, its earlier ones, and those that name another type now.</summary>
    internal IEnumerable<string> TypeKeysReadAs(string type) => (Data.Types ?? []).Where(p => p.Value == type).Select(p => p.Key).Concat(MovedTypeKeys(type)).Prepend(type).Distinct(StringComparer.Ordinal);

    /// <summary>Whether a component type was removed under this key, the last the model had there: its components can still be stored.</summary>
    internal bool WasRemoved(string type) => Data.TypesTaken?.GetValueOrDefault(type) is [.., var last] && last.Fields.Contains(type);

    /// <summary>Whether a removed type whose components are a type's now had a field under a key that the type hasn't had since.</summary>
    internal bool HasLeft(string type, string key) => Data.Fields?.GetValueOrDefault(type)?.GetValueOrDefault(key) == key;

    /// <summary>The field keys the history says something of for a type.</summary>
    internal IEnumerable<string> FieldKeysOf(string type) =>
        (Data.Fields?.GetValueOrDefault(type)?.Keys ?? Enumerable.Empty<string>()).Concat(Data.Pruned?.GetValueOrDefault(type)?.Keys ?? Enumerable.Empty<string>()).Concat(_taken.GetValueOrDefault(type)?.Keys ?? Enumerable.Empty<string>());

    /// <summary>
    /// Where a model has a field (or a component type) under a key that has gone to another one since it was applied, as "'type.field'": what this
    /// history's model stores under it isn't what the older model reads. Not one that was pruned (or removed) and has come back, which is the older model's again.
    /// </summary>
    internal IReadOnlyList<string> ReusedSince(ContentSchema older)
    {
        var revision = RevisionOf(older.Hash);
        bool Another(string key, List<KeyReading>? readings) => readings?.FirstOrDefault(r => revision < r.Until) is { Own: false } reading && reading.Fields.Any(f => f != key);
        return
        [
            .. older.Types.Where(t => Another(t.Key, Data.TypesTaken?.GetValueOrDefault(t.Key))).Select(t => $"'{t.Key}'"),
            .. older.Types.SelectMany(t => t.Fields.Where(f => Another(f.Key, _taken.GetValueOrDefault(t.Key)?.GetValueOrDefault(f.Key))).Select(f => $"'{t.Key}.{f.Key}'")),
            .. older.Objects.SelectMany(o => o.Fields.Where(f => Another(f.Key, _objectTaken.GetValueOrDefault(o.Name)?.GetValueOrDefault(f.Key))).Select(f => $"'{o.Name}.{f.Key}'")),
        ];
    }

    /// <summary>
    /// What values stored under a key of a plain object type are read as (the type with this history attached), by the revision they were
    /// written under: the fields they are of (none: dropped) until each revision, the last one for good. Two types read a key alike
    /// when these are equal.
    /// </summary>
    internal IReadOnlyList<(int Until, IReadOnlyList<string> Fields)> ReadingsOf(ObjectSchema type, string key) =>
        Readings(_objectTaken.GetValueOrDefault(type.Name)?.GetValueOrDefault(key), (type.FindField(key) ?? type.Fields.FirstOrDefault(f => f.ReadKeys.Contains(key)))?.Key, f => f);

    /// <summary>The same for a component type, which the model may no longer have, with its fields as <paramref name="now"/> gives them.</summary>
    internal IReadOnlyList<(int Until, IReadOnlyList<string> Fields)> ReadingsOf(string component, string key, Func<string, string?>? now = null) =>
        Readings(_taken.GetValueOrDefault(component)?.GetValueOrDefault(key), FieldOf(component, key), now ?? (f => f));

    /// <summary>The field of a component type a key is of now, by the history alone: itself when it says nothing of it, none when it was pruned.</summary>
    internal string? FieldOf(string component, string key) =>
        Data.Pruned?.GetValueOrDefault(component)?.ContainsKey(key) == true ? null : Data.Fields?.GetValueOrDefault(component)?.GetValueOrDefault(key) ?? key;

    private static List<(int Until, IReadOnlyList<string> Fields)> Readings(List<KeyReading>? taken, string? own, Func<string, string?> now)
    {
        var result = new List<(int Until, IReadOnlyList<string> Fields)>();
        foreach (var reading in taken ?? [])
        {
            Add(reading.Until, reading.Own && own is not null ? [.. reading.Readers, own] : [.. reading.Readers]);
        }
        Add(int.MaxValue, own is null ? [] : [own]);
        return result;

        void Add(int until, IReadOnlyList<string> fields)
        {
            if (result.Count > 0 && result[^1].Until >= until)
            {
                return;
            }
            fields = [.. fields.Select(now).OfType<string>().Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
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
    /// <param name="before345">
    /// The revision was applied by a version of Aronia before #345. What is stored is of the same fields, but it gave no field a copy of another's values
    /// that a person was told of: an entry's own field read them while its <c>[RenamedFrom]</c> stayed, and one inside a component or an object never did.
    /// </param>
    public static SchemaHistoryData Fold(SchemaHistoryData previous, ContentSchema? applied, ContentSchema code, int revision, bool before345 = false)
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
            foreach (var type in applied.Types.Where(t => code.FindType(t.Key) is null && !code.Types.Any(c => code.EarlierType(c, applied) == t)))
            {
                if (type.IsComponent)
                {
                    // Components of it can still be stored, so its record stays: what is under its earlier keys is of it, also when another type takes one of them, until a type names it
                    // with [RenamedFrom] (#419).
                    foreach (var earlier in types.Where(p => p.Value == type.Key).Select(p => p.Key).Append(type.Key).ToList())
                    {
                        Get(typesTaken, earlier).Add(new KeyReading(revision, [type.Key]));
                        types.Remove(earlier);
                    }
                    // Its fields too, as keys of themselves: the type that has its components next may not have them all.
                    foreach (var field in type.Fields)
                    {
                        Get(fields, type.Key)[field.Key] = field.Key;
                    }
                    continue;
                }
                // Another pruned type takes its history with it: no entries of it are left.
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
            // Types: a type renamed between the manifests moves its history to the new key. An added one can have a key that was another's: components stored under it are that one's.
            foreach (var type in code.Types.Where(t => applied.FindType(t.Key) is null))
            {
                var renamed = code.EarlierType(type, applied);
                TakeKey(types, null, typesTaken, type.Key, renamed?.Key, revision);
                if (renamed is not null)
                {
                    // The record a removed type left under the key is another's.
                    MoveRecord(type.Key, Left(type.Key));
                    Retarget(typesTaken, renamed.Key, type.Key);
                    Rename(types, renamed.Key, type.Key);
                    MoveRecord(renamed.Key, type.Key);
                }
            }
            foreach (var type in code.Types)
            {
                var previousType = code.EarlierType(type, applied);
                // One that is added again has the record it left, before what another one it names did.
                var returns = previousType is null && fields.ContainsKey(type.Key);
                if (returns)
                {
                    FoldType();
                }
                Adopt(Left(type.Key), type.Key, previousType);
                foreach (var former in type.IsComponent ? type.RenamedFrom.Where(k => code.FindType(k) is null && !types.ContainsKey(k)).ToList() : [])
                {
                    // A component type that went in an earlier deploy, or goes in this one beside the type.
                    Retarget(typesTaken, former, type.Key);
                    types[former] = type.Key;
                    Adopt(former, type.Key, returns ? type : previousType);
                }
                if (!returns)
                {
                    FoldType();
                }

                void FoldType() => FoldFields(previousType ?? (IFieldSet)new PartSchema(type, true, []), type, Get(fields, type.Key), Get(pruned, type.Key), Get(validFrom, type.Key), Get(taken, type.Key), revision, before345);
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
                    FoldFields(previousObject, obj, renames, gone, from, readings, revision, before345);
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
                if (folded.Count > 1)
                {
                    // What each class had under a key isn't followed further.
                    foreach (var readings in objectTaken[obj.Name].Values)
                    {
                        Disturb(readings, ofSeveral: true);
                    }
                }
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
            }
            foreach (var (obj, earlier) in code.EarlierObjects(applied))
            {
                // Classes that become one: a plan is refused where a value stored in one of them would read as another's (SchemaPlanner.PlanMergedObjects).
                // One of before #345 didn't refuse it, so only what every class with the field says is certain.
                var folded = earlier.Select(o => (Of: o, Members: FoldMembers(o, obj, previous.ObjectMembersTaken?.GetValueOrDefault(o.Name), enumsBefore, enums, revision))).ToList();
                objectMembersTaken[obj.Name] = obj.Fields.Select(field => KeyValuePair.Create(field.Key, MergeMembers(
                    [.. folded.Where(f => (obj.EarlierField(field, f.Of) ?? CopiedFrom(f.Of, obj, field)) is not null).Select(f => f.Members.GetValueOrDefault(field.Key) ?? [])], before345)))
                    .Where(f => f.Value.Count > 0).ToDictionary(StringComparer.Ordinal);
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
            ValidFrom = Trim(validFrom),
            ObjectValidFrom = Trim(objectValidFrom),
            // Never null: that is a history an older version of Aronia wrote.
            Taken = Trim(taken) ?? [],
            ObjectTaken = Trim(objectTaken),
            TypesTaken = typesTaken.Count == 0 ? null : typesTaken,
            MembersTaken = Trim(membersTaken),
            ObjectMembersTaken = Trim(objectMembersTaken),
        };

        static string Left(string type) => $"{type} (removed)";

        void MoveRecord(string from, string to)
        {
            Move(fields, from, to);
            Move(pruned, from, to);
            Move(validFrom, from, to);
            Move(taken, from, to);
        }

        // What a former component type's field keys read as goes for the type its components are of now. For a key that one has had itself its own record goes: the plan is refused
        // where a former component is stored with one the two read differently (SchemaPlanner.PlanFormerTypes).
        void Adopt(string former, string type, ContentTypeSchema? before)
        {
            var (renames, gone) = (Get(fields, type), Get(pruned, type).Keys.ToHashSet(StringComparer.Ordinal));
            var known = (before?.Fields.Select(f => f.Key) ?? []).Concat(renames.Keys).Concat(gone).Concat(Get(taken, type).Keys).ToHashSet(StringComparer.Ordinal);
            var had = (IReadOnlyCollection<string>?)fields.GetValueOrDefault(former)?.Values.ToHashSet(StringComparer.Ordinal) ?? [];
            string? Now(string field) => renames.GetValueOrDefault(field) ?? (gone.Contains(field) ? null : field);
            foreach (var (key, field) in Theirs(fields))
            {
                if (Now(field) is { } its)
                {
                    if (its == field && code.FindType(type)!.Fields.FirstOrDefault(f => f.RenamedFrom.Contains(field) && !had.Contains(f.Key)) is { } naming)
                    {
                        its = naming.Key;
                    }
                    renames[key] = its;
                }
                else
                {
                    Get(pruned, type)[key] = revision;
                }
            }
            foreach (var (key, readings) in Theirs(taken))
            {
                Get(taken, type)[key] = [.. readings.Select(r => r.With(Now))];
            }
            foreach (var map in new[] { pruned, validFrom })
            {
                foreach (var (key, since) in Theirs(map))
                {
                    Get(map, type)[key] = since;
                }
            }

            List<KeyValuePair<string, T>> Theirs<T>(Dictionary<string, Dictionary<string, T>> map) => map.Remove(former, out var theirs) ? [.. theirs.Where(p => !known.Contains(p.Key))] : [];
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
            if ((current.EarlierField(field, previous) ?? CopiedFrom(previous, current, field)) is not { } old ||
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

    /// <summary>
    /// What the member keys of a field read as when classes become one: as in a class that knows the member, over one where the key is no member (#402), which may never have
    /// had it stored. The plan refuses the others where they do (<see cref="SchemaCheck.MergedMembers"/>).
    /// </summary>
    /// <param name="classes">Those of each class that has the field; a key one doesn't say anything of reads there as the enum's history has it.</param>
    /// <param name="certain">Only what all of them say.</param>
    private static Dictionary<string, List<KeyReading>> MergeMembers(IReadOnlyList<Dictionary<string, List<KeyReading>>> classes, bool certain) =>
        classes.SelectMany(c => c.Keys).Distinct(StringComparer.Ordinal).Select(key =>
        {
            var says = classes.Select(c => c.GetValueOrDefault(key) ?? []).ToList();
            return KeyValuePair.Create(key, says.All(s => MembersAlike(s, says[0])) ? says[0] : certain ? [] : says.FirstOrDefault(s => s.Count > 0 && !IsForeign(s)) ?? says.FirstOrDefault(s => s.Count == 0) ?? says[0]);
        }).Where(m => m.Value.Count > 0).ToDictionary(StringComparer.Ordinal);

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
        a.Count == b.Count && a.Zip(b).All(p => p.First.Until == p.Second.Until && p.First.Own == p.Second.Own && p.First.Fields.SequenceEqual(p.Second.Fields) &&
            (p.First.Copies ?? []).SequenceEqual(p.Second.Copies ?? []));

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
        readings.Add(new KeyReading(revision, owner is null ? [] : [owner]) { Undisturbed = true, Sole = owner is not null && !renames.Where(p => p.Value == owner && p.Key != key).Select(p => p.Key).Append(owner).Any(k => taken.GetValueOrDefault(k)?.Any(r => r.Until < revision) == true) });
        renames.Remove(key);
        return true;
    }

    private static void Disturb(List<KeyReading> readings, bool ofSeveral = false)
    {
        for (var i = 0; i < readings.Count; i++)
        {
            readings[i] = readings[i] with { Undisturbed = false, Sole = readings[i].Sole && !ofSeveral };
        }
    }

    /// <summary>What reads as <paramref name="from"/> reads as <paramref name="to"/>, the key it has now; null: it is gone.</summary>
    private static void Retarget(Dictionary<string, List<KeyReading>> taken, string from, string? to)
    {
        foreach (var readings in taken.Values)
        {
            for (var i = 0; i < readings.Count; i++)
            {
                if (readings[i].Readers.Contains(from))
                {
                    readings[i] = readings[i].With(f => f == from ? to : f);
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
        Dictionary<string, int> validFrom, Dictionary<string, List<KeyReading>> taken, int revision, bool before345)
    {
        if (before345)
        {
            // What a field read by its attribute alone ends with the attribute.
            var named = taken.SelectMany(t => t.Value.SelectMany(r => r.Copies ?? []).Where(f => f != t.Key && renames.GetValueOrDefault(t.Key) != f &&
                (current.FindField(f) ?? current.Fields.FirstOrDefault(c => current.EarlierField(c, previous)?.Key == f))?.RenamedFrom.Contains(t.Key) == true)).ToHashSet(StringComparer.Ordinal);
            foreach (var (key, readings) in taken)
            {
                for (var i = 0; i < readings.Count; i++)
                {
                    readings[i] = readings[i] with { Copies = readings[i].Copies?.Where(named.Contains).ToList() is { Count: > 0 } still ? still : null };
                }
                readings.RemoveAll(r => r is { Own: true, Fields.Count: 0, Copies: null });
            }
            foreach (var key in taken.Where(t => t.Value.Count == 0).Select(t => t.Key).ToList())
            {
                taken.Remove(key);
            }
            // Inside a component or an object it goes for every value there until the other field leaves the key: an edit writes only what it changes there.
            foreach (var (key, readings) in taken.Where(t => previous.FindField(t.Key) is not null && current.FindField(t.Key) is null && t.Value[^1] is { Own: true, Copies: not null }))
            {
                readings[^1] = readings[^1] with { Until = revision };
            }
        }
        var matched = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in current.Fields)
        {
            var old = previous.FindField(field.Key);
            // One a removed type had (#419) is a new field's that names it, as for any rename, and not one's that was there beside it.
            foreach (var left in IsLeft(field.Key) || current.EarlierField(field, previous) is not null ? field.RenamedFrom.Where(k => IsLeft(k) && current.FindField(k) is null).ToList() : [])
            {
                Prune(left);
            }
            if (old is null && current.EarlierField(field, previous) is { } renamed)
            {
                matched.Add(renamed.Key);
                if (IsLeft(field.Key))
                {
                    Prune(field.Key);
                }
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
            if (IsLeft(field.Key))
            {
                renames.Remove(field.Key);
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
            if (CopiedFrom(previous, current, field) is { } source && !(before345 && SchemaPlanner.Widened(source, field).Count > 0))
            {
                // Wherever versions hold the other's values: under its key, those it was renamed from, and those that have gone to another field since.
                List<string> its = before345 ? [] : [field.Key];
                List<string>? copies = before345 ? [field.Key] : null;
                // An attribute alone reads only the key it names inside a component or an object.
                var all = !before345 || !IsNested(current);
                foreach (var readings in taken.Values.Where(_ => all))
                {
                    for (var i = 0; i < readings.Count; i++)
                    {
                        if ((before345 ? readings[i].Fields : readings[i].Readers).Contains(source.Key))
                        {
                            readings[i] = Also(readings[i], its, copies);
                        }
                    }
                }
                foreach (var key in renames.Where(p => all && p.Value == source.Key).Select(p => p.Key).Prepend(source.Key).ToList())
                {
                    taken[key] = [.. (taken.GetValueOrDefault(key) ?? []).Select(r => r.Own ? Also(r, its, copies) : r), new KeyReading(revision, its, Own: true, copies)];
                }
            }
        }
        foreach (var (key, readings) in taken)
        {
            if (current.FindField(key) is { } its && (its.RenamedFrom.Count > 0 || !IsNone(its.CreateDefault())))
            {
                Disturb(readings);
            }
        }
        static KeyReading Also(KeyReading reading, List<string> fields, List<string>? copies) =>
            (reading with { Fields = [.. reading.Fields, .. fields], Copies = [.. reading.Copies ?? [], .. copies ?? []] }).With(f => f);
        foreach (var field in previous.Fields.Where(f => !matched.Contains(f.Key) && current.FindField(f.Key) is null))
        {
            Prune(field.Key);
        }

        // Whether the key is that of a field a removed type had, which no field has taken over since.
        bool IsLeft(string key) => renames.GetValueOrDefault(key) == key;

        void Prune(string key)
        {
            pruned[key] = revision;
            Retarget(taken, key, null);
            // The field's earlier keys go with it: they no longer read as anything, so a field added later under the
            // pruned key can't pick up values stored under them.
            foreach (var earlier in renames.Where(p => p.Value == key).Select(p => p.Key).ToList())
            {
                renames.Remove(earlier);
                pruned[earlier] = revision;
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
