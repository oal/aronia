using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Cli.Content;
using Aronia.Cli.Host;
using Aronia.Cli.Manifest;

namespace Aronia.Cli.Plans;

internal sealed class PlanValueMapper
{
    private const string EnvelopeMarker = "\0envelope";
    private const string KeylessMarker = "\0keyless";

    private enum CanonMode { Plan, Stored, MarkdownPlan }

    private enum ArrayKind { Component, Object, RichDoc, Plain }

    private enum ItemKind { Component, Object, RichComponent, Plain }

    private sealed record ItemInfo(string? Key, string? Type, ItemKind Kind, JsonObject? Fields, List<ManifestField>? FieldsMeta);

    private sealed record ItemMatch(JsonNode? Before, bool Lends);

    private sealed class TextSlot
    {
        public required string Path { get; init; }
        public required JsonNode? DocCanonical { get; init; }
        public string? Markdown { get; init; }
    }

    private static readonly HashSet<string> ListKinds = new(StringComparer.Ordinal) { "components", "refs", "objects", "list" };

    private readonly SchemaManifest _schema;
    private readonly string _folder;
    private readonly string _display;
    private readonly PlanLinks _links;
    private readonly Dictionary<string, List<JsonObject>> _assetValues;
    private readonly Dictionary<JsonObject, List<string>> _assetIds;
    private readonly HashSet<JsonNode> _referenceNodes;
    private readonly Dictionary<string, List<string>> _fileShas;
    private readonly Func<string, string> _idOfKey;
    private readonly Dictionary<string, string> _keyOf;
    private readonly Connection _connection;
    private readonly HashSet<JsonNode> _containsTextFile;

    private readonly List<string> _texts = [];
    private readonly List<(string Path, string Text)> _pendingWrites = [];
    private readonly Dictionary<string, TextSlot> _textSlots = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> _fileTexts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> _localHashes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, JsonObject?> _parsedMarkdown = new(StringComparer.Ordinal);
    private readonly Dictionary<string, JsonObject?> _parsedHtml = new(StringComparer.Ordinal);

    private readonly Dictionary<JsonNode, JsonNode?> _canonPlan = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<JsonNode, JsonNode?> _canonStored = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<JsonNode, JsonNode?> _canonMarkdown = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<JsonNode, (string Text, bool Keyless)> _fpPlanField = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<JsonNode, (string Text, bool Keyless)> _fpPlanItem = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<JsonNode, string> _fpStoredField = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<JsonNode, string> _fpStoredNoKeyField = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<JsonNode, string> _fpStoredItem = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<JsonNode, string> _fpStoredNoKeyItem = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<JsonNode, Dictionary<string, string>> _fieldFpPlan = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<JsonNode, Dictionary<string, string>> _fieldFpStored = new(ReferenceEqualityComparer.Instance);

    public PlanValueMapper(SchemaManifest schema, string folder, string display, PlanLinks links, Dictionary<string, List<JsonObject>> assetValues,
        Dictionary<JsonObject, List<string>> assetIds, HashSet<JsonNode> referenceNodes, Dictionary<string, List<string>> fileShas,
        Func<string, string> idOfKey, Dictionary<string, string> keyOf, Connection connection, HashSet<JsonNode> containsTextFile)
    {
        _schema = schema;
        _folder = folder;
        _display = display;
        _links = links;
        _assetValues = assetValues;
        _assetIds = assetIds;
        _referenceNodes = referenceNodes;
        _fileShas = fileShas;
        _idOfKey = idOfKey;
        _keyOf = keyOf;
        _connection = connection;
        _containsTextFile = containsTextFile;
    }

    public List<string> Texts => _texts;

    public void FlushTextFiles()
    {
        foreach (var (path, text) in _pendingWrites)
        {
            File.WriteAllText(path, text, new UTF8Encoding(false));
        }
    }

    public JsonNode? MapField(JsonNode? stored, JsonNode? before, ManifestField? field, bool lendFiles, string where) =>
        MapValue(stored, before, field, lendFiles, topLevelRichText: true, where);

    private List<ManifestField>? TypeFields(string? key) =>
        key is null ? null : _schema.Types.FirstOrDefault(t => t.Key == key)?.Fields;

    private List<ManifestField>? ObjectFields(string? name) =>
        name is null ? null : _schema.Objects?.FirstOrDefault(o => o.Name == name)?.Fields;

    private static JsonNode? Fill(ManifestField field) =>
        field.Default is { } d && d.ValueKind != JsonValueKind.Null ? JsonNode.Parse(d.GetRawText()) : ListKinds.Contains(field.Kind) ? new JsonArray() : null;

    private static JsonObject MakeObject(IEnumerable<KeyValuePair<string, JsonNode?>> pairs)
    {
        var result = new JsonObject();
        foreach (var (key, value) in pairs.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (value is not null)
            {
                result[key] = value;
            }
        }
        return result;
    }

    private static JsonObject MakeObject(SortedDictionary<string, JsonNode?> props) => MakeObject((IEnumerable<KeyValuePair<string, JsonNode?>>)props);

    private bool ContainsTextFile(JsonNode? node) => node is not null && _containsTextFile.Contains(node);

    private static JsonNode? Clone(JsonNode? node) => node?.DeepClone();

    private Dictionary<JsonNode, JsonNode?> CanonCache(CanonMode mode) => mode switch
    {
        CanonMode.Plan => _canonPlan,
        CanonMode.Stored => _canonStored,
        _ => _canonMarkdown,
    };

    private JsonNode? Cached(JsonNode? node, CanonMode mode, Func<JsonNode?> compute)
    {
        if (node is null)
        {
            return null;
        }
        var cache = CanonCache(mode);
        if (cache.TryGetValue(node, out var cached))
        {
            return cached?.DeepClone();
        }
        var result = compute();
        cache[node] = result;
        return result;
    }

    private JsonNode? CanonField(JsonNode? node, CanonMode mode, ManifestField? field) =>
        Cached(node, mode, () => CanonFieldCore(node, mode, field));

    private JsonNode? CanonItem(JsonNode? node, CanonMode mode, ArrayKind kind, ManifestField? parentField) =>
        Cached(node, mode, () => CanonItemCore(node, mode, kind, parentField));

    private JsonNode? CanonPlainItem(JsonNode? node, CanonMode mode) =>
        Cached(node, mode, () => CanonNode(node, mode));

    private JsonNode? CanonDoc(JsonObject doc, CanonMode mode) =>
        Cached(doc, mode, () => CanonDocCore(doc, mode));

    private JsonNode? CanonDocItem(JsonNode? node, CanonMode mode) =>
        Cached(node, mode, () => node is JsonObject o && IsRichComponentNode(o) ? CanonRichComponent(o, mode) : CanonNode(node, mode));

    private JsonNode? CanonFieldCore(JsonNode? node, CanonMode mode, ManifestField? field)
    {
        if (node is null)
        {
            return null;
        }
        if (node is JsonObject directive && TryDirective(directive, mode, out var fromDirective))
        {
            return fromDirective;
        }
        switch (field?.Kind)
        {
            case "richText":
                if (node is JsonObject doc && IsRichTextDoc(doc))
                {
                    return CanonDocCore(doc, mode);
                }
                return CanonNode(node, mode);
            case "component":
                if (node is JsonObject component)
                {
                    return CanonItemCore(component, mode, ArrayKind.Component, field);
                }
                return CanonNode(node, mode);
            case "components":
                if (node is JsonArray components)
                {
                    return new JsonArray([.. components.Select(item => item is JsonObject component ? CanonItem(component, mode, ArrayKind.Component, field) : CanonNode(item, mode))]);
                }
                return CanonNode(node, mode);
            case "object":
                if (node is JsonObject obj && ObjectFields(field.Object) is { } objectFields)
                {
                    return CanonFields(obj, mode, objectFields);
                }
                return CanonNode(node, mode);
            case "objects":
                if (node is JsonArray objects)
                {
                    return new JsonArray([.. objects.Select(item => item is JsonObject obj ? CanonItem(obj, mode, ArrayKind.Object, field) : CanonNode(item, mode))]);
                }
                return CanonNode(node, mode);
            case "link":
                if (node is JsonObject link && IsLinkLike(link))
                {
                    return CanonLink(link, mode);
                }
                return CanonNode(node, mode);
            default:
                return CanonNode(node, mode);
        }
    }

