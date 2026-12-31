using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Json;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Operations.Entries;

/// <summary>
/// Future published state: what is published now (read from storage), with the after-states of changes laid over it
/// in order. A publish validates against the state that includes its own change, so rules that span entries (required
/// references, <c>[Unique]</c>, routes, live children) see every entry the publish changes as it will be. Scheduled
/// changesets are validated against the state that includes every change due before them
/// (docs/spec/03-content-model.md#scheduled-changesets-are-future-published-state).
/// </summary>
/// <remarks>
/// Only published facts of the overlaid entries matter: their parts' published versions, lifecycle and placement, and
/// the routes planned for them. Their drafts are ignored.
/// </remarks>
internal sealed class FutureState
{
    private readonly OperationContext _ctx;
    private readonly Dictionary<Guid, LoadedEntry> _entries;
    private readonly Dictionary<Guid, IReadOnlyList<RouteRow>> _routes;
    private readonly Dictionary<Guid, IReadOnlyList<RouteRow>> _redirects;
    private readonly Dictionary<(Guid Root, string SiteId, string Locale), MovedSection> _sections;
    private readonly Dictionary<Guid, (RouteRow Anchor, string? Path)> _anchors;

    // Where the changes so far leave the reference prefixes of the overlaid entries, for one that makes no path any more (AnchorPathAsync).
    private readonly Dictionary<(string SiteId, string Locale, string Key, Guid Entry), string> _prefixes;
    private readonly StoredCache _stored;

    // The state the present change is laid over, which tells where a page was before it; null when that is what is stored.
    private FutureState? _before;

    // The sections of _sections by where they are now; made when first asked after one was added or removed.
    private ILookup<(string, string, string), MovedSection>? _sectionsAt;

    // The redirect routes in _redirects, by where they are from: at most one each, since planning refuses a second.
    private readonly Dictionary<(string SiteId, string Locale, string Path, bool Prefix), RouteRow> _redirectsFrom;

    // Who plans a canonical route at each full path, by id; made when first asked after the routes were planned.
    private Dictionary<(string, string, string), List<Guid>>? _planned;

    // The overlaid entries' required references, by the entry they point to; made when first asked after an entry was applied.
    private ILookup<Guid, ReferenceRow>? _requiring;

    // The overlaid entries that will be live with each value of a [Unique] field, by id; a field's made when first asked after an entry was applied.
    private Dictionary<(string Type, string? SiteId, string Locale, string Field), Dictionary<JsonNode, List<Guid>>>? _values;

    // The overlaid singletons without a key, by type and site; made when first asked after an entry was applied.
    private Dictionary<(string Type, string SiteId), Guid>? _singletons;

    // The first other live entry storage has with a value of a [Unique] field (null for none), by type, site, locale, field and its stored key;
    // read when first asked (FindDuplicateAsync), and again once another entry is laid over the state, whose entries it leaves out.
    private readonly Dictionary<(string Type, string? SiteId, string Locale, string Field, string StoredField), Dictionary<JsonNode, Guid?>> _duplicates = [];

    // The overlaid entries' children by parent, made when first asked after an entry was applied.
    private Dictionary<Guid, HashSet<Guid>>? _children;

    private DateTimeOffset? _at;

    /// <summary>Stored facts read during validation, which don't change until the publish writes.</summary>
    private sealed class StoredCache
    {
        public Dictionary<(string, string, Guid), RouteRow?> Canonical { get; } = [];
        public Dictionary<Guid, PlacementRow?> Placements { get; } = [];

        /// <summary>Entry rows read in bulk (<see cref="PrefetchTreeAsync"/>).</summary>
        public Dictionary<Guid, EntryRow> Rows { get; } = [];
        public Dictionary<Guid, string> Effective { get; } = [];
        public Dictionary<(string, string?, string), Guid?> Singletons { get; } = [];

        /// <summary>By site, the live manual redirects' stored routes by where they are from (<see cref="StoredRedirectsAsync"/>).</summary>
        public Dictionary<string, ILookup<(string Locale, string Path, bool Prefix), RouteRow>> Redirects { get; } = new(StringComparer.Ordinal);

        /// <summary>By site, the locale of each live manual redirect's stored route (<see cref="StoredRedirectLocalesAsync"/>).</summary>
        public Dictionary<string, IReadOnlyDictionary<Guid, string>> RedirectLocales { get; } = [];

        /// <summary>Entries whose stored routes were read in bulk (<see cref="PrefetchRoutesAsync"/>): a route missing for them is none.</summary>
        public Dictionary<Guid, IReadOnlyList<RouteRow>> Routes { get; } = [];

        /// <summary>The stored canonical routes at full paths, read in bulk (<see cref="PrefetchHoldersAsync"/>).</summary>
        public Dictionary<(string, string, string), IReadOnlyList<RouteRow>> Holders { get; } = [];

        /// <summary>The types of entries references may point to wrongly, read in bulk (<see cref="PrefetchTargetTypesAsync"/>); null for one that doesn't exist.</summary>
        public Dictionary<Guid, string?> TargetTypes { get; } = [];

        /// <summary>The published references to entries (<see cref="PrefetchReferrersAsync"/>), but for an entry's own to itself.</summary>
        public Dictionary<Guid, IReadOnlyList<StoredReferrer>> Referrers { get; } = [];

        /// <summary>
        /// The required references each after-state's published values hold (<see cref="RequiredOf"/>), to the entry itself too: of the instance, not the entry, so
        /// one laid over it later has its own, while the copies of a state that share it walk its values once.
        /// </summary>
        public Dictionary<LoadedEntry, IReadOnlyList<ReferenceRow>> Required { get; } = new(ReferenceEqualityComparer.Instance);

        /// <summary>The shared components entries' published values hold (<see cref="SharedComponentsAsync"/>).</summary>
        public Dictionary<Guid, IReadOnlyList<Guid>> SharedComponents { get; } = [];

        public Dictionary<string, IReadOnlyList<RouteRow>> SiteAnchors { get; } = new(StringComparer.Ordinal);
        public Dictionary<Guid, IReadOnlyList<RouteRow>> EntryAnchors { get; } = [];

        /// <summary>The published values routes are made of (<see cref="PublishedValueAsync"/>): a settings type's mount page, a category's slug.</summary>
        public Dictionary<(Guid, string SiteId, string Locale, string Field), JsonNode?> Values { get; } = [];

        /// <summary>Parts with an end time, by entry (<see cref="PrefetchPublishUntilAsync"/>): read once for ids asked.</summary>
        public Dictionary<Guid, IReadOnlyList<PartUntilRow>> PublishUntil { get; } = [];

        /// <summary>Stored live documents by entry (<see cref="LiveDocumentsAsync"/>): read once, filtered by the state's <see cref="At"/>.</summary>
        public Dictionary<Guid, IReadOnlyList<DocumentKey>> LiveDocuments { get; } = [];

        /// <summary>Active entries' types and variant locales in a layer (<see cref="PrefetchEntryVariantsAsync"/>), by entry and layer; null for a deleted or missing entry.</summary>
        public Dictionary<(Guid Entry, Guid? Layer), EntryVariantsRow?> EntryVariants { get; } = [];

        /// <summary>Stored placed descendants by entry (<see cref="SubtreesAsync"/>): read once for ids asked.</summary>
        public Dictionary<Guid, IReadOnlyList<Guid>> Subtrees { get; } = [];

        /// <summary>Stored routed children by entry, site and locale (<see cref="PrefetchRoutedChildrenAsync"/>).</summary>
        public Dictionary<(Guid Entry, string SiteId, string Locale), IReadOnlyList<Guid>> RoutedChildren { get; } = [];
    }

    /// <summary>A published reference as stored; once settled, required as the model says now.</summary>
    private sealed class StoredReferrer(ReferenceRow row)
    {
        public ReferenceRow Row { get; set; } = row;

        public bool Settled { get; set; }
    }

    /// <summary>A site's stored anchors (<see cref="IContentStore.GetAnchorsAsync"/>).</summary>
    public async ValueTask<IReadOnlyList<RouteRow>> StoredAnchorsAsync(string siteId, CancellationToken ct)
    {
        if (!_stored.SiteAnchors.TryGetValue(siteId, out var anchors))
        {
            _stored.SiteAnchors[siteId] = anchors = await _ctx.Content.GetAnchorsAsync(siteId, ct).ConfigureAwait(false);
        }
        return anchors;
    }

    /// <summary>The stored reference prefixes of each entry the state overlays.</summary>
    public async ValueTask<IReadOnlyDictionary<Guid, IReadOnlyList<RouteRow>>> StoredPrefixesAsync(CancellationToken ct)
    {
        var missing = _entries.Keys.Where(id => !_stored.EntryAnchors.ContainsKey(id)).ToList();
        if (missing.Count > 0)
        {
            var anchors = await _ctx.Content.GetAnchorsOfEntriesAsync(missing, ct).ConfigureAwait(false);
            foreach (var id in missing)
            {
                _stored.EntryAnchors[id] = [.. anchors[id]];
            }
        }
        return _stored.EntryAnchors;
    }

