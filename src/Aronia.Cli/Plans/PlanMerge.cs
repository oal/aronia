using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Cli.Commands;
using Aronia.Cli.Content;
using Aronia.Cli.Host;
using Aronia.Cli.Manifest;

namespace Aronia.Cli.Plans;

/// <summary>
/// <c>aronia export --into plan.yaml</c> (docs/spec/08-agents.md#plans): the environment's entries written back into a
/// plan written with keys (a seed), so edits made elsewhere (the CLI, MCP, the admin) flow back into it. Each exported
/// entry's steps are written again from what it is now, in the plan's style: its create step keeps the plan's key,
/// references to the plan's entries are <c>{ $key }</c>, its visibility is what the entry has now, <c>after</c> and <c>before</c> stay while true, an asset the plan names with <c>$asset</c> keeps that value, and
/// rich text keeps the form the plan wrote for its field: <c>$markdown</c> stays Markdown when it reads back as the same
/// document (into the plan's own text file where the step named one, inline otherwise), a JSON document with a
/// <c>$asset</c> directive stays JSON, and other rich text is Markdown when it reads back as the same document, JSON when
/// Markdown can't say it (a Markdown field whose asset no other exported field makes stays JSON with its <c>$asset</c>).
/// Fields at their default are left out unless the plan set
/// them. A new entry gets a key from its slug or title (and its id, which isn't the key's); a plan entry the
/// environment no longer has is removed (only when everything is exported). Steps keep their place; new ones go at the
/// end, and siblings' create steps swap places so their order is the tree's. A YAML plan's steps whose content didn't
/// change are written back as they were (their comments, flow style and quoting; <see cref="PlanText"/>), a changed step
/// is written again under the comments before it, and a text file is written only when what it says changed.
/// </summary>
internal static class PlanMerge
{
    private static readonly HashSet<string> TargetNames = new(StringComparer.Ordinal) { "$key", "id", "path", "locale" };

    private static readonly string[] Targets = ["set", "move", "delete", "unpublish", "parent", "after", "before"];

    private static readonly HashSet<string> StepProperties = new(StringComparer.Ordinal)
    {
        "create", "set", "move", "delete", "unpublish", "key", "id", "site", "locale", "mode", "parent", "after", "before", "fields",
        "visibility", "publishedAt",
    };

    /// <summary>
    /// The merged plan, the keys it added and removed, the text files it has to write after the plan file (<see cref="WriteTextFiles"/>),
    /// where the names it doesn't know and couldn't keep were, and whether comments inside it were dropped; <see cref="Text"/> is
    /// the YAML plan's new text when its steps' text could be kept (else null: write the header and the plan).
    /// </summary>
    internal sealed record Result(JsonObject Plan, string Header, List<string> Added, List<string> Removed, List<string> Texts,
        List<(string Path, string Text)> TextWrites, bool DroppedComments, string? Text, List<string> Lost)
    {
        /// <summary>Stages the collected text files in <paramref name="files"/>, to be written after the plan file.</summary>
        public async Task WriteTextFilesAsync(FileBatch files, CancellationToken ct)
        {
            foreach (var (path, text) in TextWrites)
            {
                await files.WriteTextAsync(path, text, ct).ConfigureAwait(false);
            }
        }
    }

    public static async Task<Result> MergeAsync(Connection connection, CliContext context, string planPath, IReadOnlyList<string> refs, IReadOnlyList<string> types,
        string? site, bool withRefs, bool publishedAt, CancellationToken ct, FileBatch? files = null)
    {
        var (original, full, text) = PlanFile.ReadRaw(context, planPath);
        var folder = Path.GetDirectoryName(full)!;
        var display = context.Display(full);
        // Before anything is read further, fetched or written: everything below takes the file's values as these kinds.
        PlanShape.Check(original, display);
        if (!Guid.TryParse((string?)original["namespace"], out var ns))
        {
            throw new CliProblemException(new CliProblem("usage", "badPlan", $"{display} has no namespace, so its keys name no ids to export into.",
                Hint: "Give the plan a namespace (a UUID), or export with --out into a new folder."));
        }
        var steps = (original["steps"] as JsonArray ?? []).OfType<JsonObject>().ToList();

        // The plan's keys: each create step's entry is its id, or UUIDv5(namespace, key).
        var explicitIds = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var step in steps.Where(s => s["create"] is not null && (string?)s["key"] is not null && (string?)s["id"] is not null))
        {
            explicitIds.TryAdd((string)step["key"]!, IdText((string)step["id"]!));
        }
        var idOf = new Dictionary<string, string>(StringComparer.Ordinal);
        string IdOfKey(string key) => idOf.TryGetValue(key, out var id) ? id : explicitIds.TryGetValue(key, out var explicitId) ? explicitId : DeterministicIds.Create(ns, key).ToString();
        string? EntryOf(JsonObject step) => step["create"] is not null
            ? (string?)step["id"] is { } id ? IdText(id) : (string?)step["key"] is { } key ? IdOfKey(key) : null
            : Target(step["set"]);
        string? Target(JsonNode? target) => target switch
        {
            JsonObject o when (string?)o["$key"] is { } key => IdOfKey(key),
            JsonObject o when (string?)o["id"] is { } id => IdText(id),
            JsonValue v when v.GetValueKind() == JsonValueKind.String => IdText(v.GetValue<string>()),
            _ => null,
        };
        var keyOf = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var originals = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
        var originalSetsByEntry = new Dictionary<string, List<JsonObject>>(StringComparer.OrdinalIgnoreCase);
        foreach (var step in steps)
        {
            var entry = EntryOf(step);
            if (step["create"] is not null && entry is not null)
            {
                originals.TryAdd(entry, step);
                if ((string?)step["key"] is { } key)
                {
                    keys.Add(key);
                    keyOf.TryAdd(entry, key);
                    idOf.TryAdd(key, entry);
                }
            }
            else if (step["set"] is not null && entry is not null)
            {
                if (!originalSetsByEntry.TryGetValue(entry, out var originalWriteSteps))
                {
                    originalSetsByEntry[entry] = originalWriteSteps = [];
                }
                originalWriteSteps.Add(step);
            }
        }

