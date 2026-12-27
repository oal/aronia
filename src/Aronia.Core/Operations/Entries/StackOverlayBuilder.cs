using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Json;
using Aronia.Operations.Changesets;
using Aronia.Problems;
using Aronia.Query;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Operations.Entries;

/// <summary>
/// A preview stack's overlay (ADR 0013): where a stack's layers overlap, what publishing them in order would give. The
/// query store names the overlap (entries changed in more than one layer, pages drafted in one layer whose parent has a
/// route in another or that another derives a route for, mounted pages drafted in one layer whose mount another layer
/// moves, the settings that say where a mount is); for each such entry this
/// merges its layers' drafts field by field, bottom layer first (a higher layer's change to a field wins, the others
/// keep the lower layers' changes, as publishing merges them), takes the structural changes as publishing them in order
/// would (a lower layer's delete holds unless a higher layer restores the entry; its unpublish holds in a locale unless a
/// higher layer restores the entry or the higher layers draft every part it needs to be live there), and projects the result
/// with <see cref="DraftProjection.BuildAsync"/>, the projection every layer uses, with each tree page's parent path
/// and each mount's path read from the stack. The pages below one whose path the merge changes, or gives it, follow the
/// stack's own tree, level by level: each has its parent's path in the stack and its own slug. A mount is at the stack's
/// path of the page the merged settings point to, and the pages below one that isn't where the layers have it follow.
/// </summary>
/// <remarks>
/// The entries are loaded set-based (<see cref="IContentStore.GetEntryInputsAsync"/>: a fixed number of statements
/// whatever the overlap) on one of the Query API's connections, which makes every read here, so its <c>statement_timeout</c> applies, and everything above them
/// in one statement; the pages below take at most three statements per level, and those below a moved mount four per mount, however many they are. Above
/// <see cref="QueryOptions.OverlayLimit"/> overlapping entries the rest read as their highest layer has them and the
/// overlay says how many it left out (<see cref="StackOverlay.LeftOut"/>, a warning in <c>meta</c> and the
/// <c>Aronia-Overlay</c> header). Nothing is stored: the overlay is built per request, so there is nothing to
/// invalidate; listings, filters and sorting still run in SQL over it.
/// </remarks>
internal sealed class StackOverlayBuilder(IStorage storage, SchemaRegistry registry, OperationCatalog catalog, IChangesetPolicy changesetPolicy, TimeProvider clock,
    IServiceProvider services, QueryOptions? options = null) : IStackOverlayBuilder
{
    public async ValueTask<StackOverlay> BuildAsync(StackSource stack, SiteDefinition site, SchemaView view, CancellationToken ct)
    {
        try
        {
            return await BuildCoreAsync(stack, site, view, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (storage.IsStatementTimeout(ex) && !ct.IsCancellationRequested)
        {
            throw Fail.Unavailable(UnavailableReason.QueryTimeout, "Merging the preview's layers took longer than the Query API allows.",
                "Preview fewer changesets at once, or publish some of them.");
        }
    }

    private async ValueTask<StackOverlay> BuildCoreAsync(StackSource stack, SiteDefinition site, SchemaView view, CancellationToken ct)
    {
        var naive = stack with { Overlay = null };
        var overlap = await storage.Query.FindStackOverlapAsync(naive, site.Id, MountSettings(view.Schema), ct).ConfigureAwait(false);
        if (overlap.Count == 0)
        {
            return StackOverlay.Empty;
        }
        var limit = Math.Max(0, options?.OverlayLimit ?? QueryOptions.DefaultOverlayLimit);
        var merged = overlap.Count > limit ? [.. overlap.Take(limit)] : overlap;
        await using var session = await storage.BeginQueryReadAsync(ct).ConfigureAwait(false);
        var ctx = new OperationContext(catalog.Get(typeof(GetEntry)), Actor.System, dryRun: true, clock, session, registry, changesetPolicy, services, confirmed: false, view);
        var run = new Run(ctx, naive, site, [.. merged]);
        await run.PrepareAsync(ct).ConfigureAwait(false);
        foreach (var id in merged)
        {
            await run.EntryAsync(id, ct).ConfigureAwait(false);
        }
        await run.RewriteBelowAsync(ct).ConfigureAwait(false);
        await run.RewriteMountedAsync(ct).ConfigureAwait(false);
        return new StackOverlay(run.Documents, [.. run.Routes.Values]) { LeftOut = overlap.Count - merged.Count };
    }

    /// <summary>An overlay entry, merged and ready to project.</summary>
    private sealed record Prepared(LoadedEntry Loaded, Guid TopLayer, long Priority, IReadOnlyList<ChangeRow> Structural);

    /// <summary>
    /// A mount in a locale: its path in the stack (null: it has none there), and those the layers alone have, highest layer first,
    /// with the published one last.
    /// </summary>
    private sealed record StackMount(string? Path, IReadOnlyList<string?> Alone);

    private static HashSet<string> MountSettings(ContentSchema schema) => schema.Types.Select(t => t.Route?.Mount?.SettingsType).OfType<string>().ToHashSet(StringComparer.Ordinal);

    /// <summary>One overlay build: the entries merged so far and their routes.</summary>
    private sealed class Run(OperationContext ctx, StackSource stack, SiteDefinition site, HashSet<Guid> overlap)
    {
        /// <summary>The pages and entries worked out, or being worked out.</summary>
        private readonly HashSet<Guid> _started = [];

        private readonly Dictionary<Guid, Prepared> _prepared = [];

        /// <summary>Canonical paths as the layers alone give them, of the pages looked at: the overlay's, those above them, and those below changed ones.</summary>
        private readonly Dictionary<(string Locale, Guid Entry), string> _naive = [];

        /// <summary>The parents, in the stack, of the pages looked at that the overlay doesn't merge.</summary>
        private readonly Dictionary<Guid, Guid?> _parents = [];

        /// <summary>The slugs, by locale, of the pages looked at that the layers alone give no address.</summary>
        private readonly Dictionary<(string Locale, Guid Entry), string> _slugs = [];

        /// <summary>The paths, in the stack, of the pages looked at that the overlay doesn't merge.</summary>
        private readonly Dictionary<(string Locale, Guid Entry), string?> _paths = [];

        private Dictionary<(string Key, string Locale), StackMount>? _mounts;

        private static readonly string QueryTimeout = Fail.CamelCase(nameof(UnavailableReason.QueryTimeout));

        /// <summary>Read by the session of <c>ctx</c>: asking the query store would take a second connection while this one is held (#420).</summary>
        private IStackReads Queries => ctx.Session.StackReads;

        public List<OverlayDocument> Documents { get; } = [];

        /// <summary>Overlay routes by (locale, entry).</summary>
        public Dictionary<(string Locale, Guid Entry), OverlayRoute> Routes { get; } = [];

        /// <summary>The overlay pages that the pages below may have another path under than the layers alone give them.</summary>
        private readonly HashSet<Guid> _changed = [];

        /// <summary>Loads every overlay entry in one go, merges each in memory, then reads the pages above them and the routes of them all.</summary>
        public async ValueTask PrepareAsync(CancellationToken ct)
        {
            var inputs = await ctx.Content.GetEntryInputsAsync(overlap, ct).ConfigureAwait(false);
            foreach (var (id, input) in inputs)
            {
                try
                {
                    if (Merge(id, input) is { } prepared)
                    {
                        _prepared[id] = prepared;
                    }
                }
                catch (ProblemException)
                {
                    // An entry the running model can't load (its type is pending): it reads as its highest layer has it.
                }
            }
            var pages = _prepared.Values.Where(p => p.Loaded.Type.IsPage && p.Loaded.Entry.SiteId == site.Id).ToList();
            var above = await Queries.GetStackAncestorsAsync(stack, site.Id, [.. pages.Select(p => p.Loaded.CurrentParent).OfType<Guid>().Distinct()], ct).ConfigureAwait(false);
            await LookAtAsync(above, [.. pages.Select(p => p.Loaded.Entry.Id)], ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Reads what the paths of some pages in the stack are worked out from: the routes the layers alone give them (and
        /// <paramref name="more"/>), and the slugs of those the layers alone give none.
        /// </summary>
        private async ValueTask LookAtAsync(IReadOnlyCollection<StackPageRow> pages, IReadOnlyCollection<Guid> more, CancellationToken ct)
        {
            var added = pages.Where(p => !_prepared.ContainsKey(p.EntryId) && _parents.TryAdd(p.EntryId, p.ParentId)).ToList();
            foreach (var route in await Queries.GetCanonicalRoutesAsync(stack, site.Id, [.. added.Select(p => p.EntryId).Concat(more)], ct).ConfigureAwait(false))
            {
                _naive[(route.Locale, route.EntryId)] = route.Path;
            }
            // Also pages no layer drafts: one that clears the slug of a page above them leaves them without an address.
            var unrouted = added.Where(p => site.Locales.Any(l => !_naive.ContainsKey((l, p.EntryId)))).Select(p => p.EntryId).ToList();
            foreach (var document in await Queries.GetDocumentsInLocalesAsync(stack, site.Id, unrouted, site.Locales, ct, Cut(ctx.Schema.Types.Where(t => t.IsTreePage), ["slug"]))
                .ConfigureAwait(false))
            {
                if (ctx.Schema.FindType(document.Type) is { IsTreePage: true } type && (string?)Fields(type, document.DocumentJson)["slug"] is { Length: > 0 } slug)
                {
                    _slugs[(document.Locale, document.EntryId)] = slug;
                }
            }
        }

        /// <summary>Only some fields of some types' documents.</summary>
        private static DocumentFieldCut Cut(IEnumerable<ContentTypeSchema> types, IReadOnlyCollection<string> fields) =>
            new(types.ToDictionary(t => t.Key, t => (IReadOnlyList<string>?)[.. fields.SelectMany(f => t.FindField(f)?.ReadKeys ?? [f]).Distinct(StringComparer.Ordinal)], StringComparer.Ordinal));

        private static JsonObject Fields(ContentTypeSchema type, string documentJson) =>
            StoredJson.Parse(documentJson)!["fields"] is JsonObject fields ? type.Upgrade(fields) : [];

        /// <summary>An entry's drafts merged across the stack's layers, bottom first, with the structural changes that hold; null when no layer has it.</summary>
        private Prepared? Merge(Guid id, EntryInputs inputs)
        {
            var entry = inputs.Entry;
            var drafts = inputs.Drafts;
            var changes = inputs.Changes;
            // The stack's layers that have something of the entry, bottom first (null is the shared drafts).
            var layers = new List<(Guid Id, Guid? Changeset, long Priority)>();
            for (var i = 0; i < stack.Layers.Count; i++)
            {
                var layerId = stack.Layers[i];
                Guid? changeset = layerId == StackSource.SharedLayer ? null : layerId;
                if ((entry.CreatedIn is { } createdIn && createdIn != changeset)
                    || (!drafts.Any(d => d.ChangesetId == changeset) && !changes.Any(c => changeset is not null && c.ChangesetId == changeset)))
                {
                    continue;
                }
                layers.Add((layerId, changeset, i + 1));
            }
            if (layers.Count == 0)
            {
                return null;
            }
            var top = layers[^1];
            var loaded = EntryLoader.Load(ctx, inputs, top.Changeset);
            // A move in a lower layer holds unless a higher one moves the page again.
            if (!loaded.Moved && loaded.Type.IsTreePage)
            {
                foreach (var layer in Enumerable.Reverse(layers).Skip(1).Where(l => l.Changeset is not null))
                {
                    if (changes.Any(c => c.ChangesetId == layer.Changeset && c.Kind == ChangeKinds.Move))
                    {
                        var moved = EntryLoader.Load(ctx, inputs, layer.Changeset);
                        loaded = loaded with { Placement = moved.Placement, Moved = true };
                        break;
                    }
                }
            }
            // Layers whose drafts apply, as publishing the layers in order would: none while the entry is deleted there (a
            // shared draft left over on a deleted entry, or drafts below a lower layer's delete, don't publish), from the
            // layer that restores it on.
            var applying = new HashSet<Guid>();
            var deleted = entry.Lifecycle != "active";
            foreach (var layer in layers)
            {
                var own = changes.Where(c => layer.Changeset is { } changeset && c.ChangesetId == changeset && c.EntryId == id).ToList();
                if (own.Any(c => c.Kind == ChangeKinds.Restore))
                {
                    deleted = false;
                }
                if (!deleted)
                {
                    applying.Add(layer.Id);
                }
                if (own.Any(c => c.Kind == ChangeKinds.Delete))
                {
                    deleted = true;
                }
            }
            // Each part's drafts merged bottom first: a field reads as the highest layer that changed it.
            foreach (var part in loaded.AllParts.ToList())
            {
                DraftRow? merged = null;
                foreach (var layer in layers.Where(l => applying.Contains(l.Id)))
                {
                    if (drafts.FirstOrDefault(d => d.ChangesetId == layer.Changeset && d.Locale == part.Locale) is not { } stored)
                    {
                        continue;
                    }
                    var draft = EntryLoader.WithCurrentKeys(loaded.Type, stored);
                    merged = merged is null ? draft : draft with
                    {
                        Data = Drafts.Overlay(merged.Data, draft.Data, draft.ChangedFields),
                        ChangedFields = [.. merged.ChangedFields.Union(draft.ChangedFields, StringComparer.Ordinal)],
                        ParentId = draft.ParentId ?? merged.ParentId,
                        Conflicts = [],
                        UpdatedAt = draft.UpdatedAt > merged.UpdatedAt ? draft.UpdatedAt : merged.UpdatedAt,
                    };
                }
                if (merged is not null)
                {
                    loaded = loaded.WithPart(part with { Draft = merged });
                }
            }
            // Structural changes as publishing the layers in order applies them: a delete in a lower layer holds unless a
            // higher layer restores the entry (publishing a higher layer's drafts of a deleted entry is refused). An unpublish
            // holds unless a higher layer restores the entry, and, per locale, unless the higher layers draft every part the
            // entry needs to be live there again (publishing a part's draft publishes it): the invariant part and the locale's
            // variant after a whole-entry unpublish, the variant after a variant's. A held unpublish that some locales escape
            // is kept as one unpublish per locale it still takes down.
            var structural = new List<ChangeRow>();
            var locales = Publishing.DocumentKeys(ctx.Schema, entry).Select(k => k.Locale).Distinct(StringComparer.Ordinal).ToList();
            for (var i = 0; i < layers.Count; i++)
            {
                var layer = layers[i];
                foreach (var change in changes.Where(c => layer.Changeset is { } changeset && c.ChangesetId == changeset && c.EntryId == id))
                {
                    if (change.Kind == ChangeKinds.Restore)
                    {
                        structural.RemoveAll(c => c.Kind is ChangeKinds.Delete or ChangeKinds.Unpublish);
                    }
                    if (change.Kind != ChangeKinds.Unpublish)
                    {
                        structural.Add(change);
                        continue;
                    }
                    var above = layers.Skip(i + 1).Select(l => l.Changeset).ToHashSet();
                    var drafted = drafts.Where(d => above.Contains(d.ChangesetId)).Select(d => d.Locale).ToHashSet(StringComparer.Ordinal);
                    var held = locales.Where(locale => change.Locale is { } variant
                        ? variant == locale && !drafted.Contains(variant)
                        : !drafted.Contains(PartRow.Invariant) || (loaded.Type.HasVariants && !drafted.Contains(locale))).ToList();
                    if (change.Locale is null && held.Count == locales.Count)
                    {
                        structural.Add(change);
                    }
                    else
                    {
                        structural.AddRange(held.Select(locale => change with { Locale = locale }));
                    }
                }
            }
            return new Prepared(loaded, top.Id, top.Priority, structural);
        }

        /// <summary>Projects an entry the overlay merges, once.</summary>
        public ValueTask EntryAsync(Guid id, CancellationToken ct) => _prepared.ContainsKey(id) ? ResolveAsync(id, ct) : ValueTask.CompletedTask;

        /// <summary>
        /// Works out an entry's place in the stack, after those of the pages above it that aren't yet: from the top one down.
        /// A page in a cycle of the layers' moves has, to the one it is met from again, the path its layers give it.
        /// </summary>
        private async ValueTask ResolveAsync(Guid id, CancellationToken ct)
        {
            var climbed = new List<Guid>();
            for (Guid? next = id; next is { } at && _started.Add(at);)
            {
                climbed.Add(at);
                next = _prepared.TryGetValue(at, out var merged) ? merged.Loaded.Type.IsTreePage ? merged.Loaded.CurrentParent : null : _parents.GetValueOrDefault(at);
            }
            for (var i = climbed.Count - 1; i >= 0; i--)
            {
                var at = climbed[i];
                if (_prepared.TryGetValue(at, out var prepared))
                {
                    try
                    {
                        await ProjectAsync(at, prepared, ct).ConfigureAwait(false);
                    }
                    catch (ProblemException ex) when (ex.Problem.Reason != QueryTimeout)
                    {
                        // An entry the running model can't project: it reads as its highest layer has it. A read that ran out of time
                        // (queryTimeout) says nothing about the entry, and on Postgres it ends the session's transaction.
                    }
                    continue;
                }
                foreach (var locale in site.Locales)
                {
                    var naive = _naive.GetValueOrDefault((locale, at));
                    var slug = naive is null ? _slugs.GetValueOrDefault((locale, at)) : naive[(naive.LastIndexOf('/') + 1)..];
                    _paths[(locale, at)] = _parents.GetValueOrDefault(at) is not { } parent || slug is null ? naive
                        : KnownPath(parent, locale) is { } above ? RoutePaths.TreePath(site, locale, above, slug) : null;
                }
            }
        }

        /// <summary>A page's path as far as it is worked out: the one its layers give it until it is.</summary>
        private string? KnownPath(Guid id, string locale) =>
            Routes.TryGetValue((locale, id), out var own) ? own.Path : _paths.TryGetValue((locale, id), out var known) ? known : _naive.GetValueOrDefault((locale, id));

        private async ValueTask ProjectAsync(Guid id, Prepared prepared, CancellationToken ct)
        {
            var loaded = prepared.Loaded;
            var entry = loaded.Entry;
            var (documents, routes) = await DraftProjection.BuildAsync(ctx, loaded, prepared.TopLayer, prepared.Structural, PathAsync, ct, MountPathAsync).ConfigureAwait(false);

            foreach (var document in documents)
            {
                Documents.Add(new OverlayDocument(document.SiteId, id, document.Locale, document.Type, document.Visibility, document.Tombstone, document.DocumentJson,
                    document.PublishedAt, prepared.Priority) { SortKeysJson = document.SortKeysJson });
                if (!loaded.Type.IsPage || document.SiteId != site.Id)
                {
                    continue;
                }
                var route = routes.FirstOrDefault(r => r.Locale == document.Locale && r.Kind == RouteRow.Canonical && r.Path != DraftProjection.NoPath);
                string? anchorPath = null;
                if (route?.AnchorKey is { } key && key.StartsWith("mount:", StringComparison.Ordinal))
                {
                    anchorPath = await MountPathAsync(key, document.Locale, ct).ConfigureAwait(false);
                }
                Routes[(document.Locale, id)] = new OverlayRoute(site.Id, document.Locale, id, route?.Path, route?.AnchorKey, route?.AnchorEntryId, anchorPath);
                if (_naive.GetValueOrDefault((document.Locale, id)) is var old && old != route?.Path)
                {
                    // Every page is below the site's root page, whose path stays.
                    if (old != "/")
                    {
                        _changed.Add(id);
                    }
                }
            }
            // Also where the page is where its highest layer has it: a layer below may have derived routes from another place.
            if (loaded.Type.IsTreePage && loaded.CurrentParent is not null && (loaded.Moved || loaded.AllParts.Any(p => p.Draft?.ChangedFields.Contains("slug") == true)))
            {
                _changed.Add(id);
            }
        }

        /// <summary>
        /// A page's path in the stack: the overlay's when it merges the page (merged first), else its parent's path in the stack
        /// and its slug.
        /// </summary>
        private async ValueTask<string?> PathAsync(Guid id, string locale, CancellationToken ct)
        {
            await ResolveAsync(id, ct).ConfigureAwait(false);
            return KnownPath(id, locale);
        }

        /// <summary>A mount's path in the stack: where the page the merged settings point to is there; null without one.</summary>
        private async ValueTask<string?> MountPathAsync(string key, string locale, CancellationToken ct) =>
            (await MountsAsync(ct).ConfigureAwait(false)).GetValueOrDefault((key, locale))?.Path;

        /// <summary>
        /// The site's mounts in the stack, worked out once: a layer's own mount is the page its settings point to at the path it has
        /// there, and neither has to be the stack's (one layer points the settings elsewhere, another renames the page).
        /// </summary>
        private async ValueTask<Dictionary<(string Key, string Locale), StackMount>> MountsAsync(CancellationToken ct)
        {
            if (_mounts is { } known)
            {
                return known;
            }
            _mounts = [];
            var tokens = ctx.Schema.Types.Where(t => t.Route?.Mount is not null).Select(t => (Key: t.Route!.AnchorKey!, Token: t.Route.Mount!)).DistinctBy(m => m.Key).ToList();
            if (tokens.Count == 0)
            {
                return _mounts;
            }
            var settings = new Dictionary<string, Guid>(StringComparer.Ordinal);
            foreach (var type in tokens.Select(m => m.Token.SettingsType!).Distinct(StringComparer.Ordinal))
            {
                if (await ctx.Content.FindSingletonAsync(type, site.Id, "", ct).ConfigureAwait(false) is { } id)
                {
                    settings[type] = id;
                }
            }
            // The settings as merged where the overlay has them, else as the layers or the published state do.
            var values = new Dictionary<(Guid Entry, string Locale), JsonObject>();
            foreach (var id in settings.Values.Where(_prepared.ContainsKey))
            {
                await EntryAsync(id, ct).ConfigureAwait(false);
            }
            var merged = Documents.Where(d => settings.ContainsValue(d.EntryId)).ToList();
            foreach (var document in merged.Where(d => !d.Tombstone))
            {
                values[(document.EntryId, document.Locale)] = Fields(ctx.Schema.FindType(document.Type)!, document.DocumentJson);
            }
            foreach (var document in await Queries.GetDocumentsInLocalesAsync(stack, site.Id, [.. settings.Values.Except(merged.Select(d => d.EntryId))], site.Locales, ct,
                Cut(settings.Keys.Select(ctx.Schema.FindType).OfType<ContentTypeSchema>(), [.. tokens.Select(m => m.Token.Field!)])).ConfigureAwait(false))
            {
                if (ctx.Schema.FindType(document.Type) is { } type)
                {
                    values[(document.EntryId, document.Locale)] = Fields(type, document.DocumentJson);
                }
            }
            // As publishing reads them (FutureState.MountAsync): the first locale of the fallback chain the settings are live in.
            var pages = new Dictionary<(string Key, string Locale), Guid>();
            foreach (var (key, token) in tokens)
            {
                foreach (var locale in site.Locales)
                {
                    if (settings.TryGetValue(token.SettingsType!, out var id)
                        && site.FallbackChain(locale).Select(l => values.GetValueOrDefault((id, l))).FirstOrDefault(v => v is not null) is { } fields
                        && Routing.RefId(fields[token.Field!]) is { } page)
                    {
                        pages[(key, locale)] = page;
                    }
                }
            }
            await LookAtAsync(await Queries.GetStackAncestorsAsync(stack, site.Id, [.. pages.Values.Distinct().Where(p => !_parents.ContainsKey(p))], ct).ConfigureAwait(false), [], ct)
                .ConfigureAwait(false);
            var layers = (await ctx.Content.GetLayerMountsAsync([.. tokens.Select(m => m.Key)], ct).ConfigureAwait(false)).Where(m => m.SiteId == site.Id && stack.Layers.Contains(m.LayerId))
                .OrderByDescending(m => stack.Layers.ToList().IndexOf(m.LayerId)).ToLookup(m => (m.AnchorKey!, m.Locale), m => m.Path == DraftProjection.NoPath ? null : m.Path);
            var published = (await ctx.Content.GetAnchorsAsync(site.Id, ct).ConfigureAwait(false)).Where(a => a.Kind == RouteRow.Mount).ToDictionary(a => (a.AnchorKey!, a.Locale), a => a.Path);
            var mounts = new Dictionary<(string Key, string Locale), StackMount>();
            foreach (var (key, _) in tokens)
            {
                foreach (var locale in site.Locales)
                {
                    mounts[(key, locale)] = new StackMount(pages.TryGetValue((key, locale), out var page) ? await PathAsync(page, locale, ct).ConfigureAwait(false) : null,
                        [.. layers[(key, locale)], published.GetValueOrDefault((key, locale))]);
                }
            }
            return _mounts = mounts;
        }

        /// <summary>
        /// The pages below the overlay pages whose path changed, level by level, at their paths in the stack; those below one that
        /// is where the layers have it are too. Pages the overlay merges keep their own.
        /// </summary>
        public async ValueTask RewriteBelowAsync(CancellationToken ct)
        {
            IReadOnlyCollection<Guid> parents = _changed;
            var seen = new HashSet<Guid>(parents);
            while (parents.Count > 0)
            {
                var children = (await Queries.GetStackChildrenAsync(stack, site.Id, parents, ct).ConfigureAwait(false))
                    .Where(c => !_prepared.ContainsKey(c.EntryId) && seen.Add(c.EntryId)).ToList();
                if (children.Count == 0)
                {
                    return;
                }
                await LookAtAsync(children, [], ct).ConfigureAwait(false);
                var moved = new HashSet<Guid>();
                foreach (var child in children)
                {
                    foreach (var locale in site.Locales)
                    {
                        if (await PathAsync(child.EntryId, locale, ct).ConfigureAwait(false) is var path && path != _naive.GetValueOrDefault((locale, child.EntryId)))
                        {
                            Routes[(locale, child.EntryId)] = new OverlayRoute(site.Id, locale, child.EntryId, path, null, null, null);
                            moved.Add(child.EntryId);
                        }
                    }
                }
                parents = moved;
            }
        }

        /// <summary>
        /// The pages below a mount that isn't where the layers have it, at its path in the stack. Only what can move a mount (its
        /// settings, or a page above others) has the mounts worked out. The published pages no layer drafts are read by their
        /// routes, the drafted ones by the fields their routes are made of, each in one statement however many they are.
        /// </summary>
        public async ValueTask RewriteMountedAsync(CancellationToken ct)
        {
            if (_mounts is null && _changed.Count == 0 && !_prepared.Values.Any(p => MountSettings(ctx.Schema).Contains(p.Loaded.Type.Key)))
            {
                return;
            }
            foreach (var mount in (await MountsAsync(ct).ConfigureAwait(false)).Where(m => m.Value.Alone.Any(path => path != m.Value.Path)).GroupBy(m => m.Key.Key, StringComparer.Ordinal).ToList())
            {
                var paths = mount.ToDictionary(m => m.Key.Locale, m => m.Value, StringComparer.Ordinal);
                void Add(Guid id, string locale, string? rest)
                {
                    if (!_prepared.ContainsKey(id))
                    {
                        var at = paths[locale].Path;
                        Routes[(locale, id)] = new OverlayRoute(site.Id, locale, id, at is null || rest is null ? null : RouteRow.Join(at, rest), mount.Key, null, at);
                    }
                }
                var types = ctx.Schema.Types.Where(t => t.Route?.AnchorKey == mount.Key).ToList();
                // An undrafted page is where its highest layer with a mount of its own has it, or the published state.
                var published = paths.Values.All(m => m.Alone[0] == m.Path) ? [] : await ctx.Content.GetRoutesBelowMountAsync(site.Id, mount.Key, ct).ConfigureAwait(false);
                var drafted = (await ctx.Content.GetDraftingLayersAsync([.. published.Select(r => r.EntryId).Distinct()], ct).ConfigureAwait(false))
                    .Where(d => stack.Layers.Contains(d.Layer)).Select(d => d.Entry).ToHashSet();
                foreach (var route in published.Where(r => paths.ContainsKey(r.Locale) && !drafted.Contains(r.EntryId)))
                {
                    Add(route.EntryId, route.Locale, RouteRow.RelativeTo(route.AnchorPath!, route.Path));
                }
                drafted.UnionWith(await ctx.Content.GetEntriesDraftedInAsync(stack.Layers, [.. types.Select(t => t.Key)], ct).ConfigureAwait(false));
                drafted.ExceptWith(_prepared.Keys);
                var fields = types.SelectMany(t => t.Route!.AfterAnchor).Select(t => t.Field).OfType<string>().Append("slug").Distinct(StringComparer.Ordinal).ToList();
                foreach (var document in await Queries.GetDocumentsInLocalesAsync(stack, site.Id, drafted, [.. paths.Keys], ct, Cut(types, fields)).ConfigureAwait(false))
                {
                    if (types.Find(t => t.Key == document.Type) is { } type)
                    {
                        Add(document.EntryId, document.Locale, DraftProjection.RestOfPath(type, Fields(type, document.DocumentJson)));
                    }
                }
            }
        }
    }
}