    private JsonNode? CanonItemCore(JsonNode? node, CanonMode mode, ArrayKind kind, ManifestField? parentField)
    {
        if (node is not JsonObject item)
        {
            return CanonNode(node, mode);
        }
        switch (kind)
        {
            case ArrayKind.Component:
                return CanonEnvelope(item, mode, TypeFields(Text(item["type"])));
            case ArrayKind.Object:
                return CanonEnvelope(item, mode, ObjectFields(parentField?.Object));
            case ArrayKind.RichDoc:
                return IsRichComponentNode(item) ? CanonRichComponent(item, mode) : CanonNode(item, mode);
            default:
                return CanonNode(item, mode);
        }
    }

    private JsonObject CanonEnvelope(JsonObject item, CanonMode mode, List<ManifestField>? fields)
    {
        var props = new SortedDictionary<string, JsonNode?>(StringComparer.Ordinal) { [EnvelopeMarker] = JsonValue.Create(true) };
        if (item.TryGetPropertyValue("key", out var keyValue) && keyValue is not null && CanonNode(keyValue, mode) is { } canonicalKey)
        {
            props["key"] = canonicalKey;
        }
        if (mode == CanonMode.MarkdownPlan && !props.ContainsKey("key"))
        {
            props[KeylessMarker] = JsonValue.Create(true);
        }
        if (item.TryGetPropertyValue("type", out var typeValue) && typeValue is not null && CanonNode(typeValue, mode) is { } canonicalType)
        {
            props["type"] = canonicalType;
        }
        JsonNode? shared = item["ref"];
        if (shared is null && item["sys"] is JsonObject sys)
        {
            shared = sys["ref"];
        }
        if (shared is not null && CanonNode(shared, mode) is { } canonicalShared)
        {
            props["sys"] = MakeObject([KeyValuePair.Create<string, JsonNode?>("ref", canonicalShared)]);
        }
        if (shared is null && (item.ContainsKey("fields") || fields is not null || item.TryGetPropertyValue("fields", out _)))
        {
            props["fields"] = CanonFields(item["fields"] as JsonObject, mode, fields);
        }
        foreach (var (name, value) in item)
        {
            if (name is "key" or "type" or "fields" or "ref" or "sys" || value is null)
            {
                continue;
            }
            if (CanonNode(value, mode) is { } canonical)
            {
                props[name] = canonical;
            }
        }
        return MakeObject(props);
    }

    private JsonObject CanonFields(JsonObject? node, CanonMode mode, List<ManifestField>? fields)
    {
        var planSide = mode != CanonMode.Stored;
        var props = new SortedDictionary<string, JsonNode?>(StringComparer.Ordinal);
        var known = new HashSet<string>(StringComparer.Ordinal);
        if (fields is not null)
        {
            foreach (var field in fields)
            {
                known.Add(field.Key);
                JsonNode? value = null;
                var present = node is not null && node.TryGetPropertyValue(field.Key, out value) && value is not null;
                if (!present)
                {
                    if (!planSide)
                    {
                        continue;
                    }
                    value = Fill(field);
                    if (value is null)
                    {
                        continue;
                    }
                    if (CanonFieldCore(value, mode, field) is { } filled)
                    {
                        props[field.Key] = filled;
                    }
                    continue;
                }
                if (CanonField(value, mode, field) is { } canonical)
                {
                    props[field.Key] = canonical;
                }
            }
        }
        if (node is not null)
        {
            foreach (var (name, value) in node)
            {
                if (known.Contains(name) || value is null)
                {
                    continue;
                }
                if (CanonField(value, mode, null) is { } canonical)
                {
                    props[name] = canonical;
                }
            }
        }
        return MakeObject(props);
    }

    private JsonObject CanonDocCore(JsonObject doc, CanonMode mode)
    {
        var props = new SortedDictionary<string, JsonNode?>(StringComparer.Ordinal);
        foreach (var (name, value) in doc)
        {
            JsonNode? canonical = null;
            if (name == "content" && value is JsonArray content)
            {
                canonical = new JsonArray([.. content.Select(item => CanonDocItem(item, mode))]);
            }
            else if (value is not null)
            {
                canonical = CanonNode(value, mode);
            }
            if (canonical is not null)
            {
                props[name] = canonical;
            }
        }
        return MakeObject(props);
    }

    private JsonObject CanonRichComponent(JsonObject node, CanonMode mode)
    {
        var props = new SortedDictionary<string, JsonNode?>(StringComparer.Ordinal);
        foreach (var (name, value) in node)
        {
            if (value is null)
            {
                continue;
            }
            JsonNode? canonical = name == "attrs" && value is JsonObject attrs
                ? CanonRichAttrs(attrs, mode)
                : CanonNode(value, mode);
            if (canonical is not null)
            {
                props[name] = canonical;
            }
        }
        return MakeObject(props);
    }

    private JsonObject CanonRichAttrs(JsonObject attrs, CanonMode mode)
    {
        var props = new SortedDictionary<string, JsonNode?>(StringComparer.Ordinal) { [EnvelopeMarker] = JsonValue.Create(true) };
        if (attrs.TryGetPropertyValue("key", out var keyValue) && keyValue is not null && CanonNode(keyValue, mode) is { } canonicalKey)
        {
            props["key"] = canonicalKey;
        }
        if (mode == CanonMode.MarkdownPlan && !props.ContainsKey("key"))
        {
            props[KeylessMarker] = JsonValue.Create(true);
        }
        if (attrs.TryGetPropertyValue("componentType", out var typeValue) && typeValue is not null && CanonNode(typeValue, mode) is { } canonicalType)
        {
            props["componentType"] = canonicalType;
        }
        JsonNode? shared = attrs["ref"];
        if (shared is null && attrs["sys"] is JsonObject sys)
        {
            shared = sys["ref"];
        }
        if (shared is not null)
        {
            if (CanonNode(shared, mode) is { } canonicalShared)
            {
                props["sys"] = MakeObject([KeyValuePair.Create<string, JsonNode?>("ref", canonicalShared)]);
            }
        }
        else
        {
            var componentType = Text(attrs["componentType"]);
            var typeFields = TypeFields(componentType);
            var fieldsNode = attrs["fields"] as JsonObject;
            if (attrs["body"] is { } body && typeFields?.FirstOrDefault(f => f.Kind == "richText") is { } target)
            {
                var copy = fieldsNode is null ? new JsonObject() : (JsonObject)fieldsNode.DeepClone();
                if (!copy.ContainsKey(target.Key))
                {
                    copy[target.Key] = body.DeepClone();
                }
                fieldsNode = copy;
            }
            props["fields"] = CanonFields(fieldsNode, mode, typeFields);
        }
        foreach (var (name, value) in attrs)
        {
            if (name is "key" or "componentType" or "fields" or "body" or "ref" or "sys" || value is null)
            {
                continue;
            }
            if (CanonNode(value, mode) is { } canonical)
            {
                props[name] = canonical;
            }
        }
        return MakeObject(props);
    }

