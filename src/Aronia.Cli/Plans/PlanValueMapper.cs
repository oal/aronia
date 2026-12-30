using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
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
internal sealed class PlanValueMapper
{
    private readonly SchemaManifest _schema;
    private readonly PlanRules _rules;
    private readonly string _folder;
    private readonly string _display;
    private readonly PlanLinks _links;
    private readonly IReadOnlyDictionary<string, IReadOnlyList<JsonObject>> _assetValues;
    private readonly IReadOnlyDictionary<JsonObject, string?> _assetValueLocales;
    private readonly IReadOnlyDictionary<JsonObject, IReadOnlyList<string>> _assetIds;
    private readonly Dictionary<string, IReadOnlyList<string>> _assetIdsByDirective = new(StringComparer.Ordinal);
    private readonly IReadOnlySet<JsonNode> _referenceNodes;
    private readonly IReadOnlyDictionary<string, IReadOnlyList<string>> _fileShas;
    private readonly Func<string, string> _idOfKey;
    private readonly IReadOnlyDictionary<string, string> _keyOf;
    private readonly Connection _connection;
    private readonly IReadOnlySet<string> _sharedTextFiles;
    private readonly FileBatch? _files;
    private readonly PlanValues _values;
    private readonly List<string> _texts = [];
    private readonly List<(string Path, string Text)> _pendingWrites = [];
    private readonly Dictionary<string, (JsonNode Doc, string? Markdown)> _textSlots = new(StringComparer.Ordinal);
    private readonly Call _call = new();

    /// <summary>The transient state of one comparison or mapping call, reset at the start of the next call.</summary>
    private sealed class Call
    {
        public Dictionary<JsonNode, JsonNode> Origin { get; } = new(ReferenceEqualityComparer.Instance);
        public HashSet<JsonNode> StoredRefs { get; } = new(ReferenceEqualityComparer.Instance);
        public Dictionary<JsonNode, JsonNode> Stored { get; } = new(ReferenceEqualityComparer.Instance);
        public HashSet<JsonNode> Defaults { get; } = new(ReferenceEqualityComparer.Instance);
        public HashSet<JsonNode> FieldObjects { get; } = new(ReferenceEqualityComparer.Instance);
        public HashSet<JsonNode> Json { get; } = new(ReferenceEqualityComparer.Instance);
        public HashSet<JsonNode> RefusedLinks { get; } = new(ReferenceEqualityComparer.Instance);
        public List<string> RefusedLinkParts { get; } = [];

        // Merging compares with the files as they are; the check after it needs them as they will be.
        public bool ReadPendingWrites { get; private set; }
        public string? Locale { get; private set; }

        public void Reset(string? locale, bool readPendingWrites)
        {
            Origin.Clear();
            StoredRefs.Clear();
            Stored.Clear();
            Defaults.Clear();
            FieldObjects.Clear();
            Json.Clear();
            RefusedLinks.Clear();
            RefusedLinkParts.Clear();
            Locale = locale;
            ReadPendingWrites = readPendingWrites;
        }
    }

    private static readonly string[] TimeFormats = ["HH:mm", "HH:mm:ss", "HH:mm:ss.FFFFFFF"];
    private static readonly ManifestField RefField = new() { Kind = "ref" };

    /// <summary>The fixed inputs for one plan export or merge: the schema, paths, links, asset references and host connection.</summary>
    internal sealed record Context(
        SchemaManifest Schema,
        string Folder,
        string Display,
        PlanLinks Links,
        PlanImages.References References,
        IReadOnlySet<JsonNode> ReferenceNodes,
        Func<string, string> IdOfKey,
        IReadOnlyDictionary<string, string> KeyOf,
        Connection Connection,
        IReadOnlySet<string> SharedTextFiles,
        FileBatch? Files = null);

    /// <summary>Creates the mapper for one plan folder and its keys, assets and file hashes.</summary>
    public PlanValueMapper(Context context)
    {
        _schema = context.Schema;
        _rules = new PlanRules(context.Schema);
        _folder = context.Folder;
        _display = context.Display;
        _links = context.Links;
        _assetValues = context.References.Values;
        _assetValueLocales = context.References.ValueLocales;
        _assetIds = context.References.IdsByNode;
        foreach (var (node, ids) in context.References.IdsByNode)
        {
            if (node is JsonObject o && o["$asset"] is { } directive)
            {
                _assetIdsByDirective.TryAdd(directive.ToJsonString(), ids);
            }
        }
        _referenceNodes = context.ReferenceNodes;
        _fileShas = context.References.FileShas;
        _idOfKey = context.IdOfKey;
        _keyOf = context.KeyOf;
        _connection = context.Connection;
        _sharedTextFiles = context.SharedTextFiles;
        _files = context.Files;
        _values = new PlanValues(_rules);
    }

