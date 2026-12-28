using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Aronia.Cli.Content;
using Aronia.Cli.Host;
using Aronia.Cli.Manifest;

namespace Aronia.Cli.Plans;

/// <summary>
/// Writes an exported value back into a plan's syntax. One rule holds at every level: <c>Same</c> compares the stored
/// value with <see cref="Expand"/> of the plan's node, directives resolved and absent equal to null, and returns the
/// plan's node untouched; otherwise <c>Map</c> goes one level down with the matching parts of the plan's node, and what
/// has no plan part is written as before.
/// </summary>
internal sealed partial class PlanValueMapper
{
    private readonly SchemaManifest _schema;
    private readonly string _folder;
    private readonly string _display;
    private readonly PlanLinks _links;
    private readonly Dictionary<string, List<JsonObject>> _assetValues;
    private readonly IReadOnlyDictionary<JsonObject, string?> _assetValueLocales;
    private readonly Dictionary<JsonObject, List<string>> _assetIds;
    private readonly Dictionary<string, List<string>> _assetIdsByDirective = new(StringComparer.Ordinal);
    private readonly HashSet<JsonNode> _referenceNodes;
    private readonly Dictionary<string, List<string>> _fileShas;
    private readonly Func<string, string> _idOfKey;
    private readonly Dictionary<string, string> _keyOf;
    private readonly Connection _connection;
    private readonly HashSet<string> _sharedTextFiles;
    private readonly FileBatch? _files;
    private readonly PlanValues _values;
    private readonly Dictionary<JsonNode, JsonNode> _origin = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<JsonNode> _storedRefs = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<JsonNode, JsonNode> _stored = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<JsonNode> _defaults = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<JsonNode> _fieldObjects = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<JsonNode> _json = new(ReferenceEqualityComparer.Instance);
    private readonly List<string> _texts = [];
    private readonly List<(string Path, string Text)> _pendingWrites = [];

    // Merging compares with the files as they are; the check after it needs them as they will be.
    private bool _readPendingWrites;
    private readonly Dictionary<string, (JsonNode Doc, string? Markdown)> _textSlots = new(StringComparer.Ordinal);
    private string? _locale;

    private static readonly string[] TimeFormats = ["HH:mm", "HH:mm:ss", "HH:mm:ss.FFFFFFF"];
    private static readonly ManifestField RefField = new() { Kind = "ref" };

    /// <summary>Creates the mapper for one plan folder and its keys, assets and file hashes.</summary>
    public PlanValueMapper(SchemaManifest schema, string folder, string display, PlanLinks links, Dictionary<string, List<JsonObject>> assetValues,
        IReadOnlyDictionary<JsonObject, string?> assetValueLocales, Dictionary<JsonObject, List<string>> assetIds, HashSet<JsonNode> referenceNodes, Dictionary<string, List<string>> fileShas,
        Func<string, string> idOfKey, Dictionary<string, string> keyOf, Connection connection, HashSet<string> sharedTextFiles, FileBatch? files = null)
    {
        _schema = schema;
        _folder = folder;
        _display = display;
        _links = links;
        _assetValues = assetValues;
        _assetValueLocales = assetValueLocales;
        _assetIds = assetIds;
        foreach (var (node, ids) in assetIds)
        {
            if (node is JsonObject o && o["$asset"] is { } directive)
            {
                _assetIdsByDirective.TryAdd(directive.ToJsonString(), ids);
            }
        }
        _referenceNodes = referenceNodes;
        _fileShas = fileShas;
        _idOfKey = idOfKey;
        _keyOf = keyOf;
        _connection = connection;
        _sharedTextFiles = sharedTextFiles;
        _files = files;
        _values = new PlanValues(schema);
    }

    /// <summary>Whether the plan has a key for <paramref name="id"/>.</summary>
    public bool HasKey(string id) => _keyOf.ContainsKey(id);

    /// <summary>The text files written by this run, relative to the plan folder.</summary>
    public List<string> Texts => _texts;

    /// <summary>The text files to write, with their full paths, after the plan file is written.</summary>
    public List<(string Path, string Text)> TextWrites => _pendingWrites;

    /// <summary>Whether applying the plan's node gives the stored value, by the same rule <see cref="MapField"/> compares with.</summary>
    public bool Same(JsonNode? stored, JsonNode? before, bool beforePresent, ManifestField? field)
    {
        _origin.Clear(); _storedRefs.Clear(); _stored.Clear(); _defaults.Clear(); _fieldObjects.Clear(); _json.Clear();
        var expanded = before is null ? null : Expand(before, field, fromPlan: true, record: true);
        var normalizedStored = Expand(stored, field, fromPlan: false, record: false);
        var richText = field?.Kind == "richText" && normalizedStored is JsonObject storedDoc && Text(storedDoc["type"]) == "doc";
        return beforePresent && !richText && Equal(normalizedStored, expanded);
    }

    /// <summary>
    /// Whether a value, the plan's or with <paramref name="fromPlan"/> false the host's, is what the field has when nothing
    /// is written. Rich text counts by its document, a text file by what this run writes to it.
    /// </summary>
    public bool IsDefault(JsonNode? node, ManifestField field, bool fromPlan = true)
    {
        _json.Clear();
        _readPendingWrites = true;
        try
        {
            var value = Expand(node, field, fromPlan, record: false);
            if (value is null && field.Kind == "richText")
            {
                return true;
            }
            var fill = Expand(PlanValues.Fill(field), field, !fromPlan, record: false);
            return fromPlan ? Equal(fill, value) : Equal(value, fill);
        }
        finally
        {
            _readPendingWrites = false;
        }
    }

    /// <summary>Expands the plan's node and maps the stored value to it, then shapes the result in the plan's form.</summary>
    public JsonNode? MapField(JsonNode? stored, JsonNode? before, bool beforePresent, ManifestField? field, string where, string? locale = null)
    {
        _locale = locale;
        _origin.Clear(); _storedRefs.Clear(); _stored.Clear(); _defaults.Clear(); _fieldObjects.Clear(); _json.Clear();
        var expanded = before is null ? null : Expand(before, field, fromPlan: true, record: true);
        var normalizedStored = Expand(stored, field, fromPlan: false, record: false);
        var richText = field?.Kind == "richText" && normalizedStored is JsonObject storedDoc && Text(storedDoc["type"]) == "doc";
        if (beforePresent && !richText && Equal(normalizedStored, expanded)) return before?.DeepClone();
        var mapped = richText ? MapRichTextField((JsonObject)normalizedStored!, expanded, before, field!, where)
            : !beforePresent ? WriteMain(normalizedStored)
            : MapValue(normalizedStored, expanded);
        return _values.Shape(mapped, before, field);
    }

