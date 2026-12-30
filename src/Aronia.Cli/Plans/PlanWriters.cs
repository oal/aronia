using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Cli.Manifest;
using FieldValue = Aronia.Cli.Plans.PlanRules.FieldValue;
using Key = Aronia.Cli.Plans.PlanRules.Key;
using Write = Aronia.Cli.Plans.PlanRules.Write;
using Writer = Aronia.Cli.Plans.PlanRules.Writer;

namespace Aronia.Cli.Plans;

/// <summary>
/// Which field and locale a writer's key writes, and what writers give a field and locale together, as the domain core
/// applies a plan: <c>Aronia.Core/Plans/PlanCheck.cs</c>'s <c>ApplyFieldsAsync</c> writes a localized field in the step's
/// locale (the site's default when the step names none) and every other field in the invariant part, through
/// <c>Aronia.Core/Content/Drafts.cs</c>'s <c>CanonicalPath</c> (an earlier key through <c>RenamedFrom</c>) and
/// <c>Prepare</c> (a dotted or keyed path into the field); <c>Aronia.Core/Plans/PlanOperations.cs</c>'s
/// <c>ExpandAssetsAsync</c> and <c>AssetIndex</c> do the same for a <c>$asset</c> value's fields. A later whole value
/// replaces an earlier one and a path changes its part.
/// </summary>
internal sealed class PlanWriters
{
    private readonly PlanRules _rules;
    private readonly ManifestType _type;
    private readonly string _defaultLocale;
    private bool _renamedInPath;

    public PlanWriters(SchemaManifest schema, ManifestType type, string defaultLocale) : this(new PlanRules(schema), type, defaultLocale)
    {
    }

    public PlanWriters(PlanRules rules, ManifestType type, string defaultLocale)
    {
        _rules = rules;
        _type = type;
        _defaultLocale = defaultLocale;
    }

    internal PlanRules Rules => _rules;

    internal ManifestType Definition => _type;

    internal string DefaultLocale => _defaultLocale;

