using System.Text.Json.Nodes;
using Aronia.Problems;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Content;

/// <summary>
/// Checks the references a write contains against storage, in one batch: every target exists, isn't deleted (unless
/// <c>keepsDeleted</c>, which sync uses for a target deleted here) and has a type the field allows. It fills in each
/// stored reference's <c>type</c>, so a value sent back with or without one stores the same.
/// </summary>
public static class ReferenceResolver
{
    /// <param name="layer">
    /// The changeset written to, whose created entries can be referenced; entries created in other changesets don't
    /// exist yet as far as the write is concerned.
    /// </param>
    /// <param name="siteId">
    /// The site of the entry written to, or null for a shared entry. A site-scoped entry may point to entries of its own
    /// site and to shared entries. A shared entry is served in every site, so it may point to a site-scoped entry only
    /// with an optional reference or a link (null where that site isn't the one read), never a required one.
    /// </param>
    public static ValueTask ResolveAsync(IContentStore store, IReadOnlyList<PendingReference> pending, ContentSchema schema, CancellationToken ct, Guid? layer = null, string? siteId = null) =>
        ResolveAsync(store, pending, schema, null, ct, layer, siteId);

    /// <param name="schema">
    /// The content model, for what a type may be: a target's type can be shared only if it may belong to no site.
    /// </param>
    /// <param name="known">
    /// Heads read beforehand of entries nobody else can change meanwhile (a plan's locked entries, <see cref="Plans.PlanEntries"/>):
    /// the targets among them aren't read again. Only entries that exist are in it; the others are read.
    /// </param>
    /// <param name="reads">
    /// Whether the actor reads a site (a site limit narrows reading, docs/spec/09-security.md#grant-limits-m21); null for every one. A reference refused
    /// for what its target in another site is, is refused as one to an entry that doesn't exist when they don't.
    /// </param>
    /// <param name="keepsDeleted">
    /// Whether sync keeps a reference to an entry deleted here as the source has it; publishing judges required references.
    /// </param>
    internal static async ValueTask ResolveAsync(IContentStore store, IReadOnlyList<PendingReference> pending, ContentSchema schema, IReadOnlyDictionary<Guid, EntryHead>? known, CancellationToken ct,
        Guid? layer = null, string? siteId = null, Func<string?, bool>? reads = null, bool keepsDeleted = false)
    {
        if (pending.Count == 0)
        {
            return;
        }
        var ids = pending.Select(p => Guid.Parse((string)p.Node["id"]!)).Distinct().ToList();
        IReadOnlyDictionary<Guid, EntryHead> heads;
        if (known is not null && ids.All(known.ContainsKey))
        {
            heads = known;
        }
        else if (known is not null && ids.Any(known.ContainsKey))
        {
            var read = new Dictionary<Guid, EntryHead>(await store.GetEntryHeadsAsync([.. ids.Where(id => !known.ContainsKey(id))], ct).ConfigureAwait(false));
            foreach (var id in ids.Where(known.ContainsKey))
            {
                read[id] = known[id];
            }
            heads = read;
        }
        else
        {
            heads = await store.GetEntryHeadsAsync(ids, ct).ConfigureAwait(false);
        }
        foreach (var reference in pending)
        {
            Check(reference, heads, schema, layer, siteId, reads, keepsDeleted);
        }
    }