    // Step 1: the value applying the plan's node would store, with the plan node each made node came from.
    private JsonNode? Expand(JsonNode? node, ManifestField? field, bool fromPlan, bool record)
    {
        if (node is null)
        {
            return null;
        }
        if (field?.Kind == "json")
        {
            var copy = node.DeepClone();
            _json.Add(copy);
            return fromPlan ? Record(copy, node, true, record) : copy;
        }
        if (field is not null && node is JsonValue)
        {
            return Scalar(node, field.Kind, field.Enum, fromPlan, record);
        }
        if (field?.Kind is "list" or "refs" && node is JsonArray items)
        {
            var item = field.Kind == "refs" ? RefField
                : field.Item is { } defined ? new ManifestField { Kind = defined.Kind, Format = defined.Format, Enum = defined.Enum } : null;
            var result = new JsonArray([.. items.Select(value => Expand(value, item, fromPlan, record))]);
            return fromPlan ? Record(result, node, true, record) : result;
        }
        if (node is JsonObject obj)
        {
            if (fromPlan && obj.ContainsKey("$asset"))
            {
                if (!_assetIds.TryGetValue(obj, out var ids) && obj["$asset"] is { } directive)
                {
                    _assetIdsByDirective.TryGetValue(directive.ToJsonString(), out ids);
                }
                return ids is { Count: > 0 }
                    ? Record(JsonValue.Create(ids[^1])!, obj, true, record)
                    : NormalizeGeneric(obj, fromPlan, record);
            }
            if (fromPlan && Text(obj["$key"]) is { } key)
            {
                return Record(JsonValue.Create(_idOfKey(key))!, obj, true, record);
            }
            if (fromPlan && field?.Kind is ("ref" or "asset") && Text(obj["id"]) is { } referenceId)
                return Record(JsonValue.Create(Guid.TryParse(referenceId, out var guid) ? guid.ToString() : referenceId)!, obj, true, record);
            if (obj.ContainsKey("$blob"))
            {
                return Blob(obj, fromPlan, record);
            }
            if (fromPlan && obj.Count == 1 && Text(obj["$markdown"]) is { } markdown)
            {
                return ParseMarkdown(Source(markdown, html: false), field) is { } parsed
                    ? Record(NormalizeDoc(parsed, fromPlan, false), obj, true, record)
                    : NormalizeGeneric(obj, fromPlan, record);
            }
            if (fromPlan && obj.Count == 1 && Text(obj["$html"]) is { } html)
            {
                return ParseHtml(Source(html, html: true), field) is { } parsed
                    ? Record(NormalizeDoc(parsed, fromPlan, false), obj, true, record)
                    : NormalizeGeneric(obj, fromPlan, record);
            }
            switch (field?.Kind)
            {
                case "richText" when Text(obj["type"]) == "doc":
                    return NormalizeDoc(obj, fromPlan, record);
                case "component":
                    return NormalizeEnvelope(obj, TypeFields(Text(obj["type"])), fromPlan, record, true);
                case "object":
                    return NormalizeFields(obj, ObjectFields(field.Object), fromPlan, record);
                case "link" when IsLinkLike(obj):
                    return NormalizeLink(obj, fromPlan, record);
                case "blob":
                    return NormalizeBlob(obj, fromPlan, record);
            }
        }
        if (field?.Kind is "components" or "objects" && node is JsonArray array)
        {
            var component = field.Kind == "components";
            var result = new JsonArray([.. array.Select(item => item is JsonObject obj
                ? NormalizeEnvelope(obj, component ? TypeFields(Text(obj["type"])) : ObjectFields(field.Object), fromPlan, record, component)
                : Expand(item, null, fromPlan, record))]);
            return fromPlan ? Record(result, array, true, record) : result;
        }
        return NormalizeGeneric(node, fromPlan, record);
    }

    private JsonNode Scalar(JsonNode node, string kind, string? enumName, bool fromPlan, bool record)
    {
        var value = (JsonValue)node;
        JsonNode? normalized = null;
        switch (kind)
        {
            case "text" or "slug":
                if (value.GetValueKind() == JsonValueKind.String && value.GetValue<string>() is var text)
                {
                    var unmarked = Stega.Unmark(text);
                    if (unmarked != text)
                    {
                        normalized = JsonValue.Create(unmarked);
                    }
                }
                break;
            case "time":
                if (value.GetValueKind() == JsonValueKind.String)
                {
                    normalized = NormalizeTime(value.GetValue<string>());
                }
                break;
            case "instant":
                if (value.GetValueKind() == JsonValueKind.String)
                {
                    normalized = NormalizeInstant(value.GetValue<string>());
                }
                break;
            case "decimal":
                if (value.GetValueKind() is JsonValueKind.String or JsonValueKind.Number)
                {
                    normalized = NormalizeDecimal(value);
                }
                break;
            case "enum":
                if (value.GetValueKind() == JsonValueKind.String)
                {
                    normalized = NormalizeEnum(enumName, value.GetValue<string>());
                }
                break;
            case "ref" or "asset":
                if (value.GetValueKind() == JsonValueKind.String)
                {
                    normalized = NormalizeGuid(value.GetValue<string>());
                }
                break;
        }
        if (normalized is not null && !JsonNode.DeepEquals(normalized, node))
        {
            if (fromPlan)
            {
                Record(normalized, node, true, record);
            }
            return normalized;
        }
        return NormalizeGeneric(node, fromPlan, record);
    }

