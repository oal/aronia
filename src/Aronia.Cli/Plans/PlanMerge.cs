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
        var originalSets = new Dictionary<(string, string), JsonObject>();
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
            else if (step["set"] is not null && entry is not null && (string?)step["locale"] is { } locale)
            {
                originalSets.TryAdd((entry, locale), step);
            }
        }

        // The entries the plan's steps give a visibility: they are given one, public included.
        var planned = steps.Where(s => s["visibility"] is not null).Select(EntryOf).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);

        // The asset entries the plan's $asset values make (UUIDv5(namespace, "asset:<sha256>")): each value as its step and
        // field wrote it, in plan order, and the first for a new reference to the asset. Each value's ids keep the
        // reference's own order (local hash first, the host's stored hash after it, when they differ).
        var assetValues = new Dictionary<string, List<JsonObject>>(StringComparer.OrdinalIgnoreCase);
        var assetIdsByNode = new Dictionary<JsonObject, List<string>>(ReferenceEqualityComparer.Instance);
        var madeBy = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var fileShas = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        async Task<List<string>> ReferenceShasAsync(string reference, CancellationToken ct)
        {
            if (!fileShas.TryGetValue(reference, out var shas))
            {
                fileShas[reference] = shas = await ShasAsync(connection, PlanFile.ResolveReference(reference, folder, display), ct).ConfigureAwait(false);
            }
            return shas;
        }
        void AddUse(string asset, JsonObject value)
        {
            if (!assetIdsByNode.TryGetValue(value, out var ids))
            {
                assetIdsByNode[value] = ids = [];
            }
            if (!ids.Contains(asset, StringComparer.OrdinalIgnoreCase))
            {
                ids.Add(asset);
                if (!assetValues.TryGetValue(asset, out var values))
                {
                    assetValues[asset] = values = [];
                }
                values.Add(value);
            }
        }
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
            foreach (var value in AssetNodesInOrder(fields))
            {
                switch (value["$asset"])
                {
                    case JsonValue scalar when scalar.GetValueKind() == JsonValueKind.String && scalar.GetValue<string>() is { } assetText:
                        if (assetText.Length > 1 && assetText[0] == '@')
                        {
                            if (!madeBy.TryGetValue(assetText, out var ids))
                            {
                                ids = madeBy[assetText] = [];
                                foreach (var sha in await ReferenceShasAsync(assetText, ct).ConfigureAwait(false))
                                {
                                    ids.Add(DeterministicIds.Create(ns, "asset:" + sha).ToString());
                                }
                            }
                            foreach (var asset in ids)
                            {
                                AddUse(asset, value);
                            }
                        }
                        else if (assetText.Length == 64 && assetText.All(char.IsAsciiHexDigit))
                        {
                            AddUse(DeterministicIds.Create(ns, "asset:" + assetText.ToLowerInvariant()).ToString(), value);
                        }
                        break;
                    case JsonObject blob when (string?)blob["sha256"] is { Length: 64 } hash && hash.All(char.IsAsciiHexDigit):
                        AddUse(DeterministicIds.Create(ns, "asset:" + hash.ToLowerInvariant()).ToString(), value);
                        break;
                }
            }
            // $blob values name files too, hashed once for Same and for matching a keyless item's blob field.
            foreach (var value in Walk(fields).OfType<JsonObject>())
            {
                if (value["$blob"] is JsonValue blobValue && blobValue.GetValueKind() == JsonValueKind.String
                    && blobValue.GetValue<string>() is { Length: > 1 } reference && reference[0] == '@')
                {
                    _ = await ReferenceShasAsync(reference, ct).ConfigureAwait(false);
                }
            }
        }

        var export = await PlanExport.CollectAsync(connection, refs, types, site, withRefs, folder, assetValues.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase), publishedAt, ct)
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
        var assetVisibility = new Dictionary<string, JsonArray>(StringComparer.OrdinalIgnoreCase);
        var assetReads = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
        var held = export.Order.SelectMany(id => export.Entries[id].References).Where(assetValues.ContainsKey).Concat(export.Skipped).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var asset in held.Order(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var read = (await Exec.RunAsync(connection, "entries.get", new JsonObject { ["entry"] = asset }, new ExecOptions(), ct).ConfigureAwait(false)).Data!.AsObject();
                assetReads[asset] = read;
                if (PlanExport.OwnVisibility(connection, read) is { } own)
                {
                    assetVisibility[asset] = own;
                }
            }
            catch (CliProblemException e) when (e.Problem.Code == "not_found")
            {
                // An entry can refer to an asset that was deleted. What the plan says about it stays: a file there makes it.
                connection.Output.Warnings.Add($"The host has no asset {asset} to read (it may be deleted), so what the plan says of its visibility stays as it was.");
            }
        }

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

        // The fields each step of an entry and locale wrote, in plan order: the last writer of a field is what the plan
        // says before this export. A create step and a later set step on the same locale both count.
        var lastFields = new Dictionary<(string Entry, string Locale), Dictionary<string, JsonNode?>>();
        string? CreateLocaleOf(string id) =>
            export.Entries.TryGetValue(id, out var exported0) ? (string?)exported0.Steps[0]["locale"] : (string?)originals.GetValueOrDefault(id)?["locale"];
        foreach (var step in steps)
        {
            if (EntryOf(step) is not { } entryId || (step["create"] is null && step["set"] is null) || step["fields"] is not JsonObject stepFields)
            {
                continue;
            }
            var localeName = (string?)step["locale"] ?? CreateLocaleOf(entryId) ?? "";
            var key = (entryId.ToLowerInvariant(), localeName.ToLowerInvariant());
            if (!lastFields.TryGetValue(key, out var writtenFields))
            {
                lastFields[key] = writtenFields = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
            }
            foreach (var (name, fieldValue) in stepFields)
            {
                writtenFields[name] = fieldValue;
            }
        }
        var noFields = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        Dictionary<string, JsonNode?> BeforeFields(string id, string? locale) =>
            lastFields.TryGetValue(((id ?? "").ToLowerInvariant(), (locale ?? "").ToLowerInvariant()), out var found) ? found : noFields;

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
        var setsByLocale = new Dictionary<(string Entry, string Locale), JsonObject>();
        var setOwners = new Dictionary<JsonObject, string>(ReferenceEqualityComparer.Instance);
        var originalOf = new Dictionary<JsonObject, JsonObject>(ReferenceEqualityComparer.Instance);
        var mapper = new PlanValueMapper(
            export.Schema, folder, display, links, assetValues, assetIdsByNode, export.ReferenceNodes, fileShas, IdOfKey, keyOf, connection, sharedTextFiles);
        JsonObject FieldsOf(string id, PlanExport.Exported entry, JsonObject fields, JsonObject? stepBefore, string name, string locale)
        {
            var beforeFields = BeforeFields(id, locale);
            var result = new JsonObject();
            var order = (stepBefore ?? []).Select(p => p.Key).Where(fields.ContainsKey)
                .Concat(fields.Select(p => p.Key).Where(k => stepBefore?.ContainsKey(k) != true)).ToList();
            foreach (var key in order)
            {
                var value = fields[key];
                var field = entry.Type.Fields.FirstOrDefault(f => f.Key == key);
                var beforeHas = beforeFields.TryGetValue(key, out var beforeValue);
                // A default is left out unless that locale's own steps set the field. A set step's fields are its locale's
                // localized fields only (PlanExport), so no non-localized field from the create step needs comparing.
                if (!beforeHas && IsDefault(field, value))
                {
                    continue;
                }
                result[key] = mapper.MapField(value, beforeHas ? beforeValue : null, beforeHas, field, $"{id}.{name}.{key}");
            }
            return result;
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
            var createFields = (JsonObject)create["fields"]!;
            var createLocale = (string?)before?["locale"] ?? (string?)create["locale"] ?? "";
            step["fields"] = FieldsOf(id, entry, createFields, before?["fields"] as JsonObject, "create", createLocale);
            var createStep = KeepUnknown(step, before);
            var sets = new List<JsonObject>();
            foreach (var set in entry.Steps.Skip(1))
            {
                var setLocale = (string)set["locale"]!;
                var beforeSet = originalSets.GetValueOrDefault((id, setLocale));
                var setStep = KeepUnknown(new JsonObject
                {
                    // The plan's own way of naming the entry, when it had a set step for this locale.
                    ["set"] = beforeSet?["set"]?.DeepClone() ?? (key is null ? JsonValue.Create(id) : new JsonObject { ["$key"] = key }),
                    ["locale"] = setLocale,
                    ["fields"] = FieldsOf(id, entry, (JsonObject)set["fields"]!, beforeSet?["fields"] as JsonObject, "set:" + setLocale, setLocale),
                }, beforeSet);
                sets.Add(setStep);
                setsByLocale[(id, setLocale)] = setStep;
                setOwners[setStep] = id;
                if (beforeSet is not null)
                {
                    originalOf[setStep] = beforeSet;
                }
            }
            creates[id] = createStep;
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
        foreach (var (asset, own) in assetVisibility)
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
        var emittedSets = new HashSet<(string Entry, string Locale)>();
        var heldSets = new Dictionary<string, List<JsonObject>>(StringComparer.OrdinalIgnoreCase);
        void EmitSet(JsonObject setStep)
        {
            if (emittedSets.Add((setOwners[setStep], (string)setStep["locale"]!)))
            {
                sequence.Add(setStep);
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
                    var heldForCreate = heldSets.GetValueOrDefault(entry);
                    foreach (var setStep in setsById[entry])
                    {
                        var setLocale = (string)setStep["locale"]!;
                        if (!originalSets.ContainsKey((entry, setLocale)) || heldForCreate?.Contains(setStep) == true)
                        {
                            EmitSet(setStep);
                        }
                    }
                }
                continue;
            }
            if (step["set"] is not null && entry is not null && exported.Contains(entry) && originals.ContainsKey(entry))
            {
                if ((string?)step["locale"] is { } setLocale && setsByLocale.TryGetValue((entry, setLocale), out var setStep))
                {
                    if (placed.Contains(entry))
                    {
                        EmitSet(setStep);
                    }
                    else
                    {
                        if (!heldSets.TryGetValue(entry, out var heldForEntry))
                        {
                            heldSets[entry] = heldForEntry = [];
                        }
                        if (!heldForEntry.Contains(setStep))
                        {
                            heldForEntry.Add(setStep);
                        }
                    }
                }
                // A second set step of the same entry and locale, or one whose locale the entry no longer has, is written
                // with the entry or left out.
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
                EmitSet(setStep);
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
            foreach (var setStep in sequence.OfType<JsonObject>().ToList())
            {
                if (!setOwners.TryGetValue(setStep, out var owner) || setStep is null)
                {
                    continue;
                }
                var createAt = sequence.FindIndex(item => item is string id && string.Equals(id, owner, StringComparison.OrdinalIgnoreCase));
                var setAt = sequence.IndexOf(setStep);
                if (createAt >= 0 && setAt >= 0 && setAt < createAt)
                {
                    sequence.RemoveAt(setAt);
                    createAt = sequence.FindIndex(item => item is string id && string.Equals(id, owner, StringComparison.OrdinalIgnoreCase));
                    sequence.Insert(createAt + 1, setStep);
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
        NormalizeSets();

        // The assets the plan makes with $asset: an edit to one goes into the last $asset value that sets its field (in its
        // locale, after renamed keys), or the image gets a step of its own when an $asset value cannot say the change.
        var converted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        async Task<List<string>> AssetIdsOfNodeAsync(JsonObject node)
        {
            switch (node["$asset"])
            {
                case JsonValue scalar when scalar.GetValueKind() == JsonValueKind.String && scalar.GetValue<string>() is { } assetText:
                    if (assetText.Length > 1 && assetText[0] == '@')
                    {
                        if (!madeBy.TryGetValue(assetText, out var ids))
                        {
                            ids = madeBy[assetText] = [.. (await ReferenceShasAsync(assetText, ct).ConfigureAwait(false)).Select(sha => DeterministicIds.Create(ns, "asset:" + sha).ToString())];
                        }
                        return ids;
                    }
                    if (assetText.Length == 64 && assetText.All(char.IsAsciiHexDigit))
                    {
                        return [DeterministicIds.Create(ns, "asset:" + assetText.ToLowerInvariant()).ToString()];
                    }
                    break;
                case JsonObject blob when (string?)blob["sha256"] is { Length: 64 } hash && hash.All(char.IsAsciiHexDigit):
                    return [DeterministicIds.Create(ns, "asset:" + hash.ToLowerInvariant()).ToString()];
            }
            return [];
        }
        async Task<string?> ShaOfNodeAsync(JsonObject node, string asset)
        {
            switch (node["$asset"])
            {
                case JsonValue scalar when scalar.GetValueKind() == JsonValueKind.String && scalar.GetValue<string>() is { } assetText:
                    if (assetText.Length > 1 && assetText[0] == '@')
                    {
                        var shas = await ReferenceShasAsync(assetText, ct).ConfigureAwait(false);
                        return shas.FirstOrDefault(sha => string.Equals(DeterministicIds.Create(ns, "asset:" + sha).ToString(), asset, StringComparison.OrdinalIgnoreCase));
                    }
                    if (assetText.Length == 64 && assetText.All(char.IsAsciiHexDigit))
                    {
                        return assetText.ToLowerInvariant();
                    }
                    break;
                case JsonObject blob when (string?)blob["sha256"] is { Length: 64 } hash && hash.All(char.IsAsciiHexDigit):
                    return hash.ToLowerInvariant();
            }
            return null;
        }
        static string CanonicalAssetField(Manifest.ManifestType type, string key)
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

        async Task<int> SyncAssetFieldsAsync(string asset, JsonObject read)
        {
            if (originals.ContainsKey(asset) || converted.Contains(asset))
            {
                return 0;
            }
            var type = export.Schema.Types.FirstOrDefault(t => t.Key == (string?)read["type"]);
            if (type is null)
            {
                return 0;
            }
            var expandDefault = export.Schema.Sites.FirstOrDefault()?.DefaultLocale ?? "en";
            var readLocale = Text(read["locale"]) ?? expandDefault;
            var computedFields = (type.Computed ?? []).Select(f => f.Key).ToHashSet(StringComparer.Ordinal);
            var fieldsAt = new Dictionary<string, JsonObject?>(StringComparer.Ordinal);
            async Task<JsonObject?> FieldsAtAsync(string locale)
            {
                if (fieldsAt.TryGetValue(locale, out var known))
                {
                    return known;
                }
                JsonObject? fields;
                if (locale == readLocale)
                {
                    fields = PlanExport.Fields(read["fields"] as JsonObject, export.Schema, type, computedFields, null, [], export.ReferenceNodes);
                }
                else if (read["sys"]?["locales"] is JsonArray locales && locales.Any(l => (string?)l == locale))
                {
                    try
                    {
                        var localeRead = (await Exec.RunAsync(connection, "entries.get", new JsonObject { ["entry"] = asset, ["locale"] = locale }, new ExecOptions(), ct).ConfigureAwait(false)).Data!;
                        fields = PlanExport.Fields(localeRead["fields"] as JsonObject, export.Schema, type, computedFields, null, [], export.ReferenceNodes);
                    }
                    catch (CliProblemException e) when (e.Problem.Code == "not_found")
                    {
                        fields = null;
                    }
                }
                else
                {
                    fields = null;
                }
                fieldsAt[locale] = fields;
                return fields;
            }
            var occurrences = new List<AssetOccurrence>();
            foreach (var step in Projected())
            {
                if (step["fields"] is not JsonObject fieldsNode)
                {
                    continue;
                }
                var stepLocale = Text(step["locale"]) ?? expandDefault;
                foreach (var node in AssetNodesInOrder(fieldsNode))
                {
                    var ids = await AssetIdsOfNodeAsync(node).ConfigureAwait(false);
                    if (!ids.Contains(asset, StringComparer.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    var map = new Dictionary<string, (string RawKey, JsonNode? Value)>(StringComparer.Ordinal);
                    foreach (var (rawKey, value) in node)
                    {
                        if (rawKey is "$asset" or "type")
                        {
                            continue;
                        }
                        var canonical = CanonicalAssetField(type, rawKey);
                        if (!map.ContainsKey(canonical))
                        {
                            map[canonical] = (rawKey, value);
                        }
                    }
                    occurrences.Add(new AssetOccurrence(step, node, stepLocale, map));
                }
            }
            if (occurrences.Count == 0)
            {
                return 0;
            }

            var defaultFields = await FieldsAtAsync(readLocale).ConfigureAwait(false);
            var last = occurrences[^1];
            var blob = defaultFields?["blob"] as JsonObject;
            var expectedSha = await ShaOfNodeAsync(last.Node, asset).ConfigureAwait(false);
            var blobSame = blob is not null
                && string.Equals((string?)blob["sha256"], expectedSha, StringComparison.OrdinalIgnoreCase)
                && blob["focalPoint"] is null;
            if (!blobSame)
            {
                return 2;
            }

            var hasVariants = type.Fields.Any(f => f.Localized);
            var localesToCheck = new HashSet<string>(StringComparer.Ordinal) { readLocale };
            if (hasVariants)
            {
                foreach (var locale in read["sys"]?["locales"]?.AsArray().Select(l => (string?)l).Where(l => l is not null) ?? [])
                {
                    localesToCheck.Add(locale!);
                }
                foreach (var occurrence in occurrences)
                {
                    localesToCheck.Add(occurrence.Locale);
                }
            }
            var storedFields = new Dictionary<string, JsonObject?>(StringComparer.Ordinal);
            foreach (var locale in localesToCheck)
            {
                storedFields[locale] = await FieldsAtAsync(locale).ConfigureAwait(false);
            }
            var changes = new List<(Manifest.ManifestField Field, JsonNode? Stored, JsonObject Target, string RawKey, JsonNode? Before, bool HasBefore)>();
            var unsayable = false;
            foreach (var field in type.Fields)
            {
                if (computedFields.Contains(field.Key) || field.Key == "blob")
                {
                    continue;
                }
                var localized = hasVariants && field.Localized;
                IEnumerable<string?> fieldLocales = localized ? [.. localesToCheck] : [null];
                foreach (var fieldLocale in fieldLocales)
                {
                    AssetOccurrence? setter = null;
                    foreach (var occurrence in occurrences)
                    {
                        if (!occurrence.Fields.ContainsKey(field.Key) || (localized && !string.Equals(occurrence.Locale, fieldLocale, StringComparison.OrdinalIgnoreCase)))
                        {
                            continue;
                        }
                        setter = occurrence;
                    }
                    var storedHere = fieldLocale is null ? defaultFields : storedFields.GetValueOrDefault(fieldLocale);
                    JsonNode? storedValue = storedHere?.TryGetPropertyValue(field.Key, out var storedNode) == true ? storedNode : null;
                    var planValue = setter is not null ? setter.Fields[field.Key].Value : PlanValues.Fill(field);
                    if (mapper.Same(storedValue, planValue, true, field))
                    {
                        continue;
                    }
                    if (field.Key == "type" || field.Key.StartsWith('$') || Walk(storedValue).OfType<JsonValue>().Any(value =>
                        value.GetValueKind() == JsonValueKind.String
                        && value.GetValue<string>() is { } reference && !string.Equals(reference, asset, StringComparison.OrdinalIgnoreCase)
                        && assetValues.ContainsKey(reference) && !keyOf.ContainsKey(reference)))
                    {
                        unsayable = true;
                        break;
                    }
                    AssetOccurrence? target;
                    string rawKey;
                    if (setter is not null)
                    {
                        target = setter;
                        rawKey = setter.Fields[field.Key].RawKey;
                    }
                    else if (localized)
                    {
                        target = occurrences.LastOrDefault(o => string.Equals(o.Locale, fieldLocale, StringComparison.OrdinalIgnoreCase));
                        rawKey = field.Key;
                    }
                    else
                    {
                        target = occurrences[^1];
                        rawKey = field.Key;
                    }
                    if (target is null)
                    {
                        unsayable = true;
                        break;
                    }
                    var hasBefore = target.Node.TryGetPropertyValue(rawKey, out var beforeNode);
                    changes.Add((field, storedValue, target.Node, rawKey, beforeNode, hasBefore));
                }
                if (unsayable)
                {
                    break;
                }
            }
            if (unsayable)
            {
                return 2;
            }
            foreach (var change in changes)
            {
                change.Target[change.RawKey] = mapper.MapField(change.Stored, change.Before, change.HasBefore, change.Field, $"{asset}.{change.Field.Key}");
            }
            return changes.Count == 0 ? 0 : 1;
        }

        async Task RewriteReferencesAsync(JsonObject fields, string asset, string key)
        {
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
                    var ids = await AssetIdsOfNodeAsync(assetNode).ConfigureAwait(false);
                    if (ids.Contains(asset, StringComparer.OrdinalIgnoreCase))
                    {
                        current.Set(new JsonObject { ["$key"] = key });
                    }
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

        async Task ConvertAssetAsync(string asset, bool rewriteReferences)
        {
            if (!converted.Add(asset))
            {
                return;
            }
            // An $asset value named a file in the plan folder: the image's own step keeps that reference instead of
            // downloading a copy of the same blob under another name.
            string? planFile = null;
            if (assetValues.TryGetValue(asset, out var originalValues))
            {
                foreach (var value in originalValues)
                {
                    if (Text(value["$asset"]) is { Length: > 1 } text && text[0] == '@'
                        && (await ReferenceShasAsync(text, ct).ConfigureAwait(false)).Any(sha => string.Equals(DeterministicIds.Create(ns, "asset:" + sha).ToString(), asset, StringComparison.OrdinalIgnoreCase)))
                    {
                        planFile = text;
                        break;
                    }
                }
            }
            assetValues.Remove(asset);
            assetVisibility.Remove(asset);
            var storedBlob = ((assetReads.GetValueOrDefault(asset)?["fields"] as JsonObject)?["blob"] as JsonObject);
            var downloaded = Text(storedBlob?["sha256"]) is { Length: >= 8 } storedSha
                ? $"files/{storedSha[..8]}-{PlanExport.LocalName(Text(storedBlob?["name"]) ?? "file")}"
                : null;
            var downloadedExisted = downloaded is not null && File.Exists(Path.Combine(folder, downloaded));
            var sub = await PlanExport.CollectAsync(connection, [asset], [], null, false, folder, null, publishedAt, ct).ConfigureAwait(false);
            if (!sub.Entries.TryGetValue(asset, out var entry))
            {
                return;
            }
            if (planFile is not null && entry.Steps[0]["fields"] is JsonObject createdFields && createdFields["blob"] is JsonObject createdBlob && createdBlob["$blob"] is not null)
            {
                createdBlob["$blob"] = planFile;
                if (downloaded is not null && !downloadedExisted)
                {
                    File.Delete(Path.Combine(folder, downloaded));
                }
            }
            export.ReferenceNodes.UnionWith(sub.ReferenceNodes);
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
            placed.Add(asset);
            sequence.Add(asset);
            foreach (var setStep in unit.Sets)
            {
                EmitSet(setStep);
            }
            if (rewriteReferences)
            {
                foreach (var step in Projected())
                {
                    if (step["fields"] is JsonObject fieldsNode)
                    {
                        await RewriteReferencesAsync(fieldsNode, asset, key).ConfigureAwait(false);
                    }
                }
            }
        }

        foreach (var asset in assetValues.Keys.ToList())
        {
            if (assetReads.TryGetValue(asset, out var read) && await SyncAssetFieldsAsync(asset, read).ConfigureAwait(false) == 2)
            {
                await ConvertAssetAsync(asset, rewriteReferences: true).ConfigureAwait(false);
            }
        }

        // Which of those assets a step of the plan makes, or names as it names any other entry. A step about one counts for what
        // its fields hold once something makes the asset it is about.
        bool About(JsonObject step) => step["set"] is not null && Target(step["set"]) is { } target && assetValues.ContainsKey(target);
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
                    made.UnionWith(madeBy.TryGetValue(from, out var ids) ? ids : [DeterministicIds.Create(ns, "asset:" + from.ToLowerInvariant()).ToString()]);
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
            var freed = assetValues.Keys.Where(asset => !converted.Contains(asset) && !made.Contains(asset) && !originals.ContainsKey(asset)
                && export.Skipped.Contains(asset) && assetReads.ContainsKey(asset)).ToList();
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

    /// <summary>The <c>$asset</c> values in a value, in document order, each as its own value (an asset's other fields aren't looked into).</summary>
    private static IEnumerable<JsonObject> AssetNodesInOrder(JsonNode? node)
    {
        var pending = new Stack<JsonNode?>([node]);
        while (pending.TryPop(out var current))
        {
            switch (current)
            {
                case JsonObject o when o.ContainsKey("$asset"):
                    yield return o;
                    break;
                case JsonObject o:
                {
                    var children = o.Select(p => p.Value).ToList();
                    for (var i = children.Count - 1; i >= 0; i--)
                    {
                        if (children[i] is not null)
                        {
                            pending.Push(children[i]);
                        }
                    }
                    break;
                }
                case JsonArray a:
                    for (var i = a.Count - 1; i >= 0; i--)
                    {
                        if (a[i] is not null)
                        {
                            pending.Push(a[i]);
                        }
                    }
                    break;
            }
        }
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
    private static async Task<List<string>> ShasAsync(Connection connection, string path, CancellationToken ct)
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

    /// <summary>One <c>$asset</c> value for an asset in the plan, with the step and locale it stands in and the fields it sets by canonical key.</summary>
    private sealed record AssetOccurrence(JsonObject Step, JsonObject Node, string Locale, Dictionary<string, (string RawKey, JsonNode? Value)> Fields);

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
