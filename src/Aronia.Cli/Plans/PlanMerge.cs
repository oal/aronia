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
    /// The merged plan, the keys it added and removed, the text files it wrote, where the names it doesn't know and couldn't
    /// keep were, and whether comments inside it were dropped; <see cref="Text"/> is the YAML plan's new text when its steps' text could be kept (else null: write the
    /// header and the plan).
    /// </summary>
    internal sealed record Result(JsonObject Plan, string Header, List<string> Added, List<string> Removed, List<string> Texts, bool DroppedComments, string? Text,
        List<string> Lost);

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
        // field wrote it, in plan order, and the first for a new reference to the asset.
        var assetValues = new Dictionary<string, List<JsonObject>>(StringComparer.OrdinalIgnoreCase);
        var assetNodes = new Dictionary<JsonObject, HashSet<string>>(ReferenceEqualityComparer.Instance);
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
            if (!assetNodes.TryGetValue(value, out var ids))
            {
                assetNodes[value] = ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            }
            if (ids.Add(asset))
            {
                if (!assetValues.TryGetValue(asset, out var values))
                {
                    assetValues[asset] = values = [];
                }
                values.Add(value);
            }
        }
        foreach (var step in steps)
        {
            if (step["fields"] is not JsonObject fields)
            {
                continue;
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
            // $blob values name files too, hashed once for matching a keyless item's blob field.
            foreach (var value in Walk(fields).OfType<JsonObject>())
            {
                if (value["$blob"] is JsonValue blobValue && blobValue.GetValueKind() == JsonValueKind.String
                    && blobValue.GetValue<string>() is { Length: > 1 } reference && reference[0] == '@')
                {
                    _ = await ReferenceShasAsync(reference, ct).ConfigureAwait(false);
                }
            }
        }

        // The Markdown files the plan's steps name: by entry, step (create, or a set step's locale) and field.
        var texts = new Dictionary<(string, string, string), string>();
        foreach (var step in steps)
        {
            if (EntryOf(step) is not { } entry || step["fields"] is not JsonObject fields)
            {
                continue;
            }
            var name = step["create"] is not null ? "create" : "set:" + (string?)step["locale"];
            foreach (var (field, value) in fields)
            {
                if (value is JsonObject { Count: 1 } markdown && markdown["$markdown"] is JsonValue file && file.GetValueKind() == JsonValueKind.String
                    && PlanFile.IsFileReference(file.GetValue<string>()))
                {
                    texts[(entry, name, field)] = file.GetValue<string>();
                }
            }
        }

        var export = await PlanExport.CollectAsync(connection, refs, types, site, withRefs, folder, assetValues.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase), publishedAt, ct)
            .ConfigureAwait(false);
        var everything = refs.Count == 0 && types.Count == 0 && site is null;
        var exported = export.Entries.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);

        // What the plan's own assets ($asset) have as their visibility now: those an exported entry refers to and those the
        // selection names or finds. Read before any text file is written.
        var assetVisibility = new Dictionary<string, JsonArray>(StringComparer.OrdinalIgnoreCase);
        var held = export.Order.SelectMany(id => export.Entries[id].References).Where(assetValues.ContainsKey).Concat(export.Skipped).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var asset in held.Order(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var read = (await Exec.RunAsync(connection, "entries.get", new JsonObject { ["entry"] = asset }, new ExecOptions(), ct).ConfigureAwait(false)).Data!;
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

        // Each exported entry's steps, written again.
        var values = new PlanValues(export.Schema);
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
        var written = new List<string>();
        var units = new Dictionary<string, List<JsonObject>>(StringComparer.OrdinalIgnoreCase);
        // A value's reference to an asset the plan's $asset values make keeps the value the same field wrote, else the first
        // value the plan wrote for that asset; other references become the plan's key for the entry. Items of a list or a
        // rich text are matched to the plan's items by their key (a component or list item's key, or a rich-text component's
        // attrs.key), then, when the plan item had no key, by what the plan wrote (its directives matched to what they
        // stand for), preferring a full match over a partial one for every item before places are used; one item is never
        // matched to two items and equal candidates prefer the item at the same place.
        var matcher = new Matcher(export.Schema, folder, display, links, assetNodes, fileShas, IdOfKey);
        JsonArray MapArray(JsonArray nodes, JsonArray? beforeArray, ManifestField? field = null)
        {
            var matched = matcher.MatchArray(beforeArray, nodes);
            return new JsonArray([.. nodes.Select((item, i) => Map(item, matched[i], field))]);
        }
        JsonObject MapFields(JsonObject node, JsonObject? before, List<ManifestField>? fields)
        {
            var result = new JsonObject();
            foreach (var (name, value) in node)
            {
                result[name] = Map(value, before?[name], fields?.FirstOrDefault(f => f.Key == name));
            }
            return result;
        }
        JsonNode? Map(JsonNode? node, JsonNode? before, ManifestField? field = null)
        {
            switch (node)
            {
                case JsonValue v when export.ReferenceNodes.Contains(v) && v.GetValue<string>() is var id:
                    return assetValues.TryGetValue(id, out var uses)
                        ? before is JsonObject written && assetNodes.TryGetValue(written, out var ids) && ids.Contains(id)
                            ? written.DeepClone()
                            : uses[0].DeepClone()
                        : keyOf.TryGetValue(id, out var key) ? new JsonObject { ["$key"] = key } : id;
                case JsonObject o when field?.Kind == "richText" && (string?)o["type"] == "doc":
                    return MarkdownValue(o, before) ?? new JsonObject(o.Select(p => KeyValuePair.Create(p.Key, Map(p.Value, (before as JsonObject)?[p.Key]))));
                case JsonObject o when field?.Kind is "component" or "components" && o["type"] is JsonValue typeValue && typeValue.GetValueKind() == JsonValueKind.String:
                {
                    var typeFields = export.Schema.Types.FirstOrDefault(t => t.Key == typeValue.GetValue<string>())?.Fields;
                    var result = new JsonObject();
                    foreach (var (name, value) in o)
                    {
                        result[name] = name == "fields" && value is JsonObject inner
                            ? MapFields(inner, (before as JsonObject)?["fields"] as JsonObject, typeFields)
                            : Map(value, (before as JsonObject)?[name]);
                    }
                    return result;
                }
                case JsonObject o when field?.Kind is "object" or "objects":
                {
                    var objectFields = export.Schema.Objects?.FirstOrDefault(s => s.Name == field.Object)?.Fields;
                    if (field.Kind == "object")
                    {
                        return MapFields(o, before as JsonObject, objectFields);
                    }
                    var result = new JsonObject();
                    foreach (var (name, value) in o)
                    {
                        result[name] = name == "fields" && value is JsonObject inner
                            ? MapFields(inner, (before as JsonObject)?["fields"] as JsonObject, objectFields)
                            : Map(value, (before as JsonObject)?[name]);
                    }
                    return result;
                }
                case JsonObject o:
                    return new JsonObject(o.Select(p => KeyValuePair.Create(p.Key, Map(p.Value, (before as JsonObject)?[p.Key]))));
                case JsonArray a:
                    return MapArray(a, before as JsonArray, field);
                default:
                    return node?.DeepClone();
            }
        }
        // The field's form follows what the plan wrote for it: a JSON document with a $asset directive stays JSON, so
        // each $asset keeps its form; $markdown stays Markdown where it can say the same document (with the asset's id
        // in it); a JSON document without $asset and a field the plan didn't have are written as before, Markdown when
        // Markdown can say it.
        bool KeepsJson(JsonNode? beforeValue) => beforeValue is JsonObject value && !(value.Count == 1 && value.ContainsKey("$markdown"))
            && Walk(value).OfType<JsonObject>().Any(o => o.ContainsKey("$asset"));
        // The assets the exported plan will still make with a $asset directive outside a Markdown field that only names
        // their ids. A Markdown field whose asset no other field makes stays JSON with its $asset value, so the exported
        // plan still applies to an empty environment (as the branch did before; main lost the asset and failed there).
        var makerIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void CollectMakers(JsonNode? node, JsonNode? beforeNode, ManifestField? field)
        {
            if (node is JsonValue reference && export.ReferenceNodes.Contains(reference)
                && reference.GetValue<string>() is { } id && assetValues.ContainsKey(id))
            {
                makerIds.Add(id);
                return;
            }
            switch (node)
            {
                case JsonObject o when field?.Kind == "richText" && (string?)o["type"] == "doc":
                    if (!KeepsJson(beforeNode) && ToMarkdown(o, export.Schema, links) is not null)
                    {
                        // It is written as Markdown, naming ids rather than making assets.
                        return;
                    }
                    // Values inside a JSON document may be references to assets, which then become $asset values.
                    foreach (var value in Walk(o).OfType<JsonValue>())
                    {
                        if (export.ReferenceNodes.Contains(value) && value.GetValue<string>() is { } nested && assetValues.ContainsKey(nested))
                        {
                            makerIds.Add(nested);
                        }
                    }
                    return;
                case JsonObject o when field?.Kind is "component" or "components" && o["type"] is JsonValue typeValue && typeValue.GetValueKind() == JsonValueKind.String:
                {
                    var typeFields = export.Schema.Types.FirstOrDefault(t => t.Key == typeValue.GetValue<string>())?.Fields;
                    foreach (var (name, value) in o)
                    {
                        if (name == "fields" && value is JsonObject inner)
                        {
                            foreach (var (fieldName, fieldValue) in inner)
                            {
                                CollectMakers(fieldValue, ((beforeNode as JsonObject)?["fields"] as JsonObject)?[fieldName], typeFields?.FirstOrDefault(f => f.Key == fieldName));
                            }
                        }
                        else
                        {
                            CollectMakers(value, (beforeNode as JsonObject)?[name], null);
                        }
                    }
                    return;
                }
                case JsonObject o when field?.Kind is "object" or "objects":
                {
                    var objectFields = export.Schema.Objects?.FirstOrDefault(s => s.Name == field.Object)?.Fields;
                    if (field.Kind == "object")
                    {
                        foreach (var (fieldName, fieldValue) in o)
                        {
                            CollectMakers(fieldValue, (beforeNode as JsonObject)?[fieldName], objectFields?.FirstOrDefault(f => f.Key == fieldName));
                        }
                    }
                    else
                    {
                        foreach (var (name, value) in o)
                        {
                            if (name == "fields" && value is JsonObject inner)
                            {
                                foreach (var (fieldName, fieldValue) in inner)
                                {
                                    CollectMakers(fieldValue, ((beforeNode as JsonObject)?["fields"] as JsonObject)?[fieldName], objectFields?.FirstOrDefault(f => f.Key == fieldName));
                                }
                            }
                            else
                            {
                                CollectMakers(value, (beforeNode as JsonObject)?[name], null);
                            }
                        }
                    }
                    return;
                }
                case JsonObject o:
                    foreach (var (name, value) in o)
                    {
                        if (name != "key")
                        {
                            CollectMakers(value, (beforeNode as JsonObject)?[name], null);
                        }
                    }
                    return;
                case JsonArray a:
                    var beforeArray = beforeNode as JsonArray;
                    for (var i = 0; i < a.Count; i++)
                    {
                        CollectMakers(a[i], i < (beforeArray?.Count ?? 0) ? beforeArray![i] : null, field);
                    }
                    return;
            }
        }
        foreach (var id in export.Order)
        {
            var entry = export.Entries[id];
            var before = originals.GetValueOrDefault(id);
            for (var s = 0; s < entry.Steps.Count; s++)
            {
                if (entry.Steps[s]["fields"] is not JsonObject exportFields)
                {
                    continue;
                }
                var beforeFields = s == 0 ? before?["fields"] as JsonObject : originalSets.GetValueOrDefault((id, (string)entry.Steps[s]["locale"]!))?["fields"] as JsonObject;
                foreach (var (key, value) in exportFields)
                {
                    CollectMakers(value, beforeFields?[key], entry.Type.Fields.FirstOrDefault(f => f.Key == key));
                }
            }
        }
        var markdownKeptJson = new HashSet<JsonObject>(ReferenceEqualityComparer.Instance);
        JsonObject? MarkdownValue(JsonObject doc, JsonNode? beforeValue, string? textFile = null)
        {
            if (markdownKeptJson.Contains(doc) || KeepsJson(beforeValue) || ToMarkdown(doc, export.Schema, links) is not { } markdown)
            {
                return null;
            }
            var references = Walk(doc).OfType<JsonValue>()
                .Where(value => export.ReferenceNodes.Contains(value) && value.GetValue<string>() is { } id && assetValues.ContainsKey(id))
                .Select(value => value.GetValue<string>()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (references.Any(id => !makerIds.Contains(id)))
            {
                // It stays JSON and its references become $asset values, which makes those assets for later fields.
                markdownKeptJson.Add(doc);
                makerIds.UnionWith(references);
                return null;
            }
            var file = textFile;
            if (file is null && beforeValue is JsonObject { Count: 1 } planned && (string?)planned["$markdown"] is { } reference
                && PlanFile.IsFileReference(reference))
            {
                file = reference;
            }
            if (file is not null)
            {
                // A file that already says the same (another table separator, say) is left as it is.
                var path = PlanFile.ResolveReference(file, folder, display);
                if (!File.Exists(path) || !ReadsAs(File.ReadAllText(path), doc, export.Schema, links))
                {
                    File.WriteAllText(path, markdown + "\n", new UTF8Encoding(false));
                    written.Add(file[1..]);
                }
                return new JsonObject { ["$markdown"] = file };
            }
            return new JsonObject { ["$markdown"] = markdown };
        }
        JsonObject FieldsOf(string id, PlanExport.Exported entry, JsonObject fields, JsonObject? before, string name, JsonObject? createFields)
        {
            var result = new JsonObject();
            var order = (before ?? []).Select(p => p.Key).Where(fields.ContainsKey).Concat(fields.Select(p => p.Key).Where(k => before?.ContainsKey(k) != true));
            foreach (var key in order.ToList())
            {
                var value = fields[key];
                var field = entry.Type.Fields.FirstOrDefault(f => f.Key == key);
                if (before?.ContainsKey(key) != true && IsDefault(field, value) && (createFields is null || IsDefault(field, createFields[key])))
                {
                    continue;
                }
                if (field?.Kind == "richText" && value is JsonObject doc && (string?)doc["type"] == "doc"
                    && MarkdownValue(doc, before?[key], texts.TryGetValue((id, name, key), out var file) ? file : null) is { } markdown)
                {
                    result[key] = markdown;
                    continue;
                }
                result[key] = values.Shape(Map(value, before?[key], field), before?[key], field);
            }
            return result;
        }
        foreach (var id in export.Order)
        {
            var entry = export.Entries[id];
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
            step["fields"] = FieldsOf(id, entry, createFields, before?["fields"] as JsonObject, "create", null);
            var unit = new List<JsonObject> { step };
            foreach (var set in entry.Steps.Skip(1))
            {
                var setLocale = (string)set["locale"]!;
                var beforeSet = originalSets.GetValueOrDefault((id, setLocale));
                unit.Add(new JsonObject
                {
                    // The plan's own way of naming the entry, when it had a set step for this locale.
                    ["set"] = beforeSet?["set"]?.DeepClone() ?? (key is null ? JsonValue.Create(id) : new JsonObject { ["$key"] = key }),
                    ["locale"] = setLocale,
                    ["fields"] = FieldsOf(id, entry, (JsonObject)set["fields"]!, beforeSet?["fields"] as JsonObject, "set:" + setLocale, createFields),
                });
            }
            units[id] = [KeepUnknown(step, before), .. unit.Skip(1).Select(s => KeepUnknown(s, originalSets.GetValueOrDefault((id, (string)s["locale"]!))))];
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

        // The steps: each in its place, an exported entry's create step standing for its new steps and its old set steps
        // gone, a plan entry the environment no longer has removed (when everything is exported), new entries at the end.
        var removed = new List<string>();
        var gone = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (everything)
        {
            // A step goes only when its entry is known to be gone. An actor with a site limit doesn't see another site's
            // entries in entries.find, and entries.find leaves soft-deleted entries out: ask access.mine for the sites and
            // types this actor reads, then one bulk entries.find deleted read for the candidates it can't settle.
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
                var meta = await connection.MetaAsync(ct).ConfigureAwait(false);
                // The local developer and a grant of everything hold no limit; nothing extra to ask. Reads that returned
                // no sys.rights also show an actor without a limited grant.
                var noLimits = meta.Permissions.Contains("*") || meta.Actor.Id == "local-developer" || export.ActorLimited == false;
                JsonObject? access = null;
                HashSet<string> deleted = [];
                if (!noLimits)
                {
                    access = (await Exec.RunAsync(connection, "access.mine", new JsonObject(), new ExecOptions(), ct).ConfigureAwait(false)).Data as JsonObject;
                    if (AccessHasNoLimits(access, export.Schema.Sites))
                    {
                        noLimits = true;
                    }
                    else
                    {
                        deleted = await DeletedIdsAsync(ct).ConfigureAwait(false);
                    }
                }
                var kept = new List<(string Key, JsonObject Step, string? Site, string? Type, string Reason)>();
                foreach (var (id, step) in candidates)
                {
                    var stepSite = SiteOf(step, []);
                    var stepType = (string?)step["create"];
                    if (noLimits || deleted.Contains(id))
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
                }
            }
            else if (entry is not null && (step["create"] is not null || step["set"] is not null) && (exported.Contains(entry) || gone.Contains(entry)))
            {
                // Written again with its entry, or its entry is gone.
            }
            else
            {
                sequence.Add(step);
            }
        }
        sequence.AddRange(export.Order.Where(placed.Add));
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
                else if (value is JsonObject o && (o["$asset"] is JsonObject blob ? blob["sha256"] : o["$asset"]) is JsonValue file && file.GetValueKind() == JsonValueKind.String)
                {
                    // A file of the plan's, or the hash of one the host has, in either case.
                    var from = file.GetValue<string>();
                    made.UnionWith(madeBy.TryGetValue(from, out var ids) ? ids : [DeterministicIds.Create(ns, "asset:" + from.ToLowerInvariant()).ToString()]);
                }
            }
        }
        var merging = sequence.SelectMany(item => item is string id ? units[id] : [(JsonObject)item]).ToList();
        merging.Where(s => !About(s)).ToList().ForEach(Count);
        var waiting = merging.Where(About).ToList();
        while (waiting.Where(s => made.Contains(Target(s["set"])!)).ToList() is { Count: > 0 } ready)
        {
            ready.ForEach(Count);
            waiting = [.. waiting.Except(ready)];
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
        sequence.AddRange(assetSteps.Where(s => made.Contains((string)s["set"]!)));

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

        // Each step with the original step it stands for: an entry's create step and its set steps by locale.
        var index = new Dictionary<JsonObject, int>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < steps.Count; i++)
        {
            index[steps[i]] = i;
        }
        int? IndexOf(JsonObject? step) => step is not null && index.TryGetValue(step, out var i) ? i : null;
        // A step that says what the plan's step said (the read shape's nulls, defaults and empty sys aside, inline Markdown
        // that reads as the document) is the plan's step.
        (JsonObject, int?) Settle(JsonObject step, int? original, string id) =>
            original is { } m && Equivalent(step, Completed(steps[m], step, export.Entries[id]), export.Schema, folder, display, links) ? (steps[m], m) : (step, original);
        JsonObject Completed(JsonObject planStep, JsonObject written, PlanExport.Exported entry)
        {
            if (planStep["fields"] is not JsonObject mine || written["fields"] is not JsonObject theirs)
            {
                return planStep;
            }
            var copy = (JsonObject)planStep.DeepClone();
            copy["fields"] = values.Completed(mine, theirs, entry.Type.Fields, written.ContainsKey("create") ? null : (JsonObject)entry.Steps[0]["fields"]!);
            return copy;
        }
        var final = sequence.SelectMany(item => item is string id
            ? units[id].Select(s => Settle(s, s.ContainsKey("create") ? IndexOf(originals.GetValueOrDefault(id))
                : IndexOf(originalSets.GetValueOrDefault((id, (string)s["locale"]!))), id))
            : [(replaced.GetValueOrDefault((JsonObject)item) ?? (JsonObject)item, IndexOf((JsonObject)item))]).ToList();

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
        return new Result(plan, header, added, removed, written, dropped, merged, lost);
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

    /// <summary>Whether <c>access.mine</c> shows no limit: every served site and type gives content.read everywhere, and no narrower grant is listed.</summary>
    private static bool AccessHasNoLimits(JsonObject? access, IEnumerable<ManifestSite> sites)
    {
        if (access?["sites"] is not JsonArray siteList)
        {
            return false;
        }
        static bool Full(JsonObject type) =>
            type["permissions"] is JsonArray permissions && permissions.Any(p => (string?)p == "content.read")
            && (type["limited"] is not JsonArray limited || limited.Count == 0);
        var listed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var site in siteList.OfType<JsonObject>())
        {
            if ((string?)site["site"] is not { } id || site["types"] is not JsonArray types)
            {
                return false;
            }
            listed.Add(id);
            if (types.OfType<JsonObject>().Any(type => !Full(type)))
            {
                return false;
            }
        }
        if (sites.Any(site => !listed.Contains(site.Id)))
        {
            return false;
        }
        return access["unsited"] is not JsonArray unsited || !unsited.OfType<JsonObject>().Any(type => !Full(type));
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

    private enum MatchQuality { None, Partial, Full }

    /// <summary>A plan value as constraints on path/hash pairs, and an exported value's own pairs.</summary>
    private sealed class Matcher
    {
        private readonly SchemaManifest _schema;
        private readonly string _folder;
        private readonly string _display;
        private readonly PlanLinks? _links;
        private readonly Dictionary<JsonObject, HashSet<string>> _assetNodes;
        private readonly Dictionary<string, List<string>> _fileShas;
        private readonly Func<string, string> _idOfKey;
        private readonly Dictionary<JsonNode, PlanProfile> _planCache = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<JsonNode, ActualProfile> _actualCache = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<(bool Html, string Source), string?> _sources = [];
        private readonly Dictionary<string, string?> _localShas = new(StringComparer.Ordinal);
        private readonly PlanProfile _nullPlan = new();

        public Matcher(SchemaManifest schema, string folder, string display, PlanLinks? links, Dictionary<JsonObject, HashSet<string>> assetNodes,
            Dictionary<string, List<string>> fileShas, Func<string, string> idOfKey)
        {
            _schema = schema;
            _folder = folder;
            _display = display;
            _links = links;
            _assetNodes = assetNodes;
            _fileShas = fileShas;
            _idOfKey = idOfKey;
            Constrain(_nullPlan, "@value", "null");
            _nullPlan.Covered.Add("");
        }

        private sealed class PlanProfile
        {
            public Dictionary<string, Constraint> Constraints { get; } = new(StringComparer.Ordinal);
            public List<string> Covered { get; } = [];
            public Dictionary<string, JsonNode> ParsedDocs { get; } = new(StringComparer.Ordinal);
            public List<string> MarkdownPaths { get; } = [];
        }

        private sealed class Constraint
        {
            public HashSet<string> Values { get; } = new(StringComparer.Ordinal);
            public bool Markdown { get; init; }
        }

        private sealed class ActualProfile
        {
            public Dictionary<string, string> Lookup { get; } = new(StringComparer.Ordinal);
            public List<(string Path, string Value, bool Empty)> Entries { get; } = [];
            public Dictionary<string, JsonNode> Docs { get; } = new(StringComparer.Ordinal);
        }

        private static string EscapePath(string name) => name.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);

        private static string Serialize(JsonNode? node, bool stripComponentKeys = false)
        {
            var builder = new StringBuilder();
            Append(node, builder, stripComponentKeys);
            return builder.ToString();

            static void Append(JsonNode? node, StringBuilder builder, bool strip)
            {
                switch (node)
                {
                    case null:
                        builder.Append("null");
                        break;
                    case JsonObject o:
                    {
                        builder.Append('{');
                        var first = true;
                        foreach (var (key, value) in o.OrderBy(p => p.Key, StringComparer.Ordinal))
                        {
                            if (strip && key == "key" && o.ContainsKey("componentType"))
                            {
                                continue;
                            }
                            if (!first)
                            {
                                builder.Append(',');
                            }
                            first = false;
                            builder.Append(JsonValue.Create(key)!.ToJsonString()).Append(':');
                            Append(value, builder, strip);
                        }
                        builder.Append('}');
                        break;
                    }
                    case JsonArray a:
                        builder.Append('[');
                        for (var i = 0; i < a.Count; i++)
                        {
                            if (i > 0)
                            {
                                builder.Append(',');
                            }
                            Append(a[i], builder, strip);
                        }
                        builder.Append(']');
                        break;
                    default:
                        builder.Append(node.ToJsonString());
                        break;
                }
            }
        }

        private static void Constrain(PlanProfile profile, string path, string value, bool markdown = false)
        {
            if (!profile.Constraints.TryGetValue(path, out var constraint))
            {
                profile.Constraints[path] = constraint = new Constraint { Markdown = markdown };
            }
            constraint.Values.Add(value);
        }

        private static string BlobKey(string sha, string? name, JsonNode? focal) =>
            $"sha:{sha}|name:{name ?? ""}|focal:{Serialize(focal)}";

        private static bool IsDoc(JsonObject o) => Text(o["type"]) == "doc";

        private static bool IsCovered(string path, List<string> covered)
        {
            foreach (var prefix in covered)
            {
                if (path == prefix || path.StartsWith(prefix + "/", StringComparison.Ordinal) || path.StartsWith(prefix + "@", StringComparison.Ordinal))
                {
                    return true;
                }
            }
            return false;
        }

        private PlanProfile PlanOf(JsonNode? node)
        {
            if (node is null)
            {
                return _nullPlan;
            }
            if (_planCache.TryGetValue(node, out var cached))
            {
                return cached;
            }
            var profile = new PlanProfile();
            BuildPlan(node, "", profile);
            _planCache[node] = profile;
            return profile;
        }

        private void BuildPlan(JsonNode? node, string path, PlanProfile profile)
        {
            switch (node)
            {
                case JsonObject o when o.ContainsKey("$asset"):
                {
                    if (_assetNodes.TryGetValue(o, out var ids))
                    {
                        foreach (var id in ids)
                        {
                            Constrain(profile, path + "@value", Serialize(JsonValue.Create(id)));
                        }
                    }
                    else
                    {
                        Constrain(profile, path + "@value", "\0none");
                    }
                    profile.Covered.Add(path);
                    break;
                }
                case JsonObject o when o.TryGetPropertyValue("$blob", out var blobNode) && Text(blobNode) is { Length: > 1 } blobRef && blobRef[0] == '@':
                {
                    var values = new List<string>();
                    if (ResolveReferencePath(blobRef) is { } resolved)
                    {
                        var shas = _fileShas.TryGetValue(blobRef, out var known) ? known : LocalSha(resolved) is { } local ? [local] : [];
                        var name = Text(o["name"]) ?? Path.GetFileName(resolved);
                        foreach (var sha in shas)
                        {
                            values.Add(BlobKey(sha, name, o["focalPoint"]));
                        }
                    }
                    if (values.Count == 0)
                    {
                        Constrain(profile, path + "@blob", "\0none");
                    }
                    foreach (var value in values)
                    {
                        Constrain(profile, path + "@blob", value);
                    }
                    profile.Covered.Add(path);
                    break;
                }
                case JsonObject o when Text(o["$key"]) is { } key:
                    Constrain(profile, path + "@value", Serialize(JsonValue.Create(_idOfKey(key))));
                    profile.Covered.Add(path);
                    break;
                case JsonObject { Count: 1 } o when Text(o["$markdown"]) is { } markdown:
                {
                    var source = Source(markdown, html: false);
                    var parsed = source is null ? null : PlanMerge.ParseMarkdownDocument(source, _schema, _links);
                    if (parsed is null)
                    {
                        Constrain(profile, path + "@doc", "\0none", markdown: true);
                    }
                    else
                    {
                        var canonical = PlanMerge.Canonical(parsed)!;
                        profile.ParsedDocs[path] = canonical;
                        profile.MarkdownPaths.Add(path);
                        Constrain(profile, path + "@doc", Serialize(canonical, stripComponentKeys: true), markdown: true);
                        profile.Covered.Add(path);
                    }
                    break;
                }
                case JsonObject { Count: 1 } o when Text(o["$html"]) is { } html:
                {
                    var source = Source(html, html: true);
                    var parsed = source is null ? null : ParseHtmlDocument(source);
                    if (parsed is null)
                    {
                        Constrain(profile, path + "@docexact", "\0none");
                    }
                    else
                    {
                        var canonical = PlanMerge.Canonical(parsed)!;
                        Constrain(profile, path + "@docexact", Serialize(canonical));
                        profile.Covered.Add(path);
                    }
                    break;
                }
                case JsonObject o when o.Select(p => p.Key).Any(k => k.StartsWith('$')):
                    // A directive this CLI doesn't know: compare the value as written, never as a wildcard.
                    Constrain(profile, path + "@value", Serialize(o));
                    profile.Covered.Add(path);
                    break;
                case JsonObject o:
                    Constrain(profile, path + "@obj", "1");
                    foreach (var (name, value) in o)
                    {
                        if (name == "key")
                        {
                            continue;
                        }
                        BuildPlan(value, path + "/k:" + EscapePath(name), profile);
                    }
                    break;
                case JsonArray a:
                    Constrain(profile, path + "@arr", "1");
                    Constrain(profile, path + "@len", a.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    for (var i = 0; i < a.Count; i++)
                    {
                        BuildPlan(a[i], path + "/i:" + i.ToString(System.Globalization.CultureInfo.InvariantCulture), profile);
                    }
                    break;
                default:
                    Constrain(profile, path + "@value", Serialize(node));
                    break;
            }
        }

        private ActualProfile ActualOf(JsonNode node)
        {
            if (_actualCache.TryGetValue(node, out var cached))
            {
                return cached;
            }
            var profile = new ActualProfile();
            BuildActual(node, "", profile);
            _actualCache[node] = profile;
            return profile;
        }

        private void BuildActual(JsonNode? node, string path, ActualProfile profile)
        {
            switch (node)
            {
                case null:
                    profile.Lookup[path + "@value"] = "null";
                    profile.Entries.Add((path + "@value", "null", true));
                    break;
                case JsonValue:
                {
                    var raw = Serialize(node);
                    profile.Lookup[path + "@value"] = raw;
                    profile.Entries.Add((path + "@value", raw, PlanValues.IsEmpty(node)));
                    break;
                }
                case JsonObject o:
                {
                    profile.Lookup[path + "@obj"] = "1";
                    profile.Entries.Add((path + "@obj", "1", PlanValues.IsEmpty(o)));
                    if (o.Select(p => p.Key).Any(k => k.StartsWith('$')))
                    {
                        profile.Lookup[path + "@value"] = Serialize(o);
                    }
                    if (IsDoc(o))
                    {
                        var canonical = PlanMerge.Canonical(o)!;
                        profile.Lookup[path + "@doc"] = Serialize(canonical, stripComponentKeys: true);
                        profile.Lookup[path + "@docexact"] = Serialize(canonical);
                        profile.Docs[path] = canonical;
                    }
                    if (ActualBlobKey(o) is { } blob)
                    {
                        profile.Lookup[path + "@blob"] = blob;
                    }
                    foreach (var (name, value) in o)
                    {
                        if (name == "key")
                        {
                            continue;
                        }
                        BuildActual(value, path + "/k:" + EscapePath(name), profile);
                    }
                    break;
                }
                case JsonArray a:
                {
                    var empty = PlanValues.IsEmpty(a);
                    profile.Lookup[path + "@arr"] = "1";
                    profile.Entries.Add((path + "@arr", "1", empty));
                    var length = a.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    profile.Lookup[path + "@len"] = length;
                    profile.Entries.Add((path + "@len", length, empty));
                    for (var i = 0; i < a.Count; i++)
                    {
                        BuildActual(a[i], path + "/i:" + i.ToString(System.Globalization.CultureInfo.InvariantCulture), profile);
                    }
                    break;
                }
            }
        }

        private string? ActualBlobKey(JsonObject o)
        {
            if (o["$blob"] is JsonValue blob && blob.GetValueKind() == JsonValueKind.String
                && blob.GetValue<string>() is { Length: > 1 } reference && reference[0] == '@')
            {
                if (ResolveReferencePath(reference) is not { } resolved || LocalSha(resolved) is not { } sha)
                {
                    return null;
                }
                return BlobKey(sha, Text(o["name"]) ?? Path.GetFileName(resolved), o["focalPoint"]);
            }
            if (o["sha256"] is JsonValue shaValue && shaValue.GetValueKind() == JsonValueKind.String
                && shaValue.GetValue<string>() is { Length: 64 } text && text.All(char.IsAsciiHexDigit))
            {
                return BlobKey(text.ToLowerInvariant(), Text(o["name"]) ?? "", o["focalPoint"]);
            }
            return null;
        }

        private string? ResolveReferencePath(string reference)
        {
            try
            {
                var path = PlanFile.ResolveReference(reference, _folder, _display);
                return File.Exists(path) ? path : null;
            }
            catch (CliProblemException)
            {
                return null;
            }
        }

        private string? LocalSha(string path)
        {
            if (_localShas.TryGetValue(path, out var known))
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
            return _localShas[path] = sha;
        }

        private string? Source(string value, bool html)
        {
            var key = (html, value);
            if (_sources.TryGetValue(key, out var cached))
            {
                return cached;
            }
            string? source;
            var file = html ? PlanFile.IsHtmlFileReference(value) : PlanFile.IsFileReference(value);
            if (!file)
            {
                source = value;
            }
            else
            {
                try
                {
                    var path = PlanFile.ResolveReference(value, _folder, _display);
                    source = File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8) : null;
                }
                catch (CliProblemException)
                {
                    source = null;
                }
            }
            return _sources[key] = source;
        }

        private static JsonObject? ParseHtmlDocument(string html)
        {
            HtmlResult parsed;
            try
            {
                parsed = Html.ToRichText(html);
            }
            catch (HtmlTooLargeException)
            {
                return null;
            }
            return parsed.Unsupported.Count == 0 ? parsed.Document : null;
        }

        private MatchQuality Quality(PlanProfile plan, ActualProfile actual)
        {
            foreach (var (path, constraint) in plan.Constraints)
            {
                if (!actual.Lookup.TryGetValue(path, out var value) || !constraint.Values.Contains(value))
                {
                    return MatchQuality.None;
                }
            }
            foreach (var path in plan.MarkdownPaths)
            {
                if (!actual.Docs.TryGetValue(path, out var actualDoc) || !MarkdownDocsEqual(plan.ParsedDocs[path], actualDoc))
                {
                    return MatchQuality.None;
                }
            }
            foreach (var (path, _, empty) in actual.Entries)
            {
                if (plan.Constraints.ContainsKey(path) || empty || IsCovered(path, plan.Covered))
                {
                    continue;
                }
                return MatchQuality.Partial;
            }
            return MatchQuality.Full;
        }

        /// <summary>Whether a parsed Markdown document equals a host document, allowing a directive without a key to take the key of the component in its place (as ReadsAs does).</summary>
        private static bool MarkdownDocsEqual(JsonNode? parsed, JsonNode? actual)
        {
            var pending = new Stack<(JsonNode? Parsed, JsonNode? Actual, int Mode)>();
            pending.Push((parsed, actual, 1));
            while (pending.TryPop(out var top))
            {
                var (p, a, mode) = top;
                if (mode == 1)
                {
                    // The document: compare its keys, and its content array item by item as components may take the host's key.
                    if (p is not JsonObject po || a is not JsonObject ao || po.Count != ao.Count)
                    {
                        return false;
                    }
                    foreach (var (key, value) in po)
                    {
                        if (!ao.TryGetPropertyValue(key, out var other))
                        {
                            return false;
                        }
                        if (key == "content" && value is JsonArray blocks && other is JsonArray current)
                        {
                            if (blocks.Count != current.Count)
                            {
                                return false;
                            }
                            for (var i = blocks.Count - 1; i >= 0; i--)
                            {
                                pending.Push((blocks[i], current[i], 2));
                            }
                        }
                        else
                        {
                            pending.Push((value, other, 0));
                        }
                    }
                    continue;
                }
                if (mode == 2)
                {
                    if (p is JsonObject component && a is JsonObject found
                        && component["type"] is JsonValue type && found["type"] is JsonValue foundType
                        && type.GetValueKind() == JsonValueKind.String && foundType.GetValueKind() == JsonValueKind.String
                        && type.GetValue<string>() == "component" && foundType.GetValue<string>() == "component"
                        && component["attrs"] is JsonObject attrs && found["attrs"] is JsonObject foundAttrs
                        && !attrs.ContainsKey("key") && attrs.ContainsKey("componentType") && foundAttrs.ContainsKey("componentType")
                        && string.Equals((string?)attrs["componentType"], (string?)foundAttrs["componentType"], StringComparison.Ordinal)
                        && component.Count == found.Count)
                    {
                        foreach (var (key, value) in component)
                        {
                            if (!found.TryGetPropertyValue(key, out var other))
                            {
                                return false;
                            }
                            pending.Push((value, other, key == "attrs" ? 3 : 0));
                        }
                        continue;
                    }
                    pending.Push((p, a, 0));
                    continue;
                }
                if (mode == 3)
                {
                    if (p is not JsonObject attrsObj || a is not JsonObject foundObj)
                    {
                        return false;
                    }
                    foreach (var (key, value) in attrsObj)
                    {
                        if (key == "key")
                        {
                            continue;
                        }
                        if (!foundObj.TryGetPropertyValue(key, out var other))
                        {
                            return false;
                        }
                        pending.Push((value, other, 0));
                    }
                    foreach (var (key, _) in foundObj)
                    {
                        if (key != "key" && !attrsObj.ContainsKey(key))
                        {
                            return false;
                        }
                    }
                    continue;
                }
                if (p is JsonObject pObj && a is JsonObject aObj)
                {
                    if (pObj.Count != aObj.Count)
                    {
                        return false;
                    }
                    foreach (var (key, value) in pObj)
                    {
                        if (!aObj.TryGetPropertyValue(key, out var other))
                        {
                            return false;
                        }
                        pending.Push((value, other, 0));
                    }
                }
                else if (p is JsonArray pArray && a is JsonArray aArray)
                {
                    if (pArray.Count != aArray.Count)
                    {
                        return false;
                    }
                    for (var i = 0; i < pArray.Count; i++)
                    {
                        pending.Push((pArray[i], aArray[i], 0));
                    }
                }
                else if (!JsonNode.DeepEquals(p, a))
                {
                    return false;
                }
            }
            return true;
        }

        public JsonNode?[] MatchArray(JsonArray? beforeArray, JsonArray nodes)
        {
            var before = beforeArray?.ToList() ?? [];
            var used = new bool[before.Count];
            var matched = new JsonNode?[nodes.Count];
            static string? ItemKey(JsonNode? item) => item switch
            {
                JsonObject o when (string?)o["key"] is { } key => key,
                JsonObject o when o["attrs"] is JsonObject attrs && (string?)attrs["key"] is { } richKey => richKey,
                _ => null,
            };
            // Items with a key match the plan's item with that key.
            for (var i = 0; i < nodes.Count; i++)
            {
                if (ItemKey(nodes[i]) is not { } key)
                {
                    continue;
                }
                for (var j = 0; j < before.Count; j++)
                {
                    if (!used[j] && ItemKey(before[j]) == key)
                    {
                        matched[i] = before[j];
                        used[j] = true;
                        break;
                    }
                }
            }

            var actualProfiles = new ActualProfile?[nodes.Count];
            for (var i = 0; i < nodes.Count; i++)
            {
                if (matched[i] is null && nodes[i] is not null)
                {
                    actualProfiles[i] = ActualOf(nodes[i]!);
                }
            }
            var planProfiles = new PlanProfile?[before.Count];
            PlanProfile PlanAt(int j) => planProfiles[j] ??= PlanOf(before[j]);
            MatchQuality Check(int j, int i)
            {
                if (used[j] || ItemKey(before[j]) is not null || matched[i] is not null || actualProfiles[i] is null)
                {
                    return MatchQuality.None;
                }
                return Quality(PlanAt(j), actualProfiles[i]!);
            }

            // Full matches at the same place first, then full matches anywhere, before any partial match and before places
            // are given out. A candidate at the same place wins among equal ones.
            for (var i = 0; i < nodes.Count; i++)
            {
                if (matched[i] is null && actualProfiles[i] is not null && i < before.Count && Check(i, i) == MatchQuality.Full)
                {
                    matched[i] = before[i];
                    used[i] = true;
                }
            }

            // Index the exported items by their path/hash pairs once, so a plan item only checks the items its own fields name.
            var index = new Dictionary<(string Path, string Value), List<int>>();
            for (var i = 0; i < nodes.Count; i++)
            {
                if (actualProfiles[i] is not { } profile)
                {
                    continue;
                }
                foreach (var (path, value) in profile.Lookup)
                {
                    var key = (path, value);
                    if (!index.TryGetValue(key, out var list))
                    {
                        index[key] = list = [];
                    }
                    list.Add(i);
                }
            }
            List<int>? Bucket(string path, Constraint constraint)
            {
                if (constraint.Values.Count == 0)
                {
                    return [];
                }
                if (constraint.Values.Count == 1)
                {
                    return index.TryGetValue((path, constraint.Values.First()), out var single) ? single : [];
                }
                var found = new HashSet<int>();
                foreach (var value in constraint.Values)
                {
                    if (index.TryGetValue((path, value), out var list))
                    {
                        found.UnionWith(list);
                    }
                }
                return [.. found.Order()];
            }
            var candidates = new List<int>?[before.Count];
            var actualCandidates = new List<int>?[nodes.Count];
            for (var j = 0; j < before.Count; j++)
            {
                if (used[j] || ItemKey(before[j]) is not null)
                {
                    continue;
                }
                var profile = PlanAt(j);
                List<int>? best = null;
                foreach (var (path, constraint) in profile.Constraints)
                {
                    var bucket = Bucket(path, constraint);
                    if (bucket is null || bucket.Count == 0)
                    {
                        best = [];
                        break;
                    }
                    if (best is null || bucket.Count < best.Count)
                    {
                        best = bucket;
                        if (best.Count == 1)
                        {
                            break;
                        }
                    }
                }
                candidates[j] = best ?? [];
                foreach (var i in best ?? [])
                {
                    if (matched[i] is null && actualProfiles[i] is not null)
                    {
                        (actualCandidates[i] ??= []).Add(j);
                    }
                }
            }

            MatchQuality? Match(int j, int i)
            {
                if (used[j] || matched[i] is not null || actualProfiles[i] is null || ItemKey(before[j]) is not null)
                {
                    return null;
                }
                return Quality(PlanAt(j), actualProfiles[i]!);
            }
            // Full matches for all remaining items before any partial match.
            for (var i = 0; i < nodes.Count; i++)
            {
                if (matched[i] is not null || actualProfiles[i] is null)
                {
                    continue;
                }
                foreach (var j in actualCandidates[i] ?? [])
                {
                    if (Match(j, i) == MatchQuality.Full)
                    {
                        matched[i] = before[j];
                        used[j] = true;
                        break;
                    }
                }
            }
            // Partial matches, preferring the same place among equal candidates.
            for (var i = 0; i < nodes.Count; i++)
            {
                if (matched[i] is null && actualProfiles[i] is not null && i < before.Count && Match(i, i) is not null)
                {
                    matched[i] = before[i];
                    used[i] = true;
                }
            }
            for (var i = 0; i < nodes.Count; i++)
            {
                if (matched[i] is not null || actualProfiles[i] is null)
                {
                    continue;
                }
                foreach (var j in actualCandidates[i] ?? [])
                {
                    if (Match(j, i) is not null)
                    {
                        matched[i] = before[j];
                        used[j] = true;
                        break;
                    }
                }
            }
            // Place last: an unmatched item may take the keyless plan item at its place, if that one is still free.
            for (var i = 0; i < nodes.Count; i++)
            {
                if (matched[i] is null && nodes[i] is not null && i < before.Count && !used[i] && ItemKey(before[i]) is null)
                {
                    matched[i] = before[i];
                    used[i] = true;
                }
            }
            return matched;
        }
    }

    /// <summary>
    /// A rich-text document as Markdown when it reads back as the same document (internal links as <c>aronia:</c> refs, a
    /// directive's body in its component type's first rich-text field), else null.
    /// </summary>
    internal static string? ToMarkdown(JsonObject doc, SchemaManifest schema, PlanLinks? links = null)
    {
        string markdown;
        try
        {
            markdown = MarkdownWriter.Write(doc, new MarkdownWriteOptions { InternalLinksAsRefs = true, KeyOf = links?.KeyOf });
        }
        catch (MarkdownTooLargeException)
        {
            return null;
        }
        return ReadsAs(markdown, doc, schema, links) ? markdown : null;
    }

    /// <summary>
    /// Whether a written-again value says what the plan's value said: objects compared by key with a missing key, null,
    /// false, "" and an empty list or object (or one of only those, as a component's <c>{ sys: { ref: null } }</c>) all
    /// the same, lists item by item, and the plan's <c>$markdown</c> (inline, or a file) equal to a document it reads as.
    /// </summary>
    internal static bool Equivalent(JsonNode? written, JsonNode? plan, SchemaManifest schema, string folder, string display, PlanLinks? links = null)
    {
        if (PlanValues.IsEmpty(written) && PlanValues.IsEmpty(plan))
        {
            return true;
        }
        switch (written, plan)
        {
            case (JsonObject doc, JsonObject { Count: 1 } markdown) when Text(doc["type"]) == "doc" && Text(markdown["$markdown"]) is { } source:
                if (PlanFile.IsFileReference(source))
                {
                    var path = PlanFile.ResolveReference(source, folder, display);
                    return File.Exists(path) && ReadsAs(File.ReadAllText(path), doc, schema, links);
                }
                return ReadsAs(source, doc, schema, links);
            case (JsonObject value, JsonObject { Count: 1 } html) when Text(html["$html"]) is { } htmlSource
                && (Text(value["$markdown"]) is not null || Text(value["type"]) == "doc"):
            {
                if (PlanFile.IsHtmlFileReference(htmlSource))
                {
                    var path = PlanFile.ResolveReference(htmlSource, folder, display);
                    return File.Exists(path) && ReadsHtmlAs(File.ReadAllText(path), value, schema, links);
                }
                return ReadsHtmlAs(htmlSource, value, schema, links);
            }
            case (JsonObject a, JsonObject b):
                return a.Select(p => p.Key).Union(b.Select(p => p.Key)).All(key => Equivalent(a[key], b[key], schema, folder, display, links));
            case (JsonArray a, JsonArray b):
                return a.Count == b.Count && a.Zip(b).All(p => Equivalent(p.First, p.Second, schema, folder, display, links));
            default:
                return JsonNode.DeepEquals(written, plan);
        }
    }

    /// <summary>
    /// Parses Markdown into the document the host's normaliser makes of it (its directive bodies moved into their
    /// component type's first rich-text field), or null when it has unsupported constructs or too large.
    /// </summary>
    internal static JsonObject? ParseMarkdownDocument(string markdown, SchemaManifest schema, PlanLinks? links = null)
    {
        MarkdownResult parsed;
        try
        {
            parsed = Markdown.ToRichText(markdown, keys: links is null ? null : key => links.IdOf(key));
        }
        catch (MarkdownTooLargeException)
        {
            return null;
        }
        if (parsed.Unsupported.Count > 0)
        {
            return null;
        }
        foreach (var node in (parsed.Document["content"] as JsonArray ?? []).OfType<JsonObject>().Where(n => (string?)n["type"] == "component"))
        {
            var attrs = (JsonObject)node["attrs"]!;
            if (attrs["body"] is not { } body)
            {
                continue;
            }
            var type = schema.Types.FirstOrDefault(t => t.Key == (string?)attrs["componentType"]);
            if (type?.Fields.FirstOrDefault(f => f.Kind == "richText") is not { } target || attrs["fields"] is not JsonObject fields || fields.ContainsKey(target.Key))
            {
                return null;
            }
            attrs.Remove("body");
            fields[target.Key] = body;
        }
        return parsed.Document;
    }

    /// <summary>Whether Markdown reads back as the document (nothing it can't express, the same nodes).</summary>
    internal static bool ReadsAs(string markdown, JsonObject doc, SchemaManifest schema, PlanLinks? links = null)
    {
        if (ParseMarkdownDocument(markdown, schema, links) is not { } parsed)
        {
            return false;
        }
        // A directive without a key keeps the key of the component in its place when it's written (03), so it says the same.
        if (parsed["content"] is JsonArray blocks && doc["content"] is JsonArray current)
        {
            for (var i = 0; i < blocks.Count && i < current.Count; i++)
            {
                if (blocks[i]?["attrs"] is JsonObject attrs && (string?)blocks[i]!["type"] == "component" && !attrs.ContainsKey("key")
                    && current[i] is JsonObject { } other && (string?)other["type"] == "component" && other["attrs"] is JsonObject otherAttrs
                    && (string?)otherAttrs["componentType"] == (string?)attrs["componentType"])
                {
                    attrs["key"] = otherAttrs["key"]?.DeepClone();
                }
            }
        }
        return JsonNode.DeepEquals(Canonical(doc), Canonical(parsed));
    }

    /// <summary>Whether HTML (or the written Markdown of the same document) reads back as the document (no unsupported constructs, the same nodes).</summary>
    internal static bool ReadsHtmlAs(string html, JsonObject written, SchemaManifest schema, PlanLinks? links = null)
    {
        HtmlResult parsed;
        try
        {
            parsed = Html.ToRichText(html);
        }
        catch (HtmlTooLargeException)
        {
            return false;
        }
        if (parsed.Unsupported.Count > 0)
        {
            return false;
        }
        var writtenDoc = written;
        if (Text(written["$markdown"]) is { } markdown)
        {
            MarkdownResult md;
            try
            {
                md = Markdown.ToRichText(markdown, keys: links is null ? null : key => links.IdOf(key));
            }
            catch (MarkdownTooLargeException)
            {
                return false;
            }
            if (md.Unsupported.Count > 0)
            {
                return false;
            }
            writtenDoc = md.Document;
        }
        return JsonNode.DeepEquals(Canonical(writtenDoc), Canonical(parsed.Document));
    }

    /// <summary>A document with each internal link's reference as its id, for comparing a read document with a parsed one.</summary>
    private static JsonNode? Canonical(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject o when (string?)o["type"] == "link" && o["attrs"] is JsonObject attrs && (string?)attrs["kind"] == "internal":
            {
                // A box's url is the server's resolved address; the parsed document has none, and it isn't content.
                var reference = attrs["ref"] is JsonObject r ? (string?)r["id"] : (string?)attrs["ref"];
                var copy = new JsonObject(attrs.Where(p => p.Key != "url")
                    .Select(p => KeyValuePair.Create(p.Key, p.Key == "ref" ? JsonValue.Create(reference?.ToLowerInvariant()) : p.Value?.DeepClone())));
                return new JsonObject(o.Select(p => KeyValuePair.Create(p.Key, p.Key == "attrs" ? copy : p.Value?.DeepClone())));
            }
            case JsonObject o:
                return new JsonObject(o.Select(p => KeyValuePair.Create(p.Key, Canonical(p.Value))));
            case JsonArray a:
                return new JsonArray([.. a.Select(Canonical)]);
            default:
                return node?.DeepClone();
        }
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