    private static JsonNode? NormalizeTime(string text) =>
        TimeOnly.TryParseExact(text, TimeFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
            ? JsonValue.Create(time.Ticks % TimeSpan.TicksPerSecond == 0
                ? time.ToString("HH':'mm':'ss", CultureInfo.InvariantCulture)
                : time.ToString("HH':'mm':'ss'.'FFFFFFF", CultureInfo.InvariantCulture))
            : null;

    private static JsonNode? NormalizeInstant(string text)
    {
        if (!(text.EndsWith('Z') || text.EndsWith('z') || HasOffset(text)) || !text.Contains('T', StringComparison.OrdinalIgnoreCase)
            || !DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var instant))
        {
            return null;
        }
        var utc = instant.UtcDateTime;
        return JsonValue.Create(utc.ToString(utc.Ticks % TimeSpan.TicksPerSecond == 0
            ? "yyyy'-'MM'-'dd'T'HH':'mm':'ss'Z'"
            : "yyyy'-'MM'-'dd'T'HH':'mm':'ss'.'FFFFFFF'Z'", CultureInfo.InvariantCulture));
    }

    private static bool HasOffset(string text) =>
        text.Length >= 6 && text[^6] is '+' or '-' && text[^3] == ':'
        && char.IsAsciiDigit(text[^5]) && char.IsAsciiDigit(text[^4]) && char.IsAsciiDigit(text[^2]) && char.IsAsciiDigit(text[^1]);

    private static JsonNode? NormalizeDecimal(JsonValue value)
    {
        var written = value.GetValueKind() == JsonValueKind.String;
        var text = written ? value.GetValue<string>() : value.ToJsonString();
        return (!written || DecimalText().IsMatch(text)) && decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            ? JsonValue.Create(number.ToString("0.############################", CultureInfo.InvariantCulture))
            : null;
    }

