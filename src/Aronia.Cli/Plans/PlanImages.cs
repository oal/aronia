using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Cli.Commands;
using Aronia.Cli.Host;
using Aronia.Cli.Manifest;
namespace Aronia.Cli.Plans;
/// <summary>The images a plan makes with <c>$asset</c> values for <c>export --into</c>: a value's hashes and ids, an edit written back, the image's own step and what the host withheld.</summary>
internal sealed class PlanImages
{
    private readonly Connection _connection; private readonly string _folder, _display; private readonly Guid _ns; private readonly CancellationToken _ct;
    private readonly IReadOnlyDictionary<string, JsonObject> _originals;
    private PlanExport.Export? _export; private PlanValueMapper? _mapper;
    private readonly Dictionary<string, List<JsonObject>> _values = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<JsonObject, List<string>> _idsByNode = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, List<string>> _madeBy = new(StringComparer.Ordinal), _fileShas = new(StringComparer.Ordinal);
    private readonly Dictionary<string, JsonObject> _reads = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, JsonArray> _visibility = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string?> _blobNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string Asset, string Locale), JsonObject?> _fields = [];
    public PlanImages(Connection connection, string folder, string display, Guid ns, IReadOnlyDictionary<string, JsonObject> originals, CancellationToken ct) =>
        (_connection, _folder, _display, _ns, _originals, _ct) = (connection, folder, display, ns, originals, ct);
    public Dictionary<string, List<JsonObject>> Values => _values; public Dictionary<JsonObject, List<string>> IdsByNode => _idsByNode;
    public Dictionary<string, List<string>> MadeBy => _madeBy; public Dictionary<string, List<string>> FileShas => _fileShas;
    public IReadOnlyDictionary<string, JsonObject> Reads => _reads; public IReadOnlyDictionary<string, JsonArray> Visibility => _visibility;
    public void Attach(PlanExport.Export export, PlanValueMapper mapper) => (_export, _mapper) = (export, mapper);
    public void Forget(string asset) { _values.Remove(asset); _visibility.Remove(asset); }
    private sealed record AssetForm(List<string> Shas, List<string> Ids, string? FileReference, string? Name);
    private async Task<AssetForm> ReadAsync(JsonObject node)
    {
        switch (node["$asset"])
        {
            case JsonValue scalar when scalar.GetValueKind() == JsonValueKind.String && scalar.GetValue<string>() is { } text:
                if (text.Length > 1 && text[0] == '@')
                {
                    var shas = await ShasAsync(text).ConfigureAwait(false);
                    return new AssetForm(shas, [.. shas.Select(sha => Id(sha))], text, Path.GetFileName(text[1..].Replace('\\', '/')));
                }
                if (text.Length == 64 && text.All(char.IsAsciiHexDigit))
                {
                    var sha = text.ToLowerInvariant();
                    return new AssetForm([sha], [Id(sha)], null, await BlobNameAsync(sha).ConfigureAwait(false));
                }
                break;
            case JsonObject blob when (string?)blob["sha256"] is { Length: 64 } hash && hash.All(char.IsAsciiHexDigit):
                var lower = hash.ToLowerInvariant();
                return new AssetForm([lower], [Id(lower)], null, Text(blob["name"]) ?? await BlobNameAsync(lower).ConfigureAwait(false));
        }
        return new AssetForm([], [], null, null);
    }
    private string Id(string sha) => DeterministicIds.Create(_ns, "asset:" + sha).ToString();
    private async Task<string?> BlobNameAsync(string sha)
    {
        if (_blobNames.TryGetValue(sha, out var known)) return known;
        string? name = null;
        try { name = Text((await Exec.RunAsync(_connection, "uploads.get", new JsonObject { ["sha256"] = sha }, new ExecOptions(), _ct).ConfigureAwait(false)).Data?["name"]); }
        catch (CliProblemException e) when (e.Problem.Code is "not_found" or "refused") { }
        return _blobNames[sha] = name;
    }
    private async Task<List<string>> ShasAsync(string reference) =>
        _fileShas.TryGetValue(reference, out var shas)
            ? shas
            : _fileShas[reference] = await PlanMerge.ShasAsync(_connection, PlanFile.ResolveReference(reference, _folder, _display), _ct).ConfigureAwait(false);
    public async Task ScanAsync(IReadOnlyList<JsonObject> steps)
    {
        foreach (var step in steps)
        {
            if (step["fields"] is not JsonObject fields) continue;
            foreach (var value in AssetNodesInOrder(fields))
            {
                var form = await ReadAsync(value).ConfigureAwait(false);
                foreach (var id in form.Ids) AddUse(id, value);
                if (form.FileReference is not null) _madeBy[form.FileReference] = form.Ids;
            }
            foreach (var value in Walk(fields).OfType<JsonObject>())
            {
                if (Text(value["$blob"]) is { Length: > 1 } reference && reference[0] == '@') _ = await ShasAsync(reference).ConfigureAwait(false);
            }
        }
    }
    private void AddUse(string asset, JsonObject value)
    {
        if (!_idsByNode.TryGetValue(value, out var ids)) _idsByNode[value] = ids = [];
        if (ids.Contains(asset, StringComparer.OrdinalIgnoreCase)) return;
        ids.Add(asset);
        if (!_values.TryGetValue(asset, out var values)) _values[asset] = values = [];
        values.Add(value);
    }
    public async Task LoadReadsAsync(IEnumerable<string> held)
    {
        foreach (var asset in held.Order(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var read = (await Exec.RunAsync(_connection, "entries.get", new JsonObject { ["entry"] = asset }, new ExecOptions(), _ct).ConfigureAwait(false)).Data!.AsObject();
                _reads[asset] = read;
                if (PlanExport.OwnVisibility(_connection, read) is { } own) _visibility[asset] = own;
            }
            catch (CliProblemException e) when (e.Problem.Code == "not_found")
            { _connection.Output.Warnings.Add($"The host has no asset {asset} to read (it may be deleted), so what the plan says of its visibility stays as it was."); }
        }
    }
    private async Task<JsonObject?> FieldsAtAsync(string asset, JsonObject read, ManifestType type, HashSet<string> computed, string readLocale, string locale)
    {
        if (_fields.TryGetValue((asset, locale), out var known)) return known;
        JsonObject? fields = null;
        if (locale == readLocale)
            fields = PlanExport.Fields(read["fields"] as JsonObject, _export!.Schema, type, computed, null, [], _export.ReferenceNodes);
        else if (read["sys"]?["locales"] is JsonArray locales && locales.Any(l => (string?)l == locale))
        {
            try
            {
                var localeRead = (await Exec.RunAsync(_connection, "entries.get", new JsonObject { ["entry"] = asset, ["locale"] = locale }, new ExecOptions(), _ct).ConfigureAwait(false)).Data!.AsObject();
                fields = PlanExport.Fields(localeRead["fields"] as JsonObject, _export!.Schema, type, computed, null, [], _export.ReferenceNodes);
            }
            catch (CliProblemException e) when (e.Problem.Code == "not_found") { }
        }
        return _fields[(asset, locale)] = fields;
    }
    private async Task<List<Occurrence>> OccurrencesAsync(string asset, IReadOnlyList<JsonObject> steps, ManifestType type, string defaultLocale)
    {
        var occurrences = new List<Occurrence>();
        foreach (var step in steps)
        {
            if (step["fields"] is not JsonObject fields) continue;
            var stepLocale = Text(step["locale"]) ?? defaultLocale;
            foreach (var node in AssetNodesInOrder(fields))
            {
                if (!(await ReadAsync(node).ConfigureAwait(false)).Ids.Contains(asset, StringComparer.OrdinalIgnoreCase)) continue;
                var map = new Dictionary<string, (string RawKey, JsonNode? Value)>(StringComparer.Ordinal);
                foreach (var (rawKey, value) in node)
                {
                    if (rawKey is "$asset" or "type") continue;
                    var canonical = CanonicalAssetField(type, rawKey);
                    if (!map.ContainsKey(canonical)) map[canonical] = (rawKey, value);
                }
                occurrences.Add(new Occurrence(node, stepLocale, map));
            }
        }
        return occurrences;
    }
    public async Task<bool> SyncFieldsAsync(string asset, IReadOnlyList<JsonObject> steps)
    {
        if (_originals.ContainsKey(asset) || !_reads.TryGetValue(asset, out var read) || _export is null || _mapper is null) return false;
        var type = _export.Schema.Types.FirstOrDefault(t => t.Key == (string?)read["type"]);
        if (type is null) return false;
        var defaultLocale = _export.Schema.Sites.FirstOrDefault()?.DefaultLocale ?? "en";
        var readLocale = Text(read["locale"]) ?? defaultLocale;
        var computed = (type.Computed ?? []).Select(f => f.Key).ToHashSet(StringComparer.Ordinal);
        var occurrences = await OccurrencesAsync(asset, steps, type, defaultLocale).ConfigureAwait(false);
        if (occurrences.Count == 0) return false;
        var fieldsHere = await FieldsAtAsync(asset, read, type, computed, readLocale, readLocale).ConfigureAwait(false);
        var last = occurrences[^1];
        var lastForm = await ReadAsync(last.Node).ConfigureAwait(false);
        var expectedSha = lastForm.Shas.FirstOrDefault(sha => string.Equals(Id(sha), asset, StringComparison.OrdinalIgnoreCase));
        var blob = fieldsHere?["blob"] as JsonObject;
        if (blob is null || !string.Equals((string?)blob["sha256"], expectedSha, StringComparison.OrdinalIgnoreCase) || blob["focalPoint"] is not null) return true;
        var storedName = (string?)blob["name"];
        JsonObject? rename = null;
        if (!string.Equals(storedName, lastForm.Name, StringComparison.Ordinal))
        {
            if (storedName is null || last.Node["$asset"] is not JsonObject spec) return true;
            rename = spec;
        }
        var hasVariants = type.Fields.Any(f => f.Localized);
        var locales = new HashSet<string>(StringComparer.Ordinal) { readLocale };
        if (hasVariants)
        {
            foreach (var locale in read["sys"]?["locales"]?.AsArray().Select(l => (string?)l).Where(l => l is not null) ?? []) locales.Add(locale!);
            foreach (var occurrence in occurrences) locales.Add(occurrence.Locale);
        }
        var stored = new Dictionary<string, JsonObject?>(StringComparer.Ordinal);
        foreach (var locale in locales) stored[locale] = await FieldsAtAsync(asset, read, type, computed, readLocale, locale).ConfigureAwait(false);
        var changes = new List<(ManifestField Field, JsonNode? Stored, JsonObject Target, string RawKey, JsonNode? Before, bool HasBefore)>();
        foreach (var field in type.Fields.Where(f => !computed.Contains(f.Key) && f.Key != "blob"))
        {
            var localized = hasVariants && field.Localized;
            IEnumerable<string?> fieldLocales = localized ? [.. locales] : [null];
            foreach (var fieldLocale in fieldLocales)
            {
                // A key the answer doesn't have is withheld: what the plan says of it stays.
                var here = fieldLocale is null ? fieldsHere : stored.GetValueOrDefault(fieldLocale);
                if (here is null || !here.ContainsKey(field.Key)) continue;
                var setter = occurrences.LastOrDefault(o => o.Fields.ContainsKey(field.Key) && (!localized || string.Equals(o.Locale, fieldLocale, StringComparison.OrdinalIgnoreCase)));
                var value = here[field.Key];
                if (_mapper.Same(value, setter is not null ? setter.Fields[field.Key].Value : PlanValues.Fill(field), true, field)) continue;
                if (field.Key is "type" || field.Key.StartsWith('$') || Walk(value).OfType<JsonValue>().Any(n =>
                    n.GetValueKind() == JsonValueKind.String && n.GetValue<string>() is { } reference && !string.Equals(reference, asset, StringComparison.OrdinalIgnoreCase)
                    && _values.ContainsKey(reference) && !_mapper.HasKey(reference))) return true;
                var target = setter ?? (localized ? occurrences.LastOrDefault(o => string.Equals(o.Locale, fieldLocale, StringComparison.OrdinalIgnoreCase)) : occurrences[^1]);
                if (target is null) return true;
                var rawKey = setter is not null ? setter.Fields[field.Key].RawKey : field.Key;
                changes.Add((field, value, target.Node, rawKey, target.Node.TryGetPropertyValue(rawKey, out var before) ? before : null, target.Node.ContainsKey(rawKey)));
            }
        }
        foreach (var change in changes) change.Target[change.RawKey] = _mapper.MapField(change.Stored, change.Before, change.HasBefore, change.Field, $"{asset}.{change.Field.Key}");
        if (rename is not null) rename["name"] = storedName;
        return false;
    }
    public async Task<OwnImage> OwnEntryAsync(string asset, IReadOnlyList<JsonObject> steps, bool publishedAt)
    {
        var export = _export ?? throw new InvalidOperationException("No export.");
        var read = _reads[asset];
        var type = export.Schema.Types.FirstOrDefault(t => t.Key == (string?)read["type"]) ?? throw new InvalidOperationException($"No type for asset {asset}.");
        var defaultLocale = export.Schema.Sites.FirstOrDefault()?.DefaultLocale ?? "en";
        var readLocale = Text(read["locale"]) ?? defaultLocale;
        var computed = (type.Computed ?? []).Select(f => f.Key).ToHashSet(StringComparer.Ordinal);
        var references = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var keep = await WithheldPlanFieldsAsync(asset, steps, type, readLocale, defaultLocale, computed).ConfigureAwait(false);
        var fields = PlanExport.Fields(read["fields"] as JsonObject, export.Schema, type, computed, null, references, export.ReferenceNodes);
        var rawBlob = (read["fields"] as JsonObject)?["blob"] as JsonObject;
        var storedSha = Text(rawBlob?["sha256"])?.ToLowerInvariant();
        string? planFile = null;
        if (storedSha is not null && _values.TryGetValue(asset, out var values))
        {
            foreach (var value in values)
            {
                var form = await ReadAsync(value).ConfigureAwait(false);
                if (form.FileReference is not null && form.Shas.Contains(storedSha, StringComparer.OrdinalIgnoreCase)) { planFile = form.FileReference; break; }
            }
        }
        fields["blob"] = planFile is not null
            ? new JsonObject { ["$blob"] = planFile, ["name"] = Text(rawBlob?["name"]), ["focalPoint"] = rawBlob?["focalPoint"]?.DeepClone() }
            : await PlanExport.ExportBlobAsync(_connection, read, _folder, _ct).ConfigureAwait(false);
        var visibility = PlanExport.OwnVisibility(_connection, read);
        var create = new JsonObject { ["create"] = type.Key, ["id"] = asset };
        if ((string?)read["sys"]?["site"] is { } site) create["site"] = site;
        if ((string?)read["locale"] is { } locale) create["locale"] = locale;
        if (visibility is { } own && !PlanExport.IsPublic(own)) create["visibility"] = own.DeepClone();
        var firstPublished = new List<string>();
        void FirstPublished(JsonObject entryRead)
        {
            if ((string?)entryRead["sys"]?["firstPublishedAt"] is { } at) firstPublished.Add(at);
        }
        if (publishedAt) FirstPublished(read);
        create["fields"] = fields;
        var entrySteps = new List<JsonObject> { create };
        foreach (var other in read["sys"]?["locales"]?.AsArray().Select(l => (string?)l).Where(l => l is not null && l != (string?)read["locale"]) ?? [])
        {
            var localeRead = (await Exec.RunAsync(_connection, "entries.get", new JsonObject { ["entry"] = asset, ["locale"] = other }, new ExecOptions(), _ct).ConfigureAwait(false)).Data!.AsObject();
            if (publishedAt) FirstPublished(localeRead);
            entrySteps.Add(new JsonObject
            {
                ["set"] = (string?)read["id"],
                ["locale"] = other,
                ["fields"] = PlanExport.Fields(localeRead["fields"] as JsonObject, export.Schema, type, computed, type.Fields.Where(f => f.Localized).Select(f => f.Key).ToHashSet(StringComparer.Ordinal), references, export.ReferenceNodes),
            });
        }
        if (publishedAt && firstPublished.Count > 0)
        {
            create["publishedAt"] = firstPublished.MinBy(at => DateTimeOffset.Parse(at, System.Globalization.CultureInfo.InvariantCulture));
        }
        return new OwnImage(new PlanExport.Exported(entrySteps, references, null, (string?)read["sys"]?["site"], false, type, visibility is not null), keep);
    }
    private async Task<List<(string Locale, string Field, JsonNode? Value)>> WithheldPlanFieldsAsync(string asset, IReadOnlyList<JsonObject> steps, ManifestType type,
        string readLocale, string defaultLocale, HashSet<string> computed)
    {
        var occurrences = await OccurrencesAsync(asset, steps, type, defaultLocale).ConfigureAwait(false);
        if (occurrences.Count == 0) return [];
        var hasVariants = type.Fields.Any(f => f.Localized);
        var locales = new HashSet<string>(StringComparer.Ordinal) { readLocale };
        if (_reads[asset]["sys"]?["locales"] is JsonArray known)
        {
            foreach (var locale in known.Select(l => (string?)l).Where(l => l is not null)) locales.Add(locale!);
        }
        foreach (var occurrence in occurrences) locales.Add(occurrence.Locale);
        var stored = new Dictionary<string, JsonObject?>(StringComparer.Ordinal);
        foreach (var locale in locales) stored[locale] = await FieldsAtAsync(asset, _reads[asset], type, computed, readLocale, locale).ConfigureAwait(false);
        var keep = new List<(string Locale, string Field, JsonNode? Value)>();
        foreach (var field in type.Fields.Where(f => !computed.Contains(f.Key) && f.Key != "blob"))
        {
            var localized = hasVariants && field.Localized;
            IEnumerable<string?> fieldLocales = localized ? [.. locales] : [null];
            foreach (var fieldLocale in fieldLocales)
            {
                if ((fieldLocale is null ? stored[readLocale] : stored.GetValueOrDefault(fieldLocale)) is { } here && here.ContainsKey(field.Key)) continue;
                var setter = occurrences.LastOrDefault(o => o.Fields.ContainsKey(field.Key) && (!localized || string.Equals(o.Locale, fieldLocale, StringComparison.OrdinalIgnoreCase)));
                if (setter is null) continue;
                keep.Add((fieldLocale ?? readLocale, field.Key, setter.Fields[field.Key].Value?.DeepClone()));
                _connection.Output.Warnings.Add($"The host didn't give the field '{field.Key}' of the asset {asset}, so the plan's value is kept in the image's own step.");
            }
        }
        return keep;
    }
    public void KeepUnreadFields(OwnImage own, JsonObject create, IReadOnlyList<JsonObject> sets, string createLocale)
    {
        foreach (var (locale, field, value) in own.Keep)
        {
            var target = string.Equals(locale, createLocale, StringComparison.OrdinalIgnoreCase)
                ? create["fields"] as JsonObject
                : sets.FirstOrDefault(s => string.Equals((string?)s["locale"], locale, StringComparison.OrdinalIgnoreCase))?["fields"] as JsonObject;
            if (target is not null) target[field] = value?.DeepClone();
        }
    }
    public async Task RewriteAssetUsesAsync(IEnumerable<JsonObject> steps, string asset, string key)
    {
        foreach (var step in steps)
        {
            if (step["fields"] is not JsonObject fields) continue;
            var stack = new Stack<(JsonNode? Node, Action<JsonNode?> Set)>();
            foreach (var (name, value) in fields.ToList()) { var property = name; stack.Push((value, node => fields[property] = node)); }
            while (stack.TryPop(out var current))
            {
                if (current.Node is JsonObject assetNode && assetNode.ContainsKey("$asset"))
                {
                    if ((await ReadAsync(assetNode).ConfigureAwait(false)).Ids.Contains(asset, StringComparer.OrdinalIgnoreCase)) current.Set(new JsonObject { ["$key"] = key });
                    continue;
                }
                if (current.Node is JsonObject obj)
                {
                    foreach (var (name, child) in obj.ToList()) { var property = name; stack.Push((child, node => obj[property] = node)); }
                }
                else if (current.Node is JsonArray array)
                {
                    for (var i = 0; i < array.Count; i++) { var index = i; stack.Push((array[index], node => array[index] = node)); }
                }
            }
        }
    }
    public sealed record OwnImage(PlanExport.Exported Entry, IReadOnlyList<(string Locale, string Field, JsonNode? Value)> Keep);
    private sealed record Occurrence(JsonObject Node, string Locale, Dictionary<string, (string RawKey, JsonNode? Value)> Fields);
    private static string CanonicalAssetField(ManifestType type, string key)
    {
        var end = key.IndexOfAny(['.', '[']);
        var head = end < 0 ? key : key[..end];
        if (type.Fields.Any(f => f.Key == head)) return key;
        var renamed = type.Fields.FirstOrDefault(f => f.RenamedFrom?.Contains(head) == true);
        return renamed is null ? key : renamed.Key + key[head.Length..];
    }
    private static IEnumerable<JsonObject> AssetNodesInOrder(JsonNode? node)
    {
        var pending = new Stack<JsonNode?>([node]);
        while (pending.TryPop(out var current))
        {
            if (current is JsonObject o && o.ContainsKey("$asset")) { yield return o; continue; }
            if (current is JsonObject obj)
            {
                var children = obj.Select(p => p.Value).ToList();
                for (var i = children.Count - 1; i >= 0; i--) if (children[i] is not null) pending.Push(children[i]);
            }
            else if (current is JsonArray array)
            {
                for (var i = array.Count - 1; i >= 0; i--) if (array[i] is not null) pending.Push(array[i]);
            }
        }
    }
    private static IEnumerable<JsonNode> Walk(JsonNode? node)
    {
        var pending = new Stack<JsonNode?>([node]);
        while (pending.TryPop(out var current))
        {
            if (current is JsonObject obj)
            {
                yield return obj;
                foreach (var (_, child) in obj) pending.Push(child);
            }
            else if (current is JsonArray array) foreach (var child in array) pending.Push(child);
            else if (current is JsonValue value) yield return value;
        }
    }
    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;
}
