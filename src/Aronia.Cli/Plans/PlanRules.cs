using System.Collections.Frozen;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Cli.Manifest;

namespace Aronia.Cli.Plans;

/// <summary>
/// The plan's field, key, default and writer rules over the manifest wire shape: which field a current or earlier key names
/// (and which computed value's whole key is no field), a dotted or keyed path into it, a field's default, the locale a
/// writer writes it in, and the order writes apply in. The host's implementation is separate; this mirrors it for export
/// and check without referencing Aronia.Core.
/// </summary>
internal sealed class PlanRules
{
    private static readonly HashSet<string> Lists = new(StringComparer.Ordinal) { "components", "refs", "objects", "list" };
    private static readonly IReadOnlySet<string> EmptyComputed = FrozenSet<string>.Empty;

    private readonly SchemaManifest _schema;
    private Dictionary<ManifestType, Dictionary<string, Key?>>? _keys;
    private Dictionary<ManifestType, IReadOnlySet<string>>? _computed;
    private Dictionary<ManifestType, bool>? _localized;

    public PlanRules(SchemaManifest schema)
    {
        _schema = schema;
    }

    /// <summary>A place fields are written in: a step's <c>fields</c>, or a <c>$asset</c> value (which also carries directives).</summary>
    internal sealed record Writer(JsonObject Target, string? StepLocale, string Name, bool Directives = false);

    /// <summary>A key's field (an earlier name through <c>RenamedFrom</c>), the key as written, its head and its path inside the field (null when whole).</summary>
    internal sealed record Key(ManifestField Field, string RawKey, string Head, string? Path)
    {
        public bool Whole => Path is null;

        public string WriteKey => Head + (Path ?? "");

        public string Canonical => Field.Key + (Path ?? "");

        public int Depth => Path?.Count(c => c is '.' or '[') ?? 0;
    }

    /// <summary>A host field's value in its locale, or invariant (null).</summary>
    internal sealed record FieldValue(ManifestField Field, string? Locale, JsonNode? Value);

    internal sealed record Segment(string? Field, string? Key);

    internal sealed record Write(Writer Writer, Key Key, JsonNode? Value, int Depth, int Order);

    /// <summary>A type's fields by its key, from the manifest.</summary>
    public ManifestType? Type(string? key) =>
        key is null ? null : _schema.Types.FirstOrDefault(t => t.Key == key);

    public List<ManifestField>? TypeFields(string? key) => Type(key)?.Fields;

    public List<ManifestField>? ObjectFields(string? name) =>
        name is null ? null : _schema.Objects?.FirstOrDefault(o => o.Name == name)?.Fields;

    public ManifestObject? Object(string? name) =>
        name is null ? null : _schema.Objects?.FirstOrDefault(o => o.Name == name);

    /// <summary>A type's computed keys, or null when it has none.</summary>
    public IReadOnlySet<string>? Computed(ManifestType? type)
    {
        if (type?.Computed is not { Count: > 0 } computed)
        {
            return null;
        }
        _computed ??= new(ReferenceEqualityComparer.Instance);
        if (_computed.TryGetValue(type, out var known))
        {
            return known;
        }
        var set = computed.Select(c => c.Key).ToFrozenSet(StringComparer.Ordinal);
        _computed[type] = set;
        return set;
    }

    public IReadOnlySet<string> ComputedKeys(ManifestType? type) => Computed(type) ?? EmptyComputed;

    public static bool IsComputed(IReadOnlyList<ManifestField>? computed, string key) =>
        computed?.Any(c => c.Key == key) == true;

    /// <summary>The computed values every type of a set has, or null when one has none.</summary>
    public IReadOnlyList<ManifestField>? CommonComputed(IReadOnlyList<ManifestType> types)
    {
        if (types.Count == 0 || types.Any(t => t.Computed is null))
        {
            return null;
        }
        return [.. types[0].Computed!.Where(c => types.All(t => t.Computed!.Any(x => x.Key == c.Key)))];
    }