    /// <summary>
    /// Checks one pending reference against <paramref name="heads"/> and fills in the target's type; the rule
    /// <see cref="ResolveAsync"/> applies to each, on its own so a check can collect every problem.
    /// </summary>
    /// <param name="keepsDeleted">Whether a target deleted here is accepted, as sync keeps a reference to it.</param>
    internal static void Check(PendingReference reference, IReadOnlyDictionary<Guid, EntryHead> heads, ContentSchema schema, Guid? layer, string? siteId, Func<string?, bool>? reads = null,
        bool keepsDeleted = false)
    {
        var id = Guid.Parse((string)reference.Node["id"]!);
        ProblemException Missing() => Invalid(reference, $"points to '{id}', which doesn't exist", "Point it to an existing entry, or restore the target first.");
        if (!heads.TryGetValue(id, out var head))
        {
            throw Missing();
        }
        // Of another site's entry an actor who doesn't read that site learns nothing: whatever is wrong with it, it isn't there.
        var unseen = head.SiteId is not null && head.SiteId != siteId && reads?.Invoke(head.SiteId) == false;
        if (head.CreatedIn is { } createdIn && createdIn != layer)
        {
            throw unseen ? Missing() : Invalid(reference, $"points to '{id}', which exists only in another changeset", "Publish that changeset first, or create the entry in this one.");
        }
        if (head.Lifecycle != "active" && !keepsDeleted)
        {
            throw unseen ? Missing() : Invalid(reference, $"points to '{id}', which is deleted", "Point it to an existing entry, or restore the target first.");
        }
        if (reference.AllowedTypes is { } allowed && !allowed.Contains(head.Type))
        {
            throw unseen ? Missing() : Invalid(reference, reference.Kind == ReferenceKind.Component
                ? $"refers to '{id}' as a shared '{allowed[0]}', but it is a '{head.Type}'"
                : FieldValues.WrongTarget(allowed, id, head.Type));
        }
        if (head.SiteId is { } targetSite && targetSite != siteId && (siteId is not null || reference.Required))
        {
            var message = siteId is not null
                ? $"points to '{id}' in the site '{targetSite}', but the entry belongs to the site '{siteId}'"
                : $"is required, so it can't point to '{id}' in the site '{targetSite}' from a shared entry, which every site serves";
            var hint = siteId is not null
                ? "Point it to an entry of the same site, or to a shared entry."
                : schema.FindType(head.Type)?.MayBelongToNoSite == true
                    ? $"Create the entry in the site '{targetSite}' (set `site`), point it to a shared entry, or make the field optional."
                    : $"Create the entry in the site '{targetSite}' (set `site`), or make the field optional.";
            throw unseen ? Missing() : Fail.Validation(ValidationReason.CrossSite, "A reference crosses sites", $"'{reference.FieldKey}' {message}.", hint,
                [new ProblemError(reference.Pointer, "crossSite", $"'{reference.FieldKey}' {message}")]);
        }
        if (ReferenceRules.TypeRefused(reference.Node, head.Type))
        {
            var given = ReferenceRules.Type(reference.Node);
            throw unseen ? Missing() : Invalid(reference, $"says '{id}' is a '{given}', but it is a '{head.Type}'", "Leave out 'type'; it is filled in from the target.");
        }
        reference.Node["type"] = head.Type;
    }

    private static ProblemException Invalid(PendingReference reference, string message, string? hint = null)
    {
        if (reference.Source is { } source)
        {
            message += $" ({source})";
        }
        return Fail.Validation(ValidationReason.FieldInvalid, "A field value is invalid", $"'{reference.FieldKey}' {message}.", hint,
            [new ProblemError(reference.Pointer, "fieldInvalid", $"'{reference.FieldKey}' {message}")]);
    }
}

/// <summary>
/// What a read knows about a referenced entry in the locale it reads: its type, its title and URL (and the locale the URL
/// is in: with a host per locale, the origin it is on), whether it is live (has a published document in the locale's
/// reading chain), and its published fields (for shared components and asset stubs).
/// </summary>
public sealed record ReferencedEntry(Guid Id, string Type, string? Title, string? Url, bool Live, JsonObject? Fields, string? UrlLocale = null)
{
    /// <summary>The effective visibility of the document read: a restricted asset's stub gets a signed URL (M20-C).</summary>
    public string Visibility { get; init; } = Query.Reader.PublicVisibility;

    /// <summary>
    /// The locale of the document read (the reading locale's, or one from its reading chain): a shared component carries
    /// it as <c>sys.locale</c>, so its fields can be addressed in its own entry. Null for one that isn't live.
    /// </summary>
    public string? Locale { get; init; }

    /// <summary>
    /// Whether <see cref="Fields"/> are the entry's document (whole, or cut by the read's selection), not only an asset
    /// stub's (<see cref="Storage.ReferencedRow.Whole"/>).
    /// </summary>
    public bool Whole { get; init; } = true;