        // The entries the plan's steps give a visibility: they are given one, public included.
        var planned = steps.Where(s => s["visibility"] is not null).Select(EntryOf).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);

        var images = new PlanImages(connection, folder, display, ns, originals, Target, EntryOf, ct, files);
        // Every text file a step's fields name with $markdown: whether it is a mapped whole field value, and the entry it
        // belongs to. A file named by a nested value, or by a step this export doesn't map, is never written.
        var textReferences = new List<(string? Entry, bool Mapped, string Reference)>();
        void FindTextReferences(JsonNode? node, bool mapped, string? entry)
        {
            if (node is JsonObject textObject)
            {
                if (textObject.Count == 1 && textObject["$markdown"] is JsonValue markdown && markdown.TryGetValue<string>(out var source)
                    && PlanFile.IsFileReference(source))
                {
                    textReferences.Add((entry, mapped, source));
                    return;
                }
                foreach (var (_, child) in textObject)
                {
                    FindTextReferences(child, false, entry);
                }
            }
            else if (node is JsonArray list)
            {
                foreach (var child in list)
                {
                    FindTextReferences(child, false, entry);
                }
            }
        }
        foreach (var step in steps)
        {
            if (step["fields"] is not JsonObject fields)
            {
                continue;
            }
            var stepEntry = EntryOf(step);
            var mappedStep = step["create"] is not null || step["set"] is not null;
            foreach (var (_, fieldValue) in fields)
            {
                FindTextReferences(fieldValue, mappedStep, stepEntry);
            }
        }
        await images.ScanAsync(steps).ConfigureAwait(false);

        var export = await PlanExport.CollectAsync(connection, refs, types, site, withRefs, folder, images.Values.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase), publishedAt, ct, files, originals, display)
            .ConfigureAwait(false);

        // Markdown is parsed once per text and a text file is read once per path. A step's references are cached until
        // the merge changes a step or pending text writes change a file's content.
        var markdownTextRefs = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var markdownFileTexts = new Dictionary<string, string?>(StringComparer.Ordinal);
        var stepReferenceCache = new Dictionary<JsonObject, HashSet<string>>(ReferenceEqualityComparer.Instance);
        var fieldsReferenceCache = new Dictionary<JsonObject, HashSet<string>>(ReferenceEqualityComparer.Instance);
        var entryComponentTypes = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        PlanValueMapper mapper = null!;
        var pendingTextVersion = -1;
        void InvalidateStepReferences()
        {
            stepReferenceCache.Clear();
            fieldsReferenceCache.Clear();
            entryComponentTypes.Clear();
        }
        void SyncPendingTextWrites()
        {
            var version = mapper.TextWriteVersion;
            if (version == pendingTextVersion)
            {
                return;
            }
            pendingTextVersion = version;
            InvalidateStepReferences();
            markdownFileTexts.Clear();
        }
        string? PendingText(string path)
        {
            foreach (var write in mapper.TextWrites)
            {
                if (string.Equals(Path.GetFullPath(write.Path), path, StringComparison.Ordinal))
                {
                    return write.Text;
                }
            }
            return null;
        }

        // Every entry or asset a node's references resolve to: a plain id in any spelling, { id }, { $key }
        // (including an asset's key, "asset:<hash>"), or a $asset value.
        // The text of a $key, and a step's own key, are names: they never count as an id, even when they look like one.
        async Task<HashSet<string>> GenericReferencesInAsync(JsonNode? node)
        {
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var pending = new Stack<JsonNode?>([node]);
            while (pending.TryPop(out var current))
            {
                switch (current)
                {
                    case JsonObject o:
                        if (o.ContainsKey("$asset"))
                        {
                            ids.UnionWith(await images.IdsOfAsync(o).ConfigureAwait(false));
                        }
                        else if ((IsText(o["$key"]) || IsText(o["id"])) && Target(o) is { } reference)
                        {
                            ids.Add(reference);
                        }
                        var isStep = o.ContainsKey("create") || o.ContainsKey("set");
                        foreach (var (name, child) in o)
                        {
                            if (name is not ("$asset" or "$key") && !(isStep && ReferenceEquals(o, node) && name == "key"))
                            {
                                pending.Push(child);
                            }
                        }
                        break;
                    case JsonArray array:
                        foreach (var child in array)
                        {
                            pending.Push(child);
                        }
                        break;
                    case JsonValue scalar when IsText(scalar) && Target(scalar) is { } id:
                        ids.Add(id);
                        break;
                }
            }
            return ids;
            static bool IsText(JsonNode? value) => value is JsonValue v && v.GetValueKind() == JsonValueKind.String;
        }

        async Task<string?> ReadMarkdownFileAsync(string path)
        {
            try
            {
                await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
                using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 4096, leaveOpen: false);
                var buffer = new char[Math.Min(Markdown.MaxLength + 1, 8192)];
                var text = new StringBuilder();
                while (text.Length <= Markdown.MaxLength)
                {
                    var want = Math.Min(buffer.Length, Markdown.MaxLength + 1 - text.Length);
                    var read = await reader.ReadAsync(buffer.AsMemory(0, want), ct).ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }
                    text.Append(buffer, 0, read);
                }
                return text.Length > Markdown.MaxLength ? null : text.ToString();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        async Task<string?> MarkdownSourceAsync(string source)
        {
            SyncPendingTextWrites();
            if (!PlanFile.IsFileReference(source))
            {
                return source;
            }
            string path;
            try
            {
                path = Path.GetFullPath(PlanFile.ResolveReference(source, folder, display));
            }
            catch (Exception ex) when (ex is CliProblemException or IOException or UnauthorizedAccessException)
            {
                return null;
            }
            if (PendingText(path) is { } pending)
            {
                return pending;
            }
            if (markdownFileTexts.TryGetValue(path, out var known))
            {
                return known;
            }
            return markdownFileTexts[path] = await ReadMarkdownFileAsync(path).ConfigureAwait(false);
        }

        async Task<string[]> MarkdownRefsAsync(string source)
        {
            if (!PlanFile.IsFileReference(source) && source.Length > Markdown.MaxLength)
            {
                return [];
            }
            var text = await MarkdownSourceAsync(source).ConfigureAwait(false);
            if (text is null || text.Length > Markdown.MaxLength)
            {
                return [];
            }
            if (markdownTextRefs.TryGetValue(text, out var known))
            {
                return known;
            }
            string[] found = [];
            try
            {
                var parsed = Markdown.ToRichText(text, int.MaxValue, key => Guid.Parse(IdOfKey(key)));
                found = [.. StoredLinkIds(parsed.Document)];
            }
            catch (MarkdownTooLargeException)
            {
            }
            markdownTextRefs[text] = found;
            return found;

            static IEnumerable<string> StoredLinkIds(JsonNode? document)
            {
                var pending = new Stack<JsonNode?>([document]);
                while (pending.TryPop(out var current))
                {
                    switch (current)
                    {
                        case JsonObject o:
                            if (o["marks"] is JsonArray marks)
                            {
                                foreach (var mark in marks.OfType<JsonObject>())
                                {
                                    if (Text(mark["type"]) == "link" && mark["attrs"] is JsonObject attrs && Text(attrs["kind"]) == "internal"
                                        && attrs["ref"] is { } reference
                                        && (Text(reference) ?? (reference is JsonObject idObject ? Text(idObject["id"]) : null)) is { } id)
                                    {
                                        yield return id;
                                    }
                                }
                            }
                            foreach (var (_, child) in o)
                            {
                                pending.Push(child);
                            }
                            break;
                        case JsonArray array:
                            foreach (var child in array)
                            {
                                pending.Push(child);
                            }
                            break;
                    }
                }
            }
        }

        ManifestType? SchemaType(string? key) => key is null ? null : export.Schema.Types.FirstOrDefault(t => t.Key == key);

        ManifestType? AssetTypeOf(JsonObject assetValue) =>
            Text(assetValue["type"]) is { } typeKey ? SchemaType(typeKey)
                : export.Schema.Types.FirstOrDefault(t => t.Key == "image") ?? export.Schema.Types.FirstOrDefault(t => t.Kind == "asset");

        ManifestType? TypeOfStep(JsonObject step)
        {
            if (Text(step["create"]) is { } create)
            {
                return SchemaType(create);
            }
            if (step["set"] is not null && Target(step["set"]) is { } target)
            {
                if (originals.TryGetValue(target, out var createStep) && Text(createStep["create"]) is { } created)
                {
                    return SchemaType(created);
                }
                if (export.Entries.TryGetValue(target, out var exportedEntry))
                {
                    return exportedEntry.Type;
                }
                if (images.Values.TryGetValue(target, out var values))
                {
                    foreach (var value in values)
                    {
                        if (Text(value["type"]) is { } typeKey)
                        {
                            return SchemaType(typeKey);
                        }
                    }
                    return export.Schema.Types.FirstOrDefault(t => t.Key == "image") ?? export.Schema.Types.FirstOrDefault(t => t.Kind == "asset");
                }
            }
            return null;
        }

        IReadOnlyList<ManifestField>? ObjectFields(string? name) =>
            name is null ? null : export.Schema.Objects?.FirstOrDefault(o => o.Name == name)?.Fields;

        static ManifestField? FieldOf(IReadOnlyList<ManifestField>? fields, string name, IReadOnlyList<ManifestField>? computed, bool whole)
        {
            if (fields is null)
            {
                return null;
            }
            if (fields.FirstOrDefault(f => f.Key == name) is { } direct)
            {
                return direct;
            }
            if (whole && computed?.Any(c => c.Key == name) == true)
            {
                return null;
            }
            return fields.FirstOrDefault(f => f.RenamedFrom?.Contains(name) == true);
        }

        void CollectComponentTypes(JsonNode? node, Dictionary<string, string> types)
        {
            var pending = new Stack<JsonNode?>([node]);
            while (pending.TryPop(out var current))
            {
                if (current is JsonObject o)
                {
                    if (o.ContainsKey("fields") && Text(o["key"]) is { } key && Text(o["type"]) is { } type)
                    {
                        types.TryAdd(key, type);
                    }
                    foreach (var (_, child) in o)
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
            }
        }

        IReadOnlyList<ManifestType> ComponentTypes(ManifestField field, string? itemKey, IReadOnlyDictionary<string, string>? types)
        {
            if (itemKey is not null && types?.TryGetValue(itemKey, out var typeKey) == true && SchemaType(typeKey) is { } exact)
            {
                return [exact];
            }
            if (field.Components is { Count: > 0 } allowed)
            {
                return [.. allowed.Select(SchemaType).OfType<ManifestType>()];
            }
            return [.. export.Schema.Types.Where(t => t.Kind == "component")];
        }

        async Task<Dictionary<string, string>> AssetTypeHintsAsync(JsonObject assetValue, IReadOnlyDictionary<string, string>? outer)
        {
            var types = new Dictionary<string, string>(StringComparer.Ordinal);
            if (outer is not null)
            {
                foreach (var (key, type) in outer)
                {
                    types[key] = type;
                }
            }
            CollectComponentTypes(assetValue, types);
            foreach (var id in await images.IdsOfAsync(assetValue).ConfigureAwait(false))
            {
                if (images.Reads.TryGetValue(id, out var read) && read["fields"] is { } readFields)
                {
                    CollectComponentTypes(readFields, types);
                }
                if (export.Entries.TryGetValue(id, out var exported) && exported.Read?["fields"] is { } entryFields)
                {
                    CollectComponentTypes(entryFields, types);
                }
            }
            return types;
        }

        async Task WalkAssetFieldsAsync(JsonObject assetValue, HashSet<string> ids, IReadOnlyDictionary<string, string>? outerTypes)
        {
            if (AssetTypeOf(assetValue) is not { } type)
            {
                return;
            }
            var types = await AssetTypeHintsAsync(assetValue, outerTypes).ConfigureAwait(false);
            foreach (var (key, child) in assetValue)
            {
                if (key is "$asset" or "type")
                {
                    continue;
                }
                await WalkFieldKeyAsync(key, child, type.Fields, type.Computed, ids, types).ConfigureAwait(false);
            }
        }

        async Task WalkAssetDirectivesAsync(JsonNode? node, HashSet<string> ids, IReadOnlyDictionary<string, string>? types)
        {
            switch (node)
            {
                case JsonObject o when o.ContainsKey("$asset"):
                    await WalkAssetFieldsAsync(o, ids, types).ConfigureAwait(false);
                    break;
                case JsonObject o:
                    foreach (var (_, child) in o)
                    {
                        await WalkAssetDirectivesAsync(child, ids, types).ConfigureAwait(false);
                    }
                    break;
                case JsonArray array:
                    foreach (var child in array)
                    {
                        await WalkAssetDirectivesAsync(child, ids, types).ConfigureAwait(false);
                    }
                    break;
            }
        }

        async Task WalkMarkdownValueAsync(JsonNode? value, HashSet<string> ids)
        {
            if (value is JsonObject o && o.Count == 1 && Text(o["$markdown"]) is { } source)
            {
                ids.UnionWith(await MarkdownRefsAsync(source).ConfigureAwait(false));
            }
        }

        async Task WalkRichTextDocumentAsync(JsonNode? node, HashSet<string> ids, IReadOnlyDictionary<string, string>? types)
        {
            switch (node)
            {
                case JsonObject obj:
                {
                    var env = Text(obj["componentType"]) is not null ? obj
                        : obj["attrs"] is JsonObject attrs && Text(attrs["componentType"]) is not null ? attrs : null;
                    JsonObject? fields = null;
                    if (env is not null && SchemaType(Text(env["componentType"])) is { } type && env["fields"] is JsonObject componentFields)
                    {
                        fields = componentFields;
                        await WalkFieldsAsync(fields, type.Fields, type.Computed, ids, types).ConfigureAwait(false);
                    }
                    foreach (var (name, child) in obj)
                    {
                        if (ReferenceEquals(child, fields))
                        {
                            continue;
                        }
                        await WalkRichTextDocumentAsync(child, ids, types).ConfigureAwait(false);
                    }
                    break;
                }
                case JsonArray array:
                    foreach (var child in array)
                    {
                        await WalkRichTextDocumentAsync(child, ids, types).ConfigureAwait(false);
                    }
                    break;
            }
        }

        async Task WalkEnvelopeAsync(JsonNode? value, HashSet<string> ids, IReadOnlyDictionary<string, string>? types,
            IReadOnlyList<ManifestType>? fallbackTypes = null)
        {
            if (value is not JsonObject envelope || envelope["fields"] is not JsonObject fields
                || envelope.ContainsKey("ref") || envelope["sys"]?["ref"] is not null)
            {
                return;
            }
            if (Text(envelope["type"]) is { } typeKey)
            {
                if (SchemaType(typeKey) is { } type)
                {
                    await WalkFieldsAsync(fields, type.Fields, type.Computed, ids, types).ConfigureAwait(false);
                }
                return;
            }
            if (fallbackTypes is not null)
            {
                foreach (var type in fallbackTypes)
                {
                    await WalkFieldsAsync(fields, type.Fields, type.Computed, ids, types).ConfigureAwait(false);
                }
            }
        }

        async Task WalkFieldValueAsync(ManifestField field, JsonNode? value, HashSet<string> ids, IReadOnlyDictionary<string, string>? types)
        {
            await WalkAssetDirectivesAsync(value, ids, types).ConfigureAwait(false);
            switch (field.Kind)
            {
                case "richText":
                    await WalkMarkdownValueAsync(value, ids).ConfigureAwait(false);
                    await WalkRichTextDocumentAsync(value, ids, types).ConfigureAwait(false);
                    break;
                case "object":
                    if (value is JsonObject plain)
                    {
                        await WalkFieldsAsync(plain, ObjectFields(field.Object), null, ids, types).ConfigureAwait(false);
                    }
                    break;
                case "component":
                    await WalkEnvelopeAsync(value, ids, types, ComponentTypes(field, null, types)).ConfigureAwait(false);
                    break;
                case "components":
                    if (value is JsonArray components)
                    {
                        foreach (var component in components)
                        {
                            var itemKey = component is JsonObject o ? Text(o["key"]) : null;
                            await WalkEnvelopeAsync(component, ids, types, ComponentTypes(field, itemKey, types)).ConfigureAwait(false);
                        }
                    }
                    break;
                case "objects":
                    if (value is JsonArray objects)
                    {
                        foreach (var item in objects.OfType<JsonObject>())
                        {
                            if (item["fields"] is JsonObject itemFields)
                            {
                                await WalkFieldsAsync(itemFields, ObjectFields(field.Object), null, ids, types).ConfigureAwait(false);
                            }
                        }
                    }
                    break;
                case "list" when field.Item?.Kind == "richText" && value is JsonArray items:
                    foreach (var item in items)
                    {
                        await WalkMarkdownValueAsync(item, ids).ConfigureAwait(false);
                        await WalkRichTextDocumentAsync(item, ids, types).ConfigureAwait(false);
                    }
                    break;
            }
        }

        async Task WalkFieldKeyAsync(string key, JsonNode? value, IReadOnlyList<ManifestField>? definitions, IReadOnlyList<ManifestField>? computed,
            HashSet<string> ids, IReadOnlyDictionary<string, string>? types)
        {
            if (definitions is null)
            {
                return;
            }
            var end = key.IndexOfAny(['.', '[']);
            if (end < 0)
            {
                if (FieldOf(definitions, key, computed, whole: true) is { } field)
                {
                    await WalkFieldValueAsync(field, value, ids, types).ConfigureAwait(false);
                }
                return;
            }
            var head = FieldOf(definitions, key[..end], computed, whole: false);
            if (head is null)
            {
                return;
            }
            var segments = PlanWriters.ParsePath(key[end..]);
            if (segments is null || segments.Count == 0)
            {
                return;
            }
            var candidates = new List<ManifestField> { head };
            for (var i = 0; i < segments.Count; i++)
            {
                var segment = segments[i];
                if (segment.Key is { } itemKey)
                {
                    var itemScopes = new List<(IReadOnlyList<ManifestField> Fields, IReadOnlyList<ManifestField>? Computed)>();
                    foreach (var candidate in candidates)
                    {
                        if (candidate.Kind == "objects")
                        {
                            if (ObjectFields(candidate.Object) is { } objectFields)
                            {
                                itemScopes.Add((objectFields, null));
                            }
                        }
                        else if (candidate.Kind == "components")
                        {
                            foreach (var type in ComponentTypes(candidate, itemKey, types))
                            {
                                itemScopes.Add((type.Fields, type.Computed));
                            }
                        }
                    }
                    if (itemScopes.Count == 0)
                    {
                        return;
                    }
                    if (i == segments.Count - 1)
                    {
                        if (value is JsonObject item && item["fields"] is JsonObject itemFields)
                        {
                            if (Text(item["type"]) is { } typeKey && SchemaType(typeKey) is { } exact && exact.Kind == "component")
                            {
                                await WalkFieldsAsync(itemFields, exact.Fields, exact.Computed, ids, types).ConfigureAwait(false);
                            }
                            else
                            {
                                foreach (var scope in itemScopes)
                                {
                                    await WalkFieldsAsync(itemFields, scope.Fields, scope.Computed, ids, types).ConfigureAwait(false);
                                }
                            }
                        }
                        return;
                    }
                    if (segments[i + 1].Field is not { } nextName)
                    {
                        return;
                    }
                    i++;
                    candidates = [];
                    foreach (var scope in itemScopes)
                    {
                        if (FieldOf(scope.Fields, nextName, scope.Computed, whole: true) is { } child)
                        {
                            candidates.Add(child);
                        }
                    }
                    if (candidates.Count == 0)
                    {
                        return;
                    }
                    continue;
                }
                if (segment.Field is not { } name)
                {
                    return;
                }
                var children = new List<ManifestField>();
                foreach (var candidate in candidates)
                {
                    if (candidate.Kind == "object")
                    {
                        if (ObjectFields(candidate.Object) is { } objectFields && FieldOf(objectFields, name, null, whole: true) is { } child)
                        {
                            children.Add(child);
                        }
                    }
                    else if (candidate.Kind == "component")
                    {
                        foreach (var type in ComponentTypes(candidate, null, types))
                        {
                            if (FieldOf(type.Fields, name, type.Computed, whole: true) is { } child)
                            {
                                children.Add(child);
                            }
                        }
                    }
                }
                if (children.Count == 0)
                {
                    return;
                }
                candidates = children;
            }
            foreach (var candidate in candidates)
            {
                await WalkFieldValueAsync(candidate, value, ids, types).ConfigureAwait(false);
            }
        }

        async Task WalkFieldsAsync(JsonObject fields, IReadOnlyList<ManifestField>? definitions, IReadOnlyList<ManifestField>? computed,
            HashSet<string> ids, IReadOnlyDictionary<string, string>? types)
        {
            if (definitions is null)
            {
                return;
            }
            foreach (var (key, value) in fields)
            {
                await WalkFieldKeyAsync(key, value, definitions, computed, ids, types).ConfigureAwait(false);
            }
        }

        async Task AddMarkdownReferencesAsync(JsonObject step, JsonObject fields, HashSet<string> ids)
        {
            if (TypeOfStep(step) is not { } type)
            {
                return;
            }
            var types = new Dictionary<string, string>(StringComparer.Ordinal);
            if (EntryOf(step) is { } entry)
            {
                if (!entryComponentTypes.TryGetValue(entry, out types))
                {
                    entryComponentTypes[entry] = types = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var candidate in steps)
                    {
                        if (string.Equals(EntryOf(candidate), entry, StringComparison.OrdinalIgnoreCase) && candidate["fields"] is { } candidateFields)
                        {
                            CollectComponentTypes(candidateFields, types);
                        }
                    }
                    if (originals.TryGetValue(entry, out var original) && original["fields"] is { } originalFields)
                    {
                        CollectComponentTypes(originalFields, types);
                    }
                    if (export.Entries.TryGetValue(entry, out var exported) && exported.Read?["fields"] is { } entryFields)
                    {
                        CollectComponentTypes(entryFields, types);
                    }
                    if (images.Reads.TryGetValue(entry, out var read) && read["fields"] is { } readFields)
                    {
                        CollectComponentTypes(readFields, types);
                    }
                }
            }
            CollectComponentTypes(fields, types);
            await WalkFieldsAsync(fields, type.Fields, type.Computed, ids, types).ConfigureAwait(false);
        }

        async Task<HashSet<string>> ReferencesInStepAsync(JsonObject step)
        {
            SyncPendingTextWrites();
            if (stepReferenceCache.TryGetValue(step, out var known))
            {
                return known;
            }
            var ids = await GenericReferencesInAsync(step).ConfigureAwait(false);
            if (step["fields"] is JsonObject fields)
            {
                await AddMarkdownReferencesAsync(step, fields, ids).ConfigureAwait(false);
            }
            return stepReferenceCache[step] = ids;
        }

        async Task<HashSet<string>> ReferencesInStepFieldsAsync(JsonObject step)
        {
            SyncPendingTextWrites();
            if (fieldsReferenceCache.TryGetValue(step, out var known))
            {
                return known;
            }
            var ids = await GenericReferencesInAsync(step["fields"]).ConfigureAwait(false);
            if (step["fields"] is JsonObject fields)
            {
                await AddMarkdownReferencesAsync(step, fields, ids).ConfigureAwait(false);
            }
            return fieldsReferenceCache[step] = ids;
        }

        var everything = refs.Count == 0 && types.Count == 0 && site is null;
        var exported = export.Entries.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var sharedTextFiles = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (entry, mapped, reference) in textReferences)
        {
            if (entry is not null && exported.Contains(entry) && mapped)
            {
                continue;
            }
            try
            {
                sharedTextFiles.Add(Path.GetFullPath(PlanFile.ResolveReference(reference, folder, display)));
            }
            catch (CliProblemException e) when (e.Problem.Reason == "fileNotFound")
            {
                sharedTextFiles.Add(Path.GetFullPath(Path.Combine(folder, reference[1..].Replace('\\', Path.DirectorySeparatorChar))));
            }
        }

        // What the plan's own assets ($asset) have as their visibility and fields now: those an exported entry refers to and
        // those the selection names or finds. Read before any text file is written.
        var held = export.Order.SelectMany(id => export.Entries[id].References).Where(images.Values.ContainsKey).Concat(export.Skipped).ToHashSet(StringComparer.OrdinalIgnoreCase);
        await images.LoadReadsAsync(held, export).ConfigureAwait(false);

        // New entries get a key from their slug or title.
        var added = new List<string>();
        // An entry the plan creates by id without a key stays so.
        foreach (var id in export.Order.Where(id => !keyOf.ContainsKey(id) && !originals.ContainsKey(id)))
        {
            var key = NewKey(export.Entries[id], id, keys);
            keys.Add(key);
            keyOf[id] = key;
            idOf[key] = id;
            added.Add(key);
        }

        // Rich text's links to the plan's entries are key links (aronia:$routes), read back as the host's plan apply reads
        // them: a key the plan names is its entry, any other UUIDv5(namespace, key).
        var links = new PlanLinks(
            key => Guid.Parse(idOf.TryGetValue(key, out var id) ? id : IdOfKey(key)),
            id => keyOf.TryGetValue(id, out var key) ? key : null);

        // Each exported entry's steps, written again.
        var siblings = new Dictionary<(string?, string?), List<string>>();
        async Task<List<string>> SiblingsAsync(string? parent, string? entrySite) =>
            siblings.TryGetValue((parent, entrySite), out var known) ? known : siblings[(parent, entrySite)] = await PlanExport.SiblingsAsync(connection, parent, entrySite, ct).ConfigureAwait(false);
        // A path target is resolved as the plan's own apply resolves it: in the step's site, and in its locale when the site's
        // paths don't name locales. One read per distinct path, none when a plan names no path. A path that leads nowhere or
        // to an unpublished page isn't the same place.
        var resolvedPaths = new Dictionary<(string Site, string? Locale, string Path), Task<string?>>();
        async Task<string?> ResolveAliasAsync(string alias, CancellationToken ct)
        {
            try
            {
                var read = await Exec.RunAsync(connection, "entries.get", new JsonObject { ["entry"] = alias }, new ExecOptions(), ct).ConfigureAwait(false);
                return read.Data?["id"] is JsonValue value && value.TryGetValue<string>(out var text) ? IdText(text) : null;
            }
            catch (CliProblemException e) when (e.Problem.Code == "not_found" || (e.Problem.Code == "usage" && e.Problem.Reason == "badRef"))
            {
                return null;
            }
        }
        async Task<string?> ResolvePathAsync(JsonObject target, string? site, CancellationToken ct)
        {
            if ((string?)target["path"] is not { } raw || NormalizePath(raw) is not { } normalized)
            {
                return null;
            }
            var named = (string?)target["locale"];
            var siteManifest = site is null ? null : export.Schema.Sites.FirstOrDefault(s => s.Id == site);
            var pathsNameLocale = siteManifest is null || siteManifest.UrlStrategy != "hostPerLocale" || siteManifest.Locales.Count == 1;
            var locale = named is not null && !pathsNameLocale ? named : null;
            var key = (site ?? "", locale ?? "", normalized);
            if (!resolvedPaths.TryGetValue(key, out var pending))
            {
                var alias = site is null ? normalized : locale is null ? $"{site}:{normalized}" : $"{site}:{locale}:{normalized}";
                resolvedPaths[key] = pending = ResolveAliasAsync(alias, ct);
            }
            return await pending.ConfigureAwait(false);
        }
        async Task<(bool Ok, string? Id)> ResolveTargetAsync(JsonNode? target, string? site, CancellationToken ct)
        {
            if (target is null)
            {
                return (true, null);
            }
            if (target is JsonObject o && (string?)o["path"] is not null)
            {
                var path = await ResolvePathAsync(o, site, ct).ConfigureAwait(false);
                return path is null ? (false, null) : (true, path);
            }
            return Target(target) is { } id ? (true, id) : (false, null);
        }
        var creates = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
        var setForOriginal = new Dictionary<JsonObject, JsonObject>(ReferenceEqualityComparer.Instance);
        var originalOf = new Dictionary<JsonObject, JsonObject>(ReferenceEqualityComparer.Instance);
        mapper = new PlanValueMapper(
            export.Schema, folder, display, links, images.Values, images.ValueLocales, images.IdsByNode, export.ReferenceNodes, images.FileShas, IdOfKey, keyOf, connection, sharedTextFiles, files);
        images.Attach(export, mapper);

        // --- Step shells and their final order (docs/spec/08-agents.md#plans): every step keeps its place before any
        // value is merged. The only step that moves is a set step about an image only $asset values make, standing
        // before the first step that makes it: it moves right after that step. ---
        var units = new Dictionary<string, Unit>(StringComparer.OrdinalIgnoreCase);

        async Task<Unit> BuildUnitShellAsync(string id, PlanExport.Exported entry)
        {
            var create = entry.Steps[0];
            var key = keyOf.GetValueOrDefault(id);
            var before = originals.GetValueOrDefault(id);
            var defaultLocale = PlanWriters.DefaultLocale(export.Schema, entry.Site);
            var planWriters = new PlanWriters(export.Schema, entry.Type, defaultLocale);
            var hasVariants = entry.Type.Fields.Any(f => f.Localized);
            var step = new JsonObject { ["create"] = create["create"]!.DeepClone() };
            if (key is not null)
            {
                step["key"] = key;
            }
            if (key is null || !string.Equals(DeterministicIds.Create(ns, key).ToString(), id, StringComparison.OrdinalIgnoreCase))
            {
                step["id"] = before?["id"]?.DeepClone() ?? id;
            }
            if (create["site"] is { } entrySite)
            {
                step["site"] = entrySite.DeepClone();
            }
            if ((string?)create["parent"] is { } parent)
            {
                // The plan's own way of naming the parent stays while it names the same page (a path is taken to).
                var named = before?["parent"];
                var same = named is not null && await ResolveTargetAsync(named, (string?)create["site"] ?? entry.Site, ct).ConfigureAwait(false) is { Ok: true, Id: var target }
                    && string.Equals(target, parent, StringComparison.OrdinalIgnoreCase);
                if (same && named is JsonObject path && path["path"] is not null)
                {
                    step["parent"] = named.DeepClone();
                }
                else if (keyOf.TryGetValue(parent, out var parentKey))
                {
                    var reference = new JsonObject { ["$key"] = parentKey };
                    foreach (var (name, value) in same && named is JsonObject o ? o.Where(p => !TargetNames.Contains(p.Key)) : [])
                    {
                        reference[name] = value?.DeepClone();
                    }
                    step["parent"] = reference;
                }
                else
                {
                    step["parent"] = same ? named!.DeepClone() : parent;
                }
            }
            // The plan's after and before stay where the tree still has the page there; else the order of the steps says it.
            foreach (var name in new[] { "after", "before" })
            {
                if (entry.Tree && before?[name] is { } neighbour && Target(neighbour) is { } other)
                {
                    var order = await SiblingsAsync((string?)create["parent"], entry.Site).ConfigureAwait(false);
                    var at = order.FindIndex(s => string.Equals(s, id, StringComparison.OrdinalIgnoreCase));
                    var next = name == "after" ? at - 1 : at + 1;
                    if (at >= 0 && next >= 0 && next < order.Count && string.Equals(order[next], other, StringComparison.OrdinalIgnoreCase))
                    {
                        step[name] = neighbour.DeepClone();
                    }
                }
            }
            var localeChanged = false;
            if (before is not null)
            {
                var plannedLocale = before.TryGetPropertyValue("locale", out var plannedLocaleNode) ? PlanWriters.Text(plannedLocaleNode) : null;
                if (plannedLocale is not null)
                {
                    step["locale"] = plannedLocaleNode!.DeepClone();
                }
                if (hasVariants)
                {
                    var hostLocales = entry.Steps.Select(s => PlanWriters.Text(s["locale"])).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
                    if (!hostLocales.Contains(planWriters.LocaleOf(plannedLocale)))
                    {
                        var chosen = PlanWriters.Text(create["locale"]) ?? hostLocales.FirstOrDefault();
                        if (chosen is not null)
                        {
                            step["locale"] = chosen;
                            localeChanged = !string.Equals(chosen, planWriters.LocaleOf(plannedLocale), StringComparison.OrdinalIgnoreCase);
                        }
                    }
                }
            }
            else if (create["locale"] is { } hostLocale)
            {
                step["locale"] = hostLocale.DeepClone();
            }
            if (before?["mode"] is { } mode)
            {
                step["mode"] = mode.DeepClone();
            }
            if ((create["publishedAt"] ?? before?["publishedAt"]) is { } firstPublished)
            {
                step["publishedAt"] = firstPublished.DeepClone();
            }
            var createFields = before?["fields"] is JsonObject oldCreate ? (JsonObject)oldCreate.DeepClone() : new JsonObject();
            var createHadFields = before is null || before.ContainsKey("fields");
            step["fields"] = createFields;
            if (before?["visibility"] is not null)
            {
                step["visibility"] = before["visibility"]!.DeepClone();
            }
            step = KeepUnknown(step, before);
            createFields = step["fields"]!.AsObject();
            var createWriter = new PlanWriters.Writer(createFields, PlanWriters.Text(step["locale"]), "create");
            var originalShells = new List<SetShell>();
            var sets = new List<JsonObject>();
            var originalWrites = originals.ContainsKey(id) && originalSetsByEntry.TryGetValue(id, out var originalForEntry) ? originalForEntry : [];
            foreach (var originalSet in originalWrites)
            {
                var setStep = new JsonObject
                {
                    ["set"] = originalSet["set"]?.DeepClone() ?? (key is null ? JsonValue.Create(id) : new JsonObject { ["$key"] = key }),
                };
                if (originalSet.TryGetPropertyValue("locale", out var setLocaleNode))
                {
                    setStep["locale"] = setLocaleNode?.DeepClone();
                }
                if (originalSet["visibility"] is not null)
                {
                    setStep["visibility"] = originalSet["visibility"]!.DeepClone();
                }
                var hadFields = originalSet.ContainsKey("fields");
                var setFields = originalSet["fields"] is JsonObject oldSet ? (JsonObject)oldSet.DeepClone() : new JsonObject();
                setStep["fields"] = setFields;
                setStep = KeepUnknown(setStep, originalSet);
                setFields = setStep["fields"]!.AsObject();
                var setLocale = planWriters.LocaleOf(PlanWriters.Text(setStep["locale"]));
                var setWriter = new PlanWriters.Writer(setFields, PlanWriters.Text(setStep["locale"]), "set:" + setLocale);
                originalShells.Add(new SetShell(originalSet, setStep, setFields, setWriter, hadFields));
                originalOf[setStep] = originalSet;
                setForOriginal[originalSet] = setStep;
                sets.Add(setStep);
            }
            var createLocale = planWriters.LocaleOf(PlanWriters.Text(step["locale"]));
            var hostCreateFields = create["fields"] as JsonObject ?? new JsonObject();
            var hostCreateLocale = planWriters.LocaleOf(PlanWriters.Text(create["locale"]));
            var hostSets = entry.Steps.Skip(1).Where(s => PlanWriters.Text(s["locale"]) is not null).ToList();
            var existingLocales = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { createLocale };
            foreach (var shell in originalShells)
            {
                existingLocales.Add(planWriters.LocaleOf(PlanWriters.Text(shell.Step["locale"])));
            }
            var synthetics = new List<SyntheticShell>();
            if (hasVariants)
            {
                foreach (var locale in new[] { hostCreateLocale }.Concat(hostSets.Select(s => PlanWriters.Text(s["locale"])!)).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (!existingLocales.Add(locale))
                    {
                        continue;
                    }
                    var setFields = new JsonObject();
                    var setStep = new JsonObject
                    {
                        ["set"] = key is null ? JsonValue.Create(id) : new JsonObject { ["$key"] = key },
                        ["locale"] = locale,
                        ["fields"] = setFields,
                    };
                    synthetics.Add(new SyntheticShell(setStep, setFields, new PlanWriters.Writer(setFields, locale, "set:" + locale)));
                }
            }
            var hostValues = new List<PlanWriters.FieldValue>();
            foreach (var (name, value) in hostCreateFields)
            {
                if (entry.Type.Fields.FirstOrDefault(f => f.Key == name) is { } field)
                {
                    hostValues.Add(new PlanWriters.FieldValue(field, hasVariants && field.Localized ? hostCreateLocale : null, value));
                }
            }
            foreach (var hostSet in hostSets)
            {
                var locale = PlanWriters.Text(hostSet["locale"])!;
                foreach (var (name, value) in hostSet["fields"] as JsonObject ?? new JsonObject())
                {
                    if (entry.Type.Fields.FirstOrDefault(f => f.Key == name && f.Localized) is { } field)
                    {
                        hostValues.Add(new PlanWriters.FieldValue(field, locale, value));
                    }
                }
            }
            return new Unit
            {
                Id = id, Entry = entry, Key = key, Before = before, HostCreateStep = create, CreateStep = step,
                CreateFields = createFields, CreateHadFields = createHadFields, Types = planWriters,
                CreateLocale = createLocale, HostCreateLocale = hostCreateLocale, HostCreateFields = hostCreateFields,
                HostValues = hostValues, HasVariants = hasVariants, LocaleChanged = localeChanged,
                PlannedVisibility = planned.Contains(id), CreateWriter = createWriter, OriginalSets = originalShells,
                Synthetics = synthetics,
            };
        }
        foreach (var id in export.Order)
        {
            var unit = await BuildUnitShellAsync(id, export.Entries[id]).ConfigureAwait(false);
            units[id] = unit;
            creates[id] = unit.CreateStep;
        }

        // A move step of an exported entry stays only while applying it keeps the page where it is: its parent (by $key, id
        // or path) and its after and before (by $key or id only) all true. Otherwise it goes with a warning naming its place:
        // the create step says where the page is. A move step of an entry this export doesn't cover stays as it was.
        string? MoveTarget(JsonObject step) => step["move"] is null ? null : Target(step["move"]);
        async Task<bool> MoveIsTrueAsync(JsonObject step, string id, CancellationToken ct)
        {
            var entry = export.Entries[id];
            var resolvedParent = await ResolveTargetAsync(step.TryGetPropertyValue("parent", out var parentNode) ? parentNode : null, entry.Site, ct).ConfigureAwait(false);
            if (!resolvedParent.Ok || !string.Equals(resolvedParent.Id, entry.Parent, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            var hasAfter = step.TryGetPropertyValue("after", out var afterNode) && afterNode is not null;
            var hasBefore = step.TryGetPropertyValue("before", out var beforeNode) && beforeNode is not null;
            if (!hasAfter && !hasBefore)
            {
                return true;
            }
            string? afterId = null;
            string? beforeId = null;
            if (hasAfter)
            {
                var resolved = await ResolveTargetAsync(afterNode, entry.Site, ct).ConfigureAwait(false);
                if (!resolved.Ok || resolved.Id is null)
                {
                    return false;
                }
                afterId = resolved.Id;
            }
            if (hasBefore)
            {
                var resolved = await ResolveTargetAsync(beforeNode, entry.Site, ct).ConfigureAwait(false);
                if (!resolved.Ok || resolved.Id is null)
                {
                    return false;
                }
                beforeId = resolved.Id;
            }
            var order = await SiblingsAsync(entry.Parent, entry.Site).ConfigureAwait(false);
            int Find(string? other) => other is null ? -1 : order.FindIndex(s => string.Equals(s, other, StringComparison.OrdinalIgnoreCase));
            var at = Find(id);
            if (at < 0)
            {
                return false;
            }
            if (hasAfter && hasBefore)
            {
                var (afterAt, beforeAt) = (Find(afterId), Find(beforeId));
                return afterAt >= 0 && beforeAt >= 0 && afterAt < at && at < beforeAt;
            }
            if (hasAfter)
            {
                var afterPosition = Find(afterId);
                return afterPosition >= 0 && afterPosition == at - 1;
            }
            var beforePosition = Find(beforeId);
            return beforePosition >= 0 && beforePosition == at + 1;
        }
        var droppedMoves = new HashSet<JsonObject>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            if (step["move"] is not null && MoveTarget(step) is { } moveEntry && exported.Contains(moveEntry)
                && !await MoveIsTrueAsync(step, moveEntry, ct).ConfigureAwait(false))
            {
                droppedMoves.Add(step);
                connection.Output.Warnings.Add($"The move step at /steps/{i} doesn't leave the page where it is, so it was removed; the create step says where the page is.");
            }
        }

        // The steps: each in its place, a set step included, before its create step too. An exported entry's create step
        // stands for its new create and new set steps; a plan entry the environment no longer has is removed (when
        // everything is exported), new entries at the end.
        var removed = new List<string>();
        var gone = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (everything)
        {
            // A step goes only when its entry is in entries.find's deleted list; anything else stays, with one warning naming
            // its places and why. entries.find doesn't show entries that exist only in an open changeset, so access.mine says
            // what this actor reads to explain what the export can't settle.
            var candidates = originals.Where(o => !exported.Contains(o.Key) && !held.Contains(o.Key)).ToList();
            int PlaceOf(JsonObject step)
            {
                for (var i = 0; i < steps.Count; i++)
                {
                    if (ReferenceEquals(steps[i], step))
                    {
                        return i;
                    }
                }
                return -1;
            }
            string? SiteOf(JsonObject step, HashSet<string> seen)
            {
                if ((string?)step["site"] is { } declared)
                {
                    return declared;
                }
                if (step["parent"] is not { } parent || Target(parent) is not { } parentId || !seen.Add(parentId))
                {
                    return null;
                }
                if (originals.TryGetValue(parentId, out var parentStep))
                {
                    return SiteOf(parentStep, seen);
                }
                return export.Entries.TryGetValue(parentId, out var parentEntry) ? parentEntry.Site : null;
            }
            static JsonObject? TypeAccessOf(JsonObject? access, string site, string? type)
            {
                if (access?["sites"] is not JsonArray sites)
                {
                    return null;
                }
                foreach (var found in sites.OfType<JsonObject>().Where(s => (string?)s["site"] == site))
                {
                    return (found["types"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(t => (string?)t["type"] == type);
                }
                return null;
            }
            static bool CanRead(JsonObject? access, string site, string? type) =>
                TypeAccessOf(access, site, type) is { } typeAccess
                && typeAccess["permissions"] is JsonArray permissions && permissions.Any(p => (string?)p == "content.read")
                && (typeAccess["limited"] is not JsonArray limited || limited.Count == 0);
            string ReasonFor(string? site, string? type, JsonObject? access)
            {
                if (site is null)
                {
                    return "its entry has no site in the plan (a shared entry or a parent outside it)";
                }
                if (access?["sites"] is not JsonArray sites || !sites.OfType<JsonObject>().Any(s => (string?)s["site"] == site))
                {
                    return $"you don't read the site '{site}'";
                }
                return CanRead(access, site, type)
                    ? "it may still be in a changeset this export doesn't see"
                    : $"'{type}' entries there are outside your grant in '{site}'";
            }
            async Task<HashSet<string>> DeletedIdsAsync(CancellationToken ct)
            {
                var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                string? cursor = null;
                do
                {
                    var input = new JsonObject { ["limit"] = 100, ["deleted"] = true };
                    if (cursor is not null)
                    {
                        input["cursor"] = cursor;
                    }
                    var page = (await Exec.RunAsync(connection, "entries.find", input, new ExecOptions(), ct).ConfigureAwait(false)).Data;
                    foreach (var item in page?["items"]?.AsArray().OfType<JsonObject>() ?? [])
                    {
                        if ((string?)item["id"] is { } id)
                        {
                            ids.Add(id);
                        }
                    }
                    cursor = (string?)page?["next"];
                }
                while (cursor is not null);
                return ids;
            }
            if (candidates.Count > 0)
            {
                var access = (await Exec.RunAsync(connection, "access.mine", new JsonObject(), new ExecOptions(), ct).ConfigureAwait(false)).Data as JsonObject;
                var deleted = await DeletedIdsAsync(ct).ConfigureAwait(false);
                var kept = new List<(string Key, JsonObject Step, string? Site, string? Type, string Reason)>();
                foreach (var (id, step) in candidates)
                {
                    var stepSite = SiteOf(step, []);
                    var stepType = (string?)step["create"];
                    if (deleted.Contains(id))
                    {
                        gone.Add(id);
                        removed.Add((string?)step["key"] ?? id);
                    }
                    else
                    {
                        kept.Add(((string?)step["key"] ?? id, step, stepSite, stepType, ReasonFor(stepSite, stepType, access)));
                    }
                }
                if (kept.Count > 0)
                {
                    connection.Output.Warnings.Add($"Left {kept.Count} step(s) alone because this export can't tell whether their entries are gone: "
                        + string.Join("; ", kept.Select(k => $"/steps/{PlaceOf(k.Step)} ({k.Key} {k.Type}{(k.Site is null ? "" : $" in {k.Site}")}): {k.Reason}")) + ".");
                }
            }
        }
        var sequence = new List<object>();
        var placed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var step in steps)
        {
            var entry = EntryOf(step);
            if (droppedMoves.Contains(step))
            {
                continue;
            }
            if (step["create"] is not null && entry is not null && exported.Contains(entry))
            {
                if (placed.Add(entry))
                {
                    sequence.Add(entry);
                    if (units.TryGetValue(entry, out var unit))
                    {
                        foreach (var synthetic in unit.Synthetics)
                        {
                            sequence.Add(synthetic.Step);
                        }
                    }
                }
                continue;
            }
            if (step["set"] is not null && entry is not null && exported.Contains(entry) && originals.ContainsKey(entry))
            {
                if (setForOriginal.TryGetValue(step, out var built))
                {
                    sequence.Add(built);
                }
                continue;
            }
            if (entry is not null && (step["create"] is not null || step["set"] is not null) && (exported.Contains(entry) || gone.Contains(entry)))
            {
                // Written again with its entry, or its entry is gone.
                continue;
            }
            sequence.Add(step);
        }
        foreach (var id in export.Order.Where(placed.Add))
        {
            sequence.Add(id);
            if (units.TryGetValue(id, out var unit))
            {
                foreach (var synthetic in unit.Synthetics)
                {
                    sequence.Add(synthetic.Step);
                }
            }
        }

        // Siblings in the tree's order: their create steps swap places (a plan places the pages it creates in step order).
        foreach (var group in export.Order.Where(id => export.Entries[id].Tree).GroupBy(id => export.Entries[id].Parent ?? "root:" + export.Entries[id].Site, StringComparer.OrdinalIgnoreCase))
        {
            var members = group.ToList();
            if (members.Count < 2)
            {
                continue;
            }
            var first = export.Entries[members[0]];
            var tree = await PlanExport.TreeOrderAsync(connection, first.Parent, first.Site, members, ct).ConfigureAwait(false);
            var slots = sequence.Select((item, index) => (item, index)).Where(p => p.item is string id && members.Contains(id, StringComparer.OrdinalIgnoreCase)).Select(p => p.index).ToList();
            for (var i = 0; i < slots.Count; i++)
            {
                sequence[slots[i]] = tree[i];
            }
        }
        // A new (synthetic) set step of an entry goes right after its create step, which may have moved with its siblings.
        void PositionSynthetics()
        {
            foreach (var unit in units.Values)
            {
                foreach (var synthetic in unit.Synthetics)
                {
                    sequence.Remove(synthetic.Step);
                }
            }
            foreach (var unit in units.Values)
            {
                var at = sequence.FindIndex(item => item is string id && string.Equals(id, unit.Id, StringComparison.OrdinalIgnoreCase));
                if (at < 0)
                {
                    continue;
                }
                var inserts = unit.Synthetics.Select(s => (object)s.Step).ToList();
                sequence.InsertRange(at + 1, inserts);
            }
        }
        PositionSynthetics();

        async Task MergeUnitAsync(Unit unit, IReadOnlyList<JsonObject> steps)
        {
            var occurrences = await images.WritersAsync(unit.Id, steps).ConfigureAwait(false);
            var ordered = occurrences.Select(o => (o.Step, o.Writer)).ToList();
            var hostCreate = unit.HostCreateStep;
            var orderedVisibility = occurrences
                .Where(o => o.Form is null && o.Step["visibility"] is not null)
                .Select(o => (Step: o.Step, Original: ReferenceEquals(o.Step, unit.CreateStep)
                    ? unit.Before
                    : unit.OriginalSets.FirstOrDefault(s => ReferenceEquals(s.Step, o.Step))?.Original))
                .ToList();
            var lastVisibility = orderedVisibility.Count == 0 ? (Step: (JsonObject?)null, Original: (JsonObject?)null) : orderedVisibility[^1];
            JsonNode? createVisibility;
            if (unit.Before is not null && ReferenceEquals(unit.CreateStep, lastVisibility.Step))
            {
                createVisibility = Visibility(hostCreate["visibility"], unit.Entry.KnowsVisibility, unit.Before, true);
            }
            else if (unit.Before?["visibility"] is not null)
            {
                createVisibility = unit.Before["visibility"]?.DeepClone();
            }
            else if (orderedVisibility.Count == 0)
            {
                createVisibility = Visibility(hostCreate["visibility"], unit.Entry.KnowsVisibility, unit.Before, unit.PlannedVisibility);
            }
            else
            {
                createVisibility = null;
            }
            if (createVisibility is not null)
            {
                unit.CreateStep["visibility"] = createVisibility;
            }
            else
            {
                unit.CreateStep.Remove("visibility");
            }
            foreach (var shell in unit.OriginalSets)
            {
                if (ReferenceEquals(shell.Step, lastVisibility.Step))
                {
                    shell.Step["visibility"] = Visibility(hostCreate["visibility"], unit.Entry.KnowsVisibility, shell.Original, true);
                }
                else if (shell.Original["visibility"] is not null)
                {
                    shell.Step["visibility"] = shell.Original["visibility"]!.DeepClone();
                }
                else
                {
                    shell.Step.Remove("visibility");
                }
            }
            var writers = ordered.Select(w => w.Writer).ToList();
            var blobNames = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            foreach (var writer in writers)
            {
                foreach (var (name, value) in writer.Target)
                {
                    if (unit.Types.ReadKey(name) is { } fieldKey && fieldKey.Field.Kind == "blob" && fieldKey.Whole
                        && PlanWriters.BlobShaWithoutName(value) is { } sha && !blobNames.ContainsKey(sha))
                    {
                        blobNames[sha] = await images.BlobNameAsync(sha.ToLowerInvariant()).ConfigureAwait(false);
                    }
                }
            }
            JsonNode? NormalizeBlob(ManifestField field, JsonNode? node) =>
                field.Kind == "blob" && PlanWriters.BlobShaWithoutName(node) is { } sha
                    ? PlanWriters.WithBlobName(node, blobNames.GetValueOrDefault(sha))
                    : node;
            var hostValues = unit.HostValues;
            if (unit.Entry.Read is { } read && unit.Entry.Type.Fields.FirstOrDefault(f => f.Key == "blob") is { } blobField
                && unit.HostValues.FirstOrDefault(h => h.Field.Key == "blob" && h.Locale is null) is { Value: JsonObject storedBlob } blobHost
                && PlanWriters.Text(storedBlob["sha256"]) is { Length: 64 })
            {
                var blobWriter = ((PlanWriters.Writer Writer, string RawKey)?)null;
                foreach (var (_, writer) in ordered)
                {
                    foreach (var (name, _) in writer.Target)
                    {
                        if (writer.Directives && name is "$asset" or "type")
                        {
                            continue;
                        }
                        if (unit.Types.ReadKey(name) is { Whole: true } key && key.Field.Key == "blob")
                        {
                            blobWriter = (writer, name);
                        }
                    }
                }
                var targetWriter = blobWriter?.Writer ?? unit.CreateWriter;
                var rawKey = blobWriter?.RawKey ?? unit.CreateFields.Select(p => p.Key)
                    .FirstOrDefault(k => unit.Types.ReadKey(k) is { Whole: true } key && key.Field.Key == "blob") ?? "blob";
                var planBlob = targetWriter.Target[rawKey];
                var mergedBlob = await images.MergeBlobNodeAsync(unit.Id, read, blobField, storedBlob, planBlob).ConfigureAwait(false);
                if (!ReferenceEquals(planBlob, mergedBlob))
                {
                    targetWriter.Target[rawKey] = mergedBlob;
                }
                hostValues = [.. unit.HostValues.Where(h => h.Field.Key != blobHost.Field.Key)];
            }
            if (unit.LocaleChanged)
            {
                // The plan's create step names another locale now: take the site's values for that locale, keeping the
                // plan's own form for fields that still say the same.
                foreach (var (name, hostValue) in unit.HostCreateFields)
                {
                    if (unit.Entry.Type.Fields.FirstOrDefault(f => f.Key == name) is not { } field)
                    {
                        continue;
                    }
                    var rawKey = unit.CreateFields.Select(p => p.Key)
                        .FirstOrDefault(key => unit.Types.ReadKey(key) is { Whole: true } known && known.Field.Key == field.Key) ?? name;
                    var had = unit.CreateFields.ContainsKey(rawKey);
                    unit.CreateFields[rawKey] = mapper.MapField(hostValue, had ? unit.CreateFields[rawKey] : null, had, field,
                        $"{unit.Id}.create.{rawKey}", unit.HostCreateLocale);
                }
            }
            PlanWriters.Writer? Fallback(ManifestField field, string? fieldLocale, JsonNode? hostValue)
            {
                if (IsDefault(field, hostValue))
                {
                    return null;
                }
                if (!unit.HasVariants || !field.Localized || string.Equals(unit.CreateLocale, fieldLocale, StringComparison.OrdinalIgnoreCase))
                {
                    return unit.CreateWriter;
                }
                return writers.LastOrDefault(w => string.Equals(unit.Types.LocaleOf(w.StepLocale), fieldLocale, StringComparison.OrdinalIgnoreCase));
            }
            unit.Types.Merge(writers, hostValues, mapper, unit.Id, Fallback, NormalizeBlob);
            if (unit.CreateHadFields || unit.CreateFields.Count > 0)
            {
                unit.CreateStep["fields"] = unit.CreateFields;
            }
            else
            {
                unit.CreateStep.Remove("fields");
            }
            foreach (var shell in unit.OriginalSets)
            {
                if (!shell.HadFields && shell.Fields.Count == 0)
                {
                    shell.Step.Remove("fields");
                }
            }
        }
        var shellSteps = sequence.SelectMany(item => item is string id ? (IEnumerable<JsonObject>)[creates[id]] : [(JsonObject)item]).ToList();
        images.InvalidateWriters();
        foreach (var id in export.Order)
        {
            await MergeUnitAsync(units[id], shellSteps).ConfigureAwait(false);
        }
        foreach (var unit in units.Values)
        {
            unit.Synthetics.RemoveAll(synthetic =>
            {
                if (synthetic.Fields.Count > 0)
                {
                    return false;
                }
                sequence.Remove(synthetic.Step);
                return true;
            });
        }

        // Steps written again are copies, so a changed field inside one never changes the plan as it was read (the text is
        // compared with that).
        var replaced = new Dictionary<JsonObject, JsonObject>(ReferenceEqualityComparer.Instance);
        JsonObject Working(JsonObject step)
        {
            if (replaced.TryGetValue(step, out var copy))
            {
                return copy;
            }
            return replaced[step] = (JsonObject)step.DeepClone();
        }
        foreach (var item in sequence.OfType<JsonObject>())
        {
            Working(item);
        }
        images.InvalidateWriters();
        JsonObject StepOf(JsonObject step) => replaced.GetValueOrDefault(step) ?? step;
        List<JsonObject> Projected() => sequence.SelectMany(item => item is string id ? (IEnumerable<JsonObject>)[creates[id]] : [StepOf((JsonObject)item)]).ToList();

        // Which of those assets a step of the plan makes: a create step of the asset, or an $asset value naming it. A
        // reference to the asset by its id or key names it without making it.
        bool About(JsonObject step) => step["set"] is not null && Target(step["set"]) is { } target && images.Values.ContainsKey(target);
        var makerCache = new Dictionary<JsonObject, HashSet<string>>(ReferenceEqualityComparer.Instance);
        async Task<HashSet<string>> MakersOfAsync(JsonObject step)
        {
            if (makerCache.TryGetValue(step, out var known))
            {
                return known;
            }
            var madeBy = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (step["create"] is not null && EntryOf(step) is { } entry)
            {
                madeBy.Add(entry);
            }
            foreach (var asset in await images.AssetIdsInFieldsAsync(step["fields"]).ConfigureAwait(false))
            {
                madeBy.Add(asset);
            }
            return makerCache[step] = madeBy;
        }
        async Task<HashSet<string>> MadeAsync(IEnumerable<object> sequenceItems, IEnumerable<string> orderIds)
        {
            var made = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in sequenceItems)
            {
                if (item is string id)
                {
                    made.Add(id);
                }
                else if (item is JsonObject step)
                {
                    made.UnionWith(await MakersOfAsync(step).ConfigureAwait(false));
                }
            }
            foreach (var id in orderIds)
            {
                if (creates.TryGetValue(id, out var create))
                {
                    made.UnionWith(await MakersOfAsync(create).ConfigureAwait(false));
                }
            }
            return made;
        }
        async Task<bool> MakesAsync(object item, string asset)
        {
            if (item is string id)
            {
                return string.Equals(id, asset, StringComparison.OrdinalIgnoreCase)
                    || (creates.TryGetValue(id, out var create) && (await MakersOfAsync(create).ConfigureAwait(false)).Contains(asset));
            }
            return item is JsonObject step && (await MakersOfAsync(step).ConfigureAwait(false)).Contains(asset);
        }
        async Task<HashSet<string>> NamedAsync(IEnumerable<object> sequenceItems)
        {
            var named = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in sequenceItems)
            {
                if (item is string id)
                {
                    named.Add(id);
                    if (creates.TryGetValue(id, out var create))
                    {
                        named.UnionWith(await ReferencesInStepAsync(create).ConfigureAwait(false));
                    }
                    continue;
                }
                if (item is not JsonObject step)
                {
                    continue;
                }
                if (step["create"] is not null && EntryOf(step) is { } entry)
                {
                    named.Add(entry);
                }
                // A step that takes an entry away names it, but not for a use of it.
                foreach (var (name, value) in step)
                {
                    if (name is "set" or "delete" or "unpublish" or "key")
                    {
                        continue;
                    }
                    named.UnionWith(name == "fields"
                        ? await ReferencesInStepFieldsAsync(step).ConfigureAwait(false)
                        : await GenericReferencesInAsync(value).ConfigureAwait(false));
                }
            }
            return named;
        }

        // First move a set step about an image that stands before the first step that makes it, so that the image
        // writers are in the order applying the plan gives them; then decide which images need a step of their own.
        async Task MoveEarlyImageSetsAsync()
        {
            var aboutSteps = sequence.OfType<JsonObject>().Where(About).ToList();
            for (var aboutIndex = aboutSteps.Count - 1; aboutIndex >= 0; aboutIndex--)
            {
                var step = aboutSteps[aboutIndex];
                var asset = Target(step["set"])!;
                if (originals.ContainsKey(asset))
                {
                    // An image with a create step of its own exists before the plan's first step; its set steps stay.
                    continue;
                }
                var at = sequence.IndexOf(step);
                var firstMaker = -1;
                for (var i = 0; i < sequence.Count; i++)
                {
                    if (await MakesAsync(sequence[i], asset).ConfigureAwait(false))
                    {
                        firstMaker = i;
                        break;
                    }
                }
                if (firstMaker >= 0 && at < firstMaker)
                {
                    sequence.RemoveAt(at);
                    sequence.Insert(firstMaker, step);
                }
            }
        }
        await MoveEarlyImageSetsAsync().ConfigureAwait(false);

        // An image that only $asset values make has no create step, so the host doesn't make it before the first step;
        // if an earlier step names it by id or by a reference, it needs a create step of its own so the plan applies to
        // an empty host.
        var converted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        async Task<bool> NamesAssetAsync(JsonObject step, string asset) =>
            (await ReferencesInStepFieldsAsync(step).ConfigureAwait(false)).Contains(asset);
        async Task<bool> NamedBeforeMadeAsync(IReadOnlyList<JsonObject> order, string asset)
        {
            var namedEarlier = false;
            foreach (var step in order)
            {
                if ((await MakersOfAsync(step).ConfigureAwait(false)).Contains(asset))
                {
                    return namedEarlier;
                }
                namedEarlier |= await NamesAssetAsync(step, asset).ConfigureAwait(false);
            }
            return false;
        }
        HashSet<string>? lostWriterCandidates = null;
        async Task<HashSet<string>> LostWriterCandidatesAsync()
        {
            if (lostWriterCandidates is not null)
            {
                return lostWriterCandidates;
            }
            var candidates = images.Values.Keys.Where(asset => !images.Reads.ContainsKey(asset)).ToList();
            var lost = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (candidates.Count == 0)
            {
                return lostWriterCandidates = lost;
            }

            static List<object>? PathTo(JsonNode? root, JsonNode target)
            {
                if (root is null)
                {
                    return null;
                }
                if (ReferenceEquals(root, target))
                {
                    return [];
                }
                var parents = new Dictionary<JsonNode, (JsonNode Parent, object Segment)>(ReferenceEqualityComparer.Instance);
                var stack = new Stack<JsonNode>();
                stack.Push(root);
                while (stack.TryPop(out var current))
                {
                    if (ReferenceEquals(current, target))
                    {
                        var path = new List<object>();
                        var node = current;
                        while (parents.TryGetValue(node, out var link))
                        {
                            path.Add(link.Segment);
                            node = link.Parent;
                        }
                        path.Reverse();
                        return path;
                    }
                    if (current is JsonObject obj)
                    {
                        foreach (var (name, child) in obj)
                        {
                            if (child is not null && !parents.ContainsKey(child))
                            {
                                parents[child] = (current, name);
                                stack.Push(child);
                            }
                        }
                    }
                    else if (current is JsonArray array)
                    {
                        for (var i = 0; i < array.Count; i++)
                        {
                            if (array[i] is { } child && !parents.ContainsKey(child))
                            {
                                parents[child] = (current, i);
                                stack.Push(child);
                            }
                        }
                    }
                }
                return null;
            }
            static JsonNode? AtPath(JsonNode? root, IReadOnlyList<object> path)
            {
                var node = root;
                foreach (var segment in path)
                {
                    node = segment switch
                    {
                        string name when node is JsonObject obj => obj[name],
                        int index when node is JsonArray array && index < array.Count => array[index],
                        _ => null,
                    };
                    if (node is null)
                    {
                        return null;
                    }
                }
                return node;
            }

            var currentSteps = sequence.SelectMany(item => item is string id ? (IEnumerable<JsonObject>)[creates[id]]
                : item is JsonObject step ? [step] : []).ToList();
            var newStepOf = new Dictionary<JsonObject, JsonObject>(ReferenceEqualityComparer.Instance);
            foreach (var unit in units.Values)
            {
                if (unit.Before is not null)
                {
                    newStepOf[unit.Before] = unit.CreateStep;
                }
            }
            foreach (var (original, step) in setForOriginal)
            {
                newStepOf[original] = step;
            }
            var present = currentSteps.ToHashSet(ReferenceEqualityComparer.Instance);

            images.InvalidateWriters();
            var oldOccurrences = new Dictionary<string, List<PlanImages.Occurrence>>(StringComparer.OrdinalIgnoreCase);
            foreach (var asset in candidates)
            {
                oldOccurrences[asset] = [.. await images.WritersAsync(asset, steps).ConfigureAwait(false)];
            }
            images.InvalidateWriters();

            PlanWriters TypesFor(string asset)
            {
                ManifestType? type = null;
                foreach (var value in images.Values.GetValueOrDefault(asset) ?? [])
                {
                    if (PlanWriters.Text(value["type"]) is { } typeKey && export.Schema.Types.FirstOrDefault(t => t.Key == typeKey) is { } named)
                    {
                        type = named;
                        break;
                    }
                }
                type ??= export.Schema.Types.FirstOrDefault(t => t.Key == "image") ?? export.Schema.Types.FirstOrDefault(t => t.Kind == "asset");
                return new PlanWriters(export.Schema, type ?? throw new InvalidOperationException($"No asset type for {asset}."), PlanWriters.DefaultLocale(export.Schema, null));
            }
            static List<(string Field, string? Locale)> IdentitiesOf(PlanImages.Occurrence occurrence, PlanWriters types)
            {
                var identities = new List<(string Field, string? Locale)>();
                if (occurrence.Form is not null)
                {
                    identities.Add(("blob", null));
                }
                foreach (var (name, _) in occurrence.Writer.Target)
                {
                    if (occurrence.Writer.Directives && name is "$asset" or "type")
                    {
                        continue;
                    }
                    if (types.ReadKey(name) is { } key)
                    {
                        var identity = (key.Field.Key, types.Locale(key, occurrence.Writer.StepLocale));
                        if (!identities.Contains(identity))
                        {
                            identities.Add(identity);
                        }
                    }
                }
                return identities;
            }
            bool TakenAway(PlanImages.Occurrence occurrence, (string Field, string? Locale) identity, PlanWriters types)
            {
                var oldStep = occurrence.Step;
                if (!newStepOf.TryGetValue(oldStep, out var newStep))
                {
                    if (!present.Contains(oldStep))
                    {
                        return true;
                    }
                    newStep = oldStep;
                }
                if (occurrence.Form is not null)
                {
                    if (oldStep["fields"] is not { } oldFields || PathTo(oldFields, occurrence.Writer.Target) is not { } path)
                    {
                        return true;
                    }
                    var node = AtPath(newStep["fields"], path);
                    return !(node is JsonObject newAsset && newAsset.ContainsKey("$asset") && JsonNode.DeepEquals(occurrence.Writer.Target, newAsset));
                }
                if (newStep["fields"] is not JsonObject fields)
                {
                    return true;
                }
                if (ReferenceEquals(fields, occurrence.Writer.Target))
                {
                    return false;
                }
                foreach (var (name, value) in occurrence.Writer.Target)
                {
                    if (occurrence.Writer.Directives && name is "$asset" or "type")
                    {
                        continue;
                    }
                    if (types.ReadKey(name) is { } key && key.Field.Key == identity.Field && types.Locale(key, occurrence.Writer.StepLocale) == identity.Locale
                        && fields.TryGetPropertyValue(name, out var other) && JsonNode.DeepEquals(value, other))
                    {
                        return false;
                    }
                }
                return true;
            }

            foreach (var asset in candidates)
            {
                var types = TypesFor(asset);
                var last = new Dictionary<(string Field, string? Locale), PlanImages.Occurrence>();
                foreach (var occurrence in oldOccurrences[asset])
                {
                    foreach (var identity in IdentitiesOf(occurrence, types))
                    {
                        last[identity] = occurrence;
                    }
                }
                foreach (var (identity, occurrence) in last)
                {
                    if (TakenAway(occurrence, identity, types))
                    {
                        lost.Add(asset);
                        break;
                    }
                }
            }
            return lostWriterCandidates = lost;
        }
        await ReadImagesTheStepsNeedAsync().ConfigureAwait(false);
        var earlyOrder = Projected();
        foreach (var asset in images.Values.Keys.ToList())
        {
            if (!originals.ContainsKey(asset) && images.Reads.ContainsKey(asset) && await NamedBeforeMadeAsync(earlyOrder, asset).ConfigureAwait(false))
            {
                await ConvertAssetAsync(asset, rewriteReferences: true).ConfigureAwait(false);
            }
        }

        // Images the host has and the export covers whose fields or blob the plan's writers cannot say need a step of
        // their own. The decision is made before any image value is merged, on the order the steps will have.
        foreach (var asset in images.Values.Keys.ToList())
        {
            if (!converted.Contains(asset) && images.Reads.ContainsKey(asset) && await images.NeedsOwnStepAsync(asset, Projected()).ConfigureAwait(false))
            {
                await ConvertAssetAsync(asset, rewriteReferences: true).ConfigureAwait(false);
            }
        }

        async Task ConvertAssetAsync(string asset, bool rewriteReferences)
        {
            if (!converted.Add(asset))
            {
                return;
            }
            var own = await images.OwnEntryAsync(asset, Projected(), publishedAt).ConfigureAwait(false);
            images.Forget(asset);
            var entry = own.Entry;
            export.Entries[asset] = entry;
            var key = keyOf.GetValueOrDefault(asset);
            if (key is null)
            {
                key = NewKey(entry, asset, keys);
                keys.Add(key);
                keyOf[asset] = key;
                idOf[key] = asset;
                added.Add(key);
                markdownTextRefs.Clear();
            }
            for (var i = sequence.Count - 1; i >= 0; i--)
            {
                if (sequence[i] is JsonObject old && (old["set"] is not null || old["create"] is not null)
                    && string.Equals(EntryOf(old), asset, StringComparison.OrdinalIgnoreCase))
                {
                    sequence.RemoveAt(i);
                }
            }
            var unit = await BuildUnitShellAsync(asset, entry).ConfigureAwait(false);
            units[asset] = unit;
            creates[asset] = unit.CreateStep;
            images.KeepUnreadFields(own, unit.CreateStep, [.. unit.OriginalSets.Select(s => s.Step), .. unit.Synthetics.Select(s => s.Step)], (string?)entry.Steps[0]["locale"] ?? "");
            placed.Add(asset);
            sequence.Add(asset);
            foreach (var shell in unit.OriginalSets)
            {
                sequence.Add(shell.Step);
            }
            foreach (var synthetic in unit.Synthetics)
            {
                sequence.Add(synthetic.Step);
            }
            if (rewriteReferences)
            {
                await images.RewriteAssetUsesAsync(Projected(), asset, key).ConfigureAwait(false);
                images.InvalidateWriters();
            }
            images.InvalidateWriters();
            InvalidateStepReferences();
        }

        // An image outside this export gets a create step when the export takes away the step that made it before a step
        // that remains names it (a set step about it, a nested or plain reference by id or key, an unselected entry
        // included): read it for that step. An image the plan as written already names before it is made stays as it is.
        // The same read lets the merge give the image's last remaining writer the host's value when this export takes
        // away the writer that was last for one of its fields. An image an exported entry refers to is read already, whoever
        // writes it; any other stays untouched while the export leaves its writers alone.
        async Task ReadImagesTheStepsNeedAsync()
        {
            var order = Projected();
            var remainingNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var step in order)
            {
                remainingNames.UnionWith(await ReferencesInStepAsync(step).ConfigureAwait(false));
            }
            var madeNow = await MadeAsync(sequence, export.Order).ConfigureAwait(false);
            var lost = await LostWriterCandidatesAsync().ConfigureAwait(false);
            var needed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var asset in images.Values.Keys)
            {
                if (converted.Contains(asset) || images.Reads.ContainsKey(asset))
                {
                    continue;
                }
                if (lost.Contains(asset) && (madeNow.Contains(asset) || remainingNames.Contains(asset)))
                {
                    needed.Add(asset);
                    continue;
                }
                if (originals.ContainsKey(asset) || !remainingNames.Contains(asset))
                {
                    continue;
                }
                if (!madeNow.Contains(asset) || (await NamedBeforeMadeAsync(order, asset).ConfigureAwait(false)
                    && !await NamedBeforeMadeAsync(steps, asset).ConfigureAwait(false)))
                {
                    needed.Add(asset);
                }
            }
            if (needed.Count > 0)
            {
                await images.LoadReadsAsync(needed, export).ConfigureAwait(false);
                InvalidateStepReferences();
            }
        }
        await ReadImagesTheStepsNeedAsync().ConfigureAwait(false);

        HashSet<string> made;
        while (true)
        {
            made = await MadeAsync(sequence, export.Order).ConfigureAwait(false);
            // An image the plan makes only with $asset that nothing makes or names any more, which the host has and the
            // export read, is exported as its own entry, so the first export adds its step.
            var freed = images.Values.Keys.Where(asset => !converted.Contains(asset) && !made.Contains(asset) && !originals.ContainsKey(asset)
                && images.Reads.ContainsKey(asset)).ToList();
            if (freed.Count == 0)
            {
                break;
            }
            foreach (var asset in freed)
            {
                await ConvertAssetAsync(asset, rewriteReferences: false).ConfigureAwait(false);
            }
        }
        made = await MadeAsync(sequence, export.Order).ConfigureAwait(false);
        var named = await NamedAsync(sequence).ConfigureAwait(false);
        // A step about such an asset goes when nothing makes or names it. One that stands before the first step that
        // makes the image moves right after that step; steps already after it keep their place, and moved steps keep
        // their order among themselves (they are handled from last to first).
        var aboutStepsFinal = sequence.OfType<JsonObject>().Where(About).ToList();
        for (var aboutIndex = aboutStepsFinal.Count - 1; aboutIndex >= 0; aboutIndex--)
        {
            var step = aboutStepsFinal[aboutIndex];
            var asset = Target(step["set"])!;
            if (!named.Contains(asset))
            {
                sequence.Remove(step);
                connection.Output.Warnings.Add($"No step of the plan makes or names the asset {asset} any more, so its set step is gone.");
                continue;
            }
            if (originals.ContainsKey(asset))
            {
                // An image with a create step of its own exists before the plan's first step; its set steps stay.
                continue;
            }
            var at = sequence.IndexOf(step);
            var firstMaker = -1;
            for (var i = 0; i < sequence.Count; i++)
            {
                if (await MakesAsync(sequence[i], asset).ConfigureAwait(false))
                {
                    firstMaker = i;
                    break;
                }
            }
            if (firstMaker >= 0 && at < firstMaker)
            {
                sequence.RemoveAt(at);
                sequence.Insert(firstMaker, step);
            }
        }

        // An asset the plan makes with $asset and the host has: the steps that gave its visibility get what it is now, and
        // where none did, a set step of its own says it. The visibility is written into the last such step in final order.
        var assetSteps = new List<JsonObject>();
        foreach (var (asset, own) in images.Visibility)
        {
            if (converted.Contains(asset))
            {
                continue;
            }
            var said = Projected().Where(s => s["visibility"] is not null && string.Equals(EntryOf(s), asset, StringComparison.OrdinalIgnoreCase)).ToList();
            if (said.Count == 0 && !PlanExport.IsPublic(own))
            {
                var add = new JsonObject { ["set"] = asset, ["visibility"] = own.DeepClone() };
                sequence.Add(add);
                assetSteps.Add(add);
            }
        }

        // The final order of all steps is the one writers are listed in. A converted image's own steps are merged now,
        // then every image value, its fields, blob and visibility, once on that order: the last writer gets the site's
        // value and the others stay.
        images.InvalidateWriters();
        var projectedFinal = Projected();
        foreach (var asset in converted)
        {
            if (units.TryGetValue(asset, out var unit))
            {
                await MergeUnitAsync(unit, projectedFinal).ConfigureAwait(false);
                unit.Synthetics.RemoveAll(synthetic =>
                {
                    if (synthetic.Fields.Count > 0)
                    {
                        return false;
                    }
                    sequence.Remove(synthetic.Step);
                    return true;
                });
            }
        }
        foreach (var asset in images.Values.Keys.ToList())
        {
            if (converted.Contains(asset) || !images.Reads.ContainsKey(asset))
            {
                continue;
            }
            await images.MergeAsync(asset, projectedFinal, publishedAt).ConfigureAwait(false);
        }

        // Each step with the original step it stands for: an entry's create step and its set steps by locale.
        var index = new Dictionary<JsonObject, int>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < steps.Count; i++)
        {
            index[steps[i]] = i;
        }
        int? IndexOf(JsonObject? step) => step is not null && index.TryGetValue(step, out var i) ? i : null;
        // A step that says the plan's step said, field for field, is the plan's step.
        (JsonObject, int?) Settle(JsonObject step, int? original) =>
            original is { } m && JsonNode.DeepEquals(step, steps[m]) ? (steps[m], m) : (step, original);
        var final = new List<(JsonObject Step, int? Original)>();
        foreach (var item in sequence)
        {
            if (item is string id)
            {
                final.Add(Settle(creates[id], IndexOf(originals.GetValueOrDefault(id))));
            }
            else
            {
                var originalItem = (JsonObject)item;
                var written = replaced.GetValueOrDefault(originalItem) ?? originalItem;
                var originalStep = originalOf.GetValueOrDefault(originalItem) ?? (index.ContainsKey(originalItem) ? originalItem : null);
                final.Add(Settle(written, IndexOf(originalStep)));
            }
        }

        var plan = new JsonObject();
        foreach (var (key, value) in original)
        {
            plan[key] = value?.DeepClone();
        }
        // A plan may leave its steps out, or give none.
        plan["steps"] = new JsonArray([.. final.Select(s => (JsonNode)s.Item1.DeepClone())]);
        var (header, dropped) = Header(text);
        string? merged = null;
        if (original["steps"] is JsonArray all && all.Count == steps.Count && PlanText.Split(text, all, display) is { } planText)
        {
            merged = planText.Write(final, out dropped);
        }
        var lost = Lost(steps, final.Select(s => s.Item1), EntryOf);
        var translationReads = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, entry) in export.Entries)
        {
            if (entry.Read is not null)
            {
                translationReads[id] = entry.Read;
            }
        }
        foreach (var (id, read) in images.Reads)
        {
            translationReads.TryAdd(id, read);
        }
        await PlanExport.CheckTranslationsAsync(connection, export.Schema, [.. final.Select(s => s.Step)], translationReads, IdOfKey,
            node => node is JsonObject o ? images.IdsOfAsync(o) : Task.FromResult<IReadOnlyList<string>>([]), mapper).ConfigureAwait(false);
        // The caller writes the plan first and these text files after it.
        return new Result(plan, header, added, removed, mapper.Texts, mapper.TextWrites, dropped, merged, lost);
    }

    private sealed class Unit
    {
        public required string Id { get; init; }
        public required PlanExport.Exported Entry { get; init; }
        public required string? Key { get; init; }
        public required JsonObject? Before { get; init; }
        public required JsonObject HostCreateStep { get; init; }
        public required JsonObject CreateStep { get; init; }
        public required JsonObject CreateFields { get; init; }
        public required bool CreateHadFields { get; init; }
        public required PlanWriters Types { get; init; }
        public required string CreateLocale { get; init; }
        public required string HostCreateLocale { get; init; }
        public required JsonObject HostCreateFields { get; init; }
        public required List<PlanWriters.FieldValue> HostValues { get; init; }
        public required bool HasVariants { get; init; }
        public required bool LocaleChanged { get; init; }
        public required bool PlannedVisibility { get; init; }
        public required PlanWriters.Writer CreateWriter { get; init; }
        public required List<SetShell> OriginalSets { get; init; }
        public required List<SyntheticShell> Synthetics { get; init; }
    }

    private sealed record SetShell(JsonObject Original, JsonObject Step, JsonObject Fields, PlanWriters.Writer Writer, bool HadFields);

    private sealed record SyntheticShell(JsonObject Step, JsonObject Fields, PlanWriters.Writer Writer);

    /// <summary>
    /// The visibility a step written again gives: what the entry has now (<paramref name="own"/>; null when public), in the
    /// plan's own words where they say the same; <c>[public]</c> where the plan gave one and the entry has none; else none.
    /// </summary>
    internal static JsonNode? Visibility(JsonNode? own, bool known, JsonObject? before, bool planned)
    {
        var said = before?["visibility"];
        if (!known)
        {
            return said?.DeepClone();
        }
        var now = own as JsonArray ?? (planned ? new JsonArray("public") : null);
        return now is null ? null : said is JsonArray plan && Names(plan).SetEquals(Names(now)) ? plan.DeepClone() : now.DeepClone();

        static HashSet<string> Names(JsonArray list) => list.Select(n => n?.ToString() ?? "").ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// Where the plan had names this CLI doesn't know (a newer host's) that the steps written again no longer have, as JSON
    /// Pointers into the plan as it was: a step's own, those beside a target's and a reference's <c>$key</c>.
    /// </summary>
    private static List<string> Lost(List<JsonObject> before, IEnumerable<JsonObject> after, Func<JsonObject, string?> entryOf)
    {
        static IEnumerable<(string Name, string At)> Unknown(JsonObject step)
        {
            foreach (var (name, value) in step)
            {
                if (!StepProperties.Contains(name))
                {
                    yield return ($"{name}={value?.ToJsonString()}", $"/{InPointer(name)}");
                }
                else if (Targets.Contains(name) && value is JsonObject target)
                {
                    foreach (var (extra, held) in target.Where(p => !TargetNames.Contains(p.Key)))
                    {
                        yield return ($"{name}/{extra}={held?.ToJsonString()}", $"/{name}/{InPointer(extra)}");
                    }
                }
            }
            var pending = new Stack<(JsonNode? Node, string At)>([(step["fields"], "/fields")]);
            while (pending.TryPop(out var current))
            {
                if (current.Node is JsonArray list)
                {
                    for (var i = list.Count - 1; i >= 0; i--)
                    {
                        pending.Push((list[i], $"{current.At}/{i}"));
                    }
                }
                else if (current.Node is JsonObject obj)
                {
                    foreach (var (name, value) in obj)
                    {
                        if (obj.ContainsKey("$key") && name != "$key")
                        {
                            yield return ($"{obj["$key"]}/{name}={value?.ToJsonString()}", $"{current.At}/{InPointer(name)}");
                        }
                        pending.Push((value, $"{current.At}/{InPointer(name)}"));
                    }
                }
            }
        }
        static string InPointer(string name) => name.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);
        var kept = after.SelectMany(s => Unknown(s).Select(u => (entryOf(s), u.Name))).GroupBy(k => k).ToDictionary(g => g.Key, g => g.Count());
        var lost = new List<string>();
        for (var i = 0; i < before.Count; i++)
        {
            foreach (var (name, at) in Unknown(before[i]))
            {
                var key = (entryOf(before[i]), name);
                if (kept.GetValueOrDefault(key) > 0)
                {
                    kept[key]--;
                }
                else
                {
                    lost.Add($"/steps/{i}{at}");
                }
            }
        }
        return lost;
    }

    /// <summary>An id as the export writes one: a plan may give a target's without hyphens or in braces.</summary>
    private static string IdText(string id) => Guid.TryParse(id, out var guid) ? guid.ToString() : id.ToLowerInvariant();

    /// <summary>The properties of a plan's step this CLI doesn't know (a newer host's), carried to the step written again, each after the one it followed.</summary>
    private static JsonObject KeepUnknown(JsonObject written, JsonObject? before)
    {
        if (before is null || before.All(p => StepProperties.Contains(p.Key)))
        {
            return written;
        }
        var properties = written.ToList();
        var after = 0;
        foreach (var (name, value) in before)
        {
            var at = properties.FindIndex(p => p.Key == name);
            if (at >= 0)
            {
                after = at + 1;
            }
            else if (!StepProperties.Contains(name))
            {
                properties.Insert(after++, KeyValuePair.Create(name, value));
            }
        }
        return new JsonObject(properties.Select(p => KeyValuePair.Create(p.Key, p.Value?.DeepClone())));
    }

    /// <summary>The file's leading comment lines (kept), and whether it has comments after them (which aren't).</summary>
    private static (string Header, bool Dropped) Header(string text)
    {
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var header = new StringBuilder();
        var i = 0;
        for (; i < lines.Length && (lines[i].TrimStart().StartsWith('#') || lines[i].Trim().Length == 0); i++)
        {
            if (lines[i].TrimStart().StartsWith('#'))
            {
                header.Append(lines[i]).Append('\n');
            }
        }
        return (header.ToString(), lines.Skip(i).Any(l => l.TrimStart().StartsWith('#')));
    }

    /// <summary>A route path as the domain core normalises it: a leading slash, no trailing slash except the root, no query or fragment, no empty, dot or dotdot segment.</summary>
    private static string? NormalizePath(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return null;
        }
        var end = path.IndexOfAny(['?', '#']);
        var trimmed = end >= 0 ? path[..end] : path;
        if (!trimmed.StartsWith('/'))
        {
            trimmed = "/" + trimmed;
        }
        if (trimmed.Length > 1)
        {
            trimmed = trimmed.TrimEnd('/');
        }
        if (trimmed.Length is 0 or > 2048 || trimmed.Contains('\0'))
        {
            return null;
        }
        return trimmed == "/" || !trimmed.Split('/').Skip(1).Any(segment => segment.Length == 0 || segment is "." or "..") ? trimmed : null;
    }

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

    /// <summary>A local file's SHA-256, and the one the host stored it as when it changed the bytes (a location stripped).</summary>
    internal static async Task<List<string>> ShasAsync(Connection connection, string path, CancellationToken ct)
    {
        string sha;
        await using (var file = File.OpenRead(path))
        {
            sha = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct).ConfigureAwait(false));
        }
        var shas = new List<string> { sha };
        try
        {
            await connection.SignInAsync(ct).ConfigureAwait(false);
            var found = await connection.Client.SendAsync(HttpMethod.Get, HostClient.AuthoringBase + "uploads/" + sha, null, null, ct).ConfigureAwait(false);
            if ((string?)found.Json?["sha256"] is { } stored && stored != sha)
            {
                shas.Add(stored);
            }
        }
        catch (CliProblemException e) when (e.Problem.Code == "not_found")
        {
            // The host hasn't seen the file.
        }
        return shas;
    }

    private static bool IsDefault(ManifestField? field, JsonNode? value)
    {
        if (field is null)
        {
            return false;
        }
        var fallback = field.Default is { } d && d.ValueKind != JsonValueKind.Null ? JsonNode.Parse(d.GetRawText()) : null;
        return JsonNode.DeepEquals(value, fallback);
    }

    /// <summary>A new entry's key: its type and its slug or title (<c>article-spring-launch</c>), unique in the plan.</summary>
    private static string NewKey(PlanExport.Exported entry, string id, HashSet<string> taken)
    {
        var fields = entry.Steps[0]["fields"] as JsonObject;
        var basis = Text(fields?["slug"]) ?? (entry.Type.TitleField is { } title ? Text(fields?[title]) : null);
        var slug = new StringBuilder();
        foreach (var ch in (basis ?? "").ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch))
            {
                slug.Append(ch);
            }
            else if (slug.Length > 0 && slug[^1] != '-')
            {
                slug.Append('-');
            }
        }
        var name = slug.ToString().Trim('-');
        name = name.Length == 0 ? id[..8] : name.Length > 40 ? name[..40].TrimEnd('-') : name;
        var key = $"{entry.Type.Key}-{name}";
        for (var n = 2; taken.Contains(key); n++)
        {
            key = $"{entry.Type.Key}-{name}-{n}";
        }
        return key;
    }

    private static string? Text(JsonNode? node) => PlanWriters.Text(node);
}

