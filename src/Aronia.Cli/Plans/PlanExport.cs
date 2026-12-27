using System.Text.Json.Nodes;
using Aronia.Cli.Commands;
using Aronia.Cli.Host;
using Aronia.Cli.Manifest;

namespace Aronia.Cli.Plans;

/// <summary>
/// <c>aronia export</c>: entries as a plan (docs/spec/08-agents.md#plans) built from <c>entries.find</c> and
/// <c>entries.get</c>: a <c>create</c> step per entry by id (its own visibility, and its default locale's fields), a <c>set</c> step per other
/// locale (its localized fields), references as ids. Other entries come first, referenced ones before the entries that
/// refer to them where the references allow it; then the tree pages, parents before children and siblings in the
/// tree's order (published or not), which is the order a plan places the pages it creates in. A reference to an entry a later step creates
/// is fine: a plan creates its entries before its first step. A published asset's file is saved beside the plan
/// (<c>files/</c>) and named with <c>{ "$blob": "@files/…" }</c>.
/// </summary>
internal static class PlanExport
{
    public static async Task<JsonObject> BuildAsync(Connection connection, IReadOnlyList<string> refs, IReadOnlyList<string> types, string? site, bool withRefs, string folder,
        bool publishedAt, CancellationToken ct, FileBatch? files = null)
    {
        var export = await CollectAsync(connection, refs, types, site, withRefs, folder, null, publishedAt, ct, files).ConfigureAwait(false);
        var steps = export.Order.SelectMany(id => export.Entries[id].Steps).ToList();
        var plan = new JsonObject
        {
            ["version"] = 1,
            ["changeset"] = new JsonObject { ["title"] = $"Import from {connection.Name}" },
            ["steps"] = new JsonArray([.. steps.Select(s => (JsonNode)s)]),
            ["publish"] = false,
        };
        var reads = export.Entries.Where(p => p.Value.Read is not null).ToDictionary(p => p.Key, p => p.Value.Read!, StringComparer.OrdinalIgnoreCase);
        await CheckTranslationsAsync(connection, export.Schema, steps, reads).ConfigureAwait(false);
        return plan;
    }