    /// <summary>
    /// Reads the stored routes (canonical and fallback) of many entries in one statement, so the validation's route
    /// lookups for them read nothing more.
    /// </summary>
    public async ValueTask PrefetchRoutesAsync(IEnumerable<Guid> ids, CancellationToken ct)
    {
        var wanted = ids.Where(id => !_stored.Routes.ContainsKey(id)).Distinct().ToList();
        if (wanted.Count == 0)
        {
            return;
        }
        var routes = await _ctx.Content.GetEntryRoutesAsync(wanted, ct).ConfigureAwait(false);
        foreach (var id in wanted)
        {
            _stored.Routes[id] = [.. routes[id]];
        }
    }

    /// <summary>Reads who holds each of these full paths in storage, in one statement (what <see cref="RouteHolderAsync"/> asks).</summary>
    public async ValueTask PrefetchHoldersAsync(IEnumerable<(string SiteId, string Locale, string Path)> paths, CancellationToken ct)
    {
        var wanted = paths.Where(p => !_stored.Holders.ContainsKey(p)).Distinct().ToList();
        if (wanted.Count == 0)
        {
            return;
        }
        var holders = await _ctx.Content.FindRouteHoldersAsync(wanted, ct).ConfigureAwait(false);
        for (var i = 0; i < wanted.Count; i++)
        {
            _stored.Holders[wanted[i]] = holders[i];
        }
    }

    /// <summary>Reads the types these entries have now, in one statement (what <see cref="TargetType"/> answers from).</summary>
    public async ValueTask PrefetchTargetTypesAsync(IEnumerable<Guid> ids, CancellationToken ct)
    {
        var wanted = ids.Where(id => !_stored.TargetTypes.ContainsKey(id)).Distinct().ToList();
        var types = await EntryLoader.TargetTypesAsync(_ctx, wanted, ct).ConfigureAwait(false);
        foreach (var id in wanted)
        {
            _stored.TargetTypes[id] = types.GetValueOrDefault(id);
        }
    }

    /// <summary>The type a prefetched entry has now, or null when it doesn't exist (or is only named inside a component its field doesn't allow, which is refused itself).</summary>
    public string? TargetType(Guid id) => _stored.TargetTypes.GetValueOrDefault(id);

    /// <summary>
    /// Reads, for each of these entries, its type and the variants it has in <paramref name="layer"/>: a published variant,
    /// a shared draft, or a draft in that changeset (shared drafts only when null). One query for any number of entries.
    /// </summary>
    public async ValueTask PrefetchEntryVariantsAsync(IEnumerable<Guid> ids, Guid? layer, CancellationToken ct)
    {
        var wanted = ids.Where(id => !_stored.EntryVariants.ContainsKey((id, layer))).Distinct().ToList();
        if (wanted.Count == 0)
        {
            return;
        }
        var rows = await _ctx.Content.GetEntryVariantsAsync(wanted, layer, ct).ConfigureAwait(false);
        foreach (var id in wanted)
        {
            _stored.EntryVariants[(id, layer)] = rows.GetValueOrDefault(id);
        }
    }

    /// <summary>
    /// A target's type, site, creating changeset and the locales it has a variant in, as this state leaves it: the
    /// stored variants (a published variant, a shared draft, or a draft in the layer) plus variants the state adds (an
    /// earlier scheduled changeset publishing one, or this publish adding one) or that it took down after publishing.
    /// Null when the target is missing or deleted.
    /// </summary>
    public (string Type, string? SiteId, Guid? CreatedIn, IReadOnlyCollection<string> Locales)? TargetVariants(Guid id, Guid? layer)
    {
        _stored.EntryVariants.TryGetValue((id, layer), out var stored);
        if (_entries.TryGetValue(id, out var after))
        {
            if (after.Entry.Lifecycle != "active")
            {
                return null;
            }
            var locales = new HashSet<string>(stored?.Locales ?? [], StringComparer.Ordinal);
            foreach (var (locale, part) in after.Variants)
            {
                if (part.Exists || part.SharedDraft is not null || part.LastPublished is not null)
                {
                    locales.Add(locale);
                }
            }
            return (after.Type.Key, stored?.SiteId ?? after.Entry.SiteId, stored?.CreatedIn ?? after.Entry.CreatedIn, locales);
        }
        return stored is null ? null : (EntryLoader.CurrentType(_ctx.Schema, stored.Type), stored.SiteId, stored.CreatedIn, stored.Locales);
    }

    public FutureState(OperationContext ctx)
        : this(ctx, [], [], [], [], [], [], [], new StoredCache())
    {
    }

    private FutureState(OperationContext ctx, Dictionary<Guid, LoadedEntry> entries, Dictionary<Guid, IReadOnlyList<RouteRow>> routes,
        Dictionary<Guid, IReadOnlyList<RouteRow>> redirects, Dictionary<(Guid, string, string), MovedSection> sections,
        Dictionary<Guid, (RouteRow Anchor, string? Path)> anchors, Dictionary<(string SiteId, string Locale, string Key, Guid Entry), string> prefixes,
        Dictionary<(string SiteId, string Locale, string Path, bool Prefix), RouteRow> redirectsFrom,
        StoredCache stored)
    {
        _ctx = ctx;
        _entries = entries;
        _routes = routes;
        _redirects = redirects;
        _sections = sections;
        _anchors = anchors;
        _prefixes = prefixes;
        _redirectsFrom = redirectsFrom;
        _stored = stored;
    }

    /// <summary>The entries whose published state differs from storage, with their after-states.</summary>
    public IReadOnlyDictionary<Guid, LoadedEntry> Entries => _entries;

    /// <summary>A copy for the next change, which is compared with this state (<see cref="WasAtAsync"/>): nothing more is laid over this one.</summary>
    public FutureState Clone()
    {
        // What was before this one isn't asked any more, and would keep every state of a long schedule.
        _before = null;
        return new(_ctx, new Dictionary<Guid, LoadedEntry>(_entries), new Dictionary<Guid, IReadOnlyList<RouteRow>>(_routes),
            new Dictionary<Guid, IReadOnlyList<RouteRow>>(_redirects), new Dictionary<(Guid, string, string), MovedSection>(_sections),
            new Dictionary<Guid, (RouteRow Anchor, string? Path)>(_anchors),
            new Dictionary<(string SiteId, string Locale, string Key, Guid Entry), string>(_prefixes),
            new Dictionary<(string SiteId, string Locale, string Path, bool Prefix), RouteRow>(_redirectsFrom), _stored)
        {
            _before = this,
            Reroutes = Reroutes,
            At = At,
        };
    }

    public OperationContext Context => _ctx;

    /// <summary>
    /// A schema plan's new routes are in this state. How long a path may be and how deep a page (<see cref="RoutePaths"/>) isn't asked of it,
    /// nor of the scheduled changesets laid over it: a model's change must never keep a host from starting for pages that got there.
    /// </summary>
    public bool Reroutes { get; init; }

    /// <summary>When the state is read for a future moment (a scheduled changeset): parts whose end time has passed are ended, and nothing is live then.</summary>
    public DateTimeOffset? At
    {
        get => _at;
        set
        {
            if (_at != value)
            {
                _at = value;
                _children = null;
            }
        }
    }

    /// <summary>
    /// The longest path a page had in a site and locale before this change, in the state it is laid over or as stored: a fallback route takes the
    /// place of the canonical one of a variant that is taken down, and the other way round. Of a page that is taken down, where route
    /// history has it last. Null when it had none.
    /// </summary>
    public async ValueTask<string?> WasPathAsync(RouteRow route, CancellationToken ct)
    {
        var (canonical, fallback) = _before is { } before
            ? (await before.CanonicalRouteAsync(route.SiteId, route.Locale, route.EntryId, ct).ConfigureAwait(false),
                await before.FallbackRouteAsync(route.SiteId, route.Locale, route.EntryId, ct).ConfigureAwait(false))
            : (await StoredCanonicalRouteAsync(route.SiteId, route.Locale, route.EntryId, ct).ConfigureAwait(false),
                await StoredFallbackRouteAsync(route.SiteId, route.Locale, route.EntryId, ct).ConfigureAwait(false));
        if (canonical is not null || fallback is not null)
        {
            return new[] { canonical?.Path, fallback?.Path }.OfType<string>().MaxBy(System.Text.Encoding.UTF8.GetByteCount);
        }
        return (await _ctx.Content.GetRouteHistoryAsync(route.EntryId, ct).ConfigureAwait(false))
            .Where(r => r.SiteId == route.SiteId && r.Locale == route.Locale).MaxBy(r => r.CreatedAt)?.Path;
    }

    /// <summary>How deep a page sits in its tree in this state (0 for a root).</summary>
    /// <param name="depths">Those worked out already in this state, which it adds to: each page above is looked at once.</param>
    public async ValueTask<int> DepthAsync(Guid entryId, Dictionary<Guid, int> depths, CancellationToken ct)
    {
        // Up to the first page whose depth is known, then down; a loop of parents ends where it meets itself.
        var climbed = new List<Guid>();
        var met = new HashSet<Guid>();
        var depth = -1;
        for (Guid? next = entryId; next is { } at; (_, next) = await ParentAsync(at, ct).ConfigureAwait(false))
        {
            if (depths.TryGetValue(at, out var known))
            {
                depth = known;
                break;
            }
            if (!met.Add(at))
            {
                break;
            }
            climbed.Add(at);
            if (!_entries.ContainsKey(at) && await StoredPlacementAsync(at, ct).ConfigureAwait(false) is { } placement)
            {
                var above = placement.Ancestors;
                if (!above.Any(_entries.ContainsKey))
                {
                    // Nothing above it is changed: it is as deep as it is stored.
                    depth = above.Count - 1;
                    break;
                }
                await PrefetchPlacementsAsync(above, ct).ConfigureAwait(false);
            }
        }
        for (var i = climbed.Count - 1; i >= 0; i--)
        {
            depths[climbed[i]] = ++depth;
        }
        return depths[entryId];
    }

