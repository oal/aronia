using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Core.Tests;

/// <summary>
/// How versions of Aronia before #345 recorded the key history and read stored values through it: their code (at 651945c1), copied as it was and kept
/// unchanged, so tests can make the histories and the readings of databases those versions have run on.
/// </summary>
internal sealed class HistoryBefore345(SchemaHistoryData data, IReadOnlyDictionary<string, int> revisions)
{
    private SchemaHistoryData Data => data;

    private int RevisionOf(string hash) => revisions.GetValueOrDefault(hash);

    /// <summary>What was read of a version of a type: its fields' values, those of plain objects included.</summary>
    public JsonObject Read(ContentTypeSchema type, JsonObject stored, string schemaHash) => ReadDraft(type, DropStale(type, stored, schemaHash));

    /// <summary>What was read of a draft, which says nothing of the model it was written under, and what an edit or a plan that rewrites it stored.</summary>
    public JsonObject ReadDraft(ContentTypeSchema type, JsonObject values)
    {
        var result = new JsonObject();
        foreach (var field in type.Fields)
        {
            result[field.Key] = ReadKeys(field, type, Data.Fields?.GetValueOrDefault(type.Key)).FirstOrDefault(values.ContainsKey) is { } key ? Upgraded(field, values[key]) : null;
        }
        return result;
    }

    /// <summary>What an entry with a draft was read as: the draft's changed fields laid over the version it is based on, each under the key the draft names.</summary>
    public JsonObject ReadOver(ContentTypeSchema type, VersionRow version, DraftRow draft)
    {
        var renames = Data.Fields?.GetValueOrDefault(type.Key);
        string Now(string key) => type.FindField(key) is not null ? key : type.Fields.FirstOrDefault(f => ReadKeys(f, type, renames).Contains(key))?.Key ?? key;
        var values = new JsonObject();
        foreach (var (key, value) in draft.Data.OrderBy(p => Now(p.Key) == p.Key ? 0 : 1))
        {
            values.TryAdd(Now(key), value?.DeepClone());
        }
        return ReadDraft(type, Drafts.Overlay(DropStale(type, version.Data, version.SchemaHash), values, draft.ChangedFields.Select(Now)));
    }

    private JsonNode? Upgraded(FieldSchema field, JsonNode? value)
    {
        if (field.Object is not { } set || value is not JsonObject values)
        {
            return value?.DeepClone();
        }
        var renames = Data.ObjectFields?.GetValueOrDefault(set.Name);
        var result = new JsonObject();
        foreach (var (key, inner) in values)
        {
            if (set.FindField(key) is { } own)
            {
                result[key] = Upgraded(own, inner);
            }
            else if (set.Fields.FirstOrDefault(f => ReadKeys(f, set, renames).Contains(key)) is { } renamed)
            {
                if (ReadKeys(renamed, set, renames).First(values.ContainsKey) == key)
                {
                    result[renamed.Key] = Upgraded(renamed, inner);
                }
            }
            else if (Data.ObjectPruned?.GetValueOrDefault(set.Name)?.ContainsKey(key) != true)
            {
                result[key] = inner?.DeepClone();
            }
        }
        return result;
    }

    private static IEnumerable<string> ReadKeys(FieldSchema field, IFieldSet set, Dictionary<string, string>? renames) =>
        field.RenamedFrom.Prepend(field.Key).Concat((renames ?? []).Where(p => p.Value == field.Key && set.FindField(p.Key) is null).Select(p => p.Key)).Distinct(StringComparer.Ordinal);

    /// <summary>
    /// Drops from a version's stored values the keys that don't belong to the field now holding the key: values written
    /// before a pruned (or renamed-away) key was added again, at the top level and inside plain objects and components
    /// (whose types have key histories of their own). <paramref name="schemaHash"/> is the manifest the version was
    /// written under.
    /// </summary>
    private JsonObject DropStale(ContentTypeSchema type, JsonObject data, string schemaHash)
    {
        if ((Data.ValidFrom?.Count ?? 0) == 0 && (Data.ObjectValidFrom?.Count ?? 0) == 0)
        {
            return data;
        }
        var revision = RevisionOf(schemaHash);
        var result = (JsonObject)data.DeepClone();
        return DropStale(type, Data.ValidFrom?.GetValueOrDefault(type.Key), Data.Fields?.GetValueOrDefault(type.Key), result, revision) ? result : data;
    }

