using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Json;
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
    private readonly HashSet<(JsonObject Parent, string Key)>? _removed = scope.Hints ? new() : null;

    public IReadOnlyList<string> Tags => _tags;

    /// <summary>Whether the response includes content whose visibility isn't public.</summary>
    public bool Restricted { get; private set; }

    private ContentSchema Schema => scope.Schema;

    /// <summary>What this answer may expand: the request's when it makes several reads, else this read's own.</summary>
    private readonly ExpansionBudget _budget = scope.Budget ?? new ExpansionBudget(engine.Options.MaxExpandedSize);

    /// <summary>The canonical routes read so far, by entry; an entry without any has an empty list.</summary>
    private readonly Dictionary<Guid, IReadOnlyList<RouteRow>> _routes = [];

    /// <summary>Reads whose answer is needed later and that wait for nothing: they go with the next one (<see cref="Alongside"/>).</summary>
    private readonly List<Func<IQueryStore, Task>> _waiting = [];

    /// <summary>
    /// Leaves a read for the shaper's next one to take along, in the same round trip (<see cref="IQueryStore.TogetherAsync"/>).
    /// It isn't started before that, so nothing runs on when shaping fails; <see cref="ReadWaitingAsync"/> makes what is left.
    /// </summary>
    public void Alongside(Func<IQueryStore, Task> read) => _waiting.Add(read);

    /// <summary>Makes the reads left by <see cref="Alongside"/> that no other took along.</summary>
    public async ValueTask ReadWaitingAsync()
    {
        if (_waiting.Count > 0)
        {
            var reads = _waiting.ToArray();
            _waiting.Clear();
            await engine.QueryStore.TogetherAsync(reads, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Takes canonical routes of an entry that the caller has read from the scope's source.</summary>
    public void KnowRoutes(Guid entryId, IReadOnlyList<RouteRow> routes) => _routes[entryId] = routes;

    /// <summary>A storage read, with those that wait for one.</summary>
    private async ValueTask<T> ReadAsync<T>(Func<IQueryStore, ValueTask<T>> read)
    {
        if (_waiting.Count == 0)
        {
            return await read(engine.QueryStore).ConfigureAwait(false);
        }
        var result = default(T)!;
        // First, as its answer is waited for first where storage makes them in order.
        _waiting.Insert(0, async store => result = await read(store).ConfigureAwait(false));
        await ReadWaitingAsync().ConfigureAwait(false);
        return result;
    }

    private SiteDefinition Site => scope.Site;

    /// <summary>What is known of the rich text in the documents shaped here, so that looking for what to expand doesn't build all of it into nodes.</summary>
    private readonly RichTextBlocks _richText = new();

    private sealed class Node(DocumentHit hit, ContentTypeSchema? type, JsonObject document, bool plain, Selection selection, string requestedLocale)
    {
        public DocumentHit Hit { get; } = hit;
        public ContentTypeSchema? Type { get; } = type;
        public JsonObject Document { get; } = document;

        /// <summary>Whether the stored document has nothing to expand in rich text (<see cref="RichTextBlocks.HasNothingToExpand(JsonElement)"/>).</summary>
        public bool Plain { get; } = plain;
        public Selection Selection { get; } = selection;

        /// <summary>The locale the request reads in: references under the node resolve in its reading chain, while its own fields are the document's.</summary>
        public string RequestedLocale { get; } = requestedLocale;

        /// <summary>Whether field fallback put another locale's values in <see cref="Fields"/>: then its own document says nothing of them.</summary>
        public bool Lent { get; set; }

        /// <summary>What <see cref="Projected(Node)"/> found, worked out once.</summary>
        public HashSet<string>? Projected { get; set; }

        public JsonObject Fields { get; set; } = [];
        public string Locale => Hit.Locale;
    }

    /// <summary>A selected reference waiting for its entry: where it sits, its selection, and the locale it resolves in.</summary>
    private sealed record Pending(JsonNode Parent, object Slot, Guid Id, Selection Selection, string Locale);

    public async ValueTask<IReadOnlyList<JsonObject>> ShapeAsync(IReadOnlyList<ShapeRequest> requests)
    {
        // A selection per entry type (a listing, tree or search over several types) is picked by each entry's type.
        var nodes = requests.Select(r =>
        {
            var type = Schema.FindType(r.Hit.Type);
            var selection = r.Selection.ForEntryType(r.Hit.Type);
            var document = r.Hit.Document.ValueKind == JsonValueKind.Undefined
                ? ParseDocument(r.Hit.DocumentJson, type, selection, out _, out var plain)
                : ReadDocument(r.Hit.Document, KeptKeys(type, selection), _richText, out plain);
            return new Node(r.Hit, type, document, plain, selection, r.RequestedLocale);
        }).ToList();
        await ShapeLevelAsync(nodes, 0).ConfigureAwait(false);
        return [.. nodes.Select(n => n.Document)];
    }

    /// <summary>
    /// Parses a stored document, dropping unselected fields before they become nodes (docs/spec/06-api.md#paging-selection-filtering): a
    /// selection that names fields keeps only their stored keys (<see cref="FieldSchema.ReadKeys"/>) and computed values.
    /// The document's other keys (<c>sys</c>, <c>id</c>, <c>type</c>, <c>locale</c>) stay whole. Null keys means every field.
    /// </summary>
    /// <param name="size">The length of what is kept, as JSON.</param>
    /// <param name="plain">Whether the stored document has nothing to expand in rich text.</param>
    private JsonObject ParseDocument(string json, ContentTypeSchema? type, Selection selection, out int size, out bool plain)
    {
        size = json.Length;
        var kept = KeptKeys(type, selection);
        if (kept is null)
        {
            return ReadDocument(StoredJson.ParseElement(json), null, _richText, out plain);
        }
        plain = RichTextBlocks.HasNothingToExpand(json);
        var max = Encoding.UTF8.GetMaxByteCount(json.Length);
        var buffer = ArrayPool<byte>.Shared.Rent(max);
        try
        {
            var length = Encoding.UTF8.GetBytes(json, buffer);
            size = length;
            var reader = new Utf8JsonReader(buffer.AsSpan(0, length), new JsonReaderOptions { MaxDepth = StoredJson.MaxDepth });
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return StoredJson.Parse(json)!.AsObject();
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
                    document[name] = ParseKeptFields(ref reader, kept, ref size);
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

    /// <summary>
    /// A stored document as nodes, with only the <paramref name="kept"/> fields (null for every one), noting where its own rich
    /// text has something to expand. No node is made for a field that isn't kept.
    /// </summary>
    internal static JsonObject ReadDocument(JsonElement stored, IReadOnlySet<string>? kept, RichTextBlocks richText, out bool plain)
    {
        plain = RichTextBlocks.HasNothingToExpand(stored);
        var document = kept is null || stored.ValueKind != JsonValueKind.Object
            ? JsonObject.Create(stored) ?? throw new JsonException("The stored document isn't a JSON object.")
            : KeepFields(stored, kept);
        if (!stored.TryGetProperty("fields", out var storedFields) || storedFields.ValueKind != JsonValueKind.Object)
        {
            return document;
        }
        if (!plain && document["fields"] is JsonObject fields)
        {
            richText.Find(storedFields, fields);
        }
        return document;
    }

    /// <summary>A stored document with the kept ones of its fields, and its other keys whole, in the order they are stored in.</summary>
    private static JsonObject KeepFields(JsonElement stored, IReadOnlySet<string> kept)
    {
        var document = new JsonObject();
        foreach (var property in stored.EnumerateObject())
        {
            if (!property.NameEquals("fields"u8) || property.Value.ValueKind != JsonValueKind.Object)
            {
                document[property.Name] = StoredJson.NodeOf(property.Value);
                continue;
            }
            var fields = new JsonObject();
            foreach (var field in property.Value.EnumerateObject())
            {
                var key = field.Name;
                if (kept.Contains(key))
                {
                    fields[key] = StoredJson.NodeOf(field.Value);
                }
            }
            document["fields"] = fields;
        }
        return document;
    }

    private static JsonObject ParseKeptFields(ref Utf8JsonReader reader, IReadOnlySet<string> kept, ref int size)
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
                var start = reader.TokenStartIndex;
                reader.Skip();
                size -= (int)(reader.BytesConsumed - start);
            }
        }
        return fields;
    }

    /// <summary>
    /// The stored field keys a selection returns from an entry of <paramref name="type"/>: every selected field's
    /// <see cref="FieldSchema.ReadKeys"/> (aliases, earlier and newer keys included) and the type's computed values;
    /// null when it returns every field (or has no known type, which returns no fields). A field whose visibility doesn't
    /// admit the reader is never read either. Computed fields are kept so <see cref="ComputedValues.Keep"/> and a
    /// projection can copy them; a new computed property added by code before a schema plan applies may ask for the
    /// type's visible fields as computed inputs until its stored value exists.
    /// </summary>
    private IReadOnlySet<string>? KeptKeys(ContentTypeSchema? type, Selection selection) => selection.KeptKeys(Schema, type, scope.Reader);

    private static bool Selected(Selection selection, FieldSchema field) =>
        selection.IncludesAll
        || selection.Fields.Any(p => !p.Value.ComputedInput && field.GoesBy(p.Key));

    /// <summary>Whether a selection returns a field's value (a computed input is not returned).</summary>
    private static bool Returned(Selection? selection, FieldSchema field) =>
        selection is null
        || selection.IncludesAll
        || selection.Fields.Any(p => !p.Value.ComputedInput && field.GoesBy(p.Key));

    /// <summary>
    /// Whether a selection reads a visible field only as a computed value's input: it isn't returned under <c>*</c>
    /// (a field an include returns whole still stays in the document, and a hidden field is never read at all).
    /// </summary>
    private bool ComputedInputOnly(Selection? selection, FieldSchema field) =>
        selection is not null
        && !selection.IncludesAll
        && selection.Fields.Any(p => p.Value.ComputedInput && field.GoesBy(p.Key))
        && (field.Visibility is null || field.Admits(scope.Reader));

    /// <summary>The keys the selection's top level keeps: those it names, and the current key of a field named by an earlier one. Null for every field.</summary>
    private static HashSet<string>? Projected(Node node)
    {
        if (node.Selection.IncludesAll || node.Projected is not null)
        {
            return node.Projected;
        }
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
        return node.Projected = selected;
    }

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
            var fields = Projected(node) is { } projected
                ? node.Type.UpgradeTaking(stored, f => projected.Contains(f.Key) || node.Selection.Fields.Keys.Any(f.GoesBy))
                : node.Type.UpgradeTaking(stored);
            ComputedValues.Keep(node.Type, stored, fields);
            if (node.Type.Manifest.AssetKind is not null && fields["blob"] is JsonObject blob && (scope.AssetUrls ?? engine.AssetUrls) is { } assets)
            {
                // An asset read whole (or expanded) carries its file's URL in its blob value, signed when the asset is restricted.
                var url = assets.File(node.Hit.EntryId, blob);
                blob["url"] = scope.RestrictedAssets is { } signer ? signer.Bind(url, node.Hit.EntryId, blob, node.Hit.Visibility) : url;
            }
            node.Fields = fields;
        }
        var urls = FindUrls(nodes);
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
            if (Projected(node) is { } selected)
            {
                foreach (var key in node.Fields.Select(p => p.Key).ToList())
                {
                    if (!selected.Contains(key))
                    {
                        node.Fields.Remove(key);
                    }
                }
            }
        }

        // Stubs, links and shared components: one lookup per round for the whole level, per reading locale's chain.
        var loaded = new Dictionary<(string Locale, Guid Id), ReferencedRow>();
        // References resolve in the locale being read, also from a document served by its fallback chain: the target in
        // that locale when it is live there, else the next of its reading chain. With a host per locale a URL is the reading locale's
        // (its canonical route, else its fallback route, what that locale's host serves) where it has one.
        foreach (var group in nodes.Where(n => n.Type is not null).GroupBy(n => n.RequestedLocale))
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
            // as stored, and what its components and objects hold. What expanding brings in (a shared component's fields) isn't known,
            // and is walked.
            foreach (var node in group.Where(n => !n.Lent && n.Plain))
            {
                // A value is known before the walk comes to what is in it.
                foreach (var (field, parent) in ValueWalker.Values(Schema, node.Type!, node.Fields, _richText))
                {
                    if (field.Kind == FieldKind.RichText && parent[field.Key] is JsonObject doc)
                    {
                        _richText.AddPlain(doc);
                    }
                }
            }
            // Computed inputs are expanded for the model too: references respect the target's visibility and keep their
            // cache tags, but targets that only an input reads don't make the answer restricted. Visible fields an
            // include returns whole are returned, not treated as inputs.
            var computedInputs = new List<(Node Node, List<(string Key, JsonNode? Value)> Saved, JsonObject Values)>();
            foreach (var node in group)
            {
                var keys = new HashSet<string>(StringComparer.Ordinal);
                foreach (var (key, chosen) in node.Selection.Fields)
                {
                    if (!chosen.ComputedInput)
                    {
                        continue;
                    }
                    var field = node.Type!.FindField(key) ?? node.Type.FindByAlias(key)
                        ?? node.Type.Computed.FirstOrDefault(c => c.Key == key);
                    if (field is null || ComputedInputOnly(node.Selection, field))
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
                    computedInputs.Add((node, saved, values));
                }
            }
            await ExpandAsync([.. group.Select(n => ((IFieldSet)n.Type!, n.Fields))], group.Key, loaded, expanded).ConfigureAwait(false);
            if (computedInputs.Count > 0)
            {
                await ExpandAsync([.. computedInputs.Select(m => ((IFieldSet)m.Node.Type!, m.Values))], group.Key, loaded, null, markRestricted: false).ConfigureAwait(false);
                foreach (var (node, saved, values) in computedInputs)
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
            Walk(node.Type!, node.Fields, node.Selection, node.RequestedLocale, pending, depth);
            if (scope.Stega)
            {
                // After selection, before aliases copy values: expanded references are marked as entries of their own.
                StegaMarker.Mark(Schema, node.Type!, node.Fields, node.Hit.EntryId, node.Locale);
            }
            PublishedReads.AddAliases(node.Type!, node.Fields, _richText);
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
                    var document = ParseDocument(json, type, childSelection, out var size, out var plain);
                    _budget.Take(size);
                    children.Add(new Node(hit, type, document, plain, childSelection, item.Locale));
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

        await SetUrlsAsync(nodes, urls).ConfigureAwait(false);
        foreach (var node in nodes)
        {
            node.Document["fields"] = node.Fields;
            if (node.Document["sys"] is JsonObject sys)
            {
                sys["requestedLocale"] = node.RequestedLocale;
                if (scope.Hints && node.Type is { } hintType)
                {
                    sys["hints"] = HintMarker.Hints(Schema, hintType, node.Fields, node.Hit.EntryId, scope.Reader, scope.PreviewLanguage, _removed, node.Selection);
                }
            }
        }
    }

    /// <summary>
    /// Expands the references in several values read in one locale (stubs, links, shared components), keeping the documents
    /// loaded for them in <paramref name="loaded"/>. Targets resolve in that reading locale's reading chain, and on a site
    /// with a host per locale their URLs are that locale's where it has one. The targets of the fields in
    /// <paramref name="expanded"/> (and shared components) are loaded whole, the others as stubs show them.
    /// </summary>
    private async ValueTask ExpandAsync(IReadOnlyList<(IFieldSet Set, JsonObject Values)> targets, string readLocale,
        Dictionary<(string Locale, Guid Id), ReferencedRow> loaded, HashSet<string>? expanded = null, bool markRestricted = true)
    {
        var chain = Schema.ReadingChain(Site, readLocale);
        var urls = UrlsIn(readLocale);
        await ReferenceExpander.ExpandAllAsync(Schema, targets, async (ids, whole, token) =>
        {
            var rows = await LoadReferencedAsync(chain, urls, ids, whole, token).ConfigureAwait(false);
            var known = new Dictionary<Guid, ReferencedEntry>(rows.Count);
            foreach (var row in rows)
            {
                // The document is the same whichever locale's URL the row carries.
                loaded[(readLocale, row.Id)] = row;
                if (ReferencedEntryOf(row, readLocale, markRestricted) is { } entry)
                {
                    known[row.Id] = entry;
                    if (row.AnchorRouteId is { } anchor)
                    {
                        // The URL hangs off an anchor: moving the anchor changes it without a publish of the entry.
                        _tags.Add($"a:{anchor}");
                    }
                    if (urls is not null && row.Locale != readLocale)
                    {
                        // A document from another locale than the one read in: its URL is (or may become) the reading
                        // locale's route, which moves with that locale's routes (a fallback route appearing, the
                        // reading locale's variant published or hidden), not with a publish of this document, and
                        // routing purges the entry's tag when it does.
                        _tags.Add($"e:{row.Id}");
                    }
                    if (Schema.FindType(row.Type) is { IsComponent: true })
                    {
                        // A shared component's fields are part of the response, so its changes must purge it.
                        _tags.Add($"e:{row.Id}");
                    }
                    if (markRestricted)
                    {
                        if (row.Visibility != Reader.PublicVisibility)
                        {
                            Restricted = true;
                        }
                        if (row.UrlInReadLocale && row.UrlVisibility is { } urlVisibility && urlVisibility != Reader.PublicVisibility)
                        {
                            // The URL serves a document only some readers see (they see it, or it wouldn't be here).
                            Restricted = true;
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
            RichText = _richText, Budget = _budget,
            Removed = _removed is null ? null : (parent, key) => _removed.Add((parent, key)),
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// A referenced row as the expander sees it: null when it isn't live in the chain or is hidden from this reader. A
    /// stub of an ordinary entry only carries its title and URL, so it is read with a JsonDocument and no JsonNode tree;
    /// a whole entry, or an asset or component stub (whose fields are read), is parsed as a node.
    /// </summary>
    private ReferencedEntry? ReferencedEntryOf(ReferencedRow row, string readLocale, bool markRestricted)
    {
        if (row.DocumentJson is not { } referenced || !scope.Reader.Sees(row.Visibility))
        {
            return null;
        }
        var type = Schema.FindType(row.Type);
        if (!row.Whole && (type is null || (type.Kind != ContentTypeKind.Asset && !type.IsComponent)))
        {
            string? title = null, url = null;
            using var parsed = JsonDocument.Parse(referenced, StoredJson.Options);
            var root = parsed.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }
            if (root.TryGetProperty("sys", out var sys) && sys.ValueKind == JsonValueKind.Object)
            {
                if (sys.TryGetProperty("title", out var titleValue) && titleValue.ValueKind == JsonValueKind.String)
                {
                    title = titleValue.GetString();
                }
                if (row.Url is null && sys.TryGetProperty("url", out var urlValue) && urlValue.ValueKind == JsonValueKind.String)
                {
                    url = urlValue.GetString();
                }
            }
            if (type is not null && root.TryGetProperty("fields", out var fields) && fields.ValueKind == JsonValueKind.Object)
            {
                // The same visibility rule as HideFields (a stub only holds alt and blob), on a document we don't build.
                var restricted = Restricted;
                foreach (var field in type.DocumentFields)
                {
                    if (field.Visibility is null)
                    {
                        continue;
                    }
                    if (field.Admits(scope.Reader))
                    {
                        if (fields.TryGetProperty(field.Key, out _))
                        {
                            Restricted = true;
                        }
                    }
                }
                if (!markRestricted)
                {
                    Restricted = restricted;
                }
            }
            return new ReferencedEntry(row.Id, row.Type, title, row.Url ?? (scope.Source is StackSource ? null : url), true, null,
                row.UrlLocale ?? row.Locale) { Visibility = row.Visibility, Locale = row.Locale, Whole = row.Whole, Size = referenced.Length };
        }
        if (StoredJson.Parse(referenced) is not JsonObject target)
        {
            return null;
        }
        if (target["fields"] is JsonObject targetFields)
        {
            // A stub's values (an asset's alt) follow the target's field visibility too.
            var restricted = Restricted;
            HideFields(type, targetFields);
            if (!markRestricted)
            {
                Restricted = restricted;
            }
        }
        // The published document's own URL isn't the page's in a preview that leaves it without an address.
        var resolvedUrl = row.Url ?? (scope.Source is StackSource ? null : (string?)target["sys"]?["url"]);
        return new ReferencedEntry(row.Id, row.Type, (string?)target["sys"]?["title"], resolvedUrl, true, target["fields"] as JsonObject,
            row.UrlLocale ?? row.Locale) { Visibility = row.Visibility, Locale = row.Locale, Whole = row.Whole, Size = referenced.Length };
    }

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
        await ExpandAsync([.. values.Select(v => ((IFieldSet)type, v.Fields))], locale, []).ConfigureAwait(false);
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
    /// Leaves out the fields whose visibility doesn't admit the reader (M20-B, docs/spec/09-security.md#visibility-m20):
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
        foreach (var field in type.DocumentFields)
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
        var rows = new List<ReferencedRow>(ids.Count);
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
            foreach (var row in await ReadAsync(store => store.GetReferencedAsync(scope.Source, Site.Id, chain, missing, whole.Count == 0 ? [] : [.. whole.Intersect(missing)], urls, token)).ConfigureAwait(false))
            {
                scope.Cache.Add(key, row);
                rows.Add(row);
            }
        }
        return rows;
    }

    /// <summary>
    /// The reading locale's URLs (a site with a host per locale): its reading chain and what this reader sees, so a URL
    /// that serves a document the reader can't see falls back to the target's own. Null where paths name the locale.
    /// </summary>
    private ReadLocaleUrls? UrlsIn(string? locale) =>
        locale is null || Site.PathsNameLocale ? null : new ReadLocaleUrls(locale, Schema.ReadingChain(Site, locale), scope.Reader.Filter);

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
        // Lenders are read cut to the selected fields (and the reader's visibility); a restricted lender with a value only
        // for a field no candidate selection asks for isn't sent to the host or read by the shaper.
        // One type can appear at this level more than once with different selections (two references to the same target
        // selected differently, mixed per-type selections): union every candidate's kept keys for the type, and keep the
        // type whole if any candidate includes every field.
        var byType = new Dictionary<string, IReadOnlyList<string>?>(StringComparer.Ordinal);
        foreach (var group in candidates.GroupBy(n => n.Type!.Key, StringComparer.Ordinal))
        {
            var union = new HashSet<string>(StringComparer.Ordinal);
            var whole = false;
            foreach (var node in group)
            {
                var keys = node.Selection.KeptKeys(Schema, node.Type, scope.Reader);
                if (keys is null)
                {
                    whole = true;
                    break;
                }
                union.UnionWith(keys);
            }
            byType[group.Key] = whole ? null : [.. union.Order(StringComparer.Ordinal)];
        }
        var cut = byType.Values.Any(keys => keys is not null) ? new DocumentFieldCut(byType) : null;
        var ids = candidates.Select(n => n.Hit.EntryId).Distinct().ToList();
        var docs = await ReadAsync(store => store.GetDocumentsInLocalesAsync(scope.Source, Site.Id, ids, locales, ct, cut)).ConfigureAwait(false);
        // Only documents the reader may see lend their values.
        var byKey = docs.Where(d => scope.Reader.Sees(d.Visibility)).ToDictionary(d => (d.EntryId, d.Locale));
        foreach (var node in candidates)
        {
            // Each lender's document parsed once, in the chain's order, cut to the selected fields.
            var lenders = Site.Fallbacks(node.Locale)
                .Select(l => byKey.TryGetValue((node.Hit.EntryId, l), out var doc)
                    ? (Doc: doc, Fields: node.Type!.Upgrade(ParseDocument(doc.DocumentJson, node.Type, node.Selection, out _, out _)["fields"] as JsonObject))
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

    /// <summary>What a level's URLs are made from: its pages, and what the reading locales' hosts serve them at.</summary>
    private sealed record LevelUrls(List<Node> Pages, Dictionary<(string Locale, Guid Id), LocaleUrlRow> InLocale);

    /// <summary>Leaves the lookups of a level's URLs for its next read to take along: they need nothing that expanding it finds.</summary>
    private LevelUrls FindUrls(List<Node> nodes)
    {
        var urls = new LevelUrls([.. nodes.Where(n => n.Type is { IsPage: true } && n.Hit.SiteId == Site.Id)], []);
        var unknown = urls.Pages.Select(n => n.Hit.EntryId).Distinct().Where(id => !_routes.ContainsKey(id)).ToList();
        if (unknown.Count > 0)
        {
            Alongside(async store =>
            {
                var routes = (await store.GetCanonicalRoutesAsync(scope.Source, Site.Id, unknown, ct).ConfigureAwait(false)).ToLookup(r => r.EntryId);
                foreach (var id in unknown)
                {
                    _routes[id] = [.. routes[id]];
                }
            });
        }
        if (!Site.PathsNameLocale)
        {
            foreach (var group in urls.Pages.Where(n => n.Locale != n.RequestedLocale).GroupBy(n => n.RequestedLocale))
            {
                var ids = group.Select(n => n.Hit.EntryId).Distinct().ToList();
                Alongside(async store =>
                {
                    foreach (var row in await store.GetUrlsInLocaleAsync(scope.Source, Site.Id, ids, UrlsIn(group.Key)!, ct).ConfigureAwait(false))
                    {
                        urls.InLocale[(group.Key, row.EntryId)] = row;
                    }
                });
            }
        }
        return urls;
    }

    /// <summary>
    /// URLs and alternates of pages come from the routes (one lookup per level, <see cref="FindUrls"/>), so they follow anchor moves without
    /// rewriting documents. On a site whose paths name no locale (a host per locale) a page read from another locale's
    /// document than the one read in (served there from its fallback's content) takes the reading locale's URL, the one
    /// that locale's host serves it at, when the reader sees what it serves (as references do); its own URL is then one
    /// of its alternates. There <c>sys.locale</c> says which locale <c>sys.url</c> is in, the host to put it on.
    /// </summary>
    private async ValueTask SetUrlsAsync(List<Node> nodes, LevelUrls urls)
    {
        var (pages, inLocale) = urls;
        var hosts = !Site.PathsNameLocale;
        if (pages.Count > 0)
        {
            await ReadWaitingAsync().ConfigureAwait(false);
            foreach (var node in pages)
            {
                if (node.Document["sys"] is not JsonObject sys)
                {
                    continue;
                }
                var own = _routes[node.Hit.EntryId];
                var ownRoute = own.FirstOrDefault(r => r.Locale == node.Locale);
                var alternates = new JsonObject();
                if (hosts && inLocale.TryGetValue((node.RequestedLocale, node.Hit.EntryId), out var read))
                {
                    // The reading locale's host serves it here; its own URL (in its own locale) is an alternate.
                    sys["url"] = read.Path;
                    sys["locale"] = node.RequestedLocale;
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
                else if (scope.Source is StackSource)
                {
                    // Without an address in the preview: the document still has its published one.
                    sys["url"] = null;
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
