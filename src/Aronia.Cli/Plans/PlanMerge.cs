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
        /// <summary>Writes the collected text files. Call it after the plan file was written.</summary>
        public void WriteTextFiles()
        {
            foreach (var (path, text) in TextWrites)
            {
                File.WriteAllText(path, text, new UTF8Encoding(false));
            }
        }
    }

    public static async Task<Result> MergeAsync(Connection connection, CliContext context, string planPath, IReadOnlyList<string> refs, IReadOnlyList<string> types,
        string? site, bool withRefs, bool publishedAt, CancellationToken ct)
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
        string IdOfKey(string key) => explicitIds.TryGetValue(key, out var id) ? id : DeterministicIds.Create(ns, key).ToString();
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
        var idOf = new Dictionary<string, string>(StringComparer.Ordinal);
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

        var images = new PlanImages(connection, folder, display, ns, originals, Target, ct);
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

        var export = await PlanExport.CollectAsync(connection, refs, types, site, withRefs, folder, images.Values.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase), publishedAt, ct)
            .ConfigureAwait(false);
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
        await images.LoadReadsAsync(held).ConfigureAwait(false);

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
        var setsById = new Dictionary<string, List<JsonObject>>(StringComparer.OrdinalIgnoreCase);
        var syntheticSetsById = new Dictionary<string, List<JsonObject>>(StringComparer.OrdinalIgnoreCase);
        var setForOriginal = new Dictionary<JsonObject, JsonObject>(ReferenceEqualityComparer.Instance);
        var setOwners = new Dictionary<JsonObject, string>(ReferenceEqualityComparer.Instance);
        var originalOf = new Dictionary<JsonObject, JsonObject>(ReferenceEqualityComparer.Instance);
        var mapper = new PlanValueMapper(
            export.Schema, folder, display, links, images.Values, images.IdsByNode, export.ReferenceNodes, images.FileShas, IdOfKey, keyOf, connection, sharedTextFiles);
        images.Attach(export, mapper);

        void FillFields(string id, PlanExport.Exported entry, string locale, JsonObject hostFields, List<FieldWriter> writers, FieldWriter fallback)
        {
            static string CanonicalField(ManifestType type, string key)
            {
                var field = type.Fields.FirstOrDefault(f => f.Key == key) ?? type.Fields.FirstOrDefault(f => f.RenamedFrom?.Contains(key) == true);
                return field?.Key ?? key;
            }
            var beforeKeys = new Dictionary<FieldWriter, List<(string RawKey, string Canonical, JsonNode? Value)>>(ReferenceEqualityComparer.Instance);
            foreach (var writer in writers.Where(w => w.Before is not null))
            {
                var collapsed = new List<(string RawKey, string Canonical, JsonNode? Value)>();
                var at = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var (rawKey, value) in writer.Before!)
                {
                    var canonical = CanonicalField(entry.Type, rawKey);
                    if (at.TryGetValue(canonical, out var existing))
                    {
                        collapsed[existing] = (rawKey, canonical, value);
                    }
                    else
                    {
                        at[canonical] = collapsed.Count;
                        collapsed.Add((rawKey, canonical, value));
                    }
                }
                beforeKeys[writer] = collapsed;
            }
            var lastSetter = new Dictionary<string, (FieldWriter Writer, string RawKey, JsonNode? Value)>(StringComparer.Ordinal);
            foreach (var writer in writers.Where(w => w.Before is not null))
            {
                foreach (var (rawKey, canonical, value) in beforeKeys[writer])
                {
                    lastSetter[canonical] = (writer, rawKey, value);
                }
            }
            var assigned = new Dictionary<FieldWriter, Dictionary<string, JsonNode?>>(ReferenceEqualityComparer.Instance);
            void Assign(FieldWriter writer, string key, JsonNode? value)
            {
                if (!assigned.TryGetValue(writer, out var fields))
                {
                    assigned[writer] = fields = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
                }
                fields[key] = value;
            }
            var hostKeys = hostFields.Select(p => p.Key).ToList();
            foreach (var (key, hostValue) in hostFields)
            {
                var field = entry.Type.Fields.FirstOrDefault(f => f.Key == key);
                if (lastSetter.TryGetValue(key, out var setter))
                {
                    if (mapper.Same(hostValue, setter.Value, true, field))
                    {
                        continue;
                    }
                    Assign(setter.Writer, setter.RawKey, mapper.MapField(hostValue, setter.Value, true, field, $"{id}.{setter.Writer.Name}.{setter.RawKey}"));
                }
                else if (!IsDefault(field, hostValue))
                {
                    Assign(fallback, key, mapper.MapField(hostValue, null, false, field, $"{id}.{fallback.Name}.{key}"));
                }
            }
            foreach (var writer in writers)
            {
                var output = new JsonObject();
                var usedCanonical = new HashSet<string>(StringComparer.Ordinal);
                if (writer.Before is not null)
                {
                    foreach (var (rawKey, canonical, value) in beforeKeys[writer])
                    {
                        JsonNode? now = null;
                        var changed = assigned.TryGetValue(writer, out var values) && values.TryGetValue(rawKey, out now);
                        output[rawKey] = changed ? now?.DeepClone() : value?.DeepClone();
                        usedCanonical.Add(canonical);
                    }
                }
                if (assigned.TryGetValue(writer, out var extra))
                {
                    foreach (var key in hostKeys)
                    {
                        if (!usedCanonical.Contains(key) && extra.TryGetValue(key, out var value))
                        {
                            output[key] = value?.DeepClone();
                        }
                    }
                }
                writer.Step["fields"] = output;
            }
        }

        async Task<(JsonObject Create, List<JsonObject> Sets)> BuildUnitAsync(string id, PlanExport.Exported entry)
        {
            var create = entry.Steps[0];
            var key = keyOf.GetValueOrDefault(id);
            var before = originals.GetValueOrDefault(id);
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
            if (create["locale"] is { } locale && (before is null || before.ContainsKey("locale")))
            {
                step["locale"] = locale.DeepClone();
            }
            if (before?["mode"] is { } mode)
            {
                step["mode"] = mode.DeepClone();
            }
            if (Visibility(create["visibility"], entry.KnowsVisibility, before, planned.Contains(id)) is { } visibility)
            {
                step["visibility"] = visibility;
            }
            // The time it was first published: as exported (--published-at), else as the plan gave it.
            if ((create["publishedAt"] ?? before?["publishedAt"]) is { } firstPublished)
            {
                step["publishedAt"] = firstPublished.DeepClone();
            }
            step["fields"] = new JsonObject();
            var createLocale = (string?)before?["locale"] ?? (string?)create["locale"] ?? "";
            var originalWrites = originals.ContainsKey(id) && originalSetsByEntry.TryGetValue(id, out var originalForEntry) ? originalForEntry : [];
            var sets = new List<JsonObject>();
            var synthetic = new List<JsonObject>();
            void RegisterSet(JsonObject finalSet, JsonObject? original, string setLocale)
            {
                setOwners[finalSet] = id;
                if (original is not null)
                {
                    originalOf[finalSet] = original;
                    setForOriginal[original] = finalSet;
                }
                sets.Add(finalSet);
            }
            JsonObject NewSet(JsonObject? original, string setLocale)
            {
                var setStep = new JsonObject
                {
                    ["set"] = original?["set"]?.DeepClone() ?? (key is null ? JsonValue.Create(id) : new JsonObject { ["$key"] = key }),
                };
                if (original is null || original.ContainsKey("locale"))
                {
                    setStep["locale"] = setLocale;
                }
                setStep["fields"] = new JsonObject();
                return setStep;
            }
            string LocaleOf(JsonObject originalSet) => (string?)originalSet["locale"] ?? createLocale;

            var createWriter = new FieldWriter(step, originals.ContainsKey(id) ? before?["fields"] as JsonObject ?? new JsonObject() : null, "create");
            var createWriters = new List<FieldWriter> { createWriter };
            var createSetWriters = new List<(JsonObject Original, JsonObject Step, FieldWriter Writer)>();
            foreach (var originalSet in originalWrites.Where(s => string.Equals(LocaleOf(s), createLocale, StringComparison.OrdinalIgnoreCase)))
            {
                var setStep = NewSet(originalSet, createLocale);
                var writer = new FieldWriter(setStep, originalSet["fields"] as JsonObject ?? new JsonObject(), "set:" + createLocale);
                createSetWriters.Add((originalSet, setStep, writer));
                createWriters.Add(writer);
            }
            FillFields(id, entry, createLocale, (JsonObject)create["fields"]!, createWriters, createWriter);
            var createStep = KeepUnknown(step, before);
            creates[id] = createStep;
            foreach (var (originalSet, setStep, _) in createSetWriters)
            {
                RegisterSet(KeepUnknown(setStep, originalSet), originalSet, createLocale);
            }
            foreach (var set in entry.Steps.Skip(1))
            {
                var setLocale = (string)set["locale"]!;
                var hostFields = (JsonObject)set["fields"]!;
                var localeOriginals = originalWrites.Where(s => string.Equals(LocaleOf(s), setLocale, StringComparison.OrdinalIgnoreCase)).ToList();
                if (localeOriginals.Count > 0)
                {
                    var writers = new List<(JsonObject Original, JsonObject Step, FieldWriter Writer)>();
                    foreach (var originalSet in localeOriginals)
                    {
                        var setStep = NewSet(originalSet, setLocale);
                        writers.Add((originalSet, setStep, new FieldWriter(setStep, originalSet["fields"] as JsonObject ?? new JsonObject(), "set:" + setLocale)));
                    }
                    FillFields(id, entry, setLocale, hostFields, [.. writers.Select(w => w.Writer)], writers[^1].Writer);
                    foreach (var (originalSet, setStep, _) in writers)
                    {
                        RegisterSet(KeepUnknown(setStep, originalSet), originalSet, setLocale);
                    }
                }
                else
                {
                    var setStep = NewSet(null, setLocale);
                    var writer = new FieldWriter(setStep, null, "set:" + setLocale);
                    FillFields(id, entry, setLocale, hostFields, [writer], writer);
                    var finalSet = KeepUnknown(setStep, null);
                    setOwners[finalSet] = id;
                    synthetic.Add(finalSet);
                    sets.Add(finalSet);
                }
            }
            syntheticSetsById[id] = synthetic;
            setsById[id] = sets;
            return (createStep, sets);
        }
        foreach (var id in export.Order)
        {
            await BuildUnitAsync(id, export.Entries[id]).ConfigureAwait(false);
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

        // The assets the plan makes from its files ($asset): the steps that say their visibility say what it is now, a create
        // step the plan has for one too. Where none does, a set step of its own says it.
        var replaced = new Dictionary<JsonObject, JsonObject>(ReferenceEqualityComparer.Instance);
        var assetSteps = new List<JsonObject>();
        foreach (var (asset, own) in images.Visibility)
        {
            var said = steps.Where(s => s["visibility"] is not null && string.Equals(EntryOf(s), asset, StringComparison.OrdinalIgnoreCase)).ToList();
            foreach (var step in said)
            {
                var copy = (JsonObject)step.DeepClone();
                copy["visibility"] = Visibility(PlanExport.IsPublic(own) ? null : own, true, step, planned: true);
                replaced[step] = copy;
            }
            if (said.Count == 0 && !PlanExport.IsPublic(own))
            {
                assetSteps.Add(new JsonObject { ["set"] = asset, ["visibility"] = own.DeepClone() });
            }
        }

        // The steps: each in its place, a set step included; an exported entry's create step standing for its new create
        // and new set steps, a plan entry the environment no longer has removed (when everything is exported), new
        // entries at the end.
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
        var emitted = new HashSet<JsonObject>(ReferenceEqualityComparer.Instance);
        var heldSets = new Dictionary<string, List<JsonObject>>(StringComparer.OrdinalIgnoreCase);
        void Emit(JsonObject step)
        {
            if (emitted.Add(step))
            {
                sequence.Add(step);
            }
        }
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
                    if (heldSets.TryGetValue(entry, out var heldForCreate))
                    {
                        foreach (var heldSet in heldForCreate)
                        {
                            Emit(heldSet);
                        }
                    }
                    foreach (var synthetic in syntheticSetsById.GetValueOrDefault(entry) ?? [])
                    {
                        Emit(synthetic);
                    }
                }
                continue;
            }
            if (step["set"] is not null && entry is not null && exported.Contains(entry) && originals.ContainsKey(entry))
            {
                if (setForOriginal.TryGetValue(step, out var built))
                {
                    if (placed.Contains(entry))
                    {
                        Emit(built);
                    }
                    else
                    {
                        if (!heldSets.TryGetValue(entry, out var heldForEntry))
                        {
                            heldSets[entry] = heldForEntry = [];
                        }
                        if (!heldForEntry.Contains(built))
                        {
                            heldForEntry.Add(built);
                        }
                    }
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
            foreach (var setStep in setsById[id])
            {
                Emit(setStep);
            }
        }

        // Steps written again are copies, so a changed field inside one never changes the plan as it was read (the text is
        // compared with that).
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
        JsonObject StepOf(JsonObject step) => replaced.GetValueOrDefault(step) ?? step;
        List<JsonObject> Projected() => sequence.SelectMany(item => item is string id ? (IEnumerable<JsonObject>)[creates[id]] : [StepOf((JsonObject)item)]).ToList();
        // A set step never comes before its entry's create step.
        void NormalizeSets()
        {
            foreach (var owner in sequence.OfType<JsonObject>().Where(setOwners.ContainsKey).Select(s => setOwners[s]).Distinct(StringComparer.OrdinalIgnoreCase).ToList())
            {
                var createAt = sequence.FindIndex(item => item is string id && string.Equals(id, owner, StringComparison.OrdinalIgnoreCase));
                if (createAt < 0) continue;
                var moved = new List<(int At, JsonObject Step)>();
                for (var i = 0; i < createAt; i++)
                    if (sequence[i] is JsonObject step && setOwners.TryGetValue(step, out var stepOwner) && string.Equals(stepOwner, owner, StringComparison.OrdinalIgnoreCase))
                        moved.Add((i, step));
                if (moved.Count == 0) continue;
                foreach (var (at, _) in moved.OrderByDescending(m => m.At)) sequence.RemoveAt(at);
                createAt = sequence.FindIndex(item => item is string id && string.Equals(id, owner, StringComparison.OrdinalIgnoreCase));
                sequence.InsertRange(createAt + 1, moved.Select(m => (object)m.Step));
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
        NormalizeSets();

        // The images the plan makes with $asset: an edit to one is written into its values, or it gets a step of its own.
        var converted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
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
            }
            for (var i = sequence.Count - 1; i >= 0; i--)
            {
                if (sequence[i] is JsonObject old && old["set"] is not null && string.Equals(EntryOf(old), asset, StringComparison.OrdinalIgnoreCase))
                {
                    sequence.RemoveAt(i);
                }
            }
            var unit = await BuildUnitAsync(asset, entry).ConfigureAwait(false);
            images.KeepUnreadFields(own, unit.Create, unit.Sets, (string?)entry.Steps[0]["locale"] ?? "");
            placed.Add(asset);
            sequence.Add(asset);
            foreach (var setStep in unit.Sets)
            {
                Emit(setStep);
            }
            if (rewriteReferences)
            {
                await images.RewriteAssetUsesAsync(Projected(), asset, key).ConfigureAwait(false);
            }
            images.InvalidateWriters();
        }
        foreach (var asset in images.Values.Keys.ToList())
        {
            if (images.Reads.ContainsKey(asset) && await images.SyncFieldsAsync(asset, Projected()).ConfigureAwait(false))
            {
                await ConvertAssetAsync(asset, rewriteReferences: true).ConfigureAwait(false);
            }
        }

        // Which of those assets a step of the plan makes, or names as it names any other entry. A step about one counts for what
        // its fields hold once something makes the asset it is about.
        bool About(JsonObject step) => step["set"] is not null && Target(step["set"]) is { } target && images.Values.ContainsKey(target);
        var made = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Count(JsonObject step)
        {
            if (step["create"] is not null && EntryOf(step) is { } entry)
            {
                made.Add(entry);
            }
            // A step that takes an entry away names it, but not for a use of it.
            foreach (var value in step.Where(p => p.Key is not ("set" or "delete" or "unpublish")).SelectMany(p => Walk(p.Value)))
            {
                if (value is JsonValue scalar && scalar.GetValueKind() == JsonValueKind.String)
                {
                    made.Add(IdText(scalar.GetValue<string>()));
                }
                else if (value is JsonObject o && (o["$asset"] is JsonObject fileBlob ? fileBlob["sha256"] : o["$asset"]) is JsonValue file && file.GetValueKind() == JsonValueKind.String)
                {
                    // A file of the plan's, or the hash of one the host has, in either case.
                    var from = file.GetValue<string>();
                    made.UnionWith(images.MadeBy.TryGetValue(from, out var ids) ? ids : [DeterministicIds.Create(ns, "asset:" + from.ToLowerInvariant()).ToString()]);
                }
            }
        }
        while (true)
        {
            made.Clear();
            var merging = Projected();
            merging.Where(s => !About(s)).ToList().ForEach(Count);
            var waiting = merging.Where(About).ToList();
            while (waiting.Where(s => made.Contains(Target(s["set"])!)).ToList() is { Count: > 0 } ready)
            {
                ready.ForEach(Count);
                waiting = [.. waiting.Except(ready)];
            }
            // An image the plan makes only with $asset that nothing uses or names any more is exported as its own entry, so
            // the first export adds its step.
            var freed = images.Values.Keys.Where(asset => !converted.Contains(asset) && !made.Contains(asset) && !originals.ContainsKey(asset)
                && export.Skipped.Contains(asset) && images.Reads.ContainsKey(asset)).ToList();
            if (freed.Count == 0)
            {
                break;
            }
            foreach (var asset in freed)
            {
                await ConvertAssetAsync(asset, rewriteReferences: false).ConfigureAwait(false);
            }
        }
        // A step about such an asset goes when nothing makes it, and one that only says its visibility comes after every step that does.
        foreach (var step in sequence.OfType<JsonObject>().Where(About).ToList())
        {
            var asset = Target(step["set"])!;
            if (!made.Contains(asset))
            {
                sequence.Remove(step);
                connection.Output.Warnings.Add($"No step of the plan makes or names the asset {asset} any more, so its set step is gone.");
            }
            else if (step.All(p => p.Key is "set" or "visibility"))
            {
                sequence.Remove(step);
                sequence.Add(step);
            }
        }
        sequence.AddRange(assetSteps.Where(s => !converted.Contains((string)s["set"]!) && made.Contains((string)s["set"]!)));
        NormalizeSets();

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
        // The caller writes the plan first and these text files after it.
        return new Result(plan, header, added, removed, mapper.Texts, mapper.TextWrites, dropped, merged, lost);
    }

    /// <summary>
    /// The visibility a step written again gives: what the entry has now (<paramref name="own"/>; null when public), in the
    /// plan's own words where they say the same; <c>[public]</c> where the plan gave one and the entry has none; else none.
    /// </summary>
    private static JsonNode? Visibility(JsonNode? own, bool known, JsonObject? before, bool planned)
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

    private static string? Text(JsonNode? node) => node is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    /// <summary>One step's fields being written again, against the fields it wrote before.</summary>
    private sealed class FieldWriter(JsonObject step, JsonObject? before, string name)
    {
        public JsonObject Step { get; } = step;

        public JsonObject? Before { get; } = before;

        public string Name { get; } = name;
    }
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
