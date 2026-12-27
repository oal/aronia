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
    private readonly Func<JsonObject, string?> _entryOf;
    private readonly CancellationToken _ct;
    private readonly FileBatch? _files;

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
    private readonly Dictionary<JsonObject, string?> _valueLocales = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<(string Asset, string Locale)> _emptyWarnings = [];

    private Dictionary<string, List<Occurrence>>? _writers;

    public PlanImages(Connection connection, string folder, string display, Guid ns, IReadOnlyDictionary<string, JsonObject> originals,
        Func<JsonNode?, string?> target, Func<JsonObject, string?> entryOf, CancellationToken ct, FileBatch? files = null)
    {
        _connection = connection;
        _folder = folder;
        _display = display;
        _ns = ns;
        _originals = originals;
        _target = target;
        _entryOf = entryOf;
        _ct = ct;
        _files = files;
    }

    public Dictionary<string, List<JsonObject>> Values => _values;

    public Dictionary<JsonObject, List<string>> IdsByNode => _idsByNode;

    public Dictionary<string, List<string>> MadeBy => _madeBy;

    public Dictionary<string, List<string>> FileShas => _fileShas;

    public IReadOnlyDictionary<JsonObject, string?> ValueLocales => _valueLocales;

    public IReadOnlyDictionary<string, JsonObject> Reads => _reads;

    public IReadOnlyDictionary<string, JsonArray> Visibility => _visibility;

    public void Attach(PlanExport.Export export, PlanValueMapper mapper)
    {
        _export = export;
        _mapper = mapper;
    }

    public void Forget(string asset)
    {
        _visibility.Remove(asset);
    }

    public void InvalidateWriters() => _writers = null;

    internal sealed record AssetForm(List<string> Shas, List<string> Ids, string? FileReference, string? Name);

    internal sealed record Occurrence(PlanWriters.Writer Writer, AssetForm? Form, JsonObject Step);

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

    internal async Task<string?> BlobNameAsync(string sha)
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

    internal async Task<JsonNode?> WithBlobNameAsync(JsonNode? blob)
    {
        return PlanWriters.BlobShaWithoutName(blob) is { } sha
            ? PlanWriters.WithBlobName(blob, await BlobNameAsync(sha.ToLowerInvariant()).ConfigureAwait(false))
            : blob;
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
            var stepLocale = PlanWriters.Text(step["locale"]);
            foreach (var value in AssetNodesInOrder(fields))
            {
                var form = await ReadAsync(value).ConfigureAwait(false);
                _valueLocales.TryAdd(value, stepLocale);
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

    public async Task LoadReadsAsync(IEnumerable<string> held, PlanExport.Export export)
    {
        foreach (var asset in held.Order(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var read = (await Exec.RunAsync(_connection, "entries.get", new JsonObject { ["entry"] = asset }, new ExecOptions(), _ct).ConfigureAwait(false)).Data!.AsObject();
                // An image that has no variant in the site's default locale is read in the first locale it has, as
                // CollectAsync reads an exported entry: its step's locale and its localized fields follow that read.
                if (export.Schema.Types.FirstOrDefault(t => t.Key == (string?)read["type"]) is { } type)
                {
                    read = (await PlanExport.ReadExistingLocaleAsync(_connection, asset, read, type, export.Schema, _ct).ConfigureAwait(false)).AsObject();
                }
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

    private string DefaultLocale => _export is null ? "en" : PlanWriters.DefaultLocale(_export.Schema, null);

    private async Task EnsureWritersAsync(IReadOnlyList<JsonObject> steps)
    {
        if (_writers is not null)
        {
            return;
        }
        var writers = new Dictionary<string, List<Occurrence>>(StringComparer.OrdinalIgnoreCase);
        foreach (var step in steps)
        {
            if (step["fields"] is not JsonObject fields)
            {
                continue;
            }
            var locale = PlanWriters.Text(step["locale"]);
            if (step["create"] is not null && _entryOf(step) is { } created)
            {
                var createWriter = new PlanWriters.Writer(fields, locale, "create:" + (locale ?? ""));
                AddWriter(writers, created, new Occurrence(createWriter, null, step));
            }
            foreach (var node in AssetNodesInOrder(fields))
            {
                var form = await ReadAsync(node).ConfigureAwait(false);
                var writer = new PlanWriters.Writer(node, locale, "asset", Directives: true);
                foreach (var id in form.Ids)
                {
                    AddWriter(writers, id, new Occurrence(writer, form, step));
                }
            }
            if (_target(step["set"]) is { } target)
            {
                var writer = new PlanWriters.Writer(fields, locale, "set:" + (locale ?? ""));
                AddWriter(writers, target, new Occurrence(writer, null, step));
            }
        }
        _writers = writers;
    }

    private static void AddWriter(Dictionary<string, List<Occurrence>> writers, string asset, Occurrence writer)
    {
        if (!writers.TryGetValue(asset, out var list))
        {
            writers[asset] = list = [];
        }
        list.Add(writer);
    }

    private List<Occurrence> OccurrencesOf(string asset) =>
        _writers is not null && _writers.TryGetValue(asset, out var writers) ? writers : [];

    private async Task<List<Occurrence>> OccurrencesAsync(string asset, IReadOnlyList<JsonObject> steps)
    {
        await EnsureWritersAsync(steps).ConfigureAwait(false);
        return [.. OccurrencesOf(asset)];
    }

    /// <summary>
    /// The writers of an entry's or image's values in the order <paramref name="steps"/> gives: its create and set
    /// steps, and for an image its <c>$asset</c> values as its fields and blob. Callers invalidate the list when the
    /// steps or their fields change.
    /// </summary>
    public async Task<List<Occurrence>> WritersAsync(string target, IReadOnlyList<JsonObject> steps)
    {
        await EnsureWritersAsync(steps).ConfigureAwait(false);
        return [.. OccurrencesOf(target)];
    }

    /// <summary>The image ids an <c>$asset</c> value in a step's fields names.</summary>
    public async Task<IReadOnlyList<string>> AssetIdsInFieldsAsync(JsonNode? fields)
    {
        var ids = new List<string>();
        if (fields is not JsonObject objectFields)
        {
            return ids;
        }
        foreach (var node in AssetNodesInOrder(objectFields))
        {
            foreach (var id in (await ReadAsync(node).ConfigureAwait(false)).Ids)
            {
                if (!ids.Contains(id, StringComparer.OrdinalIgnoreCase))
                {
                    ids.Add(id);
                }
            }
        }
        return ids;
    }

    /// <summary>The asset ids an <c>$asset</c> value names, for any node including one cloned by export.</summary>
    public async Task<IReadOnlyList<string>> IdsOfAsync(JsonObject node) => (await ReadAsync(node).ConfigureAwait(false)).Ids;

    private sealed record ImageState(JsonObject Read, ManifestType Type, PlanWriters Types, string ReadLocale,
        HashSet<string> Computed, bool HasVariants, List<string> Locales, Dictionary<string, JsonObject?> Stored,
        JsonObject? FieldsHere, JsonObject? RawFields, bool HasBlob, List<Occurrence> Occurrences,
        List<PlanWriters.FieldValue> HostValues);

    private async Task<ImageState?> LoadStateAsync(string asset, IReadOnlyList<JsonObject> steps)
    {
        if (!_reads.TryGetValue(asset, out var read) || _export is null || _mapper is null)
        {
            return null;
        }
        var type = _export.Schema.Types.FirstOrDefault(t => t.Key == (string?)read["type"]);
        if (type is null)
        {
            return null;
        }
        var defaultLocale = DefaultLocale;
        var types = new PlanWriters(_export.Schema, type, defaultLocale);
        var readLocale = types.LocaleOf(Text(read["locale"]));
        var computed = (type.Computed ?? []).Select(f => f.Key).ToHashSet(StringComparer.Ordinal);
        var occurrences = await OccurrencesAsync(asset, steps).ConfigureAwait(false);
        var fieldsHere = await FieldsAtAsync(asset, read, type, computed, readLocale, readLocale).ConfigureAwait(false);
        var rawFields = read["fields"] as JsonObject;
        var hasBlob = rawFields?.ContainsKey("blob") == true;
        var hasVariants = type.Fields.Any(f => f.Localized);
        var locales = new List<string> { readLocale };
        if (hasVariants)
        {
            foreach (var locale in read["sys"]?["locales"]?.AsArray().Select(l => (string?)l).Where(l => l is not null) ?? [])
            {
                if (!locales.Contains(locale!, StringComparer.Ordinal))
                {
                    locales.Add(locale!);
                }
            }
            foreach (var occurrence in occurrences)
            {
                var locale = types.LocaleOf(occurrence.Writer.StepLocale);
                if (!locales.Contains(locale, StringComparer.Ordinal))
                {
                    locales.Add(locale);
                }
            }
        }
        var stored = new Dictionary<string, JsonObject?>(StringComparer.Ordinal);
        foreach (var locale in locales)
        {
            stored[locale] = locale == readLocale ? fieldsHere : await FieldsAtAsync(asset, read, type, computed, readLocale, locale).ConfigureAwait(false);
        }
        var hostValues = new List<PlanWriters.FieldValue>();
        foreach (var field in type.Fields.Where(f => !computed.Contains(f.Key) && f.Key != "blob"))
        {
            if (!hasVariants || !field.Localized)
            {
                if (fieldsHere is not null && fieldsHere.ContainsKey(field.Key))
                {
                    hostValues.Add(new PlanWriters.FieldValue(field, null, fieldsHere[field.Key]));
                }
                continue;
            }
            foreach (var locale in locales)
            {
                var here = stored.GetValueOrDefault(locale);
                if (here is not null && here.ContainsKey(field.Key))
                {
                    hostValues.Add(new PlanWriters.FieldValue(field, locale, here[field.Key]));
                }
            }
        }
        return new ImageState(read, type, types, readLocale, computed, hasVariants, locales, stored, fieldsHere, rawFields, hasBlob, occurrences, hostValues);
    }

    private static bool WritesField(ImageState state, Occurrence occurrence, ManifestField field, string? locale)
    {
        foreach (var (name, _) in occurrence.Writer.Target)
        {
            if (occurrence.Writer.Directives && name is "$asset" or "type")
            {
                continue;
            }
            if (state.Types.ReadKey(name) is { } key && key.Field.Key == field.Key && state.Types.Locale(key, occurrence.Writer.StepLocale) == locale)
            {
                return true;
            }
        }
        return false;
    }

    private static Occurrence? FallbackTarget(ImageState state, ManifestField field, string? fieldLocale) =>
        state.HasVariants && field.Localized
            ? state.Occurrences.LastOrDefault(o => o.Form is not null && string.Equals(state.Types.LocaleOf(o.Writer.StepLocale), fieldLocale, StringComparison.OrdinalIgnoreCase))
            : state.Occurrences.LastOrDefault(o => o.Form is not null);

    private async Task<bool> CanWriteBlobAsync(JsonObject blob, JsonNode? planBlob)
    {
        if (planBlob is JsonObject directive && Text(directive["$blob"]) is { Length: > 1 } reference && reference[0] == '@')
        {
            var shas = await ShasAsync(reference).ConfigureAwait(false);
            var expected = shas.Count > 0 ? shas[^1] : null;
            if (string.Equals((string?)blob["sha256"], expected, StringComparison.OrdinalIgnoreCase))
            {
                var storedName = Text(blob["name"]);
                var effectiveName = Text(directive["name"]) ?? Path.GetFileName(reference[1..].Replace('\\', '/'));
                if (!string.Equals(storedName, effectiveName, StringComparison.Ordinal) && storedName is null)
                {
                    return false;
                }
            }
        }
        return true;
    }

    /// <summary>
    /// Whether an image's host fields or blob cannot be written back into the plan's writers and it needs a step of its
    /// own. Reads only: compares values and makes no change and downloads nothing.
    /// </summary>
    public async Task<bool> NeedsOwnStepAsync(string asset, IReadOnlyList<JsonObject> steps)
    {
        var state = await LoadStateAsync(asset, steps).ConfigureAwait(false);
        if (state is null || state.Occurrences.Count == 0)
        {
            return false;
        }
        var blobField = state.Type.Fields.First(f => f.Key == "blob");
        if (state.HasBlob)
        {
            if (state.FieldsHere?["blob"] is not JsonObject storedBlobObject)
            {
                return true;
            }
            var blob = StoredBlob(storedBlobObject);
            var blobWriter = state.Occurrences.LastOrDefault(o => o.Form is not null || FindWhole(state.Types, o, blobField, null) is not null);
            if (blobWriter is null)
            {
                return true;
            }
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
                    if (storedName is null || blobWriter.Writer.Target["$asset"] is not JsonObject)
                    {
                        return true;
                    }
                }
            }
            else
            {
                if (FindWhole(state.Types, blobWriter, blobField, null) is not { } blobEntry)
                {
                    return true;
                }
                var compared = await WithBlobNameAsync(blobEntry.Value).ConfigureAwait(false);
                if (!_mapper!.Same(blob, compared, true, blobField))
                {
                    if (!await CanWriteBlobAsync(blob, blobEntry.Value).ConfigureAwait(false))
                    {
                        return true;
                    }
                }
            }
        }
        foreach (var host in state.HostValues)
        {
            var fieldLocale = state.Types.Locale(host.Field, host.Locale);
            if (state.Occurrences.Any(occurrence => WritesField(state, occurrence, host.Field, fieldLocale)))
            {
                continue;
            }
            if (_mapper!.Same(host.Value, PlanValues.Fill(host.Field), true, host.Field))
            {
                continue;
            }
            if (FallbackTarget(state, host.Field, fieldLocale) is null)
            {
                return true;
            }
        }
        return false;
    }

    private async Task MergeVisibilityAsync(string asset, IReadOnlyList<JsonObject> steps)
    {
        if (!_visibility.TryGetValue(asset, out var own))
        {
            return;
        }
        var said = steps.Where(s => s["visibility"] is not null && string.Equals(_entryOf(s), asset, StringComparison.OrdinalIgnoreCase)).ToList();
        if (said.Count == 0)
        {
            return;
        }
        var last = said[^1];
        last["visibility"] = PlanMerge.Visibility(PlanExport.IsPublic(own) ? null : own, true, last, true);
    }

    /// <summary>
    /// Writes the host's fields, blob and visibility back into the plan's writers, in the order <paramref name="steps"/>
    /// gives (the final order): the last writer gets the site's value and the others stay.
    /// </summary>
    public async Task MergeAsync(string asset, IReadOnlyList<JsonObject> steps, bool publishedAt)
    {
        _ = publishedAt;
        var state = await LoadStateAsync(asset, steps).ConfigureAwait(false);
        if (state is null)
        {
            return;
        }
        await MergeVisibilityAsync(asset, steps).ConfigureAwait(false);
        if (state.Occurrences.Count == 0)
        {
            return;
        }
        if (state.HasVariants)
        {
            foreach (var locale in state.Read["sys"]?["locales"]?.AsArray().Select(l => (string?)l).Where(l => l is not null) ?? [])
            {
                if (string.Equals(locale, state.ReadLocale, StringComparison.OrdinalIgnoreCase) || state.Stored.GetValueOrDefault(locale!) is not { } translation)
                {
                    continue;
                }
                var empty = state.Type.Fields.Where(f => !state.Computed.Contains(f.Key) && f.Localized)
                    .All(f => !translation.ContainsKey(f.Key) || _mapper!.Same(translation[f.Key], PlanValues.Fill(f), true, f));
                var written = state.Occurrences.Any(o => string.Equals(state.Types.LocaleOf(o.Writer.StepLocale), locale, StringComparison.OrdinalIgnoreCase));
                if (empty && !written && _emptyWarnings.Add((asset, locale!)))
                {
                    _connection.Output.Warnings.Add($"The asset {asset} has a '{locale}' translation with no text, which a plan only creates with a value, so the plan leaves it out.");
                }
            }
        }
        var blobField = state.Type.Fields.First(f => f.Key == "blob");
        if (state.HasBlob && state.FieldsHere?["blob"] is JsonObject storedBlobObject)
        {
            var blob = StoredBlob(storedBlobObject);
            var blobWriter = state.Occurrences.LastOrDefault(o => o.Form is not null || FindWhole(state.Types, o, blobField, null) is not null);
            if (blobWriter is not null)
            {
                if (blobWriter.Form is { } form)
                {
                    var expectedSha = form.Shas.FirstOrDefault(sha => string.Equals(Id(sha), asset, StringComparison.OrdinalIgnoreCase));
                    var storedName = (string?)blob["name"];
                    if (string.Equals((string?)blob["sha256"], expectedSha, StringComparison.OrdinalIgnoreCase) && IsNull(blob["focalPoint"])
                        && !string.Equals(storedName, form.Name, StringComparison.Ordinal) && storedName is not null
                        && blobWriter.Writer.Target["$asset"] is JsonObject spec)
                    {
                        spec["name"] = storedName;
                    }
                }
                else if (FindWhole(state.Types, blobWriter, blobField, null) is { } blobEntry)
                {
                    var planBlob = blobEntry.Value;
                    var compared = await WithBlobNameAsync(planBlob).ConfigureAwait(false);
                    if (!_mapper!.Same(blob, compared, true, blobField))
                    {
                        blobWriter.Writer.Target[blobEntry.Key.RawKey] = await MergeBlobNodeAsync(asset, state.Read, blobField, blob, planBlob).ConfigureAwait(false);
                    }
                }
            }
        }
        PlanWriters.Writer? Fallback(ManifestField field, string? fieldLocale, JsonNode? hostValue)
        {
            if (_mapper!.Same(hostValue, PlanValues.Fill(field), true, field))
            {
                return null;
            }
            return FallbackTarget(state, field, fieldLocale)?.Writer;
        }
        if (state.Types.Merge(state.Occurrences.Select(o => o.Writer).ToList(), state.HostValues, _mapper!, asset, Fallback))
        {
            InvalidateWriters();
        }
    }

    private static (PlanWriters.Key Key, JsonNode? Value)? FindWhole(PlanWriters types, Occurrence occurrence, ManifestField field, string? locale)
    {
        (PlanWriters.Key Key, JsonNode? Value)? found = null;
        foreach (var (name, value) in occurrence.Writer.Target)
        {
            if (occurrence.Writer.Directives && name is "$asset" or "type")
            {
                continue;
            }
            if (types.ReadKey(name) is { Whole: true } key && key.Field.Key == field.Key && types.Locale(key, occurrence.Writer.StepLocale) == locale)
            {
                found = (key, value);
            }
        }
        return found;
    }

    /// <summary>
    /// The blob value to write for a stored blob: the plan's node when it already says it, the last writer's own file or
    /// object when it still can, a reused $asset file, else the downloaded file. Downloads only when the merge writes a
    /// new blob.
    /// </summary>
    public async Task<JsonNode?> MergeBlobNodeAsync(string asset, JsonObject read, ManifestField blobField, JsonObject storedBlobInput, JsonNode? planBlob)
    {
        var blob = StoredBlob(storedBlobInput);
        var storedSha = Text(blob["sha256"]);
        var compared = await WithBlobNameAsync(planBlob).ConfigureAwait(false);
        if (_mapper!.Same(blob, compared, true, blobField))
        {
            return planBlob;
        }
        if (planBlob is JsonObject directive && Text(directive["$blob"]) is { Length: > 1 } reference && reference[0] == '@')
        {
            var shas = await ShasAsync(reference).ConfigureAwait(false);
            var expected = shas.Count > 0 ? shas[^1] : null;
            if (string.Equals(storedSha, expected, StringComparison.OrdinalIgnoreCase))
            {
                var storedName = Text(blob["name"]);
                var effectiveName = Text(directive["name"]) ?? Path.GetFileName(reference[1..].Replace('\\', '/'));
                if (!string.Equals(storedName, effectiveName, StringComparison.Ordinal) && storedName is not null)
                {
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
                return directive;
            }
            return await PlanExport.ExportBlobAsync(_connection, read, _folder, _ct, _files).ConfigureAwait(false);
        }
        if (planBlob is JsonObject explicitBlob && Text(explicitBlob["sha256"]) is { Length: > 0 } planSha)
        {
            if (string.Equals(storedSha, planSha, StringComparison.OrdinalIgnoreCase))
            {
                return _mapper.MapField(blob, planBlob, true, blobField, $"{asset}.blob");
            }
            return await PlanExport.ExportBlobAsync(_connection, read, _folder, _ct, _files).ConfigureAwait(false);
        }
        if (storedSha is not null && _values.TryGetValue(asset, out var values))
        {
            foreach (var value in values)
            {
                var form = await ReadAsync(value).ConfigureAwait(false);
                if (form.FileReference is not null && form.Shas.Contains(storedSha, StringComparer.OrdinalIgnoreCase))
                {
                    var assetDirective = new JsonObject { ["$blob"] = form.FileReference };
                    if (Text(blob["name"]) is { } name)
                    {
                        assetDirective["name"] = name;
                    }
                    if (!IsNull(blob["focalPoint"]))
                    {
                        assetDirective["focalPoint"] = blob["focalPoint"]!.DeepClone();
                    }
                    return assetDirective;
                }
            }
        }
        return await PlanExport.ExportBlobAsync(_connection, read, _folder, _ct, _files).ConfigureAwait(false);
    }

    public async Task<OwnImage> OwnEntryAsync(string asset, IReadOnlyList<JsonObject> steps, bool publishedAt)
    {
        var export = _export ?? throw new InvalidOperationException("No export.");
        var read = _reads[asset];
        var type = export.Schema.Types.FirstOrDefault(t => t.Key == (string?)read["type"]) ?? throw new InvalidOperationException($"No type for asset {asset}.");
        var defaultLocale = PlanWriters.DefaultLocale(export.Schema, null);
        var readLocale = Text(read["locale"]) ?? defaultLocale;
        var computed = (type.Computed ?? []).Select(f => f.Key).ToHashSet(StringComparer.Ordinal);
        var references = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var keep = await WithheldPlanFieldsAsync(asset, steps, type, readLocale, defaultLocale, computed).ConfigureAwait(false);
        var rawFields = read["fields"] as JsonObject;
        var fields = PlanExport.Fields(rawFields, export.Schema, type, computed, null, references, export.ReferenceNodes);
        var hasBlob = rawFields?.ContainsKey("blob") == true;
        var rawBlob = rawFields?["blob"] as JsonObject;
        if (!hasBlob)
        {
            var keptBlob = await KeptBlobAsync(asset, steps, type, defaultLocale).ConfigureAwait(false);
            fields["blob"] = keptBlob;
            keep.Add((readLocale, "blob", keptBlob));
            _connection.Output.Warnings.Add($"The host didn't give the field 'blob' of the asset {asset}, so the plan's value is kept in the image's own step.");
        }
        else if (rawBlob is null)
        {
            fields["blob"] = null;
            keep.Add((readLocale, "blob", null));
        }
        else
        {
            // The stored blob; the merge writes its file only when it changes the plan's blob.
            fields["blob"] = SimilarBlob(rawBlob);
        }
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
        return new OwnImage(new PlanExport.Exported(entrySteps, references, null, (string?)read["sys"]?["site"], false, type, visibility is not null, read), keep);
    }

    private static JsonObject SimilarBlob(JsonObject blob)
    {
        var result = new JsonObject { ["sha256"] = blob["sha256"]?.DeepClone() };
        if (blob["name"] is { } name)
        {
            result["name"] = name.DeepClone();
        }
        if (blob["focalPoint"] is { } focalPoint && !IsNull(focalPoint))
        {
            result["focalPoint"] = focalPoint.DeepClone();
        }
        return result;
    }

    private async Task<List<(string Locale, string Field, JsonNode? Value)>> WithheldPlanFieldsAsync(string asset, IReadOnlyList<JsonObject> steps, ManifestType type,
        string readLocale, string defaultLocale, HashSet<string> computed)
    {
        var occurrences = await OccurrencesAsync(asset, steps).ConfigureAwait(false);
        var types = new PlanWriters(_export!.Schema, type, defaultLocale);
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
            locales.Add(hasVariants ? types.LocaleOf(occurrence.Writer.StepLocale) : defaultLocale);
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
                var kept = false;
                for (var i = occurrences.Count - 1; i >= 0; i--)
                {
                    if (FindWhole(types, occurrences[i], field, fieldLocale) is not { } setter)
                    {
                        continue;
                    }
                    keep.Add((fieldLocale ?? readLocale, field.Key, setter.Value?.DeepClone()));
                    _connection.Output.Warnings.Add($"The host didn't give the field '{field.Key}' of the asset {asset}, so the plan's value is kept in the image's own step.");
                    kept = true;
                    break;
                }
                if (!kept && !localized && _values.TryGetValue(asset, out var originalValues))
                {
                    for (var i = originalValues.Count - 1; i >= 0 && !kept; i--)
                    {
                        foreach (var (name, value) in originalValues[i])
                        {
                            if (name is not ("$asset" or "type") && types.ReadKey(name) is { Whole: true } key && key.Field.Key == field.Key)
                            {
                                keep.Add((readLocale, field.Key, value?.DeepClone()));
                                _connection.Output.Warnings.Add($"The host didn't give the field '{field.Key}' of the asset {asset}, so the plan's value is kept in the image's own step.");
                                kept = true;
                                break;
                            }
                        }
                    }
                }
            }
        }
        return keep;
    }

    private async Task<JsonNode?> KeptBlobAsync(string asset, IReadOnlyList<JsonObject> steps, ManifestType type, string defaultLocale)
    {
        var types = new PlanWriters(_export!.Schema, type, defaultLocale);
        var occurrences = await OccurrencesAsync(asset, steps).ConfigureAwait(false);
        for (var i = occurrences.Count - 1; i >= 0; i--)
        {
            var occurrence = occurrences[i];
            if (occurrence.Form is { } form)
            {
                var spec = occurrence.Writer.Target["$asset"];
                if (form.FileReference is not null)
                {
                    var directive = new JsonObject { ["$blob"] = form.FileReference };
                    if (spec is JsonObject named && named["name"] is { } explicitName)
                    {
                        directive["name"] = explicitName.DeepClone();
                    }
                    return directive;
                }
                var sha = form.Shas.FirstOrDefault(s => string.Equals(Id(s), asset, StringComparison.OrdinalIgnoreCase)) ?? form.Shas.FirstOrDefault();
                var blob = new JsonObject();
                if (sha is not null)
                {
                    blob["sha256"] = sha;
                }
                if (spec is JsonObject namedSpec && namedSpec["name"] is { } name)
                {
                    blob["name"] = name.DeepClone();
                }
                return blob.Count > 0 ? blob : null;
            }
            var blobField = type.Fields.First(f => f.Key == "blob");
            if (FindWhole(types, occurrence, blobField, null) is { } whole)
            {
                return whole.Value?.DeepClone();
            }
        }
        return null;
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