    /// <summary>The length of the document read, as JSON: what a shared component counts for.</summary>
    public int Size { get; init; }
}

/// <summary>How references are returned.</summary>
/// <param name="DropNotLive">
/// Published reads: an optional reference to an entry that isn't live is <c>null</c> (and left out of lists). Authoring
/// reads keep every reference, with a null URL.
/// </param>
/// <param name="Assets">Builds asset stubs' URLs (null: no URLs).</param>
public sealed record ExpandOptions(bool DropNotLive, Media.IAssetUrls? Assets = null)
{
    /// <summary>Signs restricted assets' stub URLs (M20-C); null leaves them plain (a preview, or no assets served).</summary>
    public Media.RestrictedAssetSigner? RestrictedAssets { get; init; }

    /// <summary>The fields whose targets the caller returns as entries, not stubs: their documents are loaded whole. Null for none.</summary>
    public Func<FieldSchema, bool>? Whole { get; init; }

    /// <summary>
    /// Rich text values (the document objects themselves) the caller knows hold no internal link and no component: they aren't
    /// walked. Only values that were there before expanding can be known so: a shared component brings in rich text of its own,
    /// which is always walked. Null walks every value.
    /// </summary>
    public Func<JsonObject, bool>? PlainRichText { get; init; }

    /// <summary>
    /// Called when <see cref="DropNotLive"/> leaves a stored reference or component out (null or dropped), with the
    /// object it was a field of and its key, so preview hints don't call a value that existed empty.
    /// </summary>
    public Action<JsonObject, string>? Removed { get; init; }

    /// <summary>Counts what is brought in, and refuses an answer it is too much for. Null for a read of one entry that is never refused (authoring).</summary>
    public Query.ExpansionBudget? Budget { get; init; }
}

/// <summary>
/// Turns stored references into their wire form when a value is read: reference stubs (<c>{ id, type, sys: { title,
/// url, locale } }</c>), asset stubs, resolved links (<c>url</c> and <c>locale</c>), rich-text links with their target's
/// current URL (<c>sys.url</c> and <c>sys.locale</c>; the locale a URL is in says which origin it is on with a host per
/// locale, and is null without a URL), and shared
/// components with the shared entry's fields. Embedded components get <c>sys.ref: null</c>. Loading is batched per
/// nesting level, so a value costs one lookup per level of shared components. Those nested deeper than <see cref="MaxDepth"/>, and
/// those of one value past <see cref="MaxShared"/> or <see cref="MaxSharedSize"/>, stay as stored.
/// </summary>
public static class ReferenceExpander
{
    /// <summary>How deep shared components are expanded: one in the value itself, one in that one's fields, and so on.</summary>
    internal const int MaxDepth = ValueNormalizer.MaxComponentDepth + 1;

    /// <summary>How many shared components are expanded in one value, all levels together: the outer levels first, each in the value's order.</summary>
    internal const int MaxShared = 1_000;

    /// <summary>
    /// How much JSON shared components bring into one value, in characters, taken in the same order: the one that reaches it is
    /// the last. Far more than a page shows, and a quarter of what one answer may expand (<see cref="Query.QueryOptions.MaxExpandedSize"/>).
    /// </summary>
    internal const int MaxSharedSize = 4_000_000;

    /// <summary>What is left of a value's (or a group of values') shared components.</summary>
    private sealed class Room
    {
        public int Components;
        public long Size;

        /// <summary>Whether there is room for one more; the caller then says what it <see cref="Brought"/>.</summary>
        public bool Take() => Components-- > 0;

        public void Brought(int size)
        {
            Size -= size;
            if (Size <= 0)
            {
                Components = 0;
            }
        }
    }

    /// <summary>
    /// Loads the entries references point at: those in <paramref name="whole"/> (some of <paramref name="ids"/>) with all
    /// their fields, for shared components and what the caller expands; of the others only what a stub shows is needed.
    /// </summary>
    public delegate ValueTask<IReadOnlyDictionary<Guid, ReferencedEntry>> Loader(IReadOnlyCollection<Guid> ids, IReadOnlyCollection<Guid> whole, CancellationToken ct);