    private Call Begin(string? locale, bool readPendingWrites)
    {
        _call.Reset(locale, readPendingWrites);
        return _call;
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
        var state = Begin(locale: null, readPendingWrites: false);
        var expanded = before is null ? null : Expand(state, before, field, fromPlan: true, record: true);
        var normalizedStored = Expand(state, stored, field, fromPlan: false, record: false);
        var richText = field?.Kind == "richText" && normalizedStored is JsonObject storedDoc && Text(storedDoc["type"]) == "doc";
        return beforePresent && !richText && Equal(state, normalizedStored, expanded);
    }

    /// <summary>
    /// Whether a value, the plan's or with <paramref name="fromPlan"/> false the host's, is what the field has when nothing
    /// is written. Rich text counts by its document, a text file by what this run writes to it.
    /// </summary>
    public bool IsDefault(JsonNode? node, ManifestField field, bool fromPlan = true)
    {
        var state = Begin(locale: null, readPendingWrites: true);
        var value = Expand(state, node, field, fromPlan, record: false);
        if (value is null && field.Kind == "richText")
        {
            return true;
        }
        var fill = Expand(state, PlanRules.Fill(field), field, !fromPlan, record: false);
        return fromPlan ? Equal(state, fill, value) : Equal(state, value, fill);
    }

    /// <summary>Expands the plan's node and maps the stored value to it, then shapes the result in the plan's form.</summary>
    public JsonNode? MapField(JsonNode? stored, JsonNode? before, bool beforePresent, ManifestField? field, string where, string? locale = null)
    {
        var state = Begin(locale, readPendingWrites: false);
        var expanded = before is null ? null : Expand(state, before, field, fromPlan: true, record: true);
        var normalizedStored = Expand(state, stored, field, fromPlan: false, record: false);
        var richText = field?.Kind == "richText" && normalizedStored is JsonObject storedDoc && Text(storedDoc["type"]) == "doc";
        if (beforePresent && !richText && Equal(state, normalizedStored, expanded)) return before?.DeepClone();
        WarnRefusedLinks(state, where);
        var mapped = richText ? MapRichTextField(state, (JsonObject)normalizedStored!, expanded, before, field!, where)
            : !beforePresent ? WriteMain(state, normalizedStored)
            : MapValue(state, normalizedStored, expanded);
        return _values.Shape(mapped, before, field);
    }

