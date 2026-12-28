using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Cli.Manifest;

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
    private readonly SchemaManifest _schema;
    private readonly ManifestType _type;
    private readonly string _defaultLocale;
    private readonly bool _localized;
    private readonly Dictionary<string, Key?> _keys = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _computed = new(StringComparer.Ordinal);
    private bool _renamedInPath;

    public PlanWriters(SchemaManifest schema, ManifestType type, string defaultLocale)
    {
        _schema = schema;
        _type = type;
        _defaultLocale = defaultLocale;
        _localized = type.Fields.Any(f => f.Localized);
    }

    /// <summary>A place fields are written in: a step's <c>fields</c>, or a <c>$asset</c> value (which also carries directives).</summary>
    internal sealed record Writer(JsonObject Target, string? StepLocale, string Name, bool Directives = false);

    /// <summary>A key's field (an earlier name through <c>RenamedFrom</c>), the key as written, its head and its path inside the field (null when whole).</summary>
    internal sealed record Key(ManifestField Field, string RawKey, string Head, string? Path)
    {
        public bool Whole => Path is null;

        public string WriteKey => Head + (Path ?? "");
    }

    /// <summary>A host field's value in its locale, or invariant (null).</summary>
    internal sealed record FieldValue(ManifestField Field, string? Locale, JsonNode? Value);

    private sealed record Write(Writer Writer, Key Key, JsonNode? Value, int Depth, int Order);

    internal sealed record Segment(string? Field, string? Key);

    public static string DefaultLocale(SchemaManifest schema, string? site)
    {
        var found = site is not null ? schema.Sites.FirstOrDefault(s => s.Id == site) : null;
        return found?.DefaultLocale ?? schema.Sites.FirstOrDefault()?.DefaultLocale ?? "en";
    }

    public static string? Text(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == System.Text.Json.JsonValueKind.String ? value.GetValue<string>() : null;

    public Key? ReadKey(string key)
    {
        if (_keys.TryGetValue(key, out var known))
        {
            return known;
        }
        var end = key.IndexOfAny(['.', '[']);
        var head = end < 0 ? key : key[..end];
        var field = FieldOf(_type.Fields, head, end < 0 ? ComputedKeys(_type.Key) : null);
        var path = end < 0 ? null : key[head.Length..];
        var result = field is null ? null : new Key(field, key, head, path is null ? null : CanonicalPath(field, path));
        _keys[key] = result;
        return result;
    }

    public string? Locale(Key key, string? stepLocale) => Locale(key.Field, stepLocale);

    public string? Locale(ManifestField field, string? stepLocale) =>
        _localized && field.Localized ? LocaleOf(stepLocale) : null;

    /// <summary>The step's locale, or the site's default when it names none.</summary>
    public string LocaleOf(string? stepLocale) => stepLocale ?? _defaultLocale;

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
            var fieldLocale = Locale(field, locale);
            var writes = new List<Write>();
            foreach (var writer in writers)
            {
                var raw = new List<Write>();
                var order = 0;
                foreach (var (name, value) in writer.Target)
                {
                    if (writer.Directives && name is "$asset" or "type")
                    {
                        order++;
                        continue;
                    }
                    if (ReadKey(name) is { } key && key.Field.Key == field.Key && Locale(key, writer.StepLocale) == fieldLocale)
                    {
                        raw.Add(new Write(writer, key, value, Depth(key.Path), order));
                    }
                    order++;
                }
                if (raw.Count == 0)
                {
                    continue;
                }
                // As ApplyFieldsAsync groups by raw top-level key in first-appearance order and Drafts.Prepare orders a
                // group's paths outer first, stable within a depth.
                var groups = raw.Select(w => w.Key.Head).Distinct(StringComparer.Ordinal)
                    .Select((head, i) => (head, i)).ToDictionary(p => p.head, p => p.i, StringComparer.Ordinal);
                writes.AddRange(raw.OrderBy(w => groups[w.Key.Head]).ThenBy(w => w.Depth).ThenBy(w => w.Order));
            }
            if (writes.Count == 0)
            {
                if (fallback(field, fieldLocale, hostValue) is { } target)
                {
                    target.Target[field.Key] = mapper.MapField(hostValue, null, false, field, $"{owner}.{target.Name}.{field.Key}", LocaleOf(target.StepLocale));
                    changed = true;
                }
                continue;
            }
            var combined = PlanValues.Fill(field)?.DeepClone();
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
            var wholeKey = ComputedKeys(_type.Key)?.Contains(last.Key.Head) == true ? field.Key : last.Key.Head;
            if (last.Key.Whole)
            {
                var mapped = mapper.MapField(hostValue, last.Value, true, field, $"{owner}.{last.Writer.Name}.{last.Key.RawKey}", LocaleOf(last.Writer.StepLocale));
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
                var mapped = mapper.MapField(hostValue, lastWhole?.Value, lastWhole is not null, field, $"{owner}.{last.Writer.Name}.{wholeKey}", LocaleOf(last.Writer.StepLocale));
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
        var fieldLocale = Locale(field, writer.StepLocale);
        var raw = new List<Write>();
        var order = 0;
        foreach (var (name, value) in writer.Target)
        {
            if (writer.Directives && name is "$asset" or "type")
            {
                order++;
                continue;
            }
            if (ReadKey(name) is { } key && key.Field.Key == field.Key && Locale(key, writer.StepLocale) == fieldLocale && applies(key))
            {
                raw.Add(new Write(writer, key, value, Depth(key.Path), order));
            }
            order++;
        }
        if (raw.Count == 0)
        {
            return false;
        }
        var groups = raw.Select(w => w.Key.Head).Distinct(StringComparer.Ordinal)
            .Select((head, i) => (head, i)).ToDictionary(p => p.head, p => p.i, StringComparer.Ordinal);
        var combined = PlanValues.Fill(field)?.DeepClone();
        foreach (var write in raw.OrderBy(w => groups[w.Key.Head]).ThenBy(w => w.Depth).ThenBy(w => w.Order))
        {
            if (write.Key.Whole)
            {
                combined = write.Value?.DeepClone();
                continue;
            }
            if (!ApplyPath(combined, field, write.Key.Path!, write.Value, out combined))
            {
                return !PlanValues.IsEmpty(write.Value);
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
                var (name, value) = writer.Target.GetAt(i);
                if ((writer.Directives && name is "$asset" or "type") || ReadKey(name) is not { } key)
                {
                    continue;
                }
                if (key.Whole)
                {
                    changed |= RenameIn(key.Field, value);
                }
                else if (key.WriteKey != name)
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
                return RenameFields(value as JsonObject, ObjectFields(field.Object), null);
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
            field.Kind == "objects" ? ObjectFields(field.Object) : TypeFields(type), type is null ? null : ComputedKeys(type));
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
            var fields = TypeFields(type);
            foreach (var (name, value) in obj)
            {
                changed |= name == "fields" && fields is not null ? RenameFields(value as JsonObject, fields, type is null ? null : ComputedKeys(type)) : RenameInRichText(value);
            }
        }
        return changed;
    }

    private bool RenameFields(JsonObject? values, List<ManifestField>? fields, HashSet<string>? computed)
    {
        if (values is null || fields is null)
        {
            return false;
        }
        var changed = false;
        for (var i = 0; i < values.Count; i++)
        {
            var (name, value) = values.GetAt(i);
            if (FieldOf(fields, name, computed) is not { } field)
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

    private static ManifestField? FieldOf(List<ManifestField> fields, string name, HashSet<string>? computed = null)
    {
        if (fields.FirstOrDefault(f => f.Key == name) is { } field)
        {
            return field;
        }
        return computed?.Contains(name) == true ? null : fields.FirstOrDefault(f => f.RenamedFrom?.Contains(name) == true);
    }

    private HashSet<string>? ComputedKeys(string? type)
    {
        if (type is null || _schema.Types.FirstOrDefault(t => t.Key == type)?.Computed is not { Count: > 0 } computed)
        {
            return null;
        }
        if (_computed.TryGetValue(type, out var known))
        {
            return known;
        }
        return _computed[type] = new HashSet<string>(computed.Select(c => c.Key), StringComparer.Ordinal);
    }

    private string CanonicalPath(ManifestField field, string path)
    {
        if (ParsePath(path) is not { } segments)
        {
            return path;
        }
        var builder = new StringBuilder();
        var current = field;
        List<ManifestField>? itemFields = null;
        foreach (var segment in segments)
        {
            if (segment.Key is { } itemKey)
            {
                builder.Append("[k:").Append(itemKey).Append(']');
                if (current?.Kind == "objects")
                {
                    itemFields = ObjectFields(current.Object);
                    current = null;
                    continue;
                }
                return path;
            }
            if (segment.Field is not { } name)
            {
                return path;
            }
            var definitions = itemFields ?? (current?.Kind == "object" ? ObjectFields(current.Object) : null);
            if (definitions is null)
            {
                return path;
            }
            if (FieldOf(definitions, name) is not { } child)
            {
                return path;
            }
            builder.Append('.').Append(child.Key);
            current = child;
            itemFields = null;
        }
        return builder.ToString();
    }

    private List<ManifestField>? ObjectFields(string? name) =>
        name is null ? null : _schema.Objects?.FirstOrDefault(o => o.Name == name)?.Fields;

    private List<ManifestField>? TypeFields(string? name) =>
        name is null ? null : _schema.Types.FirstOrDefault(t => t.Key == name)?.Fields;

    private void RemovePaths(Writer writer, ManifestField field, string? locale)
    {
        foreach (var name in writer.Target.Select(p => p.Key).ToList())
        {
            if (ReadKey(name) is { Path: not null } key && key.Field.Key == field.Key && Locale(key, writer.StepLocale) == locale)
            {
                writer.Target.Remove(name);
            }
        }
    }

    private void RemoveWhole(Writer writer, ManifestField field, string? locale, string keep)
    {
        foreach (var name in writer.Target.Select(p => p.Key).ToList())
        {
            if (name != keep && ReadKey(name) is { Whole: true } key && key.Field.Key == field.Key && Locale(key, writer.StepLocale) == locale)
            {
                writer.Target.Remove(name);
            }
        }
    }

    private static int Depth(string? path) => path?.Count(c => c is '.' or '[') ?? 0;

    private bool ApplyPath(JsonNode? current, ManifestField field, string path, JsonNode? value, out JsonNode? updated)
    {
        if (ParsePath(path) is not { } segments)
        {
            updated = current;
            return false;
        }
        return SetAt(current, field, segments, 0, value, out updated);
    }

    private bool SetAt(JsonNode? node, ManifestField field, IReadOnlyList<Segment> segments, int index, JsonNode? value, out JsonNode? updated)
    {
        if (index == segments.Count)
        {
            _renamedInPath |= RenameIn(field, value);
            updated = value?.DeepClone();
            return true;
        }
        if (node is null && field.Kind == "object" && PlanValues.Fill(field) is { } filled)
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
            var itemField = ItemField(field, item, innerName);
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
                if (node is not JsonObject obj || ObjectField(field, name) is not { } child)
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
                    || Text(component["type"]) is not { } typeName || _schema.Types.FirstOrDefault(t => t.Key == typeName) is not { } type
                    || type.Fields.FirstOrDefault(f => f.Key == name) is not { } child)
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

    private ManifestField? ObjectField(ManifestField field, string name) =>
        field.Object is null ? null : _schema.Objects?.FirstOrDefault(o => o.Name == field.Object)?.Fields.FirstOrDefault(f => f.Key == name);

    private ManifestField? ItemField(ManifestField field, JsonObject item, string name) =>
        field.Kind == "objects"
            ? _schema.Objects?.FirstOrDefault(o => o.Name == field.Object)?.Fields.FirstOrDefault(f => f.Key == name)
            : Text(item["type"]) is { } typeName ? _schema.Types.FirstOrDefault(t => t.Key == typeName)?.Fields.FirstOrDefault(f => f.Key == name) : null;

    /// <summary>A patch path's segments, as <c>Drafts.Parse</c> reads one: <c>.name</c> or <c>[k:KEY]</c>; null for another form.</summary>
    internal static List<Segment>? ParsePath(string path)
    {
        var segments = new List<Segment>();
        var at = 0;
        while (at < path.Length)
        {
            if (path[at] == '.')
            {
                at++;
                var start = at;
                while (at < path.Length && (char.IsAsciiLetterOrDigit(path[at]) || path[at] == '_'))
                {
                    at++;
                }
                if (at == start || !char.IsAsciiLetter(path[start]))
                {
                    return null;
                }
                segments.Add(new Segment(path[start..at], null));
            }
            else if (path.AsSpan(at).StartsWith("[k:", StringComparison.Ordinal))
            {
                var start = at + 3;
                var end = path.IndexOf(']', start);
                if (end <= start)
                {
                    return null;
                }
                segments.Add(new Segment(null, path[start..end]));
                at = end + 1;
            }
            else
            {
                return null;
            }
        }
        return segments.Count == 0 ? null : segments;
    }
}