    /// <summary>Expands every reference in <paramref name="values"/> in place.</summary>
    public static ValueTask ExpandAsync(ContentSchema schema, IFieldSet set, JsonObject values, Loader load, ExpandOptions options, CancellationToken ct) =>
        ExpandAllAsync(schema, [(set, values)], load, options, ct);

    /// <summary>
    /// Expands every reference in several values at once (the items of a listing, the entries of one expansion depth):
    /// each round loads what all of them still need in one call, so a page costs one lookup per level of shared
    /// components, not one per item.
    /// </summary>
    public static ValueTask ExpandAllAsync(ContentSchema schema, IReadOnlyList<(IFieldSet Set, JsonObject Values)> targets, Loader load, ExpandOptions options, CancellationToken ct) =>
        ExpandAllAsync(schema, targets, load, options, ct, null);

    /// <param name="groups">
    /// When set, each target's index names the allowance it uses: targets in one group share one room of shared
    /// components and size. Null gives each target its own allowance.
    /// </param>
    internal static async ValueTask ExpandAllAsync(ContentSchema schema, IReadOnlyList<(IFieldSet Set, JsonObject Values)> targets, Loader load, ExpandOptions options,
        CancellationToken ct, IReadOnlyList<int>? groups)
    {
        var known = new Dictionary<Guid, ReferencedEntry>();
        var left = new Room[targets.Count];
        if (groups is null)
        {
            for (var i = 0; i < left.Length; i++)
            {
                left[i] = new Room { Components = MaxShared, Size = MaxSharedSize };
            }
        }
        else
        {
            var shared = new Dictionary<int, Room>();
            for (var i = 0; i < left.Length; i++)
            {
                if (!shared.TryGetValue(groups[i], out var room))
                {
                    shared[groups[i]] = room = new Room { Components = MaxShared, Size = MaxSharedSize };
                }
                left[i] = room;
            }
        }
        for (var round = 0; round <= MaxDepth; round++)
        {
            if (round == MaxDepth)
            {
                // The references and embedded components in the deepest level, without the shared components there.
                foreach (var room in left)
                {
                    room.Components = 0;
                    room.Size = 0;
                }
            }
            var wanted = new HashSet<Guid>();
            var whole = new HashSet<Guid>();
            // Listed once a round and before anything is replaced, so what a shared component brings in waits for the next round, which loads what it needs.
            var fields = new List<(FieldSchema Field, JsonObject Parent)>[targets.Count];
            for (var i = 0; i < fields.Length; i++)
            {
                fields[i] = [.. ValueWalker.Values(schema, targets[i].Set, targets[i].Values)];
            }
            // What each rich text's marks are, found once for the round: listing them and replacing them look at the same ones.
            var marks = new Dictionary<JsonObject, List<(JsonObject Attrs, JsonObject Ref)>>(ReferenceEqualityComparer.Instance);
            foreach (var (id, all) in fields.SelectMany((f, i) => Unexpanded(f, options.Whole, options.PlainRichText, left[i].Components, marks)))
            {
                // An entry a stub named in an earlier round is loaded again when a component needs its fields.
                if (!known.TryGetValue(id, out var have) || (all && !have.Whole))
                {
                    wanted.Add(id);
                    if (all)
                    {
                        whole.Add(id);
                    }
                }
            }
            if (wanted.Count > 0)
            {
                var loaded = await load(wanted, whole, ct).ConfigureAwait(false);
                foreach (var id in wanted)
                {
                    // An id storage doesn't know is returned as an unresolvable reference, never left in stored form.
                    known[id] = loaded.TryGetValue(id, out var entry) ? entry : new ReferencedEntry(id, "", null, null, false, null);
                }
            }
            var more = false;
            for (var i = 0; i < targets.Count; i++)
            {
                more |= Replace(schema, fields[i], known, options, ref left[i], marks);
            }
            if (!more)
            {
                return;
            }
        }
    }