    /// <summary>The default locale of <paramref name="site"/>, else its site's, else the first site's, else <c>en</c>.</summary>
    public static string DefaultLocale(SchemaManifest schema, string? site)
    {
        var found = site is not null ? schema.Sites.FirstOrDefault(s => s.Id == site) : null;
        return found?.DefaultLocale ?? schema.Sites.FirstOrDefault()?.DefaultLocale ?? "en";
    }

    /// <summary>The step's locale, or the site's default when it names none.</summary>
    public static string LocaleOf(string? stepLocale, string defaultLocale) => stepLocale ?? defaultLocale;

    /// <summary>The locale a writer writes <paramref name="field"/> in: null for an invariant field.</summary>
    public string? Locale(ManifestType type, ManifestField field, string? stepLocale, string defaultLocale) =>
        HasLocalized(type) && field.Localized ? LocaleOf(stepLocale, defaultLocale) : null;

    public bool HasLocalized(ManifestType type)
    {
        _localized ??= new(ReferenceEqualityComparer.Instance);
        if (_localized.TryGetValue(type, out var known))
        {
            return known;
        }
        var localized = type.Fields.Any(f => f.Localized);
        _localized[type] = localized;
        return localized;
    }

    public IReadOnlyList<ManifestField> LocalizedFields(ManifestType type, IReadOnlySet<string>? excludeComputed = null) =>
        [.. type.Fields.Where(f => f.Localized && excludeComputed?.Contains(f.Key) != true)];

    public IReadOnlySet<string> LocalizedKeys(ManifestType type) =>
        type.Fields.Any(f => f.Localized)
            ? type.Fields.Where(f => f.Localized).Select(f => f.Key).ToFrozenSet(StringComparer.Ordinal)
            : EmptyComputed;

    /// <summary>A field by its current key, or an earlier key through <c>RenamedFrom</c>; a computed value's whole key is no field's.</summary>
    public static ManifestField? Field(IReadOnlyList<ManifestField> fields, string name, IReadOnlyCollection<string>? computed = null)
    {
        if (Current(fields, name) is { } field)
        {
            return field;
        }
        return computed?.Contains(name) == true ? null : fields.FirstOrDefault(f => f.RenamedFrom?.Contains(name) == true);
    }

    public static ManifestField? Current(IReadOnlyList<ManifestField> fields, string name) =>
        fields.FirstOrDefault(f => f.Key == name);

    /// <summary>Every field a name may name, current or earlier, for walking a value that can be either.</summary>
    public static List<ManifestField> Named(IEnumerable<ManifestField> fields, string name) =>
        [.. fields.Where(f => f.Key == name || f.RenamedFrom?.Contains(name) == true)];

    /// <summary>A key's field, head and canonical path inside the field, cached per type instance.</summary>
    public Key? ReadKey(ManifestType type, string key)
    {
        _keys ??= new(ReferenceEqualityComparer.Instance);
        if (!_keys.TryGetValue(type, out var typeKeys))
        {
            _keys[type] = typeKeys = new(StringComparer.Ordinal);
        }
        if (typeKeys.TryGetValue(key, out var known))
        {
            return known;
        }
        var end = key.IndexOfAny(['.', '[']);
        var head = end < 0 ? key : key[..end];
        var field = Field(type.Fields, head, end < 0 ? Computed(type) : null);
        var path = end < 0 ? null : key[head.Length..];
        var result = field is null ? null : new Key(field, key, head, path is null ? null : CanonicalPath(field, path));
        typeKeys[key] = result;
        return result;
    }

    /// <summary>A patch path's segments, as <c>Drafts.Parse</c> reads one: <c>.name</c> or <c>[k:KEY]</c>; null for another form.</summary>
    public static List<Segment>? ParsePath(string path)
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