    private static bool IsLinkLike(JsonObject obj) =>
        Text(obj["kind"]) is "external" or "internal"
        && (obj.ContainsKey("href") || obj.ContainsKey("ref") || obj.ContainsKey("url") || obj.ContainsKey("anchor") || obj.ContainsKey("query"));

    private JsonObject CanonLink(JsonObject link, CanonMode mode)
    {
        var props = new SortedDictionary<string, JsonNode?>(StringComparer.Ordinal);
        foreach (var (name, value) in link)
        {
            if (name is "url" or "locale" || value is null)
            {
                continue;
            }
            var raw = name == "ref" && value is JsonObject reference && reference["id"] is { } referenceId ? referenceId : value;
            if (CanonNode(raw, mode) is { } canonical)
            {
                props[name] = canonical;
            }
        }
        return MakeObject(props);
    }

    private JsonNode? CanonNode(JsonNode? node, CanonMode mode)
    {
        switch (node)
        {
            case null:
                return null;
            case JsonObject obj:
            {
                if (TryDirective(obj, mode, out var directive))
                {
                    return directive;
                }
                if (IsRichTextDoc(obj))
                {
                    return CanonDocCore(obj, mode);
                }
                if (IsRichComponentNode(obj))
                {
                    return CanonRichComponent(obj, mode);
                }
                if (IsLinkLike(obj))
                {
                    return CanonLink(obj, mode);
                }
                var props = new SortedDictionary<string, JsonNode?>(StringComparer.Ordinal);
                foreach (var (name, value) in obj)
                {
                    if (value is null)
                    {
                        continue;
                    }
                    if (CanonNode(value, mode) is { } canonical)
                    {
                        props[name] = canonical;
                    }
                }
                return MakeObject(props);
            }
            case JsonArray array:
                return new JsonArray([.. array.Select(item => CanonNode(item, mode))]);
            case JsonValue value:
                return value.DeepClone();
            default:
                return null;
        }
    }

    private bool TryDirective(JsonObject obj, CanonMode mode, out JsonNode? result)
    {
        result = null;
        if (obj.ContainsKey("$asset"))
        {
            if (_assetIds.TryGetValue(obj, out var ids) && ids.Count > 0)
            {
                result = JsonValue.Create(ids[^1]);
                return true;
            }
            return false;
        }
        if (Text(obj["$key"]) is { } key)
        {
            result = JsonValue.Create(_idOfKey(key));
            return true;
        }
        if (obj.ContainsKey("$blob"))
        {
            if (TryBlobCanon(obj, mode, out result))
            {
                return true;
            }
            return false;
        }
        if (obj.Count == 1 && Text(obj["$markdown"]) is { } markdown)
        {
            var text = PlanFile.IsFileReference(markdown) ? ReadReference(markdown) : markdown;
            var parsed = text is null ? null : ParseMarkdown(text);
            result = parsed is null ? obj.DeepClone() : CanonDoc(parsed, CanonMode.MarkdownPlan);
            return true;
        }
        if (obj.Count == 1 && Text(obj["$html"]) is { } html)
        {
            var text = PlanFile.IsHtmlFileReference(html) ? ReadReference(html) : html;
            var parsed = text is null ? null : ParseHtml(text);
            result = parsed is null ? obj.DeepClone() : CanonDoc(parsed, CanonMode.MarkdownPlan);
            return true;
        }
        return false;
    }

    private bool TryBlobCanon(JsonObject obj, CanonMode mode, out JsonNode? result)
    {
        result = null;
        if (obj["$blob"] is not JsonValue blobValue || blobValue.GetValueKind() != JsonValueKind.String
            || blobValue.GetValue<string>() is not { Length: > 1 } reference || reference[0] != '@')
        {
            return false;
        }
        List<string>? shas = null;
        if (mode != CanonMode.Stored && _fileShas.TryGetValue(reference, out var knownShas))
        {
            shas = knownShas;
        }
        if (shas is null)
        {
            var path = TargetPath(reference);
            if (LocalSha(path) is { } local)
            {
                shas = [local];
            }
        }
        if (shas is null || shas.Count == 0)
        {
            return false;
        }
        var primary = mode == CanonMode.Stored ? shas[0] : shas[^1];
        var name = Text(obj["name"]);
        if (name is null)
        {
            var path = TargetPath(reference);
            name = Path.GetFileName(path);
        }
        var props = new SortedDictionary<string, JsonNode?>(StringComparer.Ordinal)
        {
            ["sha256"] = JsonValue.Create(primary),
            ["name"] = JsonValue.Create(name),
        };
        foreach (var (key, value) in obj)
        {
            if (key is "$blob" or "name" || value is null)
            {
                continue;
            }
            if (key == "focalPoint" && value is JsonObject point)
            {
                var canonicalPoint = new SortedDictionary<string, JsonNode?>(StringComparer.Ordinal);
                foreach (var (axis, coordinate) in point)
                {
                    if (coordinate is not null && CanonNode(coordinate, mode) is { } canonicalCoordinate)
                    {
                        canonicalPoint[axis] = canonicalCoordinate;
                    }
                }
                props["focalPoint"] = MakeObject(canonicalPoint);
                continue;
            }
            if (CanonNode(value, mode) is { } canonical)
            {
                props[key] = canonical;
            }
        }
        result = MakeObject(props);
        return true;
    }

    private static bool IsRichTextDoc(JsonObject obj) => Text(obj["type"]) == "doc";

    private static bool IsRichComponentNode(JsonObject obj) =>
        Text(obj["type"]) == "component" && obj["attrs"] is JsonObject attrs && Text(attrs["componentType"]) is not null;

    private static bool CanonEqual(JsonNode? plan, JsonNode? stored)
    {
        if (plan is null || stored is null)
        {
            return plan is null && stored is null;
        }
        if (plan is JsonObject planObj && stored is JsonObject storedObj)
        {
            var keyless = planObj.ContainsKey(KeylessMarker);
            var count = 0;
            foreach (var (name, value) in planObj)
            {
                if (name.StartsWith('\0') || (keyless && name == "key"))
                {
                    continue;
                }
                if (!storedObj.TryGetPropertyValue(name, out var other) || !CanonEqual(value, other))
                {
                    return false;
                }
                count++;
            }
            var storedCount = storedObj.Count(p => !p.Key.StartsWith('\0') && !(keyless && p.Key == "key"));
            return count == storedCount;
        }
        if (plan is JsonArray planArray && stored is JsonArray storedArray)
        {
            if (planArray.Count != storedArray.Count)
            {
                return false;
            }
            for (var i = 0; i < planArray.Count; i++)
            {
                if (!CanonEqual(planArray[i], storedArray[i]))
                {
                    return false;
                }
            }
            return true;
        }
        if (plan is JsonValue && stored is JsonValue)
        {
            return JsonNode.DeepEquals(plan, stored);
        }
        return false;
    }