    /// <summary>
    /// The ids of references not yet expanded, and whether the whole entry is needed (a shared component, a field the caller expands). Of the
    /// shared components only the first <paramref name="left"/>, which are those <see cref="Replace"/> takes: it goes through them in the same order.
    /// </summary>
    internal static IEnumerable<(Guid Id, bool Whole)> Unexpanded(ContentSchema schema, IFieldSet set, JsonObject values, Func<FieldSchema, bool>? expanded, Func<JsonObject, bool>? plain, int left) =>
        Unexpanded(ValueWalker.Values(schema, set, values), expanded, plain, left);

    private static IEnumerable<(Guid Id, bool Whole)> Unexpanded(IEnumerable<(FieldSchema Field, JsonObject Parent)> fields, Func<FieldSchema, bool>? expanded, Func<JsonObject, bool>? plain, int left,
        Dictionary<JsonObject, List<(JsonObject Attrs, JsonObject Ref)>>? marks = null)
    {
        foreach (var (field, parent) in fields)
        {
            var value = parent[field.Key];
            var whole = expanded?.Invoke(field) == true;
            switch (field.Kind)
            {
                case FieldKind.Ref or FieldKind.Asset when IsStored(value):
                    yield return (Id(value!), whole);
                    break;
                case FieldKind.Refs when value is JsonArray items:
                    for (var i = 0; i < items.Count; i++)
                    {
                        if (IsStored(items[i]))
                        {
                            yield return (Id(items[i]!), whole);
                        }
                    }
                    break;
                case FieldKind.Link when value is JsonObject { } link && (string?)link["kind"] == "internal" && IsStored(link["ref"]):
                    yield return (Id(link["ref"]!), whole);
                    break;
                case FieldKind.RichText when value is JsonObject doc && plain?.Invoke(doc) != true:
                    foreach (var (_, node) in MarksOf(doc, marks))
                    {
                        if (IsStored(node))
                        {
                            yield return (Id(node), false);
                        }
                    }
                    foreach (var (attrs, _, _) in ValueWalker.RichTextComponents(doc, ""))
                    {
                        if (attrs["ref"] is JsonValue sharedNode && !attrs.ContainsKey("sys") && left-- > 0)
                        {
                            yield return (Guid.Parse(sharedNode.GetValue<string>()), true);
                        }
                    }
                    break;
                case FieldKind.Component when value is JsonObject item && NeedsExpansion(item) && item["ref"] is JsonValue shared && left-- > 0:
                    yield return (Guid.Parse(shared.GetValue<string>()), true);
                    break;
                case FieldKind.Components when value is JsonArray items:
                    foreach (var item in items.OfType<JsonObject>().Where(NeedsExpansion))
                    {
                        if (item["ref"] is JsonValue sharedItem && left-- > 0)
                        {
                            yield return (Guid.Parse(sharedItem.GetValue<string>()), true);
                        }
                    }
                    break;
            }
        }
    }

    /// <summary>A rich text document's link marks, found once for the round when <paramref name="marks"/> is given.</summary>
    private static List<(JsonObject Attrs, JsonObject Ref)> MarksOf(JsonObject doc, Dictionary<JsonObject, List<(JsonObject Attrs, JsonObject Ref)>>? marks)
    {
        if (marks is null)
        {
            return ValueWalker.RichTextLinkMarks(doc);
        }
        if (!marks.TryGetValue(doc, out var found))
        {
            marks[doc] = found = ValueWalker.RichTextLinkMarks(doc);
        }
        return found;
    }