    /// <summary>
    /// How deep a page was before this change: in the state it is laid over, or as stored. A page that was published and was taken down since
    /// was where its drafted place still is, under a published parent. Null when it had no place.
    /// </summary>
    public async ValueTask<int?> WasDepthAsync(LoadedEntry page, CancellationToken ct)
    {
        var id = page.Entry.Id;
        if (_before is { } before && before._entries.Count > 0 && (await before.ParentAsync(id, ct).ConfigureAwait(false)).Placed)
        {
            return await before.DepthAsync(id, [], ct).ConfigureAwait(false);
        }
        if (await StoredPlacementAsync(id, ct).ConfigureAwait(false) is { } placement)
        {
            return placement.Ancestors.Count;
        }
        return page.SharedPlace is { ParentId: { } parent } && page.AllParts.Any(p => p.Part.FirstPublishedAt is not null) &&
            await StoredPlacementAsync(parent, ct).ConfigureAwait(false) is { } above ? above.Ancestors.Count + 1 : null;
    }

    /// <summary>Reads the stored placements of entries in one query, for <see cref="StoredPlacementAsync"/>.</summary>
    public async ValueTask PrefetchPlacementsAsync(IEnumerable<Guid> ids, CancellationToken ct)
    {
        var missing = ids.Where(id => !_stored.Placements.ContainsKey(id)).Distinct().ToList();
        if (missing.Count == 0)
        {
            return;
        }
        var stored = (await _ctx.Content.GetPlacementsAsync(missing, ct).ConfigureAwait(false)).ToDictionary(p => p.EntryId);
        foreach (var id in missing)
        {
            var placement = stored.GetValueOrDefault(id);
            _stored.Placements[id] = placement;
            if (placement is not null)
            {
                RememberTimes(id, placement.PublishUntilTimes);
            }
        }
    }

    /// <summary>
    /// Reads, in a few queries, what validating and planning these tree pages asks about one page at a time: the placements of
    /// the pages, of their parents and of every page above those, and the rows and effective visibility of the parents the state
    /// doesn't overlay.
    /// </summary>
    public async ValueTask PrefetchTreeAsync(IReadOnlyCollection<LoadedEntry> pages, CancellationToken ct)
    {
        var parents = pages.SelectMany(p => new[] { p.CurrentParent, p.Placement?.ParentId, p.SharedPlace?.ParentId }).OfType<Guid>().Distinct().ToList();
        var ids = pages.Select(p => p.Entry.Id).Concat(parents).ToList();
        await PrefetchPlacementsAsync(ids, ct).ConfigureAwait(false);
        await PrefetchPlacementsAsync(ids.SelectMany(id => _stored.Placements.GetValueOrDefault(id)?.Ancestors ?? []), ct).ConfigureAwait(false);
        await PrefetchEffectiveAsync(parents, ct).ConfigureAwait(false);
        var rows = parents.Where(p => !_entries.ContainsKey(p) && !_stored.Rows.ContainsKey(p)).ToList();
        if (rows.Count > 0)
        {
            foreach (var row in await _ctx.Content.GetEntriesAsync(rows, ct).ConfigureAwait(false))
            {
                _stored.Rows[row.Id] = row;
            }
        }
    }

    /// <summary>An entry's row: overlaid, prefetched (<see cref="PrefetchTreeAsync"/>) or read now.</summary>
    public async ValueTask<EntryRow?> EntryRowAsync(Guid id, CancellationToken ct) =>
        Get(id)?.Entry ?? _stored.Rows.GetValueOrDefault(id) ?? await _ctx.Content.GetEntryAsync(id, ct).ConfigureAwait(false);

    /// <summary>Every route planned so far, of every overlaid entry.</summary>
    public IEnumerable<RouteRow> AllPlannedRoutes => _routes.Values.SelectMany(r => r);

    /// <summary>The overlaid entry, other than <paramref name="except"/>, whose planned canonical route is at a full path.</summary>
    public Guid? PlannedHolder(string siteId, string locale, string path, Guid except)
    {
        if (_planned is null)
        {
            _planned = [];
            foreach (var route in _routes.OrderBy(r => r.Key).SelectMany(r => r.Value).Where(r => r.Kind == RouteRow.Canonical))
            {
                if (!_planned.TryGetValue((route.SiteId, route.Locale, route.Path), out var ids))
                {
                    _planned[(route.SiteId, route.Locale, route.Path)] = ids = [];
                }
                ids.Add(route.EntryId);
            }
        }
        if (_planned.TryGetValue((siteId, locale, path), out var holders))
        {
            foreach (var id in holders)
            {
                if (id != except)
                {
                    return id;
                }
            }
        }
        return null;
    }

    /// <summary>The routes planned for an overlaid entry (canonical and fallback), if planned.</summary>
    public IReadOnlyList<RouteRow>? PlannedRoutes(Guid entryId) => _routes.GetValueOrDefault(entryId);

    /// <summary>The redirect routes planned for an overlaid manual redirect entry.</summary>
    public void SetRedirects(Guid entryId, IReadOnlyList<RouteRow> rows)
    {
        RemoveRedirects(entryId);
        _redirects[entryId] = rows;
        foreach (var row in rows)
        {
            _redirectsFrom.Add((row.SiteId, row.Locale, row.Path, row.Kind == RouteRow.PrefixRedirect), row);
        }
    }

    private void RemoveRedirects(Guid entryId)
    {
        if (_redirects.Remove(entryId, out var rows))
        {
            foreach (var row in rows)
            {
                _redirectsFrom.Remove((row.SiteId, row.Locale, row.Path, row.Kind == RouteRow.PrefixRedirect));
            }
        }
    }

    public bool Contains(Guid id) => _entries.ContainsKey(id);

    public LoadedEntry? Get(Guid id) => _entries.GetValueOrDefault(id);

    /// <summary>
    /// Lays an entry's after-state over the state. Its routes are planned separately (<see cref="SetRoutes"/>), and until then a section it is the root
    /// of stays: whether the change moves that is known then.
    /// </summary>
    public void Apply(LoadedEntry after)
    {
        _entries[after.Entry.Id] = after;
        _routes.Remove(after.Entry.Id);
        _children = null;
        _planned = null;
        _requiring = null;
        _values = null;
        _singletons = null;
        _duplicates.Clear();
        RootedTerms.Clear();
        RemoveRedirects(after.Entry.Id);
    }

    public void SetRoutes(Guid entryId, IReadOnlyList<RouteRow> routes)
    {
        _routes[entryId] = routes;
        _planned = null;
        foreach (var (key, section) in _sections.Count == 0 ? [] : _sections.Where(s => s.Key.Root == entryId).ToList())
        {
            if (!routes.Any(r => r.Kind == RouteRow.Canonical && r.SiteId == section.SiteId && r.Locale == section.Locale && r.Path == section.To))
            {
                _sections.Remove(key);
                _sectionsAt = null;
            }
        }
    }

    /// <summary>
    /// A tree page the state gives another path, with pages below it that move along without being overlaid themselves: they are
    /// stored below <paramref name="From"/> and will be below <paramref name="To"/>.
    /// </summary>
    public sealed record MovedSection(string SiteId, string Locale, Guid Root, string From, string To)
    {
        /// <summary>Where a page that will be at a path below the section is stored.</summary>
        public string StoredAt(string path) => path == To ? From : Rewrite(path, To, From);

        /// <summary>Where a page stored below <see cref="From"/> will be.</summary>
        public string MovedTo(string path) => Rewrite(path, From, To);

        /// <summary>Whether a page stored at a path is below <see cref="From"/>.</summary>
        public bool Has(string path) => path != From && path.StartsWith(From == "/" ? From : From + "/", StringComparison.Ordinal);
    }

    /// <summary>The sections moved so far (<see cref="AddSection"/>), by changes checked before.</summary>
    public IReadOnlyCollection<MovedSection> Sections => _sections.Values;

    /// <summary>
    /// Where a tree page with this stored route was before the present change: where an earlier change left it, itself or along with a
    /// section above it. Null when it had no URL then.
    /// </summary>
    public async ValueTask<string?> WasAtAsync(RouteRow stored, CancellationToken ct) =>
        _before is { } before && (before._routes.ContainsKey(stored.EntryId) ||
            before._sections.Values.Any(s => s.SiteId == stored.SiteId && s.Locale == stored.Locale && s.Has(stored.Path)))
            ? (await before.CanonicalRouteAsync(stored.SiteId, stored.Locale, stored.EntryId, ct).ConfigureAwait(false))?.Path
            : stored.Path;