    public static string? Text(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;

    /// <summary>The hash of an explicit blob value <c>{ sha256 }</c> that names no file name, or null when it has one or another form.</summary>
    public static string? BlobShaWithoutName(JsonNode? blob)
    {
        if (blob is not JsonObject obj || obj.ContainsKey("$blob"))
        {
            return null;
        }
        if (obj["name"] is JsonValue nameValue && nameValue.GetValueKind() != JsonValueKind.Null)
        {
            return null;
        }
        return Text(obj["sha256"]) is { Length: 64 } sha ? sha : null;
    }

    /// <summary>An explicit blob value with the uploaded blob's name, as applying gives it when the plan names none.</summary>
    public static JsonNode? WithBlobName(JsonNode? blob, string? name)
    {
        if (name is null || BlobShaWithoutName(blob) is null)
        {
            return blob;
        }
        var copy = (JsonObject)blob!.DeepClone();
        copy["name"] = name;
        return copy;
    }

    /// <summary>
    /// Writes the host's fields back into the plan's writers: a value the writers give together stays as written, a
    /// changed whole field goes into its last writer, a changed path after the last whole value becomes a whole field in
    /// the last writer's step and the paths into it go from the steps of that locale, a field no writer has goes to
    /// <paramref name="fallback"/> (null: leave it out). Fields the host didn't give are not in <paramref name="host"/>.
    /// </summary>
    public bool Merge(IReadOnlyList<Writer> writers, IReadOnlyList<FieldValue> host, PlanValueMapper mapper, string owner,
        Func<ManifestField, string?, JsonNode?, Writer?> fallback, Func<ManifestField, JsonNode?, JsonNode?>? normalize = null)
    {
        _renamedInPath = false;
        var changed = RenameNested(writers);
        foreach (var (field, locale, hostValue) in host)
        {
            var fieldLocale = _rules.Locale(_type, field, locale, _defaultLocale);
            var writes = new List<Write>();
            foreach (var writer in writers)
            {
                var raw = _rules.Writes(_type, _defaultLocale, writer, field, fieldLocale);
                if (raw.Count == 0)
                {
                    continue;
                }
                writes.AddRange(raw);
            }
            if (writes.Count == 0)
            {
                if (fallback(field, fieldLocale, hostValue) is { } target)
                {
                    target.Target[field.Key] = mapper.MapField(hostValue, null, false, field, $"{owner}.{target.Name}.{field.Key}", PlanRules.LocaleOf(target.StepLocale, _defaultLocale));
                    changed = true;
                }
                continue;
            }
            var combined = PlanRules.Fill(field)?.DeepClone();
            var valid = true;
            foreach (var write in writes)
            {
                if (write.Key.Whole)
                {
                    combined = (normalize is null ? write.Value : normalize(field, write.Value))?.DeepClone();
                    continue;
                }
                if (!ApplyPath(combined, field, write.Key.Path!, write.Value, out combined))
                {
                    valid = false;
                    break;
                }
            }
            if (valid && mapper.Same(hostValue, combined, true, field))
            {
                continue;
            }
            var last = writes[^1];
            // A whole key that is a computed value's is no field: writing a field under it would be ignored by the host.
            var wholeKey = _rules.Computed(_type)?.Contains(last.Key.Head) == true ? field.Key : last.Key.Head;
            if (last.Key.Whole)
            {
                var mapped = mapper.MapField(hostValue, last.Value, true, field, $"{owner}.{last.Writer.Name}.{last.Key.RawKey}", PlanRules.LocaleOf(last.Writer.StepLocale, _defaultLocale));
                // A path that can't be followed may be one the core refuses; the whole value after it says everything.
                foreach (var writer in valid ? [last.Writer] : writers)
                {
                    RemovePaths(writer, field, fieldLocale);
                }
                RemoveWhole(last.Writer, field, fieldLocale, wholeKey);
                last.Writer.Target[wholeKey] = mapped;
            }
            else
            {
                var lastWhole = writes.LastOrDefault(w => w.Key.Whole);
                var mapped = mapper.MapField(hostValue, lastWhole?.Value, lastWhole is not null, field, $"{owner}.{last.Writer.Name}.{wholeKey}", PlanRules.LocaleOf(last.Writer.StepLocale, _defaultLocale));
                foreach (var writer in writers)
                {
                    RemovePaths(writer, field, fieldLocale);
                }
                RemoveWhole(last.Writer, field, fieldLocale, wholeKey);
                last.Writer.Target[wholeKey] = mapped;
            }
            changed = true;
        }
        return changed || _renamedInPath;
    }

    /// <summary>
    /// Whether <paramref name="writer"/> writes <paramref name="field"/> to a value other than what <paramref name="isDefault"/>
    /// says its default is, after its whole value and paths are applied in applying's order. Keys <paramref name="applies"/>
    /// refuses are ones applying skips.
    /// </summary>
    public bool WritesNonDefault(Writer writer, ManifestField field, Func<JsonNode?, bool> isDefault, Func<Key, bool> applies)
    {
        var fieldLocale = _rules.Locale(_type, field, writer.StepLocale, _defaultLocale);
        var raw = _rules.Writes(_type, _defaultLocale, writer, field, fieldLocale, applies);
        if (raw.Count == 0)
        {
            return false;
        }
        var combined = PlanRules.Fill(field)?.DeepClone();
        foreach (var write in raw)
        {
            if (write.Key.Whole)
            {
                combined = write.Value?.DeepClone();
                continue;
            }
            if (!ApplyPath(combined, field, write.Key.Path!, write.Value, out combined))
            {
                return !PlanRules.IsEmpty(write.Value);
            }
        }
        return !isDefault(combined);
    }

    /// <summary>Gives nested fields and path keys their current keys, since the core takes an earlier one only as a key's first segment. A value a path writes is renamed where the path ends (<see cref="SetAt"/>), since only there its field is known.</summary>
    private bool RenameNested(IReadOnlyList<Writer> writers)
    {
        var changed = false;
        foreach (var writer in writers)
        {
            for (var i = 0; i < writer.Target.Count; i++)
            {
                if (_rules.EntryAt(_type, writer, i) is not { } entry)
                {
                    continue;
                }
                var (key, value) = entry;
                if (key.Whole)
                {
                    changed |= RenameIn(key.Field, value);
                }
                else if (key.WriteKey != key.RawKey)
                {
                    i = RenameAt(writer.Target, i, key.WriteKey);
                    changed = true;
                }
            }
        }
        return changed;
    }

    /// <summary>Renames the key at an index in its place, and gives the index to go on from. A current key beside it wins.</summary>
    private static int RenameAt(JsonObject target, int index, string name)
    {
        var value = target.GetAt(index).Value;
        target.RemoveAt(index);
        if (target.ContainsKey(name))
        {
            return index - 1;
        }
        target.Insert(index, name, value);
        return index;
    }

    /// <summary>Gives the fields inside a field's value their current keys, in place. Returns whether any had an earlier one.</summary>
    private bool RenameIn(ManifestField field, JsonNode? value)
    {
        switch (field.Kind)
        {
            case "object":
                return RenameFields(value as JsonObject, _rules.ObjectFields(field.Object), null);
            case "component":
                return RenameItem(field, value);
            case "components" or "objects" when value is JsonArray items:
            {
                var changed = false;
                foreach (var item in items)
                {
                    changed |= RenameItem(field, item);
                }
                return changed;
            }
            case "richText":
                return RenameInRichText(value);
            default:
                return false;
        }
    }

    private bool RenameItem(ManifestField field, JsonNode? item)
    {
        if (item is not JsonObject envelope)
        {
            return false;
        }
        var type = field.Kind == "objects" ? null : Text(envelope["type"]);
        return RenameFields(envelope["fields"] as JsonObject,
            field.Kind == "objects" ? _rules.ObjectFields(field.Object) : _rules.TypeFields(type), type is null ? null : _rules.Computed(_rules.Type(type)));
    }

    private bool RenameInRichText(JsonNode? node)
    {
        var changed = false;
        if (node is JsonArray array)
        {
            foreach (var item in array)
            {
                changed |= RenameInRichText(item);
            }
        }
        else if (node is JsonObject obj)
        {
            var type = Text(obj["componentType"]);
            var fields = _rules.TypeFields(type);
            foreach (var (name, value) in obj)
            {
                changed |= name == "fields" && fields is not null ? RenameFields(value as JsonObject, fields, type is null ? null : _rules.Computed(_rules.Type(type))) : RenameInRichText(value);
            }
        }
        return changed;
    }

    private bool RenameFields(JsonObject? values, List<ManifestField>? fields, IReadOnlySet<string>? computed)
    {
        if (values is null || fields is null)
        {
            return false;
        }
        var changed = false;
        for (var i = 0; i < values.Count; i++)
        {
            var (name, value) = values.GetAt(i);
            if (PlanRules.Field(fields, name, computed) is not { } field)
            {
                continue;
            }
            changed |= RenameIn(field, value);
            if (field.Key != name)
            {
                i = RenameAt(values, i, field.Key);
                changed = true;
            }
        }
        return changed;
    }

    private void RemovePaths(Writer writer, ManifestField field, string? locale)
    {
        foreach (var (key, _) in _rules.Entries(_type, writer, skipDirectives: false).ToList())
        {
            if (key.Path is not null && key.Field.Key == field.Key
                && _rules.Locale(_type, key.Field, writer.StepLocale, _defaultLocale) == locale)
            {
                writer.Target.Remove(key.RawKey);
            }
        }
    }

    private void RemoveWhole(Writer writer, ManifestField field, string? locale, string keep)
    {
        foreach (var (key, _) in _rules.Entries(_type, writer, skipDirectives: false).ToList())
        {
            if (key.RawKey != keep && key.Whole && key.Field.Key == field.Key
                && _rules.Locale(_type, key.Field, writer.StepLocale, _defaultLocale) == locale)
            {
                writer.Target.Remove(key.RawKey);
            }
        }
    }

    private bool ApplyPath(JsonNode? current, ManifestField field, string path, JsonNode? value, out JsonNode? updated)
    {
        if (PlanRules.ParsePath(path) is not { } segments)
        {
            updated = current;
            return false;
        }
        return SetAt(current, field, segments, 0, value, out updated);
    }

    private bool SetAt(JsonNode? node, ManifestField field, IReadOnlyList<PlanRules.Segment> segments, int index, JsonNode? value, out JsonNode? updated)
    {
        if (index == segments.Count)
        {
            _renamedInPath |= RenameIn(field, value);
            updated = value?.DeepClone();
            return true;
        }
        if (node is null && field.Kind == "object" && PlanRules.Fill(field) is { } filled)
        {
            node = filled.DeepClone();
        }
        var segment = segments[index];
        if (segment.Key is { } itemKey)
        {
            if (node is not JsonArray list || field.Kind is not ("components" or "objects"))
            {
                updated = node;
                return false;
            }
            if (list.OfType<JsonObject>().FirstOrDefault(o => Text(o["key"]) == itemKey) is not { } item)
            {
                updated = node;
                return false;
            }
            if (index + 1 == segments.Count)
            {
                _renamedInPath |= RenameItem(field, value);
                var at = list.IndexOf(item);
                var replacement = value is JsonObject replacementObject ? (JsonObject)replacementObject.DeepClone() : null;
                if (replacement is null)
                {
                    updated = node;
                    return false;
                }
                if (replacement["key"] is null)
                {
                    replacement["key"] = itemKey;
                }
                list[at] = replacement;
                updated = list;
                return true;
            }
            if (segments[index + 1].Field is not { } innerName || item["fields"] is not JsonObject itemFields)
            {
                updated = node;
                return false;
            }
            var itemField = _rules.ItemField(field, item, innerName);
            if (itemField is null || !SetAt(itemFields[innerName], itemField, segments, index + 2, value, out var innerValue))
            {
                updated = node;
                return false;
            }
            itemFields[innerName] = innerValue;
            updated = list;
            return true;
        }
        if (segment.Field is not { } name)
        {
            updated = node;
            return false;
        }
        switch (field.Kind)
        {
            case "object":
            {
                if (node is not JsonObject obj || _rules.ObjectField(field, name) is not { } child)
                {
                    updated = node;
                    return false;
                }
                if (!SetAt(obj[name], child, segments, index + 1, value, out var childValue))
                {
                    updated = node;
                    return false;
                }
                obj[name] = childValue;
                updated = obj;
                return true;
            }
            case "component":
            {
                if (node is not JsonObject component || component["fields"] is not JsonObject fields
                    || component.ContainsKey("ref") || component["sys"]?["ref"] is not null
                    || Text(component["type"]) is not { } typeName || _rules.Type(typeName) is not { } type
                    || PlanRules.Current(type.Fields, name) is not { } child)
                {
                    updated = node;
                    return false;
                }
                if (!SetAt(fields[name], child, segments, index + 1, value, out var childValue))
                {
                    updated = node;
                    return false;
                }
                fields[name] = childValue;
                updated = component;
                return true;
            }
            default:
                updated = node;
                return false;
        }
    }

}