    /// <summary>The field definitions a path key names, as far as the walk in <c>PlanMerge</c> can tell.</summary>
    public List<ManifestField> FieldsAt(IEnumerable<ManifestField> fields, string key)
    {
        var end = key.IndexOfAny(['.', '[']);
        var found = Named(fields, end < 0 ? key : key[..end]);
        foreach (var segment in end < 0 ? [] : ParsePath(key[end..]) ?? [])
        {
            if (segment.Field is { } name)
            {
                found = Named(found.SelectMany(InnerFields), name);
            }
        }
        return found;
    }

    /// <summary>The fields a field's value holds, for walking unknown parts of a plan.</summary>
    public IEnumerable<ManifestField> InnerFields(ManifestField field) => field.Kind switch
    {
        "object" or "objects" => ObjectFields(field.Object) ?? [],
        "component" or "components" => (field.Components is { Count: > 0 } allowed
            ? allowed.Select(key => Type(key)).OfType<ManifestType>()
            : _schema.Types.Where(t => t.Kind == "component")).SelectMany(t => t.Fields),
        _ => [],
    };

    /// <summary>What a field left out of a create step, a component or an object is when the plan is applied.</summary>
    public static JsonNode? Fill(ManifestField field) =>
        field.Default is { } d && d.ValueKind != JsonValueKind.Null ? JsonNode.Parse(d.GetRawText()) : Lists.Contains(field.Kind) ? new JsonArray() : null;

    public static bool IsEmpty(JsonNode? node) => node switch
    {
        null => true,
        JsonValue v => v.GetValueKind() is JsonValueKind.False or JsonValueKind.Null || (v.GetValueKind() == JsonValueKind.String && v.GetValue<string>().Length == 0),
        JsonArray a => a.Count == 0,
        JsonObject o => o.All(p => IsEmpty(p.Value)),
        _ => false,
    };

    /// <summary>Whether a value is exactly what applying fills in for <paramref name="field"/>.</summary>
    public static bool IsExactDefault(JsonNode? value, ManifestField field) => JsonNode.DeepEquals(value, Fill(field));

    /// <summary>Whether a plan value is the field's default: rich text null, or equal to the fill with null and an empty list equal.</summary>
    public static bool IsDefault(ManifestField field, JsonNode? value) =>
        (value is null && field.Kind == "richText") || DefaultEqual(value, Fill(field));

    public static bool DefaultEqual(JsonNode? a, JsonNode? b)
    {
        static bool IsNull(JsonNode? n) => n is null || n is JsonValue v && v.GetValueKind() == JsonValueKind.Null;
        if (IsNull(a) || IsNull(b))
        {
            return (IsNull(a) && (IsNull(b) || b is JsonArray { Count: 0 })) || (IsNull(b) && a is JsonArray { Count: 0 });
        }
        if (a is JsonObject ao && b is JsonObject bo)
        {
            foreach (var (name, value) in ao)
            {
                if (!bo.TryGetPropertyValue(name, out var other) ? !IsNull(value) : !DefaultEqual(value, other))
                {
                    return false;
                }
            }
            foreach (var (name, value) in bo)
            {
                if (!IsNull(value) && !ao.ContainsKey(name))
                {
                    return false;
                }
            }
            return true;
        }
        if (a is JsonArray aa && b is JsonArray ba)
        {
            return aa.Count == ba.Count && Enumerable.Range(0, aa.Count).All(i => DefaultEqual(aa[i], ba[i]));
        }
        return JsonNode.DeepEquals(a, b);
    }

    /// <summary>Whether a host value is the field's declared default (or null), without filling lists or ignoring null parts.</summary>
    public static bool IsDeclaredDefault(ManifestField? field, JsonNode? value)
    {
        if (field is null)
        {
            return false;
        }
        var fallback = field.Default is { } d && d.ValueKind != JsonValueKind.Null ? JsonNode.Parse(d.GetRawText()) : null;
        return JsonNode.DeepEquals(value, fallback);
    }

    /// <summary>The keyed entries of a writer's target, in the target's order, skipping its directives when it has them.</summary>
    public IEnumerable<(Key Key, JsonNode? Value)> Entries(ManifestType type, Writer writer, bool skipDirectives = true)
    {
        foreach (var (name, value) in writer.Target)
        {
            if (skipDirectives && writer.Directives && name is "$asset" or "type")
            {
                continue;
            }
            if (ReadKey(type, name) is { } key)
            {
                yield return (key, value);
            }
        }
    }