    /// <summary>
    /// Notes where a change leaves an anchor (null: nowhere), and says whether that is where it is stored after an earlier change
    /// had moved it away.
    /// </summary>
    public bool AnchorReturns(RouteRow anchor, string? path)
    {
        var id = anchor.Id!.Value;
        var returns = path == anchor.Path && _anchors.TryGetValue(id, out var was) && was.Path != path;
        if (path != anchor.Path || returns)
        {
            _anchors[id] = (anchor, path);
        }
        return returns;
    }

    /// <summary>Notes where a change leaves a reference prefix of an entry the state overlays, which is where it stays when a later one takes its value away.</summary>
    public void SetPrefix(string siteId, string locale, string key, Guid entry, string? path)
    {
        if (path is not null && _entries.ContainsKey(entry))
        {
            _prefixes[(siteId, locale, key, entry)] = path;
        }
    }

    /// <summary>Adds a section whose pages were checked where they move to, until its page's routes are planned again.</summary>
    public void AddSection(MovedSection section)
    {
        _sections[(section.Root, section.SiteId, section.Locale)] = section;
        _sectionsAt = null;
    }

    /// <summary>
    /// The full paths a page that will be at a path can be stored at: the path itself, and the one it moves from with each
    /// moved section the path is below.
    /// </summary>
    public IEnumerable<string> StoredPaths(string siteId, string locale, string path)
    {
        yield return path;
        if (_sections.Count == 0)
        {
            yield break;
        }
        _sectionsAt ??= _sections.Values.ToLookup(s => (s.SiteId, s.Locale, s.To));
        foreach (var above in RoutePaths.Prefixes(path).Where(p => p != path))
        {
            foreach (var section in _sectionsAt[(siteId, locale, above)])
            {
                yield return section.StoredAt(path);
            }
        }
    }

    /// <summary>Where an entry in an after-state is live (no documents when it is deleted or exists only in a changeset, or ended by the state's <see cref="At"/>).</summary>
    public IReadOnlyList<DocumentKey> LiveKeys(LoadedEntry after) =>
        after.Entry.Lifecycle != "active" || after.Entry.CreatedIn is not null ? []
        : [.. Publishing.LiveKeys(_ctx.Schema, after).Where(k => At is not { } at || PublishUntilRules.Effective(after, k.Locale) is not { } end || end > at)];