    /// <summary>
    /// Warns once for each locale the host has a variant in (of an entry in <paramref name="reads"/>) that the plan's
    /// final <paramref name="steps"/> don't make: a create step in that locale (its own, else the site's default), for an
    /// image that <c>$asset</c> values make the first such value's locale, or a step or <c>$asset</c> in that locale
    /// writing a localized field a value that differs from its default. One check serves entries and images, with and
    /// without <c>--into</c>.
    /// </summary>
    internal static async Task CheckTranslationsAsync(Connection connection, SchemaManifest schema, IReadOnlyList<JsonObject> steps,
        IReadOnlyDictionary<string, JsonObject> reads, Func<string, string>? idOfKey = null, Func<JsonNode, Task<IReadOnlyList<string>>>? assetIds = null,
        PlanValueMapper? mapper = null)
    {
        var occurrences = new Dictionary<string, List<TranslationOccurrence>>(StringComparer.OrdinalIgnoreCase);
        void Add(string target, TranslationOccurrence occurrence)
        {
            if (!occurrences.TryGetValue(target, out var list))
            {
                occurrences[target] = list = [];
            }
            list.Add(occurrence);
        }
        string? TargetId(JsonNode? target) => target switch
        {
            JsonObject o when Text(o["$key"]) is { } key => idOfKey?.Invoke(key) is { } id ? NormId(id) : null,
            JsonObject o when Text(o["id"]) is { } id => NormId(id),
            JsonValue v when v.GetValueKind() == System.Text.Json.JsonValueKind.String => NormId(v.GetValue<string>()),
            _ => null,
        };
        foreach (var step in steps)
        {
            var fields = step["fields"] as JsonObject;
            var stepLocale = Text(step["locale"]);
            if (step["create"] is not null)
            {
                var id = Text(step["id"]) is { } explicitId ? NormId(explicitId)
                    : Text(step["key"]) is { } key && idOfKey is not null ? NormId(idOfKey(key)) : null;
                if (id is not null)
                {
                    Add(id, new TranslationOccurrence(step, fields ?? new JsonObject(), stepLocale, Create: true, Asset: false));
                }
            }
            if (step["set"] is not null && TargetId(step["set"]) is { } setTarget)
            {
                Add(setTarget, new TranslationOccurrence(step, fields ?? new JsonObject(), stepLocale, Create: false, Asset: false));
            }
            if (fields is null)
            {
                continue;
            }
            foreach (var node in AssetNodes(fields))
            {
                var ids = assetIds is null ? [] : await assetIds(node).ConfigureAwait(false);
                foreach (var raw in ids)
                {
                    Add(NormId(raw), new TranslationOccurrence(step, node, stepLocale, Create: false, Asset: true));
                }
            }
        }

        var warned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (rawId, read) in reads)
        {
            var id = NormId(rawId);
            if (!occurrences.TryGetValue(id, out var list) || list.Count == 0)
            {
                continue;
            }
            var type = schema.Types.FirstOrDefault(t => t.Key == Text(read["type"]));
            if (type is null)
            {
                continue;
            }
            var computed = (type.Computed ?? []).Select(c => c.Key).ToHashSet(StringComparer.Ordinal);
            var localized = type.Fields.Where(f => f.Localized && !computed.Contains(f.Key)).ToList();
            if (localized.Count == 0)
            {
                continue;
            }
            var hostLocales = read["sys"]?["locales"] is JsonArray locales
                ? locales.Select(l => Text(l)).OfType<string>().ToList()
                : Text(read["locale"]) is { } only ? [only] : [];
            if (hostLocales.Count == 0)
            {
                continue;
            }
            var create = list.FirstOrDefault(o => o.Create);
            var site = create is not null && Text(create.Step["site"]) is { } createSite ? createSite : Text(read["sys"]?["site"]);
            var defaultLocale = PlanWriters.DefaultLocale(schema, site);
            var types = new PlanWriters(schema, type, defaultLocale);
            bool IsDefault(ManifestField field, JsonNode? value) =>
                mapper is not null ? mapper.IsDefault(value, field) : PlainIsDefault(field, value);
            // Of a file's $asset values, only the last one that sets a field in a locale writes it to an image that exists.
            // The first one may make the image with all it says, but only in its own locale, which counts below anyway.
            var lastAsset = new Dictionary<(string Key, string? Locale), TranslationOccurrence>();
            string Canonical(PlanWriters.Key key) => key.Field.Key + (key.Path ?? "");
            foreach (var occurrence in list.Where(o => o.Asset))
            {
                foreach (var key in occurrence.Fields.Where(p => p.Key is not ("$asset" or "type")).Select(p => types.ReadKey(p.Key)).OfType<PlanWriters.Key>())
                {
                    lastAsset[(Canonical(key), types.Locale(key, occurrence.StepLocale))] = occurrence;
                }
            }
            bool WritesNonDefault(TranslationOccurrence occurrence, string locale)
            {
                var writer = new PlanWriters.Writer(occurrence.Fields, occurrence.StepLocale,
                    occurrence.Asset ? "asset" : occurrence.Create ? "create" : "set", Directives: occurrence.Asset);
                foreach (var field in localized)
                {
                    if (!string.Equals(types.Locale(field, occurrence.StepLocale), locale, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    if (types.WritesNonDefault(writer, field, value => IsDefault(field, value),
                        key => !occurrence.Asset || ReferenceEquals(lastAsset[(Canonical(key), types.Locale(key, occurrence.StepLocale))], occurrence)))
                    {
                        return true;
                    }
                }
                return false;
            }
            var createLocale = create is null ? null : types.LocaleOf(create.StepLocale);
            var firstAssetLocale = list.FirstOrDefault(o => o.Asset) is { } firstAsset ? types.LocaleOf(firstAsset.StepLocale) : null;
            foreach (var locale in hostLocales)
            {
                var made = (createLocale is not null && string.Equals(createLocale, locale, StringComparison.OrdinalIgnoreCase))
                    || (create is null && firstAssetLocale is not null && string.Equals(firstAssetLocale, locale, StringComparison.OrdinalIgnoreCase))
                    || list.Any(o => string.Equals(types.LocaleOf(o.StepLocale), locale, StringComparison.OrdinalIgnoreCase) && WritesNonDefault(o, locale));
                if (!made && warned.Add(id + "\0" + locale))
                {
                    var kind = type.Kind == "asset" ? "asset" : "entry";
                    connection.Output.Warnings.Add($"The {kind} {id} has a '{locale}' translation that the plan doesn't make.");
                }
            }
        }

        static string NormId(string id) => Guid.TryParse(id, out var guid) ? guid.ToString() : id.ToLowerInvariant();
        static bool PlainIsDefault(ManifestField field, JsonNode? value) => (value is null && field.Kind == "richText") || PlainEqual(value, PlanValues.Fill(field));
        static bool PlainEqual(JsonNode? a, JsonNode? b)
        {
            static bool IsNull(JsonNode? n) => n is null || n is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.Null;
            if (IsNull(a) || IsNull(b))
            {
                return (IsNull(a) && (IsNull(b) || b is JsonArray { Count: 0 })) || (IsNull(b) && a is JsonArray { Count: 0 });
            }
            if (a is JsonObject ao && b is JsonObject bo)
            {
                foreach (var (name, value) in ao)
                {
                    if (!bo.TryGetPropertyValue(name, out var other) ? !IsNull(value) : !PlainEqual(value, other))
                    {
                        return false;
                    }
                }
                foreach (var (name, value) in bo)
                {
                    if (!IsNull(value) && !ao.ContainsKey(name))
                    {
                        return false;
                    }
                }
                return true;
            }
            if (a is JsonArray aa && b is JsonArray ba)
            {
                return aa.Count == ba.Count && Enumerable.Range(0, aa.Count).All(i => PlainEqual(aa[i], ba[i]));
            }
            return JsonNode.DeepEquals(a, b);
        }
        static IEnumerable<JsonObject> AssetNodes(JsonNode? node)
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
    }

    private sealed record TranslationOccurrence(JsonObject Step, JsonObject Fields, string? StepLocale, bool Create, bool Asset);

    /// <summary>
    /// The entries to export, each with its steps (a <c>create</c> step by id and a <c>set</c> step per other locale),
    /// in plan order, and the nodes in their values that stand for a reference (an id string), so a caller may write them
    /// otherwise (<see cref="PlanMerge"/>). Entries in <paramref name="skip"/> are left out. With
    /// <paramref name="publishedAt"/>, a published entry's create step gives the time it was first published
    /// (<c>publishedAt</c>), which applying it elsewhere keeps (it needs <c>content.backdate</c> there).
    /// </summary>
    public static async Task<Export> CollectAsync(Connection connection, IReadOnlyList<string> refs, IReadOnlyList<string> types, string? site, bool withRefs, string folder,
        IReadOnlySet<string>? skip, bool publishedAt, CancellationToken ct, FileBatch? files = null, IReadOnlyDictionary<string, JsonObject>? originals = null, string? display = null)
    {
        var schema = await FieldValues.SchemaAsync(connection, ct).ConfigureAwait(false);
        var queue = new Queue<string>();
        var queued = new HashSet<string>(StringComparer.Ordinal);
        void Enqueue(string value)
        {
            if (queued.Add(value))
            {
                queue.Enqueue(value);
            }
        }
        if (refs.Count == 0)
        {
            foreach (var id in await FindAsync(connection, types, site, ct).ConfigureAwait(false))
            {
                Enqueue(id);
            }
        }
        else
        {
            foreach (var reference in refs)
            {
                Enqueue(reference);
            }
        }
        var exported = new Dictionary<string, Exported>(StringComparer.OrdinalIgnoreCase);
        var skipped = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var referenceNodes = new HashSet<JsonNode>(ReferenceEqualityComparer.Instance);
        var order = new List<string>();
        while (queue.Count > 0)
        {
            var asked = queue.Dequeue();
            // A skipped asset made by the plan is named by its id from entries.find, and needn't be read.
            if (skip?.Contains(asked) == true)
            {
                skipped.Add(asked);
                continue;
            }
            var first = (await Exec.RunAsync(connection, "entries.get", new JsonObject { ["entry"] = asked }, new ExecOptions(), ct).ConfigureAwait(false)).Data!;
            // A path or URL resolves to the page's id: the same page named twice, or as several, comes out once.
            var id = (string)first["id"]!;
            if (exported.ContainsKey(id))
            {
                continue;
            }
            if (skip?.Contains(id) == true)
            {
                skipped.Add(id);
                continue;
            }
            var type = FieldValues.Type(schema, (string)first["type"]!);
            first = await ReadExistingLocaleAsync(connection, id, first, type, schema, ct).ConfigureAwait(false);
            var computed = (type.Computed ?? []).Select(f => f.Key).ToHashSet(StringComparer.Ordinal);
            var references = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var create = new JsonObject { ["create"] = type.Key, ["id"] = (string?)first["id"] };
            string? parentId = null;
            if ((string?)first["sys"]?["site"] is { } entrySite)
            {
                create["site"] = entrySite;
            }
            if ((string?)first["sys"]?["parent"] is { } parent)
            {
                create["parent"] = parent;
                parentId = parent;
            }
            if ((string?)first["locale"] is { } locale)
            {
                create["locale"] = locale;
            }
            // Its own visibility (not what it inherits), as the shared draft has it: a create step takes it.
            var visibility = OwnVisibility(connection, first);
            if (visibility is { } own && !IsPublic(own))
            {
                create["visibility"] = own.DeepClone();
            }
            // When the entry first published: the earliest of its locales' (each variant's own first publish; the entry's first
            // publish published one of them), filled in below once every locale is read.
            var firstPublished = new List<string>();
            void FirstPublished(JsonNode read)
            {
                if ((string?)read["sys"]?["firstPublishedAt"] is { } at)
                {
                    firstPublished.Add(at);
                }
            }
            if (publishedAt)
            {
                FirstPublished(first);
                create["publishedAt"] = null;
            }
            create["fields"] = Fields(first["fields"] as JsonObject, schema, type, computed, null, references, referenceNodes);
            // A plain export saves the file; export --into leaves the stored blob for the merge, which downloads a file
            // only when it writes a new blob.
            if (originals is null && type.Kind == "asset" && create["fields"]?["blob"] is JsonObject blob && (string?)blob["sha256"] is { Length: 64 })
            {
                create["fields"]!["blob"] = await ExportBlobAsync(connection, first.AsObject(), folder, ct, files).ConfigureAwait(false);
            }
            var steps = new List<JsonObject> { create };
            foreach (var other in first["sys"]?["locales"]?.AsArray().Select(l => (string?)l).Where(l => l is not null && l != (string?)first["locale"]) ?? [])
            {
                var read = (await Exec.RunAsync(connection, "entries.get", new JsonObject { ["entry"] = id, ["locale"] = other }, new ExecOptions(), ct).ConfigureAwait(false)).Data!;
                if (publishedAt)
                {
                    FirstPublished(read);
                }
                var localized = type.Fields.Where(f => f.Localized).Select(f => f.Key).ToHashSet(StringComparer.Ordinal);
                var localeFields = Fields(read["fields"] as JsonObject, schema, type, computed, localized, references, referenceNodes);
                steps.Add(new JsonObject { ["set"] = (string?)first["id"], ["locale"] = other, ["fields"] = localeFields });
            }
            if (publishedAt && firstPublished.Count > 0)
            {
                create["publishedAt"] = firstPublished.MinBy(at => DateTimeOffset.Parse(at, System.Globalization.CultureInfo.InvariantCulture));
            }
            else
            {
                create.Remove("publishedAt");
            }
            exported[id] = new Exported(steps, references, parentId, (string?)first["sys"]?["site"], type.IsTreePage, type, visibility is not null, first.AsObject());
            order.Add(id);
            if (withRefs)
            {
                foreach (var reference in parentId is null ? references : references.Append(parentId))
                {
                    Enqueue(reference);
                }
            }
        }

        // Entries that aren't tree pages first, referenced ones before the entries that refer to them where the references
        // allow it (a cycle is fine: a plan creates its entries before its first step), then the tree pages in tree order.
        var sorted = new List<string>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Both walks keep their own stack: content says how long a chain of references, or a tree, is.
        var visiting = new Stack<(string Id, IEnumerator<string> References)>();
        void Visit(string id)
        {
            if (visited.Add(id))
            {
                visiting.Push((id, exported[id].References.Where(r => exported.TryGetValue(r, out var e) && !e.Tree).GetEnumerator()));
            }
        }
        foreach (var id in order.Where(id => !exported[id].Tree))
        {
            Visit(id);
            while (visiting.TryPeek(out var top))
            {
                if (top.References.MoveNext())
                {
                    Visit(top.References.Current);
                }
                else
                {
                    sorted.Add(visiting.Pop().Id);
                }
            }
        }
        var trees = order.Where(id => exported[id].Tree).ToList();
        var children = trees.GroupBy(id => exported[id].Parent is { } p && exported.ContainsKey(p) ? p : "", StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        foreach (var (parent, siblings) in children.Where(c => c.Value.Count > 1).ToList())
        {
            children[parent] = await TreeOrderAsync(connection, parent.Length == 0 ? null : parent, exported[siblings[0]].Site, siblings, ct).ConfigureAwait(false);
        }
        var places = new Stack<string>(Enumerable.Reverse(children.GetValueOrDefault("") ?? []));
        while (places.TryPop(out var id))
        {
            sorted.Add(id);
            foreach (var child in Enumerable.Reverse(children.GetValueOrDefault(id) ?? []))
            {
                places.Push(child);
            }
        }
        return new Export(sorted, exported, skipped, referenceNodes, schema);
    }

    /// <summary>
    /// The entry read in the locale its create step is written in: the locale read, or, for a localized entry that has no
    /// variant in the default locale there, the first of its locales that it does have (in its site's order).
    /// </summary>
    internal static async Task<JsonNode> ReadExistingLocaleAsync(Connection connection, string id, JsonNode read, ManifestType type, SchemaManifest schema, CancellationToken ct)
    {
        if (!type.Fields.Any(f => f.Localized) || read["sys"]?["locales"] is not JsonArray listed || listed.Count == 0)
        {
            return read;
        }
        var locales = listed.Select(l => (string?)l).Where(l => l is not null).Select(l => l!).ToList();
        if ((string?)read["locale"] is { } current && locales.Contains(current, StringComparer.Ordinal))
        {
            return read;
        }
        var site = (string?)read["sys"]?["site"] is { } siteId ? schema.Sites.FirstOrDefault(s => s.Id == siteId) : null;
        var chosen = site?.Locales.FirstOrDefault(locales.Contains) ?? locales[0];
        return (await Exec.RunAsync(connection, "entries.get", new JsonObject { ["entry"] = id, ["locale"] = chosen }, new ExecOptions(), ct).ConfigureAwait(false)).Data!;
    }

    /// <summary>The entry's own visibility as <c>entries.get</c> gives it (<c>sys.visibility</c>), or null, with a warning, when it gives none.</summary>
    internal static JsonArray? OwnVisibility(Connection connection, JsonNode read)
    {
        if (read["sys"]?["visibility"] is JsonArray names)
        {
            return names;
        }
        connection.Output.Warnings.Add($"The host didn't say the visibility of {read["id"]}, so the plan doesn't either.");
        return null;
    }

    internal static bool IsPublic(JsonArray visibility) => visibility is [JsonValue only] && (string?)only == "public";

    /// <summary>Siblings in the tree's order (<see cref="SiblingsAsync"/>), those the tree doesn't list after them in the order given.</summary>
    internal static async Task<List<string>> TreeOrderAsync(Connection connection, string? parent, string? site, List<string> siblings, CancellationToken ct)
    {
        var rank = (await SiblingsAsync(connection, parent, site, ct).ConfigureAwait(false)).Select((id, i) => (id, i))
            .ToDictionary(p => p.id, p => p.i, StringComparer.OrdinalIgnoreCase);
        return [.. siblings.Select((id, i) => (id, i)).OrderBy(p => rank.TryGetValue(p.id, out var r) ? r : int.MaxValue).ThenBy(p => p.i).Select(p => p.id)];
    }

    /// <summary>
    /// The pages under a parent (or the site's top-level pages) in the order the shared tree has them, published or not
    /// (<c>sites.tree</c>); none when the host has no such tree.
    /// </summary>
    internal static async Task<List<string>> SiblingsAsync(Connection connection, string? parent, string? site, CancellationToken ct)
    {
        var siblings = new List<string>();
        if (site is null)
        {
            return siblings;
        }
        var depth = parent is null ? 0 : 1;
        try
        {
            string? cursor = null;
            do
            {
                var input = new JsonObject { ["site"] = site, ["depth"] = depth, ["limit"] = 200 };
                ContentCommands.Put(input, "root", parent);
                ContentCommands.Put(input, "cursor", cursor);
                var page = (await Exec.RunAsync(connection, "sites.tree", input, new ExecOptions(), ct).ConfigureAwait(false)).Data;
                siblings.AddRange(page?["items"]?.AsArray().Where(i => (int?)i?["depth"] == depth).Select(i => (string)i!["id"]!) ?? []);
                cursor = (string?)page?["next"];
            }
            while (cursor is not null);
        }
        catch (CliProblemException e) when (e.Problem.Code == "not_found")
        {
            siblings.Clear();
        }
        return siblings;
    }

    /// <summary>
    /// An exported entry: its steps, the entries it refers to, its parent and site, whether it is a tree page, its type, and
    /// whether the host said its visibility.
    /// </summary>
    internal sealed record Exported(List<JsonObject> Steps, HashSet<string> References, string? Parent, string? Site, bool Tree, Manifest.ManifestType Type, bool KnowsVisibility, JsonObject? Read = null);

    /// <summary>What <see cref="CollectAsync"/> found: the entries in plan order, each one's steps, those the selection found but left out (<c>skip</c>), the reference nodes in their values, and the schema.</summary>
    internal sealed record Export(List<string> Order, Dictionary<string, Exported> Entries, HashSet<string> Skipped, HashSet<JsonNode> ReferenceNodes, Manifest.SchemaManifest Schema);

    /// <summary>A file's name as one part of a path here: the host's name for it, without what would lead to another folder or that a plan's file reference refuses.</summary>
    internal static string LocalName(string name) =>
        string.Concat(name.Select(c => c is '/' or '\\' or ':' || char.IsControl(c) ? '-' : c)) is { Length: > 0 } safe ? safe : "file";

    /// <summary>
    /// The exported blob value of an asset's entry: the file beside the plan when the host serves it, else the blob's
    /// sha256 and a warning saying why the file wasn't exported.
    /// </summary>
    internal static async Task<JsonObject> ExportBlobAsync(Connection connection, JsonObject first, string folder, CancellationToken ct, FileBatch? files = null)
    {
        var blob = (JsonObject)first["fields"]!["blob"]!;
        var sha = (string)blob["sha256"]!;
        var name = (string?)blob["name"] ?? "file";
        var file = $"files/{sha[..8]}-{LocalName(name)}";
        var restricted = IsRestricted(first);
        var download = await DownloadFileAsync(connection, (string)first["id"]!, name, sha, Path.Combine(folder, file), ct, signedIn: restricted, files).ConfigureAwait(false);
        var status = (string?)first["sys"]?["status"];
        if (!download.Saved && !restricted && status != "unpublished")
        {
            // The Query API serves the file as published; a file changed in the shared draft (or not published yet, though
            // the entry is) comes from the Authoring API, which serves an uploaded blob by its SHA-256.
            download = await DownloadFileAsync(connection, (string)first["id"]!, name, sha, Path.Combine(folder, file), ct, signedIn: true, files).ConfigureAwait(false);
        }
        if (download.Saved)
        {
            return new JsonObject { ["$blob"] = "@" + file, ["name"] = name, ["focalPoint"] = blob["focalPoint"]?.DeepClone() };
        }
        var problem = download.Problem;
        var why = status == "unpublished"
            ? $"The asset {first["id"]} isn't published, so its file wasn't exported"
            : problem is { Code: "refused" or "unauthenticated" }
                ? $"The file of the asset {first["id"]} wasn't exported: the token here can't read it ({problem.Message})"
                : problem?.Message is { Length: > 0 } message
                    ? $"The file of the asset {first["id"]} wasn't exported: {message}"
                    : $"The file of the asset {first["id"]} wasn't exported: the host didn't serve it";
        connection.Output.Warnings.Add($"{why}; the plan names its blob ({sha[..12]}…), which the target must have.");
        return new JsonObject { ["sha256"] = sha, ["name"] = name, ["focalPoint"] = blob["focalPoint"]?.DeepClone() };
    }

    /// <summary>
    /// Whether what an entry publishes is restricted, so the Query API doesn't give its file to anyone. Its effective visibility is a list of
    /// requirements, empty when it is public.
    /// </summary>
    private static bool IsRestricted(JsonNode read) =>
        (string?)read["sys"]?["status"] != "unpublished" && read["sys"]?["effectiveVisibility"] is JsonArray { Count: > 0 };

    /// <summary>A file download's outcome: saved, or why the host didn't give it (its status and problem).</summary>
    internal sealed record FileDownload(bool Saved, int Status, CliProblem? Problem);

    /// <summary>
    /// Saves a published asset's file from the Query API (no token needed), or, with <paramref name="signedIn"/>, the uploaded
    /// file from the Authoring API (<c>uploads.file</c>), which a restricted or unpublished asset needs; false when it isn't served.
    /// A file that stops coming (nothing for <see cref="CliContext.DownloadIdleTimeout"/>, or a connection that ends) is a
    /// problem, and leaves what was at <paramref name="path"/> as it was: the file gets its name once it is whole.
    /// </summary>
    internal static async Task<bool> DownloadAsync(Connection connection, string asset, string name, string sha, string path, CancellationToken ct, bool signedIn = false) =>
        (await DownloadFileAsync(connection, asset, name, sha, path, ct, signedIn).ConfigureAwait(false)).Saved;

    /// <summary>As <see cref="DownloadAsync"/>, saying why a file wasn't served.</summary>
    internal static async Task<FileDownload> DownloadFileAsync(Connection connection, string asset, string name, string sha, string path, CancellationToken ct, bool signedIn = false, FileBatch? files = null)
    {
        Uri? url = null;
        try
        {
            if (signedIn && connection.Client.Token is null)
            {
                await connection.SignInAsync(ct).ConfigureAwait(false);
            }
            using var http = signedIn ? null : new HttpClient(connection.Context.CreateHttpHandler(), disposeHandler: true) { BaseAddress = connection.BaseUrl, Timeout = TimeSpan.FromMinutes(5) };
            using var response = signedIn
                ? await connection.Client.OpenFileAsync($"api/authoring/v1/uploads/{sha}/file", ct).ConfigureAwait(false)
                : await http!.GetAsync(new Uri($"api/query/v1/assets/{asset}/{Uri.EscapeDataString(name)}?v={sha[..12]}", UriKind.Relative), HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            url = signedIn
                ? new Uri(connection.BaseUrl, $"api/authoring/v1/uploads/{sha}/file")
                : new Uri(connection.BaseUrl, $"api/query/v1/assets/{asset}/{Uri.EscapeDataString(name)}?v={sha[..12]}");
            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                return new FileDownload(false, (int)response.StatusCode, HostClient.FromServerProblem((int)response.StatusCode, body, HttpMethod.Get, url));
            }
            var destination = files is null ? path : files.StagePath(path);
            if (files is null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            }
            var partial = $"{destination}.{Guid.NewGuid():N}.part";
            try
            {
                await using (var file = File.Create(partial))
                {
                    await CopyAsync(connection, asset, response, file, ct).ConfigureAwait(false);
                }
                File.Move(partial, destination, overwrite: true);
            }
            finally
            {
                File.Delete(partial);
            }
            return new FileDownload(true, (int)response.StatusCode, null);
        }
        catch (HttpRequestException e)
        {
            return new FileDownload(false, 0, new CliProblem("unavailable", "unreachable",
                $"Can't read the file of the asset {asset} ({sha[..12]}…) from {connection.BaseUrl.GetLeftPart(UriPartial.Authority)}: {e.Message}.",
                Hint: "Check that the host is running and that the environment's URL in aronia.json points at it."));
        }
    }

    private static async Task CopyAsync(Connection connection, string asset, HttpResponseMessage response, FileStream file, CancellationToken ct)
    {
        await using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var buffer = new byte[81920];
        while (true)
        {
            idle.CancelAfter(connection.Context.DownloadIdleTimeout);
            int read;
            try
            {
                read = await body.ReadAsync(buffer, idle.Token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or OperationCanceledException && !ct.IsCancellationRequested)
            {
                throw HostClient.Unreachable(connection.BaseUrl, $"the file of the asset {asset} stopped coming before its end");
            }
            if (read == 0)
            {
                return;
            }
            await file.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
        }
    }

    private static async Task<List<string>> FindAsync(Connection connection, IReadOnlyList<string> types, string? site, CancellationToken ct)
    {
        var ids = new List<string>();
        string? cursor = null;
        do
        {
            var input = new JsonObject { ["limit"] = 100 };
            if (types.Count > 0)
            {
                input["type"] = new JsonArray([.. types.Select(t => (JsonNode)t)]);
            }
            ContentCommands.Put(input, "site", site);
            ContentCommands.Put(input, "cursor", cursor);
            var page = (await Exec.RunAsync(connection, "entries.find", input, new ExecOptions(), ct).ConfigureAwait(false)).Data;
            ids.AddRange(page?["items"]?.AsArray().Select(i => (string)i!["id"]!) ?? []);
            cursor = (string?)page?["next"];
        }
        while (cursor is not null);
        // Oldest first, so an import creates them in the order they were made.
        ids.Reverse();
        return ids;
    }

    /// <summary>Field values as a write takes them: reference stubs as ids (collected, and their nodes kept), computed fields left out, only <paramref name="only"/> when given. A JSON field is copied as it is.</summary>
    internal static JsonObject Fields(JsonObject? fields, SchemaManifest schema, ManifestType type, HashSet<string> computed, HashSet<string>? only, HashSet<string> references, HashSet<JsonNode> nodes)
    {
        var result = new JsonObject();
        foreach (var (key, value) in fields ?? [])
        {
            if (computed.Contains(key) || (only is not null && !only.Contains(key)))
            {
                continue;
            }
            var field = type.Fields.FirstOrDefault(f => f.Key == key);
            result[key] = Ids(value, references, nodes, schema, field);
        }
        return result;
    }

    /// <summary>A link field's value as the Query API reads it: <c>{ kind: external, href, url }</c> or <c>{ kind: internal, ref, anchor, query, url, locale }</c>.</summary>
    private static bool IsLink(JsonObject obj) => obj.ContainsKey("url") && obj["kind"] is JsonValue kind && kind.TryGetValue<string>(out var text) && text switch
    {
        "external" => obj.ContainsKey("href") && obj.All(p => p.Key is "kind" or "href" or "url"),
        "internal" => obj.ContainsKey("ref") && obj.All(p => p.Key is "kind" or "ref" or "anchor" or "query" or "url" or "locale"),
        _ => false,
    };

    private static JsonNode? Ids(JsonNode? node, HashSet<string> references, HashSet<JsonNode> nodes, SchemaManifest schema, ManifestField? field)
    {
        if (field?.Kind == "json")
        {
            return node?.DeepClone();
        }
        if (field?.Kind == "list" && field.Item?.Kind == "json" && node is JsonArray jsonItems)
        {
            return new JsonArray([.. jsonItems.Select(i => i?.DeepClone())]);
        }
        switch (node)
        {
            case JsonObject stub when stub["id"] is JsonValue id && id.TryGetValue<string>(out var text) && Guid.TryParse(text, out _)
                                      && stub.ContainsKey("type") && stub.ContainsKey("sys") && !stub.ContainsKey("fields"):
                references.Add(text);
                var reference = JsonValue.Create(text);
                nodes.Add(reference);
                return reference;
            case JsonObject link when IsLink(link):
                // A link as a write takes it: the url (and its locale) the host computes left out, and an internal link's empty
                // anchor and query.
                return new JsonObject(link.Where(p => p.Key is not ("url" or "locale") && !(p.Key is "anchor" or "query" && p.Value is null))
                    .Select(p => KeyValuePair.Create(p.Key, Ids(p.Value, references, nodes, schema, null))));
            case JsonObject obj:
                if (obj["sys"] is JsonObject sys && sys.All(p => p.Key is "ref" or "locale") && sys["ref"] is JsonValue shared && shared.TryGetValue<string>(out var sharedId))
                {
                    // A shared component: its entry is a reference like any other (a plan's { $key } where it has one), and the
                    // fields read with it are that entry's, so they're left out (with the locale they were read in).
                    references.Add(sharedId);
                    var sharedRef = JsonValue.Create(sharedId);
                    nodes.Add(sharedRef);
                    return new JsonObject(obj.Where(p => p.Key != "fields")
                        .Select(p => KeyValuePair.Create(p.Key, p.Key == "sys" ? new JsonObject { ["ref"] = sharedRef } : Ids(p.Value, references, nodes, schema, null))));
                }
                if (field?.Kind == "object" && ObjectFields(schema, field.Object) is { } objectFields)
                {
                    return IdsFields(obj, objectFields, references, nodes, schema);
                }
                if (field?.Kind is "component" or "components" or "objects" && obj["fields"] is JsonObject componentFields)
                {
                    var componentFieldsDefs = field.Kind == "objects" ? ObjectFields(schema, field.Object) : TypeFields(schema, Text(obj["type"]));
                    return new JsonObject(obj.Select(p => KeyValuePair.Create(p.Key,
                        p.Key == "fields" && componentFieldsDefs is not null
                            ? IdsFields(componentFields, componentFieldsDefs, references, nodes, schema)
                            : Ids(p.Value, references, nodes, schema, null))));
                }
                if (obj["componentType"] is JsonValue componentTypeValue && componentTypeValue.TryGetValue<string>(out var richComponent)
                    && obj["fields"] is JsonObject richFields)
                {
                    return new JsonObject(obj.Select(p => KeyValuePair.Create(p.Key,
                        p.Key == "fields" ? IdsFields(richFields, TypeFields(schema, richComponent), references, nodes, schema) : Ids(p.Value, references, nodes, schema, null))));
                }
                return new JsonObject(obj.Select(p => KeyValuePair.Create(p.Key, Ids(p.Value, references, nodes, schema, null))));
            case JsonArray array when field?.Kind is "components" or "objects":
                return new JsonArray([.. array.Select(i => i is JsonObject ? Ids(i, references, nodes, schema, field) : Ids(i, references, nodes, schema, null))]);
            case JsonArray array:
                return new JsonArray([.. array.Select(i => Ids(i, references, nodes, schema, null))]);
            default:
                return node?.DeepClone();
        }
    }

    private static JsonObject IdsFields(JsonObject fields, List<ManifestField>? definitions, HashSet<string> references, HashSet<JsonNode> nodes, SchemaManifest schema) =>
        new(fields.Select(p => KeyValuePair.Create(p.Key, Ids(p.Value, references, nodes, schema, definitions?.FirstOrDefault(f => f.Key == p.Key)))));

    private static string? Text(JsonNode? node) => node is JsonValue value && value.GetValueKind() == System.Text.Json.JsonValueKind.String ? value.GetValue<string>() : null;

    private static List<ManifestField>? TypeFields(SchemaManifest schema, string? key) =>
        key is null ? null : schema.Types.FirstOrDefault(t => t.Key == key)?.Fields;

    private static List<ManifestField>? ObjectFields(SchemaManifest schema, string? name) =>
        name is null ? null : schema.Objects?.FirstOrDefault(o => o.Name == name)?.Fields;
}
