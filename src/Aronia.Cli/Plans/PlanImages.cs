using System.Collections;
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

    private readonly Dictionary<string, IReadOnlyList<JsonObject>> _values = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<JsonObject, List<string>> _idsByNode = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, List<string>> _fileShas = new(StringComparer.Ordinal);
    private readonly Dictionary<string, JsonObject> _reads = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, JsonArray> _visibility = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string?> _blobNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string Asset, string Locale), JsonObject?> _fields = [];
    private readonly Dictionary<(string Asset, string Locale), JsonObject?> _localeReads = [];
    private readonly Dictionary<JsonObject, AssetForm> _forms = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<JsonObject, string?> _valueLocales = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// The asset values the plan's steps name, with their locales and ids, and the file hashes. Values, IdsByNode and
    /// ValueLocales are snapshots for the value mapper; FileShas is a live, add-only view because hashing a file can add
    /// an entry to the plan's file hash cache after the mapper is created.
    /// </summary>
    internal sealed record References(
        IReadOnlyDictionary<string, IReadOnlyList<JsonObject>> Values,
        IReadOnlyDictionary<JsonObject, IReadOnlyList<string>> IdsByNode,
        IReadOnlyDictionary<JsonObject, string?> ValueLocales,
        IReadOnlyDictionary<string, IReadOnlyList<string>> FileShas);

    /// <summary>The export, value mapper and rules an image's reads and merge write through.</summary>
    internal sealed record Context(PlanExport.Export Export, PlanValueMapper Mapper, PlanRules Rules);

    /// <summary>
    /// The writers of every target in one step order, built once from the steps and their asset forms. Its occurrence
    /// lists are fixed, but each occurrence wraps its live step fields and asset node: a mutation that changes a step's
    /// fields in place is visible through a held state, while replacing an asset node (as RewriteAssetUsesAsync does)
    /// leaves the held target detached from the step. Rebuild after any step mutation or rewrite; a held state is not
    /// valid past one.
    /// </summary>
    internal sealed class WriterState
    {
        private readonly Dictionary<string, Occurrence[]> _byTarget;

        internal WriterState(Dictionary<string, List<Occurrence>> byTarget)
        {
            _byTarget = byTarget.ToDictionary(p => p.Key, p => p.Value.ToArray(), StringComparer.OrdinalIgnoreCase);
        }

        public IReadOnlyList<Occurrence> Of(string target) =>
            _byTarget.TryGetValue(target, out var list) ? list : [];
    }

    /// <summary>A live, add-only view over the plan's file hashes: entries are cached once and never removed.</summary>
    private sealed class FileShaView(Dictionary<string, List<string>> source) : IReadOnlyDictionary<string, IReadOnlyList<string>>
    {
        public IReadOnlyList<string> this[string key] => source[key];

        public IEnumerable<string> Keys => source.Keys;

        public IEnumerable<IReadOnlyList<string>> Values => source.Values;

        public int Count => source.Count;

        public bool ContainsKey(string key) => source.ContainsKey(key);

        public bool TryGetValue(string key, out IReadOnlyList<string> value)
        {
            if (source.TryGetValue(key, out var found))
            {
                value = found;
                return true;
            }
            value = [];
            return false;
        }

        public IEnumerator<KeyValuePair<string, IReadOnlyList<string>>> GetEnumerator()
        {
            foreach (var (key, value) in source)
            {
                yield return new KeyValuePair<string, IReadOnlyList<string>>(key, value);
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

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

    public IReadOnlyDictionary<string, IReadOnlyList<JsonObject>> Values => _values;

    public IReadOnlyDictionary<string, JsonObject> Reads => _reads;

    public IReadOnlyDictionary<string, JsonArray> Visibility => _visibility;

    public References SnapshotReferences()
    {
        var values = new Dictionary<string, IReadOnlyList<JsonObject>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (asset, uses) in _values)
        {
            values[asset] = [.. uses];
        }
        var ids = new Dictionary<JsonObject, IReadOnlyList<string>>(ReferenceEqualityComparer.Instance);
        foreach (var (node, found) in _idsByNode)
        {
            ids[node] = [.. found];
        }
        var locales = new Dictionary<JsonObject, string?>(ReferenceEqualityComparer.Instance);
        foreach (var (node, locale) in _valueLocales)
        {
            locales[node] = locale;
        }
        return new References(values, ids, locales, new FileShaView(_fileShas));
    }

    public void Forget(string asset)
    {
        _visibility.Remove(asset);
    }

    internal sealed record AssetForm(List<string> Shas, List<string> Ids, string? FileReference, string? Name);

    internal sealed record Occurrence(PlanRules.Writer Writer, AssetForm? Form, JsonObject Step);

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

    private async Task<JsonNode?> WithBlobNameAsync(JsonNode? blob)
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
            var list = new List<JsonObject> { value };
            _values[asset] = list;
            return;
        }
        ((List<JsonObject>)values).Add(value);
    }

    public async Task LoadReadsAsync(IEnumerable<string> held, PlanExport.Export export)
    {
        var rules = new PlanRules(export.Schema);
        foreach (var asset in held.Order(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var read = (await Exec.RunAsync(_connection, "entries.get", new JsonObject { ["entry"] = asset }, new ExecOptions(), _ct).ConfigureAwait(false)).Data!.AsObject();
                // An image that has no variant in the site's default locale is read in the first locale it has, as
                // CollectAsync reads an exported entry: its step's locale and its localized fields follow that read.
                if (rules.Type((string?)read["type"]) is { } type)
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

    private async Task<JsonObject?> FieldsAtAsync(string asset, JsonObject read, ManifestType type, IReadOnlySet<string> computed, string readLocale, string locale, Context context)
    {
        if (_fields.TryGetValue((asset, locale), out var known))
        {
            return known;
        }
        JsonObject? fields = null;
        if (locale == readLocale)
        {
            fields = PlanExport.Fields(read["fields"] as JsonObject, context.Rules, type, computed, null, [], context.Export.ReferenceNodes, context.Export.ReferenceTypes);
        }
        else if (await LocaleReadAsync(asset, read, locale, readLocale).ConfigureAwait(false) is { } localeRead)
        {
            fields = PlanExport.Fields(localeRead["fields"] as JsonObject, context.Rules, type, computed, null, [], context.Export.ReferenceNodes, context.Export.ReferenceTypes);
        }
        return _fields[(asset, locale)] = fields;
    }

    /// <summary>The writers of every target in the order <paramref name="steps"/> gives, built from the steps and their asset forms.</summary>
    public async Task<WriterState> BuildWritersAsync(IReadOnlyList<JsonObject> steps)
    {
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
                var createWriter = new PlanRules.Writer(fields, locale, "create:" + (locale ?? ""));
                AddWriter(writers, created, new Occurrence(createWriter, null, step));
            }
            foreach (var node in AssetNodesInOrder(fields))
            {
                var form = await ReadAsync(node).ConfigureAwait(false);
                var writer = new PlanRules.Writer(node, locale, "asset", Directives: true);
                foreach (var id in form.Ids)
                {
                    AddWriter(writers, id, new Occurrence(writer, form, step));
                }
            }
            if (_target(step["set"]) is { } target)
            {
                var writer = new PlanRules.Writer(fields, locale, "set:" + (locale ?? ""));
                AddWriter(writers, target, new Occurrence(writer, null, step));
            }
        }
        return new WriterState(writers);
    }

    private static void AddWriter(Dictionary<string, List<Occurrence>> writers, string asset, Occurrence writer)
    {
        if (!writers.TryGetValue(asset, out var list))
        {
            writers[asset] = list = [];
        }
        list.Add(writer);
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
        IReadOnlySet<string> Computed, bool HasVariants, List<string> Locales, Dictionary<string, JsonObject?> Stored,
        JsonObject? FieldsHere, JsonObject? RawFields, bool HasBlob, List<Occurrence> Occurrences,
        List<PlanRules.FieldValue> HostValues);

    private async Task<ImageState?> LoadStateAsync(string asset, WriterState writers, Context context)
    {
        if (!_reads.TryGetValue(asset, out var read))
        {
            return null;
        }
        var rules = context.Rules;
        var type = rules.Type((string?)read["type"]);
        if (type is null)
        {
            return null;
        }
        var defaultLocale = PlanRules.DefaultLocale(context.Export.Schema, null);
        var types = new PlanWriters(rules, type, defaultLocale);
        var readLocale = PlanRules.LocaleOf(Text(read["locale"]), defaultLocale);
        var computed = rules.ComputedKeys(type);
        var occurrences = writers.Of(asset).ToList();
        var fieldsHere = await FieldsAtAsync(asset, read, type, computed, readLocale, readLocale, context).ConfigureAwait(false);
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
                var locale = PlanRules.LocaleOf(occurrence.Writer.StepLocale, defaultLocale);
                if (!locales.Contains(locale, StringComparer.Ordinal))
                {
                    locales.Add(locale);
                }
            }
        }
        var stored = new Dictionary<string, JsonObject?>(StringComparer.Ordinal);
        foreach (var locale in locales)
        {
            stored[locale] = locale == readLocale ? fieldsHere : await FieldsAtAsync(asset, read, type, computed, readLocale, locale, context).ConfigureAwait(false);
        }
        var hostValues = new List<PlanRules.FieldValue>();
        foreach (var field in type.Fields.Where(f => !computed.Contains(f.Key) && f.Key != "blob"))
        {
            if (!hasVariants || !field.Localized)
            {
                if (fieldsHere is not null && fieldsHere.ContainsKey(field.Key))
                {
                    hostValues.Add(new PlanRules.FieldValue(field, null, fieldsHere[field.Key]));
                }
                continue;
            }
            foreach (var locale in locales)
            {
                var here = stored.GetValueOrDefault(locale);
                if (here is not null && here.ContainsKey(field.Key))
                {
                    hostValues.Add(new PlanRules.FieldValue(field, locale, here[field.Key]));
                }
            }
        }
        return new ImageState(read, type, types, readLocale, computed, hasVariants, locales, stored, fieldsHere, rawFields, hasBlob, occurrences, hostValues);
    }

    private static Occurrence? FallbackTarget(ImageState state, ManifestField field, string? fieldLocale) =>
        state.HasVariants && field.Localized
            ? state.Occurrences.LastOrDefault(o => o.Form is not null
                && string.Equals(PlanRules.LocaleOf(o.Writer.StepLocale, state.Types.DefaultLocale), fieldLocale, StringComparison.OrdinalIgnoreCase))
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
    public async Task<bool> NeedsOwnStepAsync(string asset, WriterState writers, Context context)
    {
        var state = await LoadStateAsync(asset, writers, context).ConfigureAwait(false);
        if (state is null || state.Occurrences.Count == 0)
        {
            return false;
        }
        var rules = state.Types.Rules;
        var type = state.Type;
        var defaultLocale = state.Types.DefaultLocale;
        var blobField = type.Fields.First(f => f.Key == "blob");
        if (state.HasBlob)
        {
            if (state.FieldsHere?["blob"] is not JsonObject storedBlobObject)
            {
                return true;
            }
            var blob = StoredBlob(storedBlobObject);
            var blobWriter = state.Occurrences.LastOrDefault(o => o.Form is not null || rules.FindWhole(type, defaultLocale, o.Writer, blobField, null) is not null);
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
                if (rules.FindWhole(type, defaultLocale, blobWriter.Writer, blobField, null) is not { } blobEntry)
                {
                    return true;
                }
                var compared = await WithBlobNameAsync(blobEntry.Value).ConfigureAwait(false);
                if (!context.Mapper.Same(blob, compared, true, blobField))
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
            var fieldLocale = rules.Locale(type, host.Field, host.Locale, defaultLocale);
            if (state.Occurrences.Any(occurrence => rules.WritesField(type, defaultLocale, occurrence.Writer, host.Field, fieldLocale)))
            {
                continue;
            }
            if (context.Mapper.IsDefault(host.Value, host.Field, fromPlan: false))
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
    /// gives. Returns whether the field merge changed the writers, so the caller rebuilds writer state for the next image;
    /// visibility and blob writes keep the same writer occurrences and targets.
    /// </summary>
    public async Task<bool> MergeAsync(string asset, IReadOnlyList<JsonObject> steps, WriterState writers, Context context, bool publishedAt)
    {
        _ = publishedAt;
        var state = await LoadStateAsync(asset, writers, context).ConfigureAwait(false);
        if (state is null)
        {
            return false;
        }
        await MergeVisibilityAsync(asset, steps).ConfigureAwait(false);
        if (state.Occurrences.Count == 0)
        {
            return false;
        }
        var rules = state.Types.Rules;
        var type = state.Type;
        var defaultLocale = state.Types.DefaultLocale;
        var blobField = type.Fields.First(f => f.Key == "blob");
        if (state.HasBlob && state.FieldsHere?["blob"] is JsonObject storedBlobObject)
        {
            var blob = StoredBlob(storedBlobObject);
            var blobWriter = state.Occurrences.LastOrDefault(o => o.Form is not null || rules.FindWhole(type, defaultLocale, o.Writer, blobField, null) is not null);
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
                else if (rules.FindWhole(type, defaultLocale, blobWriter.Writer, blobField, null) is { } blobEntry)
                {
                    var planBlob = blobEntry.Value;
                    var compared = await WithBlobNameAsync(planBlob).ConfigureAwait(false);
                    if (!context.Mapper.Same(blob, compared, true, blobField))
                    {
                        blobWriter.Writer.Target[blobEntry.Key.RawKey] = await MergeBlobNodeAsync(asset, state.Read, blobField, blob, planBlob, context).ConfigureAwait(false);
                    }
                }
            }
        }
        PlanRules.Writer? Fallback(ManifestField field, string? fieldLocale, JsonNode? hostValue)
        {
            if (context.Mapper.IsDefault(hostValue, field, fromPlan: false))
            {
                return null;
            }
            return FallbackTarget(state, field, fieldLocale)?.Writer;
        }
        return state.Types.Merge(state.Occurrences.Select(o => o.Writer).ToList(), state.HostValues, context.Mapper, asset, Fallback);
    }

    /// <summary>
    /// The blob value to write for a stored blob: the plan's node when it already says it, the last writer's own file or
    /// object when it still can, a reused $asset file, else the downloaded file. Downloads only when the merge writes a
    /// new blob.
    /// </summary>
    public async Task<JsonNode?> MergeBlobNodeAsync(string asset, JsonObject read, ManifestField blobField, JsonObject storedBlobInput, JsonNode? planBlob, Context context)
    {
        var blob = StoredBlob(storedBlobInput);
        var storedSha = Text(blob["sha256"]);
        var compared = await WithBlobNameAsync(planBlob).ConfigureAwait(false);
        if (context.Mapper.Same(blob, compared, true, blobField))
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
                return context.Mapper.MapField(blob, planBlob, true, blobField, $"{asset}.blob");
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

    public async Task<OwnImage> OwnEntryAsync(string asset, WriterState writers, Context context, bool publishedAt)
    {
        var export = context.Export;
        var rules = context.Rules;
        var read = _reads[asset];
        var type = rules.Type((string?)read["type"]) ?? throw new InvalidOperationException($"No type for asset {asset}.");
        var defaultLocale = PlanRules.DefaultLocale(export.Schema, null);
        var readLocale = Text(read["locale"]) ?? defaultLocale;
        var computed = rules.ComputedKeys(type);
        var references = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var keep = await WithheldPlanFieldsAsync(asset, writers, type, readLocale, defaultLocale, computed, context).ConfigureAwait(false);
        var rawFields = read["fields"] as JsonObject;
        var fields = PlanExport.Fields(rawFields, rules, type, computed, null, references, export.ReferenceNodes, export.ReferenceTypes);
        var hasBlob = rawFields?.ContainsKey("blob") == true;
        var rawBlob = rawFields?["blob"] as JsonObject;
        if (!hasBlob)
        {
            var keptBlob = await KeptBlobAsync(asset, writers, type, defaultLocale, context).ConfigureAwait(false);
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
                ["fields"] = PlanExport.Fields(localeRead["fields"] as JsonObject, rules, type, computed, rules.LocalizedKeys(type), references, export.ReferenceNodes, export.ReferenceTypes),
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

    private async Task<List<(string Locale, string Field, JsonNode? Value)>> WithheldPlanFieldsAsync(string asset, WriterState writers, ManifestType type,
        string readLocale, string defaultLocale, IReadOnlySet<string> computed, Context context)
    {
        var occurrences = writers.Of(asset).ToList();
        var rules = context.Rules;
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
            locales.Add(hasVariants ? PlanRules.LocaleOf(occurrence.Writer.StepLocale, defaultLocale) : defaultLocale);
        }
        var stored = new Dictionary<string, JsonObject?>(StringComparer.Ordinal);
        foreach (var locale in locales)
        {
            stored[locale] = await FieldsAtAsync(asset, _reads[asset], type, computed, readLocale, locale, context).ConfigureAwait(false);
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
                    if (rules.FindWhole(type, defaultLocale, occurrences[i].Writer, field, fieldLocale) is not { } setter)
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
                        var assetWriter = new PlanRules.Writer(originalValues[i], null, "asset", Directives: true);
                        foreach (var (key, value) in rules.Entries(type, assetWriter))
                        {
                            if (key.Whole && key.Field.Key == field.Key)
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

    private async Task<JsonNode?> KeptBlobAsync(string asset, WriterState writers, ManifestType type, string defaultLocale, Context context)
    {
        var rules = context.Rules;
        var occurrences = writers.Of(asset).ToList();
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
            if (rules.FindWhole(type, defaultLocale, occurrence.Writer, blobField, null) is { } whole)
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

    /// <summary>Rewrites <c>$asset</c> values naming <paramref name="asset"/> to <c>{ $key }</c>; true when any node was replaced, which makes a held WriterState stale.</summary>
    public async Task<bool> RewriteAssetUsesAsync(IEnumerable<JsonObject> steps, string asset, string key)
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
        return changed;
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