    /// <summary>Replaces what can be replaced with what is known. Returns whether that brought in a shared component's fields, which may hold references of their own.</summary>
    private static bool Replace(ContentSchema schema, List<(FieldSchema Field, JsonObject Parent)> fields, Dictionary<Guid, ReferencedEntry> known, ExpandOptions options, ref Room left,
        Dictionary<JsonObject, List<(JsonObject Attrs, JsonObject Ref)>>? marks = null)
    {
        var more = false;
        foreach (var (field, parent) in fields)
        {
            var key = field.Key;
            var value = parent[key];
            switch (field.Kind)
            {
                case FieldKind.Ref or FieldKind.Asset when IsStored(value) && known.TryGetValue(Id(value!), out var target):
                    if (!target.Live && options.DropNotLive)
                    {
                        options.Removed?.Invoke(parent, key);
                        parent[key] = null;
                    }
                    else
                    {
                        parent[key] = Stub(target, field.Kind == FieldKind.Asset, value, options);
                    }
                    break;
                case FieldKind.Refs when value is JsonArray items && items.Any(IsStored):
                {
                    var result = new JsonArray();
                    foreach (var item in items)
                    {
                        if (IsStored(item) && known.TryGetValue(Id(item!), out var entry))
                        {
                            if (entry.Live || !options.DropNotLive)
                            {
                                result.Add((JsonNode)Stub(entry, false, item, options));
                            }
                        }
                        else
                        {
                            result.Add(item?.DeepClone());
                        }
                    }
                    parent[key] = result;
                    break;
                }
                case FieldKind.Link when value is JsonObject link:
                    if ((string?)link["kind"] == "external" && !link.ContainsKey("url"))
                    {
                        parent[key] = new JsonObject { ["kind"] = "external", ["href"] = link["href"]?.DeepClone(), ["url"] = link["href"]?.DeepClone() };
                    }
                    else if ((string?)link["kind"] == "internal" && IsStored(link["ref"]) && known.TryGetValue(Id(link["ref"]!), out var linked))
                    {
                        parent[key] = !linked.Live && options.DropNotLive ? null : new JsonObject
                        {
                            ["kind"] = "internal",
                            ["ref"] = Stub(linked, false, link["ref"], options),
                            ["anchor"] = link["anchor"]?.DeepClone(),
                            ["query"] = link["query"]?.DeepClone(),
                            ["url"] = LinkUrl(linked, (string?)link["query"], (string?)link["anchor"]),
                            ["locale"] = linked.Url is null ? null : linked.UrlLocale,
                        };
                    }
                    break;
                case FieldKind.RichText when value is JsonObject doc && options.PlainRichText?.Invoke(doc) != true:
                    foreach (var (attrs, node) in MarksOf(doc, marks))
                    {
                        if (IsStored(node) && known.TryGetValue(Id(node), out var richTarget))
                        {
                            options.Budget?.Take(StubSize(richTarget, false));
                            node["sys"] = StubSys(richTarget);
                            attrs["url"] = LinkUrl(richTarget, (string?)attrs["query"], (string?)attrs["anchor"]);
                        }
                    }
                    // A shared component node gets its entry's fields (or leaves the document when it isn't live).
                    if (doc["content"] is JsonArray blocks)
                    {
                        for (var i = 0; i < blocks.Count; i++)
                        {
                            if (blocks[i] is JsonObject { } block && (string?)block["type"] == "component" && block["attrs"] is JsonObject attrs &&
                                attrs["ref"] is JsonValue sharedNode && !attrs.ContainsKey("sys") && left.Take())
                            {
                                var component = known[Guid.Parse(sharedNode.GetValue<string>())];
                                if (!component.Live && options.DropNotLive)
                                {
                                    blocks.RemoveAt(i--);
                                    options.Removed?.Invoke(parent, key);
                                }
                                else
                                {
                                    left.Brought(component.Size);
                                    options.Budget?.Take(component.Size);
                                    var componentType = schema.FindType((string?)attrs["componentType"] ?? "");
                                    attrs["fields"] = component.Fields is null ? null : componentType?.Upgrade(component.Fields) ?? (JsonObject)component.Fields.DeepClone();
                                    attrs["sys"] = SharedSys(component);
                                    more = true;
                                }
                            }
                        }
                    }
                    break;
                case FieldKind.Component when value is JsonObject item && NeedsExpansion(item):
                    if (item["ref"] is JsonValue && !left.Take())
                    {
                        break;
                    }
                    more |= item.ContainsKey("ref");
                    var expandedComponent = ExpandComponent(schema, item, known, options, ref left);
                    if (expandedComponent is null)
                    {
                        options.Removed?.Invoke(parent, key);
                    }
                    parent[key] = expandedComponent;
                    break;
                case FieldKind.Components when value is JsonArray items:
                {
                    var expanding = false;
                    for (var i = 0; i < items.Count && !expanding; i++)
                    {
                        expanding = items[i] is JsonObject item && NeedsExpansion(item);
                    }
                    if (!expanding)
                    {
                        break;
                    }
                    for (var i = 0; i < items.Count;)
                    {
                        if (items[i] is not JsonObject item)
                        {
                            items.RemoveAt(i);
                            continue;
                        }
                        if (!NeedsExpansion(item) || (item["ref"] is JsonValue && !left.Take()))
                        {
                            i++;
                            continue;
                        }
                        var expandedItem = ExpandComponent(schema, item, known, options, ref left);
                        if (expandedItem is null)
                        {
                            options.Removed?.Invoke(parent, key);
                            items.RemoveAt(i);
                            continue;
                        }
                        more |= item.ContainsKey("ref");
                        items[i] = expandedItem;
                        i++;
                    }
                    break;
                }
            }
        }
        return more;
    }