    private static string SerializeCanon(JsonNode? node, bool skipEnvelopeKeys, out bool keyless)
    {
        var builder = new StringBuilder();
        var hasKeyless = false;
        Append(node, builder, skipEnvelopeKeys, ref hasKeyless);
        keyless = hasKeyless;
        return builder.ToString();

        static void Append(JsonNode? node, StringBuilder builder, bool skipEnvelopeKeys, ref bool hasKeyless)
        {
            switch (node)
            {
                case null:
                    builder.Append("null");
                    break;
                case JsonObject obj:
                {
                    var markerKeyless = obj.ContainsKey(KeylessMarker);
                    var envelope = obj.ContainsKey(EnvelopeMarker);
                    hasKeyless |= markerKeyless;
                    builder.Append('{');
                    var first = true;
                    foreach (var (name, value) in obj.OrderBy(p => p.Key, StringComparer.Ordinal))
                    {
                        if (name.StartsWith('\0') || (name == "key" && (markerKeyless || (skipEnvelopeKeys && envelope))))
                        {
                            continue;
                        }
                        if (!first)
                        {
                            builder.Append(',');
                        }
                        first = false;
                        builder.Append(JsonValue.Create(name)!.ToJsonString()).Append(':');
                        Append(value, builder, skipEnvelopeKeys, ref hasKeyless);
                    }
                    builder.Append('}');
                    break;
                }
                case JsonArray array:
                    builder.Append('[');
                    for (var i = 0; i < array.Count; i++)
                    {
                        if (i > 0)
                        {
                            builder.Append(',');
                        }
                        Append(array[i], builder, skipEnvelopeKeys, ref hasKeyless);
                    }
                    builder.Append(']');
                    break;
                default:
                    builder.Append(node.ToJsonString());
                    break;
            }
        }
    }

    private (string Text, bool Keyless) FingerprintPlanField(JsonNode? node, ManifestField? field)
    {
        if (node is null)
        {
            return ("null", false);
        }
        if (_fpPlanField.TryGetValue(node, out var cached))
        {
            return cached;
        }
        var canon = CanonField(node, CanonMode.Plan, field);
        var text = SerializeCanon(canon, skipEnvelopeKeys: false, out var keyless);
        _fpPlanField[node] = (text, keyless);
        return (text, keyless);
    }

    private (string Text, bool Keyless) FingerprintPlanItem(JsonNode? node, ArrayKind kind, ManifestField? parentField)
    {
        if (node is null)
        {
            return ("null", false);
        }
        if (_fpPlanItem.TryGetValue(node, out var cached))
        {
            return cached;
        }
        var canon = CanonForItem(node, CanonMode.Plan, kind, parentField);
        var text = SerializeCanon(canon, skipEnvelopeKeys: false, out var keyless);
        _fpPlanItem[node] = (text, keyless);
        return (text, keyless);
    }

    private string FingerprintStoredField(JsonNode? node, ManifestField? field, bool withKeys)
    {
        if (node is null)
        {
            return "null";
        }
        var cache = withKeys ? _fpStoredField : _fpStoredNoKeyField;
        if (cache.TryGetValue(node, out var cached))
        {
            return cached;
        }
        var canon = CanonField(node, CanonMode.Stored, field);
        var text = SerializeCanon(canon, skipEnvelopeKeys: !withKeys, out _);
        cache[node] = text;
        return text;
    }

    private string FingerprintStoredItem(JsonNode? node, ArrayKind kind, ManifestField? parentField, bool withKeys)
    {
        if (node is null)
        {
            return "null";
        }
        var cache = withKeys ? _fpStoredItem : _fpStoredNoKeyItem;
        if (cache.TryGetValue(node, out var cached))
        {
            return cached;
        }
        var canon = CanonForItem(node, CanonMode.Stored, kind, parentField);
        var text = SerializeCanon(canon, skipEnvelopeKeys: !withKeys, out _);
        cache[node] = text;
        return text;
    }

    private JsonNode? CanonForItem(JsonNode? node, CanonMode mode, ArrayKind kind, ManifestField? parentField) => kind switch
    {
        ArrayKind.Component or ArrayKind.Object => CanonItem(node, mode, kind, parentField),
        ArrayKind.RichDoc => CanonDocItem(node, mode),
        _ => CanonPlainItem(node, mode),
    };

    private bool Same(JsonNode? stored, JsonNode? before, ManifestField? field) =>
        CanonEqual(CanonField(before, CanonMode.Plan, field), CanonField(stored, CanonMode.Stored, field));

    private bool SameItem(JsonNode? stored, JsonNode? before, ArrayKind kind, ManifestField? parentField) =>
        CanonEqual(CanonForItem(before, CanonMode.Plan, kind, parentField), CanonForItem(stored, CanonMode.Stored, kind, parentField));

    private bool SameDocItem(JsonNode? stored, JsonNode? before) =>
        CanonEqual(CanonDocItem(before, CanonMode.MarkdownPlan), CanonDocItem(stored, CanonMode.Stored));

    private string? ReadReference(string reference)
    {
        string path;
        try
        {
            path = PlanFile.ResolveReference(reference, _folder, _display);
        }
        catch (CliProblemException e) when (e.Problem.Reason == "fileNotFound")
        {
            return null;
        }
        if (_fileTexts.TryGetValue(path, out var cached))
        {
            return cached;
        }
        string? text = null;
        if (File.Exists(path))
        {
            try
            {
                text = File.ReadAllText(path, Encoding.UTF8);
            }
            catch (IOException)
            {
                text = null;
            }
            catch (UnauthorizedAccessException)
            {
                text = null;
            }
        }
        _fileTexts[path] = text;
        return text;
    }

    private string TargetPath(string reference)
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