    /// <summary>The keyed entry at a target index, or null for a directive or unknown key.</summary>
    public (Key Key, JsonNode? Value)? EntryAt(ManifestType type, Writer writer, int index)
    {
        var (name, value) = writer.Target.GetAt(index);
        if (writer.Directives && name is "$asset" or "type")
        {
            return null;
        }
        return ReadKey(type, name) is { } key ? (key, value) : null;
    }

    /// <summary>The first name in order that is a whole key of <paramref name="field"/>.</summary>
    public Key? FirstWholeKey(ManifestType type, IEnumerable<string> names, ManifestField field)
    {
        foreach (var name in names)
        {
            if (ReadKey(type, name) is { Whole: true } key && key.Field.Key == field.Key)
            {
                return key;
            }
        }
        return null;
    }

    /// <summary>
    /// A writer's writes of a field in a locale, in applying's order: raw top-level key groups in first-appearance order,
    /// and within a group outer paths first, stable at equal depth. Keys <paramref name="applies"/> refuses are skipped.
    /// </summary>
    public List<Write> Writes(ManifestType type, string defaultLocale, Writer writer, ManifestField field, string? fieldLocale,
        Func<Key, bool>? applies = null)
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
            if (ReadKey(type, name) is { } key && key.Field.Key == field.Key
                && Locale(type, key.Field, writer.StepLocale, defaultLocale) == fieldLocale && (applies is null || applies(key)))
            {
                raw.Add(new Write(writer, key, value, key.Depth, order));
            }
            order++;
        }
        if (raw.Count == 0)
        {
            return raw;
        }
        var groups = raw.Select(w => w.Key.Head).Distinct(StringComparer.Ordinal)
            .Select((head, i) => (head, i)).ToDictionary(p => p.head, p => p.i, StringComparer.Ordinal);
        return [.. raw.OrderBy(w => groups[w.Key.Head]).ThenBy(w => w.Depth).ThenBy(w => w.Order)];
    }

    /// <summary>Whether a writer writes <paramref name="field"/> in <paramref name="locale"/>.</summary>
    public bool WritesField(ManifestType type, string defaultLocale, Writer writer, ManifestField field, string? locale)
    {
        foreach (var (key, _) in Entries(type, writer))
        {
            if (key.Field.Key == field.Key && Locale(type, key.Field, writer.StepLocale, defaultLocale) == locale)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>The last whole write of a field in a locale, as the target lists it.</summary>
    public (Key Key, JsonNode? Value)? FindWhole(ManifestType type, string defaultLocale, Writer writer, ManifestField field, string? locale)
    {
        (Key Key, JsonNode? Value)? found = null;
        foreach (var (key, value) in Entries(type, writer))
        {
            if (key.Whole && key.Field.Key == field.Key && Locale(type, key.Field, writer.StepLocale, defaultLocale) == locale)
            {
                found = (key, value);
            }
        }
        return found;
    }

    /// <summary>The current child field of an object field.</summary>
    public ManifestField? ObjectField(ManifestField field, string name) =>
        field.Object is null ? null : ObjectFields(field.Object) is { } fields ? Current(fields, name) : null;

    /// <summary>The current child field of a component or an object-list item.</summary>
    public ManifestField? ItemField(ManifestField field, JsonObject item, string name)
    {
        if (field.Kind == "objects")
        {
            return ObjectFields(field.Object) is { } objectFields ? Current(objectFields, name) : null;
        }
        return Text(item["type"]) is { } typeName && TypeFields(typeName) is { } typeFields ? Current(typeFields, name) : null;
    }

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;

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
            if (Field(definitions, name) is not { } child)
            {
                return path;
            }
            builder.Append('.').Append(child.Key);
            current = child;
            itemFields = null;
        }
        return builder.ToString();
    }
}