/// <summary>
/// A plan's keys for rich text's links: <see cref="IdOf"/> reads a key link (<c>aronia:$routes</c>) as the host's plan apply
/// does, and <see cref="KeyOf"/> names an entry the plan has a key for, so export writes its links as key links.
/// </summary>
internal sealed record PlanLinks(Func<string, Guid> IdOf, Func<string, string?> KeyOf);

/// <summary>UUIDv5 ids from a namespace and a name, as the host's <c>Aronia.Plans.DeterministicId</c> derives a plan's ids.</summary>
internal static class DeterministicIds
{
    public static Guid Create(Guid ns, string name)
    {
        Span<byte> nsBytes = stackalloc byte[16];
        ns.TryWriteBytes(nsBytes, bigEndian: true, out _);
        var nameBytes = Encoding.UTF8.GetBytes(name);
        var buffer = new byte[16 + nameBytes.Length];
        nsBytes.CopyTo(buffer);
        nameBytes.CopyTo(buffer, 16);
#pragma warning disable CA5350 // SHA-1 is what version 5 UUIDs are defined with; it isn't used for security here.
        var hash = SHA1.HashData(buffer);
#pragma warning restore CA5350
        hash[6] = (byte)((hash[6] & 0x0F) | 0x50);
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
        return new Guid(hash.AsSpan(0, 16), bigEndian: true);
    }
}