    // What the host accepts as a decimal's text (FieldValues in Aronia.Core).
    [GeneratedRegex(@"^-?(?:0|[1-9][0-9]*)(?:\.[0-9]+)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex DecimalText();

    private JsonNode? NormalizeEnum(string? name, string value)
    {
        if (name is null || _schema.Enums?.FirstOrDefault(e => e.Name == name) is not { } definition
            || definition.Values.Contains(value) || definition.RenamedFrom is null)
        {
            return null;
        }
        foreach (var (canonical, earlier) in definition.RenamedFrom)
        {
            if (earlier.Contains(value))
            {
                return JsonValue.Create(canonical);
            }
        }
        return null;
    }

    private static JsonNode? NormalizeGuid(string value) =>
        Guid.TryParse(value, out var id) && id.ToString() != value ? JsonValue.Create(id.ToString()) : null;

    private JsonNode NormalizeBlob(JsonObject obj, bool fromPlan, bool record)
    {
        var result = new JsonObject();
        foreach (var (name, value) in obj)
        {
            if (value is null || value is JsonValue nullValue && nullValue.GetValueKind() == JsonValueKind.Null)
            {
                continue;
            }
            if (name == "sha256" && value is JsonValue sha && sha.GetValueKind() == JsonValueKind.String
                && sha.GetValue<string>() is var original && original.ToLowerInvariant() is var lower && lower != original)
            {
                var normalized = JsonValue.Create(lower)!;
                if (fromPlan)
                {
                    Record(normalized, value, true, record);
                }
                result[name] = normalized;
            }
            else
            {
                result[name] = Expand(value, null, fromPlan, record);
            }
        }
        return Record(result, obj, fromPlan, record);
    }

    private JsonNode NormalizeGeneric(JsonNode node, bool fromPlan, bool record)
    {
        if (node is JsonValue value)
        {
            var copy = value.DeepClone();
            if (!fromPlan && _referenceNodes.Contains(node))
            {
                _storedRefs.Add(copy);
            }
            return Record(copy, node, fromPlan, record);
        }
        if (node is JsonObject link && IsLinkLike(link))
        {
            return NormalizeLink(link, fromPlan, record);
        }
        if (node is JsonObject obj)
        {
            var result = new JsonObject();
            foreach (var (name, child) in obj)
            {
                if (child is not null && Expand(child, null, fromPlan, record) is { } expanded)
                {
                    result[name] = expanded;
                }
            }
            return Record(result, obj, fromPlan, record);
        }
        return Record(new JsonArray([.. ((JsonArray)node).Select(item => Expand(item, null, fromPlan, record))]), node, fromPlan, record);
    }

    private JsonObject NormalizeLink(JsonObject link, bool fromPlan, bool record)
    {
        var result = new JsonObject();
        foreach (var (name, value) in link)
        {
            if (name is "url" or "locale" || value is null)
            {
                continue;
            }
            var expanded = name == "ref" && fromPlan && value is JsonObject referenceObject && Text(referenceObject["id"]) is not null
                ? Expand(referenceObject, RefField, fromPlan, record)
                : Expand(value, null, fromPlan, record);
            if (name == "href" && expanded is JsonValue hrefValue && hrefValue.GetValueKind() == JsonValueKind.String)
            {
                var original = hrefValue.GetValue<string>();
                var text = Stega.Unmark(original);
                if (text != original)
                {
                    var normalized = JsonValue.Create(text)!;
                    if (fromPlan)
                    {
                        Record(normalized, value, true, record);
                    }
                    expanded = normalized;
                }
            }
            if (name is "anchor" or "query" && expanded is JsonValue part && part.GetValueKind() == JsonValueKind.String)
            {
                var original = part.GetValue<string>();
                var text = Stega.Unmark(original).TrimStart(name == "anchor" ? '#' : '?');
                if (text.Length == 0)
                {
                    continue;
                }
                if (text != original)
                {
                    var normalized = JsonValue.Create(text)!;
                    if (fromPlan)
                    {
                        Record(normalized, value, true, record);
                    }
                    expanded = normalized;
                }
            }
            if (name == "ref" && expanded is not null)
            {
                if (expanded is JsonObject reference && Text(reference["id"]) is { } id)
                {
                    var idNode = JsonValue.Create(Guid.TryParse(id, out var target) ? target.ToString() : id)!;
                    if (fromPlan)
                    {
                        Record(idNode, value, true, record);
                    }
                    else
                    {
                        _storedRefs.Add(idNode);
                    }
                    expanded = idNode;
                }
                else if (expanded is JsonValue refText && refText.GetValueKind() == JsonValueKind.String
                    && NormalizeGuid(refText.GetValue<string>()) is { } canonical)
                {
                    if (fromPlan)
                    {
                        Record(canonical, value, true, record);
                    }
                    expanded = canonical;
                }
                if (!fromPlan)
                {
                    _storedRefs.Add(expanded);
                }
            }
            if (expanded is not null)
            {
                result[name] = expanded;
            }
        }
        return (JsonObject)Record(result, link, fromPlan, record);
    }

    private JsonObject NormalizeEnvelope(JsonObject item, List<ManifestField>? fields, bool fromPlan, bool record, bool component)
    {
        var result = new JsonObject();
        var typeName = component ? "type" : "componentType";
        var typeValue = component ? item["type"] : item["componentType"];
        if (typeValue is not null)
        {
            result[typeName] = NormalizeGeneric(typeValue, fromPlan, record);
        }
        if (item["key"] is { } key && key is not null)
        {
            result["key"] = NormalizeGeneric(key, fromPlan, record);
        }
        JsonNode? shared = (item["sys"] as JsonObject)?["ref"] ?? item["ref"];
        if (shared is not null)
        {
            if (Expand(shared, null, fromPlan, record) is { } expandedShared)
            {
                if (expandedShared is JsonValue sharedText && sharedText.GetValueKind() == JsonValueKind.String
                    && NormalizeGuid(sharedText.GetValue<string>()) is { } canonical)
                {
                    if (fromPlan)
                    {
                        Record(canonical, shared, true, record);
                    }
                    expandedShared = canonical;
                }
                result["sys"] = new JsonObject { ["ref"] = expandedShared };
            }
            return (JsonObject)Record(result, item, fromPlan, record);
        }
        var source = item["fields"] as JsonObject;
        if (!component && item["body"] is { } body && fields?.FirstOrDefault(f => f.Kind == "richText") is { } target
            && !(source?.ContainsKey(target.Key) == true))
        {
            source = source is null ? new JsonObject() : (JsonObject)source.DeepClone();
            source[target.Key] = body.DeepClone();
        }
        result["fields"] = NormalizeFields(source, fields, fromPlan, record);
        foreach (var (name, value) in item)
        {
            if (name is not ("key" or "type" or "componentType" or "fields" or "body" or "ref" or "sys") && value is not null
                && Expand(value, null, fromPlan, record) is { } expanded)
            {
                result[name] = expanded;
            }
        }
        return (JsonObject)Record(result, item, fromPlan, record);
    }

    private JsonObject NormalizeFields(JsonObject? source, List<ManifestField>? fields, bool fromPlan, bool record)
    {
        var result = new JsonObject();
        if (fromPlan)
        {
            _fieldObjects.Add(result);
        }
        var known = new HashSet<string>(StringComparer.Ordinal);
        if (source is not null)
        {
            foreach (var (name, value) in source)
            {
                var field = fields?.FirstOrDefault(f => f.Key == name);
                var key = field?.Key ?? name;
                if (field is not null)
                {
                    known.Add(key);
                }
                if (value is null)
                {
                    if (fromPlan)
                    {
                        result[key] = null;
                    }
                    continue;
                }
                if (Expand(value, field, fromPlan, record) is { } expanded)
                {
                    result[key] = expanded;
                }
            }
        }
        if (fields is not null)
        {
            foreach (var field in fields)
            {
                if (!known.Contains(field.Key) && PlanValues.Fill(field) is { } fill && Expand(fill, field, fromPlan, false) is { } expanded)
                {
                    if (fromPlan)
                    {
                        _defaults.Add(expanded);
                    }
                    result[field.Key] = expanded;
                }
            }
        }
        return source is null ? result : (JsonObject)Record(result, source, fromPlan, record);
    }

    private JsonObject NormalizeDoc(JsonObject doc, bool fromPlan, bool record)
    {
        var result = new JsonObject();
        foreach (var (name, value) in doc)
        {
            if (value is null)
            {
                continue;
            }
            if (name == "content" && value is JsonArray content)
            {
                var blocks = new JsonArray();
                foreach (var item in content)
                {
                    if (item is JsonObject node && Text(node["type"]) == "component" && node["attrs"] is JsonObject attrs
                        && Text(attrs["componentType"]) is { } componentType)
                    {
                        var component = new JsonObject();
                        foreach (var (part, partValue) in node)
                        {
                            if (partValue is null)
                            {
                                continue;
                            }
                            component[part] = part == "attrs"
                                ? NormalizeEnvelope(attrs, TypeFields(componentType), fromPlan, record, false)
                                : Expand(partValue, null, fromPlan, record);
                        }
                        blocks.Add(Record(component, node, fromPlan, record));
                    }
                    else
                    {
                        blocks.Add(Expand(item, null, fromPlan, record));
                    }
                }
                result[name] = blocks;
            }
            else
            {
                result[name] = Expand(value, null, fromPlan, record);
            }
        }
        return (JsonObject)Record(result, doc, fromPlan, record);
    }

    private JsonNode Blob(JsonObject obj, bool fromPlan, bool record)
    {
        var reference = Text(obj["$blob"]);
        if (reference is null || reference.Length < 2 || reference[0] != '@')
        {
            return NormalizeGeneric(obj, fromPlan, record);
        }
        var path = PathOf(reference);
        var shas = fromPlan && _fileShas.TryGetValue(reference, out var known) && known.Count > 0
            ? known
            : LocalSha(_files?.StagedPath(path) ?? path) is { } sha ? [sha] : null;
        if (shas is null)
        {
            return NormalizeGeneric(obj, fromPlan, record);
        }
        var result = new JsonObject
        {
            ["sha256"] = fromPlan ? shas[^1] : shas[0],
            ["name"] = Text(obj["name"]) ?? Path.GetFileName(path),
        };
        foreach (var (name, value) in obj)
        {
            if (name is ("$blob" or "name") || value is null || value is JsonValue nullValue && nullValue.GetValueKind() == JsonValueKind.Null)
            {
                continue;
            }
            if (Expand(value, null, fromPlan, false) is { } expanded)
            {
                result[name] = expanded;
            }
        }
        Record(result, obj, fromPlan, record);
        if (!fromPlan) _stored[result] = obj;
        return result;
    }

    // Step 2: stored and expanded are plain JSON trees in the applied form.
    private JsonNode? MapValue(JsonNode? stored, JsonNode? expanded, bool sameShape = true)
    {
        if (Equal(stored, expanded))
            return expanded is not null && _origin.TryGetValue(expanded, out var origin) ? MergeHostKeys(origin, stored) : expanded?.DeepClone();
        if ((stored is not null && _json.Contains(stored)) || (expanded is not null && _json.Contains(expanded)))
            return WriteMain(stored);
        if (expanded is not null && _origin.TryGetValue(expanded, out var source) && source is JsonObject directive
            && (directive.ContainsKey("$markdown") || directive.ContainsKey("$html") || directive.ContainsKey("$blob")))
        {
            return WriteMain(stored);
        }
        if (expanded is JsonObject planObj && stored is JsonObject storedObj)
        {
            var result = new JsonObject();
            var done = new HashSet<string>(StringComparer.Ordinal);
            var objectShape = sameShape && SameShape(planObj, storedObj);
            foreach (var (name, planValue) in planObj)
            {
                done.Add(name);
                storedObj.TryGetPropertyValue(name, out var storedValue);
                if (storedValue is null)
                {
                    if (planValue is null && objectShape)
                    {
                        result[name] = null;
                    }
                    continue;
                }
                if (Equal(storedValue, planValue))
                {
                    if (planValue is null)
                    {
                        result[name] = null;
                    }
                    else if (!_defaults.Contains(planValue))
                    {
                        result[name] = MapValue(storedValue, planValue, objectShape);
                    }
                    else if (!_fieldObjects.Contains(planObj))
                    {
                        result[name] = WriteMain(storedValue);
                    }
                    continue;
                }
                result[name] = planValue is not null && _defaults.Contains(planValue) ? WriteMain(storedValue) : MapValue(storedValue, planValue, objectShape);
            }
            foreach (var (name, storedValue) in storedObj)
            {
                if (!done.Contains(name))
                {
                    result[name] = WriteMain(storedValue);
                }
            }
            return result;
        }
        if (expanded is JsonArray planArray && stored is JsonArray storedArray)
        {
            return MapArray(storedArray, planArray, sameShape);
        }
        return WriteMain(stored);
    }

    private JsonArray MapArray(JsonArray stored, JsonArray plan, bool sameShape)
    {
        var match = Pair(stored, plan);
        return new JsonArray([.. stored.Select((item, i) => match[i] >= 0 ? MapValue(item, plan[match[i]], sameShape) : WriteMain(item))]);
    }

    private int[] Pair(JsonArray stored, JsonArray plan)
    {
        var n = stored.Count;
        var m = plan.Count;
        var match = new int[n];
        Array.Fill(match, -1);
        var used = new bool[m];
        var sk = new (string? Key, string? Type)[n];
        var pk = new (string? Key, string? Type)[m];
        var st = new string[n];
        var pt = new string[m];
        for (var i = 0; i < n; i++)
        {
            sk[i] = KeyType(stored[i]);
            st[i] = ItemText(stored[i]);
        }
        for (var i = 0; i < m; i++)
        {
            pk[i] = KeyType(plan[i]);
            pt[i] = ItemText(plan[i]);
        }
        var planKeys = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (var j = 0; j < m; j++)
        {
            if (pk[j].Key is { } key)
            {
                if (!planKeys.TryGetValue(key, out var list))
                {
                    planKeys[key] = list = [];
                }
                list.Add(j);
            }
        }
        for (var i = 0; i < n; i++)
        {
            if (sk[i].Key is { } key && planKeys.TryGetValue(key, out var list) && Nearest(i, list, used) is var best and >= 0)
            {
                match[i] = best;
                used[best] = true;
            }
        }
        var planTexts = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (var j = 0; j < m; j++)
        {
            if (!used[j])
            {
                if (!planTexts.TryGetValue(pt[j], out var list))
                {
                    planTexts[pt[j]] = list = [];
                }
                list.Add(j);
            }
        }
        var pairs = new List<(int Stored, int Plan, int Distance)>();
        for (var i = 0; i < n && pairs.Count <= 200_000; i++)
        {
            if (match[i] < 0 && planTexts.TryGetValue(st[i], out var list))
            {
                foreach (var j in list)
                {
                    if (!used[j] && pairs.Count <= 200_000)
                    {
                        pairs.Add((i, j, Math.Abs(i - j)));
                    }
                }
            }
        }
        if (pairs.Count <= 200_000)
        {
            pairs.Sort((a, b) => a.Distance != b.Distance
                ? a.Distance.CompareTo(b.Distance)
                : a.Stored != b.Stored
                    ? a.Stored.CompareTo(b.Stored)
                    : a.Plan.CompareTo(b.Plan));
            foreach (var (i, j, _) in pairs)
            {
                if (match[i] < 0 && !used[j])
                {
                    match[i] = j;
                    used[j] = true;
                }
            }
        }
        else
        {
            for (var i = 0; i < n; i++)
            {
                if (match[i] < 0 && planTexts.TryGetValue(st[i], out var list) && Nearest(i, list, used) is var best and >= 0)
                {
                    match[i] = best;
                    used[best] = true;
                }
            }
        }
        var leftS = Enumerable.Range(0, n).Where(i => match[i] < 0).ToList();
        var leftP = Enumerable.Range(0, m).Where(j => !used[j]).ToList();
        if (leftS.Count > 0 && leftP.Count > 0 && !(leftS.Count > 100 && leftP.Count > 100))
        {
            var byType = new List<(int Stored, int Plan, int Equal, int Distance)>();
            foreach (var i in leftS)
            {
                foreach (var j in leftP)
                {
                    if (sk[i].Type == pk[j].Type)
                    {
                        byType.Add((i, j, EqualProperties(stored[i], plan[j]), Math.Abs(i - j)));
                    }
                }
            }
            byType.Sort((a, b) => b.Equal != a.Equal
                ? b.Equal.CompareTo(a.Equal)
                : a.Distance != b.Distance
                    ? a.Distance.CompareTo(b.Distance)
                    : a.Stored != b.Stored
                        ? a.Stored.CompareTo(b.Stored)
                        : a.Plan.CompareTo(b.Plan));
            foreach (var (i, j, _, _) in byType)
            {
                if (match[i] < 0 && !used[j])
                {
                    match[i] = j;
                    used[j] = true;
                }
            }
        }
        for (var i = 0; i < n && i < m; i++)
        {
            if (match[i] < 0 && !used[i])
            {
                match[i] = i;
                used[i] = true;
            }
        }
        return match;
    }

    private static int Nearest(int index, List<int> candidates, bool[] used)
    {
        var best = -1;
        foreach (var j in candidates)
        {
            if (!used[j] && (best < 0 || Math.Abs(index - j) < Math.Abs(index - best)
                || (Math.Abs(index - j) == Math.Abs(index - best) && j < best)))
            {
                best = j;
            }
        }
        return best;
    }

    private static (string? Key, string? Type) KeyType(JsonNode? item)
    {
        if (item is not JsonObject obj)
        {
            return (null, item?.GetValueKind().ToString());
        }
        if (obj["attrs"] is JsonObject attrs && Text(attrs["componentType"]) is { } richType)
        {
            return (Text(attrs["key"]), richType);
        }
        return obj["fields"] is JsonObject
            ? (Text(obj["key"]), Text(obj["type"]) ?? "object")
            : (Text(obj["key"]), Text(obj["type"]));
    }

    private static int EqualProperties(JsonNode? stored, JsonNode? plan)
    {
        var before = Properties(stored);
        return Properties(plan).Count(p => before.TryGetPropertyValue(p.Key, out var other) && JsonNode.DeepEquals(p.Value, other));
    }

    private static JsonObject Properties(JsonNode? item)
    {
        if (item is not JsonObject obj)
        {
            return [];
        }
        if (obj["attrs"] is JsonObject attrs && attrs["fields"] is JsonObject richFields)
        {
            return richFields;
        }
        if (obj["fields"] is JsonObject fields)
        {
            return fields;
        }
        var result = new JsonObject();
        foreach (var (name, value) in obj)
        {
            if (name is not ("key" or "type"))
            {
                result[name] = value?.DeepClone();
            }
        }
        return result;
    }

    private static string ItemText(JsonNode? item)
    {
        if (item is not JsonObject obj)
        {
            return Sorted(item);
        }
        var copy = (JsonObject)obj.DeepClone();
        copy.Remove("key");
        if (copy["attrs"] is JsonObject attrs)
        {
            attrs.Remove("key");
        }
        return Sorted(copy);
    }

    private static string Sorted(JsonNode? node)
    {
        var builder = new StringBuilder();
        Append(node, builder);
        return builder.ToString();

        static void Append(JsonNode? value, StringBuilder builder)
        {
            if (value is JsonObject obj)
            {
                builder.Append('{');
                var first = true;
                foreach (var (name, child) in obj.OrderBy(p => p.Key, StringComparer.Ordinal))
                {
                    if (!first)
                    {
                        builder.Append(',');
                    }
                    first = false;
                    builder.Append(JsonValue.Create(name)!.ToJsonString()).Append(':');
                    Append(child, builder);
                }
                builder.Append('}');
            }
            else if (value is JsonArray array)
            {
                builder.Append('[');
                for (var i = 0; i < array.Count; i++)
                {
                    if (i > 0)
                    {
                        builder.Append(',');
                    }
                    Append(array[i], builder);
                }
                builder.Append(']');
            }
            else
            {
                builder.Append(value?.ToJsonString() ?? "null");
            }
        }
    }

    private bool Equal(JsonNode? stored, JsonNode? plan)
    {
        if ((stored is not null && _json.Contains(stored)) || (plan is not null && _json.Contains(plan)))
            return JsonNode.DeepEquals(stored, plan);
        if (stored is null || plan is null)
            return (stored is null && (plan is null || plan is JsonArray { Count: 0 })) || (plan is null && stored is JsonArray { Count: 0 });
        if (stored is JsonObject storedObj && plan is JsonObject planObj)
        {
            var ignoreKey = LooksLikeItem(planObj) && !planObj.ContainsKey("key") && storedObj.ContainsKey("key");
            foreach (var (name, value) in planObj)
            {
                if (ignoreKey && name == "key")
                {
                    continue;
                }
                if (!storedObj.TryGetPropertyValue(name, out var other) ? value is not null : !Equal(other, value))
                {
                    return false;
                }
            }
            foreach (var (name, value) in storedObj)
            {
                if (value is not null && !(ignoreKey && name == "key") && !planObj.ContainsKey(name))
                {
                    return false;
                }
            }
            return true;
        }
        if (stored is JsonArray storedArray && plan is JsonArray planArray)
        {
            return storedArray.Count == planArray.Count && Enumerable.Range(0, storedArray.Count).All(i => Equal(storedArray[i], planArray[i]));
        }
        return JsonNode.DeepEquals(stored, plan);
    }

    private static bool LooksLikeItem(JsonObject obj) =>
        (obj["fields"] is JsonObject || (obj["sys"] is JsonObject sys && sys["ref"] is not null))
        && (obj.ContainsKey("type") || obj.ContainsKey("componentType") || obj.All(p => p.Key is "key" or "fields" or "sys"));

    private static bool SameShape(JsonObject plan, JsonObject stored)
    {
        if (IsLinkLike(plan) || IsLinkLike(stored))
        {
            return IsLinkLike(plan) && IsLinkLike(stored) && Text(plan["kind"]) == Text(stored["kind"]);
        }
        if (Text(plan["type"]) == "component" && plan["attrs"] is JsonObject planAttrs
            && Text(stored["type"]) == "component" && stored["attrs"] is JsonObject storedAttrs)
        {
            return Text(planAttrs["componentType"]) == Text(storedAttrs["componentType"]);
        }
        if (plan["fields"] is JsonObject && stored["fields"] is JsonObject && (Text(plan["type"]) is not null || Text(stored["type"]) is not null))
        {
            return Text(plan["type"]) == Text(stored["type"]);
        }
        return true;
    }

    private static JsonNode MergeHostKeys(JsonNode origin, JsonNode? stored)
    {
        if (stored is JsonObject storedObj && origin is JsonObject planObj)
        {
            var result = new JsonObject();
            foreach (var (name, value) in planObj)
            {
                result[name] = value is not null && storedObj.TryGetPropertyValue(name, out var other) && other is not null
                    ? MergeHostKeys(value, other)
                    : value?.DeepClone();
            }
            if (LooksLikeItem(planObj) && !planObj.ContainsKey("key") && storedObj["key"] is { } key)
            {
                result["key"] = key.DeepClone();
            }
            return result;
        }
        return stored is JsonArray storedArray && origin is JsonArray planArray && planArray.Count == storedArray.Count
            ? new JsonArray([.. planArray.Select((item, i) => item is null ? null : MergeHostKeys(item, storedArray[i]))])
            : origin.DeepClone();
    }

    private JsonNode? WriteMain(JsonNode? stored)
    {
        if (stored is null)
        {
            return null;
        }
        if (_stored.TryGetValue(stored, out var raw)) return raw.DeepClone();
        if (stored is JsonValue value && value.TryGetValue<string>(out var id)
            && (_referenceNodes.Contains(value) || _storedRefs.Contains(value)))
        {
            if (_assetValues.TryGetValue(id, out var uses) && uses.Count > 0)
            {
                var copy = uses[0].DeepClone();
                if (_locale is not null && copy is JsonObject assetValue
                    && _assetValueLocales.TryGetValue(uses[0], out var sourceLocale))
                {
                    StripOtherLocales(assetValue, sourceLocale, _locale);
                }
                return copy;
            }
            return _keyOf.TryGetValue(id, out var key) ? new JsonObject { ["$key"] = key } : JsonValue.Create(id);
        }
        if (stored is JsonObject obj)
        {
            return new JsonObject(obj.Select(p => KeyValuePair.Create(p.Key, WriteMain(p.Value))));
        }
        if (stored is JsonArray array)
        {
            return new JsonArray([.. array.Select(WriteMain)]);
        }
        return stored.DeepClone();
    }

    /// <summary>
    /// Removes from a copied <c>$asset</c> value the fields that are localized when it is written in another locale than the
    /// value it was copied from: the fields describe the image in that value's locale, not the step's.
    /// </summary>
    private void StripOtherLocales(JsonObject value, string? sourceLocale, string targetLocale)
    {
        var defaultLocale = _schema.Sites.FirstOrDefault()?.DefaultLocale ?? "en";
        if (string.Equals(sourceLocale ?? defaultLocale, targetLocale, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        var typeKey = Text(value["type"]) ?? "image";
        var type = _schema.Types.FirstOrDefault(t => t.Key == typeKey);
        if (type is null)
        {
            return;
        }
        var computed = type.Computed is { Count: > 0 } list ? new HashSet<string>(list.Select(c => c.Key), StringComparer.Ordinal) : null;
        foreach (var name in value.Select(p => p.Key).ToList())
        {
            if (name is "$asset" or "type")
            {
                continue;
            }
            var end = name.IndexOfAny(['.', '[']);
            var head = end < 0 ? name : name[..end];
            var field = type.Fields.FirstOrDefault(f => f.Key == head)
                ?? (end < 0 && computed?.Contains(head) == true ? null : type.Fields.FirstOrDefault(f => f.RenamedFrom?.Contains(head) == true));
            if (field?.Localized == true)
            {
                value.Remove(name);
            }
        }
    }

    private JsonNode? MapRichTextField(JsonObject storedDoc, JsonNode? expanded, JsonNode? before, ManifestField field, string where)
    {
        if (before is null)
        {
            return MarkdownFor(storedDoc, field) is { } added
                ? new JsonObject { ["$markdown"] = added }
                : WriteMain(storedDoc);
        }
        if (Equal(storedDoc, expanded))
        {
            if (before is JsonObject file && file.Count == 1 && Text(file["$markdown"]) is { } reference && PlanFile.IsFileReference(reference))
            {
                return Claim(reference, storedDoc, MarkdownFor(storedDoc, field), where, file, field);
            }
            return before.DeepClone();
        }
        if (KeepsJson(before))
        {
            return MapValue(storedDoc, expanded) ?? WriteMain(storedDoc);
        }
        if (MarkdownFor(storedDoc, field) is { } markdown)
        {
            return before is JsonObject file2 && file2.Count == 1
                && Text(file2["$markdown"]) is { } ref2 && PlanFile.IsFileReference(ref2)
                ? Claim(ref2, storedDoc, markdown, where, file2, field)
                : new JsonObject { ["$markdown"] = markdown };
        }
        return before is JsonObject planDoc && IsDoc(planDoc)
            ? MapValue(storedDoc, expanded) ?? WriteMain(storedDoc)
            : WriteMain(storedDoc);
    }

    private JsonNode? Claim(string reference, JsonObject storedDoc, string? markdown, string where, JsonObject before, ManifestField field)
    {
        var path = PathOf(reference);
        var key = Path.GetFullPath(path);
        if (_sharedTextFiles.Contains(key))
        {
            var current = ReadReference(reference);
            if (current is not null && MarkdownReadsBack(current, storedDoc, field))
            {
                return before.DeepClone();
            }
            var changed = markdown ?? MarkdownFor(storedDoc, field);
            _connection.Output.Warnings.Add(
                $"The text file '{reference}' is named by values that say different things, so the value at {where} was written inline.");
            return changed is not null
                ? new JsonObject { ["$markdown"] = changed }
                : WriteMain(storedDoc);
        }
        if (!_textSlots.TryGetValue(key, out var slot))
        {
            _textSlots[key] = (storedDoc, markdown);
            var current = ReadReference(reference);
            if (markdown is not null && (current is null || !MarkdownReadsBack(current, storedDoc, field)))
            {
                _pendingWrites.Add((path, markdown + "\n"));
                _texts.Add(reference[1..]);
            }
            return before.DeepClone();
        }
        if (JsonNode.DeepEquals(slot.Doc, storedDoc))
        {
            return before.DeepClone();
        }
        var inline = markdown ?? MarkdownFor(storedDoc, field);
        _connection.Output.Warnings.Add(
            $"The text file '{reference}' is named by values that say different things, so the value at {where} was written inline.");
        return inline is not null
            ? new JsonObject { ["$markdown"] = inline }
            : WriteMain(storedDoc);
    }

    private string? MarkdownFor(JsonObject doc, ManifestField? field)
    {
        string markdown;
        try
        {
            markdown = MarkdownWriter.Write(doc, new MarkdownWriteOptions { InternalLinksAsRefs = true, KeyOf = _links.KeyOf });
        }
        catch (MarkdownTooLargeException)
        {
            return null;
        }
        return MarkdownReadsBack(markdown, doc, field) ? markdown : null;
    }

    private bool MarkdownReadsBack(string markdown, JsonObject doc, ManifestField? field)
    {
        var parsed = ParseMarkdown(markdown, field);
        return parsed is not null && Equal(doc, Expand(parsed, field, fromPlan: true, record: false));
    }

    private static bool KeepsJson(JsonNode? before) =>
        before is JsonObject value
        && !(value.Count == 1 && value.ContainsKey("$markdown"))
        && Walk(value).OfType<JsonObject>().Any(o => o.ContainsKey("$asset"));

    private static bool IsDoc(JsonObject obj) => Text(obj["type"]) == "doc";

    private static bool IsLinkLike(JsonObject obj) =>
        Text(obj["kind"]) is "external" or "internal"
        && (obj.ContainsKey("href") || obj.ContainsKey("ref") || obj.ContainsKey("url")
            || obj.ContainsKey("anchor") || obj.ContainsKey("query"));

    private JsonObject? ParseMarkdown(string? markdown, ManifestField? field)
    {
        if (markdown is null || markdown.Length > Markdown.MaxLength)
        {
            return null;
        }
        MarkdownResult parsed;
        try
        {
            parsed = Markdown.ToRichText(markdown, keys: key => _links.IdOf(key));
        }
        catch (MarkdownTooLargeException)
        {
            return null;
        }
        if (parsed.Unsupported.Contains("keyLink") || !AllowedBy(parsed.Document, field))
        {
            return null;
        }
        foreach (var node in (parsed.Document["content"] as JsonArray ?? []).OfType<JsonObject>().Where(n => Text(n["type"]) == "component"))
        {
            if (node["attrs"] is not JsonObject attrs || Text(attrs["componentType"]) is not { } componentType
                || field?.Components?.Contains(componentType) != true)
            {
                return null;
            }
            if (attrs["body"] is not { } body)
            {
                continue;
            }
            var type = _schema.Types.FirstOrDefault(t => t.Key == componentType);
            if (type?.Fields.FirstOrDefault(f => f.Kind == "richText" && !f.Retired) is not { } target)
            {
                return null;
            }
            if (body is JsonObject bodyDoc && !AllowedBy(bodyDoc, target))
            {
                return null;
            }
            if (attrs["fields"] is not JsonObject fields)
            {
                fields = [];
                attrs["fields"] = fields;
            }
            if (fields.ContainsKey(target.Key))
            {
                return null;
            }
            attrs.Remove("body");
            fields[target.Key] = body;
        }
        return parsed.Document;
    }

    private static bool AllowedBy(JsonObject doc, ManifestField? field)
    {
        if (field?.Allow is not { } allow)
        {
            return true;
        }
        bool AllowedNode(JsonNode? node)
        {
            if (node is not JsonObject obj)
            {
                return true;
            }
            if (Text(obj["type"]) is { } type && type is not ("doc" or "text" or "listItem" or "tableRow" or "tableHeader" or "tableCell" or "component")
                && allow.Nodes?.Contains(type) != true)
            {
                return false;
            }
            if (obj["marks"] is JsonArray marks && marks.OfType<JsonObject>().Any(m => Text(m["type"]) is { } mark && allow.Marks?.Contains(mark) != true))
            {
                return false;
            }
            return obj["content"] is not JsonArray content || content.All(AllowedNode);
        }
        return AllowedNode(doc);
    }

    private static JsonObject? ParseHtml(string? html, ManifestField? field)
    {
        if (html is null || html.Length > Html.MaxLength)
        {
            return null;
        }
        try
        {
            var allow = field?.Allow is { } declared ? new HtmlAllow(declared.Nodes, declared.Marks) : null;
            // The conversion leaves out most of what the field doesn't allow, but not paragraphs.
            var document = Html.ToRichText(html, allow: allow).Document;
            return AllowedBy(document, field) ? document : null;
        }
        catch (HtmlTooLargeException)
        {
            return null;
        }
    }

    private string? Source(string value, bool html) =>
        (html ? PlanFile.IsHtmlFileReference(value) : PlanFile.IsFileReference(value)) ? ReadReference(value) : value;

    private string? ReadReference(string reference)
    {
        if (_readPendingWrites && _pendingWrites.Count > 0)
        {
            var target = Path.GetFullPath(PathOf(reference));
            if (_pendingWrites.FirstOrDefault(w => Path.GetFullPath(w.Path) == target).Text is { } pending)
            {
                return pending;
            }
        }
        try
        {
            var path = PlanFile.ResolveReference(reference, _folder, _display);
            return File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8) : null;
        }
        catch (CliProblemException)
        {
            return null;
        }
    }

    private string PathOf(string reference)
    {
        try
        {
            return PlanFile.ResolveReference(reference, _folder, _display);
        }
        catch (CliProblemException e) when (e.Problem.Reason == "fileNotFound")
        {
            return Path.GetFullPath(Path.Combine(_folder, reference[1..].Replace('\\', Path.DirectorySeparatorChar)));
        }
    }

    private static string? LocalSha(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return Convert.ToHexStringLower(SHA256.HashData(stream));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private List<ManifestField>? TypeFields(string? key) =>
        key is null ? null : _schema.Types.FirstOrDefault(t => t.Key == key)?.Fields;

    private List<ManifestField>? ObjectFields(string? name) =>
        name is null ? null : _schema.Objects?.FirstOrDefault(o => o.Name == name)?.Fields;

    private JsonNode Record(JsonNode result, JsonNode original, bool fromPlan, bool record)
    {
        if (fromPlan && record)
        {
            _origin[result] = original;
        }
        return result;
    }

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;

    private static IEnumerable<JsonNode> Walk(JsonNode? node)
    {
        var pending = new Stack<JsonNode?>([node]);
        while (pending.TryPop(out var current))
        {
            if (current is JsonObject obj)
            {
                yield return obj;
                foreach (var (_, child) in obj)
                {
                    pending.Push(child);
                }
            }
            else if (current is JsonArray array)
            {
                foreach (var child in array)
                {
                    pending.Push(child);
                }
            }
            else if (current is JsonValue value)
            {
                yield return value;
            }
        }
    }
}
