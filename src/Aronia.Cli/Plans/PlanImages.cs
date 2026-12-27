using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Cli.Commands;
using Aronia.Cli.Host;
using Aronia.Cli.Manifest;

namespace Aronia.Cli.Plans;

/// <summary>The images a plan makes with <c>$asset</c> values for <c>export --into</c>: a value's hashes and ids, an edit written back, the image's own step and what the host withheld.</summary>
internal sealed class PlanImages
{
    private readonly Connection _connection;
    private readonly string _folder;
    private readonly string _display;
    private readonly Guid _ns;
    private readonly IReadOnlyDictionary<string, JsonObject> _originals;
    private readonly Func<JsonNode?, string?> _target;
    private readonly CancellationToken _ct;

    private PlanExport.Export? _export;
    private PlanValueMapper? _mapper;

    private readonly Dictionary<string, List<JsonObject>> _values = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<JsonObject, List<string>> _idsByNode = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, List<string>> _madeBy = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _fileShas = new(StringComparer.Ordinal);
    private readonly Dictionary<string, JsonObject> _reads = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, JsonArray> _visibility = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string?> _blobNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string Asset, string Locale), JsonObject?> _fields = [];
    private readonly Dictionary<(string Asset, string Locale), JsonObject?> _localeReads = [];
    private readonly Dictionary<JsonObject, AssetForm> _forms = new(ReferenceEqualityComparer.Instance);

    private Dictionary<string, List<RawWriter>>? _writers;
    private int _writerWalks;
    private int _writerNodes;

    public PlanImages(Connection connection, string folder, string display, Guid ns, IReadOnlyDictionary<string, JsonObject> originals,
        Func<JsonNode?, string?> target, CancellationToken ct)
    {
        _connection = connection;
        _folder = folder;
        _display = display;
        _ns = ns;
        _originals = originals;
        _target = target;
        _ct = ct;
    }

    public Dictionary<string, List<JsonObject>> Values => _values;

    public Dictionary<JsonObject, List<string>> IdsByNode => _idsByNode;

    public Dictionary<string, List<string>> MadeBy => _madeBy;

    public Dictionary<string, List<string>> FileShas => _fileShas;

    public IReadOnlyDictionary<string, JsonObject> Reads => _reads;

    public IReadOnlyDictionary<string, JsonArray> Visibility => _visibility;

    public int WriterWalks => _writerWalks;

    public int WriterNodesVisited => _writerNodes;

    public void Attach(PlanExport.Export export, PlanValueMapper mapper)
    {
        _export = export;
        _mapper = mapper;
    }

    public void Forget(string asset)
    {
        _values.Remove(asset);
        _visibility.Remove(asset);
    }

    public void InvalidateWriters() => _writers = null;

    private sealed record AssetForm(List<string> Shas, List<string> Ids, string? FileReference, string? Name);

    private sealed record RawWriter(JsonObject Target, string Locale, Dictionary<string, (string RawKey, JsonNode? Value)> Fields, AssetForm? Form);

    private sealed record Occurrence(JsonObject Target, string Locale, Dictionary<string, (string RawKey, JsonNode? Value)> Fields, AssetForm? Form);

    private async Task<AssetForm> ReadAsync(JsonObject node)
    {
        if (_forms.TryGetValue(node, out var known))
        {
            return known;
        }
        AssetForm form;
        switch (node["$asset"])
        {
            case JsonValue scalar when scalar.GetValueKind() == JsonValueKind.String && scalar.GetValue<string>() is { } text:
                if (text.Length > 1 && text[0] == '@')
                {
                    var shas = await ShasAsync(text).ConfigureAwait(false);
                    form = new AssetForm(shas, [.. shas.Select(sha => Id(sha))], text, Path.GetFileName(text[1..].Replace('\\', '/')));
                }
                else if (text.Length == 64 && text.All(char.IsAsciiHexDigit))
                {
                    var sha = text.ToLowerInvariant();
                    form = new AssetForm([sha], [Id(sha)], null, await BlobNameAsync(sha).ConfigureAwait(false));
                }
                else
                {
                    form = new AssetForm([], [], null, null);
                }
                break;
            case JsonObject blob when (string?)blob["sha256"] is { Length: 64 } hash && hash.All(char.IsAsciiHexDigit):
                var lower = hash.ToLowerInvariant();
                form = new AssetForm([lower], [Id(lower)], null, Text(blob["name"]) ?? await BlobNameAsync(lower).ConfigureAwait(false));
                break;
            default:
                form = new AssetForm([], [], null, null);
                break;
        }
        return _forms[node] = form;
    }

    private string Id(string sha) => DeterministicIds.Create(_ns, "asset:" + sha).ToString();

    private async Task<string?> BlobNameAsync(string sha)
    {
        if (_blobNames.TryGetValue(sha, out var known))
        {
            return known;
        }
        string? name = null;
        try
        {
            name = Text((await Exec.RunAsync(_connection, "uploads.get", new JsonObject { ["sha256"] = sha }, new ExecOptions(), _ct).ConfigureAwait(false)).Data?["name"]);
        }
        catch (CliProblemException e) when (e.Problem.Code is "not_found" or "refused")
        {
        }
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
            if (step["fields"] is not JsonObject fields)
            {
                continue;
            }
            foreach (var value in AssetNodesInOrder(fields))
            {
                var form = await ReadAsync(value).ConfigureAwait(false);
                foreach (var id in form.Ids)
                {
                    AddUse(id, value);
                }
                if (form.FileReference is not null)
                {
                    _madeBy[form.FileReference] = form.Ids;
                }
            }
            foreach (var value in Walk(fields).OfType<JsonObject>())
            {
                if (Text(value["$blob"]) is { Length: > 1 } reference && reference[0] == '@')
                {
                    _ = await ShasAsync(reference).ConfigureAwait(false);
                }
            }
        }
    }

    private void AddUse(string asset, JsonObject value)
    {
        if (!_idsByNode.TryGetValue(value, out var ids))
        {
            _idsByNode[value] = ids = [];
        }
        if (ids.Contains(asset, StringComparer.OrdinalIgnoreCase))
        {
            return;
        }
        ids.Add(asset);
        if (!_values.TryGetValue(asset, out var values))
        {
            _values[asset] = values = [];
        }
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
                if (PlanExport.OwnVisibility(_connection, read) is { } own)
                {
                    _visibility[asset] = own;
                }
            }
            catch (CliProblemException e) when (e.Problem.Code == "not_found")
            {
                _connection.Output.Warnings.Add($"The host has no asset {asset} to read (it may be deleted), so what the plan says of its visibility stays as it was.");
            }
        }
    }

    private async Task<JsonObject?> LocaleReadAsync(string asset, JsonObject read, string locale, string readLocale)
    {
        if (locale == readLocale)
        {
            return read;
        }
        if (_localeReads.TryGetValue((asset, locale), out var known))
        {
            return known;
        }
        if (read["sys"]?["locales"] is not JsonArray locales || !locales.Any(l => (string?)l == locale))
        {
            return _localeReads[(asset, locale)] = null;
        }
        try
        {
            var localeRead = (await Exec.RunAsync(_connection, "entries.get", new JsonObject { ["entry"] = asset, ["locale"] = locale }, new ExecOptions(), _ct).ConfigureAwait(false)).Data!.AsObject();
            return _localeReads[(asset, locale)] = localeRead;
        }
        catch (CliProblemException e) when (e.Problem.Code == "not_found")
        {
            return _localeReads[(asset, locale)] = null;
        }
    }

    private async Task<JsonObject?> FieldsAtAsync(string asset, JsonObject read, ManifestType type, HashSet<string> computed, string readLocale, string locale)
    {
        if (_fields.TryGetValue((asset, locale), out var known))
        {
            return known;
        }
        JsonObject? fields = null;
        if (locale == readLocale)
        {
            fields = PlanExport.Fields(read["fields"] as JsonObject, _export!.Schema, type, computed, null, [], _export.ReferenceNodes);
        }
        else if (await LocaleReadAsync(asset, read, locale, readLocale).ConfigureAwait(false) is { } localeRead)
        {
            fields = PlanExport.Fields(localeRead["fields"] as JsonObject, _export!.Schema, type, computed, null, [], _export.ReferenceNodes);
        }
        return _fields[(asset, locale)] = fields;
    }

    private string DefaultLocale => _export?.Schema.Sites.FirstOrDefault()?.DefaultLocale ?? "en";

    private async Task EnsureWritersAsync(IReadOnlyList<JsonObject> steps)
    {
        if (_writers is not null)
        {
            return;
        }
        var defaultLocale = DefaultLocale;
        var writers = new Dictionary<string, List<RawWriter>>(StringComparer.OrdinalIgnoreCase);
        _writerWalks++;
        foreach (var step in steps)
        {
            if (step["fields"] is not JsonObject fields)
            {
                continue;
            }
            _writerNodes++;
            var locale = Text(step["locale"]) ?? defaultLocale;
            foreach (var node in AssetNodesInOrder(fields))
            {
                _writerNodes++;
                var form = await ReadAsync(node).ConfigureAwait(false);
                var rawFields = RawFields(node, skipDirectives: true);
                var writer = new RawWriter(node, locale, rawFields, form);
                foreach (var id in form.Ids)
                {
                    AddWriter(writers, id, writer);
                }
            }
            if (_target(step["set"]) is { } target)
            {
                AddWriter(writers, target, new RawWriter(fields, locale, RawFields(fields, skipDirectives: false), null));
            }
        }
        _writers = writers;
    }

    private static Dictionary<string, (string RawKey, JsonNode? Value)> RawFields(JsonObject fields, bool skipDirectives)
    {
        var raw = new Dictionary<string, (string RawKey, JsonNode? Value)>(StringComparer.Ordinal);
        foreach (var (name, value) in fields)
        {
            if (skipDirectives && name is "$asset" or "type")
            {
                continue;
            }
            raw[name] = (name, value);
        }
        return raw;
    }

    private static void AddWriter(Dictionary<string, List<RawWriter>> writers, string asset, RawWriter writer)
    {
        if (!writers.TryGetValue(asset, out var list))
        {
            writers[asset] = list = [];
        }
        list.Add(writer);
    }

    private List<Occurrence> OccurrencesOf(string asset, ManifestType type)
    {
        if (_writers is null || !_writers.TryGetValue(asset, out var writers))
        {
            return [];
        }
        var occurrences = new List<Occurrence>(writers.Count);
        foreach (var writer in writers)
        {
            var fields = new Dictionary<string, (string RawKey, JsonNode? Value)>(StringComparer.Ordinal);
            foreach (var (rawKey, field) in writer.Fields)
            {
                var canonical = CanonicalAssetField(type, rawKey);
                if (!fields.ContainsKey(canonical))
                {
                    fields[canonical] = field;
                }
            }
            occurrences.Add(new Occurrence(writer.Target, writer.Locale, fields, writer.Form));
        }
        return occurrences;
    }

    private async Task<List<Occurrence>> OccurrencesAsync(string asset, IReadOnlyList<JsonObject> steps, ManifestType type)
    {
        await EnsureWritersAsync(steps).ConfigureAwait(false);
        return OccurrencesOf(asset, type);
    }

    /// <summary>Collects the writers of every image in one walk; for tests of how many walks a plan takes.</summary>
    internal Task BuildWritersAsync(IReadOnlyList<JsonObject> steps) => EnsureWritersAsync(steps);

    internal int WriterCount(string asset) => _writers is not null && _writers.TryGetValue(asset, out var writers) ? writers.Count : 0;

    public async Task<bool> SyncFieldsAsync(string asset, IReadOnlyList<JsonObject> steps)
    {
        if (_originals.ContainsKey(asset) || !_reads.TryGetValue(asset, out var read) || _export is null || _mapper is null)
        {
            return false;
        }
        var type = _export.Schema.Types.FirstOrDefault(t => t.Key == (string?)read["type"]);
        if (type is null)
        {
            return false;
        }
        var defaultLocale = _export.Schema.Sites.FirstOrDefault()?.DefaultLocale ?? "en";
        var readLocale = Text(read["locale"]) ?? defaultLocale;
        var computed = (type.Computed ?? []).Select(f => f.Key).ToHashSet(StringComparer.Ordinal);
        var occurrences = await OccurrencesAsync(asset, steps, type).ConfigureAwait(false);
        if (occurrences.Count == 0)
        {
            return false;
        }
        var fieldsHere = await FieldsAtAsync(asset, read, type, computed, readLocale, readLocale).ConfigureAwait(false);
        if (fieldsHere?["blob"] is not JsonObject storedBlob)
        {
            return true;
        }
        var blob = StoredBlob(storedBlob);
        var blobWriter = occurrences.LastOrDefault(o => o.Form is not null || o.Fields.ContainsKey("blob"));
        if (blobWriter is null)
        {
            return true;
        }
        JsonObject? rename = null;
        string? renameTo = null;
        var directBlobChanged = false;
        var blobField = type.Fields.FirstOrDefault(f => f.Key == "blob");
        if (blobWriter.Form is { } form)
        {
            var expectedSha = form.Shas.FirstOrDefault(sha => string.Equals(Id(sha), asset, StringComparison.OrdinalIgnoreCase));
            if (!string.Equals((string?)blob["sha256"], expectedSha, StringComparison.OrdinalIgnoreCase) || !IsNull(blob["focalPoint"]))
            {
                return true;
            }
            var storedName = (string?)blob["name"];
            if (!string.Equals(storedName, form.Name, StringComparison.Ordinal))
            {
                if (storedName is null || blobWriter.Target["$asset"] is not JsonObject spec)
                {
                    return true;
                }
                rename = spec;
                renameTo = storedName;
            }
        }
        else
        {
            if (blobField is null)
            {
                return true;
            }
            var planBlob = blobWriter.Fields["blob"].Value;
            directBlobChanged = !_mapper.Same(blob, planBlob, true, blobField);
        }
        var hasVariants = type.Fields.Any(f => f.Localized);
        var locales = new HashSet<string>(StringComparer.Ordinal) { readLocale };
        if (hasVariants)
        {
            foreach (var locale in read["sys"]?["locales"]?.AsArray().Select(l => (string?)l).Where(l => l is not null) ?? [])
            {
                locales.Add(locale!);
            }
            foreach (var occurrence in occurrences)
            {
                locales.Add(occurrence.Locale);
            }
        }
        var stored = new Dictionary<string, JsonObject?>(StringComparer.Ordinal);
        foreach (var locale in locales)
        {
            stored[locale] = await FieldsAtAsync(asset, read, type, computed, readLocale, locale).ConfigureAwait(false);
        }
        var changes = new List<(ManifestField Field, JsonNode? Stored, JsonObject Target, string RawKey, JsonNode? Before, bool HasBefore)>();
        foreach (var field in type.Fields.Where(f => !computed.Contains(f.Key) && f.Key != "blob"))
        {
            var localized = hasVariants && field.Localized;
            IEnumerable<string?> fieldLocales = localized ? [.. locales] : [null];
            foreach (var fieldLocale in fieldLocales)
            {
                // A key the answer doesn't have is withheld: what the plan says of it stays.
                var here = fieldLocale is null ? fieldsHere : stored.GetValueOrDefault(fieldLocale);
                if (here is null || !here.ContainsKey(field.Key))
                {
                    continue;
                }
                var setter = occurrences.LastOrDefault(o => o.Fields.ContainsKey(field.Key) && (!localized || string.Equals(o.Locale, fieldLocale, StringComparison.OrdinalIgnoreCase)));
                var value = here[field.Key];
                if (_mapper.Same(value, setter is not null ? setter.Fields[field.Key].Value : PlanValues.Fill(field), true, field))
                {
                    continue;
                }
                if (field.Key is "type" || field.Key.StartsWith('$') || Walk(value).OfType<JsonValue>().Any(n =>
                    n.GetValueKind() == JsonValueKind.String && n.GetValue<string>() is { } reference && !string.Equals(reference, asset, StringComparison.OrdinalIgnoreCase)
                    && _values.ContainsKey(reference) && !_mapper.HasKey(reference)))
                {
                    return true;
                }
                var target = setter ?? (localized
                    ? occurrences.LastOrDefault(o => o.Form is not null && string.Equals(o.Locale, fieldLocale, StringComparison.OrdinalIgnoreCase))
                    : occurrences.LastOrDefault(o => o.Form is not null));
                if (target is null)
                {
                    return true;
                }
                var rawKey = setter is not null ? setter.Fields[field.Key].RawKey : field.Key;
                changes.Add((field, value, target.Target, rawKey, target.Target.TryGetPropertyValue(rawKey, out var before) ? before : null, target.Target.ContainsKey(rawKey)));
            }
        }
        var changed = directBlobChanged;
        if (directBlobChanged && blobField is not null)
        {
            var blobChange = await WriteChangedBlobAsync(asset, blob, blobWriter, blobField, read).ConfigureAwait(false);
            if (blobChange)
            {
                changed = true;
            }
            else
            {
                return true;
            }
        }
        foreach (var change in changes)
        {
            change.Target[change.RawKey] = _mapper.MapField(change.Stored, change.Before, change.HasBefore, change.Field, $"{asset}.{change.Field.Key}");
        }
        if (changes.Count > 0)
        {
            changed = true;
        }
        if (rename is not null && renameTo is not null)
        {
            rename["name"] = renameTo;
            changed = true;
        }
        if (changed)
        {
            InvalidateWriters();
        }
        return false;
    }

    private async Task<bool> WriteChangedBlobAsync(string asset, JsonObject blob, Occurrence writer, ManifestField blobField, JsonObject read)
    {
        var entry = writer.Fields["blob"];
        var planBlob = entry.Value;
        if (planBlob is JsonObject directive && Text(directive["$blob"]) is { Length: > 1 } reference && reference[0] == '@')
        {
            var shas = await ShasAsync(reference).ConfigureAwait(false);
            var expected = shas.Count > 0 ? shas[^1] : null;
            if (string.Equals((string?)blob["sha256"], expected, StringComparison.OrdinalIgnoreCase))
            {
                var storedName = Text(blob["name"]);
                var effectiveName = Text(directive["name"]) ?? Path.GetFileName(reference[1..].Replace('\\', '/'));
                if (!string.Equals(storedName, effectiveName, StringComparison.Ordinal))
                {
                    if (storedName is null)
                    {
                        return false;
                    }
                    directive["name"] = storedName;
                }
                var focalPoint = blob["focalPoint"];
                if (!IsNull(focalPoint))
                {
                    if (!directive.ContainsKey("focalPoint") || !JsonNode.DeepEquals(directive["focalPoint"], focalPoint))
                    {
                        directive["focalPoint"] = focalPoint!.DeepClone();
                    }
                }
                else if (directive.ContainsKey("focalPoint") && !IsNull(directive["focalPoint"]))
                {
                    directive.Remove("focalPoint");
                }
                return true;
            }
            writer.Target[entry.RawKey] = await PlanExport.ExportBlobAsync(_connection, read, _folder, _ct).ConfigureAwait(false);
            return true;
        }
        if (planBlob is JsonObject explicitBlob && Text(explicitBlob["sha256"]) is { Length: > 0 } planSha
            && !string.Equals((string?)blob["sha256"], planSha, StringComparison.OrdinalIgnoreCase))
        {
            writer.Target[entry.RawKey] = await PlanExport.ExportBlobAsync(_connection, read, _folder, _ct).ConfigureAwait(false);
            return true;
        }
        var mapped = _mapper!.MapField(blob, planBlob, true, blobField, $"{asset}.blob");
        writer.Target[entry.RawKey] = mapped;
        return true;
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
                if (form.FileReference is not null && form.Shas.Contains(storedSha, StringComparer.OrdinalIgnoreCase))
                {
                    planFile = form.FileReference;
                    break;
                }
            }
        }
        fields["blob"] = planFile is not null
            ? new JsonObject { ["$blob"] = planFile, ["name"] = Text(rawBlob?["name"]), ["focalPoint"] = rawBlob?["focalPoint"]?.DeepClone() }
            : await PlanExport.ExportBlobAsync(_connection, read, _folder, _ct).ConfigureAwait(false);
        var visibility = PlanExport.OwnVisibility(_connection, read);
        var create = new JsonObject { ["create"] = type.Key, ["id"] = asset };
        if ((string?)read["sys"]?["site"] is { } site)
        {
            create["site"] = site;
        }
        if ((string?)read["locale"] is { } locale)
        {
            create["locale"] = locale;
        }
        if (visibility is { } own && !PlanExport.IsPublic(own))
        {
            create["visibility"] = own.DeepClone();
        }
        var firstPublished = new List<string>();
        void FirstPublished(JsonObject entryRead)
        {
            if ((string?)entryRead["sys"]?["firstPublishedAt"] is { } at)
            {
                firstPublished.Add(at);
            }
        }
        if (publishedAt)
        {
            FirstPublished(read);
        }
        create["fields"] = fields;
        var entrySteps = new List<JsonObject> { create };
        foreach (var other in read["sys"]?["locales"]?.AsArray().Select(l => (string?)l).Where(l => l is not null && l != (string?)read["locale"]) ?? [])
        {
            var localeRead = await LocaleReadAsync(asset, read, other!, readLocale).ConfigureAwait(false);
            if (localeRead is null)
            {
                continue;
            }
            if (publishedAt)
            {
                FirstPublished(localeRead);
            }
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
        var occurrences = await OccurrencesAsync(asset, steps, type).ConfigureAwait(false);
        if (occurrences.Count == 0)
        {
            return [];
        }
        var hasVariants = type.Fields.Any(f => f.Localized);
        var locales = new HashSet<string>(StringComparer.Ordinal) { readLocale };
        if (_reads[asset]["sys"]?["locales"] is JsonArray known)
        {
            foreach (var locale in known.Select(l => (string?)l).Where(l => l is not null))
            {
                locales.Add(locale!);
            }
        }
        foreach (var occurrence in occurrences)
        {
            locales.Add(occurrence.Locale);
        }
        var stored = new Dictionary<string, JsonObject?>(StringComparer.Ordinal);
        foreach (var locale in locales)
        {
            stored[locale] = await FieldsAtAsync(asset, _reads[asset], type, computed, readLocale, locale).ConfigureAwait(false);
        }
        var keep = new List<(string Locale, string Field, JsonNode? Value)>();
        foreach (var field in type.Fields.Where(f => !computed.Contains(f.Key) && f.Key != "blob"))
        {
            var localized = hasVariants && field.Localized;
            IEnumerable<string?> fieldLocales = localized ? [.. locales] : [null];
            foreach (var fieldLocale in fieldLocales)
            {
                if ((fieldLocale is null ? stored[readLocale] : stored.GetValueOrDefault(fieldLocale)) is { } here && here.ContainsKey(field.Key))
                {
                    continue;
                }
                var setter = occurrences.LastOrDefault(o => o.Fields.ContainsKey(field.Key) && (!localized || string.Equals(o.Locale, fieldLocale, StringComparison.OrdinalIgnoreCase)));
                if (setter is null)
                {
                    continue;
                }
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
            if (target is not null)
            {
                target[field] = value?.DeepClone();
            }
        }
    }

    public async Task RewriteAssetUsesAsync(IEnumerable<JsonObject> steps, string asset, string key)
    {
        var changed = false;
        foreach (var step in steps)
        {
            if (step["fields"] is not JsonObject fields)
            {
                continue;
            }
            var stack = new Stack<(JsonNode? Node, Action<JsonNode?> Set)>();
            foreach (var (name, value) in fields.ToList())
            {
                var property = name;
                stack.Push((value, node => fields[property] = node));
            }
            while (stack.TryPop(out var current))
            {
                if (current.Node is JsonObject assetNode && assetNode.ContainsKey("$asset"))
                {
                    if ((await ReadAsync(assetNode).ConfigureAwait(false)).Ids.Contains(asset, StringComparer.OrdinalIgnoreCase))
                    {
                        current.Set(new JsonObject { ["$key"] = key });
                        changed = true;
                    }
                    // Stop at the asset node: whether it was replaced or not, its own fields are not walked.
                    continue;
                }
                if (current.Node is JsonObject obj)
                {
                    foreach (var (name, child) in obj.ToList())
                    {
                        var property = name;
                        stack.Push((child, node => obj[property] = node));
                    }
                }
                else if (current.Node is JsonArray array)
                {
                    for (var i = 0; i < array.Count; i++)
                    {
                        var index = i;
                        stack.Push((array[index], node => array[index] = node));
                    }
                }
            }
        }
        if (changed)
        {
            InvalidateWriters();
        }
    }

    public sealed record OwnImage(PlanExport.Exported Entry, IReadOnlyList<(string Locale, string Field, JsonNode? Value)> Keep);

    private static string CanonicalAssetField(ManifestType type, string key)
    {
        var end = key.IndexOfAny(['.', '[']);
        var head = end < 0 ? key : key[..end];
        if (type.Fields.Any(f => f.Key == head))
        {
            return key;
        }
        var renamed = type.Fields.FirstOrDefault(f => f.RenamedFrom?.Contains(head) == true);
        return renamed is null ? key : renamed.Key + key[head.Length..];
    }

    private static IEnumerable<JsonObject> AssetNodesInOrder(JsonNode? node)
    {
        var pending = new Stack<JsonNode?>([node]);
        while (pending.TryPop(out var current))
        {
            if (current is JsonObject o && o.ContainsKey("$asset"))
            {
                yield return o;
                continue;
            }
            if (current is JsonObject obj)
            {
                var children = obj.Select(p => p.Value).ToList();
                for (var i = children.Count - 1; i >= 0; i--)
                {
                    if (children[i] is not null)
                    {
                        pending.Push(children[i]);
                    }
                }
            }
            else if (current is JsonArray array)
            {
                for (var i = array.Count - 1; i >= 0; i--)
                {
                    if (array[i] is not null)
                    {
                        pending.Push(array[i]);
                    }
                }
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

    private static JsonObject StoredBlob(JsonObject blob)
    {
        var result = new JsonObject();
        foreach (var key in new[] { "sha256", "name", "focalPoint" })
        {
            if (blob.TryGetPropertyValue(key, out var value) && !IsNull(value))
            {
                result[key] = value?.DeepClone();
            }
        }
        return result;
    }

    private static bool IsNull(JsonNode? node) =>
        node is null || node is JsonValue value && value.GetValueKind() == JsonValueKind.Null;

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;
}
