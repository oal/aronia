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

    private sealed record Segment(string? Field, string? Key);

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
        var field = _type.Fields.FirstOrDefault(f => f.Key == head)
            ?? _type.Fields.FirstOrDefault(f => f.RenamedFrom?.Contains(head) == true);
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
        var changed = Normalize(writers);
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
                    target.Target[field.Key] = mapper.MapField(hostValue, null, false, field, $"{owner}.{target.Name}.{field.Key}");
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
            if (last.Key.Whole)
            {
                var mapped = mapper.MapField(hostValue, last.Value, true, field, $"{owner}.{last.Writer.Name}.{last.Key.RawKey}");
                RemovePaths(last.Writer, field, fieldLocale);
                RemoveWhole(last.Writer, field, fieldLocale, last.Key.RawKey);
                last.Writer.Target[last.Key.RawKey] = mapped;
            }
            else
            {
                var lastWhole = writes.LastOrDefault(w => w.Key.Whole);
                var mapped = mapper.MapField(hostValue, lastWhole?.Value, lastWhole is not null, field, $"{owner}.{last.Writer.Name}.{last.Key.Head}");
                foreach (var writer in writers)
                {
                    RemovePaths(writer, field, fieldLocale);
                }
                RemoveWhole(last.Writer, field, fieldLocale, last.Key.Head);
                last.Writer.Target[last.Key.Head] = mapped;
            }
            changed = true;
        }
        return changed;
    }

    /// <summary>Keeps earlier keys only on an entry's own top-level fields; nested fields and path keys are written under their current keys so the plan applies.</summary>
    private bool Normalize(IReadOnlyList<Writer> writers)
    {
        var changed = false;
        foreach (var writer in writers)
        {
            foreach (var name in writer.Target.Select(p => p.Key).ToList())
            {
                if (writer.Directives && name is "$asset" or "type")
                {
                    continue;
                }
                if (ReadKey(name) is not { } key)
                {
                    continue;
                }
                if (!key.Whole)
                {
                    if (key.WriteKey != name)
                    {
                        var value = writer.Target[name]?.DeepClone();
                        writer.Target.Remove(name);
                        writer.Target[key.WriteKey] = value;
                        changed = true;
                    }
                    continue;
                }
                var normalized = CanonicalValue(key.Field, writer.Target[name], out var valueChanged);
                if (valueChanged)
                {
                    writer.Target[name] = normalized;
                    changed = true;
                }
            }
        }
        return changed;
    }

    private JsonNode? CanonicalValue(ManifestField field, JsonNode? value, out bool changed)
    {
        changed = false;
        switch (field.Kind)
        {
            case "object" when value is JsonObject obj && ObjectFields(field.Object) is { } fields:
                return CanonicalFields(obj, fields, out changed);
            case "component" when value is JsonObject envelope:
                return CanonicalEnvelope(envelope, out changed);
            case "components" when value is JsonArray list:
            {
                var result = new List<JsonNode?>();
                var any = false;
                foreach (var item in list)
                {
                    if (item is JsonObject envelope)
                    {
                        var canonical = CanonicalEnvelope(envelope, out var itemChanged);
                        any |= itemChanged;
                        result.Add(itemChanged ? canonical : envelope.DeepClone());
                    }
                    else
                    {
                        result.Add(item?.DeepClone());
                    }
                }
                changed = any;
                return any ? new JsonArray([.. result]) : value;
            }
            case "objects" when value is JsonArray items && ObjectFields(field.Object) is { } itemFields:
            {
                var result = new List<JsonNode?>();
                var any = false;
                foreach (var item in items)
                {
                    if (item is JsonObject entry && entry["fields"] is JsonObject fields)
                    {
                        var canonical = CanonicalFields(fields, itemFields, out var itemChanged);
                        any |= itemChanged;
                        if (itemChanged)
                        {
                            var copy = (JsonObject)entry.DeepClone();
                            copy["fields"] = canonical;
                            result.Add(copy);
                        }
                        else
                        {
                            result.Add(entry.DeepClone());
                        }
                    }
                    else
                    {
                        result.Add(item?.DeepClone());
                    }
                }
                changed = any;
                return any ? new JsonArray([.. result]) : value;
            }
            case "richText":
                return CanonicalRich(value, out changed);
            default:
                return value;
        }
    }

    private JsonNode? CanonicalEnvelope(JsonObject envelope, out bool changed)
    {
        changed = false;
        if (envelope["fields"] is not JsonObject fields)
        {
            return envelope;
        }
        var typeName = Text(envelope["type"]) ?? Text(envelope["componentType"]);
        if (TypeFields(typeName) is not { } typeFields)
        {
            return envelope;
        }
        var canonical = CanonicalFields(fields, typeFields, out changed);
        if (!changed)
        {
            return envelope;
        }
        var copy = (JsonObject)envelope.DeepClone();
        copy["fields"] = canonical;
        return copy;
    }

    private JsonNode? CanonicalRich(JsonNode? node, out bool changed)
    {
        changed = false;
        if (node is JsonArray array)
        {
            var result = new List<JsonNode?>();
            var any = false;
            foreach (var item in array)
            {
                var child = CanonicalRich(item, out var childChanged);
                any |= childChanged;
                result.Add(childChanged ? child : item?.DeepClone());
            }
            changed = any;
            return any ? new JsonArray([.. result]) : node;
        }
        if (node is not JsonObject obj)
        {
            return node;
        }
        if (Text(obj["componentType"]) is { } componentType && obj["fields"] is JsonObject fields && TypeFields(componentType) is { } typeFields)
        {
            var canonical = CanonicalFields(fields, typeFields, out var fieldsChanged);
            var any = fieldsChanged;
            var result = new JsonObject();
            foreach (var (name, value) in obj)
            {
                if (name == "fields")
                {
                    result[name] = fieldsChanged ? canonical : value?.DeepClone();
                }
                else
                {
                    var child = CanonicalRich(value, out var childChanged);
                    any |= childChanged;
                    result[name] = childChanged ? child : value?.DeepClone();
                }
            }
            changed = any;
            return any ? result : obj;
        }
        var copy = new JsonObject();
        var changedHere = false;
        foreach (var (name, value) in obj)
        {
            var child = CanonicalRich(value, out var childChanged);
            changedHere |= childChanged;
            copy[name] = childChanged ? child : value?.DeepClone();
        }
        changed = changedHere;
        return changedHere ? copy : obj;
    }

    private JsonNode? CanonicalFields(JsonObject source, List<ManifestField>? fields, out bool changed)
    {
        changed = false;
        if (fields is null)
        {
            return source;
        }
        var result = new JsonObject();
        var any = false;
        foreach (var (name, value) in source)
        {
            var field = fields.FirstOrDefault(f => f.Key == name)
                ?? fields.FirstOrDefault(f => f.RenamedFrom?.Contains(name) == true);
            if (field is null)
            {
                result[name] = value?.DeepClone();
                continue;
            }
            if (field.Key != name)
            {
                any = true;
            }
            var child = CanonicalValue(field, value, out var childChanged);
            any |= childChanged;
            result[field.Key] = childChanged ? child : value?.DeepClone();
        }
        changed = any;
        return any ? result : source;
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
            var child = definitions.FirstOrDefault(f => f.Key == name)
                ?? definitions.FirstOrDefault(f => f.RenamedFrom?.Contains(name) == true);
            if (child is null)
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
            updated = value?.DeepClone();
            return true;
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
    private static List<Segment>? ParsePath(string path)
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