    /// <summary>
    /// The inverse, in place: values as a read returned them, as they were written. References, links and rich-text links
    /// keep the target's id (and what the link itself says), a shared component its reference.
    /// </summary>
    public static void Collapse(ContentSchema schema, IFieldSet set, JsonObject values)
    {
        foreach (var site in ValueWalker.Fields(schema, set, values).ToList())
        {
            switch (site.Field.Kind)
            {
                case FieldKind.Ref or FieldKind.Asset:
                    ToId(site.Value);
                    break;
                case FieldKind.Refs when site.Value is JsonArray items:
                    foreach (var item in items)
                    {
                        ToId(item);
                    }
                    break;
                case FieldKind.Link when site.Value is JsonObject link:
                    ToId(link["ref"]);
                    link.Remove("url");
                    link.Remove("locale");
                    break;
                case FieldKind.RichText when site.Value is JsonObject doc:
                    foreach (var (attrs, target) in ValueWalker.RichTextLinkMarks(doc))
                    {
                        ToId(target);
                        attrs.Remove("url");
                    }
                    foreach (var (attrs, _, _) in ValueWalker.RichTextComponents(doc, ""))
                    {
                        ToStored(attrs);
                    }
                    break;
                case FieldKind.Component when site.Value is JsonObject component:
                    ToStored(component);
                    break;
                case FieldKind.Components when site.Value is JsonArray components:
                    foreach (var component in components.OfType<JsonObject>())
                    {
                        ToStored(component);
                    }
                    break;
            }
        }

        static void ToId(JsonNode? node)
        {
            if (node is JsonObject target)
            {
                foreach (var key in target.Select(p => p.Key).Where(k => k != "id").ToList())
                {
                    target.Remove(key);
                }
            }
        }

        static void ToStored(JsonObject component)
        {
            var shared = component["ref"] ?? component["sys"]?["ref"];
            component.Remove("sys");
            if (shared is JsonValue id)
            {
                component.Remove("fields");
                component["ref"] = id.DeepClone();
            }
        }
    }


    private static bool NeedsExpansion(JsonObject item) => !item.ContainsKey("sys");

    /// <summary>A link's address: the target's URL with its query and anchor, or null when the target has none.</summary>
    internal static string? LinkUrl(ReferencedEntry target, string? query, string? anchor) =>
        target.Url is { } url
            ? url + (query is { Length: > 0 } q ? "?" + q : "") + (anchor is { Length: > 0 } a ? "#" + a : "")
            : null;