    private bool DropStale(IFieldSet set, Dictionary<string, int>? validFrom, Dictionary<string, string>? renames, JsonObject values, int revision)
    {
        var changed = false;
        foreach (var (key, from) in validFrom ?? [])
        {
            if (revision >= from)
            {
                continue;
            }
            // The key itself, and keys that read as it now, held the old field's values in versions written before then.
            foreach (var stale in renames?.Where(p => p.Value == key).Select(p => p.Key).Prepend(key) ?? [key])
            {
                changed |= values.Remove(stale);
            }
        }
        foreach (var field in set.Fields)
        {
            foreach (var key in field.ReadKeys)
            {
                if (values[key] is { } value)
                {
                    changed |= DropStaleIn(field, value, revision);
                }
            }
        }
        return changed;
    }

    private bool DropStaleIn(FieldSchema field, JsonNode value, int revision)
    {
        var changed = false;
        switch (field.Kind)
        {
            case FieldKind.Object when value is JsonObject obj && field.Object is { } schema:
                changed |= DropStale(schema, Data.ObjectValidFrom?.GetValueOrDefault(schema.Name), Data.ObjectFields?.GetValueOrDefault(schema.Name), obj, revision);
                break;
            case FieldKind.Objects when value is JsonArray items && field.Object is { } schema:
                foreach (var item in items.OfType<JsonObject>())
                {
                    if (item["fields"] is JsonObject fields)
                    {
                        changed |= DropStale(schema, Data.ObjectValidFrom?.GetValueOrDefault(schema.Name), Data.ObjectFields?.GetValueOrDefault(schema.Name), fields, revision);
                    }
                }
                break;
            case FieldKind.Component when value is JsonObject component:
                changed |= DropStaleInComponent(field, component, revision);
                break;
            case FieldKind.Components when value is JsonArray list:
                foreach (var component in list.OfType<JsonObject>())
                {
                    changed |= DropStaleInComponent(field, component, revision);
                }
                break;
            case FieldKind.RichText when value is JsonObject doc:
                foreach (var (attrs, _, _) in Aronia.Content.ValueWalker.RichTextComponents(doc, ""))
                {
                    changed |= DropStaleInComponent(field, attrs, revision);
                }
                break;
        }
        return changed;
    }