    private string? LocalSha(string path)
    {
        if (_localHashes.TryGetValue(path, out var known))
        {
            return known;
        }
        string? sha = null;
        try
        {
            using var stream = File.OpenRead(path);
            sha = Convert.ToHexStringLower(SHA256.HashData(stream));
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
        return _localHashes[path] = sha;
    }

    private JsonObject? ParseMarkdown(string markdown)
    {
        if (_parsedMarkdown.TryGetValue(markdown, out var cached))
        {
            return cached;
        }
        MarkdownResult parsed;
        try
        {
            parsed = Markdown.ToRichText(markdown, keys: key => _links.IdOf(key));
        }
        catch (MarkdownTooLargeException)
        {
            return _parsedMarkdown[markdown] = null;
        }
        if (parsed.Unsupported.Count > 0)
        {
            return _parsedMarkdown[markdown] = null;
        }
        foreach (var node in (parsed.Document["content"] as JsonArray ?? []).OfType<JsonObject>().Where(n => Text(n["type"]) == "component"))
        {
            if (node["attrs"] is not JsonObject attrs || attrs["body"] is not { } body)
            {
                continue;
            }
            var type = _schema.Types.FirstOrDefault(t => t.Key == (string?)attrs["componentType"]);
            if (type?.Fields.FirstOrDefault(f => f.Kind == "richText") is not { } target)
            {
                return _parsedMarkdown[markdown] = null;
            }
            if (attrs["fields"] is not JsonObject fields)
            {
                fields = [];
                attrs["fields"] = fields;
            }
            if (fields.ContainsKey(target.Key))
            {
                return _parsedMarkdown[markdown] = null;
            }
            attrs.Remove("body");
            fields[target.Key] = body;
        }
        return _parsedMarkdown[markdown] = parsed.Document;
    }

    private JsonObject? ParseHtml(string html)
    {
        if (_parsedHtml.TryGetValue(html, out var cached))
        {
            return cached;
        }
        HtmlResult parsed;
        try
        {
            parsed = Html.ToRichText(html);
        }
        catch (HtmlTooLargeException)
        {
            return _parsedHtml[html] = null;
        }
        return _parsedHtml[html] = parsed.Unsupported.Count == 0 ? parsed.Document : null;
    }

    private bool MarkdownReadsBack(string markdown, JsonObject storedDoc, ManifestField? field)
    {
        var parsed = ParseMarkdown(markdown);
        if (parsed is null)
        {
            return false;
        }
        return CanonEqual(CanonDoc(parsed, CanonMode.MarkdownPlan), CanonField(storedDoc, CanonMode.Stored, field));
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

    private static bool KeepsJson(JsonNode? before) =>
        before is JsonObject value && !(value.Count == 1 && value.ContainsKey("$markdown"))
        && Walk(value).OfType<JsonObject>().Any(o => o.ContainsKey("$asset"));

    private JsonNode ClaimTextFile(string fileReference, JsonObject storedDoc, string? markdown, string where, JsonNode beforeNode, ManifestField? field)
    {
        var path = TargetPath(fileReference);
        var key = Path.GetFullPath(path);
        var docCanonical = CanonField(storedDoc, CanonMode.Stored, field);
        if (!_textSlots.TryGetValue(key, out var slot))
        {
            slot = new TextSlot { Path = path, DocCanonical = docCanonical, Markdown = markdown };
            _textSlots[key] = slot;
            var current = ReadReference(fileReference);
            if (markdown is not null && (current is null || !MarkdownReadsBack(current, storedDoc, field)))
            {
                _pendingWrites.Add((path, markdown + "\n"));
                _texts.Add(fileReference[1..]);
            }
            return beforeNode.DeepClone();
        }
        if (slot.DocCanonical is not null && docCanonical is not null && CanonEqual(slot.DocCanonical, docCanonical))
        {
            return beforeNode.DeepClone();
        }
        var inline = markdown ?? MarkdownFor(storedDoc, field);
        _connection.Output.Warnings.Add($"The text file '{fileReference}' is named by values that say different things, so the value at {where} was written inline.");
        return inline is not null
            ? new JsonObject { ["$markdown"] = inline }
            : MapDoc(storedDoc, null, field, false, where);
    }

    private JsonNode? MapValue(JsonNode? stored, JsonNode? before, ManifestField? field, bool lendFiles, bool topLevelRichText, string where)
    {
        if (field?.Kind == "richText")
        {
            return MapRichTextField(stored, before, field, lendFiles, topLevelRichText, where);
        }
        if (Same(stored, before, field) && !ContainsTextFile(before))
        {
            return Clone(before);
        }
        switch (field?.Kind)
        {
            case "component":
                if (stored is JsonObject component)
                {
                    return MapEnvelopeItem(component, before, ArrayKind.Component, field, lendFiles, where);
                }
                break;
            case "components":
                if (stored is JsonArray components)
                {
                    return MapArray(components, before as JsonArray, field, ArrayKind.Component, lendFiles, where);
                }
                break;
            case "object":
                if (stored is JsonObject obj && ObjectFields(field.Object) is { } objectFields)
                {
                    return MapFieldsObject(obj, before as JsonObject, objectFields, lendFiles, where);
                }
                break;
            case "objects":
                if (stored is JsonArray objects)
                {
                    return MapArray(objects, before as JsonArray, field, ArrayKind.Object, lendFiles, where);
                }
                break;
        }
        return MapNode(stored, before, field, lendFiles, where);
    }

    private JsonNode? MapRichTextField(JsonNode? stored, JsonNode? before, ManifestField? field, bool lendFiles, bool topLevelRichText, string where)
    {
        var storedDoc = stored is JsonObject doc && IsRichTextDoc(doc) ? doc : null;
        if (storedDoc is null)
        {
            return MapNode(stored, before, field, lendFiles, where);
        }
        if (Same(stored, before, field))
        {
            if (before is JsonObject markdown && markdown.Count == 1 && Text(markdown["$markdown"]) is { } source && PlanFile.IsFileReference(source))
            {
                if (!lendFiles)
                {
                    var inline = MarkdownFor(storedDoc, field);
                    return inline is not null ? new JsonObject { ["$markdown"] = inline } : MapDoc(storedDoc, null, field, false, where);
                }
                return ClaimTextFile(source, storedDoc, MarkdownFor(storedDoc, field), where, markdown, field);
            }
            if (before is JsonObject beforeDoc && IsRichTextDoc(beforeDoc) && ContainsTextFile(beforeDoc))
            {
                return MapDoc(storedDoc, beforeDoc, field, lendFiles, where);
            }
            return Clone(before);
        }
        if (topLevelRichText)
        {
            if (KeepsJson(before))
            {
                return MapDoc(storedDoc, before as JsonObject, field, lendFiles, where);
            }
            if (MarkdownFor(storedDoc, field) is { } markdown)
            {
                if (lendFiles && before is JsonObject beforeMarkdown && beforeMarkdown.Count == 1
                    && Text(beforeMarkdown["$markdown"]) is { } source && PlanFile.IsFileReference(source))
                {
                    return ClaimTextFile(source, storedDoc, markdown, where, beforeMarkdown, field);
                }
                return new JsonObject { ["$markdown"] = markdown };
            }
            return MapDoc(storedDoc, before is JsonObject planDoc && IsRichTextDoc(planDoc) ? planDoc : null, field, lendFiles, where);
        }
        return MapDoc(storedDoc, before is JsonObject nestedDoc && IsRichTextDoc(nestedDoc) ? nestedDoc : null, field, lendFiles, where);
    }

    private JsonObject MapFieldsObject(JsonObject stored, JsonObject? before, List<ManifestField>? fields, bool lendFiles, string where)
    {
        var result = new JsonObject();
        var order = (before ?? []).Select(p => p.Key).Where(stored.ContainsKey)
            .Concat(stored.Select(p => p.Key).Where(k => before?.ContainsKey(k) != true)).ToList();
        foreach (var key in order)
        {
            var value = stored[key];
            JsonNode? beforeValue = null;
            var beforeHas = before is not null && before.TryGetPropertyValue(key, out beforeValue);
            var field = fields?.FirstOrDefault(f => f.Key == key);
            if (!beforeHas && field is not null && JsonNode.DeepEquals(value, Fill(field)))
            {
                continue;
            }
            result[key] = MapValue(value, beforeHas ? beforeValue : null, field, lendFiles, topLevelRichText: false, $"{where}.{key}");
        }
        return result;
    }

    private static List<string> OrderKeys(JsonObject stored, JsonObject? before, bool fallbackTypeKey)
    {
        var keys = new List<string>();
        if (before is not null)
        {
            foreach (var (key, _) in before)
            {
                if (stored.ContainsKey(key))
                {
                    keys.Add(key);
                }
            }
        }
        else if (fallbackTypeKey)
        {
            foreach (var key in new[] { "type", "key" })
            {
                if (stored.ContainsKey(key))
                {
                    keys.Add(key);
                }
            }
        }
        foreach (var (key, _) in stored)
        {
            if (!keys.Contains(key, StringComparer.Ordinal))
            {
                keys.Add(key);
            }
        }
        return keys;
    }

    private JsonObject MapPlainObject(JsonObject stored, JsonObject? before, ManifestField? field, bool keepAll, bool lendFiles, string where)
    {
        var result = new JsonObject();
        foreach (var key in OrderKeys(stored, before, fallbackTypeKey: false))
        {
            var value = stored[key];
            JsonNode? beforeValue = null;
            var beforeHas = before is not null && before.TryGetPropertyValue(key, out beforeValue);
            var mapped = MapValue(value, beforeHas ? beforeValue : null, null, lendFiles, topLevelRichText: false, $"{where}.{key}");
            if (!keepAll && !beforeHas && PlanValues.IsEmpty(mapped))
            {
                continue;
            }
            result[key] = mapped;
        }
        return result;
    }

    private JsonObject MapEnvelopeObject(JsonObject stored, JsonObject? before, ArrayKind kind, ManifestField? parentField, bool lendFiles, string where)
    {
        var typeKey = Text(stored["type"]) ?? Text(before?["type"]);
        var fields = kind == ArrayKind.Component ? TypeFields(typeKey) : ObjectFields(parentField?.Object);
        var result = new JsonObject();
        foreach (var key in OrderKeys(stored, before, fallbackTypeKey: true))
        {
            var value = stored[key];
            JsonNode? beforeValue = null;
            var beforeHas = before is not null && before.TryGetPropertyValue(key, out beforeValue);
            JsonNode? mapped;
            if (key == "fields" && value is JsonObject storedFields)
            {
                mapped = MapFieldsObject(storedFields, beforeHas ? beforeValue as JsonObject : null, fields, lendFiles, $"{where}.fields");
            }
            else
            {
                mapped = MapValue(value, beforeHas ? beforeValue : null, null, lendFiles, topLevelRichText: false, $"{where}.{key}");
            }
            if (!beforeHas && ((key == "fields" && mapped is JsonObject { Count: 0 }) || (key == "sys" && PlanValues.IsEmpty(mapped))))
            {
                continue;
            }
            result[key] = mapped;
        }
        return result;
    }

    private JsonNode? MapEnvelopeItem(JsonNode? stored, JsonNode? before, ArrayKind kind, ManifestField? parentField, bool lendFiles, string where)
    {
        if (stored is JsonObject storedObj)
        {
            if (before is not null && SameItem(stored, before, kind, parentField) && !ContainsTextFile(before))
            {
                return before.DeepClone();
            }
            return MapEnvelopeObject(storedObj, before as JsonObject, kind, parentField, lendFiles, where);
        }
        return MapValue(stored, before, null, lendFiles, topLevelRichText: false, where);
    }

    private JsonNode? MapArrayItem(JsonNode? stored, JsonNode? before, ArrayKind kind, ManifestField? parentField, bool lendFiles, string where)
    {
        switch (kind)
        {
            case ArrayKind.Component:
            case ArrayKind.Object:
                return MapEnvelopeItem(stored, before, kind, parentField, lendFiles, where);
            case ArrayKind.RichDoc:
                if (before is not null && SameDocItem(stored, before) && !ContainsTextFile(before))
                {
                    return before.DeepClone();
                }
                if (stored is JsonObject node && IsRichComponentNode(node))
                {
                    return MapRichComponentNode(node, before as JsonObject, lendFiles, where);
                }
                return MapValue(stored, before, null, lendFiles, topLevelRichText: false, where);
            default:
                return MapValue(stored, before, null, lendFiles, topLevelRichText: false, where);
        }
    }

    private JsonArray MapArray(JsonArray stored, JsonArray? beforeArray, ManifestField? parentField, ArrayKind kind, bool lendFiles, string where)
    {
        var matched = AssignArray(stored, beforeArray, kind, parentField);
        return new JsonArray([.. stored.Select((item, i) => MapArrayItem(item, matched[i].Before, kind, parentField, lendFiles && matched[i].Lends, $"{where}[{i}]"))]);
    }

    private JsonObject MapDoc(JsonObject storedDoc, JsonObject? beforeDoc, ManifestField? field, bool lendFiles, string where)
    {
        var result = new JsonObject();
        foreach (var key in OrderKeys(storedDoc, beforeDoc, fallbackTypeKey: false))
        {
            var value = storedDoc[key];
            JsonNode? beforeValue = null;
            var beforeHas = beforeDoc is not null && beforeDoc.TryGetPropertyValue(key, out beforeValue);
            result[key] = key == "content" && value is JsonArray content
                ? MapDocContent(content, beforeHas ? beforeValue as JsonArray : null, lendFiles, $"{where}.content")
                : MapValue(value, beforeHas ? beforeValue : null, null, lendFiles, topLevelRichText: false, $"{where}.{key}");
        }
        return result;
    }

    private JsonArray MapDocContent(JsonArray stored, JsonArray? before, bool lendFiles, string where) =>
        MapArray(stored, before, null, ArrayKind.RichDoc, lendFiles, where);

    private JsonNode? MapRichComponentNode(JsonObject stored, JsonObject? before, bool lendFiles, string where)
    {
        if (before is not null && SameDocItem(stored, before) && !ContainsTextFile(before))
        {
            return before.DeepClone();
        }
        var result = new JsonObject();
        foreach (var key in OrderKeys(stored, before, fallbackTypeKey: false))
        {
            var value = stored[key];
            JsonNode? beforeValue = null;
            var beforeHas = before is not null && before.TryGetPropertyValue(key, out beforeValue);
            result[key] = key == "attrs" && value is JsonObject attrs
                ? MapRichAttrs(attrs, beforeHas ? beforeValue as JsonObject : null, lendFiles, $"{where}.attrs")
                : MapValue(value, beforeHas ? beforeValue : null, null, lendFiles, topLevelRichText: false, $"{where}.{key}");
        }
        return result;
    }

    private JsonObject MapRichAttrs(JsonObject stored, JsonObject? before, bool lendFiles, string where)
    {
        var componentType = Text(stored["componentType"]) ?? Text(before?["componentType"]);
        var fields = TypeFields(componentType);
        var result = new JsonObject();
        foreach (var key in OrderKeys(stored, before, fallbackTypeKey: false))
        {
            var value = stored[key];
            JsonNode? beforeValue = null;
            var beforeHas = before is not null && before.TryGetPropertyValue(key, out beforeValue);
            result[key] = key == "fields" && value is JsonObject storedFields
                ? MapFieldsObject(storedFields, beforeHas ? beforeValue as JsonObject : null, fields, lendFiles, $"{where}.fields")
                : MapValue(value, beforeHas ? beforeValue : null, null, lendFiles, topLevelRichText: false, $"{where}.{key}");
        }
        return result;
    }

    private JsonNode? MapReference(string id)
    {
        if (_assetValues.TryGetValue(id, out var uses) && uses.Count > 0)
        {
            return uses[0].DeepClone();
        }
        if (_keyOf.TryGetValue(id, out var key))
        {
            return new JsonObject { ["$key"] = key };
        }
        return JsonValue.Create(id);
    }

    private JsonNode? MapNode(JsonNode? stored, JsonNode? before, ManifestField? field, bool lendFiles, string where)
    {
        switch (stored)
        {
            case null:
                return null;
            case JsonValue value:
                if (_referenceNodes.Contains(value) && value.TryGetValue<string>(out var id))
                {
                    return MapReference(id);
                }
                return value.DeepClone();
            case JsonArray array:
                return MapArray(array, before as JsonArray, field, ArrayKind.Plain, lendFiles, where);
            case JsonObject obj:
                if (IsRichTextDoc(obj))
                {
                    return MapDoc(obj, before as JsonObject, field, lendFiles, where);
                }
                if (IsRichComponentNode(obj))
                {
                    return MapRichComponentNode(obj, before as JsonObject, lendFiles, where);
                }
                var keepAll = field is null || field.Kind is "json";
                return MapPlainObject(obj, before as JsonObject, field, keepAll, lendFiles, where);
            default:
                return stored?.DeepClone();
        }
    }

    private ItemInfo DescribeItem(JsonNode? node, ArrayKind kind, ManifestField? parentField)
    {
        if (node is not JsonObject obj)
        {
            return new ItemInfo(null, null, ItemKind.Plain, null, null);
        }
        switch (kind)
        {
            case ArrayKind.Component:
            {
                var type = Text(obj["type"]);
                return new ItemInfo(Text(obj["key"]), type, ItemKind.Component, obj["fields"] as JsonObject, TypeFields(type));
            }
            case ArrayKind.Object:
                return new ItemInfo(Text(obj["key"]), "object", ItemKind.Object, obj["fields"] as JsonObject, ObjectFields(parentField?.Object));
            case ArrayKind.RichDoc:
                if (IsRichComponentNode(obj))
                {
                    var attrs = (JsonObject)obj["attrs"]!;
                    var componentType = Text(attrs["componentType"]);
                    return new ItemInfo(Text(attrs["key"]), "component:" + componentType, ItemKind.RichComponent, attrs["fields"] as JsonObject, TypeFields(componentType));
                }
                return new ItemInfo(null, Text(obj["type"]) is { } nodeType ? "node:" + nodeType : null, ItemKind.Plain, null, null);
            default:
                return new ItemInfo(Text(obj["key"]), Text(obj["type"]), ItemKind.Plain, null, null);
        }
    }

    private ItemMatch[] AssignArray(JsonArray stored, JsonArray? beforeArray, ArrayKind kind, ManifestField? parentField)
    {
        var beforeList = beforeArray?.ToList() ?? [];
        var count = stored.Count;
        var beforeCount = beforeList.Count;
        var used = new bool[beforeCount];
        var matched = new JsonNode?[count];
        var lends = new bool[count];
        Array.Fill(lends, true);
        if (count == 0)
        {
            return [];
        }
        var storedInfo = new ItemInfo[count];
        var beforeInfo = new ItemInfo[beforeCount];
        var storedKey = new string?[count];
        var beforeKey = new string?[beforeCount];
        for (var i = 0; i < count; i++)
        {
            storedInfo[i] = DescribeItem(stored[i], kind, parentField);
            storedKey[i] = storedInfo[i].Key;
        }
        for (var j = 0; j < beforeCount; j++)
        {
            beforeInfo[j] = DescribeItem(beforeList[j], kind, parentField);
            beforeKey[j] = beforeInfo[j].Key;
        }
        // Same key.
        var planByKey = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (var j = 0; j < beforeCount; j++)
        {
            if (beforeList[j] is not null && beforeKey[j] is { } key)
            {
                if (!planByKey.TryGetValue(key, out var list))
                {
                    planByKey[key] = list = [];
                }
                list.Add(j);
            }
        }
        for (var i = 0; i < count; i++)
        {
            if (storedKey[i] is not { } key || !planByKey.TryGetValue(key, out var candidates))
            {
                continue;
            }
            var best = -1;
            foreach (var j in candidates)
            {
                if (!used[j] && (best < 0 || Math.Abs(i - j) < Math.Abs(i - best) || (Math.Abs(i - j) == Math.Abs(i - best) && j < best)))
                {
                    best = j;
                }
            }
            if (best >= 0)
            {
                matched[i] = beforeList[best];
                used[best] = true;
            }
        }
        // Same value, over the whole list, equal candidates to the nearest place.
        var planExact = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var planWild = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var planFingerprint = new string?[beforeCount];
        for (var j = 0; j < beforeCount; j++)
        {
            if (beforeList[j] is null || used[j])
            {
                continue;
            }
            var (text, keyless) = FingerprintPlanItem(beforeList[j], kind, parentField);
            planFingerprint[j] = text;
            var map = keyless ? planWild : planExact;
            if (!map.TryGetValue(text, out var list))
            {
                map[text] = list = [];
            }
            list.Add(j);
        }
        var storedExact = new string?[count];
        var storedNoKey = new string?[count];
        var pairs = new List<(int I, int J, int Distance)>();
        var totalPairs = 0;
        var overflow = false;
        for (var i = 0; i < count; i++)
        {
            if (matched[i] is not null)
            {
                continue;
            }
            storedExact[i] = FingerprintStoredItem(stored[i], kind, parentField, withKeys: true);
            storedNoKey[i] = FingerprintStoredItem(stored[i], kind, parentField, withKeys: false);
            var candidates = new HashSet<int>();
            foreach (var map in new[] { planExact, planWild })
            {
                var key = ReferenceEquals(map, planExact) ? storedExact[i] : storedNoKey[i];
                if (key is not null && map.TryGetValue(key, out var list))
                {
                    candidates.UnionWith(list);
                }
            }
            if (candidates.Count == 0)
            {
                continue;
            }
            totalPairs += candidates.Count;
            if (totalPairs > 200_000)
            {
                overflow = true;
            }
            foreach (var j in candidates)
            {
                if (!overflow)
                {
                    pairs.Add((i, j, Math.Abs(i - j)));
                }
            }
        }
        if (!overflow)
        {
            pairs.Sort((a, b) =>
            {
                var byDistance = a.Distance.CompareTo(b.Distance);
                if (byDistance != 0)
                {
                    return byDistance;
                }
                var byStored = a.I.CompareTo(b.I);
                return byStored != 0 ? byStored : a.J.CompareTo(b.J);
            });
            foreach (var (i, j, _) in pairs)
            {
                if (matched[i] is not null || used[j])
                {
                    continue;
                }
                if (!SameItem(stored[i], beforeList[j], kind, parentField))
                {
                    continue;
                }
                matched[i] = beforeList[j];
                used[j] = true;
            }
        }
        else
        {
            for (var i = 0; i < count; i++)
            {
                if (matched[i] is not null)
                {
                    continue;
                }
                var best = -1;
                foreach (var map in new[] { planExact, planWild })
                {
                    var key = ReferenceEquals(map, planExact) ? storedExact[i] : storedNoKey[i];
                    if (key is null || !map.TryGetValue(key, out var list))
                    {
                        continue;
                    }
                    foreach (var j in list)
                    {
                        if (!used[j] && (best < 0 || Math.Abs(i - j) < Math.Abs(i - best) || (Math.Abs(i - j) == Math.Abs(i - best) && j < best)))
                        {
                            best = j;
                        }
                    }
                }
                if (best >= 0 && SameItem(stored[i], beforeList[best], kind, parentField))
                {
                    matched[i] = beforeList[best];
                    used[best] = true;
                }
            }
        }
        // Same type, the most fields Same; then same place.
        var storedByType = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var planByType = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (var i = 0; i < count; i++)
        {
            if (matched[i] is not null)
            {
                continue;
            }
            var type = storedInfo[i].Type ?? "";
            if (!storedByType.TryGetValue(type, out var list))
            {
                storedByType[type] = list = [];
            }
            list.Add(i);
        }
        for (var j = 0; j < beforeCount; j++)
        {
            if (used[j] || beforeList[j] is null)
            {
                continue;
            }
            var type = beforeInfo[j].Type ?? "";
            if (!planByType.TryGetValue(type, out var list))
            {
                planByType[type] = list = [];
            }
            list.Add(j);
        }
        foreach (var (typeKey, storedIndices) in storedByType)
        {
            if (!planByType.TryGetValue(typeKey, out var planIndices))
            {
                continue;
            }
            var storedRemaining = storedIndices.Where(i => matched[i] is null).ToList();
            var planRemaining = planIndices.Where(j => !used[j]).ToList();
            if (storedRemaining.Count == 0 || planRemaining.Count == 0)
            {
                continue;
            }
            var storedFieldFps = storedRemaining.ToDictionary(i => i, i => FieldFingerprints(stored[i], kind, parentField, planSide: false));
            var planFieldFps = planRemaining.ToDictionary(j => j, j => FieldFingerprints(beforeList[j], kind, parentField, planSide: true));
            if (storedRemaining.Count * planRemaining.Count <= 20_000)
            {
                var fieldPairs = new List<(int I, int J, int Count, int Distance)>();
                foreach (var i in storedRemaining)
                {
                    foreach (var j in planRemaining)
                    {
                        fieldPairs.Add((i, j, SameFieldCount(storedFieldFps[i], planFieldFps[j]), Math.Abs(i - j)));
                    }
                }
                fieldPairs.Sort((a, b) =>
                {
                    var byCount = b.Count.CompareTo(a.Count);
                    if (byCount != 0)
                    {
                        return byCount;
                    }
                    var byDistance = a.Distance.CompareTo(b.Distance);
                    if (byDistance != 0)
                    {
                        return byDistance;
                    }
                    var byStored = a.I.CompareTo(b.I);
                    return byStored != 0 ? byStored : a.J.CompareTo(b.J);
                });
                foreach (var (i, j, _, _) in fieldPairs)
                {
                    if (matched[i] is not null || used[j])
                    {
                        continue;
                    }
                    matched[i] = beforeList[j];
                    used[j] = true;
                }
            }
            else
            {
                var inverted = new Dictionary<(string Key, string Fingerprint), List<int>>();
                foreach (var j in planRemaining)
                {
                    foreach (var (fieldKey, fingerprint) in planFieldFps[j])
                    {
                        var bucket = (fieldKey, fingerprint);
                        if (!inverted.TryGetValue(bucket, out var list))
                        {
                            inverted[bucket] = list = [];
                        }
                        list.Add(j);
                    }
                }
                var positive = new List<(int I, int J, int Count, int Distance)>();
                var countsByStored = new Dictionary<int, List<(int J, int Count)>>();
                var positiveOverflow = false;
                foreach (var i in storedRemaining)
                {
                    var counts = new Dictionary<int, int>();
                    foreach (var (fieldKey, fingerprint) in storedFieldFps[i])
                    {
                        if (inverted.TryGetValue((fieldKey, fingerprint), out var list))
                        {
                            foreach (var j in list)
                            {
                                counts[j] = counts.GetValueOrDefault(j) + 1;
                            }
                        }
                    }
                    countsByStored[i] = [.. counts.Select(p => (p.Key, p.Value))];
                    foreach (var (j, fieldCount) in counts)
                    {
                        if (fieldCount > 0)
                        {
                            positive.Add((i, j, fieldCount, Math.Abs(i - j)));
                            if (positive.Count > 200_000)
                            {
                                positiveOverflow = true;
                                break;
                            }
                        }
                    }
                    if (positiveOverflow)
                    {
                        break;
                    }
                }
                if (!positiveOverflow)
                {
                    positive.Sort((a, b) =>
                    {
                        var byCount = b.Count.CompareTo(a.Count);
                        if (byCount != 0)
                        {
                            return byCount;
                        }
                        var byDistance = a.Distance.CompareTo(b.Distance);
                        if (byDistance != 0)
                        {
                            return byDistance;
                        }
                        var byStored = a.I.CompareTo(b.I);
                        return byStored != 0 ? byStored : a.J.CompareTo(b.J);
                    });
                    foreach (var (i, j, _, _) in positive)
                    {
                        if (matched[i] is not null || used[j])
                        {
                            continue;
                        }
                        matched[i] = beforeList[j];
                        used[j] = true;
                    }
                }
                else
                {
                    foreach (var i in storedRemaining)
                    {
                        if (matched[i] is not null || !countsByStored.TryGetValue(i, out var counts))
                        {
                            continue;
                        }
                        var ordered = counts.Where(p => p.Count > 0 && !used[p.J])
                            .OrderByDescending(p => p.Count)
                            .ThenBy(p => Math.Abs(i - p.J))
                            .ThenBy(p => p.J)
                            .ToList();
                        if (ordered.Count > 0)
                        {
                            matched[i] = beforeList[ordered[0].J];
                            used[ordered[0].J] = true;
                        }
                    }
                }
                var available = new SortedSet<int>(planRemaining.Where(j => !used[j]));
                foreach (var i in storedRemaining)
                {
                    if (matched[i] is not null)
                    {
                        continue;
                    }
                    if (NearestAvailable(available, i) is { } nearest)
                    {
                        matched[i] = beforeList[nearest];
                        used[nearest] = true;
                        available.Remove(nearest);
                    }
                }
            }
        }
        // Place.
        for (var i = 0; i < count; i++)
        {
            if (matched[i] is null && i < beforeCount && !used[i] && beforeList[i] is not null)
            {
                matched[i] = beforeList[i];
                used[i] = true;
                lends[i] = false;
            }
        }
        return [.. matched.Select((b, i) => new ItemMatch(b, lends[i]))];
    }

    private static int? NearestAvailable(SortedSet<int> available, int target)
    {
        if (available.Count == 0)
        {
            return null;
        }
        var higherView = available.GetViewBetween(target, int.MaxValue);
        int? higher = higherView.Count > 0 ? higherView.Min : null;
        var lowerView = available.GetViewBetween(int.MinValue, target);
        int? lower = lowerView.Count > 0 ? lowerView.Max : null;
        if (higher is null)
        {
            return lower;
        }
        if (lower is null)
        {
            return higher;
        }
        return Math.Abs(target - lower.Value) <= Math.Abs(higher.Value - target) ? lower : higher;
    }

    private Dictionary<string, string> FieldFingerprints(JsonNode? node, ArrayKind arrayKind, ManifestField? parentField, bool planSide)
    {
        if (node is null)
        {
            return [];
        }
        var cache = planSide ? _fieldFpPlan : _fieldFpStored;
        if (cache.TryGetValue(node, out var cached))
        {
            return cached;
        }
        var info = DescribeItem(node, arrayKind, parentField);
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (node is not JsonObject)
        {
            return cache[node] = result;
        }
        var mode = planSide ? CanonMode.Plan : CanonMode.Stored;
        var canonical = CanonForItem(node, mode, arrayKind, parentField);
        if (info.Kind is ItemKind.Component or ItemKind.Object or ItemKind.RichComponent)
        {
            JsonObject? canonicalFields = info.Kind == ItemKind.RichComponent
                ? (canonical?["attrs"] as JsonObject)?["fields"] as JsonObject
                : canonical?["fields"] as JsonObject;
            var keys = new HashSet<string>(StringComparer.Ordinal);
            if (info.FieldsMeta is not null)
            {
                foreach (var field in info.FieldsMeta)
                {
                    keys.Add(field.Key);
                }
            }
            if (canonicalFields is not null)
            {
                foreach (var (key, _) in canonicalFields)
                {
                    keys.Add(key);
                }
            }
            foreach (var key in keys)
            {
                result[key] = canonicalFields is not null && canonicalFields.TryGetPropertyValue(key, out var value) && value is not null
                    ? SerializeCanon(value, skipEnvelopeKeys: true, out _)
                    : "null";
            }
        }
        else if (canonical is JsonObject canonicalObj)
        {
            foreach (var (key, value) in canonicalObj)
            {
                if (key.StartsWith('\0') || key == "type")
                {
                    continue;
                }
                result[key] = value is null ? "null" : SerializeCanon(value, skipEnvelopeKeys: true, out _);
            }
        }
        return cache[node] = result;
    }

    private static int SameFieldCount(Dictionary<string, string> stored, Dictionary<string, string> before)
    {
        var keys = new HashSet<string>(stored.Keys, StringComparer.Ordinal);
        keys.UnionWith(before.Keys);
        var count = 0;
        foreach (var key in keys)
        {
            if (stored.GetValueOrDefault(key, "null") == before.GetValueOrDefault(key, "null"))
            {
                count++;
            }
        }
        return count;
    }
    private static string? Text(JsonNode? node) => node is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    private static IEnumerable<JsonNode> Walk(JsonNode? node)
    {
        var pending = new Stack<JsonNode?>([node]);
        while (pending.TryPop(out var current))
        {
            switch (current)
            {
                case JsonObject o:
                    yield return o;
                    foreach (var (_, child) in o)
                    {
                        pending.Push(child);
                    }
                    break;
                case JsonArray a:
                    foreach (var child in a)
                    {
                        pending.Push(child);
                    }
                    break;
                case JsonValue v:
                    yield return v;
                    break;
            }
        }
    }

}