    /// <summary>Where each of these entries will have published documents.</summary>
    public async ValueTask<IReadOnlyDictionary<Guid, IReadOnlyList<DocumentKey>>> LiveDocumentsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        var stored = ids.Where(id => !_entries.ContainsKey(id)).Distinct().ToList();
        var missing = stored.Where(id => !_stored.LiveDocuments.ContainsKey(id)).ToList();
        if (missing.Count > 0)
        {
            var read = await _ctx.Content.GetLiveDocumentsAsync(missing, ct).ConfigureAwait(false);
            foreach (var id in missing)
            {
                var rows = read.GetValueOrDefault(id) ?? [];
                _stored.LiveDocuments[id] = [.. rows.Select(r => new DocumentKey(r.SiteId, r.Locale))];
                // The end times came with the documents, so asking for them reads nothing more.
                var times = new List<PartUntilRow>();
                if (rows.Count > 0)
                {
                    if (rows.FirstOrDefault(r => r.InvariantUntil is not null) is { } whole && whole.InvariantUntil is { } at)
                    {
                        times.Add(new PartUntilRow(id, PartRow.Invariant, true, at, null, 0, null));
                    }
                    foreach (var row in rows)
                    {
                        if (row.LocaleUntil is { } own)
                        {
                            times.Add(new PartUntilRow(id, row.Locale, true, own, null, 0, null));
                        }
                    }
                }
                _stored.PublishUntil[id] = times;
            }
        }
        var result = new Dictionary<Guid, IReadOnlyList<DocumentKey>>();
        if (stored.Count > 0)
        {
            foreach (var id in stored)
            {
                var docs = _stored.LiveDocuments[id];
                result[id] = At is { } at
                    ? [.. docs.Where(k => !EndedAt(id, k.Locale))]
                    : docs;
            }
        }
        foreach (var id in ids.Where(_entries.ContainsKey))
        {
            result[id] = LiveKeys(_entries[id]);
        }
        return result;
    }

    /// <summary>
    /// The pages mounted under a site's mount key in the state, in a language: the stored pages the state doesn't
    /// overlay that are still live there, and the overlaid pages that will be live there after this publish.
    /// </summary>
    public async ValueTask<IReadOnlyList<Guid>> MountedPagesAsync(string siteId, string locale, string settingsType, string field, CancellationToken ct)
    {
        var key = RouteSchema.MountKey(settingsType, field);
        var stored = (await _ctx.Content.GetAnchoredEntriesAsync(siteId, locale, key, null, int.MaxValue, ct).ConfigureAwait(false))
            .Where(id => !_entries.ContainsKey(id)).ToList();
        var result = new HashSet<Guid>();
        if (stored.Count > 0)
        {
            var docs = await LiveDocumentsAsync(stored, ct).ConfigureAwait(false);
            foreach (var id in stored)
            {
                if (docs.TryGetValue(id, out var keys) && keys.Any(k => (k.SiteId is null || k.SiteId == siteId) && k.Locale == locale))
                {
                    result.Add(id);
                }
            }
        }
        foreach (var (id, after) in _entries)
        {
            if (after.Entry.Lifecycle != "active" || after.Entry.CreatedIn is not null || after.Entry.SiteId != siteId
                || after.Type.Route?.Mount is not { } mount || mount.SettingsType != settingsType || mount.Field != field)
            {
                continue;
            }
            if (LiveKeys(after).Any(k => (k.SiteId is null || k.SiteId == siteId) && k.Locale == locale))
            {
                result.Add(id);
            }
        }
        return [.. result.Order()];
    }

    /// <summary>The page a site's settings singleton points to in a language in this state, even before routes are planned.</summary>
    public async ValueTask<Guid?> MountTargetPageAsync(string siteId, string locale, string settingsType, string field, CancellationToken ct)
    {
        if (_ctx.Schema.FindSite(siteId) is not { } site
            || await SingletonAsync(settingsType, siteId, ct).ConfigureAwait(false) is not { } settings)
        {
            return null;
        }
        return Routing.RefId(await PublishedValueAsync(settings, site, locale, field, ct).ConfigureAwait(false));
    }

    /// <summary>An entry's tree ancestors in this state, from its parent up, by the state's own parent links.</summary>
    public async ValueTask<IReadOnlyList<Guid>> AncestorsAsync(Guid entryId, CancellationToken ct)
    {
        if (_entries.TryGetValue(entryId, out var own) && !own.Moved && own.Placement is { } placement
            && !placement.Ancestors.Any(_entries.ContainsKey))
        {
            return placement.Ancestors;
        }
        var result = new List<Guid>();
        var seen = new HashSet<Guid> { entryId };
        var (placed, parent) = await ParentAsync(entryId, ct).ConfigureAwait(false);
        while (placed && parent is { } at && seen.Add(at))
        {
            result.Add(at);
            (placed, parent) = await ParentAsync(at, ct).ConfigureAwait(false);
        }
        return result;
    }

    /// <summary>
    /// The pages below an entry in the state's tree: stored placed descendants whose future ancestors still reach it,
    /// and overlaid pages the publish places below it. The overlaid pages' child links are indexed once per state while
    /// no change is laid over it (<see cref="Apply"/> drops the index).
    /// </summary>
    public async ValueTask<IReadOnlyList<Guid>> DescendantsAsync(Guid entryId, CancellationToken ct)
    {
        // The overlaid pages below this one, by their state parent links.
        var overlaidBelow = new HashSet<Guid>();
        var queue = new Queue<Guid>();
        queue.Enqueue(entryId);
        var children = OverlaidChildren();
        while (queue.TryDequeue(out var parent))
        {
            foreach (var child in children.GetValueOrDefault(parent) ?? [])
            {
                if (child != entryId && overlaidBelow.Add(child))
                {
                    queue.Enqueue(child);
                }
            }
        }

        // Stored placed descendants of this page and of the overlaid pages below it, minus those whose nearest
        // overlaid ancestor has moved out of this subtree.
        var roots = new List<Guid> { entryId };
        roots.AddRange(overlaidBelow);
        var subtrees = await SubtreesAsync(roots, ct).ConfigureAwait(false);
        var stored = roots.SelectMany(root => subtrees[root]).ToHashSet();
        var storedOnly = stored.Where(id => !_entries.ContainsKey(id)).ToList();
        await PrefetchPlacementsAsync(storedOnly, ct).ConfigureAwait(false);
        var result = new HashSet<Guid>(overlaidBelow);
        foreach (var id in storedOnly)
        {
            var ancestors = _stored.Placements.GetValueOrDefault(id)?.Ancestors ?? [];
            Guid? overlaidAncestor = null;
            foreach (var ancestor in ancestors)
            {
                if (_entries.ContainsKey(ancestor))
                {
                    overlaidAncestor = ancestor;
                }
            }
            if (overlaidAncestor is null ? ancestors.Contains(entryId) : overlaidAncestor == entryId || overlaidBelow.Contains(overlaidAncestor.Value))
            {
                result.Add(id);
            }
        }
        result.Remove(entryId);
        return [.. result.Order()];
    }

    /// <summary>The overlaid entries' children by parent in this state (null when nothing is overlaid); made once until <see cref="Apply"/> drops it.</summary>
    private Dictionary<Guid, HashSet<Guid>> OverlaidChildren()
    {
        if (_children is not null)
        {
            return _children;
        }
        _children = [];
        foreach (var (id, after) in _entries)
        {
            if ((after.Placement is null && LiveKeys(after).Count == 0) || after.CurrentParent is not { } parent)
            {
                continue;
            }
            if (!_children.TryGetValue(parent, out var list))
            {
                _children[parent] = list = [];
            }
            list.Add(id);
        }
        return _children;
    }

    /// <summary>Reads the stored routed children of these (entry, site, locale) keys in one statement per site and locale, for <see cref="RoutedChildrenAsync"/>.</summary>
    public async ValueTask PrefetchRoutedChildrenAsync(IEnumerable<(Guid Entry, string SiteId, string Locale)> keys, CancellationToken ct)
    {
        var missing = keys.Where(k => !_stored.RoutedChildren.ContainsKey(k)).Distinct().ToList();
        foreach (var group in missing.GroupBy(k => (k.SiteId, k.Locale)))
        {
            var ids = group.Select(k => k.Entry).Distinct().ToList();
            var read = await _ctx.Content.GetRoutedChildrenAsync(ids, group.Key.SiteId, group.Key.Locale, ct).ConfigureAwait(false);
            foreach (var k in group)
            {
                _stored.RoutedChildren[k] = [.. read[k.Entry]];
            }
        }
    }

    /// <summary>The placed descendants of these entries in the state's tree, read in one statement for ids not read yet.</summary>
    public async ValueTask<IReadOnlyDictionary<Guid, IReadOnlyList<Guid>>> SubtreesAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        var wanted = ids.Distinct().ToList();
        var missing = wanted.Where(id => !_stored.Subtrees.ContainsKey(id)).ToList();
        if (missing.Count > 0)
        {
            var read = await _ctx.Content.GetSubtreesAsync(missing, ct).ConfigureAwait(false);
            foreach (var id in missing)
            {
                _stored.Subtrees[id] = [.. read[id]];
            }
        }
        return wanted.ToDictionary(id => id, id => _stored.Subtrees[id]);
    }

    /// <summary>
    /// Reads the published references to many entries, and settles which are required as the model says now
    /// (<see cref="RequiredReferences"/>), so <see cref="RequiredReferrersAsync"/> reads nothing more for them: a version that holds references to
    /// many of them is read once. Not those from entries the state overlays, whose published values are at hand.
    /// </summary>
    public async ValueTask PrefetchReferrersAsync(IReadOnlyCollection<Guid> entryIds, CancellationToken ct)
    {
        var wanted = entryIds.Where(id => !_stored.Referrers.ContainsKey(id)).Distinct().ToList();
        if (wanted.Count > 0)
        {
            var rows = (await _ctx.Content.GetPublishedReferencesToAsync(wanted, ct).ConfigureAwait(false)).ToLookup(r => r.ToEntryId);
            foreach (var id in wanted)
            {
                _stored.Referrers[id] = [.. rows[id].Where(r => r.FromEntryId != id).Select(r => new StoredReferrer(r))];
            }
        }
        // One left for being overlaid can be asked about by a state that doesn't overlay it: the stored facts are shared between copies.
        var open = entryIds.Distinct().SelectMany(id => _stored.Referrers[id]).Where(r => !r.Settled && !_entries.ContainsKey(r.Row.FromEntryId)).ToList();
        if (open.Count == 0)
        {
            return;
        }
        var now = await RequiredReferences.AsNowAsync(_ctx, [.. open.Select(r => r.Row)], ct).ConfigureAwait(false);
        for (var i = 0; i < open.Count; i++)
        {
            (open[i].Row, open[i].Settled) = (now[i], true);
        }
    }

    /// <summary>
    /// The required references published content will hold to any of these entries: the reference index's published rows from
    /// entries the state doesn't overlay, required as the model says now (<see cref="PrefetchReferrersAsync"/>), plus the
    /// references in the overlaid entries' published values (worked out once however many are asked about, one at a time too).
    /// For each entry asked about, the stored rows come first, then the overlaid entries' in the order they were first applied.
    /// </summary>
    public async ValueTask<IReadOnlyList<ReferenceRow>> RequiredReferrersAsync(IReadOnlyCollection<Guid> entryIds, CancellationToken ct)
    {
        await PrefetchReferrersAsync(entryIds, ct).ConfigureAwait(false);
        _requiring ??= _entries.Values.SelectMany(RequiredOf).Where(r => r.ToEntryId != r.FromEntryId).ToLookup(r => r.ToEntryId);
        return [.. entryIds.Distinct().SelectMany(id => _stored.Referrers[id]
            .Select(r => r.Row).Where(r => !_entries.ContainsKey(r.FromEntryId) && r.Required)
            .Concat(_requiring[id]))];
    }

    /// <summary>The required references in an after-state's published values; none when it is deleted or exists only in a changeset.</summary>
    private IReadOnlyList<ReferenceRow> RequiredOf(LoadedEntry after)
    {
        if (!_stored.Required.TryGetValue(after, out var rows))
        {
            var id = after.Entry.Id;
            _stored.Required[after] = rows = after.Entry.Lifecycle != "active" || after.Entry.CreatedIn is not null ? [] :
                [.. from part in after.AllParts
                    let version = part.Published
                    where version is not null
                    let values = part.Schema.Upgrade(version.Data)
                    let redirectTarget = after.Type.IsRedirect && RedirectRules.TargetRequired(values)
                    from reference in ValueWalker.References(_ctx.Schema, part.Schema, values)
                    where reference.Required || (redirectTarget && RedirectRules.IsTargetReference(reference))
                    select new ReferenceRow(id, part.Locale, version.Id, null, false, true, reference.Path, reference.Target, EntryWrites.Kind(reference.Kind), true) { Latest = true }];
        }
        return rows;
    }

    /// <summary>
    /// The shared components these entries' published values will hold, in any locale, and those the components hold in turn, down to those that
    /// hold none: by the entry that holds them. One statement for each level the state doesn't overlay whole.
    /// </summary>
    public async ValueTask<IReadOnlyDictionary<Guid, IReadOnlyList<Guid>>> SharedComponentsAsync(IEnumerable<Guid> entryIds, CancellationToken ct)
    {
        var held = new Dictionary<Guid, IReadOnlyList<Guid>>();
        for (var level = entryIds.ToHashSet(); level.Count > 0; level = [.. level.SelectMany(id => held[id]).Where(id => !held.ContainsKey(id))])
        {
            var missing = level.Where(id => !_entries.ContainsKey(id) && !_stored.SharedComponents.ContainsKey(id)).ToList();
            if (missing.Count > 0)
            {
                var rows = (await _ctx.Content.GetPublishedSharedComponentsAsync(missing, ct).ConfigureAwait(false)).ToLookup(r => r.Entry, r => r.Component);
                foreach (var id in missing)
                {
                    _stored.SharedComponents[id] = [.. rows[id]];
                }
            }
            foreach (var id in level)
            {
                held[id] = _entries.TryGetValue(id, out var after)
                    ? [.. RequiredOf(after).Where(r => r.Kind == EntryWrites.Kind(ReferenceKind.Component)).Select(r => r.ToEntryId).Distinct()]
                    : _stored.SharedComponents[id];
            }
        }
        return held;
    }

    /// <summary>A site's stored manual redirects by where they are from: a publish of many asks about each of them, so they are read once per validation.</summary>
    private async ValueTask<ILookup<(string Locale, string Path, bool Prefix), RouteRow>> StoredRedirectsAsync(string siteId, CancellationToken ct)
    {
        if (!_stored.Redirects.TryGetValue(siteId, out var redirects))
        {
            _stored.Redirects[siteId] = redirects = (await _ctx.Content.GetManualRedirectsAsync(siteId, ct).ConfigureAwait(false))
                .ToLookup(r => (r.Locale, r.Path, r.Kind == RouteRow.PrefixRedirect));
        }
        return redirects;
    }

    /// <summary>
    /// The manual redirect from a path (or, with <paramref name="prefix"/>, from everything below it) in this state: a stored one the state
    /// doesn't overlay, or the one planned there, unless it is <paramref name="except"/>'s.
    /// </summary>
    public async ValueTask<RouteRow?> ManualRedirectAsync(string siteId, string locale, string path, bool prefix, Guid except, CancellationToken ct) =>
        (await StoredRedirectsAsync(siteId, ct).ConfigureAwait(false))[(locale, path, prefix)].FirstOrDefault(r => !_entries.ContainsKey(r.SourceEntryId!.Value))
            ?? (_redirectsFrom.GetValueOrDefault((siteId, locale, path, prefix)) is { } planned && planned.SourceEntryId != except ? planned : null);

    /// <summary>
    /// The locale each published manual redirect of a site answers in: its stored route's, which reads go by, also after a
    /// schema change that gives its from-path another locale. By redirect entry, read once per validation.
    /// </summary>
    public async ValueTask<IReadOnlyDictionary<Guid, string>> StoredRedirectLocalesAsync(string siteId, CancellationToken ct)
    {
        if (!_stored.RedirectLocales.TryGetValue(siteId, out var locales))
        {
            var routes = await StoredRedirectsAsync(siteId, ct).ConfigureAwait(false);
            locales = routes.SelectMany(r => r).ToDictionary(r => r.SourceEntryId!.Value, r => r.Locale);
            _stored.RedirectLocales[siteId] = locales;
        }
        return locales;
    }

    /// <summary>
    /// The first live entry of a type, other than <paramref name="except"/> (one the state overlays), with a <c>[Unique]</c> field's value in a site and
    /// locale. The first question about a field there reads what storage has of every value the overlaid entries will have in it, in one statement.
    /// </summary>
    public async ValueTask<Guid?> FindDuplicateAsync(string type, string? siteId, string locale, string field, JsonNode value, Guid except, CancellationToken ct)
    {
        var storedField = _ctx.Schema.FindType(type)?.FindField(field)?.AppliedKey ?? field;
        var place = (type, siteId, locale, field, storedField);
        var overlaid = OverlaidValues(type, siteId, locale, field);
        if (overlaid.TryGetValue(value, out var holders))
        {
            foreach (var id in holders)
            {
                if (id != except)
                {
                    return id;
                }
            }
        }
        if (!_duplicates.TryGetValue(place, out var stored))
        {
            _duplicates[place] = stored = new(JsonValueComparer.Instance);
        }
        if (!stored.TryGetValue(value, out var duplicate))
        {
            JsonNode[] asked = [value, .. overlaid.Keys.Where(v => !stored.ContainsKey(v) && !JsonValueComparer.Instance.Equals(v, value))];
            var found = await _ctx.Content.FindLiveDuplicatesAsync(type, siteId, locale, storedField, [.. asked.Select(v => v.ToJsonString())], _entries.Keys, ct).ConfigureAwait(false);
            for (var i = 0; i < asked.Length; i++)
            {
                stored[asked[i]] = found[i];
            }
            duplicate = found[0];
        }
        return duplicate;
    }

    /// <summary>The overlaid entries that will be live with each value of a field in a site and locale, by id.</summary>
    private Dictionary<JsonNode, List<Guid>> OverlaidValues(string type, string? siteId, string locale, string field)
    {
        _values ??= [];
        if (!_values.TryGetValue((type, siteId, locale, field), out var values))
        {
            _values[(type, siteId, locale, field)] = values = new(JsonValueComparer.Instance);
            foreach (var (id, after) in _entries.OrderBy(e => e.Key))
            {
                if (after.Type.Key != type || after.Entry.SiteId != siteId || !LiveKeys(after).Any(k => k.Locale == locale) ||
                    after.Type.Upgrade(Publishing.PublishedValues(after, locale))[field] is not { } value)
                {
                    continue;
                }
                if (!values.TryGetValue(value, out var ids))
                {
                    // A copy: the value itself holds the whole document it is in.
                    values[value.DeepClone()] = ids = [];
                }
                ids.Add(id);
            }
        }
        return values;
    }

    /// <summary><see cref="JsonNode.DeepEquals"/> as a key: whatever it holds equal hashes alike, however a node was made or its number written.</summary>
    private sealed class JsonValueComparer : IEqualityComparer<JsonNode>
    {
        public static JsonValueComparer Instance { get; } = new();

        public bool Equals(JsonNode? x, JsonNode? y) => JsonNode.DeepEquals(x, y);

        public int GetHashCode(JsonNode node) => node.GetValueKind() switch
        {
            JsonValueKind.String => (node.AsValue().TryGetValue<string>(out var text) ? text : JsonNode.Parse(node.ToJsonString())!.GetValue<string>()).GetHashCode(StringComparison.Ordinal),
            JsonValueKind.Number => FieldValues.AsDouble(node).GetHashCode(),
            var kind => (int)kind,
        };
    }

    /// <summary>A stored canonical route (full path), cached for the validation.</summary>
    public async ValueTask<RouteRow?> StoredCanonicalRouteAsync(string siteId, string locale, Guid entryId, CancellationToken ct)
    {
        if (!_stored.Canonical.TryGetValue((siteId, locale, entryId), out var route))
        {
            route = _stored.Routes.TryGetValue(entryId, out var routes)
                ? routes.FirstOrDefault(r => r.Kind == RouteRow.Canonical && r.SiteId == siteId && r.Locale == locale)
                : await _ctx.Content.GetCanonicalRouteWithUntilAsync(siteId, locale, entryId, ct).ConfigureAwait(false);
            if (route is not null)
            {
                RememberTimes(entryId, route.PublishUntilTimes);
            }
            _stored.Canonical[(siteId, locale, entryId)] = route;
        }
        return route;
    }

    /// <summary>A stored fallback route (full path), cached for the validation.</summary>
    public async ValueTask<RouteRow?> StoredFallbackRouteAsync(string siteId, string locale, Guid entryId, CancellationToken ct)
    {
        var routes = await StoredRoutesAsync(entryId, ct).ConfigureAwait(false);
        return routes.FirstOrDefault(r => r.Kind == RouteRow.Fallback && r.SiteId == siteId && r.Locale == locale);
    }

    /// <summary>An entry's stored canonical and fallback routes (full paths), as prefetched (<see cref="PrefetchRoutesAsync"/>) or read now.</summary>
    public async ValueTask<IReadOnlyList<RouteRow>> StoredRoutesAsync(Guid entryId, CancellationToken ct)
    {
        if (!_stored.Routes.TryGetValue(entryId, out var routes))
        {
            routes = await _ctx.Content.GetEntryRoutesAsync(entryId, ct).ConfigureAwait(false);
            _stored.Routes[entryId] = routes;
        }
        return routes;
    }

    /// <summary>A stored placement, cached for the validation.</summary>
    public async ValueTask<PlacementRow?> StoredPlacementAsync(Guid entryId, CancellationToken ct)
    {
        if (!_stored.Placements.TryGetValue(entryId, out var placement))
        {
            placement = await _ctx.Content.GetPlacementAsync(entryId, ct).ConfigureAwait(false);
            _stored.Placements[entryId] = placement;
            if (placement is not null)
            {
                RememberTimes(entryId, placement.PublishUntilTimes);
            }
        }
        return placement;
    }

    /// <summary>Reads the stored effective visibility of entries the state doesn't overlay, in one query, for <see cref="EffectiveVisibilityAsync"/>.</summary>
    public async ValueTask PrefetchEffectiveAsync(IEnumerable<Guid> ids, CancellationToken ct)
    {
        var missing = ids.Where(id => !_entries.ContainsKey(id) && !_stored.Effective.ContainsKey(id)).Distinct().ToList();
        if (missing.Count == 0)
        {
            return;
        }
        var stored = await _ctx.Content.GetEffectiveVisibilitiesAsync(missing, ct).ConfigureAwait(false);
        foreach (var id in missing)
        {
            _stored.Effective[id] = stored.GetValueOrDefault(id) ?? VisibilityRule.PublicName;
        }
    }

    /// <summary>Reads the end times of these entries' parts in one statement, for <see cref="EffectivePublishUntilAsync"/> and <see cref="LiveDocumentsAsync"/>.</summary>
    public async ValueTask PrefetchPublishUntilAsync(IEnumerable<Guid> ids, CancellationToken ct)
    {
        var wanted = ids.Where(id => !_entries.ContainsKey(id) && !_stored.PublishUntil.ContainsKey(id)).Distinct().ToList();
        if (wanted.Count == 0)
        {
            return;
        }
        var rows = (await _ctx.Content.GetPublishUntilAsync(wanted, ct).ConfigureAwait(false)).ToLookup(r => r.EntryId);
        foreach (var id in wanted)
        {
            _stored.PublishUntil[id] = [.. rows[id]];
        }
    }

    /// <summary>Remembers end times read with another row, so asking for them reads nothing more.</summary>
    private void RememberTimes(Guid entryId, IEnumerable<(string Locale, DateTimeOffset Until)> times)
    {
        if (_stored.PublishUntil.ContainsKey(entryId))
        {
            return;
        }
        _stored.PublishUntil[entryId] = [.. times.Select(t => new PartUntilRow(entryId, t.Locale, true, t.Until, null, 0, null))];
    }

    /// <summary>The end time of a stored part: the invariant part's (empty locale) or the variant's; null without one.</summary>
    private DateTimeOffset? StoredPublishUntil(Guid entryId, string locale)
    {
        foreach (var row in _stored.PublishUntil.GetValueOrDefault(entryId) ?? [])
        {
            if (row.Locale == locale)
            {
                return row.PublishUntil;
            }
        }
        return null;
    }

    /// <summary>
    /// The effective end time of an entry in a locale in this state: the earlier of its invariant part's and the locale's
    /// variant's, or null when neither has one. An overlaid entry uses its own parts; a stored one its stored parts.
    /// </summary>
    public async ValueTask<DateTimeOffset?> EffectivePublishUntilAsync(Guid entryId, string? locale, CancellationToken ct)
    {
        var (invariant, variant) = await OwnPublishUntilAsync(entryId, locale, ct).ConfigureAwait(false);
        return invariant is { } a && variant is { } b ? (a < b ? a : b) : invariant ?? variant;
    }

    /// <summary>The invariant part's own end time and the locale variant's own end time in this state, before taking the earlier of them.</summary>
    public async ValueTask<(DateTimeOffset? Invariant, DateTimeOffset? Locale)> OwnPublishUntilAsync(Guid entryId, string? locale, CancellationToken ct)
    {
        if (_entries.TryGetValue(entryId, out var after))
        {
            return locale is null ? (after.Invariant.PublishUntil, null) : PublishUntilRules.OwnTimes(after, locale);
        }
        await PrefetchPublishUntilAsync([entryId], ct).ConfigureAwait(false);
        return (StoredPublishUntil(entryId, PartRow.Invariant), locale is null ? null : StoredPublishUntil(entryId, locale));
    }

    /// <summary>Whether an entry is live in a site and locale at this state's <see cref="At"/>, its end time not reached.</summary>
    private bool EndedAt(Guid entryId, string locale)
    {
        if (At is not { } at)
        {
            return false;
        }
        if (_entries.TryGetValue(entryId, out var overlaid))
        {
            return PublishUntilRules.Effective(overlaid, locale) is { } overlayEnd && overlayEnd <= at;
        }
        // An unread time must not pass as "never ends": every caller reads the entry's times first.
        if (!_stored.PublishUntil.ContainsKey(entryId))
        {
            throw new InvalidOperationException($"The end time of entry '{entryId}' wasn't read before the state asked for it at {at:O}.");
        }
        var invariant = StoredPublishUntil(entryId, PartRow.Invariant);
        if (invariant is { } whole && whole <= at)
        {
            return true;
        }
        var variant = StoredPublishUntil(entryId, locale);
        return variant is { } own && own <= at;
    }

    /// <summary>
    /// An entry's effective visibility in this state (docs/spec/09-security.md#visibility-m20): an overlaid entry's own, its
    /// type's minimum and, for a placed tree page, its parent's in this state; another entry's as stored. (A page under an
    /// overlaid ancestor reads as stored: publishing recomputes it after validation, <see cref="Visibilities.CascadeAsync"/>.)
    /// </summary>
    public async ValueTask<VisibilityRule> EffectiveVisibilityAsync(Guid entryId, CancellationToken ct)
    {
        // Up to the first page the state doesn't overlay, then down; a loop of parents ends where it meets itself.
        var climbed = new List<LoadedEntry>();
        var met = new HashSet<Guid>();
        string? effective = null;
        for (Guid? next = entryId; next is { } at && met.Add(at);)
        {
            if (_entries.TryGetValue(at, out var after))
            {
                climbed.Add(after);
                next = after.Type.IsTreePage ? after.Placement?.ParentId : null;
                continue;
            }
            if (!_stored.Effective.TryGetValue(at, out effective))
            {
                effective = (await _ctx.Content.GetEffectiveVisibilitiesAsync([at], ct).ConfigureAwait(false)).GetValueOrDefault(at) ?? VisibilityRule.PublicName;
                _stored.Effective[at] = effective;
            }
            break;
        }
        for (var i = climbed.Count - 1; i >= 0; i--)
        {
            effective = Visibilities.Effective(climbed[i].Type, climbed[i].Visibility, effective).Encoded;
        }
        return VisibilityRule.Parse(effective ?? VisibilityRule.PublicName);
    }

    /// <summary>An entry's tree parent in this state: an overlaid entry's after-state, or its stored placement.</summary>
    public async ValueTask<(bool Placed, Guid? Parent)> ParentAsync(Guid entryId, CancellationToken ct)
    {
        if (_entries.TryGetValue(entryId, out var after))
        {
            return (after.Placement is not null || LiveKeys(after).Count > 0, after.CurrentParent);
        }
        return await StoredPlacementAsync(entryId, ct).ConfigureAwait(false) is { } placement ? (true, placement.ParentId) : (false, null);
    }

    /// <summary>
    /// An entry's canonical route (a full path) in a site and locale in this state: planned for an overlaid entry;
    /// otherwise the stored route, moved with its nearest overlaid tree ancestor whose path changes, or with its anchor
    /// when the anchor's path changes. Null when it won't have one.
    /// </summary>
    public async ValueTask<RouteRow?> CanonicalRouteAsync(string siteId, string locale, Guid entryId, CancellationToken ct)
    {
        if (_routes.TryGetValue(entryId, out var planned))
        {
            return planned.FirstOrDefault(r => r.Kind == RouteRow.Canonical && r.SiteId == siteId && r.Locale == locale);
        }
        if (_entries.TryGetValue(entryId, out var after) && !LiveKeys(after).Any(k => k.Locale == locale))
        {
            return null;
        }
        if (At is not null)
        {
            await PrefetchPublishUntilAsync([entryId], ct).ConfigureAwait(false);
            if (EndedAt(entryId, locale))
            {
                return null;
            }
        }
        var stored = await StoredCanonicalRouteAsync(siteId, locale, entryId, ct).ConfigureAwait(false);
        if (stored is null)
        {
            return null;
        }
        if (stored.AnchorKey is { } key)
        {
            var anchorPath = await AnchorPathAsync(siteId, locale, key, stored.AnchorEntryId, stored.AnchorPath, ct).ConfigureAwait(false);
            return anchorPath is null ? null
                : anchorPath == stored.AnchorPath ? stored
                : stored with { Path = RouteRow.Join(anchorPath, stored.StoredPath), AnchorPath = anchorPath };
        }
        return await MovedWithAncestorAsync(stored, ct).ConfigureAwait(false);
    }

    /// <summary>A stored full-path route as it will be: rewritten under its nearest overlaid ancestor whose path changes.</summary>
    private async ValueTask<RouteRow?> MovedWithAncestorAsync(RouteRow stored, CancellationToken ct)
    {
        if (await StoredPlacementAsync(stored.EntryId, ct).ConfigureAwait(false) is not { } placement)
        {
            return stored;
        }
        foreach (var ancestor in placement.Ancestors.Reverse())
        {
            if (!_routes.TryGetValue(ancestor, out var planned))
            {
                continue;
            }
            var before = await StoredCanonicalRouteAsync(stored.SiteId, stored.Locale, ancestor, ct).ConfigureAwait(false);
            var now = planned.FirstOrDefault(r => r.Kind == RouteRow.Canonical && r.SiteId == stored.SiteId && r.Locale == stored.Locale);
            if (before is null)
            {
                break;
            }
            if (now is null)
            {
                return null;
            }
            return now.Path == before.Path ? stored : stored with { Path = Rewrite(stored.Path, before.Path, now.Path) };
        }
        return stored;
    }

    /// <summary>A path below <paramref name="oldPrefix"/> moved below <paramref name="newPrefix"/> (the root's '/' extends to '/x').</summary>
    public static string Rewrite(string path, string oldPrefix, string newPrefix)
    {
        var rest = oldPrefix == "/" ? path : path[oldPrefix.Length..];
        return newPrefix == "/" ? rest : newPrefix + rest;
    }

    /// <summary>An entry's fallback route in a site and locale, when planned or stored.</summary>
    public async ValueTask<RouteRow?> FallbackRouteAsync(string siteId, string locale, Guid entryId, CancellationToken ct)
    {
        if (_routes.TryGetValue(entryId, out var planned))
        {
            return planned.FirstOrDefault(r => r.Kind == RouteRow.Fallback && r.SiteId == siteId && r.Locale == locale);
        }
        if (At is not null)
        {
            await PrefetchPublishUntilAsync([entryId], ct).ConfigureAwait(false);
            if (EndedAt(entryId, locale))
            {
                return null;
            }
        }
        var stored = _stored.Routes.TryGetValue(entryId, out var routes) ? routes : await _ctx.Content.GetEntryRoutesAsync(entryId, ct).ConfigureAwait(false);
        return stored.FirstOrDefault(r => r.Kind == RouteRow.Fallback && r.SiteId == siteId && r.Locale == locale);
    }

    /// <summary>
    /// The entry, other than <paramref name="except"/>, that will hold a canonical full path: one this publish plans
    /// there, a stored one that stays there (one that moves with an ancestor or an anchor doesn't), or one that comes there
    /// with a section an earlier change moves (<see cref="Sections"/>; the pages below what this one moves are checked
    /// once everything is planned, <see cref="Routing.PlanAsync"/>).
    /// </summary>
    public async ValueTask<Guid?> RouteHolderAsync(string siteId, string locale, string path, Guid except, CancellationToken ct)
    {
        if (PlannedHolder(siteId, locale, path, except) is { } planned)
        {
            return planned;
        }
        foreach (var at in StoredPaths(siteId, locale, path))
        {
            var holders = _stored.Holders.TryGetValue((siteId, locale, at), out var known) ? known
                : await _ctx.Content.FindRouteHoldersAsync(siteId, locale, at, ct).ConfigureAwait(false);
            foreach (var holder in holders)
            {
                // An overlaid entry's stored route is replaced by what is planned for it (or removed with its documents).
                if (holder.EntryId == except || _routes.ContainsKey(holder.EntryId) || _entries.ContainsKey(holder.EntryId))
                {
                    continue;
                }
                if ((await CanonicalRouteAsync(siteId, locale, holder.EntryId, ct).ConfigureAwait(false))?.Path == path)
                {
                    return holder.EntryId;
                }
            }
        }
        return null;
    }

    /// <summary>
    /// Which of these full paths a page comes to that the state doesn't overlay itself: along with a section, a mount or a reference prefix above it
    /// (<see cref="Sections"/>, <see cref="AnchorReturns"/>). Complete once the present change's moves are checked, and reads nothing where none
    /// leads above a path.
    /// </summary>
    public async ValueTask<IReadOnlyDictionary<(string SiteId, string Locale, string Path), Guid>> BroughtToAsync(
        IReadOnlyCollection<(string SiteId, string Locale, string Path)> paths, CancellationToken ct)
    {
        var brought = new Dictionary<(string SiteId, string Locale, string Path), Guid>();
        var below = paths.Where(p => StoredPaths(p.SiteId, p.Locale, p.Path).Skip(1).Any()).ToList();
        await PrefetchHoldersAsync(below.SelectMany(p => StoredPaths(p.SiteId, p.Locale, p.Path), (p, at) => (p.SiteId, p.Locale, at)), ct).ConfigureAwait(false);
        foreach (var path in below)
        {
            if (await RouteHolderAsync(path.SiteId, path.Locale, path.Path, Guid.Empty, ct).ConfigureAwait(false) is { } holder)
            {
                brought[path] = holder;
            }
        }
        var moved = _anchors.Values.Where(a => a.Path is not null && a.Path != a.Anchor.Path).ToLookup(a => (a.Anchor.SiteId, a.Anchor.Locale, a.Path!), a => a.Anchor.Id!.Value);
        var asked = from path in moved.Count == 0 ? [] : paths
                    from above in RoutePaths.Prefixes(path.Path)
                    where above != path.Path
                    from anchor in moved[(path.SiteId, path.Locale, above)]
                    select (Anchor: anchor, Path: path, Below: RouteRow.RelativeTo(above, path.Path));
        foreach (var anchor in asked.GroupBy(a => a.Anchor))
        {
            var rests = anchor.ToDictionary(a => a.Below, a => a.Path, StringComparer.Ordinal);
            foreach (var (entry, rest) in await _ctx.Content.FindAnchoredAtAsync(anchor.Key, rests.Keys, ct).ConfigureAwait(false))
            {
                if (!_entries.ContainsKey(entry))
                {
                    brought[rests[rest]] = entry;
                }
            }
        }
        return brought;
    }

    /// <summary>The singleton of a type in a site (overlaid, or stored).</summary>
    public async ValueTask<Guid?> SingletonAsync(string type, string siteId, CancellationToken ct)
    {
        // Every page below a mount asks.
        if (_singletons is null)
        {
            _singletons = [];
            foreach (var (id, after) in _entries.OrderBy(e => e.Key))
            {
                if (after.Entry is { SiteId: { } site, SingletonKey: "" })
                {
                    _singletons.TryAdd((after.Type.Key, site), id);
                }
            }
        }
        if (_singletons.TryGetValue((type, siteId), out var overlaid))
        {
            return overlaid;
        }
        if (!_stored.Singletons.TryGetValue((type, siteId, ""), out var stored))
        {
            stored = await _ctx.Content.FindSingletonAsync(type, siteId, "", ct).ConfigureAwait(false);
            _stored.Singletons[(type, siteId, "")] = stored;
        }
        return stored;
    }

    /// <summary>
    /// A field's published value of an entry as a read in a site and locale finds it: in the first locale of the
    /// fallback chain where it will be live. Null when it won't be live there.
    /// </summary>
    public async ValueTask<JsonNode?> PublishedValueAsync(Guid entryId, SiteDefinition site, string locale, string field, CancellationToken ct)
    {
        var chain = site.FallbackChain(locale);
        if (_entries.TryGetValue(entryId, out var after))
        {
            var live = LiveKeys(after);
            foreach (var candidate in chain)
            {
                if (live.Any(k => k.Locale == candidate && (k.SiteId is null || k.SiteId == site.Id)))
                {
                    return after.Type.Upgrade(Publishing.PublishedValues(after, candidate))[field]?.DeepClone();
                }
            }
            return null;
        }
        if (!_stored.Values.TryGetValue((entryId, site.Id, locale, field), out var stored))
        {
            var rows = await _ctx.Content.GetReferencedAsync(site.Id, chain, [entryId], null, ct).ConfigureAwait(false);
            foreach (var row in rows)
            {
                RememberTimes(row.Id, row.PublishUntilTimes);
            }
            stored = rows.FirstOrDefault()?.DocumentJson is { } json ? StoredJson.Parse(json)?["fields"]?[field]?.DeepClone() : null;
            _stored.Values[(entryId, site.Id, locale, field)] = stored;
        }
        return stored?.DeepClone();
    }

    /// <summary>
    /// A mount's path in a site and locale in this state: the site's singleton of the settings type, live in the
    /// locale's fallback chain, points to a page whose canonical route in the locale is the mount. Null without one.
    /// </summary>
    public async ValueTask<(string Path, Guid Page)?> MountAsync(SiteDefinition site, string locale, string settingsType, string field, CancellationToken ct)
    {
        if (await SingletonAsync(settingsType, site.Id, ct).ConfigureAwait(false) is not { } settings ||
            Routing.RefId(await PublishedValueAsync(settings, site, locale, field, ct).ConfigureAwait(false)) is not { } page)
        {
            return null;
        }
        return await CanonicalRouteAsync(site.Id, locale, page, ct).ConfigureAwait(false) is { } route ? (route.Path, page) : null;
    }

    /// <summary>
    /// An anchor's path in this state: a mount's, or a reference prefix's (recomputed when its referenced entry is
    /// overlaid; otherwise <paramref name="stored"/>). An entry that makes no prefix any more, as the field is empty, leaves it
    /// where it was for the pages still below it, as the publish does (<see cref="Routing.SyncAnchorsAsync"/>).
    /// </summary>
    public async ValueTask<string?> AnchorPathAsync(string siteId, string locale, string key, Guid? anchorEntry, string? stored, CancellationToken ct)
    {
        if (_ctx.Schema.FindSite(siteId) is not { } site)
        {
            return stored;
        }
        if (RouteSchema.TryParseMountKey(key, out var settingsType, out var field))
        {
            return (await MountAsync(site, locale, settingsType, field, ct).ConfigureAwait(false))?.Path;
        }
        if (anchorEntry is { } target && _entries.ContainsKey(target))
        {
            return await Routing.ReferencePrefixAsync(_ctx, this, site, locale, key, target, ct).ConfigureAwait(false)
                ?? _prefixes.GetValueOrDefault((siteId, locale, key, target)) ?? stored;
        }
        return stored;
    }

    /// <summary>Whether a page will have a route, a fallback one too, below a reference prefix in this state.</summary>
    public async ValueTask<bool> HasPagesBelowAsync(string siteId, string locale, string key, Guid anchorEntry, CancellationToken ct) =>
        AllPlannedRoutes.Any(r => r.AnchorEntryId == anchorEntry && r.AnchorKey == key && r.SiteId == siteId && r.Locale == locale) ||
        await _ctx.Content.HasAnchoredRoutesAsync(siteId, locale, key, anchorEntry, _entries.Keys, ct).ConfigureAwait(false);

    /// <summary>The published parents of terms this state doesn't overlay, as read.</summary>
    private readonly Dictionary<Guid, Guid?> _storedTermParents = [];

    /// <summary>Terms whose parents were followed to the top in this state, without a cycle: no other way up needs to go past one.</summary>
    public HashSet<Guid> RootedTerms { get; } = [];

    /// <summary>A term's published parent term in this state: the overlaid after-state's, or the reference index's published row.</summary>
    public async ValueTask<Guid?> TermParentAsync(Guid termId, CancellationToken ct)
    {
        if (_entries.TryGetValue(termId, out var after))
        {
            return after.Entry.Lifecycle == "active" && after.Invariant.Published?.Data["parent"] is JsonObject parent &&
                Guid.TryParse((string?)parent["id"], out var id) ? id : null;
        }
        if (!_storedTermParents.TryGetValue(termId, out var stored))
        {
            // The whole way up in one read: the next terms asked for are the ones above it.
            _storedTermParents[termId] = null;
            foreach (var (term, parent) in await _ctx.Content.GetPublishedTermParentsAsync(termId, ct).ConfigureAwait(false))
            {
                _storedTermParents[term] = parent;
            }
            stored = _storedTermParents[termId];
        }
        return stored;
    }

    /// <summary>The tree children of a page that will have a route in a locale.</summary>
    public async ValueTask<IReadOnlyList<Guid>> RoutedChildrenAsync(Guid entryId, string siteId, string locale, CancellationToken ct)
    {
        var key = (entryId, siteId, locale);
        if (!_stored.RoutedChildren.TryGetValue(key, out var stored))
        {
            await PrefetchRoutedChildrenAsync([key], ct).ConfigureAwait(false);
            stored = _stored.RoutedChildren[key];
        }
        var children = stored.Where(id => !_entries.ContainsKey(id)).ToList();
        if (At is not null && children.Count > 0)
        {
            await PrefetchPublishUntilAsync(children, ct).ConfigureAwait(false);
            children = [.. children.Where(id => !EndedAt(id, locale))];
        }
        if (OverlaidChildren().GetValueOrDefault(entryId) is { } overlaid)
        {
            children.AddRange(overlaid
                .Where(id => id != entryId && _entries.TryGetValue(id, out var after) && after.CurrentParent == entryId && LiveKeys(after).Any(k => k.Locale == locale))
                .Order());
        }
        return children;
    }
}