    private bool DropStaleInComponent(FieldSchema field, JsonObject component, int revision)
    {
        if ((string?)(component["componentType"] ?? component["type"]) is not { } key || component["fields"] is not JsonObject fields ||
            field.Schema?.FindTypeOrAlias(key) is not { IsComponent: true } type)
        {
            return false;
        }
        return DropStale(type, Data.ValidFrom?.GetValueOrDefault(type.Key), Data.Fields?.GetValueOrDefault(type.Key), fields, revision);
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

        // Renames the applied manifest declares are history the earlier revisions recorded.
        if (applied is not null)
        {
            Declared(applied, types, fields, objectFields, enums);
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
                    Rename(types, renamed.Key, type.Key);
                    Move(fields, renamed.Key, type.Key);
                    Move(pruned, renamed.Key, type.Key);
                    Move(validFrom, renamed.Key, type.Key);
                }
                if (previousType is null)
                {
                    continue;
                }
                matched.Add(previousType.Key);
                FoldFields(previousType, type, Get(fields, type.Key), Get(pruned, type.Key), Get(validFrom, type.Key), revision);
            }
            foreach (var type in applied.Types.Where(t => !matched.Contains(t.Key) && code.FindType(t.Key) is null))
            {
                // A pruned type takes its history with it.
                fields.Remove(type.Key);
                pruned.Remove(type.Key);
                validFrom.Remove(type.Key);
                foreach (var earlier in types.Where(p => p.Value == type.Key).Select(p => p.Key).ToList())
                {
                    types.Remove(earlier);
                }
            }
            // Plain objects: a class starts from the history of the earlier ones whose values it holds, whatever they were called.
            // That of a name no longer in the code stays, for a host on the older model that goes on reading.
            var (objectFieldsBefore, objectPrunedBefore, objectValidFromBefore) = (Copy(objectFields), Copy(objectPruned), Copy(objectValidFrom));
            foreach (var (obj, earlier) in code.EarlierObjects(applied))
            {
                var folded = earlier.Select(previousObject =>
                {
                    var (renames, gone, from) = (Of(objectFieldsBefore), Of(objectPrunedBefore), Of(objectValidFromBefore));
                    FoldFields(previousObject, obj, renames, gone, from, revision);
                    var holds = obj.Fields.Where(f => obj.EarlierField(f, previousObject) is not null).Select(f => f.Key).ToHashSet(StringComparer.Ordinal);
                    return (Renames: renames, Pruned: gone, ValidFrom: from, Holds: holds);

                    Dictionary<string, T> Of<T>(Dictionary<string, Dictionary<string, T>> map) => new(map.GetValueOrDefault(previousObject.Name) ?? [], StringComparer.Ordinal);
                }).ToList();
                // Classes that become one. A plan is refused where a stored value would read otherwise than in its own class
                // (SchemaPlanner.PlanMergedObjects), so what is chosen for a key they read differently only has to fit the classes that have
                // it stored: one that reads as two fields reads as neither, one that is a field's earlier key in any isn't pruned, and one
                // counts from a revision where that holds in every class that already had the field.
                objectFields[obj.Name] = folded.SelectMany(f => f.Renames).GroupBy(p => p.Key, p => p.Value, StringComparer.Ordinal)
                    .Where(g => g.Distinct(StringComparer.Ordinal).Count() == 1).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
                objectPruned[obj.Name] = folded.SelectMany(f => f.Pruned.Concat(f.Renames.Keys.Where(k => !objectFields[obj.Name].ContainsKey(k)).Select(k => KeyValuePair.Create(k, revision))))
                    .Where(p => !objectFields[obj.Name].ContainsKey(p.Key)).GroupBy(p => p.Key, p => p.Value, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Max(), StringComparer.Ordinal);
                objectValidFrom[obj.Name] = folded.SelectMany(f => f.ValidFrom).GroupBy(p => p.Key, p => p.Value, StringComparer.Ordinal)
                    .Where(g => folded.All(f => !f.Holds.Contains(g.Key) || f.ValidFrom.ContainsKey(g.Key))).ToDictionary(g => g.Key, g => g.Min(), StringComparer.Ordinal);
            }
        }

        Declared(code, types, fields, objectFields, enums);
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
        };
    }

    private static void FoldFields(IFieldSet previous, IFieldSet current, Dictionary<string, string> renames, Dictionary<string, int> pruned,
        Dictionary<string, int> validFrom, int revision)
    {
        var matched = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in current.Fields)
        {
            var old = previous.FindField(field.Key);
            if (old is null && current.EarlierField(field, previous) is { } renamed)
            {
                matched.Add(renamed.Key);
                Rename(renames, renamed.Key, field.Key);
                continue;
            }
            if (old is not null)
            {
                matched.Add(old.Key);
                continue;
            }
            // An added field whose key was pruned, or was an earlier key: values stored under it before now aren't its own.
            var reused = pruned.Remove(field.Key) | renames.Remove(field.Key);
            if (reused)
            {
                validFrom[field.Key] = revision;
            }
        }
        foreach (var field in previous.Fields.Where(f => !matched.Contains(f.Key) && current.FindField(f.Key) is null))
        {
            pruned[field.Key] = revision;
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

    /// <summary>The renames a manifest declares with <c>[RenamedFrom]</c>.</summary>
    private static void Declared(ContentSchema schema, Dictionary<string, string> types, Dictionary<string, Dictionary<string, string>> fields,
        Dictionary<string, Dictionary<string, string>> objectFields, Dictionary<string, Dictionary<string, string>> enums)
    {
        foreach (var type in schema.Types)
        {
            foreach (var earlier in type.RenamedFrom.Where(k => schema.FindType(k) is null))
            {
                Rename(types, earlier, type.Key);
            }
            foreach (var field in type.Fields)
            {
                foreach (var earlier in field.RenamedFrom.Where(k => type.FindField(k) is null))
                {
                    Rename(Get(fields, type.Key), earlier, field.Key);
                }
            }
        }
        foreach (var obj in schema.Objects)
        {
            foreach (var field in obj.Fields)
            {
                foreach (var earlier in field.RenamedFrom.Where(k => obj.FindField(k) is null))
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