    // Step 1: the value applying the plan's node would store, with the plan node each made node came from.
    private JsonNode? Expand(Call state, JsonNode? node, ManifestField? field, bool fromPlan, bool record)
    {
        if (node is null)
        {
            return null;
        }
        if (field?.Kind == "json")
        {
            var copy = node.DeepClone();
            state.Json.Add(copy);
            return fromPlan ? Record(state, copy, node, true, record) : copy;
        }
        if (field is not null && node is JsonValue)
        {
            return Scalar(state, node, field.Kind, field.Enum, fromPlan, record);
        }
        if (field?.Kind is "list" or "refs" && node is JsonArray items)
        {
            var item = field.Kind == "refs" ? RefField
                : field.Item is { } defined ? new ManifestField { Kind = defined.Kind, Format = defined.Format, Enum = defined.Enum } : null;
            var result = new JsonArray([.. items.Select(value => Expand(state, value, item, fromPlan, record))]);
            return fromPlan ? Record(state, result, node, true, record) : result;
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
                    ? Record(state, JsonValue.Create(ids[^1])!, obj, true, record)
                    : NormalizeGeneric(state, obj, fromPlan, record);
            }
            if (fromPlan && Text(obj["$key"]) is { } key)
            {
                return Record(state, JsonValue.Create(_idOfKey(key))!, obj, true, record);
            }
            if (fromPlan && field?.Kind is ("ref" or "asset") && Text(obj["id"]) is { } referenceId)
                return Record(state, JsonValue.Create(Guid.TryParse(referenceId, out var guid) ? guid.ToString() : referenceId)!, obj, true, record);
            if (obj.ContainsKey("$blob"))
            {
                return Blob(state, obj, fromPlan, record);
            }
            if (fromPlan && obj.Count == 1 && Text(obj["$markdown"]) is { } markdown)
            {
                return ParseMarkdown(Source(state, markdown, html: false), field) is { } parsed
                    ? Record(state, NormalizeDoc(state, parsed, fromPlan, false), obj, true, record)
                    : NormalizeGeneric(state, obj, fromPlan, record);
            }
            if (fromPlan && obj.Count == 1 && Text(obj["$html"]) is { } html)
            {
                return ParseHtml(Source(state, html, html: true), field) is { } parsed
                    ? Record(state, NormalizeDoc(state, parsed, fromPlan, false), obj, true, record)
                    : NormalizeGeneric(state, obj, fromPlan, record);
            }
            switch (field?.Kind)
            {
                case "richText" when Text(obj["type"]) == "doc":
                    return NormalizeDoc(state, obj, fromPlan, record);
                case "component":
                    return NormalizeEnvelope(state, obj, _rules.TypeFields(Text(obj["type"])), fromPlan, record, true);
                case "object":
                    return NormalizeFields(state, obj, _rules.ObjectFields(field.Object), fromPlan, record);
                case "link" when IsLinkLike(obj):
                    return NormalizeLink(state, obj, fromPlan, record, richText: false);
                case "blob":
                    return NormalizeBlob(state, obj, fromPlan, record);
            }
        }
        if (field?.Kind is "components" or "objects" && node is JsonArray array)
        {
            var component = field.Kind == "components";
            var result = new JsonArray([.. array.Select(item => item is JsonObject obj
                ? NormalizeEnvelope(state, obj, component ? _rules.TypeFields(Text(obj["type"])) : _rules.ObjectFields(field.Object), fromPlan, record, component)
                : Expand(state, item, null, fromPlan, record))]);
            return fromPlan ? Record(state, result, array, true, record) : result;
        }
        return NormalizeGeneric(state, node, fromPlan, record);
    }

    private JsonNode Scalar(Call state, JsonNode node, string kind, string? enumName, bool fromPlan, bool record)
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
                Record(state, normalized, node, true, record);
            }
            return normalized;
        }
        return NormalizeGeneric(state, node, fromPlan, record);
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

    private static JsonNode? NormalizeDecimal(JsonValue value) =>
        FieldDecimal.TryParse(value, out var number) == FieldDecimal.Read.Ok
            ? JsonValue.Create(FieldDecimal.Format(number))
            : null;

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

    private JsonNode NormalizeBlob(Call state, JsonObject obj, bool fromPlan, bool record)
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
                    Record(state, normalized, value, true, record);
                }
                result[name] = normalized;
            }
            else
            {
                result[name] = Expand(state, value, null, fromPlan, record);
            }
        }
        return Record(state, result, obj, fromPlan, record);
    }

    private JsonNode NormalizeGeneric(Call state, JsonNode node, bool fromPlan, bool record)
    {
        if (node is JsonValue value)
        {
            var copy = value.DeepClone();
            if (!fromPlan && _referenceNodes.Contains(node))
            {
                state.StoredRefs.Add(copy);
            }
            return Record(state, copy, node, fromPlan, record);
        }
        if (node is JsonObject link && IsLinkLike(link))
        {
            return NormalizeLink(state, link, fromPlan, record, richText: true);
        }
        if (node is JsonObject obj)
        {
            var result = new JsonObject();
            foreach (var (name, child) in obj)
            {
                if (child is not null && Expand(state, child, null, fromPlan, record) is { } expanded)
                {
                    result[name] = expanded;
                }
            }
            return Record(state, result, obj, fromPlan, record);
        }
        return Record(state, new JsonArray([.. ((JsonArray)node).Select(item => Expand(state, item, null, fromPlan, record))]), node, fromPlan, record);
    }

    private JsonObject NormalizeLink(Call state, JsonObject link, bool fromPlan, bool record, bool richText)
    {
        var kind = Text(link["kind"]);
        var result = new JsonObject();
        var refused = false;
        foreach (var (name, value) in link)
        {
            if (LinkRules.DroppedOnWrite(richText, kind, name, value))
            {
                continue;
            }
            if (fromPlan && !LinkRules.Allows(richText, kind, name))
            {
                state.RefusedLinkParts.Add($"the property '{name}'");
                refused = true;
            }
            if (value is null)
            {
                continue;
            }
            var expanded = name == "ref" && fromPlan && value is JsonObject referenceObject && Text(referenceObject["id"]) is not null
                ? Expand(state, referenceObject, RefField, fromPlan, record)
                : Expand(state, value, null, fromPlan, record);
            if (name == "href" && expanded is JsonValue hrefValue && hrefValue.GetValueKind() == JsonValueKind.String)
            {
                var original = hrefValue.GetValue<string>();
                var text = Stega.Unmark(original);
                if (text != original)
                {
                    var normalized = JsonValue.Create(text)!;
                    if (fromPlan)
                    {
                        Record(state, normalized, value, true, record);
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
                        Record(state, normalized, value, true, record);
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
                        Record(state, idNode, value, true, record);
                    }
                    else
                    {
                        state.StoredRefs.Add(idNode);
                    }
                    expanded = idNode;
                }
                else if (expanded is JsonValue refText && refText.GetValueKind() == JsonValueKind.String
                    && NormalizeGuid(refText.GetValue<string>()) is { } canonical)
                {
                    if (fromPlan)
                    {
                        Record(state, canonical, value, true, record);
                    }
                    expanded = canonical;
                }
                if (!fromPlan)
                {
                    state.StoredRefs.Add(expanded);
                }
            }
            if (expanded is not null)
            {
                result[name] = expanded;
            }
        }
        if (fromPlan && kind == "external")
        {
            var href = link["href"] is JsonValue value && value.GetValueKind() == JsonValueKind.String ? Stega.Unmark(value.GetValue<string>()) : null;
            if (href is null || string.IsNullOrWhiteSpace(href) || !Markdown.IsSafeHref(href) || (!richText && href.Contains('\0', StringComparison.Ordinal)))
            {
                state.RefusedLinkParts.Add(href is null ? "a missing href" : $"the href '{href}'");
                refused = true;
            }
        }
        var done = (JsonObject)Record(state, result, link, fromPlan, record);
        if (refused)
        {
            state.RefusedLinks.Add(done);
        }
        return done;
    }

    private JsonObject NormalizeEnvelope(Call state, JsonObject item, List<ManifestField>? fields, bool fromPlan, bool record, bool component)
    {
        var result = new JsonObject();
        var typeName = component ? "type" : "componentType";
        var typeValue = component ? item["type"] : item["componentType"];
        if (typeValue is not null)
        {
            result[typeName] = NormalizeGeneric(state, typeValue, fromPlan, record);
        }
        if (item["key"] is { } key && key is not null)
        {
            result["key"] = NormalizeGeneric(state, key, fromPlan, record);
        }
        JsonNode? shared = (item["sys"] as JsonObject)?["ref"] ?? item["ref"];
        if (shared is not null)
        {
            if (Expand(state, shared, null, fromPlan, record) is { } expandedShared)
            {
                if (expandedShared is JsonValue sharedText && sharedText.GetValueKind() == JsonValueKind.String
                    && NormalizeGuid(sharedText.GetValue<string>()) is { } canonical)
                {
                    if (fromPlan)
                    {
                        Record(state, canonical, shared, true, record);
                    }
                    expandedShared = canonical;
                }
                result["sys"] = new JsonObject { ["ref"] = expandedShared };
            }
            return (JsonObject)Record(state, result, item, fromPlan, record);
        }
        var source = item["fields"] as JsonObject;
        if (!component && item["body"] is { } body && fields?.FirstOrDefault(f => f.Kind == "richText") is { } target
            && !(source?.ContainsKey(target.Key) == true))
        {
            source = source is null ? new JsonObject() : (JsonObject)source.DeepClone();
            source[target.Key] = body.DeepClone();
        }
        result["fields"] = NormalizeFields(state, source, fields, fromPlan, record);
        foreach (var (name, value) in item)
        {
            if (name is not ("key" or "type" or "componentType" or "fields" or "body" or "ref" or "sys") && value is not null
                && Expand(state, value, null, fromPlan, record) is { } expanded)
            {
                result[name] = expanded;
            }
        }
        return (JsonObject)Record(state, result, item, fromPlan, record);
    }

    private JsonObject NormalizeFields(Call state, JsonObject? source, List<ManifestField>? fields, bool fromPlan, bool record)
    {
        var result = new JsonObject();
        if (fromPlan)
        {
            state.FieldObjects.Add(result);
        }
        var known = new HashSet<string>(StringComparer.Ordinal);
        if (source is not null)
        {
            foreach (var (name, value) in source)
            {
                var field = fields is null ? null : PlanRules.Current(fields, name);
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
                if (Expand(state, value, field, fromPlan, record) is { } expanded)
                {
                    result[key] = expanded;
                }
            }
        }
        if (fields is not null)
        {
            foreach (var field in fields)
            {
                if (!known.Contains(field.Key) && PlanRules.Fill(field) is { } fill && Expand(state, fill, field, fromPlan, false) is { } expanded)
                {
                    if (fromPlan)
                    {
                        state.Defaults.Add(expanded);
                    }
                    result[field.Key] = expanded;
                }
            }
        }
        return source is null ? result : (JsonObject)Record(state, result, source, fromPlan, record);
    }

    private JsonObject NormalizeDoc(Call state, JsonObject doc, bool fromPlan, bool record)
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
                                ? NormalizeEnvelope(state, attrs, _rules.TypeFields(componentType), fromPlan, record, false)
                                : Expand(state, partValue, null, fromPlan, record);
                        }
                        blocks.Add(Record(state, component, node, fromPlan, record));
                    }
                    else
                    {
                        blocks.Add(Expand(state, item, null, fromPlan, record));
                    }
                }
                result[name] = blocks;
            }
            else
            {
                result[name] = Expand(state, value, null, fromPlan, record);
            }
        }
        RichTextMarks.Remove(result);
        return (JsonObject)Record(state, result, doc, fromPlan, record);
    }

    private JsonNode Blob(Call state, JsonObject obj, bool fromPlan, bool record)
    {
        var reference = Text(obj["$blob"]);
        if (reference is null || reference.Length < 2 || reference[0] != '@')
        {
            return NormalizeGeneric(state, obj, fromPlan, record);
        }
        var path = PathOf(reference);
        var shas = fromPlan && _fileShas.TryGetValue(reference, out var known) && known.Count > 0
            ? known
            : LocalSha(_files?.StagedPath(path) ?? path) is { } sha ? [sha] : null;
        if (shas is null)
        {
            return NormalizeGeneric(state, obj, fromPlan, record);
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
            if (Expand(state, value, null, fromPlan, false) is { } expanded)
            {
                result[name] = expanded;
            }
        }
        Record(state, result, obj, fromPlan, record);
        if (!fromPlan) state.Stored[result] = obj;
        return result;
    }

    // Step 2: stored and expanded are plain JSON trees in the applied form.
    private JsonNode? MapValue(Call state, JsonNode? stored, JsonNode? expanded, bool sameShape = true)
    {
        if (Equal(state, stored, expanded))
            return expanded is not null && state.Origin.TryGetValue(expanded, out var origin) ? MergeHostKeys(origin, stored)
                : WriteMain(state, stored);
        if ((stored is not null && state.Json.Contains(stored)) || (expanded is not null && state.Json.Contains(expanded)))
            return WriteMain(state, stored);
        if (expanded is not null && state.Origin.TryGetValue(expanded, out var source) && source is JsonObject directive
            && (directive.ContainsKey("$markdown") || directive.ContainsKey("$html") || directive.ContainsKey("$blob")))
        {
            return WriteMain(state, stored);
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
                if (Equal(state, storedValue, planValue))
                {
                    if (planValue is null)
                    {
                        result[name] = null;
                    }
                    else if (!state.Defaults.Contains(planValue))
                    {
                        result[name] = MapValue(state, storedValue, planValue, objectShape);
                    }
                    else if (!state.FieldObjects.Contains(planObj))
                    {
                        result[name] = WriteMain(state, storedValue);
                    }
                    continue;
                }
                result[name] = planValue is not null && state.Defaults.Contains(planValue) ? WriteMain(state, storedValue) : MapValue(state, storedValue, planValue, objectShape);
            }
            foreach (var (name, storedValue) in storedObj)
            {
                if (!done.Contains(name))
                {
                    result[name] = WriteMain(state, storedValue);
                }
            }
            return result;
        }
        if (expanded is JsonArray planArray && stored is JsonArray storedArray)
        {
            return MapArray(state, storedArray, planArray, sameShape);
        }
        return WriteMain(state, stored);
    }

    private JsonArray MapArray(Call state, JsonArray stored, JsonArray plan, bool sameShape)
    {
        var match = Pair(stored, plan);
        return new JsonArray([.. stored.Select((item, i) => match[i] >= 0 ? MapValue(state, item, plan[match[i]], sameShape) : WriteMain(state, item))]);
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

    private bool Equal(Call state, JsonNode? stored, JsonNode? plan)
    {
        if ((stored is not null && state.RefusedLinks.Contains(stored)) || (plan is not null && state.RefusedLinks.Contains(plan)))
            return false;
        if ((stored is not null && state.Json.Contains(stored)) || (plan is not null && state.Json.Contains(plan)))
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
                if (!storedObj.TryGetPropertyValue(name, out var other) ? value is not null : !Equal(state, other, value))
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
            return storedArray.Count == planArray.Count && Enumerable.Range(0, storedArray.Count).All(i => Equal(state, storedArray[i], planArray[i]));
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

    private JsonNode? WriteMain(Call state, JsonNode? stored)
    {
        if (stored is null)
        {
            return null;
        }
        if (state.Stored.TryGetValue(stored, out var raw)) return raw.DeepClone();
        if (stored is JsonValue value && value.TryGetValue<string>(out var id)
            && (_referenceNodes.Contains(value) || state.StoredRefs.Contains(value)))
        {
            if (_assetValues.TryGetValue(id, out var uses) && uses.Count > 0)
            {
                var copy = uses[0].DeepClone();
                if (state.Locale is not null && copy is JsonObject assetValue
                    && _assetValueLocales.TryGetValue(uses[0], out var sourceLocale))
                {
                    StripOtherLocales(assetValue, sourceLocale, state.Locale);
                }
                return copy;
            }
            return _keyOf.TryGetValue(id, out var key) ? new JsonObject { ["$key"] = key } : JsonValue.Create(id);
        }
        if (stored is JsonObject obj)
        {
            return new JsonObject(obj.Select(p => KeyValuePair.Create(p.Key, WriteMain(state, p.Value))));
        }
        if (stored is JsonArray array)
        {
            return new JsonArray([.. array.Select(item => WriteMain(state, item))]);
        }
        return stored.DeepClone();
    }

    /// <summary>
    /// Removes from a copied <c>$asset</c> value the fields that are localized when it is written in another locale than the
    /// value it was copied from: the fields describe the image in that value's locale, not the step's.
    /// </summary>
    private void StripOtherLocales(JsonObject value, string? sourceLocale, string targetLocale)
    {
        var defaultLocale = PlanRules.DefaultLocale(_schema, null);
        if (string.Equals(sourceLocale ?? defaultLocale, targetLocale, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        var typeKey = Text(value["type"]) ?? "image";
        var type = _rules.Type(typeKey);
        if (type is null)
        {
            return;
        }
        var computed = _rules.Computed(type);
        foreach (var name in value.Select(p => p.Key).ToList())
        {
            if (name is "$asset" or "type")
            {
                continue;
            }
            var end = name.IndexOfAny(['.', '[']);
            var head = end < 0 ? name : name[..end];
            var field = PlanRules.Field(type.Fields, head, end < 0 ? computed : null);
            if (field?.Localized == true)
            {
                value.Remove(name);
            }
        }
    }

    private void WarnRefusedLinks(Call state, string where)
    {
        if (_connection is null || state.RefusedLinkParts.Count == 0)
        {
            return;
        }
        var what = string.Join(" and ", state.RefusedLinkParts.Distinct(StringComparer.Ordinal));
        _connection.Output.Warnings.Add($"The link at {where} has {what}, which apply refuses, so the export wrote the host's value.");
    }

    private JsonNode? MapRichTextField(Call state, JsonObject storedDoc, JsonNode? expanded, JsonNode? before, ManifestField field, string where)
    {
        if (before is null)
        {
            return MarkdownFor(state, storedDoc, field) is { } added
                ? new JsonObject { ["$markdown"] = added }
                : WriteMain(state, storedDoc);
        }
        if (Equal(state, storedDoc, expanded))
        {
            if (before is JsonObject file && file.Count == 1 && Text(file["$markdown"]) is { } reference && PlanFile.IsFileReference(reference))
            {
                return Claim(state, reference, storedDoc, MarkdownFor(state, storedDoc, field), where, file, field);
            }
            return before.DeepClone();
        }
        if (KeepsJson(before))
        {
            return MapValue(state, storedDoc, expanded) ?? WriteMain(state, storedDoc);
        }
        if (MarkdownFor(state, storedDoc, field) is { } markdown)
        {
            return before is JsonObject file2 && file2.Count == 1
                && Text(file2["$markdown"]) is { } ref2 && PlanFile.IsFileReference(ref2)
                ? Claim(state, ref2, storedDoc, markdown, where, file2, field)
                : new JsonObject { ["$markdown"] = markdown };
        }
        return before is JsonObject planDoc && IsDoc(planDoc)
            ? MapValue(state, storedDoc, expanded) ?? WriteMain(state, storedDoc)
            : WriteMain(state, storedDoc);
    }

    private JsonNode? Claim(Call state, string reference, JsonObject storedDoc, string? markdown, string where, JsonObject before, ManifestField field)
    {
        var path = PathOf(reference);
        var key = Path.GetFullPath(path);
        if (_sharedTextFiles.Contains(key))
        {
            var current = ReadReference(state, reference);
            if (current is not null && MarkdownReadsBack(state, current, storedDoc, field))
            {
                return before.DeepClone();
            }
            var changed = markdown ?? MarkdownFor(state, storedDoc, field);
            _connection.Output.Warnings.Add(
                $"The text file '{reference}' is named by values that say different things, so the value at {where} was written inline.");
            return changed is not null
                ? new JsonObject { ["$markdown"] = changed }
                : WriteMain(state, storedDoc);
        }
        if (!_textSlots.TryGetValue(key, out var slot))
        {
            _textSlots[key] = (storedDoc, markdown);
            var current = ReadReference(state, reference);
            if (markdown is not null && (current is null || !MarkdownReadsBack(state, current, storedDoc, field)))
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
        var inline = markdown ?? MarkdownFor(state, storedDoc, field);
        _connection.Output.Warnings.Add(
            $"The text file '{reference}' is named by values that say different things, so the value at {where} was written inline.");
        return inline is not null
            ? new JsonObject { ["$markdown"] = inline }
            : WriteMain(state, storedDoc);
    }

    private string? MarkdownFor(Call state, JsonObject doc, ManifestField? field)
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
        return MarkdownReadsBack(state, markdown, doc, field) ? markdown : null;
    }

    private bool MarkdownReadsBack(Call state, string markdown, JsonObject doc, ManifestField? field)
    {
        var parsed = ParseMarkdown(markdown, field);
        return parsed is not null && Equal(state, doc, Expand(state, parsed, field, fromPlan: true, record: false));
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
        RichTextMarks.Remove(parsed.Document);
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
            var type = _rules.Type(componentType);
            if (type?.Fields.FirstOrDefault(f => f.Kind == "richText" && !f.Retired) is not { } target)
            {
                return null;
            }
            if (body is JsonObject bodyDoc)
            {
                RichTextMarks.Remove(bodyDoc);
                if (!AllowedBy(bodyDoc, target))
                {
                    return null;
                }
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

    private static bool AllowedBy(JsonObject doc, ManifestField? field) =>
        field?.Allow is not { } allow
        || RichTextAllowed.FindDisallowed(doc, allow.Nodes ?? [], allow.Marks ?? [], "/fields") is null;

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
            RichTextMarks.Remove(document);
            return AllowedBy(document, field) ? document : null;
        }
        catch (HtmlTooLargeException)
        {
            return null;
        }
    }

    private string? Source(Call state, string value, bool html) =>
        (html ? PlanFile.IsHtmlFileReference(value) : PlanFile.IsFileReference(value)) ? ReadReference(state, value) : value;

    private string? ReadReference(Call state, string reference)
    {
        if (state.ReadPendingWrites && _pendingWrites.Count > 0)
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

    private JsonNode Record(Call state, JsonNode result, JsonNode original, bool fromPlan, bool record)
    {
        if (fromPlan && record)
        {
            state.Origin[result] = original;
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
