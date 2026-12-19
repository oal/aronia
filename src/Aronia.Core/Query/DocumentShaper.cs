using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Query;

/// <summary>A document to shape: what storage found, the selection, and the locale the caller asked for.</summary>
public sealed record ShapeRequest(DocumentHit Hit, Selection Selection, string RequestedLocale);

/// <summary>
/// Turns stored documents into what the Query API returns, level by level: upgraded to the current manifest (renamed
/// fields served under their earlier keys too), field fallback applied in sites that enable it, projected by
/// <c>select</c>, references expanded (stubs, shared components) with one batched lookup per level, and selected
/// references replaced by their entries, shaped the same way one level down. URLs come from the routes, so they follow
/// anchor moves. It collects the cache tags of everything it returns (<c>e:{id}</c> for every entry whose fields or
/// system data are included, <c>a:{anchor}</c> for anchored URLs; stubs add none) and whether anything restricted is
/// in the response.
/// </summary>
internal sealed class DocumentShaper(QueryEngine engine, ReadScope scope, CancellationToken ct)
{
    private readonly List<string> _tags = [];

    public IReadOnlyList<string> Tags => _tags;

    /// <summary>Whether the response includes content whose visibility isn't public.</summary>
    public bool Restricted { get; private set; }

    private ContentSchema Schema => scope.Schema;

    private SiteDefinition Site => scope.Site;

    private sealed class Node(DocumentHit hit, ContentTypeSchema? type, JsonObject document, Selection selection, string requestedLocale, string? readLocale = null)
    {
        public DocumentHit Hit { get; } = hit;
        public ContentTypeSchema? Type { get; } = type;
        public JsonObject Document { get; } = document;
        public Selection Selection { get; } = selection;
        public string RequestedLocale { get; } = requestedLocale;

        /// <summary>Whether field fallback put another locale's values in <see cref="Fields"/>: then its own document says nothing of them.</summary>
        public bool Lent { get; set; }

        /// <summary>
        /// The locale the request reads in, for the URLs of what the node references: on a site whose paths name no
        /// locale, a URL is only good on the reading locale's host, even in a fallback locale's document or below it.
        /// </summary>
        public string ReadLocale { get; } = readLocale ?? requestedLocale;
        public JsonObject Fields { get; set; } = [];
        public string Locale => Hit.Locale;
    }

    /// <summary>A selected reference waiting for its entry: where it sits, and the selection for it.</summary>
    private sealed record Pending(JsonNode Parent, object Slot, Guid Id, Selection Selection, string Locale)
    {
        public string? ReadLocale { get; init; }
    }

    public async ValueTask<IReadOnlyList<JsonObject>> ShapeAsync(IReadOnlyList<ShapeRequest> requests)
    {
        // A selection per entry type (a listing, tree or search over several types) is picked by each entry's type.
        var nodes = requests.Select(r =>
        {
            var type = Schema.FindType(r.Hit.Type);
            var selection = r.Selection.ForEntryType(r.Hit.Type);
            return new Node(r.Hit, type, ParseDocument(r.Hit.DocumentJson, type, selection), selection, r.RequestedLocale);
        }).ToList();
        await ShapeLevelAsync(nodes, 0).ConfigureAwait(false);
        return [.. nodes.Select(n => n.Document)];
    }