    /// <summary>An embedded component with <c>sys.ref: null</c>, or a shared one resolved to its entry's fields.</summary>
    private static JsonObject? ExpandComponent(ContentSchema schema, JsonObject item, Dictionary<Guid, ReferencedEntry> known, ExpandOptions options, ref Room left)
    {
        if (item["ref"] is not JsonValue shared)
        {
            // Taken, not copied: the item is replaced by what is made of it, and a nested one would be copied once a level.
            var fields = item["fields"];
            item.Remove("fields");
            return new JsonObject
            {
                ["key"] = item["key"]?.DeepClone(),
                ["type"] = item["type"]?.DeepClone(),
                ["sys"] = new JsonObject { ["ref"] = null },
                ["fields"] = fields ?? new JsonObject(),
            };
        }
        var id = Guid.Parse(shared.GetValue<string>());
        var entry = known[id];
        if (!entry.Live && options.DropNotLive)
        {
            return null;
        }
        left.Brought(entry.Size);
        options.Budget?.Take(entry.Size);
        var type = schema.FindType((string)item["type"]!);
        return new JsonObject
        {
            ["key"] = item["key"]?.DeepClone(),
            ["type"] = item["type"]?.DeepClone(),
            ["sys"] = SharedSys(entry),
            ["fields"] = entry.Fields is null ? null : type?.Upgrade(entry.Fields) ?? (JsonObject)entry.Fields.DeepClone(),
        };
    }

    /// <summary>A shared component's <c>sys</c>: its entry's id, and the locale of the document read where the read knows it.</summary>
    private static JsonObject SharedSys(ReferencedEntry entry)
    {
        var sys = new JsonObject { ["ref"] = entry.Id.ToString() };
        if (entry.Locale is { } locale)
        {
            sys["locale"] = locale;
        }
        return sys;
    }

    /// <summary>A reference stub: enough to render a link. An asset stub adds what an image needs.</summary>
    private static JsonObject Stub(ReferencedEntry entry, bool asset, JsonNode? stored, ExpandOptions options)
    {
        options.Budget?.Take(StubSize(entry, asset));
        var stub = new JsonObject
        {
            ["id"] = entry.Id.ToString(),
            ["type"] = entry.Type.Length > 0 ? entry.Type : stored?["type"]?.DeepClone(),
            ["sys"] = StubSys(entry),
        };
        if (asset)
        {
            // What rendering the file needs, from the asset's published blob value (null until it has one).
            var blob = entry.Live ? entry.Fields?["blob"] as JsonObject : null;
            var url = blob is null ? null : options.Assets?.File(entry.Id, blob);
            stub["url"] = options.RestrictedAssets is { } signer ? signer.Bind(url, entry.Id, blob, entry.Visibility) : url;
            stub["mediaType"] = blob?["mediaType"]?.DeepClone();
            stub["width"] = blob?["width"]?.DeepClone();
            stub["height"] = blob?["height"]?.DeepClone();
            stub["duration"] = blob?["duration"]?.DeepClone();
            stub["createdAt"] = blob?["createdAt"]?.DeepClone();
            stub["alt"] = entry.Fields?["alt"] is JsonValue alt ? alt.DeepClone() : null;
            stub["decorative"] = entry.Fields?["decorative"] is JsonValue decorative && decorative.TryGetValue<bool>(out var isDecorative) && isDecorative;
            stub["focalPoint"] = blob?["focalPoint"]?.DeepClone();
            // A ThumbHash placeholder is computed from the blob in v1.
            stub["placeholder"] = null;
        }
        return stub;
    }

    /// <summary>The size of a stub's JSON: what is about as long in every one (keys, ids, an asset's numbers and URL), and its texts; a link has the URL twice.</summary>
    private static long StubSize(ReferencedEntry entry, bool asset) =>
        (asset ? 530 : 150) + (entry.Title?.Length ?? 0) + (2 * (entry.Url?.Length ?? 0)) +
        (asset && entry.Fields?["alt"] is JsonValue alt && alt.TryGetValue<string>(out var text) ? text.Length : 0);

    /// <summary>A stub's <c>sys</c>: the entry's title, its URL where it is live, and the locale that URL is in.</summary>
    private static JsonObject StubSys(ReferencedEntry entry)
    {
        var url = entry.Live ? entry.Url : null;
        return new JsonObject { ["title"] = entry.Title, ["url"] = url, ["locale"] = url is null ? null : entry.UrlLocale };
    }

    private static bool IsStored(JsonNode? node) => node is JsonObject obj && obj.ContainsKey("id") && !obj.ContainsKey("sys");

    private static Guid Id(JsonNode node) => Guid.Parse((string)node["id"]!);
}