    /// <summary>
    /// Parses a stored document, dropping unselected fields before they become nodes (docs/spec/06-api.md#select): a
    /// selection that names fields keeps only their stored keys (<see cref="FieldSchema.ReadKeys"/>) and computed values.
    /// The document's other keys (<c>sys</c>, <c>id</c>, <c>type</c>, <c>locale</c>) stay whole. Null keys means every field.
    /// </summary>
    private JsonObject ParseDocument(string json, ContentTypeSchema? type, Selection selection)
    {
        var kept = KeptKeys(type, selection);
        if (kept is null)
        {
            return JsonNode.Parse(json)!.AsObject();
        }
        var max = Encoding.UTF8.GetMaxByteCount(json.Length);
        var buffer = ArrayPool<byte>.Shared.Rent(max);
        try
        {
            var length = Encoding.UTF8.GetBytes(json, buffer);
            var reader = new Utf8JsonReader(buffer.AsSpan(0, length), default);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return JsonNode.Parse(json)!.AsObject();
            }
            var document = new JsonObject();
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                {
                    break;
                }
                if (reader.TokenType != JsonTokenType.PropertyName)
                {
                    throw new JsonException("The stored document isn't a JSON object.");
                }
                var name = reader.GetString()!;
                if (!reader.Read())
                {
                    throw new JsonException("The stored document isn't a JSON object.");
                }
                if (name == "fields" && reader.TokenType == JsonTokenType.StartObject)
                {
                    document[name] = ParseKeptFields(ref reader, kept);
                }
                else
                {
                    document[name] = JsonNode.Parse(ref reader);
                }
            }
            return document;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static JsonObject ParseKeptFields(ref Utf8JsonReader reader, HashSet<string> kept)
    {
        var fields = new JsonObject();
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                break;
            }
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                throw new JsonException("The stored document's fields aren't a JSON object.");
            }
            var key = reader.GetString()!;
            if (!reader.Read())
            {
                throw new JsonException("The stored document's fields aren't a JSON object.");
            }
            if (kept.Contains(key))
            {
                fields[key] = JsonNode.Parse(ref reader);
            }
            else
            {
                reader.Skip();
            }
        }
        return fields;
    }

    /// <summary>
    /// The stored field keys a selection returns from an entry of <paramref name="type"/>: every selected field's
    /// <see cref="FieldSchema.ReadKeys"/> (aliases, earlier and newer keys included) and the type's computed values;
    /// null when it returns every field (or has no known type, which returns no fields). A field whose visibility doesn't
    /// admit the reader is never read either. Computed fields are kept so <see cref="ComputedValues.Keep"/> and a
    /// projection can copy them; when one is selected, its inputs (the type's other fields) are what the projection
    /// asks for too.
    /// </summary>
    private HashSet<string>? KeptKeys(ContentTypeSchema? type, Selection selection)
    {
        if (selection.IncludesAll)
        {
            return null;
        }
        var keys = new HashSet<string>(StringComparer.Ordinal);
        if (type is null)
        {
            // A type only the applied model has: HideFields leaves every field out below, as before the early cut.
            return keys;
        }
        foreach (var computed in type.Computed)
        {
            keys.Add(computed.Key);
        }
        foreach (var (name, chosen) in selection.Fields)
        {
            var field = type.FindField(name) ?? type.Fields.FirstOrDefault(f => f.EarlierKeys.Contains(name) || f.NewerKeys.Contains(name));
            if (field is not null && (chosen.ModelOnly || field.Visibility is null || field.Admits(scope.Reader)))
            {
                // A model-only computed input is read even when its field's visibility hides it from the reader: the model
                // evaluates the computed property from it, and trimming removes it before the response is returned.
                keys.UnionWith(field.ReadKeys);
            }
        }
        return keys;
    }

    private static bool Selected(Selection selection, FieldSchema field) =>
        selection.IncludesAll
        || selection.Fields.Any(p => !p.Value.ModelOnly && (p.Key == field.Key || field.ReadKeys.Contains(p.Key)));

    /// <summary>Whether a selection returns a field's value (a model-only computed input is not returned).</summary>
    private static bool Returned(Selection? selection, FieldSchema field) =>
        selection is null
        || selection.IncludesAll
        || selection.Fields.Any(p => !p.Value.ModelOnly && (p.Key == field.Key || field.ReadKeys.Contains(p.Key)));

    /// <summary>
    /// Whether a selection reads a field only to evaluate a computed property of its model: a model-only input isn't
    /// returned under <c>*</c> either when its visibility hides it from the reader (a visible field an include returns
    /// whole still stays in the document).
    /// </summary>
    private bool ModelOnly(Selection? selection, FieldSchema field) =>
        selection is not null
        && selection.Fields.Any(p => p.Value.ModelOnly && (p.Key == field.Key || field.ReadKeys.Contains(p.Key)))
        && !(selection.IncludesAll && (field.Visibility is null || field.Admits(scope.Reader)));

    private async ValueTask ShapeLevelAsync(List<Node> nodes, int depth)
    {
        if (nodes.Count == 0)
        {
            return;
        }
        foreach (var node in nodes)
        {
            if (node.Hit.Visibility != Reader.PublicVisibility)
            {
                Restricted = true;
            }
            _tags.Add($"e:{node.Hit.EntryId}");
            var stored = node.Document["fields"] as JsonObject ?? [];
            if (node.Type is null)
            {
                // Of a type only the applied model has: its fields are left out below.
                node.Fields = stored;
                continue;
            }
            // A document projected under an older manifest is served in the shape of the current one. The stored values were
            // parsed for this read and are replaced below, so they are taken, not copied.
            var fields = node.Type.UpgradeTaking(stored);
            ComputedValues.Keep(node.Type, stored, fields);
            if (node.Type.Manifest.AssetKind is not null && fields["blob"] is JsonObject blob && (scope.AssetUrls ?? engine.AssetUrls) is { } assets)
            {
                // An asset read whole (or expanded) carries its file's URL in its blob value, signed when the asset is restricted.
                var url = assets.File(node.Hit.EntryId, blob);
                blob["url"] = scope.RestrictedAssets is { } signer ? signer.Bind(url, node.Hit.EntryId, blob, node.Hit.Visibility) : url;
            }
            node.Fields = fields;
        }
        await ApplyFieldFallbackAsync(nodes).ConfigureAwait(false);
        foreach (var node in nodes)
        {
            // After fallback, so a hidden field never takes another locale's value either.
            HideFields(node.Type, node.Fields, node.Selection);
        }

        // Project the top level first, so only selected fields' references are loaded. A selection by an earlier key
        // of a renamed field keeps its current key here; the alias is copied back later.
        foreach (var node in nodes)
        {
            if (!node.Selection.IncludesAll)
            {
                var selected = new HashSet<string>(node.Selection.Fields.Keys, StringComparer.Ordinal);
                if (node.Type is { } type)
                {
                    foreach (var name in node.Selection.Fields.Keys)
                    {
                        if (type.FindByAlias(name) is { } aliased)
                        {
                            selected.Add(aliased.Key);
                        }
                    }
                }
                foreach (var key in node.Fields.Select(p => p.Key).ToList())
                {
                    if (!selected.Contains(key))
                    {
                        node.Fields.Remove(key);
                    }
                }
            }
        }

        // Stubs, links and shared components: one lookup per round for the whole level, per locale chain.
        var loaded = new Dictionary<(string Locale, Guid Id), ReferencedRow>();
        // With a host per locale a path means nothing without its locale: URLs are the reading locale's (its canonical
        // route, else its fallback route, what that locale's host serves) where it has one, also from a fallback
        // locale's document.
        foreach (var group in nodes.Where(n => n.Type is not null).GroupBy(n => (n.Locale, UrlLocale: Site.PathsNameLocale ? null : n.ReadLocale)))
        {
            // What the selections expand is loaded whole at once; by field key, which may take in a field of the same name elsewhere.
            var expanded = new HashSet<string>(StringComparer.Ordinal);
            if (depth < SelectParser.MaxDepth)
            {
                foreach (var selection in group.Select(n => n.Selection).Distinct())
                {
                    expanded.UnionWith(selection.Expanded);
                }
            }
            // Rich text that can't hold a link or a component isn't walked, so it is never built into nodes here: an entry's own,
            // as stored. What expanding brings in (a shared component's fields) isn't in the set, and is walked.
            var plain = new HashSet<JsonObject>(ReferenceEqualityComparer.Instance);
            foreach (var node in group.Where(n => !n.Lent && HasNothingToExpand(n.Hit.DocumentJson)))
            {
                foreach (var site in ValueWalker.Fields(Schema, node.Type!, node.Fields))
                {
                    if (site.Field.Kind == FieldKind.RichText && site.Value is JsonObject doc)
                    {
                        plain.Add(doc);
                    }
                }
            }
            // Model-only computed inputs are expanded for the model too, but their targets' visibility and tags don't
            // belong to the returned document. Under an include that returns a whole entry, only inputs the reader isn't
            // shown stay model-only; visible fields are returned as the include asks.
            var modelOnly = new List<(Node Node, List<(string Key, JsonNode? Value)> Saved, JsonObject Values)>();
            foreach (var node in group)
            {
                var keys = new HashSet<string>(StringComparer.Ordinal);
                foreach (var (key, chosen) in node.Selection.Fields)
                {
                    if (!chosen.ModelOnly)
                    {
                        continue;
                    }
                    var field = node.Type!.FindField(key) ?? node.Type.FindByAlias(key)
                        ?? node.Type.Computed.FirstOrDefault(c => c.Key == key);
                    if (field is null || ModelOnly(node.Selection, field))
                    {
                        keys.Add(key);
                    }
                }
                if (keys.Count == 0)
                {
                    continue;
                }
                var saved = new List<(string Key, JsonNode? Value)>();
                var values = new JsonObject();
                foreach (var key in keys)
                {
                    if (node.Fields.TryGetPropertyValue(key, out var value))
                    {
                        node.Fields.Remove(key);
                        saved.Add((key, value));
                        values[key] = value?.DeepClone();
                    }
                }
                if (saved.Count > 0)
                {
                    modelOnly.Add((node, saved, values));
                }
            }
            await ExpandAsync([.. group.Select(n => ((IFieldSet)n.Type!, n.Fields))], group.Key.Locale, group.Key.UrlLocale, loaded, expanded, plain).ConfigureAwait(false);
            if (modelOnly.Count > 0)
            {
                await ExpandAsync([.. modelOnly.Select(m => ((IFieldSet)m.Node.Type!, m.Values))], group.Key.Locale, group.Key.UrlLocale, loaded, null, plain, accountRestricted: false).ConfigureAwait(false);
                foreach (var (node, saved, values) in modelOnly)
                {
                    foreach (var (key, _) in saved)
                    {
                        node.Fields[key] = values[key]?.DeepClone();
                    }
                }
            }
        }

        if (scope.View!.IsOlder)
        {
            // Upgrading left out an entry's own fields this model doesn't know; those inside components and objects go here.
            foreach (var node in nodes.Where(n => n.Type is not null))
            {
                PublishedReads.DropUnknown(Schema, node.Type!, node.Fields);
            }
        }

        // Nested projection, presets, and the references selected for expansion.
        var pending = new List<Pending>();
        foreach (var node in nodes.Where(n => n.Type is not null))
        {
            var first = pending.Count;
            Walk(node.Type!, node.Fields, node.Selection, node.Locale, pending, depth);
            for (var i = first; i < pending.Count; i++)
            {
                pending[i] = pending[i] with { ReadLocale = node.ReadLocale };
            }
            if (scope.Stega)
            {
                // After selection, before aliases copy values: expanded references are marked as entries of their own.
                StegaMarker.Mark(Schema, node.Type!, node.Fields, node.Hit.EntryId, node.Locale);
            }
            PublishedReads.AddAliases(node.Type!, node.Fields);
            // A hidden field's earlier keys stay out too.
            HideFields(node.Type, node.Fields, node.Selection);
        }

        if (pending.Count > 0)
        {
            var children = new List<Node>();
            var slots = new List<Pending>();
            foreach (var item in pending)
            {
                if (loaded.TryGetValue((item.Locale, item.Id), out var row) && row is { Whole: false, DocumentJson: not null })
                {
                    throw new InvalidOperationException($"'{item.Slot}' is expanded from a document that was loaded for a stub.");
                }
                if (row is { DocumentJson: { } json, Locale: { } locale } && scope.Reader.Sees(row.Visibility) && Schema.FindType(row.Type) is { } type)
                {
                    // An entry of a type only the applied model has stays the stub it is by now.
                    var hit = new DocumentHit(row.Id, row.SiteId, locale, row.Type, row.Visibility, json);
                    var childSelection = item.Selection.ForEntryType(row.Type);
                    children.Add(new Node(hit, type, ParseDocument(json, type, childSelection), childSelection, item.Locale, item.ReadLocale));
                    slots.Add(item);
                }
            }
            await ShapeLevelAsync(children, depth + 1).ConfigureAwait(false);
            for (var i = 0; i < children.Count; i++)
            {
                var slot = slots[i];
                switch (slot.Slot)
                {
                    case string key:
                        ((JsonObject)slot.Parent)[key] = children[i].Document;
                        break;
                    case int index:
                        ((JsonArray)slot.Parent)[index] = children[i].Document;
                        break;
                }
            }
        }

        await SetUrlsAsync(nodes).ConfigureAwait(false);
        foreach (var node in nodes)
        {
            node.Document["fields"] = node.Fields;
            if (node.Document["sys"] is JsonObject sys)
            {
                sys["requestedLocale"] = node.RequestedLocale;
            }
        }
    }

    /// <summary>
    /// Expands the references in several values read in one locale (stubs, links, shared components), keeping the documents
    /// loaded for them in <paramref name="loaded"/>. With <paramref name="urlLocale"/> (a site with a host per locale),
    /// URLs are that locale's where it has one. The targets of the fields in <paramref name="expanded"/> (and shared
    /// components) are loaded whole, the others as stubs show them.
    /// </summary>
    private async ValueTask ExpandAsync(IReadOnlyList<(IFieldSet Set, JsonObject Values)> targets, string locale, string? urlLocale,
        Dictionary<(string Locale, Guid Id), ReferencedRow> loaded, HashSet<string>? expanded = null, HashSet<JsonObject>? plain = null, bool accountRestricted = true)
    {
        var chain = Site.FallbackChain(locale);
        await ReferenceExpander.ExpandAllAsync(Schema, targets, async (ids, whole, token) =>
        {
            var rows = await LoadReferencedAsync(chain, UrlsIn(urlLocale), ids, whole, token).ConfigureAwait(false);
            var known = new Dictionary<Guid, ReferencedEntry>();
            foreach (var row in rows)
            {
                // The document is the same whichever locale's URL the row carries.
                loaded[(locale, row.Id)] = row;
                if (row.DocumentJson is { } referenced && (scope.Reader.Sees(row.Visibility) || !accountRestricted) && JsonNode.Parse(referenced) is JsonObject target)
                {
                    if (target["fields"] is JsonObject targetFields)
                    {
                        // A stub's values (an asset's alt) follow the target's field visibility too.
                        var restricted = Restricted;
                        HideFields(Schema.FindType(row.Type), targetFields);
                        if (!accountRestricted)
                        {
                            Restricted = restricted;
                        }
                    }
                    known[row.Id] = new ReferencedEntry(row.Id, row.Type, (string?)target["sys"]?["title"], row.Url ?? (string?)target["sys"]?["url"], true, target["fields"] as JsonObject,
                        row.UrlLocale ?? row.Locale) { Visibility = row.Visibility, Locale = row.Locale, Whole = row.Whole };
                    if (accountRestricted)
                    {
                        if (row.Visibility != Reader.PublicVisibility)
                        {
                            Restricted = true;
                        }
                        if (row.AnchorRouteId is { } anchor)
                        {
                            // The URL hangs off an anchor: moving the anchor changes it without a publish of the entry.
                            _tags.Add($"a:{anchor}");
                        }
                        if (urlLocale is { } readLocale && row.Locale != readLocale)
                        {
                            // A document from another locale than the one read in: its URL is (or may become) the reading
                            // locale's route, which moves with that locale's routes (a fallback route appearing, the
                            // reading locale's variant published or hidden), not with a publish of this document, and
                            // routing purges the entry's tag when it does.
                            _tags.Add($"e:{row.Id}");
                        }
                        if (row.UrlInReadLocale && row.UrlVisibility is { } urlVisibility && urlVisibility != Reader.PublicVisibility)
                        {
                            // The URL serves a document only some readers see (they see it, or it wouldn't be here).
                            Restricted = true;
                        }
                        if (Schema.FindType(row.Type) is { IsComponent: true })
                        {
                            // A shared component's fields are part of the response, so its changes must purge it.
                            _tags.Add($"e:{row.Id}");
                        }
                    }
                }
                else
                {
                    // Not live in the chain, or hidden from this reader: an optional reference comes back null.
                    known[row.Id] = new ReferencedEntry(row.Id, row.Type, null, null, false, null);
                }
            }
            return known;
        }, new ExpandOptions(DropNotLive: true, scope.AssetUrls ?? engine.AssetUrls)
        {
            RestrictedAssets = scope.RestrictedAssets, Whole = expanded is { Count: > 0 } ? field => expanded.Contains(field.Key) : null,
            PlainRichText = plain is { Count: > 0 } ? plain.Contains : null,
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Whether a stored document's rich text has nothing for the expander: no internal link (<c>"kind": "internal"</c>) and no
    /// embedded component (<c>"type": "component"</c>). Both are JSON strings that System.Text.Json and jsonb write without
    /// escapes, so their absence from the text is exact for the document's own values; a text that only mentions the word costs
    /// the walk, nothing more. What expanding brings in (a shared component's fields) isn't in the text, and is always walked.
    /// </summary>
    internal static bool HasNothingToExpand(string json) =>
        !json.Contains("\"internal\"", StringComparison.Ordinal) && !json.Contains("\"component\"", StringComparison.Ordinal);

    /// <summary>
    /// The stubs a reference field shows in a locale, by target; without those not live there or hidden from the reader.
    /// Each adds its entry's tag: nothing else in the answer is purged when the target's title or URL changes.
    /// </summary>
    public async ValueTask<IReadOnlyDictionary<Guid, JsonObject>> StubsAsync(ContentTypeSchema type, FieldSchema field, IReadOnlyList<Guid> ids, string locale)
    {
        var refs = field.Kind == FieldKind.Refs;
        var values = ids.Select(id => (Id: id, Fields: new JsonObject
        {
            [field.Key] = refs ? new JsonArray(new JsonObject { ["id"] = id.ToString() }) : new JsonObject { ["id"] = id.ToString() },
        })).ToList();
        await ExpandAsync([.. values.Select(v => ((IFieldSet)type, v.Fields))], locale, Site.PathsNameLocale ? null : locale, []).ConfigureAwait(false);
        var stubs = new Dictionary<Guid, JsonObject>();
        foreach (var (id, fields) in values)
        {
            if ((refs ? (fields[field.Key] as JsonArray)?.FirstOrDefault() : fields[field.Key]) is JsonObject stub)
            {
                stubs[id] = (JsonObject)stub.DeepClone();
                _tags.Add($"e:{id}");
            }
        }
        return stubs;
    }

    /// <summary>
    /// Leaves out the fields whose visibility doesn't admit the reader (M20-B, docs/spec/09-security.md#visibility):
    /// omitted, never null, under every other key they are read from too. A field with a visibility that the response
    /// includes makes it personal (<see cref="Restricted"/>). Of a type this model doesn't know (the applied one is newer)
    /// every field is left out.
    /// </summary>
    private void HideFields(ContentTypeSchema? type, JsonObject fields, Selection? selection = null)
    {
        if (type is null)
        {
            fields.Clear();
            return;
        }
        foreach (var field in type.Computed.Count == 0 ? type.Fields : type.Fields.Concat(type.Computed))
        {
            if (field.Visibility is null)
            {
                continue;
            }
            if (field.Admits(scope.Reader))
            {
                if (fields.ContainsKey(field.Key) && Returned(selection, field))
                {
                    Restricted = true;
                }
                continue;
            }
            if (ModelOnly(selection, field))
            {
                // Kept for the model (it needs the value to compute the selected output); TrimProjectedDocument removes it before returning.
                continue;
            }
            fields.Remove(field.Key);
            foreach (var other in field.ReadKeys)
            {
                if (type.FindField(other) is null)
                {
                    fields.Remove(other);
                }
            }
        }
    }

    /// <summary>Referenced documents through the request's cache (shared by a batch's sub-queries): only the ids not loaded yet (or not whole, for those in <paramref name="whole"/>) go to storage.</summary>
    private async ValueTask<IReadOnlyList<ReferencedRow>> LoadReferencedAsync(IReadOnlyList<string> chain, ReadLocaleUrls? urls, IReadOnlyCollection<Guid> ids, IReadOnlyCollection<Guid> whole,
        CancellationToken token)
    {
        var key = Site.Id + "|" + string.Join(",", chain) + "|" + urls?.Locale;
        var rows = new List<ReferencedRow>();
        var missing = new List<Guid>();
        foreach (var id in ids)
        {
            if (scope.Cache.TryGet(key, id, whole.Contains(id), out var row))
            {
                rows.Add(row);
            }
            else
            {
                missing.Add(id);
            }
        }
        if (missing.Count > 0)
        {
            foreach (var row in await engine.QueryStore.GetReferencedAsync(scope.Source, Site.Id, chain, missing, [.. whole.Intersect(missing)], urls, token).ConfigureAwait(false))
            {
                scope.Cache.Add(key, row);
                rows.Add(row);
            }
        }
        return rows;
    }

    /// <summary>
    /// The reading locale's URLs (a site with a host per locale): its fallback chain and what this reader sees, so a URL
    /// that serves a document the reader can't see falls back to the target's own.
    /// </summary>
    private ReadLocaleUrls? UrlsIn(string? locale) => locale is null ? null : new ReadLocaleUrls(locale, Site.FallbackChain(locale), scope.Reader.Filter);

    /// <summary>
    /// Applies a selection below the top level: drops unselected fields of plain objects and components, adds preset
    /// URLs to asset stubs, and queues selected references (stubs by now) for expansion one level down.
    /// </summary>
    private void Walk(IFieldSet set, JsonObject values, Selection selection, string locale, List<Pending> pending, int depth)
    {
        foreach (var field in set.Fields)
        {
            if (!values.TryGetPropertyValue(field.Key, out var value) || value is null)
            {
                continue;
            }
            selection.Fields.TryGetValue(field.Key, out var chosen);
            switch (field.Kind)
            {
                case FieldKind.Ref or FieldKind.Asset or FieldKind.Refs or FieldKind.Link:
                {
                    if (chosen?.Presets is { Count: > 0 } presets && value is JsonObject asset)
                    {
                        // A preset's URL is the file's with the preset named; null when the file isn't an image transforms render.
                        var url = (string?)asset["url"] ?? (string?)asset["fields"]?["blob"]?["url"];
                        var mediaType = (string?)asset["mediaType"] ?? (string?)asset["fields"]?["blob"]?["mediaType"];
                        var renderable = url is not null && mediaType is not null && Media.MediaTypes.IsTransformable(mediaType);
                        asset["presets"] = new JsonObject(presets.Select(p => KeyValuePair.Create(p, renderable ? (JsonNode?)$"{url}&preset={Uri.EscapeDataString(p)}" : null)));
                    }
                    if (chosen?.Expand is not { } expand || depth >= SelectParser.MaxDepth)
                    {
                        break;
                    }
                    switch (value)
                    {
                        case JsonArray items:
                            for (var i = 0; i < items.Count; i++)
                            {
                                if (items[i] is JsonObject stub && Guid.TryParse((string?)stub["id"], out var id))
                                {
                                    pending.Add(new Pending(items, i, id, expand, locale));
                                }
                            }
                            break;
                        case JsonObject link when field.Kind == FieldKind.Link:
                            if (link["ref"] is JsonObject target && Guid.TryParse((string?)target["id"], out var linked))
                            {
                                pending.Add(new Pending(link, "ref", linked, expand, locale));
                            }
                            break;
                        case JsonObject stub when Guid.TryParse((string?)stub["id"], out var id):
                            pending.Add(new Pending(values, field.Key, id, expand, locale));
                            break;
                    }
                    break;
                }
                case FieldKind.Object when value is JsonObject obj && field.Object is { } objectType:
                    if (chosen?.Nested is { } nestedObject)
                    {
                        Project(obj, nestedObject);
                        Walk(objectType, obj, nestedObject, locale, pending, depth);
                    }
                    break;
                case FieldKind.Objects when value is JsonArray list && field.Object is { } itemType:
                    if (chosen?.Nested is { } nestedItems)
                    {
                        foreach (var item in list.OfType<JsonObject>())
                        {
                            if (item["fields"] is JsonObject itemFields)
                            {
                                Project(itemFields, nestedItems);
                                Walk(itemType, itemFields, nestedItems, locale, pending, depth);
                            }
                        }
                    }
                    break;
                case FieldKind.Component when value is JsonObject component:
                    WalkComponent(component, chosen?.Nested, locale, pending, depth);
                    break;
                case FieldKind.Components when value is JsonArray components:
                    foreach (var component in components.OfType<JsonObject>())
                    {
                        WalkComponent(component, chosen?.Nested, locale, pending, depth);
                    }
                    break;
                case FieldKind.RichText when value is JsonObject doc && chosen?.Nested is { } embedded:
                    foreach (var (attrs, _, _) in ValueWalker.RichTextComponents(doc, ""))
                    {
                        WalkComponent(attrs, embedded, locale, pending, depth);
                    }
                    break;
            }
        }
    }

    /// <summary>A component in a field (its type in <c>type</c>), or the attrs of one in rich text (<c>componentType</c>).</summary>
    private void WalkComponent(JsonObject component, Selection? selection, string locale, List<Pending> pending, int depth)
    {
        if (selection is null || (string?)(component["componentType"] ?? component["type"]) is not { } typeKey || Schema.FindType(typeKey) is not { } type || component["fields"] is not JsonObject fields)
        {
            return;
        }
        var own = selection.ForComponent(typeKey);
        Project(fields, own);
        Walk(type, fields, own, locale, pending, depth);
    }

    private static void Project(JsonObject values, Selection selection)
    {
        if (selection.IncludesAll)
        {
            return;
        }
        foreach (var key in values.Select(p => p.Key).ToList())
        {
            if (!selection.Fields.ContainsKey(key))
            {
                values.Remove(key);
            }
        }
    }

    /// <summary>
    /// Field fallback (03, opt-in per site): an optional localized field that is null in the served locale shows the
    /// first value the locale's fallback chain has. One lookup for the whole level.
    /// </summary>
    private async ValueTask ApplyFieldFallbackAsync(List<Node> nodes)
    {
        if (!Site.FieldFallback)
        {
            return;
        }
        var candidates = nodes.Where(n => n.Type is { HasVariants: true } && Site.Fallbacks(n.Locale).Count > 0 &&
            n.Type.Variant.Fields.Any(f => Selected(n.Selection, f) && !f.Required && IsEmpty(n.Fields[f.Key]))).ToList();
        if (candidates.Count == 0)
        {
            return;
        }
        var locales = candidates.SelectMany(n => Site.Fallbacks(n.Locale)).Distinct(StringComparer.Ordinal).ToList();
        var docs = await engine.QueryStore.GetDocumentsInLocalesAsync(scope.Source, Site.Id, [.. candidates.Select(n => n.Hit.EntryId).Distinct()], locales, ct).ConfigureAwait(false);
        // Only documents the reader may see lend their values.
        var byKey = docs.Where(d => scope.Reader.Sees(d.Visibility)).ToDictionary(d => (d.EntryId, d.Locale));
        foreach (var node in candidates)
        {
            // Each lender's document parsed once, in the chain's order, cut to the selected fields.
            var lenders = Site.Fallbacks(node.Locale)
                .Select(l => byKey.TryGetValue((node.Hit.EntryId, l), out var doc)
                    ? (Doc: doc, Fields: node.Type!.Upgrade(ParseDocument(doc.DocumentJson, node.Type, node.Selection)["fields"] as JsonObject))
                    : default)
                .Where(l => l.Fields is not null)
                .ToList();
            foreach (var field in node.Type!.Variant.Fields.Where(f => Selected(node.Selection, f) && !f.Required && IsEmpty(node.Fields[f.Key])))
            {
                var lender = lenders.FirstOrDefault(l => !IsEmpty(l.Fields[field.Key]));
                if (lender.Fields is not null)
                {
                    node.Fields[field.Key] = lender.Fields[field.Key]!.DeepClone();
                    node.Lent = true;
                    if (lender.Doc.Visibility != Reader.PublicVisibility)
                    {
                        Restricted = true;
                    }
                }
            }
        }
    }

    private static bool IsEmpty(JsonNode? value) => value is null || (value is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.Null);

    /// <summary>
    /// URLs and alternates of pages come from the routes (one lookup per level), so they follow anchor moves without
    /// rewriting documents. On a site whose paths name no locale (a host per locale) a page read from another locale's
    /// document than the one read in (served there from its fallback's content) takes the reading locale's URL, the one
    /// that locale's host serves it at, when the reader sees what it serves (as references do); its own URL is then one
    /// of its alternates. There <c>sys.locale</c> says which locale <c>sys.url</c> is in, the host to put it on.
    /// </summary>
    private async ValueTask SetUrlsAsync(List<Node> nodes)
    {
        var pages = nodes.Where(n => n.Type is { IsPage: true } && n.Hit.SiteId == Site.Id).ToList();
        var hosts = !Site.PathsNameLocale;
        if (pages.Count > 0)
        {
            var routes = await engine.QueryStore.GetCanonicalRoutesAsync(scope.Source, Site.Id, [.. pages.Select(n => n.Hit.EntryId).Distinct()], ct).ConfigureAwait(false);
            var byEntry = routes.ToLookup(r => r.EntryId);
            var inLocale = new Dictionary<(string Locale, Guid Id), LocaleUrlRow>();
            if (hosts)
            {
                foreach (var group in pages.Where(n => n.Locale != n.ReadLocale).GroupBy(n => n.ReadLocale))
                {
                    var urls = UrlsIn(group.Key)!;
                    foreach (var row in await engine.QueryStore.GetUrlsInLocaleAsync(scope.Source, Site.Id, [.. group.Select(n => n.Hit.EntryId).Distinct()], urls, ct).ConfigureAwait(false))
                    {
                        inLocale[(group.Key, row.EntryId)] = row;
                    }
                }
            }
            foreach (var node in pages)
            {
                if (node.Document["sys"] is not JsonObject sys)
                {
                    continue;
                }
                var own = byEntry[node.Hit.EntryId].ToList();
                var ownRoute = own.FirstOrDefault(r => r.Locale == node.Locale);
                var alternates = new JsonObject();
                if (hosts && inLocale.TryGetValue((node.ReadLocale, node.Hit.EntryId), out var read))
                {
                    // The reading locale's host serves it here; its own URL (in its own locale) is an alternate.
                    sys["url"] = read.Path;
                    sys["locale"] = node.ReadLocale;
                    if (read.AnchorRouteId is { } readAnchor)
                    {
                        _tags.Add($"a:{readAnchor}");
                    }
                    if (read.Visibility != Reader.PublicVisibility)
                    {
                        Restricted = true;
                    }
                    if (ownRoute is not null)
                    {
                        alternates[node.Locale] = ownRoute.Path;
                        if (ownRoute.AnchorRouteId is { } ownAnchor)
                        {
                            _tags.Add($"a:{ownAnchor}");
                        }
                    }
                }
                else if (ownRoute is not null)
                {
                    sys["url"] = ownRoute.Path;
                    if (ownRoute.AnchorRouteId is { } anchor)
                    {
                        _tags.Add($"a:{anchor}");
                    }
                }
                var urlLocale = (string?)sys["locale"] ?? node.Locale;
                // Alternates the reader can't see are left out, like the documents they lead to.
                foreach (var alternate in own.Where(r => r.Locale != node.Locale && r.Locale != urlLocale && scope.Reader.Sees(r.Visibility ?? Reader.PublicVisibility)))
                {
                    alternates[alternate.Locale] = alternate.Path;
                    if (alternate.Visibility is { } visibility && visibility != Reader.PublicVisibility)
                    {
                        Restricted = true;
                    }
                }
                sys["alternates"] = alternates;
            }
        }
        if (hosts)
        {
            // Whole entries say which locale their URL is in too, as stubs do: the host to put it on.
            foreach (var node in nodes)
            {
                if (node.Document["sys"] is JsonObject sys)
                {
                    sys["locale"] = sys["url"] is null ? null : (string?)sys["locale"] ?? node.Locale;
                }
            }
        }
    }
}
